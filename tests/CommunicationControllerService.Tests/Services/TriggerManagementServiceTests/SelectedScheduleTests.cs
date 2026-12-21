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

/// <summary>
///     AB#9387: a limited DeployTriggers / UndeployTriggers changes only the selected triggers. The tenant: data flow A with
///     pipelines pA (triggered by the enabled trigger tA1 and the disabled trigger tA2) and pA2 (triggered by none), data flow
///     B with pipeline pB (triggered by tB), and an empty data flow C. Every test proves that the triggers outside the
///     selection see no write: no deployment state, no cancel or schedule of their recurring jobs and never the removal of
///     the tenant's schedule group.
/// </summary>
[SuppressMessage("Non-substitutable member", "NS1004:Argument matcher used with a non-virtual member of a class.")]
[SuppressMessage("Usage", "NS5000:Unused received check.")]
internal class SelectedScheduleTests : TriggerManagementServiceTestsBase
{
    private const string ScheduleGroup = "pipelineTrigger-" + TenantId;

    private readonly OctoObjectId _dataFlowA = OctoObjectId.GenerateNewId();
    private readonly OctoObjectId _dataFlowB = OctoObjectId.GenerateNewId();
    private readonly OctoObjectId _dataFlowC = OctoObjectId.GenerateNewId();
    private readonly RtPipeline _pA = RtEntityCreator.CreatePipeline();
    private readonly RtPipeline _pA2 = RtEntityCreator.CreatePipeline();
    private readonly RtPipeline _pB = RtEntityCreator.CreatePipeline();
    private readonly RtPipelineTrigger _tA1 = RtEntityCreator.CreatePipelineTrigger("0 * * * *", "tA1");
    private readonly RtPipelineTrigger _tA2 = RtEntityCreator.CreatePipelineTrigger("5 * * * *", "tA2");
    private readonly RtPipelineTrigger _tB = RtEntityCreator.CreatePipelineTrigger("10 * * * *", "tB");

    public SelectedScheduleTests()
    {
        _tA2.Enabled = false;

        CommunicationRepository.GetTriggerTopologyAsync(TenantId).Returns(new List<PipelineTriggerTopology>
        {
            new(_tA1, _dataFlowA, [_pA.RtId]),
            new(_tA2, _dataFlowA, [_pA.RtId]),
            new(_tB, _dataFlowB, [_pB.RtId])
        });
        // enabled triggers only, as the repository answers it
        CommunicationRepository.GetTriggersAndPipelinesAsync(TenantId).Returns(
            new Dictionary<RtPipelineTrigger, IList<RtPipeline>>
            {
                { _tA1, new List<RtPipeline> { _pA } },
                { _tB, new List<RtPipeline> { _pB } }
            });
        CommunicationRepository.GetTriggersAsync(TenantId).Returns(new[] { _tA1, _tA2, _tB });

        foreach (var pipeline in new[] { _pA, _pA2, _pB })
        {
            CommunicationRepository.GetPipelineAsync(TenantId,
                    Arg.Is<RtEntityId>(x => x.RtId == pipeline.RtId))
                .Returns(pipeline);
        }

        foreach (var dataFlow in new[] { _dataFlowA, _dataFlowB, _dataFlowC })
        {
            CommunicationRepository.GetDataFlowAsync(TenantId, dataFlow)
                .Returns(new RtDataFlow { RtId = dataFlow, CkTypeId = SystemCommunicationCkIds.RtCkDataFlowTypeId });
        }

        CommunicationRepository.GetPipelinesAsync(TenantId, _dataFlowA).Returns(new[] { _pA, _pA2 });
        CommunicationRepository.GetPipelinesAsync(TenantId, _dataFlowB).Returns(new[] { _pB });
    }

    // ── limited deploy ──────────────────────────────────────────────────────────

    [Test]
    public async Task Deploy_ByTriggerIds_SchedulesOnlyTheseTriggers()
    {
        await TriggerManagementService.UpdateScheduleAsync(TenantId,
            new PipelineTriggerSelection(TriggerRtIds: [_tA1.RtId.ToString()]));

        await AssertScheduledOnly(_tA1, _pA);
        await AssertStateWrites(deployed: [_tA1], pending: [_tA1]);
        await AssertCancelledOnly(_tA1, [_pA, _pA2]);
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Deploy_ByPipeline_SelectsEveryTriggerOfThePipeline_ADisabledOneIsUndeployed()
    {
        await TriggerManagementService.UpdateScheduleAsync(TenantId,
            new PipelineTriggerSelection(PipelineRtId: _pA.RtId.ToString()));

        await AssertScheduledOnly(_tA1, _pA);
        // as the tenant-wide deploy (AB#10359): a disabled trigger is Undeployed, never Paused
        await AssertStateWrites(deployed: [_tA1], pending: [_tA1], undeployed: [_tA2]);
        await AssertTenantGroupNeverRemoved();
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            Arg.Is<string>(x => x.StartsWith(_tB.RtId.ToString())), Arg.Any<string>());
    }

