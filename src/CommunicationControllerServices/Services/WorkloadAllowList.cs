using System.Text.RegularExpressions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Microsoft.Extensions.Options;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>One rule of the workload allow-list a deploy breaks.</summary>
/// <param name="Rule">The configuration key of the rule, e.g. <c>WorkloadAllowList:HelmRepositories</c>.</param>
/// <param name="Detail">What breaks it; never carries a secret value.</param>
internal sealed record WorkloadAllowListViolation(string Rule, string Detail)
{
    /// <inheritdoc />
    public override string ToString() => $"{Rule}: {Detail}";
}

/// <summary>The outcome of <see cref="IWorkloadAllowListGuard.Check" />.</summary>
/// <param name="Mode">The mode the check ran in.</param>
/// <param name="Violations">Every rule the deploy breaks; empty when it keeps all of them.</param>
/// <param name="ReceivesClusterSecrets">The deploy asks for the cluster's shared data-store credentials.</param>
internal sealed record WorkloadAllowListCheck(WorkloadAllowListMode Mode,
    IReadOnlyList<WorkloadAllowListViolation> Violations, bool ReceivesClusterSecrets)
{
    /// <summary>
    ///     True when every violation refuses the deploy: the mode is not Audit (any other value, also one outside the
    ///     enum, enforces) or the deploy receives the cluster secrets, which no mode relaxes. False in Audit otherwise,
    ///     where a violation is only logged.
    /// </summary>
    public bool Enforced => Mode != WorkloadAllowListMode.Audit || ReceivesClusterSecrets;

    /// <summary>The violations that refuse the deploy: all of them when <see cref="Enforced" />, none otherwise.</summary>
    public IReadOnlyList<WorkloadAllowListViolation> EnforcedViolations => Enforced ? Violations : [];

    /// <summary>True when the deploy must be refused: it breaks a rule that is enforced in this mode.</summary>
    public bool Refused => EnforcedViolations.Count > 0;
}

/// <summary>
///     Checks a workload deploy against the cluster's allow-list of Helm repositories, image registries and
///     cluster-secret charts  right before it is sent to the operator.
/// </summary>
internal interface IWorkloadAllowListGuard
{
    /// <summary>Checks the final deploy event of a workload, exactly as the operator would receive it.</summary>
    WorkloadAllowListCheck Check(WorkloadDeployedDto deploy);
}

/// <summary>
///     Default <see cref="IWorkloadAllowListGuard" />, reading <see cref="WorkloadAllowListOptions" /> at every check.
/// </summary>
internal sealed class WorkloadAllowListGuard : IWorkloadAllowListGuard
{
    private readonly Func<WorkloadAllowListOptions> _options;

    /// <summary>Constructor for dependency injection.</summary>
    public WorkloadAllowListGuard(IOptionsMonitor<WorkloadAllowListOptions> options)
        : this(() => options.CurrentValue)
    {
    }

    /// <summary>Constructor for tests.</summary>
    internal WorkloadAllowListGuard(Func<WorkloadAllowListOptions> options)
    {
        _options = options;
    }

    /// <inheritdoc />
    public WorkloadAllowListCheck Check(WorkloadDeployedDto deploy)
    {
        var options = _options() ?? new WorkloadAllowListOptions();
        return new WorkloadAllowListCheck(options.Mode, WorkloadAllowList.Violations(deploy, options),
            deploy.ReceivesClusterSecrets);
    }
}

