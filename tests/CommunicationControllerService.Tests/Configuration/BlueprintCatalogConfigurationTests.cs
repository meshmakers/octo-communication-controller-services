using System.Runtime.CompilerServices;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Configuration;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Configuration;

/// <summary>
///     AB#6550: the role grant resolver reads installed seeds through the blueprint catalogs. Without the binding the
///     controller saw only the compiled-in catalog defaults, so a blueprint the asset repository installed from another
///     root or repository was "not found in any catalog" and every grant of the tenant failed closed (found on the lane
///     stack: local catalog root of the lane, cache in the machine-wide <c>~/.octo</c> folder).
/// </summary>
internal class BlueprintCatalogConfigurationTests
{
    private static IServiceProvider Build(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ServiceCollection().AddBlueprintCatalogConfiguration(configuration).BuildServiceProvider();
    }

    [Test]
    public async Task LocalRootPath_MovesContentAndCacheTogether()
    {
        var root = Path.Combine(Path.GetTempPath(), "ab6550-lane", ".octo", "local-blueprint-catalog");

        var options = Build(new() { ["LocalFileSystemBlueprintCatalog:RootPath"] = root })
            .GetRequiredService<IOptions<LocalFileSystemBlueprintCatalogOptions>>().Value;

        await Assert.That(options.RootPath).IsEqualTo(root);
        await Assert.That(options.CacheDirectory).IsEqualTo(Path.Combine(root, "cache"));
    }

    [Test]
    public async Task NoConfiguration_KeepsTheEngineDefaults()
    {
        var defaults = new LocalFileSystemBlueprintCatalogOptions();

        var options = Build([]).GetRequiredService<IOptions<LocalFileSystemBlueprintCatalogOptions>>().Value;

        await Assert.That(options.RootPath).IsEqualTo(defaults.RootPath);
        await Assert.That(options.CacheDirectory).IsEqualTo(defaults.CacheDirectory);
        await Assert.That(options.IsEnabled).IsTrue();
    }

    [Test]
    public async Task GitHubSections_BindTheBlueprintRepositories()
    {
        var provider = Build(new()
        {
            ["PrivateOctoGitHubBlueprints:IsEnabled"] = "false",
            ["PrivateOctoGitHubBlueprints:GitHubRepositoryOwner"] = "lane-owner",
            ["PublicOctoGitHubBlueprints:GitHubRepositoryName"] = "lane-public-catalog"
        });

        var privateOptions = provider.GetRequiredService<IOptions<PrivateGitHubBlueprintCatalogOptions>>().Value;
        var publicOptions = provider.GetRequiredService<IOptions<PublicGitHubBlueprintCatalogOptions>>().Value;

        await Assert.That(privateOptions.IsEnabled).IsFalse();
        await Assert.That(privateOptions.GitHubRepositoryOwner).IsEqualTo("lane-owner");
        await Assert.That(publicOptions.GitHubRepositoryName).IsEqualTo("lane-public-catalog");
    }

    /// <summary>The composed host cannot be built in a unit test, so the call in <c>Program.cs</c> is pinned at the source.</summary>
    [Test]
    public async Task Program_BindsTheBlueprintCatalogs()
    {
        var program = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(),
            "src", "CommunicationControllerServices", "Program.cs"));

        await Assert.That(program).Contains("AddBlueprintCatalogConfiguration(builder.Configuration)");
    }

    private static string RepositoryRoot([CallerFilePath] string path = "")
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "src", "CommunicationControllerServices")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }
}
