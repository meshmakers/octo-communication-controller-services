using Meshmakers.Octo.Backend.CommunicationControllerServices.Models;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
/// The status vocabulary of the AB#5112 health aggregate — string-typed in the DTO so the
/// endpoint's JSON stays self-describing (and adding a status is not a wire-breaking enum change).
/// </summary>
internal static class ServiceAccountHealthStatus
{
    public const string Healthy = "Healthy";
    public const string Violation = "Violation";
    public const string Unknown = "Unknown";
    public const string NotApplicable = "NotApplicable";

    public const string OverallHealthy = "Healthy";
    public const string OverallUnhealthy = "Unhealthy";
    public const string OverallUnknown = "Unknown";
}

/// <inheritdoc cref="IServiceAccountHealthService" />
internal class ServiceAccountHealthService(
    ICommunicationRepository communicationRepository,
    IPipelineServiceAccountResolver serviceAccountResolver,
    IIdentityClientReader identityClientReader,
    IOptions<CommunicationControllerOptions> options,
    IWorkloadEncryptionService encryptionService,
    IWorkloadTemplateResolver? templateResolver = null)
    : IServiceAccountHealthService
{
    private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

    // Check names — the machine-readable half of every finding.
    private const string AssociationCheck = "association";
    private const string ConfigurationCheck = "configuration";
    private const string ClientCheck = "client";
    private const string SecretCheck = "secret";
    private const string RolesCheck = "roles";
    private const string DelegationCheck = "delegation";
    private const string TenantCheck = "tenant";
    private const string IssuerUriCheck = "issuerUri";
    private const string ImpersonationCheck = "impersonation";
    private const string LinkedConfigurationsCheck = "linkedConfigurations";

    /// <summary>
    /// AB#5114: what the aggregate knows about the account's impersonation actor — the adapter's
    /// own client (its default pipeline service account, the credentials AB#5072 projects into the
    /// pod). <paramref name="HasAdapterContext" /> is false only for the configuration-scoped
    /// variant of a standalone account that no pipeline links yet; <paramref name="ActorClientId" />
    /// is non-null only when an actor with a usable secret exists that is not the account itself.
    /// <paramref name="LookupFailure" /> (AB#8982) is set when the actor of a known adapter could not be
    /// looked up; the secret and impersonation checks then answer <c>Unknown</c>.
    /// </summary>
    private sealed record ImpersonationContext(bool HasAdapterContext, string? ActorClientId, string? NoActorReason,
        string? LookupFailure = null)
    {
        public static readonly ImpersonationContext NoAdapter = new(false, null, null);
    }

    /// <inheritdoc />
    public async Task<ServiceAccountHealthDto> GetAdapterHealthAsync(string tenantId, RtAdapter adapter)
    {
        var checks = new List<ServiceAccountHealthCheckDto>();

        // Same two-step lookup as the reconcile: the linked default first, then the deterministic
        // well-known name — an existing-but-unlinked entity must show up as "association missing",
        // not as a completely absent account.
        var linked = await serviceAccountResolver.GetAdapterDefaultAsync(tenantId, adapter.RtId);
        var configuration = linked ?? await communicationRepository.GetServiceAccountByWellKnownNameAsync(tenantId,
            PipelineServiceAccountProvisioningService.BuildWellKnownName(adapter.RtId));

        var adapterName = adapter.Name ?? adapter.RtId.ToString();
        checks.Add(linked != null
            ? Healthy(AssociationCheck)
            : Violation(AssociationCheck, "association-missing",
                $"Adapter '{adapterName}' ({adapter.RtId}) has no ServiceAccountConfiguration linked through its " +
                "'PipelineServiceAccount' association. Run the service-account reconcile for this adapter " +
                "(POST {tenantId}/v1/adapter/{adapterRtId}/serviceAccount/reconcile), or open the adapter in Studio."));

        if (configuration == null)
        {
            checks.Add(Violation(ConfigurationCheck, "configuration-missing",
                $"No ServiceAccountConfiguration exists for adapter '{adapterName}' ({adapter.RtId}). " +
                "The reconcile creates it with the declaration defaults."));
            checks.AddRange(NotEvaluated(ClientCheck, RolesCheck, DelegationCheck, SecretCheck, TenantCheck,
                IssuerUriCheck, ImpersonationCheck));
            return await BuildWithLinkedConfigurationsAsync(tenantId, adapter, null, checks);
        }

        checks.Add(Healthy(ConfigurationCheck));
        // The adapter variant always evaluates the adapter's DEFAULT account — which is the
        // adapter's own client itself (AB#5072), so there is never a distinct impersonation actor
        // here: the account either authenticates with its own secret or the adapter has no
        // credentials at all.
        await EvaluateConfigurationAsync(tenantId, configuration, checks,
            new ImpersonationContext(HasAdapterContext: true, ActorClientId: null,
                NoActorReason:
                "this account IS the adapter's own client (AB#5072) — it cannot impersonate itself, so a " +
                "usable secret is its only credential"));
        return await BuildWithLinkedConfigurationsAsync(tenantId, adapter, configuration, checks);
    }

    /// <summary>
    /// AB#8982: the adapter variant also reports every standalone configuration the adapter's
    /// pipelines link via <c>Uses</c> (per-pipeline overrides). Each one is evaluated like the
    /// configuration-scoped variant, with this adapter as the impersonation actor, and returned in <see cref="ServiceAccountHealthDto.LinkedConfigurations" />;
    /// the <c>linkedConfigurations</c> check rolls them up into the adapter's overall status, so a
    /// missing client or a role drift of an override no longer hides behind a healthy adapter account.
    /// A failing lookup degrades to <c>Unknown</c>, like every other check of this read-only aggregate.
    /// </summary>
    private async Task<ServiceAccountHealthDto> BuildWithLinkedConfigurationsAsync(string tenantId,
        RtAdapter adapter, RtServiceAccountConfiguration? configuration, List<ServiceAccountHealthCheckDto> checks)
    {
        IReadOnlyList<RtServiceAccountConfiguration> linked;
        try
        {
            linked = await UsesLinkedServiceAccountLookup.FindAsync(communicationRepository, tenantId, adapter.RtId);
        }
        catch (Exception e)
        {
            checks.Add(new ServiceAccountHealthCheckDto(LinkedConfigurationsCheck, ServiceAccountHealthStatus.Unknown,
                null, $"The service accounts linked by the adapter's pipelines could not be looked up: {e.Message}"));
            return Build(configuration, checks);
        }

        var linkedHealth = new List<ServiceAccountHealthDto>(linked.Count);
        foreach (var linkedConfiguration in linked)
        {
            linkedHealth.Add(await GetLinkedConfigurationHealthAsync(tenantId, adapter, linkedConfiguration));
        }

        string Names(string overall) => string.Join(", ", linkedHealth.Where(h => h.OverallStatus == overall)
            .Select(h => $"'{h.ConfigurationWellKnownName ?? h.ConfigurationRtId}'"));

        if (linkedHealth.Count == 0)
        {
            checks.Add(new ServiceAccountHealthCheckDto(LinkedConfigurationsCheck,
                ServiceAccountHealthStatus.NotApplicable, null,
                "No pipeline of this adapter links a service account of its own via 'Uses'."));
        }
        else if (linkedHealth.Any(h => h.OverallStatus == ServiceAccountHealthStatus.OverallUnhealthy))
        {
            checks.Add(Violation(LinkedConfigurationsCheck, "linked-configuration-unhealthy",
                $"Service account(s) {Names(ServiceAccountHealthStatus.OverallUnhealthy)} used by this adapter's pipelines " +
                "are unhealthy (see linkedConfigurations). The reconcile heals them " +
                "(POST {tenantId}/v1/serviceAccount/reconcile?configurationRtId=<rtId>; it also runs on tenant load, " +
                "blueprint apply and workload deploy)."));
        }
        else if (linkedHealth.Any(h => h.OverallStatus == ServiceAccountHealthStatus.OverallUnknown))
        {
            checks.Add(new ServiceAccountHealthCheckDto(LinkedConfigurationsCheck, ServiceAccountHealthStatus.Unknown,
                null,
                $"Service account(s) {Names(ServiceAccountHealthStatus.OverallUnknown)} used by this adapter's pipelines " +
                "could not be fully evaluated (see linkedConfigurations)."));
        }
        else
        {
            checks.Add(Healthy(LinkedConfigurationsCheck));
        }

        return Build(configuration, checks) with { LinkedConfigurations = linkedHealth };
    }

    /// <inheritdoc />
    public async Task<ServiceAccountHealthDto> GetConfigurationHealthAsync(string tenantId,
        RtServiceAccountConfiguration configuration)
    {
        // The caller already holds the entity, so existence is a fact — reported anyway to keep the
        // two variants' check lists congruent (minus the association, which has no meaning for a
        // standalone / per-pipeline configuration).
        var checks = new List<ServiceAccountHealthCheckDto> { Healthy(ConfigurationCheck) };
        await EvaluateConfigurationAsync(tenantId, configuration, checks,
            await ResolveImpersonationContextAsync(tenantId, configuration));
        return Build(configuration, checks);
    }

    /// <summary>
    /// AB#5114: derives the impersonation actor for the configuration-scoped variant. An
    /// adapter-owned account is the adapter's own client itself (no distinct actor, like the
    /// adapter variant); a standalone account's actors are the own clients of the adapters whose
    /// pipelines link it via <c>Uses</c> — the first one with a usable secret is reported (the
    /// aggregate names one concrete actor, the reconcile materialises the edges for all of them).
    /// Best-effort: any lookup failure degrades to "no adapter context" instead of failing the
    /// aggregate — this is a read-only diagnosis endpoint.
    /// </summary>
    private async Task<ImpersonationContext> ResolveImpersonationContextAsync(string tenantId,
        RtServiceAccountConfiguration configuration)
    {
        var targetClientId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientId));
        try
        {
            var owningAdapter = await communicationRepository.GetAdapterForServiceAccountAsync(tenantId,
                configuration.RtId);
            if (owningAdapter != null)
            {
                return new ImpersonationContext(HasAdapterContext: true, ActorClientId: null,
                    NoActorReason:
                    "this account IS the adapter's own client (AB#5072) — it cannot impersonate itself, so a " +
                    "usable secret is its only credential");
            }

            var pipelines = await communicationRepository.GetPipelinesUsingServiceAccountAsync(tenantId,
                configuration.RtId);
            var hasAdapterContext = false;
            var seenAdapterRtIds = new HashSet<OctoObjectId>();
            foreach (var pipeline in pipelines ?? [])
            {
                RtAdapter? adapter;
                try
                {
                    adapter = await communicationRepository.GetAdapterByPipelineAsync(tenantId,
                        pipeline.ToRtEntityId());
                }
                catch (CommunicationRepositoryException)
                {
                    continue; // pipeline without an Executes edge — owned by the deploy paths
                }

                if (adapter == null || !seenAdapterRtIds.Add(adapter.RtId))
                {
                    continue;
                }

                hasAdapterContext = true;
                var actorClientId = await ResolveCapableActorClientIdAsync(tenantId, adapter, targetClientId);
                if (actorClientId != null)
                {
                    return new ImpersonationContext(HasAdapterContext: true, actorClientId, null);
                }
            }

            return hasAdapterContext
                ? new ImpersonationContext(HasAdapterContext: true, ActorClientId: null,
                    NoActorReason:
                    "none of the adapters using this account has an own client with a usable secret " +
                    "(reconcile the adapters to provision their pipeline service accounts, AB#5072)")
                : ImpersonationContext.NoAdapter;
        }
        catch (Exception)
        {
            return ImpersonationContext.NoAdapter;
        }
    }

    /// <summary>
    /// The own client of <paramref name="adapter" /> when it can act as the target account: its
    /// default account has a client id other than the target's and a usable secret; otherwise <c>null</c>.
    /// </summary>
    private async Task<string?> ResolveCapableActorClientIdAsync(string tenantId, RtAdapter adapter,
        string? targetClientId)
    {
        var adapterDefault = await serviceAccountResolver.GetAdapterDefaultAsync(tenantId, adapter.RtId);
        var actorClientId = adapterDefault == null
            ? null
            : ReadAttribute(adapterDefault, nameof(RtServiceAccountConfiguration.ClientId));
        var actorSecret = adapterDefault == null
            ? null
            : ReadRawAttribute(adapterDefault, nameof(RtServiceAccountConfiguration.ClientSecret));
        return !string.IsNullOrWhiteSpace(actorClientId) && actorClientId != targetClientId &&
               encryptionService.DescribeSecret(actorSecret).IsSet
            ? actorClientId
            : null;
    }

    /// <summary>
    /// AB#8982: health of a Uses-linked account as seen from <paramref name="adapter" /> — the
    /// impersonation check evaluates THIS adapter's own client as the actor (its MayActAs edge), not
    /// the first capable adapter of the tenant, so an account shared by several adapters is judged
    /// per adapter.
    /// </summary>
    private async Task<ServiceAccountHealthDto> GetLinkedConfigurationHealthAsync(string tenantId, RtAdapter adapter,
        RtServiceAccountConfiguration configuration)
    {
        var targetClientId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientId));
        ImpersonationContext impersonation;
        try
        {
            var actorClientId = await ResolveCapableActorClientIdAsync(tenantId, adapter, targetClientId);
            impersonation = actorClientId != null
                ? new ImpersonationContext(HasAdapterContext: true, actorClientId, null)
                : new ImpersonationContext(HasAdapterContext: true, ActorClientId: null,
                    NoActorReason:
                    $"adapter '{adapter.Name ?? adapter.RtId.ToString()}' has no own client with a usable secret " +
                    "(reconcile the adapter to provision its pipeline service account, AB#5072)");
        }
        catch (Exception e)
        {
            // The adapter is known — only its actor could not be read. Unknown, never a violation. The
            // exception stays in the server log: the DTO goes back to the REST caller.
            Logger.Warn(e,
                "[{TenantId}] Health of Uses-linked service account '{WellKnownName}': the impersonation actor of adapter '{AdapterRtId}' could not be looked up",
                tenantId, configuration.RtWellKnownName, adapter.RtId);
            impersonation = new ImpersonationContext(HasAdapterContext: true, ActorClientId: null,
                NoActorReason: null,
                LookupFailure: "the impersonation actor of this adapter could not be looked up (details in the controller log)");
        }

        var checks = new List<ServiceAccountHealthCheckDto> { Healthy(ConfigurationCheck) };
        await EvaluateConfigurationAsync(tenantId, configuration, checks, impersonation);
        return Build(configuration, checks);
    }

    /// <summary>
    /// The shared core: everything both variants check about the configuration entity and its
    /// identity client. Reads the four original attributes defensively
    /// (<c>GetAttributeValueOrDefault</c>), exactly like the reconcile — the half-written entity is
    /// one of the states this aggregate exists to diagnose, and a generated mandatory-attribute
    /// getter throwing would turn the diagnosis into the disease.
    /// </summary>
    private async Task EvaluateConfigurationAsync(string tenantId, RtServiceAccountConfiguration configuration,
        List<ServiceAccountHealthCheckDto> checks, ImpersonationContext impersonation)
    {
        var clientId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientId));
        // AB#5537: raw — a string or an RtSecretValue. The check reports presence only; the value
        // is never decrypted here (DescribeSecret classifies it, KeyMissing included).
        var secret = encryptionService.DescribeSecret(
            ReadRawAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientSecret)));
        var issuerUri = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.IssuerUri));
        var configuredTenantId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.TenantId));

        // AB#5111 declaration semantics: null AssignedRoleNames = legacy account, roles unmanaged.
        var declaredRoleNames = configuration.AssignedRoleNames?.ToList();
        var allowDelegation = configuration.AllowDelegation ?? true;

        // ---- identity-backed checks: client existence, role drift, delegation grant ----
        if (string.IsNullOrWhiteSpace(clientId))
        {
            checks.Add(Violation(ClientCheck, "client-missing",
                "The configuration declares no ClientId, so no identity client can back it. " +
                "The reconcile derives and materialises one."));
            checks.AddRange(NotEvaluated(RolesCheck, DelegationCheck));
        }
        else
        {
            var lookup = await identityClientReader.GetClientAsync(tenantId, clientId!,
                includeRoles: declaredRoleNames != null);
            switch (lookup.Status)
            {
                case IdentityClientLookupStatus.NotFound:
                    checks.Add(Violation(ClientCheck, "client-missing",
                        $"Client '{clientId}' does not exist in tenant '{tenantId}'. " +
                        "Run the service-account reconcile to materialise it."));
                    // Without a client there are no role edges and no grants to compare against.
                    checks.AddRange(NotEvaluated(RolesCheck, DelegationCheck));
                    break;

                case IdentityClientLookupStatus.Unavailable:
                    var reason = lookup.UnavailableReason ?? "the identity service could not be queried";
                    checks.Add(Unknown(ClientCheck, $"Client existence could not be verified: {reason}."));
                    checks.Add(declaredRoleNames == null
                        ? RolesNotDeclared()
                        : Unknown(RolesCheck, $"Role assignment could not be verified: {reason}."));
                    checks.Add(Unknown(DelegationCheck, $"The delegation grant could not be verified: {reason}."));
                    break;

                default:
                    checks.Add(Healthy(ClientCheck));
                    checks.Add(EvaluateRoles(declaredRoleNames, lookup.AssignedRoleNames, clientId,
                        PipelineRoleGrants.PipelineRoleGrantResolver.Strings(configuration.GetAttributeValueOrDefault(
                            nameof(RtServiceAccountConfiguration.BlueprintGrantedRoleNames)))));
                    checks.Add(EvaluateDelegation(allowDelegation, lookup.Client!.AllowedGrantTypes));
                    break;
            }
        }

        // ---- local checks: secret/impersonation, tenant, issuer (AB#5115/AB#5114 semantics) ----
        var secretUsable = secret.IsSet;

        // Credential-aware secret check: an empty secret is a violation ONLY when impersonation cannot
        // stand in for it — the adapter-side dual path (AB#5114) makes a secretless account with a
        // capable actor a fully legitimate configuration. A secret that is stored but whose key id is
        // not in the key ring (decisions 2026-10-06, item 2) is always a violation: nothing can use it
        // (the adapter refuses to impersonate in its place) and the reconcile deliberately does not
        // replace it — it needs re-entry, a rotation or the missing key.
        if (secretUsable)
        {
            checks.Add(Healthy(SecretCheck));
        }
        else if (secret.KeyMissing)
        {
            checks.Add(Violation(SecretCheck, "secret-key-missing",
                $"The configuration holds a client secret encrypted with key id '{secret.KeyId}', which is not in " +
                "this environment's key ring (e.g. after a restore from another environment). It is not usable " +
                "and the reconcile does not replace it: add the key to the ring, or enter a new secret / rotate it " +
                "(POST .../serviceAccount/rotateSecret)."));
        }
        else if (impersonation.LookupFailure != null)
        {
            checks.Add(Unknown(SecretCheck,
                "The configuration holds no usable client secret, and whether an adapter client can impersonate " +
                $"the account could not be determined: {impersonation.LookupFailure}."));
        }
        else if (impersonation.ActorClientId != null)
        {
            checks.Add(Healthy(SecretCheck,
                "The configuration holds no usable client secret; the account is used via impersonation — " +
                $"adapter client '{impersonation.ActorClientId}' presents its own credentials and requests this " +
                "account's identity (AB#5114). See the impersonation check."));
        }
        else
        {
            checks.Add(Violation(SecretCheck, "secret-missing",
                "The configuration holds no usable client secret and no adapter client is available to impersonate " +
                "the account (AB#5114)" +
                (impersonation.NoActorReason == null ? "" : $" — {impersonation.NoActorReason}") +
                ". The reconcile issues a secret (an existing secret is never rotated); a compromised secret is " +
                "replaced via the rotate endpoint."));
        }

        // AB#5114: the impersonation view. Only meaningful for a secretless account; with a
        // capable actor at hand the MayActAs edge is verified through identity's actors read
        // surface (GET {tenantId}/v1/Clients/{id}/actors) — Healthy when the edge stands,
        // Violation when identity authoritatively answers without it, Unknown only when identity
        // could not be asked.
        if (secretUsable)
        {
            checks.Add(NotApplicable(ImpersonationCheck,
                "The configuration authenticates with its own client secret; impersonation is not used."));
        }
        else if (impersonation.LookupFailure != null)
        {
            checks.Add(Unknown(ImpersonationCheck,
                $"The impersonation actor could not be looked up: {impersonation.LookupFailure}."));
        }
        else if (!impersonation.HasAdapterContext)
        {
            checks.Add(NotApplicable(ImpersonationCheck,
                "No adapter context: nothing links this configuration to an adapter (no owning adapter, no " +
                "pipeline Uses edge), so the impersonating actor cannot be determined here. The adapter-scoped " +
                "health endpoint or the reconcile after linking a pipeline gives the definitive picture."));
        }
        else if (impersonation.ActorClientId != null)
        {
            checks.Add(await EvaluateImpersonationEdgeAsync(tenantId, clientId, impersonation.ActorClientId));
        }
        else
        {
            checks.Add(NotApplicable(ImpersonationCheck,
                "Impersonation is not possible: " +
                (impersonation.NoActorReason ?? "the adapter has no own client") +
                ". The secret check carries the resulting violation."));
        }

        // AB#5115: empty issuer/tenant is the canonical installation default; the historic
        // installation spellings stay healthy (the next reconcile converges them to empty).
        // AB#9776 (own issuer only): any other issuer, and any tenant other than the current one, is a
        // violation — the mesh adapter refuses such a configuration on every execution and the deploy guard
        // refuses to deploy a pipeline with it. There is no healthy foreign pairing any more.
        var issuerIsInstallation = ServiceAccountOwnIssuer.IsOwnIssuer(issuerUri, OwnIssuerNames(tenantId));

        if (string.IsNullOrWhiteSpace(configuredTenantId))
        {
            checks.Add(Healthy(TenantCheck,
                "installation default — an empty TenantId means the tenant the adapter runs for (AB#5115)."));
        }
        else if (ServiceAccountOwnIssuer.IsOwnTenant(configuredTenantId, tenantId))
        {
            checks.Add(Healthy(TenantCheck,
                "The configuration names the current tenant explicitly — the pre-AB#5115 spelling of the " +
                "installation default; the next reconcile converges it to empty."));
        }
        else
        {
            checks.Add(Violation(TenantCheck, "tenant-mismatch",
                $"The configuration points at tenant '{configuredTenantId}' instead of '{tenantId}'. A service " +
                "account acts only in the pipeline's own tenant (AB#9776): the mesh adapter refuses this " +
                "configuration and pipelines using it are not deployed. Clear the TenantId (empty = the adapter's " +
                "tenant, AB#5115)."));
        }

        if (string.IsNullOrWhiteSpace(issuerUri))
        {
            checks.Add(Healthy(IssuerUriCheck,
                "installation default — an empty IssuerUri means the adapter's own installation (AB#5115)."));
        }
        else if (issuerIsInstallation)
        {
            checks.Add(Healthy(IssuerUriCheck,
                "The configuration spells this installation explicitly (the AB#5111 " +
                $"'{PipelineServiceAccountProvisioningService.IssuerUriToken}' token or this installation's " +
                "authority URL) — still healthy; the next reconcile converges it to empty (AB#5115)."));
        }
        else
        {
            checks.Add(Violation(IssuerUriCheck, "issuer-foreign",
                $"IssuerUri '{issuerUri}' is not this installation's identity service. Service accounts are " +
                "accepted only from the own issuer (AB#9776): the mesh adapter refuses this configuration and " +
                "pipelines using it are not deployed. Clear the IssuerUri (empty = this installation, AB#5115)."));
        }
    }

    /// <summary>
    /// AB#9776: the concrete names of this installation's identity service — <c>AuthorityUrl</c> and, when a
    /// template resolver is available, what <c>{{service.authority}}</c> resolves to for the tenant (the same set
    /// the deploy guard in <see cref="AdapterService" /> uses).
    /// </summary>
    private IEnumerable<string?> OwnIssuerNames(string tenantId)
    {
        return ServiceAccountOwnIssuer.OwnNames(options.Value.AuthorityUrl, templateResolver, tenantId);
    }

    /// <summary>
    /// AB#5114: the MayActAs edge behind a secretless account, verified through identity's actors
    /// read surface (<c>GET {tenantId}/v1/Clients/{id}/actors</c>,
    /// <see cref="IIdentityClientReader.GetActorClientIdsAsync" />). Only called when a capable
    /// actor exists: Healthy when identity lists the actor, Violation
    /// (<c>impersonation-edge-missing</c>) on any authoritative answer without it — an absent edge
    /// or an absent target client both mean the identity token endpoint refuses the impersonation
    /// request — and Unknown only when identity could not be asked.
    /// </summary>
    private async Task<ServiceAccountHealthCheckDto> EvaluateImpersonationEdgeAsync(string tenantId,
        string? clientId, string actorClientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            // The client check already carries the client-missing violation; without a ClientId
            // there is no identity client the edge could point at either.
            return Violation(ImpersonationCheck, "impersonation-edge-missing",
                $"Adapter client '{actorClientId}' cannot impersonate this account: the configuration declares " +
                "no ClientId, so no identity client exists to hold a MayActAs edge. Run the service-account " +
                "reconcile to materialise the client and the edge (AB#5114).");
        }

        var lookup = await identityClientReader.GetActorClientIdsAsync(tenantId, clientId!);
        switch (lookup.Status)
        {
            case IdentityClientLookupStatus.NotFound:
                return Violation(ImpersonationCheck, "impersonation-edge-missing",
                    $"Adapter client '{actorClientId}' cannot impersonate this account: client '{clientId}' does " +
                    $"not exist in tenant '{tenantId}', so no MayActAs edge onto it can exist. Run the " +
                    "service-account reconcile to materialise the client and the edge (AB#5114).");

            case IdentityClientLookupStatus.Unavailable:
                var reason = lookup.UnavailableReason ?? "the identity service could not be queried";
                return Unknown(ImpersonationCheck,
                    $"Whether identity holds a MayActAs edge from adapter client '{actorClientId}' onto " +
                    $"'{clientId}' could not be verified: {reason}. The identity token endpoint refuses " +
                    "impersonation without the edge (AB#5114).");

            default:
                if (lookup.ActorClientIds!.Contains(actorClientId, StringComparer.Ordinal))
                {
                    return Healthy(ImpersonationCheck,
                        $"Identity holds a MayActAs edge from adapter client '{actorClientId}' onto '{clientId}' " +
                        "(AB#5114) — the adapter presents its own credentials and receives this account's identity.");
                }

                return Violation(ImpersonationCheck, "impersonation-edge-missing",
                    $"Adapter client '{actorClientId}' is the account's impersonation actor, but identity holds " +
                    $"no MayActAs edge from it onto '{clientId}' — the identity token endpoint refuses the " +
                    "impersonation request (AB#5114). Run the service-account reconcile to materialise the edge.");
        }
    }

    /// <summary>
    /// Role drift against the declaration. Only called with a Found client; a <c>null</c> actual
    /// list then means the role reads themselves failed (partial identity degradation) → Unknown.
    /// </summary>
    private static ServiceAccountHealthCheckDto EvaluateRoles(List<string>? declaredRoleNames,
        IReadOnlyList<string>? actualRoleNames, string? clientId, IReadOnlyList<string> blueprintGrantedRoleNames)
    {
        if (declaredRoleNames == null)
        {
            return RolesNotDeclared();
        }

        if (actualRoleNames == null)
        {
            return Unknown(RolesCheck,
                "The client's role assignment could not be read from the identity service.");
        }

        // AB#8563: the reconcile syncs to the declaration plus the baseline (StreamDataReader), so
        // the baseline is expected, not drift — and missing when the edge is absent.
        // AB#6550: plus the roles the last reconcile materialised because of a blueprint grant (provenance on the
        // account) - expected, not superfluous, and named with their origin.
        var expectedRoleNames = PipelineServiceAccountProvisioningService.EffectiveRoleNames(declaredRoleNames)
            .Concat(blueprintGrantedRoleNames).Distinct(StringComparer.Ordinal).ToArray();
        IReadOnlyList<string>? grantedForDto = blueprintGrantedRoleNames.Count == 0 ? null : blueprintGrantedRoleNames;

        // Ordinal on purpose: role names are exact identifiers tenant-side (the reconcile
        // materialises them verbatim), so a case-folded "match" would hide a real mismatch.
        var missing = expectedRoleNames.Except(actualRoleNames, StringComparer.Ordinal).ToList();
        // AB#8582: roles identity grants by design (FileManagement on octo-pipeline-sa-* clients) are
        // tolerated — never superfluous, and not missing either (identity grants them only when the
        // role is seeded).
        var toleratedRoleNames = PipelineServiceAccountProvisioningService.IdentityGrantedRoleNamesFor(clientId);
        var superfluous = actualRoleNames
            .Except(expectedRoleNames, StringComparer.Ordinal)
            .Except(toleratedRoleNames, StringComparer.Ordinal)
            .ToList();

        if (missing.Count == 0 && superfluous.Count == 0)
        {
            return grantedForDto == null
                ? Healthy(RolesCheck)
                : new ServiceAccountHealthCheckDto(RolesCheck, ServiceAccountHealthStatus.Healthy, null,
                    $"Roles {FormatRoles(grantedForDto)} come from a blueprint role grant (PipelineRoleGrant), see " +
                    "GET serviceAccount/roleGrants.", BlueprintGrantedRoles: grantedForDto);
        }

        return new ServiceAccountHealthCheckDto(RolesCheck, ServiceAccountHealthStatus.Violation, "roles-drift",
            "The client's roles drift from the declaration " +
            $"(missing: {FormatRoles(missing)}; superfluous: {FormatRoles(superfluous)}). " +
            (grantedForDto == null
                ? ""
                : $"Roles {FormatRoles(grantedForDto)} are expected because of a blueprint role grant. ") +
            "A reconcile by a caller holding UserManagement (or the next system-initiated one) syncs them.",
            missing, superfluous, grantedForDto);
    }

    /// <summary>
    /// The on-behalf-of grant against <c>AllowDelegation</c>. Both directions are drift: a missing
    /// grant breaks delegation (AB#5031) silently, a superfluous one keeps a capability alive the
    /// declaration revoked.
    /// </summary>
    private static ServiceAccountHealthCheckDto EvaluateDelegation(bool allowDelegation,
        IEnumerable<string>? allowedGrantTypes)
    {
        var hasGrant = allowedGrantTypes?.Contains(Constants.OnBehalfOfGrantType) ?? false;
        if (hasGrant == allowDelegation)
        {
            return Healthy(DelegationCheck);
        }

        return Violation(DelegationCheck, "delegation-drift",
            allowDelegation
                ? "The declaration allows delegation, but the identity client lacks the on-behalf-of grant — " +
                  "delegated (on-behalf-of) token requests are refused. The reconcile adds the grant."
                : "The declaration forbids delegation, but the identity client still carries the on-behalf-of " +
                  "grant. The reconcile removes it.");
    }

    private static ServiceAccountHealthCheckDto RolesNotDeclared()
    {
        return new ServiceAccountHealthCheckDto(RolesCheck, ServiceAccountHealthStatus.NotApplicable, null,
            "The configuration declares no AssignedRoleNames (pre-3.32.0 legacy account) — its role edges are " +
            "deliberately unmanaged, and blueprint role grants (PipelineRoleGrant) are not applied to it. Set the " +
            "attribute to opt into declarative role management.");
    }

    private static ServiceAccountHealthDto Build(RtServiceAccountConfiguration? configuration,
        IReadOnlyList<ServiceAccountHealthCheckDto> checks)
    {
        var overall = checks.Any(c => c.Status == ServiceAccountHealthStatus.Violation)
            ? ServiceAccountHealthStatus.OverallUnhealthy
            : checks.Any(c => c.Status == ServiceAccountHealthStatus.Unknown)
                ? ServiceAccountHealthStatus.OverallUnknown
                : ServiceAccountHealthStatus.OverallHealthy;

        return new ServiceAccountHealthDto(overall,
            configuration?.RtId.ToString(),
            configuration?.RtWellKnownName,
            configuration == null
                ? null
                : ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientId)),
            checks);
    }

    private static ServiceAccountHealthCheckDto Healthy(string check)
    {
        return new ServiceAccountHealthCheckDto(check, ServiceAccountHealthStatus.Healthy, null, null);
    }

    /// <summary>
    /// Healthy with an explanation — for the AB#5115/AB#5114 findings whose green verdict rests on
    /// a semantic ("installation default", "used via impersonation") the operator should see.
    /// </summary>
    private static ServiceAccountHealthCheckDto Healthy(string check, string message)
    {
        return new ServiceAccountHealthCheckDto(check, ServiceAccountHealthStatus.Healthy, null, message);
    }

    private static ServiceAccountHealthCheckDto NotApplicable(string check, string message)
    {
        return new ServiceAccountHealthCheckDto(check, ServiceAccountHealthStatus.NotApplicable, null, message);
    }

    private static ServiceAccountHealthCheckDto Violation(string check, string code, string message)
    {
        return new ServiceAccountHealthCheckDto(check, ServiceAccountHealthStatus.Violation, code, message);
    }

    private static ServiceAccountHealthCheckDto Unknown(string check, string message)
    {
        return new ServiceAccountHealthCheckDto(check, ServiceAccountHealthStatus.Unknown, null, message);
    }

    private static IEnumerable<ServiceAccountHealthCheckDto> NotEvaluated(params string[] checkNames)
    {
        return checkNames.Select(name => new ServiceAccountHealthCheckDto(name,
            ServiceAccountHealthStatus.NotApplicable, null,
            "Not evaluated — a prerequisite check failed."));
    }

    private static string FormatRoles(IReadOnlyList<string> roles)
    {
        return roles.Count == 0 ? "none" : string.Join(", ", roles.Select(r => $"'{r}'"));
    }

    /// <summary>Same defensive read as everywhere on the service-account path.</summary>
    private static string? ReadAttribute(RtServiceAccountConfiguration configuration, string attributeName)
    {
        return configuration.GetAttributeValueOrDefault(attributeName) as string;
    }

    private static object? ReadRawAttribute(RtServiceAccountConfiguration configuration, string attributeName)
    {
        return configuration.GetAttributeValueOrDefault(attributeName);
    }
}
