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
    /// <summary>JSON string escaping of every inserted value; the rendered file must parse as JSON.</summary>
    Json = 0,

    /// <summary>Every inserted value becomes a YAML double-quoted scalar; the rendered file must parse as YAML.</summary>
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
///     renders a workload config file from a template and the attributes of one runtime entity.
///     <para>
///         One pass over the template: every <c>{{ ... }}</c> is a placeholder. <c>{{entity.Attr}}</c> and
///         <c>{{entity.Attr.Member}}</c> read the config entity; every other expression is handed to
///         <c>resolveOther</c> (the controller's <c>{{service.*}}</c>, <c>{{domain.*}}</c>, <c>{{context.tenantId}}</c>).
///         An expression nobody resolves, an unknown or unset attribute, a composite attribute and - above all - a
///         SECRET attribute fail the render. Inserted values are escaped by file type and never scanned again, so a
///         value that itself looks like a placeholder stays text.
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

    /// <summary>Maximum size of a rendered config file; a ConfigMap holds at most 1 MiB.</summary>
    public const int MaxRenderedLength = 512 * 1024;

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

        string? error = null;
        var output = PlaceholderPattern.Replace(template, match =>
        {
            if (error is not null)
            {
                return match.Value;
            }

            var expression = match.Groups["expr"].Value.Trim();
            var entityMatch = EntityExpression.Match(expression);
            string? raw;
            if (entityMatch.Success)
            {
                raw = ReadEntityValue(entity, entityMatch.Groups["path"].Value, out error);
            }
            else if (expression.StartsWith("entity.", StringComparison.OrdinalIgnoreCase))
            {
                error = $"The placeholder '{{{{{expression}}}}}' is not a valid entity reference; use " +
                        "{{entity.<attribute>}} or {{entity.<attribute>.<member>}}.";
                raw = null;
            }
            else
            {
                raw = resolveOther("{{" + expression + "}}");
                if (raw is null)
                {
                    error = $"The placeholder '{{{{{expression}}}}}' is unknown.";
                }
            }

            return error is null ? Escape(raw!, fileType) : match.Value;
        });

        if (error is not null)
        {
            return new WorkloadConfigRenderResult(null, error);
        }

        if (output.Length > MaxRenderedLength)
        {
            return new WorkloadConfigRenderResult(null,
                $"The rendered config file is larger than {MaxRenderedLength} characters.");
        }

        var parseError = Check(output, fileType);
        return parseError is null
            ? new WorkloadConfigRenderResult(output, null)
            : new WorkloadConfigRenderResult(null, parseError);
    }

    private static string? ReadEntityValue(IConfigEntityAttributes entity, string path, out string? error)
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
        return FormatScalar(lookup.Value);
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

    /// <summary>Escapes one inserted value for the declared file type.</summary>
    internal static string Escape(string value, WorkloadConfigFileType fileType)
    {
        return fileType switch
        {
            // String content without the surrounding quotes: the template author writes "{{entity.X}}" for a string
            // and {{entity.Port}} for a number. Quotes, backslashes and control characters are escaped, so a value can
            // never end the string it sits in.
            WorkloadConfigFileType.Json => JsonStringContent(value),
            // A complete double-quoted scalar: the value can never become a mapping, a sequence or a second key.
            WorkloadConfigFileType.Yaml => "\"" + JsonStringContent(value) + "\"",
            _ => value,
        };
    }

    private static string JsonStringContent(string value)
    {
        var quoted = JsonSerializer.Serialize(value);
        return quoted.Substring(1, quoted.Length - 2);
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
                    var stream = new YamlStream();
                    stream.Load(new StringReader(content));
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
}
