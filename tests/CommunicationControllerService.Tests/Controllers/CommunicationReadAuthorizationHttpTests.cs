using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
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
///     Invariant: once <c>CommunicationReadAuthorization:Mode</c> is <c>Enforce</c>, a principal without one of
///     <see cref="CommunicationReadAuthorization.ReaderRoles" /> in the tenant reads nothing through a read endpoint
///     (<see cref="Constants.TenantCommunicationApiReadOnlyPolicy" />), e.g. the deployment site list. Under
///     <c>AuditOnly</c> (default) the call passes and the would-be refusal is logged; under <c>Off</c> the scope alone
///     suffices. One test per mode and per abuse case, driven through a real TestServer pipeline with the host's policies
///     and handler registrations and the mode bound from configuration; only the authentication handler is a stand-in.
///     The <c>/sites</c> route carries the policy of the real action <c>DeploymentSiteController.Get</c>, read from its
///     attribute.
/// </summary>
internal class CommunicationReadAuthorizationHttpTests
{
    private const string Tenant = "meshtest";
    private const string UnrelatedSessionRole = "AgentSessionReporter";

    // ---- Enforce ----

    // Abuse case: a role-less client-credentials token (scope octo_api, no role) lists the deployment sites.
    [Test]
    [Arguments(CommonConstants.OctoApiFullAccess)]
    [Arguments(CommonConstants.OctoApiReadOnly)]
    public async Task RolelessToken_Enforce_Is403WithReasonAndCode(string scope)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync(Caller.Service("roleless-client").WithScope(scope));

