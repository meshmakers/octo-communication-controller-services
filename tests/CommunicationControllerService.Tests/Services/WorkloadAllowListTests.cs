using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     the rules of the workload allow-list, one test per abuse case of the invariant
///     . The deploy path (Enforce refuses before the operator is told, Audit only logs, the
///     reconciliation dispatch is checked too) is covered by <c>DeployWorkloadAllowListTests</c>.
/// </summary>
internal class WorkloadAllowListTests
{
    private const string Charts = "https://meshmakers.github.io/charts";
    private const string Apps = "https://meshmakers.github.io/apps";

    private static WorkloadAllowListOptions Options() => new()
    {
        Mode = WorkloadAllowListMode.Enforce,
        HelmRepositories = [Charts, Apps + "/"],
        ImageRegistries = ["docker.io/meshmakers", "registry.example.test"],
        ClusterSecretCharts = [new WorkloadAllowListChartOptions { RepositoryUrl = Apps, ChartName = "listed-app" }]
    };

    private static WorkloadDeployedDto Deploy(string? valuesYaml = null, ValueOverrideDto[]? values = null,
        string repositoryUrl = Charts, string chartName = "octo-mesh-adapter", bool receivesClusterSecrets = false) => new()
    {
        TenantId = "t1",
        WorkloadName = "w",
        RepositoryUrl = repositoryUrl,
        ChartName = chartName,
        ValuesYaml = valuesYaml ?? string.Empty,
        Values = values ?? [],
        ReceivesClusterSecrets = receivesClusterSecrets
    };

    private static IReadOnlyList<WorkloadAllowListViolation> Check(WorkloadDeployedDto deploy,
        WorkloadAllowListOptions? options = null) => WorkloadAllowList.Violations(deploy, options ?? Options());

    private static async Task AssertRefusedBy(WorkloadDeployedDto deploy, string rule)
    {
        var violations = Check(deploy);
        await Assert.That(violations.Select(v => v.Rule)).Contains(rule);
    }

    // ---------------------------------------------------------------- the clean baseline

    [Test]
    public async Task AllowedRepository_NoImageKeys_NoFlag_HasNoViolation()
    {
        await Assert.That(Check(Deploy("replicaCount: 2\nimage:\n  tag: \"1.2.3\"\n  pullPolicy: Always\n"))).IsEmpty();
    }

    [Test]
    public async Task AllowedImages_InEveryShape_HaveNoViolation()
    {
        var yaml = """
                   image:
                     repository: meshmakers/octo-mesh-adapter
                     tag: "3.5.71"
                   worker:
                     image: registry.example.test/meshmakers/worker:1
                   global:
                     imageRegistry: registry.example.test
                   sidecars:
                     - image: docker.io/meshmakers/sidecar@sha256:abc
                   """;

        await Assert.That(Check(Deploy(yaml))).IsEmpty();
    }

    // ---------------------------------------------------------------- abuse cases 1-7: images

