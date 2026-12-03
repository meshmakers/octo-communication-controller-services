using System.Text;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     The deploy-time schema validation reads a caller-supplied definition, so it must stay within bounded
///     time and memory whatever the definition looks like, and refuse what is too large with a finding (never an
///     exception, never a crash of the controller). The schema is generator-shaped: a <c>oneOf</c> over every node
///     schema, with nested <c>transformations</c> referring back to it (the shape that once exhausted the MCP
///     process).
/// </summary>
internal class PipelineSchemaValidatorBoundsTests
{
    /// <summary>
    ///     A runaway guard, not a speed measurement: the allocation budget bounds the work, and a loaded machine
    ///     stretched a bounded validation of a few seconds to 18 s. The validation runs beside the test, so a
    ///     validation that never ends fails the test after this time instead of hanging it.
    /// </summary>
    private static readonly TimeSpan RunawayGuard = TimeSpan.FromSeconds(60);
    private const long AllocationBudget = 256L * 1024 * 1024;

    private readonly PipelineSchemaValidator _validator = new();
    private readonly string _schema = GeneratorShapedPipelineSchema.Build();

    private Task<(IReadOnlyList<string> Findings, long Allocated)> MeasureAsync(string definition)
    {
        return Task.Run(() => MeasureOnThisThread(definition)).WaitAsync(RunawayGuard);
    }

