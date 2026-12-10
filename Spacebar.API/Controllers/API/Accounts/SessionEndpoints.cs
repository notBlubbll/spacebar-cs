// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    // discord-oss src/api/routes/auth/logout.ts: an optional {provider,token} body first unregisters
    // that push device for the caller (endpoint URL when token is a web-push subscription JSON), then
    // the caller's own session row is removed and SB_SESSION_REMOVE closes its gateway socket.
    private static async Task<IResult> Logout(JsonElement? body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        if (body is { ValueKind: JsonValueKind.Object } b &&
            b.TryGetProperty("provider", out var providerEl) && providerEl.ValueKind == JsonValueKind.String &&
            b.TryGetProperty("token", out var tokenEl) && tokenEl.ValueKind == JsonValueKind.String &&
            providerEl.GetString() is { Length: > 0 and <= 32 } provider &&
            tokenEl.GetString() is { Length: > 0 and <= 4096 } token)
        {
            // Same endpoint extraction as devices.ts DELETE / upstream logout: a JSON subscription
            // registers its endpoint, not the raw subscription document.
            var endpoint = token;
            try
            {
                using var subscription = JsonDocument.Parse(token);
                if (subscription.RootElement.ValueKind == JsonValueKind.Object &&
                    subscription.RootElement.TryGetProperty("endpoint", out var endpointEl) &&
                    endpointEl.ValueKind == JsonValueKind.String)
                    endpoint = endpointEl.GetString()!;
            }
            catch (JsonException) { /* not JSON: use the raw token, matching upstream's try/catch */ }
            await using var push = EfAccountReads.Bound(db);
            await EfAccountReads.DeleteUserPushDevice(push, me.UserId, provider.ToLowerInvariant(), endpoint, ct);
        }
        // Single-statement autocommit DELETE reusing the opened connection (no ambient scope, no OUTPUT).
        bool removed;
        await using (var ef = EfAccountReads.Bound(db))
            removed = await ef.Sessions.Where(s => s.UserId == me.UserId && s.SessionId == me.DeviceId).ExecuteDeleteAsync(ct) > 0;
        if (removed)
            http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToSession(me.UserId, me.DeviceId, "SB_SESSION_REMOVE", new { });
        // logout.ts: revokeStaleE2eeDevices after the session is gone.
        await E2eeEndpoints.RevokeStaleE2eeDevices(db, me.UserId, http.RequestServices, ct);
        return Results.NoContent();
    }

    private static string? ClientText(Dictionary<string, JsonElement> client, string key) =>
        client.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // discord-oss Session.getDiscordDeviceInfo/getExtendedDeviceInfo use a Date's toISOString(),
    // which is always millisecond precision and UTC; System.Text.Json's DateTime format is not.
    private static string IsoTimestamp(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static async Task<IResult> ListSessions(HttpContext http, CancellationToken ct)
    {
        // auth/sessions.ts destructures req.query.extended and branches on JS truthiness, so any
        // non-empty string ("false" included) selects the extended shape; only absent/empty is false.
        bool extended = !string.IsNullOrEmpty(http.Request.Query["extended"].ToString());
        var rows = await EfAccountReads.Sessions(http,Me(http).UserId,ct);
        // EfAccountReads.Sessions does not project created_at, so fetch it only for never-seen rows:
        // discord-oss timestamps and sorts by (last_seen ?? created_at ?? now).
        Dictionary<string, DateTime> created = [];
        if (rows.Any(r => r["last_seen"] is null))
        {
            var missing = rows.Where(r => r["last_seen"] is null).Select(r => (string)r["id"]!).ToArray();
            created = await EfAccountReads.Context(http).Sessions.AsNoTracking()
                .Where(s => missing.Contains(s.SessionId))
                .Select(s => new { s.SessionId, s.CreatedAt })
                .ToDictionaryAsync(x => x.SessionId, x => x.CreatedAt, ct);
        }
        var sessions = new List<object>();
        foreach (var row in rows)
        {
            var client = JsonSerializer.Deserialize<Dictionary<string,JsonElement>>((string)row["client_info"]!) ?? [];
            string id = (string)row["id"]!;
            string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
            DateTime? seen = row["last_seen"] is DateTime stamp ? stamp : null;
            string approx = IsoTimestamp(seen ?? (created.TryGetValue(id, out var made) ? made : DateTime.UtcNow));
            object? location = row["last_seen_location"];
            if (extended)
            {
                row.Remove("session_nickname");
                row.Remove("last_seen_ip"); // getExtendedDeviceInfo never exposes the hashed IP
                // getExtendedDeviceInfo returns the nullable columns as undefined, which
                // JSON.stringify drops; only a present value is a key.
                foreach (var name in new[] { "last_seen", "last_seen_location", "last_seen_location_info" })
                    if (row.TryGetValue(name, out var value) && value is null) row.Remove(name);
                var info = client.ToDictionary(k => k.Key, k => (object?)k.Value);
                if (location is not null) info["location"] = location;
                row["client_info"] = info;
                row["id_hash"] = hash;
                row["approx_last_used_time"] = approx;
                if (seen is DateTime last) row["last_seen"] = IsoTimestamp(last);
                sessions.Add(row);
            }
            else
            {
                // getDiscordDeviceInfo: [browser ?? platform, version, nickname && `(nickname)`]
                // .filter(Boolean).join(" ") || undefined.
                var parts = new List<string>();
                var label = ClientText(client, "browser") ?? ClientText(client, "platform");
                if (!string.IsNullOrEmpty(label)) parts.Add(label);
                if (client.TryGetValue("version", out var version))
                {
                    // [..., version, ...].filter(Boolean): numeric 0 is dropped, the string "0" is kept.
                    if (version.ValueKind == JsonValueKind.Number && version.TryGetDouble(out var number) && number != 0)
                        parts.Add(version.GetRawText());
                    else if (version.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(version.GetString()))
                        parts.Add(version.GetString()!);
                }
                if (row["session_nickname"] is string nickname && nickname.Length > 0) parts.Add("(" + nickname + ")");
                // getDiscordDeviceInfo builds {os, platform, location}; undefined members are
                // dropped by JSON.stringify, so an absent value must not become an explicit null.
                var info = new Dictionary<string, object?>();
                if (ClientText(client, "os") is string os) info["os"] = os;
                if (parts.Count > 0) info["platform"] = string.Join(" ", parts);
                if (location is not null) info["location"] = location;
                sessions.Add(new { id_hash=hash, approx_last_used_time=approx, client_info=info });
            }
        }
        return Results.Json(new { user_sessions=sessions });
    }

    private static async Task<IResult> RevokeSessions(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        Object(body);
        string IdentifierArray(string key, int maxLength)
        {
            if (!body.TryGetProperty(key,out var ids)) return "[]";
            if (ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 1000 || ids.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String || x.GetString()!.Length > maxLength))
                throw Field(key,"BASE_TYPE_INVALID","Expected an array of session identifiers.");
            return ids.GetRawText();
        }
        // SessionsSchemas.ts: ShortIdList items are <=64 chars, HashList items <=128 (hex digest).
        var ids = IdentifierArray("session_ids",64);
        var hashes = IdentifierArray("session_id_hashes",128);
        await using var db = await database.OpenAsync(ct);
        // discord-oss auth/sessions.ts filters only user_id (admin sessions are revocable too).
        await using var cmd = AccountSql.Command(db,"""
            DELETE FROM dbo.sessions OUTPUT deleted.session_id WHERE user_id=@id AND
              (session_id IN (SELECT [value] FROM OPENJSON(@ids)) OR
               CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(varchar(128),session_id)),2) IN (SELECT UPPER([value]) FROM OPENJSON(@hashes)));
            """,null,("id",Me(http).UserId),("ids",ids),("hashes",hashes));
        var removed = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) removed.Add(reader.GetString(0));
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var device in removed) events.PublishToSession(Me(http).UserId, device, "SB_SESSION_REMOVE", new { });
        // sessions.ts: only when something was deleted.
        if (removed.Count > 0) await E2eeEndpoints.RevokeStaleE2eeDevices(db, Me(http).UserId, http.RequestServices, ct);
        return Results.NoContent();
    }
}
