using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Repository;

/// <summary>
///     System.Communication 4.22.0 restricts who may write workloads (DeployableWorkload and its derived Adapter,
///     Application and AdapterPool) and Helm repositories to <c>Interactive</c> and <c>Client</c> principals. The model is
///     imported into a real MongoDB tenant and the CK cache is rebuilt from it, so these tests also prove that the
///     <c>writeAccess</c> blocks survive the round trip; without them the engine would not enforce anything.
///     <para>
///         A pipeline in the mesh adapter opens its session with <c>RtSecurityContext.ForUser(subject, roles)</c> and no
///         principal kind, whether it runs as the adapter's service account, as a caller without a verified principal
///         (which falls back to the service account) or as a verified caller. That session is <c>Unknown</c>, the engine
///         refuses it for a restricted type with message 144 and rolls back the whole change set, so an <c>ApplyChanges</c>
///         node cannot rewrite a workload's chart, values, image keys or <c>ReceivesClusterSecrets</c>, or point it at
///         another chart repository. Signed-in users and client-credentials services (GraphQL, REST, the caller path of
///         ImportRt), blueprint seeds (the system path of the import) and the controller's own system sessions still write.
///     </para>
/// </summary>
[Collection("CommunicationController")]
public class WorkloadWriteAccessTests(CommunicationControllerFixture fixture)
{
    private const int WriteAccessRefused = 144;

    /// <summary>The session shapes a mesh adapter pipeline produces (PipelineIdentityResolver): no principal kind.</summary>
    public static TheoryData<string> PipelineSessions => new()
    {
        "service-account",
        "caller-without-verified-principal",
        "verified-caller"
    };

    private static RtSecurityContext PipelineSession(string shape) => shape switch
    {
        // Identity=ServiceAccount, and Identity=Caller without a verified caller, which resolves to the same account.
        "service-account" or "caller-without-verified-principal" =>
            RtSecurityContext.ForUser("octo-pipeline-sa-test", ["CommunicationManagement", "StreamDataReader"]),
        // Identity=Caller with a verified caller: the caller's subject and roles, still no principal kind.
        "verified-caller" => RtSecurityContext.ForUser("user-subject", ["CommunicationManagement", "UserManagement"]),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
    };

    [Theory]
    [MemberData(nameof(PipelineSessions))]
    public async Task PipelineSession_CreatingAnApplication_IsRefusedWith144_AndNothingIsPersisted(string shape)
    {
        var application = NewApplication();

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(PipelineSession(shape), [EntityUpdateInfo<RtApplication>.CreateInsert(application)]));

