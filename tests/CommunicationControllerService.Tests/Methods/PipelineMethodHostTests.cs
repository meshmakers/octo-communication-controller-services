using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Meshmakers.Octo.Services.Methods.Handlers;
using Microsoft.Extensions.Options;
using NSubstitute;
using static Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Methods.PipelineMethodTestSupport;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Methods;

/// <summary>
///     AB#6879: the controller announces itself as handler of the pipeline-handled methods that it can really serve,
///     only after the endpoint accepts messages, and says so loudly for the ones it cannot.
/// </summary>
internal class PipelineMethodHostTests
{
    private readonly IEventHubControl _control = Substitute.For<IEventHubControl>();
    private readonly IDistributionEventHubService _eventHub = Substitute.For<IDistributionEventHubService>();
    private readonly IPipelineMethodCatalog _catalog = Substitute.For<IPipelineMethodCatalog>();
    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly CapturingLogger<PipelineMethodHost> _logger = new();
    private readonly List<string> _events = [];
    private readonly List<CkMethodHandlerAnnounced> _announced = [];
    private readonly List<CkMethodHandlerWithdrawn> _withdrawn = [];
    private readonly System.Collections.Concurrent.ConcurrentBag<CkMethodHandlerAnnounced> _hanging = [];
    private readonly Dictionary<string, EndpointHandle> _handles = new();
    private readonly PipelineMethodOptions _options = new() { EndpointReadyTimeout = TimeSpan.FromMilliseconds(300) };
    private readonly PipelineMethodHandlerInstance _instance;
    private readonly CkMethodAnnouncementPublisher _publisher;
    private readonly PipelineMethodHost _host;
    private TaskCompletionSource? _readyGate;

