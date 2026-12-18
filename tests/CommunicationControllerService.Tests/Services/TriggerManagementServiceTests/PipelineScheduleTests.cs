using System.Diagnostics.CodeAnalysis;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.TriggerManagementServiceTests;

[SuppressMessage("Non-substitutable member", "NS1004:Argument matcher used with a non-virtual member of a class.")]
[SuppressMessage("Usage", "NS5000:Unused received check.")]
internal class PipelineScheduleTests : TriggerManagementServiceTestsBase
{
    private const string ScheduleGroup = $"pipelineTrigger-{TenantId}";

    private readonly RtPipelineTrigger _deployedFlowTrigger = RtEntityCreator.CreatePipelineTrigger("*/15 * * * *");
    private readonly RtPipeline _deployedFlowPipeline = RtEntityCreator.CreatePipeline();
    private readonly RtPipelineTrigger _otherFlowTrigger = RtEntityCreator.CreatePipelineTrigger("0 * * * *");
    private readonly RtPipeline _otherFlowPipeline = RtEntityCreator.CreatePipeline();

    private static string PipelineJobId(RtPipelineTrigger trigger, RtPipeline pipeline) =>
        $"{trigger.RtId}-pipeline-{pipeline.RtId}";

    private void ArrangeTriggers(params (RtPipelineTrigger Trigger, RtPipeline[] Pipelines)[] triggersWithPipelines)
    {
        CommunicationRepository.GetTriggersAndPipelinesAsync(TenantId)
            .Returns(triggersWithPipelines.ToDictionary(entry => entry.Trigger,
                IList<RtPipeline> (entry) => entry.Pipelines.ToList()));
    }

    private void ArrangeAdapterMode(RtLifecycleModeEnum lifecycleMode)
    {
        var executingAdapter = RtEntityCreator.CreateAdapter();
        executingAdapter.LifecycleMode = lifecycleMode;
        CommunicationRepository.GetAdapterByPipelineAsync(TenantId,
                Arg.Is<RtEntityId>(pipelineEntityId => pipelineEntityId.RtId == _deployedFlowPipeline.RtId))
            .Returns(executingAdapter);
    }

