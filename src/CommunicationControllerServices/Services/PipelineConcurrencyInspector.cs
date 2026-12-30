namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     Finds <c>concurrency</c> settings on the triggers of a pipeline that are allowed but probably not meant
///     (AB#11359). Settings that make no sense are refused by the adapter when it registers the pipeline; like
///     <see cref="PipelineElevationInspector" /> this class reads the parsed definition without the types of the SDK.
/// </summary>
internal static class PipelineConcurrencyInspector
{
    private const string ConcurrencyKey = "concurrency";
    private const string GroupKey = "group";
    private const string WhenBusyKey = "whenBusy";
    private const string Reject = "Reject";

    /// <summary>Triggers whose caller waits for the answer and is told about a refused start.</summary>
    private static readonly string[] AnsweringTriggers = ["FromHttpRequest", "FromExecutePipelineCommand"];

    /// <summary>
    ///     The warnings for the triggers of one pipeline, empty when there is nothing to say.
    /// </summary>
    public static IReadOnlyList<string> FindWarnings(IReadOnlyList<PipelineNodeProperties> triggers)
    {
        var settings = triggers.Select(t => new TriggerSetting($"{t.NodeType}[{t.NodeIndex}]", t.NodeType,
            Read(t.Properties, ConcurrencyKey) as IDictionary<object, object>)).ToList();
        var guarded = settings.Where(s => s.Concurrency != null).ToList();
        if (guarded.Count == 0)
        {
            return [];
        }

        var warnings = new List<string>();
        var unguarded = settings.Where(s => s.Concurrency == null).ToList();
        if (unguarded.Count > 0)
        {
            warnings.Add(
                $"Only some triggers of the pipeline have the 'concurrency' setting; {Names(unguarded)} has none. Runs " +
                $"started there never wait and can overlap with the runs of {Names(guarded)}. Set 'concurrency' on every " +
                "trigger of the pipeline.");
        }

        // The adapter trims group names and ignores their case.
        if (guarded.Select(s => s.Group?.Trim().ToLowerInvariant()).Distinct().Count() > 1)
        {
            warnings.Add(
                "The triggers of the pipeline name different concurrency groups: " +
                string.Join(", ", guarded.Select(s => $"{s.Name} {(s.Group == null ? "no group" : $"'{s.Group}'")}")) +
                ". A run keeps only the group of its own trigger free of overlaps. Use the same group on every trigger.");
        }

        var dropping = guarded.Where(s =>
            string.Equals(s.WhenBusy, Reject, StringComparison.OrdinalIgnoreCase) &&
            !AnsweringTriggers.Contains(s.NodeType.Split('@')[0], StringComparer.OrdinalIgnoreCase)).ToList();
        if (dropping.Count > 0)
        {
            warnings.Add(
                $"{Names(dropping)} uses 'whenBusy: Reject', but nobody waits for its answer: a start during an active " +
                "run is dropped and only shows as a failed execution. Use 'whenBusy: Wait' to keep it.");
        }

        return warnings;
    }

    private static string Names(IEnumerable<TriggerSetting> settings)
    {
        return string.Join(", ", settings.Select(s => s.Name));
    }

    private static object? Read(IDictionary<string, object?> properties, string key)
    {
        return properties.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private sealed record TriggerSetting(string Name, string NodeType, IDictionary<object, object>? Concurrency)
    {
        public string? Group => Text(GroupKey);

        public string? WhenBusy => Text(WhenBusyKey);

        private string? Text(string key)
        {
            return Concurrency?.FirstOrDefault(p =>
                string.Equals(p.Key.ToString(), key, StringComparison.OrdinalIgnoreCase)).Value?.ToString();
        }
    }
}
