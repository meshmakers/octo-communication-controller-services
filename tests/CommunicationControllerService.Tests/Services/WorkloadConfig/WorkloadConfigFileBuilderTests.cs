using Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Helper;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Repository;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.WorkloadConfig;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using NSubstitute;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.WorkloadConfig;

/// <summary>
///     The builder of a workload's config file overrides: which entity is used (never a fallback to another one),
///     which projections are allowed, and that a SECRET value only ever leaves as a secret override.
/// </summary>
internal class WorkloadConfigFileBuilderTests
{
    private const string TenantId = "tenant-a";
    private const string SecretValue = "s3cr3t-Value-only-in-a-secret-override";
    private const string PasswordValue = "pa55-Word-only-in-a-secret-override";

    private readonly ICommunicationRepository _repository = Substitute.For<ICommunicationRepository>();
    private readonly ICkCacheService _ckCache = Substitute.For<ICkCacheService>();
    private readonly TestSecretEncryption _secrets = TestSecretEncryption.Create();
    private readonly IWorkloadTemplateResolver _templateResolver = Substitute.For<IWorkloadTemplateResolver>();
    private readonly OctoObjectId _siteRtId = OctoObjectId.GenerateNewId();
    private readonly OctoObjectId _entityRtId = OctoObjectId.GenerateNewId();

    private WorkloadConfigFileBuilder _builder = null!;
    private RtEntity _entity = null!;

    [Before(Test)]
    public void SetUp()
    {
        _templateResolver
            .TryResolve(Arg.Any<string?>(), Arg.Any<WorkloadTemplateContext>(), out Arg.Any<string?>(),
                out Arg.Any<string?>())
            .Returns(ci =>
            {
                ci[2] = ci.ArgAt<string?>(0) == "{{context.tenantId}}" ? TenantId : ci.ArgAt<string?>(0);
                ci[3] = (string?)null;
                return true;
            });

        ConfigEntityTestCk.Arrange(_ckCache, TenantId, ConfigEntityTestCk.SiteTypeId);
        ConfigEntityTestCk.Arrange(_ckCache, TenantId, ConfigEntityTestCk.PlatformTypeId);
        _entity = ConfigEntityTestCk.Entity(ConfigEntityTestCk.SiteTypeId, _entityRtId, _secrets, SecretValue,
            PasswordValue);
        _repository.GetConfigEntityAsync(TenantId, new RtCkId<CkTypeId>(ConfigEntityTestCk.SiteTypeId), _entityRtId)
            .Returns(_entity);

        _builder = new WorkloadConfigFileBuilder(_repository, _ckCache, _secrets.EncryptionService,
            _templateResolver);
    }

    private static RtApplication App(RtWorkloadConfigFileRecord? configFile) => new()
    {
        RtId = OctoObjectId.GenerateNewId(),
        CkTypeId = SystemCommunicationCkIds.RtCkApplicationTypeId,
        Name = "sample-app",
        ConfigFile = configFile,
    };

    private RtWorkloadConfigFileRecord ConfigFile(string template = "{\"name\": \"{{entity.Name}}\"}",
        params RtWorkloadSecretProjectionRecord[] projections)
    {
        return new RtWorkloadConfigFileRecord
        {
            FileName = "settings.json",
            FileType = RtConfigFileTypeEnum.Json,
            Template = template,
            EntityCkTypeId = ConfigEntityTestCk.SiteTypeId,
            EntityRtId = _entityRtId.ToString(),
            SecretProjections = ToList(projections),
        };
    }

    private static AttributeRecordValueList<RtWorkloadSecretProjectionRecord> ToList(
        IEnumerable<RtWorkloadSecretProjectionRecord> projections)
    {
        var list = new AttributeRecordValueList<RtWorkloadSecretProjectionRecord>();
        foreach (var projection in projections)
        {
            list.Add(projection);
        }

        return list;
    }

    private static RtWorkloadSecretProjectionRecord Env(string name, string attribute) => new()
    {
        Name = name, AttributeName = attribute, Target = RtSecretProjectionTargetEnum.Environment,
    };

    private static RtWorkloadSecretProjectionRecord File(string name, string attribute) => new()
    {
        Name = name, AttributeName = attribute, Target = RtSecretProjectionTargetEnum.File,
    };

