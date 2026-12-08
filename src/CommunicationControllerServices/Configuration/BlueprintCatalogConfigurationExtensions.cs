using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Configuration;

/// <summary>
///     Binds the blueprint catalog options from configuration, the same way the asset repository does
///     (<c>RuntimeEngineBuilderExtensions</c> there).
/// </summary>
/// <remarks>
///     AB#6550: the pipeline role grant resolver reads the seed of every installed blueprint that is the source of a
///     grant (<c>IBlueprintService.ReadSeedEntitiesAsync</c>, check A13). Without this binding the controller saw only
///     the compiled-in catalog defaults: the local file system catalog at <c>~/.octo/local-blueprint-catalog</c> with a
///     cache in <c>~/.octo/blueprint-catalog/cache</c> that every other process on the machine also writes, and the
///     GitHub catalogs at their default repositories. A blueprint the asset repository installed from another root or
///     repository was then "not found in any catalog", and the whole grant plan failed closed (no role change at all).
///     <c>ApplyRootPath</c> keeps content and cache under one root, as in the asset repository; an absent section binds
///     nothing and keeps the defaults.
/// </remarks>
public static class BlueprintCatalogConfigurationExtensions
{
    /// <summary>
    ///     Binds <c>LocalFileSystemBlueprintCatalog</c>, <c>PrivateOctoGitHubBlueprints</c> and
    ///     <c>PublicOctoGitHubBlueprints</c> (environment <c>OCTO_LocalFileSystemBlueprintCatalog__RootPath</c>, ...).
    /// </summary>
    public static IServiceCollection AddBlueprintCatalogConfiguration(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<LocalFileSystemBlueprintCatalogOptions>(options =>
        {
            configuration.GetSection("LocalFileSystemBlueprintCatalog").Bind(options);
            options.ApplyRootPath(configuration["LocalFileSystemBlueprintCatalog:RootPath"]);
        });
        services.Configure<PrivateGitHubBlueprintCatalogOptions>(configuration.GetSection("PrivateOctoGitHubBlueprints"));
        services.Configure<PublicGitHubBlueprintCatalogOptions>(configuration.GetSection("PublicOctoGitHubBlueprints"));
        return services;
    }
}