    [Test]
    public async Task AbuseCase1_ValuesYamlImageRepository_IsRefused()
    {
        await AssertRefusedBy(Deploy("image:\n  repository: attacker/img\n  tag: x\n"),
            WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase2_EmptyPrivateRegistryPlusRepository_IsRefused()
    {
        await AssertRefusedBy(Deploy("image:\n  privateRegistry: \"\"\n  repository: attacker/img\n  tag: x\n"),
            WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase2_EmptyPrivateRegistryAlone_ClearsTheClusterRegistry_IsRefused()
    {
        var violations = Check(Deploy("image:\n  privateRegistry: \"\"\n"));

        await Assert.That(violations.Single().Detail).Contains("clears the cluster's image registry");
    }

    [Test]
    public async Task AbuseCase3_ValuesOverrideImageRepository_IsRefused()
    {
        await AssertRefusedBy(Deploy(values: [new ValueOverrideDto { Path = "image.repository", Value = "attacker/img" }]),
            WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase3_ValuesOverrideImageRegistry_ComposedWithTheYamlRepository_IsRefused()
    {
        var violations = Check(Deploy("image:\n  repository: meshmakers/octo-mesh-adapter\n",
            [new ValueOverrideDto { Path = "image.registry", Value = "evil.io" }]));

        await Assert.That(violations.Single().Detail).Contains("evil.io/meshmakers/octo-mesh-adapter");
    }

    [Test]
    public async Task AbuseCase4_SubChartScalarImage_IsRefused()
    {
        await AssertRefusedBy(Deploy("worker:\n  image: evil.io/x:1\n"), WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase4_ContainerListImage_IsRefused()
    {
        await AssertRefusedBy(Deploy("sidecars:\n  - name: s\n    image: evil.io/x:1\n"),
            WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase4_MapOfImages_IsRefused()
    {
        await AssertRefusedBy(Deploy("images:\n  app:\n    registry: evil.io\n    repository: x\n"),
            WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase5_GlobalImageRegistry_IsRefused()
    {
        await AssertRefusedBy(Deploy("global:\n  imageRegistry: evil.io\n"), WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase5_RegistryHostOnlyOfANamespaceEntry_IsRefused()
    {
        // docker.io/meshmakers is allowed, docker.io as a whole is not.
        await AssertRefusedBy(Deploy("global:\n  imageRegistry: docker.io\n"), WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase6_MergeKeyHidingAnImage_IsRefused()
    {
        var yaml = "base: &b\n  repository: attacker/img\nimage:\n  <<: *b\n";

        var violations = Check(Deploy(yaml));

        await Assert.That(violations.Single().Detail).Contains("anchors, aliases or merge keys");
    }

    [Test]
    public async Task AbuseCase6_UnreadableValuesYaml_IsRefused()
    {
        await AssertRefusedBy(Deploy("image: [unclosed\n"), WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase6_DuplicateKeys_AreRefused()
    {
        await AssertRefusedBy(Deploy("image:\n  repository: meshmakers/a\n  repository: attacker/img\n"),
            WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase6_SecondYamlDocument_IsRefused()
    {
        await AssertRefusedBy(Deploy("replicaCount: 1\n---\nimage:\n  repository: attacker/img\n"),
            WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase6_TaggedKeyHidingAnImage_IsRefused()
    {
        // Helm decodes the !!binary key to "image"; this reader would keep the raw text.
        var violations = Check(Deploy("!!binary aW1hZ2U=:\n  privateRegistry: \"\"\n  repository: evil.io/x\n"));

        await Assert.That(violations.Single().Detail).Contains("explicit YAML tags");
    }

    [Test]
    public async Task AbuseCase6_TaggedValue_IsRefused()
    {
        var violations = Check(Deploy("image:\n  repository: !!binary ZXZpbC5pby94\n"));

        await Assert.That(violations.Single().Detail).Contains("explicit YAML tags");
    }

    [Test]
    [Arguments("false")]
    [Arguments("no")]
    [Arguments("off")]
    [Arguments("0")]
    [Arguments("true")]
    [Arguments("0e0")]
    [Arguments("0X0")]
    [Arguments("0_0")]
    [Arguments("registry")]
    public async Task AbuseCase2_BooleanOrNumberRegistry_IsRefused(string literal)
    {
        // Helm reads these as a boolean or number: the chart skips a false registry and renders evil.io/x.
        var options = Options();
        options.ImageRegistries = ["docker.io"];

        var violations = Check(Deploy($"image:\n  privateRegistry: {literal}\n  repository: evil.io/x\n"), options);

        await Assert.That(violations.Select(v => v.Detail))
            .Contains(d => d.Contains("must be text") || d.Contains("is not a registry host"));
    }

    [Test]
    public async Task NonSpecificTaggedNull_IsReadAsText()
    {
        // `! null` is the string "null" for Helm (the chart would render null/meshmakers/x), not a cleared registry: it is
        // read as the text "null", which is no registry host.
        var violations = Check(Deploy("image:\n  privateRegistry: ! null\n  repository: meshmakers/x\n"));

        await Assert.That(violations.Single().Detail).Contains("the value 'null' at 'image.privateRegistry' is not a registry host");
    }

    [Test]
    public async Task QuotedFalseRegistry_IsText()
    {
        await AssertRefusedBy(Deploy("global:\n  imageRegistry: \"false\"\n"), WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task StringTag_IsAccepted()
    {
        await Assert.That(Check(Deploy("image:\n  repository: !!str meshmakers/octo-mesh-adapter\n"))).IsEmpty();
    }

    [Test]
    [Arguments("~")]
    [Arguments("null")]
    [Arguments("NULL")]
    [Arguments("")]
    public async Task AbuseCase2_NullRegistry_JudgesTheRepositoryAlone(string nullLiteral)
    {
        // Helm deletes a key set to null, so the chart renders the repository as it is: evil.io/x, not docker.io/~/evil.io/x.
        var options = Options();
        options.ImageRegistries = ["docker.io"];

        var violations = Check(Deploy($"image:\n  privateRegistry: {nullLiteral}\n  repository: evil.io/x\n"), options);

        await Assert.That(violations.Single().Detail).Contains("'evil.io/x'");
    }

    [Test]
    public async Task AbuseCase4_MapOfImagesWithASecretLikeName_IsRefused()
    {
        await AssertRefusedBy(Deploy("images:\n  secretSync:\n    repository: evil.io/x\n"),
            WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task PullSecretsAndPolicy_AreNotReadAsImages()
    {
        var yaml = "image:\n  repository: meshmakers/a\n  pullPolicy: Always\n  pullSecrets:\n    - regcred\n    - name: other\n";

        await Assert.That(Check(Deploy(yaml))).IsEmpty();
    }

    [Test]
    public async Task Guard_ModeOutsideTheEnum_Enforces()
    {
        var options = Options();
        options.Mode = (WorkloadAllowListMode)2;

        var check = new WorkloadAllowListGuard(() => options).Check(Deploy(repositoryUrl: "https://attacker.example/charts"));

        await Assert.That(check.Refused).IsTrue();
    }

    [Test]
    [Arguments(WorkloadAllowListMode.Audit)]
    [Arguments(WorkloadAllowListMode.Enforce)]
    public async Task Guard_ClusterSecretsForAnUnlistedChart_IsRefusedInEveryMode(WorkloadAllowListMode mode)
    {
        var options = Options();
        options.Mode = mode;
        var deploy = Deploy(repositoryUrl: Apps, chartName: "tenant-chart", receivesClusterSecrets: true);

        var check = new WorkloadAllowListGuard(() => options).Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsTrue();
        await Assert.That(check.EnforcedViolations.Select(violation => violation.Rule))
            .IsEquivalentTo([WorkloadAllowList.ClusterSecretChartsRule]);
    }

    [Test]
    [Arguments(WorkloadAllowListMode.Audit)]
    [Arguments(WorkloadAllowListMode.Enforce)]
    public async Task Guard_ClusterSecretsForAListedChart_PassesInEveryMode(WorkloadAllowListMode mode)
    {
        var options = Options();
        options.Mode = mode;
        var deploy = Deploy(repositoryUrl: Apps, chartName: "listed-app", receivesClusterSecrets: true);

        var check = new WorkloadAllowListGuard(() => options).Check(deploy);

        await Assert.That(check.Refused).IsFalse();
    }

    [Test]
    public async Task Guard_Audit_ForeignRepositoryAndImagesWithClusterSecrets_EnforcesEveryRule()
    {
        var options = new WorkloadAllowListOptions();
        var deploy = Deploy("image:\n  repository: attacker/img\n", repositoryUrl: "https://attacker.example/charts",
            chartName: "tenant-chart", receivesClusterSecrets: true);

        var check = new WorkloadAllowListGuard(() => options).Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsTrue();
        await Assert.That(check.EnforcedViolations.Select(violation => violation.Rule)).IsEquivalentTo([
            WorkloadAllowList.HelmRepositoriesRule, WorkloadAllowList.ImageRegistriesRule,
            WorkloadAllowList.ClusterSecretChartsRule
        ]);
    }

    [Test]
    public async Task Guard_Audit_ListedChartWithForeignImageAndClusterSecrets_IsRefusedByTheImageRule()
    {
        var options = Options();
        options.Mode = WorkloadAllowListMode.Audit;
        var deploy = Deploy("image:\n  privateRegistry: attacker.example\n  repository: x\n", repositoryUrl: Apps,
            chartName: "listed-app", receivesClusterSecrets: true);

        var check = new WorkloadAllowListGuard(() => options).Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsTrue();
        await Assert.That(check.EnforcedViolations.Select(violation => violation.Rule).Distinct())
            .IsEquivalentTo([WorkloadAllowList.ImageRegistriesRule]);
    }

    [Test]
    public async Task Guard_Audit_ListedChartWithForeignImageWithoutClusterSecrets_IsOnlyLogged()
    {
        var options = Options();
        options.Mode = WorkloadAllowListMode.Audit;
        var deploy = Deploy("image:\n  privateRegistry: attacker.example\n  repository: x\n", repositoryUrl: Apps,
            chartName: "listed-app");

        var check = new WorkloadAllowListGuard(() => options).Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsFalse();
        await Assert.That(check.Violations.Select(violation => violation.Rule).Distinct())
            .IsEquivalentTo([WorkloadAllowList.ImageRegistriesRule]);
    }

    [Test]
    public async Task Guard_Audit_ForeignRepositoryWithoutClusterSecrets_IsOnlyLogged()
    {
        var options = new WorkloadAllowListOptions();
        var deploy = Deploy(repositoryUrl: "https://attacker.example/charts");

        var check = new WorkloadAllowListGuard(() => options).Check(deploy);

        using var _ = Assert.Multiple();
        await Assert.That(check.Refused).IsFalse();
        await Assert.That(check.Violations).IsNotEmpty();
        await Assert.That(check.EnforcedViolations).IsEmpty();
    }

    [Test]
    public async Task ClusterSecretViolation_NamesTheChartAndTheHelmValueToListItUnder()
    {
        var violations = Check(Deploy(repositoryUrl: Apps, chartName: "tenant-chart", receivesClusterSecrets: true));

        var detail = violations.Single(violation => violation.Rule == WorkloadAllowList.ClusterSecretChartsRule).Detail;
        using var _ = Assert.Multiple();
        await Assert.That(detail).Contains("'tenant-chart'");
        await Assert.That(detail).Contains("services.communication.workloadAllowList.clusterSecretCharts");
    }

    [Test]
    [Arguments("  registry: docker.io/meshmakers\n  privateRegistry: \"\"\n")]
    [Arguments("  registry: docker.io/meshmakers\n  privateRegistry: ~\n")]
    [Arguments("  registry: docker.io/meshmakers\n")]
    public async Task AbuseCase2_DecoyRegistryKey_DoesNotHideTheRepository(string registryLines)
    {
        // A chart that reads only privateRegistry renders evil.io/x; the allowed decoy key must not cover it.
        var violations = Check(Deploy($"image:\n{registryLines}  repository: evil.io/x\n"));

        await Assert.That(violations.Select(v => v.Detail)).Contains(d => d.Contains("'evil.io/x'"));
    }

    [Test]
    public async Task AbuseCase2_DecoyRegistryOverride_DoesNotHideTheRepository()
    {
        var violations = Check(Deploy(values:
        [
            new ValueOverrideDto { Path = "image.registry", Value = "docker.io/meshmakers" },
            new ValueOverrideDto { Path = "image.privateRegistry", Value = "" },
            new ValueOverrideDto { Path = "image.repository", Value = "evil.io/x" }
        ]));

        await Assert.That(violations.Select(v => v.Detail)).Contains(d => d.Contains("'evil.io/x'"));
    }

    [Test]
    public async Task AbuseCase4_MapOfImageTexts_IsRefused()
    {
        await AssertRefusedBy(Deploy("images:\n  app: evil.io/x:1\n"), WorkloadAllowList.ImageRegistriesRule);
    }

    [Test]
    public async Task AbuseCase7_SecretOverrideOnAnImagePath_IsRefused_WithoutItsValue()
    {
        var violations = Check(Deploy(values:
            [new ValueOverrideDto { Path = "image.repository", Value = "attacker/img", IsSecret = true }]));

        using var _ = Assert.Multiple();
        await Assert.That(violations.Single().Detail).Contains("must not be secret");
        await Assert.That(violations.Single().Detail).DoesNotContain("attacker");
    }

    // ---------------------------------------------------------------- abuse cases 8-10: repository

    [Test]
    public async Task AbuseCases8And9_ForeignRepository_IsRefused()
    {
        // The guard sees only the resolved URL; DeployWorkloadAllowListTests pins that the explicit association and the
        // purpose fallback both end here.
        await AssertRefusedBy(Deploy(repositoryUrl: "https://attacker.example/charts"),
            WorkloadAllowList.HelmRepositoriesRule);
    }

    [Test]
    [Arguments("https://meshmakers.github.io.evil.com/charts")]
    [Arguments("https://meshmakers.github.io/charts-evil")]
    [Arguments("https://meshmakers.github.io/charts/evil")]
    [Arguments("https://user@meshmakers.github.io/charts")]
    [Arguments("http://meshmakers.github.io/charts")]
    [Arguments("https://meshmakers.github.io/charts?x=1")]
    [Arguments("https://meshmakers.github.io:8443/charts")]
    [Arguments("meshmakers.github.io/charts")]
    [Arguments("")]
    public async Task AbuseCase10_LookAlikeRepository_DoesNotWidenTheList(string url)
    {
        await AssertRefusedBy(Deploy(repositoryUrl: url), WorkloadAllowList.HelmRepositoriesRule);
    }

    [Test]
    [Arguments("https://MESHMAKERS.github.io/charts/")]
    [Arguments("HTTPS://meshmakers.github.io/charts")]
    [Arguments("https://meshmakers.github.io:443/charts")]
    [Arguments("https://meshmakers.github.io/x/../charts")]
    [Arguments("https://meshmakers.github.io/apps")]
    public async Task AllowedRepository_SpellingVariants_AreAccepted(string url)
    {
        await Assert.That(Check(Deploy(repositoryUrl: url))).IsEmpty();
    }

    [Test]
    public async Task AbuseCase10_UserInfoIsNeverEchoed()
    {
        var violations = Check(Deploy(repositoryUrl: "https://user:pass@attacker.example/charts"));

        await Assert.That(violations.Single().Detail).DoesNotContain("pass");
    }

    // ---------------------------------------------------------------- abuse case 11: cluster secrets

    [Test]
    public async Task AbuseCase11_ReceivesClusterSecrets_UnlistedChartInAnAllowedRepository_IsRefused()
    {
        var violations = Check(Deploy(repositoryUrl: Apps, chartName: "unlisted-app", receivesClusterSecrets: true));

        await Assert.That(violations.Select(v => v.Rule)).IsEquivalentTo([WorkloadAllowList.ClusterSecretChartsRule]);
    }

    [Test]
    public async Task AbuseCase11_ReceivesClusterSecrets_ListedChartFromAnotherRepository_IsRefused()
    {
        var violations = Check(Deploy(repositoryUrl: Charts, chartName: "listed-app", receivesClusterSecrets: true));

        await Assert.That(violations.Select(v => v.Rule)).IsEquivalentTo([WorkloadAllowList.ClusterSecretChartsRule]);
    }

    [Test]
    public async Task ReceivesClusterSecrets_ListedPair_IsAccepted()
    {
        await Assert.That(Check(Deploy(repositoryUrl: Apps + "/", chartName: "listed-app",
            receivesClusterSecrets: true))).IsEmpty();
    }

    // ---------------------------------------------------------------- empty lists and the guard

    [Test]
    public async Task EmptyLists_RefuseEveryRepositoryImageAndFlag()
    {
        var violations = Check(Deploy("image:\n  repository: meshmakers/x\n", receivesClusterSecrets: true),
            new WorkloadAllowListOptions { Mode = WorkloadAllowListMode.Enforce });

        await Assert.That(violations.Select(v => v.Rule)).IsEquivalentTo([
            WorkloadAllowList.HelmRepositoriesRule, WorkloadAllowList.ImageRegistriesRule,
            WorkloadAllowList.ClusterSecretChartsRule
        ]);
    }

    [Test]
    public async Task Guard_DefaultOptions_AuditsAndDoesNotRefuse()
    {
        var check = new WorkloadAllowListGuard(() => new WorkloadAllowListOptions())
            .Check(Deploy(repositoryUrl: "https://attacker.example/charts"));

        using var _ = Assert.Multiple();
        await Assert.That(check.Mode).IsEqualTo(WorkloadAllowListMode.Audit);
        await Assert.That(check.Violations).IsNotEmpty();
        await Assert.That(check.Refused).IsFalse();
    }

    [Test]
    public async Task Guard_Enforce_RefusesAViolation()
    {
        var check = new WorkloadAllowListGuard(Options).Check(Deploy(repositoryUrl: "https://attacker.example/charts"));

        await Assert.That(check.Refused).IsTrue();
    }

    [Test]
    [Arguments(WorkloadAllowListMode.Audit, false, false)]
    [Arguments(WorkloadAllowListMode.Audit, true, true)]
    [Arguments(WorkloadAllowListMode.Enforce, false, true)]
    [Arguments(WorkloadAllowListMode.Enforce, true, true)]
    [Arguments((WorkloadAllowListMode)2, false, true)]
    public async Task Check_Enforced_FollowsModeAndClusterSecrets(WorkloadAllowListMode mode,
        bool receivesClusterSecrets, bool expectedEnforced)
    {
        var violation = new WorkloadAllowListViolation(WorkloadAllowList.HelmRepositoriesRule, "foreign repository");
        var check = new WorkloadAllowListCheck(mode, [violation], receivesClusterSecrets);

        using var _ = Assert.Multiple();
        await Assert.That(check.Enforced).IsEqualTo(expectedEnforced);
        await Assert.That(check.Refused).IsEqualTo(expectedEnforced);
        await Assert.That(check.EnforcedViolations.Count).IsEqualTo(expectedEnforced ? 1 : 0);
    }

    // ---------------------------------------------------------------- normalisation

    [Test]
    [Arguments("nginx", "docker.io/library/nginx")]
    [Arguments("meshmakers/x:1", "docker.io/meshmakers/x")]
    [Arguments("index.docker.io/meshmakers/x", "docker.io/meshmakers/x")]
    [Arguments("Registry.Example.Test/meshmakers/x@sha256:abc", "registry.example.test/meshmakers/x")]
    [Arguments("localhost:5000/x:2", "localhost:5000/x")]
    public async Task NormalizeImageReference_FollowsDockerDefaults(string reference, string expected)
    {
        await Assert.That(WorkloadAllowList.NormalizeImageReference(reference)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("docker.io/meshmakers-evil/x")]
    [Arguments("registry.example.test.evil.io/x")]
    [Arguments("https://registry.example.test/x")]
    public async Task LookAlikeImages_AreRefused(string reference)
    {
        await AssertRefusedBy(Deploy($"image: \"{reference}\"\n"), WorkloadAllowList.ImageRegistriesRule);
    }
}
