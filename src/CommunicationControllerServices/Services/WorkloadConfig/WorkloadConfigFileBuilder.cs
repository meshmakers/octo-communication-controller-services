using System.Text.RegularExpressions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Secrets;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services.WorkloadConfig;

/// <summary>
///     Turns the <c>ConfigFile</c> of a workload into the value overrides the operator receives: the rendered file as
///     the two non-secret overrides <c>configFile.name</c> / <c>configFile.content</c> (the generic app chart writes it
///     into a ConfigMap), and every projected SECRET attribute as a secret override <c>secretEnv.NAME</c> or
///     <c>secretFiles.NAME</c> (the operator writes those only into the release's Kubernetes Secret, the chart reads them
///     through <c>secretKeyRef</c>).
/// </summary>
public interface IWorkloadConfigFileBuilder
{
    /// <summary>
    ///     Returns the overrides of the workload's config file, or an empty list when it has none. Throws a
    ///     <see cref="DeploymentSiteServiceException" /> naming the problem (never a value) when the file cannot be
    ///     rendered or a projection is not allowed.
    /// </summary>
    Task<IReadOnlyList<ValueOverrideDto>> BuildAsync(string tenantId, RtDeployableWorkload workload,
        OctoObjectId deploymentSiteRtId);
}

/// <inheritdoc />
internal sealed class WorkloadConfigFileBuilder(
    ICommunicationRepository repository,
    ICkCacheService ckCache,
    IWorkloadEncryptionService encryptionService,
    IWorkloadTemplateResolver templateResolver) : IWorkloadConfigFileBuilder
{
    /// <summary>Helm value path of the config file name.</summary>
    public const string ConfigFileNamePath = "configFile.name";

    /// <summary>Helm value path of the rendered config file content.</summary>
    public const string ConfigFileContentPath = "configFile.content";

    /// <summary>Helm value path prefix of projected environment variables (secret overrides).</summary>
    public const string SecretEnvPrefix = "secretEnv.";

    /// <summary>Helm value path prefix of projected secret files (secret overrides).</summary>
    public const string SecretFilesPrefix = "secretFiles.";

    private const int MaxProjections = 64;

    // Shapes that can never leave their Helm path or their mount directory: no dot (a Helm path separator and a
    // Kubernetes Secret key character with meaning), no slash, no "..".
    private static readonly Regex EnvName = new(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$", RegexOptions.CultureInvariant);
    private static readonly Regex SecretFileName = new(@"^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant);
    private static readonly Regex ConfigFileName = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant);
    private static readonly Regex AttributePath = new(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)?$",
        RegexOptions.CultureInvariant);

    private static readonly string[] ReservedPrefixes = ["configFile.", SecretEnvPrefix, SecretFilesPrefix];

    /// <inheritdoc />
    public async Task<IReadOnlyList<ValueOverrideDto>> BuildAsync(string tenantId, RtDeployableWorkload workload,
        OctoObjectId deploymentSiteRtId)
    {
        var configFile = workload.ConfigFile;
        if (configFile is null)
        {
            return [];
        }

        Exception Invalid(string reason) =>
            DeploymentSiteServiceException.WorkloadConfigFileInvalid(tenantId, workload.RtId, workload.Name, reason);

        if (workload is RtAdapterPool or RtAgentHostWorkload)
        {
            throw Invalid("a config file is supported on adapters and applications only.");
        }

        // One source per path: the config file owns these Helm paths, a hand-written override there would be merged
        // with (or silently replace) what the controller renders.
        var reserved = (workload.Values ?? Enumerable.Empty<RtValueOverrideRecord>())
            .Select(v => v.Path ?? string.Empty)
            .FirstOrDefault(p => ReservedPrefixes.Any(prefix => p.StartsWith(prefix, StringComparison.Ordinal)));
        if (reserved is not null)
        {
            throw Invalid($"the value override '{reserved}' uses a path the config file owns " +
                          "(configFile.*, secretEnv.*, secretFiles.*); remove it.");
        }

        var fileName = configFile.FileName;
        if (string.IsNullOrWhiteSpace(fileName) || !ConfigFileName.IsMatch(fileName))
        {
            throw Invalid("FileName must be 1-128 letters, digits, '.', '-' or '_' and start with a letter or digit.");
        }

        var fileType = configFile.FileType switch
        {
            RtConfigFileTypeEnum.Json => WorkloadConfigFileType.Json,
            RtConfigFileTypeEnum.Yaml => WorkloadConfigFileType.Yaml,
            RtConfigFileTypeEnum.Text => WorkloadConfigFileType.Text,
            _ => throw Invalid("FileType is not one of Json, Yaml, Text."),
        };

        var (entity, type) = await ResolveEntityAsync(tenantId, configFile, deploymentSiteRtId, Invalid);
        var attributes = CkConfigEntityAttributes.FromCache(entity, type, ckCache, tenantId);

        var context = new WorkloadTemplateContext(tenantId);
        var rendered = WorkloadConfigRenderer.Render(configFile.Template, fileType, attributes, placeholder =>
            templateResolver.TryResolve(placeholder, context, out var resolved, out _) &&
            !string.Equals(resolved, placeholder, StringComparison.Ordinal)
                ? resolved
                : null);
        if (!rendered.Succeeded)
        {
            throw Invalid(rendered.Error!);
        }

        var overrides = new List<ValueOverrideDto>
        {
            new() { Path = ConfigFileNamePath, Value = fileName, IsSecret = false },
            new() { Path = ConfigFileContentPath, Value = rendered.Content!, IsSecret = false },
        };
        overrides.AddRange(BuildSecretProjections(tenantId, configFile, entity, attributes, Invalid));
        return overrides;
    }

    private IEnumerable<ValueOverrideDto> BuildSecretProjections(string tenantId, RtWorkloadConfigFileRecord configFile,
        RtEntity entity, IConfigEntityAttributes attributes, Func<string, Exception> invalid)
    {
        var projections = configFile.SecretProjections?.ToList() ?? [];
        if (projections.Count > MaxProjections)
        {
            throw invalid($"at most {MaxProjections} secret projections are allowed.");
        }

        var result = new List<ValueOverrideDto>(projections.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var projection in projections)
        {
            var name = projection.Name ?? string.Empty;
            var (prefix, pattern, rule) = projection.Target switch
            {
                RtSecretProjectionTargetEnum.Environment => (SecretEnvPrefix, EnvName,
                    "letters, digits and '_', not starting with a digit"),
                RtSecretProjectionTargetEnum.File => (SecretFilesPrefix, SecretFileName,
                    "letters, digits, '-' and '_' (no '.', no '/')"),
                _ => throw invalid($"secret projection '{name}' has no valid Target."),
            };
            if (!pattern.IsMatch(name))
            {
                throw invalid($"secret projection name '{name}' is not allowed: use {rule}.");
            }

            if (!seen.Add(prefix + name))
            {
                throw invalid($"secret projection name '{name}' is used twice.");
            }

            var attributeName = projection.AttributeName ?? string.Empty;
            if (!AttributePath.IsMatch(attributeName))
            {
                throw invalid($"secret projection '{name}' names no valid attribute.");
            }

            var lookup = attributes.Lookup(attributeName.Split('.'));
            switch (lookup.Kind)
            {
                case ConfigAttributeKind.Unknown:
                    throw invalid($"secret projection '{name}': the config entity has no attribute '{attributeName}'.");
                case ConfigAttributeKind.Hidden:
                    throw invalid($"secret projection '{name}': the attribute '{lookup.AttributeName}' is not " +
                                  "readable outside CK methods and cannot be projected.");
                case not ConfigAttributeKind.Secret:
                    throw invalid($"secret projection '{name}': the attribute '{lookup.AttributeName}' is not a " +
                                  "SECRET attribute; put it into the config file instead.");
            }

            var revealed = encryptionService.RevealOrNull(lookup.Value,
                new SecretAccessContext(tenantId, entity.CkTypeId?.ToString(), lookup.AttributeName));
            if (string.IsNullOrEmpty(revealed))
            {
                throw invalid($"secret projection '{name}': the attribute '{lookup.AttributeName}' has no readable value.");
            }

            result.Add(new ValueOverrideDto { Path = prefix + name, Value = revealed, IsSecret = true });
        }

        return result;
    }

    /// <summary>
    ///     The generic roots of the platform model a config entity type may derive from: abstract, without attributes,
    ///     the base of every CK type. Every other platform type in the chain refuses the type.
    /// </summary>
    private static readonly HashSet<string> GenericPlatformRoots =
        new(StringComparer.Ordinal) { "System/Entity", "System/Configuration" };

    /// <summary>Upper bound for walking the parent chain; deeper means a cycle or a broken cache: refuse.</summary>
    private const int MaxInheritanceDepth = 64;

    private static bool IsPlatformModel(string modelId) =>
        modelId == "System" || modelId.StartsWith("System.", StringComparison.Ordinal);

    /// <summary>Model and type name without the type's version, e.g. <c>System/Entity</c>.</summary>
    private static string NameOf(RtCkId<CkTypeId> id) => $"{id.ModelId}/{id.ElementId.Name}";

    private static bool IsGenericPlatformRoot(RtCkId<CkTypeId> id) => GenericPlatformRoots.Contains(NameOf(id));

    /// <summary>
    ///     Returns the first platform type (other than the generic roots) in the inheritance chain of
    ///     <paramref name="type" />, or null when there is none. Reads both the base types the CK cache lists and the
    ///     parent chain (<c>DerivedFromCkTypeId</c>) walked through the cache; a parent the cache does not know, or a
    ///     chain deeper than <see cref="MaxInheritanceDepth" />, is reported as a platform ancestor (fail closed).
    /// </summary>
    private string? FindPlatformAncestor(string tenantId,
        Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph.CkTypeGraph type)
    {
        foreach (var baseTypeId in type.GetBaseTypes(false))
        {
            var rtId = baseTypeId.ToRtCkId();
            if (IsPlatformModel(rtId.ModelId) && !IsGenericPlatformRoot(rtId))
            {
                return NameOf(rtId);
            }
        }

        var current = type;
        for (var depth = 0; current.DerivedFromCkTypeId is { } parentId; depth++)
        {
            var parentRtId = parentId.ToRtCkId();
            if (IsGenericPlatformRoot(parentRtId))
            {
                return null;
            }

            if (IsPlatformModel(parentRtId.ModelId))
            {
                return NameOf(parentRtId);
            }

            if (depth >= MaxInheritanceDepth || !ckCache.TryGetRtCkType(tenantId, parentRtId, out var parent) ||
                parent is null)
            {
                return NameOf(parentRtId);
            }

            current = parent;
        }

        return null;
    }

    private async Task<(RtEntity Entity, Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph.CkTypeGraph Type)>
        ResolveEntityAsync(string tenantId, RtWorkloadConfigFileRecord configFile,
            OctoObjectId deploymentSiteRtId, Func<string, Exception> invalid)
    {
        RtCkId<CkTypeId> ckTypeId;
        try
        {
            ckTypeId = new RtCkId<CkTypeId>(configFile.EntityCkTypeId ?? string.Empty);
        }
        catch (ArgumentException)
        {
            throw invalid("EntityCkTypeId is not a CK type id (e.g. MyModel/Site).");
        }

        if (ckTypeId.IsEmpty || !ckCache.TryGetRtCkType(tenantId, ckTypeId, out var type) || type is null)
        {
            throw invalid($"the CK type '{configFile.EntityCkTypeId}' is unknown in this tenant.");
        }

        // Platform types (System, System.*) are never config entities: they hold the credentials of the platform and
        // of other integrations, and a workload writer must not be able to route them into a pod of their choosing.
        // That holds for the whole inheritance chain: a customer type derived from a platform type (e.g. from
        // System.Communication/FinApiConfiguration) inherits its SECRET attributes, so it is refused as well. Only the
        // generic, attribute-free roots every type derives from are allowed as ancestors.
        if (IsPlatformModel(ckTypeId.ModelId))
        {
            throw invalid($"entities of the platform model '{ckTypeId.ModelId}' cannot be config entities.");
        }

        var platformAncestor = FindPlatformAncestor(tenantId, type);
        if (platformAncestor is not null)
        {
            throw invalid($"the CK type '{ckTypeId.FullName}' derives from the platform type '{platformAncestor}'; " +
                          "types of or derived from a platform model cannot be config entities.");
        }

        if (!string.IsNullOrWhiteSpace(configFile.EntityRtId))
        {
            if (!OctoObjectId.TryParse(configFile.EntityRtId, out var rtId))
            {
                throw invalid("EntityRtId is not a runtime id.");
            }

            var entity = await repository.GetConfigEntityAsync(tenantId, ckTypeId, rtId);
            return entity is null
                ? throw invalid($"no entity of type '{ckTypeId.FullName}' with id '{rtId}' exists in this tenant.")
                : (entity, type);
        }

        if (string.IsNullOrWhiteSpace(configFile.SiteAssociationRoleId))
        {
            throw invalid("set EntityRtId, or SiteAssociationRoleId to find the entity through the deployment site.");
        }

        RtCkId<CkAssociationRoleId> roleId;
        try
        {
            roleId = new RtCkId<CkAssociationRoleId>(configFile.SiteAssociationRoleId);
        }
        catch (ArgumentException)
        {
            throw invalid("SiteAssociationRoleId is not an association role id (e.g. MyModel/DeployedAt).");
        }

        var associated = await repository.GetEntitiesAssociatedWithDeploymentSiteAsync(tenantId, deploymentSiteRtId,
            roleId, ckTypeId, 2);
        return associated.Count switch
        {
            1 => (associated[0], type),
            0 => throw invalid($"no entity of type '{ckTypeId.FullName}' is associated with the deployment site by " +
                               $"'{roleId.FullName}'."),
            _ => throw invalid($"more than one entity of type '{ckTypeId.FullName}' is associated with the deployment " +
                               $"site by '{roleId.FullName}'; set EntityRtId."),
        };
    }
}
