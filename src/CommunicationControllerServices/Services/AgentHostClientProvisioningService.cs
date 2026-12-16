using Duende.IdentityModel;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Microsoft.Extensions.Options;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>The client id and the plaintext secret of an agent host workload's host client, for one deploy only.</summary>
/// <remarks>
///     The secret lives only on the deploy request to the operator and in the release's Kubernetes Secret. It is never
///     stored on the entity, logged or put into an exception text; <see cref="ToString" /> leaves it out.
/// </remarks>
internal sealed record AgentHostClientCredentials(string ClientId, string ClientSecret)
{
    /// <inheritdoc />
    public override string ToString() => $"AgentHostClientCredentials {{ ClientId = {ClientId} }}";
}

/// <summary>
///     AB#11118: the per-workload host client of an <c>AgentHostWorkload</c> - its only identity. Created or rotated
///     on every deploy, revoked on undeploy, kept on scale.
/// </summary>
internal interface IAgentHostClientProvisioningService
{
    /// <summary>
    ///     Creates the workload's host client or gives it a new secret, and writes the client id on the entity.
    ///     Call it only after every check that can refuse the deploy: the running pod's secret is invalid afterwards.
    ///     Fails closed when the tenant has no role <c>AgentSessionReporter</c> (AI services not enabled): no client is
    ///     created or rotated then.
    /// </summary>
    /// <exception cref="AgentHostClientProvisioningException">
    ///     The role <c>AgentSessionReporter</c> is missing or the tenant's roles could not be read, or the identity
    ///     service did not answer or refused.
    /// </exception>
    Task<AgentHostClientCredentials> RotateAsync(string tenantId, OctoObjectId workloadRtId);

    /// <summary>
    ///     Revokes the workload's host client: a new secret nobody knows, no grant type, no scope, so no token can be
    ///     issued for it any more; clears the client id on the entity. The client itself is not deleted (the identity
    ///     bus has no delete command).
    /// </summary>
    /// <exception cref="AgentHostClientProvisioningException">The identity service did not answer or refused.</exception>
    Task RevokeAsync(string tenantId, OctoObjectId workloadRtId);
}