    public PipelineMethodHostTests()
    {
        var options = Options.Create(_options);
        _instance = new PipelineMethodHandlerInstance(options, TimeProvider.System);
        var consumer = new PipelineMethodBusConsumer(Substitute.For<IPipelineMethodInvoker>(), _instance,
            TimeProvider.System, new CapturingLogger<PipelineMethodBusConsumer>());
        _publisher = new CkMethodAnnouncementPublisher(_eventHub, TimeProvider.System,
            new CapturingLogger<CkMethodAnnouncementPublisher>());
        _host = new PipelineMethodHost(_control, _publisher, _catalog, _repository, _instance, consumer, options, _logger);

        _control.RegisterCommandConsumer(Arg.Any<string>(), Arg.Any<ExecuteDeliveredCommandHandler<CkMethodRequest>>(),
            Arg.Any<CommandConsumerOptions>()).Returns(call =>
        {
            var queue = call.ArgAt<string>(0);
            _events.Add($"register {queue}");
            var handle = Substitute.For<EndpointHandle>();
            handle.WaitUntilReadyAsync(Arg.Any<CancellationToken>()).Returns(readyCall =>
            {
                if (_readyGate is not null)
                {
                    // The host bounds the wait with a cancellation token (EndpointReadyTimeout).
                    return _readyGate.Task.WaitAsync(readyCall.ArgAt<CancellationToken>(0));
                }

                _events.Add($"ready {queue}");
                return Task.CompletedTask;
            });
            _handles[queue] = handle;
            return handle;
        });
        _eventHub.PublishAsync(Arg.Any<CkMethodHandlerAnnounced>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _events.Add("announce");
            _announced.Add(call.Arg<CkMethodHandlerAnnounced>());
            return Task.CompletedTask;
        });
        _eventHub.PublishAsync(Arg.Any<CkMethodHandlerWithdrawn>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _events.Add("withdraw");
            _withdrawn.Add(call.Arg<CkMethodHandlerWithdrawn>());
            return Task.CompletedTask;
        });
    }

    private void StrictMode() => _options.FailStartupOnInvalidMethod = true;

    private void BlockEndpoints() => _readyGate = new TaskCompletionSource();

    private void ArrangeCatalog(params PipelineMethodDefinition[] methods) =>
        _catalog.GetPipelineMethods().Returns(methods);

    private void ArrangePipeline(string methodId, RtDeploymentStateEnum state = RtDeploymentStateEnum.Deployed)
    {
        var pipeline = RtEntityCreator.CreatePipeline();
        pipeline.DeploymentState = state;
        _repository.GetPipelineByWellKnownNameAsync(TenantId, methodId).Returns(pipeline);
    }

    [Test]
    public async Task AMethodWithADeployedPipelineIsAnnouncedAfterItsEndpointIsReady()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);

        await _host.ReconcileAsync(true);

        var queue = CkMethodQueueNames.For(MethodId);
        await Assert.That(_events).IsEquivalentTo([$"register {queue}", $"ready {queue}", "announce"]);
        await Assert.That(_announced.Single().MethodIds).IsEquivalentTo([MethodId]);
        await Assert.That(_announced.Single().ServiceName).IsEqualTo("communication-controller-services");
        await Assert.That(_announced.Single().InstanceId).IsEqualTo(_instance.InstanceId);
    }

    [Test]
    public async Task NothingIsAnnouncedWhileTheEndpointDoesNotAcceptMessages()
    {
        BlockEndpoints();
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);

        await _host.ReconcileAsync(false);

        await Assert.That(_announced).IsEmpty();
        await Assert.That(_instance.MethodIds).IsEmpty();
        await Assert.That(_logger.All).Contains("did not accept messages");
    }

    [Test]
    public async Task AMethodWithoutItsPipelineIsNotAnnouncedAndTheErrorNamesMethodTenantAndPipeline()
    {
        ArrangeCatalog(Method());
        _repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId).Returns((RtPipeline?)null);

        await _host.ReconcileAsync(false);

        await Assert.That(_announced).IsEmpty();
        await Assert.That(_events).IsEmpty();
        await Assert.That(_logger.All).Contains("[Error]");
        await Assert.That(_logger.All).Contains(MethodId);
        await Assert.That(_logger.All).Contains(TenantId);
        await Assert.That(_logger.All).Contains("pipeline-not-deployed");
    }

    [Test]
    public async Task AnUndeployedPipelineDoesNotCount()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId, RtDeploymentStateEnum.Undeployed);

        await _host.ReconcileAsync(false);

        await Assert.That(_announced).IsEmpty();
    }

    [Test]
    public async Task AMethodWithSensitiveParametersIsNeverAnnounced()
    {
        ArrangeCatalog(Method(sensitiveParameter: true));
        ArrangePipeline(MethodId);

        await _host.ReconcileAsync(false);

        await Assert.That(_announced).IsEmpty();
        await Assert.That(_events).IsEmpty();
        await Assert.That(_logger.All).Contains("sensitive-parameters-not-supported");
        await Assert.That(_logger.All).Contains("signingKey");
        await _repository.DidNotReceiveWithAnyArgs().GetPipelineByWellKnownNameAsync(default!, default!);
    }

    [Test]
    public async Task AMethodWithASensitiveResultIsNeverAnnounced()
    {
        ArrangeCatalog(Method(sensitiveResult: true));
        ArrangePipeline(MethodId);

        await _host.ReconcileAsync(false);

        await Assert.That(_announced).IsEmpty();
        await Assert.That(_events).IsEmpty();
        await Assert.That(_logger.All).Contains("sensitive-result-not-supported");
        await _repository.DidNotReceiveWithAnyArgs().GetPipelineByWellKnownNameAsync(default!, default!);
    }

    [Test]
    public async Task StrictModeFailsTheStartupAndNamesEveryOffendingMethod()
    {
        StrictMode();
        const string other = "Acme.Assets/Device.Reboot-1";
        ArrangeCatalog(Method(), Method(sensitiveParameter: true, methodId: other));
        _repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId).Returns((RtPipeline?)null);

        var exception = await Assert.That(async () => await _host.ReconcileAsync(true))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains(MethodId);
        await Assert.That(exception.Message).Contains(other);
        await Assert.That(exception.Message).Contains("pipeline-not-deployed");
        await Assert.That(exception.Message).Contains("sensitive-parameters-not-supported");
    }

    [Test]
    public async Task StrictModeDoesNotFailLaterHeartbeats()
    {
        StrictMode();
        ArrangeCatalog(Method());
        _repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId).Returns((RtPipeline?)null);

        await _host.ReconcileAsync(false);

        await Assert.That(_announced).IsEmpty();
    }

    [Test]
    public async Task EachHeartbeatReannouncesButLogsAProblemOnlyOnce()
    {
        ArrangeCatalog(Method(), Method(methodId: "Acme.Assets/Device.Reboot-1"));
        ArrangePipeline(MethodId);
        _repository.GetPipelineByWellKnownNameAsync(TenantId, "Acme.Assets/Device.Reboot-1")
            .Returns((RtPipeline?)null);

        await _host.ReconcileAsync(true);
        await _host.ReconcileAsync(false);
        await _host.ReconcileAsync(false);

        await Assert.That(_announced.Count).IsEqualTo(3);
        await Assert.That(_announced.All(a => a.MethodIds.Count == 1)).IsTrue();
        await Assert.That(_logger.Entries.Count(e => e.Contains("[Error]"))).IsEqualTo(1);
        // the endpoint is created once
        await Assert.That(_events.Count(e => e.StartsWith("register"))).IsEqualTo(1);
    }

    [Test]
    public async Task AMethodWhosePipelineDisappearsIsWithdrawnAndItsEndpointRemoved()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.ReconcileAsync(true);

        _repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId).Returns((RtPipeline?)null);
        await _host.ReconcileAsync(false);

        await Assert.That(_withdrawn.Single().MethodIds).IsEquivalentTo([MethodId]);
        await Assert.That(_instance.MethodIds).IsEmpty();
        await _handles[CkMethodQueueNames.For(MethodId)].Received(1).DisposeAsync();
    }

    [Test]
    public async Task AStoreErrorKeepsTheCurrentStateInsteadOfWithdrawing()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.ReconcileAsync(true);

        _repository.GetPipelineByWellKnownNameAsync(TenantId, MethodId)
            .Returns<Task<RtPipeline?>>(_ => throw new InvalidOperationException("mongo down"));
        await _host.ReconcileAsync(false);

        await Assert.That(_withdrawn).IsEmpty();
        await Assert.That(_instance.MethodIds).IsEquivalentTo([MethodId]);
    }

    [Test]
    public async Task GracefulShutdownWithdrawsBeforeTheEndpointsAreRemoved()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.ReconcileAsync(true);

        await _host.WithdrawAllAsync(CancellationToken.None);

        var withdrawIndex = _events.IndexOf("withdraw");
        await Assert.That(withdrawIndex).IsGreaterThan(-1);
        await Assert.That(_withdrawn.Single().InstanceId).IsEqualTo(_instance.InstanceId);
        await _handles[CkMethodQueueNames.For(MethodId)].Received(1).DisposeAsync();
        // no announcement after the withdrawal
        await _host.ReconcileAsync(false);
        await Assert.That(_announced.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ADiscoveryRequestIsAnsweredWithAnImmediateAnnouncementOnlyWhenSomethingIsServed()
    {
        await _host.AnnounceNowAsync();
        await Assert.That(_announced).IsEmpty();

        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.ReconcileAsync(true);
        await _host.AnnounceNowAsync();

        await Assert.That(_announced.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ADiscoveryReplyNeverFollowsTheWithdrawalOfAShutdown()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.ReconcileAsync(true);
        await _host.WithdrawAllAsync(CancellationToken.None);
        var announcedBefore = _announced.Count;

        await _host.AnnounceNowAsync();

        await Assert.That(_announced.Count).IsEqualTo(announcedBefore);
    }

    /// <summary>Every publish to the bus hangs from now on, as during a broker outage.</summary>
    private void BreakTheBus()
    {
        _eventHub.PublishAsync(Arg.Any<CkMethodHandlerAnnounced>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            _hanging.Add(call.Arg<CkMethodHandlerAnnounced>());
            return new TaskCompletionSource().Task;
        });
        _eventHub.PublishAsync(Arg.Any<CkMethodHandlerWithdrawn>(), Arg.Any<CancellationToken>())
            .Returns(_ => new TaskCompletionSource().Task);
    }

    [Test]
    public async Task AnAnnouncementThatHangsBlocksNeitherTheDiscoveryAnswerNorTheShutdown()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.ReconcileAsync(true);
        BreakTheBus();

        var reconcile = _host.ReconcileAsync(false);
        await WaitUntilAsync(() => _hanging.Count == 1);
        var discoveryAnswer = _host.AnnounceNowAsync();
        await WaitUntilAsync(() => _hanging.Count == 2);
        // The withdrawal ends after its own time limit. The 10 s margin covers timer starvation when the whole suite
        // runs in parallel (a 3 s margin once failed there); a withdrawal blocked by the hanging announcements never
        // ends, so the bound still separates "limited" from "blocked".
        var bound = CkMethodAnnouncementPublisher.WithdrawTimeLimit + TimeSpan.FromSeconds(10);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var withdraw = _host.WithdrawAllAsync(CancellationToken.None);
        var ended = await Task.WhenAny(withdraw, Task.Delay(bound)) == withdraw;
        stopwatch.Stop();

        await Assert.That(ended).IsTrue()
            .Because($"the withdrawal was still running after {stopwatch.Elapsed.TotalSeconds:F1} s " +
                     $"(bound {bound.TotalSeconds:F0} s)");
        await withdraw;
        await Assert.That(_instance.Withdrawn).IsTrue();
        await Assert.That(await reconcile.WaitAsync(TimeSpan.FromSeconds(20))).IsFalse();
        await Assert.That(await discoveryAnswer.WaitAsync(TimeSpan.FromSeconds(20))).IsFalse();
    }

    [Test]
    public async Task AFailedAnnouncementIsRepeatedBeforeTheNextHeartbeatWithoutLookingAtThePipelines()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.ReconcileAsync(true);
        var failures = 0;
        _eventHub.PublishAsync(Arg.Any<CkMethodHandlerAnnounced>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (Interlocked.Increment(ref failures) == 1)
            {
                throw new InvalidOperationException("no connection");
            }

            _hanging.Add(call.Arg<CkMethodHandlerAnnounced>());
            return Task.CompletedTask;
        });
        await Assert.That(await _host.AnnounceNowAsync()).IsFalse();
        _options.HeartbeatInterval = TimeSpan.FromMinutes(10);
        _catalog.ClearReceivedCalls();
        var gate = TestTenantInitializationGate.Running();
        gate.Complete();
        var heartbeat = new PipelineMethodHeartbeatService(_host, Options.Create(_options), TimeProvider.System, gate,
            new CapturingLogger<PipelineMethodHeartbeatService>());

        await heartbeat.StartAsync(CancellationToken.None);
        // The substitute records the announcement before the publish returns, and the publisher clears its failure
        // state only after that: wait for both, or a parallel run can read the flag in between (failed once in b2098).
        await WaitUntilAsync(() => _hanging.Count == 1 && !_host.AnnouncementsFail);

        await Assert.That(_host.AnnouncementsFail).IsFalse();
        await Assert.That(_hanging.Count).IsEqualTo(1);
        await Assert.That(_catalog.ReceivedCalls()).IsEmpty();
        await heartbeat.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("The expected publish did not happen.");
            }

            await Task.Delay(20);
        }
    }

    [Test]
    public async Task TheHeartbeatDoesNotReconcileWhileTheStartupInitializationPassRuns()
    {
        // The controller runs its initialization pass in the background, so the heartbeat starts before the
        // tenants are set up and before the bus runs; it must not touch either until the pass completed.
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        _options.HeartbeatInterval = TimeSpan.FromMilliseconds(10);
        var gate = TestTenantInitializationGate.Running();
        var heartbeat = new PipelineMethodHeartbeatService(_host, Options.Create(_options), TimeProvider.System,
            gate, new CapturingLogger<PipelineMethodHeartbeatService>());

        await heartbeat.StartAsync(CancellationToken.None);
        await gate.WaitUntilReachedAsync();
        await Task.Delay(100); // ten heartbeat intervals

        await Assert.That(_catalog.ReceivedCalls()).IsEmpty();
        await Assert.That(_events).IsEmpty();

        // Shutdown while the pass still runs: StopAsync returns, nothing was announced.
        await heartbeat.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(_announced).IsEmpty();
    }

    [Test]
    public async Task TheHeartbeatReconcilesAndAnnouncesOnceTheStartupInitializationPassCompleted()
    {
        // The positive path: without it the controller's pipeline methods would expire after their TTL.
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        _options.HeartbeatInterval = TimeSpan.FromMilliseconds(10);
        var gate = TestTenantInitializationGate.Running();
        var heartbeat = new PipelineMethodHeartbeatService(_host, Options.Create(_options), TimeProvider.System, gate,
            new CapturingLogger<PipelineMethodHeartbeatService>());

        await heartbeat.StartAsync(CancellationToken.None);
        await gate.WaitUntilReachedAsync();
        await Task.Delay(100);
        await Assert.That(_announced).IsEmpty();

        gate.Complete();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (_announced.Count == 0 && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        await Assert.That(_announced).IsNotEmpty();
        await Assert.That(_announced[0].MethodIds).IsEquivalentTo([MethodId]);

        await heartbeat.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(_withdrawn.Single().InstanceId).IsEqualTo(_instance.InstanceId);
    }

    [Test]
    public async Task AFailedStartupInitializationPassEndsTheHeartbeatWithoutAReconcile()
    {
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        _options.HeartbeatInterval = TimeSpan.FromMilliseconds(10);
        var gate = TestTenantInitializationGate.Running();
        var heartbeat = new PipelineMethodHeartbeatService(_host, Options.Create(_options), TimeProvider.System, gate,
            new CapturingLogger<PipelineMethodHeartbeatService>());

        await heartbeat.StartAsync(CancellationToken.None);
        await gate.WaitUntilReachedAsync();
        gate.Fail();
        await Task.Delay(100); // ten heartbeat intervals

        await Assert.That(_catalog.ReceivedCalls()).IsEmpty();
        await Assert.That(_announced).IsEmpty();
        await heartbeat.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task AStartupReconcileAfterTheShutdownWithdrawalAnnouncesNothing()
    {
        // A shutdown during the background pass stops the heartbeat first (reverse order), which withdraws
        // before PipelineMethodHostInitializer (Order 40, inside the pass) may still run its startup reconcile. The
        // withdrawal marks the instance withdrawn even with nothing announced yet, so that reconcile connects and
        // announces nothing.
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.WithdrawAllAsync(CancellationToken.None);

        await _host.ReconcileAsync(true);

        await Assert.That(_announced).IsEmpty();
        await Assert.That(_handles).IsEmpty();
    }

    [Test]
    public async Task TheHeartbeatStopsAndWithdrawsWhenTheHostDisposedItFirst()
    {
        // A test host torn down from two sides may dispose the heartbeat before its StopAsync runs.
        ArrangeCatalog(Method());
        ArrangePipeline(MethodId);
        await _host.ReconcileAsync(true);
        var heartbeat = new PipelineMethodHeartbeatService(_host, Options.Create(_options), TimeProvider.System,
            TestTenantInitializationGate.Running(),
            new CapturingLogger<PipelineMethodHeartbeatService>());
        await heartbeat.StartAsync(CancellationToken.None);

        await heartbeat.DisposeAsync();
        await heartbeat.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(_withdrawn.Count).IsEqualTo(1);
    }
}