        await AssertReaderRefusalAsync(response);
        await Assert.That(host.Reads).IsEqualTo(0);
    }

    // Abuse case: a token with an unrelated role (a viewer of another area, an agent host's session role).
    [Test]
    [Arguments(CommonConstants.DashboardViewerRole)]
    [Arguments(CommonConstants.FileViewerRole)]
    [Arguments(CommonConstants.DataModelManagementRole)]
    [Arguments(UnrelatedSessionRole)]
    public async Task UnrelatedRole_Enforce_Is403(string role)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync(Caller.Service("some-client", role));

        await AssertReaderRefusalAsync(response);
        await Assert.That(host.Reads).IsEqualTo(0);
    }

    // Abuse case: a person (user token with a subject) without a reader role.
    [Test]
    public async Task PersonWithoutAReaderRole_Enforce_Is403()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync(Caller.User("user-1", CommonConstants.DashboardViewerRole));

        await AssertReaderRefusalAsync(response);
        await Assert.That(host.Reads).IsEqualTo(0);
    }

    // Regression: every role of the reader set reads, with either scope.
    [Test]
    [Arguments(CommonConstants.CommunicationManagementRole, CommonConstants.OctoApiFullAccess)]
    [Arguments(CommonConstants.TenantManagementRole, CommonConstants.OctoApiFullAccess)]
    [Arguments(CommonConstants.DevelopmentRole, CommonConstants.OctoApiFullAccess)]
    [Arguments(CommonConstants.WorkloadDeploymentRole, CommonConstants.OctoApiFullAccess)]
    [Arguments(CommonConstants.TenantReaderRole, CommonConstants.OctoApiFullAccess)]
    [Arguments(CommonConstants.TenantReaderRole, CommonConstants.OctoApiReadOnly)]
    public async Task ReaderRole_Enforce_Passes(string role, string scope)
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var response = await host.SendAsync(Caller.Service("reader-client", role).WithScope(scope));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.Reads).IsEqualTo(1);
    }

    // The role may arrive under the inbound-mapped claim type.
    [Test]
    public async Task MappedRoleClaimType_Enforce_Passes()
    {
        await using var host = await GateHost.StartAsync("Enforce");

        var caller = Caller.User("user-2");
        caller.Add(new Claim(ClaimTypes.Role, CommonConstants.TenantReaderRole));
        var response = await host.SendAsync(caller);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    // ---- AuditOnly ----

    // Staging: without configuration (and in AuditOnly) the role-less caller still reads, as before the change.
    [Test]
    [Arguments(null)]
    [Arguments("AuditOnly")]
    public async Task RolelessToken_AuditOnlyOrUnconfigured_StillPasses(string? mode)
    {
        await using var host = await GateHost.StartAsync(mode);

        var response = await host.SendAsync(Caller.Service("roleless-client"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.Reads).IsEqualTo(1);
    }

    // The survey reads this warning: a role-less read under AuditOnly leaves exactly one would-be-refusal line naming
    // the client, its roles and the route, and never the token or the subject.
    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task RolelessToken_AuditOnly_LogsTheWouldBeRefusalWithClientRolesAndRoute()
    {
        var lines = await CollectReadLogLinesAsync("AuditOnly",
            Caller.User("subject-of-audit-0815", UnrelatedSessionRole).WithClientId("audit-read-client"));

        await Assert.That(lines.Count).IsEqualTo(1);
        await Assert.That(lines[0]).Contains("would be refused");
        await Assert.That(lines[0]).Contains("client_id 'audit-read-client'");
        await Assert.That(lines[0]).Contains(UnrelatedSessionRole);
        await Assert.That(lines[0]).Contains("POST /sites");
        await Assert.That(lines[0]).DoesNotContain("not-a-real-token");
        await Assert.That(lines[0]).DoesNotContain("subject-of-audit-0815");
    }

    // A reader role leaves no survey line.
    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task ReaderRole_AuditOnly_LogsNothing()
    {
        var lines = await CollectReadLogLinesAsync("AuditOnly",
            Caller.Service("tenant-reader-client", CommonConstants.TenantReaderRole));

        await Assert.That(lines.Count).IsEqualTo(0);
    }

    // ---- Off ----

    // Off is the scope-only behaviour: a role-less caller reads and nothing is logged.
    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task RolelessToken_Off_PassesWithoutALogLine()
    {
        var lines = await CollectReadLogLinesAsync("Off", Caller.Service("off-read-client"));

        await Assert.That(lines.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RolelessToken_Off_Passes()
    {
        await using var host = await GateHost.StartAsync("Off");

        var response = await host.SendAsync(Caller.Service("roleless-client"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(host.Reads).IsEqualTo(1);
    }

    // ---- Every mode ----

    // The scope half is not staged: a token without either API scope never reads, also with a reader role.
    [Test]
    [Arguments("Off")]
    [Arguments("AuditOnly")]
    [Arguments("Enforce")]
    public async Task TokenWithoutApiScope_WithAReaderRole_Is403InEveryMode(string mode)
    {
        await using var host = await GateHost.StartAsync(mode);

        var response = await host.SendAsync(
            Caller.Service("other-scope", CommonConstants.TenantReaderRole).WithScope("openid"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(host.Reads).IsEqualTo(0);
    }

    // AB#11225 abuse case: the token of an agent host workload's host client (scope octo_agent_host only, role
    // AgentSessionReporter; its secret lives on customer or edge machines) reads nothing here, in every mode - also
    // when a reader role was added to the client by hand.
    [Test]
    [Arguments("Off", null)]
    [Arguments("AuditOnly", null)]
    [Arguments("Enforce", null)]
    [Arguments("Off", CommonConstants.TenantReaderRole)]
    [Arguments("Enforce", CommonConstants.CommunicationManagementRole)]
    public async Task AgentHostToken_Is403InEveryMode(string mode, string? extraRole)
    {
        await using var host = await GateHost.StartAsync(mode);
        var roles = extraRole == null ? new[] { "AgentSessionReporter" } : new[] { "AgentSessionReporter", extraRole };

        var response = await host.SendAsync(
            Caller.Service("octo-agent-host-workload-6600000000000000000000aa", roles).WithScope("octo_agent_host"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(host.Reads).IsEqualTo(0);
    }

    // Fail closed: a host that registers the policies but not the read handler refuses every read.
    [Test]
    public async Task WithoutTheReadHandler_EveryReadIsRefused()
    {
        await using var host = await GateHost.StartAsync("Off", registerReadHandler: false);

        var response = await host.SendAsync(Caller.Service("reader-client", CommonConstants.TenantManagementRole));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(host.Reads).IsEqualTo(0);
    }

    // ---- Mode validation ----

    // Abuse case: a typo (Enforced, the write check's word LogOnly) or a number must stop the host at start with a clear
    // error instead of leaving the gate silently in another mode.
    [Test]
    [Arguments("Enforced")]
    [Arguments("LogOnly")]
    [Arguments("Audit")]
    [Arguments("1")]
    [Arguments("3")]
    public async Task UnknownMode_StopsTheHostAtStart(string mode)
    {
        var start = async () => { await using var host = await GateHost.StartAsync(mode); };

        var error = await Assert.That(start).Throws<OptionsValidationException>();
        await Assert.That(error!.Message).Contains(CommunicationReadAuthorization.InvalidModeMessage);
    }

    [Test]
    [Arguments(null, CommunicationReadAuthorizationMode.AuditOnly)]
    [Arguments("", CommunicationReadAuthorizationMode.AuditOnly)]
    [Arguments(" enforce ", CommunicationReadAuthorizationMode.Enforce)]
    [Arguments("OFF", CommunicationReadAuthorizationMode.Off)]
    [Arguments("AuditOnly", CommunicationReadAuthorizationMode.AuditOnly)]
    public async Task KnownMode_Parses(string? raw, CommunicationReadAuthorizationMode expected)
    {
        await Assert.That(CommunicationReadAuthorization.TryParseMode(raw, out var mode)).IsTrue();
        await Assert.That(mode).IsEqualTo(expected);
    }

    // Fail closed: a mode outside the enum (set past the validation) refuses a role-less reader like Enforce.
    [Test]
    public async Task ModeOutsideTheEnum_RefusesLikeEnforce()
    {
        await using var host = await GateHost.StartAsync(null, configure: services =>
            services.PostConfigure<CommunicationReadAuthorizationOptions>(o =>
                o.Mode = (CommunicationReadAuthorizationMode)3));

        var response = await host.SendAsync(Caller.Service("roleless-client"));

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(host.Reads).IsEqualTo(0);
    }

    // ---- Wiring ----

    [Test]
    public async Task Options_DefaultIsAuditOnly_AndAuditOnlyIsTheZeroValue()
    {
        await Assert.That(new CommunicationReadAuthorizationOptions().Mode)
            .IsEqualTo(CommunicationReadAuthorizationMode.AuditOnly);
        await Assert.That(Activator.CreateInstance<CommunicationReadAuthorizationMode>())
            .IsEqualTo(CommunicationReadAuthorizationMode.AuditOnly);
    }

    [Test]
    public async Task HostPolicies_TheReadPolicyCarriesTheReaderRequirement()
    {
        var options = new AuthorizationOptions();
        options.AddCommunicationAuthorizationPolicies();

        var policy = options.GetPolicy(Constants.TenantCommunicationApiReadOnlyPolicy);
        await Assert.That(policy).IsNotNull();
        await Assert.That(policy!.Requirements.OfType<CommunicationReadRoleRequirement>().Single())
            .IsSameReferenceAs(CommunicationReadRoleRequirement.Reader);
    }

    [Test]
    public async Task Host_RegistersTheReadHandlerFromConfiguration()
    {
        var source = await File.ReadAllTextAsync(ProgramPath());
        var code = Regex.Replace(source, @"//.*?$", string.Empty, RegexOptions.Multiline);

        await Assert.That(code).Contains("AddCommunicationReadAuthorization(builder.Configuration)");
    }

    [Test]
    public async Task GetDeploymentSites_IsBehindTheReadPolicy()
    {
        await Assert.That(GateHost.SitesPolicy).IsEqualTo(Constants.TenantCommunicationApiReadOnlyPolicy);
    }

    [Test]
    public async Task ReaderRoles_AreExactlyTheReaderSet()
    {
        await Assert.That(CommunicationReadAuthorization.ReaderRoles).IsEquivalentTo(new[]
        {
            CommonConstants.CommunicationManagementRole, CommonConstants.TenantManagementRole,
            CommonConstants.DevelopmentRole, CommonConstants.WorkloadDeploymentRole, "TenantReader"
        });
    }

    private static async Task<List<string>> CollectReadLogLinesAsync(string mode, Caller caller)
    {
        var target = new CollectingTarget { Name = "read-gate-probe" };
        var previous = NLog.LogManager.Configuration;
        var probe = new NLog.Config.LoggingConfiguration();
        probe.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, target);
        NLog.LogManager.Configuration = probe;
        try
        {
            await using var host = await GateHost.StartAsync(mode);

            var response = await host.SendAsync(caller);

            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var clientId = caller.ClientId;
            return target.Messages
                .Where(m => m.Contains("communication read call", StringComparison.OrdinalIgnoreCase) &&
                            m.Contains($"client_id '{clientId}'"))
                .ToList();
        }
        finally
        {
            NLog.LogManager.Configuration = previous;
        }
    }

    private static async Task AssertReaderRefusalAsync(HttpResponseMessage response)
    {
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        await Assert.That(json.RootElement.GetProperty("code").GetString())
            .IsEqualTo(CommunicationReadAuthorization.RoleRequiredErrorCode);
        var message = json.RootElement.GetProperty("message").GetString()!;
        await Assert.That(message).Contains(CommonConstants.TenantReaderRole);
        await Assert.That(message).Contains(CommonConstants.CommunicationManagementRole);
    }

    private static string ProgramPath([CallerFilePath] string sourceFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", "..", "src",
            "CommunicationControllerServices", "Program.cs"));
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

        public string ClientId => _claims.Last(c => c.Type == "client_id").Value;

        public static Caller Service(string clientId, params string[] roles)
        {
            var caller = new Caller();
            caller._claims.Add(new Claim("client_id", clientId));
            caller._claims.Add(new Claim("scope", CommonConstants.OctoApiFullAccess));
            caller._claims.Add(new Claim("tenant_id", Tenant));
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

        public Caller WithClientId(string clientId)
        {
            _claims.RemoveAll(c => c.Type == "client_id");
            _claims.Add(new Claim("client_id", clientId));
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
        private int _reads;

        private GateHost(WebApplication app) => _app = app;

        /// <summary>The policy of the real action <c>DeploymentSiteController.Get</c> (GetDeploymentSites).</summary>
        public static string SitesPolicy =>
            typeof(DeploymentSiteController).GetMethod(nameof(DeploymentSiteController.Get))!
                .GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy).Single(p => p != null)!;

        public int Reads => _reads;

        public static async Task<GateHost> StartAsync(string? mode, bool registerReadHandler = true,
            Action<IServiceCollection>? configure = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            if (mode != null)
            {
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"{CommunicationReadAuthorizationOptions.SectionName}:Mode"] = mode
                });
            }

            builder.Services.AddAuthentication(TestBearerHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestBearerHandler>(TestBearerHandler.SchemeName, null);
            builder.Services.AddAuthorization(o => o.AddCommunicationAuthorizationPolicies());
            builder.Services.AddOctoTenantRoleAuthorization();
            builder.Services.AddCommunicationWriteAuthorization(builder.Configuration);
            if (registerReadHandler)
            {
                builder.Services.AddCommunicationReadAuthorization(builder.Configuration);
            }

            configure?.Invoke(builder.Services);

            var app = builder.Build();
            var host = new GateHost(app);
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapPost("/sites", () =>
            {
                Interlocked.Increment(ref host._reads);
                return Results.Ok();
            }).RequireAuthorization(SitesPolicy);

            await app.StartAsync();
            host._client = app.GetTestClient();
            return host;
        }

        public Task<HttpResponseMessage> SendAsync(Caller caller)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/sites");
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
