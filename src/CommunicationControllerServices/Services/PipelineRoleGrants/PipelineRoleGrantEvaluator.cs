using Meshmakers.Octo.Runtime.Contracts.DataPermissions;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;

/// <summary>How the resolver judged a grant entity against the seed of its installed blueprint.</summary>
internal enum PipelineRoleGrantSeedMatch
{
    /// <summary>The installed blueprint's seed holds the entity with the same roles, scope and adapter list.</summary>
    Matches,

    /// <summary>The installed blueprint's seed has no entity with this rtId or well-known name.</summary>
    NotInSeed,

    /// <summary>The seed holds the entity, but roles, scope or adapters differ (a tenant-side edit).</summary>
    DiffersFromSeed,

    /// <summary>The seed entity sets one of its attributes more than once (qualified and unqualified, or two versions).</summary>
    AmbiguousSeed,

    /// <summary>The seed could not be read; the grant is not trusted this pass.</summary>
    SeedUnreadable,

    /// <summary>Not judged (no blueprint source, blueprint not installed).</summary>
    NotChecked
}

/// <summary>One <c>PipelineRoleGrant</c> entity as read from the tenant, with its seed verdict.</summary>
internal sealed record PipelineRoleGrantInput(
    string RtId,
    string? WellKnownName,
    string? BlueprintSource,
    IReadOnlyList<string> RoleNames,
    bool AllAdapters,
    IReadOnlyList<string> AdapterReferences,
    bool Enabled,
    PipelineRoleGrantSeedMatch SeedMatch);

/// <summary>One <c>System.Identity/Role</c> of the tenant.</summary>
internal sealed record PipelineRoleGrantRoleInput(
    string RtId,
    string? Name,
    string? NormalizedName,
    string? WellKnownName,
    string? BlueprintSource);

/// <summary>One <c>System.Identity/DataPolicy</c> of the tenant with the permissions it binds.</summary>
internal sealed record PipelineRoleGrantPolicyInput(
    string RtId,
    string? BlueprintSource,
    IReadOnlyList<string> TargetCkTypeIds,
    IReadOnlyCollection<string> PermissionRtIds);

/// <summary>One adapter of the tenant.</summary>
internal sealed record PipelineRoleGrantAdapterInput(string RtId, string? WellKnownName);

/// <summary>Everything the evaluator needs, read from the tenant by the role-grant resolver.</summary>
/// <param name="Grants">Every grant entity of the tenant with its seed verdict.</param>
/// <param name="InstalledBlueprintsByName">Installed blueprints: name to full id.</param>
/// <param name="Roles">Every role of the tenant.</param>
/// <param name="PermissionRtIdsByRoleRtId">Per role rtId the data permissions it grants.</param>
/// <param name="Policies">Every data policy of the tenant with the permissions it binds.</param>
/// <param name="Adapters">Every adapter of the tenant.</param>
/// <param name="RelatedCkTypeIdsByTarget">
///     Per data policy target (key: <see cref="PipelineRoleGrantEvaluator.TypeKey" />) the keys of the type itself, all
///     its base types and all its derived types, read from the tenant's CK cache. A policy on a base type protects the
///     rows of every derived type, so two policies overlap when one target is in the other's set. A target without an
///     entry is a type the CK cache does not know: a role whose data reach includes it is refused (fail closed).
/// </param>
internal sealed record PipelineRoleGrantInputs(
    IReadOnlyList<PipelineRoleGrantInput> Grants,
    IReadOnlyDictionary<string, string> InstalledBlueprintsByName,
    IReadOnlyList<PipelineRoleGrantRoleInput> Roles,
    IReadOnlyDictionary<string, IReadOnlyCollection<string>> PermissionRtIdsByRoleRtId,
    IReadOnlyList<PipelineRoleGrantPolicyInput> Policies,
    IReadOnlyList<PipelineRoleGrantAdapterInput> Adapters,
    IReadOnlyDictionary<string, IReadOnlyCollection<string>> RelatedCkTypeIdsByTarget);

/// <summary>A role of a grant that is not materialised, with the reason code.</summary>
internal sealed record PipelineRoleGrantRoleRefusal(string RoleName, string Reason, string Message);

