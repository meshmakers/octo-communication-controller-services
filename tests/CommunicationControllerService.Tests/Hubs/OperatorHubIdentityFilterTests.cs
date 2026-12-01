using System.Security.Claims;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Services.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs;

/// <summary>
///     AB#10133 — the operator identity step of <c>/operatorHub</c>. Scope <c>octo_api</c> alone admitted every tenant
///     client, which could then claim another tenant's deployment site and receive its deploy commands with secrets.
///     One test per connection abuse case of the Bug (1, 2, 3, 8 and the regression 7), in both modes.
/// </summary>
internal class OperatorHubIdentityFilterTests
{
    private const string ConnectionId = "conn-operator-identity";
    internal const string SystemTenant = "octosystem";
    internal const string CentralClient = "octo-communication-operator";
    internal const string EdgeClient = "edge-0001-test-2";
    internal const string EdgeTenant = "energyiq";
    internal const string EdgeSiteRtId = "6addb8ec0c28d87762b0ad5e";

    private sealed class TestHub : Hub;

    internal static OperatorHubIdentityOptions IdentityOptions(OperatorHubIdentityMode mode) => new()
    {
        Mode = mode,
        CentralClientIds = [CentralClient],
        EdgeOperators =
        [
            new EdgeOperatorBindingOptions
            {
                ClientId = EdgeClient,
                Sites = [new EdgeOperatorSiteOptions { TenantId = EdgeTenant, DeploymentSiteRtId = EdgeSiteRtId }]
            }
        ]
    };

    private static ServiceProvider BuildServiceProvider(OperatorHubIdentityMode identityMode,
        OperatorHubAuthorizationMode scopeMode = OperatorHubAuthorizationMode.Enforce)
    {
        var options = IdentityOptions(identityMode);
        return new ServiceCollection()
            .AddLogging()
            .AddAuthorization(o => o.AddPolicy(Constants.SystemCommunicationApiPolicy, policy =>
                policy.RequireClaim(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess)))
            // The scope gate is Enforce on every cluster; the identity step has its own switch.
            .Configure<OperatorHubAuthorizationOptions>(o => o.Mode = scopeMode)
            .AddSingleton(new OperatorHubIdentityGuard(() => options, SystemTenant))
            .BuildServiceProvider();
    }

    private static (HubLifetimeContext Context, Dictionary<object, object?> Items) CreateContext(
        IServiceProvider serviceProvider, ClaimsPrincipal user)
    {
        var items = new Dictionary<object, object?>();
        var callerContext = Substitute.For<HubCallerContext>();
        callerContext.ConnectionId.Returns(ConnectionId);
        callerContext.User.Returns(user);
        callerContext.Items.Returns(items);
        callerContext.Features.Returns(new FeatureCollection());
        return (new HubLifetimeContext(callerContext, serviceProvider, new TestHub()), items);
    }

