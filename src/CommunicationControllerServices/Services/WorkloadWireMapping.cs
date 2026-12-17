using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     Maps a <c>DeployableWorkload</c> onto the discriminator the operator receives on the wire.
/// </summary>
/// <remarks>
///     One place, four call sites (deploy, undeploy, scale, operator reverse-sync). Each of them once carried its own
///     <c>workload is RtApplication ? … : …</c> ternary, which reported every new subtype as an Adapter. The operator
///     treats the kinds differently (namespace, owner reference, which cluster credentials the release receives), so
///     "silently an Adapter" is never a safe default: every subtype has an explicit arm, and an unknown one is refused.
/// </remarks>
internal static class WorkloadWireMapping
{
    /// <summary>The wire kind of <paramref name="workload" />.</summary>
    /// <exception cref="NotSupportedException">The workload is of a subtype this controller has no kind for.</exception>
    public static WorkloadTypeDto ResolveWorkloadType(RtDeployableWorkload workload) =>
        TryResolveWorkloadType(workload) ??
        throw new NotSupportedException(
            $"Workload '{workload.Name}' ({workload.RtId}) is of the type '{workload.CkTypeId}', which has no workload kind; it is never deployed.");

    /// <summary>The wire kind of <paramref name="workload" />, or <c>null</c> for a subtype without one.</summary>
    public static WorkloadTypeDto? TryResolveWorkloadType(RtDeployableWorkload workload) => workload switch
    {
        RtAdapterPool => WorkloadTypeDto.AdapterPool,
        RtApplication => WorkloadTypeDto.Application,
        RtAgentHostWorkload => WorkloadTypeDto.AgentHost,
        RtAdapter => WorkloadTypeDto.Adapter,
        _ => null,
    };
}
