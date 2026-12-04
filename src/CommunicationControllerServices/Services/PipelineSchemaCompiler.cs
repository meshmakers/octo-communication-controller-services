using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace Meshmakers.Octo.Backend.CommunicationControllerServices.Services;

/// <summary>
///     Builds the adapter's composite pipeline JSON Schema for the deploy-time validation
///     (<see cref="PipelineSchemaValidator" />) without retaining it in the process, and in a shape whose evaluation
///     cost grows linearly with the definition. Ported from the MCP server's <c>PipelineSchemaCompiler</c>
///     (octo-mcp-service), so a definition gets the same verdict at deploy and in <c>validate_pipeline_definition</c>.
///     <para>
///     Retention: JsonSchema.Net registers every schema it builds in <see cref="BuildOptions.SchemaRegistry" />,
///     which defaults to the process-wide <see cref="SchemaRegistry.Global" />. The composite schema carries no
///     <c>$id</c> (the generator strips it), so each build got a fresh random base URI and stayed in the
///     global registry for the life of the pod: every validation call leaked the whole compiled schema and
///     the MCP pod was OOM-killed during agent runs. A per-call registry keeps the schema collectable; it
///     still falls back to the global registry for the JSON Schema meta-schemas.
///     </para>
///     <para>
///     Cost: the pipeline SDK's generator emits <c>$defs/TransformationNode</c> (and <c>TriggerNode</c>) as a
///     <c>oneOf</c> over every node schema, and every child-capable node refers back to
///     <c>TransformationNode</c> for its nested <c>transformations</c>. A <c>oneOf</c> evaluates every branch, so
///     each level of nested control nodes (If inside If inside If, ...) is evaluated once per child-capable
///     node schema; with the list output format the evaluator keeps all of those results, and the memory grows
///     by about one order of magnitude per nesting level (four levels exhausted the MCP process).
///     <see cref="Discriminate" /> rewrites such a <c>oneOf</c> into a dispatch on the node's <c>type</c>
///     discriminator, so only the schema of the node's own type is evaluated. The verdict stays the same: every
///     branch requires <c>type</c> with its own <c>const</c>, so at most one branch can match, and the
///     <c>oneOf</c> holds exactly when the branch of the node's type holds.
///     </para>
/// </summary>
internal static class PipelineSchemaCompiler
{
    /// <summary>The result of <see cref="Compile" />.</summary>
    /// <param name="Schema">The compiled schema; null when <paramref name="RecursiveUnions" /> refused it before the build.</param>
    /// <param name="Discriminated">
    ///     True when at least one node <c>oneOf</c> was rewritten into a dispatch on <c>type</c>; false when the
    ///     schema has no part of the generator's shape and is evaluated as it came.
    /// </param>
    /// <param name="RecursiveUnions">
    ///     True when, after the rewrite, a definition is still a <c>oneOf</c> / <c>anyOf</c> that refers to itself
    ///     from two of its branches, or applies itself twice to the same descendant through any other keyword
    ///     (<see cref="HasRecursiveUnions(JsonObject)" />). Evaluating nested instances against such a schema costs time and memory
    ///     exponential in the nesting depth, in every output format: the evaluator walks each branch's properties
    ///     (the nested list included) before it reaches the failing discriminator.
    /// </param>
    public sealed record CompiledPipelineSchema(JsonSchema? Schema, bool Discriminated, bool RecursiveUnions);

    /// <summary>Maximum length of the adapter's pipeline schema text, in characters.</summary>
    public const int MaxSchemaLength = 4_000_000;

    /// <summary>Maximum number of definitions under <c>$defs</c> / <c>definitions</c> of the adapter's pipeline schema.</summary>
    public const int MaxDefinitions = 2_000;

    /// <summary>Maximum number of references (<c>$ref</c>, <c>$dynamicRef</c>, <c>$recursiveRef</c>) in the schema.</summary>
    public const int MaxReferences = 4_000;

    /// <summary>
    ///     Maximum length of a chain of definitions that refer to each other for the same instance (<c>A: $ref B</c>,
    ///     <c>B: allOf [$ref C]</c>, ...). The evaluation recurses once per link on every instance level, and a stack
    ///     overflow cannot be caught.
    /// </summary>
    public const int MaxInPlaceReferenceChain = 16;

    /// <summary>
    ///     Maximum number of definition applications one definition expands to when every reference is followed once,
    ///     a definition that refers to another twice counting it twice (<c>D0: allOf [$ref D1, $ref D1]</c> doubles per
    ///     level). References inside a group of definitions that refer to each other count once per group; their
    ///     repetition per level is <see cref="HasRecursiveUnions(JsonObject)" />'s check.
    /// </summary>
    public const int MaxExpandedReferences = 10_000;

    /// <summary>The match timeout of a <c>pattern</c> or <c>patternProperties</c> regex of the schema.</summary>
    public static readonly TimeSpan PatternMatchTimeout = TimeSpan.FromSeconds(1);

    private static readonly string[] DefinitionContainers = ["$defs", "definitions"];

    private static readonly JsonDocumentOptions StrictParsing = new() { AllowDuplicateProperties = false };

