using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     The schema rewrite in front of the deploy-time validation: the generator's node union becomes a dispatch on
///     <c>type</c>, any other shape stays as it came, and a union that still refers back to itself more than once is
///     flagged, failing closed on a reference the check cannot resolve.
/// </summary>
internal class PipelineSchemaCompilerTests
{
    private static JsonObject Root(string defs) => JsonNode.Parse($$"""
        {
          "type": "object",
          "properties": { "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } },
          "$defs": { {{defs}} }
        }
        """)!.AsObject();

    private const string GeneratorUnion = """
        "TransformationNode": { "oneOf": [
          { "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "const": "A@1" } } },
          { "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "const": "B@1" },
            "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } }
        ] }
        """;

    private const string UnionWithoutDiscriminator = """
        "TransformationNode": { "oneOf": [
          { "type": "object", "properties": {
            "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } },
          { "type": "object", "properties": {
            "default": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } }
        ] }
        """;

    [Test]
    public async Task Compile_LeavesNoSchemaInTheGlobalRegistry()
    {
        using var definition = JsonDocument.Parse("""{ "transformations": [ { "type": "A@1" } ] }""");
        for (var call = 0; call < 3; call++)
        {
            var compiled = PipelineSchemaCompiler.Compile(GeneratorShapedPipelineSchema.Build());
            compiled.Schema.Evaluate(definition.RootElement);

            await Assert.That(SchemaRegistry.Global.Get(compiled.Schema.BaseUri)).IsNull();
        }
    }

    [Test]
    public async Task Discriminate_GeneratorUnion_BecomesADispatchOnType()
    {
        var root = Root(GeneratorUnion);

        await Assert.That(PipelineSchemaCompiler.Discriminate(root)).IsTrue();

        var node = root["$defs"]!["TransformationNode"]!.AsObject();
        await Assert.That(node["oneOf"]).IsNull();
        await Assert.That(node["properties"]!["type"]!["enum"]!.AsArray().Select(v => v!.GetValue<string>()))
            .IsEquivalentTo(["A@1", "B@1"]);
        await Assert.That(node["allOf"]!.AsArray().Count).IsEqualTo(2);
        await Assert.That(node["allOf"]![1]!["if"]!["properties"]!["type"]!["const"]!.GetValue<string>())
            .IsEqualTo("B@1");
    }

    [Test]
    [Arguments(UnionWithoutDiscriminator)]
    [Arguments("""
        "TransformationNode": { "oneOf": [
          { "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "const": "A@1" } } },
          { "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "const": "A@1" } } }
        ] }
        """)]
    [Arguments("""
        "TransformationNode": { "x-extra": true, "oneOf": [
          { "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "const": "A@1" } } }
        ] }
        """)]
    public async Task Discriminate_UnionOfAnotherShape_StaysAsItCame(string defs)
    {
        var root = Root(defs);
        var before = root.ToJsonString();

        await Assert.That(PipelineSchemaCompiler.Discriminate(root)).IsFalse();
        await Assert.That(root.ToJsonString()).IsEqualTo(before);
    }

    [Test]
    public async Task HasRecursiveUnions_TwoWaysBackToTheUnion_IsTrue()
    {
        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(Root(UnionWithoutDiscriminator))).IsTrue();
    }

    [Test]
    public async Task HasRecursiveUnions_OneWayBack_IsFalse()
    {
        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(Root(GeneratorUnion))).IsFalse();
    }

    [Test]
    public async Task HasRecursiveUnions_AfterTheDispatchRewrite_IsFalse()
    {
        var compiled = PipelineSchemaCompiler.Compile(Root(GeneratorUnion.Replace(
            """{ "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "const": "A@1" } } }""",
            """{ "type": "object", "required": ["type"], "properties": { "type": { "type": "string", "const": "A@1" }, "default": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } }"""))
            .ToJsonString());

        await Assert.That(compiled.Discriminated).IsTrue();
        await Assert.That(compiled.RecursiveUnions).IsFalse();
    }

    [Test]
    [Arguments("https://example.com/schema#/$defs/Node")]
    [Arguments("#")]
    [Arguments("#node-anchor")]
    public async Task HasRecursiveUnions_AReferenceTheCheckCannotResolve_CountsAsAWayBack(string reference)
    {
        var root = Root($$"""
            "TransformationNode": { "oneOf": [
              { "type": "object", "properties": {
                "transformations": { "type": "array", "items": { "$ref": "{{reference}}" } } } },
              { "type": "object", "properties": {
                "default": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } }
            ] }
            """);

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsTrue();
    }
}
