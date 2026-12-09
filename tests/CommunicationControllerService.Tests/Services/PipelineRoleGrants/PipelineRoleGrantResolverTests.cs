using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.PipelineRoleGrants;

/// <summary>
///     AB#6550: <see cref="PipelineRoleGrantResolver" /> reads the grants and judges each against the seed of its
///     installed blueprint (abuse case A13: a grant counts only when it equals what the installed seed declares), and
///     fails closed (A10) when anything it needs cannot be read.
/// </summary>
internal class PipelineRoleGrantResolverTests
{
    private const string TenantId = "tenantId";
    private const string RoleName = "ShopReader";

    private static readonly OctoObjectId GrantRtId = OctoObjectId.GenerateNewId();
    private static readonly OctoObjectId AdapterRtId = OctoObjectId.GenerateNewId();
    private static readonly BlueprintId Installed = new("Shop", "1.0.0");

    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly ITenantBlueprintInstallations _installations = Substitute.For<ITenantBlueprintInstallations>();
    private readonly IBlueprintService _blueprintService = Substitute.For<IBlueprintService>();
    private readonly ICkCacheService _ckCache = Substitute.For<ICkCacheService>();
    private readonly PipelineRoleGrantResolver _sut;

    public PipelineRoleGrantResolverTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_installations);
        services.AddSingleton(_blueprintService);
        _sut = new PipelineRoleGrantResolver(_repository,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _ckCache);

        _installations.GetInstalledAsync(TenantId, Arg.Any<CancellationToken>()).Returns(
        [
            new BlueprintInstallation
            {
                BlueprintId = Installed, InstalledAt = DateTime.UtcNow, LastUpdatedAt = DateTime.UtcNow
            }
        ]);

        var role = new RtEntity { RtId = OctoObjectId.GenerateNewId(), RtWellKnownName = RoleName };
        role.SetAttributeValue("Name", AttributeValueTypesDto.String, RoleName);
        role.SetAttributeValue("NormalizedName", AttributeValueTypesDto.String, RoleName.ToUpperInvariant());
        role.SetAttributeValue(PipelineRoleGrantResolver.BlueprintSourceAttribute, AttributeValueTypesDto.String,
            Installed.FullName);
        _repository.GetRolesAsync(TenantId).Returns([role]);
        _repository.GetDataPoliciesAsync(TenantId).Returns([]);
        _repository.GetDataPermissionsForPoliciesAsync(TenantId, Arg.Any<IReadOnlyCollection<OctoObjectId>>())
            .Returns(new Dictionary<OctoObjectId, IReadOnlyList<RtEntity>>());
        _repository.GetGrantingRolesForDataPermissionsAsync(TenantId, Arg.Any<IReadOnlyCollection<OctoObjectId>>())
            .Returns(new Dictionary<OctoObjectId, IReadOnlyList<RtEntity>>());
        _repository.GetAdaptersAsync(TenantId).Returns([new RtAdapter { RtId = AdapterRtId, Name = "mesh-adapter" }]);
    }

    private static RtPipelineRoleGrant TenantGrant(string[] roles, bool enabled = true)
    {
        var grant = new RtPipelineRoleGrant
        {
            RtId = GrantRtId,
            RtWellKnownName = "shop-grant",
            GrantedRoleNames = new AttributeStringValueList(roles.ToList()),
            AdapterReferences = new AttributeStringValueList([AdapterRtId.ToString()]),
            Enabled = enabled
        };
        grant.SetAttributeValue(PipelineRoleGrantResolver.BlueprintSourceAttribute, AttributeValueTypesDto.String,
            Installed.FullName);
        return grant;
    }

    private static RtEntityTcDto SeedGrant(string[] roles, object? scope = null)
    {
        var entity = new RtEntityTcDto
        {
            RtId = GrantRtId,
            RtWellKnownName = "shop-grant",
            CkTypeId = new RtCkId<CkTypeId>("System.Communication-4.27.0/PipelineRoleGrant-1")
        };
        entity.Attributes.Add(new RtAttributeTcDto
            { Id = new RtCkId<CkAttributeId>("System.Communication/GrantedRoleNames"), Value = roles.ToList() });
        entity.Attributes.Add(new RtAttributeTcDto
        {
            Id = new RtCkId<CkAttributeId>("System.Communication/AdapterReferences"),
            Value = new List<object> { AdapterRtId.ToString() }
        });
        if (scope != null)
        {
            entity.Attributes.Add(new RtAttributeTcDto
                { Id = new RtCkId<CkAttributeId>("System.Communication/GrantScope"), Value = scope });
        }

        return entity;
    }

    private void ArrangeSeed(params RtEntityTcDto[] seed)
    {
        _blueprintService.ReadSeedEntitiesAsync(TenantId, Installed, Arg.Any<CancellationToken>())
            .Returns(seed.ToList());
    }

    [Test]
    public async Task TenantWithoutGrants_IsEmpty_AndReadsNothingElse()
    {
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([]);

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.IsReadable).IsTrue();
        await Assert.That(plan.Grants).IsEmpty();
        await _repository.DidNotReceiveWithAnyArgs().GetRolesAsync(default!);
        await _blueprintService.DidNotReceiveWithAnyArgs().ReadSeedEntitiesAsync(default!, default!, default);
    }

    [Test]
    public async Task GrantEqualToTheInstalledSeed_IsActive()
    {
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName])]);
        ArrangeSeed(SeedGrant([RoleName]));

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.Grants.Single().State).IsEqualTo(PipelineRoleGrantEvaluator.ActiveState);
        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEquivalentTo([RoleName]);
    }

    [Test]
    public async Task A13_TenantSideWidenedRoleList_IsIgnoredAsDiffersFromSeed()
    {
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName, "ShopWriter"])]);
        ArrangeSeed(SeedGrant([RoleName]));

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo("DiffersFromSeed");
        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEmpty();
    }

    [Test]
    public async Task A13_TenantSideScopeWidenedToAllAdapters_IsIgnored()
    {
        var grant = TenantGrant([RoleName]);
        grant.GrantScope = RtPipelineRoleGrantScopeEnum.AllAdapters;
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([grant]);
        ArrangeSeed(SeedGrant([RoleName], scope: "ListedAdapters"));

        var plan = await _sut.ResolveAsync(TenantId);

        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo("DiffersFromSeed");
    }

    [Test]
    public async Task A13_HandMadeGrantStampedWithTheBlueprintName_IsIgnoredAsNotInSeed()
    {
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName])]);
        ArrangeSeed();

        var plan = await _sut.ResolveAsync(TenantId);

        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo("NotInInstalledSeed");
    }

    [Test]
    public async Task A13_SeedThatSetsAGrantAttributeTwice_IsIgnoredAsAmbiguousSeed()
    {
        // One GrantScope says ListedAdapters, a second one (another version of the same attribute) says AllAdapters.
        // Which one the import kept is not defined, so the grant is never trusted.
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName])]);
        var seed = SeedGrant([RoleName], scope: "ListedAdapters");
        seed.Attributes.Add(new RtAttributeTcDto
            { Id = new RtCkId<CkAttributeId>("System.Communication-4.27.0/GrantScope"), Value = "AllAdapters" });
        ArrangeSeed(seed);

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo("AmbiguousSeed");
        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEmpty();
    }

    [Test]
    public async Task SeedWithVersionedAttributeIds_MatchesTheTenantGrant()
    {
        // The guard and this comparison read the same ids (BlueprintSeedElementIds): a versioned id is the same attribute.
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName])]);
        var seed = SeedGrant([RoleName]);
        var roles = seed.Attributes.Single(a => a.Id.ToString().EndsWith("GrantedRoleNames", StringComparison.Ordinal));
        roles.Id = new RtCkId<CkAttributeId>("System.Communication-4.27.0/GrantedRoleNames");
        ArrangeSeed(seed);

        var plan = await _sut.ResolveAsync(TenantId);

        await Assert.That(plan.Grants.Single().State).IsEqualTo(PipelineRoleGrantEvaluator.ActiveState);
    }

    [Test]
    public async Task DisabledGrant_MatchesTheSeed_ButGrantsNothing()
    {
        // Enabled is tenant-owned: a revoke is not a difference to the seed.
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName], enabled: false)]);
        ArrangeSeed(SeedGrant([RoleName]));

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.Grants.Single().State).IsEqualTo(PipelineRoleGrantEvaluator.DisabledState);
        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEmpty();
    }

    [Test]
    public async Task UnreadableSeed_EnabledGrant_GrantsNothingAndOnlyHoldsItsRoles()
    {
        // A catalog outage: the grant is judged SeedUnreadable, grants nothing, and names the roles the reconcile may
        // keep where the account already holds them. The plan stays readable, so other grants and revokes still work.
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName])]);
        _blueprintService.ReadSeedEntitiesAsync(TenantId, Installed, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<RtEntityTcDto>?)null);

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.IsReadable).IsTrue();
        await Assert.That(plan.Grants.Single().IgnoredReason).IsEqualTo("SeedUnreadable");
        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEmpty();
        await Assert.That(plan.HeldRolesFor(AdapterRtId.ToString())).IsEquivalentTo([RoleName]);
    }

    [Test]
    public async Task DisabledGrant_IsJudgedWithoutReadingItsSeed()
    {
        // A revoke must never wait for the catalog: the seed of a disabled grant is not read at all.
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName], enabled: false)]);
        _blueprintService.ReadSeedEntitiesAsync(TenantId, Installed, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<RtEntityTcDto>?)null);

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.IsReadable).IsTrue();
        await Assert.That(plan.Grants.Single().State).IsEqualTo(PipelineRoleGrantEvaluator.DisabledState);
        await Assert.That(plan.HeldRolesFor(AdapterRtId.ToString())).IsEmpty();
        await _blueprintService.DidNotReceiveWithAnyArgs().ReadSeedEntitiesAsync(default!, default!, default);
    }

    [Test]
    public async Task A10_FailingRoleRead_MakesThePlanUnreadable()
    {
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName])]);
        ArrangeSeed(SeedGrant([RoleName]));
        _repository.GetRolesAsync(TenantId).ThrowsAsync(new InvalidOperationException("database down"));

        var plan = await _sut.ResolveAsync(TenantId);

        await Assert.That(plan.IsReadable).IsFalse();
    }

    // ---------------------------------------------------------------- A6 through the CK cache

    private static CkTypeGraph TypeGraph(string ckTypeId, string? baseTypeId = null, params string[] derivedTypeIds)
    {
        var id = new CkId<CkTypeId>(ckTypeId);
        var baseId = baseTypeId == null ? null : new CkId<CkTypeId>(baseTypeId);
        return new CkTypeGraph(id, false, false, false,
            baseId == null ? [] : [new CkGraphTypeInheritance(id, baseId, 1)],
            baseId, null,
            derivedTypeIds.Select(d => new CkGraphTypeInheritance(new CkId<CkTypeId>(d), id, 1)).ToList(),
            [], new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(), [],
            new CkGraphDirectedAssociations([]), string.Empty, false);
    }

    private void ArrangeCkType(string rtCkTypeId, CkTypeGraph graph)
    {
        _ckCache.TryGetRtCkType(TenantId, new RtCkId<CkTypeId>(rtCkTypeId), out Arg.Any<CkTypeGraph?>())
            .Returns(call =>
            {
                call[2] = graph;
                return true;
            });
    }

    /// <summary>
    ///     The shop's own policy opens Shop/Order through the granted role; <paramref name="foreignTarget" /> is protected
    ///     by a policy of another blueprint.
    /// </summary>
    private void ArrangeDataReach(string foreignTarget)
    {
        var role = new RtEntity { RtId = OctoObjectId.GenerateNewId(), RtWellKnownName = RoleName };
        role.SetAttributeValue("Name", AttributeValueTypesDto.String, RoleName);
        role.SetAttributeValue("NormalizedName", AttributeValueTypesDto.String, RoleName.ToUpperInvariant());
        role.SetAttributeValue(PipelineRoleGrantResolver.BlueprintSourceAttribute, AttributeValueTypesDto.String,
            Installed.FullName);
        _repository.GetRolesAsync(TenantId).Returns([role]);

        var ownPolicy = Policy(Installed.FullName, "Shop-1.0.0/Order-1");
        var foreignPolicy = Policy("Accounting-3.0.0", foreignTarget);
        var ownPermission = new RtEntity { RtId = OctoObjectId.GenerateNewId() };
        var foreignPermission = new RtEntity { RtId = OctoObjectId.GenerateNewId() };
        _repository.GetDataPoliciesAsync(TenantId).Returns([ownPolicy, foreignPolicy]);
        _repository.GetDataPermissionsForPoliciesAsync(TenantId, Arg.Any<IReadOnlyCollection<OctoObjectId>>())
            .Returns(new Dictionary<OctoObjectId, IReadOnlyList<RtEntity>>
            {
                [ownPolicy.RtId] = [ownPermission], [foreignPolicy.RtId] = [foreignPermission]
            });
        _repository.GetGrantingRolesForDataPermissionsAsync(TenantId, Arg.Any<IReadOnlyCollection<OctoObjectId>>())
            .Returns(new Dictionary<OctoObjectId, IReadOnlyList<RtEntity>> { [ownPermission.RtId] = [role] });

        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName])]);
        ArrangeSeed(SeedGrant([RoleName]));
    }

    private static RtEntity Policy(string source, string target)
    {
        var policy = new RtEntity { RtId = OctoObjectId.GenerateNewId() };
        policy.SetAttributeValue(PipelineRoleGrantResolver.BlueprintSourceAttribute, AttributeValueTypesDto.String,
            source);
        policy.SetAttributeValue("TargetCkTypeIds", AttributeValueTypesDto.StringArray, new List<string> { target });
        return policy;
    }

    [Test]
    public async Task A6_ForeignPolicyOnABaseType_IsRefusedThroughTheCkCache()
    {
        // Shop/Order derives from Basic/Document; the accounting app protects Basic/Document (and so every Order row).
        ArrangeDataReach("Basic-2.0.0/Document-1");
        ArrangeCkType("Shop/Order", TypeGraph("Shop-1.0.0/Order-1", "Basic-2.0.0/Document-1"));
        ArrangeCkType("Basic/Document", TypeGraph("Basic-2.0.0/Document-1", null, "Shop-1.0.0/Order-1"));

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignData");
    }

    [Test]
    public async Task A6_ForeignPolicyOnADerivedType_IsRefusedThroughTheCkCache()
    {
        // Accounting/InvoicedOrder derives from Shop/Order; read on Order reaches the rows the accounting app protects.
        ArrangeDataReach("Accounting-3.0.0/InvoicedOrder-1");
        ArrangeCkType("Shop/Order", TypeGraph("Shop-1.0.0/Order-1", null, "Accounting-3.0.0/InvoicedOrder-1"));
        ArrangeCkType("Accounting/InvoicedOrder",
            TypeGraph("Accounting-3.0.0/InvoicedOrder-1", "Shop-1.0.0/Order-1"));

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("ForeignData");
    }

    [Test]
    public async Task A6_ForeignPolicyOnAnUnrelatedType_LeavesTheGrantActive()
    {
        ArrangeDataReach("Accounting-3.0.0/BankTransaction-1");
        ArrangeCkType("Shop/Order", TypeGraph("Shop-1.0.0/Order-1"));
        ArrangeCkType("Accounting/BankTransaction", TypeGraph("Accounting-3.0.0/BankTransaction-1"));

        var plan = await _sut.ResolveAsync(TenantId);

        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEquivalentTo([RoleName]);
    }

    [Test]
    public async Task A6_TargetUnknownToTheCkCache_IsRefused()
    {
        // No CK type arranged: the cache does not know Shop/Order, so its base and derived types cannot be checked.
        ArrangeDataReach("Accounting-3.0.0/BankTransaction-1");

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.RolesFor(AdapterRtId.ToString())).IsEmpty();
        await Assert.That(plan.Grants.Single().RefusedRoles.Single().Reason).IsEqualTo("UnknownDataType");
    }

    [Test]
    [Arguments(null, false)]
    [Arguments("ListedAdapters", false)]
    [Arguments("0", false)]
    [Arguments(0L, false)]
    [Arguments("AllAdapters", true)]
    [Arguments(1L, true)]
    [Arguments("something-else", true)]
    public async Task ScopeValues_AnythingButListedAdaptersCountsAsAllAdapters(object? value, bool expected)
    {
        await Assert.That(PipelineRoleGrantResolver.IsAllAdapters(value)).IsEqualTo(expected);
    }
}
