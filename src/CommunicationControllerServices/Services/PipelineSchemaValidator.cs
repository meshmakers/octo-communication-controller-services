using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Pointer;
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
    /// <summary>
    ///     The refusal of every definition against a schema that keeps a self-referencing union after the type dispatch,
    ///     or applies a definition to itself twice on the same part of the definition: its evaluation costs time and
    ///     memory exponential in the nesting and multiplied by the number of nodes, so no depth limit bounds it.
    /// </summary>
    internal static readonly string RecursiveUnionRefusal = PipelineDefinitionLimits.Refusal(
        "The adapter's pipeline schema refers back to a definition more than once per level (a self-referencing " +
        "union or a repeated self-reference), so it cannot be evaluated in bounded time; no definition is validated " +
        "against it.");

    /// <summary>The finding of an invalid definition whose evaluation named no failing keyword.</summary>
    internal const string NoDetailFinding = "/: The definition does not match the adapter's pipeline schema.";

    /// <summary>
    ///     The finding when the adapter's pipeline schema cannot be built or evaluated. It names the exception type, so
    ///     an operator can tell the cause, and never its message, which can quote a value.
    /// </summary>
    internal static string SchemaNotEvaluableFinding(Exception cause) =>
        $"/: The adapter's pipeline schema could not be evaluated ({cause.GetType().Name}), so the definition cannot " +
        "be validated against it.";

    /// <summary>
    ///     Keywords whose JsonSchema.Net message quotes no value and no property name of the definition, only the
    ///     schema's own values ("Value should be at most 2 characters", "Required properties [...] are not present";
    ///     the empty keyword is a <c>false</c> schema). Every other keyword's finding names the keyword only: the
    ///     messages of <c>minimum</c>, <c>multipleOf</c> and the like quote the number, <c>propertyNames</c> quotes the
    ///     property names, and a keyword a library update adds or changes is covered the same way.
    /// </summary>
    internal static readonly IReadOnlySet<string> KeywordsWithAValueFreeMessage =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "", "type", "enum", "const", "required", "dependentRequired", "minLength", "maxLength", "pattern",
            "minItems", "maxItems", "uniqueItems", "contains", "minProperties", "maxProperties"
        };

    /// <summary>
    ///     The longest property name a finding's location shows; a longer one is replaced by its length. Declared property
    ///     names and the unknown property of a strict node are named in a location because a finding must say which
    ///     property is unknown or wrong (<see cref="Location" />).
    /// </summary>
    internal const int MaxLocationSegmentLength = 64;

    /// <summary>
    ///     The longest segment of digits a finding's location shows as an array index: a definition of at most
    ///     <see cref="PipelineDefinitionLimits.MaxDefinitionLength" /> characters has no array with a longer index. A longer
    ///     run of digits is a property name and shown as <c>&lt;property&gt;</c> unless the schema declares it.
    /// </summary>
    internal const int MaxArrayIndexLength = 6;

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
        catch (PipelineDefinitionLimitExceededException limit)
        {
            return [limit.Message];
        }
        catch (Exception e)
        {
            return [SchemaNotEvaluableFinding(e)];
        }

        if (compiled.RecursiveUnions || compiled.Schema is null)
        {
            return [RecursiveUnionRefusal];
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
            catch (Exception e)
            {
                return [SchemaNotEvaluableFinding(e)];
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
    ///     within the budget. A failing keyword below a union that passed is no finding: the failed branch of an
    ///     <c>anyOf</c> or <c>oneOf</c> that another branch satisfied (<c>countPath</c> of a Take@1 that sets
    ///     <c>count</c>) does not make the definition invalid. An invalid definition always yields at least one finding.
    /// </summary>
    private static List<string> Evaluate(JsonSchema schema, JsonElement definition)
    {
        if (schema.Evaluate(definition, new EvaluationOptions { OutputFormat = OutputFormat.Flag }).IsValid)
        {
            return [];
        }

        var details = schema.Evaluate(definition,
            new EvaluationOptions { OutputFormat = OutputFormat.List, IncludeApplicatorErrors = false });
        var passedBranches = new List<(JsonPointer Union, JsonPointer Instance)>();
        foreach (var unit in details.Details ?? [])
        {
            if (unit.IsValid && IsUnionBranch(unit.EvaluationPath) && unit.EvaluationPath.GetParent() is { } union)
            {
                passedBranches.Add((union, unit.InstanceLocation));
            }
        }

        var findings = new List<string>();
        foreach (var detail in details.Details ?? [])
        {
            if (detail.Errors is null || IsInsideIf(detail.EvaluationPath) ||
                IsInAPassedUnion(detail.EvaluationPath, detail.InstanceLocation, passedBranches))
            {
                continue;
            }

            foreach (var (keyword, message) in detail.Errors)
            {
                var instance = Location(detail.InstanceLocation.ToString(), detail.EvaluationPath.ToString(), keyword);
                var text = KeywordsWithAValueFreeMessage.Contains(keyword)
                    ? message
                    : $"Value does not satisfy the schema keyword '{keyword}'";
                findings.Add($"{instance}: {text}");
            }
        }

        findings.InsertRange(0, OverMatchedOneOfFindings(details.Details ?? [], passedBranches));
        return findings.Count > 0 ? findings : [NoDetailFinding];
    }

    /// <summary>
    ///     A <c>oneOf</c> that more than one branch satisfied fails, but without <c>IncludeApplicatorErrors</c> the list
    ///     output carries no error for it (<c>oneOf</c> is an applicator), so the definition would get only
    ///     <see cref="NoDetailFinding" />. One finding per such <c>oneOf</c> and instance names the instance and the number
    ///     of branches that matched (a <c>message</c> and a <c>messagePath</c> of a Fail@1 together). These findings come
    ///     first, so the cap on listed findings never drops them.
    /// </summary>
    private static IEnumerable<string> OverMatchedOneOfFindings(IEnumerable<EvaluationResults> units,
        List<(JsonPointer Union, JsonPointer Instance)> passedBranches)
    {
        var matchedBranches = new Dictionary<(string Union, string Instance), HashSet<string>>();
        foreach (var unit in units)
        {
            var isOneOfBranch = unit.IsValid && IsUnionBranch(unit.EvaluationPath) &&
                                unit.EvaluationPath[unit.EvaluationPath.SegmentCount - 2] == "oneOf";
            if (!isOneOfBranch || IsInsideIf(unit.EvaluationPath) ||
                IsInsideKeyword(unit.EvaluationPath.ToString(), "not") ||
                IsInsideKeyword(unit.EvaluationPath.ToString(), "contains") ||
                unit.EvaluationPath.GetParent() is not { } union ||
                IsInAPassedUnion(union, unit.InstanceLocation, passedBranches))
            {
                continue;
            }

            var key = (union.ToString(), unit.InstanceLocation.ToString());
            if (!matchedBranches.TryGetValue(key, out var branches))
            {
                branches = new HashSet<string>(StringComparer.Ordinal);
                matchedBranches[key] = branches;
            }

            branches.Add(unit.EvaluationPath.ToString());
        }

        foreach (var ((union, instance), branches) in matchedBranches)
        {
            if (branches.Count < 2)
            {
                continue;
            }

            var location = Location(instance, union, "oneOf");
            yield return $"{location}: Value matches {branches.Count} alternatives of the schema keyword 'oneOf', " +
                         "exactly one is allowed";
        }
    }

    // True when the path ends in a branch of an anyOf or oneOf keyword (not a property of that name).
    private static bool IsUnionBranch(JsonPointer evaluationPath)
    {
        var count = evaluationPath.SegmentCount;
        if (count < 2 || !(evaluationPath[count - 2] == "anyOf" || evaluationPath[count - 2] == "oneOf"))
        {
            return false;
        }

        return count < 3 || !(evaluationPath[count - 3] == "properties" ||
                              evaluationPath[count - 3] == "patternProperties" ||
                              evaluationPath[count - 3] == "dependentSchemas");
    }

    // True when the unit lies below a union one of whose branches passed at or above its instance location.
    private static bool IsInAPassedUnion(JsonPointer evaluationPath, JsonPointer instanceLocation,
        List<(JsonPointer Union, JsonPointer Instance)> passedBranches)
    {
        foreach (var (union, instance) in passedBranches)
        {
            if (evaluationPath.SegmentCount > union.SegmentCount && evaluationPath.StartsWith(union) &&
                instanceLocation.StartsWith(instance))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     True when <paramref name="evaluationPath" /> lies inside an <c>if</c> subschema. A failing <c>if</c> is no
    ///     finding: it only selects whether its <c>then</c> or <c>else</c> applies (the type dispatch of a rewritten
    ///     node union fails the <c>if</c> of every node type but the node's own). A property named <c>if</c>
    ///     (<c>/properties/if</c>) is not the keyword.
    /// </summary>
    internal static bool IsInsideIf(JsonPointer evaluationPath)
    {
        for (var i = 0; i < evaluationPath.SegmentCount; i++)
        {
            if (evaluationPath[i] == "if" && !(i > 0 && (evaluationPath[i - 1] == "properties" ||
                                              evaluationPath[i - 1] == "patternProperties" ||
                                              evaluationPath[i - 1] == "$defs" ||
                                              evaluationPath[i - 1] == "definitions" ||
                                              evaluationPath[i - 1] == "dependentSchemas")))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     The instance location of a finding as shown: <c>/</c> for the root; an array index; a property name the schema
    ///     declares (it follows <c>properties</c> in the evaluation path); and the unknown property a strict node refused
    ///     (the last segment when the evaluation path ends in <c>additionalProperties</c> or
    ///     <c>unevaluatedProperties</c> and the error is the false schema's, whose <paramref name="keyword" /> is empty;
    ///     a keyword of an <c>additionalProperties</c> schema evaluated a map's value). Every other property name is a key the definition's author chose, such as a key
    ///     of a free-form map, and is shown as <c>&lt;property&gt;</c>; the property name a <c>propertyNames</c>
    ///     subschema evaluated is shown as <c>&lt;property name&gt;</c>. A shown name longer than
    ///     <see cref="MaxLocationSegmentLength" /> is replaced by <c>&lt;N characters&gt;</c>, control characters are
    ///     escaped.
    /// </summary>
    internal static string Location(string instanceLocation, string evaluationPath, string keyword)
    {
        if (instanceLocation.Length == 0)
        {
            return "/";
        }

        var evaluationSegments = evaluationPath.Split('/');
        var declared = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 1; i < evaluationSegments.Length; i++)
        {
            if (evaluationSegments[i - 1] == "properties")
            {
                declared.Add(evaluationSegments[i]);
            }
        }

        var refusedAsUnknown = keyword.Length == 0 &&
                               evaluationSegments[^1] is "additionalProperties" or "unevaluatedProperties";
        var segments = instanceLocation.Split('/');
        var shown = new List<string>(segments.Length);
        for (var i = 1; i < segments.Length; i++)
        {
            var segment = segments[i];
            var last = i == segments.Length - 1;
            if (last && IsInsideKeyword(evaluationPath, "propertyNames"))
            {
                shown.Add("<property name>");
            }
            else if (segment.Length <= MaxArrayIndexLength && segment.All(char.IsAsciiDigit))
            {
                shown.Add(segment);
            }
            else if (!declared.Contains(segment) && !(last && refusedAsUnknown))
            {
                shown.Add("<property>");
            }
            else if (segment.Length > MaxLocationSegmentLength)
            {
                shown.Add($"<{segment.Length} characters>");
            }
            else
            {
                shown.Add(string.Concat(segment.Select(c => char.IsControl(c) ? $"\\u{(int)c:x4}" : c.ToString())));
            }
        }

        return "/" + string.Join('/', shown);
    }

    // True when a segment of the evaluation path is the keyword, not a property or definition of that name.
    private static bool IsInsideKeyword(string evaluationPath, string keyword)
    {
        var segments = evaluationPath.Split('/');
        for (var i = 1; i < segments.Length; i++)
        {
            if (segments[i] == keyword && segments[i - 1] is not ("properties" or "patternProperties" or "$defs" or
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
