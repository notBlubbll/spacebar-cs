// SPDX-License-Identifier: AGPL-3.0-or-later
// Draft 7 validation plus Spacebar's Ajv coerceTypes behavior (src/schemas/Validator.ts).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace Spacebar.Server;

internal sealed class RequestSchemas
{
    private const string Definitions = "#/definitions/";
    private static readonly Uri BundleId = new("https://spacebar.invalid/embedded-request-schemas");
    private readonly Dictionary<string, JsonElement> definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<JsonElement, JsonSchema> compiled = new();
    private readonly Dictionary<string, JsonElement> locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Regex> patterns = new(StringComparer.Ordinal);
    private readonly EvaluationOptions detailed;
    private readonly EvaluationOptions flag;

    internal RequestSchemas(IEnumerable<string> schemaNames)
    {
        using var asset = ContractRoutes.Asset("schemas.json");
        var requested = schemaNames.ToHashSet(StringComparer.Ordinal);
        var entries = new Dictionary<JsonElement, string>();
        foreach (var name in requested) Include(name);
        var bundle = JsonSerializer.SerializeToElement(new { definitions });
        var options = new BuildOptions { Dialect = Dialect.Draft07,
            SchemaRegistry = new() { Fetch = (uri, _) => throw new InvalidDataException($"Unregistered schema {uri}") } };
        // The only reference targets admitted below are local fragments of this fixed bundle.
        JsonSchema.Build(bundle, options, BundleId);
        foreach (var (node, pointer) in entries)
        {
            var reference = new Dictionary<string, string> { ["$ref"] = BundleId.AbsoluteUri + pointer };
            compiled.Add(node, JsonSchema.Build(JsonSerializer.SerializeToElement(reference), options));
        }
        detailed = new() { RequireFormatValidation = true, FormatRegistry = AjvFormats.Registry(),
            Culture = CultureInfo.InvariantCulture, OutputFormat = OutputFormat.Hierarchical };
        flag = EvaluationOptions.From(detailed);
        // JsonSchema.Net 8's options copy does not copy the local format registry.
        flag.FormatRegistry = detailed.FormatRegistry;
        flag.OutputFormat = OutputFormat.Flag;

        void Include(string name)
        {
            if (definitions.ContainsKey(name)) return;
            var node = asset.RootElement.GetProperty(name).Clone();
            definitions.Add(name, node);
            Visit(node, Definitions + Escape(name), requested.Contains(name));
        }

        void Visit(JsonElement node, string pointer, bool entry)
        {
            locations.Add(pointer, node);
            if (entry) entries[node] = pointer;
            if (node.ValueKind != JsonValueKind.Object) return;
            if (node.TryGetProperty("$id", out _) || node.TryGetProperty("$schema", out var dialect) && dialect.GetString() != "http://json-schema.org/draft-07/schema#")
                throw new InvalidDataException($"Unexpected schema identification at {pointer}.");
            if (node.TryGetProperty("$ref", out var reference)) Include(ReferenceName(reference));
            foreach (var keyword in new[] { "properties", "patternProperties" })
            {
                if (!node.TryGetProperty(keyword, out var map)) continue;
                foreach (var prop in map.EnumerateObject())
                {
                    if (keyword == "patternProperties") patterns.TryAdd(prop.Name, new Regex(prop.Name, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
                    Visit(prop.Value, pointer + "/" + keyword + "/" + Escape(prop.Name), false);
                }
            }
            if (node.TryGetProperty("additionalProperties", out var additional)) Visit(additional, pointer + "/additionalProperties", false);
            if (node.TryGetProperty("items", out var items))
            {
                if (items.ValueKind == JsonValueKind.Array)
                {
                    int i = 0;
                    foreach (var item in items.EnumerateArray()) Visit(item, pointer + "/items/" + i++, false);
                }
                else Visit(items, pointer + "/items", false);
            }
            if (node.TryGetProperty("anyOf", out var alternatives))
            {
                var i = 0;
                foreach (var sub in alternatives.EnumerateArray()) Visit(sub, pointer + "/anyOf/" + i++, true);
            }
        }
    }

    private static string ReferenceName(JsonElement reference)
    {
        string value = reference.GetString()!;
        if (!value.StartsWith(Definitions, StringComparison.Ordinal) || value[Definitions.Length..].Contains('/'))
            throw new InvalidDataException($"External or unsupported schema reference: {value}");
        return value[Definitions.Length..];
    }

    internal static string Escape(string key) => key.Replace("~", "~0").Replace("/", "~1");

    internal EvaluationResults Evaluate(string name, ref JsonNode? data, IReadOnlySet<(JsonArray, int)>? holes = null)
    {
        int work = 0;
        var schema = definitions[name];
        data = Coerce(schema, data, ref work, holes);
        var instance = JsonSerializer.SerializeToElement(data);
        var result = compiled[schema].Evaluate(instance, flag);
        return result.IsValid ? result : compiled[schema].Evaluate(instance, detailed);
    }

    internal bool TrySchema(string pointer, out JsonElement node) => locations.TryGetValue(pointer, out node);

    private JsonNode? Coerce(JsonElement schema, JsonNode? value, ref int work, IReadOnlySet<(JsonArray, int)>? holes)
    {
        if (++work > 250_000) throw new BodyLimitException();
        if (schema.ValueKind != JsonValueKind.Object) return value;
        if (schema.TryGetProperty("$ref", out var reference)) return Coerce(definitions[ReferenceName(reference)], value, ref work, holes);
        if (schema.TryGetProperty("type", out var type)) value = AjvScalars.Coerce(type, value);
        if (schema.TryGetProperty("anyOf", out var alternatives))
        {
            // Ajv tries branches in order; mutations from a failed branch are not rolled back.
            foreach (var alt in alternatives.EnumerateArray())
            {
                value = Coerce(alt, value, ref work, holes);
                if (compiled[alt].Evaluate(JsonSerializer.SerializeToElement(value), flag).IsValid) break;
            }
        }
        if (value is JsonObject obj)
        {
            schema.TryGetProperty("properties", out var props);
            schema.TryGetProperty("patternProperties", out var patternsSpec);
            foreach (var key in obj.Select(p => p.Key).ToArray())
            {
                var item = obj[key];
                var matched = props.ValueKind == JsonValueKind.Object && props.TryGetProperty(key, out _);
                if (matched) item = Coerce(props.GetProperty(key), item, ref work, holes);
                if (patternsSpec.ValueKind == JsonValueKind.Object)
                    foreach (var prop in patternsSpec.EnumerateObject())
                        if (patterns[prop.Name].IsMatch(key)) { matched = true; item = Coerce(prop.Value, item, ref work, holes); }
                if (!matched && schema.TryGetProperty("additionalProperties", out var extra) && extra.ValueKind == JsonValueKind.Object)
                    item = Coerce(extra, item, ref work, holes);
                if (!ReferenceEquals(item, obj[key])) obj[key] = item;
            }
        }
        else if (value is JsonArray array && schema.TryGetProperty("items", out var items))
            for (int i = 0; i < array.Count; i++)
            {
                if (items.ValueKind == JsonValueKind.Array && i >= items.GetArrayLength()) break;
                // No typed array item reachable from the three stripNulls rules accepts JSON null.
                // Leaving it uncoerced models a missing slot; the untyped webhook components accept it.
                if (array[i] is null && holes?.Contains((array, i)) == true) continue;
                var item = Coerce(items.ValueKind == JsonValueKind.Array ? items[i] : items, array[i], ref work, holes);
                if (!ReferenceEquals(item, array[i])) array[i] = item;
            }
        return value;
    }
}
