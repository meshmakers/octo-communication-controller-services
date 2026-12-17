using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;

/// <summary>
/// Manages connected operator instances and provides methods to notify them of
/// Cloud deploymentSite deploy / undeploy events.
/// </summary>
public interface IOperatorConnectionManager
{
    /// <summary>
    /// Registers an operator connection.
    /// </summary>
    void AddOperator(string connectionId);

    /// <summary>
    /// AB#10133: records the operator identity of a connection, which decides which tenant-crossing broadcasts
    /// (site deployed / undeployed, tenant pre-update) it receives. A connection without one is no operator identity.
    /// The kind is the one resolved at connect: a client removed from <c>CentralClientIds</c> keeps it until it
    /// reconnects (the edge binding list is read again on every broadcast).
    /// </summary>
    void SetOperatorIdentity(string connectionId, OperatorIdentity identity);

    /// <summary>
    /// When the latest operator registered on this pod, or <c>null</c> if none has since the process started. Anchor of the quiet period of the deployment-site offline-reconciliation grace (AB#6418): the
    /// sweep must not judge a site ownerless while operators are still registering and claiming their
    /// sites after a controller restart.
    /// </summary>
    DateTimeOffset? LastOperatorRegisteredAt { get; }

    /// <summary>
    /// Records the operator's declared <c>AutoManageDeploymentSites</c> mode for this
    /// connection. <c>true</c> = central operator (Cloud deploymentSites only),
    /// <c>false</c> = edge operator (Edge deploymentSites only), <c>null</c> = legacy
    /// operator that did not declare a mode (no enforcement). Read back by
    /// <c>OperatorHub.RegisterDeploymentSiteAsync</c> via <see cref="GetOperatorMode"/>
    /// to validate deploymentSite ownership against <c>RtDeploymentSite.Environment</c>.
    /// </summary>
    void SetOperatorMode(string connectionId, bool? autoManageDeploymentSites);

    /// <summary>
    /// Stores the workload kinds the operator on <paramref name="connectionId"/> declared with
    /// <c>DeclareSupportedWorkloadTypesAsync</c>. A connection that never declared counts as supporting
    /// <see cref="WorkloadTypeDto.Adapter"/>, <see cref="WorkloadTypeDto.Application"/> and
    /// <see cref="WorkloadTypeDto.AdapterPool"/> only.
    /// </summary>
    void SetSupportedWorkloadTypes(string connectionId, IReadOnlyCollection<WorkloadTypeDto> workloadTypes);

    /// <summary>Whether the operator on <paramref name="connectionId"/> deploys <paramref name="workloadType"/>.</summary>
    bool SupportsWorkloadType(string connectionId, WorkloadTypeDto workloadType);

    /// <summary>
    /// The refusal for a deploy of <paramref name="workloadType"/> to the deployment site: a text naming the cause
    /// when an operator owns the site and none of its owners declared the kind; <c>null</c> when an owner supports
    /// it, or when no operator owns the site yet (the deploy is queued and judged again on replay). Never an empty
    /// text: callers read an empty value as no refusal.
    /// </summary>
    string? GetWorkloadTypeRefusal(string tenantId, string deploymentSiteRtId, WorkloadTypeDto workloadType);

    /// <summary>
    /// Returns the operator's declared <c>AutoManageDeploymentSites</c> mode for this
    /// connection, or <c>null</c> if none was declared (legacy operator) or
    /// the connection is not known. <see cref="SetOperatorMode"/> for the
    /// semantics.
    /// </summary>
    bool? GetOperatorMode(string connectionId);

    /// <summary>
    /// Removes an operator connection and returns the (tenant, deploymentSiteRtId)
    /// tuples that connection had registered via
    /// <see cref="RegisterDeploymentSiteForConnection"/>. The caller is expected to
    /// flip every returned deploymentSite's <c>CommunicationState</c> to
    /// <c>Offline</c> — this happens on every operator disconnect, planned
    /// or otherwise.
    /// </summary>
    IReadOnlyCollection<(string TenantId, string DeploymentSiteRtId)> RemoveOperator(string connectionId);

