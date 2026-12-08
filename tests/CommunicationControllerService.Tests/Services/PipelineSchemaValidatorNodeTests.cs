using Json.Pointer;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     Deploy-time validation of node configurations against a schema in the pipeline SDK generator's shape: node
///     schemas in a <c>oneOf</c> under <c>$defs</c>, whose properties refer to further <c>$defs</c> entries (an enum, a
///     nested record). Sort@1 and Take@1 are strict nodes (<c>additionalProperties: false</c>); SetPrimitiveValue@1 is
///     lenient, as every node without the strict marker.
/// </summary>
internal class PipelineSchemaValidatorNodeTests
{
    private const string Schema = """
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "type": "object",
      "properties": {
        "triggers": { "type": "array", "items": { "$ref": "#/$defs/TriggerNode" } },
        "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } }
      },
      "$defs": {
        "TriggerNode": { "oneOf": [
          { "type": "object", "required": ["type"],
            "properties": { "type": { "type": "string", "const": "FromHttpRequest@2" }, "path": { "type": "string" } } }
        ] },
        "TransformationNode": { "oneOf": [
          { "type": "object", "required": ["type"],
            "properties": { "type": { "type": "string", "const": "SetPrimitiveValue@1" },
              "targetPath": { "type": "string" }, "value": { "type": "string" },
              "valueType": { "$ref": "#/$defs/SetPrimitiveValue@1_ValueType" } } },
          { "type": "object", "required": ["keys", "type"], "additionalProperties": false,
            "properties": { "type": { "type": "string", "const": "Sort@1" },
              "path": { "type": "string" }, "targetPath": { "type": "string" },
              "keys": { "type": "array", "minItems": 1, "items": { "$ref": "#/$defs/Sort@1_SortKey" } } } },
          { "type": "object", "required": ["type"], "additionalProperties": false,
            "anyOf": [ { "required": ["count"] }, { "required": ["countPath"] } ],
            "properties": { "type": { "type": "string", "const": "Take@1" },
              "path": { "type": "string" }, "targetPath": { "type": "string" },
              "count": { "type": "integer" }, "countPath": { "type": "string", "minLength": 1 },
              "skip": { "type": "integer" }, "skipPath": { "type": "string", "minLength": 1 } } },
          { "type": "object", "required": ["type"],
            "properties": { "type": { "type": "string", "const": "If@1" }, "condition": { "type": "string" },
              "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } },
          { "type": "object", "required": ["cases", "type"],
            "properties": { "type": { "type": "string", "const": "Switch@1" }, "path": { "type": "string" },
              "cases": { "type": "array", "items": { "$ref": "#/$defs/Switch@1_SwitchCase" } },
              "default": { "type": ["array", "null"], "items": { "$ref": "#/$defs/TransformationNode" } } } }
        ] },
        "Switch@1_SwitchCase": { "type": "object", "required": ["value", "transformations"],
          "properties": { "value": {},
            "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } },
        "SetPrimitiveValue@1_ValueType": { "type": "string", "enum": ["String", "Int", "Double", "Boolean"] },
        "Sort@1_SortKey": { "type": "object", "required": ["keyPath"],
          "properties": { "keyPath": { "type": "string", "minLength": 1 },
            "direction": { "oneOf": [ { "type": "null" }, { "$ref": "#/$defs/Sort@1_SortDirection" } ] } } },
        "Sort@1_SortDirection": { "type": "string", "enum": ["Ascending", "Descending"] }
      }
    }
    """;

    private readonly PipelineSchemaValidator _validator = new();

    private static string Pipeline(string node) => $$"""
        { "triggers": [ { "type": "FromHttpRequest@2", "path": "/top" } ],
          "transformations": [
            { "type": "SetPrimitiveValue@1", "targetPath": "$.x", "value": "1", "valueType": "String" },
            {{node}} ] }
        """;

