using System.Text.Json.Nodes;
using FluentAssertions;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Repository;

/// <summary>
///     AB#10171: a <c>PostgreSqlConfiguration</c> a pipeline <c>Uses</c>, stored in and read back from a real MongoDB through
///     the query of the adapter projection. The engine encrypts the password, the adapter's JSON carries it revealed and
///     <c>TlsMode</c> as a number, and the JSON without the reveal step carries only the marker.
/// </summary>
[Collection("CommunicationController")]
public class PostgreSqlConfigurationTests(CommunicationControllerFixture fixture)
{
    private const string Password = "zq10171-postgres-pw";

    [Fact]
    public async Task StoredConfiguration_ShipsThePasswordToTheAdapterOnly_AndTlsModeAsNumber()
    {
        var pipelineRtId = await InsertPipelineWithConfigurationAsync();

        var configurations = await fixture.GetService<ICommunicationRepository>()
            .GetConfigurationsByPipelineAsync(fixture.TestTenantId, pipelineRtId);

        var stored = configurations.Should().ContainSingle().Subject.Should().BeOfType<RtPostgreSqlConfiguration>()
            .Subject;
        stored.Password!.IsProtected.Should().BeTrue("the engine encrypts every written secret");
        stored.Password.Envelope.Should().NotContain(Password);

        var shipped = JsonNode.Parse(stored.SerializeWithRevealedSecrets(
            fixture.GetService<IWorkloadEncryptionService>(), fixture.TestTenantId))!.AsObject();
        shipped["host"]!.GetValue<string>().Should().Be("db.example.com");
        shipped["port"]!.GetValue<int>().Should().Be(5432);
        shipped["database"]!.GetValue<string>().Should().Be("sync");
        shipped["username"]!.GetValue<string>().Should().Be("octo");
        shipped["password"]!.GetValue<string>().Should().Be(Password);
        shipped["tlsMode"]!.ToJsonString().Should().Be("2");
        shipped["attributes"]!["TlsMode"]!.ToJsonString().Should().Be("2");

        var notRevealed = stored.Serialize();
        notRevealed.Should().NotContain(Password).And.NotContain("enc:v2").And.Contain("\"password\":{\"isSet\":true");
    }

    private async Task<OctoObjectId> InsertPipelineWithConfigurationAsync()
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var configuration = new RtPostgreSqlConfiguration
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkPostgreSqlConfigurationTypeId,
            RtWellKnownName = $"postgres-{Guid.NewGuid():N}",
            Host = "db.example.com",
            Port = 5432,
            Database = "sync",
            Username = "octo",
            Password = RtSecretValue.Pending(Password),
            TlsMode = RtPostgreSqlTlsModeEnum.Disable
        };
        await tenantRepository.InsertOneRtEntityAsync(session, configuration);

        var dataFlow = new RtDataFlow
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkDataFlowTypeId,
            Name = $"postgres-dataflow-{Guid.NewGuid():N}"
        };
        await ApplyAsync(EntityUpdateInfo<RtDataFlow>.CreateInsert(dataFlow), []);

        var adapter = await tenantRepository.CreateTransientRtEntityAsync<RtAdapter>();
        adapter.RtId = OctoObjectId.GenerateNewId();
        adapter.Name = $"postgres-adapter-{Guid.NewGuid():N}";
        await tenantRepository.InsertOneRtEntityAsync(session, adapter);

        var pipeline = new RtPipeline
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkPipelineTypeId,
            Name = $"postgres-pipeline-{Guid.NewGuid():N}",
            Enabled = true,
            DeploymentState = RtDeploymentStateEnum.Undeployed,
            PipelineDefinition = "name: test"
        };
        var pipelineId = new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipeline.RtId);
        await ApplyAsync(EntityUpdateInfo<RtPipeline>.CreateInsert(pipeline),
        [
            AssociationUpdateInfo.CreateInsert(pipelineId,
                new RtEntityId(SystemCommunicationCkIds.RtCkDataFlowTypeId, dataFlow.RtId),
                SystemCkIds.RtCkParentChildRoleId),
            AssociationUpdateInfo.CreateInsert(pipelineId, adapter.ToRtEntityId(),
                SystemCommunicationCkIds.RtCkExecutesRoleId),
            AssociationUpdateInfo.CreateInsert(pipelineId,
                new RtEntityId(SystemCommunicationCkIds.RtCkPostgreSqlConfigurationTypeId, configuration.RtId),
                SystemCommunicationCkIds.RtCkUsesRoleId)
        ]);

        await session.CommitTransactionAsync();
        return pipeline.RtId;

        async Task ApplyAsync<TEntity>(EntityUpdateInfo<TEntity> entity, List<AssociationUpdateInfo> associations)
            where TEntity : RtEntity, new()
        {
            var operationResult = new OperationResult();
            await tenantRepository.ApplyChangesAsync(session, new List<EntityUpdateInfo<TEntity>> { entity },
                associations, operationResult);
            operationResult.HasErrors.Should().BeFalse(operationResult.GetMessages());
            operationResult.HasFatalErrors.Should().BeFalse(operationResult.GetMessages());
        }
    }
}
