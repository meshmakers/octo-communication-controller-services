using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands.Payloads;
using Microsoft.Extensions.DependencyInjection;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.DeploymentSiteServiceTests;

/// <summary>
///     AB#11118: an agent host workload runs only with its own host client. The controller rotates the client on every
///     deploy that passed every check, never on a refused one (a refusal must not invalidate the running pod's
///     secret), puts id and secret only secret-flagged on the deploy event, revokes the client on undeploy and never
///     lets the secret reach a log, an event, a state message or an exception text.
/// </summary>
/// <remarks>The chart paths are asserted as literals: they are the contract with the agent host chart (AB#11119).</remarks>
internal class AgentHostWorkloadDeploymentTests : PoolServiceTestsBase
{
    private const string Secret = "agent-host-plaintext-secret-value-0123456789";
    private const string Refusal = "the operator of deploymentSite 'cloud-site' did not declare the workload kind AgentHost";

    private readonly RtDeploymentSite _site = new()
    {
        RtId = OctoObjectId.GenerateNewId(),
        CkTypeId = SystemCommunicationCkIds.RtCkDeploymentSiteTypeId,
        Name = "cloud-site",
        Environment = RtEnvironmentEnum.Cloud
    };

    private RtAgentHostWorkload ArrangeAgentHost(string? chartName = "octo-agent-host")
    {
        var workload = new RtAgentHostWorkload
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkAgentHostWorkloadTypeId,
            Name = "agents",
            ChartName = chartName,
            ChartVersion = "0.1.0",
            DeploymentState = RtDeploymentStateEnum.Deployed
        };

