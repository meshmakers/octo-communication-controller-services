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
/// AB#10273: an Application reported <c>Deployed</c> gets <c>LastSuccessfulStatusAt</c> stored, the first healthy status
/// the time-to-first-app evaluation reads as "app deployed" (before, only pipelines ever had it, so a real Application
/// never reached that milestone). Pending, Error and Undeployed leave the stored value as it was.
/// </summary>
[Collection("CommunicationController")]
public class ApplicationDeployedStatusTests(CommunicationControllerFixture fixture)
{
    /// <summary>
    /// AB#10273 (Tyr's condition 2): the operator's report of a successful deploy stores Deployed, its
    /// LastSuccessfulStatusAt and the installed chart version in ONE update, next to (not instead of) the ChartVersion
    /// the workload asks for. A later report without a version clears it, so a reader never pairs a newer Deployed
    /// state with an older deploy's version (Kassandra, blocking finding of set 2).
    /// </summary>
    [Fact]
    public async Task SetApplicationDeployedFromReportAsync_StoresStateAndVersionTogether_AndAMissingVersionClearsIt()
    {
        var repository = fixture.GetService<ICommunicationRepository>();
        var app = await CreateApplicationAsync();
        try
        {
            var before = DateTime.UtcNow.AddSeconds(-1);
            await repository.SetApplicationDeployedFromReportAsync(fixture.TestTenantId, app, "0.1.261201005");

            var stored = await ReadAsync(app);
            stored.DeploymentState.Should().Be(RtDeploymentStateEnum.Deployed);
            stored.LastSuccessfulStatusAt.Should().NotBeNull().And.BeOnOrAfter(before);
            stored.DeployedChartVersion.Should().Be("0.1.261201005");
            stored.ChartVersion.Should().Be("3.5.89", "the requested version is not touched");

            await repository.SetApplicationDeployedFromReportAsync(fixture.TestTenantId, app, null);

            (await ReadAsync(app)).DeployedChartVersion.Should()
                .BeNullOrEmpty("a report without a version must not leave the previous deploy's version");

            await repository.SetApplicationDeploymentStateAsync(fixture.TestTenantId, app, RtDeploymentStateEnum.Pending);
            await repository.SetApplicationDeployedFromReportAsync(fixture.TestTenantId, app, "0.1.261201006");
            await repository.SetApplicationDeploymentStateAsync(fixture.TestTenantId, app, RtDeploymentStateEnum.Error,
                "later failure");
            (await ReadAsync(app)).DeployedChartVersion.Should()
                .Be("0.1.261201006", "Pending and Error writes never touch the installed version");

            // A Deployed write without a deploy report (the reverse-sync of a re-registering operator) knows no
            // version and clears it, so its fresh LastSuccessfulStatusAt never pairs with an older deploy's version.
            await repository.SetApplicationDeploymentStateAsync(fixture.TestTenantId, app, RtDeploymentStateEnum.Deployed);
            (await ReadAsync(app)).DeployedChartVersion.Should().BeNullOrEmpty();
        }
        finally
        {
            await DeleteApplicationAsync(app);
        }
    }

    /// <summary>
    /// AB#10273: DeployedChartVersion is MethodOnly, so an RT import (also a blueprint seed or update, which run through
    /// the same command) cannot write it - a tenant writer cannot plant the version MCP records as installed.
    /// </summary>
    [Fact]
    public async Task ImportRt_OfDeployedChartVersion_IsRefused()
    {
        var rtId = OctoObjectId.GenerateNewId();
        var yaml = $$"""
            $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
            dependencies:
              - System.Communication-[4.5,5.0)
            entities:
              - rtId: '{{rtId}}'
                ckTypeId: System.Communication/Application
                attributes:
                  - id: System/Name
                    value: forged-app
                  - id: System.Communication/ChartName
                    value: octo-mesh-demo-app
                  - id: System.Communication/DeploymentState
                    value: 0
                  - id: System.Communication/DeployedChartVersion
                    value: 9.9.9
            """;
        var tenantRepository = await fixture.GetSystemContext().FindTenantRepositoryAsync(fixture.TestTenantId);

        var import = () => fixture.GetService<IImportRtModelCommand>()
            .ImportTextAsync(tenantRepository, yaml, ImportStrategy.Upsert);

        (await import.Should().ThrowAsync<Exception>("a MethodOnly attribute is written by no import"))
            .Which.ToString().Should().Contain("DeployedChartVersion", "the refusal names the restricted attribute")
            .And.Contain("only a CK method may write", "message 139: the access rule (MethodOnly) is the cause, not an unknown attribute");
        var app = new RtEntityId(SystemCommunicationCkIds.RtCkApplicationTypeId, rtId);
        using (var session = await tenantRepository.GetSessionAsync())
        {
            (await tenantRepository.GetRtEntityByRtIdAsync(session, app)).Should().BeNull("the import wrote nothing");
        }

        // Positive control: the same file without that attribute imports.
        try
        {
            await fixture.GetService<IImportRtModelCommand>().ImportTextAsync(tenantRepository,
                // Normalized first: with CRLF sources (Windows checkout) the raw string has \r\n and nothing would be stripped.
                yaml.ReplaceLineEndings("\n")
                    .Replace("\n      - id: System.Communication/DeployedChartVersion\n        value: 9.9.9", string.Empty),
                ImportStrategy.Upsert);
            using var session = await tenantRepository.GetSessionAsync();
            (await tenantRepository.GetRtEntityByRtIdAsync(session, app)).Should().NotBeNull();
        }
        finally
        {
            await DeleteApplicationAsync(app);
        }
    }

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