    private (IReadOnlyList<string> Findings, long Allocated) MeasureOnThisThread(string definition)
    {
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var findings = _validator.Validate(definition, _schema);
        return (findings, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
    }

    private static async Task AssertBounded(long allocated)
    {
        await Assert.That(allocated).IsLessThan(AllocationBudget);
    }

    private static async Task AssertRefusedWith(IReadOnlyList<string> findings, string limitText)
    {
        await Assert.That(findings).Count().IsEqualTo(1);
        await Assert.That(findings[0]).StartsWith(PipelineDefinitionLimits.RefusedCode);
        await Assert.That(findings[0]).Contains(limitText);
    }

    // ===== nested If@1 ==========================================================

    [Test]
    [Arguments(4)]
    [Arguments(8)]
    public async Task NestedIf_ValidDraft_IsValidatedWithinBounds(int depth)
    {
        var (findings, allocated) = await MeasureAsync(GeneratorShapedPipelineSchema.NestedIfDraft(depth));

        await Assert.That(findings).IsEmpty();
        await AssertBounded(allocated);
    }

    [Test]
    [Arguments(4)]
    [Arguments(8)]
    public async Task NestedIf_DraftInvalidAtTheDeepestLevel_IsValidatedWithinBounds(int depth)
    {
        var (findings, allocated) =
            await MeasureAsync(GeneratorShapedPipelineSchema.NestedIfDraft(depth, breakInnermost: true));

        await Assert.That(findings.Any(f => f.StartsWith(PipelineDefinitionLimits.RefusedCode))).IsFalse();
        await Assert.That(findings.Any(f => f.Contains("valueText"))).IsTrue();
        await AssertBounded(allocated);
    }

    [Test]
    public async Task InvalidRootNode_IsStillReported()
    {
        var (findings, _) = await MeasureAsync(GeneratorShapedPipelineSchema.NestedIfDraft(1, breakInnermost: true));

        await Assert.That(findings.Any(f => f.Contains("valueText"))).IsTrue();
        await Assert.That(findings.All(f => f.StartsWith("/transformations/"))).IsTrue();
    }

    // ===== limits before the evaluation =========================================

    [Test]
    public async Task NestingAboveTheLimit_IsRefusedBeforeEvaluation()
    {
        var draft = GeneratorShapedPipelineSchema.NestedIfDraft(PipelineDefinitionLimits.MaxNestingDepth + 1,
            siblings: 0);

        var (findings, allocated) = await MeasureAsync(draft);

        await AssertRefusedWith(findings, $"node lists more than {PipelineDefinitionLimits.MaxNestingDepth} levels");
        await AssertBounded(allocated);
    }

    [Test]
    public async Task NestingAtTheLimit_IsEvaluated()
    {
        // The If nodes fill levels 1 to n-1, the leaf of the innermost one is at level n.
        var draft = GeneratorShapedPipelineSchema.NestedIfDraft(PipelineDefinitionLimits.MaxNestingDepth - 1,
            siblings: 0);

        var (findings, _) = await MeasureAsync(draft);

        await Assert.That(findings).IsEmpty();
    }

    [Test]
    public async Task NodeMeasurement_FollowsSwitchCasesAndDefault()
    {
        var definition = System.Text.Json.Nodes.JsonNode.Parse("""
            {"transformations":[{"type":"Switch@1",
              "cases":[{"transformations":[{"type":"A@1","transformations":[{"type":"B@1"}]}]}],
              "default":[{"type":"C@1"}]}]}
            """);

        var (count, depth) = PipelineDefinitionLimits.MeasureNodes(definition, int.MaxValue, int.MaxValue);

        await Assert.That(count).IsEqualTo(4);
        await Assert.That(depth).IsEqualTo(3);
    }

    [Test]
    public async Task MoreNodesThanTheLimit_AreRefused()
    {
        var yaml = new StringBuilder("triggers:\n  - type: FromHttpRequest@2\n    path: /x\ntransformations:\n");
        for (var i = 0; i < PipelineDefinitionLimits.MaxPipelineNodes; i++)
        {
            yaml.Append("  - type: SetPrimitiveValue@1\n    valueText: v\n");
        }

        var (findings, allocated) = await MeasureAsync(yaml.ToString());

        await AssertRefusedWith(findings, $"more than {PipelineDefinitionLimits.MaxPipelineNodes} nodes");
        await AssertBounded(allocated);
    }

    [Test]
    public async Task DeepJsonOutsideTheNodeLists_IsRefusedAsAFinding()
    {
        // Deeper than JsonDocument.Parse accepts by default: without the check it would throw into the deploy path.
        var yaml = "transformations:\n  - type: SetPrimitiveValue@1\n    valueText: v\n    extra: " +
                   new string('[', 70) + new string(']', 70) + "\n";

        var (findings, _) = await MeasureAsync(yaml);

        await AssertRefusedWith(findings, $"more than {PipelineDefinitionLimits.MaxJsonDepth} levels deep");
    }

    [Test]
    public async Task DefinitionLongerThanTheLimit_IsRefusedBeforeParsing()
    {
        var definition = "description: " + new string('x', PipelineDefinitionLimits.MaxDefinitionLength) + "\n";

        var (findings, _) = await MeasureAsync(definition);

        await AssertRefusedWith(findings, $"the limit is {PipelineDefinitionLimits.MaxDefinitionLength}");
    }

    // ===== the YAML side (shared converter) =====================================

    [Test]
    public async Task BillionLaughs_IsRefusedWithoutExpansion()
    {
        var yaml = new StringBuilder("l0: &l0 [ lol ]\n");
        for (var level = 1; level <= 10; level++)
        {
            yaml.Append($"l{level}: &l{level} [ ");
            yaml.Append(string.Join(" , ", Enumerable.Repeat($"*l{level - 1}", 10)));
            yaml.Append(" ]\n");
        }

        yaml.Append("password: do-not-echo\n");

        var (findings, allocated) = await MeasureAsync(yaml.ToString());

        await AssertRefusedWith(findings, "aliases are resolved");
        await Assert.That(findings[0]).DoesNotContain("do-not-echo");
        await AssertBounded(allocated);
    }

    [Test]
    public async Task DeepYaml_IsRefusedWithoutOverflowingTheStack()
    {
        var (findings, allocated) = await MeasureAsync(new string('[', 200_000) + new string(']', 200_000));

        await AssertRefusedWith(findings, "levels deep");
        await AssertBounded(allocated);
    }

    // ===== a self-referencing union in a node configuration type ===============

    [Test]
    public async Task RecursiveConfigUnion_MaximumNodesEachNestedEightLevels_IsRefusedWithinBounds()
    {
        const int expressionDepth = 8;
        var definition = new StringBuilder("{ \"transformations\": [ ");
        for (var i = 0; i < PipelineDefinitionLimits.MaxPipelineNodes; i++)
        {
            definition.Append(i == 0 ? "" : ", ").Append("{ \"expression\": ")
                .Append(PipelineSchemaValidatorNodeTests.Expression(expressionDepth, leaf: "middle")).Append(" }");
        }

        definition.Append(" ] }");
        var validator = new PipelineSchemaValidator();

        var (findings, allocated) = await Task.Run(() =>
        {
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var result = validator.Validate(definition.ToString(),
                PipelineSchemaValidatorNodeTests.SchemaWithARecursiveConfigUnion);
            return (result, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
        }).WaitAsync(RunawayGuard);

        await Assert.That(findings).IsEquivalentTo([PipelineSchemaValidator.RecursiveUnionRefusal]);
        await AssertBounded(allocated);
    }

    [Test]
    [Arguments("""{ "allOf": [ { "properties": { "n": { "$ref": "#/$defs/Node" } } } ] }""")]
    [Arguments("""{ "if": { "properties": { "n": { "$ref": "#/$defs/Node" } } }, "then": true }""")]
    public async Task SelfReferenceAppliedTwicePerLevel_FiftyLevelChain_IsRefusedWithinBounds(string secondWayBack)
    {
        var node = JsonNode.Parse(secondWayBack)!.AsObject();
        node["type"] = "object";
        node["properties"] ??= new JsonObject();
        node["properties"]!["n"] = new JsonObject { ["$ref"] = "#/$defs/Node" };
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["transformations"] = new JsonObject
                {
                    ["type"] = "array", ["items"] = new JsonObject { ["$ref"] = "#/$defs/Node" }
                }
            },
            ["$defs"] = new JsonObject { ["Node"] = node }
        }.ToJsonString();
        const int levels = 50;
        var definition = "{ \"transformations\": [ " + string.Concat(Enumerable.Repeat("{ \"n\": ", levels)) + "{}" +
                         new string('}', levels) + " ] }";
        var validator = new PipelineSchemaValidator();

        var (findings, allocated) = await Task.Run(() =>
        {
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var result = validator.Validate(definition, schema);
            return (result, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore);
        }).WaitAsync(RunawayGuard);

        await Assert.That(findings).IsEquivalentTo([PipelineSchemaValidator.RecursiveUnionRefusal]);
        await AssertBounded(allocated);
    }

