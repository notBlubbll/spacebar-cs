// SPDX-License-Identifier: AGPL-3.0-or-later
// Protocol and update semantics: Copyright (C) Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DiscordProtos.DiscordUsers.V1;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Spacebar.Server;

internal sealed class SettingsMessage(int type, MessageDescriptor descriptor, string column)
{
    internal static readonly SettingsMessage Preloaded = new(1, PreloadedUserSettings.Descriptor, "user_settings");
    internal static readonly SettingsMessage Frecency = new(2, FrecencyUserSettings.Descriptor, "frecency_settings");
    private static readonly JsonFormatter FrecencyStorage = new(new JsonFormatter.Settings(true).WithFormatEnumsAsIntegers(true));

    internal int Type { get; } = type;
    internal string Column { get; } = column;
    internal const string DefaultJson = "{\"versions\":{}}";
    internal const string DefaultFrecencyStorage = "{\"versions\":{\"clientVersion\":0,\"serverVersion\":0,\"dataVersion\":0}}";

    internal sealed record Value(JsonObject Json, IMessage Message)
    {
        public string Base64 => Convert.ToBase64String(Message.ToByteArray());
        internal uint DataVersion => Json["versions"]?["dataVersion"]?.GetValue<uint>() ?? 0;
    }

    internal Value FromStorage(string? text) => FromJson(JsonNode.Parse(text ?? DefaultJson)?.AsObject()
        ?? throw new InvalidDataException("Expected a settings object in user_settings_protos."));

    internal string ToStorage(Value value) => Type == 2 ? FrecencyStorage.Format(value.Message) : value.Json.ToJsonString();

    internal Value FromBinary(string text)
    {
        // discord-protos uses atob: the final padding is optional, the alphabet is standard base64.
        var bytes = DecodeBase64(text, urlSafe: false);
        var message = descriptor.Parser.WithDiscardUnknownFields(true).ParseFrom(bytes);
        // Both handlers pass through toJson before merging; unknown binary fields do not survive.
        var json = Translate(Format(message), descriptor, fromWire: true);
        return new(json, message);
    }

    // Raw wire form used by the application/x-protobuf endpoints. Generated parsers keep
    // unknown fields, so a field added by a newer client survives a merge and a GET.
    internal Value FromWire(byte[] bytes)
    {
        var message = descriptor.Parser.ParseFrom(bytes);
        return new(Format(message), message);
    }

    internal Value FromJson(JsonObject input)
    {
        var source = Translate(input, descriptor, fromWire: false);
        var message = JsonParser.Default.Parse(source.ToJsonString(), descriptor);
        var json = Format(message);
        PreserveFloatPrecision(json, source, descriptor);
        return new(json, message);
    }

    // discord-protos' toJson emits numeric enum values (the contract's USER_SETTINGS_PROTO_UPDATE
    // asserts appearance.theme == 2), so the stored/gateway JSON uses the same formatter as frecency.
    private static JsonObject Format(IMessage message) => JsonNode.Parse(FrecencyStorage.Format(message))!.AsObject();

    // JS object enumeration puts array-index keys first, in ascending order. Map entry order
    // is not significant in protobuf, but it is observable in toBase64 on GET, READY and events.
    private static uint MapOrder(string key) => uint.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
        && index.ToString(CultureInfo.InvariantCulture) == key ? index : uint.MaxValue;

    private static byte[] DecodeBase64(string text, bool urlSafe)
    {
        if (text.AsSpan().IndexOfAny(" \t\r\n\f") >= 0) text = string.Concat(text.Where(c => c is not (' ' or '\t' or '\r' or '\n' or '\f')));
        if (urlSafe) text = text.Replace('-', '+').Replace('_', '/');
        if (text.Length % 4 != 0 && !text.Contains('=')) text = text.PadRight(text.Length + (4 - text.Length % 4), '=');
        return Convert.FromBase64String(text);
    }

    // Google.Protobuf handles the complete schema. Normalize the few JSON conventions where
    // protobuf-ts differs: short enum names, unpadded bytes, JS map enumeration and exact
    // decimal integer tokens (never pass a snowflake through a double).
    private static JsonObject Translate(JsonObject input, MessageDescriptor schema, bool fromWire)
    {
        var result = new JsonObject();
        foreach (var (name, node) in input)
        {
            var field = schema.FindFieldByName(name) ?? schema.Fields.InFieldNumberOrder().FirstOrDefault(f => f.JsonName == name)
                ?? throw new FormatException($"Unknown field '{name}'.");
            if (node is null) continue;
            if (field.IsMap && node is JsonObject map)
            {
                var mapped = new JsonObject();
                var entry = field.MessageType.FindFieldByNumber(2);
                foreach (var (key, value) in map.OrderBy(item => MapOrder(item.Key)))
                    mapped[key] = TranslateField(value, entry, fromWire);
                result[field.JsonName] = mapped;
            }
            else if (field.IsRepeated && node is JsonArray array)
                result[field.JsonName] = new JsonArray(array.Select(v => TranslateField(v, field, fromWire)).ToArray());
            else result[field.JsonName] = TranslateField(node, field, fromWire);
        }
        return result;
    }

