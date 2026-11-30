using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;

/// <summary>
///     AB#9387: one pipeline trigger of a tenant with the data flow it belongs to (ParentChild) and the pipelines it
///     triggers (Triggers association).
/// </summary>
/// <param name="Trigger">The trigger entity.</param>
/// <param name="DataFlowRtId">The data flow of the trigger, <c>null</c> when it belongs to none.</param>
/// <param name="PipelineRtIds">The pipelines the trigger triggers, empty when it triggers none.</param>
public sealed record PipelineTriggerTopology(
    RtPipelineTrigger Trigger,
    OctoObjectId? DataFlowRtId,
    IReadOnlyList<OctoObjectId> PipelineRtIds);
