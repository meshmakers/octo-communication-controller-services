using System.Globalization;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     One workload's claim on a public hostname (AB#10305).
/// </summary>
/// <param name="TenantId">Tenant owning the workload.</param>
/// <param name="WorkloadRtId">The workload.</param>
/// <param name="IsAdapter">True for an Adapter: only adapters may share a host across tenants (the platform layout
///     <c>adapter.&lt;domain&gt;</c> with one <c>/&lt;tenantId&gt;</c> ingress path per adapter, AB#5300).</param>
/// <param name="CreatedAt">The workload's creation time; the oldest claim owns a host.</param>
internal sealed record HostnameClaim(string TenantId, OctoObjectId WorkloadRtId, bool IsAdapter, DateTime? CreatedAt);

/// <summary>
///     The rules that decide which tenant owns a public hostname (AB#10305).
///     <list type="bullet">
///         <item>A hostname belongs to at most one tenant. The only exemption is the shared adapter layout: a host that
///             only Adapters claim may be shared by several tenants, because each adapter's ingress path is its own
///             tenant id.</item>
///         <item>When claims of several tenants meet on one host outside that exemption, the oldest claim (creation
///             time, then tenant id, then rtId, ordinal) owns it; every other claim is refused at deploy and reconcile
///             and is not routed.</item>
///         <item>A host whose first label is <c>data-&lt;t&gt;</c> is reserved for tenant <c>&lt;t&gt;</c>: it is the
///             host the System.Ai.Starter OIDC client <c>octo-data-app</c> trusts (AB#10273).</item>
///     </list>
///     Hostnames are compared normalised: trimmed, without a trailing dot, IDN converted to ASCII (punycode) and lower
///     case. A name that does not normalise is refused, never compared as written.
/// </summary>
internal static class WorkloadHostnameClaims
{
    /// <summary>The first-label prefix reserved for a tenant's data app.</summary>
    internal const string ReservedDataPrefix = "data-";

    private static readonly IdnMapping Idn = new() { AllowUnassigned = false, UseStd3AsciiRules = true };

