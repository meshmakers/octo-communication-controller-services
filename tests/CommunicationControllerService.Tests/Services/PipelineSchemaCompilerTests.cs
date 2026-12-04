using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
            compiled.Schema!.Evaluate(definition.RootElement);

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
    [Arguments("""{ "required": ["type"], "properties": { "type": { "const": "a#" } } }""", true)]
    [Arguments("""{ "type": "object", "required": ["type"], "properties": { "type": { "const": "same" } } }""", true)]
    [Arguments("""{ "type": "object", "properties": { "type": { "const": "a#" } } }""", true)]
    [Arguments("""{ "type": "object", "required": ["kind"], "properties": { "type": { "const": "a#" } } }""", true)]
    [Arguments("""{ "type": "object", "required": ["p#"], "properties": { "p#": { "const": "a" } } }""", true)]
    [Arguments("""{ "type": "object", "required": ["type"], "properties": { "type": { "const": "a#" } } }""", false)]
    public async Task HasRecursiveUnions_ADispatchOnAnArray_CountsAsExclusiveOnlyForObjectsWithDistinctRequiredConsts(
        string condition, bool recursive)
    {
        var branches = string.Join(", ", Enumerable.Range(1, 3).Select(i => $$"""
            { "if": {{condition.Replace("#", i.ToString())}}, "then": { "items": { "$ref": "#/$defs/N" } } }
            """));
        var root = JsonNode.Parse($$"""
            { "properties": { "root": { "$ref": "#/$defs/N" } },
              "$defs": { "N": { "properties": { "transformations": { "$ref": "#/$defs/A" } } },
                         "A": { "allOf": [ {{branches}} ] } } }
            """)!.AsObject();

        await Assert.That(PipelineSchemaCompiler.HasRecursiveUnions(root)).IsEqualTo(recursive);
    }

    [Test]
    public async Task Discriminate_EveryIfOfTheDispatch_RequiresAnObject()
    {
        var root = Root(GeneratorUnion);

        PipelineSchemaCompiler.Discriminate(root);

        var conditions = root["$defs"]!["TransformationNode"]!["allOf"]!.AsArray()
            .Select(b => b!["if"]!["type"]?.GetValue<string>() ?? "<missing>");
        await Assert.That(conditions).IsEquivalentTo(["object", "object"]);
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
    [Arguments("""{ "$schema": "https://json-schema.org/draft/2020-12/meta/core", "type": "object" }""")]
    [Arguments("""{ "$schema": "http://json-schema.org/draft/2020-12/schema", "type": "object" }""")]
    [Arguments("""{ "$schema": "https://json-schema.org/unknown-draft/schema", "type": "object" }""")]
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
    public async Task Compile_ASchemaWithARecursiveUnion_IsNotBuilt()
    {
        var compiled = PipelineSchemaCompiler.Compile(Root(UnionWithoutDiscriminator).ToJsonString());

        await Assert.That(compiled.RecursiveUnions).IsTrue();
        await Assert.That(compiled.Schema).IsNull();
    }

    [Test]
    [Arguments("""
        { "properties": { "root": { "$ref": "#/$defs/N" } },
          "$defs": { "N": { "type": "object" }, "N": { "allOf": [ { "$ref": "#/$defs/N" } ] } } }
        """)]
    [Arguments("""
        { "properties": { "root": { "$ref": "#/$defs/N" } },
          "$defs": { "N": { "allOf": [ { "$ref": "#/$defs/N" } ], "allOf": [ { "type": "object" } ] } } }
        """)]
    public async Task Compile_ASchemaWithADuplicateKey_IsRefused(string schema)
    {
        await Assert.That(() => PipelineSchemaCompiler.Compile(schema)).Throws<JsonException>();
    }

    [Test]
    public async Task Compile_EveryRegexTheBuiltSchemaHolds_UsesTheNonBacktrackingEngine()
    {
        var compiled = PipelineSchemaCompiler.Compile("""
            { "properties": { "transformations": { "items": { "$ref": "#/$defs/N" } } },
              "$defs": { "N": { "properties": { "v": { "pattern": "^a+$" } },
                "patternProperties": { "^x": { "type": "integer" } }, "additionalProperties": false } } }
            """);

        var regexesByKeyword = new Dictionary<string, List<Regex>>();
        var seen = new HashSet<JsonSchemaNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<JsonSchemaNode>([compiled.Schema!.Root]);
        while (pending.TryPop(out var node))
        {
            if (!seen.Add(node))
            {
                continue;
            }

            foreach (var keyword in node.Keywords)
            {
                List<Regex> regexes = keyword.Value switch
                {
                    Regex regex => [regex],
                    Dictionary<string, Regex> map => [.. map.Values],
                    null => [],
                    var other => [.. other.GetType().GetProperty("PatternProperties")?.GetValue(other) as Regex[] ?? []]
                };
                if (regexes.Count > 0 && !regexesByKeyword.TryAdd(keyword.Handler.Name, regexes))
                {
                    regexesByKeyword[keyword.Handler.Name].AddRange(regexes);
                }

                foreach (var subschema in keyword.Subschemas)
                {
                    pending.Push(subschema);
                }
            }
        }

        await Assert.That(regexesByKeyword.Keys.Order())
            .IsEquivalentTo(new[] { "additionalProperties", "pattern", "patternProperties" });
        await Assert.That(regexesByKeyword.Values.SelectMany(r => r)
            .All(r => r.Options.HasFlag(RegexOptions.NonBacktracking))).IsTrue();
    }

    private static string ChainedDefinitions(int count, Func<int, string> definition)
    {
        var defs = string.Join(", ", Enumerable.Range(0, count).Select(k => $"\"D{k}\": {definition(k)}"));
        return $$"""
            { "properties": { "transformations": { "type": "array", "items": { "$ref": "#/$defs/D0" } } },
              "$defs": { {{defs}}, "D{{count}}": { "type": "object" } } }
            """;
    }

    private static string InPlaceLink(int k) => $$"""{ "allOf": [ { "$ref": "#/$defs/D{{k + 1}}" } ] }""";

    private static async Task AssertLimitRefusal(string schema, string limitText)
    {
        var refusal = await Assert.That(() => PipelineSchemaCompiler.Compile(schema))
            .Throws<PipelineDefinitionLimitExceededException>();
        await Assert.That(refusal!.Message).StartsWith(PipelineDefinitionLimits.RefusedCode);
        await Assert.That(refusal.Message).Contains(limitText);
    }

    [Test]
    public async Task Compile_ASchemaLongerThanTheLimit_IsRefused()
    {
        var schema = $$"""{ "description": "{{new string('x', PipelineSchemaCompiler.MaxSchemaLength)}}" }""";

        await AssertLimitRefusal(schema, $"the limit is {PipelineSchemaCompiler.MaxSchemaLength}");
    }

    [Test]
    public async Task Compile_TenThousandDefinitionsChainedInPlace_AreRefused()
    {
        await AssertLimitRefusal(ChainedDefinitions(10_000, InPlaceLink),
            $"definitions; the limit is {PipelineSchemaCompiler.MaxDefinitions}");
    }

    [Test]
    public async Task Compile_MoreReferencesThanTheLimit_AreRefused()
    {
        var properties = string.Join(", ", Enumerable.Range(0, PipelineSchemaCompiler.MaxReferences + 1)
            .Select(i => $"\"p{i}\": {{ \"$ref\": \"#/$defs/X\" }}"));
        var schema = $$"""{ "properties": { {{properties}} }, "$defs": { "X": { "type": "object" } } }""";

        await AssertLimitRefusal(schema, $"references; the limit is {PipelineSchemaCompiler.MaxReferences}");
    }

    [Test]
    public async Task Compile_AnInPlaceChainLongerThanTheLimit_IsRefused()
    {
        await AssertLimitRefusal(ChainedDefinitions(PipelineSchemaCompiler.MaxInPlaceReferenceChain, InPlaceLink),
            $"the limit is {PipelineSchemaCompiler.MaxInPlaceReferenceChain}");
    }

    [Test]
    public async Task Compile_AnInPlaceChainAtTheLimit_IsBuilt()
    {
        var compiled = PipelineSchemaCompiler.Compile(
            ChainedDefinitions(PipelineSchemaCompiler.MaxInPlaceReferenceChain - 1, InPlaceLink));

        await Assert.That(compiled.Schema).IsNotNull();
    }

    [Test]
    [Arguments("""{ "allOf": [ { "$ref": "#/$defs/D{0}" }, { "$ref": "#/$defs/D{0}" } ] }""")]
    [Arguments("""{ "properties": { "x": { "allOf": [ { "$ref": "#/$defs/D{0}" }, { "$ref": "#/$defs/D{0}" } ] } } }""")]
    public async Task Compile_ADefinitionAppliedTwicePerLevelOverFortyLevels_IsRefused(string link)
    {
        await AssertLimitRefusal(ChainedDefinitions(40, k => link.Replace("{0}", (k + 1).ToString())),
            $"more than {PipelineSchemaCompiler.MaxExpandedReferences} times");
    }

    [Test]
    public async Task Compile_ADefinitionReferredToTwiceOverFewLevels_IsBuilt()
    {
        var compiled = PipelineSchemaCompiler.Compile(ChainedDefinitions(8,
            k => $$"""{ "properties": { "x": { "allOf": [ { "$ref": "#/$defs/D{{k + 1}}" }, { "$ref": "#/$defs/D{{k + 1}}" } ] } } }"""));

        await Assert.That(compiled.Schema).IsNotNull();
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

    private static readonly string[] UnanalysedKeywords = ["propertyDependencies", "contentSchema"];

    private const string UnanalysedKeywordUse = "\"@K@\": @V@";

    private static string WithUnanalysedKeyword(string position, string keyword)
    {
        var value = keyword == "propertyDependencies"
            ? """{ "kind": { "a": { "required": ["x"] } } }"""
            : """{ "type": "object" }""";
        return position.Replace("@USE@", UnanalysedKeywordUse).Replace("@K@", keyword).Replace("@V@", value);
    }

    [Test]
    [Arguments("""{ "type": "object", @USE@ }""")]
    [Arguments("""{ "type": "object", "$defs": { "D": { "type": "object", @USE@ } } }""")]
    [Arguments("""{ "type": "object", "definitions": { "D": { "type": "object", @USE@ } } }""")]
    [Arguments("""{ "allOf": [ { "type": "object" }, { @USE@ } ] }""")]
    [Arguments("""{ "anyOf": [ { "type": "string" }, { @USE@ } ] }""")]
    [Arguments("""{ "oneOf": [ { "type": "string" }, { @USE@ } ] }""")]
    [Arguments("""{ "if": { @USE@ }, "then": { "type": "object" } }""")]
    [Arguments("""{ "if": { "type": "object" }, "then": { @USE@ }, "else": { "type": "array" } }""")]
    [Arguments("""{ "if": { "type": "object" }, "else": { @USE@ } }""")]
    [Arguments("""{ "type": "array", "items": { @USE@ } }""")]
    [Arguments("""{ "properties": { "transformations": { "type": "array", "items": { "properties": { "n": { @USE@ } } } } } }""")]
    [Arguments("""{ "patternProperties": { "^x": { @USE@ } } }""")]
    [Arguments("""{ "dependentSchemas": { "a": { "not": { @USE@ } } } }""")]
    [Arguments("""{ "$defs": { "D": { "allOf": [ { "$ref": "#/$defs/E" } ] }, "E": { "additionalProperties": { @USE@ } } } }""")]
    [Arguments("""{ "type": "array", "contains": { @USE@ } }""")]
    [Arguments("""{ "type": "array", "prefixItems": [ { "type": "string" }, { @USE@ } ] }""")]
    [Arguments("""{ "type": "object", "unevaluatedProperties": { @USE@ } }""")]
    [Arguments("""{ "type": "array", "unevaluatedItems": { @USE@ } }""")]
    [Arguments("""{ "type": "object", "propertyNames": { @USE@ } }""")]
    [Arguments("""{ "$schema": "http://json-schema.org/draft-07/schema#", "type": "array", "items": [ { "type": "string" } ], "additionalItems": { @USE@ } }""")]
    [Arguments("""{ "$schema": "http://json-schema.org/draft-07/schema#", "type": "array", "items": [ { "type": "string" }, { @USE@ } ] }""")]
    [Arguments("""{ "$schema": "http://json-schema.org/draft-07/schema#", "type": "object", "dependencies": { "a": ["b"], "c": { @USE@ } } }""")]
    [Arguments("""{ "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { "allOf": [ { @USE@ } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] } ] }""")]
    public async Task Compile_AKeywordTheAnalysisDoesNotFollow_IsRefusedAtAnySchemaPosition(string position)
    {
        foreach (var keyword in UnanalysedKeywords)
        {
            var schema = WithUnanalysedKeyword(position, keyword);

            await Assert.That(PipelineSchemaCompiler.UnanalysedKeyword(JsonNode.Parse(schema)!.AsObject()))
                .IsEqualTo(keyword);
            await Assert.That(() => PipelineSchemaCompiler.Compile(schema)).Throws<NotSupportedException>();
        }
    }

    [Test]
    [Arguments("https://json-schema.org/draft/2020-12/schema")]
    [Arguments("https://json-schema.org/draft/2019-09/schema")]
    [Arguments("http://json-schema.org/draft-07/schema#")]
    [Arguments("http://json-schema.org/draft-06/schema#")]
    [Arguments("https://json-schema.org/v1/2026")]
    public async Task Compile_AKeywordTheAnalysisDoesNotFollow_InAnAdmittedDialect_IsRefused(string metaSchema)
    {
        foreach (var keyword in UnanalysedKeywords)
        {
            var schema = WithUnanalysedKeyword(
                $$"""{ "$schema": "{{metaSchema}}", "type": "object", "properties": { "transformations": { "type": "array", "items": { @USE@ } } } }""",
                keyword);

            await Assert.That(() => PipelineSchemaCompiler.Compile(schema)).Throws<NotSupportedException>();
        }
    }

    private static readonly Dialect[] AdmittedDialects =
        [Dialect.Draft06, Dialect.Draft07, Dialect.Draft201909, Dialect.Draft202012, Dialect.V1_2026];

    private static readonly string[] SubschemaShapes =
    [
        """{ "type": "string" }""", """[ { "type": "string" } ]""", """{ "a": { "type": "string" } }""",
        """{ "a": { "b": { "type": "string" } } }"""
    ];

    private const string HiddenUnanalysedKeyword = """{ "propertyDependencies": { "a": { "b": { "type": "string" } } } }""";

    [Test]
    public async Task EveryKeywordTheLibraryBuildsASubschemaFor_IsWalkedOrRefused()
    {
        var names = typeof(JsonSchema).Assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IKeywordHandler).IsAssignableFrom(t))
            .Select(KeywordName)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var applicators = new HashSet<string>(StringComparer.Ordinal);
        var notWalked = new List<string>();

        foreach (var dialect in AdmittedDialects.Cast<Dialect?>().Append(null))
        foreach (var name in names)
        foreach (var shape in SubschemaShapes)
        {
            var schema = new JsonObject { [name] = JsonNode.Parse(shape) };
            if (dialect is not null)
            {
                schema["$schema"] = dialect.Id!.OriginalString;
            }

            JsonSchema built;
            try
            {
                built = JsonSchema.FromText(schema.ToJsonString(),
                    new BuildOptions { SchemaRegistry = new SchemaRegistry { Fetch = (_, _) => null } });
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var keyword in built.Root.Keywords.Where(k => k.Handler.Name == name))
            {
                foreach (var subschema in keyword.Subschemas ?? [])
                {
                    applicators.Add(name);
                    var probe = new JsonObject { [name] = WithHiddenKeywordAt(shape, name, subschema.RelativePath.ToString()) };
                    if (PipelineSchemaCompiler.UnanalysedKeyword(probe) is null)
                    {
                        notWalked.Add($"{dialect?.Id?.ToString() ?? "default"} {name} {subschema.RelativePath}");
                    }
                }
            }
        }

        await Assert.That(applicators).Contains("allOf");
        await Assert.That(applicators).Contains("properties");
        await Assert.That(applicators).Contains("contains");
        await Assert.That(applicators).Contains("additionalItems");
        await Assert.That(applicators).Contains("dependencies");
        await Assert.That(applicators).Contains("dependentSchemas");
        await Assert.That(notWalked).IsEmpty();
    }

    private static string? KeywordName(Type type)
    {
        try
        {
            var handler = type.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                ?? RuntimeHelpers.GetUninitializedObject(type);
            return ((IKeywordHandler)handler).Name;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static JsonNode WithHiddenKeywordAt(string shape, string keyword, string pointer)
    {
        var segments = pointer.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Replace("~1", "/").Replace("~0", "~"))
            .SkipWhile((s, i) => i == 0 && s == keyword)
            .ToArray();
        if (segments.Length == 0)
        {
            return JsonNode.Parse(HiddenUnanalysedKeyword)!;
        }

        var copy = JsonNode.Parse(shape)!;
        var parent = segments[..^1].Aggregate(copy, (node, s) => node is JsonArray a ? a[int.Parse(s)]! : node[s]!);
        if (parent is JsonArray array)
        {
            array[int.Parse(segments[^1])] = JsonNode.Parse(HiddenUnanalysedKeyword);
        }
        else
        {
            parent[segments[^1]] = JsonNode.Parse(HiddenUnanalysedKeyword);
        }

        return copy;
    }

    [Test]
    [Arguments("""{ "type": "object", "properties": { "@K@": { "type": "string" } } }""")]
    [Arguments("""{ "type": "object", "patternProperties": { "^@K@$": { "type": "string" } } }""")]
    [Arguments("""{ "type": "object", "$defs": { "@K@": { "type": "object" } }, "properties": { "x": { "$ref": "#/$defs/@K@" } } }""")]
    [Arguments("""{ "$schema": "http://json-schema.org/draft-07/schema#", "type": "object", "definitions": { "@K@": { "type": "object" } } }""")]
    [Arguments("""{ "type": "object", "required": ["@K@"] }""")]
    [Arguments("""{ "type": "object", "properties": { "kind": { "enum": ["@K@", "other"] } } }""")]
    [Arguments("""{ "type": "object", "properties": { "kind": { "const": { "@K@": { "type": "object" } } } } }""")]
    [Arguments("""{ "type": "object", "default": { "@K@": { "type": "object" } }, "examples": [ { "@K@": 1 } ] }""")]
    [Arguments("""{ "type": "object", "dependentRequired": { "@K@": ["a"] }, "propertyNames": { "not": { "const": "x" } } }""")]
    public async Task Compile_AKeywordNameTheAnalysisDoesNotFollow_InADataPosition_IsBuilt(string position)
    {
        foreach (var keyword in UnanalysedKeywords)
        {
            var schema = position.Replace("@K@", keyword);

            await Assert.That(PipelineSchemaCompiler.UnanalysedKeyword(JsonNode.Parse(schema)!.AsObject())).IsNull();
            await Assert.That(PipelineSchemaCompiler.Compile(schema).Schema).IsNotNull();
        }
    }
}