/// <summary>The verdict on one grant.</summary>
internal sealed record PipelineRoleGrantStatus(
    string RtId,
    string? WellKnownName,
    string? Blueprint,
    bool AllAdapters,
    bool Enabled,
    string State,
    string? IgnoredReason,
    IReadOnlyList<string> GrantedRoles,
    IReadOnlyList<PipelineRoleGrantRoleRefusal> RefusedRoles,
    IReadOnlyList<string> ReachedAdapterRtIds,
    IReadOnlyList<string> UnmatchedAdapterReferences);

/// <summary>
///     The result of one evaluation: per adapter the roles its own pipeline service account receives because of a grant,
///     the roles it may keep while the seed of their grant cannot be read, and the status of every grant.
///     <see cref="IsReadable" /> <c>false</c> means the grants themselves could not be read: the reconcile then changes no
///     role at all (nothing granted, nothing removed).
/// </summary>
internal sealed class PipelineRoleGrantPlan
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> None =
        new Dictionary<string, IReadOnlyList<string>>();

    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _rolesByAdapter;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _heldRolesByAdapter;

    private PipelineRoleGrantPlan(bool isReadable, string? failure, IReadOnlyList<PipelineRoleGrantStatus> grants,
        IReadOnlyDictionary<string, IReadOnlyList<string>> rolesByAdapter,
        IReadOnlyDictionary<string, IReadOnlyList<string>> heldRolesByAdapter)
    {
        IsReadable = isReadable;
        Failure = failure;
        Grants = grants;
        _rolesByAdapter = rolesByAdapter;
        _heldRolesByAdapter = heldRolesByAdapter;
    }

    /// <summary>A plan without any grant (tenant has none).</summary>
    public static PipelineRoleGrantPlan Empty { get; } = new(true, null, [], None, None);

    /// <summary>Whether the grants could be read and judged.</summary>
    public bool IsReadable { get; }

    /// <summary>Why the grants could not be judged; never holds a secret.</summary>
    public string? Failure { get; }

    /// <summary>The status of every grant entity of the tenant.</summary>
    public IReadOnlyList<PipelineRoleGrantStatus> Grants { get; }

    /// <summary>The roles the own account of the adapter receives because of active grants, sorted, distinct.</summary>
    public IReadOnlyList<string> RolesFor(string adapterRtId) =>
        _rolesByAdapter.TryGetValue(adapterRtId, out var roles) ? roles : [];

    /// <summary>
    ///     The own roles of its blueprint (rules 2 and 3) an enabled grant whose installed seed cannot be read this pass
    ///     names for the adapter. The
    ///     reconcile never adds one of them; it only keeps one the account already holds from a blueprint grant
    ///     (provenance), so a catalog outage neither grants nor revokes. A disabled, deleted or uninstalled grant holds
    ///     nothing: its revoke needs no seed.
    /// </summary>
    public IReadOnlyList<string> HeldRolesFor(string adapterRtId) =>
        _heldRolesByAdapter.TryGetValue(adapterRtId, out var roles) ? roles : [];

    /// <summary>A plan that could not be judged.</summary>
    public static PipelineRoleGrantPlan Unreadable(string failure) => new(false, failure, [], None, None);

    internal static PipelineRoleGrantPlan Create(IReadOnlyList<PipelineRoleGrantStatus> grants,
        IReadOnlyDictionary<string, IReadOnlyList<string>> rolesByAdapter,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? heldRolesByAdapter = null) =>
        new(true, null, grants, rolesByAdapter, heldRolesByAdapter ?? None);
}

