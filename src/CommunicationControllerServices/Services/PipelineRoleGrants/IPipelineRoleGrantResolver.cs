namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;

/// <summary>
///     AB#6550: reads the blueprint role grants of a tenant (<c>System.Communication/PipelineRoleGrant</c>) together with
///     everything needed to judge them - installed blueprints and their seeds, roles, data policies, permissions and
///     adapters - and returns the plan of <see cref="PipelineRoleGrantEvaluator" />.
/// </summary>
internal interface IPipelineRoleGrantResolver
{
    /// <summary>
    ///     Resolves the plan of a tenant. Never throws: a tenant without grants gets
    ///     <see cref="PipelineRoleGrantPlan.Empty" />; a read of grants, roles, policies or installations that fails gives
    ///     <see cref="PipelineRoleGrantPlan.Unreadable" />, on which the reconcile changes no role at all. The seed of an
    ///     installed blueprint is read only for enabled grants; one that cannot be read makes those grants
    ///     <c>SeedUnreadable</c> (nothing granted, their roles held), so it never grants and never blocks a revoke.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<PipelineRoleGrantPlan> ResolveAsync(string tenantId, CancellationToken cancellationToken = default);
}
