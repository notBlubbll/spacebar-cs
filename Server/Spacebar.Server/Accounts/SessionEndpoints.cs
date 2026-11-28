// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static async Task<IResult> Logout(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,"DELETE FROM dbo.sessions WHERE user_id=@id AND session_id=@device;",null,("id",me.UserId),("device",me.DeviceId));
        if (await cmd.ExecuteNonQueryAsync(ct) > 0)
            http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToSession(me.UserId, me.DeviceId, "SB_SESSION_REMOVE", new { });
        return Results.NoContent();
    }

    private static async Task<IResult> ListSessions(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        bool extended = bool.TryParse(http.Request.Query["extended"],out var value) && value;
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,"""
            SELECT session_id AS id,status,activities,client_status,client_info,last_seen,last_seen_ip,last_seen_location,last_seen_location_info,session_nickname
            FROM dbo.sessions WHERE user_id=@id AND is_admin_session=0 ORDER BY created_at,session_id;
            """,null,("id",Me(http).UserId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<object>();
        while (await reader.ReadAsync(ct))
        {
            var row = AccountSql.Row(reader,"activities","client_status","last_seen_location_info");
            var client = JsonSerializer.Deserialize<Dictionary<string,JsonElement>>(reader.GetString(4)) ?? [];
            string id = reader.GetString(0);
            string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
            object last = row["last_seen"] ?? DateTimeOffset.UnixEpoch;
            object? location = row["last_seen_location"];
            if (extended)
            {
                row.Remove("session_nickname");
                var info = client.ToDictionary(k => k.Key, k => (object?)k.Value);
                info["location"] = location;
                row["client_info"] = info;
                row["id_hash"] = hash;
                row["approx_last_used_time"] = last;
                rows.Add(row);
            }
            else
            {
                var platform = client.TryGetValue("platform",out var p) ? p.ToString() : "";
                if (client.TryGetValue("version",out var v)) platform += " " + v;
                if (row["session_nickname"] is string nickname) platform += " (" + nickname + ")";
                rows.Add(new { id_hash=hash, approx_last_used_time=last, client_info=new { os=client.TryGetValue("os",out var os) ? os.ToString() : null, platform, location } });
            }
        }
        return Results.Json(new { user_sessions=rows });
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
        var ids = IdentifierArray("session_ids",128);
        var hashes = IdentifierArray("session_id_hashes",64);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,"""
            DELETE FROM dbo.sessions OUTPUT deleted.session_id WHERE user_id=@id AND is_admin_session=0 AND
              (session_id IN (SELECT [value] FROM OPENJSON(@ids)) OR
               CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(varchar(128),session_id)),2) IN (SELECT UPPER([value]) FROM OPENJSON(@hashes)));
            """,null,("id",Me(http).UserId),("ids",ids),("hashes",hashes));
        var removed = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) removed.Add(reader.GetString(0));
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var device in removed) events.PublishToSession(Me(http).UserId, device, "SB_SESSION_REMOVE", new { });
        return Results.NoContent();
    }
}
