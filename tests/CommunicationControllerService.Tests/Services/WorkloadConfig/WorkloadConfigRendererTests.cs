using Meshmakers.Octo.Backend.CommunicationControllerServices.Services.WorkloadConfig;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services.WorkloadConfig;

/// <summary>
///     The renderer of workload config files: entity placeholders, escaping by file type, and the rule that no SECRET
///     value ever ends up in a rendered file or in an error message.
/// </summary>
internal class WorkloadConfigRendererTests
{
    private const string SecretValue = "s3cr3t-Value-never-rendered";

    private sealed class FakeEntity : IConfigEntityAttributes
    {
        private readonly Dictionary<string, ConfigAttributeLookup> _attributes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = new(ConfigAttributeKind.Scalar, "Site A", "Name"),
            ["Port"] = new(ConfigAttributeKind.Scalar, 5880, "Port"),
            ["Enabled"] = new(ConfigAttributeKind.Scalar, true, "Enabled"),
            ["Note"] = new(ConfigAttributeKind.Scalar, null, "Note"),
            ["ApiKey"] = new(ConfigAttributeKind.Secret, SecretValue, "ApiKey"),
            ["Internal"] = new(ConfigAttributeKind.Hidden, null, "Internal"),
            ["Address"] = new(ConfigAttributeKind.Composite, null, "Address"),
            ["Address.City"] = new(ConfigAttributeKind.Scalar, "Graz", "Address.City"),
            ["Creds"] = new(ConfigAttributeKind.CompositeWithSecret, null, "Creds"),
            ["Creds.User"] = new(ConfigAttributeKind.Scalar, "svc", "Creds.User"),
            ["Creds.Password"] = new(ConfigAttributeKind.Secret, SecretValue, "Creds.Password"),
        };

        public string Injected { get; init; } = string.Empty;

