using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Models;

/// <summary>
///     Answer (409) to a manual run that was not started because of the <c>concurrency</c> setting of its trigger
///     (AB#11359). Nothing of the run was executed.
/// </summary>
public class PipelineStartRefusedResponse : ErrorResponse
{
    /// <summary>
    ///     Machine-readable reason, for example <c>PIPELINE_RUN_ACTIVE</c>.
    /// </summary>
    public required string ErrorCode { get; init; }

    /// <summary>
    ///     The execution that is active; it can belong to another pipeline of the group. Null when the refusal has
    ///     another reason.
    /// </summary>
    public string? ActiveExecutionId { get; init; }
}
