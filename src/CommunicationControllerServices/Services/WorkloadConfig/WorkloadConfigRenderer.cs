using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services.WorkloadConfig;

/// <summary>How an inserted value is escaped and how the rendered file is checked (CK enum ConfigFileType).</summary>
public enum WorkloadConfigFileType
{
    /// <summary>
    ///     Inside a JSON string: string escaping. Outside a string: only a number or boolean attribute. The rendered
    ///     file must parse as JSON and keep the structure of the template.
    /// </summary>
    Json = 0,

    /// <summary>
    ///     Escaped for the YAML context of the placeholder (double-quoted, single-quoted or a whole plain scalar); other
    ///     contexts are refused. The rendered file must parse as YAML and keep the structure of the template.
    /// </summary>
    Yaml = 1,

    /// <summary>Values are inserted unchanged; nothing is checked.</summary>
    Text = 2,
}

/// <summary>What an attribute path of the config entity points at.</summary>
public enum ConfigAttributeKind
{
    /// <summary>The type has no attribute (or record member) of that name.</summary>
    Unknown,

    /// <summary>A scalar value that may be inserted into a config file (string, number, boolean, date, enum).</summary>
    Scalar,

    /// <summary>A SECRET attribute: never inserted into a config file, only projected as a Kubernetes Secret entry.</summary>
    Secret,

    /// <summary>An attribute the CK does not expose to readers outside methods: never inserted, never projected.</summary>
    Hidden,

    /// <summary>A record, a record array or an array: not a single value.</summary>
    Composite,

    /// <summary>A record or record array that holds a SECRET member somewhere below it.</summary>
    CompositeWithSecret,
}

/// <summary>Result of looking up one attribute path on the config entity.</summary>
/// <param name="Kind">What the path points at.</param>
/// <param name="Value">The stored value (null when the attribute is defined but not set).</param>
/// <param name="AttributeName">The canonical (CK) name of the path, for messages.</param>
public sealed record ConfigAttributeLookup(ConfigAttributeKind Kind, object? Value, string AttributeName);

/// <summary>Read access to the attributes of the config entity, by path (<c>Attr</c> or <c>Attr.Member</c>).</summary>
public interface IConfigEntityAttributes
{
    /// <summary>Looks up one attribute path; never throws for an unknown name.</summary>
    ConfigAttributeLookup Lookup(IReadOnlyList<string> path);
}

/// <summary>Outcome of a render: the content, or the reason it failed (never a value of the entity).</summary>
public sealed record WorkloadConfigRenderResult(string? Content, string? Error)
{
    /// <summary>True when the template rendered and the result passed the check of its file type.</summary>
    public bool Succeeded => Error is null;
}

