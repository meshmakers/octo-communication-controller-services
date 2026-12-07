using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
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
    private readonly PipelineRoleGrantResolver _sut;

    public PipelineRoleGrantResolverTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_installations);
        services.AddSingleton(_blueprintService);
        _sut = new PipelineRoleGrantResolver(_repository,
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());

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
    public async Task A10_UnreadableSeed_MakesThePlanUnreadable()
    {
        _repository.GetPipelineRoleGrantsAsync(TenantId).Returns([TenantGrant([RoleName])]);
        _blueprintService.ReadSeedEntitiesAsync(TenantId, Installed, Arg.Any<CancellationToken>())
            .Returns((IReadOnlyList<RtEntityTcDto>?)null);

        var plan = await _sut.ResolveAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(plan.IsReadable).IsFalse();
        await Assert.That(plan.Failure!).Contains(Installed.FullName);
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
