using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Models;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.PipelineExecutionServiceTests;

/// <summary>
///     AB#11317: an adapter that was deleted while its process still runs delivers its buffered executions. They are
///     stored before the sequence number of the adapter is written, so the refused write must not fail the sync.
/// </summary>
internal class BufferedExecutionsOfADeletedAdapterTests : PipelineExecutionServiceTestsBase
{
    private readonly RtEntityId _adapter = RtEntityCreator.CreateAdapter().ToRtEntityId();

    private static BufferedExecutionsSyncRequest Request() => new()
    {
        Executions =
        [
            new BufferedPipelineExecution
            {
                ExecutionId = "exec-1",
                PipelineRtEntityId = RtEntityCreator.CreatePipeline().ToRtEntityId(),
                Status = RtPipelineExecutionStatusEnum.Completed,
                TriggerType = RtPipelineTriggerTypeEnum.Manual,
                StartedAt = DateTime.UtcNow,
                SequenceNumber = 7
            }
        ]
    };

    [Test]
    public async Task Sync_AdapterDeleted_StoresTheExecutionsAndAnswersTheAdapter()
    {
        CommunicationRepository.GetExistingExecutionIdsAsync(TenantId, Arg.Any<IEnumerable<string>>())
            .Returns(new HashSet<string>());
        CommunicationRepository.UpdateAdapterSyncSequenceNumberAsync(TenantId, _adapter, 7)
            .ThrowsAsync(EntityNotFoundException.IdNotFound("RtEntity", _adapter.RtId.ToString()));

        var response = await PipelineExecutionService.ProcessBufferedExecutionsAsync(TenantId, _adapter, Request());

        using var _ = Assert.Multiple();
        await Assert.That(response.SyncedCount).IsEqualTo(1);
        await Assert.That(response.LastSequenceNumber).IsEqualTo(7);
        await CommunicationRepository.Received(1).BulkInsertPipelineExecutionsAsync(TenantId,
            Arg.Any<IEnumerable<RtPipelineExecution>>(), Arg.Any<RtEntityId>(), _adapter);
    }

    [Test]
    public async Task Sync_SequenceNumberWriteFailsOtherwise_FailsTheSync()
    {
        CommunicationRepository.GetExistingExecutionIdsAsync(TenantId, Arg.Any<IEnumerable<string>>())
            .Returns(new HashSet<string>());
        CommunicationRepository.UpdateAdapterSyncSequenceNumberAsync(TenantId, _adapter, 7)
            .ThrowsAsync(new InvalidOperationException("mongo down"));

        await Assert.ThrowsAsync<PipelineExecutionServiceException>(() =>
            PipelineExecutionService.ProcessBufferedExecutionsAsync(TenantId, _adapter, Request()));
    }
}
