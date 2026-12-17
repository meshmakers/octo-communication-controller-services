using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;

internal class CommunicationRepositoryException : Exception
{
    public CommunicationRepositoryException()
    {
    }

    // ReSharper disable once MemberCanBePrivate.Global
    public CommunicationRepositoryException(string message) : base(message)
    {
    }

    // ReSharper disable once MemberCanBePrivate.Global
    public CommunicationRepositoryException(string message, Exception inner) : base(message, inner)
    {
    }

    internal static Exception AdapterNotFound(string tenantId, RtEntityId adapterRtEntityId)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Adapter '{adapterRtEntityId}' does not exist");
    }

    internal static Exception AdapterNotAssociatedToDeploymentSite(string tenantId, RtEntityId adapterRtEntityId)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Adapter '{adapterRtEntityId}' is not associated with a deploymentSite");
    }

    internal static Exception CommonGettingPoolOfAdapter(string tenantId, RtEntityId adapterRtEntityId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get associated deploymentSite for adapter '{adapterRtEntityId}'", exception);
    }

    internal static Exception DeploymentSiteNotFound(string tenantId, OctoObjectId poolRtId)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get deploymentSite '{poolRtId}'");
    }

    internal static Exception PipelineNotFound(string tenantId, OctoObjectId pipelineRtId)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Pipeline '{pipelineRtId}' does not exist");
    }

    internal static Exception PipelineNotAssociatedToAdapter(string tenantId, OctoObjectId pipelineRtId)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Pipeline '{pipelineRtId}' is not associated with an adapter.");
    }

    internal static Exception CommonGettingAdapterByDataFlow(string tenantId, OctoObjectId pipelineRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get associated adapter for data flow '{pipelineRtId}'", exception);
    }

    internal static Exception CommonFailedGettingPoolByName(string tenantId, string deploymentSiteName, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get deploymentSite with name '{deploymentSiteName}'",
            exception);
    }

    internal static Exception CommonFailedGettingAdapters(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get adapters", exception);
    }

    internal static Exception CommonFailedGettingAdapters(string tenantId, OctoObjectId poolRtId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get adapters of deploymentSite '{poolRtId}'",
            exception);
    }

    internal static Exception CommonFailedGettingServiceAccounts(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get service account configurations",
            exception);
    }

    internal static Exception CommonFailedGettingSignalChannels(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get Signal channels", exception);
    }

    internal static Exception CommonFailedSavingSignalChannel(string tenantId, OctoObjectId signalChannelRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to save Signal channel '{signalChannelRtId}'", exception);
    }

    internal static Exception CommonFailedDeletingSignalChannel(string tenantId, OctoObjectId signalChannelRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to delete Signal channel '{signalChannelRtId}'", exception);
    }

    internal static Exception CommonOperationFailed(OperationResult operationResult)
    {
        return new CommunicationRepositoryException($"Operation failed with with messages: " +
                                                    operationResult.GetMessages());
    }

    internal static Exception WorkloadNotFound(string tenantId, OctoObjectId workloadRtId)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Deployable workload with rtId '{workloadRtId}' not found");
    }

    internal static Exception CommonFailedSetWorkloadLifecycleState(string tenantId, OctoObjectId workloadRtId,
        RtLifecycleStateEnum state, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set lifecycle state of workload '{workloadRtId}' to '{state}'", exception);
    }

    internal static Exception CommonFailedSetWorkloadLastActivity(string tenantId, OctoObjectId workloadRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set last activity of workload '{workloadRtId}'", exception);
    }

    internal static Exception CommonFailedSetWorkloadOnDemandCapability(string tenantId, OctoObjectId workloadRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set on-demand capability of workload '{workloadRtId}'", exception);
    }

    internal static Exception CommonFailedCreatePool(string tenantId, string deploymentSiteName, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to create deploymentSite '{deploymentSiteName}'", exception);
    }

    internal static Exception CommonFailedGettingAdapter(string tenantId, RtEntityId adapterRtEntityId,
        Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get adapter '{adapterRtEntityId}'",
            exception);
    }

    internal static Exception CommonFailedSetPoolDeploymentState(string tenantId, OctoObjectId poolRtId,
        RtDeploymentStateEnum state,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set deployment state of deploymentSite '{poolRtId}' to '{state}'", exception);
    }

    internal static Exception CommonFailedSetPoolCommunicationState(string tenantId, OctoObjectId poolRtId,
        RtCommunicationStateEnum state,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set communication state of deploymentSite '{poolRtId}' to '{state}'", exception);
    }

    internal static Exception CommonFailedSetAdapterDeploymentState(string tenantId,
        IEnumerable<RtEntityId> adapterRtEntityIds, RtDeploymentStateEnum state, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set deployment state of adapters '{string.Join(", ", adapterRtEntityIds)}' to '{state}'",
            exception);
    }

    internal static Exception CommonFailedSetAdapterCommunicationState(string tenantId, RtEntityId adapterRtEntityId,
        RtCommunicationStateEnum state, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set communication state of adapter '{adapterRtEntityId}' to '{state}'", exception);
    }

    internal static Exception CommonFailedSetApplicationDeploymentState(string tenantId,
        IEnumerable<RtEntityId> applicationRtEntityIds, RtDeploymentStateEnum state, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set deployment state of applications '{string.Join(", ", applicationRtEntityIds)}' to '{state}'",
            exception);
    }

    internal static Exception CommonFailedSetWorkloadDeploymentWarning(string tenantId, OctoObjectId workloadRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set LastDeploymentWarning of workload '{workloadRtId}'", exception);
    }

    internal static Exception CommonFailedSetAdapterPoolDeploymentState(string tenantId,
        IEnumerable<RtEntityId> adapterPoolRtEntityIds, RtDeploymentStateEnum state, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set deployment state of adapter deploymentSites '{string.Join(", ", adapterPoolRtEntityIds)}' to '{state}'",
            exception);
    }

    internal static Exception CommonFailedIsTenantExisting(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to check if tenant exists", exception);
    }

    internal static Exception CommonFailedGettingPools(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get deploymentSites", exception);
    }

    internal static Exception CommonFailedGettingWorkloads(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get workloads", exception);
    }

    internal static Exception CommonFailedGettingPipeline(string tenantId, RtEntityId pipelineRtEntityId,
        Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get pipeline '{pipelineRtEntityId}'",
            exception);
    }

    internal static Exception CommonFailedGettingPipeline(string tenantId, OctoObjectId pipelineRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get pipeline '{pipelineRtId}'", exception);
    }

    internal static Exception CommonFailedSetTriggerDeploymentState(string tenantId, OctoObjectId triggerRtId,
        RtDeploymentStateEnum deploymentState, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set deployment state of trigger '{triggerRtId}' to '{deploymentState}'",
            exception);
    }

    internal static Exception CommonFailedGettingTriggers(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get triggers", exception);
    }

    internal static Exception CommonFailedSetPipelineDeploymentState(string tenantId, RtEntityId pipelineRtEntityId,
        RtDeploymentStateEnum deploymentState, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set deployment state of pipeline '{pipelineRtEntityId}' to '{deploymentState}'",
            exception);
    }

    internal static Exception CommonFailedSetPipelineStatusMessage(string tenantId, RtEntityId pipelineRtEntityId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set the status message of pipeline '{pipelineRtEntityId}'",
            exception);
    }

    internal static Exception CommonFailedSetPipelineDefinition(string tenantId, RtEntityId pipelineRtEntityId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to set pipeline definition of pipeline '{pipelineRtEntityId}'",
            exception);
    }

    public bool IsDataFlowNotFound { get; private init; }

    internal static Exception DataFlowNotFound(string tenantId, OctoObjectId dataFlowRtId)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Data flow '{dataFlowRtId}' does not exist")
        {
            IsDataFlowNotFound = true
        };
    }

    internal static Exception CommonFailedGettingByDataFlow(string tenantId, OctoObjectId dataFlowRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get by data flow '{dataFlowRtId}'",
            exception);
    }

    internal static Exception CommonFailedGettingAdapterByPipeline(string tenantId, RtEntityId pipelineRtEntityId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get adapter by pipeline '{pipelineRtEntityId}'", exception);
    }

    public static Exception CommonFailedSetAdapterConfigurationState(string tenantId, RtEntityId adapterRtEntityId, RtConfigurationStateEnum configurationState, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to set configuration state of adapter '{adapterRtEntityId}' to '{configurationState}'", exception);
    }

    public static Exception CommonFailedGettingConfiguration(string tenantId, OctoObjectId pipelineRtId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get configurations of pipeline '{pipelineRtId}'", exception);
    }

    public static Exception CommonFailedGettingServiceAccountForAdapter(string tenantId, OctoObjectId adapterRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get pipeline service account of adapter '{adapterRtId}'", exception);
    }

    public static Exception CommonFailedGettingLentAdapterPoolsForAdapters(string borrowerTenantId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{borrowerTenantId}] Failed to resolve the lent adapter pool mirrors of the tenant's borrowing adapters " +
            "(AB#5271)", exception);
    }

    public static Exception CommonFailedLinkingAdapterToLentAdapterPoolMirror(string borrowerTenantId,
        OctoObjectId adapterRtId, OctoObjectId mirrorRtId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{borrowerTenantId}] Failed to link leased adapter '{adapterRtId}' to its lent adapter pool mirror " +
            $"'{mirrorRtId}' (AB#5349)", exception);
    }

    public static Exception CommonFailedGettingPipelineByWellKnownName(string tenantId, string wellKnownName,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get pipeline '{wellKnownName}'", exception);
    }

    public static Exception CommonFailedGettingServiceAccountByWellKnownName(string tenantId, string wellKnownName,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get service account configuration '{wellKnownName}'", exception);
    }

    public static Exception CommonFailedGettingServiceAccountByRtId(string tenantId,
        OctoObjectId serviceAccountRtId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get service account configuration '{serviceAccountRtId}'", exception);
    }

    public static Exception CommonFailedGettingAdapterForServiceAccount(string tenantId,
        OctoObjectId serviceAccountRtId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get the adapter of service account configuration '{serviceAccountRtId}'",
            exception);
    }

    /// <summary>
    /// AB#5111. The message names the entity by rtId only — the configuration carries a plaintext
    /// client secret and must never reach a log sink or an exception message.
    /// </summary>
    public static Exception CommonFailedUpdatingServiceAccount(string tenantId,
        OctoObjectId serviceAccountRtId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to update service account configuration '{serviceAccountRtId}'", exception);
    }

    /// <summary>
    /// AB#5027. The message names the entity by rtId only — the configuration it was built from
    /// carries a plaintext client secret and must never reach a log sink or an exception message.
    /// </summary>
    public static Exception CommonFailedSavingPipelineServiceAccount(string tenantId, RtEntityId adapterRtEntityId,
        OctoObjectId serviceAccountRtId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to save pipeline service account '{serviceAccountRtId}' of adapter '{adapterRtEntityId}'",
            exception);
    }

    public static Exception AdapterTypeMismatch(string tenantId, RtEntityId requestedAdapterRtEntityId, RtCkId<CkTypeId> returnedAdapterCkTypeId)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Adapter type mismatch: requested adapter '{requestedAdapterRtEntityId}' has different type than returned adapter type '{returnedAdapterCkTypeId}'");
    }

    public static Exception AdapterTypeMissing(string tenantId, RtEntityId adapterRtEntityId)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Adapter type is missing for adapter '{adapterRtEntityId}'");
    }

    internal static Exception PipelineHasNoAdapter(string tenantId, OctoObjectId pipelineRtId)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Pipeline '{pipelineRtId}' has no current adapter — refuse to move an unassigned pipeline");
    }

    internal static Exception AdapterTypeMismatchForMove(string tenantId, OctoObjectId pipelineRtId,
        RtCkId<CkTypeId> sourceCkTypeId, RtCkId<CkTypeId> targetCkTypeId)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Cannot move pipeline '{pipelineRtId}': source adapter CkTypeId '{sourceCkTypeId}' " +
            $"differs from target adapter CkTypeId '{targetCkTypeId}'. Pipelines may only be moved between " +
            "adapters of the exact same subtype so the node configuration remains executable.");
    }

    internal static Exception CommonFailedMovePipeline(string tenantId, OctoObjectId pipelineRtId,
        OctoObjectId targetAdapterRtId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to move pipeline '{pipelineRtId}' to adapter '{targetAdapterRtId}'",
            exception);
    }

    #region Pipeline Execution Exceptions

    internal static Exception ExecutionNotFound(string tenantId, string? executionId)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Pipeline execution '{executionId}' not found");
    }

    internal static Exception CommonFailedCreatePipelineExecution(string tenantId, string? executionId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to create pipeline execution '{executionId}'", exception);
    }

    internal static Exception CommonFailedUpdatePipelineExecution(string tenantId, string executionId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to update pipeline execution '{executionId}'", exception);
    }

    internal static Exception CommonFailedGetPipelineExecution(string tenantId, string executionId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get pipeline execution '{executionId}'", exception);
    }

    internal static Exception CommonFailedGetPipelineExecutions(string tenantId, RtEntityId pipelineRtEntityId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get pipeline executions for pipeline '{pipelineRtEntityId}'", exception);
    }

    internal static Exception CommonFailedGetRunningExecutions(string tenantId, RtEntityId adapterRtEntityId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get running executions for adapter '{adapterRtEntityId}'", exception);
    }

    internal static Exception CommonFailedGetInterruptedExecutions(string tenantId, RtEntityId adapterRtEntityId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get interrupted executions for adapter '{adapterRtEntityId}'", exception);
    }

    internal static Exception CommonFailedDeleteOldExecutions(string tenantId, DateTime olderThan, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to delete old executions older than '{olderThan}'", exception);
    }

    internal static Exception CommonFailedTimeoutStaleExecutions(string tenantId, DateTime olderThan, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to timeout stale executions older than '{olderThan}'", exception);
    }

    #endregion

    #region Pipeline Statistics Exceptions

    internal static Exception CommonFailedGetPipelineStatistics(string tenantId, RtEntityId pipelineRtEntityId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get pipeline statistics for pipeline '{pipelineRtEntityId}'", exception);
    }

    internal static Exception CommonFailedUpsertPipelineStatistics(string tenantId, RtEntityId pipelineRtEntityId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to upsert pipeline statistics for pipeline '{pipelineRtEntityId}'", exception);
    }

    internal static Exception CommonFailedGetExecutionAggregate(string tenantId, RtEntityId pipelineRtEntityId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get execution aggregate for pipeline '{pipelineRtEntityId}'", exception);
    }

    #endregion

    #region Bulk Operations Exceptions

    internal static Exception CommonFailedBulkInsertExecutions(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to bulk insert executions", exception);
    }

    internal static Exception CommonFailedBulkUpdateExecutions(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to bulk update executions", exception);
    }

    internal static Exception CommonFailedGetExistingExecutionIds(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get existing execution IDs", exception);
    }

    internal static Exception CommonFailedUpdateAdapterSyncSequenceNumber(string tenantId, RtEntityId adapterRtEntityId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to update sync sequence number for adapter '{adapterRtEntityId}'", exception);
    }

    #endregion

    #region Pipeline Query Exceptions

    internal static Exception CommonFailedGetAllPipelines(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get all pipelines", exception);
    }

    #endregion

    #region Rights analysis exceptions (AB#5113)

    internal static Exception CommonFailedGettingPipelinesUsingServiceAccount(string tenantId,
        OctoObjectId serviceAccountRtId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get pipelines using service account configuration '{serviceAccountRtId}'",
            exception);
    }

    internal static Exception CommonFailedGettingDataPolicies(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get data policies", exception);
    }

    internal static Exception CommonFailedGettingDataPermissionsForPolicies(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get data permissions for policies", exception);
    }

    internal static Exception CommonFailedGettingGrantingRoles(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to get granting roles for data permissions", exception);
    }

    internal static Exception CommonFailedGettingRoles(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get roles", exception);
    }

    internal static Exception CommonFailedGettingClients(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get clients", exception);
    }

    internal static Exception CommonFailedGettingApiScopes(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get API scopes", exception);
    }

    internal static Exception CommonFailedGettingPipelineRoleGrants(string tenantId, Exception exception)
    {
        return new CommunicationRepositoryException($"[{tenantId}] Failed to get pipeline role grants", exception);
    }

    internal static Exception CommonFailedSettingBlueprintGrantedRoles(string tenantId, OctoObjectId serviceAccountRtId,
        Exception exception)
    {
        return new CommunicationRepositoryException(
            $"[{tenantId}] Failed to store the blueprint-granted roles of service account '{serviceAccountRtId}'",
            exception);
    }

    #endregion
}