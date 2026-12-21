using System.Text.Json;
using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.WorkloadConfig;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Hubs;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.WorkloadConfig;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.DeploymentSiteServiceTests;

/// <summary>
///     A workload with a config file through the whole deploy path: the rendered file and the projected secrets reach
///     the operator as value overrides, and no clear-text SECRET value is anywhere in the deploy notification except
///     in a secret-flagged override.
/// </summary>
internal class DeployWorkloadConfigFileTests : PoolServiceTestsBase
{
    private const string SecretValue = "s3cr3t-Value-only-in-a-secret-override";
    private const string PasswordValue = "pa55-Word-only-in-a-secret-override";

    private readonly ICkCacheService _ckCache = Substitute.For<ICkCacheService>();
    private readonly OctoObjectId _entityRtId = OctoObjectId.GenerateNewId();

    protected override IWorkloadConfigFileBuilder CreateWorkloadConfigFileBuilder() =>
        new WorkloadConfigFileBuilder(CommunicationRepository, _ckCache, EncryptionService, TemplateResolver);

    private RtApplication ArrangeApplication(string template)
    {
        ConfigEntityTestCk.Arrange(_ckCache, TenantId, ConfigEntityTestCk.SiteTypeId);
        var entity = ConfigEntityTestCk.Entity(ConfigEntityTestCk.SiteTypeId, _entityRtId, SecretEncryption,
            SecretValue, PasswordValue);
        CommunicationRepository.GetConfigEntityAsync(TenantId, new RtCkId<CkTypeId>(ConfigEntityTestCk.SiteTypeId),
            _entityRtId).Returns(entity);

        var site = new RtDeploymentSite
        {
            RtId = DeploymentSiteRtId,
            CkTypeId = SystemCommunicationCkIds.RtCkDeploymentSiteTypeId,
            Name = DeploymentSiteName,
            Environment = RtEnvironmentEnum.Edge,
        };
        var application = new RtApplication
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
            Name = "sample-app",
            ChartName = "octo-mesh-app",
            ChartVersion = "0.1.0",
            ValuesYaml = "replicaCount: 1",
            ConfigFile = new RtWorkloadConfigFileRecord
            {
                FileName = "settings.json",
                FileType = RtConfigFileTypeEnum.Json,
                Template = template,
                EntityCkTypeId = ConfigEntityTestCk.SiteTypeId,
                EntityRtId = _entityRtId.ToString(),
                SecretProjections = new AttributeRecordValueList<RtWorkloadSecretProjectionRecord>
                {
                    new()
                    {
                        Name = "API_KEY", AttributeName = "ApiKey",
                        Target = RtSecretProjectionTargetEnum.Environment,
                    },
                    new()
                    {
                        Name = "db-password", AttributeName = "Creds.Password",
                        Target = RtSecretProjectionTargetEnum.File,
                    },
                },
            },
        };
        CommunicationRepository.GetWorkloadByRtIdAsync(TenantId, application.RtId).Returns(application);
        CommunicationRepository.GetDeploymentSiteForWorkloadAsync(TenantId, application.RtId).Returns(site);
        CommunicationRepository.GetHelmRepositoryForWorkloadAsync(TenantId, application.RtId)
            .Returns(new RtHelmRepositoryConfiguration
            {
                RtId = OctoObjectId.GenerateNewId(),
                CkTypeId = SystemCommunicationCkIds.RtCkHelmRepositoryConfigurationTypeId,
                RepositoryUrl = "https://charts.example.test",
            });
        return application;
    }

    private WorkloadDeployedDto SentDeploy() =>
        (WorkloadDeployedDto)OperatorConnectionManager.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == nameof(IOperatorConnectionManager.NotifyWorkloadDeployedAsync))
            .GetArguments()[0]!;

    [Test]
    public async Task Deploy_SendsTheRenderedFileAndTheSecretsOnlyAsSecretOverrides()
    {
        var application = ArrangeApplication("{\"name\": \"{{entity.Name}}\", \"port\": {{entity.Port}}}");

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, application.RtId);

        var dto = SentDeploy();
        var values = dto.Values.ToDictionary(v => v.Path);
        using var _ = Assert.Multiple();
        await Assert.That(values["configFile.name"].Value).IsEqualTo("settings.json");
        await Assert.That(values["configFile.content"].Value)
            .IsEqualTo("{\"name\": \"Site \\u0022A\\u0022\", \"port\": 5880}");
        await Assert.That(values["configFile.content"].IsSecret).IsFalse();
        await Assert.That(values["secretEnv.API_KEY"].Value).IsEqualTo(SecretValue);
        await Assert.That(values["secretEnv.API_KEY"].IsSecret).IsTrue();
        await Assert.That(values["secretFiles.db-password"].Value).IsEqualTo(PasswordValue);
        await Assert.That(values["secretFiles.db-password"].IsSecret).IsTrue();
    }

    [Test]
    public async Task Deploy_NoClearTextSecretOutsideTheSecretOverrides()
    {
        // Abuse case 4, a grep over the whole notification with the secret overrides taken out.
        var application = ArrangeApplication("{\"name\": \"{{entity.Name}}\"}");

        await DeploymentSiteService.DeployWorkloadAsync(TenantId, application.RtId);

        var dto = SentDeploy();
        var withoutSecrets = dto with { Values = dto.Values.Where(v => !v.IsSecret).ToArray() };
        var json = JsonSerializer.Serialize(withoutSecrets);
        using var _ = Assert.Multiple();
        await Assert.That(json).DoesNotContain(SecretValue);
        await Assert.That(json).DoesNotContain(PasswordValue);
        await Assert.That(dto.ValuesYaml ?? string.Empty).DoesNotContain(SecretValue);
        await Assert.That(dto.Values.Count(v => v.IsSecret)).IsEqualTo(2);
    }

    [Test]
    public async Task Deploy_TemplateWithASecret_IsRefused_NothingSent_StateNamesTheAttributeOnly()
    {
        var application = ArrangeApplication("{\"k\": \"{{entity.ApiKey}}\"}");

        var exception = await Assert.That(async () =>
                await DeploymentSiteService.DeployWorkloadAsync(TenantId, application.RtId))
            .Throws<Exception>();

        using var _ = Assert.Multiple();
        await Assert.That(exception!.Message).Contains("ApiKey");
        await Assert.That(exception.Message).DoesNotContain(SecretValue);
        await OperatorConnectionManager.DidNotReceiveWithAnyArgs().NotifyWorkloadDeployedAsync(default!);
        await CommunicationRepository.Received(1).SetApplicationDeploymentStateAsync(TenantId,
            Arg.Any<RtEntityId>(), RtDeploymentStateEnum.Error,
            Arg.Is<string?>(m => m != null && m.Contains("ApiKey") && !m.Contains(SecretValue)));
    }
}

