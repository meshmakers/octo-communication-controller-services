using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.PipelineRoleGrants;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Repository;

/// <summary>
///     AB#6550 - the persistence half of blueprint role grants against a real MongoDB: the System.Communication 4.27.0
///     <c>PipelineRoleGrant</c> round-trips through the compiled model and reads back as the resolver sees it, and the
///     provenance write touches only <c>BlueprintGrantedRoleNames</c> (the secret, the declaration and the adapter edge
///     stay). The end-to-end path (blueprint install, identity roles, uninstall) is verified on the lane stack.
/// </summary>
[Collection("CommunicationController")]
public class PipelineRoleGrantRepositoryTests(CommunicationControllerFixture fixture)
{
    [Fact]
    public async Task PipelineRoleGrant_RoundTrips_AndReadsAsTheResolverSeesIt()
    {
        var repository = fixture.GetService<ICommunicationRepository>();
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        var wellKnownName = $"grant-{Guid.NewGuid():N}";

        using (var session = await tenantRepository.GetSessionAsync())
        {
            session.StartTransaction();
            var grant = await tenantRepository.CreateTransientRtEntityAsync<RtPipelineRoleGrant>();
            grant.RtId = OctoObjectId.GenerateNewId();
            grant.RtWellKnownName = wellKnownName;
            grant.GrantedRoleNames = new AttributeStringValueList(["ShopReader"]);
            grant.GrantScope = RtPipelineRoleGrantScopeEnum.AllAdapters;
            grant.AdapterReferences = new AttributeStringValueList(["mesh-adapter"]);
            grant.Enabled = false;
            await tenantRepository.InsertOneRtEntityAsync(session, grant);
            await session.CommitTransactionAsync();
        }

        var grants = await repository.GetPipelineRoleGrantsAsync(fixture.TestTenantId);
        var loaded = grants.Single(g => g.RtWellKnownName == wellKnownName);
        var input = PipelineRoleGrantResolver.ReadGrant(loaded);

        input.RoleNames.Should().Equal("ShopReader");
        input.AllAdapters.Should().BeTrue();
        input.AdapterReferences.Should().Equal("mesh-adapter");
        input.Enabled.Should().BeFalse();
        // No blueprint stamp on a hand-made entity: the evaluator ignores it (A4).
        input.BlueprintSource.Should().BeNull();
    }

    [Fact]
    public async Task SetBlueprintGrantedRoleNames_WritesOnlyTheProvenance()
    {
        var repository = fixture.GetService<ICommunicationRepository>();
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);

        RtAdapter adapter;
        using (var session = await tenantRepository.GetSessionAsync())
        {
            session.StartTransaction();
            adapter = await tenantRepository.CreateTransientRtEntityAsync<RtAdapter>();
            adapter.RtId = OctoObjectId.GenerateNewId();
            adapter.Name = $"grant-adapter-{Guid.NewGuid():N}";
            await tenantRepository.InsertOneRtEntityAsync(session, adapter);
            await session.CommitTransactionAsync();
        }

        var serviceAccount = new RtServiceAccountConfiguration
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkServiceAccountConfigurationTypeId,
            RtWellKnownName = $"pipeline-service-account-{adapter.RtId}",
            ClientId = $"octo-pipeline-sa-{adapter.RtId}",
            ClientSecret = RtSecretValue.Pending("grant-secret"),
            AssignedRoleNames = new AttributeStringValueList(["CommunicationManagement"])
        };
        await repository.SavePipelineServiceAccountAsync(fixture.TestTenantId,
            new RtEntityId(SystemCommunicationCkIds.RtCkAdapterTypeId, adapter.RtId), serviceAccount,
            isNewEntity: true);

        await repository.SetBlueprintGrantedRoleNamesAsync(fixture.TestTenantId, serviceAccount.RtId, ["ShopReader"],
            ["ShopReader=Shop-1.0.0"]);
        var granted = await repository.GetServiceAccountForAdapterAsync(fixture.TestTenantId, adapter.RtId);

        granted.Should().NotBeNull();
        granted!.BlueprintGrantedRoleNames.Should().Equal("ShopReader");
        granted.AssignedRoleNames.Should().Equal("CommunicationManagement");
        granted.GetAttributeValueOrDefault(nameof(RtServiceAccountConfiguration.ClientId)).Should()
            .Be(serviceAccount.ClientId);
        fixture.GetService<ISecretAttributeProtector>().Unprotect(granted.ClientSecret!).Should().Be("grant-secret");

        // Revoke of every granted role: an empty list, still nothing else touched.
        await repository.SetBlueprintGrantedRoleNamesAsync(fixture.TestTenantId, serviceAccount.RtId, [], []);
        var revoked = await repository.GetServiceAccountForAdapterAsync(fixture.TestTenantId, adapter.RtId);
        PipelineRoleGrantResolver.Strings(revoked!.GetAttributeValueOrDefault(
            nameof(RtServiceAccountConfiguration.BlueprintGrantedRoleNames))).Should().BeEmpty();
        revoked.AssignedRoleNames.Should().Equal("CommunicationManagement");
    }
}
