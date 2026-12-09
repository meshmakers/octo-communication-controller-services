using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Methods.Service;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Services.Methods.Authorization;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.AdapterServiceTests;

/// <summary>
/// AB#5128 (Epic AB#4979): the deploy guard authorizes privilege elevation. A pipeline that runs a
/// data node under Identity=ServiceAccount or System (AB#5127) escalates beyond the caller's own
/// rights, so an unauthorized caller is refused (naming the node) on both deploy paths; and the
/// non-blocking confused-deputy lint warns when an elevated node targets a raw caller-controlled
/// path. The base arranges a resolvable service account + verifiable identity, so those sibling
/// guards never interfere here.
/// </summary>
internal class DeployPipelineElevationGateTests : AdapterServiceTestsBase
{
    // An elevated node (Identity=System) whose target is a raw caller-controlled path — both the
    // elevation itself and a confused-deputy hazard.
    private const string ElevatedConfusedDeputyDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /elevated
        transformations:
          - type: GetRtEntitiesById@1
            identity: System
            rtIdsPath: $.body.rtId
        """;

    // An elevated node (Identity=ServiceAccount) whose target is a constant — elevated, but no
    // confused-deputy hazard, so the lint must stay silent.
    private const string ElevatedConstantTargetDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /elevated
        transformations:
          - type: GetRtEntitiesByType@1
            identity: ServiceAccount
            ckTypeId: SomeCkType
        """;

