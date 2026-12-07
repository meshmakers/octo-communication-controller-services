using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;

/// <summary>
///     Identity of a SignalR connection, shared by the two hub gates
///     (<see cref="OperatorHubAuthorizationFilter" />, AB#5059, and
///     <see cref="AdapterHubAuthorizationFilter" />, AB#5063).
/// </summary>
/// <remarks>
///     Deliberately one implementation rather than one per hub: both gates stand or fall with reading
///     the caller correctly, and a second copy that drifted would not fail loudly — it would quietly
///     report "anonymous" and produce a clean-looking, worthless inventory.
/// </remarks>
internal static class HubConnectionPrincipal
{
    /// <summary>
    ///     Claim type of the OAuth client id, as issued by the identity service.
    /// </summary>
    public const string ClientIdClaimType = "client_id";

    /// <summary>
    ///     Claim type of the subject. Its presence is what distinguishes a user token from a
    ///     client-credentials token — the same test <c>TenantAuthorizationMiddleware</c> makes,
    ///     including the mapped <see cref="ClaimTypes.NameIdentifier" /> alternative the JWT handler
    ///     produces when <c>MapInboundClaims</c> is on.
    /// </summary>
    public const string SubjectClaimType = "sub";

    /// <summary>
    ///     Claim type carrying the tenant a token was issued for. AB#5032 stamps it on
    ///     client-credentials tokens too.
    /// </summary>
    public const string TenantIdClaimType = "tenant_id";

    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    ///     AB#6054: refuses an agent token (scope <c>octo_agent</c>) on every hub, in every mode of the hub's gate
    ///     (<c>LogOnly</c> included): an agent acts only through its MCP mandate. The HTTP pipeline already refuses the
    ///     negotiate and connect requests (<c>UseOctoTenantAuthorization()</c>); this is the same rule at the hub, on the
    ///     principal the gate itself resolved.
    /// </summary>
    /// <param name="context">The hub lifetime context.</param>
    /// <param name="user">The principal of <see cref="ResolveAsync" />.</param>
    /// <param name="hub">The hub path for the log line, e.g. <c>/operatorHub</c>.</param>
    /// <exception cref="HubException">The principal carries the agent scope.</exception>
    public static void RefuseAgentToken(HubLifetimeContext context, ClaimsPrincipal? user, string hub)
    {
        if (!AgentTokens.IsAgentToken(user))
        {
            return;
        }

        Logger.Warn("Refused an agent token on {Hub}: {ErrorCode}: {Caller}", hub, AgentTokens.NotAcceptedErrorCode,
            Describe(user, context.Context.ConnectionId));
        throw HubConnectionRefusal.Create($"{AgentTokens.NotAcceptedErrorCode}: {AgentTokens.NotAcceptedMessage}");
    }

    /// <summary>
    ///     The connection's principal.
    /// </summary>
    /// <remarks>
    ///     <c>Context.User</c> is what <c>app.UseAuthentication()</c> left on the negotiate request, so
    ///     it depends on the default authenticate scheme being resolvable. The bearer scheme is
    ///     authenticated explicitly as a fallback so a gate — and above all its LogOnly inventory —
    ///     cannot silently report "anonymous" for a caller that did present a valid token. That
    ///     silent-no-op is the exact failure mode AB#5054 had to repair on the HTTP gate of this same
    ///     service.
    /// </remarks>
    public static async Task<ClaimsPrincipal?> ResolveAsync(HubLifetimeContext context)
    {
        var user = context.Context.User;
        if (user?.Identity is { IsAuthenticated: true })
        {
            return user;
        }

        var httpContext = context.Context.GetHttpContext();
        if (httpContext == null)
        {
            return user;
        }

        try
        {
            var result = await httpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            return result.Succeeded && result.Principal != null ? result.Principal : user;
        }
        catch (Exception e)
        {
            Logger.Debug(e, "Could not authenticate the bearer scheme for a hub connection");
            return user;
        }
    }

