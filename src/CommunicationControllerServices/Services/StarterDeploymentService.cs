using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     AB#8452 — what <see cref="IStarterDeploymentService.DeployDefaultsAsync" /> did.
/// </summary>
internal enum StarterDeploymentOutcome
{
    /// <summary>The default site and its adapter were deployed (or the deploy of the adapter was queued).</summary>
    Deployed,

    /// <summary>Neither the site nor the adapter is Undeployed (deployed, pending, disabled or failed); nothing was changed.</summary>
    NothingToDeploy,

    /// <summary>
    ///     The tenant does not have the shape of a fresh tenant (<see cref="StarterDeploymentService.IsFreshWorkloadSet" />);
    ///     nothing was changed.
    /// </summary>
    NotFreshTenantShape,

    /// <summary>A deploy call failed; the cause is logged, the blueprint install is not affected.</summary>
    Failed
}

/// <summary>
///     AB#8452 — deploys the default Cloud deployment site of a fresh tenant and then its default Mesh Adapter, so a
///     tenant created with a starter blueprint can validate and run pipelines without a manual deploy.
/// </summary>
/// <remarks>
///     <para>
///         The caller decides WHEN (only right after the platform itself enabled Communication for a blueprint that
///         needs System.Ai, see <c>BlueprintAppliedConsumer</c>); this service decides WHAT and never undeploys
///         anything. It acts only on the shape a fresh tenant has after <c>EnableCommunication</c>: exactly one Cloud
///         deployment site with exactly one adapter and, since AB#10273, any number of Undeployed Applications seeded by
///         a platform blueprint (the data app of System.Ai.Starter 1.3.0); those Applications are never deployed here.
///         A site or adapter that is deployed (or pending) already is left
///         alone, so a repeated call is idempotent. Every deploy it starts is written to the tenant's event log and the
///         service log. Cost: one adapter pod per tenant on the central cluster.
///     </para>
/// </remarks>
internal interface IStarterDeploymentService
{
    /// <summary>
    ///     Deploys the default site and adapter of <paramref name="tenantId" /> when the tenant has the fresh shape.
    ///     Never throws (except for cancellation of the host); failures are logged and reported as
    ///     <see cref="StarterDeploymentOutcome.Failed" />.
    /// </summary>
    Task<StarterDeploymentOutcome> DeployDefaultsAsync(string tenantId, string? blueprintId, Guid correlationId);
}

