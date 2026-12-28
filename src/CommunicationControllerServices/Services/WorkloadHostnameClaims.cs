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
internal sealed record WorkloadHosts(IReadOnlyList<string> Hosts, string? Error, bool SetsTenantRouting = false,
    IReadOnlyList<string>? SchemeLessPublicUris = null);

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
///         <item>A workload serves the host of its <c>Hostname</c> and every host its values set: <c>publicUri</c> and any
///             key under <c>ingress</c> whose name contains "host", in <c>ValuesYaml</c> and in <c>Values</c> overrides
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
        var switchesIngressOn = false;

        if (workload.IngressEnabled && Resolve(workload.Hostname) is { } hostname)
        {
            raw.Add(hostname);
        }

        foreach (var valueOverride in workload.Values ?? Enumerable.Empty<RtValueOverrideRecord>())
        {
            var path = valueOverride.Path?.Trim() ?? string.Empty;
            if (path.StartsWith("ingress", StringComparison.OrdinalIgnoreCase) && IsHostAddingAnnotation(path))
            {
                Fail($"the value override '{path}' would add hosts or server configuration to the Ingress, which is not allowed");
                continue;
            }

            // Routes outside the ingress section (extraObjects, httpRoute.hostnames, ...) are not read: refused
            // (AB#10485). Reading goes on, so the hosts this workload sets elsewhere still count as its claims.
            if (IsRoutingOverridePath(path) ||
                EmbedsRoutingObject(valueOverride.GetAttributeValueOrDefault(nameof(RtValueOverrideRecord.Value)) as string))
            {
                Fail($"the value override '{path}' can render routes whose hosts are not checked, which is not allowed");
                continue;
            }

            // ingress.enabled switches the Ingress on whatever IngressEnabled says; any value but a stored false counts
            // as on (the operator writes text overrides quoted, and a chart takes "false" as true).
            if (string.Equals(path, "ingress.enabled", StringComparison.OrdinalIgnoreCase) &&
                valueOverride.GetAttributeValueOrDefault(nameof(RtValueOverrideRecord.Value)) is not false)
            {
                switchesIngressOn = true;
            }

            var isPublicUri = string.Equals(path, "publicUri", StringComparison.OrdinalIgnoreCase);
            var isIngress = path.StartsWith("ingress", StringComparison.OrdinalIgnoreCase);
            var lastSegment = LastPathSegment(path);
            var isIngressHost = isIngress && lastSegment.Contains("host", StringComparison.OrdinalIgnoreCase);
            if ((isIngress && lastSegment.Contains("path", StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(path, "tenantId", StringComparison.OrdinalIgnoreCase))
            {
                setsTenantRouting = true;
            }

            if (!isPublicUri && !isIngressHost)
            {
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
                Fail($"the value override 'publicUri' must be https://<host> or a bare <host>, not '{value}'");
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

                    if (document.RootNode is not YamlMappingNode root)
                    {
                        continue;
                    }

                    foreach (var (keyNode, valueNode) in root.Children)
                    {
                        var key = (keyNode as YamlScalarNode)?.Value ?? string.Empty;
                        if (string.Equals(key, "ingress", StringComparison.OrdinalIgnoreCase) &&
                            valueNode is YamlMappingNode ingressSection &&
                            ingressSection.Children.Any(c =>
                                string.Equals((c.Key as YamlScalarNode)?.Value?.Trim(), "enabled",
                                    StringComparison.OrdinalIgnoreCase) && SwitchesIngressOn(c.Value)))
                        {
                            switchesIngressOn = true;
                        }
                        if (string.Equals(key, "tenantId", StringComparison.OrdinalIgnoreCase) ||
                            (string.Equals(key, "ingress", StringComparison.OrdinalIgnoreCase) &&
                             SetsIngressPath(valueNode, 0)))
                        {
                            setsTenantRouting = true;
                        }

                        if (string.Equals(key, "publicUri", StringComparison.OrdinalIgnoreCase) &&
                            valueNode is YamlScalarNode { Value: { } uri })
                        {
                            if (string.IsNullOrWhiteSpace(uri) || IsYamlNullSpelling(uri))
                            {
                                Fail("its ValuesYaml sets an empty publicUri, which would route every host");
                            }
                            else if (HostOfPublicUri(uri) is { } publicHost)
                            {
                                raw.Add(publicHost);
                            }
                            else if (HostOfSchemeLessPublicUri(uri) is { } bareHost)
                            {
                                raw.Add(bareHost);
                                schemeLess.Add(uri);
                            }
                            else
                            {
                                Fail($"its ValuesYaml publicUri must be https://<host> or a bare <host>, not '{uri}'");
                            }
                        }
                        else if (string.Equals(key, "ingress", StringComparison.OrdinalIgnoreCase))
                        {
                            if (CollectIngressHosts(valueNode, null, raw, 0) is { } ingressError)
                            {
                                Fail(ingressError);
                            }
                        }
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
        if (switchesIngressOn && !raw.Any(h => !string.IsNullOrWhiteSpace(h)))
        {
            Fail("its values switch the Ingress on (ingress.enabled) without any host, which would route every host " +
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

        return new WorkloadHosts(hosts, error, setsTenantRouting, schemeLess);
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
    internal static bool IsHostAddingAnnotation(string key)
    {
        var normalized = key.Replace("\\", string.Empty, StringComparison.Ordinal);
        return normalized.Contains("server-alias", StringComparison.OrdinalIgnoreCase) ||
               normalized.Contains("snippet", StringComparison.OrdinalIgnoreCase) ||
               IsRefusedTraefikRouterKey(normalized);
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

                    if (CollectIngressHosts(child, key, hosts, depth + 1) is { } error)
                    {
                        firstError ??= error;
                    }
                }

                break;
        }

        return firstError;
    }

    /// <summary>
    ///     True when a <c>hosts</c> item has a key that is exactly <c>host</c> (case-insensitive) set to a scalar that is
    ///     neither empty nor a YAML null spelling (AB#10485).
    /// </summary>
    internal static bool HasUsableHostKey(YamlMappingNode item) =>
        item.Children.Any(child =>
            string.Equals((child.Key as YamlScalarNode)?.Value?.Trim(), "host", StringComparison.OrdinalIgnoreCase) &&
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
    ///     True when an <c>ingress.enabled</c> value switches the Ingress on as Helm reads it: everything except a plain
    ///     (unquoted) YAML 1.1 false (<c>false</c>, <c>no</c>, <c>off</c>, <c>n</c> in any case), <c>0</c> or a null. A
    ///     quoted "false" is a non-empty string, which a chart's <c>if</c> takes as true (fails closed, AB#10485).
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

        return !(value.Length == 0 || IsYamlNullSpelling(value) || value == "0" ||
                 new[] { "false", "no", "off", "n" }.Any(f => string.Equals(f, value, StringComparison.OrdinalIgnoreCase)));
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

        if (own.Hosts.Count == 0)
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
