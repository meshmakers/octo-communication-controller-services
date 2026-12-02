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
              "transformations": { "type": "array", "items": { "$ref": "#/$defs/TransformationNode" } } } }
        ] },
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

    [Test]
    [Arguments("/allOf/0/if/properties/type/const", true)]
    [Arguments("/properties/transformations/items/$ref/allOf/3/if/required", true)]
    [Arguments("/allOf/0/then/properties/keys/minItems", false)]
    [Arguments("/properties/if/type", false)]
    public async Task IsInsideIf_SkipsOnlyTheIfKeyword(string evaluationPath, bool expected)
    {
        await Assert.That(PipelineSchemaValidator.IsInsideIf(evaluationPath)).IsEqualTo(expected);
    }
}
