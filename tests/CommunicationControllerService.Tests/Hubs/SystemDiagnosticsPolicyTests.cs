using System.Runtime.CompilerServices;
using System.Security.Claims;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using static Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs.OperatorHubIdentityFilterTests;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs;

/// <summary>
///     AB#10133 abuse case 13 — the system diagnostics route changes the process-wide log level. Under the scope-only
///     <c>SystemCommunicationApiPolicy</c> any tenant client with <c>octo_api</c> could call it. It now needs a token of
///     the system tenant with <c>TenantManagement</c> (the rule the identity service applies to its own log level,
///     AB#5859), staged by <c>OperatorHubIdentity:Mode</c>.
/// </summary>
internal class SystemDiagnosticsPolicyTests
{
    private static async Task<bool> AuthorizeAsync(OperatorHubIdentityMode mode, ClaimsPrincipal user)
    {
        var options = IdentityOptions(mode);
        await using var provider = new ServiceCollection()
            .AddLogging()
            .AddAuthorization(o => o.AddCommunicationAuthorizationPolicies())
            .AddSingleton(new OperatorHubIdentityGuard(() => options, SystemTenant))
            .AddSingleton<IAuthorizationHandler, SystemDiagnosticsHandler>()
            .BuildServiceProvider();

        var result = await provider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(user, null, Constants.SystemDiagnosticsPolicy);
        return result.Succeeded;
    }

    private static ClaimsPrincipal User(string tenantId, params string[] roles)
    {
        var user = ServiceToken(tenantId, "octo-cli", roles);
        ((ClaimsIdentity)user.Identity!).AddClaim(new Claim("sub", "admin-user"));
        return user;
    }

    [Test]
    public async Task TenantClient_IsRefused_WhenEnforcing()
    {
        await Assert.That(await AuthorizeAsync(OperatorHubIdentityMode.Enforce,
            ServiceToken("ab10096t", "ab10096-commmgmt", "TenantManagement"))).IsFalse();
    }

    /// <summary>Odin's addition: a roleless client of the system tenant may not change log levels either.</summary>
    [Test]
    public async Task RolelessSystemTenantClient_IsRefused_WhenEnforcing()
    {
        await Assert.That(await AuthorizeAsync(OperatorHubIdentityMode.Enforce,
            ServiceToken(SystemTenant, "some-system-client"))).IsFalse();
    }

    /// <summary>The central operator identity is no administrator: no role, no diagnostics.</summary>
    [Test]
    public async Task OperatorIdentityWithoutRole_IsRefused_WhenEnforcing()
    {
        await Assert.That(await AuthorizeAsync(OperatorHubIdentityMode.Enforce,
            ServiceToken(SystemTenant, CentralClient))).IsFalse();
    }

    /// <summary>octo-cli <c>ReconfigureLogLevel</c> as the system administrator keeps working.</summary>
    [Test]
    public async Task SystemTenantAdministrator_IsAllowed_WhenEnforcing()
    {
        await Assert.That(await AuthorizeAsync(OperatorHubIdentityMode.Enforce,
            User(SystemTenant, "TenantManagement"))).IsTrue();
    }

    [Test]
    public async Task TenantClient_IsAllowed_InLogOnly()
    {
        await Assert.That(await AuthorizeAsync(OperatorHubIdentityMode.LogOnly,
            ServiceToken("ab10096t", "ab10096-roleless"))).IsTrue();
    }

    /// <summary>The scope half of the old policy is never relaxed, in either mode.</summary>
    [Test]
    [Arguments(OperatorHubIdentityMode.LogOnly)]
    [Arguments(OperatorHubIdentityMode.Enforce)]
    public async Task WithoutTheFullAccessScope_IsRefused_InEveryMode(OperatorHubIdentityMode mode)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("scope", "octo_api.read_only"), new Claim("tenant_id", SystemTenant),
            new Claim("role", "TenantManagement")
        ], "Bearer"));

        await Assert.That(await AuthorizeAsync(mode, user)).IsFalse();
    }

    /// <summary>The route uses the new policy; pinned at the source, like the other wiring tests.</summary>
    [Test]
    public async Task DiagnosticsController_UsesTheDiagnosticsPolicy_AndProgramRegistersTheIdentityCheck()
    {
        var controller = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "src",
            "CommunicationControllerServices", "SystemApi", "v1", "Controllers", "DiagnosticsController.cs"));
        var program = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "src",
            "CommunicationControllerServices", "Program.cs"));

        await Assert.That(controller).Contains("[Authorize(Constants.SystemDiagnosticsPolicy)]");
        await Assert.That(controller).DoesNotContain("[Authorize(Constants.SystemCommunicationApiPolicy)]");
        await Assert.That(program).Contains("builder.Services.AddOperatorHubIdentity(builder.Configuration);");
    }

    private static string RepositoryRoot([CallerFilePath] string sourceFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", ".."));
}
