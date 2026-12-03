using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Meshmakers.Octo.Communication.Contracts.Serialization;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
/// Validates pipeline definitions against a JSON Schema
/// </summary>
internal interface IPipelineSchemaValidator
{
    /// <summary>
    /// Validates a pipeline definition (YAML or JSON) against the given schema
    /// </summary>
    /// <param name="pipelineDefinition">The pipeline definition string (YAML or JSON)</param>
    /// <param name="pipelineSchemaJson">The JSON Schema to validate against</param>
    /// <returns>List of validation error messages; empty if valid</returns>
    IReadOnlyList<string> Validate(string pipelineDefinition, string pipelineSchemaJson);
}

/// <remarks>
///     The definition comes from the caller of a deploy, so the validation is bounded: the length is checked
///     before parsing, the YAML conversion refuses alias bombs and deep documents (<see cref="YamlToJsonConverter" />),
///     the converted document is checked against <see cref="PipelineDefinitionLimits" /> before the schema evaluation,
///     and the number of findings is capped. Every refusal is a finding, never an exception, so a hostile definition
///     costs one rejected deploy and nothing else.
/// </remarks>
internal class PipelineSchemaValidator : IPipelineSchemaValidator
{
    /// <summary>Deepest nesting of node lists evaluated against a schema with a self-referencing node union.</summary>
    public const int MaxDepthForRecursiveUnions = 2;

    /// <summary>
    ///     Deepest JSON nesting of a definition evaluated against a schema with a self-referencing union: a union of a
    ///     node configuration type recurses with the JSON nesting, not with the node lists.
    /// </summary>
    public const int MaxJsonDepthForRecursiveUnions = 12;

    /// <summary>The finding of an invalid definition whose evaluation named no failing keyword.</summary>
    internal const string NoDetailFinding = "/: The definition does not match the adapter's pipeline schema.";

    /// <summary>The finding when the adapter's pipeline schema cannot be built or evaluated.</summary>
    internal const string SchemaNotEvaluableFinding =
        "/: The adapter's pipeline schema could not be evaluated, so the definition cannot be validated against it.";

    // Keywords whose JsonSchema.Net message quotes the value of the definition ("[[received]] should be at least ...",
    // "Value does not match format [[format]]: [[detail]]"): their finding names the keyword only.
    private static readonly HashSet<string> KeywordsQuotingTheValue = new(StringComparer.Ordinal)
    {
        "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "multipleOf", "format"
    };

    /// <inheritdoc />
    public IReadOnlyList<string> Validate(string pipelineDefinition, string pipelineSchemaJson)
    {
        if (PipelineDefinitionLimits.CheckLength(pipelineDefinition) is { } tooLong)
        {
            return [tooLong];
        }

        JsonNode? definition;
        try
        {
            // Shared with the MCP server's validate_pipeline_definition tool, so a definition gets
            // the same verdict here and there. The previous local conversion deserialized YAML
            // untyped, which turned every scalar into a string and failed the schema's number /
            // integer / boolean types on any definition carrying one.
            definition = YamlToJsonConverter.ToJsonNodeAutoDetect(pipelineDefinition);
        }
        catch (YamlDocumentLimitExceededException limit)
        {
            // The converter's message names the limit and never quotes the document.
            return [PipelineDefinitionLimits.Refusal(limit.Message)];
        }
        catch (Exception e)
        {
            // A definition that does not parse cannot be schema-validated; report it as a finding
            // rather than letting the exception escape into the deploy path. Never the parser's text - a
            // duplicate-key or scalar error can quote a value of the definition, which may be a credential, and
            // the finding reaches logs, REST answers and CK method errors. The position is enough to find the error.
            return [ParseFailureMessage(e)];
        }

        if (PipelineDefinitionLimits.CheckNodes(definition) is { } tooLarge)
        {
            return [tooLarge];
        }

        PipelineSchemaCompiler.CompiledPipelineSchema compiled;
        try
        {
            compiled = PipelineSchemaCompiler.Compile(pipelineSchemaJson);
        }
        catch (Exception)
        {
            return [SchemaNotEvaluableFinding];
        }

        if (compiled.RecursiveUnions && RecursiveUnionRefusal(definition) is { } refusal)
        {
            return [refusal];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(definition?.ToJsonString() ?? "null");
        }
        catch (JsonException)
        {
            // Defensive: CheckNodes keeps the document within the reader's depth limit, so this is not expected.
            return [PipelineDefinitionLimits.Refusal(
                $"The definition nests more than {PipelineDefinitionLimits.MaxJsonDepth} levels deep; the limit is " +
                $"{PipelineDefinitionLimits.MaxJsonDepth}.")];
        }

        List<string> validationErrors;
        using (document)
        {
            try
            {
                validationErrors = Evaluate(compiled.Schema, document.RootElement);
            }
            catch (Exception)
            {
                return [SchemaNotEvaluableFinding];
            }
        }

        var findings = validationErrors.Take(PipelineDefinitionLimits.MaxFindings).ToList();
        if (validationErrors.Count > PipelineDefinitionLimits.MaxFindings)
        {
            findings.Add($"... and {validationErrors.Count - PipelineDefinitionLimits.MaxFindings} more findings " +
                         $"(only the first {PipelineDefinitionLimits.MaxFindings} are listed).");
        }

        return findings;
    }

