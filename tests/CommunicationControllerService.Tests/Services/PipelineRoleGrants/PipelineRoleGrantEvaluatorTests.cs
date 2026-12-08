using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.PipelineRoleGrants;

/// <summary>
///     The rules of <see cref="PipelineRoleGrantEvaluator" />: which roles a blueprint's pipeline role grant may hand to
///     which adapter accounts. One test per abuse case of the invariant (own role decided by entity, platform roles never,
///     data reach stays in the blueprint, tenant adapters only, untrusted grants ignored), plus scope, disable and
///     idempotence.
/// </summary>
internal class PipelineRoleGrantEvaluatorTests
{
    private const string App = "Shop";
    private const string AppSource = "Shop-1.2.0";
    private const string OtherSource = "Accounting-3.0.2";
    private const string AdapterA = "6a0e00000000000000000a01";
    private const string AdapterB = "6a0e00000000000000000a02";
    private const string ShopRoleRtId = "6a0e00000000000000000r01";
    private const string ShopPermission = "6a0e00000000000000000p01";
    private const string ShopOrderType = "Shop-1.0.0/Order-1";

    private static PipelineRoleGrantInput Grant(string[] roles, bool allAdapters = false, string[]? adapters = null,
        string? source = AppSource, bool enabled = true,
        PipelineRoleGrantSeedMatch seed = PipelineRoleGrantSeedMatch.Matches, string rtId = "6a0e00000000000000000g01") =>
        new(rtId, "shop-pipeline-grant", source, roles, allAdapters, adapters ?? [], enabled, seed);

    private static PipelineRoleGrantRoleInput Role(string name, string? source = AppSource, string rtId = ShopRoleRtId,
        string? wellKnownName = null) =>
        new(rtId, name, name.ToUpperInvariant(), wellKnownName ?? name, source);

    private static PipelineRoleGrantInputs Inputs(IEnumerable<PipelineRoleGrantInput> grants,
        IEnumerable<PipelineRoleGrantRoleInput>? roles = null,
        IEnumerable<PipelineRoleGrantPolicyInput>? policies = null,
        Dictionary<string, IReadOnlyCollection<string>>? permissions = null,
        Dictionary<string, string>? installed = null,
        Dictionary<string, IReadOnlyCollection<string>>? relatedTypes = null)
    {
        var policyList =
            (policies ?? [new PipelineRoleGrantPolicyInput("pol-1", AppSource, [ShopOrderType], [ShopPermission])])
            .ToList();
        // Default CK cache: every target is a known type without base or derived types.
        relatedTypes ??= policyList.SelectMany(p => p.TargetCkTypeIds).Select(PipelineRoleGrantEvaluator.TypeKey)
            .Distinct().ToDictionary(k => k, k => (IReadOnlyCollection<string>)[k]);
        return new PipelineRoleGrantInputs(grants.ToList(),
            installed ?? new Dictionary<string, string> { [App] = AppSource, ["Accounting"] = OtherSource },
            (roles ?? [Role("ShopReader")]).ToList(),
            permissions ?? new Dictionary<string, IReadOnlyCollection<string>> { [ShopRoleRtId] = [ShopPermission] },
            policyList,
            [new PipelineRoleGrantAdapterInput(AdapterA, "mesh-adapter"), new PipelineRoleGrantAdapterInput(AdapterB, null)],
            relatedTypes);
    }

    // ---------------------------------------------------------------- scope

