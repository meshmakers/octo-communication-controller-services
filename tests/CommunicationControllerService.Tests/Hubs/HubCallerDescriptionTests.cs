using System.Security.Claims;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Services.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs;

/// <summary>
///     Every log line of the communication controller that names a hub caller (adapter, adapter pool and
///     operator hub filters, the operator identity) names token kind, <c>client_id</c>, token tenant and roles, and the
///     route; never the <c>sub</c>. Client id, tenant and role names go through the engine's shared rule
///     (<c>RtLoggableCaller</c>), so a role name or client id cannot start a second line, forge a field or flood the line.
/// </summary>
internal class HubCallerDescriptionTests
{
    private const string UserSub = "5b1e8c2a-user-subject-0815";
    private const string Connection = "conn-10592";

    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), JwtBearerDefaults.AuthenticationScheme));

    [Test]
    public async Task UserToken_HubConnection_NamesKindClientTenantAndRoles_NeverTheSub()
    {
        var user = Principal(("sub", UserSub), (ClaimTypes.NameIdentifier, UserSub), ("client_id", "octo-studio"),
            ("tenant_id", "acme"), ("role", "CommunicationManagement"),
            (InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess));

        var text = HubConnectionPrincipal.Describe(user, Connection);

        await Assert.That(text).Contains($"connection '{Connection}'");
        await Assert.That(text).Contains("user token");
        await Assert.That(text).Contains("client_id 'octo-studio'");
        await Assert.That(text).Contains("token tenant 'acme'");
        await Assert.That(text).Contains("roles 'CommunicationManagement'");
        await Assert.That(text).DoesNotContain(UserSub);
        await Assert.That(text).DoesNotContain("sub '");
    }

    [Test]
    public async Task ServiceToken_HubConnection_NamesItsClientId()
    {
        var text = HubConnectionPrincipal.Describe(Principal(("client_id", "adapter-acme"), ("tenant_id", "acme")),
            Connection);

        await Assert.That(text).Contains("service token, client_id 'adapter-acme', token tenant 'acme', roles 'none'");
    }

    [Test]
    public async Task ForgedClientIdAndRoleNames_CannotBreakOrForgeTheLine()
    {
        var user = Principal(("client_id", "evil'\nRefused an adapter connection: client_id 'admin"),
            ("tenant_id", "acme\u2028x"), ("role", "Reader\r\nforged"), ("role", "R\u202Etl"),
            (InfrastructureCommon.ClaimScope, "octo_api\nforged"));

        var text = HubConnectionPrincipal.Describe(user, Connection);

        await Assert.That(text).DoesNotContain("\n");
        await Assert.That(text).DoesNotContain("\r");
        await Assert.That(text).DoesNotContain("\u2028");
        await Assert.That(text).DoesNotContain("\u202E");
        await Assert.That(text).DoesNotContain("client_id 'admin'");
        await Assert.That(text).Contains("client_id 'none'");
        await Assert.That(text).Contains("roles 'R_tl, Reader__forged'");
    }

    [Test]
    public async Task OversizedClientIdAndManyRoles_AreBounded()
    {
        var claims = new List<(string, string)> { ("client_id", new string('c', 5000)) };
        claims.AddRange(Enumerable.Range(0, 300).Select(i => ("role", $"Role{i:D3}")));

        var text = HubConnectionPrincipal.Describe(Principal(claims.ToArray()), Connection);

        await Assert.That(text.Length).IsLessThan(1200);
        await Assert.That(text).Contains("+280 more");
        await Assert.That(text).Contains("client_id 'none'");
    }

    [Test]
    public async Task AmbiguousOrCaseVariantClientId_IsNamedNone()
    {
        var twoValues = HubConnectionPrincipal.Describe(
            Principal(("client_id", "real-client"), ("client_id", "injected-client")), Connection);
        var caseVariant = HubConnectionPrincipal.Describe(Principal(("Client_Id", "spoofed")), Connection);

        await Assert.That(twoValues).Contains("client_id 'none'");
        await Assert.That(caseVariant).Contains("client_id 'none'");
    }

    [Test]
    public async Task OperatorIdentity_NamesKindClientTenantRolesAndRoute_NeverTheSub()
    {
        var guard = new OperatorHubIdentityGuard(
            () => OperatorHubIdentityFilterTests.IdentityOptions(OperatorHubIdentityMode.Enforce),
            OperatorHubIdentityFilterTests.SystemTenant);

        var central = guard.Resolve(OperatorHubIdentityFilterTests.ServiceToken(
            OperatorHubIdentityFilterTests.SystemTenant, OperatorHubIdentityFilterTests.CentralClient));
        var person = guard.Resolve(Principal(("sub", UserSub), ("client_id", "octo-studio"),
            ("tenant_id", OperatorHubIdentityFilterTests.SystemTenant), ("role", "TenantManagement"),
            (InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess)));

        await Assert.That(central.Describe()).Contains(
            $"central operator identity (service token, client_id '{OperatorHubIdentityFilterTests.CentralClient}', " +
            $"token tenant '{OperatorHubIdentityFilterTests.SystemTenant}', roles 'none', route '/operatorHub')");
        await Assert.That(person.Describe()).Contains("user token, client_id 'octo-studio'");
        await Assert.That(person.Describe()).Contains("roles 'TenantManagement'");
        await Assert.That(person.Describe()).Contains("reason user_token");
        await Assert.That(person.Describe()).DoesNotContain(UserSub);
    }

    [Test]
    public async Task OperatorIdentity_Unauthenticated_NamesNoClient()
    {
        var guard = new OperatorHubIdentityGuard(
            () => OperatorHubIdentityFilterTests.IdentityOptions(OperatorHubIdentityMode.Enforce),
            OperatorHubIdentityFilterTests.SystemTenant);

        var text = guard.Resolve(new ClaimsPrincipal(new ClaimsIdentity())).Describe();

        await Assert.That(text).IsEqualTo("no operator identity (client_id 'none', route '/operatorHub', reason unauthenticated)");
    }
}
