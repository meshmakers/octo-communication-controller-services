using System.IO.Compression;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

namespace Meshmakers.Octo.Backend.CommunicationControllerService.Tests.Services;

/// <summary>
///     The deploy-time validation against a pipeline schema the pipeline SDK's generator emitted (the simulation plug's
///     <c>pipeline-schema.json</c>, gzipped): its node union becomes the type dispatch, it refers to nothing outside
///     itself, the recursion check does not refuse its control nodes (If, ForEach, Switch cases and default), and a
///     definition is validated against it.
/// </summary>
internal class SdkGeneratedPipelineSchemaTests
{
    private static string SdkSchema()
    {
        using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Services", "GeneratedSchemas",
            "sdk-simulation-plug.json.gz"));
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
