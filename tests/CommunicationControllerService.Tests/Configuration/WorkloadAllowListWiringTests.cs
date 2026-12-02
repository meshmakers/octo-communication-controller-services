using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Configuration;

/// <summary>
///     Pins that make the workload allow-list switch real: <c>Program.cs</c> binds the options from the
///     <c>WorkloadAllowList</c> section (the chart renders <c>OCTO_WORKLOADALLOWLIST__*</c>, the controller strips the
///     prefix) and registers the guard, and the configuration keys the chart writes bind to the lists the guard reads.
///     Without a value the mode is Audit, so shipping the controller changes no deploy.
/// </summary>
internal class WorkloadAllowListWiringTests
{
    private static async Task<string> ProgramCodeAsync()
    {
        var program = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(),
            "src", "CommunicationControllerServices", "Program.cs"));
        return Regex.Replace(program, @"//.*?$", string.Empty, RegexOptions.Multiline);
    }

    private static string RepositoryRoot([CallerFilePath] string sourceFile = "")
    {
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFile)!, "..", "..", ".."));
    }

    private static IWorkloadAllowListGuard GuardFrom(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        // The same two registrations as Program.cs.
        services.Configure<WorkloadAllowListOptions>(configuration.GetSection(WorkloadAllowListOptions.SectionName));
        services.AddSingleton<IWorkloadAllowListGuard, WorkloadAllowListGuard>();
        return services.BuildServiceProvider().GetRequiredService<IWorkloadAllowListGuard>();
    }

    [Test]
    public async Task Program_BindsTheSection_AndRegistersTheGuard()
    {
        var code = await ProgramCodeAsync();

        await Assert.That(Regex.IsMatch(code,
            @"Configure<WorkloadAllowListOptions>\(\s*builder\.Configuration\.GetSection\(WorkloadAllowListOptions\.SectionName\)\)"))
            .IsTrue();
        await Assert.That(code).Contains("AddSingleton<IWorkloadAllowListGuard, WorkloadAllowListGuard>()");
    }

    [Test]
    public async Task Program_SetsNoModeInCode()
    {
        var code = await ProgramCodeAsync();

        await Assert.That(code).DoesNotContain("WorkloadAllowListMode.");
    }

    [Test]
    public async Task NoConfiguration_IsAudit()
    {
        var guard = GuardFrom([]);

        var check = guard.Check(new WorkloadDeployedDto
        {
            RepositoryUrl = "https://attacker.example/charts"
        });

        using var _ = Assert.Multiple();
        await Assert.That(check.Mode).IsEqualTo(WorkloadAllowListMode.Audit);
        await Assert.That(check.Refused).IsFalse();
    }

    [Test]
    public async Task ChartKeys_BindToTheListsTheGuardReads()
    {
        var guard = GuardFrom(new Dictionary<string, string?>
        {
            ["WorkloadAllowList:Mode"] = "Enforce",
            ["WorkloadAllowList:HelmRepositories:0"] = "https://charts.example.test/apps",
            ["WorkloadAllowList:ImageRegistries:0"] = "registry.example.test/team",
            ["WorkloadAllowList:ClusterSecretCharts:0:RepositoryUrl"] = "https://charts.example.test/apps",
            ["WorkloadAllowList:ClusterSecretCharts:0:ChartName"] = "some-app"
        });

        var allowed = guard.Check(new WorkloadDeployedDto
        {
            RepositoryUrl = "https://charts.example.test/apps",
            ChartName = "some-app",
            ValuesYaml = "image:\n  repository: registry.example.test/team/app\n",
            ReceivesClusterSecrets = true
        });
        var refused = guard.Check(new WorkloadDeployedDto
        {
            RepositoryUrl = "https://attacker.example/charts",
            ChartName = "some-app"
        });

        using var _ = Assert.Multiple();
        await Assert.That(allowed.Violations).IsEmpty();
        await Assert.That(refused.Refused).IsTrue();
    }

    [Test]
    public async Task EnvironmentVariableForm_SelectsEnforce()
    {
        // OCTO_WORKLOADALLOWLIST__MODE after the prefix is stripped: "__" is the section separator.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["WORKLOADALLOWLIST:MODE"] = "Enforce" })
            .Build();
        var options = new WorkloadAllowListOptions();
        configuration.GetSection(WorkloadAllowListOptions.SectionName).Bind(options);

        await Assert.That(options.Mode).IsEqualTo(WorkloadAllowListMode.Enforce);
    }
}
