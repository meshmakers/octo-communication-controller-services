using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Duende.IdentityModel;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Meshmakers.Octo.Services.Notifications.Generated.System.Notification.v2;
using Microsoft.Extensions.Options;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <inheritdoc cref="IPipelineServiceAccountProvisioningService" />
/// <remarks>
/// 🔴 The identity command client is resolved <b>per call from a fresh scope</b>, exactly like
/// <see cref="CommunicationEventService" /> resolves <c>IEventRepository</c>. Constructor-injecting
/// it fails DI validation: <c>ICommandClient&lt;T&gt;</c> is a <b>scoped</b> service of the event hub (it wrapped
/// MassTransit's <c>IRequestClient&lt;T&gt;</c> before AB#11755), and this service is a singleton consumed
/// by the singleton <c>DeploymentSiteService</c>.
/// </remarks>
internal class PipelineServiceAccountProvisioningService(
    ICommunicationRepository communicationRepository,
    IPipelineServiceAccountResolver serviceAccountResolver,
    IServiceProvider serviceProvider,
    ICommunicationEventService eventService,
    IOptions<CommunicationControllerOptions> options,
    IWorkloadEncryptionService encryptionService,
    TimeProvider? timeProvider = null,
    IWorkloadTemplateResolver? templateResolver = null,
    IPipelineRoleGrantResolver? roleGrantResolver = null)
    : IPipelineServiceAccountProvisioningService
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>
    /// Entropy of a generated client secret. 384 bits, well past anything brute-forceable, and it
    /// base64url-encodes to exactly 64 characters with no padding to strip.
    /// </summary>
    internal const int SecretByteLength = 48;

    /// <summary>
    /// The AB#5111 deploy-time token (<c>IWorkloadTemplateResolver</c>, <c>{{service.NAME}}</c>
    /// family) — the canonical <c>IssuerUri</c> default between 3.32.0 and AB#5115. Since AB#5115
    /// the canonical spelling of "this installation" is an <b>empty</b> <c>IssuerUri</c> (the
    /// adapter resolves it against its own authority configuration), the reconcile converges
    /// entities still carrying the token to empty, and the token survives only as a legacy value:
    /// the projection (<c>AdapterService.ResolveServiceAccountIssuerUri</c>) still resolves it for
    /// entities the sweep has not reached yet, and the health aggregate still counts it healthy.
    /// </summary>
    internal const string IssuerUriToken = "{{service.authority}}";

    /// <summary>
    /// AB#5111: the declaration default for <c>AssignedRoleNames</c> on a freshly created service
    /// account — exactly the role AB#5027 hard-coded, so a new account behaves like every account
    /// before it. See <see cref="SendIdentityClientAsync" /> for why it is this role.
    /// </summary>
    internal static readonly string[] DefaultAssignedRoleNames = [CommonConstants.CommunicationManagementRole];

    /// <summary>
    /// AB#8563: roles every <b>declarative</b> pipeline service account holds on top of its
    /// declaration. The asset repository gates stream-data reads on <c>StreamDataReader</c>,
    /// <c>StreamDataWriter</c> or <c>StreamDataAdmin</c> (AB#8559, <c>StreamDataReadAuthorization:RoleEnforcement</c>);
    /// pipelines that read archives (EC allocation, billing, simulation) run as this account, so
    /// under <c>Enforce</c> an account with only the declared default would be refused with
    /// <c>StreamDataReadRoleRequired</c>. The baseline is added when the declaration is
    /// materialised (<see cref="EffectiveRoleNames" />) and is <b>not</b> persisted into
    /// <c>AssignedRoleNames</c>: the declaration stays what the operator wrote, existing accounts
    /// pick the role up on their next system-initiated reconcile without a data migration, and
    /// a declaration can extend the baseline but not drop it.
    /// </summary>
    internal static readonly string[] BaselineRoleNames = [CommonConstants.StreamDataReaderRole];

    /// <summary>
    /// AB#8563: the role set a declarative account is synced to — the declared roles (order kept)
    /// followed by every <see cref="BaselineRoleNames">baseline role</see> the declaration does not
    /// already name. Ordinal, like the identity-side declaration and the health check.
    /// </summary>
    internal static string[] EffectiveRoleNames(IEnumerable<string> declaredRoleNames)
    {
        return declaredRoleNames.Concat(BaselineRoleNames).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// AB#6457 / AB#6467: client-id prefix of the pipeline service accounts (<see cref="BuildClientId" />).
    /// The identity side keys two behaviours on it: the declarative role sync (AB#5111) and the
    /// <see cref="IdentityGrantedRoleNames">identity-granted roles</see>.
    /// </summary>
    internal const string ClientIdPrefix = "octo-pipeline-sa-";

    /// <summary>
    /// AB#8582: roles the <b>identity service</b> grants by design to every client with the
    /// <see cref="ClientIdPrefix" />, independent of the declaration — today <c>FileManagement</c>
    /// (AB#6467: <c>CreateIdentityDataCommandRequestConsumer</c> adds the edge on every identity-data
    /// command and treats it as implicitly declared, <c>PipelineServiceAccountFileRoleGrant</c> adds it
    /// at every tenant setup; see <c>docs/persistence.md</c> "FileManagement for the pipeline service
    /// accounts" in octo-identity-services). The controller neither sends nor removes these roles.
    /// Unlike the <see cref="BaselineRoleNames">baseline</see> they are <b>tolerated, not required</b>:
    /// identity grants <c>FileManagement</c> only when the role is seeded (System.Files installed), so
    /// an account without it is not drift. Keep this list in sync with the identity side.
    /// </summary>
    internal static readonly string[] IdentityGrantedRoleNames = [CommonConstants.FileManagementRole];

    /// <summary>
    /// AB#8582: the <see cref="IdentityGrantedRoleNames" /> a client with this id holds — all of them
    /// for a prefixed client, none for a custom client id outside the prefix (identity does not grant
    /// them there, so such a role on it stays unexpected). A missing id counts as prefixed: the
    /// reconcile derives it with <see cref="BuildClientId" />.
    /// </summary>
    internal static IReadOnlyList<string> IdentityGrantedRoleNamesFor(string? clientId)
    {
        return string.IsNullOrWhiteSpace(clientId) || clientId.StartsWith(ClientIdPrefix, StringComparison.Ordinal)
            ? IdentityGrantedRoleNames
            : [];
    }

    /// <summary>
    /// Recognises the <c>{{service.authority}}</c> token, case-insensitively and tolerant of the
    /// same inner whitespace <c>WorkloadTemplateResolver.PlaceholderPattern</c> accepts — the check
    /// must never be stricter than the resolver, or a value the projection resolves fine would be
    /// "repaired" on every sweep.
    /// </summary>
    private static readonly Regex IssuerUriTokenPattern = new(
        @"^\s*\{\{\s*service\.authority\s*\}\}\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// Bounds how long one adapter's identity round trip may take. Deliberately a plain
    /// <c>GetResponse</c> with a timeout instead of <c>GetResponseWithRetry</c> (5 × 30 s): this runs
    /// on the tenant-start path, and a retry storm against an identity service that is still coming
    /// up would serialise into the cold start. The startup sweep therefore stays single-shot.
    /// AB#8145: a failure because identity does not answer (timeout, no route) is no longer left to
    /// "the next tenant load" — after a release there is none. The adapter is remembered and
    /// retried in the background (<see cref="RetryPendingAsync" />, driven by
    /// <c>PipelineServiceAccountProvisioningRetryBackgroundService</c>) with a doubling backoff
    /// (<see cref="CommunicationControllerOptions.PipelineServiceAccountRetryInitialDelaySeconds" /> up to
    /// <see cref="CommunicationControllerOptions.PipelineServiceAccountRetryMaxDelayMinutes" />) until it
    /// succeeds, the adapter is gone, identity refuses, or the attempt budget is spent.
    /// </summary>
    private static readonly TimeSpan IdentityCommandTimeout = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// AB#8145: adapters whose provisioning failed because identity was unreachable. Process-local
    /// on purpose — a restarted controller runs the startup sweep again.
    /// </summary>
    private readonly ConcurrentDictionary<(string TenantId, OctoObjectId AdapterRtId), PendingRetry> _pendingRetries =
        new();

    private sealed record PendingRetry(RtAdapter Adapter, int Attempts, DateTimeOffset NextAttemptAt);

    /// <inheritdoc />
    public int PendingRetryCount => _pendingRetries.Count;

    /// <summary>AB#8982: serialises the automatic reconcile per standalone account (process-local).</summary>
    private readonly ConcurrentDictionary<(string TenantId, OctoObjectId ConfigurationRtId), SemaphoreSlim>
        _linkedReconcileGuards = new();

    /// <summary>
    /// AB#8982: whether a standalone account names another installation or tenant (<see cref="ConvergeIssuerUri" />,
    /// <see cref="ConvergeTenantId" />: a value they return verbatim is foreign). AB#9776 (own issuer only): such an
    /// account is not usable — the mesh adapter refuses it, the deploy guard does not deploy a pipeline with it and
    /// the health reports it — so the automatic reconcile leaves it alone rather than creating a client for it.
    /// </summary>
    private bool TargetsForeignIdentity(string tenantId, RtServiceAccountConfiguration configuration)
    {
        var issuerUri = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.IssuerUri));
        var targetTenantId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.TenantId));
        return ConvergeIssuerUri(issuerUri, OwnIssuerNames(tenantId)) != null ||
               ConvergeTenantId(targetTenantId, tenantId) != null;
    }

    /// <summary>
    /// AB#9776: this installation's identity service names — the same set the deploy guard and the health use
    /// (<see cref="ServiceAccountOwnIssuer.OwnNames" />).
    /// </summary>
    private List<string?> OwnIssuerNames(string tenantId)
    {
        return ServiceAccountOwnIssuer.OwnNames(options.Value.AuthorityUrl, templateResolver, tenantId).ToList();
    }

    /// <summary>
    /// Delay before attempt number <paramref name="attempt" /> (1-based): initial delay doubled per
    /// attempt, capped at the configured maximum.
    /// </summary>
    internal TimeSpan GetRetryDelay(int attempt)
    {
        var initial = TimeSpan.FromSeconds(Math.Max(1, options.Value.PipelineServiceAccountRetryInitialDelaySeconds));
        var max = TimeSpan.FromMinutes(Math.Max(1, options.Value.PipelineServiceAccountRetryMaxDelayMinutes));
        var factor = Math.Pow(2, Math.Min(Math.Max(attempt - 1, 0), 20));
        var delay = TimeSpan.FromTicks((long)Math.Min(initial.Ticks * factor, max.Ticks));
        return delay > max ? max : delay;
    }

    /// <inheritdoc />
    public async Task<int> RetryPendingAsync(CancellationToken cancellationToken)
    {
        var retried = 0;
        foreach (var (key, pending) in _pendingRetries.ToArray())
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (pending.NextAttemptAt > _timeProvider.GetUtcNow())
            {
                continue;
            }

            retried++;
            try
            {
                var current = await FindAdapterAsync(key.TenantId, key.AdapterRtId);
                if (current == null)
                {
                    _pendingRetries.TryRemove(key, out _);
                    Logger.Info(
                        "[{TenantId}] Stopped retrying the pipeline service account of adapter '{AdapterName}' ({AdapterRtId}): the adapter or tenant no longer exists",
                        key.TenantId, pending.Adapter.Name, key.AdapterRtId);
                    continue;
                }

                // Provisions, reschedules on another transient failure and clears the entry on success
                // or permanent refusal — the same path the startup sweep takes.
                await EnsureAdapterProvisionedAsync(key.TenantId, current);
            }
            catch (Exception e)
            {
                // Adapter lookup failed (tenant being unloaded): count it as a failed attempt.
                Logger.Warn(e,
                    "[{TenantId}] Retry of the pipeline service account of adapter '{AdapterName}' ({AdapterRtId}) could not look up the adapter",
                    key.TenantId, pending.Adapter.Name, key.AdapterRtId);
                ScheduleRetry(key.TenantId, pending.Adapter, e.Message);
            }
        }

        return retried;
    }

    private async Task<RtAdapter?> FindAdapterAsync(string tenantId, OctoObjectId adapterRtId)
    {
        var adapters = await communicationRepository.GetAdaptersAsync(tenantId);
        return adapters.FirstOrDefault(a => a.RtId == adapterRtId);
    }

    private void ScheduleRetry(string tenantId, RtAdapter adapter, string reason)
    {
        var key = (tenantId, adapter.RtId);
        var attempts = _pendingRetries.TryGetValue(key, out var existing) ? existing.Attempts + 1 : 1;
        var name = adapter.Name ?? adapter.RtId.ToString();

        if (attempts > Math.Max(1, options.Value.PipelineServiceAccountRetryMaxAttempts))
        {
            _pendingRetries.TryRemove(key, out _);
            Logger.Warn(
                "[{TenantId}] Giving up background provisioning of the pipeline service account of adapter '{AdapterName}' ({AdapterRtId}) after {Attempts} attempts; the next tenant load (clearCache) retries",
                tenantId, name, adapter.RtId, attempts - 1);
            return;
        }

        var nextAttemptAt = _timeProvider.GetUtcNow() + GetRetryDelay(attempts);
        _pendingRetries[key] = new PendingRetry(adapter, attempts, nextAttemptAt);
        Logger.Warn(
            "[{TenantId}] Pipeline service account of adapter '{AdapterName}' ({AdapterRtId}) is not provisioned yet (attempt {Attempts}): {Reason}. Next retry at {NextAttemptAt:O}",
            tenantId, name, adapter.RtId, attempts, reason, nextAttemptAt);
    }

    private async Task NoteRecoveredAsync(string tenantId, RtAdapter adapter)
    {
        if (!_pendingRetries.TryRemove((tenantId, adapter.RtId), out var pending))
        {
            return;
        }

        var name = adapter.Name ?? adapter.RtId.ToString();
        Logger.Info(
            "[{TenantId}] Pipeline service account of adapter '{AdapterName}' ({AdapterRtId}) was provisioned by a background retry after {Attempts} failed attempt(s)",
            tenantId, name, adapter.RtId, pending.Attempts);
        try
        {
            await eventService.StoreInformationEventAsync(tenantId,
                $"The pipeline service account of adapter '{name}' was provisioned by a background retry after {pending.Attempts} failed attempt(s); deploying its pipelines is possible again.",
                adapter.ToRtEntityId());
        }
        catch (Exception eventException)
        {
            Logger.Warn(eventException, "[{TenantId}] Could not store the service-account recovery event", tenantId);
        }
    }

    /// <inheritdoc />
    public async Task<PipelineServiceAccountProvisioningReport> EnsureTenantProvisionedAsync(string tenantId)
    {
        IReadOnlyCollection<RtAdapter> adapters;
        try
        {
            adapters = await communicationRepository.GetAdaptersAsync(tenantId);
        }
        catch (Exception e)
        {
            // A tenant whose CK cache is being unloaded concurrently (tenant update / disable) is the
            // common case here. Report it; the next tenant load sweeps again.
            Logger.Warn(e, "[{TenantId}] Pipeline service account backfill skipped: adapter lookup failed", tenantId);
            return new PipelineServiceAccountProvisioningReport(0, 0, 0,
                [$"Adapter lookup failed: {e.Message}"]);
        }

        var provisioned = 0;
        var repaired = 0;
        var alreadyProvisioned = 0;
        var failures = new List<string>();

        // AB#6550: the blueprint role grants are judged once per sweep, for every adapter of it.
        var grantPlan = await ResolveGrantPlanAsync(tenantId);
        await ReportGrantPlanAsync(tenantId, grantPlan);

        foreach (var adapter in adapters)
        {
            // Per-adapter isolation: one adapter whose provisioning fails must not stop the others,
            // exactly like DefaultConfigurationInitializationService isolates one tenant from the rest.
            var outcome = await EnsureAdapterProvisionedCoreAsync(tenantId, adapter, grantPlan);
            switch (outcome)
            {
                case PipelineServiceAccountProvisioningOutcome.Provisioned:
                    provisioned++;
                    break;
                case PipelineServiceAccountProvisioningOutcome.Repaired:
                    repaired++;
                    break;
                case PipelineServiceAccountProvisioningOutcome.AlreadyProvisioned:
                    alreadyProvisioned++;
                    break;
                default:
                    failures.Add(
                        $"Adapter '{adapter.Name ?? adapter.RtId.ToString()}' ({adapter.RtId}) has no pipeline service account.");
                    break;
            }
        }

        // AB#6550 (O3): the account of an adapter that was removed loses the roles a blueprint grant gave it. Works
        // from the provenance alone (no grant, no seed), so an unreadable grant plan does not hold it back.
        await RevokeGrantsOfRemovedAdaptersAsync(tenantId, adapters);

        // AB#8982: after the adapters, so their own clients exist as the impersonation actors the
        // standalone accounts declare (MayActAs). A blueprint ships these accounts without a client
        // id; until this ran, DeployDataFlow refused their pipelines.
        var linked = await EnsureLinkedConfigurationsProvisionedAsync(tenantId);

        return new PipelineServiceAccountProvisioningReport(provisioned + linked.Provisioned,
            repaired + linked.Repaired, alreadyProvisioned + linked.AlreadyProvisioned,
            [.. failures, .. linked.Failures]);
    }

    /// <inheritdoc />
    public async Task<PipelineServiceAccountProvisioningReport> EnsureLinkedConfigurationsProvisionedAsync(
        string tenantId, RtAdapter? adapter = null)
    {
        IReadOnlyList<RtServiceAccountConfiguration> configurations;
        try
        {
            configurations = await UsesLinkedServiceAccountLookup.FindAsync(communicationRepository, tenantId,
                adapter?.RtId);
        }
        catch (Exception e)
        {
            Logger.Warn(e,
                "[{TenantId}] Reconcile of the Uses-linked service accounts skipped: configuration lookup failed",
                tenantId);
            return new PipelineServiceAccountProvisioningReport(0, 0, 0,
                [$"Lookup of the Uses-linked service accounts failed: {e.Message}"]);
        }

        var provisioned = 0;
        var repaired = 0;
        var alreadyProvisioned = 0;
        var failures = new List<string>();
        foreach (var listed in configurations)
        {
            var name = listed.RtWellKnownName ?? listed.RtId.ToString();
            // AB#8982: one pass per account at a time in this process (blueprint consumer, tenant load
            // and workload deploy can overlap), and the account re-read under the guard, so a pass that
            // waited reuses the secret the previous one saved instead of issuing a second one. Across
            // controller instances the next pass heals a lost race: it re-sends the stored secret.
            var guard = _linkedReconcileGuards.GetOrAdd((tenantId, listed.RtId), _ => new SemaphoreSlim(1, 1));
            await guard.WaitAsync();
            try
            {
                var configuration =
                    await communicationRepository.GetServiceAccountByRtIdAsync(tenantId, listed.RtId);
                if (configuration == null)
                {
                    continue; // deleted meanwhile
                }

                if (TargetsForeignIdentity(tenantId, configuration))
                {
                    // A foreign issuer or tenant is refused at run time, deploy and health (AB#9776); its
                    // client is not ours to create. The health reports it, the manual endpoint stays available.
                    Logger.Info(
                        "[{TenantId}] Uses-linked service account '{WellKnownName}' targets a foreign identity (IssuerUri/TenantId); not reconciled automatically",
                        tenantId, name);
                    continue;
                }

                var result = await ReconcileConfigurationCoreAsync(tenantId, configuration,
                    ServiceAccountReconcileContext.System, keepIdentitySecretWhileImpersonating: true);
                switch (result.Outcome)
                {
                    case PipelineServiceAccountProvisioningOutcome.Provisioned:
                        provisioned++;
                        break;
                    case PipelineServiceAccountProvisioningOutcome.Repaired:
                        repaired++;
                        break;
                    case PipelineServiceAccountProvisioningOutcome.AlreadyProvisioned:
                        alreadyProvisioned++;
                        break;
                    default:
                        failures.Add($"Service account '{name}' ({listed.RtId}) was not reconciled.");
                        break;
                }
            }
            catch (Exception e)
            {
                // Per-configuration isolation, like the adapter sweep: one broken account must not stop
                // the others, and the caller (tenant start, blueprint consumer, workload deploy) never fails.
                Logger.Error(e,
                    "[{TenantId}] Failed to reconcile the Uses-linked pipeline service account '{WellKnownName}' ({ConfigurationRtId})",
                    tenantId, name, listed.RtId);
                failures.Add($"Service account '{name}' ({listed.RtId}) could not be reconciled: {e.Message}");
                try
                {
                    await eventService.StoreErrorEventAsync(tenantId,
                        $"Could not reconcile the pipeline service account '{name}' (AB#8982): {e.Message}. " +
                        "Until its identity client exists, deploying the data flows whose pipelines use it is refused. " +
                        "The next tenant load, blueprint apply or workload deploy retries; to retry now, call " +
                        $"POST {{tenantId}}/v1/serviceAccount/reconcile?configurationRtId={listed.RtId}.",
                        listed.ToRtEntityId());
                }
                catch (Exception eventException)
                {
                    Logger.Warn(eventException,
                        "[{TenantId}] Could not store the service-account reconcile error event", tenantId);
                }
            }
            finally
            {
                guard.Release();
            }
        }

        return new PipelineServiceAccountProvisioningReport(provisioned, repaired, alreadyProvisioned, failures);
    }

    /// <inheritdoc />
    public Task<PipelineServiceAccountProvisioningOutcome> EnsureAdapterProvisionedAsync(string tenantId,
        RtAdapter adapter)
    {
        return EnsureAdapterProvisionedCoreAsync(tenantId, adapter, grantPlan: null);
    }

    /// <summary>
    /// <see cref="EnsureAdapterProvisionedAsync" /> with the AB#6550 grant plan of a tenant sweep (<c>null</c> = resolve
    /// it for this adapter).
    /// </summary>
    private async Task<PipelineServiceAccountProvisioningOutcome> EnsureAdapterProvisionedCoreAsync(string tenantId,
        RtAdapter adapter, PipelineRoleGrantPlan? grantPlan)
    {
        try
        {
            var result = await ReconcileAdapterCoreAsync(tenantId, adapter, ServiceAccountReconcileContext.System,
                grantPlan);
            await NoteRecoveredAsync(tenantId, adapter);
            return result.Outcome;
        }
        catch (Exception e)
        {
            var transient = e is IdentityUnavailableException;
            if (transient)
            {
                ScheduleRetry(tenantId, adapter, e.Message);
            }
            else
            {
                // A permanent refusal (or any non-transport error) is not retried in a loop.
                _pendingRetries.TryRemove((tenantId, adapter.RtId), out _);
            }

            // Never throws: the caller is a startup path, and the deploy guard already refuses the
            // pipelines of an unprovisioned adapter with an actionable message. Loud (Error log +
            // persistent tenant event) rather than fatal — an operator must be able to see WHY a
            // tenant's pipelines started refusing to deploy without reading pod logs.
            Logger.Error(e,
                "[{TenantId}] Failed to provision the pipeline service account of adapter '{AdapterName}' ({AdapterRtId})",
                tenantId, adapter.Name, adapter.RtId);

            try
            {
                await eventService.StoreErrorEventAsync(tenantId,
                    $"Could not provision the pipeline service account of adapter '{adapter.Name ?? adapter.RtId.ToString()}' (AB#5027): {e.Message}. " +
                    "Until it exists, deploying any pipeline of this adapter is refused. " +
                    (transient
                        ? "The controller retries in the background with backoff (AB#8145) and records an event once it succeeds; "
                        : "The next tenant load retries automatically; ") +
                    "to retry now, re-run the tenant setup (PUT {systemTenant}/v1/tenants/clearCache?childTenantId=<tenant> on the asset repository).");
            }
            catch (Exception eventException)
            {
                Logger.Warn(eventException, "[{TenantId}] Could not store the service-account provisioning error event",
                    tenantId);
            }

            return PipelineServiceAccountProvisioningOutcome.Failed;
        }
    }

    /// <inheritdoc />
    public Task<ServiceAccountReconcileResult> ReconcileAdapterAsync(string tenantId, RtAdapter adapter,
        ServiceAccountReconcileContext context)
    {
        return ReconcileAdapterCoreAsync(tenantId, adapter, context, grantPlan: null);
    }

    /// <summary>
    /// <see cref="ReconcileAdapterAsync" /> with the AB#6550 grant plan of a tenant sweep; <c>null</c> resolves the plan
    /// when the account is declarative and the pass may materialise roles.
    /// </summary>
    private async Task<ServiceAccountReconcileResult> ReconcileAdapterCoreAsync(string tenantId, RtAdapter adapter,
        ServiceAccountReconcileContext context, PipelineRoleGrantPlan? grantPlan)
    {
        var wellKnownName = BuildWellKnownName(adapter.RtId);
        var clientId = BuildClientId(adapter.RtId);

        var linked = await serviceAccountResolver.GetAdapterDefaultAsync(tenantId, adapter.RtId);

        // The entity may exist while the edge does not — a half-applied earlier run, or an operator
        // who unlinked it. Look it up by its deterministic well-known name so we adopt our own
        // earlier work instead of creating a second credential entity next to it.
        var existing = linked ?? await communicationRepository
            .GetServiceAccountByWellKnownNameAsync(tenantId, wellKnownName);

        var result = await ReconcileCoreAsync(tenantId, existing, linked != null, wellKnownName, clientId,
            BuildAdapterClientDisplayName(adapter), context,
            // AB#5114: no MayActAs list on the adapter path. The adapter's own OAuth client IS this
            // account's client (AB#5072 projects exactly these credentials into the adapter's Helm
            // values), so the only edge this path could declare is actor == target — a client
            // impersonating itself, which authorizes nothing the client cannot already do. The
            // meaningful edges (adapter-own client → per-pipeline override client) are materialised
            // by the standalone branch of ReconcileConfigurationAsync.
            mayActAsClientIds: null, impersonationCapable: false,
            (entity, isNewEntity) => communicationRepository.SavePipelineServiceAccountAsync(tenantId,
                adapter.ToRtEntityId(), entity, isNewEntity),
            // AB#6550: only an adapter's own account takes blueprint role grants.
            grantTarget: new RoleGrantTarget(adapter, grantPlan));

        if (result.Outcome != PipelineServiceAccountProvisioningOutcome.AlreadyProvisioned)
        {
            Logger.Info(
                "[{TenantId}] Pipeline service account '{WellKnownName}' (client '{ClientId}') is linked to adapter '{AdapterName}' ({AdapterRtId})",
                tenantId, wellKnownName, clientId, adapter.Name, adapter.RtId);
        }

        return result;
    }

    /// <inheritdoc />
    public Task<ServiceAccountReconcileResult> ReconcileConfigurationAsync(string tenantId,
        RtServiceAccountConfiguration configuration, ServiceAccountReconcileContext context)
    {
        return ReconcileConfigurationCoreAsync(tenantId, configuration, context,
            keepIdentitySecretWhileImpersonating: false);
    }

    /// <summary>
    /// <see cref="ReconcileConfigurationAsync" /> with the AB#8982 switch for the automatic paths.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="configuration">The account to reconcile.</param>
    /// <param name="context">Who triggered the pass and whether roles may be materialised.</param>
    /// <param name="keepIdentitySecretWhileImpersonating">
    ///     <c>true</c> on the automatic paths: an account on impersonation (no stored secret) gets
    ///     no secret on the wire, so identity keeps the one it has; so does any account without a stored
    ///     secret that already declares a ClientId or whose impersonation actors could not be looked up.
    ///     Between an impersonation switch
    ///     and its explicit invalidation (<see cref="InvalidateSwitchedSecretAsync" />) running
    ///     pipelines still present the old secret; a background pass must not end that early.
    /// </param>
    private async Task<ServiceAccountReconcileResult> ReconcileConfigurationCoreAsync(string tenantId,
        RtServiceAccountConfiguration configuration, ServiceAccountReconcileContext context,
        bool keepIdentitySecretWhileImpersonating)
    {
        // A configuration owned by an adapter reconciles through the adapter path: the adapter's
        // rtId defines the deterministic well-known name / client id, so both entry points can
        // never produce diverging names for the same account.
        var owningAdapter = await communicationRepository.GetAdapterForServiceAccountAsync(tenantId,
            configuration.RtId);
        if (owningAdapter != null)
        {
            return await ReconcileAdapterAsync(tenantId, owningAdapter, context);
        }

        // Standalone (e.g. a per-pipeline override linked only via Uses): the configuration's own
        // identifiers win; the deterministic fallbacks key on the configuration's rtId — same
        // format as the adapter-bound names, and rtIds are unique across entities. A custom
        // ClientId outside the octo-pipeline-sa- prefix is honoured, but note that the identity
        // side only applies declarative role *removal* to prefixed clients (see
        // CreateIdentityDataCommandRequestConsumer) — a custom-named client syncs additively.
        var wellKnownName = configuration.RtWellKnownName ?? BuildWellKnownName(configuration.RtId);
        var existingClientId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientId));
        var clientId = string.IsNullOrWhiteSpace(existingClientId)
            ? BuildClientId(configuration.RtId)
            : existingClientId!;

        // AB#5114: the actor clients that may impersonate this account — the OWN clients (AB#5072)
        // of every adapter whose pipelines link this configuration via Uses. When none can be
        // resolved (nothing links the configuration yet, or the adapters have no provisioned own
        // account), null goes onto the wire — the identity side changes no edges — and the next
        // reconcile pass after the linkage exists materialises them.
        var (mayActAsClientIds, actorLookupFailed) = await ResolveImpersonationActorClientIdsAsync(tenantId,
            configuration.RtId, wellKnownName, clientId);

        // AB#5537: whether impersonation may STAND IN for a missing secret is judged strictly —
        // every adapter running a pipeline of the account must hold a usable own secret (the same
        // check the impersonation switch uses). The lenient actor list above only decides which
        // edges to declare; a single incapable adapter means the account needs a real secret.
        bool? capability = mayActAsClientIds is { Count: > 0 }
            ? await IsImpersonationCapableAsync(tenantId, configuration.RtId, wellKnownName, clientId)
            : false;
        var impersonationCapable = capability == true;
        // AB#8982: whether a lookup failed, so the verdict above is not authoritative.
        var impersonationVerdictUnknown = actorLookupFailed || capability == null;

        var result = await ReconcileCoreAsync(tenantId, configuration, isLinked: true, wellKnownName, clientId,
            BuildStandaloneClientDisplayName(wellKnownName), context, mayActAsClientIds, impersonationCapable,
            (entity, _) => communicationRepository.UpdateServiceAccountAsync(tenantId, entity),
            keepIdentitySecretWhileImpersonating, impersonationVerdictUnknown);

        if (result.Outcome != PipelineServiceAccountProvisioningOutcome.AlreadyProvisioned)
        {
            Logger.Info(
                "[{TenantId}] Standalone pipeline service account '{WellKnownName}' (client '{ClientId}') was reconciled",
                tenantId, wellKnownName, clientId);
        }

        return result;
    }

    /// <summary>
    /// The shared reconcile core (AB#5027 provisioning, generalised by AB#5111): converge the
    /// identity client onto the declaration, then converge the configuration entity — in that
    /// order, so a failed entity write leaves a client the next pass adopts rather than an entity
    /// whose client does not exist.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="existing">The current configuration entity, or <c>null</c> when none exists yet.</param>
    /// <param name="isLinked">
    ///     Adapter-bound: whether the <c>PipelineServiceAccount</c> edge currently points at
    ///     <paramref name="existing" /> (false forces a repairing save that restores it).
    ///     Standalone configurations pass <c>true</c> — there is no edge to repair.
    /// </param>
    /// <param name="wellKnownName">The deterministic <c>RtWellKnownName</c> of the account.</param>
    /// <param name="clientId">The identity client id the declaration materialises into.</param>
    /// <param name="clientDisplayName">Human-readable client name for the identity side.</param>
    /// <param name="context">Who triggered the pass and whether roles may be materialised.</param>
    /// <param name="mayActAsClientIds">
    ///     AB#5114: actor client ids that may impersonate this account, materialised identity-side
    ///     as additive <c>MayActAs</c> edges. <c>null</c> = no edge changes (the adapter path, and
    ///     standalone accounts whose using adapters could not be resolved).
    /// </param>
    /// <param name="impersonationCapable">
    ///     AB#5537: every adapter using the account holds a usable own secret (strict check, see
    ///     <see cref="AnalyseImpersonationActorsAsync" />). Only then may a missing secret stand in
    ///     for impersonation; otherwise a fresh secret is issued. Always <c>false</c> on the adapter path.
    /// </param>
    /// <param name="saveAsync">Writes the (new or repaired) entity; receives <c>isNewEntity</c>.</param>
    /// <param name="keepIdentitySecretWhileImpersonating">
    ///     AB#8982: an account without a stored secret that is on impersonation, whose impersonation
    ///     verdict is unknown, or that already declares a ClientId gets no secret on the wire — identity
    ///     keeps the one it has — instead of a throwaway or fresh value; see
    ///     <see cref="ReconcileConfigurationCoreAsync" />.
    /// </param>
    /// <param name="impersonationVerdictUnknown">
    ///     AB#8982: an actor lookup failed this pass, so <paramref name="impersonationCapable" /> is not
    ///     authoritative.
    /// </param>
    /// <param name="grantTarget">
    ///     AB#6550: the adapter whose own account this is, with the grant plan of a sweep (or none, then it is
    ///     resolved here). <c>null</c> for a standalone account: blueprint role grants never reach it.
    /// </param>
    private async Task<ServiceAccountReconcileResult> ReconcileCoreAsync(string tenantId,
        RtServiceAccountConfiguration? existing, bool isLinked, string wellKnownName, string clientId,
        string clientDisplayName, ServiceAccountReconcileContext context, IList<string>? mayActAsClientIds,
        bool impersonationCapable, Func<RtServiceAccountConfiguration, bool, Task> saveAsync,
        bool keepIdentitySecretWhileImpersonating = false, bool impersonationVerdictUnknown = false,
        RoleGrantTarget? grantTarget = null)
    {
        // Read through GetAttributeValueOrDefault, never through the generated properties — kept
        // even though 3.33.0 made IssuerUri/ClientSecret/TenantId optional (their getters no
        // longer throw): ClientId is still mandatory, and the defensive read documents that a
        // half-written entity is exactly what this method exists to repair. The two declaration
        // attributes are optional and read through their (OrDefault-based) generated properties
        // below.
        // AB#5537: the stored secret is revealed — it is re-sent to identity below. A secret that
        // cannot be decrypted (key ring missing on this pod, unknown key id — KeyMissing, e.g. after a
        // restore from another environment —, tampered value) aborts the pass BEFORE anything is
        // written, with an error log: treating it as "no secret" would rotate a live credential (or
        // one that becomes readable once its key is added) as a side effect of a configuration
        // problem (decisions 2026-10-06, item 2). Re-entry or the rotate endpoint resolves it.
        var existingSecret = RevealClientSecret(tenantId, existing);
        var existingClientId = ReadAttribute(existing, nameof(RtServiceAccountConfiguration.ClientId));
        var existingIssuerUri = ReadAttribute(existing, nameof(RtServiceAccountConfiguration.IssuerUri));
        var existingTenantId = ReadAttribute(existing, nameof(RtServiceAccountConfiguration.TenantId));

        // AB#5115: IssuerUri and TenantId are no longer part of "complete" — empty is the
        // canonical value ("the adapter's own installation / the tenant the adapter runs for"),
        // and a concrete foreign value is a deliberate author choice. What still makes an entity
        // incomplete: no usable secret (unless impersonation stands in, see below), no client id,
        // no well-known name.
        //
        // AB#5114/AB#5537: an account without a usable secret (unset, or a legacy clear-text seed
        // placeholder that the migration has not converted yet) is complete when
        // impersonation can stand in: a standalone account whose using adapters' own clients may
        // act as it (mayActAsClientIds non-empty) AND every one of which holds a usable own secret
        // (impersonationCapable — the strict check of the impersonation switch). Issuing a secret
        // for it would silently undo a deliberate switch to impersonation (decision 7). The adapter path passes no actors, so
        // an adapter's own account always gets a real secret — it is the pod's identity.
        var secretUsable = IsSecretUsable(existingSecret);
        var impersonating = !secretUsable && impersonationCapable && mayActAsClientIds is { Count: > 0 };
        var isComplete = existing != null &&
                         (secretUsable || impersonating) &&
                         !string.IsNullOrWhiteSpace(existingClientId) &&
                         // The projection keys GlobalConfiguration on RtWellKnownName and throws on
                         // null — an unnamed entity is unusable and gets the deterministic name.
                         !string.IsNullOrWhiteSpace(existing.RtWellKnownName);

        // AB#5115 convergence: the two historic spellings of "this installation" — the AB#5111
        // token and the concrete pre-AB#5111 authority URL — become empty; likewise a TenantId
        // naming the tenant the entity already lives in. Anything else is a deliberate foreign
        // target and is preserved verbatim (needsConvergence stays false for it).
        // ConvergeX returns either null ("empty" — converged or already empty) or the existing
        // value verbatim (foreign target, preserved), so "this pass must write" is exactly "the
        // result is null while the entity still carries a value".
        var issuerUriToPersist = ConvergeIssuerUri(existingIssuerUri, OwnIssuerNames(tenantId));
        var tenantIdToPersist = ConvergeTenantId(existingTenantId, tenantId);
        var needsConvergence =
            (issuerUriToPersist == null && !string.IsNullOrWhiteSpace(existingIssuerUri)) ||
            (tenantIdToPersist == null && !string.IsNullOrWhiteSpace(existingTenantId));

        var isNewEntity = existing == null;

        // AB#5111 declaration. An absent AssignedRoleNames attribute selects LEGACY mode: the
        // identity client's roles are left completely untouched (null below), because a pre-3.32.0
        // account may carry role edges granted by hand or by a blueprint — the documented
        // delegation setup — and a declarative sync would silently remove them on the next tenant
        // load. Declarative role management is opted into by setting the attribute; a freshly
        // created account is declarative from birth (defaults persisted below).
        var declaredRoleNames = existing?.AssignedRoleNames;
        var allowDelegation = existing?.AllowDelegation ?? true;

        string[]? rolesToMaterialize = null;
        var roleChangesSkipped = false;
        // AB#6550: the roles the blueprint grants give this account in this pass; null = grants do not apply (standalone
        // or legacy account, a pass that changes no role, a grant plan that could not be read).
        IReadOnlyList<string>? grantedRoles = null;
        PipelineRoleGrantPlan? appliedPlan = null;
        if (declaredRoleNames != null || isNewEntity)
        {
            // AB#8563: the declaration plus the baseline (StreamDataReader) — added, never replacing
            // a declared role.
            var declared = EffectiveRoleNames(declaredRoleNames ?? (IEnumerable<string>)DefaultAssignedRoleNames);
            if (context.MaterializeRoles)
            {
                rolesToMaterialize = declared;
                if (grantTarget != null)
                {
                    // AB#9776 / invariant 3: an account that names another installation or tenant is not a target.
                    var foreignIdentity = issuerUriToPersist != null || tenantIdToPersist != null;
                    var plan = foreignIdentity
                        ? PipelineRoleGrantPlan.Empty
                        : grantTarget.Plan ?? await ResolveGrantPlanAsync(tenantId, reportUnreadable: true);
                    if (!plan.IsReadable)
                    {
                        // Invariant 5, fail closed both ways: no role goes onto the wire this pass - nothing is added
                        // and nothing is removed, the blueprint-granted roles the account holds stay as they are.
                        rolesToMaterialize = null;
                        Logger.Warn(
                            "[{TenantId}] Reconcile of pipeline service account '{WellKnownName}' (client '{ClientId}') changed no role: the blueprint role grants could not be read",
                            tenantId, wellKnownName, clientId);
                    }
                    else
                    {
                        grantedRoles = GrantedRolesWithHeld(plan, grantTarget.Adapter.RtId.ToString(), existing);
                        appliedPlan = plan;
                        rolesToMaterialize = declared.Concat(grantedRoles).Distinct(StringComparer.Ordinal).ToArray();
                    }
                }
            }
            else
            {
                // The security gate (AB#5111): a user-initiated reconcile may only materialise
                // roles its caller could have granted directly. The client itself is still
                // created/converged — a service account without its declared roles is degraded,
                // not dangerous; materialised roles the caller could not grant would be.
                roleChangesSkipped = true;
                Logger.Warn(
                    "[{TenantId}] Reconcile of pipeline service account '{WellKnownName}' (client '{ClientId}') skipped the declared role assignment: the calling user lacks the '{Role}' role. The client was converged without role changes; a caller with the role (or the next system-initiated reconcile) materialises them.",
                    tenantId, wellKnownName, clientId, CommonConstants.UserManagementRole);
                try
                {
                    await eventService.StoreWarningEventAsync(tenantId,
                        $"Reconcile of pipeline service account '{wellKnownName}' (client '{clientId}') skipped the declared roles " +
                        $"(source: {context.Source}): the caller lacks the '{CommonConstants.UserManagementRole}' role. " +
                        "The next system-initiated reconcile (tenant start, workload deploy) materialises the declaration.");
                }
                catch (Exception eventException)
                {
                    Logger.Warn(eventException,
                        "[{TenantId}] Could not store the role-materialisation warning event", tenantId);
                }
            }
        }

        // 🔴 The secret never leaves this method except through the two sanctioned sinks (the bus
        // command to the identity service, and the tenant-scoped configuration entity). It is not
        // logged at any level, not truncated, and not carried in any exception message.
        //
        // Re-sending the SAME plaintext is what makes a second run a no-op: the identity service
        // hashes it to the same value, so nothing rotates — while still healing a client that was
        // deleted underneath us. A fresh secret is generated ONLY when none exists (AB#5111
        // tightened this: AB#5027 also re-issued when some OTHER attribute was missing, which
        // rotated a live credential as a side effect of an unrelated repair).
        //
        // On the impersonation path the identity client still requires a secret, so it receives a
        // fresh throwaway value that is never stored anywhere: nothing can authenticate with it,
        // and any secret the account carried before stops working. AB#8982: the automatic paths
        // send none instead — identity then keeps its current secret (or creates the client without
        // one), so a background pass cannot invalidate the old secret of a switch that is still
        // waiting for its data flows to be redeployed; that stays the switch's explicit step (d).
        // Decision on PR #110 (Odin, 2026-11-15): a background pass never re-keys an account that
        // already declares a ClientId — a pending switch is not persisted, so "client waiting for its
        // invalidation" cannot be told apart from "client never created", and cutting a running
        // credential short is the worse failure. Fresh secrets for such accounts come only from the
        // manual reconcile or the rotate endpoint. The same holds when the impersonation verdict is
        // unknown (an actor lookup failed). Only an account without a ClientId (the blueprint shape:
        // no client can exist yet) gets a fresh stored secret here when it cannot impersonate.
        var keepIdentitySecret = keepIdentitySecretWhileImpersonating && !secretUsable &&
                                 (impersonating || impersonationVerdictUnknown ||
                                  !string.IsNullOrWhiteSpace(existingClientId));
        var secret = secretUsable
            ? existingSecret!
            : keepIdentitySecret
                ? null
                : GenerateSecret();
        if (keepIdentitySecret && !impersonating)
        {
            Logger.Warn(
                "[{TenantId}] Pipeline service account '{WellKnownName}' (client '{ClientId}') has no stored secret and cannot be used via impersonation (or its actors could not be verified); the automatic reconcile kept the identity client's secret. Run the manual reconcile or the secret rotation to issue a new one.",
                tenantId, wellKnownName, clientId);
        }

        await SendIdentityClientAsync(tenantId, clientDisplayName, clientId, secret, rolesToMaterialize,
            allowDelegation, mayActAsClientIds);

        if (isComplete && isLinked && existingClientId == clientId && !needsConvergence)
        {
            // Healthy and current: entity complete, linked to its owner, and its issuer/tenant are
            // either empty (the AB#5115 installation default) or a deliberate foreign target.
            // Leave it completely untouched - apart from the AB#6550 grant provenance (runtime state).
            if (grantedRoles != null)
            {
                await RecordGrantProvenanceAsync(tenantId, existing!, existing!.RtId, clientId, grantTarget!.Adapter,
                    grantedRoles, appliedPlan!);
            }

            return new ServiceAccountReconcileResult(PipelineServiceAccountProvisioningOutcome.AlreadyProvisioned,
                clientId, wellKnownName, roleChangesSkipped);
        }

        var entity = BuildServiceAccount(existing?.RtId, wellKnownName, clientId, impersonating ? null : secret,
            // AB#5115: a new entity is born with issuer and tenant EMPTY (the adapter's own
            // installation and tenant); a repaired entity carries the converged values — empty for
            // the installation spellings, verbatim for a deliberate foreign target.
            issuerUriToPersist, tenantIdToPersist,
            // A new entity is declarative from birth (the AB#5111 defaults); a repaired legacy
            // entity keeps its declaration state as-is — repairs must not flip it into
            // declarative mode behind the operator's back.
            isNewEntity ? new AttributeStringValueList(DefaultAssignedRoleNames.ToList()) : declaredRoleNames,
            isNewEntity ? true : existing!.AllowDelegation);

        await saveAsync(entity, isNewEntity);

        if (grantedRoles != null)
        {
            await RecordGrantProvenanceAsync(tenantId, existing, entity.RtId, clientId, grantTarget!.Adapter,
                grantedRoles, appliedPlan!);
        }

        return new ServiceAccountReconcileResult(
            isNewEntity
                ? PipelineServiceAccountProvisioningOutcome.Provisioned
                : PipelineServiceAccountProvisioningOutcome.Repaired,
            clientId, wellKnownName, roleChangesSkipped);
    }

    /// <summary>AB#6550: the adapter whose own account a reconcile converges, with the grant plan of a sweep.</summary>
    private sealed record RoleGrantTarget(RtAdapter Adapter, PipelineRoleGrantPlan? Plan);

    /// <summary>
    /// AB#6550: the grant plan of the tenant. Without a resolver (unit tests of the reconcile alone) no grant exists.
    /// </summary>
    /// <param name="tenantId">Tenant identifier.</param>
    /// <param name="reportUnreadable">Store a warning event when the plan cannot be read (single-adapter passes; a
    ///     sweep reports through <see cref="ReportGrantPlanAsync" />).</param>
    private async Task<PipelineRoleGrantPlan> ResolveGrantPlanAsync(string tenantId, bool reportUnreadable = false)
    {
        if (roleGrantResolver == null)
        {
            return PipelineRoleGrantPlan.Empty;
        }

        var plan = await roleGrantResolver.ResolveAsync(tenantId);
        if (reportUnreadable)
        {
            if (!plan.IsReadable)
            {
                await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Warning, UnreadablePlanMessage(plan));
            }

            await ReportUnreadableSeedsAsync(tenantId, plan);
        }

        return plan;
    }

    /// <summary>
    /// AB#6550: one warning per enabled grant whose installed seed could not be read: it grants nothing this pass, and
    /// the roles the accounts already hold from it stay until the seed can be read again.
    /// </summary>
    private async Task ReportUnreadableSeedsAsync(string tenantId, PipelineRoleGrantPlan plan)
    {
        foreach (var grant in plan.Grants.Where(g => g.IgnoredReason == "SeedUnreadable"))
        {
            await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Warning,
                $"Blueprint role grant '{GrantLabel(grant)}' of blueprint '{grant.Blueprint}' grants nothing this pass: the " +
                "installed blueprint's seed could not be read from its catalog. The roles the pipeline service accounts " +
                "already hold from it stay; disabling the grant (Enabled = false) or uninstalling the blueprint still " +
                "revokes them.");
        }
    }

    private static string UnreadablePlanMessage(PipelineRoleGrantPlan plan)
    {
        return "Blueprint role grants (PipelineRoleGrant) could not be evaluated, so the reconcile changed no role of " +
               $"any adapter's pipeline service account this pass (nothing granted, nothing revoked): {plan.Failure} " +
               "The next system-initiated reconcile (tenant load, workload deploy, blueprint operation) tries again.";
    }

    /// <summary>
    /// AB#6550: one warning per sweep for what a grant could not do - an unreadable plan, a refused role (platform role,
    /// another blueprint's role, a role not seeded yet, a role that opens data another source protects) and an
    /// adapter reference that matches no adapter. Nothing is stored for a plan without findings, so a repeated sweep
    /// of a correct tenant writes no event.
    /// </summary>
    private async Task ReportGrantPlanAsync(string tenantId, PipelineRoleGrantPlan plan)
    {
        if (!plan.IsReadable)
        {
            await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Warning, UnreadablePlanMessage(plan));
            return;
        }

        await ReportUnreadableSeedsAsync(tenantId, plan);

        foreach (var grant in plan.Grants.Where(g => g.State == PipelineRoleGrantEvaluator.ActiveState))
        {
            foreach (var refusal in grant.RefusedRoles)
            {
                await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Warning,
                    $"Blueprint role grant '{GrantLabel(grant)}' of blueprint '{grant.Blueprint}' does not hand out role " +
                    $"'{refusal.RoleName}' ({refusal.Reason}): {refusal.Message}");
            }

            if (grant.UnmatchedAdapterReferences.Count > 0)
            {
                await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Warning,
                    $"Blueprint role grant '{GrantLabel(grant)}' of blueprint '{grant.Blueprint}' names adapter(s) " +
                    $"{string.Join(", ", grant.UnmatchedAdapterReferences.Select(r => $"'{r}'"))} that match no adapter " +
                    "of this tenant (by rtId or well-known name); nothing is granted for them.");
            }
        }
    }

    private static string GrantLabel(PipelineRoleGrantStatus grant) => grant.WellKnownName ?? grant.RtId;

    /// <summary>
    /// AB#6550: the blueprint-granted roles of this pass - the roles of the active grants, plus the roles the account
    /// already holds from a blueprint grant (provenance) that an enabled grant with an unreadable seed still names. An
    /// unreadable seed never adds a role and never removes one; a disabled, deleted or uninstalled grant holds nothing,
    /// so its revoke works from the provenance alone.
    /// </summary>
    internal static IReadOnlyList<string> GrantedRolesWithHeld(PipelineRoleGrantPlan plan, string adapterRtId,
        RtServiceAccountConfiguration? existing)
    {
        var granted = plan.RolesFor(adapterRtId);
        var held = plan.HeldRolesFor(adapterRtId);
        if (held.Count == 0)
        {
            return granted;
        }

        var previous = PipelineRoleGrantResolver.Strings(
            existing?.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.BlueprintGrantedRoleNames)));
        var kept = previous.Where(p => held.Contains(p, StringComparer.OrdinalIgnoreCase));
        return granted.Concat(kept).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// AB#6550: stores the roles this pass materialised because of a grant on the account, with the blueprint (id and
    /// version) of every role (runtime state, survives a restart), and writes one tenant event per role granted or
    /// revoked since the last pass. A revoke event names the blueprint from the stored sources, so it does so also when
    /// the grant itself is gone (uninstall). Nothing is written when roles and sources are unchanged - a re-apply or a
    /// second reconcile adds no event. The identity side audits the role edge itself (<c>IClientRoleStore</c>).
    /// </summary>
    private async Task RecordGrantProvenanceAsync(string tenantId, RtServiceAccountConfiguration? existing,
        OctoObjectId serviceAccountRtId, string clientId, RtAdapter adapter, IReadOnlyList<string> grantedRoles,
        PipelineRoleGrantPlan plan)
    {
        var previous = PipelineRoleGrantResolver.Strings(
            existing?.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.BlueprintGrantedRoleNames)));
        var previousSources = PipelineRoleGrantProvenance.Parse(PipelineRoleGrantResolver.Strings(
            existing?.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.BlueprintGrantSources))));
        var adapterRtId = adapter.RtId.ToString();

        var sources = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var role in grantedRoles)
        {
            var blueprints = plan.Grants
                .Where(g => g.State == PipelineRoleGrantEvaluator.ActiveState && g.Blueprint != null &&
                            g.GrantedRoles.Contains(role, StringComparer.Ordinal) &&
                            g.ReachedAdapterRtIds.Contains(adapterRtId, StringComparer.Ordinal))
                .Select(g => g.Blueprint!)
                .ToList();
            if (blueprints.Count == 0 && previousSources.TryGetValue(role, out var kept))
            {
                // A role held while the seed of its grant cannot be read keeps the blueprint it came from.
                blueprints.AddRange(kept);
            }

            sources[role] = new SortedSet<string>(blueprints, StringComparer.Ordinal);
        }

        var added = grantedRoles.Except(previous, StringComparer.Ordinal).ToList();
        var removed = previous.Except(grantedRoles, StringComparer.Ordinal).ToList();
        var formattedSources = PipelineRoleGrantProvenance.Format(sources);
        var previousFormatted = PipelineRoleGrantProvenance.Format(previousSources
            .Where(kvp => previous.Contains(kvp.Key, StringComparer.Ordinal))
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal));
        if (added.Count == 0 && removed.Count == 0 && formattedSources.SequenceEqual(previousFormatted))
        {
            return;
        }

        try
        {
            await communicationRepository.SetBlueprintGrantedRoleNamesAsync(tenantId, serviceAccountRtId,
                grantedRoles.Order(StringComparer.Ordinal).ToList(), formattedSources);
        }
        catch (Exception e)
        {
            // The roles are already on the identity client; a lost provenance only costs the event and the origin in
            // the health. The next pass writes it again.
            Logger.Warn(e,
                "[{TenantId}] Could not store the blueprint-granted roles of pipeline service account client '{ClientId}'",
                tenantId, clientId);
            return;
        }

        var adapterName = adapter.Name ?? adapterRtId;
        foreach (var role in added)
        {
            var grantSources = plan.Grants
                .Where(g => g.State == PipelineRoleGrantEvaluator.ActiveState &&
                            g.GrantedRoles.Contains(role, StringComparer.Ordinal) &&
                            g.ReachedAdapterRtIds.Contains(adapterRtId, StringComparer.Ordinal))
                .Select(g => $"'{g.Blueprint}' (grant '{GrantLabel(g)}')")
                .ToList();
            await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Information,
                $"Role '{role}' granted to pipeline service account client '{clientId}' of adapter '{adapterName}' " +
                $"(source: blueprint grant, blueprint {string.Join(", ", grantSources)}).", adapter.ToRtEntityId());
        }

        foreach (var role in removed)
        {
            await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Information,
                RevokeEventMessage(role, clientId, $"of adapter '{adapterName}'", previousSources,
                    "no active blueprint grant names it any more (uninstalled, disabled, updated or refused)"),
                adapter.ToRtEntityId());
        }
    }

    /// <summary>AB#6550: the text of a revoke event, naming the blueprint(s) the stored provenance recorded for the role.</summary>
    internal static string RevokeEventMessage(string role, string clientId, string owner,
        IReadOnlyDictionary<string, SortedSet<string>> previousSources, string why)
    {
        var blueprints = previousSources.TryGetValue(role, out var set) && set.Count > 0
            ? $"blueprint {string.Join(", ", set.Select(b => $"'{b}'"))}"
            : "blueprint not recorded";
        return $"Role '{role}' revoked from pipeline service account client '{clientId}' {owner} " +
               $"(source: blueprint grant, {blueprints}): {why}. A role the account declares in AssignedRoleNames stays.";
    }

    /// <summary>
    /// AB#6550 (O3): the own account of an adapter that no longer exists keeps its client and configuration (adapter
    /// removal does not delete them), so the roles a blueprint grant gave it are taken away here: the derived client
    /// <c>octo-pipeline-sa-&lt;adapterRtId&gt;</c> (never another client: a configuration whose stored ClientId differs is
    /// skipped with a warning event) receives the account's declaration alone (no secret, so the client's current one
    /// stays and nothing is re-keyed), the
    /// provenance is cleared and every role gets a revoke event with the blueprint from the provenance. No seed is read.
    /// Only a declarative account that holds blueprint-granted roles and is linked to no adapter is touched; a failure
    /// is logged and retried by the next sweep.
    /// </summary>
    private async Task RevokeGrantsOfRemovedAdaptersAsync(string tenantId, IReadOnlyCollection<RtAdapter> adapters)
    {
        IReadOnlyCollection<RtServiceAccountConfiguration> configurations;
        try
        {
            configurations = await communicationRepository.GetServiceAccountsAsync(tenantId);
        }
        catch (Exception e)
        {
            Logger.Warn(e, "[{TenantId}] Revoke of the grants of removed adapters skipped: account lookup failed",
                tenantId);
            return;
        }

        var adapterIds = adapters.Select(a => a.RtId.ToString()).ToHashSet(StringComparer.Ordinal);
        foreach (var configuration in configurations)
        {
            var held = PipelineRoleGrantResolver.Strings(
                configuration.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.BlueprintGrantedRoleNames)));
            var ownerRtId = OwnerRtIdOfAdapterAccount(configuration.RtWellKnownName);
            if (held.Count == 0 || configuration.AssignedRoleNames == null || ownerRtId == null ||
                adapterIds.Contains(ownerRtId) || TargetsForeignIdentity(tenantId, configuration))
            {
                continue;
            }

            try
            {
                if (await communicationRepository.GetAdapterForServiceAccountAsync(tenantId, configuration.RtId) != null)
                {
                    continue; // still linked: the adapter path reconciles it
                }

                // Only the derived client of the removed adapter is ever changed: a configuration that carries the
                // adapter-account name but names another client (a planted or hand-edited entity) could otherwise
                // reset that client's roles. It is skipped with a warning event.
                var clientId = $"{ClientIdPrefix}{ownerRtId}";
                var storedClientId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientId));
                if (!string.IsNullOrWhiteSpace(storedClientId) &&
                    !string.Equals(storedClientId, clientId, StringComparison.Ordinal))
                {
                    await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Warning,
                        $"Pipeline service account '{configuration.RtWellKnownName}' of removed adapter '{ownerRtId}' names " +
                        $"the client '{storedClientId}' instead of '{clientId}'; its blueprint-granted roles were not revoked " +
                        "and no client was changed. Check or delete the configuration.",
                        configuration.ToRtEntityId());
                    continue;
                }

                await SendIdentityClientAsync(tenantId, $"Pipeline service account of removed adapter {ownerRtId}",
                    clientId, secret: null, EffectiveRoleNames(configuration.AssignedRoleNames),
                    configuration.AllowDelegation ?? true, mayActAsClientIds: null);
                await communicationRepository.SetBlueprintGrantedRoleNamesAsync(tenantId, configuration.RtId, [], []);

                var previousSources = PipelineRoleGrantProvenance.Parse(PipelineRoleGrantResolver.Strings(
                    configuration.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.BlueprintGrantSources))));
                foreach (var role in held)
                {
                    await StoreGrantEventAsync(tenantId, RtEventLevelsEnum.Information,
                        RevokeEventMessage(role, clientId, $"of removed adapter '{ownerRtId}'", previousSources,
                            "the adapter no longer exists"),
                        configuration.ToRtEntityId());
                }
            }
            catch (Exception e)
            {
                Logger.Warn(e,
                    "[{TenantId}] Could not revoke the blueprint-granted roles of the account of removed adapter '{AdapterRtId}'; the next sweep retries",
                    tenantId, ownerRtId);
            }
        }
    }

    /// <summary>
    /// The adapter rtId an adapter-bound account's deterministic well-known name
    /// (<c>pipeline-service-account-&lt;adapterRtId&gt;</c>) carries; <c>null</c> for any other name.
    /// </summary>
    internal static string? OwnerRtIdOfAdapterAccount(string? wellKnownName)
    {
        const string prefix = "pipeline-service-account-";
        if (wellKnownName == null || !wellKnownName.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var id = wellKnownName[prefix.Length..];
        return OctoObjectId.TryParse(id, out _) ? id : null;
    }

    private async Task StoreGrantEventAsync(string tenantId, RtEventLevelsEnum level, string message,
        RtEntityId? associated = null)
    {
        try
        {
            await eventService.StoreEventAsync(tenantId, level, message, associated);
        }
        catch (Exception e)
        {
            Logger.Warn(e, "[{TenantId}] Could not store a blueprint role grant event", tenantId);
        }
    }

    /// <inheritdoc />
    public async Task<PipelineServiceAccountRotationResult> RotateAdapterSecretAsync(string tenantId,
        RtAdapter adapter)
    {
        var wellKnownName = BuildWellKnownName(adapter.RtId);
        var clientId = BuildClientId(adapter.RtId);

        var linked = await serviceAccountResolver.GetAdapterDefaultAsync(tenantId, adapter.RtId);
        var existing = linked ?? await communicationRepository
            .GetServiceAccountByWellKnownNameAsync(tenantId, wellKnownName);

        var result = await RotateCoreAsync(tenantId, existing, wellKnownName, clientId,
            BuildAdapterClientDisplayName(adapter),
            (entity, isNew) => communicationRepository.SavePipelineServiceAccountAsync(tenantId,
                adapter.ToRtEntityId(), entity, isNew),
            adapterNameForLog: adapter.Name ?? adapter.RtId.ToString());

        Logger.Info(
            "[{TenantId}] Rotated the secret of pipeline service account '{WellKnownName}' (client '{ClientId}') of adapter '{AdapterName}' ({AdapterRtId})",
            tenantId, wellKnownName, clientId, adapter.Name, adapter.RtId);

        return result;
    }

    /// <inheritdoc />
    public async Task<PipelineServiceAccountRotationResult> RotateConfigurationSecretAsync(string tenantId,
        RtServiceAccountConfiguration configuration)
    {
        // Same routing rule as ReconcileConfigurationAsync: an adapter-owned configuration rotates
        // through the adapter path so the deterministic naming stays with the adapter.
        var owningAdapter = await communicationRepository.GetAdapterForServiceAccountAsync(tenantId,
            configuration.RtId);
        if (owningAdapter != null)
        {
            return await RotateAdapterSecretAsync(tenantId, owningAdapter);
        }

        var wellKnownName = configuration.RtWellKnownName ?? BuildWellKnownName(configuration.RtId);
        var existingClientId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientId));
        var clientId = string.IsNullOrWhiteSpace(existingClientId)
            ? BuildClientId(configuration.RtId)
            : existingClientId!;

        var result = await RotateCoreAsync(tenantId, configuration, wellKnownName, clientId,
            BuildStandaloneClientDisplayName(wellKnownName),
            (entity, _) => communicationRepository.UpdateServiceAccountAsync(tenantId, entity),
            adapterNameForLog: null);

        Logger.Info(
            "[{TenantId}] Rotated the secret of standalone pipeline service account '{WellKnownName}' (client '{ClientId}')",
            tenantId, wellKnownName, clientId);

        // WasCreated is always false here: a standalone rotation requires the caller to hold the
        // configuration entity, so it exists by construction.
        return result;
    }

    /// <summary>
    /// The shared rotation core (AB#5032, generalised by AB#5111). Roles are deliberately never
    /// touched by a rotation (<c>AssignedRoleNames = null</c> on the wire — the identity side
    /// leaves the edges alone); the delegation grant follows the entity's declaration, so a
    /// rotation cannot re-add a grant the declaration removed.
    /// </summary>
    private async Task<PipelineServiceAccountRotationResult> RotateCoreAsync(string tenantId,
        RtServiceAccountConfiguration? existing, string wellKnownName, string clientId, string clientDisplayName,
        Func<RtServiceAccountConfiguration, bool, Task> saveAsync, string? adapterNameForLog)
    {
        // The plaintext currently in the configuration, i.e. the one every running pipeline of this
        // account is presenting. Kept only to be able to put it back if the write below fails.
        // AB#5537: revealed; a value that cannot be decrypted simply leaves nothing to roll back to.
        string? previousSecret;
        try
        {
            previousSecret = RevealClientSecret(tenantId, existing);
        }
        catch (Exception e)
        {
            Logger.Warn(
                "[{TenantId}] The current secret of pipeline service account '{WellKnownName}' could not be decrypted ({ExceptionType}); the rotation proceeds without a rollback value",
                tenantId, wellKnownName, e.GetType().Name);
            previousSecret = null;
        }

        var isNewEntity = existing == null;
        var allowDelegation = existing?.AllowDelegation ?? true;

        // 🔴 Same secret hygiene as the provisioning path: neither the old nor the new plaintext is
        // logged, truncated or carried in an exception message.
        var secret = GenerateSecret();

        // Identity first. A failure here leaves BOTH sides on the old secret — the rotation simply
        // did not happen, which is a consistent state, and the exception tells the caller so.
        // MayActAs edges are — like roles — never touched by a rotation (null on the wire).
        await SendIdentityClientAsync(tenantId, clientDisplayName, clientId, secret,
            assignedRoleNames: null, allowDelegation, mayActAsClientIds: null);

        try
        {
            await saveAsync(BuildServiceAccount(existing?.RtId, wellKnownName, clientId, secret,
                // AB#5115: same convergence as the reconcile — the installation spellings become
                // empty; a foreign issuer/tenant is never rewritten silently (it stays as entered and is
                // refused by deploy and health, AB#9776).
                ConvergeIssuerUri(ReadAttribute(existing, nameof(RtServiceAccountConfiguration.IssuerUri)),
                    OwnIssuerNames(tenantId)),
                ConvergeTenantId(ReadAttribute(existing, nameof(RtServiceAccountConfiguration.TenantId)), tenantId),
                existing?.AssignedRoleNames, existing?.AllowDelegation), isNewEntity);
        }
        catch (Exception e)
        {
            // The only genuinely inconsistent window: the client already carries the new hash while
            // the configuration still holds the old plaintext. Push the old one back so the adapters
            // running on it keep working, then let the failure surface.
            if (IsSecretUsable(previousSecret))
            {
                try
                {
                    await SendIdentityClientAsync(tenantId, clientDisplayName, clientId, previousSecret!,
                        assignedRoleNames: null, allowDelegation, mayActAsClientIds: null);
                    Logger.Warn(e,
                        "[{TenantId}] Rotating pipeline service account '{WellKnownName}' (adapter '{AdapterName}') failed while writing the configuration; the previous secret was restored at the identity service, so nothing changed",
                        tenantId, wellKnownName, adapterNameForLog ?? "-");
                }
                catch (Exception rollbackException)
                {
                    // Both sides now disagree. The next convergence pass re-sends the plaintext the
                    // configuration still holds and heals it, but an operator must know now.
                    Logger.Error(rollbackException,
                        "[{TenantId}] Could not restore the previous secret of pipeline service account '{WellKnownName}' (adapter '{AdapterName}') after a failed rotation. The identity client and the tenant configuration disagree until the next provisioning pass converges them",
                        tenantId, wellKnownName, adapterNameForLog ?? "-");
                }
            }

            throw;
        }

        return new PipelineServiceAccountRotationResult(clientId, wellKnownName, isNewEntity);
    }

    /// <inheritdoc />
    public async Task<ServiceAccountImpersonationSwitchResult> SwitchToImpersonationAsync(string tenantId,
        RtServiceAccountConfiguration configuration, bool apply)
    {
        var wellKnownName = configuration.RtWellKnownName ?? configuration.RtId.ToString();
        var clientId = ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.ClientId));
        IReadOnlyList<OctoObjectId> pipelineRtIds = [];
        IReadOnlyList<string> actors = [];

        ServiceAccountImpersonationSwitchResult Result(ServiceAccountImpersonationSwitchOutcome outcome,
            string message)
        {
            return new ServiceAccountImpersonationSwitchResult(configuration.RtId, wellKnownName, clientId, outcome,
                message, pipelineRtIds, actors);
        }

        try
        {
            var owningAdapter = await communicationRepository.GetAdapterForServiceAccountAsync(tenantId,
                configuration.RtId);
            if (owningAdapter != null)
            {
                return Result(ServiceAccountImpersonationSwitchOutcome.SkippedAdapterOwnIdentity,
                    $"Own identity of adapter '{owningAdapter.Name ?? owningAdapter.RtId.ToString()}': the pod logs in " +
                    "with this secret (AB#5072) and every impersonation needs it as the actor. It can only be cleared " +
                    "once adapters authenticate with an installation-level credential.");
            }

            if (string.IsNullOrWhiteSpace(clientId))
            {
                return Result(ServiceAccountImpersonationSwitchOutcome.SkippedIncomplete,
                    "The configuration names no ClientId; reconcile it first.");
            }

            var storedSecret = configuration.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.ClientSecret));
            var pipelines = await communicationRepository.GetPipelinesUsingServiceAccountAsync(tenantId,
                configuration.RtId) ?? [];
            pipelineRtIds = pipelines.Select(p => p.RtId).ToList();

            var (actorClientIds, incapableAdapters) = await AnalyseImpersonationActorsAsync(tenantId, pipelines,
                clientId!);
            var actorsCapable = actorClientIds.Count > 0 && incapableAdapters.Count == 0;

            var storedSecretInfo = encryptionService.DescribeSecret(storedSecret);
            if (storedSecretInfo.KeyMissing)
            {
                // Decisions 2026-10-06, item 2: stored but unreadable here. Not "no secret": the switch
                // needs the current plaintext (step a), and clearing it would destroy a value that
                // becomes readable once its key is added.
                return Result(ServiceAccountImpersonationSwitchOutcome.SkippedIncomplete,
                    $"The stored client secret is encrypted with key id '{storedSecretInfo.KeyId}', which is not in " +
                    "this environment's key ring. Add the key to the ring, or enter / rotate the secret first.");
            }

            if (!storedSecretInfo.IsSet)
            {
                // A secret-less account whose actors all qualify may still have an old secret valid
                // identity-side (an earlier switch whose invalidation is pending). The actors are
                // carried so the tenant-wide switch can complete that invalidation after a
                // successful redeploy — idempotently (a throwaway secret replaces a throwaway one).
                actors = actorsCapable ? actorClientIds.ToList() : [];
                return Result(ServiceAccountImpersonationSwitchOutcome.AlreadyImpersonating,
                    "No usable secret is stored; the account already runs on impersonation.");
            }

            if (!actorsCapable)
            {
                var reason = incapableAdapters.Count > 0
                    ? $"adapter(s) {string.Join(", ", incapableAdapters.Select(a => $"'{a}'"))} have no own client with a usable secret that could impersonate it"
                    : "no pipeline uses it, so no adapter client could impersonate it";
                return Result(ServiceAccountImpersonationSwitchOutcome.SkippedNoCapableActor,
                    $"Not switched: {reason}. Reconcile the adapters (or link the account) first.");
            }

            actors = actorClientIds.ToList();
            if (!apply)
            {
                return Result(ServiceAccountImpersonationSwitchOutcome.WouldSwitch,
                    $"Eligible: impersonated by {string.Join(", ", actorClientIds)}; {pipelineRtIds.Count} pipeline(s) to redeploy.");
            }

            var displayName = BuildStandaloneClientDisplayName(wellKnownName);
            var allowDelegation = configuration.AllowDelegation ?? true;

            // (a) Edges first, with the CURRENT secret — no rotation, running pipelines keep working.
            var currentSecret = RevealClientSecret(tenantId, configuration);
            if (!IsSecretUsable(currentSecret))
            {
                actors = [];
                return Result(ServiceAccountImpersonationSwitchOutcome.AlreadyImpersonating,
                    "No usable secret is stored; the account already runs on impersonation.");
            }

            await SendIdentityClientAsync(tenantId, displayName, clientId!, currentSecret!, assignedRoleNames: null,
                allowDelegation, actorClientIds);

            // (b) Clear the stored secret. The old secret stays VALID identity-side: adapters that
            // still hold it in their cached pipeline configuration keep authenticating until the
            // data flows are redeployed (c); only then is it invalidated (d,
            // InvalidateSwitchedSecretAsync). A failed write here leaves everything as it was
            // (edges are additive and harmless) and is reported as Failed.
            await communicationRepository.UpdateServiceAccountAsync(tenantId,
                BuildServiceAccount(configuration.RtId, wellKnownName, clientId!, secret: null,
                    ConvergeIssuerUri(ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.IssuerUri)),
                        OwnIssuerNames(tenantId)),
                    ConvergeTenantId(ReadAttribute(configuration, nameof(RtServiceAccountConfiguration.TenantId)),
                        tenantId),
                    configuration.AssignedRoleNames, configuration.AllowDelegation));

            await StoreSwitchEventAsync(tenantId,
                $"Pipeline service account '{wellKnownName}' (client '{clientId}') switched to impersonation " +
                $"(AB#5114, decision 7): its stored client secret was cleared; adapters {string.Join(", ", actorClientIds)} " +
                "impersonate it. The old secret is invalidated once its data flows are redeployed.");

            Logger.Info(
                "[{TenantId}] Pipeline service account '{WellKnownName}' (client '{ClientId}') cleared its stored secret for impersonation by {ActorCount} adapter client(s); invalidation pending the redeploy",
                tenantId, wellKnownName, clientId, actorClientIds.Count);
            return Result(ServiceAccountImpersonationSwitchOutcome.SwitchedPendingInvalidation,
                $"Stored secret cleared; impersonated by {string.Join(", ", actorClientIds)}. The old secret stays " +
                "valid until the data flows are redeployed and it is invalidated.");
        }
        catch (Exception e)
        {
            // 🔴 Exception messages on these paths never carry a secret (repository and bus errors
            // name ids only), but log the type and message, not the entity.
            Logger.Error(e,
                "[{TenantId}] Switching pipeline service account '{WellKnownName}' to impersonation failed",
                tenantId, wellKnownName);
            actors = [];
            return Result(ServiceAccountImpersonationSwitchOutcome.Failed,
                $"Failed ({e.GetType().Name}): {e.Message}");
        }
    }

    /// <inheritdoc />
    public async Task InvalidateSwitchedSecretAsync(string tenantId, RtServiceAccountConfiguration configuration,
        IReadOnlyList<string> actorClientIds)
    {
        if (actorClientIds.Count == 0)
        {
            throw new InvalidOperationException("No impersonation actors are known; nothing may be invalidated.");
        }

        var wellKnownName = configuration.RtWellKnownName ?? configuration.RtId.ToString();

        // Re-read: between clearing and invalidating, another pass (a reconcile) may have issued a
        // fresh STORED secret — invalidating it identity-side would break the account.
        var current = await communicationRepository.GetServiceAccountByRtIdAsync(tenantId, configuration.RtId)
                      ?? throw new InvalidOperationException(
                          $"Service account configuration '{configuration.RtId}' no longer exists.");
        // Anything stored counts here - a value whose key id is unknown as well: it is not ours to
        // invalidate.
        if (encryptionService.DescribeSecret(
                current.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.ClientSecret))).State !=
            SecretValueState.NotSet)
        {
            throw new InvalidOperationException(
                "The account carries a stored secret again (reconciled or edited meanwhile); it was not invalidated.");
        }

        var clientId = ReadAttribute(current, nameof(RtServiceAccountConfiguration.ClientId));
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new InvalidOperationException("The configuration names no ClientId.");
        }

        // A throwaway secret stored nowhere replaces the old one; the (additive) edges are
        // re-asserted on the same call, exactly like a reconcile of an impersonating account.
        await SendIdentityClientAsync(tenantId, BuildStandaloneClientDisplayName(wellKnownName), clientId!,
            GenerateSecret(), assignedRoleNames: null, current.AllowDelegation ?? true, actorClientIds.ToList());

        Logger.Info(
            "[{TenantId}] Pipeline service account '{WellKnownName}' (client '{ClientId}'): the old secret was invalidated at the identity service after the redeploy",
            tenantId, wellKnownName, clientId);
    }

    /// <summary>
    /// AB#5537: the strict impersonation check for the reconcile — <c>true</c> only when the account
    /// is used and every adapter running one of its pipelines can act as it
    /// (<see cref="AnalyseImpersonationActorsAsync" />). A lookup failure answers <c>null</c>
    /// (unknown): the manual reconcile treats it as <c>false</c> and issues a real secret, the
    /// automatic paths keep the identity client's secret (AB#8982).
    /// </summary>
    private async Task<bool?> IsImpersonationCapableAsync(string tenantId, OctoObjectId configurationRtId,
        string wellKnownName, string targetClientId)
    {
        try
        {
            var pipelines = await communicationRepository
                .GetPipelinesUsingServiceAccountAsync(tenantId, configurationRtId) ?? [];
            var (actorClientIds, incapableAdapters) =
                await AnalyseImpersonationActorsAsync(tenantId, pipelines, targetClientId);
            if (incapableAdapters.Count > 0)
            {
                Logger.Warn(
                    "[{TenantId}] Standalone pipeline service account '{WellKnownName}' (client '{ClientId}') cannot run on impersonation: adapter(s) {Adapters} hold no usable own secret. A stored secret is issued instead (AB#5537).",
                    tenantId, wellKnownName, targetClientId, string.Join(", ", incapableAdapters));
            }

            return actorClientIds.Count > 0 && incapableAdapters.Count == 0;
        }
        catch (Exception e)
        {
            Logger.Warn(e,
                "[{TenantId}] Could not verify the impersonation actors of standalone pipeline service account '{WellKnownName}' (client '{ClientId}'); the impersonation verdict is unknown this pass (AB#5537, AB#8982)",
                tenantId, wellKnownName, targetClientId);
            return null;
        }
    }

    /// <summary>
    /// AB#5537: the impersonation actors of a standalone account — and the adapters that could NOT
    /// act as it. Stricter than <see cref="ResolveImpersonationActorClientIdsAsync" /> (which only
    /// needs a client id to declare edges): clearing a secret is only safe when every adapter
    /// running a pipeline of the account can authenticate itself, i.e. its own account carries a
    /// usable secret and is a different client.
    /// </summary>
    private async Task<(IList<string> ActorClientIds, IList<string> IncapableAdapters)>
        AnalyseImpersonationActorsAsync(string tenantId, IEnumerable<RtPipeline> pipelines, string targetClientId)
    {
        var actorClientIds = new SortedSet<string>(StringComparer.Ordinal);
        var incapableAdapters = new SortedSet<string>(StringComparer.Ordinal);
        var seenAdapterRtIds = new HashSet<OctoObjectId>();
        foreach (var pipeline in pipelines)
        {
            RtAdapter? adapter;
            try
            {
                adapter = await communicationRepository.GetAdapterByPipelineAsync(tenantId, pipeline.ToRtEntityId());
            }
            catch (CommunicationRepositoryException e) when (e.InnerException == null)
            {
                // Not assigned to any adapter: nothing executes it, nothing breaks. AB#8982: a wrapped
                // query failure (InnerException set) is NOT "unassigned" — it propagates, so the
                // caller's verdict becomes "unknown" instead of "no capable actor".
                continue;
            }

            if (adapter == null || !seenAdapterRtIds.Add(adapter.RtId))
            {
                continue;
            }

            var adapterDefault = await serviceAccountResolver.GetAdapterDefaultAsync(tenantId, adapter.RtId);
            var actorClientId = ReadAttribute(adapterDefault, nameof(RtServiceAccountConfiguration.ClientId));
            if (string.IsNullOrWhiteSpace(actorClientId) || actorClientId == targetClientId ||
                !IsActorSecretUsable(tenantId, adapterDefault))
            {
                incapableAdapters.Add(adapter.Name ?? adapter.RtId.ToString());
                continue;
            }

            actorClientIds.Add(actorClientId!);
        }

        return (actorClientIds.ToList(), incapableAdapters.ToList());
    }

    /// <summary>
    /// AB#5537: whether an impersonation actor's own secret is usable — the check that decides
    /// whether another account may lose (or never receive) its stored secret, so it is stricter than
    /// the presence check (<see cref="IWorkloadEncryptionService.DescribeSecret" />) for exactly one
    /// form: a <see cref="RtSecretValue.IsLegacyPlaintext" /> value is revealed, so strict mode
    /// rejecting legacy clear text answers "not usable". Everything else is judged without
    /// decrypting; a key id that is not in the ring (<see cref="SecretValueState.KeyMissing" />) is not
    /// usable. A reveal that fails answers "not usable" — the safe direction.
    /// </summary>
    private bool IsActorSecretUsable(string tenantId, RtServiceAccountConfiguration? actorAccount)
    {
        var raw = actorAccount?.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.ClientSecret));
        var info = encryptionService.DescribeSecret(raw);
        if (!info.IsSet || raw is not RtSecretValue { IsLegacyPlaintext: true })
        {
            return info.IsSet;
        }

        try
        {
            return IsSecretUsable(RevealClientSecret(tenantId, actorAccount));
        }
        catch (Exception e)
        {
            Logger.Warn(e,
                "[{TenantId}] The legacy client secret of impersonation actor '{WellKnownName}' could not be revealed; it counts as not usable",
                tenantId, actorAccount!.RtWellKnownName);
            return false;
        }
    }

    private async Task StoreSwitchEventAsync(string tenantId, string message)
    {
        try
        {
            await eventService.StoreInformationEventAsync(tenantId, message);
        }
        catch (Exception e)
        {
            Logger.Warn(e, "[{TenantId}] Could not store the impersonation switch event", tenantId);
        }
    }

    /// <summary>
    /// The configuration entity every convergence and rotation path writes. Kept in one place so a
    /// rotated entity can never drift from a provisioned one.
    /// </summary>
    /// <param name="existingRtId">The entity to update in place, or <c>null</c> to mint a new id.</param>
    /// <param name="wellKnownName">The deterministic <c>RtWellKnownName</c>.</param>
    /// <param name="clientId">The identity client id.</param>
    /// <param name="secret">
    ///     The plaintext secret, or <c>null</c> to clear it (AB#5114 impersonation — an explicit
    ///     <c>null</c> clears a String and a Secret attribute alike on update). 🔴 Never log the
    ///     returned entity.
    /// </param>
    /// <param name="issuerUri">
    ///     AB#5115: <c>null</c> keeps the attribute absent — the canonical "this adapter's own
    ///     installation", which the adapter resolves against its own authority configuration. A
    ///     value is only ever a foreign issuer someone entered, kept as entered so the health can name it
    ///     (see <see cref="ConvergeIssuerUri" />) — it is not usable: deploy and the mesh adapter accept only
    ///     the own issuer (AB#9776). Nothing writes the <see cref="IssuerUriToken" /> or a concrete
    ///     own-installation URL any more.
    /// </param>
    /// <param name="tenantId">
    ///     AB#5115: <c>null</c> keeps the attribute absent — "the tenant the adapter runs for".
    ///     A value is only ever a foreign tenant someone entered, kept as entered so the health can name it
    ///     (see <see cref="ConvergeTenantId" />) — it is not usable: a service account acts only in the
    ///     pipeline's own tenant (AB#9776).
    /// </param>
    /// <param name="assignedRoleNames">
    ///     The declaration to persist, or <c>null</c> to keep the entity in legacy mode (no
    ///     <c>AssignedRoleNames</c> attribute). Copied defensively — the list instance of a read
    ///     entity is never re-attached to a new one.
    /// </param>
    /// <param name="allowDelegation"><c>null</c> keeps the attribute absent (legacy = true).</param>
    private static RtServiceAccountConfiguration BuildServiceAccount(OctoObjectId? existingRtId,
        string wellKnownName, string clientId, string? secret, string? issuerUri, string? tenantId,
        IAttributeValueList<string>? assignedRoleNames, bool? allowDelegation)
    {
        var serviceAccount = new RtServiceAccountConfiguration
        {
            RtId = existingRtId ?? OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkServiceAccountConfigurationTypeId,
            RtWellKnownName = wellKnownName,
            ClientId = clientId,
            // `ClientSecret` has ownership Secret (4.8.0, AB#5537): a blueprint re-apply keeps it,
            // the runtime write path used here is unaffected — exactly why rotation has to go
            // through this path rather than through a seed. The plaintext is handed to the engine
            // as a pending value and encrypted on write; null (explicit) clears it.
            ClientSecret = secret == null ? null : RtSecretValue.Pending(secret)
        };

        if (issuerUri != null)
        {
            serviceAccount.IssuerUri = issuerUri;
        }

        if (tenantId != null)
        {
            serviceAccount.TenantId = tenantId;
        }

        if (assignedRoleNames != null)
        {
            serviceAccount.AssignedRoleNames = new AttributeStringValueList(assignedRoleNames.ToList());
        }

        if (allowDelegation != null)
        {
            serviceAccount.AllowDelegation = allowDelegation;
        }

        return serviceAccount;
    }

    /// <summary>
    /// Creates or converges the identity client over the distribution event hub — the only channel
    /// this service has to the identity service.
    ///
    /// <para>
    /// Why not the identity REST API (<c>ClientsController</c> already accepts a plaintext secret and
    /// hashes it): calling it needs an <c>octo_api</c> bearer token, i.e. a client-credentials
    /// identity — which is exactly what this method is trying to create. No such bootstrap client is
    /// seeded anywhere, so the REST route is circular. It would also add a
    /// <c>Meshmakers.Octo.Sdk.ServiceClient</c> package reference and a second identity transport to
    /// a service that has one.
    /// </para>
    ///
    /// <para>
    /// The command is re-sent on every pass on purpose: it is the only way grants, scope and role
    /// assignment converge for a client that was created before this code (or edited by hand), and
    /// the consumer treats a re-send of the same secret as a no-op.
    /// </para>
    /// </summary>
    /// <param name="tenantId">Tenant identifier the command is addressed to.</param>
    /// <param name="clientDisplayName">Human-readable client name.</param>
    /// <param name="clientId">The (deterministic) client id the consumer upserts on.</param>
    /// <param name="secret">
    ///     The plaintext secret; hashed identity-side, never logged. <c>null</c> (AB#8982, automatic
    ///     impersonation path only) keeps the secret the identity client already has.
    /// </param>
    /// <param name="assignedRoleNames">
    ///     The roles the client should carry, or <c>null</c> to leave its role edges completely
    ///     untouched (legacy accounts, rotation, and the role-gated user reconcile). For a
    ///     declarative account (client id prefix <c>octo-pipeline-sa-</c>) the identity side syncs
    ///     to exactly this list — add missing, remove superfluous (AB#5111); for any other client
    ///     the list stays additive.
    /// </param>
    /// <param name="allowDelegation">
    ///     Whether the client carries the on-behalf-of grant. The consumer replaces
    ///     <c>AllowedGrantTypes</c> wholesale, so sending the list without the URN is what removes
    ///     an existing grant.
    /// </param>
    /// <param name="mayActAsClientIds">
    ///     AB#5114: actor client ids that may impersonate this client — materialised identity-side
    ///     as additive <c>System.Identity/MayActAs</c> edges (actor → this client); unknown actors
    ///     are skipped with a warning, existing edges are never removed (v1). <c>null</c> changes
    ///     no edges.
    /// </param>
    private async Task SendIdentityClientAsync(string tenantId, string clientDisplayName, string clientId,
        string? secret, string[]? assignedRoleNames, bool allowDelegation, IList<string>? mayActAsClientIds)
    {
        var allowedGrantTypes = new List<string> { OidcConstants.GrantTypes.ClientCredentials };
        // AB#5114: every pipeline service account may be an ACTOR for another one (an adapter's
        // default account impersonating a standalone/override account). The grant permission is
        // harmless without a MayActAs edge — the edge authorizes the concrete pairing — so it is
        // part of the reconciled baseline rather than a separate declarative switch.
        allowedGrantTypes.Add(Constants.ImpersonationGrantType);
        if (allowDelegation)
        {
            // Precondition for AB#5031: Duende binds one extension-grant validator per grant type
            // AND gates it on the client's own AllowedGrantTypes, so without this URN a delegation
            // request is rejected before OnBehalfOfGrantValidator ever runs. AB#5111 makes it
            // declarative: AllowDelegation=false (explicitly set) produces a strictly
            // client_credentials client.
            allowedGrantTypes.Add(Constants.OnBehalfOfGrantType);
        }

        var request = new CreateIdentityDataCommandRequest(tenantId)
        {
            Clients = new List<DistClientDto>
            {
                new(clientId, clientDisplayName, options.Value.PublicUrl)
                {
                    AllowedGrantTypes = allowedGrantTypes.ToArray(),
                    RequireConsent = false,
                    RedirectUris = [],
                    PostLogoutRedirectUris = [],
                    AllowedCorsOrigins = [],
                    // Exactly the API scope plus the LLM gateway scope, nothing else. The consumer writes
                    // AllowedScopes verbatim (unlike ClientsController, which unions in OctoDefaultScopes),
                    // and the delegation grant deliberately refuses offline_access — the role intersection
                    // is computed at issuance, so a refresh token would freeze it.
                    // ai.llm.invoke lets the mesh adapter call the AI service's central-key LLM
                    // gateway with this account's token. A token carries it only when the adapter asks for
                    // it; the gateway still refuses every tenant without KeySource=CentralKey and a cap.
                    // Re-sent on every reconcile, so existing accounts get it on the next tenant start.
                    AllowedScopes = [CommonConstants.OctoApiFullAccess, Constants.LlmGatewayInvokeScope],
                    AllowOfflineAccess = false,
                    ClientSecret = secret,
                    RequireClientSecret = true,
                    // The controller's own endpoints authorize on the octo_api SCOPE, not on a role
                    // (Program.cs: every policy is a RequireClaim on the scope claim), so the deploy
                    // calls a pipeline makes back into this service already work with the scope alone.
                    // The default declaration grants CommunicationManagement because it is the role
                    // the platform uses for communication management, and — far more important —
                    // because the AB#5031 delegated token carries the INTERSECTION of service-account
                    // and user roles. A role the service account lacks can never appear in a
                    // delegated token.
                    AssignedRoleNames = assignedRoleNames,
                    // AB#5114: which clients may obtain this account's identity via the
                    // impersonation grant / the on-behalf-of requested_client_id extension —
                    // additive and idempotent identity-side, exactly like the role semantics.
                    MayActAsClientIds = mayActAsClientIds
                }
            }
        };

        using var scope = serviceProvider.CreateScope();
        var commandClient = scope.ServiceProvider
            .GetRequiredService<ICommandClient<CreateIdentityDataCommandRequest>>();

        EnumCommandResponse<CreateIdentityDataResult> response;
        try
        {
            response = await commandClient
                .GetResponse<EnumCommandResponse<CreateIdentityDataResult>>(request, CancellationToken.None,
                    IdentityCommandTimeout);
        }
        catch (Exception e)
        {
            // AB#8145: the identity service did not answer (timeout, no route / exchange missing while
            // it restarts). Distinct from a refusal: identity can answer later, so this is retried.
            throw new IdentityUnavailableException(
                $"[{tenantId}] The identity service did not answer the request to create the pipeline service account client '{clientId}': {e.GetType().Name}: {e.Message}",
                e);
        }

        switch (response.Response)
        {
            case CreateIdentityDataResult.Success:
                return;
            case CreateIdentityDataResult.SuccessIdentityDataSeedPending:
                // The client exists; only the tenant's role seed has not landed yet, so the role
                // assignment was skipped identity-side. The entity is still written so pipelines can
                // deploy — the next sweep re-sends and the roles converge then.
                Logger.Warn(
                    "[{TenantId}] Pipeline service account client '{ClientId}' was created, but the tenant's identity role seed is not in place yet — roles will be assigned on a later pass",
                    tenantId, clientId);
                return;
            default:
                throw new InvalidOperationException(
                    $"[{tenantId}] The identity service refused to create the pipeline service account client " +
                    $"'{clientId}': {response.Response}.");
        }
    }

    /// <summary>
    /// Whether <paramref name="issuerUri" /> is the <see cref="IssuerUriToken" /> in any case and spacing.
    /// </summary>
    internal static bool IsIssuerUriToken(string? issuerUri)
    {
        return issuerUri != null && IssuerUriTokenPattern.IsMatch(issuerUri);
    }

    /// <summary>
    /// AB#5115 convergence of <c>IssuerUri</c>: <c>null</c> (keep/leave the attribute absent) when the value is
    /// empty or names this installation (<see cref="ServiceAccountOwnIssuer.IsOwnIssuer" /> over
    /// <paramref name="ownNames" /> — the token in any spelling, the own authority with case, default-port and
    /// trailing-slash variants, the resolved <c>ServiceUrls</c> authority). Any other value is foreign and comes
    /// back verbatim: it is never rewritten silently, and since AB#9776 (own issuer only) it is not usable —
    /// the mesh adapter refuses it, the deploy guard does not deploy a pipeline with it and the health reports it.
    /// </summary>
    internal static string? ConvergeIssuerUri(string? issuerUri, IEnumerable<string?> ownNames)
    {
        if (ServiceAccountOwnIssuer.IsOwnIssuer(issuerUri, ownNames))
        {
            return null;
        }

        return issuerUri;
    }

    /// <summary>
    /// AB#5115 convergence of <c>TenantId</c>: <c>null</c> when the value is empty or names the tenant the entity
    /// lives in (<see cref="ServiceAccountOwnIssuer.IsOwnTenant" />: case and surrounding blanks ignored). Any other
    /// value is foreign and comes back verbatim — never rewritten silently, and since AB#9776 not usable (a service
    /// account acts only in the pipeline's own tenant). This replaces the AB#5111 "always rewrite the current
    /// tenant id" behaviour.
    /// </summary>
    internal static string? ConvergeTenantId(string? existingTenantId, string currentTenantId)
    {
        if (ServiceAccountOwnIssuer.IsOwnTenant(existingTenantId, currentTenantId))
        {
            return null;
        }

        return existingTenantId;
    }

    /// <summary>
    /// AB#5114: whether a (revealed) <c>ClientSecret</c> is an actual credential — any non-blank
    /// value. Mirrors the mesh adapter's <c>ServiceAccountTokenService.IsSecretUsable</c>: empty means
    /// "no secret", i.e. the account is used via impersonation, and guard/health must judge it the
    /// same way the adapter will. A placeholder-looking value is an ordinary secret (decisions
    /// 2026-10-06, item 1); legacy seed placeholders still stored as clear text are "not set" by the
    /// presence check (<see cref="IWorkloadEncryptionService.DescribeSecret" />) and converted by the
    /// encrypt sweep / CK migration.
    /// </summary>
    internal static bool IsSecretUsable(string? clientSecret)
    {
        return !string.IsNullOrWhiteSpace(clientSecret);
    }

    /// <summary>
    /// AB#5537: the plaintext client secret of an account, through the controller's reveal point —
    /// strict, for the paths that WRITE based on it (reconcile, rotation rollback, impersonation
    /// switch). Classified first (<see cref="IWorkloadEncryptionService.DescribeSecret" />), never
    /// decrypting for it:
    /// <list type="bullet">
    ///   <item><description>not set (null, empty, a legacy clear-text seed placeholder) → <c>null</c>;</description></item>
    ///   <item><description>key id not in the key ring (<see cref="SecretValueState.KeyMissing" />, e.g.
    ///   after a restore from another environment) → error log naming the key id, then the reveal
    ///   throws (<see cref="UnknownSecretKeyIdException" />, or
    ///   <see cref="SecretEncryptionNotConfiguredException" /> on a pod without key ring). The stored
    ///   value is "unusable", not "absent": treating it as not set would overwrite a credential that
    ///   becomes readable again once its key is added (decisions 2026-10-06, item 2);</description></item>
    ///   <item><description>tampered / corrupt → the reveal throws as well.</description></item>
    /// </list>
    /// 🔴 Never log the result.
    /// </summary>
    private string? RevealClientSecret(string tenantId, RtServiceAccountConfiguration? configuration)
    {
        if (configuration == null)
        {
            return null;
        }

        var raw = configuration.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.ClientSecret));
        var context = new SecretAccessContext(tenantId, configuration.CkTypeId?.ToString(),
            nameof(RtServiceAccountConfiguration.ClientSecret));
        var info = encryptionService.DescribeSecret(raw, context);
        if (info.State == SecretValueState.NotSet && info.Form != SecretStorageForm.Corrupt)
        {
            return null;
        }

        if (info.KeyMissing)
        {
            Logger.Error(
                "[{TenantId}] The client secret of pipeline service account '{WellKnownName}' is stored, but encrypted with key id '{KeyId}', which is not in this controller's key ring. It is treated as unusable and is NOT replaced automatically: add the key to the ring, or enter / rotate the secret",
                tenantId, configuration.RtWellKnownName ?? configuration.RtId.ToString(), info.KeyId ?? "?");
        }

        return encryptionService.Reveal(raw, context);
    }

    /// <summary>
    /// AB#5114: resolves the actor client ids for a standalone (per-pipeline override) account —
    /// the OWN clients of the adapters whose pipelines link the configuration via <c>Uses</c>. The
    /// adapter's own client is its default pipeline service account's <c>ClientId</c>: exactly the
    /// credentials AB#5072 projects into the adapter's Helm values, i.e. what the adapter presents
    /// on the impersonation path. Best-effort by design: an adapter without a provisioned own
    /// account (a local host adapter, or one the sweep has not reached) simply contributes no
    /// actor — the reconcile must never fail over it — and <c>null</c> is returned when no actor
    /// could be resolved at all, which leaves the identity edges untouched.
    /// </summary>
    private async Task<(IList<string>? Actors, bool LookupFailed)> ResolveImpersonationActorClientIdsAsync(
        string tenantId, OctoObjectId configurationRtId, string wellKnownName, string targetClientId)
    {
        try
        {
            var pipelines = await communicationRepository
                .GetPipelinesUsingServiceAccountAsync(tenantId, configurationRtId);

            // Sorted for a deterministic wire order (and log line) across pods and passes.
            var actorClientIds = new SortedSet<string>(StringComparer.Ordinal);
            var seenAdapterRtIds = new HashSet<OctoObjectId>();
            foreach (var pipeline in pipelines ?? [])
            {
                RtAdapter? adapter;
                try
                {
                    adapter = await communicationRepository.GetAdapterByPipelineAsync(tenantId,
                        pipeline.ToRtEntityId());
                }
                catch (CommunicationRepositoryException e) when (e.InnerException == null)
                {
                    // A pipeline without an Executes edge cannot tell us its adapter — the deploy
                    // paths own that error; for the edge materialisation it contributes nothing.
                    // AB#8982: a wrapped query failure propagates and marks the lookup as failed.
                    continue;
                }

                if (adapter == null || !seenAdapterRtIds.Add(adapter.RtId))
                {
                    continue;
                }

                var adapterDefault = await serviceAccountResolver.GetAdapterDefaultAsync(tenantId, adapter.RtId);
                var actorClientId = ReadAttribute(adapterDefault, nameof(RtServiceAccountConfiguration.ClientId));
                // A self-edge (actor == target) authorizes nothing and is never declared.
                if (!string.IsNullOrWhiteSpace(actorClientId) && actorClientId != targetClientId)
                {
                    actorClientIds.Add(actorClientId!);
                }
            }

            if (actorClientIds.Count == 0)
            {
                Logger.Info(
                    "[{TenantId}] Reconcile of standalone pipeline service account '{WellKnownName}' (client '{ClientId}') declares no MayActAs actors: no adapter with an own client could be resolved from the account's Uses linkage (AB#5114). Impersonation of this account stays unauthorized until a later pass finds one.",
                    tenantId, wellKnownName, targetClientId);
                return (null, false);
            }

            Logger.Debug(
                "[{TenantId}] Reconcile of standalone pipeline service account '{WellKnownName}' (client '{ClientId}') declares MayActAs actors: {Actors} (AB#5114)",
                tenantId, wellKnownName, targetClientId, string.Join(", ", actorClientIds));
            return (actorClientIds.ToList(), false);
        }
        catch (Exception e)
        {
            // The edge materialisation is additive convenience — a lookup hiccup must not fail the
            // reconcile that keeps the client and secret converged. The next pass retries.
            Logger.Warn(e,
                "[{TenantId}] Could not resolve the MayActAs actors of standalone pipeline service account '{WellKnownName}' (client '{ClientId}'); the identity edges are left untouched this pass (AB#5114)",
                tenantId, wellKnownName, targetClientId);
            return (null, true);
        }
    }

    /// <summary>
    /// Reads one attribute without triggering the generated mandatory-attribute guard (only
    /// <c>ClientId</c> still has one since 3.33.0). What makes a configuration usable (AB#5115):
    /// the client id — the adapter's <c>ServiceAccountTokenService</c> resolves an empty issuer
    /// and tenant against its own installation, and an empty secret selects the impersonation
    /// path (AB#5114). An entity missing the client id or well-known name is repaired rather than
    /// preserved: the "leave a working configuration untouched" rule is about *working* ones.
    /// </summary>
    private static string? ReadAttribute(RtServiceAccountConfiguration? configuration, string attributeName)
    {
        return configuration?.GetAttributeValueOrDefault(attributeName) as string;
    }

    private static string BuildAdapterClientDisplayName(RtAdapter adapter)
    {
        return $"Pipeline service account for adapter '{adapter.Name ?? adapter.RtId.ToString()}'";
    }

    private static string BuildStandaloneClientDisplayName(string wellKnownName)
    {
        return $"Pipeline service account '{wellKnownName}'";
    }

    /// <summary>
    /// Deterministic per owner, so a second provisioning run finds its own earlier entity instead
    /// of creating a duplicate — and so the name is stable across controller pods and restarts. The
    /// rtId (not a name) is the key: names are editable, rtIds are not. Adapter-bound accounts key
    /// on the adapter's rtId; standalone accounts (AB#5111) on the configuration's own rtId — both
    /// are ObjectIds and unique across entities, so the two families cannot collide.
    /// </summary>
    internal static string BuildWellKnownName(OctoObjectId ownerRtId)
    {
        return $"pipeline-service-account-{ownerRtId}";
    }

    /// <summary>
    /// Deterministic client id, same reasoning as the well-known name. It is also what makes the
    /// identity-side upsert idempotent — <c>CreateIdentityDataCommandRequestConsumer</c> keys on
    /// <c>ClientId</c> — and the <c>octo-pipeline-sa-</c> prefix is what opts the client into the
    /// identity side's declarative role sync (AB#5111).
    /// </summary>
    internal static string BuildClientId(OctoObjectId ownerRtId)
    {
        return $"{ClientIdPrefix}{ownerRtId}";
    }

    /// <summary>
    /// Cryptographically secure, URL-safe, 384 bits. URL-safe because the value travels as a form
    /// field in the OAuth token request the adapter sends.
    /// </summary>
    internal static string GenerateSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(SecretByteLength);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }
}

/// <summary>
/// AB#8145: the identity service did not answer a <c>CreateIdentityDataCommandRequest</c> (timeout,
/// no route). Transient — the only failure the provisioning service retries in the background.
/// </summary>
internal sealed class IdentityUnavailableException(string message, Exception inner)
    : InvalidOperationException(message, inner);
