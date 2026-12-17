using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.AspNetCore.SignalR;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.DeploymentSiteServiceTests;

/// <summary>
///     AB#6418 — a deployment site persisted Online that no operator connection owns is set Offline.
/// </summary>
internal class ReconcileOrphanedOnlineDeploymentSitesAsyncTests : PoolServiceTestsBase
{
    private static RtDeploymentSite Site(RtCommunicationStateEnum state)
    {
        var site = RtEntityCreator.CreateDeploymentSite();
        site.CommunicationState = state;
        return site;
    }

    private void ReturnSites(params RtDeploymentSite[] sites)
    {
        CommunicationRepository.GetDeploymentSitesAsync(TenantId).Returns(sites);
    }

    [Test]
    public async Task OnlineSiteWithoutOwner_IsSetOffline()
    {
        // The test-2 case: Online in the database, the controller restarted, nobody claimed it.
        var site = Site(RtCommunicationStateEnum.Online);
        ReturnSites(site);

        var count = await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await Assert.That(count).IsEqualTo(1);
        await CommunicationRepository.Received(1)
            .SetDeploymentSiteCommunicationStateAsync(TenantId, site.RtId, RtCommunicationStateEnum.Offline);
        await CommunicationEventService.Received(1)
            .StoreInformationEventAsync(TenantId, Arg.Any<string>(), Arg.Any<RtEntityId?>());
    }

