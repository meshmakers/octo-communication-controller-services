using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Services.Infrastructure.Initialization;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.BackgroundServices;

/// <summary>
///     The controller runs its startup initialization pass in the background, so its hosted services start
///     while the tenants are still being set up. Every hosted service that touches tenants, the bus, or judges adapters
///     and operators by their reconnects waits for the pass (<see cref="ITenantInitializationGate" />); the
///     reconciliations have their own tests (<see cref="AdapterOfflineReconciliationTests" />,
///     <see cref="DeploymentSiteOfflineReconciliationTests" />), the heartbeat in <c>PipelineMethodHostTests</c>.
/// </summary>
internal class TenantInitializationGateTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private readonly IAdapterCache _adapterCache = Substitute.For<IAdapterCache>();
    private readonly TestTenantInitializationGate _gate = TestTenantInitializationGate.Running();

    private static Microsoft.Extensions.Options.IOptions<CommunicationControllerOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new CommunicationControllerOptions());

    [Test]
    public async Task TheGateGoesOnOnlyAfterTheInitializationPassCompleted()
    {
        var waiting = _gate.WaitForTenantInitializationAsync("test", CancellationToken.None);
        await Task.Delay(50);
        await Assert.That(waiting.IsCompleted).IsFalse();

        _gate.Complete();

        await Assert.That(await waiting.WaitAsync(Deadline)).IsTrue();
    }

    [Test]
    public async Task AFailedCanceledOrStoppedPassNeverLetsTheCallerGoOn()
    {
        var failed = TestTenantInitializationGate.Running();
        failed.Fail();
        var canceled = TestTenantInitializationGate.Running();
        canceled.Cancel();
        using var stopping = new CancellationTokenSource();
        var stopped = _gate.WaitForTenantInitializationAsync("test", stopping.Token);
        await stopping.CancelAsync();

        await Assert.That(await failed.WaitForTenantInitializationAsync("test", CancellationToken.None)).IsFalse();
        await Assert.That(await canceled.WaitForTenantInitializationAsync("test", CancellationToken.None)).IsFalse();
        await Assert.That(await stopped.WaitAsync(Deadline)).IsFalse();
    }

    [Test]
    public async Task ACompletedPassDoesNotLetAStoppingCallerGoOn()
    {
        _gate.Complete();
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        await Assert.That(await _gate.WaitForTenantInitializationAsync("test", stopping.Token)).IsFalse();
        await Assert.That(await _gate.WaitForTenantInitializationAsync("test", CancellationToken.None)).IsTrue();
    }

    [Test]
    public async Task TheGateOfTheHostIsTheTenantInitializationState()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TenantInitializationState>();
        services.AddTenantInitializationGate();
        services.AddTenantInitializationGate(); // registered once, however many callers add it
        await using var provider = services.BuildServiceProvider();

        var gate = provider.GetRequiredService<ITenantInitializationGate>();

        await Assert.That(services.Count(d => d.ServiceType == typeof(ITenantInitializationGate))).IsEqualTo(1);
        await Assert.That(gate.WhenCompleted)
            .IsSameReferenceAs(provider.GetRequiredService<TenantInitializationState>().WhenCompleted);
    }

    [Test]
    public async Task ExecutionCleanup_AFailedPassEndsItWithoutTouchingATenant()
    {
        _gate.Fail();
        using var service = new ExecutionCleanupBackgroundService(_adapterCache, Substitute.For<ILeaseSchedulerService>(),
            Substitute.For<IPipelineExecutionService>(), Options(), _gate);

        await service.StartAsync(CancellationToken.None);
        // without the gate the loop would sit in its five minute startup delay
        await service.ExecuteTask!.WaitAsync(Deadline);

        _adapterCache.DidNotReceive().GetEnabledTenantIds();
    }

    [Test]
    public async Task ExecutionCleanup_WaitsForThePassAndStopsDuringIt()
    {
        using var service = new ExecutionCleanupBackgroundService(_adapterCache, Substitute.For<ILeaseSchedulerService>(),
            Substitute.For<IPipelineExecutionService>(), Options(), _gate);

        await service.StartAsync(CancellationToken.None);
        await _gate.WaitUntilReachedAsync();
        await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();

        await service.StopAsync(CancellationToken.None).WaitAsync(Deadline);

        await Assert.That(service.ExecuteTask!.IsCompleted).IsTrue();
        _adapterCache.DidNotReceive().GetEnabledTenantIds();
    }

    [Test]
    public async Task LifecycleWatchdog_AFailedPassEndsItWithoutTouchingATenant()
    {
        _gate.Fail();
        using var service = new WorkloadLifecycleWatchdogBackgroundService(_adapterCache,
            Substitute.For<ICommunicationRepository>(), Substitute.For<ILifecycleConfigurationService>(),
            Substitute.For<IWorkloadLifecycleService>(), Substitute.For<ICommunicationEventService>(),
            Substitute.For<IWorkloadOnDemandCapabilityService>(), Options(), _gate);

        await service.StartAsync(CancellationToken.None);
        // without the gate the loop would sit in its five minute startup grace
        await service.ExecuteTask!.WaitAsync(Deadline);

        _adapterCache.DidNotReceive().GetEnabledTenantIds();
    }

    [Test]
    public async Task WorkloadStateMetrics_ReadsTheOptInsOnlyAfterThePassCompleted()
    {
        _adapterCache.GetEnabledTenantIds().Returns(Array.Empty<string>());
        using var service = new WorkloadStateMetricsBackgroundService(_adapterCache,
            Substitute.For<ICommunicationRepository>(), Options(), Substitute.For<IAdapterConnectionTracker>(),
            Substitute.For<IOperatorConnectionManager>(), TimeProvider.System, _gate);

        await service.StartAsync(CancellationToken.None);
        await _gate.WaitUntilReachedAsync();
        _adapterCache.DidNotReceive().GetEnabledTenantIds();

        _gate.Complete();
        await WaitUntilAsync(() => _adapterCache.ReceivedCalls().Any());

        _adapterCache.Received().GetEnabledTenantIds();
        await service.StopAsync(CancellationToken.None).WaitAsync(Deadline);
    }

    [Test]
    public async Task WorkloadStateMetrics_AFailedPassEndsItWithoutTouchingATenant()
    {
        _gate.Fail();
        using var service = new WorkloadStateMetricsBackgroundService(_adapterCache,
            Substitute.For<ICommunicationRepository>(), Options(), Substitute.For<IAdapterConnectionTracker>(),
            Substitute.For<IOperatorConnectionManager>(), TimeProvider.System, _gate);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(Deadline);

        _adapterCache.DidNotReceive().GetEnabledTenantIds();
    }

    [Test]
    public async Task TheStartedEventIsWrittenOnlyAfterThePassCompleted()
    {
        var stored = 0;
        var writing = ServiceStartedEvent.StoreWhenInitializedAsync(_gate, () =>
        {
            stored++;
            return Task.CompletedTask;
        }, CancellationToken.None);
        await Task.Delay(50);
        await Assert.That(stored).IsEqualTo(0);

        _gate.Complete();
        await writing.WaitAsync(Deadline);

        await Assert.That(stored).IsEqualTo(1);
    }

    [Test]
    public async Task NoStartedEventWhenThePassFailsOrTheHostStops()
    {
        var stored = 0;
        Func<Task> store = () =>
        {
            stored++;
            return Task.CompletedTask;
        };
        var failed = TestTenantInitializationGate.Running();
        failed.Fail();
        using var stopping = new CancellationTokenSource();
        var stopped = ServiceStartedEvent.StoreWhenInitializedAsync(_gate, store, stopping.Token);
        await stopping.CancelAsync();

        await ServiceStartedEvent.StoreWhenInitializedAsync(failed, store, CancellationToken.None).WaitAsync(Deadline);
        await stopped.WaitAsync(Deadline);

        await Assert.That(stored).IsEqualTo(0);
    }

    [Test]
    public async Task AFailingStartedEventWriteDoesNotEscape()
    {
        _gate.Complete();

        await ServiceStartedEvent.StoreWhenInitializedAsync(_gate,
            () => throw new InvalidOperationException("system tenant not reachable"), CancellationToken.None);
    }

    [Test]
    public async Task LeaseScheduler_RunsNoRoundWhileThePassRuns()
    {
        // A round during the pass judges every pool with no member connected (members cannot reconnect while
        // readiness is 503) and may resize a pool or write the "at its ceiling" event.
        var scheduler = Substitute.For<ILeaseSchedulerService>();
        using var service = new LeaseSchedulerBackgroundService(scheduler, Substitute.For<ILeaseSchedulerWakeSignal>(),
            Substitute.For<IShutdownState>(), Options(), _gate);

        await service.StartAsync(CancellationToken.None);
        await _gate.WaitUntilReachedAsync();
        await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();

        await service.StopAsync(CancellationToken.None).WaitAsync(Deadline);

        await Assert.That(service.ExecuteTask!.IsCompleted).IsTrue();
        await scheduler.DidNotReceiveWithAnyArgs().RunSchedulingRoundAsync(default);
    }

    [Test]
    public async Task LeaseScheduler_AFailedPassEndsItWithoutARound()
    {
        _gate.Fail();
        var scheduler = Substitute.For<ILeaseSchedulerService>();
        using var service = new LeaseSchedulerBackgroundService(scheduler, Substitute.For<ILeaseSchedulerWakeSignal>(),
            Substitute.For<IShutdownState>(), Options(), _gate);

        await service.StartAsync(CancellationToken.None);
        // without the gate the loop would sit in its startup grace and then run rounds
        await service.ExecuteTask!.WaitAsync(Deadline);

        await scheduler.DidNotReceiveWithAnyArgs().RunSchedulingRoundAsync(default);
    }

    private static Microsoft.Extensions.Options.IOptions<CommunicationControllerOptions> ActivatorOptions() =>
        Microsoft.Extensions.Options.Options.Create(new CommunicationControllerOptions { ActivatorEnabled = true });

    [Test]
    public async Task WorkloadHostnameIndex_BuildsTheIndexOnlyAfterThePassCompleted()
    {
        var index = Substitute.For<IWorkloadHostnameIndex>();
        using var service = new WorkloadHostnameIndexBackgroundService(index, ActivatorOptions(), _gate,
            new WorkloadHostnameIndexRefreshSignal(TimeProvider.System), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        await _gate.WaitUntilReachedAsync();
        await index.DidNotReceiveWithAnyArgs().RefreshAsync(default);

        _gate.Complete();
        await WaitUntilAsync(() => index.ReceivedCalls().Any());

        await index.ReceivedWithAnyArgs().RefreshAsync(default);
        await service.StopAsync(CancellationToken.None).WaitAsync(Deadline);
    }

    [Test]
    public async Task WorkloadHostnameIndex_AFailedPassEndsItWithoutBuildingTheIndex()
    {
        _gate.Fail();
        var index = Substitute.For<IWorkloadHostnameIndex>();
        using var service = new WorkloadHostnameIndexBackgroundService(index, ActivatorOptions(), _gate,
            new WorkloadHostnameIndexRefreshSignal(TimeProvider.System), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        // without the gate the loop would build the index at once and then poll every 15 s
        await service.ExecuteTask!.WaitAsync(Deadline);

        await index.DidNotReceiveWithAnyArgs().RefreshAsync(default);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Deadline;
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }
    }
}