/// <summary>
///     Renders a workload config file from a template and the attributes of one runtime entity.
///     <para>
///         One pass over the template: every <c>{{ ... }}</c> is a placeholder. <c>{{entity.Attr}}</c> and
///         <c>{{entity.Attr.Member}}</c> read the config entity; every other expression is handed to
///         <c>resolveOther</c> (the controller's <c>{{service.*}}</c>, <c>{{domain.*}}</c>, <c>{{context.tenantId}}</c>).
///         An expression nobody resolves, an unknown or unset attribute, a composite attribute and - above all - a
///         SECRET attribute fail the render. Inserted values are never scanned again, so a value that itself looks
///         like a placeholder stays text.
///     </para>
///     <para>
///         Invariant: an inserted value never changes the structure of a JSON or YAML file - it cannot add a key or an
///         item, end the string it sits in, or change the type the template gives it. Each placeholder is escaped for
///         the syntactic context it stands in (<see cref="Classify" />); a context in which a value cannot be escaped
///         safely is refused with an error naming the placeholder. As a second line of defence the rendered file is
///         compared with a reference render that inserts a neutral value at every placeholder: a different tree shape
///         refuses the file.
///     </para>
///     <para>
///         🔴 Messages name attributes and placeholders only, never a value: they reach the workload's
///         <c>LastDeploymentError</c>, the deploy caller and the log.
///     </para>
/// </summary>
public static class WorkloadConfigRenderer
{
    // Any {{ ... }} without braces inside. Anything that looks like a placeholder is one: in a config template an
    // unrecognised expression is a mistake, not literal text (unlike ValuesYaml, where charts ship Go templates).
    private static readonly Regex PlaceholderPattern = new(@"\{\{(?<expr>[^{}]*)\}\}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex EntityExpression = new(
        @"^entity\.(?<path>[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)?)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    // Stands in for a placeholder while the template's syntax is classified (a private-use character).
    private const char Marker = '\uE000';

    /// <summary>Maximum size of a rendered config file; a ConfigMap holds at most 1 MiB.</summary>
    public const int MaxRenderedLength = 512 * 1024;

    /// <summary>The syntactic context a placeholder stands in.</summary>
    internal enum InsertContext
    {
        /// <summary>A Text file: the value is inserted unchanged.</summary>
        Text,

        /// <summary>Inside a JSON string.</summary>
        JsonString,

        /// <summary>Outside a JSON string: only a number or boolean literal.</summary>
        JsonLiteral,

        /// <summary>Inside a YAML double-quoted scalar.</summary>
        YamlDoubleQuoted,

        /// <summary>Inside a YAML single-quoted scalar.</summary>
        YamlSingleQuoted,

        /// <summary>Inside a YAML comment.</summary>
        YamlComment,

        /// <summary>The whole of a plain YAML node (a value, a key, a sequence or flow item).</summary>
        YamlPlainNode,

        /// <summary>Part of a longer plain YAML scalar: cannot be escaped, refused.</summary>
        YamlPlainPartial,

        /// <summary>Inside a YAML block scalar (<c>|</c> or <c>&gt;</c>): cannot be escaped, refused.</summary>
        YamlBlockScalar,

        /// <summary>Directly after a backslash inside a quoted string: the value would complete an escape, refused.</summary>
        AfterBackslash,
    }

    /// <summary>
    ///     Renders <paramref name="template" />. <paramref name="resolveOther" /> gets the full placeholder text
    ///     (e.g. <c>{{service.AUTHORITY}}</c>) and returns its value, or null when it does not know it.
    /// </summary>
    public static WorkloadConfigRenderResult Render(string? template, WorkloadConfigFileType fileType,
        IConfigEntityAttributes entity, Func<string, string?> resolveOther)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(resolveOther);

        if (string.IsNullOrWhiteSpace(template))
        {
            return new WorkloadConfigRenderResult(null, "The config file template is empty.");
        }

        if (template.Contains(Marker, StringComparison.Ordinal))
        {
            return new WorkloadConfigRenderResult(null,
                "The config file template contains the reserved character U+E000.");
        }

        var matches = PlaceholderPattern.Matches(template);
        var contexts = Classify(template, matches, fileType);

        var output = new StringBuilder(template.Length);
        var reference = new StringBuilder(template.Length);
        var position = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            output.Append(template, position, match.Index - position);
            reference.Append(template, position, match.Index - position);
            position = match.Index + match.Length;

            var expression = match.Groups["expr"].Value.Trim();
            var placeholder = "{{" + expression + "}}";
            var value = ResolveValue(expression, entity, resolveOther, out var error);
            if (error is not null)
            {
                return new WorkloadConfigRenderResult(null, error);
            }

            var inserted = Insert(value!, contexts[i], placeholder, out error);
            if (error is not null)
            {
                return new WorkloadConfigRenderResult(null, error);
            }

            output.Append(inserted);
            reference.Append(Insert(Neutral(value!), contexts[i], placeholder, out _));
        }

        output.Append(template, position, template.Length - position);
        reference.Append(template, position, template.Length - position);

        var content = output.ToString();
        if (content.Length > MaxRenderedLength)
        {
            return new WorkloadConfigRenderResult(null,
                $"The rendered config file is larger than {MaxRenderedLength} characters.");
        }

        var parseError = Check(content, fileType);
        if (parseError is not null)
        {
            return new WorkloadConfigRenderResult(null, parseError);
        }

        if (matches.Count > 0 && !SameStructure(content, reference.ToString(), fileType))
        {
            var names = string.Join(", ", matches.Select(m => "{{" + m.Groups["expr"].Value.Trim() + "}}").Distinct());
            return new WorkloadConfigRenderResult(null,
                $"An inserted value changes the structure of the rendered config file (placeholders: {names}); " +
                "check the quoting of the placeholders.");
        }