    [Test]
    public async Task Deploy_ByDataFlow_SchedulesOnlyTheTriggersOfThatDataFlow()
    {
        await TriggerManagementService.UpdateScheduleAsync(TenantId,
            new PipelineTriggerSelection(DataFlowRtId: _dataFlowB.ToString()));

        await AssertScheduledOnly(_tB, _pB);
        await AssertStateWrites(deployed: [_tB], pending: [_tB]);
        await AssertCancelledOnly(_tB, [_pB]);
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Deploy_Limited_UsesTheSameScheduleIdsAsTheTenantWideDeploy()
    {
        await TriggerManagementService.UpdateScheduleAsync(TenantId,
            new PipelineTriggerSelection(TriggerRtIds: [_tA1.RtId.ToString()]));

        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(),
            Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(o =>
                o.ScheduleId == $"{_tA1.RtId}-pipeline-{_pA.RtId}" && o.ScheduleGroup == ScheduleGroup));
    }

    [Test]
    public async Task Deploy_Limited_AFailingTriggerIsError_TheOthersAreStillScheduled_TheCallFailsOnce()
    {
        DistributionEventHubService.ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
                Arg.Is<RecurringSchedulingOptions>(o => o.ScheduleId.StartsWith(_tA1.RtId.ToString())))
            .Returns(Task.FromException(new InvalidOperationException("hub down")));

