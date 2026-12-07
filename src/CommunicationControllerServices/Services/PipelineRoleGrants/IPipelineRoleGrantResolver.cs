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
    ///     <see cref="PipelineRoleGrantPlan.Empty" />; any read that fails (grants, roles, policies, installations, the
    ///     seed of an installed blueprint that declares a grant) gives <see cref="PipelineRoleGrantPlan.Unreadable" />, on
    ///     which the reconcile changes no role at all (fail closed).
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<PipelineRoleGrantPlan> ResolveAsync(string tenantId, CancellationToken cancellationToken = default);
}
