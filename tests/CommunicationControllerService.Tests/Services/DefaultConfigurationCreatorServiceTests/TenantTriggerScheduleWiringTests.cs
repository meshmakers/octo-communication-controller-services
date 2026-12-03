using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.DefaultConfigurationCreatorServiceTests;

internal sealed class TenantTriggerScheduleWiringTests
{
    private const string TenantId = "tenant-with-crons";

    private readonly ITriggerManagementService _triggerManagementService = Substitute.For<ITriggerManagementService>();
    private readonly ISystemContext _systemContext = Substitute.For<ISystemContext>();

    [Test]
    public async Task TenantStart_KeepsAnOperatorsPause_AndDoesNotRunTheOperatorsDeployAll()
    {
        ArrangeEnabledTenant();

        await CreateSut().StartAsync(TenantId);

        using var _ = Assert.Multiple();
        await _triggerManagementService.Received(1).StartScheduleAsync(TenantId);
        await _triggerManagementService.DidNotReceive().UpdateScheduleAsync(TenantId);
    }

    [Test]
    public async Task TenantStop_RemovesTheJobsWithoutPausingTheTriggers()
    {
        await CreateSut().StopAsync(TenantId);

        using var _ = Assert.Multiple();
        await _triggerManagementService.Received(1).StopScheduleAsync(TenantId);
        await _triggerManagementService.DidNotReceive().RemoveScheduleAsync(TenantId);
    }

    private void ArrangeEnabledTenant()
    {
        var tenantContext = Substitute.For<ITenantContext>();
        _systemContext.FindTenantContextAsync(TenantId).Returns(tenantContext);
        tenantContext.GetAdminSessionAsync().Returns(Substitute.For<IOctoAdminSession>());
        tenantContext.GetConfigurationAsync(Arg.Any<IOctoAdminSession>(), Arg.Any<string>(),
                Arg.Any<DefaultConfigurationEnabled>())
            .Returns(new DefaultConfigurationEnabled { IsEnabled = true });
    }

    private TestableCreator CreateSut() => new(_triggerManagementService, _systemContext);

    private sealed class TestableCreator(
        ITriggerManagementService triggerManagementService,
        ISystemContext systemContext) : DefaultConfigurationCreatorService(
        NullLogger<DefaultConfigurationCreatorService>.Instance,
        Substitute.For<IDiagnosticsService>(),
        Options.Create(new CommunicationControllerOptions()),
        triggerManagementService,
        Substitute.For<INotificationScheduleService>(),
        Substitute.For<ICommandClient<CreateIdentityDataCommandRequest>>(),
        systemContext,
        Substitute.For<IDeploymentSiteService>(),
        Substitute.For<IAdapterCachePublish>(),
        Substitute.For<IAdapterService>(),
        Substitute.For<IPipelineServiceAccountProvisioningService>(),
        Substitute.For<IAdapterPoolMirrorProvisioningService>(),
        Substitute.For<ISecretDefaultProvisioningService>(),
        new FailedTenantRegistry(),
        new TenantSetupRetryTracker(),
        Substitute.For<ICommunicationEventService>(),
        Substitute.For<IWorkloadHostnameIndexRefreshSignal>(),
        Substitute.For<IBlueprintService>(),
        Array.Empty<IBlueprintEmbeddedSource>())
    {
        public Task StartAsync(string tenantId) => StartTenantAsync(tenantId);

        public Task StopAsync(string tenantId) => StopTenantAsync(tenantId);
    }
}
