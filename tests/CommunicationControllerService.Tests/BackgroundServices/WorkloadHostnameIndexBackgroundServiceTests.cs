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

    private readonly FakeTimeProvider _clock = new();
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
        await WaitUntilAsync(() => RefreshCount >= 1);
        await AdvancePastTheWarmupWindowAsync();

        var refreshesAfterWarmup = RefreshCount;
        await Task.Delay(QuietPeriod);
        await Assert.That(RefreshCount).IsEqualTo(refreshesAfterWarmup);

        signal.RequestRefresh("tenant started by the setup retry loop");
        await WaitUntilAsync(() => RefreshCount > refreshesAfterWarmup);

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
        await WaitUntilAsync(() => RefreshCount >= 1);
        await AdvancePastTheWarmupWindowAsync();

        var refreshesAfterWarmup = RefreshCount;
        _clock.Advance(TimeSpan.FromMinutes(5));
        await WaitUntilAsync(() => RefreshCount > refreshesAfterWarmup);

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
        var until = DateTime.UtcNow + Deadline;
        var refreshesSeen = RefreshCount;
        var lastRefreshAfterWarmup = false;
        while (!lastRefreshAfterWarmup && DateTime.UtcNow < until)
        {
            _clock.Advance(WorkloadHostnameIndexBackgroundService.WarmupInterval);
            await Task.Delay(20);
            if (RefreshCount > refreshesSeen)
            {
                refreshesSeen = RefreshCount;
                lastRefreshAfterWarmup = _clock.GetUtcNow() >= warmupEnd;
            }
        }

        if (!lastRefreshAfterWarmup)
        {
            throw new TimeoutException("The warmup polling did not reach the end of the warmup window");
        }

        await Task.Delay(QuietPeriod);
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