    internal static ClaimsPrincipal ServiceToken(string tenantId, string clientId, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess),
            new("client_id", clientId),
            new("tenant_id", tenantId)
        };
        claims.AddRange(roles.Select(r => new Claim("role", r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, JwtBearerDefaults.AuthenticationScheme));
    }

    private static async Task<(bool Connected, OperatorIdentity? Identity, Exception? Error)> ConnectAsync(
        OperatorHubIdentityMode mode, ClaimsPrincipal user)
    {
        await using var provider = BuildServiceProvider(mode);
        var (context, items) = CreateContext(provider, user);
        var connected = false;
        Exception? error = null;
        try
        {
            await new OperatorHubAuthorizationFilter().OnConnectedAsync(context, _ =>
            {
                connected = true;
                return Task.CompletedTask;
            });
        }
        catch (HubException e)
        {
            error = e;
        }

        return (connected, items.TryGetValue(OperatorIdentity.ItemKey, out var v) ? v as OperatorIdentity : null, error);
    }

    /// <summary>Abuse case 1: a roleless tenant client with scope octo_api.</summary>
    [Test]
    public async Task AbuseCase1_RolelessTenantClient_IsRefused_WhenEnforcing()
    {
        var (connected, identity, error) =
            await ConnectAsync(OperatorHubIdentityMode.Enforce, ServiceToken("ab10096t", "ab10096-roleless"));

        await Assert.That(connected).IsFalse();
        await Assert.That(error).IsNotNull();
        await Assert.That(identity!.Refusal).IsEqualTo("not_system_tenant");
        await Assert.That(HubConnectionRefusal.IsRefusal(error)).IsTrue();
    }

    /// <summary>Abuse case 1 in LogOnly: connected (no outcome changes), but marked as no operator identity.</summary>
    [Test]
    public async Task AbuseCase1_RolelessTenantClient_IsConnectedWithoutIdentity_InLogOnly()
    {
        var (connected, identity, _) =
            await ConnectAsync(OperatorHubIdentityMode.LogOnly, ServiceToken("ab10096t", "ab10096-roleless"));

        await Assert.That(connected).IsTrue();
        await Assert.That(identity!.Kind).IsEqualTo(OperatorIdentityKind.None);
    }

    /// <summary>Abuse case 2: a tenant role is no operator identity.</summary>
    [Test]
    [Arguments("CommunicationManagement")]
    [Arguments("TenantManagement")]
    public async Task AbuseCase2_TenantClientWithTenantRole_IsRefused_WhenEnforcing(string role)
    {
        var (connected, _, error) =
            await ConnectAsync(OperatorHubIdentityMode.Enforce, ServiceToken("ab10096t", "ab10096-commmgmt", role));

        await Assert.That(connected).IsFalse();
        await Assert.That(error).IsNotNull();
    }

    /// <summary>Abuse case 3: an interactive user token, even of the system tenant and with a listed client id.</summary>
    [Test]
    public async Task AbuseCase3_UserToken_IsRefused_WhenEnforcing()
    {
        var user = ServiceToken(SystemTenant, CentralClient, "TenantManagement");
        ((ClaimsIdentity)user.Identity!).AddClaim(new Claim("sub", "admin-user-id"));

        var (connected, identity, error) = await ConnectAsync(OperatorHubIdentityMode.Enforce, user);

        await Assert.That(connected).IsFalse();
        await Assert.That(error).IsNotNull();
        await Assert.That(identity!.Refusal).IsEqualTo("user_token");
    }

    /// <summary>
    ///     Abuse case 8: client ids are unique only per tenant; a tenant client named like the central operator is
    ///     still refused because its token is not of the system tenant.
    /// </summary>
    [Test]
    [Arguments(CentralClient)]
    [Arguments(EdgeClient)]
    public async Task AbuseCase8_ForeignTenantClientWithAnOperatorsClientId_IsRefused_WhenEnforcing(string clientId)
    {
        var (connected, identity, error) =
            await ConnectAsync(OperatorHubIdentityMode.Enforce, ServiceToken("ab10096t", clientId));

        await Assert.That(connected).IsFalse();
        await Assert.That(error).IsNotNull();
        await Assert.That(identity!.Refusal).IsEqualTo("not_system_tenant");
    }

    /// <summary>A system-tenant client that is not listed is no operator identity either.</summary>
    [Test]
    public async Task UnlistedSystemTenantClient_IsRefused_WhenEnforcing()
    {
        var (connected, identity, _) =
            await ConnectAsync(OperatorHubIdentityMode.Enforce, ServiceToken(SystemTenant, "octo-cli-automation"));

        await Assert.That(connected).IsFalse();
        await Assert.That(identity!.Refusal).IsEqualTo("client_not_listed");
    }

    /// <summary>Abuse case 7 (regression): the central and a configured edge operator still connect.</summary>
    [Test]
    [Arguments(CentralClient, OperatorIdentityKind.Central)]
    [Arguments(EdgeClient, OperatorIdentityKind.Edge)]
    public async Task AbuseCase7_ListedOperators_AreConnected_WhenEnforcing(string clientId, OperatorIdentityKind kind)
    {
        // The token tenant is compared case-insensitively.
        var (connected, identity, error) =
            await ConnectAsync(OperatorHubIdentityMode.Enforce, ServiceToken("OctoSystem", clientId));

        await Assert.That(error).IsNull();
        await Assert.That(connected).IsTrue();
        await Assert.That(identity!.Kind).IsEqualTo(kind);
    }

    /// <summary>
    ///     Kassandra round 1: the scope gate in LogOnly must not open the hub while the identity check enforces - an
    ///     anonymous or scope-less caller is no operator identity either.
    /// </summary>
    [Test]
    public async Task ScopeGateLogOnly_IdentityEnforce_RefusesAnonymousAndScopeless()
    {
        foreach (var user in new[]
                 {
                     new ClaimsPrincipal(new ClaimsIdentity()),
                     new ClaimsPrincipal(new ClaimsIdentity(
                         [new Claim(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiReadOnly),
                          new Claim("client_id", CentralClient), new Claim("tenant_id", SystemTenant)],
                         JwtBearerDefaults.AuthenticationScheme))
                 })
        {
            await using var provider = BuildServiceProvider(OperatorHubIdentityMode.Enforce,
                OperatorHubAuthorizationMode.LogOnly);
            var (context, _) = CreateContext(provider, user);
            var connected = false;

            await Assert.That(async () => await new OperatorHubAuthorizationFilter().OnConnectedAsync(context, _ =>
            {
                connected = true;
                return Task.CompletedTask;
            })).Throws<HubException>();
            await Assert.That(connected).IsFalse();
        }
    }

    /// <summary>A client listed as central and edge at once is a configuration error and gets neither binding.</summary>
    [Test]
    public async Task ClientListedTwice_IsNoOperatorIdentity()
    {
        var options = IdentityOptions(OperatorHubIdentityMode.Enforce);
        options.EdgeOperators.Add(new EdgeOperatorBindingOptions { ClientId = CentralClient });
        var guard = new OperatorHubIdentityGuard(() => options, SystemTenant);

        var identity = guard.Resolve(ServiceToken(SystemTenant, CentralClient));

        await Assert.That(identity.Kind).IsEqualTo(OperatorIdentityKind.None);
        await Assert.That(identity.Refusal).IsEqualTo("ambiguous_client");
    }

    /// <summary>Without a known system tenant nobody is an operator identity (fail closed).</summary>
    [Test]
    public async Task UnknownSystemTenant_MakesNobodyAnOperatorIdentity()
    {
        var options = IdentityOptions(OperatorHubIdentityMode.Enforce);
        var guard = new OperatorHubIdentityGuard(() => options, null);

        var identity = guard.Resolve(ServiceToken(SystemTenant, CentralClient));

        await Assert.That(identity.IsOperator).IsFalse();
    }

    /// <summary>An unbound section must arrive in LogOnly, never disconnect the fleet on the first deploy.</summary>
    [Test]
    public async Task DefaultMode_IsLogOnly()
    {
        await Assert.That(new OperatorHubIdentityOptions().Mode).IsEqualTo(OperatorHubIdentityMode.LogOnly);
        await Assert.That((OperatorHubIdentityMode)Enum.ToObject(typeof(OperatorHubIdentityMode), 0))
            .IsEqualTo(OperatorHubIdentityMode.LogOnly);
    }

    /// <summary>
    ///     The guard falls back to the bound options when it is not registered, so a missing registration never widens
    ///     access: with no list nobody is an operator identity.
    /// </summary>
    [Test]
    public async Task FromServices_WithoutRegistration_UsesTheBoundOptions()
    {
        await using var provider = new ServiceCollection()
            .AddOptions()
            .Configure<OperatorHubIdentityOptions>(o => o.Mode = OperatorHubIdentityMode.Enforce)
            .BuildServiceProvider();

        var guard = OperatorHubIdentityGuard.FromServices(provider);

        await Assert.That(guard.IsEnforcing).IsTrue();
        await Assert.That(guard.Resolve(ServiceToken(SystemTenant, CentralClient)).IsOperator).IsFalse();
    }
}