    // ===== an adapter schema that applies a definition twice per level =========

    private static async Task<(IReadOnlyList<string> Findings, long Allocated, TimeSpan Elapsed)> MeasureAsync(
        string definition, string schema)
    {
        var validator = new PipelineSchemaValidator();
        return await Task.Run(() =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var result = validator.Validate(definition, schema);
            return (result, GC.GetAllocatedBytesForCurrentThread() - allocatedBefore, watch.Elapsed);
        }).WaitAsync(RunawayGuard);
    }

    [Test]
    [Arguments("""{ "allOf": [ { "$ref": "#/$defs/D{0}" }, { "$ref": "#/$defs/D{0}" } ] }""")]
    [Arguments("""{ "properties": { "x": { "allOf": [ { "$ref": "#/$defs/D{0}" }, { "$ref": "#/$defs/D{0}" } ] } } }""")]
    public async Task DefinitionAppliedTwicePerLevel_FortyLevelAcyclicChain_IsRefusedWithinBounds(string link)
    {
        const int levels = 40;
        var defs = string.Join(", ", Enumerable.Range(0, levels)
            .Select(k => $"\"D{k}\": {link.Replace("{0}", (k + 1).ToString())}"));
        var schema = $$"""
            { "properties": { "transformations": { "type": "array", "items": { "$ref": "#/$defs/D0" } } },
              "$defs": { {{defs}}, "D{{levels}}": { "type": "object" } } }
            """;
        var definition = "{ \"transformations\": [ " + string.Concat(Enumerable.Repeat("{ \"x\": ", levels)) + "{}" +
                         new string('}', levels) + " ] }";

        var (findings, allocated, _) = await MeasureAsync(definition, schema);

        await AssertRefusedWith(findings, $"more than {PipelineSchemaCompiler.MaxExpandedReferences} times");
        await AssertBounded(allocated);
    }

    // ===== backtracking-prone regular expressions of the adapter schema =========

    private const string CatastrophicPattern = "^(([a-z])+.)+[A-Z]([a-z])+$";

    /// <summary>
    ///     Far below the library's own match timeout (5 s per match), which a backtracking evaluation of these strings
    ///     reaches on the first one.
    /// </summary>
    private static readonly TimeSpan LinearTimeBudget = TimeSpan.FromSeconds(4);

    private static string ManyLongStrings(Func<string, string> node) =>
        "{ \"transformations\": [ " +
        string.Join(", ", Enumerable.Range(0, 20).Select(_ => node(new string('a', 20_000) + "!"))) + " ] }";

    [Test]
    [Arguments(null)]
    [Arguments("https://json-schema.org/draft/2020-12/schema")]
    [Arguments("https://json-schema.org/draft/2019-09/schema")]
    [Arguments("http://json-schema.org/draft-07/schema#")]
    [Arguments("http://json-schema.org/draft-06/schema#")]
    [Arguments("https://json-schema.org/v1/2026")]
    public async Task CatastrophicPattern_AgainstLongStrings_IsMatchedInLinearTime(string? metaSchema)
    {
        var schema = $$"""
            { {{(metaSchema is null ? "" : $"\"$schema\": \"{metaSchema}\",")}}
              "type": "object", "properties": { "transformations": { "type": "array", "items": {
                "type": "object", "properties": { "v": { "type": "string", "pattern": "{{CatastrophicPattern}}" } } } } } }
            """;

        var (findings, _, elapsed) = await MeasureAsync(ManyLongStrings(s => $$"""{ "v": "{{s}}" }"""), schema);

        await Assert.That(findings).Count().IsEqualTo(20);
        await Assert.That(findings.All(f => f.StartsWith("/transformations/") && f.Contains("/v: "))).IsTrue();
        await Assert.That(elapsed).IsLessThan(LinearTimeBudget);
    }

    [Test]
    [Arguments("", 0)]
    [Arguments(", \"additionalProperties\": false", 20)]
    [Arguments(", \"unevaluatedProperties\": false", 20)]
    public async Task CatastrophicPatternProperty_AgainstLongPropertyNames_IsMatchedInLinearTime(string sibling,
        int expectedFindings)
    {
        var schema = $$"""
            { "type": "object", "properties": { "transformations": { "type": "array", "items": {
                "type": "object", "patternProperties": { "{{CatastrophicPattern}}": { "type": "integer" } }{{sibling}}
            } } } }
            """;

        var (findings, _, elapsed) = await MeasureAsync(ManyLongStrings(s => $$"""{ "{{s}}": "x" }"""), schema);

        await Assert.That(findings).Count().IsEqualTo(expectedFindings);
        await Assert.That(elapsed).IsLessThan(LinearTimeBudget);
    }

    // ===== bounded output =======================================================

    [Test]
    public async Task ManyInvalidNodes_StayWithinTheAllocationBudget_AndYieldACappedListOfFindings()
    {
        var yaml = new StringBuilder("transformations:\n");
        for (var i = 0; i < 500; i++)
        {
            yaml.Append("  - type: SetPrimitiveValue@1\n    targetPath: $.x\n");
        }

        var (findings, allocated) = await MeasureAsync(yaml.ToString());

        await Assert.That(findings).Count().IsEqualTo(PipelineDefinitionLimits.MaxFindings + 1);
        await Assert.That(findings[^1]).Contains("more findings (only the first");
        await AssertBounded(allocated);
    }
}
