using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Microsoft.Extensions.Time.Testing;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     The signal that lets a tenant started late pull the next hostname index refresh forward instead of waiting
///     for the regular interval.
/// </summary>
internal class WorkloadHostnameIndexRefreshSignalTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Test]
    public async Task AWaiterWithNoRequestPendingReturnsFalseWhenTheIntervalElapses()
    {
        var clock = new FakeTimeProvider();
        using var signal = new WorkloadHostnameIndexRefreshSignal(clock);

        var waiting = signal.WaitForRefreshAsync(Interval, CancellationToken.None);
        clock.Advance(Interval);

        await Assert.That(await waiting.WaitAsync(Deadline)).IsFalse();
    }

    [Test]
    public async Task ARequestWakesAWaiterWithoutTheIntervalElapsing()
    {
        var clock = new FakeTimeProvider();
        using var signal = new WorkloadHostnameIndexRefreshSignal(clock);

        var waiting = signal.WaitForRefreshAsync(Interval, CancellationToken.None);
        signal.RequestRefresh("tenant started");

        await Assert.That(await waiting.WaitAsync(Deadline)).IsTrue();
    }

    [Test]
    public async Task ARequestMadeBeforeAnyoneWaitsIsStillHonoured()
    {
        using var signal = new WorkloadHostnameIndexRefreshSignal(new FakeTimeProvider());

        signal.RequestRefresh("tenant started while a refresh was running");
        var requested = await signal.WaitForRefreshAsync(Interval, CancellationToken.None).WaitAsync(Deadline);

        await Assert.That(requested).IsTrue();
    }

    [Test]
    public async Task SeveralRequestsCollapseIntoOneRefresh()
    {
        var clock = new FakeTimeProvider();
        using var signal = new WorkloadHostnameIndexRefreshSignal(clock);

        signal.RequestRefresh("first tenant started");
        signal.RequestRefresh("second tenant started");
        var firstWait = await signal.WaitForRefreshAsync(Interval, CancellationToken.None).WaitAsync(Deadline);
        var secondWaiting = signal.WaitForRefreshAsync(Interval, CancellationToken.None);
        clock.Advance(Interval);

        await Assert.That(firstWait).IsTrue();
        await Assert.That(await secondWaiting.WaitAsync(Deadline)).IsFalse();
    }

    [Test]
    public async Task AStoppingWaiterIsCanceled()
    {
        using var signal = new WorkloadHostnameIndexRefreshSignal(new FakeTimeProvider());
        using var stopping = new CancellationTokenSource();

        var waiting = signal.WaitForRefreshAsync(Interval, stopping.Token);
        await stopping.CancelAsync();

        await Assert.That(async () => await waiting.WaitAsync(Deadline)).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task RequestingARefreshAfterDisposalIsIgnored()
    {
        var signal = new WorkloadHostnameIndexRefreshSignal(new FakeTimeProvider());
        signal.Dispose();

        await Assert.That(() => signal.RequestRefresh("tenant started during shutdown")).ThrowsNothing();
    }
}
