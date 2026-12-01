using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     AB#8452 — the default site and adapter of a fresh starter tenant are deployed by the platform; anything that is
///     not the shape of a fresh tenant is left alone, and nothing is ever undeployed.
/// </summary>
internal class StarterDeploymentServiceTests
{
    private const string TenantId = "starter-a1";
    private const string BlueprintId = "System.Ai.Starter-1.2.0";

    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly IDeploymentSiteService _sites = Substitute.For<IDeploymentSiteService>();
    private readonly ICommunicationEventService _events = Substitute.For<ICommunicationEventService>();

    private StarterDeploymentService CreateSut() =>
        new(_repository, _sites, _events, NullLogger<StarterDeploymentService>.Instance);

    private static RtDeploymentSite Site(RtEnvironmentEnum environment = RtEnvironmentEnum.Cloud,
        RtDeploymentStateEnum state = RtDeploymentStateEnum.Undeployed) => new()
    {
        RtId = new OctoObjectId("670000000000000000000001"),
        CkTypeId = SystemCommunicationCkIds.RtCkDeploymentSiteTypeId,
        Name = "Default Cloud",
        Environment = environment,
        DeploymentState = state
    };

    private static RtAdapter Adapter(RtDeploymentStateEnum state = RtDeploymentStateEnum.Undeployed,
        string id = "670000000000000000000002") => new()
    {
        RtId = new OctoObjectId(id),
        CkTypeId = SystemCommunicationCkIds.RtCkAdapterTypeId,
        Name = "Mesh Adapter",
        DeploymentState = state
    };

    private static int _appIndex;

    /// <summary>AB#10273: an Application, by default the Undeployed data app System.Ai.Starter seeds.</summary>
    private static RtApplication App(string? blueprintSource = "System.Ai.Starter-1.3.0",
        RtDeploymentStateEnum state = RtDeploymentStateEnum.Undeployed)
    {
        var app = new RtApplication
        {
            RtId = new OctoObjectId($"68b2000000000000000000{++_appIndex:x2}"),
            CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
            Name = "Data App",
            DeploymentState = state
        };
        if (blueprintSource != null)
        {
            app.SetAttributeValue(StarterDeploymentService.BlueprintSourceAttribute,
                Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.AttributeValueTypesDto.String, blueprintSource);
        }

        return app;
    }

    private void Tenant(RtDeploymentSite[] sites, RtDeployableWorkload[] workloads)
    {
        _repository.GetDeploymentSitesAsync(TenantId).Returns(sites);
        if (sites.Length > 0)
        {
            _repository.GetWorkloadsForDeploymentSiteAsync(TenantId, sites[0].RtId).Returns(workloads);
        }
    }

    private async Task AssertNothingDeployedOrUndeployed()
    {
        await _sites.DidNotReceiveWithAnyArgs().DeployDeploymentSiteAsync(default!, default);
        await _sites.DidNotReceiveWithAnyArgs().DeployWorkloadAsync(default!, default);
        await AssertNothingUndeployed();
    }

    private async Task AssertNothingUndeployed()
    {
        await _sites.DidNotReceiveWithAnyArgs().UndeployDeploymentSiteAsync(default!, default);
        await _sites.DidNotReceiveWithAnyArgs().UndeployWorkloadAsync(default!, default);
        await _sites.DidNotReceiveWithAnyArgs().UndeployAllCloudDeploymentSitesAsync(default!);
    }