    /// <summary>
    ///     The <c>$schema</c> values a schema may name: the meta-schemas of the dialects the library ships. Any other
    ///     value would make the build look the meta-schema up in the global registry, which downloads it when anything
    ///     in the process set its <see cref="SchemaRegistry.Fetch" />.
    /// </summary>
    internal static readonly IReadOnlySet<Uri> ShippedMetaSchemas = new[]
        {
            Dialect.Draft06, Dialect.Draft07, Dialect.Draft201909, Dialect.Draft202012, Dialect.V1_2026
        }.Select(d => d.Id!).ToHashSet();

    // Keys a generator node-union definition may carry besides oneOf; anything else leaves it untouched.
    private static readonly HashSet<string> UnionAnnotationKeys =
        new(StringComparer.Ordinal) { "oneOf", "title", "description", "$comment" };

    /// <summary>
    ///     Builds a schema from <paramref name="schemaJson" /> into a registry owned by this call only, after
    ///     rewriting the generator's node unions (<see cref="Discriminate" />).
    /// </summary>
    /// <remarks>
    ///     The schema is parsed once, with duplicate keys refused, and the schema that is built is the analysed node, so
    ///     the checks and the evaluation read the same document. Before any analysis the size limits are checked; a
    ///     schema above one is refused with <see cref="PipelineDefinitionLimitExceededException" />, as is one whose
    ///     references expand beyond <see cref="MaxExpandedReferences" /> or chain beyond
    ///     <see cref="MaxInPlaceReferenceChain" />. A schema that uses a keyword the analysis does not follow
    ///     (<see cref="UnanalysedKeyword" />) is refused with <see cref="NotSupportedException" />. A schema with <see cref="CompiledPipelineSchema.RecursiveUnions" /> is not
    ///     built. Every <c>pattern</c> and <c>patternProperties</c> regex is built for the non-backtracking engine, whose
    ///     match time is linear in the length of the string; a regex that engine cannot run (a backreference, a
    ///     lookaround) refuses the schema with <see cref="NotSupportedException" />.
    /// </remarks>
    public static CompiledPipelineSchema Compile(string schemaJson)
    {
        if (schemaJson.Length > MaxSchemaLength)
        {
            throw Limit($"The adapter's pipeline schema has {schemaJson.Length} characters; the limit is " +
                        $"{MaxSchemaLength}.");
        }

        var discriminated = false;
        var parsed = JsonNode.Parse(schemaJson, documentOptions: StrictParsing);
        if (RemoteReference(parsed) is { } remote)
        {
            throw new InvalidOperationException($"The schema refers to a document outside itself ({remote}).");
        }

        if (parsed is JsonObject root)
        {
            CheckSize(root);
            if (UnanalysedKeyword(root) is { } keyword)
            {
                throw new NotSupportedException($"The schema uses the keyword {keyword}, which the analysis does not follow.");
            }

            discriminated = Discriminate(root);
            if (HasRecursiveUnions(root, out var inPlace))
            {
                return new CompiledPipelineSchema(null, discriminated, true);
            }

            CheckExpandedReferences(root);
            CheckInPlaceChain(inPlace);
        }

        var options = new BuildOptions { SchemaRegistry = new SchemaRegistry { Fetch = (_, _) => null } };
        var schema = JsonSchema.FromText(parsed?.ToJsonString() ?? "null", options);
        UseLinearRegexes(schema.Root);
        return new CompiledPipelineSchema(schema, discriminated, false);
    }

    private static PipelineDefinitionLimitExceededException Limit(string message) =>
        new(PipelineDefinitionLimits.Refusal(message));

    private static void CheckSize(JsonObject root)
    {
        var definitions = DefinitionContainers.Sum(c => root[c] is JsonObject container ? container.Count : 0);
        if (definitions > MaxDefinitions)
        {
            throw Limit($"The adapter's pipeline schema has {definitions} definitions; the limit is {MaxDefinitions}.");
        }

        var references = ReferenceOccurrences(root, new Dictionary<string, JsonNode?>()).Count;
        if (references > MaxReferences)
        {
            throw Limit($"The adapter's pipeline schema has {references} references; the limit is {MaxReferences}.");
        }
    }

    private static Dictionary<string, JsonNode?> DefinitionsOf(JsonObject root)
    {
        var definitions = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var containerName in DefinitionContainers)
        {
            if (root[containerName] is JsonObject container)
            {
                foreach (var (name, definition) in container)
                {
                    definitions[$"#/{containerName}/{name}"] = definition;
                }
            }
        }

