using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Options;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.PipelineRoleGrants;

/// <summary>
///     AB#6550: <c>GET serviceAccount/roleGrants</c> - per adapter the account mode decides whether the granted roles
///     apply (declarative, not yet provisioned) or are listed as skipped (legacy, foreign identity, A9/A11), and the
///     pipelines running as the account are named.
/// </summary>
internal class PipelineRoleGrantReportServiceTests
{
    private const string TenantId = "tenantId";
    private const string ShopRole = "ShopReader";

    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly IPipelineServiceAccountResolver _accounts = Substitute.For<IPipelineServiceAccountResolver>();
    private readonly IPipelineRoleGrantResolver _grants = Substitute.For<IPipelineRoleGrantResolver>();

    private PipelineRoleGrantReportService CreateSut() =>
        new(_grants, _repository, _accounts,
            Options.Create(new CommunicationControllerOptions { AuthorityUrl = "https://identity.example.com" }));

    private static PipelineRoleGrantPlan PlanFor(params RtAdapter[] adapters) =>
        PipelineRoleGrantEvaluator.Evaluate(new PipelineRoleGrantInputs(
            [
                new PipelineRoleGrantInput("6a0e00000000000000000b01", "shop-grant", "Shop-1.0.0", [ShopRole], true, [],
                    true, PipelineRoleGrantSeedMatch.Matches)
            ],
            new Dictionary<string, string> { ["Shop"] = "Shop-1.0.0" },
            [new PipelineRoleGrantRoleInput("6a0e00000000000000000c01", ShopRole, ShopRole.ToUpperInvariant(), null,
                "Shop-1.0.0")],
            new Dictionary<string, IReadOnlyCollection<string>>(),
            [],
            adapters.Select(a => new PipelineRoleGrantAdapterInput(a.RtId.ToString(), null)).ToList(),
            new Dictionary<string, IReadOnlyCollection<string>>()));

    private void ArrangeAccount(RtAdapter adapter, Action<RtServiceAccountConfiguration>? mutate)
    {
        var account = new RtServiceAccountConfiguration
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkServiceAccountConfigurationTypeId,
            ClientId = PipelineServiceAccountProvisioningService.BuildClientId(adapter.RtId),
            AssignedRoleNames = new AttributeStringValueList([CommonConstants.CommunicationManagementRole])
        };
        mutate?.Invoke(account);
        _accounts.GetAdapterDefaultAsync(TenantId, adapter.RtId).Returns(account);
    }

    [Test]
    public async Task Modes_DecideWhetherTheGrantedRolesApply()
    {
        var declarative = RtEntityCreator.CreateAdapter();
        var legacy = RtEntityCreator.CreateAdapter();
        var foreign = RtEntityCreator.CreateAdapter();
        var fresh = RtEntityCreator.CreateAdapter();
        ArrangeAccount(declarative, sa => sa.BlueprintGrantedRoleNames = new AttributeStringValueList([ShopRole]));
        ArrangeAccount(legacy, sa => sa.AssignedRoleNames = null);
        ArrangeAccount(foreign, sa => sa.TenantId = "anotherTenant");
        _accounts.GetAdapterDefaultAsync(TenantId, fresh.RtId).Returns((RtServiceAccountConfiguration?)null);
        _repository.GetAdaptersAsync(TenantId).Returns([declarative, legacy, foreign, fresh]);
        _repository.GetPipelinesAsync(TenantId, Arg.Any<RtEntityId>()).Returns([]);
        _grants.ResolveAsync(TenantId).Returns(PlanFor(declarative, legacy, foreign, fresh));

        var report = await CreateSut().BuildAsync(TenantId);
        var byAdapter = report.Accounts.ToDictionary(a => a.AdapterRtId);

        using var _ = Assert.Multiple();
        await Assert.That(report.IsReadable).IsTrue();
        await Assert.That(report.Grants.Single().Scope).IsEqualTo("AllAdapters");
        await Assert.That(byAdapter[declarative.RtId.ToString()].Mode).IsEqualTo("Declarative");
        await Assert.That(byAdapter[declarative.RtId.ToString()].GrantedRoles).IsEquivalentTo([ShopRole]);
        await Assert.That(byAdapter[declarative.RtId.ToString()].MaterializedGrantedRoles).IsEquivalentTo([ShopRole]);
        await Assert.That(byAdapter[legacy.RtId.ToString()].Mode).IsEqualTo("Legacy");
        await Assert.That(byAdapter[legacy.RtId.ToString()].GrantedRoles).IsEmpty();
        await Assert.That(byAdapter[legacy.RtId.ToString()].SkippedGrantedRoles).IsEquivalentTo([ShopRole]);
        await Assert.That(byAdapter[foreign.RtId.ToString()].Mode).IsEqualTo("ForeignIdentity");
        await Assert.That(byAdapter[foreign.RtId.ToString()].SkippedGrantedRoles).IsEquivalentTo([ShopRole]);
        await Assert.That(byAdapter[fresh.RtId.ToString()].Mode).IsEqualTo("NotProvisioned");
        await Assert.That(byAdapter[fresh.RtId.ToString()].GrantedRoles).IsEquivalentTo([ShopRole]);
    }

    [Test]
    public async Task UnreadablePlan_IsReported_AndNoAccountShowsGrantedRoles()
    {
        var adapter = RtEntityCreator.CreateAdapter();
        ArrangeAccount(adapter, null);
        _repository.GetAdaptersAsync(TenantId).Returns([adapter]);
        _repository.GetPipelinesAsync(TenantId, Arg.Any<RtEntityId>()).Returns([]);
        _grants.ResolveAsync(TenantId).Returns(PipelineRoleGrantPlan.Unreadable("seed unreadable"));

        var report = await CreateSut().BuildAsync(TenantId);

        using var _ = Assert.Multiple();
        await Assert.That(report.IsReadable).IsFalse();
        await Assert.That(report.Failure).IsEqualTo("seed unreadable");
        await Assert.That(report.Accounts.Single().GrantedRoles).IsEmpty();
    }
}