    [Test]
    public async Task OnlineSiteWithOwningConnection_IsLeftAlone()
    {
        var site = Site(RtCommunicationStateEnum.Online);
        ReturnSites(site);
        OperatorConnectionManager.GetConnectionsForDeploymentSite(TenantId, site.RtId.ToString())
            .Returns(new[] { ConnectionId });

        var count = await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await Assert.That(count).IsEqualTo(0);
        await CommunicationRepository.DidNotReceiveWithAnyArgs()
            .SetDeploymentSiteCommunicationStateAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(),
                Arg.Any<RtCommunicationStateEnum>());
    }

    [Test]
    [Arguments(RtCommunicationStateEnum.Offline)]
    [Arguments(RtCommunicationStateEnum.Unregistered)]
    public async Task NonOnlineSite_IsNotTouched(RtCommunicationStateEnum state)
    {
        ReturnSites(Site(state));

        var count = await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await Assert.That(count).IsEqualTo(0);
        await CommunicationRepository.DidNotReceiveWithAnyArgs()
            .SetDeploymentSiteCommunicationStateAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(),
                Arg.Any<RtCommunicationStateEnum>());
    }

    [Test]
    public async Task MixedFleet_OnlyTheUnownedOnlineSiteGoesOffline()
    {
        var owned = Site(RtCommunicationStateEnum.Online);
        var orphan = Site(RtCommunicationStateEnum.Online);
        var offline = Site(RtCommunicationStateEnum.Offline);
        ReturnSites(owned, orphan, offline);
        OperatorConnectionManager.GetConnectionsForDeploymentSite(TenantId, owned.RtId.ToString())
            .Returns(new[] { ConnectionId });

        var count = await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await Assert.That(count).IsEqualTo(1);
        await CommunicationRepository.Received(1)
            .SetDeploymentSiteCommunicationStateAsync(TenantId, orphan.RtId, RtCommunicationStateEnum.Offline);
        await CommunicationRepository.DidNotReceive()
            .SetDeploymentSiteCommunicationStateAsync(TenantId, owned.RtId, Arg.Any<RtCommunicationStateEnum>());
    }

    [Test]
    public async Task CloudSiteReclaimedByCentralOperatorAfterRestart_StaysOnline_AndOrphanGoesOffline()
    {
        // Real connection manager, no mocks of the ownership: the controller restarted, the central
        // operator re-registered and claimed site A again (what RegisterDeploymentSiteAsync does);
        // site B (an edge site whose operator never came back) is still Online in the database.
        var manager = new OperatorConnectionManager(Substitute.For<IHubContext<OperatorHub>>(), TestOperatorGuards.LogOnly());
        var service = new DeploymentSiteService(CommunicationRepository, DeploymentSiteCache,
            CommunicationEventService, manager, EncryptionService, TemplateResolver, OnDemandCapabilityService,
            ServiceAccountProvisioningService, ServiceAccountResolver, LendingScopeResolver,
            WorkloadLifecycleService, AdapterPoolMirrorProvisioningService, SecretDefaultProvisioningService,
            ShutdownState, HostnameClaimGuard, AllowListGuard, AgentHostClientProvisioning);

        var reclaimed = Site(RtCommunicationStateEnum.Online);
        var orphan = Site(RtCommunicationStateEnum.Online);
        ReturnSites(reclaimed, orphan);

        manager.AddOperator("central-conn");
        manager.RegisterDeploymentSiteForConnection("central-conn", TenantId, reclaimed.RtId.ToString());

        // Two sweeps in a row must not flap the reclaimed site.
        await service.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);
        await service.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await CommunicationRepository.DidNotReceive()
            .SetDeploymentSiteCommunicationStateAsync(TenantId, reclaimed.RtId, Arg.Any<RtCommunicationStateEnum>());
        await CommunicationRepository.Received(2)
            .SetDeploymentSiteCommunicationStateAsync(TenantId, orphan.RtId, RtCommunicationStateEnum.Offline);
    }

    [Test]
    public async Task ClaimLandingWhileOfflineIsWritten_RestoresOnline()
    {
        // Deterministic interleaving: the ownership check sees no owner, then an operator claims the
        // site while the Offline write is in flight. The Offline write carries the newer timestamp,
        // so the sweep must put Online back instead of leaving a live site Offline.
        var site = Site(RtCommunicationStateEnum.Online);
        ReturnSites(site);
        CommunicationRepository
            .When(r => r.SetDeploymentSiteCommunicationStateAsync(TenantId, site.RtId, RtCommunicationStateEnum.Offline))
            .Do(_ => OperatorConnectionManager.GetConnectionsForDeploymentSite(TenantId, site.RtId.ToString())
                .Returns(new[] { ConnectionId }));

        await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        Received.InOrder(() =>
        {
            CommunicationRepository.SetDeploymentSiteCommunicationStateAsync(TenantId, site.RtId, RtCommunicationStateEnum.Offline);
            CommunicationRepository.SetDeploymentSiteCommunicationStateAsync(TenantId, site.RtId, RtCommunicationStateEnum.Online);
        });
    }

    [Test]
    public async Task ShutdownBeginningMidSweep_StopsBeforeTheNextWrite()
    {
        var first = Site(RtCommunicationStateEnum.Online);
        var second = Site(RtCommunicationStateEnum.Online);
        ReturnSites(first, second);
        ShutdownState.IsShuttingDown.Returns(false, true);

        var count = await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await Assert.That(count).IsEqualTo(1);
        await CommunicationRepository.DidNotReceive()
            .SetDeploymentSiteCommunicationStateAsync(TenantId, second.RtId, Arg.Any<RtCommunicationStateEnum>());
    }

    [Test]
    public async Task EventStoreFailure_DoesNotStopTheSweep()
    {
        var first = Site(RtCommunicationStateEnum.Online);
        var second = Site(RtCommunicationStateEnum.Online);
        ReturnSites(first, second);
        CommunicationEventService
            .StoreInformationEventAsync(TenantId, Arg.Any<string>(), Arg.Any<RtEntityId?>())
            .Returns(Task.FromException(new InvalidOperationException("event store down")));

        var count = await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await Assert.That(count).IsEqualTo(2);
    }

    [Test]
    public async Task OnlineSiteWrittenByAnotherPodWhileThisOneRan_IsLeftAlone()
    {
        // AB#7056: this pod is the partitioned old one; the replacement claimed the site and wrote Online
        // after this process started. A miss in this pod's connection manager is not proof it is gone.
        var site = Site(RtCommunicationStateEnum.Online);
        site.CommunicationStateTimestamp = DateTime.UtcNow + TimeSpan.FromMinutes(1);
        ReturnSites(site);

        var count = await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await Assert.That(count).IsEqualTo(0);
        await CommunicationRepository.DidNotReceiveWithAnyArgs()
            .SetDeploymentSiteCommunicationStateAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(),
                Arg.Any<RtCommunicationStateEnum>());
    }

    [Test]
    public async Task OnlineSiteFromBeforeThisProcess_IsStillSetOffline()
    {
        var site = Site(RtCommunicationStateEnum.Online);
        site.CommunicationStateTimestamp = DateTime.UtcNow - TimeSpan.FromHours(1);
        ReturnSites(site);

        var count = await DeploymentSiteService.ReconcileOrphanedOnlineDeploymentSitesAsync(TenantId);

        await Assert.That(count).IsEqualTo(1);
    }

    [Test]
    public async Task OfflineSiteClaimedOnThisPod_IsHealedToOnline()
    {
        var site = Site(RtCommunicationStateEnum.Offline);
        ReturnSites(site);
        OperatorConnectionManager.GetConnectionsForDeploymentSite(TenantId, site.RtId.ToString())
            .Returns(new[] { ConnectionId });

        var healed = await DeploymentSiteService.ReassertOnlineForClaimedDeploymentSitesAsync(TenantId);

        await Assert.That(healed).IsEqualTo(1);
        await CommunicationRepository.Received(1)
            .SetDeploymentSiteCommunicationStateAsync(TenantId, site.RtId, RtCommunicationStateEnum.Online);
    }

    [Test]
    public async Task OfflineSiteNobodyClaims_IsNotHealed()
    {
        ReturnSites(Site(RtCommunicationStateEnum.Offline), Site(RtCommunicationStateEnum.Unregistered));

        var healed = await DeploymentSiteService.ReassertOnlineForClaimedDeploymentSitesAsync(TenantId);

        await Assert.That(healed).IsEqualTo(0);
        await CommunicationRepository.DidNotReceiveWithAnyArgs()
            .SetDeploymentSiteCommunicationStateAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>(),
                Arg.Any<RtCommunicationStateEnum>());
    }
}