/// <summary>A host client could not be rotated or revoked. The message never carries a secret.</summary>
internal sealed class AgentHostClientProvisioningException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <inheritdoc />
/// <remarks>
///     Talks to the identity service over the distribution event hub, as the pipeline service accounts do
///     (<see cref="PipelineServiceAccountProvisioningService" />, which explains why not over REST). The identity side
///     syncs roles additively for a client outside the <c>octo-pipeline-sa-</c> prefix: a role added to this client by
///     hand would stay; this service never sends another role.
/// </remarks>
internal sealed class AgentHostClientProvisioningService(
    ICommunicationRepository communicationRepository,
    IServiceProvider serviceProvider,
    IOptions<CommunicationControllerOptions> options) : IAgentHostClientProvisioningService
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>Client id prefix; the suffix is the workload's rtId (deterministic, one client per workload).</summary>
    internal const string ClientIdPrefix = "octo-agent-host-workload-";

    /// <summary>
    ///     The only role the host client gets: it may report its sessions to the AI service's session registry. The AI
    ///     service creates the role in every tenant it serves (AgentSessionDataPolicyGuard).
    /// </summary>
    internal const string ReporterRoleName = "AgentSessionReporter";

    private static readonly TimeSpan IdentityCommandTimeout = TimeSpan.FromSeconds(30);

    internal static string ClientIdFor(OctoObjectId workloadRtId) => $"{ClientIdPrefix}{workloadRtId}";

    /// <inheritdoc />
    public async Task<AgentHostClientCredentials> RotateAsync(string tenantId, OctoObjectId workloadRtId)
    {
        var clientId = ClientIdFor(workloadRtId);
        await EnsureReporterRoleExistsAsync(tenantId, clientId);

        var secret = PipelineServiceAccountProvisioningService.GenerateSecret();

        await SendClientAsync(tenantId, clientId, $"Agent host workload {workloadRtId}", secret,
            allowedGrantTypes: [OidcConstants.GrantTypes.ClientCredentials],
            allowedScopes: [CommonConstants.OctoApiFullAccess],
            assignedRoleNames: [ReporterRoleName], action: "create or rotate");

        await communicationRepository.SetAgentHostWorkloadHostClientIdAsync(tenantId, workloadRtId, clientId);
        Logger.Info("[{TenantId}] Host client '{ClientId}' of agent host workload {WorkloadRtId} provisioned with a new secret",
            tenantId, clientId, workloadRtId);
        return new AgentHostClientCredentials(clientId, secret);
    }

    /// <inheritdoc />
    public async Task RevokeAsync(string tenantId, OctoObjectId workloadRtId)
    {
        var clientId = ClientIdFor(workloadRtId);

        // A fresh secret that is dropped at once replaces the one the pod holds; with no grant type and no scope the
        // token endpoint refuses the client whatever secret it presents. Roles: null leaves the edges alone.
        await SendClientAsync(tenantId, clientId, $"Agent host workload {workloadRtId} (revoked)",
            PipelineServiceAccountProvisioningService.GenerateSecret(),
            allowedGrantTypes: [], allowedScopes: [], assignedRoleNames: null, action: "revoke");

        await communicationRepository.SetAgentHostWorkloadHostClientIdAsync(tenantId, workloadRtId, null);
        Logger.Info("[{TenantId}] Host client '{ClientId}' of agent host workload {WorkloadRtId} revoked", tenantId,
            clientId, workloadRtId);
    }

    /// <summary>
    ///     The identity service creates a client whose role does not exist without that role and still answers
    ///     <c>Success</c>, so a host client created before <c>EnableAi</c> would run without the only role it may have
    ///     until the next deploy. The role is checked here instead, fail closed: missing or unreadable roles refuse the
    ///     deploy before any client is written. The AI service creates the role when AI services are enabled in the
    ///     tenant (AgentSessionDataPolicyGuard).
    /// </summary>
    private async Task EnsureReporterRoleExistsAsync(string tenantId, string clientId)
    {
        IReadOnlyCollection<RtEntity> roles;
        try
        {
            roles = await communicationRepository.GetRolesAsync(tenantId);
        }
        catch (Exception e)
        {
            throw new AgentHostClientProvisioningException(
                $"[{tenantId}] The roles of the tenant could not be read to check role '{ReporterRoleName}' before " +
                $"creating the host client '{clientId}': {e.GetType().Name}.", e);
        }

        if (roles.Any(IsReporterRole))
        {
            return;
        }

        throw new AgentHostClientProvisioningException(
            $"[{tenantId}] The tenant has no role '{ReporterRoleName}', the only role of the host client " +
            $"'{clientId}'. Enable AI services in the tenant first (octo-cli EnableAi), then deploy again.");
    }

    private static bool IsReporterRole(RtEntity role)
    {
        return string.Equals(role.GetAttributeStringValueOrDefault("NormalizedName"),
                   ReporterRoleName.ToUpperInvariant(), StringComparison.Ordinal) ||
               string.Equals(role.GetAttributeStringValueOrDefault("Name"), ReporterRoleName,
                   StringComparison.OrdinalIgnoreCase);
    }

    private async Task SendClientAsync(string tenantId, string clientId, string displayName, string secret,
        string[] allowedGrantTypes, string[] allowedScopes, string[]? assignedRoleNames, string action)
    {
        var request = new CreateIdentityDataCommandRequest(tenantId)
        {
            Clients = new List<DistClientDto>
            {
                new(clientId, displayName, options.Value.PublicUrl)
                {
                    // The consumer replaces grant types and scopes wholesale, so this is the complete list.
                    AllowedGrantTypes = allowedGrantTypes,
                    RequireConsent = false,
                    RedirectUris = [],
                    PostLogoutRedirectUris = [],
                    AllowedCorsOrigins = [],
                    AllowedScopes = allowedScopes,
                    AllowOfflineAccess = false,
                    ClientSecret = secret,
                    RequireClientSecret = true,
                    AssignedRoleNames = assignedRoleNames,
                    // No actor may impersonate the host client, and it impersonates nobody.
                    MayActAsClientIds = null
                }
            }
        };

        using var scope = serviceProvider.CreateScope();
        var commandClient = scope.ServiceProvider.GetRequiredService<ICommandClient<CreateIdentityDataCommandRequest>>();

        EnumCommandResponse<CreateIdentityDataResult> response;
        try
        {
            response = await commandClient.GetResponse<EnumCommandResponse<CreateIdentityDataResult>>(request,
                CancellationToken.None, IdentityCommandTimeout);
        }
        catch (Exception e)
        {
            throw new AgentHostClientProvisioningException(
                $"[{tenantId}] The identity service did not answer the request to {action} the host client " +
                $"'{clientId}': {e.GetType().Name}.", e);
        }

        switch (response.Response)
        {
            case CreateIdentityDataResult.Success:
                return;
            case CreateIdentityDataResult.SuccessIdentityDataSeedPending:
                // The client exists, only the role seed is missing: the next deploy assigns the role.
                Logger.Warn(
                    "[{TenantId}] Host client '{ClientId}' was written ({Action}), but the tenant's role seed is not in place yet; the role is assigned on the next deploy",
                    tenantId, clientId, action);
                return;
            default:
                throw new AgentHostClientProvisioningException(
                    $"[{tenantId}] The identity service refused to {action} the host client '{clientId}': " +
                    $"{response.Response}.");
        }
    }
}