        ex.OperationResult.Messages.Should().Contain(m => m.MessageNumber == WriteAccessRefused);
        (await ReadAsync<RtApplication>(application.RtId)).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(PipelineSessions))]
    public async Task PipelineSession_UpdatingAnApplicationsChartValuesOrSecretsFlag_IsRefused(string shape)
    {
        var application = await CreateAsSystemAsync(NewApplication());
        var tampered = NewApplication(application.RtId);
        tampered.ChartName = "attacker-chart";
        tampered.ValuesYaml = "image:\n  privateRegistry: \"\"\n  repository: attacker/img\n  tag: x\n";
        tampered.ReceivesClusterSecrets = true;

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() => ApplyAsync(PipelineSession(shape),
            [EntityUpdateInfo<RtApplication>.CreateUpdate(application.ToRtEntityId(), tampered)]));

        ex.OperationResult.Messages.Should().Contain(m => m.MessageNumber == WriteAccessRefused);
        var stored = await ReadAsync<RtApplication>(application.RtId);
        stored!.ChartName.Should().Be("octo-mesh-demo-app");
        stored.ValuesYaml.Should().BeNull();
        stored.ReceivesClusterSecrets.Should().NotBe(true);
    }

    [Theory]
    [MemberData(nameof(PipelineSessions))]
    public async Task PipelineSession_UpdatingAnAdapter_IsRefused_BecauseTheBlockIsInherited(string shape)
    {
        var adapter = await CreateAsSystemAsync(await NewAdapterAsync());
        var tampered = await NewAdapterAsync(adapter.RtId);
        tampered.ChartName = "attacker-chart";

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() => ApplyAsync(PipelineSession(shape),
            [EntityUpdateInfo<RtAdapter>.CreateUpdate(adapter.ToRtEntityId(), tampered)]));

        ex.OperationResult.Messages.Should().Contain(m => m.MessageNumber == WriteAccessRefused);
        (await ReadAsync<RtAdapter>(adapter.RtId))!.ChartName.Should().NotBe("attacker-chart");
    }

    [Theory]
    [MemberData(nameof(PipelineSessions))]
    public async Task PipelineSession_CreatingAHelmRepository_IsRefused(string shape)
    {
        var repository = NewHelmRepository();

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() => ApplyAsync(PipelineSession(shape),
            [EntityUpdateInfo<RtHelmRepositoryConfiguration>.CreateInsert(repository)]));

        ex.OperationResult.Messages.Should().Contain(m => m.MessageNumber == WriteAccessRefused);
        (await ReadAsync<RtHelmRepositoryConfiguration>(repository.RtId)).Should().BeNull();
    }

    [Theory]
    [MemberData(nameof(PipelineSessions))]
    public async Task PipelineSession_LinkingAWorkloadToAnotherHelmRepository_IsRefused(string shape)
    {
        var application = await CreateAsSystemAsync(NewApplication());
        var repository = await CreateAsSystemAsync(NewHelmRepository());

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() => ApplyAsync<RtApplication>(
            PipelineSession(shape), [],
            [
                AssociationUpdateInfo.CreateInsert(application.ToRtEntityId(), repository.ToRtEntityId(),
                    SystemCommunicationCkIds.RtCkHelmRepositoryRoleId)
            ]));

        ex.OperationResult.Messages.Should().Contain(m => m.MessageNumber == WriteAccessRefused);
    }

    [Theory]
    [MemberData(nameof(PipelineSessions))]
    public async Task PipelineSession_DeletingAnApplication_IsRefused_AndTheApplicationStays(string shape)
    {
        var application = await CreateAsSystemAsync(NewApplication());

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() => ApplyAsync(PipelineSession(shape),
            [EntityUpdateInfo<RtApplication>.CreateDelete(application.ToRtEntityId())]));

        ex.OperationResult.Messages.Should().Contain(m => m.MessageNumber == WriteAccessRefused);
        (await ReadAsync<RtApplication>(application.RtId)).Should().NotBeNull();
    }

    /// <summary>
    ///     An association change is a write of both ends: creating an unrestricted Pipeline with its (mandatory) Executes
    ///     edge to a restricted Adapter is refused for a pipeline session because of the Adapter end, and allowed for a
    ///     client. The DataFlow end (ParentChild) is unrestricted.
    /// </summary>
    [Theory]
    [InlineData(RtPrincipalKind.Unknown, false)]
    [InlineData(RtPrincipalKind.Client, true)]
    public async Task LinkingAPipelineToAnAdapter_FollowsTheAdaptersWriteAccess(RtPrincipalKind kind, bool admitted)
    {
        var adapter = await CreateAsSystemAsync(await NewAdapterAsync());
        var dataFlow = await CreateAsSystemAsync(new RtDataFlow
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkDataFlowTypeId,
            Name = $"write-access-dataflow-{Guid.NewGuid():N}"
        });
        var pipeline = new RtPipeline
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkPipelineTypeId,
            Name = $"write-access-pipeline-{Guid.NewGuid():N}",
            Enabled = true,
            DeploymentState = RtDeploymentStateEnum.Undeployed,
            PipelineDefinition = "name: test"
        };
        var pipelineId = new RtEntityId(SystemCommunicationCkIds.RtCkPipelineTypeId, pipeline.RtId);
        var session = kind == RtPrincipalKind.Unknown
            ? PipelineSession("service-account")
            : RtSecurityContext.ForUser("caller", ["CommunicationManagement"], kind);
        List<EntityUpdateInfo<RtPipeline>> insert = [EntityUpdateInfo<RtPipeline>.CreateInsert(pipeline)];
        List<AssociationUpdateInfo> links =
        [
            AssociationUpdateInfo.CreateInsert(pipelineId,
                new RtEntityId(SystemCommunicationCkIds.RtCkDataFlowTypeId, dataFlow.RtId),
                SystemCkIds.RtCkParentChildRoleId),
            AssociationUpdateInfo.CreateInsert(pipelineId, adapter.ToRtEntityId(),
                SystemCommunicationCkIds.RtCkExecutesRoleId)
        ];

        if (admitted)
        {
            await ApplyAsync(session, insert, links);
            (await ReadAsync<RtPipeline>(pipeline.RtId)).Should().NotBeNull();
        }
        else
        {
            var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() => ApplyAsync(session, insert, links));
            ex.OperationResult.Messages.Should().Contain(m => m.MessageNumber == WriteAccessRefused);
            (await ReadAsync<RtPipeline>(pipeline.RtId)).Should().BeNull();
        }
    }

    [Theory]
    [InlineData(RtPrincipalKind.Interactive)]
    [InlineData(RtPrincipalKind.Client)]
    public async Task InteractiveOrClientPrincipal_CreatesAndUpdatesWorkloadsAndHelmRepositories(RtPrincipalKind kind)
    {
        var caller = RtSecurityContext.ForUser("caller", ["CommunicationManagement"], kind);
        var application = NewApplication();
        var repository = NewHelmRepository();

        await ApplyAsync(caller, [EntityUpdateInfo<RtApplication>.CreateInsert(application)]);
        await ApplyAsync(caller, [EntityUpdateInfo<RtHelmRepositoryConfiguration>.CreateInsert(repository)]);
        var updated = NewApplication(application.RtId);
        updated.ChartVersion = "3.5.90";
        await ApplyAsync(caller, [EntityUpdateInfo<RtApplication>.CreateUpdate(application.ToRtEntityId(), updated)],
        [
            AssociationUpdateInfo.CreateInsert(application.ToRtEntityId(), repository.ToRtEntityId(),
                SystemCommunicationCkIds.RtCkHelmRepositoryRoleId)
        ]);

        (await ReadAsync<RtApplication>(application.RtId))!.ChartVersion.Should().Be("3.5.90");
        (await ReadAsync<RtHelmRepositoryConfiguration>(repository.RtId)).Should().NotBeNull();
    }

    [Fact]
    public async Task SystemSession_OfTheController_StillWritesWorkloadState()
    {
        var application = await CreateAsSystemAsync(NewApplication());
        var updated = NewApplication(application.RtId);
        updated.DeploymentState = RtDeploymentStateEnum.Deployed;

        await ApplyAsync(RtSecurityContext.System,
            [EntityUpdateInfo<RtApplication>.CreateUpdate(application.ToRtEntityId(), updated)]);

        (await ReadAsync<RtApplication>(application.RtId))!.DeploymentState.Should().Be(RtDeploymentStateEnum.Deployed);
    }

    [Theory]
    [InlineData(RtPrincipalKind.Interactive)]
    [InlineData(RtPrincipalKind.Client)]
    public async Task ImportRt_CallerPath_InteractiveOrClient_ImportsAWorkload(RtPrincipalKind kind)
    {
        var rtId = OctoObjectId.GenerateNewId();

        await ImportAsCallerAsync(ApplicationYaml(rtId), RtImportCallerContext.UserInitiated("caller", kind));

        (await ReadAsync<RtApplication>(rtId)).Should().NotBeNull();
    }

    /// <summary>
    ///     The builder flow keeps working: an agent's tool call reaches the asset repository with the token the MCP
    ///     service exchanged for the agent client (an <c>act</c> claim, so principal kind Client), and imports a data flow
    ///     with its pipeline (linked to the adapter by the mandatory Executes edge) and a trigger through the caller path
    ///     of ImportRt. DataFlow, Pipeline and PipelineTrigger declare no writeAccess; the Executes edge touches the
    ///     restricted Adapter and is admitted for Client.
    /// </summary>
    [Fact]
    public async Task ImportRt_CallerPath_ClientImportsADataFlowWithPipelineAndTrigger_LinkedToAnAdapter()
    {
        var adapter = await CreateAsSystemAsync(await NewAdapterAsync());
        var dataFlowRtId = OctoObjectId.GenerateNewId();
        var pipelineRtId = OctoObjectId.GenerateNewId();
        var triggerRtId = OctoObjectId.GenerateNewId();

        await ImportAsCallerAsync($"""
            $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
            dependencies:
              - System.Communication-[4.22,5.0)
            entities:
              - rtId: '{dataFlowRtId}'
                ckTypeId: System.Communication/DataFlow
                attributes:
                  - id: System/Name
                    value: builder-flow-{dataFlowRtId}
              - rtId: '{pipelineRtId}'
                ckTypeId: System.Communication/Pipeline
                attributes:
                  - id: System/Name
                    value: builder-pipeline-{pipelineRtId}
                  - id: System/Enabled
                    value: true
                  - id: System.Communication/DeploymentState
                    value: 0
                associations:
                  - roleId: System/ParentChild
                    targetRtId: '{dataFlowRtId}'
                    targetCkTypeId: System.Communication/DataFlow
                  - roleId: System.Communication/Executes
                    targetRtId: '{adapter.RtId}'
                    targetCkTypeId: System.Communication/Adapter
              - rtId: '{triggerRtId}'
                ckTypeId: System.Communication/PipelineTrigger
                attributes:
                  - id: System/Enabled
                    value: false
                  - id: System.Bot/CronExpression
                    value: '0 0 * * *'
                associations:
                  - roleId: System/ParentChild
                    targetRtId: '{dataFlowRtId}'
                    targetCkTypeId: System.Communication/DataFlow
                  - roleId: System.Communication/Triggers
                    targetRtId: '{pipelineRtId}'
                    targetCkTypeId: System.Communication/Pipeline

            """, RtImportCallerContext.UserInitiated("agent-client", RtPrincipalKind.Client));

        (await ReadAsync<RtDataFlow>(dataFlowRtId)).Should().NotBeNull();
        (await ReadAsync<RtPipeline>(pipelineRtId)).Should().NotBeNull();
        (await ReadAsync<RtPipelineTrigger>(triggerRtId)).Should().NotBeNull();
    }

    [Fact]
    public async Task ImportRt_CallerPath_WithoutPrincipalKind_IsRefusedWith144_AndImportsNothing()
    {
        var rtId = OctoObjectId.GenerateNewId();

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => ImportAsCallerAsync(ApplicationYaml(rtId),
            RtImportCallerContext.UserInitiated("pipeline-or-unknown", RtPrincipalKind.Unknown)));

        ex.MessageNumber.Should().Be(WriteAccessRefused);
        (await ReadAsync<RtApplication>(rtId)).Should().BeNull();
    }

    [Fact]
    public async Task ImportRt_SystemPath_OfABlueprintSeed_ImportsAWorkloadAndAHelmRepository()
    {
        var applicationRtId = OctoObjectId.GenerateNewId();
        var repositoryRtId = OctoObjectId.GenerateNewId();
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);

        await fixture.GetService<IImportRtModelCommand>().ImportTextAsync(tenantRepository,
            ApplicationYaml(applicationRtId) + $"""
              - rtId: '{repositoryRtId}'
                ckTypeId: System.Communication/HelmRepositoryConfiguration
                rtWellKnownName: seed-helm-{repositoryRtId}
                attributes:
                  - id: System.Communication/RepositoryUrl
                    value: https://charts.example.com
                  - id: System.Communication/Channel
                    value: 1
            """, ImportStrategy.Upsert);

        (await ReadAsync<RtApplication>(applicationRtId)).Should().NotBeNull();
        (await ReadAsync<RtHelmRepositoryConfiguration>(repositoryRtId)).Should().NotBeNull();
    }

    private static string ApplicationYaml(OctoObjectId rtId) => $"""
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - System.Communication-[4.22,5.0)
        entities:
          - rtId: '{rtId}'
            ckTypeId: System.Communication/Application
            attributes:
              - id: System/Name
                value: import-app-{rtId}
              - id: System.Communication/DeploymentState
                value: 0
              - id: System.Communication/ChartName
                value: octo-mesh-demo-app

        """;

    private async Task ImportAsCallerAsync(string yaml, RtImportCallerContext caller)
    {
        var path = Path.Combine(Path.GetTempPath(), $"workload-write-access-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(path, yaml);
        try
        {
            var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
            await fixture.GetService<IImportRtModelCommand>().ImportAsCallerAsync(tenantRepository, path,
                ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, caller);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static RtApplication NewApplication(OctoObjectId? rtId = null) => new()
    {
        RtId = rtId ?? OctoObjectId.GenerateNewId(),
        CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
        Name = $"write-access-app-{Guid.NewGuid():N}",
        DeploymentState = RtDeploymentStateEnum.Undeployed,
        ChartName = "octo-mesh-demo-app",
        ChartVersion = "3.5.89"
    };

    private async Task<RtAdapter> NewAdapterAsync(OctoObjectId? rtId = null)
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        var adapter = await tenantRepository.CreateTransientRtEntityAsync<RtAdapter>();
        adapter.RtId = rtId ?? OctoObjectId.GenerateNewId();
        adapter.Name = $"write-access-adapter-{Guid.NewGuid():N}";
        adapter.ChartName = "octo-mesh-adapter";
        return adapter;
    }

    private static RtHelmRepositoryConfiguration NewHelmRepository() => new()
    {
        RtId = OctoObjectId.GenerateNewId(),
        CkTypeId = SystemCommunicationCkIds.RtCkHelmRepositoryConfigurationTypeId,
        RtWellKnownName = $"write-access-helm-{Guid.NewGuid():N}",
        RepositoryUrl = "https://attacker.example.com/charts",
        Channel = RtHelmChannelEnum.Release
    };

    private async Task<TEntity> CreateAsSystemAsync<TEntity>(TEntity entity) where TEntity : RtEntity, new()
    {
        await ApplyAsync(RtSecurityContext.System, [EntityUpdateInfo<TEntity>.CreateInsert(entity)]);
        return entity;
    }

    private async Task ApplyAsync<TEntity>(RtSecurityContext securityContext, List<EntityUpdateInfo<TEntity>> entities,
        List<AssociationUpdateInfo>? associations = null) where TEntity : RtEntity, new()
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        using var session = await tenantRepository.GetSessionAsync(securityContext);
        session.StartTransaction();
        try
        {
            var operationResult = new OperationResult();
            await tenantRepository.ApplyChangesAsync(session, entities, associations ?? [], operationResult);
            operationResult.HasErrors.Should().BeFalse(operationResult.GetMessages());
            await session.CommitTransactionAsync();
        }
        catch
        {
            await session.AbortTransactionAsync();
            throw;
        }
    }

    private async Task<TEntity?> ReadAsync<TEntity>(OctoObjectId rtId) where TEntity : RtEntity, new()
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        using var session = await tenantRepository.GetSessionAsync();
        return await tenantRepository.GetRtEntityByRtIdAsync<TEntity>(session, rtId);
    }
}