    /// <summary>
    /// Records that the given operator connection now hosts the deploymentSite
    /// identified by <paramref name="deploymentSiteRtId"/>. Used by
    /// <c>OperatorHub.RegisterDeploymentSiteAsync</c> so the controller can reset
    /// the deploymentSite's state when the SignalR connection drops.
    /// </summary>
    void RegisterDeploymentSiteForConnection(string connectionId, string tenantId, string deploymentSiteRtId);

    /// <summary>
    /// Removes a single (connection, tenant, deploymentSiteRtId) tuple — called on a
    /// graceful <c>UnregisterDeploymentSiteAsync</c> while the operator keeps the
    /// connection open for other deploymentSites.
    /// </summary>
    void UnregisterDeploymentSiteForConnection(string connectionId, string tenantId, string deploymentSiteRtId);

    /// <summary>
    /// Returns all currently-deployed Cloud deploymentSites across every tenant. Used as
    /// the response to a freshly (re)connecting operator's
    /// <c>RegisterOperatorAsync</c> call so it can synchronize its desired
    /// state.
    /// </summary>
    IEnumerable<DeployedDeploymentSiteDto> GetDeployedDeploymentSites();

    /// <summary>
    /// Returns the deploymentSite RtIds that this controller has notified operators
    /// of as deployed for the given tenant. Backed by in-memory tracking
    /// that is updated whenever <c>NotifyDeploymentSiteDeployedAsync</c> or
    /// <c>NotifyDeploymentSiteUndeployedAsync</c> is invoked. The cascade in
    /// <c>PreDeleteTenant</c> reads from here instead of the tenant
    /// repository because the CK-cache for the tenant may already be torn
    /// down by the parallel <c>PreUpdatePreDeleteTenantConsumer</c>.
    /// </summary>
    IReadOnlyCollection<string> GetDeployedDeploymentSitesForTenant(string tenantId);

    /// <summary>
    /// Notifies the central operator identity that a Cloud deploymentSite was deployed. Edge identities and connections
    /// without an operator identity do not receive it (AB#10133; staged by <c>OperatorHubIdentity:Mode</c>).
    /// </summary>
    Task NotifyDeploymentSiteDeployedAsync(DeployedDeploymentSiteDto deploymentSite);

    /// <summary>
    /// Notifies the connected operators that a Cloud deploymentSite was undeployed; same recipients as
    /// <see cref="NotifyDeploymentSiteDeployedAsync" />.
    /// </summary>
    Task NotifyDeploymentSiteUndeployedAsync(string tenantId, string deploymentSiteRtId);

    /// <summary>
    /// Returns the workloads this controller has notified operators of as
    /// deployed for the given tenant. Same pattern as
    /// <see cref="GetDeployedDeploymentSitesForTenant"/> — backed by in-memory tracking
    /// driven by <c>NotifyWorkloadDeployedAsync</c> / <c>NotifyWorkloadUndeployedAsync</c>.
    /// </summary>
    IReadOnlyCollection<WorkloadUndeployedDto> GetDeployedWorkloadsForTenant(string tenantId);

    /// <summary>
    /// Notifies all connected operators that an Adapter or Application managed
    /// by a Cloud deploymentSite was deployed. Secret-flagged value overrides on
    /// <paramref name="workload"/> are expected to be decrypted by the caller
    /// (controller side) before invocation — the wire is TLS-secured.
    /// </summary>
    /// <returns>
    /// AB#11118: whether the event reached an owning operator (<see cref="WorkloadDeployNotificationOutcome.Sent"/>),
    /// waits for one (<see cref="WorkloadDeployNotificationOutcome.Queued"/>) or was dropped
    /// (<see cref="WorkloadDeployNotificationOutcome.NotSent"/>: every owner lacks the kind or every send failed).
    /// </returns>
    Task<WorkloadDeployNotificationOutcome> NotifyWorkloadDeployedAsync(WorkloadDeployedDto workload);

    /// <summary>
    /// Notifies all connected operators that an Adapter or Application should
    /// be undeployed (helm uninstall).
    /// </summary>
    Task NotifyWorkloadUndeployedAsync(WorkloadUndeployedDto workload);