    /// <summary>
    ///     The verdict from the flag output format, which stops at the first failing keyword and keeps no results; only
    ///     an invalid definition is evaluated a second time with the list output format, for the findings, each as
    ///     <c>&lt;instance location&gt;: &lt;message&gt;</c>. As in the MCP server's <c>PipelineSchemaEvaluator</c>, except
    ///     that applicators (<c>properties</c>, <c>items</c>, <c>$ref</c>, <c>allOf</c>, ...) add no summary on every
    ///     level above a failing keyword, which also keeps the allocation of a definition with many invalid nodes
    ///     within the budget. An invalid definition always yields at least one finding.
    /// </summary>
    private static List<string> Evaluate(JsonSchema schema, JsonElement definition)
    {
        if (schema.Evaluate(definition, new EvaluationOptions { OutputFormat = OutputFormat.Flag }).IsValid)
        {
            return [];
        }

        var details = schema.Evaluate(definition,
            new EvaluationOptions { OutputFormat = OutputFormat.List, IncludeApplicatorErrors = false });
        var findings = new List<string>();
        foreach (var detail in details.Details ?? [])
        {
            if (detail.Errors is null || IsInsideIf(detail.EvaluationPath.ToString()))
            {
                continue;
            }

            var instance = detail.InstanceLocation.ToString();
            foreach (var (keyword, message) in detail.Errors)
            {
                var text = KeywordsQuotingTheValue.Contains(keyword)
                    ? $"Value does not satisfy the schema keyword '{keyword}'"
                    : message;
                findings.Add($"{(instance.Length == 0 ? "/" : instance)}: {text}");
            }
        }

        return findings.Count > 0 ? findings : [NoDetailFinding];
    }

    /// <summary>
    ///     The refusal of a definition that a schema with a self-referencing union cannot evaluate in bounded time: node
    ///     lists (If, ForEach, Group, Switch cases and default) nested more than <see cref="MaxDepthForRecursiveUnions" />
    ///     levels, or JSON nested more than <see cref="MaxJsonDepthForRecursiveUnions" /> levels; null when neither.
    /// </summary>
    private static string? RecursiveUnionRefusal(JsonNode? definition)
    {
        var nestingDepth = PipelineDefinitionLimits.MeasureNodes(definition, PipelineDefinitionLimits.MaxPipelineNodes,
            PipelineDefinitionLimits.MaxNestingDepth).Depth;
        if (nestingDepth > MaxDepthForRecursiveUnions)
        {
            return PipelineDefinitionLimits.Refusal(
                "The adapter's pipeline schema has a node union that cannot be evaluated in bounded time for node " +
                $"lists nested more than {MaxDepthForRecursiveUnions} levels deep; this definition nests " +
                $"{nestingDepth} levels.");
        }

        var jsonDepth = PipelineDefinitionLimits.MeasureJsonDepth(definition, PipelineDefinitionLimits.MaxJsonDepth);
        if (jsonDepth > MaxJsonDepthForRecursiveUnions)
        {
            return PipelineDefinitionLimits.Refusal(
                "The adapter's pipeline schema has a self-referencing union that cannot be evaluated in bounded time " +
                $"for JSON nested more than {MaxJsonDepthForRecursiveUnions} levels deep; this definition nests " +
                $"{jsonDepth} levels.");
        }

        return null;
    }

    /// <summary>
    ///     True when <paramref name="evaluationPath" /> lies inside an <c>if</c> subschema. A failing <c>if</c> is no
    ///     finding: it only selects whether its <c>then</c> or <c>else</c> applies (the type dispatch of a rewritten
    ///     node union fails the <c>if</c> of every node type but the node's own). A property named <c>if</c>
    ///     (<c>/properties/if</c>) is not the keyword.
    /// </summary>
    internal static bool IsInsideIf(string evaluationPath)
    {
        var segments = evaluationPath.Split('/');
        for (var i = 1; i < segments.Length; i++)
        {
            if (segments[i] == "if" && segments[i - 1] is not ("properties" or "patternProperties" or "$defs" or
                    "definitions" or "dependentSchemas"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The finding of a definition that does not parse: a fixed text plus the position, never the parser's text.</summary>
    internal static string ParseFailureMessage(Exception exception)
    {
        const string text = "The pipeline definition could not be parsed as YAML or JSON";
        return exception switch
        {
            YamlDotNet.Core.YamlException yaml => $"{text} (line {yaml.Start.Line}, column {yaml.Start.Column}).",
            System.Text.Json.JsonException { LineNumber: { } line } json =>
                $"{text} (line {line + 1}, position {json.BytePositionInLine + 1}).",
            _ => $"{text}."
        };
    }
}
