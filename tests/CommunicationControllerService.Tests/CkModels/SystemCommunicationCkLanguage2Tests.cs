using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Models.System.Communication.Generated.System.Communication.v4;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.CkModels;

/// <summary>
///     AB#8594 (Feature AB#5697 F4.3): System.Communication 4.16.0 is the first ckLanguage 2 release of the model and a
///     MINOR against the published 4.15.0. The tests read the compiled model the service embeds (the one it imports into
///     every tenant) and guard what the Minor depends on: explicit <c>derivable: Any</c>, the System interfaces whose
///     members the types already carried, and the single access tightening (row T7a).
/// </summary>
internal class SystemCommunicationCkLanguage2Tests
{
    private static async Task<CkCompiledModelRoot> LoadEmbeddedSystemCommunicationAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRuntimeEngine();
        services.AddCkModelSystemCommunicationV4();
        await using var provider = services.BuildServiceProvider();

        var embedded = provider.GetServices<ICkEmbeddedModel>()
            .Single(m => m.ModelId.Name == "System.Communication");
        var operationResult = new OperationResult();
        var root = await embedded.GetCompiledModelRootAsync(operationResult);
        await Assert.That(operationResult.HasErrors).IsFalse();
        return root;
    }

    [Test]
    public async Task EmbeddedModel_IsSystemCommunication_4_28_0_OnCkLanguage2_WithTheWriteAccessMinEngineVersion()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        // 4.17.0 adds the Adapter / DeployableWorkload / AdapterPool methods, 4.18.0 the Pipeline / DataFlow /
        // chart-version methods, 4.19.0 the deployment site / workload deploy / pool scale / trigger methods (Minor each),
        // 4.20.0 the optional Secret AiConfiguration.ProviderEndpoint, 4.21.0 the type PostgreSqlConfiguration, 4.22.0 the
        // writeAccess blocks on DeployableWorkload and HelmRepositoryConfiguration, 4.23.0 (AB#10273) the MethodOnly
        // attribute DeployableWorkload.DeployedChartVersion (no new engine feature, so the minimum engine version stays),
        // 4.24.0 (AB#9387) the optional trigger selection parameters of PipelineTrigger.DeployAll / UndeployAll,
        // 4.25.0 (AB#10362) the DeploymentState value Paused, 4.26.0 the role WorkloadDeployment on
        // DeployableWorkload.SetChartVersion-1 and Deploy-1, 4.27.0 the type PipelineRoleGrant (blueprint role grants for
        // pipeline service accounts), 4.28.0 the optional plain AiConfiguration.BaseUrl and the type McpConfiguration, 4.29.0
        // the type AgentHostWorkload with its MethodOnly attribute HostClientId, 4.30.0 the optional record
        // attribute DeployableWorkload.ConfigFile.
        await Assert.That(root.ModelId.ToString()).IsEqualTo("System.Communication-4.30.0");
        await Assert.That(root.CkLanguage).IsEqualTo(2);
        // The compiler stamps minEngineVersion for a ckLanguage 2 model; the sources never set it. It is the maximum of
        // the model's own features and of its dependencies (CatalogModelResolver). System.Communication itself needs
        // only 3.5.1, but System.Bot (dependency [3.4,4.0)) carries 3.5.67 since its async Dump method (AB#8445,
        // execution.mode), so the compiled model carried 3.5.67 up to 4.21.0. 4.22.0 declares writeAccess, which needs
        // 3.5.71 (CkEngineVersion.WriteAccessMinEngineVersion): an older engine must refuse the model instead of ignoring
        // the restriction. Pinned exactly: a higher value means every service below it can no longer import
        // System.Communication. A feature or dependency that raises it is a deliberate rollout decision and updates this
        // assertion.
        await Assert.That(root.MinEngineVersion).IsNotNull();
        await Assert.That(Version.Parse(root.MinEngineVersion!)).IsEqualTo(new Version(3, 5, 71));
    }

    /// <summary>
    ///     ckLanguage 2 changes the default of <c>derivable</c> from Any to Model (row T6 of ck-semver-rules.md). Without
    ///     the explicit <c>derivable: Any</c> every pre-existing type and record would be a MAJOR change (OCTO-CK200), and
    ///     the adapter, AI and energy models that derive from them would stop compiling (message 113).
    /// </summary>
    /// <summary>The result records of the System.Communication methods (AB#8595, 4.17.0; AB#8596, 4.18.0).</summary>
    private static readonly string[] MethodResultRecords =
    [
        "ServiceAccountReconcileResult", "ServiceAccountSecretRotationResult", "AdapterPoolMirrorSyncResult",
        "AdapterPoolLeaseResult", "PipelineExecutionStartResult", "PipelineDebugResult", "PipelineMoveResult",
        // AB#9050, 4.19.0
        "WorkloadDeployResult", "AdapterPoolScaleResult"
    ];

    /// <summary>Final types added after 4.16.0: nothing can derive from them, so they keep the default derivable: Model.</summary>
    private static readonly string[] NewFinalTypes =
    [
        // 4.21.0
        "PostgreSqlConfiguration",
        // 4.27.0
        "PipelineRoleGrant",
        // 4.28.0
        "McpConfiguration",
        // 4.29.0
        "AgentHostWorkload"
    ];

    private static readonly string[] NewFinalRecords =
    [
        // 4.30.0
        "WorkloadConfigFile",
        "WorkloadSecretProjection"
    ];

    [Test]
    public async Task EveryTypeAndRecord_StaysDerivableEverywhere()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();
        var types = root.Types ?? [];
        var records = root.Records ?? [];

        await Assert.That(types.Count).IsEqualTo(32 + NewFinalTypes.Length);
        var newTypes = types.Where(t => NewFinalTypes.Contains(t.TypeId.Name)).ToList();
        await Assert.That(newTypes.Count).IsEqualTo(NewFinalTypes.Length);
        await Assert.That(newTypes.All(t => t.IsFinal && (t.Derivable is null or CkDerivableDto.Model))).IsTrue();
        // AB#8595 (4.17.0) adds four, AB#8596 (4.18.0) three, AB#9050 (4.19.0) two method result records; they are answers, not extension points, and keep the
        // ckLanguage 2 default derivable: Model. Every record that existed before 4.17.0 stays derivable everywhere.
        // 4.30.0 adds the final records WorkloadConfigFile and WorkloadSecretProjection with the default derivable: Model.
        string[] modelOnlyRecords = [.. MethodResultRecords, .. NewFinalRecords];
        await Assert.That(records.Count).IsEqualTo(8 + modelOnlyRecords.Length);
        var newRecords = records.Where(r => modelOnlyRecords.Contains(r.RecordId.Name)).ToList();
        await Assert.That(newRecords.Count).IsEqualTo(modelOnlyRecords.Length);
        await Assert.That(newRecords.All(r => r.Derivable is null or CkDerivableDto.Model)).IsTrue();
        var notDerivable = types.Where(t => !NewFinalTypes.Contains(t.TypeId.Name) && t.Derivable != CkDerivableDto.Any).Select(t => t.TypeId.Name)
            .Concat(records.Where(r => !modelOnlyRecords.Contains(r.RecordId.Name) && r.Derivable != CkDerivableDto.Any)
                .Select(r => r.RecordId.Name))
            .ToList();
        await Assert.That(notDerivable).IsEmpty();
    }

    /// <summary>
    ///     Types implement a System interface only where they already carried its members with the required multiplicity
    ///     (row T2, Minor). Left out on purpose: Pipeline (Enabled optional), DeployableEntity/EnergyCommunityConfiguration/
    ///     DataPointMapping for Named-1 (Name optional), SecretDefault (platform-only entity, kept out of cross-type
    ///     interface queries) and Hierarchical-1 (DataFlow has no ParentChild role).
    /// </summary>
    [Test]
    public async Task TypesImplement_TheSystemInterfacesTheyAlreadySatisfied()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        var implemented = (root.Types ?? [])
            .Where(t => t.Implements is { Count: > 0 })
            .ToDictionary(t => t.TypeId.Name,
                t => t.Implements!.Select(i => $"{i.ModelId.Name}/{i.ElementId.Name}").OrderBy(n => n, StringComparer.Ordinal).ToList());

        var expected = new Dictionary<string, List<string>>
        {
            ["DataFlow"] = ["System/Describable", "System/Named"],
            ["LentAdapterPool"] = ["System/Describable", "System/Named"],
            ["DeployableEntity"] = ["System/Describable"],
            ["PipelineTrigger"] = ["System/Enableable"],
            ["DataPointMapping"] = ["System/Enableable"]
        };

        await Assert.That(implemented.Keys.OrderBy(k => k, StringComparer.Ordinal))
            .IsEquivalentTo(expected.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var (typeName, interfaces) in expected)
        {
            await Assert.That(implemented[typeName]).IsEquivalentTo(interfaces).Because(typeName);
        }
    }

    /// <summary>
    ///     The only tightened attribute is <c>SecretDefault.Value</c> (Hidden, row T7a, acknowledged in the published 4.16.0): the
    ///     controller writes it through its repository only. The configuration credentials stay ReadWrite because Refinery
    ///     Studio writes them through the generic GraphQL update, and service-written state stays ReadWrite because a
    ///     ReadOnly on an attribute that is not securitySensitive is a MAJOR (row T7). Any further tightening is a
    ///     deliberate, versioned decision that must update this test.
    /// </summary>
    [Test]
    public async Task OnlyTheDeclaredAttributes_AreTightened_AndSecretDefaultValueIsSecuritySensitive()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        var tightened = (root.Types ?? [])
            .SelectMany(t => (t.Attributes ?? []).Select(a => (Type: t.TypeId.Name, Attribute: a)))
            .Concat((root.Records ?? []).SelectMany(r =>
                (r.Attributes ?? []).Select(a => (Type: r.RecordId.Name, Attribute: a))))
            .Where(x => x.Attribute.Access is not null && x.Attribute.Access != CkAttributeAccessDto.ReadWrite)
            .Select(x => $"{x.Type}.{x.Attribute.AttributeName}:{x.Attribute.Access}")
            .ToList();
        // AB#10273 (4.23.0): DeployedChartVersion is new and MethodOnly from its first version (no tightening of a
        // published attribute): only the controller writes it, so the version MCP records cannot be forged.
        // 4.29.0: AgentHostWorkload.HostClientId is new and MethodOnly from its first version as well: only the
        // controller writes it, so a tenant writer cannot point the AI service's enrolment check at another client.
        await Assert.That(tightened).IsEquivalentTo(new[]
        {
            "SecretDefault.Value:Hidden", "DeployableWorkload.DeployedChartVersion:MethodOnly",
            "AgentHostWorkload.HostClientId:MethodOnly"
        });

        var sensitive = (root.Attributes ?? []).Where(a => a.SecuritySensitive == true)
            .Select(a => a.AttributeId.Name).ToList();
        // AB#9308: ProviderEndpoint (AiConfiguration, 4.20.0) carries the marker from its first published version on,
        // so a later tightening is not a MAJOR (row T7a). McpAccessToken (McpConfiguration, 4.28.0) likewise from its
        // first version.
        await Assert.That(sensitive).IsEquivalentTo(new[] { "SecretDefaultValue", "ProviderEndpoint", "McpAccessToken" });
    }

    /// <summary>
    ///     An acknowledgement is valid for one release only - keeping it fails the compile gate with OCTO-CK204 against the
    ///     published baseline (4.17.0 to 4.21.0 carried none). 4.22.0 acknowledged exactly its two writeAccess blocks (row T8);
    ///     4.23.0 (AB#10273), 4.24.0 (AB#9387) and 4.25.0 (AB#10362), all purely additive, carry none. 4.26.0
    ///     acknowledged exactly the two widened method role lists (row M12 looser). 4.27.0, purely additive (the type
    ///     PipelineRoleGrant), carries none. 4.28.0 (the optional AiConfiguration.BaseUrl and the type McpConfiguration)
    ///     is purely additive and carries none. A new acknowledgement is a deliberate decision that updates this test.
    /// </summary>
    [Test]
    public async Task The4_28_0Release_CarriesNoAcknowledgement()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        var acknowledged = root.Compatibility?.Acknowledge ?? [];
        await Assert.That(acknowledged.Select(a => a.Change).ToList()).IsEmpty();
    }

    /// <summary>
    ///     The narrow CD role <c>WorkloadDeployment</c> is accepted by exactly two methods,
    ///     <c>DeployableWorkload.SetChartVersion-1</c> and <c>Deploy-1</c> (inherited by Adapter, Application and AdapterPool),
    ///     in addition to <c>CommunicationManagement</c>. Every other method of the model declares exactly
    ///     <c>[ CommunicationManagement ]</c>. Widening another method is row M12 (an acknowledgement) and updates this test.
    /// </summary>
    [Test]
    public async Task OnlySetChartVersionAndDeploy_AcceptWorkloadDeployment_EveryOtherMethodKeepsCommunicationManagement()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        var methods = (root.Types ?? [])
            .SelectMany(t => (t.Methods ?? []).Select(m => (Key: $"{t.TypeId.Name}.{m.MethodId}", Method: m)))
            .ToList();
        // the 22 methods the controller hosts (CommunicationMethodHost.Handlers)
        await Assert.That(methods.Count).IsEqualTo(22);

        string[] widened = ["DeployableWorkload.SetChartVersion-1", "DeployableWorkload.Deploy-1"];
        foreach (var (key, method) in methods)
        {
            var roles = (method.Authorization?.Roles ?? []).OrderBy(r => r, StringComparer.Ordinal).ToList();
            string[] expected = widened.Contains(key)
                ? ["CommunicationManagement", "WorkloadDeployment"]
                : ["CommunicationManagement"];
            await Assert.That(roles).IsEquivalentTo(expected).Because(key);
        }

        await Assert.That(methods.Count(m => widened.Contains(m.Key))).IsEqualTo(2);
    }

    /// <summary>
    ///     4.22.0: workloads and Helm repositories are written only by signed-in users and client-credentials
    ///     services. A pipeline session carries no principal kind and is refused (message 144), so no pipeline can rewrite a
    ///     workload's chart, values, image or ReceivesClusterSecrets, or its chart repository. The block sits on the abstract
    ///     base and is inherited by Adapter, Application and AdapterPool; a derived type may narrow it but never widen it,
    ///     so none declares its own. No other type of the model is restricted: a block elsewhere is a deliberate decision
    ///     that updates this test.
    /// </summary>
    [Test]
    public async Task WorkloadsAndHelmRepositories_AreWritableOnlyByInteractiveAndClientPrincipals()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        var restricted = (root.Types ?? []).Where(t => t.WriteAccess != null)
            .ToDictionary(t => t.TypeId.Name, t => t.WriteAccess!);
        await Assert.That(restricted.Keys).IsEquivalentTo(new[] { "DeployableWorkload", "HelmRepositoryConfiguration" });
        foreach (var (typeName, writeAccess) in restricted)
        {
            await Assert.That(writeAccess.Principals ?? []).IsEquivalentTo(new[] { "Interactive", "Client" })
                .Because(typeName);
            await Assert.That(writeAccess.Channels ?? []).IsEmpty().Because(typeName);
        }

        foreach (var derived in new[] { "Adapter", "Application", "AdapterPool" })
        {
            var type = (root.Types ?? []).Single(t => t.TypeId.Name == derived);
            await Assert.That(type.DerivedFromCkTypeId?.ToString()).Contains("DeployableWorkload").Because(derived);
        }
    }

    /// <summary>
    ///     AB#9308, 4.20.0: <c>AiConfiguration.ProviderEndpoint</c> is an optional Secret that seals the provider URL and the key
    ///     issued for it as one value, so existing AiConfigurations stay valid and the URL cannot be changed without the key
    ///     being supplied in the same write. 4.28.0 adds the plain optional <c>BaseUrl</c> next to the write-only
    ///     ApiKey, like the other configuration types: the residual redirect risk (a writer changes the URL and the stored
    ///     ApiKey is sent there) is an accepted decision until the platform-wide endpoint + Secret pairing. AiConfiguration
    ///     declares exactly the listed attributes, so a new attribute on this type is a deliberate decision that must update
    ///     this list.
    /// </summary>
    [Test]
    public async Task AiConfiguration_DeclaresTheOptionalSecretProviderEndpoint_AndThePlainBaseUrl_AndNothingElseNew()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        var aiConfiguration = (root.Types ?? []).Single(t => t.TypeId.Name == "AiConfiguration");
        var names = (aiConfiguration.Attributes ?? []).Select(a => a.AttributeName).ToList();
        await Assert.That(names).IsEquivalentTo(new[]
            { "ApiKey", "AiModel", "MaxTokens", "Temperature", "McpServerUrl", "BaseUrl", "ProviderEndpoint" });
        var providerEndpoint = (aiConfiguration.Attributes ?? []).Single(a => a.AttributeName == "ProviderEndpoint");
        await Assert.That(providerEndpoint.IsOptional).IsTrue();

        var definition = (root.Attributes ?? []).Single(a => a.AttributeId.Name == "ProviderEndpoint");
        await Assert.That(definition.ValueType).IsEqualTo(AttributeValueTypesDto.Secret);
        await Assert.That(definition.SecuritySensitive).IsTrue();

        // BaseUrl: a plain optional String, TenantOwned (kept on a blueprint re-apply, carried by ExportRt), not a secret.
        var baseUrl = (aiConfiguration.Attributes ?? []).Single(a => a.AttributeName == "BaseUrl");
        await Assert.That(baseUrl.IsOptional).IsTrue();
        var baseUrlDefinition = (root.Attributes ?? []).Single(a => a.AttributeId.Name == "BaseUrl");
        await Assert.That(baseUrlDefinition.ValueType).IsEqualTo(AttributeValueTypesDto.String);
        await Assert.That(baseUrlDefinition.Ownership).IsEqualTo(AttributeOwnershipDto.TenantOwned);
        await Assert.That(baseUrlDefinition.SecuritySensitive == true).IsFalse();
    }

    /// <summary>
    ///     4.28.0: McpConfiguration is the tenant admin's ceiling for MCP tool use of AI query nodes. Only the server URL is
    ///     mandatory; the identity, the delegation switch and the tool allow-list are optional, both switches default to
    ///     false (no delegation, no tools unless listed) and every attribute is TenantOwned and no secret except the optional
    ///     AccessToken, a write-only Secret (ownership Secret) like AiConfiguration.ApiKey; the service account's credential
    ///     stays in the referenced ServiceAccountConfiguration. Like every other configuration type it declares no
    ///     writeAccess block: the default writers apply.
    /// </summary>
    [Test]
    public async Task McpConfiguration_DeclaresServerIdentityAndToolCeiling_FailingClosedByDefault()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        var type = (root.Types ?? []).Single(t => t.TypeId.Name == "McpConfiguration");
        await Assert.That(type.WriteAccess).IsNull();
        await Assert.That(type.DerivedFromCkTypeId?.ToRtCkId().FullName).IsEqualTo("System/Configuration-1");
        var attributes = (type.Attributes ?? []).ToDictionary(a => a.AttributeName);
        await Assert.That(attributes.Keys).IsEquivalentTo(new[]
        {
            "ServerUrl", "ServiceAccountConfigurationName", "AccessToken", "AllowCallerDelegation", "AllowAllTools",
            "AllowedToolNames"
        });
        await Assert.That(attributes["ServerUrl"].IsOptional).IsFalse();
        foreach (var optional in new[]
                     { "ServiceAccountConfigurationName", "AccessToken", "AllowCallerDelegation", "AllowAllTools", "AllowedToolNames" })
        {
            await Assert.That(attributes[optional].IsOptional).IsTrue().Because(optional);
        }

        var definitions = (root.Attributes ?? []).ToDictionary(a => a.AttributeId.Name);
        var expectedTypes = new Dictionary<string, AttributeValueTypesDto>
        {
            ["McpConfigurationServerUrl"] = AttributeValueTypesDto.String,
            ["McpServiceAccountConfigurationName"] = AttributeValueTypesDto.String,
            ["McpAllowCallerDelegation"] = AttributeValueTypesDto.Boolean,
            ["McpAllowAllTools"] = AttributeValueTypesDto.Boolean,
            ["McpAllowedToolNames"] = AttributeValueTypesDto.StringArray
        };
        foreach (var (id, valueType) in expectedTypes)
        {
            await Assert.That(definitions[id].ValueType).IsEqualTo(valueType).Because(id);
            await Assert.That(definitions[id].Ownership).IsEqualTo(AttributeOwnershipDto.TenantOwned).Because(id);
            await Assert.That(definitions[id].SecuritySensitive == true).IsFalse().Because(id);
        }

        await Assert.That(definitions["McpAccessToken"].ValueType).IsEqualTo(AttributeValueTypesDto.Secret);
        await Assert.That(definitions["McpAccessToken"].Ownership).IsEqualTo(AttributeOwnershipDto.Secret);
        // Marked from its first published version, so a later tightening of its access is not a MAJOR (row T7a).
        await Assert.That(definitions["McpAccessToken"].SecuritySensitive).IsTrue();
        await Assert.That(definitions["McpAccessToken"].DefaultValues ?? []).IsEmpty();

        foreach (var flag in new[] { "McpAllowCallerDelegation", "McpAllowAllTools" })
        {
            await Assert.That((definitions[flag].DefaultValues ?? []).Select(v => v?.ToString()?.ToLowerInvariant() ?? string.Empty).ToList())
                .IsEquivalentTo(new[] { "false" }).Because(flag);
        }
    }

    /// <summary>
    ///     4.21.0: the password of PostgreSqlConfiguration is a Secret (never projected) and optional (never seeded),
    ///     the TLS mode is mandatory, and the strictest mode is key 0 because a mandatory enum that was never written reads
    ///     as key 0.
    /// </summary>
    [Test]
    public async Task PostgreSqlConfiguration_HasASecretPassword_AndAMandatoryTlsModeThatFailsClosed()
    {
        var root = await LoadEmbeddedSystemCommunicationAsync();

        var type = (root.Types ?? []).Single(t => t.TypeId.Name == "PostgreSqlConfiguration");
        var attributes = type.Attributes ?? [];
        await Assert.That(attributes.Select(a => a.AttributeName)).IsEquivalentTo(new[]
            { "Host", "Port", "Database", "Username", "Password", "TlsMode" });
        await Assert.That(attributes.Where(a => a.IsOptional).Select(a => a.AttributeName))
            .IsEquivalentTo(new[] { "Password" });

        var password = (root.Attributes ?? []).Single(a => a.AttributeId.Name == "Password");
        await Assert.That(password.ValueType).IsEqualTo(AttributeValueTypesDto.Secret);

        foreach (var name in new[] { "Database", "PostgreSqlTlsMode" })
        {
            var definition = (root.Attributes ?? []).Single(a => a.AttributeId.Name == name);
            await Assert.That(definition.Ownership).IsEqualTo(AttributeOwnershipDto.TenantOwned).Because(name);
        }

        var tlsMode = (root.Enums ?? []).Single(e => e.EnumId.Name == "PostgreSqlTlsMode");
        await Assert.That(tlsMode.Values.Select(v => $"{v.Key}:{v.Name}"))
            .IsEquivalentTo(new[] { "0:VerifyFull", "1:Require", "2:Disable" });
    }
}