    private async Task<string> RefusedAsync(RtDeployableWorkload workload)
    {
        var exception = await Assert.That(async () => await _builder.BuildAsync(TenantId, workload, _siteRtId))
            .Throws<DeploymentSiteServiceException>();
        // Abuse case 8: a refusal names attributes and paths, never a value.
        await Assert.That(exception!.Message).DoesNotContain(SecretValue);
        await Assert.That(exception.Message).DoesNotContain(PasswordValue);
        return exception.Message;
    }

    [Test]
    public async Task NoConfigFile_NoOverrides()
    {
        var overrides = await _builder.BuildAsync(TenantId, App(null), _siteRtId);

        await Assert.That(overrides).IsEmpty();
    }

    [Test]
    public async Task ConfigFile_RendersNonSecretOverrides_SecretsOnlyAsSecretOverrides()
    {
        // Abuse case 4: the clear text of a SECRET attribute is only in the secret overrides.
        var workload = App(ConfigFile("{\"name\": \"{{entity.Name}}\", \"port\": {{entity.Port}}, " +
                                      "\"user\": \"{{entity.Creds.User}}\", \"tenant\": \"{{context.tenantId}}\"}",
            Env("API_KEY", "ApiKey"), File("db-password", "Creds.Password")));

        var overrides = await _builder.BuildAsync(TenantId, workload, _siteRtId);

        var byPath = overrides.ToDictionary(o => o.Path);
        using var _ = Assert.Multiple();
        await Assert.That(byPath.Keys).IsEquivalentTo(new[]
        {
            WorkloadConfigFileBuilder.ConfigFileNamePath, WorkloadConfigFileBuilder.ConfigFileContentPath,
            "secretEnv.API_KEY", "secretFiles.db-password",
        });
        await Assert.That(byPath["configFile.name"].Value).IsEqualTo("settings.json");
        await Assert.That(byPath["configFile.content"].Value)
            .IsEqualTo("{\"name\": \"Site \\u0022A\\u0022\", \"port\": 5880, \"user\": \"svc\", \"tenant\": \"tenant-a\"}");
        await Assert.That(byPath["secretEnv.API_KEY"].Value).IsEqualTo(SecretValue);
        await Assert.That(byPath["secretEnv.API_KEY"].IsSecret).IsTrue();
        await Assert.That(byPath["secretFiles.db-password"].Value).IsEqualTo(PasswordValue);
        await Assert.That(byPath["secretFiles.db-password"].IsSecret).IsTrue();
        foreach (var nonSecret in overrides.Where(o => !o.IsSecret))
        {
            await Assert.That(nonSecret.Value).DoesNotContain(SecretValue);
            await Assert.That(nonSecret.Value).DoesNotContain(PasswordValue);
        }
    }

    [Test]
    public async Task SiteAssociation_SingleEntity_IsUsed()
    {
        var configFile = ConfigFile();
        configFile.EntityRtId = null;
        configFile.SiteAssociationRoleId = ConfigEntityTestCk.RoleId;
        _repository.GetEntitiesAssociatedWithDeploymentSiteAsync(TenantId, _siteRtId,
                new RtCkId<CkAssociationRoleId>(ConfigEntityTestCk.RoleId),
                new RtCkId<CkTypeId>(ConfigEntityTestCk.SiteTypeId), 2)
            .Returns([_entity]);

        var overrides = await _builder.BuildAsync(TenantId, App(configFile), _siteRtId);

        await Assert.That(overrides.Single(o => o.Path == "configFile.content").Value)
            .IsEqualTo("{\"name\": \"Site \\u0022A\\u0022\"}");
    }

    // ------------------------------------------------------------ abuse case 9: no fallback to another entity

    [Test]
    public async Task ExplicitEntity_OfAnotherTypeOrMissing_IsRefused()
    {
        // The repository returns an entity only when its type is exactly the declared one (integration test);
        // anything else arrives here as null and is refused, never replaced by another entity.
        var configFile = ConfigFile();
        configFile.EntityRtId = OctoObjectId.GenerateNewId().ToString();

        var message = await RefusedAsync(App(configFile));

        await Assert.That(message).Contains("no entity of type 'TestConfig/Site");
        await _repository.DidNotReceiveWithAnyArgs()
            .GetEntitiesAssociatedWithDeploymentSiteAsync(default!, default, default!, default!, default);
    }

