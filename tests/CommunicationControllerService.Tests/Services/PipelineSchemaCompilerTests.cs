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
    [NotInParallel(nameof(SchemaRegistry))]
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
    [Arguments("""{ "allOf": [ { "properties": { "n": { "$ref": "#/$defs/X" } } }, { "properties": { "n": { "$ref": "#/$defs/X" } } } ] }""")]
    [Arguments("""{ "properties": { "n": { "$ref": "#/$defs/X" } }, "allOf": [ { "properties": { "n": { "$ref": "#/$defs/X" } } } ] }""")]
    [Arguments("""{ "if": { "properties": { "n": { "$ref": "#/$defs/X" } } }, "then": { "properties": { "n": { "$ref": "#/$defs/X" } } } }""")]
    [Arguments("""{ "properties": { "n": { "$ref": "#/$defs/X" } }, "else": { "properties": { "n": { "$ref": "#/$defs/X" } } } }""")]
    [Arguments("""{ "properties": { "n": { "$ref": "#/$defs/X" } }, "dependentSchemas": { "n": { "properties": { "n": { "$ref": "#/$defs/X" } } } } }""")]
    [Arguments("""{ "properties": { "n": { "$ref": "#/$defs/X" } }, "not": { "properties": { "n": { "$ref": "#/$defs/X" } } } }""")]
    [Arguments("""{ "properties": { "n": { "$ref": "#/$defs/X" } }, "patternProperties": { "^n": { "$ref": "#/$defs/X" } } }""")]
    [Arguments("""{ "properties": { "n": { "$ref": "#/$defs/X" } }, "additionalProperties": { "$ref": "#/$defs/X" }, "allOf": [ { "additionalProperties": { "$ref": "#/$defs/X" } } ] }""")]
    [Arguments("""{ "items": { "$ref": "#/$defs/X" }, "contains": { "$ref": "#/$defs/X" } }""")]
    [Arguments("""{ "properties": { "n": { "allOf": [ { "oneOf": [ { "type": "null" }, { "$ref": "#/$defs/X" } ] }, { "oneOf": [ { "type": "null" }, { "$ref": "#/$defs/X" } ] } ] } } }""")]
    [Arguments("""{ "properties": { "n": { "$ref": "#/$defs/Y" } }, "allOf": [ { "properties": { "n": { "properties": { "m": { "$ref": "#/$defs/X" } } } } } ] }""")]
    public async Task HasRecursiveUnions_ASelfReferenceAppliedTwiceToTheSameChild_IsTrue(string definition)
    {
        var root = JsonNode.Parse($$"""
            { "properties": { "root": { "$ref": "#/$defs/X" } },
              "$defs": { "X": {{definition}}, "Y": { "properties": { "m": { "$ref": "#/$defs/X" } } } } }
            """)!.AsObject();

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsTrue();
    }

    [Test]
    [Arguments("""{ "allOf": [ { "$ref": "#/$defs/X" } ] }""")]
    [Arguments("""{ "$ref": "#/$defs/Y" }""")]
    [Arguments("""{ "allOf": [ { "$ref": "#/$defs/X/allOf/0" } ] }""")]
    [Arguments("""{ "anyOf": [ { "$dynamicRef": "#node" }, { "type": "null" } ] }""")]
    [Arguments("""{ "allOf": [ { "$ref": "#/$defs/Missing" } ] }""")]
    public async Task HasRecursiveUnions_ASelfReferenceThatNeverDescends_IsTrue(string definition)
    {
        var root = JsonNode.Parse($$"""
            { "properties": { "root": { "$ref": "#/$defs/X" } },
              "$defs": { "X": {{definition}}, "Y": { "anyOf": [ { "$ref": "#/$defs/X" }, { "type": "null" } ] } } }
            """)!.AsObject();

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsTrue();
    }

    [Test]
    [Arguments("""{ "properties": { "left": { "$ref": "#/$defs/X" }, "right": { "$ref": "#/$defs/X" } } }""")]
    [Arguments("""{ "if": { "required": ["k"] }, "then": { "properties": { "n": { "$ref": "#/$defs/X" } } }, "else": { "properties": { "n": { "$ref": "#/$defs/X" } } } }""")]
    [Arguments("""{ "properties": { "n": { "oneOf": [ { "type": "null" }, { "$ref": "#/$defs/X" } ] } } }""")]
    [Arguments("""{ "items": { "$ref": "#/$defs/X" }, "properties": { "n": { "$ref": "#/$defs/X" } } }""")]
    public async Task HasRecursiveUnions_SelfReferencesOnDifferentChildrenOrExclusiveBranches_IsFalse(string definition)
    {
        var root = JsonNode.Parse($$"""
            { "properties": { "root": { "$ref": "#/$defs/X" } }, "$defs": { "X": {{definition}} } }
            """)!.AsObject();

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsFalse();
    }

    [Test]
    [Arguments("""{ "$id": "urn:r", "$ref": "#/$defs/N", "$defs": { "N": { "properties": { "c": { "allOf": [ { "$ref": "#/$defs/N" }, { "$ref": "#/$defs/N" } ] } } } } }""")]
    [Arguments("""{ "$id": "urn:r", "$ref": "#/$defs/N", "$defs": { "N": { "allOf": [ { "$ref": "#/$defs/N" } ] } } }""")]
    [Arguments("""{ "properties": { "c": { "$anchor": "node", "type": "object" } } }""")]
    [Arguments("""{ "allOf": [ { "$dynamicAnchor": "node" } ] }""")]
    [Arguments("""{ "items": { "$recursiveAnchor": true } }""")]
    public async Task HasRecursiveUnions_AResourceOrAnchorBelowTheRoot_IsTrue(string resource)
    {
        var root = JsonNode.Parse($$"""
            { "properties": { "root": { "$ref": "#/$defs/R" } },
              "$defs": { "N": { "type": "object" }, "R": {{resource}} } }
            """)!.AsObject();

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsTrue();
    }

    [Test]
    [Arguments("""{ "properties": { "c": { "$ref": "#/$defs/X/properties/c" } } }""")]
    [Arguments("""{ "properties": { "c": { "$ref": "#/$defs/X/$defs/N" } }, "$defs": { "N": { "properties": { "c": { "allOf": [ { "$ref": "#/$defs/X/$defs/N" }, { "$ref": "#/$defs/X/$defs/N" } ] } } } } }""")]
    [Arguments("""{ "items": { "$recursiveRef": "#" } }""")]
    [Arguments("""{ "properties": { "c": { "$ref": "#" } } }""")]
    public async Task HasRecursiveUnions_AReferenceThatNamesNoDefinitionOfTheRoot_IsTrue(string definition)
    {
        var root = JsonNode.Parse($$"""
            { "properties": { "root": { "$ref": "#/$defs/X" } }, "$defs": { "X": {{definition}} } }
            """)!.AsObject();

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsTrue();
    }

    [Test]
    public async Task HasRecursiveUnions_AReferenceToAMissingDefinitionBelowAProperty_IsFalse()
    {
        var root = JsonNode.Parse("""
            { "properties": { "transformations": { "$ref": "#/$defs/Missing" } }, "$defs": { "X": { "type": "object" } } }
            """)!.AsObject();

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsFalse();
    }

    [Test]
    public async Task HasRecursiveUnions_AnIdAtTheRootOrAsData_IsFalse()
    {
        var root = JsonNode.Parse("""
            { "$id": "urn:pipeline", "properties": {
                "$id": { "type": "string", "default": { "$id": "x" } },
                "c": { "const": { "$anchor": "data" } } } }
            """)!.AsObject();

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsFalse();
    }

    [Test]
    [Arguments("""{ "properties": { "transformations": { "$ref": "https://remote.example/node.json" } } }""")]
    [Arguments("""{ "properties": { "transformations": { "$ref": "node.json#/$defs/Node" } } }""")]
    [Arguments("""{ "properties": { "transformations": { "$dynamicRef": "https://remote.example/node.json" } } }""")]
    [Arguments("""{ "$schema": "https://remote.example/meta.json", "type": "object" }""")]
    [NotInParallel(nameof(SchemaRegistry))]
    public async Task Compile_AReferenceOutsideTheSchema_IsRefusedBeforeAnythingIsFetched(string schema)
    {
        var fetched = new List<Uri>();
        var previous = SchemaRegistry.Global.Fetch;
        SchemaRegistry.Global.Fetch = (uri, _) =>
        {
            lock (fetched)
            {
                fetched.Add(uri);
            }

            return JsonSchema.FromText("""{ "type": "object" }""");
        };
        try
        {
            await Assert.That(() => PipelineSchemaCompiler.Compile(schema)).Throws<InvalidOperationException>();
            await Assert.That(fetched).IsEmpty();
        }
        finally
        {
            SchemaRegistry.Global.Fetch = previous;
        }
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
