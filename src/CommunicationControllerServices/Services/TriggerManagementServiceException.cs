using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
/// Exception thrown by the trigger management service
/// </summary>
public class TriggerManagementServiceException : Exception
{
    private TriggerManagementServiceException()
    {
    }

    private TriggerManagementServiceException(string message) : base(message)
    {
    }

    private TriggerManagementServiceException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>
    ///     True when the schedule was rebuilt and only some triggers could not be scheduled: those triggers read
    ///     <c>Error</c> and carry their own error events, the others have their jobs.
    /// </summary>
    public bool SomeTriggersNotScheduled { get; private init; }

    /// <summary>True when the trigger was not scheduled because its cron expression is invalid.</summary>
    public bool IsInvalidCronExpression { get; private init; }

    /// <summary>True when only some triggers were not scheduled, all for an invalid cron expression.</summary>
    public bool OnlyInvalidCronExpressionsNotScheduled =>
        SomeTriggersNotScheduled &&
        InnerException is AggregateException triggerFailures &&
        triggerFailures.InnerExceptions.All(failure =>
            failure is TriggerManagementServiceException { IsInvalidCronExpression: true });

    /// <summary>
    ///     Machine-readable reason when the adapter refused the start because of the <c>concurrency</c> setting of the
    ///     trigger (AB#11359), for example <c>PIPELINE_RUN_ACTIVE</c>; null for every other failure. Nothing was executed.
    /// </summary>
    public string? StartRefusalCode { get; private init; }

    /// <summary>The execution that was active when the start was refused, null when the refusal has another reason.</summary>
    public Guid? ActiveExecutionId { get; private init; }

    internal static Exception UpdateScheduleFailed(string tenantId, Exception exception)
    {
        return new TriggerManagementServiceException($"Failed to update schedule for tenant {tenantId}", exception);
    }

    internal static TriggerManagementServiceException TriggersNotScheduled(string tenantId,
        AggregateException triggerFailures)
    {
        return new TriggerManagementServiceException(
            $"Some triggers of tenant {tenantId} could not be scheduled", triggerFailures)
        {
            SomeTriggersNotScheduled = true
        };
    }

    internal static Exception RemoveScheduleFailed(string tenantId, Exception exception)
    {
        return new TriggerManagementServiceException($"Failed to remove schedule for tenant {tenantId}", exception);
    }

    internal static Exception InvalidCronExpression(OctoObjectId triggerRtId, string? cronExpression, string? problem)
    {
        return new TriggerManagementServiceException(
            $"Trigger {triggerRtId} has the invalid cron expression '{cronExpression}': {problem}")
        {
            IsInvalidCronExpression = true
        };
    }

    internal static Exception ExecutePipelineFailed(string tenantId, OctoObjectId dataFlowRtId, string? errorMessage)
    {
        throw new TriggerManagementServiceException($"Failed to execute data flow {dataFlowRtId} for tenant {tenantId}: {errorMessage}");
    }

    /// <summary>
    ///     AB#11359: the adapter did not start the run because of the <c>concurrency</c> setting. Its message starts with the
    ///     code and names the pipeline and the active run.
    /// </summary>
    internal static TriggerManagementServiceException ExecutePipelineRefused(OctoObjectId pipelineRtId,
        string errorCode, string? errorMessage, Guid? activeExecutionId)
    {
        return new TriggerManagementServiceException(
            errorMessage ?? $"{errorCode}: Pipeline {pipelineRtId} was not started")
        {
            StartRefusalCode = errorCode,
            ActiveExecutionId = activeExecutionId
        };
    }

    internal static Exception ExecutePipelineExecutionErrorFailed(string tenantId, OctoObjectId dataFlowRtId, Exception exception)
    {
        return new TriggerManagementServiceException($"Failed to execute data flow {dataFlowRtId} for tenant {tenantId}", exception);
    }

