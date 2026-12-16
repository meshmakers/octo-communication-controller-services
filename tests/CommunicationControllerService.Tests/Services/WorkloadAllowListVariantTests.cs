using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     Spelling variants of the Helm repository URL and of the chart name against <c>HelmRepositories</c> and
///     <c>ClusterSecretCharts</c>, and images set through <c>Values[]</c> on a workload with <c>ReceivesClusterSecrets</c>
///     in Audit. Every test pins the behaviour: a variant either names the very same repository and chart, or is refused.
/// </summary>
internal class WorkloadAllowListVariantTests
{
    private const string Apps = "https://meshmakers.github.io/apps";
    private const string ListedChart = "listed-app";

    private static WorkloadAllowListOptions AuditOptions() => new()
    {
        Mode = WorkloadAllowListMode.Audit,
        HelmRepositories = [Apps],
        ImageRegistries = ["docker.io/meshmakers"],
        ClusterSecretCharts = [new WorkloadAllowListChartOptions { RepositoryUrl = Apps, ChartName = ListedChart }]
    };

    private static WorkloadDeployedDto FlaggedDeploy(string repositoryUrl = Apps, string chartName = ListedChart,
        string valuesYaml = "", ValueOverrideDto[]? values = null) => new()
    {
        TenantId = "t1",
        WorkloadName = "w",
        RepositoryUrl = repositoryUrl,
        ChartName = chartName,
        ValuesYaml = valuesYaml,
        Values = values ?? [],
        ReceivesClusterSecrets = true
    };

    private static WorkloadAllowListCheck Check(WorkloadDeployedDto deploy, WorkloadAllowListOptions? options = null)
    {
        var allowList = options ?? AuditOptions();
        return new WorkloadAllowListGuard(() => allowList).Check(deploy);
    }

    private static IEnumerable<string> RefusingRules(WorkloadAllowListCheck check) =>
        check.EnforcedViolations.Select(violation => violation.Rule).Distinct();

    // ---------------------------------------------------------------- images through Values[]

    [Test]
    [Arguments("image.repository", "attacker/img")]
    [Arguments("image.registry", "attacker.example")]
    [Arguments("image.privateRegistry", "attacker.example")]
    [Arguments("global.imageRegistry", "attacker.example")]
    [Arguments("worker.image", "attacker.example/meshmakers/worker:1")]
    [Arguments("sidecarImage", "docker.io/meshmakers-evil/x")]
    public async Task Pin_Audit_ImageOverrideThroughValuesWithClusterSecrets_IsRefusedByTheImageRule(string path,
        string value)
    {
        var deploy = FlaggedDeploy(values: [new ValueOverrideDto { Path = path, Value = value }]);

        var check = Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsTrue();
        await Assert.That(RefusingRules(check)).IsEquivalentTo([WorkloadAllowList.ImageRegistriesRule]);
    }

    [Test]
    public async Task Pin_Audit_ValuesOverrideMovesAnAllowedValuesYamlImageToAForeignRegistry_IsRefused()
    {
        var deploy = FlaggedDeploy(valuesYaml: "image:\n  repository: meshmakers/listed-app\n",
            values: [new ValueOverrideDto { Path = "image.registry", Value = "attacker.example" }]);

        var check = Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsTrue();
        await Assert.That(RefusingRules(check)).IsEquivalentTo([WorkloadAllowList.ImageRegistriesRule]);
    }

    [Test]
    public async Task Pin_Audit_SecretImageOverrideWithClusterSecrets_IsRefused()
    {
        var deploy = FlaggedDeploy(values:
            [new ValueOverrideDto { Path = "image.repository", Value = "meshmakers/listed-app", IsSecret = true }]);

        var check = Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsTrue();
        await Assert.That(RefusingRules(check)).IsEquivalentTo([WorkloadAllowList.ImageRegistriesRule]);
    }

    [Test]
    public async Task Pin_Audit_AllowedImageOverrideWithClusterSecrets_Deploys()
    {
        var deploy = FlaggedDeploy(values:
            [new ValueOverrideDto { Path = "image.repository", Value = "meshmakers/listed-app" }]);

        await Assert.That(Check(deploy).Violations).IsEmpty();
    }

