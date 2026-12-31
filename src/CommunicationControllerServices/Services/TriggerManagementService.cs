using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Common.DistributionEventHub;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Communication.Contracts.MessageObjects;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

internal class TriggerManagementService(
    ILogger<TriggerManagementService> logger,
    ICommunicationRepository communicationRepository,
    ICommandClient<RemoveRecurringJobsByScheduleGroupRequest> removeRecurringJobsByScheduleGroupCommandClient,
    IRoutedCommandClient<ExecutePipelineRequest> executeMeshPipelineCommandClient,
    IDistributionEventHubService distributionEventHubService,
    ICommunicationEventService eventService,
    IWorkloadLifecycleService workloadLifecycleService,
    ILifecycleConfigurationService lifecycleConfigurationService,
    ILeaseSchedulerWakeSignal leaseSchedulerWakeSignal,
    IExecutionEnvelope executionEnvelope,
    IPipelineDefinitionService pipelineDefinitionService)
    : ITriggerManagementService
{
    private const string PipelineRoute = "pipeline";
    private const string LeaseRoute = "lease";
    private const string WakeRoute = "wake";

    public async Task<PipelineExecutionDataDto> StartExecutePipelineAsync(string tenantId,
        OctoObjectId pipelineRtId, string? pipelineInput, bool isDryRun = false,
        ExecutePipelineCaller? caller = null, string? callerAccessToken = null,
        RtPipelineTriggerTypeEnum triggerType = RtPipelineTriggerTypeEnum.Manual,
        ExecutePipelineMethodInvocation? methodInvocation = null)
    {
        logger.LogInformation("[{TenantId}] Executing pipeline '{PipelineRtId}' (dry-run={IsDryRun})",
            tenantId, pipelineRtId, isDryRun);

        // AB#7460 / AB#7461: methodInvocation rides the execute command on the direct path. On the lease path (below)
        // it is sealed into the queued execution's envelope and handed to the member in LeaseDto.MethodInvocation.
        // AB#4924 §9.1 — a Leased adapter has no process of its own, so there is nothing to send the
        // execute command to. The work item is ENQUEUED instead and the scheduler starts it when a
        // pool member is leased to this tenant. Everything below this branch is the manual-adapter
        // path and is unchanged: a manual adapter has no queue and executes immediately, and that
        // asymmetry is intended (concept §5, "One queue per pool").
        var queued = await TryEnqueueForLeasedAdapterAsync(tenantId, pipelineRtId, pipelineInput, isDryRun,
            caller, callerAccessToken, triggerType, methodInvocation);
        if (queued is not null)
        {
            return queued;
        }

        // AB#10015: an HTTP-only pipeline has no consumer on the execute address. Refuse a real execute up front and send
        // a dry run to the address its FromHttpRequest@2 trigger consumes - before the wake gate, so a refusal wakes nothing.
        var route = await ResolveExecuteCommandRouteAsync(tenantId, pipelineRtId, isDryRun);

        // AB#4918 wake gate — MUST complete before the send below: the execute-pipeline queue is
        // non-durable/auto-delete, so publishing while the adapter is scaled to 0 silently drops
        // the message. No-op unless the tenant has scale-to-zero on and the adapter is OnDemand.
        await workloadLifecycleService.EnsureWorkloadRunningForPipelineAsync(tenantId, pipelineRtId);

        ExecutePipelineResponse? r;
        try
        {
            // The FromExecutePipelineCommandNode listens on a queue keyed by the PIPELINE rtId.
            // (It used to be keyed by DataFlowRtId, which collided when a DataFlow held more than
            // one FromExecutePipelineCommand pipeline — only the first one could register its
            // endpoint.) Must stay in sync with FromExecutePipelineCommandNode.StartAsync.
            var address =
                $"{PipelineQueueNames.ExecutePipelineCommand.ToLower()}-{tenantId.ToLower()}-pipeline-{pipelineRtId.ToString().ToLower()}";
            if (route == ExecuteCommandRoute.HttpDryRun)
            {
                address += HttpTriggerDryRunRouting.AddressSuffix;
            }

            r = await executeMeshPipelineCommandClient.GetResponse<ExecutePipelineResponse>(address,
                // AB#5126: carry the invoker through so a FromExecutePipelineCommand pipeline can run
                // as them. Token-free principal on Caller; the raw token travels separately and never
                // reaches the pipeline data root.
                new ExecutePipelineRequest(tenantId, pipelineInput)
                {
                    IsDryRun = isDryRun,
                    Caller = caller,
                    CallerAccessToken = callerAccessToken,
                    MethodInvocation = methodInvocation
                });

            if (r.IsSuccessStartingExecution)
            {
                if (r is { PipelineExecutionId: not null, ExecutionStartTime: not null })
                {
                    logger.LogInformation(
                        "[{TenantId}] Start execution of pipeline '{PipelineRtId}' (ExecutionId {PipelineExecutionId}) successful",
                        tenantId, pipelineRtId, r.PipelineExecutionId);

                    await eventService.StoreInformationEventAsync(tenantId,
                        $"Pipeline '{pipelineRtId}' execution started (ExecutionId: {r.PipelineExecutionId}).");

                    return new PipelineExecutionDataDto
                               { Id = r.PipelineExecutionId.Value, DateTime = r.ExecutionStartTime.Value } ??
                           throw TriggerManagementServiceException.ExecutePipelineExecutionIdNull(tenantId,
                               pipelineRtId);
                }

                throw TriggerManagementServiceException.ExecutePipelineExecutionIdNull(tenantId,
                    pipelineRtId);
            }
        }
        catch (DistributionTimeoutException e)
        {
            // AB#8716: nothing answered the execute command - the adapter is offline or has not deployed the pipeline.
            // Say so, with the adapter, instead of the generic "failed to execute".
            var adapterName = await TryGetAdapterNameAsync(tenantId, pipelineRtId);
            await eventService.StoreErrorEventAsync(tenantId,
                $"Pipeline '{pipelineRtId}' execution: adapter '{adapterName}' did not answer in time (probably offline); " +
                "the outcome is unknown.");
            throw TriggerManagementServiceException.AdapterDidNotAnswer(tenantId, pipelineRtId, adapterName, e);
        }
        catch (Exception e)
        {
            await eventService.StoreErrorEventAsync(tenantId,
                $"Pipeline '{pipelineRtId}' execution failed: {e.Message}");
            throw TriggerManagementServiceException.ExecutePipelineExecutionErrorFailed(tenantId, pipelineRtId, e);
        }

        if (r.ErrorCode != null)
        {
            // AB#11359: refused by the concurrency setting of the trigger. The setting did its job, so no error.
            await eventService.StoreWarningEventAsync(tenantId,
                $"Pipeline '{pipelineRtId}' was not started: {r.ErrorMessage}");
            logger.LogWarning("[{TenantId}] Pipeline '{PipelineRtId}' was not started: {ErrorMessage}", tenantId,
                pipelineRtId, r.ErrorMessage);
            throw TriggerManagementServiceException.ExecutePipelineRefused(pipelineRtId, r.ErrorCode, r.ErrorMessage,
                r.ActiveExecutionId);
        }

        await eventService.StoreErrorEventAsync(tenantId,
            $"Pipeline '{pipelineRtId}' execution failed: {r.ErrorMessage}");
        logger.LogError("[{TenantId}] Execution of pipeline '{PipelineRtId}' failed: {ErrorMessage}"
            , tenantId, pipelineRtId, r.ErrorMessage);
        throw TriggerManagementServiceException.ExecutePipelineFailed(tenantId, pipelineRtId, r.ErrorMessage);
    }

    /// <summary>
    ///     The route of the execute command from the trigger section of the stored definition (AB#10015); throws the
    ///     refusal. An unreadable pipeline or definition keeps the execute address, as before.
    /// </summary>
    private async Task<ExecuteCommandRoute> ResolveExecuteCommandRouteAsync(string tenantId, OctoObjectId pipelineRtId,
        bool isDryRun)
    {
        IReadOnlyCollection<string>? triggerNodeTypes = null;
        var pipeline = await communicationRepository.GetPipelineAsync(tenantId,
            new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipelineRtId));
        if (!string.IsNullOrWhiteSpace(pipeline?.PipelineDefinition) &&
            pipelineDefinitionService.TryGetTriggerNodes(pipeline.PipelineDefinition, out var triggers))
        {
            triggerNodeTypes = triggers.Select(t => t.NodeType).ToArray();
        }

        var (route, refusal) = HttpTriggerDryRunRouting.Decide(triggerNodeTypes, isDryRun, pipelineRtId);
        if (refusal != null)
        {
            logger.LogInformation("[{TenantId}] Execute of pipeline '{PipelineRtId}' refused: {Reason}", tenantId,
                pipelineRtId, refusal);
            await eventService.StoreWarningEventAsync(tenantId, refusal);
            throw TriggerManagementServiceException.ExecuteCommandNotAccepted(refusal);
        }

        return route;
    }

    /// <summary>The name (else the id) of the pipeline's adapter, or "unknown" when it cannot be read (AB#8716).</summary>
    private async Task<string> TryGetAdapterNameAsync(string tenantId, OctoObjectId pipelineRtId)
    {
        try
        {
            var adapter = await communicationRepository.GetAdapterByPipelineAsync(tenantId,
                new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipelineRtId));
            return adapter is null ? "unknown" : adapter.Name ?? adapter.RtId.ToString();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[{TenantId}] Could not resolve the adapter of pipeline '{PipelineRtId}'", tenantId,
                pipelineRtId);
            return "unknown";
        }
    }

    /// <summary>
    ///     Enqueues the work item when the pipeline's adapter borrows its process from a pool, or
    ///     returns null when it does not (AB#4924 §9.1).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         🔴 <b>The execution entity is created here, in <c>Queued</c>, before anything runs.</b>
    ///         That is what makes one work item one <c>PipelineExecution</c> from enqueue to
    ///         completion (concept §5) — the three surfaces show a continuous history instead of
    ///         joining a queue to an execution log.
    ///     </para>
    ///     <para>
    ///         A dry run is deliberately <b>not</b> queued. A dry run is a synchronous answer to a
    ///         caller holding the request open; parking it behind a rotation would turn "validate
    ///         this pipeline" into something that returns minutes later, and the leased adapter has
    ///         no process to answer it from anyway. It falls through to the normal path, which fails
    ///         it with the established "no adapter" error rather than pretending to have run.
    ///     </para>
    /// </remarks>
    private async Task<PipelineExecutionDataDto?> TryEnqueueForLeasedAdapterAsync(string tenantId,
        OctoObjectId pipelineRtId, string? pipelineInput, bool isDryRun, ExecutePipelineCaller? caller,
        string? callerAccessToken, RtPipelineTriggerTypeEnum triggerType,
        ExecutePipelineMethodInvocation? methodInvocation)
    {
        if (isDryRun)
        {
            return null;
        }

        RtAdapter? adapter;
        try
        {
            adapter = await communicationRepository.GetAdapterByPipelineAsync(tenantId,
                new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipelineRtId));
        }
        catch (Exception e)
        {
            // Let the established path produce its own error for an unreadable pipeline rather than
            // inventing a second one here.
            logger.LogWarning(e,
                "[{TenantId}] Could not resolve the adapter of pipeline '{PipelineRtId}' while checking whether it " +
                "is leased",
                tenantId, pipelineRtId);
            return null;
        }

        if (adapter is null || adapter.LifecycleMode != RtLifecycleModeEnum.Leased)
        {
            return null;
        }

        // AB#5271: the lending pool is the adapter's LentFrom mirror, not two attributes on the
        // adapter. Resolved once here and used for the metric tags below.
        var lentFrom = LentFromReference.FromMirror(
            await communicationRepository.GetLentAdapterPoolForAdapterAsync(tenantId, adapter.RtId));

        // 🔴 AB#5329 — a borrower that names no pool is refused HERE, and the comment this replaced
        // said the opposite ("the lease itself will refuse it with a named reason"). It does not:
        // LeaseSchedulerService.GetTopologyAsync drops such an adapter from the topology with a
        // warning, so nothing downstream ever reaches GrantLeaseAsync and no refusal is ever
        // produced. Measured on 23.09.2026: the execute call answered 200, the execution sat in
        // Queued with errorMessage null indefinitely, and CancelQueuedExecution could not reach it
        // either — that verb is keyed by pool, and an adapter with no mirror belongs to none. The
        // only signal was a controller warning repeated on every scheduling round.
        //
        // Writing nothing is the same stance as the kill switch below: no execution entity, no
        // QueuedAt, no event that looks like progress — and the caller learns at once.
        if (lentFrom is null)
        {
            AdapterLeasingMetrics.RecordRefused(tenantId, string.Empty, string.Empty, LeaseStage.Enqueue,
                LeaseRefusalReason.BorrowerNamesNoPool);

            logger.LogWarning(
                "[{TenantId}] Pipeline '{PipelineRtId}' is executed by leased adapter '{AdapterName}', which names " +
                "no usable adapter pool (no LentFrom mirror, or its Lender record is incomplete); nothing was queued",
                tenantId, pipelineRtId, adapter.Name);
            await eventService.StoreErrorEventAsync(tenantId,
                $"Pipeline '{pipelineRtId}' was NOT queued: its leased adapter names no usable adapter pool. " +
                "Link the adapter to a lent adapter pool (Studio → Adapter → Lent adapter pool), or refresh the " +
                "mirrors with POST {tenantId}/v1/adapterPool/mirrors/refresh.");
            throw TriggerManagementServiceException.LeasedAdapterNamesNoPool(tenantId, pipelineRtId,
                adapter.Name ?? adapter.RtId.ToString());
        }

        // 🔴 AB#4924 §14 — the per-tenant kill switch, enqueue half. Nothing is written: no execution
        // entity, no QueuedAt, no event that looks like progress. The other half sits in
        // LeaseService.GrantLeaseAsync, and both are needed — a switch that stopped only new enqueues
        // would leave the existing queue draining after somebody turned leasing off, which is not what
        // an operator means by "off"; a switch that stopped only grants would keep growing a queue
        // nobody is going to serve.
        if (!await lifecycleConfigurationService.IsLeasingEnabledAsync(tenantId))
        {
            // 🔴 AB#4924 increment 9 (plan §11). Counted at the ENQUEUE stage and with the
            // borrowing half named, because "leasing is off" is two different operator decisions on
            // two different tenants and an aggregate cannot tell them apart. This half is always
            // the borrower's own switch — the lender's is checked at grant, in LeaseService.
            AdapterLeasingMetrics.RecordRefused(tenantId, lentFrom?.LenderTenantId ?? string.Empty,
                lentFrom?.AdapterPoolRtId ?? string.Empty, LeaseStage.Enqueue,
                LeaseRefusalReason.LeasingDisabledBorrower);

            logger.LogWarning(
                "[{TenantId}] Pipeline '{PipelineRtId}' is executed by leased adapter '{AdapterName}', but adapter " +
                "pool leasing is disabled for this tenant; nothing was queued",
                tenantId, pipelineRtId, adapter.Name);
            await eventService.StoreErrorEventAsync(tenantId,
                $"Pipeline '{pipelineRtId}' was NOT queued: adapter pool leasing is disabled for this tenant.");
            throw TriggerManagementServiceException.LeasingDisabled(tenantId, pipelineRtId,
                adapter.Name ?? adapter.RtId.ToString());
        }

        var executionId = Guid.NewGuid();
        var queuedAt = DateTime.UtcNow;

        var execution = new RtPipelineExecution
        {
            RtId = OctoObjectId.GenerateNewId(),
            ExecutionId = executionId.ToString(),
            // AB#5863: a lease cron tick is Scheduled, not Manual — the queue view and the execution
            // history must tell the borrower's cron apart from somebody pressing Execute.
            TriggerType = triggerType,
            InputData = pipelineInput
        };

        // AB#5279 / AB#7472: the invoker survives the queue on the entity, exactly like the input. On a
        // dedicated adapter it rides the execute command and never touches the database; here the
        // work item waits in another request's lifetime, so the entity is the only carrier. It is
        // stored as ONE sealed envelope (principal, trust level, token) bound to the tenant and to this
        // execution's RtId: the entity's attributes are writable through generic surfaces, so only a
        // value the controller sealed itself is believed at lease grant. Without a key ring nothing is
        // stored and the execution is refused at lease grant (fail closed).
        //
        // AB#7473: the same envelope is the provenance of the work item. It is written for every execution the
        // controller queues, also without a caller (cron), and is the only thing that lets the execution be leased.
        if (!QueuedCaller.Apply(execution, tenantId, pipelineRtId, adapter.RtId, caller, callerAccessToken,
                executionEnvelope, methodInvocation))
        {
            // S6: an item that could never be leased is not queued at all; the caller learns at once. Nothing is
            // written, like the kill switch and the missing pool above.
            AdapterLeasingMetrics.RecordRefused(tenantId, lentFrom.LenderTenantId, lentFrom.AdapterPoolRtId,
                LeaseStage.Enqueue, LeaseRefusalReason.QueuedProvenanceUnverifiable);
            logger.LogWarning(
                "[{TenantId}] Pipeline '{PipelineRtId}' is executed by leased adapter '{AdapterName}', but the " +
                "controller has no usable secret key ring to seal the work item; nothing was queued",
                tenantId, pipelineRtId, adapter.Name);
            await eventService.StoreErrorEventAsync(tenantId,
                $"Pipeline '{pipelineRtId}' was NOT queued: the controller has no usable secret key ring " +
                "(SecretEncryption) to seal the work item.");
            throw TriggerManagementServiceException.CannotSealQueuedExecution(tenantId, pipelineRtId,
                adapter.Name ?? adapter.RtId.ToString());
        }

        await communicationRepository.EnqueueExecutionAsync(tenantId, execution,
            new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipelineRtId),
            new RtEntityId(adapter.CkTypeId ?? SystemCommunicationCkIds.RtCkAdapterTypeId, adapter.RtId),
            queuedAt);

        // The queue's in-rate. Against octo.lease.granted.count (the out-rate) this is the only
        // honest answer to "is the queue growing or draining"; a depth gauge alone shows the level
        // but not which way it is moving. Re-queued attempts are counted separately on
        // octo.lease.requeued.count, so the full in-rate is the sum of the two.
        AdapterLeasingMetrics.RecordEnqueued(tenantId, lentFrom?.LenderTenantId ?? string.Empty,
            lentFrom?.AdapterPoolRtId ?? string.Empty);

        // 🔴 AB#4924 §9.6 — the half that decides whether Interactive means anything. Work has just
        // arrived, and a member of the pool may be idle ALREADY: without this the execution waits for
        // the scheduler's next tick before anything starts, so a Studio Execute pays up to a full
        // interval while nobody is busy. The release-side wake cannot cover it — nothing was released.
        //
        // After the enqueue, never before: a round that ran between the two would not see this item
        // and the wake would be spent on nothing.
        leaseSchedulerWakeSignal.RequestRound(
            $"execution '{executionId}' of tenant '{tenantId}' enqueued for a leased adapter");

        logger.LogInformation(
            "[{TenantId}] Pipeline '{PipelineRtId}' is executed by leased adapter '{AdapterName}'; queued as " +
            "execution '{ExecutionId}'",
            tenantId, pipelineRtId, adapter.Name, executionId);

        await eventService.StoreInformationEventAsync(tenantId,
            $"Pipeline '{pipelineRtId}' was queued for an adapter pool lease (ExecutionId: {executionId}).");

        // The DateTime a caller gets back is the QUEUE time, not a start time — the execution has
        // not started and StartedAt is deliberately unset (concept §8, Q5).
        return new PipelineExecutionDataDto { Id = executionId, DateTime = queuedAt };
    }

    public Task RemoveScheduleAsync(string tenantId) => RemoveScheduleAsync(tenantId, PausedState);

    public Task StopScheduleAsync(string tenantId) => RemoveScheduleAsync(tenantId, RebuildStateKeepingThePause);

    private static RtDeploymentStateEnum? PausedState(RtPipelineTrigger trigger) => RtDeploymentStateEnum.Paused;

    private static RtDeploymentStateEnum? RebuildState(RtPipelineTrigger trigger) =>
        trigger.Enabled == true ? RtDeploymentStateEnum.Pending : RtDeploymentStateEnum.Undeployed;

    private static RtDeploymentStateEnum? RebuildStateKeepingThePause(RtPipelineTrigger trigger) =>
        trigger.DeploymentState == RtDeploymentStateEnum.Paused ? null : RebuildState(trigger);

    private async Task<IReadOnlySet<OctoObjectId>> RemoveScheduleAsync(string tenantId,
        Func<RtPipelineTrigger, RtDeploymentStateEnum?> stateDuringRemovalOf)
    {
        logger.LogInformation("[{TenantId}] Removing triggers of tenant", tenantId);

        var statesBeforeRemoval = new Dictionary<OctoObjectId, RtDeploymentStateEnum>();
        var untouchedTriggerRtIds = new HashSet<OctoObjectId>();
        try
        {
            var triggers = await communicationRepository.GetTriggersAsync(tenantId);
            foreach (var rtPipelineTrigger in triggers)
            {
                var stateDuringRemoval = stateDuringRemovalOf(rtPipelineTrigger);
                if (stateDuringRemoval == null)
                {
                    untouchedTriggerRtIds.Add(rtPipelineTrigger.RtId);
                    continue;
                }

                if (await SetTriggerStateUnlessDeletedAsync(tenantId, rtPipelineTrigger.RtId,
                        stateDuringRemoval.Value))
                {
                    statesBeforeRemoval[rtPipelineTrigger.RtId] = rtPipelineTrigger.DeploymentState;
                }
            }

            await RemoveScheduleGroupAsync(tenantId);

            logger.LogInformation("[{TenantId}] Removal of triggers completed", tenantId);
            return untouchedTriggerRtIds;
        }
        catch (Exception e)
        {
            await RestoreTriggerStatesAsync(tenantId, statesBeforeRemoval);
            throw TriggerManagementServiceException.RemoveScheduleFailed(tenantId, e);
        }
    }

    private async Task RestoreTriggerStatesAsync(string tenantId,
        IReadOnlyDictionary<OctoObjectId, RtDeploymentStateEnum> statesToRestore)
    {
        foreach (var (triggerRtId, previousState) in statesToRestore)
        {
            await SetTriggerStateBestEffortAsync(tenantId, triggerRtId, previousState);
        }
    }

    public async Task SetUnpausedTriggersErrorAsync(string tenantId, IReadOnlySet<OctoObjectId> pausedTriggerRtIds)
    {
        var enabledTriggersAndPipelines = await communicationRepository.GetTriggersAndPipelinesAsync(tenantId);
        var triggersTheRebuildWouldSchedule = enabledTriggersAndPipelines
            .Where(keyValue => !pausedTriggerRtIds.Contains(keyValue.Key.RtId))
            .Where(keyValue => keyValue.Value.Any(IsNotUndeployed))
            .Select(keyValue => keyValue.Key);
        foreach (var trigger in triggersTheRebuildWouldSchedule)
        {
            await SetTriggerStateBestEffortAsync(tenantId, trigger.RtId, RtDeploymentStateEnum.Error);
        }
    }

    /// <summary>
    ///     Writes the state of one trigger of a loop. Returns false when the trigger was deleted since the loop's input
    ///     was read: that is logged and must not keep the schedules of the other triggers from being removed.
    /// </summary>
    private Task<bool> SetTriggerStateUnlessDeletedAsync(string tenantId, OctoObjectId triggerRtId,
        RtDeploymentStateEnum deploymentState)
    {
        return DeletedEntityWrite.TrySkipDeletedAsync(
            () => communicationRepository.SetPipelineTriggerDeploymentStateAsync(tenantId, triggerRtId,
                deploymentState),
            () => logger.LogWarning("[{TenantId}] Trigger '{TriggerRtId}' is deleted; its state '{State}' is not written",
                tenantId, triggerRtId, deploymentState));
    }

    private async Task SetTriggerStateBestEffortAsync(string tenantId, OctoObjectId triggerRtId,
        RtDeploymentStateEnum deploymentState)
    {
        try
        {
            await communicationRepository.SetPipelineTriggerDeploymentStateAsync(tenantId, triggerRtId,
                deploymentState);
        }
        catch (Exception stateWriteFailure)
        {
            logger.LogError(stateWriteFailure, "[{TenantId}] Trigger '{TriggerRtId}' could not be set to {State}",
                tenantId, triggerRtId, deploymentState);
        }
    }

    private async Task RemoveScheduleGroupAsync(string tenantId)
    {
        var scheduleGroup = CreateScheduleGroup(tenantId);
        await removeRecurringJobsByScheduleGroupCommandClient.GetResponseWithRetry<GenericCommandResponse>(
            new RemoveRecurringJobsByScheduleGroupRequest(scheduleGroup));
    }

    private async Task RemoveScheduledJobsKeepingTriggerStatesAsync(string tenantId)
    {
        try
        {
            await RemoveScheduleGroupAsync(tenantId);
        }
        catch (Exception e)
        {
            throw TriggerManagementServiceException.RemoveScheduleFailed(tenantId, e);
        }
    }

    public Task UpdateScheduleAsync(string tenantId) =>
        RebuildScheduleAsync(tenantId, () => RemoveScheduleAsync(tenantId, RebuildState));

    public Task StartScheduleAsync(string tenantId) =>
        RebuildScheduleAsync(tenantId, () => RemoveScheduleAsync(tenantId, RebuildStateKeepingThePause));

    public Task UpdateScheduleAsync(string tenantId, IReadOnlySet<OctoObjectId> pausedTriggerRtIds) =>
        RebuildScheduleAsync(tenantId, async () =>
        {
            await RemoveScheduledJobsKeepingTriggerStatesAsync(tenantId);
            return pausedTriggerRtIds;
        });

    public async Task<IReadOnlySet<OctoObjectId>> GetPausedTriggerRtIdsAsync(string tenantId)
    {
        var triggers = await communicationRepository.GetTriggersAsync(tenantId);
        return triggers
            .Where(trigger => trigger.DeploymentState == RtDeploymentStateEnum.Paused)
            .Select(trigger => trigger.RtId)
            .ToHashSet();
    }

    private async Task RebuildScheduleAsync(string tenantId,
        Func<Task<IReadOnlySet<OctoObjectId>>> removeExistingScheduleKeepingPausedTriggers)
    {
        logger.LogInformation("[{TenantId}] Loading triggers", tenantId);

        var scheduleGroup = CreateScheduleGroup(tenantId);
        var pausedTriggerRtIds = await removeExistingScheduleKeepingPausedTriggers();

        var scheduledTriggerCount = 0;
        try
        {
            var pipelineTriggerKeyValues = await communicationRepository.GetTriggersAndPipelinesAsync(tenantId);
            var triggersToSchedule = pipelineTriggerKeyValues
                .Where(keyValue => !pausedTriggerRtIds.Contains(keyValue.Key.RtId))
                .ToList();
            LogPausedTriggersKept(tenantId, pipelineTriggerKeyValues.Count - triggersToSchedule.Count);
            scheduledTriggerCount = triggersToSchedule.Count;
            var triggerFailures = new List<Exception>();
            var schedulingAttemptCount = 0;
            var failedSchedulingAttemptCount = 0;

            (schedulingAttemptCount, failedSchedulingAttemptCount) =
                await ScheduleTriggersAsync(tenantId, scheduleGroup, triggersToSchedule, triggerFailures);

            if (triggerFailures.Count > 0)
            {
                var failureSummary = CreateTriggerFailureSummary(triggersToSchedule.Count, triggerFailures);
                var everySchedulingAttemptFailed =
                    schedulingAttemptCount > 0 && failedSchedulingAttemptCount == schedulingAttemptCount;
                if (everySchedulingAttemptFailed)
                {
                    throw failureSummary;
                }

                throw TriggerManagementServiceException.TriggersNotScheduled(tenantId, failureSummary);
            }
        }
        catch (TriggerManagementServiceException triggersNotScheduled)
            when (triggersNotScheduled.SomeTriggersNotScheduled)
        {
            await StoreScheduleEventBestEffortAsync(tenantId, () => eventService.StoreErrorEventAsync(tenantId,
                $"Trigger schedule update failed: {triggersNotScheduled.InnerException?.Message}"));
            throw;
        }
        catch (Exception e)
        {
            await eventService.StoreErrorEventAsync(tenantId,
                $"Trigger schedule update failed: {e.Message}");
            throw TriggerManagementServiceException.UpdateScheduleFailed(tenantId, e);
        }

        await StoreScheduleEventBestEffortAsync(tenantId, () => eventService.StoreInformationEventAsync(tenantId,
            $"Trigger schedule updated with {scheduledTriggerCount} trigger(s)."));

        logger.LogInformation("[{TenantId}] Startup completed", tenantId);
    }

    /// <summary>
    ///     Schedules each trigger of <paramref name="pipelineTriggerKeyValues" /> with its deployed pipelines and sets it
    ///     Deployed (a trigger without pipelines Error, one whose pipelines are all undeployed Undeployed). Shared by the
    ///     tenant-wide and the selected deploy (AB#9387), so both register exactly the same recurring sends with the same
    ///     schedule ids.
    /// </summary>
    private async Task<(int SchedulingAttempts, int FailedSchedulingAttempts)> ScheduleTriggersAsync(string tenantId,
        string scheduleGroup, IEnumerable<KeyValuePair<RtPipelineTrigger, IList<RtPipeline>>> pipelineTriggerKeyValues,
        List<Exception> triggerFailures)
    {
        var schedulingAttemptCount = 0;
        var failedSchedulingAttemptCount = 0;
        foreach (var pipelineTriggerKeyValue in pipelineTriggerKeyValues)
        {
            var pipelineTrigger = pipelineTriggerKeyValue.Key;
            var schedulingAttempted = false;
            try
            {
                if (pipelineTriggerKeyValue.Value.Count == 0)
                {
                    logger.LogError(
                        "[{TenantId}] Trigger '{TriggerRtId}' has no associated pipelines and cannot be deployed",
                        tenantId, pipelineTrigger.RtId);
                    await eventService.StoreErrorEventAsync(tenantId,
                        $"Trigger '{pipelineTrigger.RtId}' has no associated pipelines and cannot be deployed.");
                    await SetTriggerStateUnlessDeletedAsync(tenantId, pipelineTrigger.RtId,
                        RtDeploymentStateEnum.Error);
                    continue;
                }

                var deployedPipelines = pipelineTriggerKeyValue.Value.Where(IsNotUndeployed).ToList();
                if (deployedPipelines.Count == 0)
                {
                    logger.LogInformation(
                        "[{TenantId}] Trigger '{TriggerRtId}' is not scheduled: all of its pipelines are undeployed",
                        tenantId, pipelineTrigger.RtId);
                    await SetTriggerStateUnlessDeletedAsync(tenantId, pipelineTrigger.RtId,
                        RtDeploymentStateEnum.Undeployed);
                    continue;
                }

                ThrowIfCronExpressionIsInvalid(pipelineTrigger);
                schedulingAttempted = true;
                schedulingAttemptCount++;
                if (!await ScheduleTriggerAsync(tenantId, scheduleGroup, pipelineTrigger, deployedPipelines))
                {
                    // a deleted trigger is neither a success nor a failure of the rebuild
                    schedulingAttemptCount--;
                    schedulingAttempted = false;
                    await CancelSchedulesOfTriggerAsync(tenantId, scheduleGroup, pipelineTrigger,
                        pipelineTriggerKeyValue.Value);
                }
            }
            catch (Exception e)
            {
                if (schedulingAttempted)
                {
                    failedSchedulingAttemptCount++;
                }

                await RecordTriggerFailureAsync(tenantId, pipelineTrigger, e, triggerFailures);
            }
        }

        return (schedulingAttemptCount, failedSchedulingAttemptCount);
    }

    private static void ThrowIfCronExpressionIsInvalid(RtPipelineTrigger pipelineTrigger)
    {
        if (!PipelineTriggerCron.IsValid(pipelineTrigger.CronExpression, out var problem))
        {
            throw TriggerManagementServiceException.InvalidCronExpression(pipelineTrigger.RtId,
                pipelineTrigger.CronExpression, problem);
        }
    }

    private static bool HasInvalidCronExpression(RtPipelineTrigger pipelineTrigger)
    {
        return !PipelineTriggerCron.IsValid(pipelineTrigger.CronExpression, out _);
    }

    /// <summary>Cancels the trigger's jobs for the pipelines it triggers, then for the rest of its data flow.</summary>
    private async Task CancelSchedulesOfTriggerAsync(string tenantId, string scheduleGroup,
        RtPipelineTrigger pipelineTrigger, IEnumerable<RtPipeline> triggeredPipelines)
    {
        var triggeredPipelineRtIds = triggeredPipelines.Select(pipeline => pipeline.RtId).ToHashSet();
        await CancelSchedulesAsync(scheduleGroup, pipelineTrigger, triggeredPipelineRtIds);

        var pipelineRtIdsOfDataFlow = await PipelinesOfTriggerDataFlowAsync(tenantId, pipelineTrigger.RtId);
        var detachedPipelineRtIds = pipelineRtIdsOfDataFlow
            .Where(pipelineRtId => !triggeredPipelineRtIds.Contains(pipelineRtId));
        await CancelSchedulesAsync(scheduleGroup, pipelineTrigger, detachedPipelineRtIds);
    }

    private async Task CancelSchedulesAsync(string scheduleGroup, RtPipelineTrigger pipelineTrigger,
        IEnumerable<OctoObjectId> pipelineRtIds)
    {
        foreach (var pipelineRtId in pipelineRtIds)
        {
            foreach (var scheduleId in ScheduleIds(pipelineTrigger.RtId, pipelineRtId))
            {
                await distributionEventHubService.CancelScheduledRecurringSendAsync(scheduleId, scheduleGroup);
            }
        }
    }

    private async Task<IReadOnlyCollection<OctoObjectId>> PipelinesOfTriggerDataFlowAsync(string tenantId,
        OctoObjectId triggerRtId)
    {
        var topology = await communicationRepository.GetTriggerTopologyAsync(tenantId);
        var triggerDataFlowRtId = topology.FirstOrDefault(entry => entry.Trigger.RtId == triggerRtId)?.DataFlowRtId;
        return triggerDataFlowRtId is { } dataFlowRtId ? await PipelinesOfDataFlowAsync(tenantId, dataFlowRtId) : [];
    }

    /// <summary>
    ///     Registers the recurring sends of one trigger and sets it Deployed. Returns false when the trigger was deleted
    ///     meanwhile: the caller has to cancel its jobs, nothing else would.
    /// </summary>
    private async Task<bool> ScheduleTriggerAsync(string tenantId, string scheduleGroup, RtPipelineTrigger pipelineTrigger,
        IEnumerable<RtPipeline> triggeredPipelines)
    {
        foreach (var meshPipeline in triggeredPipelines)
        {
            // Resolved first because it decides WHERE the cron tick goes (AB#5278):
            // a dedicated adapter consumes its own per-pipeline trigger queue, a Leased
            // adapter has no process to consume anything and gets its ticks through the
            // controller instead.
            var executingAdapter = await communicationRepository.GetAdapterByPipelineAsync(tenantId,
                new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, meshPipeline.RtId));

            if (executingAdapter?.LifecycleMode == RtLifecycleModeEnum.Leased)
            {
                // AB#5278: a Leased adapter has no process of its own, so the per-pipeline
                // trigger queue below would have no consumer — and a pool member that
                // holds a lease at the moment the cron fires MUST NOT consume it either,
                // because a run started that way bypasses the lease bookkeeping (no
                // queued execution, no queue position, no lease span — runbook §11.6).
                // The tick therefore goes to the controller's own durable queue, whose
                // consumer turns it into a queued work item exactly as an explicit
                // ExecutePipeline does. Same cron, same schedule group, so it is added and
                // removed together with every other schedule of this tenant. No adapter
                // queue schedule and no co-wake: there is nothing to buffer for and
                // nothing to wake. Decided at registration time like the co-wake — a
                // LifecycleMode change takes effect with the next trigger deploy; the
                // consumer re-resolves the adapter at tick time, so a tick that outlives
                // the change simply runs the pipeline the way its current mode requires.
                await CancelUnusedRoutesAsync(scheduleGroup, pipelineTrigger, meshPipeline, PipelineRoute, WakeRoute);

                var leaseAddress = $"queue:{PipelineQueueNames.LeaseTriggerQueue.ToLower()}";
                var leaseTriggerOptions = new RecurringSchedulingOptions(
                    pipelineTrigger.CronExpression,
                    DateTime.Now, null,
                    ScheduleId(pipelineTrigger, LeaseRoute, meshPipeline),
                    scheduleGroup,
                    pipelineTrigger.Description ?? pipelineTrigger.Name ?? "Pipeline Trigger (leased adapter)",
                    SchedulingMissedEventPolicy.Skip);

                await distributionEventHubService.ScheduleRecurringSendAsync(
                    new LeaseTriggerMessage(tenantId, meshPipeline.RtId.ToString(),
                        pipelineTrigger.RtId.ToString()),
                    leaseAddress, leaseTriggerOptions);

                logger.LogInformation(
                    "[{TenantId}] Trigger '{TriggerRtId}' of pipeline '{PipelineRtId}' is routed through the " +
                    "lease queue: adapter '{AdapterName}' is Leased (AB#5278)",
                    tenantId, pipelineTrigger.RtId, meshPipeline.RtId, executingAdapter.Name);
                continue;
            }

            var unusedRoutes = executingAdapter?.LifecycleMode == RtLifecycleModeEnum.OnDemand
                ? new[] { LeaseRoute }
                : new[] { LeaseRoute, WakeRoute };
            await CancelUnusedRoutesAsync(scheduleGroup, pipelineTrigger, meshPipeline, unusedRoutes);

            var address =
                $"{QueueNames.PipelineTriggerQueue.ToLower()}-{tenantId.ToLower()}-{meshPipeline.RtId.ToString().ToLower()}";

            var pipelineTriggerSchedule =
                new PipelineTriggerSchedule(tenantId, Guid.NewGuid(), DateTime.Now);

            var recurringSchedulingOptions = new RecurringSchedulingOptions(
                pipelineTrigger.CronExpression,
                DateTime.Now, null,
                ScheduleId(pipelineTrigger, PipelineRoute, meshPipeline), scheduleGroup,
                pipelineTrigger.Description ?? pipelineTrigger.Name ?? "Pipeline Trigger",
                SchedulingMissedEventPolicy.Skip);

            await distributionEventHubService.ScheduleRecurringSendAsync(pipelineTriggerSchedule,
                address, recurringSchedulingOptions);

            // AB#4918 cron co-wake: for pipelines on an OnDemand workload, register a
            // companion recurring send (same cron, same schedule group so it is
            // added/removed together with the trigger schedule) to the controller's
            // durable wake queue. The trigger message above buffers durably on the
            // per-pipeline queue while the adapter is hibernated; the co-wake tick
            // brings the adapter up to consume it. Registered independently of the
            // tenant's ScaleToZeroEnabled flag — the consumer-side gate no-ops when
            // the feature is off, and flipping the flag later must not require a
            // trigger redeploy.
            if (executingAdapter?.LifecycleMode == RtLifecycleModeEnum.OnDemand)
            {
                var wakeAddress = $"queue:{PipelineQueueNames.LifecycleWakeQueue.ToLower()}";
                var coWakeOptions = new RecurringSchedulingOptions(
                    pipelineTrigger.CronExpression,
                    DateTime.Now, null,
                    ScheduleId(pipelineTrigger, WakeRoute, meshPipeline),
                    scheduleGroup,
                    "Lifecycle co-wake (AB#4918)",
                    SchedulingMissedEventPolicy.Skip);

                await distributionEventHubService.ScheduleRecurringSendAsync(
                    new LifecycleWakeMessage(tenantId, executingAdapter.RtId.ToString()),
                    wakeAddress, coWakeOptions);
            }
        }

        return await SetTriggerStateUnlessDeletedAsync(tenantId, pipelineTrigger.RtId, RtDeploymentStateEnum.Deployed);
    }

    public async Task SchedulePipelinesAsync(string tenantId, IReadOnlyCollection<OctoObjectId> pipelineRtIds)
    {
        var scheduleGroup = CreateScheduleGroup(tenantId);

        try
        {
            var triggersOfPipelines = (await GetTriggersOfPipelinesAsync(tenantId, pipelineRtIds)).ToList();
            var triggerFailures = new List<Exception>();
            foreach (var (pipelineTrigger, triggeredPipelines) in triggersOfPipelines)
            {
                try
                {
                    if (HasInvalidCronExpression(pipelineTrigger))
                    {
                        await CancelSchedulesOfTriggerAsync(tenantId, scheduleGroup, pipelineTrigger,
                            triggeredPipelines);
                    }

                    ThrowIfCronExpressionIsInvalid(pipelineTrigger);
                    if (!await ScheduleTriggerAsync(tenantId, scheduleGroup, pipelineTrigger,
                            triggeredPipelines.Where(pipeline => pipelineRtIds.Contains(pipeline.RtId))))
                    {
                        await CancelSchedulesOfTriggerAsync(tenantId, scheduleGroup, pipelineTrigger,
                            triggeredPipelines);
                    }
                }
                catch (Exception e)
                {
                    await RecordTriggerFailureAsync(tenantId, pipelineTrigger, e, triggerFailures);
                }
            }

            ThrowIfAnyTriggerFailed(triggersOfPipelines.Count, triggerFailures);
        }
        catch (Exception e)
        {
            await eventService.StoreErrorEventAsync(tenantId,
                $"Trigger schedule update failed: {e.Message}");
            throw TriggerManagementServiceException.UpdateScheduleFailed(tenantId, e);
        }
    }

    public async Task UnschedulePipelinesAsync(string tenantId, IReadOnlyCollection<OctoObjectId> pipelineRtIds)
    {
        var scheduleGroup = CreateScheduleGroup(tenantId);

        try
        {
            foreach (var (pipelineTrigger, triggeredPipelines) in await GetTriggersOfPipelinesAsync(tenantId, pipelineRtIds))
            {
                var undeployedPipelines = triggeredPipelines
                    .Where(pipeline => pipelineRtIds.Contains(pipeline.RtId))
                    .ToList();

                foreach (var undeployedPipeline in undeployedPipelines)
                {
                    foreach (var route in new[] { PipelineRoute, LeaseRoute, WakeRoute })
                    {
                        await distributionEventHubService.CancelScheduledRecurringSendAsync(
                            ScheduleId(pipelineTrigger, route, undeployedPipeline), scheduleGroup);
                    }
                }

                var hasRemainingDeployedPipeline = triggeredPipelines.Any(pipeline =>
                    !pipelineRtIds.Contains(pipeline.RtId) && IsNotUndeployed(pipeline));
                var isPaused = pipelineTrigger.DeploymentState == RtDeploymentStateEnum.Paused;
                if (!hasRemainingDeployedPipeline && !isPaused)
                {
                    await SetTriggerStateUnlessDeletedAsync(tenantId, pipelineTrigger.RtId,
                        RtDeploymentStateEnum.Undeployed);
                }
            }
        }
        catch (Exception e)
        {
            await eventService.StoreErrorEventAsync(tenantId,
                $"Trigger schedule removal failed: {e.Message}");
            throw TriggerManagementServiceException.RemoveScheduleFailed(tenantId, e);
        }
    }

    public async Task RemoveScheduleAsync(string tenantId, PipelineTriggerSelection selection)
    {
        if (selection.IsAll)
        {
            await RemoveScheduleAsync(tenantId);
            return;
        }

        var selected = await ResolveSelectionAsync(tenantId, selection);
        await RemoveSelectedSchedulesAsync(tenantId, selected, enabledTriggerState: RtDeploymentStateEnum.Paused,
            disabledTriggerState: RtDeploymentStateEnum.Paused);
    }

    public async Task UpdateScheduleAsync(string tenantId, PipelineTriggerSelection selection)
    {
        if (selection.IsAll)
        {
            await UpdateScheduleAsync(tenantId);
            return;
        }

        var selected = await ResolveSelectionAsync(tenantId, selection);
        logger.LogInformation("[{TenantId}] Deploying {Count} selected trigger(s)", tenantId, selected.Count);

        var scheduleGroup = CreateScheduleGroup(tenantId);
        await RemoveSelectedSchedulesAsync(tenantId, selected, enabledTriggerState: RtDeploymentStateEnum.Pending,
            disabledTriggerState: RtDeploymentStateEnum.Undeployed);

        var scheduledCount = 0;
        try
        {
            var selectedRtIds = selected.Select(x => x.Trigger.RtId).ToHashSet();
            // Enabled triggers only, as the tenant-wide deploy: a disabled selected trigger stays Undeployed (AB#10359).
            var pipelineTriggerKeyValues = (await communicationRepository.GetTriggersAndPipelinesAsync(tenantId))
                .Where(x => selectedRtIds.Contains(x.Key.RtId))
                .ToList();

            var triggerFailures = new List<Exception>();
            await ScheduleTriggersAsync(tenantId, scheduleGroup, pipelineTriggerKeyValues, triggerFailures);
            ThrowIfAnyTriggerFailed(pipelineTriggerKeyValues.Count, triggerFailures);
            scheduledCount = pipelineTriggerKeyValues.Count;
        }
        catch (Exception e)
        {
            await eventService.StoreErrorEventAsync(tenantId,
                $"Trigger schedule update of the selected triggers failed: {e.Message}");
            throw TriggerManagementServiceException.UpdateScheduleFailed(tenantId, e);
        }

        await StoreScheduleEventBestEffortAsync(tenantId, () => eventService.StoreInformationEventAsync(tenantId,
            $"Trigger schedule updated for {scheduledCount} of {selected.Count} selected trigger(s); " +
            "the other triggers of the tenant were not changed."));
    }

    /// <summary>
    ///     AB#9387: the triggers a selection names, validated before anything changes. Refused (invalid): more than one kind,
    ///     an empty trigger list, a malformed id, an id that is no trigger / pipeline / data flow of the tenant (an id of
    ///     another tenant is unknown here). Reported (empty): a pipeline or data flow without triggers.
    /// </summary>
    internal async Task<IReadOnlyList<PipelineTriggerTopology>> ResolveSelectionAsync(string tenantId,
        PipelineTriggerSelection selection)
    {
        if (selection.KindCount != 1)
        {
            throw PipelineTriggerSelectionException.Invalid(
                "Give at most one of triggerRtIds, pipelineRtId and dataFlowRtId.");
        }

        if (selection.TriggerRtIds is { } triggerRtIdTexts)
        {
            if (triggerRtIdTexts.Count == 0)
            {
                throw PipelineTriggerSelectionException.Invalid(
                    "triggerRtIds is empty; leave it out to act on every trigger of the tenant.");
            }

            var triggerRtIds = triggerRtIdTexts.Select(x => ParseRtId(x, "trigger")).Distinct().ToList();
            var topology = await communicationRepository.GetTriggerTopologyAsync(tenantId);
            var byId = topology.ToDictionary(x => x.Trigger.RtId);
            var unknown = triggerRtIds.Where(x => !byId.ContainsKey(x)).ToList();
            if (unknown.Count > 0)
            {
                throw PipelineTriggerSelectionException.Invalid(
                    $"Not a pipeline trigger of this tenant: {string.Join(", ", unknown)}. Nothing was changed.");
            }

            return triggerRtIds.Select(x => byId[x]).ToList();
        }

        if (selection.PipelineRtId is { } pipelineRtIdText)
        {
            var pipelineRtId = ParseRtId(pipelineRtIdText, "pipeline");
            var pipeline = await communicationRepository.GetPipelineAsync(tenantId,
                new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipelineRtId));
            if (pipeline == null)
            {
                throw PipelineTriggerSelectionException.Invalid(
                    $"Not a pipeline of this tenant: {pipelineRtId}. Nothing was changed.");
            }

            var topology = await communicationRepository.GetTriggerTopologyAsync(tenantId);
            var selected = topology.Where(x => x.PipelineRtIds.Contains(pipelineRtId)).ToList();
            if (selected.Count == 0)
            {
                throw PipelineTriggerSelectionException.Empty(
                    $"Pipeline {pipelineRtId} has no triggers. Nothing was changed.");
            }

            return selected;
        }

        var dataFlowRtId = ParseRtId(selection.DataFlowRtId!, "data flow");
        var dataFlow = await communicationRepository.GetDataFlowAsync(tenantId, dataFlowRtId);
        if (dataFlow == null)
        {
            throw PipelineTriggerSelectionException.Invalid(
                $"Not a data flow of this tenant: {dataFlowRtId}. Nothing was changed.");
        }

        var flowTopology = await communicationRepository.GetTriggerTopologyAsync(tenantId);
        var ofFlow = flowTopology.Where(x => x.DataFlowRtId == dataFlowRtId).ToList();
        if (ofFlow.Count == 0)
        {
            throw PipelineTriggerSelectionException.Empty(
                $"Data flow {dataFlowRtId} has no triggers. Nothing was changed.");
        }

        return ofFlow;
    }

    private static OctoObjectId ParseRtId(string? text, string kind)
    {
        if (text is null || !OctoObjectId.TryParse(text, out var rtId))
        {
            throw PipelineTriggerSelectionException.Invalid(
                $"Not a valid {kind} RtId (24 hexadecimal characters): '{Shorten(text)}'. Nothing was changed.");
        }

        return rtId;
    }

    private static string Shorten(string? text) => text is null ? "(null)" : text.Length <= 40 ? text : text[..40] + "...";

    /// <summary>
    ///     AB#9387: removes the recurring sends of the selected triggers by schedule id instead of the tenant's whole schedule
    ///     group, so the jobs of every other trigger stay registered with their next run. A trigger's schedule ids are
    ///     <c>{trigger}-pipeline|lease|wake-{pipeline}</c> (see <see cref="ScheduleTriggersAsync" />). The candidates are the
    ///     pipelines the trigger triggers now plus every pipeline of its data flow, so a schedule of a pipeline that was
    ///     detached from the trigger since its last deploy is removed too. Cancelling an id that has no job is a no-op.
    /// </summary>
    private async Task RemoveSelectedSchedulesAsync(string tenantId, IReadOnlyList<PipelineTriggerTopology> selected,
        RtDeploymentStateEnum enabledTriggerState, RtDeploymentStateEnum disabledTriggerState)
    {
        logger.LogInformation("[{TenantId}] Removing {Count} selected trigger(s)", tenantId, selected.Count);
        var scheduleGroup = CreateScheduleGroup(tenantId);

        var statesBeforeRemoval = new Dictionary<OctoObjectId, RtDeploymentStateEnum>();
        OctoObjectId? partlyCancelledTrigger = null;
        try
        {
            var pipelinesOfFlow = new Dictionary<OctoObjectId, IReadOnlyCollection<OctoObjectId>>();
            foreach (var entry in selected)
            {
                var isTriggerDisabled = entry.Trigger.Enabled != true;
                // the sends of a trigger deleted meanwhile are cancelled all the same
                if (await SetTriggerStateUnlessDeletedAsync(tenantId, entry.Trigger.RtId,
                        isTriggerDisabled ? disabledTriggerState : enabledTriggerState))
                {
                    statesBeforeRemoval[entry.Trigger.RtId] = entry.Trigger.DeploymentState;
                }

                var candidates = new HashSet<OctoObjectId>(entry.PipelineRtIds);
                if (entry.DataFlowRtId is { } dataFlowRtId)
                {
                    if (!pipelinesOfFlow.TryGetValue(dataFlowRtId, out var ofFlow))
                    {
                        ofFlow = await PipelinesOfDataFlowAsync(tenantId, dataFlowRtId);
                        pipelinesOfFlow[dataFlowRtId] = ofFlow;
                    }

                    candidates.UnionWith(ofFlow);
                }

                foreach (var pipelineRtId in candidates)
                {
                    foreach (var scheduleId in ScheduleIds(entry.Trigger.RtId, pipelineRtId))
                    {
                        await distributionEventHubService.CancelScheduledRecurringSendAsync(scheduleId, scheduleGroup);
                        // a cancel that returned may have removed a job (or hit an id without one): the trigger's
                        // schedule is unknown until all its cancels returned, so it is no longer restored
                        if (statesBeforeRemoval.Remove(entry.Trigger.RtId))
                        {
                            partlyCancelledTrigger = entry.Trigger.RtId;
                        }
                    }
                }

                // every send of the trigger is cancelled: the state set above (Paused, Pending or Undeployed) is true
                partlyCancelledTrigger = null;
            }

            logger.LogInformation("[{TenantId}] Removal of {Count} selected trigger(s) completed", tenantId,
                selected.Count);
        }
        catch (Exception e)
        {
            // as the tenant-wide removal: a trigger left Paused would read as paused (AB#10359) while its job still runs,
            // so the triggers no cancel of which returned yet get their state back
            await RestoreTriggerStatesAsync(tenantId, statesBeforeRemoval);
            if (partlyCancelledTrigger is { } partlyCancelled)
            {
                // some of its sends may still fire, others are gone: neither Deployed nor Paused is true (as AB#10167)
                await SetTriggerStateBestEffortAsync(tenantId, partlyCancelled, RtDeploymentStateEnum.Error);
                await StoreScheduleEventBestEffortAsync(tenantId, () => eventService.StoreErrorEventAsync(tenantId,
                    $"Trigger '{partlyCancelled}' was only partly removed from the schedule: {e.Message}"));
            }

            throw TriggerManagementServiceException.RemoveScheduleFailed(tenantId, e);
        }
    }

    private async Task<IReadOnlyCollection<OctoObjectId>> PipelinesOfDataFlowAsync(string tenantId,
        OctoObjectId dataFlowRtId)
    {
        try
        {
            return (await communicationRepository.GetPipelinesAsync(tenantId, dataFlowRtId)).Select(x => x.RtId)
                .ToList();
        }
        catch (CommunicationRepositoryException notFound) when (notFound.IsDataFlowNotFound)
        {
            // a data flow without pipelines answers "not found" here: no candidates from it
            return [];
        }
    }

    /// <summary>The schedule ids <see cref="ScheduleTriggersAsync" /> registers for one trigger and pipeline.</summary>
    internal static IEnumerable<string> ScheduleIds(OctoObjectId triggerRtId, OctoObjectId pipelineRtId)
    {
        yield return $"{triggerRtId}-pipeline-{pipelineRtId}";
        yield return $"{triggerRtId}-lease-{pipelineRtId}";
        yield return $"{triggerRtId}-wake-{pipelineRtId}";
    }

    private void LogPausedTriggersKept(string tenantId, int pausedTriggerCount)
    {
        if (pausedTriggerCount > 0)
        {
            logger.LogInformation("[{TenantId}] {PausedTriggerCount} paused trigger(s) stay unscheduled",
                tenantId, pausedTriggerCount);
        }
    }

    private async Task StoreScheduleEventBestEffortAsync(string tenantId, Func<Task> storeEvent)
    {
        try
        {
            await storeEvent();
        }
        catch (Exception eventWriteFailure)
        {
            logger.LogError(eventWriteFailure, "[{TenantId}] The trigger schedule event could not be stored", tenantId);
        }
    }

    private async Task RecordTriggerFailureAsync(string tenantId, RtPipelineTrigger pipelineTrigger,
        Exception failure, List<Exception> triggerFailures)
    {
        triggerFailures.Add(failure);
        logger.LogError(failure, "[{TenantId}] Trigger '{TriggerRtId}' could not be scheduled",
            tenantId, pipelineTrigger.RtId);

        try
        {
            await communicationRepository.SetPipelineTriggerDeploymentStateAsync(tenantId,
                pipelineTrigger.RtId, RtDeploymentStateEnum.Error);
        }
        catch (Exception stateWriteFailure)
        {
            logger.LogError(stateWriteFailure, "[{TenantId}] Trigger '{TriggerRtId}' could not be set to Error",
                tenantId, pipelineTrigger.RtId);
        }

        try
        {
            await eventService.StoreErrorEventAsync(tenantId,
                $"Trigger '{pipelineTrigger.RtId}' could not be scheduled: {failure.Message}");
        }
        catch (Exception eventWriteFailure)
        {
            logger.LogError(eventWriteFailure,
                "[{TenantId}] The error event of trigger '{TriggerRtId}' could not be stored",
                tenantId, pipelineTrigger.RtId);
        }
    }

    private static void ThrowIfAnyTriggerFailed(int triggerCount, List<Exception> triggerFailures)
    {
        if (triggerFailures.Count > 0)
        {
            throw CreateTriggerFailureSummary(triggerCount, triggerFailures);
        }
    }

    private static AggregateException CreateTriggerFailureSummary(int triggerCount, List<Exception> triggerFailures) =>
        new($"{triggerFailures.Count} of {triggerCount} trigger(s) could not be scheduled", triggerFailures);

    private static bool IsNotUndeployed(RtPipeline pipeline) =>
        pipeline.DeploymentState != RtDeploymentStateEnum.Undeployed;

    private async Task<IEnumerable<KeyValuePair<RtPipelineTrigger, IList<RtPipeline>>>> GetTriggersOfPipelinesAsync(
        string tenantId, IReadOnlyCollection<OctoObjectId> pipelineRtIds)
    {
        var triggersAndPipelines = await communicationRepository.GetTriggersAndPipelinesAsync(tenantId);
        return triggersAndPipelines
            .Where(triggerAndPipelines => triggerAndPipelines.Value.Any(pipeline => pipelineRtIds.Contains(pipeline.RtId)))
            .ToList();
    }

    private async Task CancelUnusedRoutesAsync(string scheduleGroup, RtPipelineTrigger pipelineTrigger,
        RtPipeline pipeline, params string[] unusedRoutes)
    {
        foreach (var unusedRoute in unusedRoutes)
        {
            await distributionEventHubService.CancelScheduledRecurringSendAsync(
                ScheduleId(pipelineTrigger, unusedRoute, pipeline), scheduleGroup);
        }
    }

    private static string ScheduleId(RtPipelineTrigger pipelineTrigger, string route, RtPipeline pipeline) =>
        $"{pipelineTrigger.RtId}-{route}-{pipeline.RtId}";

    private static string CreateScheduleGroup(string tenantId)
    {
        var scheduleGroup = $"pipelineTrigger-{tenantId}";
        return scheduleGroup;
    }
}