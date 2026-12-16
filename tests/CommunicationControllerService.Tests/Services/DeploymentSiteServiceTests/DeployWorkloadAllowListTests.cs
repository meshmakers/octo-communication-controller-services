using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.DeploymentSiteServiceTests;

/// <summary>
///     On the deploy path, the allow-list is checked on the final deploy event of every
///     dispatch, explicit or reconciliation. Enforce refuses before the operator is told and leaves the workload's
///     state alone; Audit does the same for a workload with ReceivesClusterSecrets and only logs the others. The rules themselves are covered by <c>WorkloadAllowListTests</c>.
/// </summary>
internal class DeployWorkloadAllowListTests : PoolServiceTestsBase
{
    private const string AllowedUrl = "https://meshmakers.github.io/apps";
    private const string ForeignUrl = "https://attacker.example/charts";

    private void GivenEnforce()
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        AllowList.HelmRepositories = [AllowedUrl];
        AllowList.ImageRegistries = ["docker.io/meshmakers"];
        AllowList.ClusterSecretCharts = [];
    }

    private static RtHelmRepositoryConfiguration Repo(string url, RtHelmRepositoryPurposeEnum purpose) => new()
    {
        RtId = OctoObjectId.GenerateNewId(),
        CkTypeId = SystemCommunicationCkIds.RtCkHelmRepositoryConfigurationTypeId,
        RtWellKnownName = "tenant-made",
        RepositoryUrl = url,
        Purpose = purpose
    };

    private RtApplication ArrangeApplication(RtHelmRepositoryConfiguration? explicitRepo,
        params RtHelmRepositoryConfiguration[] tenantRepos)
    {
        var deploymentSite = new RtDeploymentSite
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkDeploymentSiteTypeId,
            Name = "cloud-site",
            Environment = RtEnvironmentEnum.Cloud
        };
        var app = new RtApplication
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
            Name = "some-app",
            ChartName = "some-app",
            ChartVersion = "1.0.0"
        };

        CommunicationRepository.GetWorkloadByRtIdAsync(TenantId, app.RtId).Returns(app);
        CommunicationRepository.GetDeploymentSiteForWorkloadAsync(TenantId, app.RtId).Returns(deploymentSite);
        CommunicationRepository.GetHelmRepositoryForWorkloadAsync(TenantId, app.RtId).Returns(explicitRepo);
        CommunicationRepository.GetHelmRepositoryConfigurationsAsync(TenantId).Returns(tenantRepos);
        return app;
    }

    private async Task AssertRefusedWithoutDispatch(RtDeployableWorkload workload, string rule,
        bool isReconciliation = false)
    {
        var refusal = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, workload.RtId, isReconciliation));

        using var _ = Assert.Multiple();
        await Assert.That(refusal!.Message).Contains(rule);
        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>());
        await CommunicationRepository.DidNotReceive().SetApplicationDeploymentStateAsync(Arg.Any<string>(),
            Arg.Any<RtEntityId>(), Arg.Any<RtDeploymentStateEnum>(), Arg.Any<string?>());
    }

    [Test]
    public async Task AbuseCase8_ForeignRepositoryThroughTheExplicitAssociation_IsRefused()
    {
        GivenEnforce();
        var app = ArrangeApplication(Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));

        await AssertRefusedWithoutDispatch(app, WorkloadAllowList.HelmRepositoriesRule);
    }

    [Test]
    public async Task AbuseCase9_ForeignRepositoryThroughThePurposeFallback_IsRefused()
    {
        GivenEnforce();
        var app = ArrangeApplication(null, Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));

        await AssertRefusedWithoutDispatch(app, WorkloadAllowList.HelmRepositoriesRule);
    }

    [Test]
    public async Task AbuseCase1_ImageOverrideInValuesYaml_IsRefusedOnTheDeployPath()
    {
        GivenEnforce();
        var app = ArrangeApplication(Repo(AllowedUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ValuesYaml = "image:\n  repository: attacker/img\n";

        await AssertRefusedWithoutDispatch(app, WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase11_ReceivesClusterSecretsOnATenantApplication_IsRefusedOnTheDeployPath()
    {
        GivenEnforce();
        var app = ArrangeApplication(Repo(AllowedUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ReceivesClusterSecrets = true;

        await AssertRefusedWithoutDispatch(app, WorkloadAllowList.ClusterSecretChartsRule);
    }

    [Test]
    public async Task AbuseCase12_ReconciliationDispatch_IsRefusedToo()
    {
        GivenEnforce();
        var app = ArrangeApplication(Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));

        await AssertRefusedWithoutDispatch(app, WorkloadAllowList.HelmRepositoriesRule, isReconciliation: true);
    }

    [Test]
    public async Task AbuseCase12_PendingRedispatchOnSiteRegistration_DoesNotReachTheOperator()
    {
        GivenEnforce();
        var app = ArrangeApplication(Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.DeploymentState = RtDeploymentStateEnum.Pending;
        var siteRtId = OctoObjectId.GenerateNewId();
        CommunicationRepository.GetWorkloadsForDeploymentSiteAsync(TenantId, siteRtId).Returns([app]);

        await DeploymentSiteService.ReconcilePendingWorkloadsAsync(TenantId, siteRtId);

        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>());
    }

    [Test]
    public async Task AbuseCase13_Audit_WithoutClusterSecrets_DeploysUnchanged()
    {
        var app = ArrangeApplication(Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ValuesYaml = "image:\n  repository: attacker/img\n";

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, app.RtId);

        await OperatorConnectionManager.Received(1).NotifyWorkloadDeployedAsync(Arg.Is<WorkloadDeployedDto>(d =>
            d.RepositoryUrl == ForeignUrl && !d.ReceivesClusterSecrets && d.ValuesYaml.Contains("attacker/img")));
    }

    [Test]
    public async Task Audit_TenantWriterSetsClusterSecretsOnAnUnlistedChart_IsRefusedNamingRuleAndChart()
    {
        var app = ArrangeApplication(Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ReceivesClusterSecrets = true;

        var refusal = await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
            DeploymentSiteService.DeployWorkloadAsync(TenantId, app.RtId));

        using var _ = Assert.Multiple();
        await Assert.That(refusal!.Message).Contains(WorkloadAllowList.ClusterSecretChartsRule);
        await Assert.That(refusal.Message).Contains("'some-app'");
        await Assert.That(refusal.Message).Contains(WorkloadAllowList.HelmRepositoriesRule);
        await OperatorConnectionManager.DidNotReceive().NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>());
    }

    [Test]
    public async Task Audit_ReconciliationOfAnUnlistedChartWithClusterSecrets_IsRefusedToo()
    {
        var app = ArrangeApplication(Repo(AllowedUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ReceivesClusterSecrets = true;

        await AssertRefusedWithoutDispatch(app, WorkloadAllowList.ClusterSecretChartsRule, isReconciliation: true);
    }

    [Test]
    public async Task Audit_ListedChartWithClusterSecrets_Deploys()
    {
        AllowList.HelmRepositories = [AllowedUrl];
        AllowList.ClusterSecretCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = AllowedUrl, ChartName = "some-app" }];
        var app = ArrangeApplication(Repo(AllowedUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ReceivesClusterSecrets = true;

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, app.RtId);

        await OperatorConnectionManager.Received(1).NotifyWorkloadDeployedAsync(Arg.Is<WorkloadDeployedDto>(d =>
            d.ReceivesClusterSecrets));
    }

    [Test]
    public async Task Audit_ListedChartWithForeignImageAndClusterSecrets_IsRefusedWithoutDispatch()
    {
        AllowList.HelmRepositories = [AllowedUrl];
        AllowList.ImageRegistries = ["docker.io/meshmakers"];
        AllowList.ClusterSecretCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = AllowedUrl, ChartName = "some-app" }];
        var app = ArrangeApplication(Repo(AllowedUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ValuesYaml = "image:\n  privateRegistry: attacker.example\n  repository: x\n";
        app.ReceivesClusterSecrets = true;

        await AssertRefusedWithoutDispatch(app, WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task Audit_ListedChartWithForeignImageThroughValuesAndClusterSecrets_IsRefusedWithoutDispatch()
    {
        AllowList.HelmRepositories = [AllowedUrl];
        AllowList.ImageRegistries = ["docker.io/meshmakers"];
        AllowList.ClusterSecretCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = AllowedUrl, ChartName = "some-app" }];
        var app = ArrangeApplication(Repo(AllowedUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ValuesYaml = "image:\n  repository: meshmakers/some-app\n";
        app.Values = new AttributeRecordValueList<RtValueOverrideRecord>
        {
            new RtValueOverrideRecord { Path = "image.registry", Value = "attacker.example", IsSecret = false }
        };
        app.ReceivesClusterSecrets = true;

        await AssertRefusedWithoutDispatch(app, WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task Enforce_AllowedWorkload_Deploys()
    {
        GivenEnforce();
        AllowList.ClusterSecretCharts = [new WorkloadAllowListChartOptions { RepositoryUrl = AllowedUrl, ChartName = "some-app" }];
        var app = ArrangeApplication(Repo(AllowedUrl + "/", RtHelmRepositoryPurposeEnum.Applications));
        app.ValuesYaml = "image:\n  repository: meshmakers/some-app\n";
        app.ReceivesClusterSecrets = true;

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, app.RtId);

        await OperatorConnectionManager.Received(1).NotifyWorkloadDeployedAsync(Arg.Any<WorkloadDeployedDto>());
    }

    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task Log_AuditWithoutClusterSecrets_SaysWouldBeRefusedInEnforce()
    {
        var app = ArrangeApplication(Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.Name = "audit-log-probe";

        var lines = await CaptureAllowListLogLines(app.Name,
            () => DeploymentSiteService.DeployWorkloadAsync(TenantId, app.RtId));

        using var _ = Assert.Multiple();
        await Assert.That(lines).IsNotEmpty();
        await Assert.That(lines.All(line => line.Contains(") would be refused in Enforce - "))).IsTrue();
    }

    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task Log_Enforce_SaysRefused()
    {
        GivenEnforce();
        var app = ArrangeApplication(Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.Name = "enforce-log-probe";

        var lines = await CaptureAllowListLogLines(app.Name,
            async () => await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
                DeploymentSiteService.DeployWorkloadAsync(TenantId, app.RtId)));

        await AssertEveryLineSaysRefused(lines);
    }

    [Test]
    [NotInParallel(nameof(NLog.LogManager))]
    public async Task Log_AuditWithClusterSecrets_SaysRefused()
    {
        var app = ArrangeApplication(Repo(ForeignUrl, RtHelmRepositoryPurposeEnum.Applications));
        app.ReceivesClusterSecrets = true;
        app.Name = "cluster-secrets-log-probe";

        var lines = await CaptureAllowListLogLines(app.Name,
            async () => await Assert.ThrowsAsync<DeploymentSiteServiceException>(() =>
                DeploymentSiteService.DeployWorkloadAsync(TenantId, app.RtId)));

        await AssertEveryLineSaysRefused(lines);
    }

    private static async Task AssertEveryLineSaysRefused(IReadOnlyList<string> lines)
    {
        using var _ = Assert.Multiple();
        await Assert.That(lines).IsNotEmpty();
        await Assert.That(lines.All(line => line.Contains(") refused - "))).IsTrue();
        await Assert.That(lines.Any(line => line.Contains("would be refused"))).IsFalse();
    }

    private static async Task<IReadOnlyList<string>> CaptureAllowListLogLines(string workloadName, Func<Task> deploy)
    {
        var target = new CollectingTarget { Name = "allow-list-log-probe" };
        var previousConfiguration = NLog.LogManager.Configuration;
        var probeConfiguration = new NLog.Config.LoggingConfiguration();
        probeConfiguration.AddRule(NLog.LogLevel.Trace, NLog.LogLevel.Fatal, target);
        NLog.LogManager.Configuration = probeConfiguration;
        try
        {
            await deploy();
        }
        finally
        {
            NLog.LogManager.Configuration = previousConfiguration;
        }

        return target.Messages
            .Where(message => message.Contains("Workload allow-list") && message.Contains($"'{workloadName}'"))
            .ToList();
    }

    private sealed class CollectingTarget : NLog.Targets.TargetWithLayout
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();

        public IReadOnlyList<string> Messages => _messages.ToArray();

        protected override void Write(NLog.LogEventInfo logEvent) => _messages.Enqueue(logEvent.FormattedMessage);
    }
}