    [Test]
    public async Task Pin_Audit_ForeignImageOverrideWithoutClusterSecrets_IsOnlyLogged()
    {
        var deploy = FlaggedDeploy(values: [new ValueOverrideDto { Path = "image.repository", Value = "attacker/img" }])
            with { ReceivesClusterSecrets = false };

        var check = Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsFalse();
        await Assert.That(check.Violations.Select(violation => violation.Rule).Distinct())
            .IsEquivalentTo([WorkloadAllowList.ImageRegistriesRule]);
    }

    // ---------------------------------------------------------------- repository URL variants

    [Test]
    [Arguments("https://meshmakers.github.io/apps/")]
    [Arguments("https://meshmakers.github.io/apps//")]
    [Arguments("HTTPS://MESHMAKERS.GITHUB.IO/apps")]
    [Arguments("https://meshmakers.github.io:443/apps")]
    [Arguments("  https://meshmakers.github.io/apps  ")]
    [Arguments("https://meshmakers.github.io/x/../apps")]
    public async Task Pin_RepositoryUrlSpellingOfTheListedRepository_MatchesBothLists(string repositoryUrl)
    {
        var check = Check(FlaggedDeploy(repositoryUrl: repositoryUrl));

        await Assert.That(check.Violations).IsEmpty();
    }

    [Test]
    [Arguments("http://meshmakers.github.io/apps")]
    [Arguments("https://meshmakers.github.io/Apps")]
    [Arguments("https://meshmakers.github.io/apps/index.yaml")]
    [Arguments("https://user@meshmakers.github.io/apps")]
    [Arguments("https://user:secret@meshmakers.github.io/apps")]
    [Arguments("https://meshmakers.github.io/apps?ref=main")]
    [Arguments("https://meshmakers.github.io/apps#fragment")]
    [Arguments("https://meshmakers.github.io:8443/apps")]
    [Arguments("https://meshmakers.github.io.attacker.example/apps")]
    [Arguments("https://meshmakers.github.io/apps-evil")]
    [Arguments("https://meshmakers.github.io/apps/sub")]
    [Arguments("oci://meshmakers.github.io/apps")]
    [Arguments("meshmakers.github.io/apps")]
    public async Task Pin_RepositoryUrlVariantNamingAnotherSource_IsRefusedByBothLists(string repositoryUrl)
    {
        var check = Check(FlaggedDeploy(repositoryUrl: repositoryUrl));

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsTrue();
        await Assert.That(RefusingRules(check)).IsEquivalentTo([
            WorkloadAllowList.HelmRepositoriesRule, WorkloadAllowList.ClusterSecretChartsRule
        ]);
    }

