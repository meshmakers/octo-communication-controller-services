using System.Security.Claims;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;

/// <summary>
///     The kind of operator identity a <c>/operatorHub</c> connection presented (AB#10133).
/// </summary>
public enum OperatorIdentityKind
{
    /// <summary>Not an operator identity; <see cref="OperatorIdentity.Refusal" /> says why.</summary>
    None,

    /// <summary>A client of <see cref="OperatorHubIdentityOptions.CentralClientIds" /> in the system tenant.</summary>
    Central,

    /// <summary>A client of <see cref="OperatorHubIdentityOptions.EdgeOperators" /> in the system tenant.</summary>
    Edge
}

/// <summary>
///     The identity of one operator connection, resolved once by <see cref="OperatorHubAuthorizationFilter" /> and kept
///     in the connection's <c>Items</c> under <see cref="ItemKey" />.
/// </summary>
/// <param name="Kind">The identity kind.</param>
/// <param name="ClientId">The token's client id as issued (sanitized only in <see cref="Describe" />), or <c>null</c>.</param>
/// <param name="Refusal">Low-cardinality reason code when <paramref name="Kind" /> is <see cref="OperatorIdentityKind.None" />.</param>
public sealed record OperatorIdentity(OperatorIdentityKind Kind, string? ClientId, string? Refusal)
{
    /// <summary>
    ///     Key of the identity in <c>HubCallerContext.Items</c>.
    /// </summary>
    public const string ItemKey = "octo.operatorHub.identity";

    /// <summary>
    ///     A connection whose identity was never resolved (no filter ran): treated as no operator identity.
    /// </summary>
    public static readonly OperatorIdentity NotResolved = new(OperatorIdentityKind.None, null, "not_resolved");

    /// <summary>Whether this is an operator identity at all.</summary>
    public bool IsOperator => Kind != OperatorIdentityKind.None;

    /// <summary>
    ///     The caller of the connection as <see cref="HubConnectionPrincipal.DescribeCaller" /> names it (token kind,
    ///     <c>client_id</c>, token tenant, roles; never the <c>sub</c>, AB#10592), or <c>null</c> for an unauthenticated
    ///     connection. Set by <see cref="OperatorHubIdentityGuard.Resolve" />.
    /// </summary>
    public string? Caller { get; init; }

    /// <summary>The hub route every operator connection uses, named in <see cref="Describe" />.</summary>
    public const string Route = "/operatorHub";

    /// <summary>
    ///     Text for log lines and error events: the identity kind, the caller (token kind, <c>client_id</c>, token
    ///     tenant, roles) and the route. Never a token and never the <c>sub</c> (AB#10592).
    /// </summary>
    public string Describe()
    {
        var caller = Caller ?? $"client_id '{RtLoggableCaller.Name(ClientId)}'";
        return Kind switch
        {
            OperatorIdentityKind.Central => $"central operator identity ({caller}, route '{Route}')",
            OperatorIdentityKind.Edge => $"edge operator identity ({caller}, route '{Route}')",
            _ => $"no operator identity ({caller}, route '{Route}', reason {Refusal})"
        };
    }
}

/// <summary>
///     Resolves operator identities and decides the site binding of <c>/operatorHub</c> (AB#10133); see the invariant on
///     <see cref="OperatorHubIdentityOptions" />.
/// </summary>
/// <remarks>
///     A singleton reading <see cref="IOptionsMonitor{TOptions}" />, so the decision always uses the current
///     configuration. The hub filter and the hub resolve it with <see cref="FromServices" />, which falls back to the
///     bound options when the singleton is not registered (unit tests), so a missing registration never widens access:
///     with no list configured nobody is an operator identity.
/// </remarks>
public sealed class OperatorHubIdentityGuard
{
    private readonly Func<OperatorHubIdentityOptions> _options;
    private readonly string? _systemTenantId;

    /// <summary>
    ///     DI constructor.
    /// </summary>
    internal OperatorHubIdentityGuard(IOptionsMonitor<OperatorHubIdentityOptions> options,
        IOptions<OctoSystemConfiguration> systemConfiguration)
        : this(() => options.CurrentValue, systemConfiguration.Value.SystemTenantId)
    {
    }

    /// <summary>
    ///     Constructor for tests and the fallback of <see cref="FromServices" />.
    /// </summary>
    internal OperatorHubIdentityGuard(Func<OperatorHubIdentityOptions> options, string? systemTenantId)
    {
        _options = options;
        _systemTenantId = string.IsNullOrWhiteSpace(systemTenantId) ? null : systemTenantId.Trim();
    }

    /// <summary>
    ///     Whether <see cref="OperatorHubIdentityOptions.Mode" /> is <see cref="OperatorHubIdentityMode.Enforce" />.
    /// </summary>
    public bool IsEnforcing => _options().Mode == OperatorHubIdentityMode.Enforce;

    /// <summary>
    ///     The registered guard, or one built from the bound options.
    /// </summary>
    public static OperatorHubIdentityGuard FromServices(IServiceProvider serviceProvider)
    {
        var registered = serviceProvider.GetService<OperatorHubIdentityGuard>();
        if (registered != null)
        {
            return registered;
        }

        var options = serviceProvider.GetService<IOptionsMonitor<OperatorHubIdentityOptions>>();
        var system = serviceProvider.GetService<IOptions<OctoSystemConfiguration>>();
        return new OperatorHubIdentityGuard(() => options?.CurrentValue ?? new OperatorHubIdentityOptions(),
            system?.Value.SystemTenantId);
    }

