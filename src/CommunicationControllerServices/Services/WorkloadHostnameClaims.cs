using System.Globalization;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     One workload's claim on a public hostname (AB#10305).
/// </summary>
/// <param name="TenantId">Tenant owning the workload.</param>
/// <param name="WorkloadRtId">The workload.</param>
/// <param name="IsAdapter">True for an Adapter (not a pool): only adapters may share the platform adapter host.</param>
/// <param name="IsActive">True for every state but Undeployed and Disabled (<see cref="ActiveDeployment.IsActive" />):
///     Deployed, Pending and Error - a failed upgrade may still hold its release and Ingress - hold a host.</param>
internal sealed record HostnameClaim(string TenantId, OctoObjectId WorkloadRtId, bool IsAdapter, bool IsActive);

/// <summary>The public hosts a workload's Helm release can serve, or why they cannot be read.</summary>
/// <param name="Hosts">Normalised hosts.</param>
/// <param name="Error">Set when a host cannot be read safely (fails closed for the deploying workload).</param>
/// <param name="SetsTenantRouting">True when the values set an ingress path or the tenant id: on the shared adapter
///     host the /&lt;tenantId&gt; path tells the tenants apart, so a workload there must not set either.</param>
/// <param name="SchemeLessPublicUris">The <c>publicUri</c> values written as a bare host without a scheme: read as
///     <c>https://&lt;host&gt;</c> for the check only, the value handed to Helm stays as written.</param>
/// <param name="SharedAppValueHosts">Energy app hosts (<c>energy</c>, <c>energy-*</c> under a platform domain) a value
///     names without claiming them: allowed by value only while no workload of another tenant serves them.</param>
internal sealed record WorkloadHosts(IReadOnlyList<string> Hosts, string? Error, bool SetsTenantRouting = false,
    IReadOnlyList<string>? SchemeLessPublicUris = null, IReadOnlyList<SharedAppValueHost>? SharedAppValueHosts = null);

/// <summary>An Energy app host a value names without claiming it (<see cref="WorkloadHosts.SharedAppValueHosts" />).</summary>
/// <param name="Host">The normalised host.</param>
/// <param name="ValuePath">The values path that names it.</param>
/// <param name="IsSecret">True when the value is a secret override: a refusal then names the path only, never the
///     value or its host (T38).</param>
internal sealed record SharedAppValueHost(string Host, string ValuePath, bool IsSecret);

/// <summary>
///     The rules that decide which tenant may serve a public hostname.
///     <list type="bullet">
///         <item>A host whose first label is <c>data-&lt;t&gt;</c> under a configured platform domain is reserved for
///             tenant <c>&lt;t&gt;</c>: it is the host the System.Ai.Starter OIDC client <c>octo-data-app</c> trusts.
///             Other domains (a customer's own) are not reserved, and another tenant's claim on a host
///             reserved for the deploying tenant counts for nothing.</item>
///         <item>A host belongs to at most one tenant: a deploy is refused while a workload of another tenant that is
///             not Undeployed or Disabled serves it. The only exemptions are the shared adapter hosts - the platform
///             adapter host <c>adapter.&lt;configured domain&gt;</c> and the per-adapter-type hosts
///             <c>adapter-&lt;type&gt;.&lt;configured domain&gt;</c> - which are reserved for Adapters (not pools, not
///             applications): Adapters of several tenants share them, one <c>/&lt;tenantId&gt;</c> ingress path
///             each.</item>
///         <item>A workload serves the host of its <c>Hostname</c> and every host its values set: <c>publicUri</c>, the
///             bare hosts of a <c>redirectHosts</c> list and any key under <c>ingress</c> whose name contains "host", in <c>ValuesYaml</c> and in <c>Values</c> overrides
///             (both rank above the operator's context values). <c>publicUri</c> must be exactly
///             <c>https://&lt;host&gt;</c> (optionally a trailing slash): the charts derive the Ingress host by removing
///             "https://" and a trailing "/", so anything else could name another host than it seems to. A bare host
///             without a scheme (no path, port, userinfo or other scheme) is read as <c>https://&lt;host&gt;</c> - the
///             charts render it as the same Ingress host - and goes through the same rules; the guard logs a warning
///             and the value handed to Helm stays unchanged. Any other scheme
///             (also <c>http://</c>) is refused. A secret
///             override on such a path, a <c>ValuesYaml</c> that cannot be read or uses anchors, aliases or merge keys
///             (Helm resolves them, this reader would not), fails closed.</item>
///     </list>
///     Hostnames are compared normalised: trimmed, without a trailing dot, IDN converted to ASCII (punycode), lower
///     case. A name that does not normalise is refused, never compared as written. No creation time decides: a tenant
///     can write that; only the deployment state of the other tenant's workload counts.
/// </summary>
internal static class WorkloadHostnameClaims
{
    /// <summary>The first-label prefix reserved for a tenant's data app.</summary>
    internal const string ReservedDataPrefix = "data-";

    /// <summary>The first label of the shared platform adapter host.</summary>
    internal const string SharedAdapterLabel = "adapter";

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

    /// <summary>The normalised configured platform domains.</summary>
    internal static IReadOnlyList<string> PlatformDomains(IWorkloadTemplateResolver resolver) =>
        resolver.AvailableDomains.Values.Select(Normalize).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    ///     The tenant a normalised host is reserved for (<c>data-&lt;t&gt;.&lt;platform domain&gt;</c>), else null.
    /// </summary>
    internal static string? ReservedTenant(string normalizedHost, IReadOnlyList<string> platformDomains)
    {
        var dot = normalizedHost.IndexOf('.');
        if (dot <= 0)
        {
            return null;
        }

        var firstLabel = normalizedHost[..dot];
        var rest = normalizedHost[(dot + 1)..];
        return firstLabel.StartsWith(ReservedDataPrefix, StringComparison.Ordinal) &&
               firstLabel.Length > ReservedDataPrefix.Length && platformDomains.Contains(rest)
            ? firstLabel[ReservedDataPrefix.Length..]
            : null;
    }

    /// <summary>True when <paramref name="tenantId" /> may claim <paramref name="normalizedHost" /> by the reserved prefix.</summary>
    internal static bool ReservedPrefixAllows(string normalizedHost, string tenantId,
        IReadOnlyList<string> platformDomains)
    {
        var reserved = ReservedTenant(normalizedHost, platformDomains);
        return reserved is null || string.Equals(reserved, tenantId.ToLowerInvariant(), StringComparison.Ordinal);
    }

    /// <summary>
    ///     True for a shared adapter host, reserved for adapters: the platform adapter host
    ///     <c>adapter.&lt;platform domain&gt;</c> or a per-adapter-type host
    ///     <c>adapter-&lt;type&gt;.&lt;platform domain&gt;</c> (<see cref="IsAdapterTypeHost" />).
    /// </summary>
    internal static bool IsSharedAdapterHost(string normalizedHost, IReadOnlyList<string> platformDomains) =>
        (normalizedHost.StartsWith(SharedAdapterLabel + ".", StringComparison.Ordinal) &&
         platformDomains.Contains(normalizedHost[(SharedAdapterLabel.Length + 1)..])) ||
        IsAdapterTypeHost(normalizedHost, platformDomains);

    /// <summary>The first-label prefix of a per-adapter-type shared host (<c>adapter-finapi</c>, <c>adapter-eda</c>).</summary>
    internal const string AdapterTypeLabelPrefix = SharedAdapterLabel + "-";

    /// <summary>
    ///     True for <c>adapter-&lt;type&gt;.&lt;platform domain&gt;</c>: a host the adapters of one adapter type share
    ///     across tenants, one <c>/&lt;tenantId&gt;</c> ingress path each - exactly one label after <c>adapter-</c>,
    ///     directly under a configured platform domain.
    /// </summary>
    internal static bool IsAdapterTypeHost(string normalizedHost, IReadOnlyList<string> platformDomains)
    {
        var dot = normalizedHost.IndexOf('.');
        if (dot <= AdapterTypeLabelPrefix.Length)
        {
            return false;
        }

        return normalizedHost.StartsWith(AdapterTypeLabelPrefix, StringComparison.Ordinal) &&
               platformDomains.Contains(normalizedHost[(dot + 1)..]);
    }

    /// <summary>
    ///     True when <paramref name="claim" /> may serve <paramref name="normalizedHost" /> next to
    ///     <paramref name="others" /> (claims of the same host by OTHER tenants).
    /// </summary>
    internal static bool MayHold(HostnameClaim claim, IEnumerable<HostnameClaim> others, string normalizedHost,
        IReadOnlyList<string> platformDomains)
    {
        // A shared adapter host belongs to the adapters, also while it is free: an adapter may share it with other
        // tenants' adapters, another tenant's non-adapter claim there (refused at its own deploy, or a written state)
        // counts for nothing - so a written state cannot take the host from every tenant's adapters - and a
        // non-adapter may never take it.
        if (IsSharedAdapterHost(normalizedHost, platformDomains))
        {
            return claim.IsAdapter;
        }

        return !others.Any(o => o.IsActive);
    }

    /// <summary>The claim of <paramref name="workload" /> in <paramref name="tenantId" />.</summary>
    internal static HostnameClaim ClaimOf(string tenantId, RtDeployableWorkload workload) =>
        new(tenantId, workload.RtId, workload is RtAdapter && workload is not RtAdapterPool,
            ActiveDeployment.IsActive(workload.DeploymentState));

