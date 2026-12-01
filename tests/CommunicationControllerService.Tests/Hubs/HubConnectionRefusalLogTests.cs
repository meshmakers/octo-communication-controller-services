using System.Security.Claims;
using System.Text.Encodings.Web;
using Meshmakers.Octo.Backend.CommunicationControllerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.DeploymentSiteServiceTests;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Services.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog.Extensions.Logging;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs;

/// <summary>
///     AB#10133 follow-up — a refused hub connection is logged exactly once, at Warning, by the gate. Before the fix
///     SignalR's <c>HubConnectionHandler</c> logged the refusal's <see cref="HubException" /> a second time at Error
///     ("Error when dispatching 'OnConnectedAsync' on hub."), and an unlisted operator client retrying 40-50 times a
///     minute on staging-1 fired the Dash0 rule <c>ApplicationErrorLogRateHigh</c>.
/// </summary>
/// <remarks>
///     Driven through a real SignalR server (TestServer, long polling) with the gate of <c>/operatorHub</c>, the NLog
///     provider and the filter <c>Program.cs</c> installs, because the Error line is written by SignalR, not by the
///     gate. The control cases pin that every other exception out of <c>OnConnectedAsync</c> still logs Error.
/// </remarks>
// Both keys the suite uses for tests that swap NLog.LogManager.Configuration (some older ones use the second).
[NotInParallel(new[] { nameof(NLog.LogManager), nameof(DeployWorkloadServiceAccountCredentialsTests) })]
internal class HubConnectionRefusalLogTests
{
    private const string TestScheme = "Test";
    private const string ClientHeader = "X-Test-Client";
    private const string NoScopeHeader = "X-Test-No-Scope";
    private const string SignalRConnectionHandlerLogger = "Microsoft.AspNetCore.SignalR.HubConnectionHandler";

    /// <summary>A hub whose own <c>OnConnectedAsync</c> fails on request: <c>?fail=invalid</c> or <c>?fail=hub</c>.</summary>
    private sealed class GateHub : Hub
    {
        public override Task OnConnectedAsync()
        {
            return Context.GetHttpContext()?.Request.Query["fail"].ToString() switch
            {
                "invalid" => throw new InvalidOperationException("dispatch failure probe"),
                "hub" => throw new HubException("unmarked hub exception probe"),
                _ => base.OnConnectedAsync()
            };
        }
    }

