using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;
using static Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs.OperatorHubIdentityFilterTests;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Hubs.OperatorHubTests;

/// <summary>
///     AB#10133 — the site binding of <c>/operatorHub</c>: what a connection may register, report on and receive is
///     decided by its operator identity, not by the mode it declares. One test per hub abuse case of the Bug (4, 5, 6,
///     9, 10, 11, 12 and the regression 7) with <c>OperatorHubIdentity:Mode=Enforce</c>, plus the LogOnly contract.
/// </summary>
internal class OperatorHubSiteBindingTests : IDisposable
{
    private const string ConnectionId = "conn-binding-1";
    private const string OtherTenant = "victim";
    private const string OtherSiteRtId = "6ad562f3ff7c40ff80275b84";
    private const string WorkloadRtId = "6ad562f3ff7c40ff80275b99";

    private readonly IOperatorConnectionManager _connectionManager = Substitute.For<IOperatorConnectionManager>();
    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly IDeploymentSiteService _deploymentSiteService = Substitute.For<IDeploymentSiteService>();
    private readonly ICommunicationEventService _eventService = Substitute.For<ICommunicationEventService>();
    private readonly IWorkloadLifecycleService _workloadLifecycleService = Substitute.For<IWorkloadLifecycleService>();
    private readonly Dictionary<object, object?> _items = new();
    private readonly OperatorHubIdentityOptions _options = IdentityOptions(OperatorHubIdentityMode.Enforce);
    private readonly OperatorHub _hub;

    public OperatorHubSiteBindingTests()
    {
        _hub = new OperatorHub(_connectionManager, _repository, _deploymentSiteService, Substitute.For<IShutdownState>(),
            _eventService, _workloadLifecycleService, Substitute.For<IAdapterPoolMirrorProvisioningService>(),
            new OperatorHubIdentityGuard(() => _options, SystemTenant));

        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns(ConnectionId);
        context.Items.Returns(_items);
        _hub.Context = context;
        _connectionManager.GetConnectionsForDeploymentSite(Arg.Any<string>(), Arg.Any<string>()).Returns([]);
    }

    public void Dispose()
    {
        _hub.Dispose();
        GC.SuppressFinalize(this);
    }

    private void GivenIdentity(OperatorIdentityKind kind, string? clientId) =>
        _items[OperatorIdentity.ItemKey] = new OperatorIdentity(kind, clientId,
            kind == OperatorIdentityKind.None ? "not_system_tenant" : null);

    private void GivenSite(string tenantId, string siteRtId, RtEnvironmentEnum environment) =>
        _repository.GetDeploymentSitesAsync(tenantId).Returns(new[]
        {
            new RtDeploymentSite
            {
                RtId = new OctoObjectId(siteRtId), CkTypeId = SystemCommunicationCkIds.RtCkDeploymentSiteTypeId,
                Name = "site", Environment = environment
            }
        });

    private void GivenWorkloadOnSite(string tenantId, string siteRtId, bool ownedByThisConnection)
    {
        _repository.GetDeploymentSiteForWorkloadAsync(tenantId, Arg.Any<OctoObjectId>()).Returns(new RtDeploymentSite
        {
            RtId = new OctoObjectId(siteRtId), CkTypeId = SystemCommunicationCkIds.RtCkDeploymentSiteTypeId,
            Name = "site", Environment = RtEnvironmentEnum.Cloud
        });
        _repository.GetWorkloadByRtIdAsync(tenantId, Arg.Any<OctoObjectId>()).Returns(new RtAdapter
        {
            RtId = new OctoObjectId(WorkloadRtId), CkTypeId = SystemCommunicationCkIds.RtCkAdapterTypeId
        });
        _connectionManager.GetConnectionsForDeploymentSite(tenantId, siteRtId)
            .Returns(ownedByThisConnection ? [ConnectionId] : ["the-real-operator"]);
    }