    /// <summary>The normalised form of <paramref name="hostname" />, or null when it is no valid DNS hostname.</summary>
    internal static string? Normalize(string? hostname)
    {
        if (string.IsNullOrWhiteSpace(hostname))
        {
            return null;
        }

        var trimmed = hostname.Trim();
        if (trimmed.EndsWith('.'))
        {
            trimmed = trimmed[..^1];
        }

        if (trimmed.Length == 0 || trimmed.EndsWith('.'))
        {
            return null;
        }

        try
        {
            return Idn.GetAscii(trimmed).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    ///     The tenant a normalised host is reserved for (first label <c>data-&lt;t&gt;</c>), else null.
    /// </summary>
    internal static string? ReservedTenant(string normalizedHost)
    {
        var dot = normalizedHost.IndexOf('.');
        var firstLabel = dot < 0 ? normalizedHost : normalizedHost[..dot];
        return firstLabel.StartsWith(ReservedDataPrefix, StringComparison.Ordinal) &&
               firstLabel.Length > ReservedDataPrefix.Length
            ? firstLabel[ReservedDataPrefix.Length..]
            : null;
    }

    /// <summary>True when <paramref name="tenantId" /> may claim <paramref name="normalizedHost" /> by the reserved prefix.</summary>
    internal static bool ReservedPrefixAllows(string normalizedHost, string tenantId)
    {
        var reserved = ReservedTenant(normalizedHost);
        return reserved is null || string.Equals(reserved, tenantId.ToLowerInvariant(), StringComparison.Ordinal);
    }

    /// <summary>
    ///     The claim that owns a host among <paramref name="claims" /> (all on the same normalised host), or null when
    ///     the host is shared legitimately (every claim an Adapter) or nobody claims it.
    /// </summary>
    internal static HostnameClaim? Owner(IReadOnlyCollection<HostnameClaim> claims)
    {
        if (claims.Count == 0 || claims.All(c => c.IsAdapter))
        {
            return null;
        }

        return claims
            .OrderBy(c => c.CreatedAt ?? DateTime.MaxValue)
            .ThenBy(c => c.TenantId, StringComparer.Ordinal)
            .ThenBy(c => c.WorkloadRtId.ToString(), StringComparer.Ordinal)
            .First();
    }

    /// <summary>
    ///     True when <paramref name="claim" /> may hold its host next to <paramref name="others" /> (claims of the same
    ///     normalised host by OTHER tenants).
    /// </summary>
    internal static bool MayHold(HostnameClaim claim, IReadOnlyCollection<HostnameClaim> others)
    {
        if (others.Count == 0)
        {
            return true;
        }

        var owner = Owner([.. others, claim]);
        return owner is null || owner == claim;
    }

    /// <summary>The claim of <paramref name="workload" /> in <paramref name="tenantId" />.</summary>
    internal static HostnameClaim ClaimOf(string tenantId, RtDeployableWorkload workload) =>
        new(tenantId, workload.RtId, workload is RtAdapter, workload.RtCreationDateTime);
}

/// <summary>
///     Refuses a workload deploy whose public hostname another tenant owns or that is reserved for another tenant
///     (AB#10305). Called at every deploy, explicit or reconciliation, before anything reaches the operator.
/// </summary>
public interface IWorkloadHostnameClaimGuard
{
    /// <summary>
    ///     Null when <paramref name="tenantId" /> may deploy <paramref name="workload" /> under its hostname; otherwise
    ///     the reason. A workload without ingress or hostname claims nothing and passes.
    /// </summary>
    Task<string?> FindConflictAsync(string tenantId, RtDeployableWorkload workload,
        CancellationToken cancellationToken = default);
}

/// <summary>
///     Default <see cref="IWorkloadHostnameClaimGuard" />: reads the workloads of every enabled tenant live, so a claim
///     made a moment ago counts too (the activator index refreshes only every few minutes). Fails closed: a tenant whose
///     workloads cannot be read refuses the deploy.
/// </summary>
internal sealed class WorkloadHostnameClaimGuard(
    ILogger<WorkloadHostnameClaimGuard> logger,
    IAdapterCache adapterCache,
    ICommunicationRepository communicationRepository,
    IWorkloadTemplateResolver templateResolver) : IWorkloadHostnameClaimGuard
{
    public async Task<string?> FindConflictAsync(string tenantId, RtDeployableWorkload workload,
        CancellationToken cancellationToken = default)
    {
        if (!workload.IngressEnabled || string.IsNullOrWhiteSpace(workload.Hostname) || workload is RtAdapterPool)
        {
            return null;
        }

        if (!templateResolver.TryResolve(workload.Hostname, new WorkloadTemplateContext(tenantId), out var resolved,
                out _))
        {
            // The placeholder check of the deploy reports this with its own error.
            return null;
        }

        var host = WorkloadHostnameClaims.Normalize(resolved);
        if (host is null)
        {
            return $"the hostname '{resolved}' is not a valid DNS hostname";
        }

        if (!WorkloadHostnameClaims.ReservedPrefixAllows(host, tenantId))
        {
            return $"the hostname '{host}' is reserved for the data app of tenant " +
                   $"'{WorkloadHostnameClaims.ReservedTenant(host)}'";
        }

        var others = new List<HostnameClaim>();
        foreach (var otherTenantId in adapterCache.GetEnabledTenantIds())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(otherTenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IEnumerable<RtDeployableWorkload> workloads;
            try
            {
                workloads = await communicationRepository.GetWorkloadsAsync(otherTenantId);
            }
            catch (Exception e)
            {
                logger.LogWarning(e,
                    "[{TenantId}] Could not read the workloads of tenant '{OtherTenantId}' to check the hostname '{Hostname}'",
                    tenantId, otherTenantId, host);
                // The other tenant's id stays in the log: the message reaches the deploying tenant.
                return $"the owner of the hostname '{host}' could not be checked; try again later";
            }

            foreach (var other in workloads)
            {
                if (!other.IngressEnabled || string.IsNullOrWhiteSpace(other.Hostname) || other is RtAdapterPool ||
                    !templateResolver.TryResolve(other.Hostname, new WorkloadTemplateContext(otherTenantId),
                        out var otherResolved, out _) ||
                    WorkloadHostnameClaims.Normalize(otherResolved) != host)
                {
                    continue;
                }

                others.Add(WorkloadHostnameClaims.ClaimOf(otherTenantId, other));
            }
        }

        var claim = WorkloadHostnameClaims.ClaimOf(tenantId, workload);
        if (WorkloadHostnameClaims.MayHold(claim, others))
        {
            return null;
        }

        // Never name the other tenant: the message reaches the deploying tenant.
        logger.LogWarning("[{TenantId}] Workload '{WorkloadRtId}' refused: the hostname '{Hostname}' belongs to tenant '{Owner}'",
            tenantId, workload.RtId, host, WorkloadHostnameClaims.Owner([.. others, claim])!.TenantId);
        return $"the hostname '{host}' belongs to a workload of another tenant";
    }
}
