using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs;

internal class OperatorConnectionManagerTests
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";
    // 24-char lowercase hex — shape of an actual OctoObjectId.
    private const string DeploymentSiteRtIdX = "65d5c447b420da3fb12381bc";
    private const string DeploymentSiteRtIdY = "67e10c0bfe3e19891bbfd261";
    private const string WorkloadRtId1 = "667ac108ef60ca86e830e47e";
    private const string WorkloadRtId2 = "686e0f17196fcd3c42ed8c77";

    private static OperatorConnectionManager CreateSut() =>
        new(Substitute.For<IHubContext<OperatorHub>>(), TestOperatorGuards.LogOnly());

    [Test]
    public async Task LastOperatorRegisteredAt_NoOperator_IsNull()
    {
        var sut = new OperatorConnectionManager(Substitute.For<IHubContext<OperatorHub>>(), TestOperatorGuards.LogOnly(),
            new FixedTimeProvider(new DateTime(2026, 10, 10, 16, 0, 0, DateTimeKind.Utc)));

        await Assert.That(sut.LastOperatorRegisteredAt).IsNull();
    }

    [Test]
    public async Task LastOperatorRegisteredAt_FollowsTheLatestRegistration_AndSurvivesRemoval()
    {
        var clock = new FixedTimeProvider(new DateTime(2026, 10, 10, 16, 0, 0, DateTimeKind.Utc));
        var sut = new OperatorConnectionManager(Substitute.For<IHubContext<OperatorHub>>(), TestOperatorGuards.LogOnly(), clock);

        sut.AddOperator("conn-1");
        clock.UtcNow = clock.UtcNow.AddMinutes(2);
        sut.AddOperator("conn-2");
        sut.RemoveOperator("conn-2");

        // A disconnect is not a registration: the quiet period must not restart because an operator left.
        await Assert.That(sut.LastOperatorRegisteredAt).IsEqualTo(new DateTimeOffset(clock.UtcNow, TimeSpan.Zero));
    }

    private static DeployedDeploymentSiteDto PoolDto(string tenantId, string poolRtId) =>
        new() { TenantId = tenantId, DeploymentSiteRtId = poolRtId };

    [Test]
    public async Task GetDeployedPoolsForTenant_NeverNotified_ReturnsEmpty()
    {
        var sut = CreateSut();

        var deploymentSites = sut.GetDeployedDeploymentSitesForTenant(TenantA);

        await Assert.That(deploymentSites).IsNotNull();
        await Assert.That(deploymentSites.Count).IsEqualTo(0);
    }

    [Test]
    public async Task NotifyPoolDeployedAsync_TracksPool()
    {
        var sut = CreateSut();

        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantA, DeploymentSiteRtIdX));

        var deploymentSites = sut.GetDeployedDeploymentSitesForTenant(TenantA);
        await Assert.That(deploymentSites.Count).IsEqualTo(1);
        await Assert.That(deploymentSites.Contains(DeploymentSiteRtIdX)).IsTrue();
    }

    [Test]
    public async Task NotifyPoolDeployedAsync_DuplicatePool_TrackedOnce()
    {
        var sut = CreateSut();

        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantA, DeploymentSiteRtIdX));
        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantA, DeploymentSiteRtIdX));

        await Assert.That(sut.GetDeployedDeploymentSitesForTenant(TenantA).Count).IsEqualTo(1);
    }

    [Test]
    public async Task NotifyPoolUndeployedAsync_RemovesTrackedPool()
    {
        var sut = CreateSut();
        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantA, DeploymentSiteRtIdX));

        await sut.NotifyDeploymentSiteUndeployedAsync(TenantA, DeploymentSiteRtIdX);

        await Assert.That(sut.GetDeployedDeploymentSitesForTenant(TenantA).Count).IsEqualTo(0);
    }

    [Test]
    public async Task NotifyPoolUndeployedAsync_UnknownPool_NoOp()
    {
        var sut = CreateSut();

        await sut.NotifyDeploymentSiteUndeployedAsync(TenantA, DeploymentSiteRtIdX);

        await Assert.That(sut.GetDeployedDeploymentSitesForTenant(TenantA).Count).IsEqualTo(0);
    }

    [Test]
    public async Task GetDeployedPoolsForTenant_IsolatesTenants()
    {
        var sut = CreateSut();
        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantA, DeploymentSiteRtIdX));
        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantB, DeploymentSiteRtIdY));

        var poolsA = sut.GetDeployedDeploymentSitesForTenant(TenantA);
        var poolsB = sut.GetDeployedDeploymentSitesForTenant(TenantB);

        await Assert.That(poolsA.Contains(DeploymentSiteRtIdX)).IsTrue();
        await Assert.That(poolsA.Contains(DeploymentSiteRtIdY)).IsFalse();
        await Assert.That(poolsB.Contains(DeploymentSiteRtIdY)).IsTrue();
        await Assert.That(poolsB.Contains(DeploymentSiteRtIdX)).IsFalse();
    }

    [Test]
    public async Task GetDeployedPools_AcrossTenants_ReturnsAll()
    {
        var sut = CreateSut();
        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantA, DeploymentSiteRtIdX));
        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantB, DeploymentSiteRtIdY));

        var all = sut.GetDeployedDeploymentSites().ToArray();

        await Assert.That(all.Length).IsEqualTo(2);
        await Assert.That(all.Any(p => p.TenantId == TenantA && p.DeploymentSiteRtId == DeploymentSiteRtIdX)).IsTrue();
        await Assert.That(all.Any(p => p.TenantId == TenantB && p.DeploymentSiteRtId == DeploymentSiteRtIdY)).IsTrue();
    }

    [Test]
    public async Task NotifyPoolUndeployedAsync_LastPoolForTenant_RemovesTenantBucket()
    {
        var sut = CreateSut();
        await sut.NotifyDeploymentSiteDeployedAsync(PoolDto(TenantA, DeploymentSiteRtIdX));

        await sut.NotifyDeploymentSiteUndeployedAsync(TenantA, DeploymentSiteRtIdX);

        await Assert.That(sut.GetDeployedDeploymentSites()).IsEmpty();
        await Assert.That(sut.GetDeployedDeploymentSitesForTenant(TenantA)).IsEmpty();
    }

    // ---- Workload tracking ----

    private static WorkloadDeployedDto WorkloadDeploy(string tenantId, string poolRtId,
        string workloadRtId, string workloadName, WorkloadTypeDto type = WorkloadTypeDto.Adapter) =>
        new()
        {
            TenantId = tenantId,
            DeploymentSiteRtId = poolRtId,
            WorkloadRtId = workloadRtId,
            WorkloadName = workloadName,
            WorkloadType = type,
            ChartName = "test-chart",
            ChartVersion = "1.0.0",
        };

    [Test]
    public async Task NotifyWorkloadDeployedAsync_TracksWorkload()
    {
        var sut = CreateSut();

        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, DeploymentSiteRtIdX, WorkloadRtId1, "wl-1"));

        var tracked = sut.GetDeployedWorkloadsForTenant(TenantA);
        await Assert.That(tracked.Count).IsEqualTo(1);
        await Assert.That(tracked.Any(w => w.DeploymentSiteRtId == DeploymentSiteRtIdX && w.WorkloadRtId == WorkloadRtId1)).IsTrue();
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_PreservesWorkloadType()
    {
        var sut = CreateSut();

        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, DeploymentSiteRtIdX,
            WorkloadRtId1, "app-1", WorkloadTypeDto.Application));

        var tracked = sut.GetDeployedWorkloadsForTenant(TenantA);
        await Assert.That(tracked.Single().WorkloadType).IsEqualTo(WorkloadTypeDto.Application);
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_SameWorkloadTwice_TrackedOnce()
    {
        // Same workload RtId should overwrite (idempotent re-deploy).
        var sut = CreateSut();

        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, DeploymentSiteRtIdX, WorkloadRtId1, "wl-1"));
        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, DeploymentSiteRtIdX, WorkloadRtId1, "wl-1"));

        await Assert.That(sut.GetDeployedWorkloadsForTenant(TenantA).Count).IsEqualTo(1);
    }

    [Test]
    public async Task NotifyWorkloadUndeployedAsync_RemovesTrackedWorkload()
    {
        var sut = CreateSut();
        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, DeploymentSiteRtIdX, WorkloadRtId1, "wl-1"));

        await sut.NotifyWorkloadUndeployedAsync(new WorkloadUndeployedDto
        {
            TenantId = TenantA,
            DeploymentSiteRtId = DeploymentSiteRtIdX,
            WorkloadRtId = WorkloadRtId1,
            WorkloadName = "wl-1",
            WorkloadType = WorkloadTypeDto.Adapter,
        });

        await Assert.That(sut.GetDeployedWorkloadsForTenant(TenantA)).IsEmpty();
    }

    [Test]
    public async Task GetDeployedWorkloadsForTenant_IsolatesTenants()
    {
        var sut = CreateSut();
        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, DeploymentSiteRtIdX, WorkloadRtId1, "wl-1"));
        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantB, DeploymentSiteRtIdY, WorkloadRtId2, "wl-2"));

        var trackedA = sut.GetDeployedWorkloadsForTenant(TenantA);
        var trackedB = sut.GetDeployedWorkloadsForTenant(TenantB);

        await Assert.That(trackedA.Any(w => w.WorkloadRtId == WorkloadRtId1)).IsTrue();
        await Assert.That(trackedA.Any(w => w.WorkloadRtId == WorkloadRtId2)).IsFalse();
        await Assert.That(trackedB.Any(w => w.WorkloadRtId == WorkloadRtId2)).IsTrue();
        await Assert.That(trackedB.Any(w => w.WorkloadRtId == WorkloadRtId1)).IsFalse();
    }

    [Test]
    public async Task NotifyWorkloadUndeployedAsync_LastWorkloadForTenant_RemovesTenantBucket()
    {
        var sut = CreateSut();
        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, DeploymentSiteRtIdX, WorkloadRtId1, "wl-1"));

        await sut.NotifyWorkloadUndeployedAsync(new WorkloadUndeployedDto
        {
            TenantId = TenantA,
            DeploymentSiteRtId = DeploymentSiteRtIdX,
            WorkloadRtId = WorkloadRtId1,
            WorkloadName = "wl-1",
            WorkloadType = WorkloadTypeDto.Adapter,
        });

        await Assert.That(sut.GetDeployedWorkloadsForTenant(TenantA)).IsEmpty();
    }

    [Test]
    public async Task GetDeployedWorkloadsForTenant_NoneTracked_ReturnsEmpty()
    {
        var sut = CreateSut();
        await Assert.That(sut.GetDeployedWorkloadsForTenant(TenantA)).IsEmpty();
    }

    // ---- Workload routing (regression for cross-cluster broadcast bug) ----

    private const string ConnCentral = "conn-central";
    private const string ConnEdge = "conn-edge";
    private const string CloudPoolRtId = "65d5c447b420da3fb12381cc";
    private const string EdgePoolRtId = "65d5c447b420da3fb12381ee";

    private static (OperatorConnectionManager Sut, IHubContext<OperatorHub> Hub,
        ISingleClientProxy CentralProxy, ISingleClientProxy EdgeProxy) CreateRoutingSut()
    {
        var hub = Substitute.For<IHubContext<OperatorHub>>();
        var centralProxy = Substitute.For<ISingleClientProxy>();
        var edgeProxy = Substitute.For<ISingleClientProxy>();
        hub.Clients.Client(ConnCentral).Returns(centralProxy);
        hub.Clients.Client(ConnEdge).Returns(edgeProxy);
        return (new OperatorConnectionManager(hub, TestOperatorGuards.LogOnly()), hub, centralProxy, edgeProxy);
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_RoutesOnlyToOperatorOwningTheTargetPool()
    {
        // Regression: deploying a workload assigned to an edge deploymentSite while a
        // central operator is also connected used to fan the event out to
        // both operators. The central operator would happily helm-install
        // the chart in its own namespace and report success, overwriting
        // the edge operator's failure on the runtime entity. Now workload
        // events must hit only the operator that registered the deploymentSite.
        var (sut, _, centralProxy, edgeProxy) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        sut.AddOperator(ConnEdge);
        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        sut.RegisterDeploymentSiteForConnection(ConnEdge, TenantA, EdgePoolRtId);

        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, EdgePoolRtId,
            WorkloadRtId1, "modbus-pv"));

        await edgeProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadDeployedAsync),
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>());
        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(
            default!, default!, default);
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_NoOperatorOwnsPool_DoesNotSend()
    {
        var (sut, _, centralProxy, edgeProxy) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        sut.AddOperator(ConnEdge);
        // Neither operator has claimed deploymentSite-orphan — must not fan out.
        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        sut.RegisterDeploymentSiteForConnection(ConnEdge, TenantA, EdgePoolRtId);

        const string orphanPoolRtId = "65d5c447b420da3fb12381ff";
        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, orphanPoolRtId,
            WorkloadRtId1, "wl-1"));

        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
        await edgeProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Test]
    public async Task NotifyWorkloadUndeployedAsync_RoutesOnlyToOperatorOwningTheTargetPool()
    {
        var (sut, _, centralProxy, edgeProxy) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        sut.AddOperator(ConnEdge);
        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        sut.RegisterDeploymentSiteForConnection(ConnEdge, TenantA, EdgePoolRtId);

        await sut.NotifyWorkloadUndeployedAsync(new WorkloadUndeployedDto
        {
            TenantId = TenantA,
            DeploymentSiteRtId = EdgePoolRtId,
            WorkloadRtId = WorkloadRtId1,
            WorkloadName = "modbus-pv",
            WorkloadType = WorkloadTypeDto.Adapter,
        });

        await edgeProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadUndeployedAsync),
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>());
        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(
            default!, default!, default);
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_TracksWorkloadEvenWhenNoOperatorRegistered()
    {
        // Tracking is the source of truth for the tenant-delete cascade;
        // it must happen even when no operator currently owns the deploymentSite
        // (e.g. the operator disconnected between deploy and cascade).
        var sut = CreateSut();

        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, DeploymentSiteRtIdX, WorkloadRtId1, "wl-1"));

        var tracked = sut.GetDeployedWorkloadsForTenant(TenantA);
        await Assert.That(tracked.Count).IsEqualTo(1);
    }

    [Test]
    public async Task GetOperatorMode_NeverSet_ReturnsNull()
    {
        var sut = CreateSut();

        await Assert.That(sut.GetOperatorMode("conn-1")).IsNull();
    }

    [Test]
    public async Task SetOperatorMode_True_Roundtrips()
    {
        var sut = CreateSut();

        sut.SetOperatorMode("conn-1", true);

        // Wrap bool? comparison in an expression to dodge the TUnit
        // .IsEqualTo(true)/.IsEqualTo(false) analyzer.
        await Assert.That(sut.GetOperatorMode("conn-1") == true).IsTrue();
    }

    [Test]
    public async Task SetOperatorMode_False_Roundtrips()
    {
        var sut = CreateSut();

        sut.SetOperatorMode("conn-1", false);

        await Assert.That(sut.GetOperatorMode("conn-1") == false).IsTrue();
    }

    [Test]
    public async Task SetOperatorMode_Null_ClearsPriorValue()
    {
        // Legacy operator: setting null must remove any prior entry so
        // GetOperatorMode returns null and the hub skips enforcement.
        var sut = CreateSut();
        sut.SetOperatorMode("conn-1", true);

        sut.SetOperatorMode("conn-1", null);

        await Assert.That(sut.GetOperatorMode("conn-1")).IsNull();
    }

    [Test]
    public async Task RemoveOperator_ClearsOperatorMode()
    {
        // Same connection id reused after a reconnect must not inherit the
        // previous incarnation's mode.
        var sut = CreateSut();
        sut.AddOperator("conn-1");
        sut.SetOperatorMode("conn-1", false);

        sut.RemoveOperator("conn-1");

        await Assert.That(sut.GetOperatorMode("conn-1")).IsNull();
    }

    // ---- Pending workload notifications (AB#4371) ----

    private static WorkloadUndeployedDto WorkloadUndeploy(string tenantId, string poolRtId,
        string workloadRtId, string workloadName) =>
        new()
        {
            TenantId = tenantId,
            DeploymentSiteRtId = poolRtId,
            WorkloadRtId = workloadRtId,
            WorkloadName = workloadName,
            WorkloadType = WorkloadTypeDto.Adapter,
        };

    [Test]
    public async Task NotifyWorkloadUndeployedAsync_NoOwner_IsReplayedWhenThePoolRegisters()
    {
        // The prod-1 incident (AB#4371): undeploy fired while the deploymentSite was
        // orphaned used to be dropped, leaving the helm release running
        // forever. It must be queued and replayed on deploymentSite registration.
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);

        await sut.NotifyWorkloadUndeployedAsync(
            WorkloadUndeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));
        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);

        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadUndeployedAsync),
            Arg.Is<object?[]>(args =>
                args.Length == 1
                && ((WorkloadUndeployedDto)args[0]!).WorkloadRtId == WorkloadRtId1),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_NoOwner_IsReplayedWhenThePoolRegisters()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);

        await sut.NotifyWorkloadDeployedAsync(
            WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));

        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadDeployedAsync),
            Arg.Is<object?[]>(args =>
                args.Length == 1
                && ((WorkloadDeployedDto)args[0]!).WorkloadRtId == WorkloadRtId1),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task PendingNotifications_UndeploySupersedesQueuedDeployOfSameWorkload()
    {
        // Deploy then undeploy while orphaned: only the undeploy may be
        // replayed — replaying the stale deploy after the undeploy would
        // resurrect the helm release.
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);

        await sut.NotifyWorkloadDeployedAsync(
            WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));
        await sut.NotifyWorkloadUndeployedAsync(
            WorkloadUndeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));

        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadUndeployedAsync),
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>());
        await centralProxy.DidNotReceive().SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadDeployedAsync),
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task FlushPendingWorkloadNotificationsAsync_NothingPending_NoOp()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);

        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Test]
    public async Task FlushPendingWorkloadNotificationsAsync_SecondFlush_DoesNotReplayTwice()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        await sut.NotifyWorkloadUndeployedAsync(
            WorkloadUndeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));

        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);
        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadUndeployedAsync),
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task PendingNotifications_ScopedToPool_FlushOfOtherPoolSendsNothing()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        await sut.NotifyWorkloadUndeployedAsync(
            WorkloadUndeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));

        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, EdgePoolRtId);

        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Test]
    public async Task FlushPendingWorkloadNotificationsAsync_SendFails_NotificationIsRequeued()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        await sut.NotifyWorkloadUndeployedAsync(
            WorkloadUndeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));

        centralProxy.SendCoreAsync(default!, default!, default)
            .ReturnsForAnyArgs(
                _ => Task.FromException(new InvalidOperationException("connection gone")),
                _ => Task.CompletedTask);

        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);
        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.Received(2).SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadUndeployedAsync),
            Arg.Any<object?[]>(),
            Arg.Any<CancellationToken>());
    }

    // ---- Workload scale routing + pending queue (AB#4916 / AB#4917) ----

    private static ScaleWorkloadDto WorkloadScale(string tenantId, string poolRtId,
        string workloadRtId, string workloadName, int replicas) =>
        new()
        {
            TenantId = tenantId,
            DeploymentSiteRtId = poolRtId,
            WorkloadRtId = workloadRtId,
            WorkloadName = workloadName,
            WorkloadType = WorkloadTypeDto.Adapter,
            Replicas = replicas,
        };

    [Test]
    public async Task NotifyWorkloadScaleAsync_RoutesOnlyToOperatorOwningTheTargetPool()
    {
        // Same deploymentSite-scoped routing contract as deploy/undeploy: a central and
        // an edge operator can both be connected — only the deploymentSite owner may
        // receive the scale request.
        var (sut, _, centralProxy, edgeProxy) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        sut.AddOperator(ConnEdge);
        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        sut.RegisterDeploymentSiteForConnection(ConnEdge, TenantA, EdgePoolRtId);

        await sut.NotifyWorkloadScaleAsync(WorkloadScale(TenantA, CloudPoolRtId,
            WorkloadRtId1, "mesh-adapter", 0));

        await centralProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.ScaleWorkloadAsync),
            Arg.Is<object?[]>(args =>
                args.Length == 1
                && ((ScaleWorkloadDto)args[0]!).WorkloadRtId == WorkloadRtId1
                && ((ScaleWorkloadDto)args[0]!).Replicas == 0),
            Arg.Any<CancellationToken>());
        await edgeProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(
            default!, default!, default);
    }

    [Test]
    public async Task NotifyWorkloadScaleAsync_NoOwner_IsReplayedAsScaleWorkloadWhenThePoolRegisters()
    {
        // AB#4371 contract extended to scale: a scale fired while the deploymentSite is
        // transiently orphaned must be queued and replayed — a dropped scale-1
        // leaves a wake gate waiting for its full budget.
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);

        await sut.NotifyWorkloadScaleAsync(WorkloadScale(TenantA, CloudPoolRtId,
            WorkloadRtId1, "mesh-adapter", 1));
        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);

        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.ScaleWorkloadAsync),
            Arg.Is<object?[]>(args =>
                args.Length == 1
                && ((ScaleWorkloadDto)args[0]!).WorkloadRtId == WorkloadRtId1
                && ((ScaleWorkloadDto)args[0]!).Replicas == 1),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task PendingNotifications_QueuedDeployAndScaleOfSameWorkload_BothSurviveAndReplay()
    {
        // The scale is queued under a scale-specific key ("{rtId}::scale") so it
        // never supersedes a queued deploy/undeploy of the same workload in the
        // last-wins map — both must survive and both must be replayed.
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);

        await sut.NotifyWorkloadDeployedAsync(
            WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));
        await sut.NotifyWorkloadScaleAsync(WorkloadScale(TenantA, CloudPoolRtId,
            WorkloadRtId1, "mesh-adapter", 1));

        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.WorkloadDeployedAsync),
            Arg.Is<object?[]>(args =>
                args.Length == 1
                && ((WorkloadDeployedDto)args[0]!).WorkloadRtId == WorkloadRtId1),
            Arg.Any<CancellationToken>());
        await centralProxy.Received(1).SendCoreAsync(
            nameof(IOperatorHubCallbacks.ScaleWorkloadAsync),
            Arg.Is<object?[]>(args =>
                args.Length == 1
                && ((ScaleWorkloadDto)args[0]!).WorkloadRtId == WorkloadRtId1
                && ((ScaleWorkloadDto)args[0]!).Replicas == 1),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task NotifyWorkloadScaleAsync_DoesNotTouchDeployedWorkloadTracking()
    {
        // Scaling does not change what is deployed — a hibernated workload keeps
        // its helm release and must still be covered by the tenant-delete
        // cascade, so the tracking map must stay exactly as the deploy left it.
        var (sut, _, _, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        await sut.NotifyWorkloadDeployedAsync(
            WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "mesh-adapter"));

        await sut.NotifyWorkloadScaleAsync(WorkloadScale(TenantA, CloudPoolRtId,
            WorkloadRtId1, "mesh-adapter", 0));
        await sut.NotifyWorkloadScaleAsync(WorkloadScale(TenantA, CloudPoolRtId,
            WorkloadRtId2, "other-workload", 1));

        var tracked = sut.GetDeployedWorkloadsForTenant(TenantA);
        await Assert.That(tracked.Count).IsEqualTo(1);
        await Assert.That(tracked.Single().WorkloadRtId).IsEqualTo(WorkloadRtId1);
    }

    // Workload kinds per connection: an operator that did not declare a kind (an older build) never receives it,
    // because it would deploy it under a default - an agent host as an adapter.

    [Test]
    public async Task SupportsWorkloadType_UndeclaredConnection_KnowsOnlyTheLegacyKinds()
    {
        var sut = CreateSut();
        sut.AddOperator(ConnCentral);

        await Assert.That(sut.SupportsWorkloadType(ConnCentral, WorkloadTypeDto.Adapter)).IsTrue();
        await Assert.That(sut.SupportsWorkloadType(ConnCentral, WorkloadTypeDto.Application)).IsTrue();
        await Assert.That(sut.SupportsWorkloadType(ConnCentral, WorkloadTypeDto.AdapterPool)).IsTrue();
        await Assert.That(sut.SupportsWorkloadType(ConnCentral, WorkloadTypeDto.AgentHost)).IsFalse();
    }

    [Test]
    public async Task SupportsWorkloadType_Declared_FollowsTheDeclaration_AndIsForgottenOnDisconnect()
    {
        var sut = CreateSut();
        sut.AddOperator(ConnCentral);
        sut.SetSupportedWorkloadTypes(ConnCentral, [WorkloadTypeDto.Adapter, WorkloadTypeDto.AgentHost, (WorkloadTypeDto)42]);

        await Assert.That(sut.SupportsWorkloadType(ConnCentral, WorkloadTypeDto.AgentHost)).IsTrue();
        await Assert.That(sut.SupportsWorkloadType(ConnCentral, WorkloadTypeDto.Application)).IsFalse();
        await Assert.That(sut.SupportsWorkloadType(ConnCentral, (WorkloadTypeDto)42)).IsFalse();

        sut.RemoveOperator(ConnCentral);

        await Assert.That(sut.SupportsWorkloadType(ConnCentral, WorkloadTypeDto.AgentHost)).IsFalse();
    }

    [Test]
    public async Task GetWorkloadTypeRefusal_OwnerWithoutTheKind_Refuses_NoOwnerOrCapableOwner_DoesNot()
    {
        var sut = CreateSut();
        sut.AddOperator(ConnCentral);

        await Assert.That(sut.GetWorkloadTypeRefusal(TenantA, CloudPoolRtId, WorkloadTypeDto.AgentHost)).IsNull();

        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        // Never an empty text: the deploy path reads an empty value as no refusal.
        var refusal = sut.GetWorkloadTypeRefusal(TenantA, CloudPoolRtId, WorkloadTypeDto.AgentHost);
        await Assert.That(string.IsNullOrWhiteSpace(refusal)).IsFalse();
        await Assert.That(refusal!).Contains("does not support workloads of the kind AgentHost");
        await Assert.That(sut.GetWorkloadTypeRefusal(TenantA, CloudPoolRtId, WorkloadTypeDto.Adapter)).IsNull();

        sut.SetSupportedWorkloadTypes(ConnCentral, [WorkloadTypeDto.AgentHost]);
        await Assert.That(sut.GetWorkloadTypeRefusal(TenantA, CloudPoolRtId, WorkloadTypeDto.AgentHost)).IsNull();
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_AgentHostToAnUndeclaredOwner_IsNotSent()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);

        var outcome = await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1,
            "agent-host", WorkloadTypeDto.AgentHost));

        // AB#11118: the deploy path must learn that the event (and the rotated secret on it) was dropped.
        await Assert.That(outcome).IsEqualTo(WorkloadDeployNotificationOutcome.NotSent);
        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_NoOwner_IsQueued()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);

        var outcome = await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1,
            "agent-host", WorkloadTypeDto.AgentHost));

        await Assert.That(outcome).IsEqualTo(WorkloadDeployNotificationOutcome.Queued);
        await centralProxy.DidNotReceiveWithAnyArgs().SendCoreAsync(default!, default!, default);
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_EverySendFails_IsNotSent()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        sut.SetSupportedWorkloadTypes(ConnCentral, [WorkloadTypeDto.AgentHost]);
        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        centralProxy.SendCoreAsync(Arg.Any<string>(), Arg.Any<object?[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("connection gone")));

        var outcome = await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1,
            "agent-host", WorkloadTypeDto.AgentHost));

        await Assert.That(outcome).IsEqualTo(WorkloadDeployNotificationOutcome.NotSent);
    }

    [Test]
    public async Task NotifyWorkloadDeployedAsync_AgentHostToADeclaredOwner_IsSent()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        sut.SetSupportedWorkloadTypes(ConnCentral, [WorkloadTypeDto.Adapter, WorkloadTypeDto.AgentHost]);
        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);

        var outcome = await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1,
            "agent-host", WorkloadTypeDto.AgentHost));

        await Assert.That(outcome).IsEqualTo(WorkloadDeployNotificationOutcome.Sent);
        await centralProxy.Received(1).SendCoreAsync(nameof(IOperatorHubCallbacks.WorkloadDeployedAsync),
            Arg.Is<object?[]>(args => ((WorkloadDeployedDto)args[0]!).WorkloadType == WorkloadTypeDto.AgentHost),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task FlushPending_QueuedAgentHostDeploy_IsNotReplayedToAnUndeclaredOperator()
    {
        var (sut, _, centralProxy, _) = CreateRoutingSut();
        sut.AddOperator(ConnCentral);
        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId1, "agent-host",
            WorkloadTypeDto.AgentHost));
        await sut.NotifyWorkloadDeployedAsync(WorkloadDeploy(TenantA, CloudPoolRtId, WorkloadRtId2, "mesh-adapter"));

        sut.RegisterDeploymentSiteForConnection(ConnCentral, TenantA, CloudPoolRtId);
        await sut.FlushPendingWorkloadNotificationsAsync(ConnCentral, TenantA, CloudPoolRtId);

        await centralProxy.Received(1).SendCoreAsync(nameof(IOperatorHubCallbacks.WorkloadDeployedAsync),
            Arg.Is<object?[]>(args => ((WorkloadDeployedDto)args[0]!).WorkloadRtId == WorkloadRtId2),
            Arg.Any<CancellationToken>());
        await centralProxy.DidNotReceive().SendCoreAsync(nameof(IOperatorHubCallbacks.WorkloadDeployedAsync),
            Arg.Is<object?[]>(args => ((WorkloadDeployedDto)args[0]!).WorkloadRtId == WorkloadRtId1),
            Arg.Any<CancellationToken>());
    }
}