    private async Task AssertNothingRegisteredAsync()
    {
        _connectionManager.DidNotReceiveWithAnyArgs().RegisterDeploymentSiteForConnection(default!, default!, default!);
        await _deploymentSiteService.DidNotReceiveWithAnyArgs()
            .SetCommunicationStateOnlineAsync(default!, default!, default!);
        await _connectionManager.DidNotReceiveWithAnyArgs()
            .FlushPendingWorkloadNotificationsAsync(default!, default!, default!);
        await _deploymentSiteService.DidNotReceiveWithAnyArgs().ReconcilePendingWorkloadsAsync(default!, default!);
    }

    /// <summary>Abuse case 4: an edge identity registers a site of another tenant.</summary>
    [Test]
    public async Task AbuseCase4_EdgeIdentity_RegistersAnotherTenantsSite_IsRefusedAndNothingWritten()
    {
        GivenIdentity(OperatorIdentityKind.Edge, EdgeClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns(false);
        GivenSite(OtherTenant, OtherSiteRtId, RtEnvironmentEnum.Edge);

        await Assert.That(async () => await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId))
            .Throws<HubException>();

        await AssertNothingRegisteredAsync();
    }

    /// <summary>Abuse case 4: an edge identity registers another edge site of its own tenant.</summary>
    [Test]
    public async Task AbuseCase4_EdgeIdentity_RegistersAnotherEdgeSiteOfItsTenant_IsRefused()
    {
        GivenIdentity(OperatorIdentityKind.Edge, EdgeClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns(false);
        GivenSite(EdgeTenant, OtherSiteRtId, RtEnvironmentEnum.Edge);

        await Assert.That(async () => await _hub.RegisterDeploymentSiteAsync(EdgeTenant, OtherSiteRtId))
            .Throws<HubException>();

        await AssertNothingRegisteredAsync();
    }

    /// <summary>Abuse case 7 (regression): the edge identity registers its listed site; the central a Cloud site.</summary>
    [Test]
    public async Task AbuseCase7_BoundRegistrations_StillWork()
    {
        GivenIdentity(OperatorIdentityKind.Edge, EdgeClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns(false);
        GivenSite(EdgeTenant, EdgeSiteRtId, RtEnvironmentEnum.Edge);
        await _hub.RegisterDeploymentSiteAsync(EdgeTenant, EdgeSiteRtId);
        _connectionManager.Received(1).RegisterDeploymentSiteForConnection(ConnectionId, EdgeTenant, EdgeSiteRtId);

        GivenIdentity(OperatorIdentityKind.Central, CentralClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns(true);
        GivenSite(OtherTenant, OtherSiteRtId, RtEnvironmentEnum.Cloud);
        await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId);
        _connectionManager.Received(1).RegisterDeploymentSiteForConnection(ConnectionId, OtherTenant, OtherSiteRtId);
        await _connectionManager.Received(1).FlushPendingWorkloadNotificationsAsync(ConnectionId, OtherTenant,
            OtherSiteRtId);
    }

    /// <summary>Abuse case 5: status, progress and scale reports for a workload on a site this connection does not own.</summary>
    [Test]
    public async Task AbuseCase5_ReportsForAnUnownedSite_AreIgnored()
    {
        GivenIdentity(OperatorIdentityKind.Edge, EdgeClient);
        GivenWorkloadOnSite(OtherTenant, OtherSiteRtId, ownedByThisConnection: false);

        await _hub.ReportWorkloadDeploymentStatusAsync(new WorkloadDeploymentStatusDto
        {
            TenantId = OtherTenant, WorkloadRtId = WorkloadRtId, WorkloadName = "w", Success = true,
            InstalledChartVersion = "1.0.0"
        });
        await _hub.ReportWorkloadDeploymentProgressAsync(new WorkloadDeploymentProgressDto
        {
            TenantId = OtherTenant, WorkloadRtId = WorkloadRtId, WorkloadName = "w", Message = "m"
        });
        await _hub.ReportWorkloadScaleStatusAsync(new WorkloadScaleStatusDto
        {
            TenantId = OtherTenant, WorkloadRtId = WorkloadRtId, WorkloadName = "w", Replicas = 0, Success = true
        });

        await _repository.DidNotReceive().SetAdapterDeploymentStateAsync(Arg.Any<string>(), Arg.Any<RtEntityId>(),
            Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>());
        await _workloadLifecycleService.DidNotReceiveWithAnyArgs().OnScaleStatusReportedAsync(default!);
        // AB#10273: nor its installed chart version (the gate returns before any write).
        await _repository.DidNotReceiveWithAnyArgs().SetApplicationDeployedFromReportAsync(default!, default, default);
    }

    /// <summary>Abuse case 7 (regression): the owning connection's reports are still written.</summary>
    [Test]
    public async Task AbuseCase7_ReportsForAnOwnedSite_AreWritten()
    {
        GivenIdentity(OperatorIdentityKind.Central, CentralClient);
        GivenWorkloadOnSite(OtherTenant, OtherSiteRtId, ownedByThisConnection: true);

        await _hub.ReportWorkloadDeploymentStatusAsync(new WorkloadDeploymentStatusDto
        {
            TenantId = OtherTenant, WorkloadRtId = WorkloadRtId, WorkloadName = "w", Success = true
        });
        var scale = new WorkloadScaleStatusDto
        {
            TenantId = OtherTenant, WorkloadRtId = WorkloadRtId, WorkloadName = "w", Replicas = 1, Success = true
        };
        await _hub.ReportWorkloadScaleStatusAsync(scale);

        await _repository.Received(1).SetAdapterDeploymentStateAsync(OtherTenant, Arg.Any<RtEntityId>(),
            RtDeploymentStateEnum.Deployed, Arg.Any<string?>());
        await _workloadLifecycleService.Received(1).OnScaleStatusReportedAsync(scale);
    }

    /// <summary>Abuse case 6: only the central identity receives the cross-tenant site list, whatever the flag says.</summary>
    [Test]
    [Arguments(OperatorIdentityKind.Edge, EdgeClient)]
    [Arguments(OperatorIdentityKind.None, "ab10096-roleless")]
    public async Task AbuseCase6_NonCentralIdentity_DeclaringCentral_GetsNoSiteList(OperatorIdentityKind kind,
        string clientId)
    {
        GivenIdentity(kind, clientId);
        _connectionManager.GetDeployedDeploymentSites().Returns(
            [new DeployedDeploymentSiteDto { TenantId = OtherTenant, DeploymentSiteRtId = OtherSiteRtId }]);

        var declaredCentral = await _hub.RegisterOperatorAsync(true);
        var legacy = await _hub.RegisterOperatorAsync();

        await Assert.That(declaredCentral).IsEmpty();
        await Assert.That(legacy).IsEmpty();
    }

    [Test]
    public async Task AbuseCase7_CentralIdentity_GetsTheSiteList()
    {
        GivenIdentity(OperatorIdentityKind.Central, CentralClient);
        _connectionManager.GetDeployedDeploymentSites().Returns(
            [new DeployedDeploymentSiteDto { TenantId = OtherTenant, DeploymentSiteRtId = OtherSiteRtId }]);

        var sites = await _hub.RegisterOperatorAsync(true);

        await Assert.That(sites.Count()).IsEqualTo(1);
    }

    /// <summary>
    ///     AB#10133: the registration hands the connection's identity to the connection manager, which scopes the
    ///     tenant-crossing broadcasts by it (OperatorBroadcastScopeTests).
    /// </summary>
    [Test]
    [Arguments(OperatorIdentityKind.Central, CentralClient)]
    [Arguments(OperatorIdentityKind.Edge, EdgeClient)]
    [Arguments(OperatorIdentityKind.None, "ab10096-roleless")]
    public async Task Registration_RecordsTheConnectionIdentityForBroadcasts(OperatorIdentityKind kind, string clientId)
    {
        GivenIdentity(kind, clientId);

        await _hub.RegisterOperatorAsync(kind == OperatorIdentityKind.Central);

        Received.InOrder(() =>
        {
            _connectionManager.SetOperatorIdentity(ConnectionId,
                Arg.Is<OperatorIdentity>(i => i.Kind == kind && i.ClientId == clientId));
            _connectionManager.AddOperator(ConnectionId);
        });
    }

    /// <summary>Abuse case 9: a legacy operator (no declared mode) no longer bypasses the check.</summary>
    [Test]
    [Arguments(OperatorIdentityKind.None, "ab10096-roleless")]
    [Arguments(OperatorIdentityKind.Edge, EdgeClient)]
    public async Task AbuseCase9_LegacyMode_DoesNotBypassTheBinding(OperatorIdentityKind kind, string clientId)
    {
        GivenIdentity(kind, clientId);
        _connectionManager.GetOperatorMode(ConnectionId).Returns((bool?)null);
        GivenSite(OtherTenant, OtherSiteRtId, RtEnvironmentEnum.Edge);

        await Assert.That(async () => await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId))
            .Throws<HubException>();

        await AssertNothingRegisteredAsync();
    }

    /// <summary>Abuse case 9: in Enforce the legacy path checks that the site exists.</summary>
    [Test]
    public async Task AbuseCase9_LegacyMode_UnknownSite_IsRefused()
    {
        GivenIdentity(OperatorIdentityKind.Central, CentralClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns((bool?)null);
        _repository.GetDeploymentSitesAsync(OtherTenant).Returns(Array.Empty<RtDeploymentSite>());

        await Assert.That(async () => await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId))
            .Throws<HubException>();

        await AssertNothingRegisteredAsync();
    }

    /// <summary>Abuse case 10: the central identity registers an Edge site; an edge identity a Cloud site.</summary>
    [Test]
    public async Task AbuseCase10_EnvironmentFollowsTheIdentity_NotTheDeclaredMode()
    {
        GivenIdentity(OperatorIdentityKind.Central, CentralClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns((bool?)null);
        GivenSite(OtherTenant, OtherSiteRtId, RtEnvironmentEnum.Edge);
        await Assert.That(async () => await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId))
            .Throws<HubException>();

        // An edge identity listed for a site that turns out to be Cloud.
        _options.EdgeOperators[0].Sites.Add(new EdgeOperatorSiteOptions
        {
            TenantId = OtherTenant, DeploymentSiteRtId = OtherSiteRtId
        });
        GivenIdentity(OperatorIdentityKind.Edge, EdgeClient);
        GivenSite(OtherTenant, OtherSiteRtId, RtEnvironmentEnum.Cloud);
        await Assert.That(async () => await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId))
            .Throws<HubException>();

        await AssertNothingRegisteredAsync();
    }