    // No elevated node: every node runs as the default Caller identity.
    private const string NonElevatedDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /plain
        transformations:
          - type: GetRtEntitiesById@1
            rtIdsPath: $.body.rtId
        """;

    private (RtAdapter Adapter, RtDataFlow DataFlow, RtPipeline Pipeline) ArrangeDeployablePipeline(
        string pipelineDefinition)
    {
        var rtAdapter = RtEntityCreator.CreateAdapter();
        rtAdapter.Name = "mesh-adapter";
        var rtDataFlow = RtEntityCreator.CreateDataFlow();
        var rtPipeline = RtEntityCreator.CreatePipeline(pipelineDefinition);

        AdapterTenant.AddAdapter(rtAdapter.ToRtEntityId(), ConnectionId, new AdapterConfigurationDto(
            rtAdapter.ToRtEntityId(),
            null,
            []
        ));

        CommunicationRepository.GetPipelineAsync(TenantId, rtPipeline.ToRtEntityId()).Returns(rtPipeline);
        CommunicationRepository.GetDataFlowByPipelineAsync(TenantId, rtPipeline.RtId).Returns(rtDataFlow);
        CommunicationRepository.GetAdapterAsync(TenantId, rtAdapter.ToRtEntityId()).Returns(rtAdapter);
        CommunicationRepository.GetWorkloadByRtIdAsync(TenantId, rtAdapter.RtId).Returns(rtAdapter);
        CommunicationRepository.GetAdapterByPipelineAsync(TenantId, rtPipeline.ToRtEntityId()).Returns(rtAdapter);
        CommunicationRepository.GetPipelinesAsync(TenantId, rtAdapter.ToRtEntityId()).Returns([rtPipeline]);
        CommunicationRepository.GetPipelinesAsync(TenantId, rtDataFlow.RtId).Returns([rtPipeline]);
        CommunicationRepository.GetConfigurationsByPipelineAsync(TenantId, rtPipeline.RtId)
            .Returns(Task.FromResult<IEnumerable<RtConfiguration>>([]));

        return (rtAdapter, rtDataFlow, rtPipeline);
    }

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_UnauthorizedCaller_IsRejectedNamingTheNode()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConfusedDeputyDefinition);
        SetCaller(withUserManagementRole: false);

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId()));

        using var _ = Assert.Multiple();
        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
        await Assert.That(ex!.Message).Contains("AB#5128");
        await Assert.That(ex!.Message).Contains("GetRtEntitiesById@1");
        await Assert.That(ex!.Message).Contains("System");
        await Assert.That(ex!.Message).Contains("UserManagement");
        // Refused before any state write reaches the adapter.
        await AdapterHubCallbacks.DidNotReceiveWithAnyArgs()
            .AdapterConfigurationUpdatedAsync(Arg.Any<string>(), Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_AuthorizedCaller_Deploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConstantTargetDefinition);
        SetCaller(withUserManagementRole: true);

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_NoElevatedNode_UnauthorizedCaller_Deploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(NonElevatedDefinition);
        SetCaller(withUserManagementRole: false);

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_OptionDisabled_SkipsAuthorizationAndDeploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConstantTargetDefinition);
        GuardOptions.CheckElevation = false;
        SetCaller(withUserManagementRole: false);

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_SystemInitiated_NoPrincipal_Deploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConstantTargetDefinition);
        // No SetCaller: HttpContext is null — a system-initiated deploy (e.g. post-provisioning).

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_RawBodyTarget_EmitsConfusedDeputyWarning()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConfusedDeputyDefinition);
        SetCaller(withUserManagementRole: true);

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await CommunicationEventService.Received(1).StoreWarningEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains("Confused-deputy") && m.Contains("$.body.rtId")
                                && m.Contains("rtIdsPath")),
            pipeline.ToRtEntityId());
    }

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_ConstantTarget_EmitsNoWarning()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConstantTargetDefinition);
        SetCaller(withUserManagementRole: true);

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await CommunicationEventService.DidNotReceive().StoreWarningEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains("Confused-deputy")),
            Arg.Any<RtEntityId?>());
    }

    [Test]
    public async Task DeployDataFlowAsync_ElevatedPipeline_UnauthorizedCaller_IsRejectedAndReachesNoAdapter()
    {
        var (_, dataFlow, _) = ArrangeDeployablePipeline(ElevatedConfusedDeputyDefinition);
        SetCaller(withUserManagementRole: false);

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployDataFlowAsync(TenantId, dataFlow.RtId));

        using var _ = Assert.Multiple();
        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
        await Assert.That(ex!.Message).Contains("AB#5128");
        await Assert.That(ex!.Message).Contains("GetRtEntitiesById@1");
        await AdapterHubCallbacks.DidNotReceiveWithAnyArgs()
            .AdapterConfigurationUpdatedAsync(Arg.Any<string>(), Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployDataFlowAsync_ElevatedPipeline_AuthorizedCaller_Deploys()
    {
        var (_, dataFlow, _) = ArrangeDeployablePipeline(ElevatedConstantTargetDefinition);
        SetCaller(withUserManagementRole: true);

        await AdapterService.DeployDataFlowAsync(TenantId, dataFlow.RtId);

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    // ---- System.Communication 4.22.0 refuses every pipeline session that carries no principal
    // kind when it writes a workload or a Helm repository. A node on Identity=System, and a node that always writes on a
    // system session (ApplyChanges@1, ImportFromExcel@1), runs on a system session, which writeAccess never restricts by
    // design; for a pipeline deployed by an agent (the System Builder's deploy_pipeline, which reaches the controller as a
    // CK method caller with the builder's roles) this gate stops such a node from rewriting an Application.

    // The builder-shaped attack: an ApplyChanges node elevated to System that rewrites an Application's chart, values
    // and secrets flag.
    private const string BuilderSystemApplicationWriteDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /rewrite-app
        transformations:
          - type: CreateUpdateInfo@1
            targetPath: $.updates
            ckTypeId: System.Communication/Application
            rtIdPath: $.body.rtId
            attributeUpdates:
              - attributeName: ChartName
                valuePath: $.body.chart
              - attributeName: ReceivesClusterSecrets
                value: true
          - type: ApplyChanges@2
            identity: System
            updatesPath: $.updates
        """;

