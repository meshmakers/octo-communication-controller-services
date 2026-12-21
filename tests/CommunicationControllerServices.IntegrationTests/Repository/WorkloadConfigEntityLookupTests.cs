using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Repository;

/// <summary>
///     The two reads of the config entity of a workload config file against a real tenant database: the entity of an
///     explicit id is returned only when its type is exactly the declared one, and the entities associated with a
///     deployment site are found by role and type, never one of another type.
/// </summary>
[Collection("CommunicationController")]
public class WorkloadConfigEntityLookupTests(CommunicationControllerFixture fixture)
{
    private static readonly RtCkId<CkAssociationRoleId> HostsRole = new("System.Communication/Hosts");

    [Fact]
    public async Task GetConfigEntityAsync_ReturnsTheEntityOnlyForItsExactType()
    {
        var repository = fixture.GetService<ICommunicationRepository>();
        var (siteRtId, appRtId) = await ImportSiteWithApplicationAsync();
        try
        {
            (await repository.GetConfigEntityAsync(fixture.TestTenantId,
                    SystemCommunicationCkIds.RtCkApplicationTypeId, appRtId))
                .Should().NotBeNull().And.Match<RtEntity>(e => e.RtId == appRtId);
            (await repository.GetConfigEntityAsync(fixture.TestTenantId,
                    SystemCommunicationCkIds.RtCkAdapterTypeId, appRtId))
                .Should().BeNull("an entity of another type is never the config entity, whatever its id");
            (await repository.GetConfigEntityAsync(fixture.TestTenantId,
                    SystemCommunicationCkIds.RtCkApplicationTypeId, OctoObjectId.GenerateNewId()))
                .Should().BeNull();
        }
        finally
        {
            await DeleteAsync(siteRtId, appRtId);
        }
    }

    [Fact]
    public async Task GetEntitiesAssociatedWithDeploymentSiteAsync_FindsByRoleAndTypeOnly()
    {
        var repository = fixture.GetService<ICommunicationRepository>();
        var (siteRtId, appRtId) = await ImportSiteWithApplicationAsync();
        try
        {
            var applications = await repository.GetEntitiesAssociatedWithDeploymentSiteAsync(fixture.TestTenantId,
                siteRtId, HostsRole, SystemCommunicationCkIds.RtCkApplicationTypeId, 2);
            var adapters = await repository.GetEntitiesAssociatedWithDeploymentSiteAsync(fixture.TestTenantId,
                siteRtId, HostsRole, SystemCommunicationCkIds.RtCkAdapterTypeId, 2);

            applications.Select(e => e.RtId).Should().Equal(appRtId);
            adapters.Should().BeEmpty("only entities of the declared type are candidates");
        }
        finally
        {
            await DeleteAsync(siteRtId, appRtId);
        }
    }

    private async Task<(OctoObjectId Site, OctoObjectId App)> ImportSiteWithApplicationAsync()
    {
        var siteRtId = OctoObjectId.GenerateNewId();
        var appRtId = OctoObjectId.GenerateNewId();
        var yaml = $$"""
            $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
            dependencies:
              - System.Communication-[4.5,5.0)
            entities:
              - rtId: '{{siteRtId}}'
                ckTypeId: System.Communication/DeploymentSite
                attributes:
                  - id: System/Name
                    value: config-lookup-site-{{siteRtId}}
                  - id: System.Communication/Environment
                    value: 0
                  - id: System.Communication/CommunicationState
                    value: 0
                  - id: System.Communication/ConfigurationState
                    value: 0
              - rtId: '{{appRtId}}'
                ckTypeId: System.Communication/Application
                attributes:
                  - id: System/Name
                    value: config-lookup-app-{{appRtId}}
                  - id: System.Communication/ChartName
                    value: octo-mesh-app
                  - id: System.Communication/DeploymentState
                    value: 0
                associations:
                  - roleId: System.Communication/Hosts
                    targetRtId: '{{siteRtId}}'
                    targetCkTypeId: System.Communication/DeploymentSite
            """;
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        await fixture.GetService<IImportRtModelCommand>().ImportTextAsync(tenantRepository, yaml, ImportStrategy.Upsert);
        return (siteRtId, appRtId);
    }

    private async Task DeleteAsync(OctoObjectId siteRtId, OctoObjectId appRtId)
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();
        try
        {
            var operationResult = new OperationResult();
            await tenantRepository.ApplyChangesAsync(session,
                new List<EntityUpdateInfo<RtApplication>>
                {
                    EntityUpdateInfo<RtApplication>.CreateDelete(
                        new RtEntityId(SystemCommunicationCkIds.RtCkApplicationTypeId, appRtId)),
                },
                operationResult);
            await tenantRepository.ApplyChangesAsync(session,
                new List<EntityUpdateInfo<RtDeploymentSite>>
                {
                    EntityUpdateInfo<RtDeploymentSite>.CreateDelete(
                        new RtEntityId(SystemCommunicationCkIds.RtCkDeploymentSiteTypeId, siteRtId)),
                },
                operationResult);
            await session.CommitTransactionAsync();
        }
        catch
        {
            await session.AbortTransactionAsync();
            throw;
        }
    }
}
