using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     Every workload subtype has an explicit wire kind; nothing falls back to Adapter. An agent host sent as an
///     adapter would receive the adapter's credentials and the cluster's broker password.
/// </summary>
internal class WorkloadWireMappingTests
{
    [Test]
    public async Task EachSubtype_MapsToItsOwnKind()
    {
        await Assert.That(WorkloadWireMapping.ResolveWorkloadType(new RtAdapter())).IsEqualTo(WorkloadTypeDto.Adapter);
        await Assert.That(WorkloadWireMapping.ResolveWorkloadType(new RtApplication()))
            .IsEqualTo(WorkloadTypeDto.Application);
        await Assert.That(WorkloadWireMapping.ResolveWorkloadType(new RtAdapterPool()))
            .IsEqualTo(WorkloadTypeDto.AdapterPool);
        await Assert.That(WorkloadWireMapping.ResolveWorkloadType(new RtAgentHostWorkload()))
            .IsEqualTo(WorkloadTypeDto.AgentHost);
    }

    [Test]
    public async Task UnknownSubtype_IsRefused_NeverAnAdapter()
    {
        var unknown = new UnknownWorkload();

        await Assert.That(WorkloadWireMapping.TryResolveWorkloadType(unknown)).IsNull();
        await Assert.That(() => WorkloadWireMapping.ResolveWorkloadType(unknown)).Throws<NotSupportedException>();
    }

    private sealed class UnknownWorkload : RtDeployableWorkload;
}