    /// <summary>Authenticates every request as the service token of the client named in <see cref="ClientHeader" />.</summary>
    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var clientId = Request.Headers[ClientHeader].ToString();
            if (string.IsNullOrEmpty(clientId))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = OperatorHubIdentityFilterTests.ServiceToken(OperatorHubIdentityFilterTests.SystemTenant,
                clientId);
            var claims = Request.Headers.ContainsKey(NoScopeHeader)
                ? principal.Claims.Where(c => c.Type != InfrastructureCommon.ClaimScope)
                : principal.Claims;
            var identity = new ClaimsIdentity(claims, TestScheme);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), TestScheme)));
        }
    }

    private sealed record LogLine(NLog.LogLevel Level, string Logger, string Message, Exception? Exception);

    /// <summary>Collects every NLog event in memory, keeping the exception object.</summary>
    private sealed class CollectingTarget : NLog.Targets.TargetWithLayout
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<LogLine> _lines = new();

        public IReadOnlyList<LogLine> Lines => _lines.ToArray();

        protected override void Write(NLog.LogEventInfo logEvent)
        {
            _lines.Enqueue(new LogLine(logEvent.Level, logEvent.LoggerName ?? "", logEvent.FormattedMessage,
                logEvent.Exception));
        }
    }

    private static async Task<WebApplication> StartServerAsync(
        OperatorHubAuthorizationMode scopeMode = OperatorHubAuthorizationMode.Enforce)
    {
        var identityOptions = OperatorHubIdentityFilterTests.IdentityOptions(OperatorHubIdentityMode.Enforce);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(MsLogLevel.Information);
        builder.Logging.AddNLog();
        builder.Services
            .AddAuthentication(TestScheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestScheme, _ => { });
        builder.Services.AddAuthorization(o => o.AddPolicy(Constants.SystemCommunicationApiPolicy, policy =>
            policy.RequireClaim(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess)));
        builder.Services.Configure<OperatorHubAuthorizationOptions>(o => o.Mode = scopeMode);
        builder.Services.AddSingleton(new OperatorHubIdentityGuard(() => identityOptions,
            OperatorHubIdentityFilterTests.SystemTenant));
        builder.Services.AddMetrics();
        builder.Services.AddSingleton<HubAuthorizationMetrics>();
        builder.Services.AddSignalR().AddHubOptions<GateHub>(o => o.AddFilter<OperatorHubAuthorizationFilter>());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHub<GateHub>("/operatorHub");
        await app.StartAsync();
        return app;
    }

    /// <summary>
    ///     Connects as <paramref name="clientId" /> and returns the error the server closed the connection with
    ///     (<c>null</c> when it stayed open until the client stopped it).
    /// </summary>
    private static async Task<Exception?> ConnectAsync(WebApplication app, string clientId, string query = "",
        bool withoutScope = false)
    {
        var server = app.GetTestServer();
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, "operatorHub" + query), o =>
            {
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.Headers[ClientHeader] = clientId;
                if (withoutScope)
                {
                    o.Headers[NoScopeHeader] = "1";
                }
            })
            .Build();
        var closed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += error =>
        {
            closed.TrySetResult(error);
            return Task.CompletedTask;
        };

        try
        {
            await connection.StartAsync();
        }
        catch (Exception e)
        {
            await connection.DisposeAsync();
            return e;
        }

        var result = await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        if (result != closed.Task)
        {
            await connection.StopAsync();
        }

        await connection.DisposeAsync();
        return closed.Task.IsCompleted ? await closed.Task : null;
    }

    private static async Task<(IReadOnlyList<LogLine> Lines, Exception? Error)> RunWithLogCaptureAsync(
        Func<WebApplication, Task<Exception?>> act,
        OperatorHubAuthorizationMode scopeMode = OperatorHubAuthorizationMode.Enforce)
    {
        var target = new CollectingTarget { Name = "hub-refusal-probe" };
        var previous = NLog.LogManager.Configuration;
        var probe = new NLog.Config.LoggingConfiguration();
        probe.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, target);
        // The filter exactly as Program.cs installs it.
        HubConnectionRefusal.InstallLogFilter(probe);
        NLog.LogManager.Configuration = probe;
        try
        {
            await using var app = await StartServerAsync(scopeMode);
            var error = await act(app);
            await app.StopAsync();
            return (target.Lines, error);
        }
        finally
        {
            NLog.LogManager.Configuration = previous;
        }
    }

    /// <summary>
    ///     The staging-1 case: an authenticated client of the system tenant with scope <c>octo_api</c> that is not a
    ///     listed operator (<c>client_not_listed</c>). Exactly one Warning, no Error, the metric counts the refusal and
    ///     the client still gets the refusal text.
    /// </summary>
    [Test]
    public async Task RefusedOperatorConnect_LogsExactlyOneWarning_NoError_AndCountsTheRefusal()
    {
        var clientId = $"unlisted-{Guid.NewGuid():N}";
        var measurements = new List<(long Value, IReadOnlyDictionary<string, object?> Tags)>();

        var (lines, error) = await RunWithLogCaptureAsync(async app =>
        {
            var meterFactory = app.Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
            using var collector = new MetricCollector<long>(meterFactory, HubAuthorizationMetrics.MeterName,
                HubAuthorizationMetrics.InstrumentName);
            var closeError = await ConnectAsync(app, clientId);
            measurements.AddRange(collector.GetMeasurementSnapshot().Select(m => (m.Value, m.Tags)));
            return closeError;
        });

        var relevant = lines.Where(l => l.Level >= NLog.LogLevel.Warn &&
                                        (l.Message.Contains(clientId, StringComparison.Ordinal) ||
                                         l.Logger.StartsWith(HubConnectionRefusal.SignalRLoggerPrefix,
                                             StringComparison.Ordinal))).ToList();

        using var _ = Assert.Multiple();
        await Assert.That(relevant).Count().IsEqualTo(1);
        await Assert.That(relevant[0].Level).IsEqualTo(NLog.LogLevel.Warn);
        await Assert.That(relevant[0].Message).Contains("not an operator identity");
        await Assert.That(relevant[0].Message).Contains("client_not_listed");
        // Other tests of the assembly log through the same process-wide NLog at the same time; only this
        // connection's lines and SignalR's own loggers belong to this test.
        await Assert.That(relevant.Any(l => l.Level >= NLog.LogLevel.Error)).IsFalse();

        await Assert.That(measurements).Count().IsEqualTo(1);
        await Assert.That(measurements[0].Value).IsEqualTo(1);
        await Assert.That(measurements[0].Tags[HubAuthorizationMetrics.HubTag]).IsEqualTo("operator");
        await Assert.That(measurements[0].Tags[HubAuthorizationMetrics.OutcomeTag]).IsEqualTo("refused");
        await Assert.That(measurements[0].Tags[HubAuthorizationMetrics.ReasonTag])
            .IsEqualTo(HubAuthorizationMetrics.ToTagValue(HubAuthorizationReason.NotOperatorIdentity));

        await Assert.That(error).IsNotNull();
        await Assert.That(error!.Message).Contains("Operator connection refused");
    }

    /// <summary>
    ///     Mixed mode (Kassandra finding): scope gate <c>LogOnly</c>, identity step <c>Enforce</c>. A caller without the
    ///     scope is really refused: exactly one Warning (the refusal, not also the "would be refused" inventory line),
    ///     no Error, and the counter says <c>refused</c>.
    /// </summary>
    [Test]
    public async Task MixedMode_CallerWithoutScope_LogsExactlyOneWarning_AndCountsRefused()
    {
        var clientId = $"noscope-{Guid.NewGuid():N}";
        var measurements = new List<(long Value, IReadOnlyDictionary<string, object?> Tags)>();

        var (lines, error) = await RunWithLogCaptureAsync(async app =>
        {
            var meterFactory = app.Services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>();
            using var collector = new MetricCollector<long>(meterFactory, HubAuthorizationMetrics.MeterName,
                HubAuthorizationMetrics.InstrumentName);
            var closeError = await ConnectAsync(app, clientId, withoutScope: true);
            measurements.AddRange(collector.GetMeasurementSnapshot().Select(m => (m.Value, m.Tags)));
            return closeError;
        }, OperatorHubAuthorizationMode.LogOnly);

        var relevant = lines.Where(l => l.Level >= NLog.LogLevel.Warn &&
                                        (l.Message.Contains(clientId, StringComparison.Ordinal) ||
                                         l.Logger.StartsWith(HubConnectionRefusal.SignalRLoggerPrefix,
                                             StringComparison.Ordinal))).ToList();

        using var _ = Assert.Multiple();
        await Assert.That(relevant).Count().IsEqualTo(1);
        await Assert.That(relevant[0].Level).IsEqualTo(NLog.LogLevel.Warn);
        await Assert.That(relevant[0].Message).StartsWith("Refused a connection to /operatorHub");
        await Assert.That(measurements).Count().IsEqualTo(1);
        await Assert.That(measurements[0].Tags[HubAuthorizationMetrics.OutcomeTag]).IsEqualTo("refused");
        await Assert.That(measurements[0].Tags[HubAuthorizationMetrics.ReasonTag])
            .IsEqualTo(HubAuthorizationMetrics.ToTagValue(HubAuthorizationReason.MissingScope));
        await Assert.That(error).IsNotNull();
    }

    /// <summary>
    ///     Control: an exception out of <c>OnConnectedAsync</c> that is not a gate's refusal — a failure, or even a
    ///     <see cref="HubException" /> without the marker — still logs SignalR's Error line.
    /// </summary>
    [Test]
    [Arguments("invalid", typeof(InvalidOperationException))]
    [Arguments("hub", typeof(HubException))]
    public async Task OtherOnConnectedFailure_StillLogsError(string fail, Type exceptionType)
    {
        var (lines, error) = await RunWithLogCaptureAsync(app =>
            ConnectAsync(app, OperatorHubIdentityFilterTests.CentralClient, $"?fail={fail}"));

        // Only SignalR's loggers: other tests of the assembly log errors through the same process-wide NLog.
        var errors = lines.Where(l => l.Level >= NLog.LogLevel.Error &&
                                      l.Logger.StartsWith(HubConnectionRefusal.SignalRLoggerPrefix,
                                          StringComparison.Ordinal)).ToList();

        using var _ = Assert.Multiple();
        await Assert.That(errors).Count().IsEqualTo(1);
        await Assert.That(errors[0].Logger).IsEqualTo(SignalRConnectionHandlerLogger);
        await Assert.That(errors[0].Exception?.GetType()).IsEqualTo(exceptionType);
        await Assert.That(error).IsNotNull();
    }

    /// <summary>
    ///     The filter drops only SignalR's record of a marked refusal: the same exception on another logger, or an
    ///     unmarked exception on SignalR's logger, passes.
    /// </summary>
    [Test]
    public async Task Filter_MatchesOnlySignalRRecordsOfMarkedRefusals()
    {
        var refusal = HubConnectionRefusal.Create("refused");
        var unmarked = new HubException("other");

        using var _ = Assert.Multiple();
        await Assert.That(HubConnectionRefusal.IsSignalRRecordOfRefusal(
            NLog.LogEventInfo.Create(NLog.LogLevel.Error, SignalRConnectionHandlerLogger, refusal, null, "x"))).IsTrue();
        await Assert.That(HubConnectionRefusal.IsSignalRRecordOfRefusal(
            NLog.LogEventInfo.Create(NLog.LogLevel.Error, "Meshmakers.Octo.Something", refusal, null, "x"))).IsFalse();
        await Assert.That(HubConnectionRefusal.IsSignalRRecordOfRefusal(
            NLog.LogEventInfo.Create(NLog.LogLevel.Error, SignalRConnectionHandlerLogger, unmarked, null, "x"))).IsFalse();
        await Assert.That(HubConnectionRefusal.IsSignalRRecordOfRefusal(
            NLog.LogEventInfo.Create(NLog.LogLevel.Error, SignalRConnectionHandlerLogger, null, null, "x"))).IsFalse();
    }

    /// <summary>The service installs the filter right after it loads <c>nlog.config</c>.</summary>
    [Test]
    public async Task Program_InstallsTheRefusalLogFilter()
    {
        var program = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "src", "CommunicationControllerServices",
            "Program.cs"));

        await Assert.That(program).Contains("HubConnectionRefusal.InstallLogFilter(nLogFactory);");
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "src", "CommunicationControllerServices")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
