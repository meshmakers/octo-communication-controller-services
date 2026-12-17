using System.Security.Claims;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices;

/// <summary>
///     The authorization of the tenant read surface: <see cref="Constants.TenantCommunicationApiReadOnlyPolicy" /> requires
///     the scope <c>octo_api</c> or <c>octo_api.read_only</c> and, staged by
///     <see cref="CommunicationReadAuthorizationOptions.Mode" />, one of the tenant roles in <see cref="ReaderRoles" />.
/// </summary>
/// <remarks>
///     <para>
///         Invariant: once the mode is <c>Enforce</c>, a principal that holds none of <see cref="ReaderRoles" /> in the
///         tenant reads nothing through a read endpoint of the tenant API (deployment sites, adapters, pipelines, data
///         flows, workloads, service accounts, signal channels and the other actions under the read-only policy). "In
///         the tenant" relies on the tenant gate binding the token tenant to the route tenant, as for the write check.
///     </para>
///     <para>
///         The scope half is not staged: a token without either API scope is refused in every mode, as before. The role
///         half is: <c>AuditOnly</c> (default) lets the call pass and logs it, <c>Enforce</c> refuses it, <c>Off</c>
///         skips the check. The refusal reuses the central <c>403</c> reason body like the write check.
///     </para>
/// </remarks>
public static class CommunicationReadAuthorization
{
    /// <summary>
    ///     Stable error code of a refusal for a missing reader role, carried as <c>code</c> in the <c>403</c> body.
    /// </summary>
    public const string RoleRequiredErrorCode = "CommunicationReaderRoleRequired";

    /// <summary>
    ///     The well-known read-only tenant role (seeded by System.Identity.Bootstrap). It grants no write right anywhere.
    /// </summary>
    public const string TenantReaderRole = "TenantReader";

    /// <summary>
    ///     The tenant roles that may call the read surface; any one of them suffices. The writer roles, the developers,
    ///     the narrow CD role (the CD reads the deployment sites and workloads it deploys to) and the read-only role.
    /// </summary>
    public static readonly IReadOnlyList<string> ReaderRoles =
    [
        CommonConstants.CommunicationManagementRole, CommonConstants.TenantManagementRole,
        CommonConstants.DevelopmentRole, CommonConstants.WorkloadDeploymentRole, TenantReaderRole
    ];

    /// <summary>
    ///     Registers <see cref="Constants.TenantCommunicationApiReadOnlyPolicy" /> with the staged reader requirement.
    /// </summary>
    public static AuthorizationOptions AddCommunicationReadPolicy(this AuthorizationOptions options)
    {
        options.AddPolicy(Constants.TenantCommunicationApiReadOnlyPolicy,
            policy => policy.AddRequirements(CommunicationReadRoleRequirement.Reader));
        return options;
    }

    /// <summary>
    ///     The start error for a mode that is not one of the three names: a typo such as <c>Enforced</c> must stop the
    ///     service, never leave the gate silently in another mode.
    /// </summary>
    internal const string InvalidModeMessage =
        "CommunicationReadAuthorization:Mode (OCTO_COMMUNICATIONREADAUTHORIZATION__MODE) must be AuditOnly, Enforce or " +
        "Off; leave it unset for AuditOnly";