/// <summary>
///     Decides which roles a blueprint's <c>PipelineRoleGrant</c> entities may materialise on which adapter accounts.
///     Pure: no I/O, every input is passed in, so every rule is unit tested. The rules (all must hold, checked on every
///     pass, not only at install):
///     <list type="number">
///         <item>The grant is enabled, carries a blueprint source, its blueprint is installed and is not a platform
///             (<c>System</c>, <c>System.*</c>) blueprint, and the entity equals what that blueprint's seed declares. A
///             disabled grant is judged without its seed (it grants nothing); an enabled grant whose seed cannot be read
///             grants nothing and only holds those of its roles that pass rules 2 and 3, where the accounts already have them from a
///             grant.</item>
///         <item>Each role name resolves to exactly one role entity (name and normalized name, without case) whose
///             normalized name is the upper-case form of its own name (identity resolves the name sent by normalized
///             name only); neither its name nor its well-known name is a platform role name, and its own blueprint
///             source names the same blueprint as the grant.</item>
///         <item>Every data policy bound to a data permission the role grants comes from the same blueprint, names at
///             least one target type, targets no type of a <c>System</c> or <c>System.*</c> model, every target is a type
///             the tenant's CK cache knows, and every policy of the tenant that targets one of those types, one of their
///             base types or one of their derived types comes from that blueprint too - the role opens only data that
///             only this blueprint protects.</item>
///         <item>The grant reaches adapters of this tenant only: all of them, or the listed ones by rtId or well-known
///             name; a reference that matches no adapter is reported.</item>
///     </list>
/// </summary>
internal static class PipelineRoleGrantEvaluator
{
    /// <summary>State of a grant whose roles are materialised.</summary>
    public const string ActiveState = "Active";

    /// <summary>State of a grant the tenant disabled.</summary>
    public const string DisabledState = "Disabled";

    /// <summary>State of a grant that is not trusted.</summary>
    public const string IgnoredState = "Ignored";

    /// <summary>
    ///     Built-in roles of the platform (the identity service's bootstrap seed) plus the administrator role. A grant can
    ///     never hand one of them out, whatever entity carries the name. Kept in sync with the bootstrap seed; the
    ///     own-blueprint rule below refuses them anyway, this list is the second wall.
    /// </summary>
    internal static readonly IReadOnlySet<string> PlatformRoleNames = new HashSet<string>(
    [
        "TenantAdmin", "TenantManagement", "UserManagement", "CommunicationManagement", "Development",
        "AdminPanelManagement", "BotManagement", "DashboardManagement", "DashboardViewer", "ReportingManagement",
        "ReportingViewer", "DataModelManagement", "StreamDataAdmin", "StreamDataWriter", "StreamDataReader",
        "SecretManagement", "FileManagement", "FileViewer", "AiBudgetAdmin", "ClientProvisioning",
        "WorkloadDeployment", "BlueprintManagement"
    ], StringComparer.OrdinalIgnoreCase);