        await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId,
                new PipelineTriggerSelection(TriggerRtIds: [_tA1.RtId.ToString(), _tB.RtId.ToString()])))
            .Throws<TriggerManagementServiceException>();

        // AB#10167 as in the tenant-wide deploy: tA1 is Error, tB is still scheduled and Deployed
        await CommunicationRepository.Received(1)
            .SetPipelineTriggerDeploymentStateAsync(TenantId, _tA1.RtId, RtDeploymentStateEnum.Error);
        await CommunicationRepository.Received(1)
            .SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId, RtDeploymentStateEnum.Deployed);
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(),
            Arg.Any<string>(), Arg.Is<RecurringSchedulingOptions>(o => o.ScheduleId == $"{_tB.RtId}-pipeline-{_pB.RtId}"));
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Deploy_Limited_AnInvalidCronTriggerIsError_TheOtherSelectedOneIsStillScheduled()
    {
        _tA1.CronExpression = "not a cron";

        await Assert.That(async () => await TriggerManagementService.UpdateScheduleAsync(TenantId,
                new PipelineTriggerSelection(TriggerRtIds: [_tA1.RtId.ToString(), _tB.RtId.ToString()])))
            .Throws<TriggerManagementServiceException>();

        using var _ = Assert.Multiple();
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(
            Arg.Any<PipelineTriggerSchedule>(), Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(options => options.ScheduleId!.StartsWith(_tA1.RtId.ToString())));
        await CommunicationRepository.Received(1)
            .SetPipelineTriggerDeploymentStateAsync(TenantId, _tA1.RtId, RtDeploymentStateEnum.Error);
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(message => message.StartsWith($"Trigger '{_tA1.RtId}'") && message.Contains("not a cron")));
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(),
            Arg.Any<string>(), Arg.Is<RecurringSchedulingOptions>(o => o.ScheduleId == $"{_tB.RtId}-pipeline-{_pB.RtId}"));
        await CommunicationRepository.Received(1)
            .SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId, RtDeploymentStateEnum.Deployed);
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Undeploy_Limited_ACancelThatFails_RestoresTheTriggerStates()
    {
        _tB.DeploymentState = RtDeploymentStateEnum.Deployed;
        DistributionEventHubService.CancelScheduledRecurringSendAsync(Arg.Any<string>(), Arg.Any<string>())
            .Returns(Task.FromException(new InvalidOperationException("bus down")));

        await Assert.That(async () => await TriggerManagementService.RemoveScheduleAsync(TenantId,
                new PipelineTriggerSelection(TriggerRtIds: [_tB.RtId.ToString()])))
            .Throws<TriggerManagementServiceException>();

        // Paused would claim a pause (AB#10359) while the job still runs: the state before the call comes back
        Received.InOrder(() =>
        {
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId,
                RtDeploymentStateEnum.Paused);
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId,
                RtDeploymentStateEnum.Deployed);
        });
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Undeploy_Limited_ACancelThatFailsLater_TheRemovedTriggerStaysPaused_ThePartlyRemovedOneIsError()
    {
        _tA1.DeploymentState = RtDeploymentStateEnum.Deployed;
        _tB.DeploymentState = RtDeploymentStateEnum.Deployed;
        // every cancel of tA1 returns; the cancel of tB's lease job fails after its pipeline id was cancelled - for a
        // lease-routed trigger that first cancel hits no job and its lease job still fires
        DistributionEventHubService.CancelScheduledRecurringSendAsync($"{_tB.RtId}-lease-{_pB.RtId}", Arg.Any<string>())
            .Returns(Task.FromException(new InvalidOperationException("bus down")));

        await Assert.That(async () => await TriggerManagementService.RemoveScheduleAsync(TenantId,
                new PipelineTriggerSelection(TriggerRtIds: [_tA1.RtId.ToString(), _tB.RtId.ToString()])))
            .Throws<TriggerManagementServiceException>();

        // tA1: all its sends are gone, Paused is true - Deployed would claim a schedule that is gone
        await CommunicationRepository.Received(1)
            .SetPipelineTriggerDeploymentStateAsync(TenantId, _tA1.RtId, RtDeploymentStateEnum.Paused);
        await CommunicationRepository.DidNotReceive()
            .SetPipelineTriggerDeploymentStateAsync(TenantId, _tA1.RtId, RtDeploymentStateEnum.Deployed);
        await CommunicationRepository.DidNotReceive()
            .SetPipelineTriggerDeploymentStateAsync(TenantId, _tA1.RtId, RtDeploymentStateEnum.Error);
        // tB: neither Deployed nor Paused is true, it is Error with an event (as AB#10167); a retry heals it
        Received.InOrder(() =>
        {
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId,
                RtDeploymentStateEnum.Paused);
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId,
                RtDeploymentStateEnum.Error);
        });
        await CommunicationRepository.DidNotReceive()
            .SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId, RtDeploymentStateEnum.Deployed);
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains(_tB.RtId.ToString()) && m.Contains("partly removed")));
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Undeploy_Limited_TheDataFlowReadFails_RestoresTheTriggerState_AndCancelsNothing()
    {
        _tB.DeploymentState = RtDeploymentStateEnum.Deployed;
        var dataFlowReadFailure = CommunicationRepositoryException.CommonFailedGettingByDataFlow(TenantId,
            _dataFlowB, new TimeoutException("MongoDB election"));
        CommunicationRepository.GetPipelinesAsync(TenantId, _dataFlowB).ThrowsAsync(dataFlowReadFailure);

        await Assert.That(async () => await TriggerManagementService.RemoveScheduleAsync(TenantId,
                new PipelineTriggerSelection(TriggerRtIds: [_tB.RtId.ToString()])))
            .Throws<TriggerManagementServiceException>();

        Received.InOrder(() =>
        {
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId,
                RtDeploymentStateEnum.Paused);
            CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId,
                RtDeploymentStateEnum.Deployed);
        });
        await DistributionEventHubService.DidNotReceive()
            .CancelScheduledRecurringSendAsync(Arg.Any<string>(), Arg.Any<string>());
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Undeploy_Limited_TheDataFlowIsNotFound_CountsAsADataFlowWithoutPipelines()
    {
        var dataFlowNotFound = CommunicationRepositoryException.DataFlowNotFound(TenantId, _dataFlowB);
        CommunicationRepository.GetPipelinesAsync(TenantId, _dataFlowB).ThrowsAsync(dataFlowNotFound);

        await TriggerManagementService.RemoveScheduleAsync(TenantId,
            new PipelineTriggerSelection(TriggerRtIds: [_tB.RtId.ToString()]));

        await AssertStateWrites(deployed: [], pending: [], paused: [_tB]);
        await AssertCancelledOnly(_tB, [_pB]);
        await AssertTenantGroupNeverRemoved();
    }

    // ── limited undeploy ────────────────────────────────────────────────────────

    [Test]
    public async Task Undeploy_ByTriggerIds_RemovesOnlyTheseTriggers()
    {
        await TriggerManagementService.RemoveScheduleAsync(TenantId,
            new PipelineTriggerSelection(TriggerRtIds: [_tB.RtId.ToString()]));

        await AssertStateWrites(deployed: [], pending: [], paused: [_tB]);
        await AssertCancelledOnly(_tB, [_pB]);
        await AssertNothingScheduled();
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Undeploy_ByPipeline_RemovesEveryTriggerOfThePipeline()
    {
        await TriggerManagementService.RemoveScheduleAsync(TenantId,
            new PipelineTriggerSelection(PipelineRtId: _pA.RtId.ToString()));

        await AssertStateWrites(deployed: [], pending: [], paused: [_tA1, _tA2]);
        await AssertNothingScheduled();
        await AssertTenantGroupNeverRemoved();
        await DistributionEventHubService.DidNotReceive().CancelScheduledRecurringSendAsync(
            Arg.Is<string>(x => x.StartsWith(_tB.RtId.ToString())), Arg.Any<string>());
    }

    [Test]
    public async Task Undeploy_ByDataFlow_CancelsEveryScheduleIdOfTheTrigger_AlsoOfADetachedPipelineOfItsDataFlow()
    {
        await TriggerManagementService.RemoveScheduleAsync(TenantId,
            new PipelineTriggerSelection(DataFlowRtId: _dataFlowA.ToString()));

        await AssertStateWrites(deployed: [], pending: [], paused: [_tA1, _tA2]);
        // pA2 is not triggered by tA1 now; a schedule left from an earlier association is removed too
        foreach (var kind in new[] { "pipeline", "lease", "wake" })
        {
            await DistributionEventHubService.Received(1)
                .CancelScheduledRecurringSendAsync($"{_tA1.RtId}-{kind}-{_pA2.RtId}", ScheduleGroup);
        }

        await AssertNothingScheduled();
        await AssertTenantGroupNeverRemoved();
    }

    // ── no selection = today ────────────────────────────────────────────────────

    [Test]
    public async Task Deploy_WithoutSelection_IsTheTenantWideDeploy()
    {
        await TriggerManagementService.UpdateScheduleAsync(TenantId, PipelineTriggerSelection.All);

        await RemoveRecurringJobsCommandClient.Received(1).GetResponseWithRetry<GenericCommandResponse>(
            Arg.Is<RemoveRecurringJobsByScheduleGroupRequest>(r => r.ScheduleGroup == ScheduleGroup));
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId, _tA1.RtId,
            RtDeploymentStateEnum.Deployed);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId,
            RtDeploymentStateEnum.Deployed);
        // the tenant-wide deploy removes the whole group; per id it only cancels the routes it does not use (AB#9818),
        // never the pipeline route it schedules
        await DistributionEventHubService.DidNotReceive()
            .CancelScheduledRecurringSendAsync(Arg.Is<string>(x => x.Contains("-pipeline-")), Arg.Any<string>());
    }

    [Test]
    public async Task Undeploy_WithoutSelection_IsTheTenantWideUndeploy()
    {
        await TriggerManagementService.RemoveScheduleAsync(TenantId, PipelineTriggerSelection.All);

        await RemoveRecurringJobsCommandClient.Received(1).GetResponseWithRetry<GenericCommandResponse>(
            Arg.Is<RemoveRecurringJobsByScheduleGroupRequest>(r => r.ScheduleGroup == ScheduleGroup));
        foreach (var trigger in new[] { _tA1, _tA2, _tB })
        {
            await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId, trigger.RtId,
                RtDeploymentStateEnum.Paused);
        }
    }

    // ── invalid and empty selections: refused before anything changes ─────────

    public static IEnumerable<Func<SelectionCase>> InvalidSelections()
    {
        yield return () => new SelectionCase("two kinds",
            t => new PipelineTriggerSelection(TriggerRtIds: [t._tA1.RtId.ToString()], PipelineRtId: t._pA.RtId.ToString()));
        yield return () => new SelectionCase("all three kinds",
            t => new PipelineTriggerSelection([t._tA1.RtId.ToString()], t._pA.RtId.ToString(), t._dataFlowA.ToString()));
        yield return () => new SelectionCase("empty trigger list", _ => new PipelineTriggerSelection(TriggerRtIds: []));
        yield return () => new SelectionCase("malformed trigger id",
            _ => new PipelineTriggerSelection(TriggerRtIds: ["not-an-id"]));
        yield return () => new SelectionCase("unknown trigger id (or one of another tenant)",
            t => new PipelineTriggerSelection(TriggerRtIds:
                [t._tA1.RtId.ToString(), OctoObjectId.GenerateNewId().ToString()]));
        // AB#5701 (Teiresias): triggerRtIds [null] used to end in a NullReferenceException and a generic error
        yield return () => new SelectionCase("a null trigger id",
            t => new PipelineTriggerSelection(TriggerRtIds: [t._tA1.RtId.ToString(), null!]));
        yield return () => new SelectionCase("a pipeline id given as trigger id",
            t => new PipelineTriggerSelection(TriggerRtIds: [t._pA.RtId.ToString()]));
        yield return () => new SelectionCase("unknown pipeline",
            _ => new PipelineTriggerSelection(PipelineRtId: OctoObjectId.GenerateNewId().ToString()));
        yield return () => new SelectionCase("malformed pipeline id",
            _ => new PipelineTriggerSelection(PipelineRtId: ""));
        yield return () => new SelectionCase("unknown data flow",
            _ => new PipelineTriggerSelection(DataFlowRtId: OctoObjectId.GenerateNewId().ToString()));
    }

    [Test]
    [MethodDataSource(nameof(InvalidSelections))]
    public async Task AnInvalidSelection_IsRefused_BeforeAnyTriggerChanges(SelectionCase selectionCase)
    {
        var selection = selectionCase.Build(this);

        var deploy = await Assert.ThrowsAsync<PipelineTriggerSelectionException>(() =>
            TriggerManagementService.UpdateScheduleAsync(TenantId, selection));
        var undeploy = await Assert.ThrowsAsync<PipelineTriggerSelectionException>(() =>
            TriggerManagementService.RemoveScheduleAsync(TenantId, selection));

        await Assert.That(deploy!.IsEmpty).IsFalse();
        await Assert.That(undeploy!.IsEmpty).IsFalse();
        await AssertNothingChanged();
    }

    [Test]
    public async Task APipelineWithoutTriggers_IsReported_AndNothingChanges()
    {
        var selection = new PipelineTriggerSelection(PipelineRtId: _pA2.RtId.ToString());

        var e = await Assert.ThrowsAsync<PipelineTriggerSelectionException>(() =>
            TriggerManagementService.UpdateScheduleAsync(TenantId, selection));

        await Assert.That(e!.IsEmpty).IsTrue();
        await Assert.That(e.Message).Contains(_pA2.RtId.ToString());
        await AssertNothingChanged();
    }

    [Test]
    public async Task ADataFlowWithoutTriggers_IsReported_AndNothingChanges()
    {
        var selection = new PipelineTriggerSelection(DataFlowRtId: _dataFlowC.ToString());

        var e = await Assert.ThrowsAsync<PipelineTriggerSelectionException>(() =>
            TriggerManagementService.RemoveScheduleAsync(TenantId, selection));

        await Assert.That(e!.IsEmpty).IsTrue();
        await AssertNothingChanged();
    }

    [Test]
    public async Task ARefusal_NamesOnlyTheCauseAndTheGivenIds()
    {
        var unknown = OctoObjectId.GenerateNewId();

        var e = await Assert.ThrowsAsync<PipelineTriggerSelectionException>(() =>
            TriggerManagementService.UpdateScheduleAsync(TenantId,
                new PipelineTriggerSelection(TriggerRtIds: [unknown.ToString()])));

        await Assert.That(e!.Message).Contains(unknown.ToString());
        await Assert.That(e.Message).DoesNotContain(TenantId);
        await Assert.That(e.Message).DoesNotContain(_tA1.RtId.ToString());
    }

    // ── helpers ─────────────────────────────────────────────────────────────────

    /// <summary>One invalid selection; built per test, because the ids belong to the test instance.</summary>
    public sealed record SelectionCase(string Name, Func<SelectedScheduleTests, PipelineTriggerSelection> Build)
    {
        public override string ToString() => Name;
    }

    private async Task AssertScheduledOnly(RtPipelineTrigger trigger, RtPipeline pipeline)
    {
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(),
            Arg.Any<string>(), Arg.Any<RecurringSchedulingOptions>());
        await DistributionEventHubService.Received(1).ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(),
            Arg.Any<string>(),
            Arg.Is<RecurringSchedulingOptions>(o => o.ScheduleId == $"{trigger.RtId}-pipeline-{pipeline.RtId}"));
    }

    private async Task AssertStateWrites(RtPipelineTrigger[] deployed, RtPipelineTrigger[] pending,
        RtPipelineTrigger[]? undeployed = null, RtPipelineTrigger[]? paused = null)
    {
        undeployed ??= [];
        paused ??= [];
        foreach (var trigger in new[] { _tA1, _tA2, _tB })
        {
            await CommunicationRepository.Received(deployed.Contains(trigger) ? 1 : 0)
                .SetPipelineTriggerDeploymentStateAsync(TenantId, trigger.RtId, RtDeploymentStateEnum.Deployed);
            await CommunicationRepository.Received(pending.Contains(trigger) ? 1 : 0)
                .SetPipelineTriggerDeploymentStateAsync(TenantId, trigger.RtId, RtDeploymentStateEnum.Pending);
            await CommunicationRepository.Received(undeployed.Contains(trigger) ? 1 : 0)
                .SetPipelineTriggerDeploymentStateAsync(TenantId, trigger.RtId, RtDeploymentStateEnum.Undeployed);
            await CommunicationRepository.Received(paused.Contains(trigger) ? 1 : 0)
                .SetPipelineTriggerDeploymentStateAsync(TenantId, trigger.RtId, RtDeploymentStateEnum.Paused);
            await CommunicationRepository.DidNotReceive()
                .SetPipelineTriggerDeploymentStateAsync(TenantId, trigger.RtId, RtDeploymentStateEnum.Error);
        }
    }

    private async Task AssertCancelledOnly(RtPipelineTrigger trigger, RtPipeline[] candidates)
    {
        var expected = candidates
            .SelectMany(p => new[] { "pipeline", "lease", "wake" }.Select(k => $"{trigger.RtId}-{k}-{p.RtId}"))
            .ToHashSet();
        // every schedule id of the selected trigger is cancelled; a deploy cancels the unused routes (lease/wake) a second
        // time when it schedules the trigger again (AB#9818 CancelUnusedRoutesAsync), so the count per id is not exact -
        // but no schedule id outside the selection and no other schedule group is ever cancelled
        foreach (var scheduleId in expected)
        {
            await DistributionEventHubService.Received().CancelScheduledRecurringSendAsync(scheduleId, ScheduleGroup);
        }

        await DistributionEventHubService.DidNotReceive()
            .CancelScheduledRecurringSendAsync(Arg.Is<string>(x => !expected.Contains(x)), Arg.Any<string>());
        await DistributionEventHubService.DidNotReceive()
            .CancelScheduledRecurringSendAsync(Arg.Any<string>(), Arg.Is<string>(g => g != ScheduleGroup));
    }

    private async Task AssertNothingScheduled() =>
        await DistributionEventHubService.DidNotReceive().ScheduleRecurringSendAsync(Arg.Any<PipelineTriggerSchedule>(),
            Arg.Any<string>(), Arg.Any<RecurringSchedulingOptions>());

    private async Task AssertTenantGroupNeverRemoved() =>
        await RemoveRecurringJobsCommandClient.DidNotReceiveWithAnyArgs().GetResponseWithRetry<GenericCommandResponse>(
            Arg.Any<RemoveRecurringJobsByScheduleGroupRequest>());

    private async Task AssertNothingChanged()
    {
        await CommunicationRepository.DidNotReceive().SetPipelineTriggerDeploymentStateAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<RtDeploymentStateEnum>());
        await DistributionEventHubService.DidNotReceive()
            .CancelScheduledRecurringSendAsync(Arg.Any<string>(), Arg.Any<string>());
        await AssertNothingScheduled();
        await AssertTenantGroupNeverRemoved();
    }

    [Test]
    public async Task Undeploy_Limited_ATriggerDeletedMeanwhile_ItsJobsAreCancelledAndTheOtherIsRemoved()
    {
        CommunicationRepository.SetPipelineTriggerDeploymentStateAsync(TenantId, _tA1.RtId,
                Arg.Any<RtDeploymentStateEnum>())
            .ThrowsAsync(EntityNotFoundException.IdNotFound("RtEntity", _tA1.RtId.ToString()));

        await TriggerManagementService.RemoveScheduleAsync(TenantId,
            new PipelineTriggerSelection(TriggerRtIds: [_tA1.RtId.ToString(), _tB.RtId.ToString()]));

        await DistributionEventHubService.Received().CancelScheduledRecurringSendAsync(
            Arg.Is<string>(id => id.StartsWith(_tA1.RtId.ToString())), ScheduleGroup);
        await CommunicationRepository.Received(1).SetPipelineTriggerDeploymentStateAsync(TenantId, _tB.RtId,
            RtDeploymentStateEnum.Paused);
    }
}