    /// <summary>
    ///     Resolves the operator identity of <paramref name="user" />.
    /// </summary>
    public OperatorIdentity Resolve(ClaimsPrincipal? user)
    {
        if (user?.Identity is not { IsAuthenticated: true })
        {
            return new OperatorIdentity(OperatorIdentityKind.None, null, "unauthenticated");
        }

        // AB#10592: every line naming this identity names the caller by kind, client_id, tenant and roles, never the sub.
        return ResolveAuthenticated(user) with { Caller = HubConnectionPrincipal.DescribeCaller(user) };
    }

    private OperatorIdentity ResolveAuthenticated(ClaimsPrincipal user)
    {
        var clientId = user.FindFirst(HubConnectionPrincipal.ClientIdClaimType)?.Value;

        if (!TenantRoleAuthorizationHandler.HasFullAccessScope(user))
        {
            return new OperatorIdentity(OperatorIdentityKind.None, clientId, "missing_scope");
        }

        if (!HubConnectionPrincipal.IsServiceToken(user))
        {
            return new OperatorIdentity(OperatorIdentityKind.None, clientId, "user_token");
        }

        if (!IsSystemTenant(user))
        {
            return new OperatorIdentity(OperatorIdentityKind.None, clientId, "not_system_tenant");
        }

        if (string.IsNullOrWhiteSpace(clientId))
        {
            return new OperatorIdentity(OperatorIdentityKind.None, clientId, "no_client_id");
        }

        var options = _options();
        var isCentral = options.CentralClientIds.Any(c => string.Equals(c?.Trim(), clientId, StringComparison.Ordinal));
        var isEdge = options.EdgeOperators.Any(e => string.Equals(e.ClientId?.Trim(), clientId, StringComparison.Ordinal));

        return (isCentral, isEdge) switch
        {
            // A client listed as both would get the union of both bindings; a configuration error, so neither.
            (true, true) => new OperatorIdentity(OperatorIdentityKind.None, clientId, "ambiguous_client"),
            (true, false) => new OperatorIdentity(OperatorIdentityKind.Central, clientId, null),
            (false, true) => new OperatorIdentity(OperatorIdentityKind.Edge, clientId, null),
            _ => new OperatorIdentity(OperatorIdentityKind.None, clientId, "client_not_listed")
        };
    }

    /// <summary>
    ///     Whether the token was issued for the system tenant.
    /// </summary>
    public bool IsSystemTenant(ClaimsPrincipal user)
    {
        var tokenTenant = user.FindFirst(HubConnectionPrincipal.TenantIdClaimType)?.Value?.Trim();
        return _systemTenantId != null && !string.IsNullOrEmpty(tokenTenant) &&
               string.Equals(tokenTenant, _systemTenantId, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Whether <paramref name="identity" /> may register the deployment site.
    /// </summary>
    /// <param name="identity">The connection's identity.</param>
    /// <param name="tenantId">Tenant of the site, as the operator sent it.</param>
    /// <param name="deploymentSiteRtId">Runtime id of the site, as the operator sent it.</param>
    /// <param name="environment">The site's environment when it was read, otherwise <c>null</c>.</param>
    /// <param name="refusal">Why not, for the log and the error event.</param>
    public bool MayRegister(OperatorIdentity identity, string tenantId, string deploymentSiteRtId,
        RtEnvironmentEnum? environment, out string refusal)
    {
        switch (identity.Kind)
        {
            case OperatorIdentityKind.Central:
                if (environment is { } env && env != RtEnvironmentEnum.Cloud)
                {
                    refusal = "a central operator identity may register only Cloud deployment sites";
                    return false;
                }

                refusal = string.Empty;
                return true;

            case OperatorIdentityKind.Edge:
                if (environment == RtEnvironmentEnum.Cloud)
                {
                    refusal = "an edge operator identity may not register a Cloud deployment site";
                    return false;
                }

                if (!EdgeMayOwn(identity.ClientId, tenantId, deploymentSiteRtId))
                {
                    refusal = "the deployment site is not in the binding list of this edge operator identity";
                    return false;
                }

                refusal = string.Empty;
                return true;

            default:
                refusal = $"the connection is not an operator identity (reason {identity.Refusal})";
                return false;
        }
    }

    /// <summary>
    ///     AB#10133: whether the edge operator <paramref name="clientId" /> has a site of <paramref name="tenantId" /> in
    ///     its binding list (it receives that tenant's pre-update broadcast).
    /// </summary>
    public bool EdgeIsBoundToTenant(string? clientId, string tenantId)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return false;
        }

        return _options().EdgeOperators
            .Where(e => string.Equals(e.ClientId?.Trim(), clientId, StringComparison.Ordinal))
            .SelectMany(e => e.Sites)
            .Any(s => string.Equals(s.TenantId?.Trim(), tenantId?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Whether the edge operator <paramref name="clientId" /> has the site in its binding list.
    /// </summary>
    public bool EdgeMayOwn(string? clientId, string tenantId, string deploymentSiteRtId)
    {
        if (string.IsNullOrEmpty(clientId))
        {
            return false;
        }

        return _options().EdgeOperators
            .Where(e => string.Equals(e.ClientId?.Trim(), clientId, StringComparison.Ordinal))
            .SelectMany(e => e.Sites)
            .Any(s => string.Equals(s.TenantId?.Trim(), tenantId?.Trim(), StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(s.DeploymentSiteRtId?.Trim(), deploymentSiteRtId?.Trim(),
                          StringComparison.OrdinalIgnoreCase));
    }
}