    public static PipelineRoleGrantPlan Evaluate(PipelineRoleGrantInputs inputs)
    {
        var statuses = new List<PipelineRoleGrantStatus>();
        var rolesByAdapter = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var heldByAdapter = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        foreach (var grant in inputs.Grants.OrderBy(g => g.RtId, StringComparer.Ordinal))
        {
            var blueprintName = BlueprintName(grant.BlueprintSource);
            var ignored = SourceIgnoredReason(blueprintName, inputs.InstalledBlueprintsByName);
            if (ignored != null)
            {
                statuses.Add(new PipelineRoleGrantStatus(grant.RtId, grant.WellKnownName, grant.BlueprintSource,
                    grant.AllAdapters, grant.Enabled, IgnoredState, ignored, [], [], [], []));
                continue;
            }

            var (reached, unmatched) = ReachedAdapters(grant, inputs.Adapters);

            // A revoke never depends on the seed: a disabled grant grants nothing, whatever its seed says.
            if (!grant.Enabled)
            {
                statuses.Add(new PipelineRoleGrantStatus(grant.RtId, grant.WellKnownName, grant.BlueprintSource,
                    grant.AllAdapters, false, DisabledState, null, [], [], reached, unmatched));
                continue;
            }

            ignored = SeedIgnoredReason(grant.SeedMatch);
            if (ignored != null)
            {
                if (grant.SeedMatch == PipelineRoleGrantSeedMatch.SeedUnreadable)
                {
                    // Neither grant nor revoke on a catalog outage: the reconcile keeps these names only where the
                    // account already holds them from a blueprint grant. Only a role that passes every role rule of
                    // an active grant (own role of this grant's blueprint, no platform role, data reach) is held -
                    // the seed is not needed for that - so an unreadable grant can never keep another blueprint's
                    // role alive after its own grant was disabled or uninstalled.
                    var held = new List<string>();
                    foreach (var roleName in grant.RoleNames.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (JudgeRole(roleName, blueprintName!, inputs, out var canonicalName) == null)
                        {
                            held.Add(canonicalName);
                        }
                    }

                    foreach (var adapterRtId in reached)
                    {
                        AddAll(heldByAdapter, adapterRtId, held);
                    }
                }

                statuses.Add(new PipelineRoleGrantStatus(grant.RtId, grant.WellKnownName, grant.BlueprintSource,
                    grant.AllAdapters, true, IgnoredState, ignored, [], [], reached, unmatched));
                continue;
            }

            var granted = new List<string>();
            var refused = new List<PipelineRoleGrantRoleRefusal>();
            foreach (var roleName in grant.RoleNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var refusal = JudgeRole(roleName, blueprintName!, inputs, out var canonicalName);
                if (refusal != null)
                {
                    refused.Add(refusal);
                }
                else if (!granted.Contains(canonicalName, StringComparer.Ordinal))
                {
                    granted.Add(canonicalName);
                }
            }

            foreach (var adapterRtId in reached)
            {
                AddAll(rolesByAdapter, adapterRtId, granted);
            }

            statuses.Add(new PipelineRoleGrantStatus(grant.RtId, grant.WellKnownName, grant.BlueprintSource,
                grant.AllAdapters, true, ActiveState, null, granted, refused, reached, unmatched));
        }

        return PipelineRoleGrantPlan.Create(statuses, Freeze(rolesByAdapter), Freeze(heldByAdapter));
    }

    private static void AddAll(Dictionary<string, SortedSet<string>> byAdapter, string adapterRtId,
        IEnumerable<string> roles)
    {
        if (!byAdapter.TryGetValue(adapterRtId, out var set))
        {
            set = new SortedSet<string>(StringComparer.Ordinal);
            byAdapter[adapterRtId] = set;
        }

        set.UnionWith(roles);
    }

    private static Dictionary<string, IReadOnlyList<string>> Freeze(Dictionary<string, SortedSet<string>> byAdapter) =>
        byAdapter.ToDictionary(kvp => kvp.Key, kvp => (IReadOnlyList<string>)kvp.Value.ToList(), StringComparer.Ordinal);

    private static string? SourceIgnoredReason(string? blueprintName, IReadOnlyDictionary<string, string> installed)
    {
        if (blueprintName == null)
        {
            return "NoBlueprintSource";
        }

        if (IsPlatformModelOrBlueprint(blueprintName))
        {
            return "PlatformBlueprint";
        }

        return installed.ContainsKey(blueprintName) ? null : "BlueprintNotInstalled";
    }

    private static string? SeedIgnoredReason(PipelineRoleGrantSeedMatch seedMatch)
    {
        return seedMatch switch
        {
            PipelineRoleGrantSeedMatch.Matches => null,
            PipelineRoleGrantSeedMatch.NotInSeed => "NotInInstalledSeed",
            PipelineRoleGrantSeedMatch.DiffersFromSeed => "DiffersFromSeed",
            PipelineRoleGrantSeedMatch.SeedUnreadable => "SeedUnreadable",
            PipelineRoleGrantSeedMatch.AmbiguousSeed => "AmbiguousSeed",
            _ => "NotChecked"
        };
    }

