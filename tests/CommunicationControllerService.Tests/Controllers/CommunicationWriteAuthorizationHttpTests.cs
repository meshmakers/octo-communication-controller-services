using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Controllers;

/// <summary>
///     Invariant: a principal without <c>CommunicationManagement</c> or <c>TenantManagement</c> in the tenant cannot call a
///     write endpoint (<see cref="Constants.TenantCommunicationApiReadWritePolicy" />) once
///     <c>CommunicationWriteAuthorization:Mode</c> is <c>Enforce</c>; read endpoints keep the read-only policy. One test per
///     abuse case, driven through a real TestServer pipeline with the host's policies
///     (<c>AddCommunicationAuthorizationPolicies</c>), the host's handler registrations and the mode bound from
///     configuration; only the authentication handler is a stand-in.
/// </summary>
internal class CommunicationWriteAuthorizationHttpTests
{
    private const string Tenant = "meshtest";

    // Abuse case: a role-less client-credentials token (scope octo_api, no role) calls a write endpoint.
    [Test]
    public async Task RolelessClientCredentialsToken_Enforce_Is403WithReasonAndCode()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/write", Caller.Service("roleless-client"));

        await AssertRoleRefusalAsync(response);
        await Assert.That(host.WriteExecutions).IsEqualTo(0);
    }

    // Abuse case: a token with an unrelated role.
    [Test]
    [Arguments(CommonConstants.DashboardViewerRole)]
    [Arguments(CommonConstants.FileViewerRole)]
    [Arguments(CommonConstants.DevelopmentRole)]
    [Arguments(CommonConstants.DataModelManagementRole)]
    [Arguments(CommonConstants.AdminPanelManagementRole)]
    public async Task UnrelatedRole_Enforce_Is403(string role)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/write", Caller.Service("some-client", role));

        await AssertRoleRefusalAsync(response);
        await Assert.That(host.WriteExecutions).IsEqualTo(0);
    }

    // Abuse case: a person (user token with a subject) without the role.
    [Test]
    public async Task PersonWithoutTheRole_Enforce_Is403()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/write", Caller.User("user-1", CommonConstants.DashboardViewerRole));

        await AssertRoleRefusalAsync(response);
        await Assert.That(host.WriteExecutions).IsEqualTo(0);
    }

    // Regression: the legitimate writers keep working.
    [Test]
    public async Task PipelineServiceAccountWithCommunicationManagement_Enforce_Passes()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/write",
            Caller.Service("octo-pipeline-sa-abc", CommonConstants.CommunicationManagementRole,
                CommonConstants.StreamDataReaderRole));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.WriteExecutions).IsEqualTo(1);
    }

    [Test]
    public async Task PersonWithTenantManagement_Enforce_Passes()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/write", Caller.User("admin-1", CommonConstants.TenantManagementRole));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.WriteExecutions).IsEqualTo(1);
    }

    // The role may arrive under the inbound-mapped claim type.
    [Test]
    public async Task MappedRoleClaimType_Enforce_Passes()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var caller = Caller.User("user-2");
        caller.Add(new Claim(ClaimTypes.Role, CommonConstants.CommunicationManagementRole));
        var response = await host.SendAsync("/write", caller);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // The write mode does not reach the read endpoints: under write Enforce a role-less token (full or read-only scope)
    // still reads while the read check is in its default AuditOnly (CommunicationReadAuthorizationHttpTests).
    [Test]
    [Arguments(CommonConstants.OctoApiFullAccess)]
    [Arguments(CommonConstants.OctoApiReadOnly)]
    public async Task ReadEndpoint_RolelessToken_Enforce_StillPasses(string scope)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/read", Caller.Service("roleless-client").WithScope(scope));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.ReadExecutions).IsEqualTo(1);
    }

    // The scope half is not staged: a read-only token never writes, in either mode.
    [Test]
    [Arguments("LogOnly")]
    [Arguments("Enforce")]
    public async Task ReadOnlyScope_WithTheRole_Is403InEveryMode(string mode)
    {
        await using var host = await GateHost.StartAsync(mode);

        var response = await host.SendAsync("/write",
            Caller.Service("reader", CommonConstants.CommunicationManagementRole).WithScope(CommonConstants.OctoApiReadOnly));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.GetProperty("message").GetString()!).Contains(CommonConstants.OctoApiFullAccess);
        await Assert.That(host.WriteExecutions).IsEqualTo(0);
    }

    // AB#11225 abuse case: the token of an agent host workload's host client (scope octo_agent_host only, role
    // AgentSessionReporter) calls no write, deploy, execute or read endpoint, in every mode - also when a writer role was
    // added to the client by hand.
    [Test]
    [Arguments(null, "/write", null)]
    [Arguments("LogOnly", "/write", null)]
    [Arguments("Enforce", "/write", null)]
    [Arguments("Enforce", "/write", CommonConstants.CommunicationManagementRole)]
    [Arguments("LogOnly", "/deploy", CommonConstants.WorkloadDeploymentRole)]
    [Arguments("Enforce", "/deploy", CommonConstants.TenantManagementRole)]
    [Arguments("LogOnly", "/execute", CommonConstants.CommunicationManagementRole)]
    [Arguments("Enforce", "/execute", null)]
    [Arguments("LogOnly", "/read", null)]
    [Arguments("Enforce", "/read", null)]
    public async Task AgentHostToken_Is403InEveryMode(string? mode, string path, string? extraRole)
    {
        await using var host = await GateHost.StartAsync(mode);
        var roles = extraRole == null ? new[] { "AgentSessionReporter" } : new[] { "AgentSessionReporter", extraRole };

        var response = await host.SendAsync(path,
            Caller.Service("octo-agent-host-workload-6600000000000000000000aa", roles).WithScope("octo_agent_host"));

        using var _ = Assert.Multiple();
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(host.WriteExecutions + host.DeployExecutions + host.ExecuteExecutions + host.ReadExecutions)
            .IsEqualTo(0);
    }

    // Staging: without configuration (and in LogOnly) the role-less caller still passes, as before the change.
    [Test]
    [Arguments(null)]
    [Arguments("LogOnly")]
    public async Task RolelessToken_LogOnlyOrUnconfigured_StillPasses(string? mode)
    {
        await using var host = await GateHost.StartAsync(mode);

        var response = await host.SendAsync("/write", Caller.Service("roleless-client"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.WriteExecutions).IsEqualTo(1);
    }

    // Invariant: the narrow CD role WorkloadDeployment passes only the deploy policy of the two CD endpoints
    // (TenantCommunicationWorkloadDeployPolicy); every other write endpoint refuses it under Enforce.
    // Abuse case: a CD client holding only WorkloadDeployment calls an ordinary write endpoint (rotate, execute, undeploy).
    [Test]
    public async Task WorkloadDeploymentOnly_Enforce_IsRefusedOnTheWritePolicy()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/write", Caller.Service("ci-deploy-test", CommonConstants.WorkloadDeploymentRole));

        await AssertRoleRefusalAsync(response);
        await Assert.That(host.WriteExecutions).IsEqualTo(0);
    }

    [Test]
    public async Task WorkloadDeploymentOnly_Enforce_PassesTheDeployPolicy()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/deploy", Caller.Service("ci-deploy-test", CommonConstants.WorkloadDeploymentRole));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.DeployExecutions).IsEqualTo(1);
    }

    // Regression: the writer roles keep the CD endpoints.
    [Test]
    [Arguments(CommonConstants.CommunicationManagementRole)]
    [Arguments(CommonConstants.TenantManagementRole)]
    public async Task WriterRole_Enforce_PassesTheDeployPolicy(string role)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/deploy", Caller.Service("octo-pipeline-sa-abc", role));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.DeployExecutions).IsEqualTo(1);
    }

    // Abuse case: a role-less or unrelated-role token on a CD endpoint; the refusal names the three accepted roles.
    [Test]
    [Arguments(null)]
    [Arguments(CommonConstants.DevelopmentRole)]
    public async Task WithoutAnAcceptedRole_Enforce_TheDeployPolicyRefuses(string? role)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var caller = role == null ? Caller.Service("roleless-client") : Caller.Service("some-client", role);
        var response = await host.SendAsync("/deploy", caller);

        await AssertRoleRefusalAsync(response);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.GetProperty("message").GetString()!)
            .Contains(CommonConstants.WorkloadDeploymentRole);
        await Assert.That(host.DeployExecutions).IsEqualTo(0);
    }

    // Abuse case: the CD role with the read-only scope never deploys, in either mode (the scope half is not staged).
    [Test]
    [Arguments("LogOnly")]
    [Arguments("Enforce")]
    public async Task WorkloadDeployment_WithReadOnlyScope_IsRefusedInEveryMode(string mode)
    {
        await using var host = await GateHost.StartAsync(mode);

        var response = await host.SendAsync("/deploy",
            Caller.Service("ci-deploy-test", CommonConstants.WorkloadDeploymentRole).WithScope(CommonConstants.OctoApiReadOnly));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(host.DeployExecutions).IsEqualTo(0);
    }

    // The write surface's refusal text keeps naming exactly its two roles (the CD role is not a writer role).
    [Test]
    public async Task WriterRequirement_DoesNotAcceptTheCdRole()
    {
        await Assert.That(CommunicationWriteAuthorization.WriterRoles).DoesNotContain(CommonConstants.WorkloadDeploymentRole);
        await Assert.That(CommunicationWriteRoleRequirement.Writer.MissingRoleMessage)
            .DoesNotContain(CommonConstants.WorkloadDeploymentRole);
    }

    // AB#10479. Invariant: POST Pipeline/execute starts a pipeline under its service account, so under Enforce only a
    // caller with CommunicationManagement or TenantManagement (and scope octo_api) starts one. The /execute route below
    // carries the policy of the real action (PipelineController.ExecutePipeline), read from its attribute.

    // Abuse case: a CD client holding only WorkloadDeployment executes a pipeline.
    [Test]
    public async Task Execute_WorkloadDeploymentOnly_Enforce_Is403WithCode()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/execute", Caller.Service("ci-deploy-test", CommonConstants.WorkloadDeploymentRole));

        await AssertRoleRefusalAsync(response);
        await Assert.That(host.ExecuteExecutions).IsEqualTo(0);
    }

    // Abuse case: a token with scope octo_api and no role (client credentials or a Studio user) executes a pipeline.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Execute_RolelessFullScopeToken_Enforce_Is403WithCode(bool person)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var caller = person ? Caller.User("user-1") : Caller.Service("roleless-client");
        var response = await host.SendAsync("/execute", caller);

        await AssertRoleRefusalAsync(response);
        await Assert.That(host.ExecuteExecutions).IsEqualTo(0);
    }

    // Abuse case: a read-only-scope token executes a pipeline; the scope half is not staged, so it is refused in every
    // mode, also when it carries a writer role.
    [Test]
    [Arguments("LogOnly", null)]
    [Arguments("Enforce", null)]
    [Arguments("LogOnly", CommonConstants.CommunicationManagementRole)]
    [Arguments("Enforce", CommonConstants.CommunicationManagementRole)]
    public async Task Execute_ReadOnlyScopeToken_Is403InEveryMode(string mode, string? role)
    {
        await using var host = await GateHost.StartAsync(mode);

        var caller = (role == null ? Caller.Service("reader") : Caller.Service("reader", role))
            .WithScope(CommonConstants.OctoApiReadOnly);
        var response = await host.SendAsync("/execute", caller);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(host.ExecuteExecutions).IsEqualTo(0);
    }

    // Regression: the writer roles keep executing.
    [Test]
    [Arguments(CommonConstants.CommunicationManagementRole)]
    [Arguments(CommonConstants.TenantManagementRole)]
    public async Task Execute_WriterRole_Enforce_Passes(string role)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync("/execute", Caller.Service("octo-pipeline-sa-abc", role));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.ExecuteExecutions).IsEqualTo(1);
    }

    // Staging: under LogOnly (and unconfigured) a role-less octo_api caller still executes; the handler logs it as the
    // caller inventory a cluster is armed from.
    [Test]
    [Arguments(null)]
    [Arguments("LogOnly")]
    public async Task Execute_RolelessToken_LogOnlyOrUnconfigured_StillPasses(string? mode)
    {
        await using var host = await GateHost.StartAsync(mode);

        var response = await host.SendAsync("/execute", Caller.Service("roleless-client"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.ExecuteExecutions).IsEqualTo(1);
    }

    // The rollout reads this warning to list the callers that Enforce would refuse: a role-less execute under LogOnly
    // must leave exactly one would-be-refusal line naming the client and the route, and never the token.
    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task Execute_RolelessToken_LogOnly_LogsTheWouldBeRefusalWithClientAndRoute()
    {
        var target = new CollectingTarget { Name = "execute-logonly-probe" };
        var previous = NLog.LogManager.Configuration;
        var probe = new NLog.Config.LoggingConfiguration();
        probe.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, target);
        NLog.LogManager.Configuration = probe;
        try
        {
            await using var host = await GateHost.StartAsync("LogOnly");

            var response = await host.SendAsync("/execute", Caller.Service("roleless-execute-client"));

            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            // Other tests of this class run in parallel and log their own callers; this test's caller is unique.
            var lines = target.Messages
                .Where(m => m.Contains("would be refused") && m.Contains("roleless-execute-client")).ToList();
            await Assert.That(lines.Count).IsEqualTo(1);
            await Assert.That(lines[0]).Contains("client_id 'roleless-execute-client'");
            await Assert.That(lines[0]).Contains("POST /execute");
            await Assert.That(lines[0]).DoesNotContain("not-a-real-token");
        }
        finally
        {
            NLog.LogManager.Configuration = previous;
        }
    }

    [Test]
    public async Task Options_DefaultIsLogOnly()
    {
        await Assert.That(new CommunicationWriteAuthorizationOptions().Mode)
            .IsEqualTo(CommunicationWriteAuthorizationMode.LogOnly);
    }

    [Test]
    public async Task CallerDescription_NamesKindClientAndRoles_AndSanitizes()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            Caller.Service("bad'client\nx", CommonConstants.DashboardViewerRole).WithTenant(Tenant).Claims, "Bearer"));

        var text = CommunicationWriteRoleHandler.Describe(principal, null);

        await Assert.That(text).Contains("service token");
        await Assert.That(text).Contains(CommonConstants.DashboardViewerRole);
        await Assert.That(text).Contains($"token tenant '{Tenant}'");
        await Assert.That(text).DoesNotContain("\n");
        await Assert.That(text).DoesNotContain("bad'client");
    }

    [Test]
    public async Task CallerDescription_NeverNamesTheSubOrTheToken()
    {
        // The refusal and inventory lines name a caller by kind, client_id, tenant and roles only: a user's sub and the
        // bearer token (request header) never reach the log.
        const string subject = "5b1e8c2a-user-subject-0815";
        const string token = "eyJhbGciOiJSUzI1NiJ9.refusal-log-token";
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            Caller.User(subject, CommonConstants.DashboardViewerRole).WithTenant(Tenant).Claims, "Bearer"));
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.Path = $"/{Tenant}/v1/adapters";
        http.Request.Headers.Authorization = $"Bearer {token}";

        var text = CommunicationWriteRoleHandler.Describe(principal, http);

        await Assert.That(text).Contains("client_id 'octo-studio'");
        await Assert.That(text).Contains($"POST /{Tenant}/v1/adapters");
        await Assert.That(text).DoesNotContain(subject);
        await Assert.That(text).DoesNotContain("sub ");
        await Assert.That(text).DoesNotContain(token);
    }

    private static async Task AssertRoleRefusalAsync(HttpResponseMessage response)
    {
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.GetProperty("code").GetString())
            .IsEqualTo(CommunicationWriteAuthorization.RoleRequiredErrorCode);
        var message = json.RootElement.GetProperty("message").GetString()!;
        await Assert.That(message).Contains(CommonConstants.CommunicationManagementRole);
        await Assert.That(message).Contains(CommonConstants.TenantManagementRole);
    }

    /// <summary>Collects the formatted NLog messages in memory.</summary>
    private sealed class CollectingTarget : NLog.Targets.TargetWithLayout
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => _messages.ToArray();

        protected override void Write(NLog.LogEventInfo logEvent) => _messages.Enqueue(logEvent.FormattedMessage);
    }

    /// <summary>The claims of a test token; sent to the stand-in handler as a JSON header.</summary>
    private sealed class Caller
    {
        private readonly List<Claim> _claims = [];

        public IReadOnlyList<Claim> Claims => _claims;

        public static Caller Service(string clientId, params string[] roles)
        {
            var caller = new Caller();
            caller._claims.Add(new Claim("client_id", clientId));
            caller._claims.Add(new Claim("scope", CommonConstants.OctoApiFullAccess));
            caller._claims.AddRange(roles.Select(r => new Claim("role", r)));
            return caller;
        }

        public static Caller User(string subject, params string[] roles)
        {
            var caller = Service("octo-studio", roles);
            caller._claims.Add(new Claim("sub", subject));
            return caller;
        }

        public Caller WithScope(string scope)
        {
            _claims.RemoveAll(c => c.Type == "scope");
            _claims.Add(new Claim("scope", scope));
            return this;
        }

        public Caller WithTenant(string tenantId)
        {
            _claims.Add(new Claim("tenant_id", tenantId));
            return this;
        }

        public void Add(Claim claim) => _claims.Add(claim);

        public string ToHeader() =>
            JsonSerializer.Serialize(_claims.Select(c => new[] { c.Type, c.Value }));
    }

    private sealed class TestBearerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestBearer";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var pairs = JsonSerializer.Deserialize<string[][]>(Request.Headers["X-Claims"].ToString()) ?? [];
            var claims = pairs.Select(p => new Claim(p[0], p[1]));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer", "name", "role")), SchemeName)));
        }
    }

    private sealed class GateHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private HttpClient? _client;
        private int _writes;
        private int _reads;
        private int _deploys;
        private int _executes;

        private GateHost(WebApplication app) => _app = app;

        /// <summary>The policy of the real action <c>PipelineController.ExecutePipeline</c>.</summary>
        private static string ExecutePolicy =>
            typeof(PipelineController).GetMethod(nameof(PipelineController.ExecutePipeline))!
                .GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy).Single(p => p != null)!;

        public int WriteExecutions => _writes;
        public int ReadExecutions => _reads;
        public int DeployExecutions => _deploys;
        public int ExecuteExecutions => _executes;

        public static async Task<GateHost> StartAsync(string? mode)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            if (mode != null)
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"{CommunicationWriteAuthorizationOptions.SectionName}:Mode"] = mode
                });
            }

            builder.Services.AddAuthentication(TestBearerHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestBearerHandler>(TestBearerHandler.SchemeName, null);
            builder.Services.AddAuthorization(o => o.AddCommunicationAuthorizationPolicies());
            builder.Services.AddOctoTenantRoleAuthorization();
            builder.Services.AddCommunicationWriteAuthorization(builder.Configuration);
            builder.Services.AddCommunicationReadAuthorization(builder.Configuration);

            var app = builder.Build();
            var host = new GateHost(app);
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapPost("/write", () =>
            {
                Interlocked.Increment(ref host._writes);
                return Results.Ok();
            }).RequireAuthorization(Constants.TenantCommunicationApiReadWritePolicy);
            app.MapPost("/deploy", () =>
            {
                Interlocked.Increment(ref host._deploys);
                return Results.Ok();
            }).RequireAuthorization(Constants.TenantCommunicationWorkloadDeployPolicy);
            app.MapPost("/execute", () =>
            {
                Interlocked.Increment(ref host._executes);
                return Results.Ok();
            }).RequireAuthorization(ExecutePolicy);
            app.MapPost("/read", () =>
            {
                Interlocked.Increment(ref host._reads);
                return Results.Ok();
            }).RequireAuthorization(Constants.TenantCommunicationApiReadOnlyPolicy);

            await app.StartAsync();
            host._client = app.GetTestClient();
            return host;
        }

        public Task<HttpResponseMessage> SendAsync(string path, Caller caller)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer not-a-real-token");
            request.Headers.TryAddWithoutValidation("X-Claims", caller.ToHeader());
            return _client!.SendAsync(request);
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
