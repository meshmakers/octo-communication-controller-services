using System.Security.Claims;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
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
///     The authorization of the tenant write surface: <see cref="Constants.TenantCommunicationApiReadWritePolicy" /> requires
///     the full-access scope <c>octo_api</c> and, staged by <see cref="CommunicationWriteAuthorizationOptions.Mode" />, one of
///     the tenant roles in <see cref="WriterRoles" />.
/// </summary>
/// <remarks>
///     <para>
///         Invariant: a principal without <c>CommunicationManagement</c> or <c>TenantManagement</c> in the tenant cannot
///         call a write endpoint of the tenant API, and cannot connect to <c>/{tenantId}/adapterHub</c> or
///         <c>/adapterPoolHub</c> once both the hub's own gate and this mode enforce (both hubs evaluate this policy).
///         "In the tenant" relies on the tenant gate (<c>UseOctoTenantAuthorization()</c>) binding the token tenant to
///         the route tenant: the role check reads the token's roles only, like the central tenant role policy. The two CD
///         endpoints <c>PATCH Workload/{id}/chart-version</c> and <c>POST DeploymentSite/workloads/deploy</c> carry
///         <see cref="Constants.TenantCommunicationWorkloadDeployPolicy" /> instead: the same scope and staging, and
///         additionally the narrow CD role <c>WorkloadDeployment</c>, the role their methods
///         <c>DeployableWorkload.SetChartVersion-1</c> / <c>Deploy-1</c> accept since System.Communication 4.26.0. No other
///         endpoint and no hub admits that role. Read
///         endpoints keep
///         <see cref="Constants.TenantCommunicationApiReadOnlyPolicy" />; <c>/operatorHub</c> keeps
///         <see cref="Constants.SystemCommunicationApiPolicy" /> plus the operator identity check of AB#10133
///         (<see cref="OperatorHubIdentityOptions" />).
///     </para>
///     <para>
///         The roles are an any-of set, which the central <c>AddTenantRolePolicy</c> (one role) cannot express, so the
///         requirement lives here. Its refusal reuses the central <c>403</c> reason body: the result handler registered by
///         <c>AddOctoTenantRoleAuthorization()</c> writes the reason of a failure whose handler is a
///         <see cref="TenantRoleAuthorizationHandler" />, so the reason is attributed to one.
///     </para>
/// </remarks>
public static class CommunicationWriteAuthorization
{
    /// <summary>
    ///     Stable error code of a refusal for a missing writer role, carried as <c>code</c> in the <c>403</c> body.
    /// </summary>
    public const string RoleRequiredErrorCode = "CommunicationManagementRequired";

    /// <summary>
    ///     The tenant roles that may call the write surface; any one of them suffices.
    /// </summary>
    public static readonly IReadOnlyList<string> WriterRoles =
        [CommonConstants.CommunicationManagementRole, CommonConstants.TenantManagementRole];

    /// <summary>
    ///     The tenant roles that may call the two CD endpoints (set a workload's chart version, deploy a workload): the
    ///     <see cref="WriterRoles" /> plus the narrow CD role <c>WorkloadDeployment</c>; any one of them suffices.
    /// </summary>
    public static readonly IReadOnlyList<string> WorkloadDeployRoles =
    [
        CommonConstants.CommunicationManagementRole, CommonConstants.TenantManagementRole,
        CommonConstants.WorkloadDeploymentRole
    ];

    /// <summary>
    ///     Registers every policy of the service, as the host does: the capability toggle (scope plus
    ///     <c>TenantManagement</c>), <see cref="Constants.SystemCommunicationApiPolicy" /> (scope only; the operator hub),
    ///     <see cref="Constants.TenantCommunicationApiReadWritePolicy" /> (scope plus a writer role, staged),
    ///     <see cref="Constants.TenantCommunicationWorkloadDeployPolicy" /> (scope plus a writer or the CD role, staged) and
    ///     <see cref="Constants.TenantCommunicationApiReadOnlyPolicy" /> (either scope) and
    ///     <see cref="Constants.SystemDiagnosticsPolicy" /> (system tenant and <c>TenantManagement</c>, staged, AB#10133).
    /// </summary>
    public static AuthorizationOptions AddCommunicationAuthorizationPolicies(this AuthorizationOptions options)
    {
        options.AddCapabilityTogglePolicy();
        options.AddPolicy(Constants.SystemCommunicationApiPolicy,
            policy => policy.RequireClaim(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess));
        options.AddCommunicationWritePolicy();
        options.AddSystemDiagnosticsPolicy();
        options.AddPolicy(Constants.TenantCommunicationApiReadOnlyPolicy,
            policy => policy.RequireClaim(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess,
                CommonConstants.OctoApiReadOnly));
        return options;
    }

    /// <summary>
    ///     Registers <see cref="Constants.TenantCommunicationApiReadWritePolicy" /> and
    ///     <see cref="Constants.TenantCommunicationWorkloadDeployPolicy" /> with the staged role requirement.
    /// </summary>
    public static AuthorizationOptions AddCommunicationWritePolicy(this AuthorizationOptions options)
    {
        options.AddPolicy(Constants.TenantCommunicationApiReadWritePolicy,
            policy => policy.AddRequirements(CommunicationWriteRoleRequirement.Writer));
        options.AddPolicy(Constants.TenantCommunicationWorkloadDeployPolicy,
            policy => policy.AddRequirements(CommunicationWriteRoleRequirement.WorkloadDeploy));
        return options;
    }

