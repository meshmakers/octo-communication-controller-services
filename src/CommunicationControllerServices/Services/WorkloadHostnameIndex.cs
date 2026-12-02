using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     Default <see cref="IWorkloadHostnameIndex"/>. Singleton; the map is swapped wholesale on
///     every refresh so readers never see a half-built index and need no lock.
/// </summary>
internal sealed class WorkloadHostnameIndex(
    ILogger<WorkloadHostnameIndex> logger,
    IAdapterCache adapterCache,
    ICommunicationRepository communicationRepository,
    IWorkloadTemplateResolver templateResolver,
    IOptions<CommunicationControllerOptions> options) : IWorkloadHostnameIndex
{
    /// <summary>
    ///     Every workload that claims a host, in enumeration order (AB#5300). One entry is the
    ///     dedicated-host case; several are the shared-host layout every cluster ships by default.
    /// </summary>
    private volatile FrozenDictionary<string, ActivatorTarget[]> _byHost =
        FrozenDictionary<string, ActivatorTarget[]>.Empty;

    public bool TryResolve(string? host, [NotNullWhen(true)] out ActivatorTarget? target)
        => TryResolve(host, null, out target);

    public bool TryResolve(string? host, string? path, [NotNullWhen(true)] out ActivatorTarget? target)
    {
        target = null;
        // AB#10305: keys are normalised hostnames (case, trailing dot, punycode); so is the lookup.
        var normalized = WorkloadHostnameClaims.Normalize(host);
        if (normalized is null || !_byHost.TryGetValue(normalized, out var claimants))
        {
            return false;
        }

        if (claimants.Length == 1)
        {
            // A dedicated host: the ingress rule's path is the tenant's too, but nginx has already
            // matched it, and a request that reaches the activator under this host can only be
            // meant for this workload.
            target = claimants[0];
            return true;
        }

        // A shared host: the ingress path is "/<tenantId>" per adapter (adapter chart, lowercased),
        // so the first path segment names the tenant - and therefore the claimant.
        var tenantSegment = FirstPathSegment(path);
        if (tenantSegment is null)
        {
            return false;
        }

        target = claimants.FirstOrDefault(c =>
            string.Equals(c.TenantId, tenantSegment, StringComparison.OrdinalIgnoreCase));
        return target is not null;
    }

    internal static string? FirstPathSegment(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var trimmed = path.AsSpan().TrimStart('/');
        var end = trimmed.IndexOf('/');
        var segment = end < 0 ? trimmed : trimmed[..end];
        return segment.IsEmpty ? null : segment.ToString();
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<string, List<ActivatorTarget>>(StringComparer.Ordinal);
        var claimsByHost = new Dictionary<string, List<HostnameClaim>>(StringComparer.Ordinal);
        var platformDomains = WorkloadHostnameClaims.PlatformDomains(templateResolver);

        foreach (var tenantId in adapterCache.GetEnabledTenantIds())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var workload in await communicationRepository.GetWorkloadsAsync(tenantId))
                {
                    // AB#4924: adapter pools are not reachable through the activator, and this is
                    // the one place where "one namespace for everything" is still assumed. The
                    // address this index publishes is built from the release name alone
                    // (ActivatorWorkloadAddressTemplate defaults to "http://{release}"), which
                    // resolves in the CONTROLLER's namespace — a pool runs in the platform
                    // namespace, so an entry for one would point the activator at a Service that
                    // is not there, or worse at a same-named one that is. A pool is reached by
                    // being leased, never by an inbound request, so it has no business in a
                    // hostname map; skipping it is the scoping this increment needs and the
                    // narrowest change that achieves it.
                    if (workload is RtAdapterPool)
                    {
                        continue;
                    }

                    if (!workload.IngressEnabled || string.IsNullOrWhiteSpace(workload.Hostname))
                    {
                        continue;
                    }

                    // The entity may carry a {{domain.NAME}} template; the deployed Ingress — and
                    // therefore the Host header we have to match — carries the resolved value.
                    if (!templateResolver.TryResolve(workload.Hostname, new WorkloadTemplateContext(tenantId),
                            out var hostname, out var unknownPlaceholder))
                    {
                        logger.LogWarning(
                            "[{TenantId}] Workload '{WorkloadName}' has an unresolvable hostname placeholder " +
                            "'{Placeholder}'; it will not be reachable through the activator",
                            tenantId, workload.Name, unknownPlaceholder);
                        continue;
                    }

                    // AB#10305: one key per host however it is spelled, and a host reserved for another
                    // tenant's data app is never routed to this one.
                    var normalizedHost = WorkloadHostnameClaims.Normalize(hostname);
                    if (normalizedHost is null ||
                        !WorkloadHostnameClaims.ReservedPrefixAllows(normalizedHost, tenantId, platformDomains))
                    {
                        logger.LogWarning(
                            "[{TenantId}] Workload '{WorkloadName}' claims the hostname '{Hostname}', which is invalid or " +
                            "reserved for another tenant; it will not be reachable through the activator",
                            tenantId, workload.Name, hostname);
                        continue;
                    }

                    var target = new ActivatorTarget(tenantId, workload.RtId, workload.Name ?? string.Empty,
                        BuildAddress(tenantId, workload.RtId.ToString()));

                    if (!map.TryGetValue(normalizedHost, out var claimants))
                    {
                        claimants = [];
                        map[normalizedHost] = claimants;
                    }

                    if (!claimsByHost.TryGetValue(normalizedHost, out var claims))
                    {
                        claims = [];
                        claimsByHost[normalizedHost] = claims;
                    }

                    var claim = WorkloadHostnameClaims.ClaimOf(tenantId, workload);
                    // An adapter that sets its own ingress path or tenant id is not told apart by the
                    // /<tenantId> path, so on a per-adapter-type host it is no adapter to share with (as in the guard).
                    if (claim.IsAdapter &&
                        WorkloadHostnameClaims.IsAdapterTypeHost(normalizedHost, platformDomains) &&
                        WorkloadHostnameClaims.HostsOf(tenantId, workload, templateResolver).SetsTenantRouting)
                    {
                        claim = claim with { IsAdapter = false };
                    }

                    claims.Add(claim);

                    if (claimants.Any(c => string.Equals(c.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)))
                    {
                        // Two workloads of the SAME tenant on one host is the ambiguity the path
                        // cannot resolve either (both render "/<tenantId>"); first one wins, say so.
                        // Different tenants on one host are the platform's default layout and are
                        // told apart by the path (AB#5300) - no warning for those.
                        logger.LogWarning(
                            "[{TenantId}] Hostname '{Hostname}' is claimed by more than one workload of this tenant; " +
                            "the activator will use '{WorkloadName}'",
                            tenantId, hostname, claimants.First(c => c.TenantId == tenantId).WorkloadName);
                        continue;
                    }

                    claimants.Add(target);
                }
            }
            catch (Exception e)
            {
                // Keep going: one unreadable tenant must not empty the index for the others, which
                // would turn every activator request into a 404.
                logger.LogWarning(e, "[{TenantId}] Could not index workload hostnames for the activator", tenantId);
            }
        }

        // A host claimed by several tenants is shared only on the platform adapter host
        // (adapter.<platform domain>) and only by Adapters, one /<tenantId> path each, and on a per-adapter-type host
        // (adapter-<type>.<platform domain>) while every active claim there is an Adapter. Otherwise it is routed to the
        // one tenant whose workload is Deployed or Pending there, and to nobody while several are (fails closed; the
        // deploy guard refuses such a claim, and condition 4 of AB#10305 lists the ones that predate it).
        foreach (var (host, claims) in claimsByHost)
        {
            // The platform adapter host is for adapters only, also with a single tenant on it (a non-adapter deployed
            // before the guard existed is not routed there).
            if (WorkloadHostnameClaims.IsSharedAdapterHost(host, platformDomains))
            {
                var withAdapter = claims.Where(c => c.IsAdapter).Select(c => c.TenantId)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                map[host].RemoveAll(t => !withAdapter.Contains(t.TenantId, StringComparer.OrdinalIgnoreCase));
            }

            if (claims.Select(c => c.TenantId).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2)
            {
                continue;
            }

            // Only active claims (not Undeployed or Disabled) count, also for the adapter-host exemption: an
            // Undeployed entity of another tenant must not take the shared adapter host away from the adapters.
            var activeClaims = claims.Where(c => c.IsActive).ToList();
            var active = activeClaims.Select(c => c.TenantId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (active.Count == 0)
            {
                continue;
            }

            // On the platform adapter host only adapters count: other tenants' non-adapter claims there are dropped
            // and cannot stop the adapters' routes.
            var sharedAdapterHost = WorkloadHostnameClaims.IsSharedAdapterHost(host, platformDomains);
            if (sharedAdapterHost)
            {
                var adapterTenants = activeClaims.Where(c => c.IsAdapter).Select(c => c.TenantId)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                active = adapterTenants;
            }

            // A per-adapter-type host is shared by path only while every active claim on it is an Adapter;
            // one active non-adapter there and the strict rule applies (one active tenant routed, else nobody).
            var sharedByPath = sharedAdapterHost ||
                               (WorkloadHostnameClaims.IsAdapterTypeHost(host, platformDomains) &&
                                activeClaims.All(c => c.IsAdapter));

            var dropped = map[host].RemoveAll(t =>
                !active.Contains(t.TenantId, StringComparer.OrdinalIgnoreCase) ||
                (!sharedByPath && active.Count != 1));
            if (dropped == 0)
            {
                continue;
            }

            logger.LogWarning(
                "Hostname '{Hostname}' is claimed by workloads of several tenants; {Routed}, {Dropped} claim(s) are not " +
                "routed", host,
                sharedByPath ? "only active adapters are routed"
                : active.Count == 1 ? $"only tenant '{active[0]}' is routed" : "nobody is routed", dropped);
        }

        _byHost = map.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal);
        // Info, not Debug: this is once per refresh interval, and it is the only signal that the
        // activator can attribute anything at all. A silent index is indistinguishable from a
        // feature that is switched off.
        logger.LogInformation("Activator hostname index rebuilt with {Count} entries on {HostCount} host(s)",
            map.Values.Sum(v => v.Count), _byHost.Count);
    }

    private Uri BuildAddress(string tenantId, string workloadRtId)
    {
        var template = options.Value.ActivatorWorkloadAddressTemplate;
        return new Uri(template.Replace("{release}", ReleaseName(tenantId, workloadRtId), StringComparison.Ordinal));
    }

    /// <summary>
    ///     Mirrors the operator's <c>WorkloadReconciler.ReleaseName</c> / <c>K8sNaming.DnsName</c>:
    ///     lowercase, every non-alphanumeric character becomes a dash, runs of dashes collapse,
    ///     leading and trailing dashes are trimmed, capped at Helm's 53-character release-name
    ///     limit. The operator names the workload's Deployment, Service and Ingress after the
    ///     release, so this is also its Service name.
    ///
    ///     Duplicated rather than shared because the two services have no common library, and
    ///     coupling the controller to the operator assembly for one pure string function would be
    ///     the worse trade. <c>ReleaseNameTests</c> pins the cases that matter; the pair ships as
    ///     one release train.
    /// </summary>
    internal static string ReleaseName(string tenantId, string workloadRtId)
    {
        const int maxLength = 53;
        var joined = $"{tenantId}-{workloadRtId}";

        var sb = new StringBuilder(joined.Length);
        foreach (var c in joined.ToLowerInvariant())
        {
            sb.Append(c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '-');
        }

        var name = sb.ToString();
        while (name.Contains("--", StringComparison.Ordinal))
        {
            name = name.Replace("--", "-", StringComparison.Ordinal);
        }

        name = name.Trim('-');
        return name.Length > maxLength ? name[..maxLength].TrimEnd('-') : name;
    }
}