        return definitions;
    }

    // Every reference of the root outside the definition containers.
    private static List<string?> RootReferenceOccurrences(JsonObject root,
        IReadOnlyDictionary<string, JsonNode?> definitions) =>
        root.Where(p => !DefinitionContainers.Contains(p.Key))
            .SelectMany(p => ReferenceOccurrences(p.Value, definitions)).ToList();

    /// <summary>
    ///     Refuses the schema when a definition, or the root, expands to more than <see cref="MaxExpandedReferences" />
    ///     definition applications: each definition counts once plus the expansion of every reference it holds, one per
    ///     occurrence, so a definition referred to twice is counted twice. Definitions that refer to each other (a
    ///     strongly connected group, such as the node union and the control nodes that refer back to it) are counted as
    ///     one group: their own repetition per level is refused by <see cref="HasRecursiveUnions(JsonObject)" />. Memoised over the
    ///     groups, so the check is linear in the schema.
    /// </summary>
    internal static void CheckExpandedReferences(JsonObject root)
    {
        var definitions = DefinitionsOf(root);
        var occurrences = definitions.ToDictionary(d => d.Key,
            d => ReferenceOccurrences(d.Value, definitions).OfType<string>().ToList(), StringComparer.Ordinal);
        var group = StronglyConnectedGroups(occurrences);
        var members = group.GroupBy(g => g.Value).ToDictionary(g => g.Key, g => g.Select(m => m.Key).ToList());
        var expanded = new Dictionary<int, long>();

        long Expand(int start)
        {
            var pending = new Stack<(int Group, bool Children)>();
            pending.Push((start, false));
            while (pending.Count > 0)
            {
                var (current, children) = pending.Pop();
                if (expanded.ContainsKey(current))
                {
                    continue;
                }

                var outside = members[current].SelectMany(m => occurrences[m]).Select(t => group[t])
                    .Where(t => t != current).ToList();
                if (!children)
                {
                    pending.Push((current, true));
                    foreach (var target in outside.Where(t => !expanded.ContainsKey(t)).Distinct())
                    {
                        pending.Push((target, false));
                    }

                    continue;
                }

                var total = (long)members[current].Count;
                foreach (var target in outside)
                {
                    total = Math.Min(total + expanded[target], MaxExpandedReferences + 1L);
                }

                expanded[current] = total;
            }

            return expanded[start];
        }

        var largest = members.Keys.Select(Expand).DefaultIfEmpty(0).Max();
        var rootExpansion = Math.Min(1 + RootReferenceOccurrences(root, definitions).OfType<string>()
            .Sum(t => Expand(group[t])), MaxExpandedReferences + 1L);
        if (Math.Max(largest, rootExpansion) > MaxExpandedReferences)
        {
            throw Limit("The adapter's pipeline schema applies its definitions more than " +
                        $"{MaxExpandedReferences} times when every reference is followed (a definition referred to " +
                        "several times per level); it cannot be evaluated in bounded time.");
        }
    }

    // The strongly connected group of every definition (Tarjan, iterative).
    private static Dictionary<string, int> StronglyConnectedGroups(IReadOnlyDictionary<string, List<string>> edges)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var group = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var next = 0;
        var groups = 0;
        foreach (var start in edges.Keys)
        {
            if (index.ContainsKey(start))
            {
                continue;
            }

            var work = new Stack<(string Node, IEnumerator<string> Targets)>();
            index[start] = low[start] = next++;
            stack.Push(start);
            onStack.Add(start);
            work.Push((start, edges[start].Distinct().GetEnumerator()));
            while (work.Count > 0)
            {
                var (node, targets) = work.Peek();
                if (targets.MoveNext())
                {
                    var target = targets.Current;
                    if (!index.ContainsKey(target))
                    {
                        index[target] = low[target] = next++;
                        stack.Push(target);
                        onStack.Add(target);
                        work.Push((target, edges[target].Distinct().GetEnumerator()));
                    }
                    else if (onStack.Contains(target))
                    {
                        low[node] = Math.Min(low[node], index[target]);
                    }

                    continue;
                }

                work.Pop();
                if (work.Count > 0)
                {
                    var parent = work.Peek().Node;
                    low[parent] = Math.Min(low[parent], low[node]);
                }

                if (low[node] == index[node])
                {
                    string member;
                    do
                    {
                        member = stack.Pop();
                        onStack.Remove(member);
                        group[member] = groups;
                    } while (member != node);

                    groups++;
                }
            }
        }

        return group;
    }

    // Refuses a chain of in-place references longer than MaxInPlaceReferenceChain. The graph is acyclic here
    // (HasRecursiveUnions refuses an in-place cycle), so the longest chain is memoised per definition.
    internal static void CheckInPlaceChain(IReadOnlyDictionary<string, HashSet<string>> inPlace)
    {
        var length = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var start in inPlace.Keys)
        {
            var pending = new Stack<(string Name, bool Children)>();
            pending.Push((start, false));
            while (pending.Count > 0)
            {
                var (name, children) = pending.Pop();
                if (length.ContainsKey(name))
                {
                    continue;
                }

                var targets = inPlace.TryGetValue(name, out var t) ? t : [];
                if (!children)
                {
                    pending.Push((name, true));
                    foreach (var target in targets.Where(x => !length.ContainsKey(x)))
                    {
                        pending.Push((target, false));
                    }

                    continue;
                }

                length[name] = 1 + targets.Select(x => length.GetValueOrDefault(x)).DefaultIfEmpty(0).Max();
                if (length[name] > MaxInPlaceReferenceChain)
                {
                    throw Limit("The adapter's pipeline schema chains more than " +
                                $"{MaxInPlaceReferenceChain} definitions that refer to each other for the same part " +
                                $"of the definition; the limit is {MaxInPlaceReferenceChain}.");
                }
            }
        }
    }

    private static Regex LinearRegex(string pattern) =>
        new(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, PatternMatchTimeout);

    // The library builds the regexes of pattern and patternProperties (and the patternProperties copy additionalProperties
    // and unevaluatedProperties keep) for the backtracking engine, so a pattern such as ^(([a-z])+.)+[A-Z]([a-z])+$
    // costs its timeout (5 s, or none) for every string it meets. Each is replaced by the same pattern for the
    // non-backtracking engine, which matches in time linear in the string. Replacing the keyword handlers instead
    // breaks the dialect, which looks the handlers other keywords depend on up by their type.
    private static void UseLinearRegexes(JsonSchemaNode root)
    {
        var seen = new HashSet<JsonSchemaNode>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<JsonSchemaNode>();
        pending.Push(root);
        while (pending.TryPop(out var node))
        {
            if (!seen.Add(node))
            {
                continue;
            }

            foreach (var keyword in node.Keywords)
            {
                keyword.Value = Linear(keyword.Value);
                foreach (var subschema in keyword.Subschemas)
                {
                    pending.Push(subschema);
                }
            }
        }
    }

    private static object? Linear(object? value)
    {
        switch (value)
        {
            case Regex regex:
                return LinearRegex(regex.ToString());
            case Dictionary<string, Regex> regexes:
                return regexes.ToDictionary(r => r.Key, r => LinearRegex(r.Value.ToString()), regexes.Comparer);
            case null:
                return null;
        }

        var property = value.GetType().GetProperty("PatternProperties");
        if (property?.PropertyType == typeof(Regex[]) && property.CanWrite)
        {
            var regexes = (Regex[]?)property.GetValue(value) ?? [];
            property.SetValue(value, regexes.Select(r => LinearRegex(r.ToString())).ToArray());
        }

        return value;
    }

    /// <summary>
    ///     The first reference of <paramref name="node" /> to a document outside it: a <c>$ref</c>,
    ///     <c>$dynamicRef</c> or <c>$recursiveRef</c> that is not a fragment (<c>#...</c>), or a <c>$schema</c> that is not
    ///     one of <see cref="ShippedMetaSchemas" />. A per-call registry still falls back to <see cref="SchemaRegistry.Global" />, which downloads
    ///     a schema it does not hold when anything in the process set its <see cref="SchemaRegistry.Fetch" />, so a
    ///     remote reference is refused before the build instead.
    /// </summary>
    internal static string? RemoteReference(JsonNode? node)
    {
        var pending = new Stack<JsonNode?>();
        pending.Push(node);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        if (value is JsonValue v && v.TryGetValue<string>(out var reference) &&
                            ((key is "$ref" or "$dynamicRef" or "$recursiveRef" &&
                              !reference.StartsWith('#')) ||
                             (key == "$schema" &&
                              !(Uri.TryCreate(reference, UriKind.Absolute, out var metaSchema) &&
                                ShippedMetaSchemas.Contains(metaSchema)))))
                        {
                            return key;
                        }

                        pending.Push(value);
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        pending.Push(item);
                    }

                    break;
            }
        }

        return null;
    }

    /// <summary>
    ///     Rewrites every definition under <c>$defs</c> / <c>definitions</c> of <paramref name="root" /> that is a
    ///     node union of the generator's shape — <c>{ "oneOf": [ ... ] }</c> whose branches are all objects of
    ///     <c>"type": "object"</c> that require <c>type</c> and fix it with distinct string <c>const</c> values —
    ///     into
    ///     <code>
    ///     { "type": "object", "required": ["type"], "properties": { "type": { "enum": [ ...consts ] } },
    ///       "allOf": [ { "if": { "type": "object", "required": ["type"], "properties": { "type": { "const": c } } }, "then": branch }, ... ] }
    ///     </code>
    ///     A definition of any other shape stays as it is.
    /// </summary>
    /// <returns>True when at least one definition was rewritten.</returns>
    internal static bool Discriminate(JsonObject root)
    {
        var rewritten = false;
        foreach (var containerName in DefinitionContainers)
        {
            if (root[containerName] is not JsonObject container)
            {
                continue;
            }

            foreach (var name in container.Select(p => p.Key).ToList())
            {
                if (container[name] is JsonObject definition && TryDiscriminate(definition, out var replacement))
                {
                    container[name] = replacement;
                    rewritten = true;
                }
            }
        }

        return rewritten;
    }

    /// <summary>
    ///     True when a <c>oneOf</c> or <c>anyOf</c> anywhere in <paramref name="root" /> holds two or more
    ///     <c>$ref</c>s that reach, directly or through other definitions, the schema that contains the union (the
    ///     generator's node union that <see cref="Discriminate" /> could not rewrite: every child-capable branch
    ///     reaches back, so each nesting level multiplies the work). A single way back stays linear and does not
    ///     count. Also true when a definition reaches itself twice on the same descendant through any keyword that
    ///     applies a subschema (<c>allOf</c>, <c>not</c>, <c>if</c> / <c>then</c> / <c>else</c>,
    ///     <c>dependentSchemas</c>, a property next to <c>patternProperties</c>, <c>items</c> next to
    ///     <c>contains</c>, two unions with one way back each): each level evaluates the descendant twice. The
    ///     branches of the type dispatch (<see cref="Discriminate" />, each <c>if</c> holding <c>"type": "object"</c>
    ///     next to its <c>const</c>, so an array or a scalar fails every <c>if</c>) and <c>then</c> against <c>else</c>
    ///     exclude each other and do not count together. Fails closed: a reference that names no definition of the root (an absolute
    ///     URI, an <c>$anchor</c>, <c>$dynamicRef</c>, <c>$recursiveRef</c>, a pointer into the middle of a schema, the
    ///     root <c>#</c>) is refused, as its target lies where this check does not look, and so is a reference to a
    ///     missing definition that applies to the definition's own instance (it may never descend). A schema with an embedded resource (<c>$id</c>, <c>$anchor</c>, <c>$dynamicAnchor</c> or
    ///     <c>$recursiveAnchor</c> below the root) is refused too: its references resolve against that resource, not the
    ///     root's definitions this check follows.
    /// </summary>
    internal static bool HasRecursiveUnions(JsonObject root) => HasRecursiveUnions(root, out _);

    /// <inheritdoc cref="HasRecursiveUnions(JsonObject)" />
    /// <param name="root">The schema.</param>
    /// <param name="inPlace">
    ///     When the result is false: per definition (and the root, <c>#</c>), the definitions it refers to for its own
    ///     instance.
    /// </param>
    internal static bool HasRecursiveUnions(JsonObject root, out IReadOnlyDictionary<string, HashSet<string>> inPlace)
    {
        var inPlaceTargets = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        inPlace = inPlaceTargets;
        if (HasEmbeddedResource(root))
        {
            return true;
        }

        var definitions = DefinitionsOf(root);

        // Whether a definition reaches the owner is read from the set of every definition that reaches it (or a
        // reference the check cannot resolve), built once per owner over the reversed reference graph.
        var referredBy = definitions.Keys.ToDictionary(n => n, _ => new List<string>(), StringComparer.Ordinal);
        var unresolvedDefinitions = new List<string>();
        foreach (var (name, definition) in definitions)
        {
            var targets = new HashSet<string>(StringComparer.Ordinal);
            var unresolved = false;
            CollectReferences(definition, targets, ref unresolved, definitions);
            if (unresolved)
            {
                unresolvedDefinitions.Add(name);
            }

            foreach (var target in targets)
            {
                referredBy[target].Add(name);
            }
        }

        HashSet<string> ReachersOf(string owner)
        {
            var reachers = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(unresolvedDefinitions.Append(owner));
            while (pending.Count > 0)
            {
                var name = pending.Pop();
                if (!reachers.Add(name) || !referredBy.TryGetValue(name, out var sources))
                {
                    continue;
                }

                foreach (var source in sources)
                {
                    pending.Push(source);
                }
            }

            return reachers;
        }

        foreach (var (owner, schema) in definitions.Select(d => (d.Key, d.Value))
                     .Append(("#", root)))
        {
            HashSet<string>? reachers = null;
            bool Reaches(string target) => (reachers ??= ReachersOf(owner)).Contains(target);

            foreach (var union in Unions(schema, skipContainers: owner == "#"))
            {
                // One way back is linear (the nullable self-reference "oneOf: [null, $ref self]" of a recursive
                // data type evaluates one branch per level); two or more multiply per level.
                var waysBack = ReferenceOccurrences(union, definitions)
                    .Count(target => target is null || Reaches(target));
                if (waysBack >= 2)
                {
                    return true;
                }
            }

            var collector = new WayBackCollector(definitions, target => target == owner || Reaches(target), owner);
            collector.Walk(schema, [], []);
            if (collector.UnmappableReference || collector.InPlaceUnresolved || collector.HasOverlappingWaysBack())
            {
                return true;
            }

            inPlaceTargets[owner] = collector.InPlaceTargets;
        }

        return HasInPlaceCycle(inPlaceTargets);
    }

    private static readonly HashSet<string> ResourceKeywords =
        new(StringComparer.Ordinal) { "$id", "$anchor", "$dynamicAnchor", "$recursiveAnchor" };

    private static readonly HashSet<string> SchemaKeywords = new(StringComparer.Ordinal)
    {
        "not", "if", "then", "else", "items", "additionalProperties", "unevaluatedProperties", "additionalItems",
        "unevaluatedItems", "contains", "propertyNames", "contentSchema", "allOf", "anyOf", "oneOf", "prefixItems"
    };

    private static readonly HashSet<string> SchemaMapKeywords = new(StringComparer.Ordinal)
    {
        "properties", "patternProperties", "$defs", "definitions", "dependentSchemas", "dependencies"
    };

    private static readonly HashSet<string> UnanalysedKeywords =
        new(StringComparer.Ordinal) { "propertyDependencies", "contentSchema" };

    // True when a subschema below the root declares a resource or an anchor. Only schema positions are searched: a
    // property named "$id" or an "$id" inside a const or default value is data.
    private static bool HasEmbeddedResource(JsonObject root) => FirstSchemaKeyword(root, ResourceKeywords, false) is not null;

    /// <summary>
    ///     The first keyword of <paramref name="root" />, at the root or in any subschema, that applies a subschema the
    ///     recursion and fan-out checks (<see cref="HasRecursiveUnions(JsonObject)" />) do not follow:
    ///     <c>propertyDependencies</c> and <c>contentSchema</c>. Only schema positions are searched, so a property, a
    ///     definition or an enum value of that name is data.
    /// </summary>
    internal static string? UnanalysedKeyword(JsonObject root) => FirstSchemaKeyword(root, UnanalysedKeywords, true);

    private static string? FirstSchemaKeyword(JsonObject root, IReadOnlySet<string> keywords, bool includeRoot)
    {
        var pending = new Stack<JsonNode?>();
        if (includeRoot)
        {
            pending.Push(root);
        }
        else
        {
            foreach (var (key, value) in root)
            {
                PushSubschemas(key, value, pending);
            }
        }

        while (pending.Count > 0)
        {
            if (pending.Pop() is not JsonObject schema)
            {
                continue;
            }

            foreach (var (key, value) in schema)
            {
                if (keywords.Contains(key))
                {
                    return key;
                }

                PushSubschemas(key, value, pending);
            }
        }

        return null;
    }

    private static void PushSubschemas(string key, JsonNode? value, Stack<JsonNode?> pending)
    {
        if (SchemaKeywords.Contains(key))
        {
            if (value is JsonArray items)
            {
                foreach (var item in items)
                {
                    pending.Push(item);
                }
            }
            else
            {
                pending.Push(value);
            }
        }
        else if (SchemaMapKeywords.Contains(key) && value is JsonObject map)
        {
            foreach (var (_, schema) in map)
            {
                pending.Push(schema);
            }
        }
    }

    // A definition that reaches itself through references that all apply to the same instance (A: allOf: [$ref A], or
    // A -> $ref B -> $ref A) never descends, so its evaluation recurses until the stack overflows.
    private static bool HasInPlaceCycle(IReadOnlyDictionary<string, HashSet<string>> inPlace)
    {
        var state = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var start in inPlace.Keys)
        {
            if (state.ContainsKey(start))
            {
                continue;
            }

            var stack = new Stack<(string Name, IEnumerator<string> Targets)>();
            state[start] = false;
            stack.Push((start, inPlace[start].GetEnumerator()));
            while (stack.Count > 0)
            {
                var (name, targets) = stack.Peek();
                if (!targets.MoveNext())
                {
                    state[name] = true;
                    stack.Pop();
                    continue;
                }

                var target = targets.Current;
                if (state.TryGetValue(target, out var done))
                {
                    if (!done)
                    {
                        return true;
                    }

                    continue;
                }

                state[target] = false;
                stack.Push((target,
                    (inPlace.TryGetValue(target, out var next) ? next : []).GetEnumerator()));
            }
        }

        return false;
    }

    // A reference in an owner's subtree that leads back to the owner: the instance path from the owner's instance to
    // the instance the reference applies to ("p:<name>" a named property, "*" any property, "[]" any item, "#key" a
    // property name), whether the path ends there (Open false: the reference is the owner itself) or continues through
    // other schemas, and the exclusive branches (group, branch) it lies in.
    private sealed record WayBack(IReadOnlyList<string> Path, bool Open, IReadOnlyList<(int Group, int Branch)> Choices);

    // Collects every way back of one owner through every keyword that applies a subschema, to the same instance
    // (allOf, anyOf, oneOf, not, if, then, else, dependentSchemas, $ref) or to a child (properties, items, ...). Two
    // ways back that can apply to the same descendant in the same evaluation evaluate the owner twice there, so the
    // work doubles per level of the definition.
    private sealed class WayBackCollector(
        IReadOnlyDictionary<string, JsonNode?> definitions,
        Func<string, bool> reachesOwner,
        string owner)
    {
        private readonly List<WayBack> _waysBack = [];
        private int _groups;

        /// <summary>The definitions this owner refers to for its own instance (a reference reached by no child step).</summary>
        public HashSet<string> InPlaceTargets { get; } = new(StringComparer.Ordinal);

        /// <summary>True when a reference the check cannot resolve applies to the owner's own instance.</summary>
        public bool InPlaceUnresolved { get; private set; }

        /// <summary>
        ///     True when a reference names no definition of the root: a pointer into a subschema, an anchor, the root
        ///     <c>#</c>, a <c>$dynamicRef</c> or <c>$recursiveRef</c>. Its target lies where this walk does not look.
        /// </summary>
        public bool UnmappableReference { get; private set; }

        public void Walk(JsonNode? node, IReadOnlyList<string> path, IReadOnlyList<(int, int)> choices)
        {
            if (node is not JsonObject schema)
            {
                return;
            }

            var thenElseGroup = schema.ContainsKey("then") || schema.ContainsKey("else") ? ++_groups : 0;
            foreach (var (key, value) in schema)
            {
                switch (key)
                {
                    case "$ref" or "$dynamicRef" or "$recursiveRef":
                        var target = key == "$ref" && value is JsonValue v && v.TryGetValue<string>(out var reference)
                            ? DecodePointer(reference)
                            : null;
                        if (target is null || !definitions.ContainsKey(target))
                        {
                            _waysBack.Add(new WayBack(path, true, choices));
                            InPlaceUnresolved |= path.Count == 0;
                            UnmappableReference |= target is null ||
                                                   !(target.StartsWith("#/$defs/", StringComparison.Ordinal) ||
                                                     target.StartsWith("#/definitions/", StringComparison.Ordinal));
                            break;
                        }

                        if (path.Count == 0)
                        {
                            InPlaceTargets.Add(target);
                        }

                        if (reachesOwner(target))
                        {
                            _waysBack.Add(new WayBack(path, target != owner, choices));
                        }

                        break;
                    case "allOf":
                        WalkAllOf(value as JsonArray, path, choices);
                        break;
                    case "anyOf" or "oneOf":
                        WalkEach(value as JsonArray, path, choices);
                        break;
                    case "not" or "if":
                        Walk(value, path, choices);
                        break;
                    case "then":
                        Walk(value, path, [.. choices, (thenElseGroup, 0)]);
                        break;
                    case "else":
                        Walk(value, path, [.. choices, (thenElseGroup, 1)]);
                        break;
                    case "dependentSchemas" or "dependencies":
                        WalkValues(value as JsonObject, path, choices);
                        break;
                    case "properties":
                        if (value is JsonObject properties)
                        {
                            foreach (var (name, property) in properties)
                            {
                                Walk(property, [.. path, "p:" + name], choices);
                            }
                        }

                        break;
                    case "patternProperties":
                        WalkValues(value as JsonObject, [.. path, "*"], choices);
                        break;
                    case "additionalProperties" or "unevaluatedProperties":
                        Walk(value, [.. path, "*"], choices);
                        break;
                    case "items" or "prefixItems":
                        if (value is JsonArray tuple)
                        {
                            WalkEach(tuple, [.. path, "[]"], choices);
                        }
                        else
                        {
                            Walk(value, [.. path, "[]"], choices);
                        }

                        break;
                    case "additionalItems" or "unevaluatedItems" or "contains":
                        Walk(value, [.. path, "[]"], choices);
                        break;
                    case "propertyNames":
                        Walk(value, [.. path, "#key"], choices);
                        break;
                }
            }
        }

        public bool HasOverlappingWaysBack()
        {
            for (var i = 0; i < _waysBack.Count; i++)
            {
                for (var j = i + 1; j < _waysBack.Count; j++)
                {
                    if (!Exclusive(_waysBack[i], _waysBack[j]) && Overlap(_waysBack[i], _waysBack[j]))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        // An allOf of the type dispatch (each item "if: type is <const>, then: ..." with distinct consts on the same
        // property) applies the "then" of one item at most: its items are exclusive branches of one group.
        private void WalkAllOf(JsonArray? items, IReadOnlyList<string> path, IReadOnlyList<(int, int)> choices)
        {
            if (items is null)
            {
                return;
            }

            var dispatch = items.Select(DispatchOf).ToList();
            var exclusive = dispatch.All(d => d is not null) &&
                            dispatch.Select(d => d!.Value.Property).Distinct(StringComparer.Ordinal).Count() == 1 &&
                            dispatch.Select(d => d!.Value.Value).Distinct(StringComparer.Ordinal).Count() ==
                            dispatch.Count;
            var group = exclusive ? ++_groups : 0;
            for (var i = 0; i < items.Count; i++)
            {
                Walk(items[i], path, exclusive ? [.. choices, (group, i)] : choices);
            }
        }

        private void WalkEach(JsonArray? items, IReadOnlyList<string> path, IReadOnlyList<(int, int)> choices)
        {
            foreach (var item in items ?? [])
            {
                Walk(item, path, choices);
            }
        }

        private void WalkValues(JsonObject? schemas, IReadOnlyList<string> path, IReadOnlyList<(int, int)> choices)
        {
            foreach (var (_, schema) in schemas ?? [])
            {
                Walk(schema, path, choices);
            }
        }

        // ("type", "If@1") for { "if": { "type": "object", "required": ["type"], "properties": { "type": { "const":
        // "If@1" } } }, "then": ... } and nothing else. Without "type": "object" every "if" holds for an array or a
        // scalar, so the branches would not exclude each other.
        private static (string Property, string Value)? DispatchOf(JsonNode? item)
        {
            if (item is not JsonObject { Count: 2 } branch || branch["then"] is null ||
                branch["if"] is not JsonObject condition ||
                condition.Any(p => p.Key is not ("type" or "required" or "properties")) ||
                condition["type"] is not JsonValue conditionType ||
                !conditionType.TryGetValue<string>(out var typeName) || typeName != "object" ||
                condition["properties"] is not JsonObject { Count: 1 } properties)
            {
                return null;
            }

            var (property, constraint) = properties.First();
            if (constraint is not JsonObject { Count: 1 } constObject ||
                constObject["const"] is not JsonValue constValue ||
                !constValue.TryGetValue<string>(out var value) ||
                condition["required"] is not JsonArray required ||
                !required.Any(r => r is JsonValue rv && rv.TryGetValue<string>(out var s) && s == property))
            {
                return null;
            }

            return (property, value);
        }

        private static bool Exclusive(WayBack a, WayBack b) =>
            a.Choices.Any(ca => b.Choices.Any(cb => ca.Group == cb.Group && ca.Branch != cb.Branch));

        // Both can reach the same descendant: their paths agree segment by segment ("*" stands for any property
        // name) over the part both have, and a path that ends cannot meet a longer one.
        private static bool Overlap(WayBack a, WayBack b)
        {
            if ((!a.Open && b.Path.Count > a.Path.Count) || (!b.Open && a.Path.Count > b.Path.Count))
            {
                return false;
            }

            for (var i = 0; i < Math.Min(a.Path.Count, b.Path.Count); i++)
            {
                var (x, y) = (a.Path[i], b.Path[i]);
                if (x != y && !(x == "*" && y.StartsWith("p:", StringComparison.Ordinal)) &&
                    !(y == "*" && x.StartsWith("p:", StringComparison.Ordinal)))
                {
                    return false;
                }
            }

            return true;
        }
    }

    // Every oneOf / anyOf array in the subtree, not descending into the definition containers of the root.
    private static IEnumerable<JsonArray> Unions(JsonNode? node, bool skipContainers)
    {
        var pending = new Stack<JsonNode?>();
        pending.Push(node);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        if (skipContainers && obj == node && DefinitionContainers.Contains(key))
                        {
                            continue;
                        }

                        if (key is "oneOf" or "anyOf" && value is JsonArray branches)
                        {
                            yield return branches;
                        }

                        pending.Push(value);
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        pending.Push(item);
                    }

                    break;
            }
        }
    }

    // Collects the definitions the $ref values in the subtree point to; any reference that is not exactly one
    // definition of the document sets unresolved.
    private static void CollectReferences(JsonNode? node, HashSet<string> targets, ref bool unresolved,
        IReadOnlyDictionary<string, JsonNode?> definitions)
    {
        var pending = new Stack<JsonNode?>();
        pending.Push(node);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        if (key is "$ref" or "$dynamicRef" or "$recursiveRef")
                        {
                            if (key == "$ref" && value is JsonValue v && v.TryGetValue<string>(out var reference) &&
                                DecodePointer(reference) is { } target && definitions.ContainsKey(target))
                            {
                                targets.Add(target);
                            }
                            else
                            {
                                unresolved = true;
                            }

                            continue;
                        }

                        pending.Push(value);
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        pending.Push(item);
                    }

                    break;
            }
        }
    }

    // Every reference in the subtree, one entry per occurrence: the definition it points to, or null when it is not
    // exactly one definition of the document.
    private static List<string?> ReferenceOccurrences(JsonNode? node, IReadOnlyDictionary<string, JsonNode?> definitions)
    {
        var occurrences = new List<string?>();
        var pending = new Stack<JsonNode?>();
        pending.Push(node);
        while (pending.Count > 0)
        {
            switch (pending.Pop())
            {
                case JsonObject obj:
                    foreach (var (key, value) in obj)
                    {
                        if (key is "$ref" or "$dynamicRef" or "$recursiveRef")
                        {
                            occurrences.Add(key == "$ref" && value is JsonValue v &&
                                            v.TryGetValue<string>(out var reference) &&
                                            DecodePointer(reference) is { } target && definitions.ContainsKey(target)
                                ? target
                                : null);
                            continue;
                        }

                        pending.Push(value);
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        pending.Push(item);
                    }

                    break;
            }
        }

        return occurrences;
    }

    // "#/$defs/A%20B~1C" -> "#/$defs/A B/C"; null when the reference is not a local pointer of two segments.
    private static string? DecodePointer(string reference)
    {
        if (!reference.StartsWith("#/", StringComparison.Ordinal))
        {
            return null;
        }

        var segments = Uri.UnescapeDataString(reference[2..]).Split('/');
        if (segments.Length != 2)
        {
            return null;
        }

        return $"#/{segments[0].Replace("~1", "/").Replace("~0", "~")}/" +
               segments[1].Replace("~1", "/").Replace("~0", "~");
    }

    private static bool TryDiscriminate(JsonObject definition, out JsonObject replacement)
    {
        replacement = null!;
        if (definition["oneOf"] is not JsonArray { Count: > 0 } branches ||
            definition.Any(p => !UnionAnnotationKeys.Contains(p.Key)))
        {
            return false;
        }

        var discriminators = new HashSet<string>(StringComparer.Ordinal);
        foreach (var branch in branches)
        {
            if (DiscriminatorOf(branch) is not { } value || !discriminators.Add(value))
            {
                return false;
            }
        }

        var allOf = new JsonArray();
        var values = new JsonArray();
        foreach (var branch in branches)
        {
            var value = DiscriminatorOf(branch)!;
            values.Add(value);
            allOf.Add(new JsonObject
            {
                ["if"] = new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("type"),
                    ["properties"] = new JsonObject { ["type"] = new JsonObject { ["const"] = value } },
                },
                ["then"] = branch!.DeepClone(),
            });
        }

        replacement = new JsonObject();
        foreach (var key in new[] { "title", "description", "$comment" })
        {
            if (definition[key] is { } annotation)
            {
                replacement[key] = annotation.DeepClone();
            }
        }

        replacement["type"] = "object";
        replacement["required"] = new JsonArray("type");
        replacement["properties"] = new JsonObject { ["type"] = new JsonObject { ["enum"] = values } };
        replacement["allOf"] = allOf;
        return true;
    }

    // The string const of a generator node schema's "type" property, or null when the branch is not of that
    // shape (not an object schema, "type" not required, or no string const).
    private static string? DiscriminatorOf(JsonNode? branch)
    {
        if (branch is not JsonObject schema ||
            schema["type"] is not JsonValue schemaType || !schemaType.TryGetValue<string>(out var typeName) ||
            typeName != "object" ||
            schema["required"] is not JsonArray required ||
            !required.Any(r => r is JsonValue v && v.TryGetValue<string>(out var s) && s == "type") ||
            schema["properties"] is not JsonObject properties ||
            properties["type"] is not JsonObject typeProperty ||
            typeProperty["const"] is not JsonValue constValue ||
            !constValue.TryGetValue<string>(out var discriminator))
        {
            return null;
        }

        return discriminator;
    }
}
