using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Consumers;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Messages;
using Meshmakers.Octo.Services.Infrastructure.Blueprints;
using Microsoft.Extensions.Hosting;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Consumers;

/// <summary>
/// AB#5111 — "reconcile automatically after import/creation". The controller has no generic
/// runtime-entity change stream to subscribe to (the asset repository publishes no per-entity
/// insert/update events on the distribution event hub; the only entity-shaped broadcast,
/// <c>ComControllerAdapterUpdate</c>, is a controller-to-controller cache sync whose registration
/// is disabled in Program.cs). What DOES exist is the blueprint lifecycle broadcast: the asset
/// repository publishes <see cref="BlueprintApplied"/> after every successful blueprint apply — and
/// a blueprint apply is exactly the bulk path that creates <c>Adapter</c> /
/// <c>ServiceAccountConfiguration</c> entities behind the controller's back, between two tenant
/// loads. Subscribing here closes that window with an existing mechanism instead of inventing an
/// event bus.
///
/// <para>
/// The remaining gap, documented rather than plugged: an Adapter or ServiceAccountConfiguration
/// created <b>directly</b> through the asset repository's GraphQL/REST API (outside a blueprint) is
/// still only picked up by its workload deploy (<c>DeploymentSiteService.DeployWorkloadAsync</c>), by the
/// next tenant load (<c>DefaultConfigurationCreatorService.StartTenantAsync</c>), or by the manual
/// reconcile endpoints (AB#5111). Closing it for real needs entity-change events from the asset
/// repository — a platform feature, not something to counterfeit here with polling.
/// </para>
///
/// <para>
/// The sweep is the idempotent tenant-wide reconcile, so over-triggering is cheap (steady state is
/// a handful of reads plus one identity command per adapter) and self-applied blueprints (the
/// controller's own service-managed ones run through a different runner and publish nothing) cannot
/// loop: the reconcile writes entities through the repository, never through a blueprint.
/// </para>
///
/// <para>
/// AB#6631 — the same broadcasts also carry the second thing a blueprint does behind the controller's
/// back: it rewrites the <c>Pipeline</c> entities in place. A <c>BlueprintUpdated</c> (an update) or a
/// force re-apply replaces the definition of a pipeline that an adapter is already running, but the
/// adapter's registered triggers are only rebuilt when the controller pushes a changed configuration.
/// Nothing did, so the live <c>FromHttpRequest</c> route kept the authorization of the OLD definition
/// (<c>requiredRoles</c>, <c>allowAnonymous</c>) until someone undeployed and deployed the data flow by
/// hand. After the service accounts are in place, the consumer therefore pushes the refreshed definitions
/// of the pipelines each connected adapter already runs (<see cref="IAdapterService.RefreshDeployedPipelinesAsync"/>).
/// Both messages are handled here — <c>BlueprintApplied</c> for an install or force re-apply,
/// <c>BlueprintUpdated</c> for <c>UpdateBlueprint</c>.
/// </para>
///
/// <para>
/// AB#9578 — a blueprint that needs Communication (its CK model dependencies, as the event reports them, contain
/// <c>System.Communication</c> or <c>System.Ai</c>) has Communication enabled for its tenant by the platform, without an
/// <c>EnableCommunication</c> call. That step runs first, so the reconcile below already sees an enabled tenant, and it
/// is guarded by <see cref="IBlueprintCapabilityReconciler"/> (tenant resolved, blueprint installed in that version, no
/// dependency information = nothing; it never throws and never disables). It also runs for an event that changed no
/// entity: a re-apply of a blueprint that still needs Communication enables it again after a manual disable (logged at
/// Information like every automatic enable). A refused event holds this consumer for up to the reconciler's lookup time
/// (60 s by default) before the reconcile below runs; the wait is cancelled when the host stops.
/// </para>
///
/// <para>
/// AB#6550 — blueprint role grants (<c>PipelineRoleGrant</c>) change which roles the adapters' pipeline service
/// accounts hold. An install or update that adds a grant, an update that removes one (a delete-only update included)
/// and an uninstall (<c>BlueprintUninstalled</c>, which erases the grant and its role) therefore all run the tenant
/// sweep, which materialises the union of declaration, baseline and grants and lets identity's declarative sync remove
/// what no source names any more. No pod restart is needed.
/// </para>
/// </summary>
internal class BlueprintAppliedConsumer(
    ILogger<BlueprintAppliedConsumer> logger,
    IPipelineServiceAccountProvisioningService serviceAccountProvisioningService,
    IAdapterService adapterService,
    IBlueprintCapabilityReconciler capabilityReconciler,
    IStarterDeploymentService starterDeploymentService,
    IHostApplicationLifetime lifetime)
    : IDistributedConsumer<BlueprintApplied>, IDistributedConsumer<BlueprintUpdated>,
        IDistributedConsumer<BlueprintUninstalled>
{
    /// <summary>
    ///     AB#6550: an uninstall erased the blueprint's entities - its role grants and roles among them. The sweep takes
    ///     the granted roles away again; deployed pipelines are refreshed like after a delete-only update.
    /// </summary>
    public async Task ConsumeAsync(IDistributedContext<BlueprintUninstalled> context)
    {
        var message = context.Message;
        if (string.IsNullOrWhiteSpace(message.TenantId))
        {
            return;
        }

        await ReconcileAsync(message.TenantId, message.BlueprintId, entitiesAdded: 0, entitiesUpdated: 0,
            entitiesDeleted: 1);
    }

    public async Task ConsumeAsync(IDistributedContext<BlueprintApplied> context)
    {
        var message = context.Message;
        var request = BlueprintCapabilityRequest.From(message);
        var outcome = await EnableCommunicationIfNeededAsync(request);
        await ReconcileAsync(message.TenantId, message.BlueprintId, message.EntitiesAdded,
            message.EntitiesUpdated, message.EntitiesDeleted);
        await DeployStarterDefaultsIfNeededAsync(request, outcome);
    }

    public async Task ConsumeAsync(IDistributedContext<BlueprintUpdated> context)
    {
        var message = context.Message;
        await EnableCommunicationIfNeededAsync(BlueprintCapabilityRequest.From(message));
        await ReconcileAsync(message.TenantId, message.BlueprintId, message.EntitiesAdded,
            message.EntitiesUpdated, message.EntitiesDeleted);
    }

    private async Task<BlueprintCapabilityOutcome?> EnableCommunicationIfNeededAsync(BlueprintCapabilityRequest request)
    {
        try
        {
            return await capabilityReconciler.ReconcileAsync(request, BlueprintCapability.Communication,
                lifetime.ApplicationStopping);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // The broadcast event is not delivered again: Communication stays off until the next blueprint operation
            // or EnableCommunication.
            logger.LogWarning(
                "Enabling Communication after blueprint '{BlueprintId}' on tenant '{TenantId}' was stopped by the host shutdown; Communication stays off for the tenant until the blueprint is applied again or EnableCommunication is run",
                request.BlueprintId, request.TenantId);
            return null;
        }
        catch (Exception e)
        {
            // The reconciler does not throw; a broadcast consumer must never fault the bus over one tenant anyway.
            logger.LogError(e,
                "Enabling Communication after blueprint '{BlueprintId}' on tenant '{TenantId}' failed",
                request.BlueprintId, request.TenantId);
            return null;
        }
    }

    /// <summary>
    ///     AB#8452 — deploys the default site and Mesh Adapter of a fresh tenant, so a tenant created with a starter
    ///     blueprint can validate and run pipelines at once. Only for a blueprint install (<c>BlueprintApplied</c>, never
    ///     an update), only when THIS event made the platform enable Communication (outcome
    ///     <see cref="BlueprintCapabilityOutcome.Enabled" />: Communication was off, so the tenant had no deployed site),
    ///     and only when the blueprint needs System.Ai. A tenant that had Communication already is never touched, and
    ///     nothing is ever undeployed. Runs after the service-account reconcile so the adapter deploys with its
    ///     credentials.
    /// </summary>
    private async Task DeployStarterDefaultsIfNeededAsync(BlueprintCapabilityRequest request,
        BlueprintCapabilityOutcome? communicationOutcome)
    {
        if (communicationOutcome != BlueprintCapabilityOutcome.Enabled ||
            string.IsNullOrWhiteSpace(request.TenantId) ||
            !BlueprintCapabilityRequirements.IsRequired(BlueprintCapability.Ai, request.CkModelDependencies))
        {
            return;
        }

        try
        {
            await starterDeploymentService.DeployDefaultsAsync(request.TenantId, request.BlueprintId,
                request.CorrelationId);
        }
        catch (Exception e)
        {
            // The service does not throw; a broadcast consumer must never fault the bus over one tenant anyway.
            logger.LogError(e,
                "Deploying the default site and adapter after blueprint '{BlueprintId}' on tenant '{TenantId}' failed",
                request.BlueprintId, request.TenantId);
        }
    }

    private async Task ReconcileAsync(string tenantId, string blueprintId, int entitiesAdded, int entitiesUpdated,
        int entitiesDeleted)
    {
        // A blueprint that touched nothing cannot have created an adapter or a service account, nor
        // changed or removed a pipeline definition. A delete-only update still matters: a removed
        // pipeline must stop answering on the adapter (AB#6631).
        if (entitiesAdded == 0 && entitiesUpdated == 0 && entitiesDeleted == 0)
        {
            return;
        }

        logger.LogDebug(
            "Blueprint '{BlueprintId}' applied to tenant '{TenantId}' ({EntitiesAdded} added, {EntitiesUpdated} updated, {EntitiesDeleted} deleted) — reconciling pipeline service accounts and deployed pipelines",
            blueprintId, tenantId, entitiesAdded, entitiesUpdated, entitiesDeleted);

        // AB#6550: a delete cannot have created an adapter or a service account, but it can have removed a blueprint
        // role grant (or its role) whose role the accounts still hold - so every change runs the sweep.
        {
            try
            {
                // EnsureTenantProvisionedAsync is contractually non-throwing and per-adapter isolated;
                // it also tolerates tenants where Communication is not enabled (the adapter lookup
                // fails and is reported, not thrown). The belt-and-braces catch mirrors
                // DefaultConfigurationCreatorService.EnsurePipelineServiceAccountsAsync — a broadcast
                // consumer must never fault the bus over one tenant.
                var report = await serviceAccountProvisioningService.EnsureTenantProvisionedAsync(tenantId);

                if (report.HasChanges)
                {
                    logger.LogInformation(
                        "Pipeline service accounts reconciled after blueprint '{BlueprintId}' on tenant '{TenantId}': {Provisioned} provisioned, {Repaired} repaired",
                        blueprintId, tenantId, report.Provisioned, report.Repaired);
                }
            }
            catch (Exception e)
            {
                logger.LogError(e,
                    "Pipeline service account reconcile after blueprint '{BlueprintId}' on tenant '{TenantId}' failed; the next tenant load retries",
                    blueprintId, tenantId);
            }
        }

        // Separate try: a failed service-account sweep must not keep a changed route authorization from
        // reaching the adapter (AB#6631).
        try
        {
            var adapters = await adapterService.RefreshDeployedPipelinesAsync(tenantId);
            if (adapters > 0)
            {
                logger.LogInformation(
                    "Blueprint '{BlueprintId}' changed pipeline definitions on tenant '{TenantId}'; refreshed configuration pushed to {AdapterCount} adapter(s)",
                    blueprintId, tenantId, adapters);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Refreshing the deployed pipelines after blueprint '{BlueprintId}' on tenant '{TenantId}' failed; a redeploy of the data flow applies the new definitions",
                blueprintId, tenantId);
        }
    }
}
