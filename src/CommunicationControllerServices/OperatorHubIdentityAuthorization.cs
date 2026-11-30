using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Microsoft.Extensions.Options;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices;

/// <summary>
///     Registration of the operator identity check of <c>/operatorHub</c> and of the system diagnostics policy
///     (AB#10133); both staged by <see cref="OperatorHubIdentityOptions.Mode" />.
/// </summary>
public static class OperatorHubIdentityAuthorization
{
    /// <summary>
    ///     The system-tenant role a caller of <see cref="Constants.SystemDiagnosticsPolicy" /> needs: the same rule the
    ///     identity service applies to its own service-wide operations (log level, AB#5859).
    /// </summary>
    public const string DiagnosticsRole = CommonConstants.TenantManagementRole;

    /// <summary>
    ///     Registers <see cref="Constants.SystemDiagnosticsPolicy" />.
    /// </summary>
    public static AuthorizationOptions AddSystemDiagnosticsPolicy(this AuthorizationOptions options)
    {
        options.AddPolicy(Constants.SystemDiagnosticsPolicy,
            policy => policy.AddRequirements(new SystemDiagnosticsRequirement()));
        return options;
    }

    /// <summary>
    ///     Binds <see cref="OperatorHubIdentityOptions" /> and registers the identity guard and the handler of
    ///     <see cref="SystemDiagnosticsRequirement" />. Without the handler the requirement fails every call (fail closed).
    /// </summary>
    public static IServiceCollection AddOperatorHubIdentity(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<OperatorHubIdentityOptions>(
            configuration.GetSection(OperatorHubIdentityOptions.SectionName));
        services.TryAddSingleton(sp => new OperatorHubIdentityGuard(
            sp.GetRequiredService<IOptionsMonitor<OperatorHubIdentityOptions>>(),
            sp.GetRequiredService<IOptions<OctoSystemConfiguration>>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, SystemDiagnosticsHandler>());
        return services;
    }
}

/// <summary>
///     Requires scope <c>octo_api</c>, a token of the system tenant and the role
///     <see cref="OperatorHubIdentityAuthorization.DiagnosticsRole" />; the tenant and role half is staged by
///     <see cref="OperatorHubIdentityOptions.Mode" />.
/// </summary>
public sealed record SystemDiagnosticsRequirement : IAuthorizationRequirement;

/// <summary>
///     Evaluates <see cref="SystemDiagnosticsRequirement" />.
/// </summary>
internal sealed class SystemDiagnosticsHandler(OperatorHubIdentityGuard identityGuard)
    : AuthorizationHandler<SystemDiagnosticsRequirement>
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <inheritdoc />
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        SystemDiagnosticsRequirement requirement)
    {
        // The scope half is what SystemCommunicationApiPolicy required before; it is never relaxed.
        if (!TenantRoleAuthorizationHandler.HasFullAccessScope(context.User))
        {
            context.Fail();
            return Task.CompletedTask;
        }

        if (identityGuard.IsSystemTenant(context.User) &&
            context.User.HasRole(OperatorHubIdentityAuthorization.DiagnosticsRole))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        var caller = CommunicationWriteRoleHandler.Describe(context.User, context.Resource);
        if (identityGuard.IsEnforcing)
        {
            Logger.Warn(
                "Refused a system diagnostics call without {Role} in the system tenant: {Caller}",
                OperatorHubIdentityAuthorization.DiagnosticsRole, caller);
            context.Fail();
            return Task.CompletedTask;
        }

        // LogOnly: part of the inventory OperatorHubIdentity:Mode=Enforce is armed from.
        Logger.Warn(
            "System diagnostics call without {Role} in the system tenant would be refused when " +
            "OperatorHubIdentity:Mode is Enforce: {Caller}", OperatorHubIdentityAuthorization.DiagnosticsRole, caller);
        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
