using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using System.Diagnostics.CodeAnalysis;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Caches.Adapters;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Runtime.Contracts;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.AdapterServiceTests;

/// <summary>
///     A pipeline (or the adapter itself) deleted after the configuration was cached must not stop the state writes of
///     the other pipelines. The repository answers such a write with the engine's not-found error as the inner exception.
/// </summary>
internal class DeletedPipelineStateWriteTests : AdapterServiceTestsBase
{
    private readonly RtAdapter _adapter = RtEntityCreator.CreateAdapter();
    private readonly RtPipeline _deleted = RtEntityCreator.CreatePipeline();
    private readonly RtPipeline _remaining = RtEntityCreator.CreatePipeline();

    private void Arrange(Exception failure)
    {
        var dataFlow = RtEntityCreator.CreateDataFlow();
        AdapterTenant.AddAdapter(_adapter.ToRtEntityId(), ConnectionId, new AdapterConfigurationDto(
            _adapter.ToRtEntityId(), null,
            [
                new PipelineConfigurationDto(dataFlow.RtId, _deleted.ToRtEntityId(), false, _deleted.PipelineDefinition, []),
                new PipelineConfigurationDto(dataFlow.RtId, _remaining.ToRtEntityId(), false, _remaining.PipelineDefinition, [])
            ]));
        CommunicationRepository.SetPipelineDeploymentStateAsync(TenantId, _deleted.ToRtEntityId(),
            Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>()).ThrowsAsync(failure);
    }

    private Exception NotFound() => CommunicationRepositoryException.CommonFailedSetPipelineDeploymentState(TenantId,
        _deleted.ToRtEntityId(), RtDeploymentStateEnum.Deployed,
        EntityNotFoundException.IdNotFound("RtEntity", _deleted.RtId.ToString()));

    private Task AssertRemainingWritten(RtDeploymentStateEnum state) => CommunicationRepository.Received(1)
        .SetPipelineDeploymentStateAsync(TenantId, _remaining.ToRtEntityId(), state, Arg.Any<string?>());

    [Test]
    public async Task SuccessAck_DeletedPipeline_OthersGetTheirStateAndTheEventIsStored()
    {
        Arrange(NotFound());

        await AdapterService.UpdateConfigurationStateAsync(TenantId, _adapter.ToRtEntityId(),
            new DeploymentResult { IsSuccess = true });

        await AssertRemainingWritten(RtDeploymentStateEnum.Deployed);
        await CommunicationEventService.Received(1).StoreInformationEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains("deployed successfully")), _adapter.ToRtEntityId());
    }

    [Test]
    public async Task FailureAck_DeletedPipeline_OthersGetTheirStateAndTheEventIsStored()
    {
        Arrange(NotFound());

        await AdapterService.UpdateConfigurationStateAsync(TenantId, _adapter.ToRtEntityId(),
            new DeploymentResult { IsSuccess = false });

        await AssertRemainingWritten(RtDeploymentStateEnum.Deployed);
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains("deployment failed")), _adapter.ToRtEntityId());
    }

    [Test]
    public async Task Ack_DeletedAdapter_PipelinesStillGetTheirState()
    {
        Arrange(NotFound());
        CommunicationRepository.SetAdapterConfigurationStateAsync(TenantId, _adapter.ToRtEntityId(),
                Arg.Any<RtConfigurationStateEnum>(), Arg.Any<string?>())
            .ThrowsAsync(EntityNotFoundException.IdNotFound("RtEntity", _adapter.RtId.ToString()));

        await AdapterService.UpdateConfigurationStateAsync(TenantId, _adapter.ToRtEntityId(),
            new DeploymentResult { IsSuccess = true });

        await AssertRemainingWritten(RtDeploymentStateEnum.Deployed);
    }

    [Test]
    public async Task Ack_AnotherFailure_StillSurfaces()
    {
        Arrange(CommunicationRepositoryException.CommonFailedSetPipelineDeploymentState(TenantId,
            _deleted.ToRtEntityId(), RtDeploymentStateEnum.Deployed, new TimeoutException("database")));

        await Assert.That(async () => await AdapterService.UpdateConfigurationStateAsync(TenantId,
                _adapter.ToRtEntityId(), new DeploymentResult { IsSuccess = true }))
            .Throws<CommunicationRepositoryException>();
    }

    [Test]
    public async Task Unregister_DeletedPipeline_OthersArePendingAndTheAdapterIsUnregistered()
    {
        Arrange(NotFound());

        await AdapterService.UnregisterAsync(TenantId, _adapter.ToRtEntityId(), ConnectionId);

        await AssertRemainingWritten(RtDeploymentStateEnum.Pending);
        await CommunicationRepository.Received(1).SetAdapterCommunicationStateAsync(TenantId,
            _adapter.ToRtEntityId(), RtCommunicationStateEnum.Unregistered);
    }

    [Test]
    public async Task Disconnect_DeletedPipeline_OthersArePendingAndTheAdapterIsOffline()
    {
        Arrange(NotFound());

        await AdapterService.SetAdapterCommunicationStateOfflineAsync(TenantId, _adapter.ToRtEntityId(), ConnectionId);

        await AssertRemainingWritten(RtDeploymentStateEnum.Pending);
        await CommunicationRepository.Received(1).SetAdapterCommunicationStateAsync(TenantId,
            _adapter.ToRtEntityId(), RtCommunicationStateEnum.Offline);
    }
}