    private static PipelineRoleGrantRoleRefusal? JudgeRole(string roleName, string blueprintName,
        PipelineRoleGrantInputs inputs, out string canonicalName)
    {
        var name = roleName.Trim();
        canonicalName = name;
        if (name.Length == 0)
        {
            return new PipelineRoleGrantRoleRefusal(roleName, "EmptyName", "The grant names an empty role.");
        }

        if (PlatformRoleNames.Contains(name))
        {
            return new PipelineRoleGrantRoleRefusal(name, "PlatformRole",
                $"'{name}' is a platform role; a blueprint grant can never hand it out.");
        }

        var key = Normalize(name);
        var matches = inputs.Roles
            .Where(r => Normalize(r.Name) == key || Normalize(r.NormalizedName) == key)
            .ToList();
        if (matches.Count == 0)
        {
            return new PipelineRoleGrantRoleRefusal(name, "RoleNotFound",
                $"No role '{name}' exists yet; the next reconcile tries again.");
        }

        if (matches.Count > 1)
        {
            return new PipelineRoleGrantRoleRefusal(name, "AmbiguousRole",
                $"{matches.Count} roles are named '{name}'; a grant needs exactly one.");
        }

        var role = matches[0];

        // Identity resolves the name the controller sends by NormalizedName only. The entity must therefore carry the
        // normalized form of its own name, or the name sent would reach another role than the one judged here (a role
        // named 'UserManagement' with the normalized name 'SHOPREADER' would otherwise be granted as 'UserManagement').
        if (string.IsNullOrWhiteSpace(role.Name) ||
            !string.Equals(role.NormalizedName, role.Name.ToUpperInvariant(), StringComparison.Ordinal))
        {
            return new PipelineRoleGrantRoleRefusal(name, "InconsistentRole",
                $"Role '{name}' has the name '{role.Name}' but the normalized name '{role.NormalizedName}'; identity " +
                "resolves roles by normalized name, so the grant cannot tell which role it would hand out.");
        }

        canonicalName = role.Name.Trim();
        if (PlatformRoleNames.Contains(role.Name.Trim()) ||
            (role.WellKnownName != null && PlatformRoleNames.Contains(role.WellKnownName)))
        {
            return new PipelineRoleGrantRoleRefusal(name, "PlatformRole",
                $"'{name}' is a platform role; a blueprint grant can never hand it out.");
        }

        var roleBlueprint = BlueprintName(role.BlueprintSource);
        if (!string.Equals(roleBlueprint, blueprintName, StringComparison.Ordinal))
        {
            return new PipelineRoleGrantRoleRefusal(name, "ForeignRole",
                $"Role '{name}' is not seeded by blueprint '{blueprintName}'" +
                (roleBlueprint == null ? "." : $" but by '{roleBlueprint}'."));
        }

        return JudgeDataReach(name, role, blueprintName, inputs);
    }

    private static PipelineRoleGrantRoleRefusal? JudgeDataReach(string name, PipelineRoleGrantRoleInput role,
        string blueprintName, PipelineRoleGrantInputs inputs)
    {
        if (!inputs.PermissionRtIdsByRoleRtId.TryGetValue(role.RtId, out var permissions) || permissions.Count == 0)
        {
            return null;
        }

        var permissionSet = new HashSet<string>(permissions, StringComparer.Ordinal);
        var reachedPolicies = inputs.Policies.Where(p => p.PermissionRtIds.Any(permissionSet.Contains)).ToList();
        foreach (var policy in reachedPolicies)
        {
            if (!string.Equals(BlueprintName(policy.BlueprintSource), blueprintName, StringComparison.Ordinal))
            {
                return new PipelineRoleGrantRoleRefusal(name, "ForeignPolicy",
                    $"Role '{name}' is bound to data policy {policy.RtId}, which blueprint '{blueprintName}' does not seed.");
            }

            if (policy.TargetCkTypeIds.Count == 0)
            {
                return new PipelineRoleGrantRoleRefusal(name, "PolicyWithoutTargets",
                    $"Role '{name}' is bound to data policy {policy.RtId}, which names no target type.");
            }

            foreach (var target in policy.TargetCkTypeIds)
            {
                if (IsPlatformModelOrBlueprint(ModelOf(target)))
                {
                    return new PipelineRoleGrantRoleRefusal(name, "PlatformData",
                        $"Role '{name}' opens platform data ({target}).");
                }

                var targetKey = TypeKey(target);
                if (!inputs.RelatedCkTypeIdsByTarget.TryGetValue(targetKey, out var related) || related.Count == 0)
                {
                    return new PipelineRoleGrantRoleRefusal(name, "UnknownDataType",
                        $"Role '{name}' opens {target}, a type the tenant's construction kit does not know; its " +
                        "base and derived types cannot be checked.");
                }

                var relatedKeys = new HashSet<string>(related, StringComparer.Ordinal) { targetKey };
                var foreign = inputs.Policies.FirstOrDefault(p =>
                    !string.Equals(BlueprintName(p.BlueprintSource), blueprintName, StringComparison.Ordinal) &&
                    p.TargetCkTypeIds.Any(t => relatedKeys.Contains(TypeKey(t))));
                if (foreign != null)
                {
                    return new PipelineRoleGrantRoleRefusal(name, "ForeignData",
                        $"Role '{name}' opens {target}, which data policy {foreign.RtId} of another source also " +
                        "protects (on the type itself, a base type or a derived type).");
                }
            }
        }

        return null;
    }