    [Test]
    [Arguments(0, "no entity of type")]
    [Arguments(2, "more than one entity of type")]
    public async Task SiteAssociation_NoneOrAmbiguous_IsRefused(int count, string expected)
    {
        var configFile = ConfigFile();
        configFile.EntityRtId = null;
        configFile.SiteAssociationRoleId = ConfigEntityTestCk.RoleId;
        _repository.GetEntitiesAssociatedWithDeploymentSiteAsync(TenantId, _siteRtId,
                Arg.Any<RtCkId<CkAssociationRoleId>>(), Arg.Any<RtCkId<CkTypeId>>(), 2)
            .Returns(Enumerable.Repeat(_entity, count).ToList());

        var message = await RefusedAsync(App(configFile));

        await Assert.That(message).Contains(expected);
    }

    [Test]
    public async Task NeitherEntityIdNorRole_IsRefused()
    {
        var configFile = ConfigFile();
        configFile.EntityRtId = null;

        var message = await RefusedAsync(App(configFile));

        await Assert.That(message).Contains("SiteAssociationRoleId");
    }

    [Test]
    [Arguments("NotAModel")]
    [Arguments("TestConfig/Unknown")]
    public async Task UnknownEntityType_IsRefused(string ckTypeId)
    {
        var configFile = ConfigFile();
        configFile.EntityCkTypeId = ckTypeId;

        await RefusedAsync(App(configFile));
        await _repository.DidNotReceiveWithAnyArgs().GetConfigEntityAsync(default!, default!, default);
    }

    // ------------------------------------------------------------ abuse case 11: projection names

    [Test]
    [Arguments("image.repository")]
    [Arguments("../x")]
    [Arguments("A-B")]
    [Arguments("1ABC")]
    [Arguments("")]
    public async Task EnvProjectionName_OutsideTheAllowedShape_IsRefused(string name)
    {
        var message = await RefusedAsync(App(ConfigFile(projections: Env(name, "ApiKey"))));

        await Assert.That(message).Contains("is not allowed");
    }

    [Test]
    [Arguments("../x")]
    [Arguments("a/b")]
    [Arguments("key.json")]
    [Arguments("..")]
    public async Task FileProjectionName_OutsideTheAllowedShape_IsRefused(string name)
    {
        var message = await RefusedAsync(App(ConfigFile(projections: File(name, "ApiKey"))));

        await Assert.That(message).Contains("is not allowed");
    }

    [Test]
    public async Task DuplicateProjectionName_IsRefused()
    {
        var message = await RefusedAsync(App(ConfigFile(projections:
            [Env("API_KEY", "ApiKey"), Env("API_KEY", "Creds.Password")])));

        await Assert.That(message).Contains("used twice");
    }

    [Test]
    [Arguments("configFile.content")]
    [Arguments("secretEnv.API_KEY")]
    [Arguments("secretFiles.db-password")]
    public async Task HandWrittenOverride_OnAPathTheConfigFileOwns_IsRefused(string path)
    {
        var workload = App(ConfigFile());
        workload.Values = new AttributeRecordValueList<RtValueOverrideRecord>
        {
            new() { Path = path, Value = "x", IsSecret = false },
        };

        var message = await RefusedAsync(workload);

        await Assert.That(message).Contains($"'{path}'");
    }

    [Test]
    [Arguments("../etc/passwd")]
    [Arguments(".hidden")]
    [Arguments("a/b.json")]
    public async Task ConfigFileName_OutsideTheAllowedShape_IsRefused(string fileName)
    {
        var configFile = ConfigFile();
        configFile.FileName = fileName;

        var message = await RefusedAsync(App(configFile));

        await Assert.That(message).Contains("FileName");
    }

    // ------------------------------------------------------------ abuse case 12 and what may be projected

    [Test]
    public async Task PlatformModelEntity_IsRefused()
    {
        var configFile = ConfigFile();
        configFile.EntityCkTypeId = ConfigEntityTestCk.PlatformTypeId;

        var message = await RefusedAsync(App(configFile));

        await Assert.That(message).Contains("platform model");
        await _repository.DidNotReceiveWithAnyArgs().GetConfigEntityAsync(default!, default!, default);
    }

