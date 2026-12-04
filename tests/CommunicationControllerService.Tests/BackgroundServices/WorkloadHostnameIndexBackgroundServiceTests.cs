using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.BackgroundServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.BackgroundServices;

/// <summary>
///     A tenant that starts after the warmup window (the tenant setup retry loop) must reach the hostname index
///     within seconds, not at the next regular refresh.
/// </summary>
internal class WorkloadHostnameIndexBackgroundServiceTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(300);

    private readonly TimerCountingTimeProvider _clock = new();
    private readonly IWorkloadHostnameIndex _index = Substitute.For<IWorkloadHostnameIndex>();
    private int _refreshCount;

    public WorkloadHostnameIndexBackgroundServiceTests()
    {
        _index.RefreshAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref _refreshCount);
                return Task.CompletedTask;
            });
    }

    private int RefreshCount => Volatile.Read(ref _refreshCount);

    private static Microsoft.Extensions.Options.IOptions<CommunicationControllerOptions> Options(bool activatorEnabled) =>
        Microsoft.Extensions.Options.Options.Create(new CommunicationControllerOptions
        {
            ActivatorEnabled = activatorEnabled,
            ActivatorHostnameRefreshIntervalMinutes = 5
        });

    [Test]
    public async Task ATenantStartedAfterTheWarmupWindowIsIndexedWithoutWaitingForTheInterval()
    {
        using var signal = new WorkloadHostnameIndexRefreshSignal(_clock);
        using var service = new WorkloadHostnameIndexBackgroundService(_index, Options(activatorEnabled: true),
            TestTenantInitializationGate.Completed(), signal, _clock);

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => RefreshCount >= 1, "the initial refresh did not run after the service started");
        await AdvancePastTheWarmupWindowAsync();

        var refreshesAfterWarmup = RefreshCount;
        await WaitUntilWaitIsRegisteredAsync();
        await Task.Delay(QuietPeriod);
        await Assert.That(RefreshCount).IsEqualTo(refreshesAfterWarmup);

        signal.RequestRefresh("tenant started by the setup retry loop");
        await WaitUntilAsync(() => RefreshCount > refreshesAfterWarmup,
            "the requested refresh did not run without the clock advancing");

        await Assert.That(RefreshCount).IsEqualTo(refreshesAfterWarmup + 1);
        await service.StopAsync(CancellationToken.None).WaitAsync(Deadline);
    }

    [Test]
    public async Task TheRegularIntervalStillRefreshesAfterTheWarmupWindow()
    {
        using var signal = new WorkloadHostnameIndexRefreshSignal(_clock);
        using var service = new WorkloadHostnameIndexBackgroundService(_index, Options(activatorEnabled: true),
            TestTenantInitializationGate.Completed(), signal, _clock);

        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => RefreshCount >= 1, "the initial refresh did not run after the service started");
        await AdvancePastTheWarmupWindowAsync();

        var refreshesAfterWarmup = RefreshCount;
        await WaitUntilWaitIsRegisteredAsync();
        _clock.Advance(TimeSpan.FromMinutes(5));
        await WaitUntilAsync(() => RefreshCount > refreshesAfterWarmup,
            "the interval refresh did not run after the clock advanced by 5 minutes");

        await Assert.That(RefreshCount).IsEqualTo(refreshesAfterWarmup + 1);
        await service.StopAsync(CancellationToken.None).WaitAsync(Deadline);
    }

    [Test]
    public async Task WithTheActivatorDisabledATenantStartIndexesNothing()
    {
        using var signal = new WorkloadHostnameIndexRefreshSignal(_clock);
        using var service = new WorkloadHostnameIndexBackgroundService(_index, Options(activatorEnabled: false),
            TestTenantInitializationGate.Completed(), signal, _clock);

        signal.RequestRefresh("tenant started by the setup retry loop");
        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(Deadline);

        await _index.DidNotReceiveWithAnyArgs().RefreshAsync(default);
    }

    private async Task AdvancePastTheWarmupWindowAsync()
    {
        var warmupEnd = _clock.GetUtcNow() + WorkloadHostnameIndexBackgroundService.WarmupWindow;
        while (_clock.GetUtcNow() < warmupEnd)
        {
            var refreshesBeforeAdvance = RefreshCount;
            await WaitUntilWaitIsRegisteredAsync();
            await Assert.That(_clock.LastTimerDueTime)
                .IsEqualTo(WorkloadHostnameIndexBackgroundService.WarmupInterval);

            _clock.Advance(WorkloadHostnameIndexBackgroundService.WarmupInterval);
            await WaitUntilAsync(() => RefreshCount > refreshesBeforeAdvance,
                $"the warmup refresh number {refreshesBeforeAdvance + 1} did not run after the clock advanced");
            await Assert.That(RefreshCount).IsEqualTo(refreshesBeforeAdvance + 1);
        }

        await WaitUntilWaitIsRegisteredAsync();
        await Assert.That(_clock.LastTimerDueTime).IsEqualTo(TimeSpan.FromMinutes(5));
    }

    private Task WaitUntilWaitIsRegisteredAsync()
    {
        var expectedTimers = RefreshCount;
        return WaitUntilAsync(() => _clock.TimersCreated >= expectedTimers,
            $"the service did not register its wait after refresh number {expectedTimers}");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string failure)
    {
        var until = DateTime.UtcNow + Deadline;
        while (!condition())
        {
            if (DateTime.UtcNow >= until)
            {
                throw new TimeoutException($"Within {Deadline.TotalSeconds}s {failure}");
            }

            await Task.Delay(20);
        }
    }
}

internal sealed class TimerCountingTimeProvider : FakeTimeProvider
{
    private int _timersCreated;
    private long _lastTimerDueTimeTicks;

    public int TimersCreated => Volatile.Read(ref _timersCreated);

    public TimeSpan LastTimerDueTime => TimeSpan.FromTicks(Interlocked.Read(ref _lastTimerDueTimeTicks));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        Interlocked.Exchange(ref _lastTimerDueTimeTicks, dueTime.Ticks);
        Interlocked.Increment(ref _timersCreated);
        return timer;
    }
}