    private static JsonNode? TranslateField(JsonNode? node, FieldDescriptor field, bool fromWire)
    {
        if (node is null) return null;
        if (field.FieldType == FieldType.Message && field.MessageType.File.Package != "google.protobuf" && node is JsonObject obj)
            return Translate(obj, field.MessageType, fromWire);
        if (field.FieldType == FieldType.Enum && node.GetValueKind() == JsonValueKind.String)
        {
            var name = node.GetValue<string>();
            var prefixed = JsonNamingPolicy.SnakeCaseUpper.ConvertName(field.EnumType.Name) + "_" + name;
            if (field.EnumType.FindValueByName(prefixed) is not null) return JsonValue.Create(prefixed);
        }
        if (field.FieldType == FieldType.Bytes && node.GetValueKind() == JsonValueKind.String)
            return JsonValue.Create(Convert.ToBase64String(DecodeBase64(node.GetValue<string>(), urlSafe: true)));
        if (node.GetValueKind() == JsonValueKind.Number && (field.FieldType is FieldType.Fixed64 or FieldType.UInt64 or FieldType.Int64 ||
            field.FieldType == FieldType.Message && field.MessageType.FullName is "google.protobuf.Int64Value" or "google.protobuf.UInt64Value"))
            return JsonValue.Create(node.ToJsonString());
        if (fromWire && IsFloat(field) && node.GetValueKind() == JsonValueKind.Number)
            return JsonValue.Create((double)node.GetValue<float>());
        return node.DeepClone();
    }

    private static bool IsFloat(FieldDescriptor field) => field.FieldType == FieldType.Float ||
        field.FieldType == FieldType.Message && field.MessageType.FullName == "google.protobuf.FloatValue";

    // JS retains a JSON float as a double until it writes the wire float32. Keep that
    // precision in SQL/JSON while using the generated float field for the binary form.
    private static void PreserveFloatPrecision(JsonObject output, JsonObject source, MessageDescriptor schema)
    {
        foreach (var field in schema.Fields.InFieldNumberOrder())
        {
            if (source[field.JsonName] is not { } input) continue;
            if (IsFloat(field))
            {
                if (field.IsRepeated && input is JsonArray floats && floats.Count != 0)
                    output[field.JsonName] = new JsonArray(floats.Select(FloatNumber).ToArray());
                else if (!field.IsRepeated)
                {
                    var number = FloatNumber(input)!;
                    if (output.ContainsKey(field.JsonName) || number.GetValueKind() == JsonValueKind.Number && number.GetValue<double>() != 0)
                        output[field.JsonName] = number;
                }
            }
            else if (field.IsMap && input is JsonObject map && output[field.JsonName] is JsonObject result)
            {
                var entry = field.MessageType.FindFieldByNumber(2);
                foreach (var (key, value) in result)
                    if (value is JsonObject obj && map[key] is JsonObject original) PreserveFloatPrecision(obj, original, entry.MessageType);
            }
            else if (field.FieldType == FieldType.Message && field.MessageType.File.Package != "google.protobuf")
            {
                if (input is JsonArray items && output[field.JsonName] is JsonArray results)
                    for (var i = 0; i < results.Count; i++) PreserveFloatPrecision(results[i]!.AsObject(), items[i]!.AsObject(), field.MessageType);
                else if (input is JsonObject original && output[field.JsonName] is JsonObject obj) PreserveFloatPrecision(obj, original, field.MessageType);
            }
        }
    }

    private static JsonNode? FloatNumber(JsonNode? value)
    {
        if (value is null) return null;
        var text = value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? JsonValue.Create(number) : value.DeepClone();
    }

    internal Value Apply(Value current, Value change, bool atomic)
    {
        var json = current.Json;
        foreach (var (name, value) in change.Json)
            json[name] = atomic ? Merge(json[name], value) : value?.DeepClone();

        var versions = json["versions"]?.AsObject() ?? new JsonObject();
        // Non-atomic PATCH replaces the whole versions object (Object.assign), while atomic
        // PATCH merges it (mergeDeep); both then normalize clientVersion to 0 when absent.
        if (change.Json["versions"] is JsonObject client)
            versions["clientVersion"] = client["clientVersion"]?.DeepClone()
                ?? (atomic ? versions["clientVersion"]?.DeepClone() : null) ?? JsonValue.Create(0);
        var version = versions["dataVersion"]?.GetValue<uint>() ?? 0;
        if (version == uint.MaxValue) throw new FormatException("Settings dataVersion exceeds uint32.");
        versions["dataVersion"] = JsonValue.Create(version + 1);
        json["versions"] = versions;
        return FromJson(json);
    }

    // Pinned OrmUtils.mergeDeep recursively overlays array indexes (including message
    // members at those indexes); a shorter patch leaves the remaining elements in place.
    private static JsonNode? Merge(JsonNode? target, JsonNode? change)
    {
        if (target is JsonObject obj && change is JsonObject members)
        {
            foreach (var (key, value) in members) obj[key] = Merge(obj[key], value);
            return obj;
        }
        if (target is JsonArray array && change is JsonArray items)
        {
            for (var i = 0; i < items.Count; i++)
            {
                if (i == array.Count) { array.Add(items[i]?.DeepClone()); continue; }
                var merged = Merge(array[i], items[i]);
                if (!ReferenceEquals(merged, array[i])) array[i] = merged;
            }
            return array;
        }
        return change?.DeepClone();
    }
}
