using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
/// Services that manage the triggers for the tenant
/// </summary>
public interface ITriggerManagementService
{
    /// <summary>
    /// Execute the pipeline for the tenant
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="pipelineRtId">The runtime id of the pipeline</param>
    /// <param name="pipelineInput">The input for the pipeline</param>
    /// <param name="isDryRun">When true (M4-B.2), the adapter runs the pipeline with all
    /// dry-run-honouring Load nodes suppressing their real side effect; would-be payloads
    /// are recorded on the debug stream instead. Default false preserves classic semantics.</param>
    /// <param name="caller">The invoker of this manual execution, carried through so the pipeline
    /// can run as them (AB#5126). Null for an internal invocation — the pipeline then runs
    /// anonymously exactly as before.</param>
    /// <param name="callerAccessToken">The invoker's raw access token, for a node that must act as
    /// the invoker against another service (delegation, AB#5031). Null when none is available; never
    /// logged.</param>
    /// <param name="triggerType">What caused this execution, recorded on the execution entity when the
    /// work item is queued for a leased adapter. <see cref="RtPipelineTriggerTypeEnum.Scheduled"/> for a
    /// lease cron tick (AB#5863); everything else is a manual execute. Ignored on the dedicated path,
    /// where the adapter reports the execution and its trigger type itself.</param>
    /// <param name="methodInvocation">Marker that tells the executor the run was started by the invocation of
    /// a CK method (AB#7460, Feature AB#6884). 🔴 Only <c>PipelineMethodInvoker</c> passes it; REST execute and
    /// cron pass null, and no public API accepts it. Direct path: sent on the execute command. Leased path
    /// (AB#7461): sealed into the queued execution's envelope and projected into <c>LeaseDto.MethodInvocation</c> at
    /// lease grant, if it still verifies there.</param>
    /// <returns>The pipeline execution id, if the start of execution was successful</returns>
    Task<PipelineExecutionDataDto> StartExecutePipelineAsync(string tenantId, OctoObjectId pipelineRtId,
        string? pipelineInput, bool isDryRun = false,
        Meshmakers.Octo.Communication.Contracts.MessageObjects.ExecutePipelineCaller? caller = null,
        string? callerAccessToken = null,
        RtPipelineTriggerTypeEnum triggerType = RtPipelineTriggerTypeEnum.Manual,
        Meshmakers.Octo.Communication.Contracts.MessageObjects.ExecutePipelineMethodInvocation? methodInvocation = null);
    
    /// <summary>
    /// The operator's UndeployAll: remove the schedule for the triggers of the tenant and set them Paused. The pause
    /// holds through blueprint updates, tenant stops and starts until <see cref="UpdateScheduleAsync(string)" /> or
    /// <see cref="SchedulePipelinesAsync" /> ends it
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <returns></returns>
    Task RemoveScheduleAsync(string tenantId);

    /// <summary>
    /// Tenant stop: remove the schedule for the triggers of the tenant without pausing them; Paused triggers stay Paused
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    Task StopScheduleAsync(string tenantId);

    /// <summary>
    /// The operator's DeployAll: rebuild the schedule for every trigger of the tenant and end a pause; the triggers read
    /// Pending while it runs
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <returns></returns>
    Task UpdateScheduleAsync(string tenantId);

    /// <summary>
    /// AB#9387: remove the schedules of the selected triggers only and set them Paused. Every other trigger of the tenant
    /// keeps its schedule and deployment state. <see cref="PipelineTriggerSelection.All" /> is
    /// <see cref="RemoveScheduleAsync(string)" />.
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="selection">The triggers to act on</param>
    /// <exception cref="PipelineTriggerSelectionException">The selection was refused; nothing changed.</exception>
    Task RemoveScheduleAsync(string tenantId, PipelineTriggerSelection selection);

    /// <summary>
    /// AB#9387: remove and schedule again the selected triggers only (an enabled trigger is scheduled, a disabled one is set
    /// Undeployed, as in the tenant-wide deploy, AB#10359). Every other trigger of the tenant keeps its schedule and deployment state.
    /// <see cref="PipelineTriggerSelection.All" /> is <see cref="UpdateScheduleAsync(string)" />.
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="selection">The triggers to act on</param>
    /// <exception cref="PipelineTriggerSelectionException">The selection was refused; nothing changed.</exception>
    Task UpdateScheduleAsync(string tenantId, PipelineTriggerSelection selection);

    /// <summary>
    /// Tenant start: rebuild the schedule like <see cref="UpdateScheduleAsync(string)" />, but Paused triggers keep
    /// their state and stay unscheduled
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    Task StartScheduleAsync(string tenantId);

    /// <summary>
    /// Update the schedule for the triggers of the tenant, leaving the given paused triggers unscheduled. The trigger
    /// states are not set Pending first, so a concurrent call on another controller still sees the same paused triggers.
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="pausedTriggerRtIds">Triggers that keep their pause (read with <see cref="GetPausedTriggerRtIdsAsync" />)</param>
    Task UpdateScheduleAsync(string tenantId, IReadOnlySet<OctoObjectId> pausedTriggerRtIds);

    /// <summary>
    /// The triggers of the tenant that are paused: Paused after <see cref="RemoveScheduleAsync(string)" />; a Pending trigger is
    /// not paused, its rebuild was interrupted
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    Task<IReadOnlySet<OctoObjectId>> GetPausedTriggerRtIdsAsync(string tenantId);

    /// <summary>
    /// Set the triggers a rebuild would schedule (enabled, not paused, with a deployed pipeline) to Error, for a rebuild
    /// that failed after its jobs were removed
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="pausedTriggerRtIds">Triggers that keep their state</param>
    Task SetUnpausedTriggersErrorAsync(string tenantId, IReadOnlySet<OctoObjectId> pausedTriggerRtIds);

    /// <summary>
    /// Schedule the enabled cron triggers of the given pipelines, leaving the schedules of all other pipelines unchanged,
    /// except that a trigger with an invalid cron has its jobs cancelled for all its pipelines and its data flow
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="pipelineRtIds">The runtime ids of the deployed pipelines</param>
    /// <returns></returns>
    Task SchedulePipelinesAsync(string tenantId, IReadOnlyCollection<OctoObjectId> pipelineRtIds);

    /// <summary>
    /// Remove the schedules of the enabled cron triggers of the given pipelines, leaving the schedules of all other
    /// pipelines unchanged
    /// </summary>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="pipelineRtIds">The runtime ids of the undeployed pipelines</param>
    /// <returns></returns>
    Task UnschedulePipelinesAsync(string tenantId, IReadOnlyCollection<OctoObjectId> pipelineRtIds);
}