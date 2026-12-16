using Duende.IdentityModel;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.Extensions.Options;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>The client id and the plaintext secret of an agent host workload's host client, for one deploy only.</summary>
/// <remarks>
///     The plaintext secret travels on two hops: once to the identity service on the identity command bus
///     (<c>CreateIdentityDataCommandRequest</c> over RabbitMQ; identity stores only its hash), and on the deploy
///     request to the operator, which writes it into the release's Kubernetes Secret. It is never stored on the
///     entity, logged or put into an exception text; <see cref="ToString" /> leaves it out.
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

    /// <summary>
    ///     Revokes every host client of the tenant whose agent host workload no longer exists (the entity was deleted
    ///     while its client was valid; the controller has no delete hook). A client that is already revoked (no grant
    ///     type) is left alone. Best effort per client: a failed revoke is logged and retried on the next sweep.
    /// </summary>
    /// <returns>The client ids that were revoked.</returns>
    /// <exception cref="Exception">The tenant's clients could not be read.</exception>
    Task<IReadOnlyList<string>> RevokeOrphanedAsync(string tenantId);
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
        await EnsureNoAgentClientUnderTheIdAsync(tenantId, clientId);

        var secret = PipelineServiceAccountProvisioningService.GenerateSecret();

        await SendClientAsync(tenantId, clientId, $"Agent host workload {workloadRtId}", secret,
            allowedGrantTypes: [OidcConstants.GrantTypes.ClientCredentials],
            allowedScopes: [CommonConstants.OctoApiFullAccess],
            assignedRoleNames: [ReporterRoleName], action: "create or rotate");

        await WriteHostClientIdAsync(tenantId, workloadRtId, clientId, "rotated");
        Logger.Info("[{TenantId}] Host client '{ClientId}' of agent host workload {WorkloadRtId} provisioned with a new secret",
            tenantId, clientId, workloadRtId);
        return new AgentHostClientCredentials(clientId, secret);
    }

    /// <summary>
    ///     Writes the client id on the entity (null clears it). The client is already written in identity at this point,
    ///     so a failed write is reported like the other refusals: an <see cref="AgentHostClientProvisioningException" />
    ///     the deploy or undeploy turns into its own refusal - never an unwrapped repository exception.
    /// </summary>
    private async Task WriteHostClientIdAsync(string tenantId, OctoObjectId workloadRtId, string? clientId,
        string action)
    {
        try
        {
            await communicationRepository.SetAgentHostWorkloadHostClientIdAsync(tenantId, workloadRtId, clientId);
        }
        catch (Exception e)
        {
            throw new AgentHostClientProvisioningException(
                $"[{tenantId}] The host client '{ClientIdFor(workloadRtId)}' was {action} in identity, but its id " +
                $"could not be written on agent host workload {workloadRtId}: {e.GetType().Name}.", e);
        }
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

        await WriteHostClientIdAsync(tenantId, workloadRtId, null, "revoked");
        Logger.Info("[{TenantId}] Host client '{ClientId}' of agent host workload {WorkloadRtId} revoked", tenantId,
            clientId, workloadRtId);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> RevokeOrphanedAsync(string tenantId)
    {
        var clients = await communicationRepository.GetClientsByIdPrefixAsync(tenantId, ClientIdPrefix);
        var revoked = new List<string>();
        foreach (var client in clients)
        {
            var clientId = client.GetAttributeStringValueOrDefault("ClientId");
            if (clientId == null || !clientId.StartsWith(ClientIdPrefix, StringComparison.Ordinal) ||
                !OctoObjectId.TryParse(clientId[ClientIdPrefix.Length..], out var workloadRtId) ||
                !(client.GetAttributeStringValuesOrDefault("AllowedGrantTypes")?.Any() ?? false))
            {
                continue;
            }

            try
            {
                // Only a successful read is evidence: an exception (tenant reloading) skips the client. A workload
                // that is gone or archived is deleted - the default delete of GraphQL, Studio and MCP is ARCHIVE, a
                // soft delete that leaves the document in place, and the repository still returns it by rtId.
                if (IsLiveAgentHost(await communicationRepository.GetWorkloadByRtIdAsync(tenantId, workloadRtId)))
                {
                    continue;
                }

                if (IsAgentClient(client))
                {
                    // Not a host client this service wrote: identity would take the request as edges-only and answer
                    // Success without revoking anything, so it is not reported as revoked.
                    Logger.Warn(
                        "[{TenantId}] Client '{ClientId}' carries scope '{AgentScope}' and is no host client; the sweep leaves it alone",
                        tenantId, clientId, AgentTokens.AgentScope);
                    continue;
                }

                await SendClientAsync(tenantId, clientId, $"Agent host workload {workloadRtId} (revoked, deleted)",
                    PipelineServiceAccountProvisioningService.GenerateSecret(),
                    allowedGrantTypes: [], allowedScopes: [], assignedRoleNames: null, action: "revoke");
                revoked.Add(clientId);
                Logger.Warn(
                    "[{TenantId}] Host client '{ClientId}' revoked: its agent host workload {WorkloadRtId} no longer exists",
                    tenantId, clientId, workloadRtId);
            }
            catch (Exception e)
            {
                Logger.Warn(
                    "[{TenantId}] Host client '{ClientId}' of a deleted agent host workload was not revoked; the next sweep retries: {Reason}",
                    tenantId, clientId, e.Message);
            }
        }

        return revoked;
    }

    /// <summary>
    ///     A workload counts as alive only when it is an agent host and not archived. An archived entity (soft delete,
    ///     <see cref="RtState.Archived" /> or an archive time, <see cref="DeploymentSiteService.IsArchived" />) is
    ///     deleted for the host client: <c>DeploymentSiteService.DeployWorkloadAsync</c> refuses to deploy it
    ///     (WorkloadNotFound, before any provisioning), so its client must not stay valid.
    /// </summary>
    internal static bool IsLiveAgentHost(RtDeployableWorkload? workload)
    {
        return workload is RtAgentHostWorkload && !DeploymentSiteService.IsArchived(workload);
    }

    private static bool IsAgentClient(RtEntity client)
    {
        return client.GetAttributeStringValuesOrDefault("AllowedScopes")?.Contains(AgentTokens.AgentScope) ?? false;
    }

    /// <summary>
    ///     The identity service treats a request for an existing client with scope <c>octo_agent</c> as an edges-only
    ///     request: it refuses it with a warning, changes nothing and still answers <c>Success</c>. A rotation for such a
    ///     client would hand out a secret identity never stored. Refused before anything is sent, fail closed: an
    ///     unreadable client list refuses too.
    /// </summary>
    private async Task EnsureNoAgentClientUnderTheIdAsync(string tenantId, string clientId)
    {
        IReadOnlyCollection<RtEntity> clients;
        try
        {
            clients = await communicationRepository.GetClientsByIdPrefixAsync(tenantId, clientId);
        }
        catch (Exception e)
        {
            throw new AgentHostClientProvisioningException(
                $"[{tenantId}] The clients of the tenant could not be read to check the host client '{clientId}' " +
                $"before its rotation: {e.GetType().Name}.", e);
        }

        if (clients.Any(c =>
                string.Equals(c.GetAttributeStringValueOrDefault("ClientId"), clientId, StringComparison.Ordinal) &&
                IsAgentClient(c)))
        {
            throw new AgentHostClientProvisioningException(
                $"[{tenantId}] The client '{clientId}' exists with scope '{AgentTokens.AgentScope}' (an agent client), " +
                "so it is not used as a host client. Remove or rename that client, then deploy again.");
        }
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
                    // No actor may impersonate the host client, and it impersonates nobody: this service declares no
                    // MayActAs edge. Known limitation (like roles): the identity consumer only adds edges - null and an
                    // empty list both change nothing - so an edge added to the client by hand is not removed here.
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
            case CreateIdentityDataResult.SuccessIdentityDataSeedPending when assignedRoleNames is null:
                // A revoke assigns no role: the client lost its grant types and scopes, the seed does not matter.
                return;
            case CreateIdentityDataResult.SuccessIdentityDataSeedPending:
                // The client was written without its role. A host client is never handed out without the only role
                // it may have: the deploy is refused, the new secret is dropped unseen, so no pod can use the client.
                throw new AgentHostClientProvisioningException(
                    $"[{tenantId}] The identity service wrote the host client '{clientId}' without role " +
                    $"'{ReporterRoleName}' (the tenant's role seed is still pending), so it is not handed out. " +
                    "Deploy again once the identity data of the tenant is complete.");
            default:
                throw new AgentHostClientProvisioningException(
                    $"[{tenantId}] The identity service refused to {action} the host client '{clientId}': " +
                    $"{response.Response}.");
        }
    }
}
