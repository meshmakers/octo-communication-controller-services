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

    private static AdapterConfigurationDto Configuration(RtAdapter adapter, RtDataFlow dataFlow,
        params RtPipeline[] pipelines) => new(adapter.ToRtEntityId(), null,
        pipelines.Select(pipeline => new PipelineConfigurationDto(dataFlow.RtId, pipeline.ToRtEntityId(), false,
            pipeline.PipelineDefinition, [])).ToList());

    private void ArrangeUndeploy(RtDataFlow dataFlow, params (RtAdapter Adapter, RtPipeline Pipeline)[] deployed)
    {
        CommunicationRepository.GetPipelinesAsync(TenantId, dataFlow.RtId)
            .Returns(deployed.Select(entry => entry.Pipeline).ToList());
        foreach (var (adapter, pipeline) in deployed)
        {
            CommunicationRepository.GetAdapterByPipelineAsync(TenantId, pipeline.ToRtEntityId()).Returns(adapter);
        }
    }

    [Test]
    public async Task Undeploy_AdapterDeletedMeanwhile_TheOtherAdapterStillGetsItsConfiguration()
    {
        var otherAdapter = RtEntityCreator.CreateAdapter();
        var dataFlow = RtEntityCreator.CreateDataFlow();
        AdapterTenant.AddAdapter(_adapter.ToRtEntityId(), ConnectionId, Configuration(_adapter, dataFlow, _deleted));
        AdapterTenant.AddAdapter(otherAdapter.ToRtEntityId(), "otherConnectionId",
            Configuration(otherAdapter, dataFlow, _remaining));
        ArrangeUndeploy(dataFlow, (_adapter, _deleted), (otherAdapter, _remaining));
        CommunicationRepository.SetAdapterConfigurationStateAsync(TenantId, _adapter.ToRtEntityId(),
                Arg.Any<RtConfigurationStateEnum>(), Arg.Any<string?>())
            .ThrowsAsync(EntityNotFoundException.IdNotFound("RtEntity", _adapter.RtId.ToString()));

        await AdapterService.UndeployDataFlowAsync(TenantId, dataFlow.RtId);

        using var _ = Assert.Multiple();
        await AdapterHubCallbacks.Received(1).AdapterConfigurationUpdatedAsync(TenantId,
            Arg.Is<AdapterConfigurationDto>(config =>
                config.AdapterRtEntityId == otherAdapter.ToRtEntityId() && config.Pipelines.Count == 0));
        await AdapterHubCallbacks.DidNotReceive().AdapterConfigurationUpdatedAsync(TenantId,
            Arg.Is<AdapterConfigurationDto>(config => config.AdapterRtEntityId == _adapter.ToRtEntityId()));
        await TriggerManagementService.ReceivedWithAnyArgs(1).UnschedulePipelinesAsync(default!, default!);
    }

    [Test]
    public async Task Undeploy_AnotherFailureOfTheAdapterState_StillSurfaces()
    {
        var dataFlow = RtEntityCreator.CreateDataFlow();
        AdapterTenant.AddAdapter(_adapter.ToRtEntityId(), ConnectionId, Configuration(_adapter, dataFlow, _remaining));
        ArrangeUndeploy(dataFlow, (_adapter, _remaining));
        CommunicationRepository.SetAdapterConfigurationStateAsync(TenantId, _adapter.ToRtEntityId(),
                Arg.Any<RtConfigurationStateEnum>(), Arg.Any<string?>())
            .ThrowsAsync(new TimeoutException("database"));

        await Assert.That(async () => await AdapterService.UndeployDataFlowAsync(TenantId, dataFlow.RtId))
            .Throws<TimeoutException>();
    }

    [Test]
    public async Task Undeploy_DeletedPipeline_EveryPipelineIsWrittenOnceAndTheOtherFlowIsNotUndeployed()
    {
        var dataFlow = RtEntityCreator.CreateDataFlow();
        var otherFlow = RtEntityCreator.CreateDataFlow();
        var otherFlowPipeline = RtEntityCreator.CreatePipeline();
        var configuration = Configuration(_adapter, dataFlow, _deleted, _remaining);
        configuration.Pipelines.Add(new PipelineConfigurationDto(otherFlow.RtId, otherFlowPipeline.ToRtEntityId(),
            false, otherFlowPipeline.PipelineDefinition, []));
        AdapterTenant.AddAdapter(_adapter.ToRtEntityId(), ConnectionId, configuration);
        ArrangeUndeploy(dataFlow, (_adapter, _deleted), (_adapter, _remaining));
        CommunicationRepository.SetPipelineDeploymentStateAsync(TenantId, _deleted.ToRtEntityId(),
            Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>()).ThrowsAsync(NotFound());

        await AdapterService.UndeployDataFlowAsync(TenantId, dataFlow.RtId);

        using var _ = Assert.Multiple();
        await CommunicationRepository.Received(1).SetPipelineDeploymentStateAsync(TenantId, _deleted.ToRtEntityId(),
            RtDeploymentStateEnum.Undeployed, Arg.Any<string?>());
        await AssertRemainingWritten(RtDeploymentStateEnum.Undeployed);
        await CommunicationRepository.DidNotReceive().SetPipelineDeploymentStateAsync(TenantId,
            otherFlowPipeline.ToRtEntityId(), RtDeploymentStateEnum.Undeployed, Arg.Any<string?>());
        await AdapterHubCallbacks.Received(1).AdapterConfigurationUpdatedAsync(TenantId,
            Arg.Is<AdapterConfigurationDto>(config =>
                config.Pipelines.Count == 1 &&
                config.Pipelines.First().PipelineRtEntityId == otherFlowPipeline.ToRtEntityId()));
    }

    [Test]
    public async Task DeployAdapterConfiguration_DeletedPipeline_OthersArePendingAndTheConfigurationIsPushed()
    {
        Arrange(NotFound());
        InitAdapterConfiguration(_adapter, RtEntityCreator.CreateDataFlow(), [_deleted, _remaining]);
        CommunicationRepository.GetConfigurationsByPipelineAsync(TenantId, Arg.Any<OctoObjectId>()).Returns([]);

        await AdapterService.DeployAdapterConfigurationAsync(TenantId, _adapter.ToRtEntityId());

        await AssertRemainingWritten(RtDeploymentStateEnum.Pending);
        await AdapterHubCallbacks.Received(1).AdapterConfigurationUpdatedAsync(TenantId,
            Arg.Is<AdapterConfigurationDto>(config => config.AdapterRtEntityId == _adapter.ToRtEntityId()));
    }

    [Test]
    public async Task DeployPipeline_AnotherCachedPipelineIsDeleted_TheOthersArePendingAndTheNewOneIsPushed()
    {
        Arrange(NotFound());
        var added = RtEntityCreator.CreatePipeline();
        var dataFlow = RtEntityCreator.CreateDataFlow();
        CommunicationRepository.GetPipelineAsync(TenantId, added.ToRtEntityId()).Returns(added);
        CommunicationRepository.GetDataFlowByPipelineAsync(TenantId, added.RtId).Returns(dataFlow);
        CommunicationRepository.GetAdapterAsync(TenantId, _adapter.ToRtEntityId()).Returns(_adapter);
        CommunicationRepository.GetConfigurationsByPipelineAsync(TenantId, Arg.Any<OctoObjectId>()).Returns([]);

        await AdapterService.DeployPipelineAsync(TenantId, _adapter.ToRtEntityId(), added.ToRtEntityId());

        await AssertRemainingWritten(RtDeploymentStateEnum.Pending);
        await AdapterHubCallbacks.Received(1).AdapterConfigurationUpdatedAsync(TenantId,
            Arg.Is<AdapterConfigurationDto>(config =>
                config.Pipelines.Any(p => p.PipelineRtEntityId == added.ToRtEntityId())));
    }
}