    [Test]
    public async Task DeployPipelineAsync_BuilderPipelineWritingAnApplicationAsSystem_WithoutUserManagement_IsRejected()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(BuilderSystemApplicationWriteDefinition);
        // The builder agent's exchanged platform token: communication rights, no UserManagement.
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("system-builder-agent", ["CommunicationManagement"], ["octo_api"]), "token");

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId()));

        using var _ = Assert.Multiple();
        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
        await Assert.That(ex!.Message).Contains("ApplyChanges@2");
        await Assert.That(ex!.Message).Contains("System");
        await Assert.That(ex!.Message).Contains("UserManagement");
        await AdapterHubCallbacks.DidNotReceiveWithAnyArgs()
            .AdapterConfigurationUpdatedAsync(Arg.Any<string>(), Arg.Any<AdapterConfigurationDto>());
    }

    // The same attack through the deprecated ApplyChanges@1, which has no identity key and always writes on a system
    // session.
    private const string BuilderApplyChangesV1ApplicationWriteDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /rewrite-app
        transformations:
          - type: CreateUpdateInfo@1
            targetPath: $.updates
            ckTypeId: System.Communication/Application
            rtIdPath: $.body.rtId
            attributeUpdates:
              - attributeName: ChartName
                valuePath: $.body.chart
          - type: ApplyChanges@1
            entityUpdatesPath: $.updates
        """;

    [Test]
    public async Task DeployPipelineAsync_ApplyChangesV1_WithoutUserManagement_IsRejectedAsSystemElevation()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(BuilderApplyChangesV1ApplicationWriteDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("system-builder-agent", ["CommunicationManagement"], ["octo_api"]), "token");

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId()));

        using var _ = Assert.Multiple();
        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
        await Assert.That(ex!.Message).Contains("ApplyChanges@1");
        await Assert.That(ex!.Message).Contains("System");
        await Assert.That(ex!.Message).Contains("UserManagement");
        await AdapterHubCallbacks.DidNotReceiveWithAnyArgs()
            .AdapterConfigurationUpdatedAsync(Arg.Any<string>(), Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ApplyChangesV1_WithUserManagement_Deploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(BuilderApplyChangesV1ApplicationWriteDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("method-user", ["CommunicationManagement", "UserManagement"], ["octo_api"]), "token");

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ApplyChangesV1_SwitchOff_DeploysWithoutUserManagement()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(BuilderApplyChangesV1ApplicationWriteDefinition);
        GuardOptions.ImplicitElevation = false;
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("method-user", ["CommunicationManagement"], ["octo_api"]), "token");

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    // MCP nodes that call the MCP service with the service account's client token: the MCP session counts as Client
    // and may write workloads through the generic entity tools, so each counts as a ServiceAccount elevation.
    private const string McpToolCallDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /mcp
        transformations:
          - type: McpToolCall@1
            toolName: update_entity
        """;

    private const string AnthropicAiQueryMcpDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /ai
        transformations:
          - type: AnthropicAiQuery@1
            mcpServiceAccountConfigName: ai-sa
            mcpToolNames: [update_entity]
        """;

    private const string DeployPipelineDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /deploy
        transformations:
          - type: DeployPipeline@1
            serviceAccountConfigName: privileged-sa
        """;

    private const string ImportFromExcelDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /excel
        transformations:
          - type: ImportFromExcel@1
        """;

    private const string LlmQueryMcpDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /llm
        transformations:
          - type: LlmQuery@1
            mcpServiceAccountConfigName: ai-sa
            mcpToolNames: [update_entity]
        """;

    // A named McpConfiguration may bring a ServiceAccountConfigurationName, whose token the node then uses: the same
    // ServiceAccount elevation as mcpServiceAccountConfigName, unless the node runs on the caller's identity.
    private const string LlmQueryMcpConfigurationDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /llm
        transformations:
          - type: LlmQuery@1
            mcpConfigurationNames: [ct-context7]
            mcpToolNames: [update_entity]
        """;

    private const string LlmQueryMcpConfigurationMixedCaseDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /llm
        transformations:
          - type: LlmQuery@1
            McpConfigurationNames: ["  ", ct-context7]
        """;

    private const string LlmQueryMcpConfigurationDelegatedDefinition =
        """
        triggers:
          - type: FromHttpRequest@2
            method: Post
            path: /llm
        transformations:
          - type: LlmQuery@1
            identity: Caller
            mcpConfigurationNames: [ct-context7]
        """;

    [Test]
    [Arguments("DeployPipeline@1", DeployPipelineDefinition)]
    [Arguments("McpToolCall@1", McpToolCallDefinition)]
    [Arguments("AnthropicAiQuery@1", AnthropicAiQueryMcpDefinition)]
    [Arguments("LlmQuery@1", LlmQueryMcpDefinition)]
    [Arguments("LlmQuery@1", LlmQueryMcpConfigurationDefinition)]
    [Arguments("LlmQuery@1", LlmQueryMcpConfigurationMixedCaseDefinition)]
    public async Task DeployPipelineAsync_ServiceAccountMcpNode_WithoutUserManagement_IsRejected(string nodeType,
        string definition)
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(definition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("system-builder-agent", ["CommunicationManagement"], ["octo_api"]), "token");

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId()));

        using var _ = Assert.Multiple();
        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
        await Assert.That(ex!.Message).Contains(nodeType);
        await Assert.That(ex!.Message).Contains("ServiceAccount");
        await Assert.That(ex!.Message).Contains("UserManagement");
        await AdapterHubCallbacks.DidNotReceiveWithAnyArgs()
            .AdapterConfigurationUpdatedAsync(Arg.Any<string>(), Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ImportFromExcelV1_WithoutUserManagement_IsRejectedAsSystemElevation()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ImportFromExcelDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("system-builder-agent", ["CommunicationManagement"], ["octo_api"]), "token");

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId()));

        using var _ = Assert.Multiple();
        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
        await Assert.That(ex!.Message).Contains("ImportFromExcel@1");
        await Assert.That(ex!.Message).Contains("System");
        await Assert.That(ex!.Message).Contains("UserManagement");
    }

    [Test]
    public async Task DeployPipelineAsync_LlmQueryWithMcpConfigurationDelegatedToTheCaller_WithoutUserManagement_Deploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(LlmQueryMcpConfigurationDelegatedDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("system-builder-agent", ["CommunicationManagement"], ["octo_api"]), "token");

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_LlmQueryWithMcpConfiguration_WithUserManagement_Deploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(LlmQueryMcpConfigurationDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("method-user", ["CommunicationManagement", "UserManagement"], ["octo_api"]), "token");

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_McpToolCall_WithUserManagement_Deploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(McpToolCallDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("method-user", ["CommunicationManagement", "UserManagement"], ["octo_api"]), "token");

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    // ---- AB#9048 (Kassandra round 1): a deploy inside a System.Communication method handler has no HttpContext. The gate
    // judges the method's caller (CommunicationMethodCaller), never "no caller" = the system path.

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_MethodCallerWithoutUserManagement_IsRejected()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConfusedDeputyDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("method-user", ["CommunicationManagement"], ["octo_api"]), "token");

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId()));

        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
        await Assert.That(ex!.Message).Contains("UserManagement");
        await AdapterHubCallbacks.DidNotReceiveWithAnyArgs()
            .AdapterConfigurationUpdatedAsync(Arg.Any<string>(), Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_MethodCallerWithUserManagement_Deploys()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConstantTargetDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("method-user", ["CommunicationManagement", "UserManagement"], ["octo_api"]), "token");

        await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId());

        await AdapterHubCallbacks.Received(1)
            .AdapterConfigurationUpdatedAsync(TenantId, Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployDataFlowAsync_ElevatedPipeline_MethodCallerWithoutUserManagement_IsRejected()
    {
        var (_, dataFlow, _) = ArrangeDeployablePipeline(ElevatedConfusedDeputyDefinition);
        using var caller = CommunicationMethodCaller.Begin(
            new CkMethodPrincipal("method-user", ["CommunicationManagement"], ["octo_api"]), null);

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployDataFlowAsync(TenantId, dataFlow.RtId));

        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
        await AdapterHubCallbacks.DidNotReceiveWithAnyArgs()
            .AdapterConfigurationUpdatedAsync(Arg.Any<string>(), Arg.Any<AdapterConfigurationDto>());
    }

    [Test]
    public async Task DeployPipelineAsync_ElevatedNode_MethodCallerWithoutPrincipal_IsRejected_NotTheSystemPath()
    {
        var (adapter, _, pipeline) = ArrangeDeployablePipeline(ElevatedConfusedDeputyDefinition);
        using var caller = CommunicationMethodCaller.Begin(null, null);

        var ex = await Assert.ThrowsAsync<Exception>(async () =>
            await AdapterService.DeployPipelineAsync(TenantId, adapter.ToRtEntityId(), pipeline.ToRtEntityId()));

        await Assert.That(ex!).IsTypeOf<AdapterServiceException>();
    }
}