/// <inheritdoc />
internal sealed class StarterDeploymentService(
    ICommunicationRepository communicationRepository,
    IDeploymentSiteService deploymentSiteService,
    ICommunicationEventService eventService,
    ILogger<StarterDeploymentService> logger) : IStarterDeploymentService
{
    /// <inheritdoc />
    public async Task<StarterDeploymentOutcome> DeployDefaultsAsync(string tenantId, string? blueprintId,
        Guid correlationId)
    {
        try
        {
            var sites = await communicationRepository.GetDeploymentSitesAsync(tenantId);
            if (sites.Count != 1 || sites.First().Environment != RtEnvironmentEnum.Cloud)
            {
                logger.LogWarning(
                    "Default site and adapter of tenant '{TenantId}' are not deployed after blueprint '{BlueprintId}' (correlation {CorrelationId}): the tenant has {SiteCount} deployment site(s), expected exactly one Cloud site; deploy them by hand",
                    tenantId, blueprintId, correlationId, sites.Count);
                return StarterDeploymentOutcome.NotFreshTenantShape;
            }

            var site = sites.First();
            var workloads = await communicationRepository.GetWorkloadsForDeploymentSiteAsync(tenantId, site.RtId);
            if (!IsFreshWorkloadSet(workloads))
            {
                logger.LogWarning(
                    "Default site and adapter of tenant '{TenantId}' are not deployed after blueprint '{BlueprintId}' (correlation {CorrelationId}): site '{SiteName}' hosts {WorkloadCount} workload(s), expected exactly one adapter and otherwise only undeployed applications seeded by a platform blueprint; deploy them by hand",
                    tenantId, blueprintId, correlationId, site.Name, workloads.Count);
                return StarterDeploymentOutcome.NotFreshTenantShape;
            }

            var adapter = workloads.OfType<RtAdapter>().Single();
            var deployedSomething = false;

            if (site.DeploymentState == RtDeploymentStateEnum.Undeployed)
            {
                await deploymentSiteService.DeployDeploymentSiteAsync(tenantId, site.RtId);
                deployedSomething = true;
                logger.LogInformation(
                    "Deployment site '{SiteName}' ({SiteRtId}) of tenant '{TenantId}' deployed by the platform: blueprint '{BlueprintId}' needs System.Ai and Communication was just enabled for it (correlation {CorrelationId})",
                    site.Name, site.RtId, tenantId, blueprintId, correlationId);
            }

            if (adapter.DeploymentState == RtDeploymentStateEnum.Undeployed)
            {
                // The operator may not have registered the site yet; the controller queues the deploy notification
                // until it does (OperatorConnectionManager), so no wait is needed here.
                await deploymentSiteService.DeployWorkloadAsync(tenantId, adapter.RtId);
                deployedSomething = true;
                logger.LogInformation(
                    "Adapter '{AdapterName}' ({AdapterRtId}) of tenant '{TenantId}' deployed by the platform: blueprint '{BlueprintId}' needs System.Ai and Communication was just enabled for it (correlation {CorrelationId})",
                    adapter.Name, adapter.RtId, tenantId, blueprintId, correlationId);
            }

            if (!deployedSomething)
            {
                return StarterDeploymentOutcome.NothingToDeploy;
            }

            await eventService.StoreInformationEventAsync(tenantId,
                $"Deployment site '{site.Name}' and adapter '{adapter.Name}' deployed by the platform because blueprint '{blueprintId}' needs AI (one adapter pod for this tenant).");
            return StarterDeploymentOutcome.Deployed;
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Default site and adapter of tenant '{TenantId}' could not be deployed after blueprint '{BlueprintId}' (correlation {CorrelationId}): {Cause}. The blueprint stays installed; deploy them by hand (DeployDeploymentSite, then DeployWorkload)",
                tenantId, blueprintId, correlationId, e.Message);
            return StarterDeploymentOutcome.Failed;
        }
    }

    /// <summary>The prefix of the platform's own blueprints (System.Ai.Starter, System.Communication.Release, ...).</summary>
    internal const string PlatformBlueprintPrefix = "System.";

    /// <summary>The blueprint bookkeeping attribute naming the blueprint that seeded an entity.</summary>
    internal const string BlueprintSourceAttribute = "RtBlueprintSource";

    /// <summary>
    ///     AB#8452, AB#10273: the workloads of the only Cloud site of a fresh tenant: exactly one Adapter, and every other
    ///     workload an Application that is Undeployed and was seeded by a platform blueprint (its
    ///     <see cref="BlueprintSourceAttribute" /> starts with <see cref="PlatformBlueprintPrefix" />; a user import never
    ///     sets it, AB#6392). Such an Application (the data app of System.Ai.Starter 1.3.0) stays Undeployed; a tenant-made
    ///     or deployed Application, a second adapter or any other workload means the tenant is not fresh.
    /// </summary>
    internal static bool IsFreshWorkloadSet(IReadOnlyCollection<RtDeployableWorkload> workloads) =>
        workloads.OfType<RtAdapter>().Count() == 1 &&
        workloads.Where(w => w is not RtAdapter).All(IsSeededIdleApplication);

    /// <summary>An Undeployed Application seeded by a platform blueprint (see <see cref="IsFreshWorkloadSet" />).</summary>
    internal static bool IsSeededIdleApplication(RtDeployableWorkload workload) =>
        workload is RtApplication { DeploymentState: RtDeploymentStateEnum.Undeployed } &&
        workload.GetAttributeValueOrDefault(BlueprintSourceAttribute)?.ToString() is { } source &&
        source.StartsWith(PlatformBlueprintPrefix, StringComparison.Ordinal);
}
