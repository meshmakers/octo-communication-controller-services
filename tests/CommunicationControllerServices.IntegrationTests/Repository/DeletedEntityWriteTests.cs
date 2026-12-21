using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Repository;

/// <summary>
///     <see cref="DeletedEntityWrite" /> relies on the exception the real engine and repository raise for a deleted
///     entity. The unit tests fake that exception; these tests raise it.
/// </summary>
[Collection("CommunicationController")]
public class DeletedEntityWriteTests(CommunicationControllerFixture fixture)
{
    public enum StateWrite
    {
        Pipeline,
        Trigger,
        Adapter
    }

    private async Task RunInTransactionAsync(Func<ITenantRepository, IOctoSession, Task> action)
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();
        await action(tenantRepository, session);
        await session.CommitTransactionAsync();
    }

    private Task InsertAsync<TEntity>(TEntity entity, params AssociationUpdateInfo[] associations)
        where TEntity : RtEntity, new() =>
        RunInTransactionAsync(async (tenantRepository, session) =>
        {
            var operationResult = new OperationResult();
            await tenantRepository.ApplyChangesAsync(session,
                new List<EntityUpdateInfo<TEntity>> { EntityUpdateInfo<TEntity>.CreateInsert(entity) },
                associations.ToList(), operationResult);
            operationResult.HasErrors.Should().BeFalse();
            operationResult.HasFatalErrors.Should().BeFalse();
        });

    private Task DeleteAsync(RtEntityId id, DeleteOptions options) =>
        RunInTransactionAsync((tenantRepository, session) =>
            tenantRepository.DeleteOneRtEntityByRtIdAsync(session, id.CkTypeId, id.RtId, options));

    /// <summary>
    ///     Inserts an entity of the kind with the associations its type requires, runs the test body and erases what is
    ///     left.
    /// </summary>
    private async Task WithEntityAsync(StateWrite kind, Func<RtEntityId, Task> test)
    {
        var name = $"deleted-write-{Guid.NewGuid():N}";
        var adapter = new RtEntityId(SystemCommunicationCkIds.RtCkAdapterTypeId, OctoObjectId.GenerateNewId());
        var dataFlow = new RtEntityId(SystemCommunicationCkIds.RtCkDataFlowTypeId, OctoObjectId.GenerateNewId());
        await InsertAsync(new RtAdapter
        {
            RtId = adapter.RtId, CkTypeId = adapter.CkTypeId, Name = name,
            CommunicationState = RtCommunicationStateEnum.Online,
            DeploymentState = RtDeploymentStateEnum.Undeployed,
            ConfigurationState = RtConfigurationStateEnum.Unconfigured
        });
        await InsertAsync(new RtDataFlow { RtId = dataFlow.RtId, CkTypeId = dataFlow.CkTypeId, Name = name });

        var id = adapter;
        if (kind == StateWrite.Pipeline)
        {
            id = new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, OctoObjectId.GenerateNewId());
            await InsertAsync(new RtPipeline
                {
                    RtId = id.RtId, CkTypeId = id.CkTypeId, Name = name, Enabled = true,
                    DeploymentState = RtDeploymentStateEnum.Deployed, PipelineDefinition = "name: test"
                },
                AssociationUpdateInfo.CreateInsert(id, dataFlow, SystemCkIds.RtCkParentChildRoleId),
                AssociationUpdateInfo.CreateInsert(id, adapter, SystemCommunicationCkIds.RtCkExecutesRoleId));
        }
        else if (kind == StateWrite.Trigger)
        {
            id = new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTriggerTypeId, OctoObjectId.GenerateNewId());
            await InsertAsync(new RtPipelineTrigger
                {
                    RtId = id.RtId, CkTypeId = id.CkTypeId, Name = name, Enabled = true,
                    DeploymentState = RtDeploymentStateEnum.Deployed, CronExpression = "0 * * * *"
                },
                AssociationUpdateInfo.CreateInsert(id, dataFlow, SystemCkIds.RtCkParentChildRoleId));
        }

        try
        {
            await test(id);
        }
        finally
        {
            foreach (var leftover in new[] { id, dataFlow, adapter }.Distinct())
            {
                try
                {
                    await DeleteAsync(leftover, DeleteOptions.Erase);
                }
                catch (Exception)
                {
                    // best effort: the test may have erased it already
                }
            }
        }
    }

    private async Task<(bool Written, int Skipped)> WriteStateAsync(StateWrite kind, RtEntityId id)
    {
        var repository = fixture.GetService<ICommunicationRepository>();
        var tenantId = fixture.TestTenantId;
        var skipped = 0;
        var written = await DeletedEntityWrite.TrySkipDeletedAsync(() => kind switch
        {
            StateWrite.Pipeline => repository.SetPipelineDeploymentStateAsync(tenantId, id,
                RtDeploymentStateEnum.Pending, null),
            StateWrite.Trigger => repository.SetPipelineTriggerDeploymentStateAsync(tenantId, id.RtId,
                RtDeploymentStateEnum.Pending),
            _ => repository.SetAdapterConfigurationStateAsync(tenantId, id, RtConfigurationStateEnum.Pending, null)
        }, () => skipped++);
        return (written, skipped);
    }

    [Theory]
    [InlineData(StateWrite.Pipeline)]
    [InlineData(StateWrite.Trigger)]
    [InlineData(StateWrite.Adapter)]
    public Task StateWrite_ErasedEntity_IsSkippedOnce(StateWrite kind) => WithEntityAsync(kind, async id =>
    {
        (await WriteStateAsync(kind, id)).Should().Be((true, 0), "the entity still exists");
        await DeleteAsync(id, DeleteOptions.Erase);

        (await WriteStateAsync(kind, id)).Should().Be((false, 1));
    });

    /// <summary>An engine before AB#11317 writes an archived entity, a later one refuses it. Neither may throw here.</summary>
    [Theory]
    [InlineData(StateWrite.Pipeline)]
    [InlineData(StateWrite.Trigger)]
    [InlineData(StateWrite.Adapter)]
    public Task StateWrite_ArchivedEntity_DoesNotThrowWithEitherEngine(StateWrite kind) =>
        WithEntityAsync(kind, async id =>
        {
            await DeleteAsync(id, DeleteOptions.Default);

            var (written, skipped) = await WriteStateAsync(kind, id);

            skipped.Should().Be(written ? 0 : 1);
        });
}
