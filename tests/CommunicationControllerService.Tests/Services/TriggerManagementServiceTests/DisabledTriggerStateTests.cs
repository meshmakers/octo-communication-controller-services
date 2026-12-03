using System.Diagnostics.CodeAnalysis;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Common.DistributionEventHub;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.TriggerManagementServiceTests;

[SuppressMessage("Non-substitutable member", "NS1004:Argument matcher used with a non-virtual member of a class.")]
[SuppressMessage("Usage", "NS5000:Unused received check.")]
internal class DisabledTriggerStateTests : TriggerManagementServiceTestsBase
{
    private readonly RtPipelineTrigger _enabledTrigger = RtEntityCreator.CreatePipelineTrigger("*/15 * * * *");
    private readonly RtPipelineTrigger _disabledTrigger = CreateDisabledTrigger();
    private readonly RtPipeline _pipeline = RtEntityCreator.CreatePipeline();

    private static RtPipelineTrigger CreateDisabledTrigger()
    {
        var disabledTrigger = RtEntityCreator.CreatePipelineTrigger("0 * * * *");
        disabledTrigger.Enabled = false;
        return disabledTrigger;
    }

    private void ArrangeTenantTriggers(params RtPipelineTrigger[] triggers)
    {
        CommunicationRepository.GetTriggersAsync(TenantId).Returns(triggers);
        var enabledTriggers = triggers.Where(trigger => trigger.Enabled == true);
        CommunicationRepository.GetTriggersAndPipelinesAsync(TenantId)
            .Returns(enabledTriggers.ToDictionary(trigger => trigger, IList<RtPipeline> (_) => [_pipeline]));
    }

    [Test]
    public async Task DeployTriggersOrTenantStart_SetsADisabledTriggerUndeployedAndNotPending()
    {
        ArrangeTenantTriggers(_enabledTrigger, _disabledTrigger);

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _disabledTrigger.RtId, RtDeploymentStateEnum.Undeployed);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _disabledTrigger.RtId, RtDeploymentStateEnum.Pending);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _enabledTrigger.RtId, RtDeploymentStateEnum.Pending);
    }

    [Test]
    public async Task UndeployAll_KeepsADisabledTriggerInThePause()
    {
        ArrangeTenantTriggers(_enabledTrigger, _disabledTrigger);

        await TriggerManagementService.RemoveScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _disabledTrigger.RtId, RtDeploymentStateEnum.Paused);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _disabledTrigger.RtId, RtDeploymentStateEnum.Pending);
    }

    [Test]
    public async Task TriggerEnabledAfterDeployTriggers_IsScheduledByTheNextBlueprintRebuild()
    {
        _disabledTrigger.DeploymentState = RtDeploymentStateEnum.Undeployed;
        _disabledTrigger.Enabled = true;
        ArrangeTenantTriggers(_disabledTrigger);

        var pausedTriggerRtIds = await TriggerManagementService.GetPausedTriggerRtIdsAsync(TenantId);
        await TriggerManagementService.UpdateScheduleAsync(TenantId, pausedTriggerRtIds);

        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId!.StartsWith(_disabledTrigger.RtId.ToString())));
    }

    [Test]
    public async Task TriggerEnabledWhileTheTenantIsPaused_StaysUnscheduledByTheNextBlueprintRebuild()
    {
        _disabledTrigger.DeploymentState = RtDeploymentStateEnum.Paused;
        _disabledTrigger.Enabled = true;
        ArrangeTenantTriggers(_disabledTrigger);

        var pausedTriggerRtIds = await TriggerManagementService.GetPausedTriggerRtIdsAsync(TenantId);
        await TriggerManagementService.UpdateScheduleAsync(TenantId, pausedTriggerRtIds);

        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId!.StartsWith(_disabledTrigger.RtId.ToString())));
    }
}
