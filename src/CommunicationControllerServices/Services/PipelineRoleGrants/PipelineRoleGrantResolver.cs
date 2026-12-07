using System.Collections;
using System.Text.Json;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using NLog;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;

/// <inheritdoc cref="IPipelineRoleGrantResolver" />
/// <remarks>
///     The blueprint services of the engine are transient (<c>IBlueprintService</c>,
///     <c>ITenantBlueprintInstallations</c>), so they are resolved from a fresh scope per call, like the identity
///     command client of <see cref="PipelineServiceAccountProvisioningService" />.
/// </remarks>
internal sealed class PipelineRoleGrantResolver(
    ICommunicationRepository communicationRepository,
    IServiceScopeFactory scopeFactory) : IPipelineRoleGrantResolver
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>Model of the grant type.</summary>
    internal const string GrantModelName = "System.Communication";

    /// <summary>Element name of the grant type.</summary>
    internal const string GrantTypeName = "PipelineRoleGrant";

    /// <summary>Attribute holding the name of the blueprint (and version) that seeded an entity.</summary>
    internal const string BlueprintSourceAttribute = "RtBlueprintSource";

    /// <inheritdoc />
    public async Task<PipelineRoleGrantPlan> ResolveAsync(string tenantId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var grantEntities = await communicationRepository.GetPipelineRoleGrantsAsync(tenantId);
            if (grantEntities.Count == 0)
            {
                // The common case: no blueprint of the tenant declares a grant. Nothing else is read.
                return PipelineRoleGrantPlan.Empty;
            }

            using var scope = scopeFactory.CreateScope();
            var installations = scope.ServiceProvider.GetRequiredService<ITenantBlueprintInstallations>();
            var blueprintService = scope.ServiceProvider.GetRequiredService<IBlueprintService>();

            var installed = await installations.GetInstalledAsync(tenantId, cancellationToken);
            var installedByName = installed
                .Where(i => !i.BlueprintId.IsEmpty)
                .GroupBy(i => i.BlueprintId.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().BlueprintId, StringComparer.Ordinal);

            // The seed of every installed blueprint that is the source of a grant - read once per blueprint.
            var seeds = new Dictionary<string, IReadOnlyList<RtEntityTcDto>?>(StringComparer.Ordinal);
            var grants = new List<PipelineRoleGrantInput>();
            foreach (var entity in grantEntities)
            {
                var input = ReadGrant(entity);
                var blueprintName = PipelineRoleGrantEvaluator.BlueprintName(input.BlueprintSource);
                if (blueprintName == null ||
                    PipelineRoleGrantEvaluator.IsPlatformModelOrBlueprint(blueprintName) ||
                    !installedByName.TryGetValue(blueprintName, out var blueprintId))
                {
                    // The evaluator ignores these with their own reason; no seed is needed to tell.
                    grants.Add(input);
                    continue;
                }

                if (!seeds.TryGetValue(blueprintName, out var seed))
                {
                    seed = await blueprintService.ReadSeedEntitiesAsync(tenantId, blueprintId, cancellationToken);
                    seeds[blueprintName] = seed;
                }

                if (seed == null)
                {
                    // Fail closed both ways: an unreadable seed must neither grant nor revoke (a catalog outage would
                    // otherwise take the roles away from every pipeline).
                    Logger.Warn(
                        "[{TenantId}] The seed of installed blueprint '{BlueprintId}' could not be read; pipeline role grants are not evaluated this pass",
                        tenantId, blueprintId.FullName);
                    return PipelineRoleGrantPlan.Unreadable(
                        $"The seed of installed blueprint '{blueprintId.FullName}' could not be read from its catalog.");
                }

                grants.Add(input with { SeedMatch = MatchSeed(input, seed) });
            }

            var roleEntities = await communicationRepository.GetRolesAsync(tenantId);
            var roles = roleEntities.Select(r => new PipelineRoleGrantRoleInput(
                r.RtId.ToString(),
                r.GetAttributeStringValueOrDefault("Name"),
                r.GetAttributeStringValueOrDefault("NormalizedName"),
                r.RtWellKnownName,
                r.GetAttributeStringValueOrDefault(BlueprintSourceAttribute))).ToList();

            // Data reach: every policy with its permissions, and per role the permissions it grants (the inverse of the
            // permission -> granting-roles edge). A permission no policy binds opens no data, so it is not needed.
            var policyEntities = await communicationRepository.GetDataPoliciesAsync(tenantId);
            var permissionsByPolicy = await communicationRepository.GetDataPermissionsForPoliciesAsync(tenantId,
                policyEntities.Select(p => p.RtId).ToList());
            var permissionIds = permissionsByPolicy.Values.SelectMany(p => p.Select(x => x.RtId)).Distinct().ToList();
            var rolesByPermission =
                await communicationRepository.GetGrantingRolesForDataPermissionsAsync(tenantId, permissionIds);

            var permissionsByRole = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var (permissionRtId, grantingRoles) in rolesByPermission)
            {
                foreach (var role in grantingRoles)
                {
                    var key = role.RtId.ToString();
                    if (!permissionsByRole.TryGetValue(key, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        permissionsByRole[key] = set;
                    }

                    set.Add(permissionRtId.ToString());
                }
            }

            var policies = policyEntities.Select(p => new PipelineRoleGrantPolicyInput(
                p.RtId.ToString(),
                p.GetAttributeStringValueOrDefault(BlueprintSourceAttribute),
                (p.GetAttributeStringValuesOrDefault("TargetCkTypeIds")?.ToList() ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t)).ToList(),
                permissionsByPolicy.TryGetValue(p.RtId, out var permissions)
                    ? permissions.Select(x => x.RtId.ToString()).ToList()
                    : [])).ToList();

            var adapters = (await communicationRepository.GetAdaptersAsync(tenantId))
                .Select(a => new PipelineRoleGrantAdapterInput(a.RtId.ToString(), a.RtWellKnownName)).ToList();

            return PipelineRoleGrantEvaluator.Evaluate(new PipelineRoleGrantInputs(
                grants,
                installedByName.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.FullName, StringComparer.Ordinal),
                roles,
                permissionsByRole.ToDictionary(kvp => kvp.Key, kvp => (IReadOnlyCollection<string>)kvp.Value,
                    StringComparer.Ordinal),
                policies,
                adapters));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PipelineRoleGrantPlan.Unreadable("The evaluation was cancelled.");
        }
        catch (Exception e)
        {
            Logger.Warn(e, "[{TenantId}] Pipeline role grants could not be read; no role is changed this pass",
                tenantId);
            return PipelineRoleGrantPlan.Unreadable($"The pipeline role grants could not be read: {e.Message}");
        }
    }

    /// <summary>Reads one grant entity; the seed verdict is set by the caller.</summary>
    internal static PipelineRoleGrantInput ReadGrant(RtEntity entity)
    {
        var enabledValue = entity.GetAttributeValueOrDefault(nameof(RtPipelineRoleGrant.Enabled));
        return new PipelineRoleGrantInput(
            entity.RtId.ToString(),
            entity.RtWellKnownName,
            entity.GetAttributeStringValueOrDefault(BlueprintSourceAttribute),
            Strings(entity.GetAttributeValueOrDefault(nameof(RtPipelineRoleGrant.GrantedRoleNames))),
            IsAllAdapters(entity.GetAttributeValueOrDefault(nameof(RtPipelineRoleGrant.GrantScope))),
            Strings(entity.GetAttributeValueOrDefault(nameof(RtPipelineRoleGrant.AdapterReferences))),
            // Absent = enabled: the flag exists only to revoke.
            enabledValue is not bool enabled || enabled,
            PipelineRoleGrantSeedMatch.NotChecked);
    }

    /// <summary>
    ///     Compares a tenant grant with the seed of its installed blueprint: the seed must hold an entity of the grant type
    ///     with the same rtId (or, failing that, the same well-known name) and the same roles, scope and adapter list.
    ///     <c>Enabled</c> is tenant-owned and not compared.
    /// </summary>
    internal static PipelineRoleGrantSeedMatch MatchSeed(PipelineRoleGrantInput grant,
        IReadOnlyList<RtEntityTcDto> seed)
    {
        var candidates = seed.Where(e => IsElement(e.CkTypeId.ToString(), GrantModelName, GrantTypeName)).ToList();
        var seedEntity = candidates.FirstOrDefault(e => e.RtId.ToString() == grant.RtId) ??
                         (grant.WellKnownName == null
                             ? null
                             : candidates.FirstOrDefault(e =>
                                 string.Equals(e.RtWellKnownName, grant.WellKnownName, StringComparison.Ordinal)));
        if (seedEntity == null)
        {
            return PipelineRoleGrantSeedMatch.NotInSeed;
        }

        var seedRoles = Strings(SeedAttribute(seedEntity, nameof(RtPipelineRoleGrant.GrantedRoleNames)));
        var seedAllAdapters = IsAllAdapters(SeedAttribute(seedEntity, nameof(RtPipelineRoleGrant.GrantScope)));
        var seedAdapters = Strings(SeedAttribute(seedEntity, nameof(RtPipelineRoleGrant.AdapterReferences)));

        return SameSet(seedRoles, grant.RoleNames) && seedAllAdapters == grant.AllAdapters &&
               SameSet(seedAdapters, grant.AdapterReferences)
            ? PipelineRoleGrantSeedMatch.Matches
            : PipelineRoleGrantSeedMatch.DiffersFromSeed;
    }

    /// <summary>
    ///     Whether a scope value means <c>AllAdapters</c>. Fail closed: anything that is not plainly
    ///     <c>ListedAdapters</c> (absent, key 0, the name) counts as the wider scope - the same rule as the asset
    ///     repository's seed guard, which requires UserManagement for it.
    /// </summary>
    internal static bool IsAllAdapters(object? value)
    {
        return value switch
        {
            null => false,
            RtPipelineRoleGrantScopeEnum scope => scope != RtPipelineRoleGrantScopeEnum.ListedAdapters,
            Enum e => Convert.ToInt64(e) != 0,
            string text => !(string.Equals(text.Trim(), "ListedAdapters", StringComparison.OrdinalIgnoreCase) ||
                             text.Trim() == "0"),
            int key => key != 0,
            long key => key != 0,
            JsonElement { ValueKind: JsonValueKind.Number } json => !json.TryGetInt64(out var key) || key != 0,
            JsonElement { ValueKind: JsonValueKind.String } json => IsAllAdapters(json.GetString()),
            _ => true
        };
    }

    /// <summary>A string array attribute value as a list (blank entries dropped, entries trimmed).</summary>
    internal static IReadOnlyList<string> Strings(object? value)
    {
        IEnumerable<string?> items = value switch
        {
            null => [],
            string text => [text],
            JsonElement { ValueKind: JsonValueKind.Array } json => json.EnumerateArray().Select(e =>
                e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString()),
            JsonElement json => [json.ToString()],
            IEnumerable enumerable => enumerable.Cast<object?>().Select(o => o?.ToString()),
            _ => [value.ToString()]
        };
        return items.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).ToList();
    }

    private static object? SeedAttribute(RtEntityTcDto entity, string attributeName)
    {
        return entity.Attributes
            .FirstOrDefault(a => IsElement(a.Id.ToString(), GrantModelName, attributeName) ||
                                 string.Equals(a.Id.ToString(), attributeName, StringComparison.Ordinal))?.Value;
    }

    private static bool SameSet(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        return new HashSet<string>(left, StringComparer.Ordinal).SetEquals(right);
    }

    /// <summary>
    ///     Whether a CK id (<c>Model/Element</c>, <c>Model-1.2.3/Element-1</c>) names <paramref name="element" /> of
    ///     <paramref name="model" />, ignoring versions.
    /// </summary>
    internal static bool IsElement(string ckId, string model, string element)
    {
        var slash = ckId.IndexOf('/');
        if (slash < 0)
        {
            return false;
        }

        var modelPart = StripVersion(ckId[..slash], dotted: true);
        var elementPart = StripVersion(ckId[(slash + 1)..], dotted: false);
        return string.Equals(modelPart, model, StringComparison.Ordinal) &&
               string.Equals(elementPart, element, StringComparison.Ordinal);
    }

    private static string StripVersion(string value, bool dotted)
    {
        var dash = value.LastIndexOf('-');
        if (dash <= 0)
        {
            return value;
        }

        var suffix = value[(dash + 1)..];
        var isVersion = suffix.Length > 0 && suffix.All(c => char.IsDigit(c) || (dotted && c == '.'));
        return isVersion ? value[..dash] : value;
    }
}
