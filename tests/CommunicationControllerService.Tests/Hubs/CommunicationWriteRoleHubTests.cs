using System.Security.Claims;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs;

/// <summary>
///     The writer-role half of the write policy on the hubs, with the host's policies
///     (<c>AddCommunicationAuthorizationPolicies</c>): the adapter and pool hubs refuse a role-less token when both their
///     own gate and <c>CommunicationWriteAuthorization:Mode</c> enforce; the operator hub keeps the scope-only system policy,
///     so the operator's own service identity keeps connecting.
/// </summary>
internal class CommunicationWriteRoleHubTests
{
    private const string Tenant = "meshtest";

    private sealed class TestHub : Hub;

    private sealed class TestHttpContextFeature(HttpContext httpContext) : IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; } = httpContext;
    }

    private static ServiceProvider Provider(CommunicationWriteAuthorizationMode writeMode)
    {
        return new ServiceCollection()
            .AddLogging()
            .AddAuthorization(o => o.AddCommunicationAuthorizationPolicies())
            .AddCommunicationWriteAuthorizationForTests(writeMode)
            .Configure<AdapterHubAuthorizationOptions>(o => o.Mode = AdapterHubAuthorizationMode.Enforce)
            .Configure<AdapterPoolHubAuthorizationOptions>(o => o.Mode = AdapterPoolHubAuthorizationMode.Enforce)
            .Configure<OperatorHubAuthorizationOptions>(o => o.Mode = OperatorHubAuthorizationMode.Enforce)
            .Configure<TenantAuthorizationOptions>(_ => { })
            .BuildServiceProvider();
    }

    private static HubLifetimeContext Context(IServiceProvider provider, ClaimsPrincipal user, string? routeTenant)
    {
        var httpContext = new DefaultHttpContext { RequestServices = provider };
        if (routeTenant != null)
        {
            httpContext.Request.RouteValues["tenantId"] = routeTenant;
        }

        var features = new FeatureCollection();
        features.Set<IHttpContextFeature>(new TestHttpContextFeature(httpContext));
        var caller = Substitute.For<HubCallerContext>();
        caller.ConnectionId.Returns("conn-1");
        caller.User.Returns(user);
        caller.Features.Returns(features);
        caller.Items.Returns(new Dictionary<object, object?>());
        return new HubLifetimeContext(caller, provider, new TestHub());
    }

    private static ClaimsPrincipal ServiceToken(string clientId, string? tenant, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess), new("client_id", clientId)
        };
        if (tenant != null)
        {
            claims.Add(new Claim("tenant_id", tenant));
        }

        claims.AddRange(roles.Select(r => new Claim("role", r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, JwtBearerDefaults.AuthenticationScheme));
    }

    private static async Task<bool> ConnectAsync(IHubFilter filter, HubLifetimeContext context)
    {
        var connected = false;
        await filter.OnConnectedAsync(context, _ =>
        {
            connected = true;
            return Task.CompletedTask;
        });
        return connected;
    }

    // Abuse case: a role-less client-credentials token registers on the adapter hub.
    [Test]
    public async Task AdapterHub_RolelessServiceToken_IsRefused()
    {
        await using var provider = Provider(CommunicationWriteAuthorizationMode.Enforce);

        var exception = await Assert.That(async () => await ConnectAsync(new AdapterHubAuthorizationFilter(),
            Context(provider, ServiceToken("roleless-client", Tenant), Tenant))).Throws<HubException>();

        await Assert.That(exception!.Message).Contains("no writer role");
    }

    [Test]
    public async Task AdapterHub_UnrelatedRole_IsRefused()
    {
        await using var provider = Provider(CommunicationWriteAuthorizationMode.Enforce);

        await Assert.That(async () => await ConnectAsync(new AdapterHubAuthorizationFilter(),
                Context(provider, ServiceToken("viewer", Tenant, CommonConstants.DashboardViewerRole), Tenant)))
            .Throws<HubException>();
    }

    // Regression: the pipeline service account of an adapter carries CommunicationManagement.
    [Test]
    public async Task AdapterHub_PipelineServiceAccount_Connects()
    {
        await using var provider = Provider(CommunicationWriteAuthorizationMode.Enforce);

        var connected = await ConnectAsync(new AdapterHubAuthorizationFilter(), Context(provider,
            ServiceToken("octo-pipeline-sa-abc", Tenant, CommonConstants.CommunicationManagementRole), Tenant));

        await Assert.That(connected).IsTrue();
    }

    // Staging: the hub gate alone (write mode LogOnly) keeps the scope-only behaviour.
    [Test]
    public async Task AdapterHub_RolelessServiceToken_WriteModeLogOnly_Connects()
    {
        await using var provider = Provider(CommunicationWriteAuthorizationMode.LogOnly);

        var connected = await ConnectAsync(new AdapterHubAuthorizationFilter(),
            Context(provider, ServiceToken("roleless-client", Tenant), Tenant));

        await Assert.That(connected).IsTrue();
    }

    [Test]
    public async Task AdapterPoolHub_RolelessServiceToken_IsRefused()
    {
        await using var provider = Provider(CommunicationWriteAuthorizationMode.Enforce);

        var exception = await Assert.That(async () => await ConnectAsync(new AdapterPoolHubAuthorizationFilter(),
            Context(provider, ServiceToken("roleless-client", Tenant), null))).Throws<HubException>();

        await Assert.That(exception!.Message).Contains("no writer role");
    }

    [Test]
    public async Task AdapterPoolHub_TokenWithCommunicationManagement_Connects()
    {
        await using var provider = Provider(CommunicationWriteAuthorizationMode.Enforce);

        var connected = await ConnectAsync(new AdapterPoolHubAuthorizationFilter(), Context(provider,
            ServiceToken("octo-pool-sa-abc", Tenant, CommunicationManagementRoleOnly), null));

        await Assert.That(connected).IsTrue();
    }

    // The LogOnly inventory line of a hub connection names the hub path (the filters pass the HTTP context).
    [Test]
    public async Task HubConnection_InventoryDescription_NamesTheHubPath()
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Path = $"/{Tenant}/adapterHub";

        var text = CommunicationWriteRoleHandler.Describe(ServiceToken("roleless-client", Tenant), http);

        await Assert.That(text).Contains($"GET /{Tenant}/adapterHub");
        await Assert.That(text).Contains("client_id 'roleless-client'");
    }

    [Test]
    public async Task HubFilters_PassTheHttpContextToThePolicy()
    {
        foreach (var file in new[] { "AdapterHubAuthorizationFilter.cs", "AdapterPoolHubAuthorizationFilter.cs" })
        {
            var source = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "src",
                "CommunicationControllerServices", "Hubs", file));
            await Assert.That(source).Contains("AuthorizeAsync(user, context.Context.GetHttpContext(),");
        }
    }

    private static string RepositoryRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", ".."));
    }

    // The operator hub's own service identity (scope octo_api, no tenant role) keeps working.
    [Test]
    public async Task OperatorHub_OperatorServiceIdentityWithoutRole_Connects()
    {
        await using var provider = Provider(CommunicationWriteAuthorizationMode.Enforce);

        var connected = await ConnectAsync(new OperatorHubAuthorizationFilter(),
            Context(provider, ServiceToken("octo-communication-operator", null), null));

        await Assert.That(connected).IsTrue();
    }

    private const string CommunicationManagementRoleOnly = CommonConstants.CommunicationManagementRole;
}