    [Test]
    public async Task NodeWithAnEnumAndANestedRecordFromTheDefinitions_IsAccepted()
    {
        var errors = _validator.Validate(Pipeline(
            """{ "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "$.value", "direction": "Descending" }, { "keyPath": "$.id" } ] }"""),
            Schema);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task SortThenTake_InsideAControlNode_IsAccepted()
    {
        var errors = _validator.Validate("""
            triggers:
              - type: FromHttpRequest@2
                path: /top
            transformations:
              - type: If@1
                condition: "true"
                transformations:
                  - type: Sort@1
                    path: $.items
                    keys:
                      - keyPath: $.value
                        direction: Descending
                  - type: Take@1
                    path: $.items
                    targetPath: $.top
                    count: 3
            """, Schema);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    [Arguments("""{ "type": "Sort@1", "path": "$.items" }""", "keys")]
    [Arguments("""{ "type": "Sort@1", "path": "$.items", "keys": [] }""", "/keys")]
    [Arguments("""{ "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "" } ] }""", "/keys/0/keyPath")]
    [Arguments("""{ "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "$.v", "direction": "Upwards" } ] }""",
        "/keys/0/direction")]
    [Arguments("""{ "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "$.v" } ], "order": "Descending" }""",
        "order")]
    [Arguments("""{ "type": "Take@1", "path": "$.items", "targetPath": "$.top" }""", "count")]
    [Arguments("""{ "type": "Take@1", "path": "$.items", "skip": 2 }""", "count")]
    [Arguments("""{ "type": "Take@1", "path": "$.items", "count": 3, "limit": 5 }""", "limit")]
    public async Task InvalidStrictNode_IsRejected_WithTheNodePath(string node, string detail)
    {
        var errors = _validator.Validate(Pipeline(node), Schema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(e => e.StartsWith("/transformations/1"))).IsTrue();
        await Assert.That(errors.Any(e => e.Contains(detail))).IsTrue();
    }

    [Test]
    public async Task InvalidNodeInsideAControlNode_IsRejected_WithItsNestedPath()
    {
        var errors = _validator.Validate("""
            transformations:
              - type: If@1
                condition: "true"
                transformations:
                  - type: Take@1
                    path: $.items
            """, Schema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(e => e.StartsWith("/transformations/0/transformations/0"))).IsTrue();
    }

    [Test]
    [Arguments("""{ "type": "Take@1", "path": "$.items" }""", """{ "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "$.v" } ] }""",
        "/transformations/0/cases/0/transformations/0")]
    [Arguments("""{ "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "$.v" } ] }""",
        """{ "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "$.v" } ], "order": "Descending" }""",
        "/transformations/0/default/0")]
    public async Task InvalidNodeInsideASwitchCaseOrDefault_IsRejected_WithItsNestedPath(string caseNode,
        string defaultNode, string nodePath)
    {
        var errors = _validator.Validate($$"""
            { "transformations": [ { "type": "Switch@1", "path": "$.kind",
                "cases": [ { "value": "a", "transformations": [ {{caseNode}} ] } ],
                "default": [ {{defaultNode}} ] } ] }
            """, Schema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(e => e.StartsWith(nodePath))).IsTrue();
    }

    [Test]
    public async Task ValidNodesInsideASwitchCaseAndDefault_AreAccepted()
    {
        var errors = _validator.Validate("""
            { "transformations": [ { "type": "Switch@1", "path": "$.kind",
                "cases": [ { "value": "a", "transformations": [ { "type": "Take@1", "path": "$.items", "count": 3 } ] } ],
                "default": [ { "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "$.v" } ] } ] } ] }
            """, Schema);

        await Assert.That(errors).IsEmpty();
    }

    private const string SchemaWithARecursiveUnion = """
    {
      "type": "object",
      "properties": { "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } },
      "$defs": {
        "TransformationNode": { "oneOf": [
          { "type": "object", "required": ["kind"], "properties": { "kind": { "const": "a" },
            "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } },
          { "type": "object", "required": ["kind"], "properties": { "kind": { "const": "b" },
            "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } }
        ] }
      }
    }
    """;

    private static string NestedLists(int depth)
    {
        var node = """{ "kind": "a" }""";
        for (var level = 1; level < depth; level++)
        {
            node = $$"""{ "kind": "b", "transformations": [ {{node}} ] }""";
        }

        return $$"""{ "transformations": [ {{node}} ] }""";
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task SchemaWithARecursiveUnion_DefinitionAtAnyNesting_IsRefused(int depth)
    {
        var errors = _validator.Validate(NestedLists(depth), SchemaWithARecursiveUnion);

        await Assert.That(errors).IsEquivalentTo([PipelineSchemaValidator.RecursiveUnionRefusal]);
    }

    [Test]
    public async Task LenientNode_WithAnUnknownProperty_IsAccepted()
    {
        var errors = _validator.Validate(Pipeline(
            """{ "type": "SetPrimitiveValue@1", "targetPath": "$.y", "value": "2", "unknown": true }"""), Schema);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task LenientNode_WithAValueOutsideItsEnum_IsRejected()
    {
        var errors = _validator.Validate(Pipeline(
            """{ "type": "SetPrimitiveValue@1", "targetPath": "$.y", "value": "2", "valueType": "Text" }"""), Schema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(e => e.StartsWith("/transformations/1/valueType"))).IsTrue();
    }

    [Test]
    public async Task UnknownNodeType_IsRejected_WithTheNodePath()
    {
        var errors = _validator.Validate(Pipeline("""{ "type": "Shuffle@1", "path": "$.items" }"""), Schema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(e => e.StartsWith("/transformations/1"))).IsTrue();
    }

    private const string SchemaWithARecursiveSwitchUnion = """
    {
      "type": "object",
      "properties": { "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } },
      "$defs": {
        "TransformationNode": { "oneOf": [
          { "type": "object", "required": ["kind"], "properties": { "kind": { "const": "a" },
            "cases": { "type": "array", "items": { "$ref": "#/$defs/SwitchCase" } },
            "default": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } },
          { "type": "object", "required": ["kind"], "properties": { "kind": { "const": "b" },
            "cases": { "type": "array", "items": { "$ref": "#/$defs/SwitchCase" } },
            "default": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } }
        ] },
        "SwitchCase": { "type": "object",
          "properties": { "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } }
      }
    }
    """;

    private const string SwitchCaseThenDefault = """
        { "transformations": [ { "kind": "a",
            "cases": [ { "transformations": [ { "kind": "b", "default": [ { "kind": "a" } ] } ] } ] } ] }
        """;

    [Test]
    public async Task SchemaWithARecursiveUnion_DefinitionThroughSwitchCasesAndDefault_IsRefused()
    {
        var errors = _validator.Validate(SwitchCaseThenDefault, SchemaWithARecursiveSwitchUnion);

        await Assert.That(errors).IsEquivalentTo([PipelineSchemaValidator.RecursiveUnionRefusal]);
    }

    internal const string SchemaWithARecursiveConfigUnion = """
    {
      "type": "object",
      "properties": { "transformations": { "type": "array", "items": { "$ref": "#/$defs/Node" } } },
      "$defs": {
        "Node": { "type": "object", "properties": { "expression": { "$ref": "#/$defs/Expression" } } },
        "Expression": { "oneOf": [
          { "type": "object", "required": ["left"], "properties": { "left": {}, "next": { "$ref": "#/$defs/Expression" } } },
          { "type": "object", "required": ["right"], "properties": { "right": {}, "next": { "$ref": "#/$defs/Expression" } } }
        ] }
      }
    }
    """;

    internal static string Expression(int depth, string leaf = "left")
    {
        var expression = $$"""{ "{{leaf}}": 1 }""";
        for (var level = 1; level < depth; level++)
        {
            expression = $$"""{ "left": 1, "next": {{expression}} }""";
        }

        return expression;
    }

    private static string NestedExpression(int depth) =>
        $$"""{ "transformations": [ { "expression": {{Expression(depth)}} } ] }""";

    [Test]
    [Arguments(1)]
    [Arguments(3)]
    [Arguments(20)]
    public async Task SchemaWithARecursiveConfigUnion_DefinitionAtAnyJsonDepth_IsRefused(int depth)
    {
        var errors = _validator.Validate(NestedExpression(depth), SchemaWithARecursiveConfigUnion);

        await Assert.That(errors).IsEquivalentTo([PipelineSchemaValidator.RecursiveUnionRefusal]);
    }

    private const string SchemaWithValueConstraints = """
    {
      "type": "object",
      "properties": { "transformations": { "type": "array", "items": { "type": "object", "properties": {
        "atLeast": { "type": "integer", "minimum": 10 },
        "atMost": { "type": "integer", "maximum": 10 },
        "above": { "type": "integer", "exclusiveMinimum": 10 },
        "below": { "type": "integer", "exclusiveMaximum": 10 },
        "step": { "type": "integer", "multipleOf": 7 },
        "choice": { "enum": ["Ascending", "Descending"] },
        "fixed": { "const": "Fixed" },
        "shape": { "type": "string", "pattern": "^[a-z]{3}$" },
        "long": { "type": "string", "minLength": 64 },
        "short": { "type": "string", "maxLength": 2 },
        "number": { "type": "integer" }
      } } } }
    }
    """;

    [Test]
    public async Task Findings_NeverQuoteAValueOfTheDefinition()
    {
        const string secret = "s3nt1nel-credential";
        const string secretNumber = "987654";
        var errors = _validator.Validate($$"""
            { "transformations": [ {
                "atLeast": -{{secretNumber}}321, "atMost": {{secretNumber}}321, "above": -{{secretNumber}}321,
                "below": {{secretNumber}}321, "step": {{secretNumber}}321,
                "choice": "{{secret}}", "fixed": "{{secret}}", "shape": "{{secret}}", "long": "{{secret}}",
                "short": "{{secret}}", "number": "{{secret}}" } ] }
            """, SchemaWithValueConstraints);

        foreach (var key in new[] { "atLeast", "atMost", "above", "below", "step", "choice", "fixed", "shape", "long",
                     "short", "number" })
        {
            await Assert.That(errors.Any(e => e.StartsWith($"/transformations/0/{key}:"))).IsTrue();
        }

        await Assert.That(errors.Any(e => e.Contains(secret) || e.Contains(secretNumber))).IsFalse();
    }

    [Test]
    [Arguments("type", """{ "type": "integer" }""", "\"s3nt1nel-credential\"")]
    [Arguments("enum", """{ "enum": ["a"] }""", "\"s3nt1nel-credential\"")]
    [Arguments("const", """{ "const": "a" }""", "\"s3nt1nel-credential\"")]
    [Arguments("minLength", """{ "minLength": 64 }""", "\"s3nt1nel-credential\"")]
    [Arguments("maxLength", """{ "maxLength": 2 }""", "\"s3nt1nel-credential\"")]
    [Arguments("pattern", """{ "pattern": "^a$" }""", "\"s3nt1nel-credential\"")]
    [Arguments("minItems", """{ "minItems": 5 }""", "[\"s3nt1nel-credential\"]")]
    [Arguments("maxItems", """{ "maxItems": 0 }""", "[\"s3nt1nel-credential\"]")]
    [Arguments("uniqueItems", """{ "uniqueItems": true }""", "[\"s3nt1nel-credential\", \"s3nt1nel-credential\"]")]
    [Arguments("contains", """{ "contains": { "type": "integer" } }""", "[\"s3nt1nel-credential\"]")]
    [Arguments("minProperties", """{ "minProperties": 5 }""", """{ "k": "s3nt1nel-credential" }""")]
    [Arguments("maxProperties", """{ "maxProperties": 0 }""", """{ "k": "s3nt1nel-credential" }""")]
    [Arguments("required", """{ "required": ["zz"] }""", """{ "k": "s3nt1nel-credential" }""")]
    [Arguments("dependentRequired", """{ "dependentRequired": { "k": ["zz"] } }""", """{ "k": "s3nt1nel-credential" }""")]
    [Arguments("", """{ "properties": { "k": false } }""", """{ "k": "s3nt1nel-credential" }""")]
    public async Task Findings_OfAKeywordWhoseMessageIsShown_NeverQuoteAValueOfTheDefinition(string keyword,
        string constraint, string value)
    {
        await Assert.That(PipelineSchemaValidator.KeywordsWithAValueFreeMessage).Contains(keyword);

        var errors = _validator.Validate($$"""{ "transformations": [ { "v": {{value}} } ] }""",
            $$"""{ "properties": { "transformations": { "items": { "properties": { "v": {{constraint}} } } } } }""");

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.Any(e => e.Contains("s3nt1nel-credential"))).IsFalse();
    }

    [Test]
    [Arguments("""{ "$ref": "#/$defs/A", "$defs": { "A": { "allOf": [ { "$ref": "#/$defs/B" } ] }, "B": { "$ref": "#/$defs/A" } } }""")]
    [Arguments("""{ "$ref": "#/$defs/R", "$defs": { "N": { "type": "object" }, "R": { "$id": "urn:r", "$ref": "#/$defs/N", "$defs": { "N": { "allOf": [ { "$ref": "#/$defs/N" } ] } } } } }""")]
    public async Task SchemaWithASelfReferenceThatNeverDescends_IsRefused_NotEvaluated(string schema)
    {
        var errors = _validator.Validate("""{ "transformations": [ { "type": "Take@1", "count": 1 } ] }""", schema);

        await Assert.That(errors).IsEquivalentTo([PipelineSchemaValidator.RecursiveUnionRefusal]);
    }

    [Test]
    public async Task InvalidNode_NextToValidNodesWithAUnion_IsTheOnlyOneReported()
    {
        var errors = _validator.Validate("""
            { "transformations": [
              { "type": "Take@1", "path": "$.items", "count": 3 },
              { "type": "Sort@1", "path": "$.items", "keys": [ { "keyPath": "$.v", "direction": "Descending" } ] },
              { "type": "Sort@1", "path": "$.items" } ] }
            """, Schema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(e => e.StartsWith("/transformations/2"))).IsTrue();
    }

    [Test]
    public async Task Findings_OfAKeywordOutsideTheShownList_NameTheKeywordOnly()
    {
        var errors = _validator.Validate("""{ "transformations": [ { "s3nt1nel-credential": 1 } ] }""",
            """{ "properties": { "transformations": { "items": { "propertyNames": { "maxLength": 4 } } } } }""");

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors).Contains("/transformations/0: Value does not satisfy the schema keyword 'propertyNames'");
        await Assert.That(errors.Any(e => e.Contains("s3nt1nel-credential"))).IsFalse();
        await Assert.That(PipelineSchemaValidator.KeywordsWithAValueFreeMessage).DoesNotContain("propertyNames");
    }

    [Test]
    public async Task UnknownProperty_IsNamedInTheLocation_UpToTheLengthLimit()
    {
        var longKey = new string('k', PipelineSchemaValidator.MaxLocationSegmentLength + 16);
        var limitKey = new string('l', PipelineSchemaValidator.MaxLocationSegmentLength);
        var errors = _validator.Validate(Pipeline($$"""
            { "type": "Take@1", "count": 1, "limit": 5, "{{limitKey}}": 1, "{{longKey}}": 1, "tab\tkey": 1 }
            """), Schema);

        await Assert.That(errors.Any(e => e.StartsWith("/transformations/1/limit:"))).IsTrue();
        await Assert.That(errors.Any(e => e.StartsWith($"/transformations/1/{limitKey}:"))).IsTrue();
        await Assert.That(errors.Any(e =>
            e.StartsWith($"/transformations/1/<{PipelineSchemaValidator.MaxLocationSegmentLength + 16} characters>:")))
            .IsTrue();
        await Assert.That(errors.Any(e => e.StartsWith("/transformations/1/tab\\u0009key:"))).IsTrue();
        await Assert.That(errors.Any(e => e.Contains(longKey) || e.Contains('\t'))).IsFalse();
    }

    [Test]
    [Arguments("/transformations/0/s3nt1nel-credential", "/properties/transformations/items/propertyNames",
        "/transformations/0/<property name>")]
    [Arguments("/transformations/0/propertyNames", "/properties/transformations/items/properties/propertyNames/type",
        "/transformations/0/propertyNames")]
    [Arguments("", "", "/")]
    public async Task Location_HidesTheNameAPropertyNamesSchemaEvaluated(string instance, string evaluationPath,
        string expected)
    {
        await Assert.That(PipelineSchemaValidator.Location(instance, evaluationPath, "type")).IsEqualTo(expected);
    }

    [Test]
    public async Task KeysOfAFreeFormMap_AreHiddenInTheLocation_DeclaredNamesAreShown()
    {
        var errors = _validator.Validate("""
            { "transformations": [ { "headers": { "s3nt1nel-credential": "x", "98765432101": "x" },
              "tags": { "t-s3nt1nel": "y" } } ] }
            """, """
            { "properties": { "transformations": { "items": { "properties": {
                "headers": { "type": "object", "additionalProperties": { "type": "integer" } },
                "tags": { "type": "object", "patternProperties": { "^t": { "type": "integer" } } } } } } } }
            """);

        await Assert.That(errors.Count(e => e.StartsWith("/transformations/0/headers/<property>:"))).IsEqualTo(2);
        await Assert.That(errors.Any(e => e.StartsWith("/transformations/0/tags/<property>:"))).IsTrue();
        await Assert.That(errors.Any(e => e.Contains("s3nt1nel") || e.Contains("98765432101"))).IsFalse();
    }

    [Test]
    [Arguments("/transformations/1/limit", "/properties/transformations/items/$ref/allOf/2/then/additionalProperties",
        "", "/transformations/1/limit")]
    [Arguments("/transformations/1/limit", "/properties/transformations/items/unevaluatedProperties", "",
        "/transformations/1/limit")]
    [Arguments("/transformations/0/headers/s3nt1nel", "/properties/transformations/items/properties/headers/additionalProperties",
        "type", "/transformations/0/headers/<property>")]
    [Arguments("/transformations/0/headers/s3nt1nel/n", "/properties/transformations/items/properties/headers/additionalProperties/properties/m",
        "type", "/transformations/0/headers/<property>/<property>")]
    [Arguments("/transformations/1234567/keys/0", "/properties/transformations/items/properties/keys", "minItems",
        "/transformations/<property>/keys/0")]
    public async Task Location_ShowsDeclaredNamesIndexesAndTheUnknownPropertyOfAStrictNode_HidesOtherKeys(
        string instance, string evaluationPath, string keyword, string expected)
    {
        await Assert.That(PipelineSchemaValidator.Location(instance, evaluationPath, keyword)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("""{ "type": "object", "properties": """, null)]
    [Arguments("""{ "type": "object", "properties": { "transformations": { "$ref": "https://schemas.invalid/none.json" } } }""",
        "InvalidOperationException")]
    [Arguments("""{ "type": "object", "properties": { "transformations": { "$ref": "#/$defs/Missing" } } }""", null)]
    [Arguments("""{ "type": "object", "$defs": { "Missing": { "type": "object" }, "Missing": { "type": "string" } } }""",
        "JsonException")]
    [Arguments("""{ "type": "object", "properties": { "transformations": { "items": { "properties": { "v": { "pattern": "^(a)\\1$" } } } } } }""",
        "NotSupportedException")]
    [Arguments("""{ "type": "object", "properties": { "transformations": { "items": { "properties": { "v": { "pattern": "^(?=a)a$" } } } } } }""",
        "NotSupportedException")]
    [Arguments("""{ "type": "object", "properties": { "transformations": { "items": { "patternProperties": { "^(?>a+)b$": { "type": "integer" } } } } } }""",
        "NotSupportedException")]
    [Arguments("""{ "type": "object", "properties": { "transformations": { "items": { "propertyDependencies": { "type": { "Take@1": { "required": ["count"] } } } } } } }""",
        "NotSupportedException")]
    [Arguments("""{ "type": "object", "properties": { "transformations": { "items": { "properties": { "v": { "contentMediaType": "application/json", "contentSchema": { "type": "object" } } } } } } }""",
        "NotSupportedException")]
    public async Task BrokenAdapterSchema_GivesOneFixedFindingNamingTheCauseType_NotAnException(string schema,
        string? causeType)
    {
        var errors = _validator.Validate("""{ "transformations": [ { "type": "Take@1", "count": 1 } ] }""", schema);

        await Assert.That(errors).Count().IsEqualTo(1);
        await Assert.That(Regex.IsMatch(errors[0],
            @"^/: The adapter's pipeline schema could not be evaluated \(\w+Exception\), so the definition cannot be validated against it\.$"))
            .IsTrue();
        if (causeType is not null)
        {
            await Assert.That(errors[0]).Contains($"({causeType})");
        }

        await Assert.That(errors[0]).DoesNotContain("schemas.invalid");
        await Assert.That(errors[0]).DoesNotContain("Missing");
    }

    private const string ExclusiveMessageSchema = """
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "type": "object",
      "properties": {
        "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } }
      },
      "$defs": {
        "TransformationNode": { "oneOf": [
          { "type": "object", "required": ["type"], "additionalProperties": false,
            "oneOf": [ { "required": ["message"] }, { "required": ["messagePath"] } ],
            "properties": { "type": { "type": "string", "const": "Fail@1" },
              "message": { "type": "string", "minLength": 1 }, "messagePath": { "type": "string", "minLength": 1 } } }
        ] }
      }
    }
    """;

    [Test]
    public async Task NodeMatchingMoreThanOneAlternativeOfItsOneOf_IsRejected_WithItsNodePath()
    {
        var errors = _validator.Validate("""
            transformations:
              - type: Fail@1
                message: stop
                messagePath: $.reason
            """, ExclusiveMessageSchema);

        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(errors[0]).IsEqualTo(
            "/transformations/0: Value matches 2 alternatives of the schema keyword 'oneOf', exactly one is allowed");
    }

    private const string NegatedOneOfSchema = """
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "type": "object",
      "properties": {
        "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } }
      },
      "$defs": {
        "TransformationNode": { "oneOf": [
          { "type": "object", "required": ["type", "code"],
            "not": { "oneOf": [ { "required": ["message"] }, { "required": ["messagePath"] } ] },
            "properties": { "type": { "type": "string", "const": "Fail@1" } } }
        ] }
      }
    }
    """;

    [Test]
    public async Task OneOfUnderNot_MatchingMoreThanOneAlternative_IsNoFinding()
    {
        var errors = _validator.Validate("""
            transformations:
              - type: Fail@1
                message: stop
                messagePath: $.reason
            """, NegatedOneOfSchema);

        await Assert.That(errors.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(errors.Any(error => error.Contains("alternatives"))).IsFalse();
    }

    [Test]
    public async Task OverMatchFinding_BehindMoreKeywordFindingsThanTheCap_IsStillListed()
    {
        var nodeCountAboveTheCap = PipelineDefinitionLimits.MaxFindings + 10;
        var nodesWithoutMessage = string.Concat(Enumerable.Repeat("  - type: Fail@1\n", nodeCountAboveTheCap));
        var errors = _validator.Validate($"""
            transformations:
            {nodesWithoutMessage}  - type: Fail@1
                message: stop
                messagePath: $.reason
            """, ExclusiveMessageSchema);

        var overMatchedNodePath = $"/transformations/{nodeCountAboveTheCap}";
        await Assert.That(errors[^1]).StartsWith("... and ");
        await Assert.That(errors).Contains(
            $"{overMatchedNodePath}: Value matches 2 alternatives of the schema keyword 'oneOf', exactly one is allowed");
    }

    private const string OneOfUnderContainsSchema = """
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "type": "object",
      "properties": {
        "transformations": { "type": "array",
          "contains": { "oneOf": [ { "required": ["message"] }, { "required": ["messagePath"] } ] },
          "items": { "type": "object", "required": ["type"] } }
      }
    }
    """;

    [Test]
    public async Task OneOfUnderContains_OneItemMatchingMoreThanOneAlternative_IsNoFinding()
    {
        var errors = _validator.Validate("""
            transformations:
              - type: Fail@1
                message: stop
                messagePath: $.reason
              - type: Fail@1
                message: stop
              - message: no type
            """, OneOfUnderContainsSchema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.Any(error => error.StartsWith("/transformations/2"))).IsTrue();
        await Assert.That(errors.Any(error => error.Contains("alternatives"))).IsFalse();
    }

    private const string OneOfInAFailedBranchSchema = """
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "type": "object",
      "properties": {
        "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } }
      },
      "$defs": {
        "TransformationNode": { "anyOf": [
          { "type": "object", "required": ["type", "code"],
            "oneOf": [ { "required": ["message"] }, { "required": ["messagePath"] } ] },
          { "type": "object", "required": ["type", "message"] }
        ] }
      }
    }
    """;

    [Test]
    public async Task OneOfInAFailedBranchOfAPassedUnion_MatchingMoreThanOneAlternative_IsNoFinding()
    {
        var errors = _validator.Validate("""
            transformations:
              - type: Fail@1
                message: stop
                messagePath: $.reason
              - messagePath: $.reason
            """, OneOfInAFailedBranchSchema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(error => error.StartsWith("/transformations/1"))).IsTrue();
        await Assert.That(errors.Any(error => error.Contains("alternatives"))).IsFalse();
    }

    [Test]
    [Arguments("message: stop")]
    [Arguments("messagePath: $.reason")]
    public async Task NodeMatchingExactlyOneAlternativeOfItsOneOf_IsAccepted(string messageSource)
    {
        var errors = _validator.Validate($"""
            transformations:
              - type: Fail@1
                {messageSource}
            """, ExclusiveMessageSchema);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task NodeMatchingNoAlternativeOfItsOneOf_IsRejected_WithoutAnOverMatchFinding()
    {
        var errors = _validator.Validate("""
            transformations:
              - type: Fail@1
            """, ExclusiveMessageSchema);

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.All(e => e.StartsWith("/transformations/0"))).IsTrue();
        await Assert.That(errors.Any(e => e.Contains("alternatives"))).IsFalse();
    }

    [Test]
    [Arguments("/allOf/0/if/properties/type/const", true)]
    [Arguments("/properties/transformations/items/$ref/allOf/3/if/required", true)]
    [Arguments("/allOf/0/then/properties/keys/minItems", false)]
    [Arguments("/properties/if/type", false)]
    [Arguments("/if/required", true)]
    [Arguments("/$defs/if/required", false)]
    public async Task IsInsideIf_SkipsOnlyTheIfKeyword(string evaluationPath, bool expected)
    {
        await Assert.That(PipelineSchemaValidator.IsInsideIf(JsonPointer.Parse(evaluationPath))).IsEqualTo(expected);
    }
}