/// <summary>
///     The rules of the workload allow-list.
/// </summary>
/// <remarks>
///     <para>
///         <b>B, repository:</b> the deploy's Helm repository URL, normalised, is on
///         <see cref="WorkloadAllowListOptions.HelmRepositories" />.
///     </para>
///     <para>
///         <b>B, images:</b> the tenant layers of the values (<c>ValuesYaml</c>, then <c>Values[]</c> set at their dotted
///         paths the way the operator sets them) are read as one tree. Every image identity in it must lie under an
///         entry of <see cref="WorkloadAllowListOptions.ImageRegistries" />: a text under a key named <c>image</c> or
///         ending in <c>Image</c> (a full reference), a mapping under such a key (its <c>registry</c>-like keys and its
///         <c>repository</c> / <c>repo</c>, each judged alone and composed with every registry key, since the chart decides which one it reads), and a text under a key ending in
///         <c>registry</c> anywhere else (a registry without a repository must be a whole allowed registry). A tag or a
///         digest alone changes no identity. A reference without a registry is a Docker Hub reference
///         (<c>docker.io</c>), whatever registry the operator projects, so a repository-only override is judged as if it
///         ran on a cluster without a private registry. Fails closed: a secret value on an image path, a boolean or
///         number where an image or registry is expected, a ValuesYaml that is too large, too deep or not readable, and
///         YAML anchors, aliases, merge keys or explicit tags other than a string tag are violations.
///     </para>
///     <para>
///         <b>D, cluster secrets:</b> <c>ReceivesClusterSecrets</c> only for a (normalised repository URL, chart name) pair
///         on <see cref="WorkloadAllowListOptions.ClusterSecretCharts" />. A deploy with the flag is held to every rule in
///         every mode, Audit included: a tenant writer sets the flag and the values, so only the platform's lists may
///         admit the chart and the images that receive the credentials.
///     </para>
///     <para>
///         What it cannot see - images a chart renders from its own defaults or templates, objects in another namespace -
///         is the operator's second gate (piece C).
///     </para>
/// </remarks>
internal static class WorkloadAllowList
{
    internal const string HelmRepositoriesRule = "WorkloadAllowList:HelmRepositories";
    internal const string ImageRegistriesRule = "WorkloadAllowList:ImageRegistries";
    internal const string ClusterSecretChartsRule = "WorkloadAllowList:ClusterSecretCharts";

    private static readonly string[] DockerHubAliases = ["index.docker.io", "registry-1.docker.io", "registry.hub.docker.com"];

    /// <summary>Marks a secret override value in the values tree; its text is never read.</summary>
    private sealed class SecretValue
    {
        internal static readonly SecretValue Instance = new();
    }

    /// <summary>
    ///     Marks a plain YAML scalar that Helm reads as a boolean or a number (<c>false</c>, <c>no</c>, <c>0</c>, …): a
    ///     chart's <c>if</c> treats a false one as unset and prints a true one as text, so it never counts as a registry.
    /// </summary>
    private sealed class NonTextValue
    {
        internal static readonly NonTextValue Instance = new();
    }

    /// <summary>Every rule <paramref name="deploy" /> breaks under <paramref name="options" />.</summary>
    internal static IReadOnlyList<WorkloadAllowListViolation> Violations(WorkloadDeployedDto deploy,
        WorkloadAllowListOptions options)
    {
        var violations = new List<WorkloadAllowListViolation>();

        var repositories = (options.HelmRepositories ?? [])
            .Select(NormalizeRepositoryUrl)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var repository = NormalizeRepositoryUrl(deploy.RepositoryUrl);
        if (repository == null || !repositories.Contains(repository))
        {
            violations.Add(new WorkloadAllowListViolation(HelmRepositoriesRule,
                $"the Helm repository '{DisplayUrl(deploy.RepositoryUrl)}' is not on this cluster's allow-list"));
        }

        var registries = (options.ImageRegistries ?? [])
            .Select(NormalizeRegistryEntry)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var detail in ImageViolations(deploy.ValuesYaml, deploy.Values, registries))
        {
            violations.Add(new WorkloadAllowListViolation(ImageRegistriesRule, detail));
        }