    [Test]
    public async Task TypeDerivedFromAPlatformType_IsRefused()
    {
        // A customer type derived from a platform configuration type inherits its SECRET attributes; the whole
        // inheritance chain must be outside the platform models (only the generic roots are allowed).
        const string derived = "TestConfig/DerivedIntegration";
        ConfigEntityTestCk.Arrange(_ckCache, TenantId, derived, ConfigEntityTestCk.PlatformTypeId,
            ConfigEntityTestCk.PlatformTypeId, "System/Configuration", "System/Entity");
        var configFile = ConfigFile();
        configFile.EntityCkTypeId = derived;

        var message = await RefusedAsync(App(configFile));

        using var _ = Assert.Multiple();
        await Assert.That(message).Contains(ConfigEntityTestCk.PlatformTypeId);
        await _repository.DidNotReceiveWithAnyArgs().GetConfigEntityAsync(default!, default!, default);
    }

    [Test]
    public async Task PlatformAncestorFoundOnlyThroughTheParentChain_IsRefused()
    {
        // The cache lists no base types here; the parent chain alone leads to the platform type two levels up.
        const string middle = "TestConfig/Middle";
        const string leaf = "TestConfig/Leaf";
        ConfigEntityTestCk.Arrange(_ckCache, TenantId, middle, ConfigEntityTestCk.PlatformTypeId);
        ConfigEntityTestCk.Arrange(_ckCache, TenantId, leaf, middle);
        var configFile = ConfigFile();
        configFile.EntityCkTypeId = leaf;

        var message = await RefusedAsync(App(configFile));

        await Assert.That(message).Contains(ConfigEntityTestCk.PlatformTypeId);
    }

    [Test]
    public async Task UnknownParentType_IsRefused()
    {
        const string orphan = "TestConfig/Orphan";
        ConfigEntityTestCk.Arrange(_ckCache, TenantId, orphan, "TestConfig/NotInTheCache");
        var configFile = ConfigFile();
        configFile.EntityCkTypeId = orphan;

        var message = await RefusedAsync(App(configFile));

        await Assert.That(message).Contains("TestConfig/NotInTheCache");
    }

    [Test]
    public async Task TypeDerivedOnlyFromTheGenericRoots_IsAccepted()
    {
        const string plain = "TestConfig/PlainConfig";
        ConfigEntityTestCk.Arrange(_ckCache, TenantId, plain, "System/Configuration", "System/Configuration",
            "System/Entity");
        var entity = ConfigEntityTestCk.Entity(plain, _entityRtId, _secrets, SecretValue, PasswordValue);
        _repository.GetConfigEntityAsync(TenantId, new RtCkId<CkTypeId>(plain), _entityRtId).Returns(entity);
        var configFile = ConfigFile();
        configFile.EntityCkTypeId = plain;

        var overrides = await _builder.BuildAsync(TenantId, App(configFile), _siteRtId);

        await Assert.That(overrides.Any(o => o.Path == "configFile.content")).IsTrue();
    }

    [Test]
    public async Task HiddenAttribute_IsNeitherRenderedNorProjected()
    {
        var projected = await RefusedAsync(App(ConfigFile(projections: Env("INTERNAL", "Internal"))));
        var rendered = await RefusedAsync(App(ConfigFile("{\"x\": \"{{entity.Internal}}\"}")));

        using var _ = Assert.Multiple();
        await Assert.That(projected).Contains("not readable outside CK methods");
        await Assert.That(rendered).DoesNotContain("hidden-value");
    }

    [Test]
    public async Task NonSecretAttribute_IsNotProjected()
    {
        var message = await RefusedAsync(App(ConfigFile(projections: Env("NAME", "Name"))));

        await Assert.That(message).Contains("not a SECRET attribute");
    }

    [Test]
    public async Task SecretAttributeInTheTemplate_IsRefused()
    {
        // Abuse cases 1 and 2 through the builder: the error names the attribute, never its value.
        var direct = await RefusedAsync(App(ConfigFile("{\"k\": \"{{entity.ApiKey}}\"}")));
        var member = await RefusedAsync(App(ConfigFile("{\"k\": \"{{entity.Creds.Password}}\"}")));

        using var _ = Assert.Multiple();
        await Assert.That(direct).Contains("ApiKey");
        await Assert.That(member).Contains("Creds.Password");
    }