        public ConfigAttributeLookup Lookup(IReadOnlyList<string> path)
        {
            var key = string.Join('.', path);
            if (key.Equals("Injected", StringComparison.OrdinalIgnoreCase))
            {
                return new ConfigAttributeLookup(ConfigAttributeKind.Scalar, Injected, "Injected");
            }

            return _attributes.TryGetValue(key, out var found)
                ? found
                : new ConfigAttributeLookup(ConfigAttributeKind.Unknown, null, key);
        }
    }

    private static string? ResolveOther(string placeholder) =>
        placeholder == "{{service.AUTHORITY}}" ? "https://identity.example" :
        placeholder == "{{context.tenantId}}" ? "tenant-a" : null;

    private static WorkloadConfigRenderResult Render(string template, WorkloadConfigFileType type,
        FakeEntity? entity = null) =>
        WorkloadConfigRenderer.Render(template, type, entity ?? new FakeEntity(), ResolveOther);

    [Test]
    public async Task Json_RendersEntityScalarsAndOtherPlaceholders()
    {
        var result = Render(
            """{"name": "{{entity.Name}}", "port": {{entity.Port}}, "on": {{ entity.Enabled }}, "city": "{{entity.Address.City}}", "auth": "{{service.AUTHORITY}}", "tenant": "{{context.tenantId}}"}""",
            WorkloadConfigFileType.Json);

        await Assert.That(result.Error).IsNull();
        await Assert.That(result.Content).IsEqualTo(
            """{"name": "Site A", "port": 5880, "on": true, "city": "Graz", "auth": "https://identity.example", "tenant": "tenant-a"}""");
    }

    [Test]
    public async Task CamelCaseAttributeName_IsAccepted()
    {
        var result = Render("name={{entity.name}}", WorkloadConfigFileType.Text);

        await Assert.That(result.Content).IsEqualTo("name=Site A");
    }

    // Abuse case 1: a SECRET attribute in the template.
    [Test]
    public async Task SecretAttribute_FailsAndNamesNoValue()
    {
        var result = Render("""{"key": "{{entity.ApiKey}}"}""", WorkloadConfigFileType.Json);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Content).IsNull();
        await Assert.That(result.Error!).Contains("ApiKey");
        await Assert.That(result.Error!).Contains("SECRET");
        await Assert.That(result.Error!).DoesNotContain(SecretValue);
    }

    // Abuse case 2: a SECRET member of a record.
    [Test]
    public async Task SecretRecordMember_Fails()
    {
        var result = Render("user={{entity.Creds.User}} pw={{entity.Creds.Password}}", WorkloadConfigFileType.Text);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Error!).Contains("Creds.Password");
        await Assert.That(result.Error!).DoesNotContain(SecretValue);
    }

    // Abuse case 3: a whole record that holds a SECRET member.
    [Test]
    public async Task RecordWithSecretMember_Fails()
    {
        var result = Render("creds={{entity.Creds}}", WorkloadConfigFileType.Text);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Error!).Contains("SECRET member");
    }

    [Test]
    public async Task HiddenAttribute_Fails()
    {
        var result = Render("x={{entity.Internal}}", WorkloadConfigFileType.Text);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Error!).Contains("not readable outside CK methods");
    }

    [Test]
    public async Task CompositeAttribute_Fails()
    {
        var result = Render("x={{entity.Address}}", WorkloadConfigFileType.Text);

        await Assert.That(result.Error!).Contains("not a single value");
    }

    [Test]
    [Arguments("x={{entity.Missing}}", "no attribute 'Missing'")]
    [Arguments("x={{entity.Note}}", "has no value")]
    [Arguments("x={{service.UNKNOWN}}", "is unknown")]
    [Arguments("x={{whatever}}", "is unknown")]
    [Arguments("x={{entity.a.b.c}}", "not a valid entity reference")]
    public async Task UnresolvablePlaceholder_Fails(string template, string expected)
    {
        var result = Render(template, WorkloadConfigFileType.Text);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Error!).Contains(expected);
    }

    // Abuse case 10: an inserted value cannot break out of its JSON string or YAML scalar, and is not expanded again.
    [Test]
    public async Task Json_InsertedValueCannotEndItsString()
    {
        var entity = new FakeEntity { Injected = "x\", \"admin\": true, \"y\": \"\n{{entity.ApiKey}}" };

        var result = Render("""{"value": "{{entity.Injected}}"}""", WorkloadConfigFileType.Json, entity);

        await Assert.That(result.Error).IsNull();
        using var doc = System.Text.Json.JsonDocument.Parse(result.Content!);
        await Assert.That(doc.RootElement.EnumerateObject().Count()).IsEqualTo(1);
        await Assert.That(doc.RootElement.GetProperty("value").GetString()).IsEqualTo(entity.Injected);
        await Assert.That(result.Content!).DoesNotContain(SecretValue);
    }

    [Test]
    public async Task Yaml_InsertedValueStaysOneScalar()
    {
        var entity = new FakeEntity { Injected = "a\nadmin: true\n- b: {{entity.ApiKey}}" };

        var result = Render("value: {{entity.Injected}}\nother: 1\n", WorkloadConfigFileType.Yaml, entity);

        await Assert.That(result.Error).IsNull();
        var stream = new YamlDotNet.RepresentationModel.YamlStream();
        stream.Load(new StringReader(result.Content!));
        var root = (YamlDotNet.RepresentationModel.YamlMappingNode)stream.Documents[0].RootNode;
        await Assert.That(root.Children.Count).IsEqualTo(2);
        await Assert.That(((YamlDotNet.RepresentationModel.YamlScalarNode)root.Children[
            new YamlDotNet.RepresentationModel.YamlScalarNode("value")]).Value).IsEqualTo(entity.Injected);
        await Assert.That(result.Content!).DoesNotContain(SecretValue);
    }

    [Test]
    public async Task Text_InsertsRawAndNeverExpandsTwice()
    {
        var entity = new FakeEntity { Injected = "{{service.AUTHORITY}}" };

        var result = Render("v={{entity.Injected}}", WorkloadConfigFileType.Text, entity);

        await Assert.That(result.Content).IsEqualTo("v={{service.AUTHORITY}}");
    }

    [Test]
    public async Task Json_UnquotedStringValue_FailsTheParseCheck()
    {
        var result = Render("""{"name": {{entity.Name}}}""", WorkloadConfigFileType.Json);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Error!).Contains("not valid JSON");
        await Assert.That(result.Error!).DoesNotContain("Site A");
    }

    [Test]
    public async Task Yaml_InvalidDocument_FailsTheParseCheck()
    {
        var result = Render("a: [1, 2\nb: {{entity.Name}}", WorkloadConfigFileType.Yaml);

        await Assert.That(result.Error!).Contains("not valid YAML");
    }

    [Test]
    public async Task EmptyTemplate_Fails()
    {
        var result = Render("  ", WorkloadConfigFileType.Text);

        await Assert.That(result.Error!).Contains("empty");
    }
}
