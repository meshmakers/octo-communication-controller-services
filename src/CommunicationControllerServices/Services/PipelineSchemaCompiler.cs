using System.Text.Json.Nodes;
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
    /// <param name="Schema">The compiled schema.</param>
    /// <param name="Discriminated">
    ///     True when at least one node <c>oneOf</c> was rewritten into a dispatch on <c>type</c>; false when the
    ///     schema has no part of the generator's shape and is evaluated as it came.
    /// </param>
    /// <param name="RecursiveUnions">
    ///     True when, after the rewrite, a definition is still a <c>oneOf</c> / <c>anyOf</c> that refers to itself
    ///     from two of its branches, or applies itself twice to the same descendant through any other keyword
    ///     (<see cref="HasRecursiveUnions" />). Evaluating nested instances against such a schema costs time and memory
    ///     exponential in the nesting depth, in every output format: the evaluator walks each branch's properties
    ///     (the nested list included) before it reaches the failing discriminator.
    /// </param>
    public sealed record CompiledPipelineSchema(JsonSchema Schema, bool Discriminated, bool RecursiveUnions);

    private static readonly string[] DefinitionContainers = ["$defs", "definitions"];

    // Keys a generator node-union definition may carry besides oneOf; anything else leaves it untouched.
    private static readonly HashSet<string> UnionAnnotationKeys =
        new(StringComparer.Ordinal) { "oneOf", "title", "description", "$comment" };

    /// <summary>
    ///     Builds a schema from <paramref name="schemaJson" /> into a registry owned by this call only, after
    ///     rewriting the generator's node unions (<see cref="Discriminate" />).
    /// </summary>
    public static CompiledPipelineSchema Compile(string schemaJson)
    {
        var discriminated = false;
        var recursiveUnions = false;
        var text = schemaJson;
        var parsed = JsonNode.Parse(schemaJson);
        if (RemoteReference(parsed) is { } remote)
        {
            throw new InvalidOperationException($"The schema refers to a document outside itself ({remote}).");
        }

        if (parsed is JsonObject root)
        {
            discriminated = Discriminate(root);
            if (discriminated)
            {
                text = root.ToJsonString();
            }

            recursiveUnions = HasRecursiveUnions(root);
        }

        var registry = new SchemaRegistry { Fetch = (_, _) => null };
        return new CompiledPipelineSchema(
            JsonSchema.FromText(text, new BuildOptions { SchemaRegistry = registry }), discriminated,
            recursiveUnions);
    }

    /// <summary>
    ///     The first reference of <paramref name="node" /> to a document outside it: a <c>$ref</c>,
    ///     <c>$dynamicRef</c> or <c>$recursiveRef</c> that is not a fragment (<c>#...</c>), or a <c>$schema</c> outside
    ///     json-schema.org. A per-call registry still falls back to <see cref="SchemaRegistry.Global" />, which downloads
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
                              !reference.StartsWith("https://json-schema.org/", StringComparison.Ordinal) &&
                              !reference.StartsWith("http://json-schema.org/", StringComparison.Ordinal))))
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
    ///       "allOf": [ { "if": { "required": ["type"], "properties": { "type": { "const": c } } }, "then": branch }, ... ] }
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
    ///     branches of the type dispatch (<see cref="Discriminate" />) and <c>then</c> against <c>else</c> exclude each
    ///     other and do not count together. Fails closed: a reference that names no definition of the root (an absolute
    ///     URI, an <c>$anchor</c>, <c>$dynamicRef</c>, <c>$recursiveRef</c>, a pointer into the middle of a schema, the
    ///     root <c>#</c>) is refused, as its target lies where this check does not look, and so is a reference to a
    ///     missing definition that applies to the definition's own instance (it may never descend). A schema with an embedded resource (<c>$id</c>, <c>$anchor</c>, <c>$dynamicAnchor</c> or
    ///     <c>$recursiveAnchor</c> below the root) is refused too: its references resolve against that resource, not the
    ///     root's definitions this check follows.
    /// </summary>
    internal static bool HasRecursiveUnions(JsonObject root)
    {
        if (HasEmbeddedResource(root))
        {
            return true;
        }

        // Named schemas: every definition, plus the root (everything outside the definition containers).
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

        var edges = new Dictionary<string, (HashSet<string> Targets, bool Unresolved)>(StringComparer.Ordinal);
        (HashSet<string> Targets, bool Unresolved) EdgesOf(string name)
        {
            if (!edges.TryGetValue(name, out var result))
            {
                result = (new HashSet<string>(StringComparer.Ordinal), false);
                var unresolved = false;
                CollectReferences(definitions[name], result.Targets, ref unresolved, definitions);
                result.Unresolved = unresolved;
                edges[name] = result;
            }

            return result;
        }

        bool Reaches(HashSet<string> start, bool startUnresolved, string owner)
        {
            if (startUnresolved)
            {
                return true;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(start);
            while (pending.Count > 0)
            {
                var name = pending.Pop();
                if (name == owner)
                {
                    return true;
                }

                if (!seen.Add(name))
                {
                    continue;
                }

                var (targets, unresolved) = EdgesOf(name);
                if (unresolved)
                {
                    return true;
                }

                foreach (var target in targets)
                {
                    pending.Push(target);
                }
            }

            return false;
        }

        var inPlace = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (owner, schema) in definitions.Select(d => (d.Key, d.Value))
                     .Append(("#", root)))
        {
            foreach (var union in Unions(schema, skipContainers: owner == "#"))
            {
                // One way back is linear (the nullable self-reference "oneOf: [null, $ref self]" of a recursive
                // data type evaluates one branch per level); two or more multiply per level.
                var waysBack = ReferenceOccurrences(union, definitions)
                    .Count(target => target is null ||
                                     Reaches(new HashSet<string>(StringComparer.Ordinal) { target }, false, owner));
                if (waysBack >= 2)
                {
                    return true;
                }
            }

            var collector = new WayBackCollector(definitions,
                target => target == owner ||
                          Reaches(new HashSet<string>(StringComparer.Ordinal) { target }, false, owner), owner);
            collector.Walk(schema, [], []);
            if (collector.UnmappableReference || collector.InPlaceUnresolved || collector.HasOverlappingWaysBack())
            {
                return true;
            }

            inPlace[owner] = collector.InPlaceTargets;
        }

        return HasInPlaceCycle(inPlace);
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

    // True when a subschema below the root declares a resource or an anchor. Only schema positions are searched: a
    // property named "$id" or an "$id" inside a const or default value is data.
    private static bool HasEmbeddedResource(JsonObject root)
    {
        var pending = new Stack<JsonNode?>();
        foreach (var (key, value) in root)
        {
            PushSubschemas(key, value, pending);
        }

        while (pending.Count > 0)
        {
            if (pending.Pop() is not JsonObject schema)
            {
                continue;
            }

            foreach (var (key, value) in schema)
            {
                if (ResourceKeywords.Contains(key))
                {
                    return true;
                }

                PushSubschemas(key, value, pending);
            }
        }

        return false;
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

        // ("type", "If@1") for { "if": { "required": ["type"], "properties": { "type": { "const": "If@1" } } },
        // "then": ... } and nothing else.
        private static (string Property, string Value)? DispatchOf(JsonNode? item)
        {
            if (item is not JsonObject { Count: 2 } branch || branch["then"] is null ||
                branch["if"] is not JsonObject condition ||
                condition.Any(p => p.Key is not ("required" or "properties")) ||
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
