using System.Diagnostics.CodeAnalysis;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.TriggerManagementServiceTests;

[SuppressMessage("Non-substitutable member", "NS1004:Argument matcher used with a non-virtual member of a class.")]
[SuppressMessage("Usage", "NS5000:Unused received check.")]
internal class PausedTriggerStateTests : TriggerManagementServiceTestsBase
{
    private readonly RtPipelineTrigger _trigger = RtEntityCreator.CreatePipelineTrigger("*/15 * * * *");
    private readonly RtPipeline _pipeline = RtEntityCreator.CreatePipeline();

    public PausedTriggerStateTests()
    {
        CommunicationRepository.GetTriggersAsync(TenantId).Returns(_ => [_trigger]);
        CommunicationRepository.GetTriggersAndPipelinesAsync(TenantId)
            .Returns(_ => new Dictionary<RtPipelineTrigger, IList<RtPipeline>> { [_trigger] = [_pipeline] });
        CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _trigger.RtId,
                Arg.Any<RtDeploymentStateEnum>())
            .Returns(Task.CompletedTask)
            .AndDoes(call => _trigger.DeploymentState = call.ArgAt<RtDeploymentStateEnum>(2));
    }

    private async Task RunBlueprintRebuildAsync()
    {
        var pausedTriggerRtIds = await TriggerManagementService.GetPausedTriggerRtIdsAsync(TenantId);
        await TriggerManagementService.UpdateScheduleAsync(TenantId, pausedTriggerRtIds);
    }

    private Task AssertTheTriggerWasScheduledAsync(int expectedScheduleCount) =>
        DistributionEventHubService.Received(expectedScheduleCount).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options => options.ScheduleId!.StartsWith(_trigger.RtId.ToString())));

    [Test]
    public async Task UndeployAll_SetsTheTriggerPausedAndNotPending()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Deployed;

        await TriggerManagementService.RemoveScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Paused);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _trigger.RtId, RtDeploymentStateEnum.Pending);
    }

    [Test]
    public async Task UndeployAll_ThenABlueprintRebuild_KeepsThePause()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Deployed;
        await TriggerManagementService.RemoveScheduleAsync(TenantId);

        await RunBlueprintRebuildAsync();

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(0);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Paused);
    }

    [Test]
    public async Task DeployTriggers_EndsThePause()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Paused;

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(1);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task TenantStopThenTenantStart_WithoutAPause_RegistersTheJobsAgain()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Deployed;

        await TriggerManagementService.StopScheduleAsync(TenantId);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Pending);
        await TriggerManagementService.StartScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(1);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UndeployAll_ThenAControllerRestart_KeepsThePause()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Deployed;
        await TriggerManagementService.RemoveScheduleAsync(TenantId);

        await TriggerManagementService.StartScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(0);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Paused);
    }

    [Test]
    public async Task UndeployAll_ThenTenantDisableAndEnable_KeepsThePause()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Deployed;
        await TriggerManagementService.RemoveScheduleAsync(TenantId);

        await TriggerManagementService.StopScheduleAsync(TenantId);
        await TriggerManagementService.StartScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(0);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Paused);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _trigger.RtId, RtDeploymentStateEnum.Pending);
    }

    [Test]
    public async Task TenantStart_DecidesThePauseFromTheSameReadThatRemovesTheJobs()
    {
        var pausedWhenFirstRead = RtEntityCreator.CreatePipelineTrigger("*/15 * * * *", id: _trigger.RtId.ToString());
        pausedWhenFirstRead.DeploymentState = RtDeploymentStateEnum.Paused;
        var deployedWhenReadAgain = RtEntityCreator.CreatePipelineTrigger("*/15 * * * *", id: _trigger.RtId.ToString());
        deployedWhenReadAgain.DeploymentState = RtDeploymentStateEnum.Deployed;
        CommunicationRepository.GetTriggersAsync(TenantId).Returns([pausedWhenFirstRead], [deployedWhenReadAgain]);

        await TriggerManagementService.StartScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(0);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _trigger.RtId, RtDeploymentStateEnum.Pending);
    }

    [Test]
    public async Task TenantStop_SetsADisabledTriggerUndeployedAndNeverPaused()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Deployed;
        _trigger.Enabled = false;

        await TriggerManagementService.StopScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Undeployed);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _trigger.RtId, RtDeploymentStateEnum.Paused);
    }

    [Test]
    public async Task DeployDataFlow_EndsThePauseOfTheFlowsTriggers()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Paused;

        await TriggerManagementService.SchedulePipelinesAsync(TenantId, [_pipeline.RtId]);

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(1);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UndeployDataFlow_CancelsTheJobsButKeepsThePause()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Paused;

        await TriggerManagementService.UnschedulePipelinesAsync(TenantId, [_pipeline.RtId]);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received().CancelScheduledRecurringSendAsync(
            Arg.Is<string>(scheduleId => scheduleId.StartsWith(_trigger.RtId.ToString())), Arg.Any<string>());
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Paused);
    }

    [Test]
    public async Task DeployTriggers_SetsTheTriggerPendingWhileTheRebuildRuns()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Deployed;

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        Received.InOrder(() =>
        {
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _trigger.RtId,
                RtDeploymentStateEnum.Pending);
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _trigger.RtId,
                RtDeploymentStateEnum.Deployed);
        });
    }

    [Test]
    public async Task RebuildThatDiedAfterRemovingTheJobs_TheNextBlueprintRebuildSchedulesTheTrigger()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Deployed;
        CommunicationRepository.GetTriggersAndPipelinesAsync(TenantId)
            .ThrowsAsync(new TimeoutException("MongoDB election"));

        await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Pending);

        CommunicationRepository.GetTriggersAndPipelinesAsync(TenantId)
            .Returns(_ => new Dictionary<RtPipelineTrigger, IList<RtPipeline>> { [_trigger] = [_pipeline] });
        await RunBlueprintRebuildAsync();

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(1);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task PausedTriggerWithAnInvalidCron_StaysPausedWithoutAnErrorOnTenantStartAndBlueprintRebuild()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Paused;
        _trigger.CronExpression = "not a cron";

        await TriggerManagementService.StartScheduleAsync(TenantId);
        await RunBlueprintRebuildAsync();

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(0);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Paused);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _trigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationEventService.DidNotReceive().StoreErrorEventAsync(TenantId, Arg.Any<string>());
    }

    [Test]
    public async Task DeployDataFlow_PausedTriggerWithAnInvalidCron_EndsThePauseInErrorAndCancelsItsJobs()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Paused;
        _trigger.CronExpression = "not a cron";

        await Assert.That(async () =>
                await TriggerManagementService.SchedulePipelinesAsync(TenantId, [_pipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(0);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Error);
        foreach (var scheduleId in TriggerManagementService.ScheduleIds(_trigger.RtId, _pipeline.RtId))
        {
            await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(scheduleId,
                Arg.Any<string>());
        }
    }

    [Test]
    public async Task DeployTriggers_PausedTriggerWithAnInvalidCron_EndsThePauseInError()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Paused;
        _trigger.CronExpression = "not a cron";

        await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(0);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Error);
    }

    [Test]
    public async Task TriggerPendingAtTheUpgrade_IsNotTakenAsPausedByTheBlueprintRebuild()
    {
        _trigger.DeploymentState = RtDeploymentStateEnum.Pending;

        await RunBlueprintRebuildAsync();

        using var _ = Assert.Multiple();
        await AssertTheTriggerWasScheduledAsync(1);
        await Assert.That(_trigger.DeploymentState).IsEqualTo(RtDeploymentStateEnum.Deployed);
    }
}
