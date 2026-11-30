namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     AB#9387: a trigger selection was refused before any trigger or schedule changed. The text names the cause and the ids
///     the caller gave, nothing else; it reaches the caller (method parameter <c>message</c>, REST 400).
/// </summary>
public sealed class PipelineTriggerSelectionException : Exception
{
    private PipelineTriggerSelectionException(bool isEmpty, string message) : base(message)
    {
        IsEmpty = isEmpty;
    }

    /// <summary>
    ///     <c>true</c>: the selected pipeline or data flow exists but has no triggers
    ///     (<c>PIPELINE_TRIGGERS_SELECTION_EMPTY</c>); <c>false</c>: the selection itself is invalid
    ///     (<c>PIPELINE_TRIGGERS_SELECTION_INVALID</c>).
    /// </summary>
    public bool IsEmpty { get; }

    internal static PipelineTriggerSelectionException Invalid(string message) => new(false, message);

    internal static PipelineTriggerSelectionException Empty(string message) => new(true, message);
}