    /// <summary>
    ///     Registers the handler of the reader requirement and binds <see cref="CommunicationReadAuthorizationOptions" />,
    ///     validated at start: any mode text other than the three names (numbers included) stops the host with
    ///     <see cref="InvalidModeMessage" />. Without the handler the requirement fails every call (fail closed).
    /// </summary>
    public static IServiceCollection AddCommunicationReadAuthorization(this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(CommunicationReadAuthorizationOptions.SectionName);
        services.AddOptions<CommunicationReadAuthorizationOptions>()
            .Configure(o =>
            {
                if (TryParseMode(section[nameof(CommunicationReadAuthorizationOptions.Mode)], out var mode))
                {
                    o.Mode = mode;
                }
            })
            .Validate(_ => TryParseMode(section[nameof(CommunicationReadAuthorizationOptions.Mode)], out var _),
                InvalidModeMessage)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, CommunicationReadRoleHandler>());
        return services;
    }

    /// <summary>
    ///     A missing or blank value is <see cref="CommunicationReadAuthorizationMode.AuditOnly" />; otherwise only the names
    ///     AuditOnly, Enforce and Off (any case, surrounding blanks) parse. Numbers and every other text do not.
    /// </summary>
    internal static bool TryParseMode(string? raw, out CommunicationReadAuthorizationMode mode)
    {
        mode = CommunicationReadAuthorizationMode.AuditOnly;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var text = raw.Trim();
        foreach (var name in Enum.GetNames<CommunicationReadAuthorizationMode>())
        {
            if (text.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                mode = Enum.Parse<CommunicationReadAuthorizationMode>(name);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether the principal carries <c>octo_api</c> or <c>octo_api.read_only</c>.
    /// </summary>
    internal static bool HasReadScope(ClaimsPrincipal principal) =>
        principal.HasClaim(c => c.Type == InfrastructureCommon.ClaimScope &&
                                (c.Value == CommonConstants.OctoApiFullAccess || c.Value == CommonConstants.OctoApiReadOnly));
}

/// <summary>
///     Requires one of the two API scopes and one of <see cref="Roles" />; the role half is staged by
///     <see cref="CommunicationReadAuthorizationOptions.Mode" />.
/// </summary>
public sealed class CommunicationReadRoleRequirement : IAuthorizationRequirement
{
    /// <summary>The requirement of the read surface: one of <see cref="CommunicationReadAuthorization.ReaderRoles" />.</summary>
    public static readonly CommunicationReadRoleRequirement Reader = new(CommunicationReadAuthorization.ReaderRoles);

    private CommunicationReadRoleRequirement(IReadOnlyList<string> roles)
    {
        Roles = roles;
        MissingRoleMessage = "Access is denied: reading this resource requires one of the roles " +
                             string.Join(", ", roles.Select(r => "'" + r + "'")) + " in the tenant. " +
                             "The token carries none of them; ask a tenant administrator to grant one, " +
                             $"for read-only access '{CommunicationReadAuthorization.TenantReaderRole}'.";
    }

    /// <summary>The tenant roles of which the caller must hold one (any-of).</summary>
    public IReadOnlyList<string> Roles { get; }

    /// <summary>The text of the <c>403</c> for a missing role; names the roles, never the caller.</summary>
    public string MissingRoleMessage { get; }

    /// <summary>Whether the principal carries one of <see cref="Roles" /> (either role claim spelling).</summary>
    public bool IsSatisfiedBy(ClaimsPrincipal principal) => Roles.Any(principal.HasRole);
}

/// <summary>
///     Evaluates <see cref="CommunicationReadRoleRequirement" />.
/// </summary>
internal sealed class CommunicationReadRoleHandler(IOptionsMonitor<CommunicationReadAuthorizationOptions> options)
    : AuthorizationHandler<CommunicationReadRoleRequirement>
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    // The handler the central 403 writer recognises (see the remarks on CommunicationWriteAuthorization).
    private static readonly TenantRoleAuthorizationHandler ReasonHandler = new();

    /// <inheritdoc />
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        CommunicationReadRoleRequirement requirement)
    {
        if (!CommunicationReadAuthorization.HasReadScope(context.User))
        {
            context.Fail(new TenantRoleAuthorizationFailureReason(ReasonHandler,
                $"Access is denied: this operation requires the scope '{CommonConstants.OctoApiFullAccess}' or " +
                $"'{CommonConstants.OctoApiReadOnly}'. The token was issued without either.", null));
            return Task.CompletedTask;
        }

        var mode = options.CurrentValue.Mode;
        if (mode == CommunicationReadAuthorizationMode.Off || requirement.IsSatisfiedBy(context.User))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        // Same caller description as the write check: kind, client_id, token tenant, roles, method and path; never the
        // sub, a token or a header.
        var caller = CommunicationWriteRoleHandler.Describe(context.User, context.Resource);
        // Fail closed: only AuditOnly lets a role-less reader pass; Enforce and any value outside the enum refuse.
        if (mode != CommunicationReadAuthorizationMode.AuditOnly)
        {
            Logger.Warn("Refused a communication read call without a reader role: {Caller}", caller);
            context.Fail(new TenantRoleAuthorizationFailureReason(ReasonHandler, requirement.MissingRoleMessage,
                CommunicationReadAuthorization.RoleRequiredErrorCode));
            return Task.CompletedTask;
        }

        // AuditOnly: this line is the survey of role-less readers a cluster is armed from.
        Logger.Warn(
            "Communication read call without a reader role would be refused when " +
            "CommunicationReadAuthorization:Mode is Enforce: {Caller}", caller);
        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