    [Test]
    public async Task SchedulePipelinesAsync_RegistersTheTriggersOfTheGivenPipelinesOnly()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));

        await TriggerManagementService.SchedulePipelinesAsync(TenantId, [_deployedFlowPipeline.RtId]);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline) &&
                options.ScheduleGroup == ScheduleGroup &&
                options.CronExpression == _deployedFlowTrigger.CronExpression));
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options => options.ScheduleId!.StartsWith(_otherFlowTrigger.RtId.ToString())));
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, Arg.Any<RtDeploymentStateEnum>());
        await RemoveRecurringJobsCommandClient.DidNotReceiveWithAnyArgs().GetResponseWithRetry<GenericCommandResponse>(
            default!);
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            Arg.Is<string>(scheduleId => scheduleId.StartsWith(_otherFlowTrigger.RtId.ToString())), Arg.Any<string>());
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline), Arg.Any<string>());
    }

    [Test]
    public async Task SchedulePipelinesAsync_LeasedAdapter_CancelsTheRoutesOfAnEarlierDedicatedMode()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        ArrangeAdapterMode(RtLifecycleModeEnum.Leased);

        await TriggerManagementService.SchedulePipelinesAsync(TenantId, [_deployedFlowPipeline.RtId]);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline), ScheduleGroup);
        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            $"{_deployedFlowTrigger.RtId}-wake-{_deployedFlowPipeline.RtId}", ScheduleGroup);
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            $"{_deployedFlowTrigger.RtId}-lease-{_deployedFlowPipeline.RtId}", Arg.Any<string>());
    }

    [Test]
    public async Task SchedulePipelinesAsync_AlwaysOnAdapter_CancelsTheRoutesOfAnEarlierLeasedOrOnDemandMode()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        ArrangeAdapterMode(RtLifecycleModeEnum.AlwaysOn);

        await TriggerManagementService.SchedulePipelinesAsync(TenantId, [_deployedFlowPipeline.RtId]);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            $"{_deployedFlowTrigger.RtId}-lease-{_deployedFlowPipeline.RtId}", ScheduleGroup);
        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            $"{_deployedFlowTrigger.RtId}-wake-{_deployedFlowPipeline.RtId}", ScheduleGroup);
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline), Arg.Any<string>());
    }

    [Test]
    public async Task SchedulePipelinesAsync_OnDemandAdapter_KeepsItsWakeRouteAndCancelsTheLeaseRoute()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        ArrangeAdapterMode(RtLifecycleModeEnum.OnDemand);

        await TriggerManagementService.SchedulePipelinesAsync(TenantId, [_deployedFlowPipeline.RtId]);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            $"{_deployedFlowTrigger.RtId}-lease-{_deployedFlowPipeline.RtId}", ScheduleGroup);
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            $"{_deployedFlowTrigger.RtId}-wake-{_deployedFlowPipeline.RtId}", Arg.Any<string>());
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline), Arg.Any<string>());
    }

    [Test]
    public async Task SchedulePipelinesAsync_SchedulingFails_SetsTheTriggerToErrorInsteadOfDeployed()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        DistributionEventHubService.ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
                Arg.Any<RecurringSchedulingOptions>())
            .ThrowsAsync(new InvalidOperationException("scheduler unreachable"));

        await Assert.That(async () =>
                await TriggerManagementService.SchedulePipelinesAsync(TenantId, [_deployedFlowPipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UnschedulePipelinesAsync_CancelsTheJobsOfTheGivenPipelinesOnly()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));

        await TriggerManagementService.UnschedulePipelinesAsync(TenantId, [_deployedFlowPipeline.RtId]);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline), ScheduleGroup);
        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            $"{_deployedFlowTrigger.RtId}-lease-{_deployedFlowPipeline.RtId}", ScheduleGroup);
        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            $"{_deployedFlowTrigger.RtId}-wake-{_deployedFlowPipeline.RtId}", ScheduleGroup);
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            Arg.Is<string>(scheduleId => scheduleId.StartsWith(_otherFlowTrigger.RtId.ToString())), Arg.Any<string>());
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Undeployed);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, Arg.Any<RtDeploymentStateEnum>());
        await RemoveRecurringJobsCommandClient.DidNotReceiveWithAnyArgs().GetResponseWithRetry<GenericCommandResponse>(
            default!);
    }

    [Test]
    public async Task UnschedulePipelinesAsync_TriggerAlsoStartsAPipelineOfAnotherFlow_StaysDeployed()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline, _otherFlowPipeline]));

        await TriggerManagementService.UnschedulePipelinesAsync(TenantId, [_deployedFlowPipeline.RtId]);

        await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
            PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline), ScheduleGroup);
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            PipelineJobId(_deployedFlowTrigger, _otherFlowPipeline), Arg.Any<string>());
        await CommunicationRepository.DidNotReceiveWithAnyArgs().SetPipelineTriggerDeploymentStateAsync(
            default!, default!, default);
    }

    [Test]
    public async Task UnschedulePipelinesAsync_SharedTriggerWhoseOtherPipelineIsAlreadyUndeployed_IsSetUndeployed()
    {
        _otherFlowPipeline.DeploymentState = RtDeploymentStateEnum.Undeployed;
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline, _otherFlowPipeline]));

        await TriggerManagementService.UnschedulePipelinesAsync(TenantId, [_deployedFlowPipeline.RtId]);

        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Undeployed);
    }

    [Test]
    public async Task UpdateScheduleAsync_PipelineOfAnUndeployedFlow_IsNotScheduledAndItsTriggerReadsUndeployed()
    {
        _deployedFlowPipeline.DeploymentState = RtDeploymentStateEnum.Undeployed;
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(), Arg.Any<RecurringSchedulingOptions>());
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Undeployed);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UpdateScheduleAsync_TriggerOfADeployedAndAnUndeployedPipeline_SchedulesOnlyTheDeployedOne()
    {
        _otherFlowPipeline.DeploymentState = RtDeploymentStateEnum.Undeployed;
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline, _otherFlowPipeline]));

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline)));
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_deployedFlowTrigger, _otherFlowPipeline)));
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UpdateScheduleAsync_InvalidCron_TheTriggerReadsErrorWithItsEventAndTheOthersAreStillScheduled()
    {
        var invalidCronTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        var invalidCronPipeline = RtEntityCreator.CreatePipeline();
        ArrangeTriggers((invalidCronTrigger, [invalidCronPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));

        var thrown = await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await Assert.That(thrown!.SomeTriggersNotScheduled).IsTrue();
        await AssertTheInvalidCronTriggerIsInErrorAndUnscheduledAsync(invalidCronTrigger);
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_otherFlowTrigger, _otherFlowPipeline)));
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UpdateScheduleAsync_OnlyTriggerHasAnInvalidCron_IsSomeTriggersNotScheduledAndNotAFailedRebuild()
    {
        var invalidCronTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        ArrangeTriggers((invalidCronTrigger, [_deployedFlowPipeline]));

        var thrown = await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await Assert.That(thrown!.SomeTriggersNotScheduled).IsTrue();
        await AssertTheInvalidCronTriggerIsInErrorAndUnscheduledAsync(invalidCronTrigger);
    }

    [Test]
    public async Task StartScheduleAsync_OnlyAnInvalidCronFails_ReportsOnlyInvalidCronExpressionsNotScheduled()
    {
        var invalidCronTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        ArrangeTenantStart((invalidCronTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));

        var thrown = await Assert.That(async () => await TriggerManagementService.StartScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        await Assert.That(thrown!.OnlyInvalidCronExpressionsNotScheduled).IsTrue();
    }

    [Test]
    public async Task StartScheduleAsync_AnotherTriggerFailsNextToAnInvalidCron_IsNotOnlyInvalidCronExpressions()
    {
        var invalidCronTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        var invalidCronPipeline = RtEntityCreator.CreatePipeline();
        ArrangeTenantStart((invalidCronTrigger, [invalidCronPipeline]),
            (_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeSchedulingFailsFor(_deployedFlowTrigger, _deployedFlowPipeline);

        var thrown = await Assert.That(async () => await TriggerManagementService.StartScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await Assert.That(thrown!.SomeTriggersNotScheduled).IsTrue();
        await Assert.That(thrown.OnlyInvalidCronExpressionsNotScheduled).IsFalse();
    }

    private void ArrangeTenantStart(params (RtPipelineTrigger Trigger, RtPipeline[] Pipelines)[] triggersWithPipelines)
    {
        ArrangeTriggers(triggersWithPipelines);
        var allTriggers = triggersWithPipelines.Select(entry => entry.Trigger).ToArray();
        CommunicationRepository.GetTriggersAsync(TenantId).Returns(allTriggers);
    }

    [Test]
    public async Task SchedulePipelinesAsync_InvalidCron_SetsTheTriggerToErrorAndTheOthersAreStillScheduled()
    {
        var invalidCronTrigger = RtEntityCreator.CreatePipelineTrigger("0 0 12 * * ? 2026");
        ArrangeTriggers((invalidCronTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));

        await Assert.That(async () => await TriggerManagementService.SchedulePipelinesAsync(TenantId,
                [_deployedFlowPipeline.RtId, _otherFlowPipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await AssertTheInvalidCronTriggerIsInErrorAndUnscheduledAsync(invalidCronTrigger);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task SchedulePipelinesAsync_ScheduledTriggerEditedToAnInvalidCron_HasNoRecurringJobLeft()
    {
        var editedTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        var pipelineOutsideTheDeployedFlow = RtEntityCreator.CreatePipeline();
        ArrangeTriggers((editedTrigger, [_deployedFlowPipeline, pipelineOutsideTheDeployedFlow]),
            (_otherFlowTrigger, [_otherFlowPipeline]));

        await Assert.That(async () => await TriggerManagementService.SchedulePipelinesAsync(TenantId,
                [_deployedFlowPipeline.RtId, _otherFlowPipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await AssertTheInvalidCronTriggerIsInErrorAndUnscheduledAsync(editedTrigger);
        foreach (var triggeredPipeline in new[] { _deployedFlowPipeline, pipelineOutsideTheDeployedFlow })
        {
            foreach (var route in new[] { "pipeline", "lease", "wake" })
            {
                await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(
                    $"{editedTrigger.RtId}-{route}-{triggeredPipeline.RtId}", ScheduleGroup);
            }
        }

        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            PipelineJobId(_otherFlowTrigger, _otherFlowPipeline), Arg.Any<string>());
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_otherFlowTrigger, _otherFlowPipeline)));
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task SchedulePipelinesAsync_TriggerEditedToAnInvalidCron_LeavesNoJobOfAPipelineUnlinkedBeforeTheEdit()
    {
        var editedTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        var triggerDataFlow = RtEntityCreator.CreateDataFlow();
        var pipelineUnlinkedBeforeTheEdit = RtEntityCreator.CreatePipeline();
        ArrangeTriggers((editedTrigger, [_deployedFlowPipeline]));
        CommunicationRepository.GetTriggerTopologyAsync(TenantId).Returns(new List<PipelineTriggerTopology>
        {
            new(editedTrigger, triggerDataFlow.RtId, [_deployedFlowPipeline.RtId])
        });
        CommunicationRepository.GetPipelinesAsync(TenantId, triggerDataFlow.RtId)
            .Returns(new[] { _deployedFlowPipeline, pipelineUnlinkedBeforeTheEdit });

        await Assert.That(async () => await TriggerManagementService.SchedulePipelinesAsync(TenantId,
                [_deployedFlowPipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await AssertTheInvalidCronTriggerIsInErrorAndUnscheduledAsync(editedTrigger);
        foreach (var scheduleId in TriggerManagementService.ScheduleIds(editedTrigger.RtId,
                     pipelineUnlinkedBeforeTheEdit.RtId))
        {
            await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(scheduleId, ScheduleGroup);
        }
    }

    [Test]
    public async Task SchedulePipelinesAsync_InvalidCronAndTheDataFlowQueryFails_CancelsItsPipelinesAndRecordsTheQueryFailure()
    {
        var editedTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        var triggerDataFlow = RtEntityCreator.CreateDataFlow();
        ArrangeTriggerOfDataFlow(editedTrigger, triggerDataFlow);
        CommunicationRepository.GetPipelinesAsync(TenantId, triggerDataFlow.RtId).ThrowsAsync(
            CommunicationRepositoryException.CommonFailedGettingByDataFlow(TenantId, triggerDataFlow.RtId,
                new TimeoutException("MongoDB election")));

        await Assert.That(async () => await TriggerManagementService.SchedulePipelinesAsync(TenantId,
                [_deployedFlowPipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        foreach (var scheduleId in TriggerManagementService.ScheduleIds(editedTrigger.RtId, _deployedFlowPipeline.RtId))
        {
            await DistributionEventHubService.Received(1).CancelScheduledRecurringSendAsync(scheduleId, ScheduleGroup);
        }

        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            editedTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(message => message.StartsWith($"Trigger '{editedTrigger.RtId}'") &&
                                      message.Contains($"Failed to get by data flow '{triggerDataFlow.RtId}'")));
    }

    [Test]
    public async Task SchedulePipelinesAsync_InvalidCronAndTheDataFlowHasNoPipelines_RecordsTheInvalidCron()
    {
        var editedTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        var triggerDataFlow = RtEntityCreator.CreateDataFlow();
        ArrangeTriggerOfDataFlow(editedTrigger, triggerDataFlow);
        CommunicationRepository.GetPipelinesAsync(TenantId, triggerDataFlow.RtId).ThrowsAsync(
            CommunicationRepositoryException.DataFlowNotFound(TenantId, triggerDataFlow.RtId));

        await Assert.That(async () => await TriggerManagementService.SchedulePipelinesAsync(TenantId,
                [_deployedFlowPipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        await AssertTheInvalidCronTriggerIsInErrorAndUnscheduledAsync(editedTrigger);
    }

    private void ArrangeTriggerOfDataFlow(RtPipelineTrigger trigger, RtDataFlow dataFlow)
    {
        ArrangeTriggers((trigger, [_deployedFlowPipeline]));
        CommunicationRepository.GetTriggerTopologyAsync(TenantId).Returns(new List<PipelineTriggerTopology>
        {
            new(trigger, dataFlow.RtId, [_deployedFlowPipeline.RtId])
        });
    }

    [Test]
    public async Task SchedulePipelinesAsync_InvalidCronAndACancelFails_TheTriggerReadsErrorWithTheCancelFailure()
    {
        var editedTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        ArrangeTriggers((editedTrigger, [_deployedFlowPipeline]));
        DistributionEventHubService.CancelScheduledRecurringSendAsync(
                PipelineJobId(editedTrigger, _deployedFlowPipeline), ScheduleGroup)
            .ThrowsAsync(new InvalidOperationException("scheduler unreachable"));

        await Assert.That(async () => await TriggerManagementService.SchedulePipelinesAsync(TenantId,
                [_deployedFlowPipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            editedTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            editedTrigger.RtId, RtDeploymentStateEnum.Deployed);
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(), Arg.Any<RecurringSchedulingOptions>());
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(message => message.StartsWith($"Trigger '{editedTrigger.RtId}'") &&
                                      message.Contains("scheduler unreachable")));
    }

    [Test]
    public async Task UpdateScheduleAsync_BlueprintRefreshOfATriggerEditedToAnInvalidCron_RemovesItsJobsWithTheGroup()
    {
        var editedTrigger = RtEntityCreator.CreatePipelineTrigger("not a cron");
        ArrangeTriggers((editedTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));

        await Assert.That(async () =>
                await TriggerManagementService.UpdateScheduleAsync(TenantId, new HashSet<OctoObjectId>()))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await RemoveRecurringJobsCommandClient.Received(1).GetResponseWithRetry<GenericCommandResponse>(
            Arg.Is<RemoveRecurringJobsByScheduleGroupRequest>(request => request.ScheduleGroup == ScheduleGroup),
            Arg.Any<int>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
        await AssertTheInvalidCronTriggerIsInErrorAndUnscheduledAsync(editedTrigger);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    private async Task AssertTheInvalidCronTriggerIsInErrorAndUnscheduledAsync(RtPipelineTrigger invalidCronTrigger)
    {
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId!.StartsWith(invalidCronTrigger.RtId.ToString())));
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            invalidCronTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            invalidCronTrigger.RtId, RtDeploymentStateEnum.Deployed);
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(message => message.StartsWith($"Trigger '{invalidCronTrigger.RtId}'") &&
                                      message.Contains(invalidCronTrigger.CronExpression!)));
    }

    private void ArrangeSchedulingFailsFor(RtPipelineTrigger failingTrigger, RtPipeline failingPipeline)
    {
        DistributionEventHubService.ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
                Arg.Is<RecurringSchedulingOptions>(options =>
                    options.ScheduleId == PipelineJobId(failingTrigger, failingPipeline)))
            .ThrowsAsync(new InvalidOperationException("scheduler refused the job"));
    }

    private async Task AssertOnlyTheFailingTriggerIsInErrorAsync()
    {
        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_otherFlowTrigger, _otherFlowPipeline)));
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(message => message.Contains(_deployedFlowTrigger.RtId.ToString())));
    }

    [Test]
    public async Task UpdateScheduleAsync_OneTriggerFailing_TheOthersAreStillScheduled_ThenItThrows()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeSchedulingFailsFor(_deployedFlowTrigger, _deployedFlowPipeline);

        var thrown = await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        await Assert.That(thrown!.SomeTriggersNotScheduled).IsTrue();
        await AssertOnlyTheFailingTriggerIsInErrorAsync();
    }

    [Test]
    public async Task UpdateScheduleAsync_TheScheduleGroupCannotBeRemoved_IsNotReportedAsSomeTriggersFailing()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        RemoveRecurringJobsCommandClient.GetResponseWithRetry<GenericCommandResponse>(
                Arg.Any<RemoveRecurringJobsByScheduleGroupRequest>(), Arg.Any<int>(), Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .ThrowsAsync(new InvalidOperationException("scheduler unreachable"));

        var thrown = await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        await Assert.That(thrown!.SomeTriggersNotScheduled).IsFalse();
    }

    [Test]
    public async Task SchedulePipelinesAsync_OneTriggerFailing_TheOthersAreStillScheduled_ThenItThrows()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeSchedulingFailsFor(_deployedFlowTrigger, _deployedFlowPipeline);

        await Assert.That(async () => await TriggerManagementService.SchedulePipelinesAsync(TenantId,
                [_deployedFlowPipeline.RtId, _otherFlowPipeline.RtId]))
            .Throws<TriggerManagementServiceException>();

        await AssertOnlyTheFailingTriggerIsInErrorAsync();
    }

    [Test]
    public async Task UpdateScheduleAsync_TriggerRemovedFromTheRepository_HasNoJobLeft()
    {
        ArrangeTriggers((_otherFlowTrigger, [_otherFlowPipeline]));

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await RemoveRecurringJobsCommandClient.Received(1).GetResponseWithRetry<GenericCommandResponse>(
            Arg.Is<RemoveRecurringJobsByScheduleGroupRequest>(request => request.ScheduleGroup == ScheduleGroup),
            Arg.Any<int>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId!.StartsWith(_deployedFlowTrigger.RtId.ToString())));
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_otherFlowTrigger, _otherFlowPipeline) &&
                options.CronExpression == _otherFlowTrigger.CronExpression));
    }

    [Test]
    public async Task UpdateScheduleAsync_OnDemandAdapter_SchedulesThePipelineJobAndItsCoWake()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        ArrangeAdapterMode(RtLifecycleModeEnum.OnDemand);

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline)));
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<LifecycleWakeMessage>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == $"{_deployedFlowTrigger.RtId}-wake-{_deployedFlowPipeline.RtId}" &&
                options.CronExpression == _deployedFlowTrigger.CronExpression));
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<LeaseTriggerMessage>(), Arg.Any<string>(), Arg.Any<RecurringSchedulingOptions>());
    }

    [Test]
    public async Task UpdateScheduleAsync_LeasedAdapter_SchedulesTheLeaseQueueJobOnly()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        ArrangeAdapterMode(RtLifecycleModeEnum.Leased);

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<LeaseTriggerMessage>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == $"{_deployedFlowTrigger.RtId}-lease-{_deployedFlowPipeline.RtId}" &&
                options.CronExpression == _deployedFlowTrigger.CronExpression));
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(), Arg.Any<RecurringSchedulingOptions>());
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<LifecycleWakeMessage>(), Arg.Any<string>(), Arg.Any<RecurringSchedulingOptions>());
    }

    [Test]
    public async Task UpdateScheduleAsync_RepeatedWithoutChange_RegistersTheSameJobsAndLeavesUndeployedOnesOut()
    {
        _otherFlowPipeline.DeploymentState = RtDeploymentStateEnum.Undeployed;
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        var registeredJobs = new List<RecurringSchedulingOptions>();
        DistributionEventHubService.When(service => service.ScheduleRecurringSendAsync(
                Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(), Arg.Any<RecurringSchedulingOptions>()))
            .Do(call => registeredJobs.Add(call.Arg<RecurringSchedulingOptions>()));

        await TriggerManagementService.UpdateScheduleAsync(TenantId);
        var jobsAfterFirstRun = registeredJobs.ToList();
        registeredJobs.Clear();
        await TriggerManagementService.UpdateScheduleAsync(TenantId);
        var jobsAfterSecondRun = registeredJobs.ToList();

        var expectedJobId = PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline);
        using var _ = Assert.Multiple();
        await Assert.That(jobsAfterFirstRun.Select(job => (job.ScheduleId, job.CronExpression, job.ScheduleGroup)))
            .IsEquivalentTo([(expectedJobId, _deployedFlowTrigger.CronExpression, ScheduleGroup)]);
        await Assert.That(jobsAfterSecondRun.Select(job => (job.ScheduleId, job.CronExpression, job.ScheduleGroup)))
            .IsEquivalentTo(jobsAfterFirstRun.Select(job => (job.ScheduleId, job.CronExpression, job.ScheduleGroup)));
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UpdateScheduleAsync_TheErrorEventCannotBeStored_TheTriggerStillReadsErrorAndTheOthersAreScheduled()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeSchedulingFailsFor(_deployedFlowTrigger, _deployedFlowPipeline);
        CommunicationEventService.StoreErrorEventAsync(TenantId,
                Arg.Is<string>(message => message.Contains(_deployedFlowTrigger.RtId.ToString())))
            .ThrowsAsync(new InvalidOperationException("event store unreachable"));

        await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UpdateScheduleAsync_TheSuccessEventCannotBeStored_DoesNotReportTheScheduleAsFailed()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        CommunicationEventService.StoreInformationEventAsync(TenantId,
                Arg.Is<string>(message => message.StartsWith("Trigger schedule updated")))
            .ThrowsAsync(new InvalidOperationException("event store unreachable"));

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
        await CommunicationEventService.DidNotReceive().StoreErrorEventAsync(TenantId,
            Arg.Is<string>(message => message.StartsWith("Trigger schedule update failed")));
    }

    [Test]
    public async Task UpdateScheduleAsync_OneTriggerFailingAndTheSummaryEventCannotBeStored_StillReportsSomeTriggersNotScheduled()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeSchedulingFailsFor(_deployedFlowTrigger, _deployedFlowPipeline);
        CommunicationEventService.StoreErrorEventAsync(TenantId,
                Arg.Is<string>(message => message.StartsWith("Trigger schedule update failed")))
            .ThrowsAsync(new InvalidOperationException("event store unreachable"));

        var thrown = await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        await Assert.That(thrown!.SomeTriggersNotScheduled).IsTrue();
        await AssertOnlyTheFailingTriggerIsInErrorAsync();
    }

    [Test]
    public async Task UpdateScheduleAsync_EveryTriggerFailing_IsAFailedRebuildAndNotSomeTriggersNotScheduled()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeSchedulingFailsFor(_deployedFlowTrigger, _deployedFlowPipeline);
        ArrangeSchedulingFailsFor(_otherFlowTrigger, _otherFlowPipeline);

        var thrown = await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await Assert.That(thrown!.SomeTriggersNotScheduled).IsFalse();
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Error);
    }

    [Test]
    public async Task UpdateScheduleAsync_EverySchedulingAttemptFailingNextToAnUndeployedOnlyTrigger_IsAFailedRebuild()
    {
        var undeployedOnlyTrigger = RtEntityCreator.CreatePipelineTrigger();
        var undeployedPipeline = RtEntityCreator.CreatePipeline();
        undeployedPipeline.DeploymentState = RtDeploymentStateEnum.Undeployed;
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]),
            (undeployedOnlyTrigger, [undeployedPipeline]));
        ArrangeSchedulingFailsFor(_deployedFlowTrigger, _deployedFlowPipeline);
        ArrangeSchedulingFailsFor(_otherFlowTrigger, _otherFlowPipeline);

        var thrown = await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        await Assert.That(thrown!.SomeTriggersNotScheduled).IsFalse();
    }

    [Test]
    public async Task RemoveScheduleAsync_TheJobsCannotBeRemoved_RestoresTheTriggerStatesBeforeThePause()
    {
        _deployedFlowTrigger.DeploymentState = RtDeploymentStateEnum.Deployed;
        CommunicationRepository.GetTriggersAsync(TenantId).Returns([_deployedFlowTrigger]);
        RemoveRecurringJobsCommandClient.GetResponseWithRetry<GenericCommandResponse>(
                Arg.Any<RemoveRecurringJobsByScheduleGroupRequest>(), Arg.Any<int>(), Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .ThrowsAsync(new InvalidOperationException("scheduler unreachable"));

        await Assert.That(async () => await TriggerManagementService.RemoveScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        Received.InOrder(() =>
        {
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _deployedFlowTrigger.RtId,
                RtDeploymentStateEnum.Paused);
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _deployedFlowTrigger.RtId,
                RtDeploymentStateEnum.Deployed);
        });
    }

    [Test]
    public async Task GetPausedTriggerRtIdsAsync_ReturnsOnlyThePausedTriggers()
    {
        _deployedFlowTrigger.DeploymentState = RtDeploymentStateEnum.Deployed;
        _otherFlowTrigger.DeploymentState = RtDeploymentStateEnum.Paused;
        var newTrigger = RtEntityCreator.CreatePipelineTrigger();
        newTrigger.DeploymentState = RtDeploymentStateEnum.Undeployed;
        var triggerOfAnInterruptedRebuild = RtEntityCreator.CreatePipelineTrigger();
        triggerOfAnInterruptedRebuild.DeploymentState = RtDeploymentStateEnum.Pending;
        CommunicationRepository.GetTriggersAsync(TenantId)
            .Returns([_deployedFlowTrigger, _otherFlowTrigger, newTrigger, triggerOfAnInterruptedRebuild]);

        var pausedTriggerRtIds = await TriggerManagementService.GetPausedTriggerRtIdsAsync(TenantId);

        await Assert.That(pausedTriggerRtIds).IsEquivalentTo([_otherFlowTrigger.RtId]);
    }

    [Test]
    public async Task UpdateScheduleAsync_PausedTrigger_StaysUnscheduledWhileADeployedOneIsRescheduled()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        var pausedTriggerRtIds = new HashSet<OctoObjectId> { _otherFlowTrigger.RtId };

        await TriggerManagementService.UpdateScheduleAsync(TenantId, pausedTriggerRtIds);

        using var _ = Assert.Multiple();
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId == PipelineJobId(_deployedFlowTrigger, _deployedFlowPipeline)));
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options =>
                options.ScheduleId!.StartsWith(_otherFlowTrigger.RtId.ToString())));
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UpdateScheduleAsync_WithPausedTriggers_RemovesTheJobsWithoutSettingTheTriggersPending()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]));
        CommunicationRepository.GetTriggersAsync(TenantId).Returns([_deployedFlowTrigger]);

        await TriggerManagementService.UpdateScheduleAsync(TenantId, new HashSet<OctoObjectId>());

        using var _ = Assert.Multiple();
        await RemoveRecurringJobsCommandClient.Received(1).GetResponseWithRetry<GenericCommandResponse>(
            Arg.Is<RemoveRecurringJobsByScheduleGroupRequest>(request => request.ScheduleGroup == ScheduleGroup),
            Arg.Any<int>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Pending);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task SetUnpausedTriggersErrorAsync_SetsErrorOnlyOnTriggersTheRebuildWouldSchedule()
    {
        var pausedTrigger = RtEntityCreator.CreatePipelineTrigger();
        var undeployedOnlyTrigger = RtEntityCreator.CreatePipelineTrigger();
        var undeployedPipeline = RtEntityCreator.CreatePipeline();
        undeployedPipeline.DeploymentState = RtDeploymentStateEnum.Undeployed;
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (pausedTrigger, [_otherFlowPipeline]),
            (undeployedOnlyTrigger, [undeployedPipeline]));

        await TriggerManagementService.SetUnpausedTriggersErrorAsync(TenantId,
            new HashSet<OctoObjectId> { pausedTrigger.RtId });

        using var _ = Assert.Multiple();
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            pausedTrigger.RtId, Arg.Any<RtDeploymentStateEnum>());
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            undeployedOnlyTrigger.RtId, Arg.Any<RtDeploymentStateEnum>());
    }

    private void ArrangeDeletedTrigger() => CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, Arg.Any<RtDeploymentStateEnum>())
        .ThrowsAsync(EntityNotFoundException.IdNotFound("RtEntity", _deployedFlowTrigger.RtId.ToString()));

    [Test]
    public async Task UnschedulePipelinesAsync_TriggerDeletedMeanwhile_TheOtherTriggerIsStillUnscheduled()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeDeletedTrigger();

        await TriggerManagementService.UnschedulePipelinesAsync(TenantId,
            [_deployedFlowPipeline.RtId, _otherFlowPipeline.RtId]);

        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Undeployed);
    }

    [Test]
    public async Task RemoveScheduleAsync_TriggerDeletedMeanwhile_TheOtherIsPausedAndTheJobsAreRemoved()
    {
        CommunicationRepository.GetTriggersAsync(TenantId).Returns(new[] { _deployedFlowTrigger, _otherFlowTrigger });
        ArrangeDeletedTrigger();

        await TriggerManagementService.RemoveScheduleAsync(TenantId);

        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Paused);
        await RemoveRecurringJobsCommandClient.ReceivedWithAnyArgs(1).GetResponseWithRetry<GenericCommandResponse>(
            default!);
    }

    private async Task AssertTheDeletedTriggerHasNoJobAndIsNoFailureAsync(params RtPipeline[] pipelines)
    {
        foreach (var scheduleId in pipelines.SelectMany(pipeline =>
                     TriggerManagementService.ScheduleIds(_deployedFlowTrigger.RtId, pipeline.RtId)))
        {
            await DistributionEventHubService.Received().CancelScheduledRecurringSendAsync(scheduleId, ScheduleGroup);
        }

        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(TenantId,
            _deployedFlowTrigger.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
        await CommunicationEventService.DidNotReceiveWithAnyArgs().StoreErrorEventAsync(default!, default!);
    }

    [Test]
    public async Task UpdateScheduleAsync_TriggerDeletedWhileItIsScheduled_ItsJobsAreCancelledAndItIsNoFailure()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeDeletedTrigger();

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        using var _ = Assert.Multiple();
        await AssertTheDeletedTriggerHasNoJobAndIsNoFailureAsync(_deployedFlowPipeline);
    }

    [Test]
    public async Task SchedulePipelinesAsync_TriggerDeletedWhileItIsScheduled_TheJobsOfAllItsPipelinesAreCancelled()
    {
        var scheduledEarlier = RtEntityCreator.CreatePipeline();
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline, scheduledEarlier]),
            (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeDeletedTrigger();

        await TriggerManagementService.SchedulePipelinesAsync(TenantId,
            [_deployedFlowPipeline.RtId, _otherFlowPipeline.RtId]);

        using var _ = Assert.Multiple();
        await AssertTheDeletedTriggerHasNoJobAndIsNoFailureAsync(_deployedFlowPipeline, scheduledEarlier);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task UpdateScheduleAsync_ATriggerThatIsNotScheduledIsDeletedMeanwhile_IsNoFailure(bool hasPipeline)
    {
        _deployedFlowPipeline.DeploymentState = RtDeploymentStateEnum.Undeployed;
        ArrangeTriggers((_deployedFlowTrigger, hasPipeline ? [_deployedFlowPipeline] : []),
            (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeDeletedTrigger();

        await TriggerManagementService.UpdateScheduleAsync(TenantId);

        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId,
            _otherFlowTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task UpdateScheduleAsync_EveryOtherTriggerFailsNextToADeletedOne_IsAFailedRebuild()
    {
        ArrangeTriggers((_deployedFlowTrigger, [_deployedFlowPipeline]), (_otherFlowTrigger, [_otherFlowPipeline]));
        ArrangeDeletedTrigger();
        ArrangeSchedulingFailsFor(_otherFlowTrigger, _otherFlowPipeline);

        var thrown = await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId))
            .Throws<TriggerManagementServiceException>();

        await Assert.That(thrown!.SomeTriggersNotScheduled).IsFalse();
    }
}