    private static (IReadOnlyList<string> Reached, IReadOnlyList<string> Unmatched) ReachedAdapters(
        PipelineRoleGrantInput grant, IReadOnlyList<PipelineRoleGrantAdapterInput> adapters)
    {
        if (grant.AllAdapters)
        {
            return (adapters.Select(a => a.RtId).OrderBy(id => id, StringComparer.Ordinal).ToList(), []);
        }

        var reached = new SortedSet<string>(StringComparer.Ordinal);
        var unmatched = new List<string>();
        foreach (var reference in grant.AdapterReferences.Select(r => r.Trim()).Where(r => r.Length > 0)
                     .Distinct(StringComparer.Ordinal))
        {
            var adapter = adapters.FirstOrDefault(a => string.Equals(a.RtId, reference, StringComparison.Ordinal)) ??
                          adapters.FirstOrDefault(a =>
                              string.Equals(a.WellKnownName, reference, StringComparison.Ordinal));
            if (adapter == null)
            {
                unmatched.Add(reference);
            }
            else
            {
                reached.Add(adapter.RtId);
            }
        }

        return (reached.ToList(), unmatched);
    }

    /// <summary>The blueprint name of an <c>rtBlueprintSource</c> (<c>Name-1.2.3</c> → <c>Name</c>), or <c>null</c>.</summary>
    internal static string? BlueprintName(string? blueprintSource)
    {
        if (string.IsNullOrWhiteSpace(blueprintSource))
        {
            return null;
        }

        var value = blueprintSource.Trim();
        var dash = value.LastIndexOf('-');
        if (dash <= 0)
        {
            return value;
        }

        var version = value[(dash + 1)..];
        return version.Length > 0 && char.IsDigit(version[0]) ? value[..dash] : value;
    }

    /// <summary>The model name of a CK type id (<c>Model-1.0.0/Type-1</c> or <c>Model/Type</c>).</summary>
    internal static string ModelOf(string ckTypeId)
    {
        var slash = ckTypeId.IndexOf('/');
        var model = slash < 0 ? ckTypeId : ckTypeId[..slash];
        return BlueprintName(model) ?? model;
    }

    /// <summary>
    ///     The comparison key of a CK type id: the model name without its version and the element in the platform's
    ///     canonical form (element version elided when 1), so <c>Shop-1.0.0/Order-1</c>, <c>Shop/Order-1</c> and
    ///     <c>Shop/Order</c> are one key. A value that is no CK type id is kept as written.
    /// </summary>
    internal static string TypeKey(string ckTypeId)
    {
        var value = ckTypeId.Trim();
        var slash = value.IndexOf('/');
        if (slash <= 0)
        {
            return value;
        }

        return RtDataPermissionCkTypeHelper.CanonicalCkTypeId($"{ModelOf(value)}{value[slash..]}");
    }

    /// <summary>Whether a model or blueprint name belongs to the platform (<c>System</c>, <c>System.*</c>).</summary>
    internal static bool IsPlatformModelOrBlueprint(string name) =>
        string.Equals(name, "System", StringComparison.Ordinal) ||
        name.StartsWith("System.", StringComparison.Ordinal);

    private static string Normalize(string? value) => value?.Trim().ToUpperInvariant() ?? string.Empty;
}