    /// <summary>
    ///     AB#8716: the execute command got no answer in time - most likely the adapter is offline or has not deployed the
    ///     pipeline, but a timeout alone does not prove that the execution did not start, so the outcome is reported as unknown.
    ///     The text names the adapter; it reaches the caller of <c>Pipeline.Execute</c> (parameter <c>message</c>).
    /// </summary>
    internal static Exception AdapterDidNotAnswer(string tenantId, OctoObjectId pipelineRtId, string adapterName,
        Exception exception)
    {
        return new TriggerManagementServiceException(
            $"Adapter '{adapterName}' did not answer the start of pipeline {pipelineRtId} of tenant {tenantId} in time: it is " +
            "probably offline or has not deployed the pipeline. The outcome of the execution is unknown.", exception);
    }

    /// <summary>
    ///     AB#10015: the execute command cannot reach the pipeline - it has no <c>FromExecutePipelineCommand</c> trigger
    ///     and is triggered by an HTTP route (a real execute of a <c>FromHttpRequest@2</c> pipeline, or any execute of a
    ///     <c>FromHttpRequest@1</c> one). Refused before anything is sent, instead of the 30 s "did not answer".
    /// </summary>
    internal static Exception ExecuteCommandNotAccepted(string reason)
    {
        return new TriggerManagementServiceException(reason);
    }

    internal static Exception ExecutePipelineExecutionIdNull(string tenantId, OctoObjectId dataFlowRtId)
    {
        return new TriggerManagementServiceException($"Pipeline execution id is null for data flow {dataFlowRtId} for tenant {tenantId}, but the adapter indicate that the execution start was successful");
    }

    /// <summary>
    ///     AB#4924 §14 — the pipeline runs on a <c>Leased</c> adapter and adapter-pool leasing is
    ///     switched off for the tenant.
    /// </summary>
    /// <remarks>
    ///     🔴 Refused here, loudly, rather than falling through to the manual-adapter path. That path
    ///     publishes to a per-pipeline queue that nothing is listening on and reports failure only
    ///     after the request timeout, with a message about an adapter — which is not
    ///     what happened. A named refusal is both faster and true.
    /// </remarks>
    internal static Exception LeasingDisabled(string tenantId, OctoObjectId pipelineRtId, string adapterName)
    {
        return new TriggerManagementServiceException(
            $"Pipeline {pipelineRtId} of tenant {tenantId} is executed by the leased adapter '{adapterName}', but " +
            "adapter pool leasing is disabled for this tenant. Nothing was queued. Enable it with octo-cli " +
            "SetCommunicationLifecycle -le true.");
    }

    /// <summary>
    ///     AB#7473 — the controller has no usable key ring, so it cannot seal the work item and would only queue an
    ///     item that must fail at lease grant.
    /// </summary>
    internal static Exception CannotSealQueuedExecution(string tenantId, OctoObjectId pipelineRtId,
        string adapterName)
    {
        return new TriggerManagementServiceException(
            $"Pipeline {pipelineRtId} of tenant {tenantId} is executed by the leased adapter '{adapterName}', but " +
            "the controller has no usable secret key ring (SecretEncryption) to seal the work item. Nothing was " +
            "queued. Configure SecretEncryption on the communication controller.");
    }

    /// <summary>
    ///     AB#5329 — the pipeline runs on a <c>Leased</c> adapter that names no lending pool.
    /// </summary>
    /// <remarks>
    ///     🔴 Same reasoning as <see cref="LeasingDisabled" />, and the same evidence: without this
    ///     refusal the work was written as <c>Queued</c> and stayed there forever, because the
    ///     scheduler drops a borrower with no mirror out of the topology and never reaches a grant.
    ///     It could not even be cancelled — <c>CancelQueuedExecution</c> is keyed by pool, and this
    ///     adapter belongs to none.
    /// </remarks>
    internal static Exception LeasedAdapterNamesNoPool(string tenantId, OctoObjectId pipelineRtId,
        string adapterName)
    {
        return new TriggerManagementServiceException(
            $"Pipeline {pipelineRtId} of tenant {tenantId} is executed by the leased adapter '{adapterName}', which " +
            "names no usable adapter pool: it has no LentFrom mirror, or the mirror's Lender record is incomplete. " +
            "Nothing was queued. Link the adapter to a lent adapter pool in the Refinery Studio, or reconcile the " +
            "tenant's mirrors with POST {tenantId}/v1/adapterPool/mirrors/refresh.");
    }
}