    /// <summary>
    ///     Caller description for the hub inventory and refusal log lines: connection id, then
    ///     <see cref="DescribeCaller" /> (token kind, <c>client_id</c>, token tenant, roles) and the token's scopes.
    ///     The route (hub path, route tenant) comes from <see cref="DescribeOrigin" /> and the filters. Never the
    ///     <c>sub</c>: a service caller is named by its <c>client_id</c>, a person by the application client
    ///     they signed in with; the tenant's own audit trail is the place for subjects.
    /// </summary>
    public static string Describe(ClaimsPrincipal? user, string connectionId)
    {
        if (user?.Identity is not { IsAuthenticated: true })
        {
            return $"connection '{RtLoggableCaller.Name(connectionId)}', unauthenticated";
        }

        var scopes = user.FindAll(InfrastructureCommon.ClaimScope).Select(c => RtLoggableCaller.Name(c.Value))
            .Take(MaxLoggedScopes).ToList();

        return $"connection '{RtLoggableCaller.Name(connectionId)}', {DescribeCaller(user)}, " +
               $"scopes '{(scopes.Count == 0 ? "<none>" : string.Join(' ', scopes))}'";
    }

    /// <summary>
    ///     The caller part of every log line of this service that names a caller (hub filters, operator identity,
    ///     communication write guard): token kind (<c>service</c> without a subject, else <c>user</c>), <c>client_id</c>,
    ///     token tenant and role names, each through the engine's shared rule <see cref="RtLoggableCaller" /> (one
    ///     allow-list of characters, at most 128 characters, at most 20 role names). Never the <c>sub</c>, a token or a
    ///     header.
    /// </summary>
    public static string DescribeCaller(ClaimsPrincipal user)
    {
        var kind = IsServiceToken(user) ? "service" : "user";
        // The same strict reader as every other service: only the exact client_id claim of authenticated identities,
        // one value, the allow-list; otherwise none.
        var clientId = RtLoggableCaller.ClientIdFrom(user) ?? RtLoggableCaller.None;
        var tenant = RtLoggableCaller.Name(user.FindFirst(TenantIdClaimType)?.Value);
        var roles = RtLoggableCaller.Roles(user.RoleValues());
        return $"{kind} token, client_id '{clientId}', token tenant '{tenant}', roles '{roles}'";
    }

    private const int MaxLoggedScopes = 20;

    private static readonly string[] KnownAuthorizationSchemes = ["Basic", "Digest", "Negotiate", "NTLM", "Kerberos", "ApiKey"];

    private const int MaxLoggedHeaderLength = 200;
    private const int MaxTokenLengthToInspect = 16 * 1024;

    /// <summary>
    ///     Where a connection came from, for the refusal and inventory log lines (AB#9030): the remote
    ///     address, the <c>X-Forwarded-For</c> chain, the user agent, the request path and — when the caller
    ///     presented a bearer token that was NOT accepted — the unverified <c>client_id</c> inside it.
    /// </summary>
    /// <remarks>
    ///     Without this a refusal names only the connection id, so an operator cannot tell a probing client
    ///     from a misconfigured one. Behind the ingress <c>RemoteIpAddress</c> is the ingress pod; the
    ///     client is in <c>X-Forwarded-For</c> (every hop appends, so only the right-most entries are
    ///     trustworthy; the line carries the whole chain and says so). Everything here is
    ///     caller-controlled text and is stripped of control characters and truncated before it is logged.
    ///     <b>Never the token</b>: only the <c>client_id</c> claim of an unvalidated token is read, and it is
    ///     labelled unverified. An accepted principal already carries a validated <c>client_id</c>
    ///     (<see cref="Describe" />), so no token is inspected for it.
    /// </remarks>
    public static string DescribeOrigin(HubLifetimeContext context, ClaimsPrincipal? user)
    {
        var http = context.Context.GetHttpContext();
        if (http == null)
        {
            return "origin unknown (no HTTP context)";
        }

        var remote = http.Connection.RemoteIpAddress?.ToString() ?? "<none>";
        var forwarded = Sanitize(http.Request.Headers["X-Forwarded-For"].ToString());
        var originalFor = http.Request.Headers["X-Original-For"].ToString();
        var userAgent = Sanitize(http.Request.Headers.UserAgent.ToString());
        var path = Sanitize(http.Request.Path.Value);

        var origin = $"path '{path}', remote address '{remote}', x-forwarded-for '{forwarded}', " +
                     (string.IsNullOrEmpty(originalFor) ? "" : $"x-original-for '{Sanitize(originalFor)}', ") +
                     $"user agent '{userAgent}'";

        if (user?.Identity is not { IsAuthenticated: true })
        {
            origin += TryDescribeRejectedToken(http);
        }

        return origin;
    }