    [Test]
    public async Task AllAdapters_OwnRole_ReachesEveryAdapterOfTheTenant()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEquivalentTo(["ShopReader"]);
        await Assert.That(plan.RolesFor(AdapterB)).IsEquivalentTo(["ShopReader"]);
        await Assert.That(plan.Grants.Single().State).IsEqualTo(PipelineRoleGrantEvaluator.ActiveState);
    }

    [Test]
    public async Task ListedAdapters_ByRtIdOrWellKnownName_ReachOnlyThose()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], adapters: ["mesh-adapter"])]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEquivalentTo(["ShopReader"]);
        await Assert.That(plan.RolesFor(AdapterB)).IsEmpty();
    }

    [Test]
    public async Task A8_ListedAdapterOfAnotherTenantOrUnknown_IsReportedAndReachesNothing()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"],
            adapters: ["6a0e00000000000000000f99", "no-such-adapter"])]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.RolesFor(AdapterB)).IsEmpty();
        await Assert.That(plan.Grants.Single().UnmatchedAdapterReferences)
            .IsEquivalentTo(["6a0e00000000000000000f99", "no-such-adapter"]);
    }

    [Test]
    public async Task TwoGrantsOfTheBlueprint_SameRole_AreUnitedOnce()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([
            Grant(["ShopReader"], allAdapters: true, rtId: "g1"),
            Grant(["shopreader"], adapters: [AdapterA], rtId: "g2")
        ]));

        // Both resolve to the same role entity: its own name is sent once.
        await Assert.That(plan.RolesFor(AdapterA)).IsEquivalentTo(["ShopReader"]);
        await Assert.That(plan.RolesFor(AdapterB)).IsEquivalentTo(["ShopReader"]);
    }

    // ---------------------------------------------------------------- revoke

    [Test]
    public async Task DisabledGrant_GrantsNothing_ButStillReportsItsReach()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true, enabled: false)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        var status = plan.Grants.Single();
        await Assert.That(status.State).IsEqualTo(PipelineRoleGrantEvaluator.DisabledState);
        await Assert.That(status.ReachedAdapterRtIds.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Evaluate_IsDeterministic_SameInputsSamePlan()
    {
        var inputs = Inputs([Grant(["ShopReader"], allAdapters: true)]);

        var first = PipelineRoleGrantEvaluator.Evaluate(inputs);
        var second = PipelineRoleGrantEvaluator.Evaluate(inputs);

        await Assert.That(second.RolesFor(AdapterA)).IsEquivalentTo(first.RolesFor(AdapterA));
    }

    // ---------------------------------------------------------------- abuse cases: roles

    [Test]
    [Arguments("TenantAdmin")]
    [Arguments("UserManagement")]
    [Arguments("BlueprintManagement")]
    [Arguments("communicationmanagement")]
    public async Task A1_PlatformRoleNames_AreNeverGranted(string platformRole)
    {
        // Even when the blueprint seeds a role entity of that name itself.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant([platformRole], allAdapters: true)],
            roles: [Role(platformRole)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("PlatformRole");
    }

    [Test]
    public async Task A1_RoleEntityWithAPlatformWellKnownName_IsRefusedWhateverItsName()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopAdmin"], allAdapters: true)],
            roles: [Role("ShopAdmin", wellKnownName: "UserManagement")]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("PlatformRole");
    }

    [Test]
    public async Task A2_RoleOfAnotherBlueprint_IsRefused()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["AccountingManagement"], allAdapters: true)],
            roles: [Role("AccountingManagement", source: OtherSource)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignRole");
    }

    [Test]
    public async Task A2_RoleOfTheIdentityBootstrap_IsRefused()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["Operators"], allAdapters: true)],
            roles: [Role("Operators", source: "System.Identity.Bootstrap-1.14.0")]));

        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignRole");
    }

    [Test]
    public async Task A3_LookAlikeRoleNames_AreAmbiguousAndRefused()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            roles: [Role("ShopReader"), Role("shopreader ", source: OtherSource, rtId: "r2")]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("AmbiguousRole");
    }

    [Test]
    public async Task A3_PlatformRoleNameBehindAnOwnNormalizedName_IsRefused()
    {
        // The grant names 'ShopReader'; the matching entity is called 'UserManagement' but carries the normalized
        // name 'SHOPREADER'. Sending its name would make identity (lookup by normalized name) grant UserManagement.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            roles: [new PipelineRoleGrantRoleInput(ShopRoleRtId, "UserManagement", "SHOPREADER", null, AppSource)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("InconsistentRole");
    }

    [Test]
    public async Task A3_OwnNameBehindAPlatformNormalizedName_IsRefused()
    {
        // The other direction: name 'ShopReader', normalized name 'USERMANAGEMENT'.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            roles: [new PipelineRoleGrantRoleInput(ShopRoleRtId, "ShopReader", "USERMANAGEMENT", null, AppSource)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("InconsistentRole");
    }

    [Test]
    public async Task A3_RoleWithoutNormalizedName_IsRefused()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            roles: [new PipelineRoleGrantRoleInput(ShopRoleRtId, "ShopReader", null, null, AppSource)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("InconsistentRole");
    }

    [Test]
    public async Task RoleNotSeededYet_IsReportedAndRetriedByTheNextPass()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)], roles: []));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("RoleNotFound");
    }

    // ---------------------------------------------------------------- abuse cases: untrusted grants

    [Test]
    public async Task A4_GrantWithoutBlueprintSource_IsIgnored()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true, source: null,
            seed: PipelineRoleGrantSeedMatch.NotChecked)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo("NoBlueprintSource");
    }

    [Test]
    public async Task A4_GrantOfABlueprintThatIsNotInstalled_IsIgnored()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            installed: new Dictionary<string, string> { ["Accounting"] = OtherSource }));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo("BlueprintNotInstalled");
    }

    [Test]
    [Arguments("System.Identity.Bootstrap-1.14.0")]
    [Arguments("System.Communication.Defaults-1.0.0")]
    public async Task A5_GrantOfAPlatformBlueprint_IsIgnored(string source)
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true, source: source)],
            roles: [Role("ShopReader", source: source)],
            installed: new Dictionary<string, string> { [PipelineRoleGrantEvaluator.BlueprintName(source)!] = source }));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo("PlatformBlueprint");
    }

    [Test]
    [Arguments(PipelineRoleGrantSeedMatch.NotInSeed, "NotInInstalledSeed")]
    [Arguments(PipelineRoleGrantSeedMatch.DiffersFromSeed, "DiffersFromSeed")]
    [Arguments(PipelineRoleGrantSeedMatch.SeedUnreadable, "SeedUnreadable")]
    [Arguments(PipelineRoleGrantSeedMatch.AmbiguousSeed, "AmbiguousSeed")]
    public async Task A13_GrantThatIsNotTheInstalledSeed_IsIgnored(PipelineRoleGrantSeedMatch seed, string reason)
    {
        // A forged or widened grant (written over GraphQL or ImportRt with a copied blueprint source).
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true, seed: seed)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo(reason);
    }

    [Test]
    [Arguments(PipelineRoleGrantSeedMatch.NotChecked)]
    [Arguments(PipelineRoleGrantSeedMatch.SeedUnreadable)]
    [Arguments(PipelineRoleGrantSeedMatch.DiffersFromSeed)]
    public async Task DisabledGrant_IsDisabledWhateverItsSeed_AndHoldsNothing(PipelineRoleGrantSeedMatch seed)
    {
        // A revoke never depends on the seed: the reconcile removes the role from the provenance alone.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true, enabled: false,
            seed: seed)]));

        using var _ = Assert.Multiple();
        await Assert.That(plan.Grants.Single().State).IsEqualTo(PipelineRoleGrantEvaluator.DisabledState);
        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.HeldRolesFor(AdapterA)).IsEmpty();
    }

    [Test]
    public async Task EnabledGrantWithUnreadableSeed_GrantsNothing_AndHoldsItsRolesForTheReachedAdapters()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], adapters: ["mesh-adapter"],
            seed: PipelineRoleGrantSeedMatch.SeedUnreadable)]));

        using var _ = Assert.Multiple();
        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.HeldRolesFor(AdapterA)).IsEquivalentTo(["ShopReader"]);
        await Assert.That(plan.HeldRolesFor(AdapterB)).IsEmpty();
    }

    [Test]
    public async Task EnabledGrantWithUnreadableSeed_HoldsOnlyItsOwnBlueprintsRoles()
    {
        // The unreadable grant names a role of another blueprint and a platform role: neither is held.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs(
            [Grant(["AccountingReader", "TenantAdmin"], allAdapters: true, seed: PipelineRoleGrantSeedMatch.SeedUnreadable)],
            roles: [Role("AccountingReader", source: OtherSource, rtId: "r-acc")]));

        await Assert.That(plan.HeldRolesFor(AdapterA)).IsEmpty();
    }

    // ---------------------------------------------------------------- abuse cases: data reach

    [Test]
    public async Task A6_OwnRoleBoundToDataAnotherBlueprintProtects_IsRefused()
    {
        // The blueprint seeds its own role and policy, but the policy targets the accounting app's transactions.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            policies:
            [
                new PipelineRoleGrantPolicyInput("pol-1", AppSource, ["Accounting-1.0.0/BankTransaction-1"], [ShopPermission]),
                new PipelineRoleGrantPolicyInput("pol-acc", OtherSource, ["Accounting-1.0.0/BankTransaction-1"], ["p-acc"])
            ]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignData");
    }

    [Test]
    public async Task A6_ForeignPolicyOnABaseTypeOfTheTarget_IsRefused()
    {
        // The shop's policy opens Shop/Order; the accounting app protects Shop/Document, the base type of Order. A
        // policy on a base type protects every derived row, so the shop role would open the accounting app's data.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            policies:
            [
                new PipelineRoleGrantPolicyInput("pol-1", AppSource, [ShopOrderType], [ShopPermission]),
                new PipelineRoleGrantPolicyInput("pol-acc", OtherSource, ["Shop/Document"], ["p-acc"])
            ],
            relatedTypes: new Dictionary<string, IReadOnlyCollection<string>>
            {
                ["Shop/Order"] = ["Shop/Order", "Shop/Document"],
                ["Shop/Document"] = ["Shop/Document", "Shop/Order"]
            }));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignData");
    }

    [Test]
    public async Task A6_ForeignPolicyOnADerivedTypeOfTheTarget_IsRefused()
    {
        // The shop's policy opens Shop/Order; the accounting app protects Accounting/InvoicedOrder, derived from Order.
        // Read on Order reaches the InvoicedOrder rows, which the accounting app protects.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            policies:
            [
                new PipelineRoleGrantPolicyInput("pol-1", AppSource, [ShopOrderType], [ShopPermission]),
                new PipelineRoleGrantPolicyInput("pol-acc", OtherSource, ["Accounting-1.0.0/InvoicedOrder-1"], ["p-acc"])
            ],
            relatedTypes: new Dictionary<string, IReadOnlyCollection<string>>
            {
                ["Shop/Order"] = ["Shop/Order", "Accounting/InvoicedOrder"],
                ["Accounting/InvoicedOrder"] = ["Accounting/InvoicedOrder", "Shop/Order"]
            }));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignData");
    }

    [Test]
    public async Task A6_ForeignPolicyOnAnUnrelatedType_DoesNotBlockTheRole()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            policies:
            [
                new PipelineRoleGrantPolicyInput("pol-1", AppSource, [ShopOrderType], [ShopPermission]),
                new PipelineRoleGrantPolicyInput("pol-acc", OtherSource, ["Accounting/BankTransaction"], ["p-acc"])
            ]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEquivalentTo(["ShopReader"]);
    }

    [Test]
    public async Task A6_SameTypeWrittenInAnotherVersionForm_IsStillForeignData()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            policies:
            [
                new PipelineRoleGrantPolicyInput("pol-1", AppSource, ["Shop-1.0.0/Order-1"], [ShopPermission]),
                new PipelineRoleGrantPolicyInput("pol-acc", OtherSource, ["Shop/Order"], ["p-acc"])
            ]));

        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignData");
    }

    [Test]
    public async Task A6_TargetTheConstructionKitDoesNotKnow_IsRefused()
    {
        // Without the type in the CK cache its base and derived types cannot be checked: fail closed.
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            relatedTypes: new Dictionary<string, IReadOnlyCollection<string>>()));

        await Assert.That(plan.RolesFor(AdapterA)).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("UnknownDataType");
    }

    [Test]
    [Arguments("Shop-1.0.0/Order-1", "Shop/Order")]
    [Arguments("Shop/Order", "Shop/Order")]
    [Arguments("Shop-1.0.0/Order-2", "Shop/Order-2")]
    [Arguments("My.App-10.1.0/Thing", "My.App/Thing")]
    public async Task TypeKey_IgnoresTheModelVersionAndElementVersionOne(string ckTypeId, string expected)
    {
        await Assert.That(PipelineRoleGrantEvaluator.TypeKey(ckTypeId)).IsEqualTo(expected);
    }

    [Test]
    public async Task A6_OwnRoleBoundToAPolicyOfAnotherBlueprint_IsRefused()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            policies: [new PipelineRoleGrantPolicyInput("pol-acc", OtherSource, [ShopOrderType], [ShopPermission])]));

        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignPolicy");
    }

    [Test]
    [Arguments("System.Identity-2.14.0/User-1")]
    [Arguments("System/Entity")]
    public async Task A7_OwnRoleOpeningPlatformData_IsRefused(string target)
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            policies: [new PipelineRoleGrantPolicyInput("pol-1", AppSource, [target], [ShopPermission])]));

        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("PlatformData");
    }

    [Test]
    public async Task A7_OwnRoleBoundToAPolicyWithoutTargets_IsRefused()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            policies: [new PipelineRoleGrantPolicyInput("pol-1", AppSource, [], [ShopPermission])]));

        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("PolicyWithoutTargets");
    }

    [Test]
    public async Task OwnRoleWithoutDataPermissions_IsGranted()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader"], allAdapters: true)],
            permissions: new Dictionary<string, IReadOnlyCollection<string>>()));

        await Assert.That(plan.RolesFor(AdapterA)).IsEquivalentTo(["ShopReader"]);
    }

    [Test]
    public async Task OneRefusedRole_DoesNotBlockTheOtherRolesOfTheGrant()
    {
        var plan = PipelineRoleGrantEvaluator.Evaluate(Inputs([Grant(["ShopReader", "TenantAdmin"], allAdapters: true)]));

        await Assert.That(plan.RolesFor(AdapterA)).IsEquivalentTo(["ShopReader"]);
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().RoleName).IsEqualTo("TenantAdmin");
    }

    // ---------------------------------------------------------------- helpers

    [Test]
    [Arguments("Shop-1.2.0", "Shop")]
    [Arguments("My.App-10.0.1", "My.App")]
    [Arguments("Shop", "Shop")]
    [Arguments("Shop-Base-1.0.0", "Shop-Base")]
    public async Task BlueprintName_StripsTheVersion(string source, string expected)
    {
        await Assert.That(PipelineRoleGrantEvaluator.BlueprintName(source)).IsEqualTo(expected);
    }
}
