using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     The deploy-time validation against a pipeline schema the pipeline SDK's generator emitted (the simulation plug's
///     <c>pipeline-schema.json</c>, gzipped): its node union becomes the type dispatch, it refers to nothing outside
///     itself, the recursion check does not refuse its control nodes (If, ForEach, Switch cases and default), and a
///     definition is validated against it. The mesh adapter's schema, the largest one the generator emits, shows the
///     margin of the schema limits.
/// </summary>
internal class SdkGeneratedPipelineSchemaTests
{
    private static string SdkSchema() => GeneratedSchema("sdk-simulation-plug.json.gz");

    private static string GeneratedSchema(string fileName)
    {
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Services", "GeneratedSchemas",
            fileName));
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        return reader.ReadToEnd();
    }

    [Test]
    public async Task SdkGeneratedSchema_IsDispatchedOnType_AndNeitherRemoteNorRecursive()
    {
        var schema = SdkSchema();

        await Assert.That(PipelineSchemaCompiler.RemoteReference(JsonNode.Parse(schema))).IsNull();
        var compiled = PipelineSchemaCompiler.Compile(schema);
        await Assert.That(compiled.Discriminated).IsTrue();
        await Assert.That(compiled.RecursiveUnions).IsFalse();
    }

    [Test]
    public async Task LargestGeneratedSchema_StaysFarBelowTheSchemaLimits_AndIsBuilt()
    {
        const int margin = 4;
        var schema = GeneratedSchema("mesh-adapter.json.gz");
        var definitions = JsonNode.Parse(schema)!["$defs"]!.AsObject().Count;
        var references = Regex.Count(schema, "\"\\$ref\"\\s*:");

        await Assert.That(schema.Length * margin).IsLessThanOrEqualTo(PipelineSchemaCompiler.MaxSchemaLength);
        await Assert.That(definitions * margin).IsLessThanOrEqualTo(PipelineSchemaCompiler.MaxDefinitions);
        await Assert.That(references * margin).IsLessThanOrEqualTo(PipelineSchemaCompiler.MaxReferences);
        var compiled = PipelineSchemaCompiler.Compile(schema);
        await Assert.That(compiled.RecursiveUnions).IsFalse();
        await Assert.That(compiled.Schema).IsNotNull();
        await Assert.That(new PipelineSchemaValidator().Validate(
            "transformations:\n  - type: Take@1\n    path: $.items\n    count: 3\n", schema)).IsEmpty();
    }

    [Test]
    public async Task SdkGeneratedSchema_DefinitionWithNestedControlNodes_IsAccepted()
    {
        var errors = new PipelineSchemaValidator().Validate("""
            transformations:
              - type: Take@1
                path: $.items
                count: 3
              - type: Switch@1
                path: $.kind
                cases:
                  - value: a
                    transformations:
                      - type: ForEach@1
                        iterationPath: $.items
                        transformations:
                          - type: Take@1
                            path: $.inner
                            countPath: $.n
                default:
                  - type: Take@1
                    path: $.items
                    count: 1
            """, SdkSchema());

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task SdkGeneratedSchema_UnknownPropertyOfANestedStrictNode_IsRejectedWithItsPath()
    {
        var errors = new PipelineSchemaValidator().Validate("""
            transformations:
              - type: Switch@1
                path: $.kind
                cases:
                  - value: a
                    transformations:
                      - type: Take@1
                        path: $.items
                        count: 3
                        limit: 5
            """, SdkSchema());

        await Assert.That(errors).IsNotEmpty();
        await Assert.That(errors.Any(e => e.StartsWith("/transformations/0/cases/0/transformations/0/limit:")))
            .IsTrue();
        await Assert.That(errors.Contains(PipelineSchemaValidator.RecursiveUnionRefusal)).IsFalse();
        await Assert.That(errors.Any(e => e.Contains("could not be evaluated"))).IsFalse();
    }
}
