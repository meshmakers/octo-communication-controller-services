namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     AB#9387: which pipeline triggers a DeployTriggers / UndeployTriggers acts on. At most one kind per call: a list of
///     trigger RtIds, the triggers of one pipeline, or the triggers of one data flow. None of them (<see cref="All" />) is
///     every trigger of the tenant, exactly as before.
/// </summary>
/// <param name="TriggerRtIds">Only these triggers (RtIds as given by the caller, validated by the service).</param>
/// <param name="PipelineRtId">Only the triggers that trigger this pipeline.</param>
/// <param name="DataFlowRtId">Only the triggers of this data flow.</param>
public sealed record PipelineTriggerSelection(
    IReadOnlyList<string>? TriggerRtIds = null,
    string? PipelineRtId = null,
    string? DataFlowRtId = null)
{
    /// <summary>No selection: every trigger of the tenant.</summary>
    public static PipelineTriggerSelection All { get; } = new();

    /// <summary><c>true</c> when no selection kind is given.</summary>
    public bool IsAll => TriggerRtIds is null && PipelineRtId is null && DataFlowRtId is null;

    /// <summary>The number of selection kinds given (valid: 0 or 1).</summary>
    public int KindCount =>
        (TriggerRtIds is null ? 0 : 1) + (PipelineRtId is null ? 0 : 1) + (DataFlowRtId is null ? 0 : 1);
}
