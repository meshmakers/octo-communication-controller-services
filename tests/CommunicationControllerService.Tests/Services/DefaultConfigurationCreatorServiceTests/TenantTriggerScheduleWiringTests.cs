using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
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
    private readonly INotificationScheduleService _notificationScheduleService =
        Substitute.For<INotificationScheduleService>();

    [Test]
    public async Task TenantStart_OnlyInvalidCronTriggersNotScheduled_DoesNotFailTheStartAndRebuildsTheNotificationSchedule()
    {
        ArrangeEnabledTenant();
        ArrangeSomeTriggersNotScheduled(InvalidCronFailure());

        await CreateSut().StartAsync(TenantId);

        await _notificationScheduleService.Received(1).UpdateScheduleAsync(TenantId);
    }

    [Test]
    public async Task TenantStart_ATriggerNotScheduledForAnotherReason_StillFailsTheStartSoItIsRetried()
    {
        ArrangeEnabledTenant();
        ArrangeSomeTriggersNotScheduled(InvalidCronFailure(), new InvalidOperationException("scheduler busy"));

        await Assert.That(async () => await CreateSut().StartAsync(TenantId))
            .Throws<TriggerManagementServiceException>();
    }

    private static Exception InvalidCronFailure() =>
        TriggerManagementServiceException.InvalidCronExpression(OctoObjectId.GenerateNewId(), "not a cron",
            "the cron expression has 3 fields");

    private void ArrangeSomeTriggersNotScheduled(params Exception[] triggerFailures)
    {
        var someTriggersNotScheduled = TriggerManagementServiceException.TriggersNotScheduled(TenantId,
            new AggregateException($"{triggerFailures.Length} trigger(s) could not be scheduled", triggerFailures));
        _triggerManagementService.StartScheduleAsync(TenantId).Returns(Task.FromException(someTriggersNotScheduled));
    }

    [Test]
    public async Task TenantStart_ScheduleRebuildFailedAsAWhole_StillFailsTheStart()
    {
        ArrangeEnabledTenant();
        _triggerManagementService.StartScheduleAsync(TenantId)
            .Returns(Task.FromException(new InvalidOperationException("scheduler unreachable")));

        await Assert.That(async () => await CreateSut().StartAsync(TenantId)).Throws<InvalidOperationException>();
    }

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

    private TestableCreator CreateSut() => new(_triggerManagementService, _systemContext, _notificationScheduleService);

    private sealed class TestableCreator(
        ITriggerManagementService triggerManagementService,
        ISystemContext systemContext,
        INotificationScheduleService notificationScheduleService) : DefaultConfigurationCreatorService(
        NullLogger<DefaultConfigurationCreatorService>.Instance,
        Substitute.For<IDiagnosticsService>(),
        Options.Create(new CommunicationControllerOptions()),
        triggerManagementService,
        notificationScheduleService,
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