    [Test]
    public async Task AdapterPoolWithConfigFile_IsRefused()
    {
        var pool = new RtAdapterPool
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = SystemCommunicationCkIds.RtCkAdapterPoolTypeId,
            Name = "pool",
            ConfigFile = ConfigFile(),
        };

        var message = await RefusedAsync(pool);

        await Assert.That(message).Contains("adapters and applications only");
    }

    [Test]
    public async Task UnsetSecret_IsRefused()
    {
        _entity.SetAttributeRawValue("ApiKey", null);

        var message = await RefusedAsync(App(ConfigFile(projections: Env("API_KEY", "ApiKey"))));

        await Assert.That(message).Contains("no readable value");
    }
}

/// <summary>A neutral test CK type for config entities, built as the CK cache would hand it out.</summary>
internal static class ConfigEntityTestCk
{
    public const string SiteTypeId = "TestConfig/Site";
    public const string PlatformTypeId = "System.Communication/TestPlatformConfig";
    public const string RoleId = "TestConfig/DeployedAt";
    private const string CredsRecordId = "TestConfig/Creds";

    private static CkTypeAttributeGraph Attribute(string name, AttributeValueTypesDto type,
        CkAttributeAccessDto? access = null, string? recordId = null)
    {
        var id = new CkId<CkAttributeId>($"TestConfig/{name}");
        return new CkTypeAttributeGraph(id,
            new CkTypeAttributeDto { CkAttributeId = id, AttributeName = name, IsOptional = true, Access = access },
            new CkAttributeGraph(id, new CkAttributeDto
            {
                AttributeId = name,
                ValueType = type,
                ValueCkRecordId = recordId is null ? null : new CkId<CkRecordId>(recordId),
            }));
    }

    private static Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> ByIdOf(params CkTypeAttributeGraph[] list) =>
        list.ToDictionary(a => a.CkAttributeId);

    public static void Arrange(ICkCacheService ckCache, string tenantId, string ckTypeId,
        string? derivedFrom = null, params string[] baseTypes)
    {
        var attributes = ByIdOf(
            Attribute("Name", AttributeValueTypesDto.String),
            Attribute("Port", AttributeValueTypesDto.Int),
            Attribute("ApiKey", AttributeValueTypesDto.Secret),
            Attribute("Internal", AttributeValueTypesDto.String, CkAttributeAccessDto.Hidden),
            Attribute("Creds", AttributeValueTypesDto.Record, recordId: CredsRecordId));
        var inheritance = baseTypes
            .Select((b, i) => new CkGraphTypeInheritance(new CkId<CkTypeId>(ckTypeId), new CkId<CkTypeId>(b), i))
            .ToList();
        var type = new CkTypeGraph(new CkId<CkTypeId>(ckTypeId), false, false, false, inheritance,
            derivedFrom is null ? null : new CkId<CkTypeId>(derivedFrom), null, [], [],
            attributes, [], new CkGraphDirectedAssociations([]), string.Empty, false);
        ckCache.TryGetRtCkType(tenantId, new RtCkId<CkTypeId>(ckTypeId), out Arg.Any<CkTypeGraph?>())
            .Returns(call =>
            {
                call[2] = type;
                return true;
            });

        var record = new CkRecordGraph(new CkId<CkRecordId>(CredsRecordId), false, true, [], null, [], [],
            ByIdOf(Attribute("User", AttributeValueTypesDto.String),
                Attribute("Password", AttributeValueTypesDto.Secret)), string.Empty);
        ckCache.TryGetCkRecord(tenantId, new CkId<CkRecordId>(CredsRecordId), out Arg.Any<CkRecordGraph?>())
            .Returns(call =>
            {
                call[2] = record;
                return true;
            });
    }

    public static RtEntity Entity(string ckTypeId, OctoObjectId rtId, TestSecretEncryption secrets, string apiKey,
        string password)
    {
        return new RtEntity(new RtCkId<CkTypeId>(ckTypeId), rtId, new Dictionary<string, object?>
        {
            ["Name"] = "Site \"A\"",
            ["Port"] = 5880,
            ["ApiKey"] = secrets.Protector.Protect(apiKey),
            ["Internal"] = "hidden-value",
            ["Creds"] = new Dictionary<string, object?>
            {
                ["User"] = "svc",
                ["Password"] = secrets.Protector.Protect(password),
            },
        });
    }
}