        CommunicationRepository.GetWorkloadByRtIdAsync(TenantId, workload.RtId).Returns(workload);
        CommunicationRepository.GetDeploymentSiteForWorkloadAsync(TenantId, workload.RtId).Returns(_site);
        CommunicationRepository.GetHelmRepositoryForWorkloadAsync(TenantId, workload.RtId)
            .Returns(new RtHelmRepositoryConfiguration
            {
                RtId = OctoObjectId.GenerateNewId(),
                CkTypeId = SystemCommunicationCkIds.RtCkHelmRepositoryConfigurationTypeId,
                RepositoryUrl = "https://meshmakers.github.io/charts"
            });
        OperatorConnectionManager.GetWorkloadTypeRefusal(TenantId, _site.RtId.ToString(), WorkloadTypeDto.AgentHost)
            .Returns((string?)null);
        AgentHostClientProvisioning.RotateAsync(TenantId, workload.RtId)
            .Returns(new AgentHostClientCredentials(AgentHostClientProvisioningService.ClientIdFor(workload.RtId),
                Secret));
        return workload;
    }

    private WorkloadDeployedDto SentDeploy()
    {
        return (WorkloadDeployedDto)OperatorConnectionManager.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IOperatorConnectionManager.NotifyWorkloadDeployedAsync))
            .GetArguments()[0]!;
    }

    private async Task AssertNothingRotatedOrSent()
    {
        await AgentHostClientProvisioning.DidNotReceive().RotateAsync(Arg.Any<string>(), Arg.Any<OctoObjectId>());
        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>());
    }

    private Task ReceivedAgentHostState(RtDeploymentStateEnum state, string? message) =>
        CommunicationRepository.Received(1).SetAgentHostWorkloadDeploymentStateAsync(TenantId,
            Arg.Any<RtEntityId>(), state, message);

    [Test]
    public async Task Deploy_RotatesTheClientAndSendsItOnlySecretFlagged_WithTheIdentityValues()
    {
        var workload = ArrangeAgentHost();

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);

        var dto = SentDeploy();
        var values = dto.Values.ToDictionary(v => v.Path);
        using var _ = Assert.Multiple();
        await Assert.That(dto.WorkloadType).IsEqualTo(WorkloadTypeDto.AgentHost);
        await Assert.That(values["secrets.hostClientId"].Value)
            .IsEqualTo($"octo-agent-host-workload-{workload.RtId}");
        await Assert.That(values["secrets.hostClientId"].IsSecret).IsTrue();
        await Assert.That(values["secrets.hostClientSecret"].Value).IsEqualTo(Secret);
        await Assert.That(values["secrets.hostClientSecret"].IsSecret).IsTrue();
        await Assert.That(values["agentHost.tenantId"].Value).IsEqualTo(TenantId);
        await Assert.That(values["agentHost.hostId"].Value).IsEqualTo(workload.RtId.ToString());
        await Assert.That(values["agentHost.kind"].Value).IsEqualTo("Container");
        await AgentHostClientProvisioning.Received(1).RotateAsync(TenantId, workload.RtId);
        await ReceivedAgentHostState(RtDeploymentStateEnum.Pending, null);
    }

    [Test]
    public async Task Redeploy_RotatesAgain()
    {
        var workload = ArrangeAgentHost();

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);
        await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId, isReconciliation: true);

        await AgentHostClientProvisioning.Received(2).RotateAsync(TenantId, workload.RtId);
    }

    [Test]
    public async Task AbuseCase_EntityValuesOnTheReservedPaths_AreDropped()
    {
        var workload = ArrangeAgentHost();
        workload.Values = new AttributeRecordValueList<RtValueOverrideRecord>
        {
            new() { Path = "secrets.hostClientId", Value = "octo-pipeline-sa-foreign", IsSecret = true },
            new() { Path = "Secrets.HostClientSecret ", Value = "foreign-secret", IsSecret = true },
            new() { Path = "agentHost.hostId", Value = "another-host", IsSecret = false },
            new() { Path = "agentHost.slotLimit", Value = "4", IsSecret = false }
        };

        var warning = await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);

        var values = SentDeploy().Values;
        using var _ = Assert.Multiple();
        await Assert.That(values.Count(v => AgentHostWorkloadValues.IsReserved(v.Path))).IsEqualTo(5);
        await Assert.That(values.Any(v => v.Value is "octo-pipeline-sa-foreign" or "foreign-secret" or "another-host"))
            .IsFalse();
        await Assert.That(values.Single(v => v.Path == "agentHost.slotLimit").Value).IsEqualTo("4");
        // The dropped paths reach the caller and LastDeploymentWarning like the typed sizing warning - never a value.
        await Assert.That(warning).IsNotNull();
        await Assert.That(warning!).Contains("secrets.hostClientId");
        await Assert.That(warning).Contains("agentHost.hostId");
        await Assert.That(warning).DoesNotContain("agentHost.slotLimit");
        await Assert.That(warning).DoesNotContain("foreign");
        await Assert.That(warning).DoesNotContain("another-host");
        await CommunicationRepository.Received(1).SetWorkloadDeploymentWarningAsync(TenantId, workload, warning);
    }

    [Test]
    public async Task Deploy_WithoutReservedValues_ReturnsNoWarning()
    {
        var workload = ArrangeAgentHost();

        var warning = await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);

        await Assert.That(warning).IsNull();
    }

    [Test]
    public async Task AbuseCase_ReceivesClusterSecretsOnTheEntity_IsNotSent()
    {
        var workload = ArrangeAgentHost();
        workload.ReceivesClusterSecrets = true;

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);

        await Assert.That(SentDeploy().ReceivesClusterSecrets).IsFalse();
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task AbuseCase_DeployOfAnArchivedAgentHost_IsWorkloadNotFound_AndProvisionsNothing(bool archivedState,
        bool archivedTime)
    {
        // K1 (AB#11118): a GraphQL delete archives the entity and the repository still returns it. A deploy (or a
        // reconciliation) of it must not rotate a fresh host client that only the next orphan sweep revokes.
        var workload = ArrangeAgentHost();
        if (archivedState)
        {
            workload.RtState = RtState.Archived;
        }

        if (archivedTime)
        {
            workload.RtArchivedDateTime = DateTime.UtcNow;
        }

        foreach (var isReconciliation in new[] { false, true })
        {
            var e = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
                DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId, isReconciliation));
            await Assert.That(e!.Message).Contains("not found");
        }

        using var _ = Assert.Multiple();
        await AssertNothingRotatedOrSent();
        await CommunicationRepository.DidNotReceive().GetDeploymentSiteForWorkloadAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>());
        await CommunicationRepository.DidNotReceive().SetAgentHostWorkloadDeploymentStateAsync(Arg.Any<string>(),
            Arg.Any<RtEntityId>(), Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Refusal_ExplicitDeployToASiteWithoutTheKind_ThrowsLeavesStateAndClientAlone()
    {
        var workload = ArrangeAgentHost();
        OperatorConnectionManager.GetWorkloadTypeRefusal(TenantId, _site.RtId.ToString(), WorkloadTypeDto.AgentHost)
            .Returns(Refusal);

        var e = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains(Refusal);
        await AssertNothingRotatedOrSent();
        await CommunicationRepository.DidNotReceive().SetAgentHostWorkloadDeploymentStateAsync(Arg.Any<string>(),
            Arg.Any<RtEntityId>(), Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Refusal_ReconciliationToASiteWithoutTheKind_WritesErrorWithoutRotating()
    {
        var workload = ArrangeAgentHost();
        OperatorConnectionManager.GetWorkloadTypeRefusal(TenantId, _site.RtId.ToString(), WorkloadTypeDto.AgentHost)
            .Returns(Refusal);

        await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId, isReconciliation: true));

        using var _ = Assert.Multiple();
        await AssertNothingRotatedOrSent();
        await ReceivedAgentHostState(RtDeploymentStateEnum.Error, Refusal);
    }

    [Test]
    public async Task Refusal_PendingReconcileOfARefusedKind_WritesErrorAndContinues()
    {
        var workload = ArrangeAgentHost();
        workload.DeploymentState = RtDeploymentStateEnum.Pending;
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, _site.RtId).Returns([workload]);
        OperatorConnectionManager.GetWorkloadTypeRefusal(TenantId, _site.RtId.ToString(), WorkloadTypeDto.AgentHost)
            .Returns(Refusal);

        await DeploymentSiteService.ReconcilePendingWorkloadsAsync(TenantId, _site.RtId);

        using var _ = Assert.Multiple();
        await AssertNothingRotatedOrSent();
        await ReceivedAgentHostState(RtDeploymentStateEnum.Error, Refusal);
    }

    [Test]
    public async Task Refusal_ByTheAllowList_DoesNotRotate()
    {
        var workload = ArrangeAgentHost();
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        AllowList.HelmRepositories = ["https://charts.example.com/only-this"];

        await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId));

        await AssertNothingRotatedOrSent();
    }

    [Test]
    public async Task Refusal_ForAMissingChart_DoesNotRotate()
    {
        var workload = ArrangeAgentHost(chartName: null);

        await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId));

        await AssertNothingRotatedOrSent();
    }

    [Test]
    public async Task IdentityUnavailable_ExplicitDeploy_ThrowsAndSendsNothing()
    {
        var workload = ArrangeAgentHost();
        AgentHostClientProvisioning.RotateAsync(TenantId, workload.RtId)
            .ThrowsAsync(new AgentHostClientProvisioningException("identity did not answer"));

        var e = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("identity did not answer");
        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>());
        await CommunicationRepository.DidNotReceive().SetAgentHostWorkloadDeploymentStateAsync(Arg.Any<string>(),
            Arg.Any<RtEntityId>(), Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>());
    }

    [Test]
    public async Task IdentityUnavailable_Reconciliation_WritesError()
    {
        var workload = ArrangeAgentHost();
        AgentHostClientProvisioning.RotateAsync(TenantId, workload.RtId)
            .ThrowsAsync(new AgentHostClientProvisioningException("identity did not answer"));

        await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId, isReconciliation: true));

        await ReceivedAgentHostState(RtDeploymentStateEnum.Error, "identity did not answer");
    }

    /// <summary>
    ///     The real provisioning service behind the substitute, over an identity command client that would accept
    ///     every client: only the role check can stop the deploy.
    /// </summary>
    private ICommandClient<CreateIdentityDataCommandRequest> ArrangeRealProvisioningWithoutReporterRole(
        RtAgentHostWorkload workload)
    {
        var identity = Substitute.For<ICommandClient<CreateIdentityDataCommandRequest>>();
        identity.GetResponse<EnumCommandResponse<CreateIdentityDataResult>>(
                Arg.Any<CreateIdentityDataCommandRequest>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new EnumCommandResponse<CreateIdentityDataResult> { Response = CreateIdentityDataResult.Success });
        var services = new ServiceCollection();
        services.AddSingleton(identity);
        var real = new AgentHostClientProvisioningService(CommunicationRepository, services.BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(new CommunicationControllerOptions
                { PublicUrl = "https://communication.example.com" }));
        CommunicationRepository.GetRolesAsync(TenantId)
            .Returns([AgentHostClientProvisioningServiceTests.Role("TenantAdministrator")]);
        AgentHostClientProvisioning.RotateAsync(TenantId, workload.RtId)
            .Returns(_ => real.RotateAsync(TenantId, workload.RtId));
        return identity;
    }

    [Test]
    public async Task AbuseCase_ExplicitDeployBeforeEnableAi_IsRefusedWithTheHint_AndCreatesNoClient()
    {
        var workload = ArrangeAgentHost();
        var identity = ArrangeRealProvisioningWithoutReporterRole(workload);

        var e = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("Enable AI services in the tenant first");
        await Assert.That(identity.ReceivedCalls()).IsEmpty();
        await CommunicationRepository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>());
        await CommunicationRepository.DidNotReceive().SetAgentHostWorkloadDeploymentStateAsync(Arg.Any<string>(),
            Arg.Any<RtEntityId>(), Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>());
    }

    [Test]
    public async Task AbuseCase_ReconciliationBeforeEnableAi_WritesErrorWithTheHint_AndCreatesNoClient()
    {
        var workload = ArrangeAgentHost();
        var identity = ArrangeRealProvisioningWithoutReporterRole(workload);

        await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId, isReconciliation: true));

        using var _ = Assert.Multiple();
        await Assert.That(identity.ReceivedCalls()).IsEmpty();
        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>());
        await CommunicationRepository.Received(1).SetAgentHostWorkloadDeploymentStateAsync(TenantId,
            Arg.Any<RtEntityId>(), RtDeploymentStateEnum.Error,
            Arg.Is<string?>(m => m != null && m.Contains("Enable AI services in the tenant first")));
    }

    [Test]
    public async Task Undeploy_RevokesTheClientBeforeTheReleaseGoes()
    {
        var workload = ArrangeAgentHost();

        await DeploymentSiteService.UndeployWorkloadAsync(TenantId, workload.RtId);

        using var _ = Assert.Multiple();
        Received.InOrder(() =>
        {
            AgentHostClientProvisioning.RevokeAsync(TenantId, workload.RtId);
            OperatorConnectionManager.NotifyWorkloadUndeployedAsync(Arg.Is<WorkloadUndeployedDto>(d =>
                d.WorkloadType == WorkloadTypeDto.AgentHost));
        });
        await ReceivedAgentHostState(RtDeploymentStateEnum.Undeployed, null);
    }

    [Test]
    public async Task Undeploy_WhenTheRevokeFails_UndeploysNothing()
    {
        var workload = ArrangeAgentHost();
        AgentHostClientProvisioning.RevokeAsync(TenantId, workload.RtId)
            .ThrowsAsync(new AgentHostClientProvisioningException("identity did not answer"));

        var e = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.UndeployWorkloadAsync(TenantId, workload.RtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("could not be revoked");
        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadUndeployedAsync(Arg.Any<WorkloadUndeployedDto>());
        await CommunicationRepository.DidNotReceive().SetAgentHostWorkloadDeploymentStateAsync(Arg.Any<string>(),
            Arg.Any<RtEntityId>(), Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>());
    }

    [Test]
    public async Task SiteUndeploy_RevokesAgentHostClients_AndAFailureIsAnErrorEventNotAStop()
    {
        var agentHostRtId = OctoObjectId.GenerateNewId();
        var adapterRtId = OctoObjectId.GenerateNewId();
        _site.DeploymentState = RtDeploymentStateEnum.Deployed;
        CommunicationRepository.GetDeploymentSitesAsync(TenantId).Returns([_site]);
        OperatorConnectionManager.GetDeployedWorkloadsForTenant(TenantId).Returns([
            new WorkloadUndeployedDto
            {
                TenantId = TenantId, DeploymentSiteRtId = _site.RtId.ToString(), WorkloadRtId = agentHostRtId.ToString(),
                WorkloadName = "agents", WorkloadType = WorkloadTypeDto.AgentHost
            },
            new WorkloadUndeployedDto
            {
                TenantId = TenantId, DeploymentSiteRtId = _site.RtId.ToString(), WorkloadRtId = adapterRtId.ToString(),
                WorkloadName = "adapter", WorkloadType = WorkloadTypeDto.Adapter
            }
        ]);
        AgentHostClientProvisioning.RevokeAsync(TenantId, agentHostRtId)
            .ThrowsAsync(new AgentHostClientProvisioningException("identity did not answer"));

        await DeploymentSiteService.UndeployDeploymentSiteAsync(TenantId, _site.RtId);

        using var _ = Assert.Multiple();
        await AgentHostClientProvisioning.Received(1).RevokeAsync(TenantId, agentHostRtId);
        await AgentHostClientProvisioning.DidNotReceive().RevokeAsync(TenantId, adapterRtId);
        await OperatorConnectionManager.Received(2).NotifyWorkloadUndeployedAsync(Arg.Any<WorkloadUndeployedDto>());
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains($"octo-agent-host-workload-{agentHostRtId}")), Arg.Any<RtEntityId?>());
    }

    [Test]
    public async Task SiteUndeploy_RevokeFails_KeepsTheIdAndMarksTheWorkload()
    {
        var workload = ArrangeAgentHost();
        workload.HostClientId = AgentHostClientProvisioningService.ClientIdFor(workload.RtId);
        _site.DeploymentState = RtDeploymentStateEnum.Deployed;
        CommunicationRepository.GetDeploymentSitesAsync(TenantId).Returns([_site]);
        OperatorConnectionManager.GetDeployedWorkloadsForTenant(TenantId).Returns([
            new WorkloadUndeployedDto
            {
                TenantId = TenantId, DeploymentSiteRtId = _site.RtId.ToString(),
                WorkloadRtId = workload.RtId.ToString(), WorkloadName = "agents",
                WorkloadType = WorkloadTypeDto.AgentHost
            }
        ]);
        AgentHostClientProvisioning.RevokeAsync(TenantId, workload.RtId)
            .ThrowsAsync(new AgentHostClientProvisioningException("identity did not answer"));

        await DeploymentSiteService.UndeployDeploymentSiteAsync(TenantId, _site.RtId);

        using var _ = Assert.Multiple();
        await CommunicationRepository.DidNotReceive().SetAgentHostWorkloadHostClientIdAsync(Arg.Any<string>(),
            Arg.Any<OctoObjectId>(), Arg.Any<string?>());
        await CommunicationRepository.Received(1).SetWorkloadDeploymentWarningAsync(TenantId, workload,
            Arg.Is<string?>(w => w != null && w.StartsWith("Host client not revoked:") &&
                                 w.Contains($"octo-agent-host-workload-{workload.RtId}")));
    }

    [Test]
    public async Task Retry_ExplicitUndeployOfAnUndeployedWorkloadWithAValidClient_RevokesAndClearsTheWarning()
    {
        var workload = ArrangeAgentHost();
        workload.DeploymentState = RtDeploymentStateEnum.Undeployed;
        workload.HostClientId = AgentHostClientProvisioningService.ClientIdFor(workload.RtId);
        workload.LastDeploymentWarning = "Host client not revoked: 'x' is still valid";

        await DeploymentSiteService.UndeployWorkloadAsync(TenantId, workload.RtId);

        using var _ = Assert.Multiple();
        await AgentHostClientProvisioning.Received(1).RevokeAsync(TenantId, workload.RtId);
        await CommunicationRepository.Received(1).SetWorkloadDeploymentWarningAsync(TenantId, workload, null);
        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadUndeployedAsync(Arg.Any<WorkloadUndeployedDto>());
    }

    [Test]
    public async Task Retry_ExplicitUndeployWhileTheIdentityIsStillDown_ThrowsAndKeepsTheMark()
    {
        var workload = ArrangeAgentHost();
        workload.DeploymentState = RtDeploymentStateEnum.Undeployed;
        workload.HostClientId = AgentHostClientProvisioningService.ClientIdFor(workload.RtId);
        AgentHostClientProvisioning.RevokeAsync(TenantId, workload.RtId)
            .ThrowsAsync(new AgentHostClientProvisioningException("identity did not answer"));

        var e = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.UndeployWorkloadAsync(TenantId, workload.RtId));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("could not be revoked");
        await CommunicationRepository.DidNotReceive().SetWorkloadDeploymentWarningAsync(Arg.Any<string>(),
            Arg.Any<RtDeployableWorkload>(), Arg.Any<string?>());
    }

    [Test]
    public async Task Retry_ReconcileOfTheSiteRevokesAMarkedClient_AndLeavesARunningOneAlone()
    {
        var marked = ArrangeAgentHost();
        marked.HostClientId = AgentHostClientProvisioningService.ClientIdFor(marked.RtId);
        marked.LastDeploymentWarning = "Host client not revoked: 'x' is still valid";
        var running = ArrangeAgentHost();
        running.HostClientId = AgentHostClientProvisioningService.ClientIdFor(running.RtId);
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, _site.RtId).Returns([marked, running]);

        await DeploymentSiteService.ReconcilePendingWorkloadsAsync(TenantId, _site.RtId);

        using var _ = Assert.Multiple();
        await AgentHostClientProvisioning.Received(1).RevokeAsync(TenantId, marked.RtId);
        await AgentHostClientProvisioning.DidNotReceive().RevokeAsync(TenantId, running.RtId);
        await CommunicationRepository.Received(1).SetWorkloadDeploymentWarningAsync(TenantId, marked, null);
    }

    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task AbuseCase_TheSecretReachesNoLogEventOrStateMessage()
    {
        var memoryTarget = new NLog.Targets.MemoryTarget("agent-host-secret-probe")
        {
            Layout = "${message} ${exception:format=tostring}"
        };
        var previousConfiguration = NLog.LogManager.Configuration;
        var probeConfiguration = new NLog.Config.LoggingConfiguration();
        probeConfiguration.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, memoryTarget);
        NLog.LogManager.Configuration = probeConfiguration;
        try
        {
            var workload = ArrangeAgentHost();
            workload.Values = new AttributeRecordValueList<RtValueOverrideRecord>
            {
                new() { Path = "secrets.hostClientSecret", Value = "x", IsSecret = true }
            };

            await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);
            await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId, isReconciliation: true);
            await DeploymentSiteService.UndeployWorkloadAsync(TenantId, workload.RtId);

            var writtenTexts = CommunicationRepository.ReceivedCalls()
                .Concat(CommunicationEventService.ReceivedCalls())
                .SelectMany(c => c.GetArguments())
                .OfType<string>()
                .ToList();

            using var _ = Assert.Multiple();
            await Assert.That(memoryTarget.Logs.Count).IsGreaterThan(0);
            await Assert.That(memoryTarget.Logs.Any(l => l.Contains(Secret, StringComparison.Ordinal))).IsFalse();
            await Assert.That(writtenTexts.Any(t => t.Contains(Secret, StringComparison.Ordinal))).IsFalse();
        }
        finally
        {
            NLog.LogManager.Configuration = previousConfiguration;
        }
    }

    private List<WorkloadDeployedDto> SentDeploys()
    {
        return OperatorConnectionManager.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(IOperatorConnectionManager.NotifyWorkloadDeployedAsync))
            .Select(c => (WorkloadDeployedDto)c.GetArguments()[0]!)
            .ToList();
    }

    private static string SecretOf(WorkloadDeployedDto dto) =>
        dto.Values.Single(v => v.Path == "secrets.hostClientSecret").Value!;

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        await Assert.That(condition()).IsTrue();
    }

    [Test]
    public async Task ConcurrentDeploys_OfOneAgentHost_RotateAndSendOneAfterTheOther()
    {
        var workload = ArrangeAgentHost();
        var clientId = AgentHostClientProvisioningService.ClientIdFor(workload.RtId);
        var firstRotation = new TaskCompletionSource<AgentHostClientCredentials>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var rotations = 0;
        AgentHostClientProvisioning.RotateAsync(TenantId, workload.RtId).Returns(_ =>
            Interlocked.Increment(ref rotations) == 1
                ? firstRotation.Task
                : Task.FromResult(new AgentHostClientCredentials(clientId, "second-secret")));

        var first = DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);
        await WaitUntilAsync(() => Volatile.Read(ref rotations) == 1);
        var second = DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);
        await Task.Delay(200);

        // Without the lock the second deploy would rotate now and could reach the operator first.
        await Assert.That(Volatile.Read(ref rotations)).IsEqualTo(1);
        firstRotation.SetResult(new AgentHostClientCredentials(clientId, "first-secret"));
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));

        var sent = SentDeploys();
        using var _ = Assert.Multiple();
        await Assert.That(string.Join(",", sent.Select(SecretOf))).IsEqualTo("first-secret,second-secret");
        await Assert.That(WorkloadOperationLock.TrackedCount).IsEqualTo(0);
    }

    [Test]
    public async Task Undeploy_WaitsForARunningDeployOfTheSameAgentHost()
    {
        var workload = ArrangeAgentHost();
        var rotation = new TaskCompletionSource<AgentHostClientCredentials>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        AgentHostClientProvisioning.RotateAsync(TenantId, workload.RtId).Returns(rotation.Task);

        var deploy = DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);
        var undeploy = DeploymentSiteService.UndeployWorkloadAsync(TenantId, workload.RtId);
        await Task.Delay(200);

        await AgentHostClientProvisioning.DidNotReceive().RevokeAsync(TenantId, workload.RtId);
        rotation.SetResult(new AgentHostClientCredentials(AgentHostClientProvisioningService.ClientIdFor(workload.RtId),
            Secret));
        await Task.WhenAll(deploy, undeploy).WaitAsync(TimeSpan.FromSeconds(5));

        await AgentHostClientProvisioning.Received(1).RevokeAsync(TenantId, workload.RtId);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AbuseCase_SendDroppedAfterTheRotation_IsAnErrorNotPendingOrSuccess(bool isReconciliation)
    {
        // The owner of the site changed between the kind check and the send: the rotated secret reached nobody.
        var workload = ArrangeAgentHost();
        OperatorConnectionManager.NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>())
            .Returns(WorkloadDeployNotificationOutcome.NotSent);

        var e = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId, isReconciliation));

        using var _ = Assert.Multiple();
        await Assert.That(e!.Message).Contains("no operator received the deploy");
        await Assert.That(e.Message.Contains(Secret, StringComparison.Ordinal)).IsFalse();
        await ReceivedAgentHostState(RtDeploymentStateEnum.Error,
            DeploymentSiteServiceException.AgentHostDeployNotDeliveredMessage(workload.Name, workload.RtId));
        await CommunicationRepository.DidNotReceive().SetAgentHostWorkloadDeploymentStateAsync(TenantId,
            Arg.Any<RtEntityId>(), RtDeploymentStateEnum.Pending, Arg.Any<string?>());
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains("no operator received the deploy")), Arg.Any<RtEntityId?>());
    }

    [Test]
    public async Task QueuedForALaterOperator_IsPending()
    {
        var workload = ArrangeAgentHost();
        OperatorConnectionManager.NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>())
            .Returns(WorkloadDeployNotificationOutcome.Queued);

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId);

        await ReceivedAgentHostState(RtDeploymentStateEnum.Pending, null);
    }

    [Test]
    public async Task SiteUndeploy_RevokesAgentHostsOnlyTheRepositoryKnows_WithAClientId()
    {
        // Deployed by an earlier controller process: not in the in-memory tracking.
        var untracked = ArrangeAgentHost();
        untracked.HostClientId = AgentHostClientProvisioningService.ClientIdFor(untracked.RtId);
        var withoutClient = ArrangeAgentHost();
        var tracked = ArrangeAgentHost();
        tracked.HostClientId = AgentHostClientProvisioningService.ClientIdFor(tracked.RtId);
        _site.DeploymentState = RtDeploymentStateEnum.Deployed;
        CommunicationRepository.GetDeploymentSitesAsync(TenantId).Returns([_site]);
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, _site.RtId)
            .Returns([untracked, withoutClient, tracked]);
        OperatorConnectionManager.GetDeployedWorkloadsForTenant(TenantId).Returns([
            new WorkloadUndeployedDto
            {
                TenantId = TenantId, DeploymentSiteRtId = _site.RtId.ToString(), WorkloadRtId = tracked.RtId.ToString(),
                WorkloadName = "agents", WorkloadType = WorkloadTypeDto.AgentHost
            }
        ]);

        await DeploymentSiteService.UndeployDeploymentSiteAsync(TenantId, _site.RtId);

        using var _ = Assert.Multiple();
        await AgentHostClientProvisioning.Received(1).RevokeAsync(TenantId, untracked.RtId);
        await AgentHostClientProvisioning.Received(1).RevokeAsync(TenantId, tracked.RtId);
        await AgentHostClientProvisioning.DidNotReceive().RevokeAsync(TenantId, withoutClient.RtId);
    }

    [Test]
    public async Task SiteUndeploy_UntrackedRevokeFails_MarksTheWorkload()
    {
        var untracked = ArrangeAgentHost();
        untracked.HostClientId = AgentHostClientProvisioningService.ClientIdFor(untracked.RtId);
        _site.DeploymentState = RtDeploymentStateEnum.Deployed;
        CommunicationRepository.GetDeploymentSitesAsync(TenantId).Returns([_site]);
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, _site.RtId).Returns([untracked]);
        OperatorConnectionManager.GetDeployedWorkloadsForTenant(TenantId).Returns([]);
        AgentHostClientProvisioning.RevokeAsync(TenantId, untracked.RtId)
            .ThrowsAsync(new AgentHostClientProvisioningException("identity did not answer"));

        await DeploymentSiteService.UndeployDeploymentSiteAsync(TenantId, _site.RtId);

        using var _ = Assert.Multiple();
        await CommunicationRepository.Received(1).SetWorkloadDeploymentWarningAsync(TenantId, untracked,
            Arg.Is<string?>(w => w != null && w.StartsWith("Host client not revoked:")));
        await CommunicationEventService.Received(1).StoreErrorEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains($"octo-agent-host-workload-{untracked.RtId}")), Arg.Any<RtEntityId?>());
        await CommunicationRepository.Received(1).SetDeploymentSiteDeploymentStateAsync(TenantId, _site.RtId,
            RtDeploymentStateEnum.Undeployed);
    }

    [Test]
    public async Task SiteUndeploy_RepositoryUnreadable_StillUndeploysTheTrackedWorkloads()
    {
        var trackedRtId = OctoObjectId.GenerateNewId();
        _site.DeploymentState = RtDeploymentStateEnum.Deployed;
        CommunicationRepository.GetDeploymentSitesAsync(TenantId).Returns([_site]);
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, _site.RtId)
            .ThrowsAsync(new InvalidOperationException("tenant unloading"));
        OperatorConnectionManager.GetDeployedWorkloadsForTenant(TenantId).Returns([
            new WorkloadUndeployedDto
            {
                TenantId = TenantId, DeploymentSiteRtId = _site.RtId.ToString(), WorkloadRtId = trackedRtId.ToString(),
                WorkloadName = "agents", WorkloadType = WorkloadTypeDto.AgentHost
            }
        ]);

        await DeploymentSiteService.UndeployDeploymentSiteAsync(TenantId, _site.RtId);

        using var _ = Assert.Multiple();
        await AgentHostClientProvisioning.Received(1).RevokeAsync(TenantId, trackedRtId);
        await OperatorConnectionManager.Received(1).NotifyWorkloadUndeployedAsync(Arg.Any<WorkloadUndeployedDto>());
    }

    [Test]
    public async Task DeletedAgentHost_ReconcileAndTenantLoad_RevokeItsClient_AndSayWhich()
    {
        const string orphan = "octo-agent-host-workload-0123456789abcdef01234567";
        AgentHostClientProvisioning.RevokeOrphanedAsync(TenantId).Returns(new[] { orphan });
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, _site.RtId).Returns([]);

        await DeploymentSiteService.ReconcilePendingWorkloadsAsync(TenantId, _site.RtId);
        await DeploymentSiteService.PosUpdateTenantAsync(TenantId);

        using var _ = Assert.Multiple();
        await AgentHostClientProvisioning.Received(2).RevokeOrphanedAsync(TenantId);
        await CommunicationEventService.Received(2).StoreWarningEventAsync(TenantId,
            Arg.Is<string>(m => m.Contains(orphan) && m.Contains("was deleted")), Arg.Any<RtEntityId?>());
    }

    [Test]
    public async Task DeletedAgentHost_SweepFails_ReconcileStillRedispatchesPending()
    {
        var pending = ArrangeAgentHost();
        pending.DeploymentState = RtDeploymentStateEnum.Pending;
        AgentHostClientProvisioning.RevokeOrphanedAsync(TenantId)
            .ThrowsAsync(new InvalidOperationException("clients unreadable"));
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, _site.RtId).Returns([pending]);

        await DeploymentSiteService.ReconcilePendingWorkloadsAsync(TenantId, _site.RtId);

        await AgentHostClientProvisioning.Received(1).RotateAsync(TenantId, pending.RtId);
    }

    [Test]
    public async Task Retry_ReconcileReadsTheWorkloadAgain_ADeployInBetweenKeepsItsClient()
    {
        var listed = ArrangeAgentHost();
        listed.HostClientId = AgentHostClientProvisioningService.ClientIdFor(listed.RtId);
        listed.LastDeploymentWarning = "Host client not revoked: 'x' is still valid";
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, _site.RtId).Returns([listed]);
        // A deploy ran after the list was read: it rotated the client and cleared the mark.
        CommunicationRepository.GetWorkloadByRtIdAsync(TenantId, listed.RtId).Returns(new RtAgentHostWorkload
        {
            RtId = listed.RtId,
            CkTypeId = SystemCommunicationCkIds.RtCkAgentHostWorkloadTypeId,
            Name = "agents",
            HostClientId = listed.HostClientId,
            DeploymentState = RtDeploymentStateEnum.Deployed
        });

        await DeploymentSiteService.ReconcilePendingWorkloadsAsync(TenantId, _site.RtId);

        await AgentHostClientProvisioning.DidNotReceive().RevokeAsync(TenantId, listed.RtId);
    }
}