/// <summary>A controller without a config file builder never deploys a workload that declares a config file.</summary>
internal class DeployWorkloadConfigFileFailClosedTests : PoolServiceTestsBase
{
    [Test]
    public async Task Deploy_WithoutABuilder_IsRefused()
    {
        var site = new RtDeploymentSite
        {
            RtId = DeploymentSiteRtId,
            CkTypeId = SystemCommunicationCkIds.RtCkDeploymentSiteTypeId,
            Name = DeploymentSiteName,
            Environment = RtEnvironmentEnum.Cloud,
        };
        var application = new RtApplication
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
            Name = "sample-app",
            ChartName = "octo-mesh-app",
            ChartVersion = "0.1.0",
            ConfigFile = new RtWorkloadConfigFileRecord
            {
                FileName = "settings.json",
                FileType = RtConfigFileTypeEnum.Text,
                Template = "x",
                EntityCkTypeId = ConfigEntityTestCk.SiteTypeId,
            },
        };
        CommunicationRepository.GetWorkloadByRtIdAsync(TenantId, application.RtId).Returns(application);
        CommunicationRepository.GetDeploymentSiteForWorkloadAsync(TenantId, application.RtId).Returns(site);
        CommunicationRepository.GetHelmRepositoryForWorkloadAsync(TenantId, application.RtId)
            .Returns(new RtHelmRepositoryConfiguration
            {
                RtId = OctoObjectId.GenerateNewId(),
                CkTypeId = SystemCommunicationCkIds.RtCkHelmRepositoryConfigurationTypeId,
                RepositoryUrl = "https://charts.example.test",
            });

        var exception = await Assert.That(async () =>
                await DeploymentSiteService.DeployWorkloadAsync(TenantId, application.RtId))
            .Throws<Exception>();

        using var _ = Assert.Multiple();
        await Assert.That(exception!.Message).Contains("cannot render config files");
        await OperatorConnectionManager.DidNotReceiveWithAnyArgs().NotifyWorkloadDeployedAsync(default!);
    }
}