    [Test]
    public async Task FreshTenant_DeploysSiteThenAdapter_AndWritesOneEvent()
    {
        var site = Site();
        var adapter = Adapter();
        Tenant([site], [adapter]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.Deployed);
        Received.InOrder(() =>
        {
            _sites.DeployDeploymentSiteAsync(TenantId, site.RtId);
            _sites.DeployWorkloadAsync(TenantId, adapter.RtId);
        });
        await _events.Received(1).StoreInformationEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains(BlueprintId) && m.Contains("Mesh Adapter")));
        await AssertNothingUndeployed();
    }

    [Test]
    public async Task BothDeployedAlready_ChangesNothing()
    {
        Tenant([Site(state: RtDeploymentStateEnum.Deployed)], [Adapter(RtDeploymentStateEnum.Deployed)]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NothingToDeploy);
        await AssertNothingDeployedOrUndeployed();
        await _events.DidNotReceiveWithAnyArgs().StoreInformationEventAsync(default!, default!);
    }

    [Test]
    public async Task SiteDeployed_AdapterPending_ChangesNothing()
    {
        Tenant([Site(state: RtDeploymentStateEnum.Deployed)], [Adapter(RtDeploymentStateEnum.Pending)]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NothingToDeploy);
        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    public async Task SiteDeployed_AdapterUndeployed_DeploysOnlyTheAdapter()
    {
        var adapter = Adapter();
        Tenant([Site(state: RtDeploymentStateEnum.Deployed)], [adapter]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.Deployed);
        await _sites.DidNotReceiveWithAnyArgs().DeployDeploymentSiteAsync(default!, default);
        await _sites.Received(1).DeployWorkloadAsync(TenantId, adapter.RtId);
    }

    [Test]
    public async Task SiteDisabled_IsNotDeployed()
    {
        // Disabled / Error are states someone or something decided on; only Undeployed is the fresh state.
        Tenant([Site(state: RtDeploymentStateEnum.Disabled)], [Adapter(RtDeploymentStateEnum.Disabled)]);

        await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    public async Task TwoSites_IsNotAFreshTenant_ChangesNothing()
    {
        Tenant([Site(), Site()], [Adapter()]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NotFreshTenantShape);
        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    public async Task NoSite_ChangesNothing()
    {
        Tenant([], []);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NotFreshTenantShape);
        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    public async Task EdgeSite_ChangesNothing()
    {
        Tenant([Site(RtEnvironmentEnum.Edge)], [Adapter()]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NotFreshTenantShape);
        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    public async Task SiteWithTwoAdapters_ChangesNothing()
    {
        Tenant([Site()], [Adapter(), Adapter(id: "670000000000000000000009")]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NotFreshTenantShape);
        await AssertNothingDeployedOrUndeployed();
    }

    // ---- AB#10273: Undeployed Applications seeded by a platform blueprint do not make a tenant "not fresh" ----------

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task SeededUndeployedApplications_StillAFreshTenant_DeploysOnlySiteAndAdapter(int applications)
    {
        var site = Site();
        var adapter = Adapter();
        var apps = Enumerable.Range(0, applications).Select(_ => App()).ToArray();
        Tenant([site], [adapter, .. apps]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.Deployed);
        await _sites.Received(1).DeployDeploymentSiteAsync(TenantId, site.RtId);
        await _sites.Received(1).DeployWorkloadAsync(TenantId, adapter.RtId);
        foreach (var app in apps)
        {
            await _sites.DidNotReceive().DeployWorkloadAsync(TenantId, app.RtId);
        }

        await AssertNothingUndeployed();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("MyCompany.App-1.0.0")]
    [Arguments("system.Ai.Starter-1.3.0")]
    public async Task ApplicationNotSeededByAPlatformBlueprint_IsNotAFreshTenant_ChangesNothing(string? source)
    {
        Tenant([Site()], [Adapter(), App(source)]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NotFreshTenantShape);
        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    [Arguments(RtDeploymentStateEnum.Pending)]
    [Arguments(RtDeploymentStateEnum.Deployed)]
    [Arguments(RtDeploymentStateEnum.Error)]
    [Arguments(RtDeploymentStateEnum.Disabled)]
    public async Task SeededApplicationNotUndeployed_IsNotAFreshTenant_ChangesNothing(RtDeploymentStateEnum state)
    {
        Tenant([Site()], [Adapter(), App(state: state)]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NotFreshTenantShape);
        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    public async Task TwoAdaptersWithASeededApplication_IsNotAFreshTenant_ChangesNothing()
    {
        Tenant([Site()], [Adapter(), Adapter(id: "670000000000000000000009"), App()]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NotFreshTenantShape);
        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    public async Task OnlyASeededApplicationWithoutAdapter_IsNotAFreshTenant_ChangesNothing()
    {
        Tenant([Site()], [App()]);

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.NotFreshTenantShape);
        await AssertNothingDeployedOrUndeployed();
    }

    [Test]
    public async Task DeployFails_ReportsFailed_DoesNotThrow_AndUndeploysNothing()
    {
        Tenant([Site()], [Adapter()]);
        _sites.DeployDeploymentSiteAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>())
            .ThrowsAsync(new InvalidOperationException("operator unavailable"));

        var outcome = await CreateSut().DeployDefaultsAsync(TenantId, BlueprintId, Guid.NewGuid());

        await Assert.That(outcome).IsEqualTo(StarterDeploymentOutcome.Failed);
        await _sites.DidNotReceiveWithAnyArgs().DeployWorkloadAsync(default!, default);
        await AssertNothingUndeployed();
    }
}