    /// <summary>
    /// Notifies the operator owning the workload's deploymentSite that the workload
    /// should be scaled to the given replica count (AB#4917, on-demand
    /// lifecycle AB#4914). Same deploymentSite-scoped routing and pending-queue
    /// semantics as deploy/undeploy; does not touch the deploy tracking maps
    /// (a hibernated workload stays tracked as deployed — its helm release
    /// still exists).
    /// </summary>
    Task NotifyWorkloadScaleAsync(ScaleWorkloadDto workload);

    /// <summary>
    /// Replays workload deploy/undeploy notifications that were queued
    /// because no operator connection owned the target deploymentSite at notify time
    /// (AB#4371 — e.g. the operator's deploymentSite registration failed transiently
    /// and it re-registered later). Called by <c>OperatorHub.RegisterDeploymentSiteAsync</c>
    /// right after the (connection, tenant, deploymentSiteRtId) tuple is registered.
    /// No-op when nothing is pending. A replay that fails to send is
    /// re-queued so the next registration of the deploymentSite retries it.
    /// </summary>
    Task FlushPendingWorkloadNotificationsAsync(string connectionId, string tenantId, string deploymentSiteRtId);

    /// <summary>
    /// Server→client fanout of the tenant pre-update signal. Operators use
    /// this to let in-flight work settle before the CK-cache is unloaded.
    /// Replaces the legacy <c>IPoolHubCallbacks.PreUpdateTenantAsync</c>
    /// which was tied to the now-defunct per-deploymentSite connection. Recipients (AB#10133): the central operator
    /// identity, and an edge identity only when a site of its binding list is in the tenant.
    /// </summary>
    Task NotifyPreUpdateTenantAsync(string tenantId);

    /// <summary>
    /// Returns the SignalR connection ids of every operator that currently
    /// claims the <c>(tenantId, deploymentSiteRtId)</c> tuple via
    /// <see cref="RegisterDeploymentSiteForConnection"/>. Used by
    /// <c>DeploymentSiteService.SetCommunicationStateOfflineAsync</c> to detect that a
    /// disconnect should NOT flip the deploymentSite offline because another operator
    /// connection (e.g. a still-alive replica or the surviving end of a
    /// rolling restart with brief overlap) is still hosting it.
    /// </summary>
    IReadOnlyList<string> GetConnectionsForDeploymentSite(string tenantId, string deploymentSiteRtId);

    /// <summary>
    /// Adds <paramref name="deploymentSite"/> to the deployed-deploymentSite tracking map WITHOUT
    /// firing a SignalR notification. Used by the reverse-sync handshake
    /// (<c>OperatorHub.ReportDeployedStateAsync</c>) so a reconnecting Cloud
    /// operator can rebuild the per-tenant tracking the controller lost when
    /// the previous connection dropped — keeping <c>PreDeleteTenant</c>
    /// cascade and undeploy fan-out working after an operator restart.
    /// </summary>
    void TrackDeployedDeploymentSite(DeployedDeploymentSiteDto deploymentSite);

    /// <summary>
    /// Adds <paramref name="workload"/> to the deployed-workload tracking
    /// map WITHOUT firing a SignalR notification. Companion to
    /// <see cref="TrackDeployedDeploymentSite"/> for the workload tracking surface
    /// (<see cref="GetDeployedWorkloadsForTenant"/>).
    /// </summary>
    void TrackDeployedWorkload(WorkloadUndeployedDto workload);
}

/// <summary>AB#11118: what became of a workload-deployed event (<see cref="IOperatorConnectionManager.NotifyWorkloadDeployedAsync"/>).</summary>
public enum WorkloadDeployNotificationOutcome
{
    /// <summary>At least one operator that owns the deployment site received the event.</summary>
    Sent = 0,

    /// <summary>No operator owns the site right now; the event waits in memory and is replayed on registration.</summary>
    Queued = 1,

    /// <summary>
    /// The event was dropped: every owning operator lacks the workload kind (the owner changed since the deploy
    /// checked it) or every send failed.
    /// </summary>
    NotSent = 2
}