    /// <summary>
    ///     Every public host <paramref name="workload" /> of <paramref name="tenantId" /> can serve: its
    ///     <c>Hostname</c> (when ingress is on) and the hosts its values set (<c>publicUri</c>, <c>ingress.*host*</c>).
    /// </summary>
    internal static WorkloadHosts HostsOf(string tenantId, RtDeployableWorkload workload,
        IWorkloadTemplateResolver resolver)
    {
        var context = new WorkloadTemplateContext(tenantId);
        var raw = new List<string>();
        var schemeLess = new List<string>();
        var valueHosts = new List<(string Path, string Host)>();
        var secretValuePaths = new HashSet<string>(StringComparer.Ordinal);
        string? error = null;

        void Fail(string reason) => error ??= reason;

        string? Resolve(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            if (resolver.TryResolve(value, context, out var resolved, out var unknown))
            {
                return resolved;
            }

            // Fail closed: a value whose placeholders do not resolve cannot be read for the hosts it sets.
            Fail($"a value has the unresolvable placeholder '{unknown}', so the hosts it sets are unknown");
            return null;
        }

        var setsTenantRouting = false;

        // Ingress sections switched on and sections that name a host, by the values path of the section's parent
        // ("" = top level, "ai" for ai.ingress / ai.publicUri). A section switched on without a host of its own renders a
        // host-less rule or a host of the chart (AB#10485, AB#11834). Paths compare ordinally: Helm keys are case-sensitive.
        var switchedOn = new HashSet<string>(StringComparer.Ordinal);
        var withHost = new HashSet<string>(StringComparer.Ordinal);

        if (workload.IngressEnabled && Resolve(workload.Hostname) is { } hostname)
        {
            raw.Add(hostname);
            withHost.Add(string.Empty);
        }

        foreach (var valueOverride in workload.Values ?? Enumerable.Empty<RtValueOverrideRecord>())
        {
            var path = valueOverride.Path?.Trim() ?? string.Empty;
            var storedValue = valueOverride.GetAttributeValueOrDefault(nameof(RtValueOverrideRecord.Value));

            // A key the guard reads spelt another way than the chart reads it (Host, " host", Id), a merge key or hosts in
            // mapping form: refused, fail closed (AB#11834, review app on fbcdb0fb). Reading goes on, so the hosts this
            // override sets still count as claims.
            if (MisspeltOverridePath(path) is { } spellingReason)
            {
                Fail($"the value override '{path}' {spellingReason}");
            }

            // server-alias, *-snippet and refused Traefik router keys at any depth (AB#11834: also under
            // worker.previewIngress.extraAnnotations), not only under the top-level ingress section.
            var unescapedPath = path.Replace("\\", string.Empty, StringComparison.Ordinal);
            if (path.StartsWith("ingress", StringComparison.OrdinalIgnoreCase)
                    ? IsHostAddingAnnotation(path)
                    : IsServerConfigAnnotation(path) ||
                      (unescapedPath.Contains(TraefikAnnotationPrefix, StringComparison.OrdinalIgnoreCase) &&
                       IsRefusedTraefikRouterKey(unescapedPath)) ||
                      (OverridePathShape.Of(path).IsIngress && IsHostAddingAnnotation(path)))
            {
                Fail($"the value override '{path}' would add hosts or server configuration to the Ingress, which is not allowed");
                continue;
            }

            // Routes outside the ingress section (extraObjects, httpRoute.hostnames, ...) are not read: refused
            // (AB#10485). Reading goes on, so the hosts this workload sets elsewhere still count as its claims.
            if (IsRoutingOverridePath(path) || EmbedsRoutingObject(storedValue as string))
            {
                Fail($"the value override '{path}' can render routes whose hosts are not checked, which is not allowed");
                continue;
            }

            var shape = OverridePathShape.Of(path);

            // A host used as a mapping key, written with escaped dots (ingress.hosts.shop\.example\.test.paths[0]),
            // AB#11834 frozen case 4: under an ingress section it is a claim of this workload, elsewhere it is checked
            // like a value.
            foreach (var keyHost in EscapedPathSegments(path).Select(s => HostOfKey(s, tenantId)).OfType<string>())
            {
                if (shape.IsIngress)
                {
                    raw.Add(keyHost);
                }
                else
                {
                    valueHosts.Add((path, keyHost));
                }
            }

            if (shape.RefusedHostKey is { } refusedKey)
            {
                // Host sources the guard does not read (worker.previewIngress, *.tailscale.*, any other key holding a
                // host): refused, fail closed (AB#11834). A bool or number is no host (hostNetwork: false).
                var holdsHost = storedValue is not (bool or int or long or double or decimal) &&
                                (storedValue is not string overrideText ||
                                 (shape.AlwaysRefused ? !IsNonHostScalarText(overrideText) : MayBeServedHost(overrideText)));
                if (holdsHost || (shape.AlwaysRefused &&
                                  string.Equals(refusedKey, "previewIngress", StringComparison.OrdinalIgnoreCase)))
                {
                    Fail($"the value override '{path}' sets '{refusedKey}', a host the hostname check does not read, " +
                         "which is not allowed");
                }

                continue;
            }

            if (shape.IsRedirectHosts)
            {
                // The hosts of redirectHosts are this workload's claims (AB#11834, comment 6803028): a non-secret bare
                // host counts like the ValuesYaml list; anything else fails closed.
                if (valueOverride.IsSecret ||
                    valueOverride.GetAttributeValueOrDefault(nameof(RtValueOverrideRecord.SecretValue)) != null)
                {
                    Fail($"the value override '{path}' sets a public host and must not be secret");
                }
                else if (storedValue is string redirectText && Resolve(redirectText) is { } redirectValue &&
                         RedirectHostOf(redirectValue) is { } redirectHost)
                {
                    raw.Add(redirectHost);
                }
                else
                {
                    Fail($"the value override '{path}' must be a bare host");
                }

                continue;
            }

            if (shape.IsTenantListId && !string.Equals((storedValue as string)?.Trim(), tenantId,
                    StringComparison.OrdinalIgnoreCase))
            {
                Fail($"the value override '{path}' names another tenant, which is not allowed");
                continue;
            }

            // <section>.ingress.enabled switches that Ingress on whatever IngressEnabled says; any value but a stored
            // false counts as on (the operator writes text overrides quoted, and a chart takes "false" as true).
            if (shape.IsIngressEnabled && storedValue is not false)
            {
                switchedOn.Add(shape.SectionPrefix);
            }

            var isPublicUri = shape.IsPublicUri;
            var isIngress = shape.IsIngress;
            var lastSegment = LastPathSegment(path);
            var isIngressHost = isIngress && lastSegment.Contains("host", StringComparison.OrdinalIgnoreCase);
            if ((isIngress && lastSegment.Contains("path", StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(path, "tenantId", StringComparison.OrdinalIgnoreCase))
            {
                setsTenantRouting = true;
            }

            if (!isPublicUri && !isIngressHost)
            {
                // Value detection (AB#11834, frozen case 4): any other text value that names a public host or URL is
                // refused below unless the workload claims that host itself or it is a shared platform host. Secret
                // values are read too, their refusal does not quote the value (review app on fbcdb0fb, T38); the keys
                // of the ingress section are read above.
                if (!isIngress && storedValue is string overrideValue &&
                    !path.Split('.').Select(SegmentName).Any(IsValueSafeKey))
                {
                    if (valueOverride.IsSecret)
                    {
                        secretValuePaths.Add(path);
                    }

                    var detected = resolver.TryResolve(overrideValue, context, out var resolvedValue, out _)
                        ? resolvedValue
                        : overrideValue;
                    var detectedHosts = PublicHostsOfValue(detected, tenantId, out var unreadableList);
                    foreach (var valueHost in detectedHosts)
                    {
                        valueHosts.Add((path, valueHost));
                    }

                    if (unreadableList)
                    {
                        Fail($"the value override '{path}' sets a list with a host the hostname check cannot read, " +
                             "which is not allowed");
                    }
                }

                continue;
            }

            if (valueOverride.IsSecret ||
                valueOverride.GetAttributeValueOrDefault(nameof(RtValueOverrideRecord.SecretValue)) != null)
            {
                Fail($"the value override '{path}' sets a public host and must not be secret");
                continue;
            }

            var stored = valueOverride.GetAttributeValueOrDefault(nameof(RtValueOverrideRecord.Value));
            if (stored != null && stored is not string)
            {
                Fail($"the value override '{path}' sets a public host with a value that is not text");
                continue;
            }

            // Fail closed on an empty host (AB#10485): an override wins over the operator's https://<Hostname>, and an
            // empty publicUri or ingress host renders a host-less Ingress rule, which Traefik serves for every host.
            // A YAML null spelling ("null", "~") is no host either: a chart or a values reader may take it as null.
            if (stored is null || (stored is string text && (string.IsNullOrWhiteSpace(text) || IsYamlNullSpelling(text))))
            {
                Fail($"the value override '{path}' sets an empty public host, which would route every host");
                continue;
            }

            var value = Resolve(stored as string);
            if (value == null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(value) || IsYamlNullSpelling(value))
            {
                Fail($"the value override '{path}' resolves to an empty public host, which would route every host");
                continue;
            }

            withHost.Add(shape.SectionPrefix);
            if (!isPublicUri)
            {
                raw.Add(value);
            }
            else if (HostOfPublicUri(value) is { } publicHost)
            {
                raw.Add(publicHost);
            }
            else if (HostOfSchemeLessPublicUri(value) is { } bareHost)
            {
                raw.Add(bareHost);
                schemeLess.Add(value);
            }
            else
            {
                Fail($"the value override '{path}' must be https://<host> or a bare <host>, not '{value}'");
            }
        }

        if (Resolve(workload.ValuesYaml) is { } valuesYaml)
        {
            // Too large, too deep or not YAML: fail closed, but keep the hosts already read from Hostname and Values -
            // another tenant's claim must not vanish because its ValuesYaml cannot be read.
            if (valuesYaml.Length > MaxValuesYamlLength || ExceedsYamlDepth(valuesYaml, MaxValuesYamlDepth))
            {
                Fail("its ValuesYaml is too large, nested too deeply or not readable, so the hosts it sets are unknown");
            }
            else
            {
            try
            {
                var stream = new YamlStream();
                using var reader = new StringReader(valuesYaml);
                stream.Load(reader);
                foreach (var document in stream.Documents)
                {
                    if (UsesAnchorsOrMergeKeys(document.RootNode, 0))
                    {
                        Fail("its ValuesYaml uses YAML anchors, aliases or merge keys, so the hosts it sets are not read safely");
                        continue;
                    }

                    // Helm decodes tagged nodes (a !!binary key or host becomes its decoded text), this reader keeps
                    // the raw text, so any explicit tag fails closed (AB#10485). The hosts the document sets are still
                    // read (as written) and keep counting as this workload's claims for other tenants' checks.
                    if (UsesExplicitYamlTag(document.RootNode, 0))
                    {
                        Fail("its ValuesYaml uses explicit YAML tags, so the hosts it sets are not read safely");
                    }

                    // Helm keys are case-sensitive: a key the guard reads spelt another way (Host, " host", Id,
                    // PublicUri) or two keys that differ only in case or blanks ({Id: own, id: acme}) leave the value
                    // the chart reads unknown, so they fail closed (AB#11834, review app on fbcdb0fb). The keys are
                    // still read case-insensitively below, so their hosts keep counting as claims.
                    if (FindMisspeltKey(document.RootNode, 0) is { } spellingReason)
                    {
                        Fail(spellingReason);
                    }

                    // Refuse the workload, but keep reading its hosts: another tenant's active workload with such a key
                    // must keep its claims (AB#10485, Tyr finding 1 on ce4fa2b0).
                    if (FindRefusedTraefikRouterKey(document.RootNode, 0) is { } routerKey)
                    {
                        Fail(ReferenceEquals(routerKey, RouterKeyScanTooDeep)
                            ? "its ValuesYaml is nested too deeply to read the Traefik annotations it sets"
                            : $"its ValuesYaml sets the Traefik annotation '{routerKey}', which is not allowed");
                    }

                    // Hosts outside the ingress section are not read: refused, reading goes on (AB#10485).
                    if (FindRoutingOutsideIngress(document.RootNode, 0) is { } routingReason)
                    {
                        Fail(routingReason);
                    }

                    if (document.RootNode is YamlMappingNode root)
                    {
                        foreach (var (keyNode, valueNode) in root.Children)
                        {
                            var key = (keyNode as YamlScalarNode)?.Value ?? string.Empty;
                            if (string.Equals(key, "tenantId", StringComparison.OrdinalIgnoreCase) ||
                                (string.Equals(key, "ingress", StringComparison.OrdinalIgnoreCase) &&
                                 SetsIngressPath(valueNode, 0)))
                            {
                                setsTenantRouting = true;
                            }
                        }
                    }

                    // Every publicUri and ingress section at any depth (ai.publicUri, mcp.ingress,
                    // services.<key>.publicUri), refused host sources the guard does not read and every other key that
                    // holds a host (AB#11834). Reading goes on after a refusal, so the hosts still count as claims.
                    var walk = new ValuesWalk(tenantId, raw, schemeLess, switchedOn, withHost, valueHosts);
                    walk.Walk(document.RootNode, string.Empty, 0);
                    if (walk.Error is { } walkError)
                    {
                        Fail(walkError);
                    }
                }
            }
            catch (Exception e) when (e is YamlException or InvalidOperationException or ArgumentException)
            {
                Fail("its ValuesYaml cannot be read, so the hosts it sets are unknown");
            }
            }
        }

        // The values switch the Ingress on, but nothing names a host (no Hostname with IngressEnabled, no publicUri, no
        // ingress host): the chart renders its own default host or a host-less rule, which Traefik serves for every
        // host (AB#10485, review app on d163f7c1).
        // Per section: ai.ingress.enabled needs ai.publicUri or a host under ai.ingress, a top-level publicUri does not
        // count for it (AB#11834).
        foreach (var section in switchedOn.Where(s => !withHost.Contains(s)).Order(StringComparer.Ordinal))
        {
            var name = section.Length == 0 ? "ingress.enabled" : $"{section}.ingress.enabled";
            Fail($"its values switch the Ingress on ({name}) without any host, which would route every host " +
                 "or a host of the chart");
        }

        var hosts = new List<string>();
        foreach (var host in raw.Where(h => !string.IsNullOrWhiteSpace(h)))
        {
            if (Normalize(host) is { } normalized)
            {
                if (!hosts.Contains(normalized))
                {
                    hosts.Add(normalized);
                }
            }
            else
            {
                Fail($"the hostname '{host}' is not a valid DNS hostname");
            }
        }

        // Value detection (AB#11834, frozen case 4): a public host in a value the check does not read as a host is
        // allowed only when this workload claims it itself (Hostname, publicUri, ingress hosts) or it is a shared
        // platform host every tenant's apps call (IsSharedValueHost).
        var platformDomains = PlatformDomains(resolver);
        var serviceHosts = valueHosts.Count > 0 ? PlatformServiceHosts(resolver) : [];
        var sharedAppValueHosts = new List<SharedAppValueHost>();
        foreach (var (valuePath, valueHost) in valueHosts)
        {
            if (hosts.Contains(valueHost))
            {
                continue;
            }

            if (!IsSharedValueHost(valueHost, tenantId, platformDomains, serviceHosts))
            {
                // Never quote a secret value in the refusal (T38).
                Fail(secretValuePaths.Contains(valuePath)
                    ? $"its values set the secret '{valuePath}' to a public host the hostname check does not read, " +
                      "which is not allowed"
                    : $"its values set '{valuePath}' to the public host '{valueHost}', a host the hostname check does " +
                      "not read, which is not allowed");
            }
            else if (IsEnergyAppHost(valueHost, platformDomains))
            {
                // Allowed by value only while no other tenant serves it (T37, checked by the guard).
                var shared = new SharedAppValueHost(valueHost, valuePath, secretValuePaths.Contains(valuePath));
                if (!sharedAppValueHosts.Contains(shared))
                {
                    sharedAppValueHosts.Add(shared);
                }
            }
        }

        return new WorkloadHosts(hosts, error, setsTenantRouting, schemeLess, sharedAppValueHosts);
    }

    /// <summary>Longest ValuesYaml the guard reads (the guard parses every tenant's stored values at each deploy).</summary>
    internal const int MaxValuesYamlLength = 64 * 1024;

    /// <summary>Deepest nesting of mappings and sequences the guard reads in a ValuesYaml.</summary>
    internal const int MaxValuesYamlDepth = 32;

    /// <summary>
    ///     The last segment of a value override path, split the way the communication operator splits it (on every
    ///     <c>.</c>, an index such as <c>hosts[0]</c> stays part of the segment).
    /// </summary>
    internal static string LastPathSegment(string path)
    {
        var dot = path.LastIndexOf('.');
        return dot >= 0 ? path[(dot + 1)..] : path;
    }

    /// <summary>
    ///     True when the YAML nests mappings or sequences deeper than <paramref name="maxDepth" />, read from the parser's
    ///     event stream before any node tree is built; an unreadable stream counts as too deep (fails closed).
    /// </summary>
    internal static bool ExceedsYamlDepth(string yaml, int maxDepth)
    {
        try
        {
            var parser = new Parser(new StringReader(yaml));
            var depth = 0;
            while (parser.MoveNext())
            {
                switch (parser.Current)
                {
                    case YamlDotNet.Core.Events.MappingStart or YamlDotNet.Core.Events.SequenceStart:
                        if (++depth > maxDepth)
                        {
                            return true;
                        }

                        break;
                    case YamlDotNet.Core.Events.MappingEnd or YamlDotNet.Core.Events.SequenceEnd:
                        depth--;
                        break;
                }
            }

            return false;
        }
        catch (YamlException)
        {
            return true;
        }
    }

    private static bool SetsIngressPath(YamlNode node, int depth)
    {
        if (depth > 16 || node is not (YamlMappingNode or YamlSequenceNode))
        {
            return false;
        }

        return node switch
        {
            YamlMappingNode mapping => mapping.Children.Any(child =>
                (child.Key as YamlScalarNode)?.Value?.Contains("path", StringComparison.OrdinalIgnoreCase) == true ||
                SetsIngressPath(child.Value, depth + 1)),
            YamlSequenceNode sequence => sequence.Children.Any(child => SetsIngressPath(child, depth + 1)),
            _ => false
        };
    }

    /// <summary>
    ///     The Traefik router keys (AB#10485) a workload may set on its Ingress
    ///     (<c>traefik.ingress.kubernetes.io/router.*</c>); every other router key is refused. Refused are, among
    ///     others, <c>router.priority</c> (a router above the platform's routers, together with a host-less rule it
    ///     takes over every host), <c>router.rule</c> and <c>router.rulesyntax</c>, <c>router.tls.domains.n.main/sans</c>
    ///     (certificate domains) and <c>router.middlewares</c> (middlewares of the cluster, e.g. one that rewrites the
    ///     Host header).
    /// </summary>
    internal static readonly string[] AllowedTraefikRouterKeys =
        ["router.entrypoints", "router.tls", "router.tls.certresolver", "router.tls.options"];

    /// <summary>
    ///     True for a key that names a Traefik router setting outside <see cref="AllowedTraefikRouterKeys" />: a
    ///     <c>router.</c> segment at the start of the key or after a <c>/</c> or <c>.</c>, compared case-insensitively
    ///     from its first occurrence to the end of the key.
    /// </summary>
    internal static bool IsRefusedTraefikRouterKey(string key)
    {
        var normalized = key.Replace("\\", string.Empty, StringComparison.Ordinal).Trim();
        var index = 0;
        while ((index = normalized.IndexOf("router.", index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            if (index == 0 || normalized[index - 1] is '/' or '.')
            {
                var setting = normalized[index..];
                return !AllowedTraefikRouterKeys.Any(k => string.Equals(k, setting, StringComparison.OrdinalIgnoreCase));
            }

            index++;
        }

        return false;
    }

    /// <summary>
    ///     The first mapping key anywhere in <paramref name="node" /> that names a Traefik router annotation outside the
    ///     allowlist (<c>traefik.ingress.kubernetes.io/router.</c>), or null. Read over the whole ValuesYaml, not only
    ///     the <c>ingress</c> section, because a chart may take Ingress annotations from any key. Below
    ///     <see cref="MaxValuesYamlDepth" /> it returns <see cref="RouterKeyScanTooDeep" />: what it cannot read counts as
    ///     refused (fails closed, AB#10485 T21).
    /// </summary>
    internal static string? FindRefusedTraefikRouterKey(YamlNode node, int depth)
    {
        if (depth > MaxValuesYamlDepth)
        {
            return RouterKeyScanTooDeep;
        }

        switch (node)
        {
            case YamlMappingNode mapping:
                foreach (var (childKey, childValue) in mapping.Children)
                {
                    var name = (childKey as YamlScalarNode)?.Value;
                    if (name != null && name.Contains(TraefikAnnotationPrefix, StringComparison.OrdinalIgnoreCase) &&
                        IsRefusedTraefikRouterKey(name))
                    {
                        return name;
                    }

                    if (FindRefusedTraefikRouterKey(childValue, depth + 1) is { } found)
                    {
                        return found;
                    }
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                {
                    if (FindRefusedTraefikRouterKey(child, depth + 1) is { } found)
                    {
                        return found;
                    }
                }

                break;
        }

        return null;
    }

    private const string TraefikAnnotationPrefix = "traefik.ingress.kubernetes.io/";

    /// <summary>What <see cref="FindRefusedTraefikRouterKey" /> returns for a subtree nested too deeply to read.</summary>
    internal static readonly string RouterKeyScanTooDeep = new("<nested too deeply to read>".ToCharArray());

    /// <summary>
    ///     True for a YAML null spelling (<c>null</c>, <c>Null</c>, <c>NULL</c>, <c>~</c>): a chart or a values reader
    ///     may take it as null and render a host-less rule, so it is no host (AB#10485 T16, T22).
    /// </summary>
    internal static bool IsYamlNullSpelling(string value)
    {
        var text = value.Trim();
        return text == "~" || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     True for an ingress annotation that makes the Ingress answer for further hosts, injects server
    ///     configuration or changes how Traefik orders and matches its routers: ingress-nginx <c>server-alias</c> and
    ///     any <c>*-snippet</c>, and every Traefik router key outside <see cref="AllowedTraefikRouterKeys" />. A host
    ///     there would bypass the check.
    /// </summary>
    internal static bool IsHostAddingAnnotation(string key) =>
        IsServerConfigAnnotation(key) ||
        IsRefusedTraefikRouterKey(key.Replace("\\", string.Empty, StringComparison.Ordinal));

    /// <summary>
    ///     True for an ingress-nginx key that adds hosts or server configuration (<c>server-alias</c>, any
    ///     <c>*-snippet</c>); refused at any depth of the values, wherever a chart takes annotations from (AB#11834).
    /// </summary>
    internal static bool IsServerConfigAnnotation(string key)
    {
        var normalized = key.Replace("\\", string.Empty, StringComparison.Ordinal);
        return normalized.Contains("server-alias", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("snippet", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Collects the hosts under <c>ingress</c>; returns the first reason the subtree cannot be read safely, else
    ///     null. It keeps walking after a refused annotation or an empty host, so every readable host is still
    ///     collected: another tenant's active workload must keep its claims even when its own deploy would be refused
    ///     (AB#10485, Tyr finding 1 on ce4fa2b0).
    /// </summary>
    private static string? CollectIngressHosts(YamlNode node, string? key, List<string> hosts, int depth)
    {
        if (depth > 16)
        {
            return "its ValuesYaml ingress section is nested too deeply to read the hosts it sets";
        }

        string? firstError = null;
        switch (node)
        {
            // hosts in mapping form (hosts: {shop.example.test: {paths: [/]}}): a chart's range reads .host of every
            // value, which is nil, and renders a host-less rule (review app on fbcdb0fb). The key hosts still count as
            // claims below.
            case YamlMappingNode hostsMap when string.Equals(key, "hosts", StringComparison.OrdinalIgnoreCase):
                firstError = "its ValuesYaml ingress section lists hosts as a mapping, which a chart renders as " +
                             "hosts items without a 'host', which would route every host";
                foreach (var (childKey, childValue) in hostsMap.Children)
                {
                    if ((childKey as YamlScalarNode)?.Value is { } name && HostOfKey(name, string.Empty) is { } mapHost)
                    {
                        hosts.Add(mapHost);
                    }

                    CollectIngressHosts(childValue, (childKey as YamlScalarNode)?.Value, hosts, depth + 1);
                }

                break;
            case YamlScalarNode scalar when key != null && key.Contains("host", StringComparison.OrdinalIgnoreCase):
                // Fail closed on an empty host (AB#10485): it renders a host-less rule, which Traefik serves for every
                // host.
                // A YAML null (host: null, host: ~) renders no host either (T16).
                if (string.IsNullOrWhiteSpace(scalar.Value) || IsYamlNullSpelling(scalar.Value))
                {
                    return $"its ValuesYaml ingress section sets '{key}' to an empty host, which would route every host";
                }

                hosts.Add(scalar.Value!);
                break;
            case YamlMappingNode mapping:
                foreach (var (childKey, childValue) in mapping.Children)
                {
                    var name = (childKey as YamlScalarNode)?.Value;
                    if (name != null && IsHostAddingAnnotation(name))
                    {
                        firstError ??= $"its ValuesYaml ingress section sets '{name}', which would add hosts or " +
                                       "server configuration to the Ingress";
                    }

                    // A host used as a mapping key (hosts: {shop.example.test: {paths: [/]}}) is a host a chart's range
                    // renders (AB#11834, frozen case 4): it counts as a claim of this workload, at every depth.
                    if (name != null && HostOfKey(name, string.Empty) is { } keyHost)
                    {
                        hosts.Add(keyHost);
                    }

                    if (CollectIngressHosts(childValue, name, hosts, depth + 1) is { } error)
                    {
                        firstError ??= error;
                    }
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                {
                    // A hosts item without a host (hosts: [{paths: [...]}]) renders a host-less rule (T17). Only a key
                    // that is exactly "host" counts: a chart that reads .host renders a host-less rule for
                    // {hostname: x}, and one that guards with "if .host" for {host: {}} or {host: []} (AB#10485).
                    if (string.Equals(key, "hosts", StringComparison.OrdinalIgnoreCase) &&
                        child is YamlMappingNode item && !HasUsableHostKey(item))
                    {
                        firstError ??= "its ValuesYaml ingress section has a hosts item without a 'host' set to a " +
                                       "hostname, which would route every host";
                    }

                    // A hosts item (a mapping in the list) is no hosts mapping: its own keys are read by name.
                    if (CollectIngressHosts(child, child is YamlMappingNode ? null : key, hosts, depth + 1) is
                        { } error)
                    {
                        firstError ??= error;
                    }
                }

                break;
        }

        return firstError;
    }

    /// <summary>
    ///     True when a <c>hosts</c> item has a key that is exactly <c>host</c> (ordinal, untrimmed: Helm keys are
    ///     case-sensitive, a chart reading <c>.host</c> gets nil for <c>Host</c>) set to a scalar that is neither empty
    ///     nor a YAML null spelling (AB#10485, review app on fbcdb0fb).
    /// </summary>
    internal static bool HasUsableHostKey(YamlMappingNode item) =>
        item.Children.Any(child =>
            (child.Key as YamlScalarNode)?.Value == "host" &&
            child.Value is YamlScalarNode { Value: { } host } && !string.IsNullOrWhiteSpace(host) &&
            !IsYamlNullSpelling(host));

    /// <summary>
    ///     Top-level values keys under which common charts render further routing objects (<c>extraObjects</c> and its
    ///     siblings render arbitrary manifests, the others Gateway API, Traefik or Istio routes) whose hosts the check
    ///     does not read. A workload that sets one is refused (AB#10485, Tyr: hosts outside the ingress section).
    /// </summary>
    internal static readonly string[] RoutingValuesKeys =
    [
        "extraObjects", "extraManifests", "extraDeploy", "extraResources", "extraTemplates", "extraList",
        "httpRoute", "httpRoutes", "grpcRoute", "grpcRoutes", "tlsRoute", "tlsRoutes", "tcpRoute", "tcpRoutes",
        "gateway", "gateways", "ingressRoute", "ingressRoutes", "route", "routes", "virtualService",
        "virtualServices"
    ];

    /// <summary>Object kinds that route a host; a values mapping with such a <c>kind</c> is an embedded manifest.</summary>
    internal static readonly string[] RoutingKinds =
    [
        "Ingress", "IngressRoute", "IngressRouteTCP", "IngressRouteUDP", "HTTPRoute", "GRPCRoute", "TLSRoute",
        "TCPRoute", "UDPRoute", "Gateway", "ListenerSet", "VirtualService", "Route"
    ];

    private static readonly Regex EmbeddedRoutingKind = new(
        @"(^|[\s{,""'])kind\s*[:=]\s*[""']?(" + string.Join("|", RoutingKinds) + @")[""']?(\s|$|[,}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(1));

    /// <summary>True for a value override path that would set a routing key outside the ingress section.</summary>
    internal static bool IsRoutingOverridePath(string path)
    {
        var segments = path.Replace("\\", string.Empty, StringComparison.Ordinal).Trim().Split('.');
        var first = segments[0];
        var bracket = first.IndexOf('[');
        if (bracket >= 0)
        {
            first = first[..bracket];
        }

        return RoutingValuesKeys.Any(k => string.Equals(k, first.Trim(), StringComparison.OrdinalIgnoreCase)) ||
               segments.Any(s =>
               {
                   var segment = s.Trim();
                   var index = segment.IndexOf('[');
                   return string.Equals(index >= 0 ? segment[..index] : segment, "hostnames",
                       StringComparison.OrdinalIgnoreCase);
               });
    }

    /// <summary>True for an override text that embeds a routing manifest (a chart may render it with <c>tpl</c>).</summary>
    internal static bool EmbedsRoutingObject(string? text) =>
        text != null && text.Contains("kind", StringComparison.OrdinalIgnoreCase) && EmbeddedRoutingKind.IsMatch(text);

    /// <summary>
    ///     The first reason why <paramref name="node" /> (a ValuesYaml document) routes hosts outside the ingress section,
    ///     or null: a top-level key of <see cref="RoutingValuesKeys" />, a <c>hostnames</c> key anywhere (Gateway API),
    ///     a mapping whose <c>kind</c> is one of <see cref="RoutingKinds" />, or a text value that embeds such a
    ///     manifest (a chart may render it with <c>tpl</c>). Fails closed below <see cref="MaxValuesYamlDepth" />.
    /// </summary>
    internal static string? FindRoutingOutsideIngress(YamlNode node, int depth, bool inHostAliases = false)
    {
        if (depth > MaxValuesYamlDepth)
        {
            return "its ValuesYaml is nested too deeply to read the routing objects it sets";
        }

        switch (node)
        {
            case YamlMappingNode mapping:
                foreach (var (childKey, childValue) in mapping.Children)
                {
                    var name = (childKey as YamlScalarNode)?.Value?.Trim() ?? string.Empty;
                    if (depth == 0 && RoutingValuesKeys.Any(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        return $"its ValuesYaml sets '{name}', which can render routes whose hosts are not checked";
                    }

                    // hostAliases[].hostnames are pod /etc/hosts entries, not routes.
                    if (!inHostAliases && string.Equals(name, "hostnames", StringComparison.OrdinalIgnoreCase))
                    {
                        return "its ValuesYaml sets 'hostnames', which can route hosts outside the ingress section";
                    }

                    if (string.Equals(name, "kind", StringComparison.OrdinalIgnoreCase) &&
                        childValue is YamlScalarNode { Value: { } kind } &&
                        RoutingKinds.Any(k => string.Equals(k, kind.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        return $"its ValuesYaml embeds a '{kind.Trim()}' object, whose hosts are not checked";
                    }

                    if (FindRoutingOutsideIngress(childValue, depth + 1,
                            inHostAliases || string.Equals(name, "hostAliases", StringComparison.OrdinalIgnoreCase)) is
                        { } found)
                    {
                        return found;
                    }
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                {
                    if (FindRoutingOutsideIngress(child, depth + 1, inHostAliases) is { } found)
                    {
                        return found;
                    }
                }

                break;
            case YamlScalarNode { Value: { } text } when EmbedsRoutingObject(text):
                return "its ValuesYaml has a text value that embeds a routing object, whose hosts are not checked";
        }

        return null;
    }

    /// <summary>
    ///     The plain YAML spellings Helm's values parser (go-yaml v2, YAML 1.1) reads as false; compared ordinally, so
    ///     <c>fAlse</c> or <c>nO</c> is a non-empty string, which a chart's <c>if</c> takes as true (AB#10485).
    /// </summary>
    internal static readonly string[] HelmFalseSpellings =
        ["n", "N", "no", "No", "NO", "false", "False", "FALSE", "off", "Off", "OFF"];

    /// <summary>The plain YAML spellings go-yaml v2 reads as true.</summary>
    internal static readonly string[] HelmTrueSpellings =
        ["y", "Y", "yes", "Yes", "YES", "true", "True", "TRUE", "on", "On", "ON"];

    /// <summary>The plain YAML spellings go-yaml v2 reads as null (besides the empty value).</summary>
    internal static readonly string[] HelmNullSpellings = ["~", "null", "Null", "NULL"];

    /// <summary>
    ///     True when an <c>ingress.enabled</c> value switches the Ingress on as Helm reads it: everything except a plain
    ///     (unquoted) false exactly as go-yaml v2 spells it (<see cref="HelmFalseSpellings" />), <c>0</c> or a null
    ///     (empty, <see cref="HelmNullSpellings" />). A quoted "false" or a case variant such as <c>fAlse</c> is a
    ///     non-empty string, which a chart's <c>if</c> takes as true (fails closed, AB#10485).
    /// </summary>
    internal static bool SwitchesIngressOn(YamlNode node)
    {
        if (node is not YamlScalarNode scalar)
        {
            return true;
        }

        var value = scalar.Value?.Trim() ?? string.Empty;
        if (scalar.Style != ScalarStyle.Plain)
        {
            return value.Length > 0;
        }

        return !(value.Length == 0 || value == "0" || HelmNullSpellings.Contains(value, StringComparer.Ordinal) ||
                 HelmFalseSpellings.Contains(value, StringComparer.Ordinal));
    }

    /// <summary>
    ///     True for a value that is no host as Helm reads it: empty, a go-yaml v2 bool or null spelling, or a number
    ///     (<c>hostNetwork: false</c>, <c>hostPort: 8080</c>). Everything else may name a host.
    /// </summary>
    internal static bool IsNonHostScalarText(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        return text.Length == 0 || HelmFalseSpellings.Contains(text, StringComparer.Ordinal) ||
               HelmTrueSpellings.Contains(text, StringComparer.Ordinal) ||
               HelmNullSpellings.Contains(text, StringComparer.Ordinal) ||
               double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);
    }

    /// <summary>
    ///     True for <c>redirectHosts</c>, the key the meshmakers-website chart renders one Ingress rule per listed host
    ///     from (AB#8193): a host source the guard reads as the workload's claims (AB#11834, comment 6803028).
    /// </summary>
    internal static bool IsRedirectHostsKey(string key) =>
        string.Equals(key.Replace("\\", string.Empty, StringComparison.Ordinal).Trim(), "redirectHosts",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     The host of a <c>redirectHosts</c> entry, or null when it is no bare host: the chart lower-cases the entry and
    ///     renders it as the Ingress host as written, so a scheme, path, port, user info, blank or wildcard is refused
    ///     (the value would name another host than it seems to, or none).
    /// </summary>
    internal static string? RedirectHostOf(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.IndexOfAny([':', '/', '?', '#', '@', '*', ' ', '\t', '[', ']']) >= 0)
        {
            return null;
        }

        return PublicHostOfValue(trimmed, string.Empty) is { } host && Normalize(trimmed) == host ? trimmed : null;
    }

    /// <summary>
    ///     True for a values key that may hold a host the guard does not read (AB#11834): a name containing "host" or
    ///     "domain" (<c>hostname</c>, <c>tailscale.hostnamePattern</c>, <c>tailscaleHostname</c>,
    ///     <c>previewIngress.domain</c>, <c>serviceDefaults.domain</c>) or <c>previewIngress</c> itself. The recognised
    ///     host keys (<c>publicUri</c>, the keys under an <c>ingress</c> section) are read before this applies;
    ///     <c>hostAliases</c> (pod /etc/hosts entries) is no route.
    /// </summary>
    internal static bool IsUnreadHostKey(string key)
    {
        var name = key.Replace("\\", string.Empty, StringComparison.Ordinal).Trim();
        if (string.Equals(name, "hostAliases", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(name, "previewIngress", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("host", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("domain", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     True for an unread host key that is refused whatever host it holds (AB#11834): <c>previewIngress</c> (the
    ///     chart renders <c>&lt;tenants[].id&gt;.&lt;domain&gt;</c>) and every host key in a Tailscale section or named
    ///     after it (<c>tailscale.hostname</c>, <c>tailscale.hostnamePattern</c>, <c>tailscaleHostname</c>): Tailscale
    ///     names are single labels, so the public-host test of <see cref="MayBeServedHost" /> would not see them.
    /// </summary>
    internal static bool IsAlwaysRefusedHostKey(string key, bool inTailscale)
    {
        var name = key.Replace("\\", string.Empty, StringComparison.Ordinal).Trim();
        return string.Equals(name, "previewIngress", StringComparison.OrdinalIgnoreCase) ||
               (IsUnreadHostKey(name) && (inTailscale || name.Contains("tailscale", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    ///     True when a value under an unread host key may name a host an Ingress serves: not a bool, null or number
    ///     (<see cref="IsNonHostScalarText" />), and not a cluster-internal name (a single label, an IP address, or a
    ///     name under <c>.svc</c>, <c>.cluster.local</c>, <c>.local</c> or <c>.internal</c>, also as the host of a URL or
    ///     with a port), such as <c>database.host: mongo.octo.svc</c>. Everything else counts (fails closed).
    /// </summary>
    internal static bool MayBeServedHost(string? value)
    {
        if (IsNonHostScalarText(value))
        {
            return false;
        }

        // A list (a,b or a;b) may be served when any of its parts may be (AB#11834, frozen case 4).
        return ValueParts(value!).Any(MayBeServedHostPart);
    }

    /// <summary>
    ///     The parts of a values text a chart may split into hosts (AB#11834, frozen case 4): split on ',' and ';', blanks
    ///     trimmed, empty parts dropped; backslashes read as slashes, so <c>\\host\path</c> and <c>/\host</c> are the
    ///     protocol-relative <c>//host/path</c> a browser follows.
    /// </summary>
    internal static IReadOnlyList<string> ValueParts(string value) =>
        value.Replace('\\', '/').Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    ///     The public hosts a values text names (AB#11834, value detection): every part of <see cref="ValueParts" /> read
    ///     by <see cref="PublicHostOfValue" />. <paramref name="unreadable" /> is true when a part of a list has no blank,
    ///     may be a served host (<see cref="MayBeServedHostPart" />) and still is no readable public host, such as a label
    ///     that is no valid DNS name: such a list fails closed.
    /// </summary>
    internal static IReadOnlyList<string> PublicHostsOfValue(string? value, string tenantId, out bool unreadable)
    {
        unreadable = false;
        if (IsNonHostScalarText(value))
        {
            return [];
        }

        var parts = ValueParts(value!);
        var hosts = new List<string>();
        foreach (var part in parts)
        {
            if (PublicHostOfValue(part, tenantId) is { } host)
            {
                hosts.Add(host);
            }
            else if (parts.Count > 1 && !part.Any(char.IsWhiteSpace) && MayBeServedHostPart(part) &&
                     !IsFileName(part))
            {
                unreadable = true;
            }
        }

        return hosts;
    }

    /// <summary>True for a bare value whose last label is a file name extension (<see cref="FileExtensions" />).</summary>
    private static bool IsFileName(string part) =>
        !part.Contains("//", StringComparison.Ordinal) &&
        FileExtensions.Contains(part.TrimEnd('/').Split('.')[^1].ToLowerInvariant());

    /// <summary>
    ///     The public host a values mapping key names (AB#11834, frozen case 4: a host used as a map key), or null: a URL
    ///     key (<c>https://host</c>, <c>//host</c>) or a bare host key (<c>shop.example.test</c>, with an optional port).
    ///     A key with any other slash (an annotation or label name such as <c>cert-manager.io/cluster-issuer</c>) or a
    ///     blank is no host.
    /// </summary>
    internal static string? HostOfKey(string key, string tenantId)
    {
        var name = key.Replace("\\.", ".", StringComparison.Ordinal).Trim();
        if (name.Length == 0 || !name.Contains('.') || name.Any(char.IsWhiteSpace))
        {
            return null;
        }

        var normalized = name.Replace('\\', '/');
        var isUrl = normalized.Contains("://", StringComparison.Ordinal) || normalized.StartsWith("//", StringComparison.Ordinal);
        if (!isUrl && normalized.Contains('/'))
        {
            return null;
        }

        return PublicHostOfValue(normalized, tenantId);
    }

    /// <summary>
    ///     The segments of a value override path split on the dots that are not escaped (<c>a.shop\.example\.test.b</c>
    ///     gives <c>a</c>, <c>shop.example.test</c>, <c>b</c>), list indexes dropped.
    /// </summary>
    internal static IEnumerable<string> EscapedPathSegments(string path)
    {
        var current = new System.Text.StringBuilder();
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] == '\\' && i + 1 < path.Length && path[i + 1] == '.')
            {
                current.Append('.');
                i++;
            }
            else if (path[i] == '.')
            {
                yield return SegmentName(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(path[i]);
            }
        }

        yield return SegmentName(current.ToString());
    }

    /// <summary>One part of <see cref="MayBeServedHost" />: a protocol-relative <c>//host</c> is read as that host.</summary>
    private static bool MayBeServedHostPart(string part)
    {
        var host = part.Trim();
        if (host.StartsWith("//", StringComparison.Ordinal))
        {
            host = host[2..];
        }

        var scheme = host.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            host = host[(scheme + 3)..];
        }

        var end = host.IndexOfAny(['/', '?', '#']);
        if (end >= 0)
        {
            host = host[..end];
        }

        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out _))
        {
            return false;
        }

        var colon = host.LastIndexOf(':');
        if (colon >= 0 && host[(colon + 1)..].All(char.IsAsciiDigit))
        {
            host = host[..colon];
        }

        host = host.TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0 || System.Net.IPAddress.TryParse(host, out _))
        {
            return false;
        }

        return host.Contains('.') &&
               !new[] { ".svc", ".cluster.local", ".local", ".internal" }.Any(s =>
                   host.EndsWith(s, StringComparison.Ordinal));
    }

    /// <summary>
    ///     Keys whose values (and everything below them) are no hosts a chart renders as a route, so value detection
    ///     skips them (AB#11834): container image coordinates and versions, e-mail addresses, file and mount paths.
    /// </summary>
    private static readonly HashSet<string> ValueSafeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "image", "images", "repository", "registry", "tag", "digest", "version", "appVersion", "pullPolicy",
        "imagePullSecrets"
    };

    /// <summary>True for a values key value detection skips (<see cref="ValueSafeKeys" />, *email*, *path, *file, *files).</summary>
    internal static bool IsValueSafeKey(string key)
    {
        var name = key.Replace("\\", string.Empty, StringComparison.Ordinal).Trim();
        return ValueSafeKeys.Contains(name) ||
               name.Contains("email", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith("path", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith("file", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith("files", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>File name extensions a bare value without a scheme ends with that are no top-level domain in use here.</summary>
    private static readonly HashSet<string> FileExtensions = new(StringComparer.Ordinal)
    {
        "json", "yaml", "yml", "txt", "xml", "conf", "cfg", "ini", "properties", "toml", "env", "log", "pem", "crt",
        "key", "csv", "sql", "tpl", "html", "htm", "css", "js", "ts", "py", "sh", "md", "dll", "exe", "zip", "tar", "gz",
        "png", "jpg", "svg"
    };

    /// <summary>
    ///     The normalised public host a values text names (AB#11834, value detection), or null: a URL
    ///     (<c>&lt;scheme&gt;://[user@]&lt;host&gt;[:port][/...]</c>) or a bare <c>&lt;host&gt;[:port][/...]</c> whose
    ///     host is a DNS name of at least two labels with an alphabetic top-level label. Not a host: bools, nulls and
    ///     numbers, text with blanks, e-mail addresses, absolute paths, IP addresses, file names
    ///     (<see cref="FileExtensions" />, bare values only) and cluster-internal names (<c>.svc</c>,
    ///     <c>.cluster.local</c>, <c>.local</c>, <c>.internal</c>, <c>localhost</c>). A chart-side <c>{tenant}</c> /
    ///     <c>{tenantId}</c> placeholder is read as the deploying tenant (the chart fills in its own tenant).
    /// </summary>
    internal static string? PublicHostOfValue(string? value, string tenantId)
    {
        if (IsNonHostScalarText(value))
        {
            return null;
        }

        var text = value!.Trim();
        if (text.Any(char.IsWhiteSpace))
        {
            return null;
        }

        text = text.Replace("{tenantId}", tenantId, StringComparison.OrdinalIgnoreCase)
            .Replace("{tenant}", tenantId, StringComparison.OrdinalIgnoreCase)
            .Replace('\\', '/');

        var schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        var hasScheme = schemeEnd >= 0;
        string host;
        if (text.StartsWith("//", StringComparison.Ordinal))
        {
            // A protocol-relative URL (//host/path, also \\host and /\host): a browser follows it to that host
            // (AB#11834, frozen case 4).
            hasScheme = true;
            host = text[2..];
        }
        else if (hasScheme)
        {
            var scheme = text[..schemeEnd];
            if (scheme.Length == 0 || !scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
            {
                return null;
            }

            host = text[(schemeEnd + 3)..];
        }
        else
        {
            if (text.StartsWith('/') || text.StartsWith('.'))
            {
                return null;
            }

            host = text;
        }

        var end = host.IndexOfAny(['/', '?', '#']);
        if (end >= 0)
        {
            host = host[..end];
        }

        var at = host.LastIndexOf('@');
        if (at >= 0)
        {
            if (!hasScheme)
            {
                return null; // an e-mail address
            }

            host = host[(at + 1)..];
        }

        if (host.StartsWith('['))
        {
            return null; // an IPv6 address
        }

        var colon = host.LastIndexOf(':');
        if (colon >= 0)
        {
            if (!host[(colon + 1)..].All(char.IsAsciiDigit))
            {
                return null;
            }

            host = host[..colon];
        }

        if (System.Net.IPAddress.TryParse(host, out _) || Normalize(host) is not { } normalized)
        {
            return null;
        }

        var labels = normalized.Split('.');
        if (labels.Length < 2 || labels.Any(l => l.Length is 0 or > 63 || l.StartsWith('-') || l.EndsWith('-') ||
                                                 !l.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')))
        {
            return null;
        }

        var top = labels[^1];
        if (!(top.StartsWith("xn--", StringComparison.Ordinal) || (top.Length >= 2 && top.All(char.IsAsciiLetterLower))) ||
            (!hasScheme && FileExtensions.Contains(top)) || top == "localhost" ||
            new[] { ".svc", ".cluster.local", ".local", ".internal" }.Any(s =>
                normalized.EndsWith(s, StringComparison.Ordinal)))
        {
            return null;
        }

        return normalized;
    }

    /// <summary>
    ///     The first labels of the platform hosts every tenant's apps call (cluster scan of AB#11834, comments 6802762
    ///     and 6803028): the platform services, Refinery Studio, the AI service and the MCP service next to the
    ///     asset repository, identity, bots, communication and reporting hosts. They count only under a configured
    ///     platform domain; the hosts of the configured service URLs count as well (<see cref="PlatformServiceHosts" />).
    /// </summary>
    private static readonly HashSet<string> PlatformHostLabels = new(StringComparer.Ordinal)
    {
        SharedAdapterLabel, "assets", "connect", "bots", "communication", "reporting", "platform", "studio", "ai",
        "mcp"
    };

    /// <summary>
    ///     The normalised hosts of the configured service URLs (<c>{{service.NAME}}</c>, e.g. the identity, platform
    ///     services or AI service URL of the cluster): platform hosts every tenant's apps may name in a value.
    /// </summary>
    internal static IReadOnlyList<string> PlatformServiceHosts(IWorkloadTemplateResolver resolver) =>
        resolver.AvailableServiceUrls.Values
            .Select(url => PublicHostOfValue(url, string.Empty))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>Fixed public hosts outside the platform domains that apps link to (privacy and terms pages).</summary>
    private static readonly HashSet<string> SharedPublicHosts = new(StringComparer.Ordinal) { "www.meshmakers.io" };

    /// <summary>
    ///     True for a host a value may name although the workload does not claim it (AB#11834, the shared hosts of the
    ///     cluster scans, comments 6802762 and 6803028): the hosts of the configured service URLs
    ///     (<paramref name="serviceHosts" />); under a configured platform domain the shared adapter hosts
    ///     (<c>adapter</c>, <c>adapter-&lt;type&gt;</c>), the platform hosts (<c>assets</c>, <c>connect</c>, <c>bots</c>,
    ///     <c>communication</c>, <c>reporting</c>, <c>platform</c>, <c>studio</c>, <c>ai</c>, <c>mcp</c>), the Energy app
    ///     hosts (<c>energy</c>, <c>energy-*</c>) and the deploying tenant's own <c>&lt;tenant&gt;-adapter</c> and
    ///     <c>data-&lt;tenant&gt;</c> hosts; and <c>www.meshmakers.io</c>. Hosts of another tenant's data app or adapter
    ///     and every other host are not.
    /// </summary>
    internal static bool IsSharedValueHost(string normalizedHost, string tenantId, IReadOnlyList<string> platformDomains,
        IReadOnlyList<string>? serviceHosts = null)
    {
        if (SharedPublicHosts.Contains(normalizedHost) || (serviceHosts?.Contains(normalizedHost) ?? false))
        {
            return true;
        }

        var dot = normalizedHost.IndexOf('.');
        if (dot <= 0 || !platformDomains.Contains(normalizedHost[(dot + 1)..]))
        {
            return false;
        }

        var label = normalizedHost[..dot];
        var owner = tenantId.ToLowerInvariant();
        return PlatformHostLabels.Contains(label) || IsAdapterTypeHost(normalizedHost, platformDomains) ||
               label == "energy" || label.StartsWith("energy-", StringComparison.Ordinal) ||
               label == owner + "-adapter" || label == ReservedDataPrefix + owner;
    }

    /// <summary>The name of a values path segment without its index (<c>hosts[0]</c> is <c>hosts</c>).</summary>
    private static string SegmentName(string segment)
    {
        var text = segment.Replace("\\", string.Empty, StringComparison.Ordinal).Trim();
        var bracket = text.IndexOf('[');
        return (bracket >= 0 ? text[..bracket] : text).Trim();
    }

    /// <summary>What a <c>Values</c> override path addresses, split the way the operator splits it (on every dot).</summary>
    private sealed record OverridePathShape(bool IsIngress, bool IsIngressEnabled, bool IsPublicUri,
        bool IsTenantListId, string SectionPrefix, string? RefusedHostKey, bool AlwaysRefused,
        bool IsRedirectHosts = false)
    {
        internal static OverridePathShape Of(string path)
        {
            var segments = path.Split('.');
            var names = segments.Select(SegmentName).ToArray();
            var ingressIndex = Array.FindIndex(names, n => string.Equals(n, "ingress", StringComparison.OrdinalIgnoreCase));
            if (ingressIndex < 0 && names[0].StartsWith("ingress", StringComparison.OrdinalIgnoreCase))
            {
                ingressIndex = 0;
            }

            var isIngress = ingressIndex >= 0;
            var isPublicUri = !isIngress &&
                              string.Equals(names[^1], "publicUri", StringComparison.OrdinalIgnoreCase);
            var sectionEnd = isIngress ? ingressIndex : isPublicUri ? names.Length - 1 : names.Length;
            var prefix = string.Join('.', segments[..sectionEnd].Select(s => s.Trim()));
            var isEnabled = isIngress && names.Length == ingressIndex + 2 &&
                            string.Equals(names[^1], "enabled", StringComparison.OrdinalIgnoreCase);
            // The tenant id of a tenants entry in every form the operator writes (AB#11834): the list form
            // worker.tenants[0].id and the mapping form worker.tenants.<key>.id (the operator splits the path on every
            // dot, so this builds worker: {tenants: {<key>: {id: ...}}}, and a chart's range over worker.tenants reads
            // the id of every map value), also worker.tenants.id.
            var isTenantListId = names.Length >= 2 &&
                                 string.Equals(names[^1], "id", StringComparison.OrdinalIgnoreCase) &&
                                 (string.Equals(names[^2], "tenants", StringComparison.OrdinalIgnoreCase) ||
                                  (names.Length >= 3 &&
                                   string.Equals(names[^3], "tenants", StringComparison.OrdinalIgnoreCase)));

            // redirectHosts (meshmakers-website, AB#8193) is a host source the guard reads as claims (AB#11834).
            var redirectIndex = Array.FindIndex(names, IsRedirectHostsKey);
            if (redirectIndex >= 0 && names[..redirectIndex].Any(n =>
                    n.Contains("tailscale", StringComparison.OrdinalIgnoreCase)))
            {
                redirectIndex = -1; // under a Tailscale section every host key stays refused
            }

            if (!isIngress && redirectIndex >= 0)
            {
                sectionEnd = Math.Min(sectionEnd, redirectIndex);
            }

            string? refused = null;
            var always = false;
            if (!names.Any(n => string.Equals(n, "hostAliases", StringComparison.OrdinalIgnoreCase)))
            {
                for (var i = 0; i < sectionEnd && refused == null; i++)
                {
                    if (!IsUnreadHostKey(names[i]))
                    {
                        continue;
                    }

                    refused = names[i];
                    always = IsAlwaysRefusedHostKey(names[i], names[..i].Any(n =>
                        n.Contains("tailscale", StringComparison.OrdinalIgnoreCase)));
                }
            }

            return new OverridePathShape(isIngress, isEnabled, isPublicUri, isTenantListId, prefix, refused, always,
                !isIngress && redirectIndex >= 0 && refused == null);
        }
    }

    /// <summary>
    ///     Reads a ValuesYaml document for the hosts it sets, at any depth (AB#11834): every <c>publicUri</c> and every
    ///     <c>ingress</c> section, with the values path of its parent as the section; refuses host sources the guard does
    ///     not read (<see cref="IsUnreadHostKey" />), a <c>tenants</c> list naming another tenant and ingress-nginx
    ///     server configuration keys anywhere. It keeps reading after a refusal, so the hosts still count as claims.
    /// </summary>
    private sealed class ValuesWalk(string tenantId, List<string> hosts, List<string> schemeLess,
        HashSet<string> switchedOn, HashSet<string> withHost, List<(string Path, string Host)> valueHosts)
    {
        internal string? Error { get; private set; }

        private void Fail(string reason) => Error ??= reason;

        private static string Child(string prefix, string key) => prefix.Length == 0 ? key : $"{prefix}.{key}";

        internal void Walk(YamlNode node, string prefix, int depth, bool inTailscale = false, string key = "",
            bool safe = false)
        {
            if (depth > MaxValuesYamlDepth)
            {
                Fail("its ValuesYaml is nested too deeply to read the hosts it sets");
                return;
            }

            switch (node)
            {
                case YamlMappingNode mapping:
                    foreach (var (keyNode, valueNode) in mapping.Children)
                    {
                        var childKey = (keyNode as YamlScalarNode)?.Value ?? string.Empty;
                        // A host used as a mapping key (sites: {shop.example.test: ...}) is a host a chart may render
                        // (AB#11834, frozen case 4): it is checked like a value, at every depth.
                        if (!safe && HostOfKey(childKey, tenantId) is { } keyHost)
                        {
                            valueHosts.Add((Child(prefix, childKey.Trim()), keyHost));
                        }

                        ReadKey(childKey.Trim(), valueNode, prefix, depth, inTailscale, safe);
                    }

                    break;
                case YamlSequenceNode sequence:
                    for (var i = 0; i < sequence.Children.Count; i++)
                    {
                        Walk(sequence.Children[i], $"{prefix}[{i}]", depth + 1, inTailscale, key, safe);
                    }

                    break;
                case YamlScalarNode scalar when !safe && key.Length > 0:
                    // Value detection (AB#11834, frozen case 4): a value under a key the check does not read that names
                    // a public host or URL is a host a chart may render; it is refused unless the workload claims it
                    // itself or it is a shared platform host (checked once all hosts are read).
                    var scalarHosts = PublicHostsOfValue(scalar.Value, tenantId, out var unreadableList);
                    foreach (var valueHost in scalarHosts)
                    {
                        valueHosts.Add((prefix, valueHost));
                    }

                    if (unreadableList)
                    {
                        Fail($"its ValuesYaml sets '{prefix}' to a list with a host the hostname check cannot read, " +
                             "which is not allowed");
                    }

                    break;
            }
        }

        private void ReadKey(string key, YamlNode value, string prefix, int depth, bool inTailscale, bool safe)
        {
            var path = Child(prefix, key);
            if (IsServerConfigAnnotation(key))
            {
                Fail($"its ValuesYaml sets '{path}', which would add hosts or server configuration to an Ingress");
                return;
            }

            if (string.Equals(key, "hostAliases", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(key, "publicUri", StringComparison.OrdinalIgnoreCase))
            {
                ReadPublicUri(value, prefix, path);
                return;
            }

            if (string.Equals(key, "ingress", StringComparison.OrdinalIgnoreCase) && value is YamlMappingNode section)
            {
                if (section.Children.Any(c =>
                        string.Equals((c.Key as YamlScalarNode)?.Value?.Trim(), "enabled",
                            StringComparison.OrdinalIgnoreCase) && SwitchesIngressOn(c.Value)))
                {
                    switchedOn.Add(prefix);
                }

                var before = hosts.Count;
                if (CollectIngressHosts(section, null, hosts, 0) is { } ingressError)
                {
                    Fail(prefix.Length == 0 ? ingressError : $"{ingressError} (in {path})");
                }

                if (hosts.Count > before)
                {
                    withHost.Add(prefix);
                }

                return;
            }

            // Under a Tailscale section every host key stays refused (single-label names, IsAlwaysRefusedHostKey).
            if (IsRedirectHostsKey(key) && !inTailscale)
            {
                ReadRedirectHosts(value, path);
                return;
            }

            if (IsUnreadHostKey(key) && HoldsValue(value, IsAlwaysRefusedHostKey(key, inTailscale)))
            {
                Fail($"its ValuesYaml sets '{path}', a host the hostname check does not read, which is not allowed");
                return;
            }

            if (string.Equals(key, "tenants", StringComparison.OrdinalIgnoreCase))
            {
                CheckTenants(value, prefix, path);
            }

            Walk(value, path, depth + 1,
                inTailscale || key.Contains("tailscale", StringComparison.OrdinalIgnoreCase), key,
                safe || IsValueSafeKey(key));
        }

        /// <summary>
        ///     A <c>tenants</c> list or map must name only the deploying tenant (AB#11834): in the list form every item, in
        ///     the mapping form (<c>worker.tenants: {x: {id: acme}}</c>, which a chart's <c>range</c> reads like a list) every
        ///     value that has an <c>id</c>. Under <c>worker</c> (octo-mesh-ai renders hosts and Tailscale names from
        ///     <c>worker.tenants</c>) an entry without an id or one that is no mapping fails closed as well; elsewhere a map
        ///     keyed by tenant id without <c>id</c> values (<c>ai.sessionTranscripts.tenants</c>) is no tenant list.
        /// </summary>
        private void CheckTenants(YamlNode value, string prefix, string path)
        {
            var underWorker = string.Equals(LastPrefixSegment(prefix), "worker", StringComparison.OrdinalIgnoreCase);
            var entries = value switch
            {
                YamlSequenceNode sequence => sequence.Children.Select(c => (Entry: c, Strict: true)).ToList(),
                YamlMappingNode mapping => mapping.Children.Select(c => (Entry: c.Value, Strict: underWorker)).ToList(),
                _ => []
            };

            foreach (var (entry, strict) in entries)
            {
                if (entry is not YamlMappingNode item)
                {
                    if (strict && (value is YamlMappingNode || entry is not YamlScalarNode))
                    {
                        Fail($"its ValuesYaml '{path}' names another tenant or none, which is not allowed");
                    }

                    continue;
                }

                var id = item.Children.FirstOrDefault(c =>
                    string.Equals((c.Key as YamlScalarNode)?.Value?.Trim(), "id", StringComparison.OrdinalIgnoreCase)).Value;
                if (id == null && !strict)
                {
                    continue;
                }

                if (id is not YamlScalarNode { Value: { } text } ||
                    !string.Equals(text.Trim(), tenantId, StringComparison.OrdinalIgnoreCase))
                {
                    Fail($"its ValuesYaml '{path}' names another tenant or none, which is not allowed");
                }
            }
        }

        private static string LastPrefixSegment(string prefix)
        {
            var dot = prefix.LastIndexOf('.');
            return SegmentName(dot >= 0 ? prefix[(dot + 1)..] : prefix);
        }

        /// <summary>
        ///     The hosts of a <c>redirectHosts</c> list (meshmakers-website chart: one Ingress rule per host, AB#8193)
        ///     are hosts this workload serves, so they are its claims and go through the same rules as its other hosts
        ///     (AB#11834, comment 6803028): a host another tenant's active workload serves or one reserved for another
        ///     tenant is refused, the owner's own hosts pass. Only a list of bare hosts is read; anything else (a
        ///     scalar, a mapping, an entry that is no bare host) fails closed. Empty and null entries are skipped, as the
        ///     chart skips them.
        /// </summary>
        private void ReadRedirectHosts(YamlNode value, string path)
        {
            switch (value)
            {
                case YamlScalarNode { Value: var text } when string.IsNullOrWhiteSpace(text) || IsYamlNullSpelling(text):
                    return;
                case YamlSequenceNode sequence:
                    foreach (var entry in sequence.Children)
                    {
                        if (entry is YamlScalarNode { Value: var item } &&
                            (string.IsNullOrWhiteSpace(item) || IsYamlNullSpelling(item)))
                        {
                            continue;
                        }

                        if (entry is YamlScalarNode { Value: { } hostText } && RedirectHostOf(hostText) is { } host)
                        {
                            hosts.Add(host);
                        }
                        else
                        {
                            Fail($"its ValuesYaml {path} must list bare hosts only");
                        }
                    }

                    return;
                default:
                    Fail($"its ValuesYaml {path} must list bare hosts only");
                    return;
            }
        }

        private void ReadPublicUri(YamlNode value, string prefix, string path)
        {
            if (value is not YamlScalarNode { Value: var uri })
            {
                Fail($"its ValuesYaml {path} must be https://<host> or a bare <host>");
                return;
            }

            if (string.IsNullOrWhiteSpace(uri) || IsYamlNullSpelling(uri))
            {
                Fail($"its ValuesYaml sets an empty {path}, which would route every host");
            }
            else if (HostOfPublicUri(uri) is { } publicHost)
            {
                hosts.Add(publicHost);
                withHost.Add(prefix);
            }
            else if (HostOfSchemeLessPublicUri(uri) is { } bareHost)
            {
                hosts.Add(bareHost);
                schemeLess.Add(uri);
                withHost.Add(prefix);
            }
            else
            {
                Fail($"its ValuesYaml {path} must be https://<host> or a bare <host>, not '{uri}'");
            }
        }

        /// <summary>
        ///     True when a value under an unread host key may name a host: with <paramref name="always" /> anything but an
        ///     empty, bool, null or number value (and <c>previewIngress</c> whenever it is not empty), otherwise a value
        ///     <see cref="MayBeServedHost" /> takes for a host, at any depth below the key.
        /// </summary>
        private static bool HoldsValue(YamlNode value, bool always) => value switch
        {
            YamlScalarNode scalar when scalar.Style != ScalarStyle.Plain =>
                always ? !string.IsNullOrWhiteSpace(scalar.Value) : MayBeServedHost(scalar.Value),
            YamlScalarNode scalar => always ? !IsNonHostScalarText(scalar.Value) : MayBeServedHost(scalar.Value),
            YamlMappingNode mapping => always
                ? mapping.Children.Count > 0
                : mapping.Children.Any(c => HoldsValue(c.Value, false)),
            YamlSequenceNode sequence => always
                ? sequence.Children.Count > 0
                : sequence.Children.Any(c => HoldsValue(c, false)),
            _ => true
        };
    }

    /// <summary>
    ///     The host of a <c>publicUri</c> as the charts derive it (<c>replace "https://" "" | trimSuffix "/"</c>), or null
    ///     when the value is not exactly <c>https://&lt;host&gt;</c> with an optional trailing slash.
    /// </summary>
    internal static string? HostOfPublicUri(string value)
    {
        const string scheme = "https://";
        var text = value.Trim();
        if (!text.StartsWith(scheme, StringComparison.Ordinal))
        {
            return null;
        }

        var host = text.Replace(scheme, string.Empty, StringComparison.Ordinal);
        if (host.EndsWith('/'))
        {
            host = host[..^1];
        }

        return host.Length == 0 || host.IndexOfAny([':', '/', '@', '?', '#', ' ', '\\']) >= 0 ||
               text.IndexOf(scheme, scheme.Length, StringComparison.Ordinal) >= 0
            ? null
            : host;
    }

    /// <summary>
    ///     The host of a <c>publicUri</c> written as a bare host without a scheme (<c>accounting.example.com</c>,
    ///     optionally a trailing slash), read as <c>https://&lt;host&gt;</c>; null when the value carries a scheme, a
    ///     port, a path, userinfo, a query, a fragment or whitespace, or has a single label only (a YAML <c>null</c>,
    ///     <c>true</c> or number is no host). The charts' <c>replace "https://" "" | trimSuffix "/"</c> leaves such a
    ///     value as it is, so the Ingress host is exactly the host returned here. Whether it is a valid DNS name is
    ///     decided by <see cref="Normalize" /> afterwards (fails closed).
    /// </summary>
    internal static string? HostOfSchemeLessPublicUri(string value)
    {
        var host = value.Trim();
        if (host.EndsWith('/'))
        {
            host = host[..^1];
        }

        return host.Length == 0 || host.IndexOfAny([':', '/', '@', '?', '#', '\\']) >= 0 ||
               host.Any(char.IsWhiteSpace) || !host.TrimEnd('.').Contains('.')
            ? null
            : host;
    }

    /// <summary>
    ///     The keys the guard reads by name, in the one spelling Helm reads (Helm keys are case-sensitive): anywhere, and
    ///     in addition inside an ingress section and inside a tenants entry (AB#11834, review app on fbcdb0fb).
    /// </summary>
    private static readonly string[] GuardedKeys = ["publicUri", "ingress", "redirectHosts", "tenants", "previewIngress"];

    private static readonly string[] GuardedIngressKeys = ["host", "hosts", "tls", "enabled"];

    private static readonly string[] GuardedTenantEntryKeys = ["id"];

    /// <summary>
    ///     The spelling a chart reads when <paramref name="key" /> is a guarded key (<see cref="GuardedKeys" />) written
    ///     another way (other case, blanks around it: <c>Host</c>, <c>" host"</c>, <c>Id</c>, <c>PublicUri</c>), else
    ///     null. The guard reads such a key case-insensitively, the chart does not, so it fails closed.
    /// </summary>
    internal static string? MisspeltGuardedKey(string key, bool inIngress, bool tenantEntry)
    {
        var trimmed = key.Trim();
        var candidates = GuardedKeys.AsEnumerable();
        if (inIngress)
        {
            candidates = candidates.Concat(GuardedIngressKeys);
        }

        if (tenantEntry)
        {
            candidates = candidates.Concat(GuardedTenantEntryKeys);
        }

        return candidates.FirstOrDefault(c => string.Equals(trimmed, c, StringComparison.OrdinalIgnoreCase) &&
                                              !string.Equals(key, c, StringComparison.Ordinal));
    }

    /// <summary>
    ///     The first reason a ValuesYaml document's keys leave the value a chart reads unknown, else null (AB#11834,
    ///     review app on fbcdb0fb): two keys of one mapping that differ only in case or blanks (<c>{Id: own, id: acme}</c>
    ///     - the guard reads one, the chart the other) or a guarded key spelt another way than the chart reads it
    ///     (<see cref="MisspeltGuardedKey" />). Fails closed past 64 levels.
    /// </summary>
    internal static string? FindMisspeltKey(YamlNode node, int depth, bool inIngress = false, bool tenantEntry = false,
        bool tenantsValue = false)
    {
        if (depth > 64)
        {
            return "its ValuesYaml is nested too deeply to read the keys it sets";
        }

        switch (node)
        {
            case YamlMappingNode mapping:
                var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var keyNode in mapping.Children.Keys)
                {
                    var name = (keyNode as YamlScalarNode)?.Value ?? string.Empty;
                    if (seen.TryGetValue(name.Trim(), out var earlier))
                    {
                        return $"its ValuesYaml sets both '{earlier}' and '{name}', keys that differ only in case or " +
                               "blanks, so the value a chart reads is unknown";
                    }

                    seen[name.Trim()] = name;
                }

                foreach (var (keyNode, valueNode) in mapping.Children)
                {
                    var name = (keyNode as YamlScalarNode)?.Value ?? string.Empty;
                    if (MisspeltGuardedKey(name, inIngress, tenantEntry) is { } canonical)
                    {
                        return $"its ValuesYaml sets '{name}' where a chart reads '{canonical}' (Helm keys are " +
                               "case-sensitive), so the hosts it sets are not read safely";
                    }

                    if (FindMisspeltKey(valueNode, depth + 1,
                            inIngress || string.Equals(name, "ingress", StringComparison.Ordinal),
                            tenantsValue, string.Equals(name, "tenants", StringComparison.Ordinal)) is { } reason)
                    {
                        return reason;
                    }
                }

                return null;
            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                {
                    if (FindMisspeltKey(child, depth + 1, inIngress, tenantsValue) is { } reason)
                    {
                        return reason;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    /// <summary>
    ///     Why a value override path leaves the value a chart reads unknown, else null (AB#11834, review app on
    ///     fbcdb0fb): a guarded key spelt another way than the chart reads it (<see cref="MisspeltGuardedKey" />,
    ///     <c>ingress.hosts[0].Host</c>, <c>worker.tenants[0].Id</c>), a merge key segment (<c>&lt;&lt;</c>), or ingress
    ///     hosts in mapping form (<c>ingress.hosts.&lt;host&gt;.paths[0]</c>), which a chart renders host-less.
    /// </summary>
    internal static string? MisspeltOverridePath(string path)
    {
        var segments = path.Split('.');
        var inIngress = false;
        var tenantsAt = -10;
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            var bracket = segment.IndexOf('[');
            var name = bracket >= 0 ? segment[..bracket] : segment;
            if (name.Trim() == "<<")
            {
                return "uses the YAML merge key '<<', which Helm may resolve, so the hosts it sets are not read safely";
            }

            if (MisspeltGuardedKey(name, inIngress, i > tenantsAt && i <= tenantsAt + 2) is { } canonical)
            {
                return $"sets '{name.Trim()}' where a chart reads '{canonical}' (Helm keys are case-sensitive), so " +
                       "the hosts it sets are not read safely";
            }

            if (inIngress && bracket < 0 && i < segments.Length - 1 &&
                string.Equals(name.Trim(), "hosts", StringComparison.OrdinalIgnoreCase))
            {
                return "lists ingress hosts as a mapping, which a chart renders as hosts items without a 'host', " +
                       "which would route every host";
            }

            if (string.Equals(name, "ingress", StringComparison.Ordinal))
            {
                inIngress = true;
            }

            if (string.Equals(name, "tenants", StringComparison.Ordinal))
            {
                tenantsAt = i;
            }
        }

        return null;
    }

    /// <summary>True for an Energy app host (<c>energy</c>, <c>energy-*</c>) under a configured platform domain.</summary>
    internal static bool IsEnergyAppHost(string normalizedHost, IReadOnlyList<string> platformDomains)
    {
        var dot = normalizedHost.IndexOf('.');
        if (dot <= 0 || !platformDomains.Contains(normalizedHost[(dot + 1)..]))
        {
            return false;
        }

        var label = normalizedHost[..dot];
        return label == "energy" || label.StartsWith("energy-", StringComparison.Ordinal);
    }

    /// <summary>
    ///     True when any node carries an explicit YAML tag (<c>!!binary</c>, <c>!!str</c>, <c>!</c>, a custom or
    ///     <c>%TAG</c> handle): Helm resolves tags, this reader would read the raw text (AB#10485). Fails closed past
    ///     64 levels.
    /// </summary>
    internal static bool UsesExplicitYamlTag(YamlNode node, int depth)
    {
        if (depth > 64 || !node.Tag.IsEmpty)
        {
            return true;
        }

        return node switch
        {
            YamlMappingNode mapping => mapping.Children.Any(child =>
                UsesExplicitYamlTag(child.Key, depth + 1) || UsesExplicitYamlTag(child.Value, depth + 1)),
            YamlSequenceNode sequence => sequence.Children.Any(child => UsesExplicitYamlTag(child, depth + 1)),
            _ => false
        };
    }

    internal static bool UsesAnchorsOrMergeKeys(YamlNode node, int depth)
    {
        if (depth > 64 || !node.Anchor.IsEmpty)
        {
            return true;
        }

        return node switch
        {
            YamlMappingNode mapping => mapping.Children.Any(child =>
                child.Key is YamlScalarNode { Value: "<<" } ||
                UsesAnchorsOrMergeKeys(child.Key, depth + 1) || UsesAnchorsOrMergeKeys(child.Value, depth + 1)),
            YamlSequenceNode sequence => sequence.Children.Any(child => UsesAnchorsOrMergeKeys(child, depth + 1)),
            _ => false
        };
    }
}

/// <summary>The outcome of <see cref="IWorkloadHostnameClaimGuard.CheckAsync" />.</summary>
/// <param name="Refusal">Set when the deploy must be refused; it is refused without changing the workload's state.</param>
/// <param name="Unverifiable">Set when the owners cannot be read now (refused without changing the workload's state).</param>
public sealed record HostnameClaimCheck(string? Refusal, string? Unverifiable)
{
    /// <summary>The deploy may go ahead.</summary>
    public static readonly HostnameClaimCheck Allowed = new(null, null);
}

/// <summary>
///     Refuses a workload deploy that would serve a public hostname of another tenant or one reserved for another
///     tenant's data app (AB#10305). Called at every deploy, explicit or reconciliation, before anything reaches the
///     operator.
/// </summary>
public interface IWorkloadHostnameClaimGuard
{
    /// <summary>Checks every public host <paramref name="workload" /> of <paramref name="tenantId" /> would serve.</summary>
    Task<HostnameClaimCheck> CheckAsync(string tenantId, RtDeployableWorkload workload,
        CancellationToken cancellationToken = default);
}

/// <summary>
///     Default <see cref="IWorkloadHostnameClaimGuard" />: reads the workloads of every enabled tenant live, so a claim
///     made a moment ago counts too (the activator index refreshes only every few minutes). Fails closed: while another
///     tenant's workloads cannot be read the deploy is refused, without marking the workload as failed.
/// </summary>
internal sealed class WorkloadHostnameClaimGuard(
    ILogger<WorkloadHostnameClaimGuard> logger,
    IAdapterCache adapterCache,
    ICommunicationRepository communicationRepository,
    IWorkloadTemplateResolver templateResolver) : IWorkloadHostnameClaimGuard
{
    public async Task<HostnameClaimCheck> CheckAsync(string tenantId, RtDeployableWorkload workload,
        CancellationToken cancellationToken = default)
    {
        var own = WorkloadHostnameClaims.HostsOf(tenantId, workload, templateResolver);
        if (own.Error != null)
        {
            return new HostnameClaimCheck(own.Error, null);
        }

        var sharedAppValueHosts = own.SharedAppValueHosts ?? [];
        if (own.Hosts.Count == 0 && sharedAppValueHosts.Count == 0)
        {
            return Allowed();
        }

        var domains = WorkloadHostnameClaims.PlatformDomains(templateResolver);
        var mine = WorkloadHostnameClaims.ClaimOf(tenantId, workload);
        foreach (var host in own.Hosts)
        {
            if (!WorkloadHostnameClaims.ReservedPrefixAllows(host, tenantId, domains))
            {
                return new HostnameClaimCheck(
                    $"the hostname '{host}' is reserved for the data app of another tenant", null);
            }

            // The shared adapter host is told apart by the /<tenantId> path: only adapters, and only without their own
            // ingress path or tenant id in the values, may serve it - also while no other adapter is active there.
            if (WorkloadHostnameClaims.IsSharedAdapterHost(host, domains))
            {
                if (!mine.IsAdapter)
                {
                    return new HostnameClaimCheck($"the hostname '{host}' is the shared adapter host, for adapters only",
                        null);
                }

                if (own.SetsTenantRouting)
                {
                    return new HostnameClaimCheck(
                        $"a workload on the shared adapter host '{host}' must not set an ingress path or the tenant id in its values",
                        null);
                }
            }
        }

        var others = new Dictionary<string, List<HostnameClaim>>(StringComparer.Ordinal);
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
                    "[{TenantId}] Could not read the workloads of tenant '{OtherTenantId}' to check the hostname(s) {Hosts}",
                    tenantId, otherTenantId, string.Join(", ", own.Hosts));
                // The other tenant's id stays in the log: the message reaches the deploying tenant.
                return new HostnameClaimCheck(null,
                    "the owners of its public hostname(s) cannot be checked right now; deploy again later");
            }

            foreach (var other in workloads)
            {
                var claim = WorkloadHostnameClaims.ClaimOf(otherTenantId, other);
                IReadOnlyList<string> otherHosts;
                try
                {
                    otherHosts = WorkloadHostnameClaims.HostsOf(otherTenantId, other, templateResolver).Hosts;
                }
                catch (Exception e)
                {
                    // Another tenant's stored values must never abort this tenant's check: its hosts are unknown, so
                    // the check cannot be completed now (fails closed, without naming the tenant to the caller).
                    logger.LogWarning(e,
                        "[{TenantId}] Could not read the hosts of workload '{WorkloadRtId}' of tenant '{OtherTenantId}'",
                        tenantId, other.RtId, otherTenantId);
                    return new HostnameClaimCheck(null,
                        "the owners of its public hostname(s) cannot be checked right now; deploy again later");
                }

                foreach (var host in otherHosts)
                {
                    // A claim on a host reserved for another tenant than its own counts for nothing (it is refused
                    // and never routed), so it cannot block the tenant the host is reserved for.
                    if (!WorkloadHostnameClaims.ReservedPrefixAllows(host, otherTenantId, domains))
                    {
                        continue;
                    }

                    if (!others.TryGetValue(host, out var list))
                    {
                        list = [];
                        others[host] = list;
                    }

                    list.Add(claim);
                }
            }
        }

        foreach (var host in own.Hosts)
        {
            if (others.TryGetValue(host, out var claims) &&
                !WorkloadHostnameClaims.MayHold(mine, claims, host, domains))
            {
                // Never name the other tenant: the message reaches the deploying tenant.
                logger.LogWarning(
                    "[{TenantId}] Workload '{WorkloadRtId}' refused: the hostname '{Hostname}' is served by tenant(s) {Owners}",
                    tenantId, workload.RtId, host,
                    string.Join(", ", claims.Where(c => c.IsActive).Select(c => c.TenantId).Distinct()));
                return new HostnameClaimCheck($"the hostname '{host}' is served by a workload of another tenant", null);
            }
        }

        // An Energy app host is allowed by value only while no other tenant serves it (Tyr T37 on fbcdb0fb): a value
        // must not point this workload's routes or redirects at another tenant's app host.
        foreach (var (host, valuePath, isSecret) in sharedAppValueHosts)
        {
            if (!others.TryGetValue(host, out var claims) ||
                WorkloadHostnameClaims.MayHold(mine, claims, host, domains))
            {
                continue;
            }

            var owners = string.Join(", ", claims.Where(c => c.IsActive).Select(c => c.TenantId).Distinct());
            if (isSecret)
            {
                // Never quote a secret value or any part of it, its host included, in the refusal or the log (T38).
                logger.LogWarning(
                    "[{TenantId}] Workload '{WorkloadRtId}' refused: the secret '{ValuePath}' names a hostname served by tenant(s) {Owners}",
                    tenantId, workload.RtId, valuePath, owners);
                return new HostnameClaimCheck(
                    $"its values set the secret '{valuePath}': a secret value names a hostname served by another tenant",
                    null);
            }

            logger.LogWarning(
                "[{TenantId}] Workload '{WorkloadRtId}' refused: a value names the hostname '{Hostname}' served by tenant(s) {Owners}",
                tenantId, workload.RtId, host, owners);
            return new HostnameClaimCheck(
                $"its values name the hostname '{host}', which is served by a workload of another tenant", null);
        }

        return Allowed();

        HostnameClaimCheck Allowed()
        {
            // A scheme-less publicUri is read as https://<host> for this check only; the value handed to Helm stays
            // as written. Logged once the deploy is allowed, so a refused workload logs only its refusal.
            foreach (var publicUri in own.SchemeLessPublicUris ?? [])
            {
                logger.LogWarning(
                    "[{TenantId}] Workload '{WorkloadRtId}': publicUri '{PublicUri}' has no scheme; it is checked as " +
                    "https://<host> and handed to Helm unchanged - write it as https://<host>",
                    tenantId, workload.RtId, publicUri);
            }

            return HostnameClaimCheck.Allowed;
        }
    }
}
