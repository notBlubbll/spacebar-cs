// SPDX-License-Identifier: AGPL-3.0-or-later
// spacebarchat/server fb69198a src/util/util/ipc/{Event,writer/{RabbitMqSingleWriter,UnixSocketWriter}}.ts.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal sealed record NativePublication(string Scope, long User, string? Session, string Name, JsonElement Data);

internal sealed record ReplicationEnvelope(string Id, string Name, JsonElement Data, long? Guild, long? Channel, long? User,
    string? Session, string? Transaction, string? Source, string? NativeScope, long? DeviceOwner, int ReconnectDelay)
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal const string SyncKey = "spacebar-native-resync";

    internal static byte[] Write(NativePublication item, string source)
    {
        string target = item.Session ?? AccountSql.Id(item.User);
        var payload = new Dictionary<string, object?> { ["event"] = item.Name, ["data"] = item.Data,
            ["transaction_id"] = Guid.NewGuid().ToString("N"), ["origin"] = "NATIVE_GATEWAY" };
        if (item.Scope == "guild") payload["guild_id"] = target;
        else payload[item.Session == null ? "user_id" : "session_id"] = target;
        return JsonSerializer.SerializeToUtf8Bytes(new { id = target, @event = payload, spacebar_native = new { v = 1, source, scope = item.Scope, recipient = AccountSql.Id(item.User) } });
    }

    internal static byte[] Gap(string source) => JsonSerializer.SerializeToUtf8Bytes(new { id = SyncKey, @event = new { @event = "SB_NATIVE_RESYNC" }, spacebar_native = new { v = 1, source, scope = "resync" } });

    internal static ReplicationEnvelope? Read(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is 0 or > MaxBytes) return null;
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var evt = GatewayInput.Property(root,"event");
        string? id = Text(root,"id",128), name = Text(evt,"event",80);
        if (id == null || name == null || name.Any(c => c is not (>= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))) return null;
        long? guild = Snow(evt,"guild_id"), channel = Snow(evt,"channel_id"), user = Snow(evt,"user_id");
        string? session = Text(evt,"session_id",128), source = null, scope = null;
        long? owner = null;
        if (root.TryGetProperty("spacebar_native",out var native))
        {
            if (GatewayInput.Int(native,"v",0,1,1) != 1 || !Guid.TryParseExact(Text(native,"source",32),"N",out var instance)) return null;
            source = instance.ToString("N"); scope = Text(native,"scope",16); owner = Snow(native,"recipient");
            bool valid = scope switch {
                "resync" => id == SyncKey && name == "SB_NATIVE_RESYNC" && owner == null,
                "recipient" => guild == null && channel == null && session == null && user != null && owner == user,
                "presence" => name == "PRESENCE_UPDATE" && guild == null && channel == null && session == null && user != null && owner == user,
                "device" => guild == null && channel == null && user == null && session != null && owner != null,
                // A guild publication carries guild_id only; the fan-out audience is recomputed per receiver.
                "guild" => guild != null && channel == null && session == null && user == null && owner != null && owner == guild,
                _ => false };
            if (!valid) return null;
        }
        var routingId = guild ?? channel ?? user;
        if (scope != "resync" && id != (routingId is long n ? AccountSql.Id(n) : session)) return null;
        var d = GatewayInput.Property(evt,"data");
        var delay = GatewayInput.Property(evt,"reconnect_delay");
        if (delay.ValueKind == JsonValueKind.Undefined) delay = d;
        int ms = delay.ValueKind == JsonValueKind.Number && delay.TryGetInt32(out var number) ? Math.Clamp(number,0,60000) : 1000;
        string? tx = Text(evt,"transaction_id",256);
        return new(id, name, d.ValueKind == JsonValueKind.Undefined ? JsonSerializer.SerializeToElement<object?>(null) : d.Clone(),
            guild,channel,user,session,tx,source,scope,owner,ms);
    }

    private static string? Text(JsonElement obj, string key, int max) => GatewayInput.Property(obj,key) switch {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.String } v when v.GetString() is { Length: > 0 } text && text.Length <= max => text,
        _ => throw new JsonException("Invalid event field") };

    internal static long? Snow(JsonElement obj, string key) => GatewayInput.Property(obj,key) switch {
        { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        { ValueKind: JsonValueKind.Number or JsonValueKind.String } v when long.TryParse(v.ToString(),NumberStyles.None,CultureInfo.InvariantCulture,out long n) && n > 0 => n,
        _ => throw new JsonException("Invalid event scope") };

    // Non-user routes never carry account credentials, device tokens, or private user fields.
    internal static bool HasPrivateData(JsonElement value) => value.ValueKind switch {
        JsonValueKind.Array => value.EnumerateArray().Any(HasPrivateData),
        JsonValueKind.Object => value.EnumerateObject().Any(p => p.Name is "token" or "auth_token" or "access_token" or "refresh_token" or "totp_secret" or "password" or "hash" or "fingerprints" or "email" or "phone" || HasPrivateData(p.Value)),
        _ => false };

    internal JsonElement? PublicPresence(long subject)
    {
        if (Data.ValueKind != JsonValueKind.Object || HasPrivateData(Data) || !Data.TryGetProperty("user",out var user) || Snow(user,"id") != subject) return null;
        string? status = Text(Data,"status",16);
        if (status is not ("online" or "idle" or "dnd" or "invisible" or "offline")) return null;
        var publishedUser = new JsonObject();
        foreach (var key in new[] { "id","username","discriminator","avatar","public_flags","bot","global_name","accent_color","banner" })
            if (user.TryGetProperty(key,out var v) && v.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object)) publishedUser[key] = JsonSerializer.SerializeToNode(v);
        var present = status is not ("offline" or "invisible");
        var activities = GatewayInput.Property(Data,"activities"); var clients = GatewayInput.Property(Data,"client_status");
        return JsonSerializer.SerializeToElement(new { user = publishedUser, status = present ? status : "offline",
            activities = present && activities.ValueKind == JsonValueKind.Array ? activities : JsonSerializer.SerializeToElement(Array.Empty<object>()),
            client_status = present && clients.ValueKind == JsonValueKind.Object ? clients : JsonSerializer.SerializeToElement(new { }) });
    }
}