    [Test]
    [Arguments("https://meshmakers.github.io/apps/")]
    [Arguments("HTTPS://Meshmakers.GitHub.io/apps")]
    [Arguments("https://meshmakers.github.io:443/apps")]
    public async Task Pin_ListEntrySpellingOfTheDeployedRepository_MatchesBothLists(string listedUrl)
    {
        var options = AuditOptions();
        options.HelmRepositories = [listedUrl];
        options.ClusterSecretCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = listedUrl, ChartName = ListedChart }];

        await Assert.That(Check(FlaggedDeploy(), options).Violations).IsEmpty();
    }

    [Test]
    [Arguments("https://user:secret@meshmakers.github.io/apps")]
    [Arguments("https://meshmakers.github.io/apps?token=x")]
    [Arguments("https://meshmakers.github.io/apps/index.yaml")]
    [Arguments("http://meshmakers.github.io/apps")]
    public async Task Pin_ListEntryNamingAnotherSource_NeverMatchesTheDeployedRepository(string listedUrl)
    {
        var options = AuditOptions();
        options.HelmRepositories = [listedUrl];
        options.ClusterSecretCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = listedUrl, ChartName = ListedChart }];

        var check = Check(FlaggedDeploy(), options);

        await Assert.That(RefusingRules(check)).IsEquivalentTo([
            WorkloadAllowList.HelmRepositoriesRule, WorkloadAllowList.ClusterSecretChartsRule
        ]);
    }

    [Test]
    public async Task Pin_SameUrlWithUserInfoInListAndDeploy_IsRefused()
    {
        const string urlWithUserInfo = "https://user:secret@meshmakers.github.io/apps";
        var options = AuditOptions();
        options.HelmRepositories = [urlWithUserInfo];
        options.ClusterSecretCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = urlWithUserInfo, ChartName = ListedChart }];

        var check = Check(FlaggedDeploy(repositoryUrl: urlWithUserInfo), options);

        using var _ = Assert.Multiple();
        await Assert.That(RefusingRules(check)).IsEquivalentTo([
            WorkloadAllowList.HelmRepositoriesRule, WorkloadAllowList.ClusterSecretChartsRule
        ]);
        await Assert.That(check.Violations.All(violation => !violation.Detail.Contains("secret"))).IsTrue();
    }

    [Test]
    public async Task Pin_OciRepositoryListedInBothLists_Matches()
    {
        const string ociRepository = "oci://ghcr.io/meshmakers/charts";
        var options = AuditOptions();
        options.HelmRepositories = [ociRepository];
        options.ClusterSecretCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = ociRepository, ChartName = ListedChart }];

        await Assert.That(Check(FlaggedDeploy(repositoryUrl: ociRepository + "/"), options).Violations).IsEmpty();
    }

    [Test]
    public async Task Pin_RepositoryOnlyOnHelmRepositories_IsRefusedByTheClusterSecretRuleAlone()
    {
        const string otherRepository = "https://meshmakers.github.io/charts";
        var options = AuditOptions();
        options.HelmRepositories = [Apps, otherRepository + "/"];

        var check = Check(FlaggedDeploy(repositoryUrl: otherRepository), options);

        await Assert.That(RefusingRules(check)).IsEquivalentTo([WorkloadAllowList.ClusterSecretChartsRule]);
    }

    // ---------------------------------------------------------------- chart name variants

    [Test]
    [Arguments("Listed-App")]
    [Arguments("LISTED-APP")]
    [Arguments("apps/listed-app")]
    [Arguments("meshmakers/listed-app")]
    [Arguments("./listed-app")]
    [Arguments("../listed-app")]
    [Arguments("charts/listed-app")]
    [Arguments("oci://meshmakers.github.io/apps/listed-app")]
    [Arguments("oci://ghcr.io/meshmakers/listed-app")]
    [Arguments("listed-app-1.0.0")]
    [Arguments("listed-app-1.0.0.tgz")]
    [Arguments("listed-app:1.0.0")]
    [Arguments("listed-app@1.0.0")]
    [Arguments("listed-app/")]
    [Arguments("listed-app-evil")]
    [Arguments("")]
    public async Task Pin_ChartNameVariant_IsRefusedByTheClusterSecretRuleAlone(string chartName)
    {
        var check = Check(FlaggedDeploy(chartName: chartName));

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsTrue();
        await Assert.That(RefusingRules(check)).IsEquivalentTo([WorkloadAllowList.ClusterSecretChartsRule]);
    }

    [Test]
    [Arguments("Listed-App")]
    [Arguments("apps/listed-app")]
    [Arguments("oci://meshmakers.github.io/apps/listed-app")]
    [Arguments("listed-app-1.0.0")]
    public async Task Pin_ListEntryChartNameVariant_DoesNotAdmitTheDeployedChart(string listedChartName)
    {
        var options = AuditOptions();
        options.ClusterSecretCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = Apps, ChartName = listedChartName }];

        var check = Check(FlaggedDeploy(), options);

        await Assert.That(RefusingRules(check)).IsEquivalentTo([WorkloadAllowList.ClusterSecretChartsRule]);
    }

    [Test]
    public async Task Pin_ChartNameWithSurroundingWhiteSpace_IsReadAsTheListedChart()
    {
        await Assert.That(Check(FlaggedDeploy(chartName: "  listed-app  ")).Violations).IsEmpty();
    }
}