        if (deploy.ReceivesClusterSecrets)
        {
            var chart = deploy.ChartName?.Trim() ?? string.Empty;
            var listed = repository != null && (options.ClusterSecretCharts ?? []).Any(entry =>
                entry != null &&
                string.Equals(NormalizeRepositoryUrl(entry.RepositoryUrl), repository, StringComparison.Ordinal) &&
                string.Equals(entry.ChartName?.Trim(), chart, StringComparison.Ordinal) &&
                chart.Length > 0);
            if (!listed)
            {
                violations.Add(new WorkloadAllowListViolation(ClusterSecretChartsRule,
                    $"'ReceivesClusterSecrets' is set, but the chart '{chart}' of '{DisplayUrl(deploy.RepositoryUrl)}' " +
                    "may not receive the cluster's shared data-store credentials; list the pair under " +
                    "services.communication.workloadAllowList.clusterSecretCharts"));
            }
        }

        return violations;
    }

    /// <summary>
    ///     A Helm repository URL in the form the allow-list compares: <c>scheme://host[:port]/path</c>, scheme and host
    ///     lower case, default port and trailing slashes dropped, dot segments resolved. <c>null</c> when it is not an
    ///     absolute URL or carries user info, a query or a fragment (such a URL never matches).
    /// </summary>
    internal static string? NormalizeRepositoryUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }

        var port = uri.IsDefaultPort || uri.Port < 0 ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme.ToLowerInvariant()}://{uri.IdnHost.ToLowerInvariant()}{port}{uri.AbsolutePath.TrimEnd('/')}";
    }

    /// <summary>
    ///     An image reference as <c>registry/path</c> without tag or digest, lower case, with Docker's defaults
    ///     (no registry: <c>docker.io</c>, one segment: <c>docker.io/library/…</c>). <c>null</c> when it is not a
    ///     reference (empty segments, a scheme, white space).
    /// </summary>
    internal static string? NormalizeImageReference(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var value = reference.Trim();
        var at = value.IndexOf('@');
        if (at >= 0)
        {
            value = value[..at];
        }

        var lastSlash = value.LastIndexOf('/');
        var colon = value.LastIndexOf(':');
        if (colon > lastSlash)
        {
            value = value[..colon];
        }

        var segments = value.Split('/');
        if (segments.Any(s => s.Length == 0 || s.Any(char.IsWhiteSpace)) || value.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        if (segments.Length == 1)
        {
            return $"docker.io/library/{segments[0].ToLowerInvariant()}";
        }

        if (!LooksLikeRegistry(segments[0]))
        {
            return $"docker.io/{value.ToLowerInvariant()}";
        }

        segments[0] = CanonicalRegistry(segments[0]);
        return string.Join('/', segments).ToLowerInvariant();
    }

    /// <summary>
    ///     A registry value (a host, optionally with a namespace path) or an allow-list entry, lower case, without
    ///     trailing slashes, Docker Hub aliases mapped to <c>docker.io</c>. <c>null</c> when it does not start with a
    ///     registry host.
    /// </summary>
    internal static string? NormalizeRegistryEntry(string? registry)
    {
        if (string.IsNullOrWhiteSpace(registry))
        {
            return null;
        }

        var value = registry.Trim().TrimEnd('/').ToLowerInvariant();
        var segments = value.Split('/');
        if (segments.Any(s => s.Length == 0 || s.Any(char.IsWhiteSpace)) || value.Contains("://", StringComparison.Ordinal) ||
            !LooksLikeRegistry(segments[0]))
        {
            return null;
        }

        segments[0] = CanonicalRegistry(segments[0]);
        return string.Join('/', segments);
    }

    /// <summary>True when <paramref name="normalized" /> equals an entry or lies below one on a segment boundary.</summary>
    internal static bool IsUnderAllowedRegistry(string normalized, IReadOnlyCollection<string> entries) =>
        entries.Any(entry => string.Equals(normalized, entry, StringComparison.Ordinal) ||
                             normalized.StartsWith(entry + "/", StringComparison.Ordinal));

    private static bool LooksLikeRegistry(string segment) =>
        segment.Contains('.') || segment.Contains(':') ||
        string.Equals(segment, "localhost", StringComparison.OrdinalIgnoreCase);

    private static string CanonicalRegistry(string host)
    {
        var lower = host.ToLowerInvariant();
        return DockerHubAliases.Contains(lower) ? "docker.io" : lower;
    }

    /// <summary>The URL without user info, query or fragment, for messages and logs.</summary>
    private static string DisplayUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}" +
              (string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
                  ? string.Empty
                  : " (with user info, query or fragment)")
            : "(not an absolute URL)";
    }

    private static IEnumerable<string> ImageViolations(string? valuesYaml, IReadOnlyList<ValueOverrideDto>? overrides,
        IReadOnlyCollection<string> registries)
    {
        var violations = new List<string>();
        var root = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(valuesYaml))
        {
            if (ReadValuesYaml(valuesYaml) is { } read)
            {
                if (read.Error != null)
                {
                    violations.Add(read.Error);
                }
                else if (read.Root != null)
                {
                    root = read.Root;
                }
            }
        }

        foreach (var entry in overrides ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry?.Path))
            {
                continue;
            }

            SetNested(root, entry.Path.Split('.'), entry.IsSecret ? SecretValue.Instance : entry.Value);
        }

        Walk(root, string.Empty, violations, registries, 0);
        return violations;
    }

    private sealed record ReadResult(Dictionary<string, object?>? Root, string? Error);

    private static ReadResult? ReadValuesYaml(string valuesYaml)
    {
        if (valuesYaml.Length > WorkloadHostnameClaims.MaxValuesYamlLength ||
            WorkloadHostnameClaims.ExceedsYamlDepth(valuesYaml, WorkloadHostnameClaims.MaxValuesYamlDepth))
        {
            return new ReadResult(null, "its ValuesYaml is too large, nested too deeply or not readable, so the images it sets are unknown");
        }

        try
        {
            var stream = new YamlStream();
            using var reader = new StringReader(valuesYaml);
            stream.Load(reader);
            var documents = stream.Documents
                .Where(d => d.RootNode is not YamlScalarNode { Value: null or "" })
                .ToList();
            if (documents.Count > 1)
            {
                return new ReadResult(null, "its ValuesYaml holds more than one YAML document, so the images it sets are not read safely");
            }

            if (documents.Count == 0)
            {
                return null;
            }

            var rootNode = documents[0].RootNode;
            if (WorkloadHostnameClaims.UsesAnchorsOrMergeKeys(rootNode, 0))
            {
                return new ReadResult(null, "its ValuesYaml uses YAML anchors, aliases or merge keys, so the images it sets are not read safely");
            }

            // Helm's YAML reader honours tags (a !!binary key decodes to its text), this reader keeps the raw text: a
            // tagged node could hide an image key, so any explicit tag other than a string tag fails closed.
            if (UsesExplicitTags(rootNode, 0))
            {
                return new ReadResult(null, "its ValuesYaml uses explicit YAML tags, so the images it sets are not read safely");
            }

            return ToTree(rootNode) is Dictionary<string, object?> mapping
                ? new ReadResult(mapping, null)
                : new ReadResult(null, "its ValuesYaml is not a mapping, so the images it sets are unknown");
        }
        catch (Exception e) when (e is YamlException or InvalidOperationException or ArgumentException)
        {
            return new ReadResult(null, "its ValuesYaml cannot be read, so the images it sets are unknown");
        }
    }

    private const string StringTag = "tag:yaml.org,2002:str";

    private static readonly string[] NullLiterals = ["", "~", "null", "Null", "NULL"];

    /// <summary>The plain scalars Helm's YAML 1.1 reader resolves to a boolean.</summary>
    private static readonly string[] BooleanLiterals =
    [
        "y", "Y", "yes", "Yes", "YES", "n", "N", "no", "No", "NO", "true", "True", "TRUE", "false", "False", "FALSE",
        "on", "On", "ON", "off", "Off", "OFF"
    ];

    private static bool IsBooleanOrNumber(string text) =>
        BooleanLiterals.Contains(text) ||
        Regex.IsMatch(text, @"^[-+]?(0[bB][01_]+|0[xX][0-9a-fA-F_]+|0[oO]?[0-7_]+|[0-9][0-9_]*|[0-9][0-9_]*[eE][-+]?[0-9]+|([0-9][0-9_]*)?\.[0-9_]*([eE][-+]?[0-9]+)?|\.(inf|Inf|INF)|\.(nan|NaN|NAN))$");

    private static bool UsesExplicitTags(YamlNode node, int depth)
    {
        if (depth > 64 || (!node.Tag.IsEmpty && !node.Tag.IsNonSpecific && node.Tag.Value != StringTag))
        {
            return true;
        }

        return node switch
        {
            YamlMappingNode mapping => mapping.Children.Any(child =>
                UsesExplicitTags(child.Key, depth + 1) || UsesExplicitTags(child.Value, depth + 1)),
            YamlSequenceNode sequence => sequence.Children.Any(child => UsesExplicitTags(child, depth + 1)),
            _ => false
        };
    }

    /// <summary>
    ///     The values as plain maps, lists and texts. A YAML null (plain <c>~</c>, <c>null</c> or nothing) becomes
    ///     <c>""</c>: Helm deletes a key set to null, which clears it as <c>""</c> does, and the rules treat both alike.
    /// </summary>
    private static object? ToTree(YamlNode node) => node switch
    {
        YamlMappingNode mapping => mapping.Children.ToDictionary(
            child => (child.Key as YamlScalarNode)?.Value ?? string.Empty,
            child => ToTree(child.Value),
            StringComparer.Ordinal),
        YamlSequenceNode sequence => sequence.Children.Select(ToTree).ToList(),
        YamlScalarNode { Style: ScalarStyle.Plain or ScalarStyle.Any } scalar
            when scalar.Tag.IsEmpty && NullLiterals.Contains(scalar.Value ?? string.Empty) => string.Empty,
        YamlScalarNode { Style: ScalarStyle.Plain or ScalarStyle.Any } scalar
            when scalar.Tag.IsEmpty && IsBooleanOrNumber(scalar.Value ?? string.Empty) => NonTextValue.Instance,
        YamlScalarNode scalar => scalar.Value ?? string.Empty,
        _ => null
    };

    /// <summary>Sets a value at a dotted path the way the operator's override builder does.</summary>
    private static void SetNested(Dictionary<string, object?> root, IReadOnlyList<string> segments, object? value)
    {
        var current = root;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            if (!current.TryGetValue(segments[i], out var next) || next is not Dictionary<string, object?> nested)
            {
                nested = new Dictionary<string, object?>(StringComparer.Ordinal);
                current[segments[i]] = nested;
            }

            current = nested;
        }

        current[segments[^1]] = value;
    }

    private static bool IsImageKey(string key) =>
        key.Equals("image", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("images", StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith("Image", StringComparison.Ordinal) ||
        key.EndsWith("Images", StringComparison.Ordinal) ||
        key.EndsWith("_image", StringComparison.OrdinalIgnoreCase);

    /// <summary>A registry key inside an image mapping (<c>registry</c>, <c>privateRegistry</c>, …).</summary>
    private static bool IsRegistryKey(string key) =>
        key.EndsWith("registry", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     A registry key outside an image mapping (<c>global.imageRegistry</c>, <c>privateRegistry</c>): only the names
    ///     charts use for image registries, so a <c>schemaRegistry</c> URL is not read as one.
    /// </summary>
    private static bool IsStandaloneRegistryKey(string key) =>
        key.Equals("registry", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("privateRegistry", StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith("ImageRegistry", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("imageRegistry", StringComparison.OrdinalIgnoreCase);

    private static bool IsRepositoryKey(string key) =>
        key.Equals("repository", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("repo", StringComparison.OrdinalIgnoreCase);

    /// <summary>Keys inside an image mapping that name no image: the pull secrets and the pull policy, nothing else.</summary>
    private static bool IsImageSettingKey(string key) =>
        key.Equals("pullSecrets", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("imagePullSecrets", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("pullPolicy", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("imagePullPolicy", StringComparison.OrdinalIgnoreCase);

    private static string Join(string path, string key) => path.Length == 0 ? key : $"{path}.{key}";

    private static string LastSegment(string path)
    {
        var dot = path.LastIndexOf('.');
        var segment = dot >= 0 ? path[(dot + 1)..] : path;
        var bracket = segment.IndexOf('[');
        return bracket >= 0 ? segment[..bracket] : segment;
    }

    private static bool IsPluralImageKey(string key) =>
        key.Equals("images", StringComparison.OrdinalIgnoreCase) || key.EndsWith("Images", StringComparison.Ordinal);

    /// <summary>Walks a part of the values that is not an image specification.</summary>
    private static void Walk(object? node, string path, List<string> violations,
        IReadOnlyCollection<string> registries, int depth)
    {
        if (depth > 64)
        {
            violations.Add($"the values at '{path}' are nested too deeply to read the images they set");
            return;
        }

        switch (node)
        {
            case Dictionary<string, object?> mapping:
                foreach (var (key, value) in mapping)
                {
                    var childPath = Join(path, key);
                    if (IsImageKey(key))
                    {
                        CheckImage(value, childPath, violations, registries, depth + 1);
                    }
                    else if (IsStandaloneRegistryKey(key) && value is not Dictionary<string, object?> and not List<object?>)
                    {
                        CheckRegistryOnly(value, childPath, violations, registries);
                    }
                    else
                    {
                        Walk(value, childPath, violations, registries, depth + 1);
                    }
                }

                break;
            case List<object?> sequence:
                for (var i = 0; i < sequence.Count; i++)
                {
                    Walk(sequence[i], $"{path}[{i}]", violations, registries, depth + 1);
                }

                break;
        }
    }

    /// <summary>Checks a value under an image key: a full reference, a list of images or an image mapping.</summary>
    private static void CheckImage(object? node, string path, List<string> violations,
        IReadOnlyCollection<string> registries, int depth)
    {
        if (depth > 64)
        {
            violations.Add($"the values at '{path}' are nested too deeply to read the images they set");
            return;
        }

        switch (node)
        {
            case SecretValue:
                violations.Add($"the value at '{path}' names an image and must not be secret");
                break;
            case NonTextValue:
                violations.Add($"the value at '{path}' names an image and must be text");
                break;
            case string reference when !string.IsNullOrWhiteSpace(reference):
                CheckReference(reference, path, violations, registries);
                break;
            case List<object?> sequence:
                for (var i = 0; i < sequence.Count; i++)
                {
                    if (sequence[i] is string or Dictionary<string, object?> or SecretValue or List<object?>)
                    {
                        CheckImage(sequence[i], $"{path}[{i}]", violations, registries, depth + 1);
                    }
                }

                break;
            case Dictionary<string, object?> mapping:
                CheckImageMapping(mapping, path, violations, registries, depth);
                break;
        }
    }

    private static void CheckImageMapping(Dictionary<string, object?> mapping, string path, List<string> violations,
        IReadOnlyCollection<string> registries, int depth)
    {
        var registryEntries = mapping.Where(e => IsRegistryKey(e.Key)).ToList();
        var repositoryEntries = mapping.Where(e => IsRepositoryKey(e.Key)).ToList();

        foreach (var (key, value) in registryEntries.Concat(repositoryEntries))
        {
            if (value is SecretValue)
            {
                violations.Add($"the value at '{Join(path, key)}' names an image and must not be secret");
            }
            else if (value is not (null or string))
            {
                violations.Add($"the value at '{Join(path, key)}' names an image and must be text");
            }
        }

        var registryValues = registryEntries
            .Select(e => (Path: Join(path, e.Key), Value: e.Value as string))
            .Where(e => e.Value != null)
            .ToList();
        var repositories = repositoryEntries
            .Select(e => (Path: Join(path, e.Key), Value: e.Value as string))
            .Where(e => !string.IsNullOrWhiteSpace(e.Value))
            .ToList();

        if (repositories.Count > 0)
        {
            foreach (var repository in repositories)
            {
                var composed = registryValues.Where(r => !string.IsNullOrWhiteSpace(r.Value)).ToList();

                // Always judged alone too: which registry key a chart reads (and whether it reads one at all) is the
                // chart's business, so a set registry key may be a decoy while the chart renders the repository as it
                // is (Docker Hub when no other registry applies).
                CheckReference(repository.Value!, repository.Path, violations, registries);

                foreach (var registry in composed)
                {
                    // A registry value that is no registry host (0e0, 0X0, true, …) may be falsy for Helm, so the chart
                    // would skip it and render the repository alone: refuse it instead of composing a harmless name.
                    if (NormalizeRegistryEntry(registry.Value) == null)
                    {
                        violations.Add($"the value '{registry.Value!.Trim()}' at '{registry.Path}' is not a registry host");
                        continue;
                    }

                    CheckReference($"{registry.Value!.Trim().TrimEnd('/')}/{repository.Value!.Trim().TrimStart('/')}",
                        $"{registry.Path} + {repository.Path}", violations, registries);
                }
            }
        }
        else
        {
            foreach (var registry in registryValues)
            {
                if (string.IsNullOrWhiteSpace(registry.Value))
                {
                    violations.Add($"the value at '{registry.Path}' clears the cluster's image registry");
                }
                else
                {
                    CheckRegistryOnly(registry.Value, registry.Path, violations, registries);
                }
            }
        }

        foreach (var (key, value) in mapping)
        {
            if (IsRegistryKey(key) || IsRepositoryKey(key) || IsImageSettingKey(key))
            {
                continue;
            }

            var childPath = Join(path, key);
            if (IsImageKey(key))
            {
                CheckImage(value, childPath, violations, registries, depth + 1);
            }
            else if (value is Dictionary<string, object?> or List<object?>)
            {
                // A map of images (images: {app: {repository: …}}) or a nested section.
                CheckImage(value, childPath, violations, registries, depth + 1);
            }
            else if (IsPluralImageKey(LastSegment(path)))
            {
                // A map of image texts (images: {app: "registry/name:tag"}).
                CheckImage(value, childPath, violations, registries, depth + 1);
            }
            else if (value is SecretValue && repositories.Count == 0 && registryValues.Count == 0)
            {
                violations.Add($"the value at '{childPath}' sits in an image section and must not be secret");
            }
        }
    }

    private static void CheckReference(string reference, string path, List<string> violations,
        IReadOnlyCollection<string> registries)
    {
        var normalized = NormalizeImageReference(reference);
        if (normalized == null)
        {
            violations.Add($"the image '{reference.Trim()}' at '{path}' is not a valid image reference");
        }
        else if (!IsUnderAllowedRegistry(normalized, registries))
        {
            violations.Add($"the image '{normalized}' at '{path}' is not from an allowed registry");
        }
    }

    private static void CheckRegistryOnly(object? value, string path, List<string> violations,
        IReadOnlyCollection<string> registries)
    {
        switch (value)
        {
            case SecretValue:
                violations.Add($"the value at '{path}' names an image registry and must not be secret");
                return;
            case NonTextValue:
                violations.Add($"the value at '{path}' names an image registry and must be text");
                return;
            case null:
                return;
            case string text when string.IsNullOrWhiteSpace(text):
                violations.Add($"the value at '{path}' clears the cluster's image registry");
                return;
            case string text:
                var normalized = NormalizeRegistryEntry(text);
                if (normalized == null || !IsUnderAllowedRegistry(normalized, registries))
                {
                    violations.Add($"the image registry '{text.Trim()}' at '{path}' is not an allowed registry");
                }

                return;
        }
    }
}
