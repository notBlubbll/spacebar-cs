// SPDX-License-Identifier: AGPL-3.0-or-later
// FieldErrors shape: upstream src/api/middlewares/{Route,ErrorHandler}.ts and src/util/util/FieldError.ts.
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace Spacebar.Server;

internal static class ValidationErrors
{
    private sealed record Error(string InstancePath, string SchemaPath, string Keyword, object Params, string Message);

    internal static Task Respond(HttpContext http, string name, RequestSchemas schemas, EvaluationResults root, JsonNode? body)
    {
        var errors = new List<object>();
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        Visit(root);
        return Results.Json(new { code = 50035, message = "Invalid Form Body", errors = fields,
            _ajvErrors = errors, request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 400).ExecuteAsync(http);

        void Visit(EvaluationResults result)
        {
            if (result.IsValid || errors.Count >= 128) return;
            var fragment = Uri.UnescapeDataString(result.SchemaLocation.Fragment);
            var instance = result.InstanceLocation.ToString();
            var value = At(body, instance);
            var known = schemas.TrySchema(fragment, out var schema) && schema.ValueKind == JsonValueKind.Object;
            var failures = result.Errors;
            var schemaPath = fragment.StartsWith("#/definitions/", StringComparison.Ordinal) ? fragment[14..] : "#";
            if (schemaPath == name || schemaPath.StartsWith(name + "/", StringComparison.Ordinal)) schemaPath = "#" + schemaPath[name.Length..];

            // Route.ts: fields are keyed by the dot-joined instance path, length keywords become
            // Spacebar's BASE_TYPE_* codes, and _ajvErrors keeps the raw Ajv keyword and message.
            void Add(string keyword, string message, object parameters, string? code = null)
            {
                if (errors.Count >= 128) return;
                errors.Add(new { instancePath = instance, schemaPath = schemaPath + "/" + keyword, keyword, @params = parameters, message });
                fields[instance.Length == 0 ? "" : instance[1..].Replace("/", ".")] = new { _errors = new[] { new { code = code ?? keyword, message } } };
            }

            if (known && failures != null)
            {
                if (failures.ContainsKey("required") && value is JsonObject obj)
                    foreach (var prop in schema.GetProperty("required").EnumerateArray())
                    {
                        var key = prop.GetString()!;
                        if (!obj.ContainsKey(key)) Add("required", $"must have required property '{key}'", new { missingProperty = key });
                    }
                if (failures.ContainsKey("additionalProperties") && value is JsonObject actual && schema.GetProperty("additionalProperties").ValueKind == JsonValueKind.False)
                    foreach (var (key, _) in actual)
                    {
                        if (schema.TryGetProperty("properties", out var props) && props.TryGetProperty(key, out _)) continue;
                        if (schema.TryGetProperty("patternProperties", out var pats) && pats.EnumerateObject().Any(p => Regex.IsMatch(key, p.Name, RegexOptions.NonBacktracking))) continue;
                        Add("additionalProperties", "must NOT have additional properties", new { additionalProperty = key });
                    }
                foreach (var (key, fallback) in failures)
                {
                    if (key is "required" or "additionalProperties" or "properties" or "items" or "patternProperties" or "anyOf" or "$ref" || !schema.TryGetProperty(key, out var spec)) continue;
                    var limit = spec.ToString();
                    var type = key == "type" && spec.ValueKind == JsonValueKind.Array ? string.Join(',', spec.EnumerateArray().Select(t => t.GetString())) : limit;
                    var (message, parameters) = key switch
                    {
                        "type" => ($"must be {type}", (object)new { type = spec }),
                        "enum" => ("must be equal to one of the allowed values", new { allowedValues = spec }),
                        "const" => ("must be equal to constant", new { allowedValue = spec }),
                        "format" => ($"must match format \"{limit}\"", new { format = limit }),
                        "minLength" => ($"must NOT have fewer than {limit} characters", new { limit = spec }),
                        "maxLength" => ($"must NOT have more than {limit} characters", new { limit = spec }),
                        "minItems" => ($"must NOT have fewer than {limit} items", new { limit = spec }),
                        "maxItems" => ($"must NOT have more than {limit} items", new { limit = spec }),
                        "minimum" => ($"must be >= {limit}", new { comparison = ">=", limit = spec }),
                        "maximum" => ($"must be <= {limit}", new { comparison = "<=", limit = spec }),
                        "exclusiveMinimum" => ($"must be > {limit}", new { comparison = ">", limit = spec }),
                        "exclusiveMaximum" => ($"must be < {limit}", new { comparison = "<", limit = spec }),
                        _ => (fallback, new { })
                    };
                    var (code, text) = key switch
                    {
                        "maxLength" or "maxItems" => ("BASE_TYPE_MAX_LENGTH", $"Must be {limit} or fewer in length."),
                        "minLength" or "minItems" => ("BASE_TYPE_MIN_LENGTH", $"Must be {limit} or more in length."),
                        _ => (key, message)
                    };
                    Add(key, text, parameters, code);
                }
            }
            if (result.Details != null)
                foreach (var detail in result.Details) Visit(detail);
            if (known && schema.TryGetProperty("anyOf", out _) && result.Details?.Any(d => d.EvaluationPath.ToString().Contains("/anyOf/", StringComparison.Ordinal) && !d.IsValid) == true)
                Add("anyOf", "must match a schema in anyOf", new { });
        }
    }

    private static JsonNode? At(JsonNode? node, string pointer)
    {
        if (pointer.Length == 0) return node;
        foreach (var part in pointer[1..].Split('/'))
        {
            var key = part.Replace("~1", "/").Replace("~0", "~");
            node = node switch { JsonObject obj => obj[key], JsonArray arr when int.TryParse(key, out var i) && (uint)i < arr.Count => arr[i], _ => null };
        }
        return node;
    }

    // Do not echo entire request trees or megabyte strings repeatedly for each failed branch.
    private static object? Diagnostic(JsonNode? value) => value switch
    {
        null => null, JsonValue scalar when scalar.TryGetValue<string>(out var s) && s.Length > 1024 => "<<omitted>>",
        JsonValue scalar => scalar, _ => "<<object or array>>"
    };
}
