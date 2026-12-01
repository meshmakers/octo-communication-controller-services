using FluentAssertions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.IntegrationTests.Repository;

/// <summary>
/// AB#10273: an Application reported <c>Deployed</c> gets <c>LastSuccessfulStatusAt</c> stored, the first healthy status
/// the time-to-first-app evaluation reads as "app deployed" (before, only pipelines ever had it, so a real Application
/// never reached that milestone). Pending, Error and Undeployed leave the stored value as it was.
/// </summary>
[Collection("CommunicationController")]
public class ApplicationDeployedStatusTests(CommunicationControllerFixture fixture)
{
    [Fact]
    public async Task SetApplicationDeploymentStateAsync_Deployed_StoresLastSuccessfulStatusAt()
    {
        var repository = fixture.GetService<ICommunicationRepository>();
        var app = await CreateApplicationAsync();
        try
        {
            var before = DateTime.UtcNow.AddSeconds(-1);
            await repository.SetApplicationDeploymentStateAsync(fixture.TestTenantId, app, RtDeploymentStateEnum.Pending);
            (await ReadAsync(app)).LastSuccessfulStatusAt.Should().BeNull("Pending says nothing about the app's health");

            await repository.SetApplicationDeploymentStateAsync(fixture.TestTenantId, app, RtDeploymentStateEnum.Deployed);

            var stored = await ReadAsync(app);
            stored.DeploymentState.Should().Be(RtDeploymentStateEnum.Deployed);
            stored.LastSuccessfulStatusAt.Should().NotBeNull().And.BeOnOrAfter(before);
            stored.ConsecutiveStatusFailures.Should().Be(0);
        }
        finally
        {
            await DeleteApplicationAsync(app);
        }
    }

    [Fact]
    public async Task SetApplicationDeploymentStateAsync_ErrorOrUndeployed_KeepsTheLastSuccess()
    {
        var repository = fixture.GetService<ICommunicationRepository>();
        var app = await CreateApplicationAsync();
        try
        {
            await repository.SetApplicationDeploymentStateAsync(fixture.TestTenantId, app, RtDeploymentStateEnum.Deployed);
            var deployedAt = (await ReadAsync(app)).LastSuccessfulStatusAt;
            deployedAt.Should().NotBeNull();

            await repository.SetApplicationDeploymentStateAsync(fixture.TestTenantId, app, RtDeploymentStateEnum.Error,
                "helm upgrade failed");
            (await ReadAsync(app)).LastSuccessfulStatusAt.Should().Be(deployedAt);

            await repository.SetApplicationDeploymentStateAsync(fixture.TestTenantId, app, RtDeploymentStateEnum.Undeployed);
            (await ReadAsync(app)).LastSuccessfulStatusAt.Should().Be(deployedAt);
        }
        finally
        {
            await DeleteApplicationAsync(app);
        }
    }

    private async Task<RtApplication> ReadAsync(RtEntityId app)
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        using var session = await tenantRepository.GetSessionAsync();
        return (await tenantRepository.GetRtEntityByRtIdAsync<RtApplication>(session, app.RtId))!;
    }

    private async Task<RtEntityId> CreateApplicationAsync()
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();

        var app = new RtApplication
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
            Name = $"int-test-app-{Guid.NewGuid():N}",
            DeploymentState = RtDeploymentStateEnum.Undeployed,
            ChartName = "octo-mesh-demo-app",
            ChartVersion = "3.5.89"
        };

        var operationResult = new OperationResult();
        await tenantRepository.ApplyChangesAsync(session,
            new List<EntityUpdateInfo<RtApplication>> { EntityUpdateInfo<RtApplication>.CreateInsert(app) },
            operationResult);
        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            await session.AbortTransactionAsync();
            throw new InvalidOperationException($"Failed to insert test application: {operationResult.GetMessages()}");
        }

        await session.CommitTransactionAsync();
        return new RtEntityId(SystemCommunicationCkIds.RtCkApplicationTypeId, app.RtId);
    }

    private async Task DeleteApplicationAsync(RtEntityId app)
    {
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);
        using var session = await tenantRepository.GetSessionAsync();
        session.StartTransaction();
        try
        {
            var operationResult = new OperationResult();
            await tenantRepository.ApplyChangesAsync(session,
                new List<EntityUpdateInfo<RtApplication>> { EntityUpdateInfo<RtApplication>.CreateDelete(app) },
                operationResult);
            await session.CommitTransactionAsync();
        }
        catch
        {
            await session.AbortTransactionAsync();
            // Cleanup is best-effort.
        }
    }
}
