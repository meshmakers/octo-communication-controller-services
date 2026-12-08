namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;

/// <summary>
///     AB#6550: the format of <c>ServiceAccountConfiguration.BlueprintGrantSources</c> - one entry
///     <c>&lt;role&gt;=&lt;blueprint id and version&gt;</c> per role and blueprint whose grant gave the role, sorted. A
///     revoke event reads the blueprint from here after the grant itself is gone (uninstall, removed adapter).
/// </summary>
internal static class PipelineRoleGrantProvenance
{
    private const char Separator = '=';

    /// <summary>Per role the blueprints of the entries; entries without a separator, role or blueprint are skipped.</summary>
    public static Dictionary<string, SortedSet<string>> Parse(IEnumerable<string> entries)
    {
        var result = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var index = entry.IndexOf(Separator);
            if (index <= 0 || index == entry.Length - 1)
            {
                continue;
            }

            var role = entry[..index].Trim();
            var blueprint = entry[(index + 1)..].Trim();
            if (role.Length == 0 || blueprint.Length == 0)
            {
                continue;
            }

            if (!result.TryGetValue(role, out var set))
            {
                set = new SortedSet<string>(StringComparer.Ordinal);
                result[role] = set;
            }

            set.Add(blueprint);
        }

        return result;
    }

    /// <summary>The entries of <paramref name="sources" />, sorted by role, then blueprint.</summary>
    public static IReadOnlyList<string> Format(IReadOnlyDictionary<string, SortedSet<string>> sources)
    {
        return sources
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .SelectMany(kvp => kvp.Value.Select(b => $"{kvp.Key}{Separator}{b}"))
            .ToList();
    }
}