    /// <summary>
    ///     Registers the handler of the requirement and binds <see cref="CommunicationWriteAuthorizationOptions" />. Without
    ///     the handler the requirement fails every call (fail closed).
    /// </summary>
    public static IServiceCollection AddCommunicationWriteAuthorization(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<CommunicationWriteAuthorizationOptions>(
            configuration.GetSection(CommunicationWriteAuthorizationOptions.SectionName));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, CommunicationWriteRoleHandler>());
        return services;
    }

    /// <summary>
    ///     Whether the principal carries one of <see cref="WriterRoles" /> (either role claim spelling).
    /// </summary>
    public static bool HasWriterRole(ClaimsPrincipal principal)
    {
        return WriterRoles.Any(principal.HasRole);
    }
}

/// <summary>
///     Requires the full-access scope and one of <see cref="Roles" />; the role half is staged by
///     <see cref="CommunicationWriteAuthorizationOptions.Mode" />.
/// </summary>
public sealed class CommunicationWriteRoleRequirement : IAuthorizationRequirement
{
    /// <summary>The requirement of the write surface: one of <see cref="CommunicationWriteAuthorization.WriterRoles" />.</summary>
    public static readonly CommunicationWriteRoleRequirement Writer = new(CommunicationWriteAuthorization.WriterRoles);

    /// <summary>
    ///     The requirement of the two CD endpoints: one of <see cref="CommunicationWriteAuthorization.WorkloadDeployRoles" />.
    /// </summary>
    public static readonly CommunicationWriteRoleRequirement WorkloadDeploy =
        new(CommunicationWriteAuthorization.WorkloadDeployRoles);

    private CommunicationWriteRoleRequirement(IReadOnlyList<string> roles)
    {
        Roles = roles;
        MissingRoleMessage = "Access is denied: this operation requires one of the roles " +
                             string.Join(", ", roles.Select(r => "'" + r + "'")) + " in the tenant. " +
                             "The token carries none of them; ask a tenant administrator to grant one.";
    }

    /// <summary>The tenant roles of which the caller must hold one (any-of).</summary>
    public IReadOnlyList<string> Roles { get; }

    /// <summary>The text of the <c>403</c> for a missing role; names the roles, never the caller.</summary>
    public string MissingRoleMessage { get; }

    /// <summary>Whether the principal carries one of <see cref="Roles" /> (either role claim spelling).</summary>
    public bool IsSatisfiedBy(ClaimsPrincipal principal) => Roles.Any(principal.HasRole);
}

/// <summary>
///     Evaluates <see cref="CommunicationWriteRoleRequirement" />.
/// </summary>
internal sealed class CommunicationWriteRoleHandler(IOptionsMonitor<CommunicationWriteAuthorizationOptions> options)
    : AuthorizationHandler<CommunicationWriteRoleRequirement>
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    // The handler the central 403 writer recognises (see the remarks on CommunicationWriteAuthorization).
    private static readonly TenantRoleAuthorizationHandler ReasonHandler = new();

    /// <inheritdoc />
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        CommunicationWriteRoleRequirement requirement)
    {
        if (!TenantRoleAuthorizationHandler.HasFullAccessScope(context.User))
        {
            context.Fail(new TenantRoleAuthorizationFailureReason(ReasonHandler,
                $"Access is denied: this operation requires the scope '{CommonConstants.OctoApiFullAccess}'. " +
                "The token was issued without it; request a token with full API access.", null));
            return Task.CompletedTask;
        }

        if (requirement.IsSatisfiedBy(context.User))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        var caller = Describe(context.User, context.Resource);
        if (options.CurrentValue.Mode == CommunicationWriteAuthorizationMode.Enforce)
        {
            Logger.Warn("Refused a communication write call without a writer role: {Caller}", caller);
            context.Fail(new TenantRoleAuthorizationFailureReason(ReasonHandler, requirement.MissingRoleMessage,
                CommunicationWriteAuthorization.RoleRequiredErrorCode));
            return Task.CompletedTask;
        }

        // LogOnly: this line is the caller inventory a cluster is armed from.
        Logger.Warn(
            "Communication write call without a writer role would be refused when " +
            "CommunicationWriteAuthorization:Mode is Enforce: {Caller}", caller);
        context.Succeed(requirement);
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Caller description for the log: principal kind, <c>client_id</c>, token tenant, roles and the request method
    ///     and path (REST or hub connection). Never the token, a request header or body, and never the <c>sub</c> (a
    ///     user's subject id; a service caller is named by its <c>client_id</c>). Caller-controlled values are sanitized.
    /// </summary>
    internal static string Describe(ClaimsPrincipal user, object? resource)
    {
        var kind = HubConnectionPrincipal.IsServiceToken(user) ? "service" : "user";
        var clientId = HubConnectionPrincipal.Sanitize(user.FindFirst(HubConnectionPrincipal.ClientIdClaimType)?.Value);
        var tenant = HubConnectionPrincipal.Sanitize(user.FindFirst(HubConnectionPrincipal.TenantIdClaimType)?.Value);
        var roles = user.RoleValues();
        var rolesText = roles.Length == 0 ? "<none>" : HubConnectionPrincipal.Sanitize(string.Join(',', roles));
        var target = resource switch
        {
            HttpContext http => $"{http.Request.Method} {HubConnectionPrincipal.Sanitize(http.Request.Path.Value)}",
            _ => "no request context"
        };

        return $"{kind} token, client_id '{clientId}', token tenant '{tenant}', roles '{rolesText}', {target}";
    }
}