        return new WorkloadConfigRenderResult(content, null);
    }

    private static object? ResolveValue(string expression, IConfigEntityAttributes entity,
        Func<string, string?> resolveOther, out string? error)
    {
        var entityMatch = EntityExpression.Match(expression);
        if (entityMatch.Success)
        {
            return ReadEntityValue(entity, entityMatch.Groups["path"].Value, out error);
        }

        if (expression.StartsWith("entity.", StringComparison.OrdinalIgnoreCase))
        {
            error = $"The placeholder '{{{{{expression}}}}}' is not a valid entity reference; use " +
                    "{{entity.<attribute>}} or {{entity.<attribute>.<member>}}.";
            return null;
        }

        var raw = resolveOther("{{" + expression + "}}");
        error = raw is null ? $"The placeholder '{{{{{expression}}}}}' is unknown." : null;
        return raw;
    }

    private static object? ReadEntityValue(IConfigEntityAttributes entity, string path, out string? error)
    {
        var lookup = entity.Lookup(path.Split('.'));
        var name = string.IsNullOrEmpty(lookup.AttributeName) ? path : lookup.AttributeName;
        switch (lookup.Kind)
        {
            case ConfigAttributeKind.Unknown:
                error = $"The config entity has no attribute '{path}'.";
                return null;
            case ConfigAttributeKind.Hidden:
                error = $"The attribute '{name}' is not readable outside CK methods; a config file must not contain it.";
                return null;
            case ConfigAttributeKind.Secret:
                error = $"The attribute '{name}' is a SECRET attribute; a config file must not contain it. " +
                        "Hand it to the workload with a secret projection instead.";
                return null;
            case ConfigAttributeKind.CompositeWithSecret:
                error = $"The attribute '{name}' holds a SECRET member; a config file must not contain it.";
                return null;
            case ConfigAttributeKind.Composite:
                error = $"The attribute '{name}' is not a single value; reference one member with " +
                        "{{entity.<attribute>.<member>}}.";
                return null;
        }

        if (lookup.Value is null)
        {
            error = $"The attribute '{name}' of the config entity has no value.";
            return null;
        }

        error = null;
        return lookup.Value;
    }

    /// <summary>Invariant text of a scalar CK value.</summary>
    internal static string FormatScalar(object value)
    {
        return value switch
        {
            string s => s,
            bool b => b ? "true" : "false",
            DateTime dt => dt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
    }

    /// <summary>
    ///     The value as an unquoted JSON/YAML literal when its CK type is a number or a boolean, else null. The CK type
    ///     decides, never the text: a string attribute holding "8080" stays a string.
    /// </summary>
    internal static string? TypedLiteral(object value)
    {
        return value switch
        {
            bool b => b ? "true" : "false",
            sbyte or byte or short or ushort or int or uint or long or ulong =>
                ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
            float f when float.IsFinite(f) => f.ToString("R", CultureInfo.InvariantCulture),
            double d when double.IsFinite(d) => d.ToString("R", CultureInfo.InvariantCulture),
            decimal m => m.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    // A value of the same kind that cannot change any structure: the reference render inserts it.
    private static object Neutral(object value)
    {
        return value switch
        {
            bool => false,
            _ when TypedLiteral(value) is not null => 0,
            _ => "x",
        };
    }

    /// <summary>Escapes one value for the context its placeholder stands in, or refuses the context.</summary>
    internal static string? Insert(object value, InsertContext context, string placeholder, out string? error)
    {
        error = null;
        var text = FormatScalar(value);
        switch (context)
        {
            case InsertContext.Text:
                return text;
            case InsertContext.JsonString:
                return JsonStringContent(text);
            case InsertContext.JsonLiteral:
            {
                var literal = TypedLiteral(value);
                if (literal is null)
                {
                    error = $"The placeholder '{placeholder}' stands outside a JSON string, but its value is not a " +
                            "number or boolean attribute; put the placeholder in quotes.";
                }

                return literal;
            }
            case InsertContext.YamlDoubleQuoted:
            case InsertContext.YamlComment:
                return YamlDoubleQuotedContent(text);
            case InsertContext.YamlSingleQuoted:
                if (text.Any(IsYamlBreakOrControl))
                {
                    error = $"The value of '{placeholder}' holds a line break or control character, which a " +
                            "single-quoted YAML scalar cannot hold; use a double-quoted scalar.";
                    return null;
                }

                return text.Replace("'", "''", StringComparison.Ordinal);
            case InsertContext.YamlPlainNode:
                return TypedLiteral(value) ?? "\"" + YamlDoubleQuotedContent(text) + "\"";
            case InsertContext.YamlPlainPartial:
                error = $"The placeholder '{placeholder}' is part of a longer unquoted YAML scalar, where its value " +
                        "cannot be escaped; put the whole scalar in double quotes.";
                return null;
            case InsertContext.YamlBlockScalar:
                error = $"The placeholder '{placeholder}' stands in a YAML block scalar (| or >), where its value " +
                        "cannot be escaped; use a double-quoted scalar.";
                return null;
            case InsertContext.AfterBackslash:
                error = $"The placeholder '{placeholder}' directly follows a backslash inside a quoted string; " +
                        "the inserted value would complete the escape sequence.";
                return null;
            default:
                error = $"The placeholder '{placeholder}' stands in a context that cannot be escaped.";
                return null;
        }
    }

    private static string JsonStringContent(string value)
    {
        var quoted = JsonSerializer.Serialize(value);
        return quoted.Substring(1, quoted.Length - 2);
    }

    // YAML treats NEL, LS and PS as line breaks too; a BOM and other controls are not printable.
    private static bool IsYamlBreakOrControl(char c) =>
        c < 0x20 || (c >= 0x7F && c <= 0x9F) || c == '\u2028' || c == '\u2029' || c == '\uFEFF';

    /// <summary>Content of a YAML double-quoted scalar (without the quotes): no line break survives unescaped.</summary>
    internal static string YamlDoubleQuotedContent(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (IsYamlBreakOrControl(c) ||
                        (char.IsHighSurrogate(c) && (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))) ||
                        (char.IsLowSurrogate(c) && (i == 0 || !char.IsHighSurrogate(value[i - 1]))))
                    {
                        sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>Finds the syntactic context of every placeholder, in order.</summary>
    internal static IReadOnlyList<InsertContext> Classify(string template, MatchCollection matches,
        WorkloadConfigFileType fileType)
    {
        if (fileType == WorkloadConfigFileType.Text)
        {
            return Enumerable.Repeat(InsertContext.Text, matches.Count).ToList();
        }

        var skeleton = new StringBuilder(template.Length);
        var position = 0;
        foreach (Match match in matches)
        {
            skeleton.Append(template, position, match.Index - position).Append(Marker);
            position = match.Index + match.Length;
        }

        skeleton.Append(template, position, template.Length - position);
        return fileType == WorkloadConfigFileType.Json
            ? ClassifyJson(skeleton.ToString())
            : ClassifyYaml(skeleton.ToString());
    }

    private static List<InsertContext> ClassifyJson(string skeleton)
    {
        var contexts = new List<InsertContext>();
        var inString = false;
        for (var i = 0; i < skeleton.Length; i++)
        {
            var c = skeleton[i];
            if (inString)
            {
                if (c == '\\')
                {
                    if (i + 1 < skeleton.Length && skeleton[i + 1] == Marker)
                    {
                        contexts.Add(InsertContext.AfterBackslash);
                    }

                    i++;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                else if (c == Marker)
                {
                    contexts.Add(InsertContext.JsonString);
                }
            }
            else if (c == '"')
            {
                inString = true;
            }
            else if (c == Marker)
            {
                contexts.Add(InsertContext.JsonLiteral);
            }
        }

        return contexts;
    }

    // A YAML reader for the contexts of placeholders only. Where it can be wrong it errs towards a refused context,
    // and the structure comparison of Render catches what it misjudges.
    private static List<InsertContext> ClassifyYaml(string skeleton)
    {
        var contexts = new List<InsertContext>();
        var inDouble = false;
        var inSingle = false;
        var flowDepth = 0;
        var blockParentIndent = -1;

        foreach (var rawLine in skeleton.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var indent = line.Length - line.TrimStart(' ').Length;

            if (blockParentIndent >= 0)
            {
                if (line.Trim().Length == 0 || indent > blockParentIndent)
                {
                    contexts.AddRange(line.Where(c => c == Marker).Select(_ => InsertContext.YamlBlockScalar));
                    continue;
                }

                blockParentIndent = -1;
            }

            for (var i = 0; i < line.Length; i++)
            {
                var c = line[i];
                if (inDouble)
                {
                    if (c == '\\')
                    {
                        if (i + 1 < line.Length && line[i + 1] == Marker)
                        {
                            contexts.Add(InsertContext.AfterBackslash);
                        }

                        i++;
                    }
                    else if (c == '"')
                    {
                        inDouble = false;
                    }
                    else if (c == Marker)
                    {
                        contexts.Add(InsertContext.YamlDoubleQuoted);
                    }

                    continue;
                }

                if (inSingle)
                {
                    if (c == '\'')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '\'')
                        {
                            i++;
                        }
                        else
                        {
                            inSingle = false;
                        }
                    }
                    else if (c == Marker)
                    {
                        contexts.Add(InsertContext.YamlSingleQuoted);
                    }

                    continue;
                }

                if (c == '#' && (i == 0 || line[i - 1] == ' ' || line[i - 1] == '\t'))
                {
                    contexts.AddRange(line.Skip(i).Where(ch => ch == Marker).Select(_ => InsertContext.YamlComment));
                    break;
                }

                var nodeStart = IsYamlNodeStart(line, i, flowDepth);
                switch (c)
                {
                    case '"' when nodeStart:
                        inDouble = true;
                        break;
                    case '\'' when nodeStart:
                        inSingle = true;
                        break;
                    case '[' or '{' when nodeStart || flowDepth > 0:
                        flowDepth++;
                        break;
                    case ']' or '}' when flowDepth > 0:
                        flowDepth--;
                        break;
                    case '|' or '>' when nodeStart && flowDepth == 0 && IsBlockScalarHeader(line, i + 1):
                        blockParentIndent = indent;
                        break;
                    case Marker:
                        contexts.Add(nodeStart && IsYamlNodeEnd(line, i + 1, flowDepth)
                            ? InsertContext.YamlPlainNode
                            : InsertContext.YamlPlainPartial);
                        break;
                }
            }
        }

        return contexts;
    }

    // True when a node may begin at line[index]: after the indentation, a "- ", "? " or ": " indicator, or a flow
    // indicator.
    private static bool IsYamlNodeStart(string line, int index, int flowDepth)
    {
        var j = index - 1;
        var whitespace = false;
        while (j >= 0 && (line[j] == ' ' || line[j] == '\t'))
        {
            j--;
            whitespace = true;
        }

        if (j < 0)
        {
            return true;
        }

        var previous = line[j];
        if (previous is '[' or '{' || (flowDepth > 0 && previous == ','))
        {
            return true;
        }

        if (!whitespace)
        {
            return false;
        }

        return previous switch
        {
            ':' => true,
            '-' or '?' => IsYamlNodeStart(line, j, flowDepth),
            _ => false,
        };
    }

    // True when the node that began before line[index] ends there: end of line, a comment, a key's ": " or a flow
    // separator.
    private static bool IsYamlNodeEnd(string line, int index, int flowDepth)
    {
        var j = index;
        while (j < line.Length && (line[j] == ' ' || line[j] == '\t'))
        {
            j++;
        }

        if (j >= line.Length)
        {
            return true;
        }

        var c = line[j];
        return (c == '#' && j > index) ||
               (c == ':' && (j + 1 >= line.Length || line[j + 1] == ' ' || line[j + 1] == '\t')) ||
               (flowDepth > 0 && c is ',' or ']' or '}');
    }

    // After "|" or ">": optional chomping and indentation indicators, then only blanks or a comment.
    private static bool IsBlockScalarHeader(string line, int index)
    {
        var j = index;
        while (j < line.Length && j < index + 2 && (line[j] is '+' or '-' || (line[j] >= '1' && line[j] <= '9')))
        {
            j++;
        }

        var rest = line[j..];
        var trimmed = rest.TrimStart(' ', '\t');
        return trimmed.Length == 0 || (trimmed[0] == '#' && trimmed.Length < rest.Length);
    }

    private static string? Check(string content, WorkloadConfigFileType fileType)
    {
        switch (fileType)
        {
            case WorkloadConfigFileType.Json:
                try
                {
                    using var _ = JsonDocument.Parse(content);
                    return null;
                }
                catch (JsonException e)
                {
                    // The position only: JsonException messages may quote the offending text.
                    return $"The rendered config file is not valid JSON (line {(e.LineNumber ?? 0) + 1}, " +
                           $"position {(e.BytePositionInLine ?? 0) + 1}).";
                }
            case WorkloadConfigFileType.Yaml:
                try
                {
                    LoadYaml(content);
                    return null;
                }
                catch (YamlException e)
                {
                    return $"The rendered config file is not valid YAML (line {e.Start.Line}, column {e.Start.Column}).";
                }
                catch (InvalidOperationException)
                {
                    // The YAML scanner throws this for some malformed documents; its message may quote input.
                    return "The rendered config file is not valid YAML.";
                }
            default:
                return null;
        }
    }

    private static YamlStream LoadYaml(string content)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(content));
        return stream;
    }

    // Same tree shape: node kinds, member and item counts, scalar styles and tags. Scalar text may differ.
    private static bool SameStructure(string content, string reference, WorkloadConfigFileType fileType)
    {
        try
        {
            switch (fileType)
            {
                case WorkloadConfigFileType.Json:
                {
                    using var actual = JsonDocument.Parse(content);
                    using var expected = JsonDocument.Parse(reference);
                    return SameJson(actual.RootElement, expected.RootElement);
                }
                case WorkloadConfigFileType.Yaml:
                {
                    var actual = LoadYaml(content);
                    var expected = LoadYaml(reference);
                    return actual.Documents.Count == expected.Documents.Count &&
                           actual.Documents.Zip(expected.Documents).All(d => SameYaml(d.First.RootNode, d.Second.RootNode));
                }
                default:
                    return true;
            }
        }
        catch (Exception e) when (e is JsonException or YamlException or InvalidOperationException)
        {
            // The reference does not parse while the rendered file does: the inserted values made the difference.
            return false;
        }
    }

    private static bool SameJson(JsonElement actual, JsonElement expected)
    {
        // true and false are one kind: the neutral boolean is false.
        static JsonValueKind Kind(JsonElement e) => e.ValueKind == JsonValueKind.True ? JsonValueKind.False : e.ValueKind;
        if (Kind(actual) != Kind(expected))
        {
            return false;
        }

        return actual.ValueKind switch
        {
            JsonValueKind.Object => actual.EnumerateObject().Count() == expected.EnumerateObject().Count() &&
                                    actual.EnumerateObject().Zip(expected.EnumerateObject())
                                        .All(p => SameJson(p.First.Value, p.Second.Value)),
            JsonValueKind.Array => actual.GetArrayLength() == expected.GetArrayLength() &&
                                   actual.EnumerateArray().Zip(expected.EnumerateArray())
                                       .All(p => SameJson(p.First, p.Second)),
            _ => true,
        };
    }

    private static bool SameYaml(YamlNode actual, YamlNode expected)
    {
        if (actual.NodeType != expected.NodeType || actual.Tag != expected.Tag)
        {
            return false;
        }

        return actual switch
        {
            YamlScalarNode scalar => scalar.Style == ((YamlScalarNode)expected).Style,
            YamlSequenceNode sequence => sequence.Children.Count == ((YamlSequenceNode)expected).Children.Count &&
                                         sequence.Children.Zip(((YamlSequenceNode)expected).Children)
                                             .All(p => SameYaml(p.First, p.Second)),
            YamlMappingNode mapping => mapping.Children.Count == ((YamlMappingNode)expected).Children.Count &&
                                       mapping.Children.Zip(((YamlMappingNode)expected).Children)
                                           .All(p => SameYaml(p.First.Key, p.Second.Key) &&
                                                     SameYaml(p.First.Value, p.Second.Value)),
            _ => true,
        };
    }
}
