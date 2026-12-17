using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     AB#11118: deploy, undeploy and chart version writes of one workload never run at the same time; other workloads
///     are not held up, and the lock keeps no entry once nobody waits.
/// </summary>
internal class WorkloadOperationLockTests
{
    private const string TenantId = "tenantId";

    [Test]
    public async Task SameWorkload_SecondWaitsUntilTheFirstReleases()
    {
        var sut = new WorkloadOperationLock();
        var workloadRtId = OctoObjectId.GenerateNewId();

        var first = await sut.AcquireAsync(TenantId, workloadRtId);
        var second = sut.AcquireAsync(TenantId, workloadRtId);
        await Task.Delay(100);

        await Assert.That(second.IsCompleted).IsFalse();
        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        await Assert.That(sut.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task OtherWorkloadOrTenant_DoesNotWait()
    {
        var sut = new WorkloadOperationLock();
        var workloadRtId = OctoObjectId.GenerateNewId();

        using var held = await sut.AcquireAsync(TenantId, workloadRtId);
        var otherWorkload = sut.AcquireAsync(TenantId, OctoObjectId.GenerateNewId());
        var otherTenant = sut.AcquireAsync("otherTenant", workloadRtId);

        (await otherWorkload.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        (await otherTenant.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        await Assert.That(sut.TrackedCount).IsEqualTo(1);
    }

    [Test]
    public async Task CanceledWait_LeavesNoEntryAndDoesNotTakeTheLock()
    {
        var sut = new WorkloadOperationLock();
        var workloadRtId = OctoObjectId.GenerateNewId();
        var held = await sut.AcquireAsync(TenantId, workloadRtId);
        using var cts = new CancellationTokenSource();

        var waiting = sut.AcquireAsync(TenantId, workloadRtId, cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => waiting);
        held.Dispose();
        await Assert.That(sut.TrackedCount).IsEqualTo(0);
        (await sut.AcquireAsync(TenantId, workloadRtId).WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }

    [Test]
    public async Task DisposingTwice_ReleasesOnce()
    {
        var sut = new WorkloadOperationLock();
        var workloadRtId = OctoObjectId.GenerateNewId();

        var first = await sut.AcquireAsync(TenantId, workloadRtId);
        var second = sut.AcquireAsync(TenantId, workloadRtId);
        first.Dispose();
        var secondHandle = await second.WaitAsync(TimeSpan.FromSeconds(5));
        first.Dispose();
        var third = sut.AcquireAsync(TenantId, workloadRtId);
        await Task.Delay(100);

        await Assert.That(third.IsCompleted).IsFalse();
        secondHandle.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }
}