    private static string TryDescribeRejectedToken(HttpContext http)
    {
        const string prefix = "Bearer ";
        var header = http.Request.Headers.Authorization.ToString();
        string? token;
        if (!string.IsNullOrWhiteSpace(header))
        {
            if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                // Only a well-known scheme name is logged; anything else (a bare credential without a scheme)
                // is never echoed.
                var scheme = header.Split(' ', 2)[0];
                return KnownAuthorizationSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase)
                    ? $", Authorization header with a non-Bearer scheme '{scheme}'"
                    : ", Authorization header with an unrecognised scheme (value not logged)";
            }

            token = header[prefix.Length..].Trim();
        }
        else
        {
            // Browsers and the WebSocket transport send the token as access_token on the query string.
            token = http.Request.Query["access_token"].ToString();
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return ", no token presented";
        }

        var clientId = ReadUnverifiedClientId(token);
        return clientId == null
            ? $", token presented but no client_id could be read (length {token.Length}, " +
              $"{token.Count(c => c == '.') + 1} dot-separated segments; opaque, encrypted, oversized or malformed)"
            : $", token presented and not accepted, client_id '{Sanitize(clientId)}' (unverified, read from the token without validation)";
    }

    /// <summary>
    ///     The <c>client_id</c> claim of a JWT payload, read without validating anything; <c>null</c> when
    ///     the value is not a JWT or carries none. Reads the payload segment only.
    /// </summary>
    internal static string? ReadUnverifiedClientId(string token)
    {
        if (token.Length > MaxTokenLengthToInspect)
        {
            return null;
        }

        var segments = token.Split('.');
        if (segments.Length != 3)
        {
            return null;
        }

        try
        {
            var payload = segments[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(ClientIdClaimType, out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    ///     Makes caller-controlled text safe for one log line: control, line/paragraph separator and format
    ///     characters (log forging) become spaces, the single quote that delimits our fields becomes a
    ///     double quote (so a user agent cannot forge a <c>client_id '...'</c> field), length is capped
    ///     without splitting a surrogate pair, empty becomes <c>&lt;none&gt;</c>.
    /// </summary>
    internal static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "<none>";
        }

        var length = Math.Min(value.Length, MaxLoggedHeaderLength);
        if (length < value.Length && char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }

        var builder = new StringBuilder(length + 3);
        foreach (var c in value.AsSpan(0, length))
        {
            builder.Append(IsUnsafeForLogLine(c) ? ' ' : c == '\'' ? '"' : c);
        }

        return length < value.Length ? builder.Append("...").ToString() : builder.ToString();
    }

    private static bool IsUnsafeForLogLine(char c)
    {
        return char.IsControl(c) || char.GetUnicodeCategory(c) is
            System.Globalization.UnicodeCategory.LineSeparator or
            System.Globalization.UnicodeCategory.ParagraphSeparator or
            System.Globalization.UnicodeCategory.Format;
    }

    /// <summary>
    ///     Whether <paramref name="user" /> presented a client-credentials token, i.e. one with no
    ///     subject.
    /// </summary>
    public static bool IsServiceToken(ClaimsPrincipal user)
    {
        return !user.HasClaim(c => c.Type == SubjectClaimType || c.Type == ClaimTypes.NameIdentifier);
    }
}