    /// <summary>Abuse case 11: unregister of a site this connection did not register.</summary>
    [Test]
    public async Task AbuseCase11_UnregisterOfAnUnownedSite_IsIgnored()
    {
        GivenIdentity(OperatorIdentityKind.Edge, EdgeClient);
        _connectionManager.GetConnectionsForDeploymentSite(OtherTenant, OtherSiteRtId).Returns(["the-real-operator"]);

        await _hub.UnregisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId);

        _connectionManager.DidNotReceiveWithAnyArgs().UnregisterDeploymentSiteForConnection(default!, default!, default!);
        await _deploymentSiteService.DidNotReceiveWithAnyArgs().UnregisterDeploymentSiteOperatorAsync(default!, default!);
    }

    [Test]
    public async Task AbuseCase7_UnregisterOfAnOwnedSite_StillWorks()
    {
        GivenIdentity(OperatorIdentityKind.Edge, EdgeClient);
        _connectionManager.GetConnectionsForDeploymentSite(EdgeTenant, EdgeSiteRtId).Returns([ConnectionId]);

        await _hub.UnregisterDeploymentSiteAsync(EdgeTenant, EdgeSiteRtId);

        await _deploymentSiteService.Received(1).UnregisterDeploymentSiteOperatorAsync(EdgeTenant,
            Arg.Is<OctoObjectId>(id => id.ToString() == EdgeSiteRtId));
    }

    /// <summary>Abuse case 12: reverse-sync of deployed state from a non-central identity that declares mode true.</summary>
    [Test]
    public async Task AbuseCase12_ReportDeployedState_FromNonCentralIdentity_IsRefused()
    {
        GivenIdentity(OperatorIdentityKind.Edge, EdgeClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns(true);

        await Assert.That(async () => await _hub.ReportDeployedStateAsync([])).Throws<HubException>();

        await _deploymentSiteService.DidNotReceiveWithAnyArgs().RestoreDeployedStateAsync(default!, default!);
    }

    /// <summary>
    ///     The LogOnly contract: no outcome changes. An unbound connection still registers and reports (and the warning
    ///     is the inventory) - the window Thor's rollout keeps short.
    /// </summary>
    [Test]
    public async Task LogOnly_ChangesNoOutcome()
    {
        _options.Mode = OperatorHubIdentityMode.LogOnly;
        GivenIdentity(OperatorIdentityKind.None, "ab10096-roleless");
        _connectionManager.GetOperatorMode(ConnectionId).Returns(true);
        GivenSite(OtherTenant, OtherSiteRtId, RtEnvironmentEnum.Cloud);
        GivenWorkloadOnSite(OtherTenant, OtherSiteRtId, ownedByThisConnection: false);

        await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId);
        await _hub.ReportWorkloadDeploymentStatusAsync(new WorkloadDeploymentStatusDto
        {
            TenantId = OtherTenant, WorkloadRtId = WorkloadRtId, WorkloadName = "w", Success = true
        });

        _connectionManager.Received(1).RegisterDeploymentSiteForConnection(ConnectionId, OtherTenant, OtherSiteRtId);
        await _repository.Received(1).SetAdapterDeploymentStateAsync(OtherTenant, Arg.Any<RtEntityId>(),
            RtDeploymentStateEnum.Deployed, Arg.Any<string?>());
    }

    /// <summary>
    ///     Kassandra round 1: in LogOnly a legacy operator identity on a site of the wrong environment still registers
    ///     (no outcome changes), but the site is read so the inventory can name the mismatch Enforce would refuse.
    /// </summary>
    [Test]
    public async Task LogOnly_LegacyCentralIdentityOnAnEdgeSite_RegistersAndReadsTheSite()
    {
        _options.Mode = OperatorHubIdentityMode.LogOnly;
        GivenIdentity(OperatorIdentityKind.Central, CentralClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns((bool?)null);
        GivenSite(OtherTenant, OtherSiteRtId, RtEnvironmentEnum.Edge);

        await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId);

        await _repository.Received(1).GetDeploymentSitesAsync(OtherTenant);
        _connectionManager.Received(1).RegisterDeploymentSiteForConnection(ConnectionId, OtherTenant, OtherSiteRtId);
    }

    /// <summary>In LogOnly a missing site does not refuse a legacy operator identity either.</summary>
    [Test]
    public async Task LogOnly_LegacyIdentity_UnknownSite_StillRegisters()
    {
        _options.Mode = OperatorHubIdentityMode.LogOnly;
        GivenIdentity(OperatorIdentityKind.Central, CentralClient);
        _connectionManager.GetOperatorMode(ConnectionId).Returns((bool?)null);
        _repository.GetDeploymentSitesAsync(OtherTenant).Returns(Array.Empty<RtDeploymentSite>());

        await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId);

        _connectionManager.Received(1).RegisterDeploymentSiteForConnection(ConnectionId, OtherTenant, OtherSiteRtId);
    }

    /// <summary>A connection whose identity was never resolved (no filter) is no operator identity in Enforce.</summary>
    [Test]
    public async Task UnresolvedIdentity_IsRefused_WhenEnforcing()
    {
        _connectionManager.GetOperatorMode(ConnectionId).Returns(true);
        GivenSite(OtherTenant, OtherSiteRtId, RtEnvironmentEnum.Cloud);

        await Assert.That(async () => await _hub.RegisterDeploymentSiteAsync(OtherTenant, OtherSiteRtId))
            .Throws<HubException>();

        await AssertNothingRegisteredAsync();
    }
}
