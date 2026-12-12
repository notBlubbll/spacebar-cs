// SPDX-License-Identifier: AGPL-3.0-or-later
// Family Center API, documented at https://docs.discord.food/resources/family-center
// (discord-userdoccers master, pages/resources/family-center.mdx). Implements the six
// documented routes: GET /family-center/@me, GET /family-center/@me/link-code and
// GET|POST|PATCH|DELETE /users/@me/linked-users.
//
// Link and link-code state lives in dbo.config under the same keys Missing/AgeMissing.cs
// uses for the QR-code consent flow (missing.family.code.*, missing.family.link.*), so a
// code minted here can be redeemed by that flow and vice versa. Every route is registered
// with Order -1: the pre-existing fixtures/handlers for these paths stay untouched, and
// routing prefers this documented implementation over them.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class FamilyCenterDocGapsEndpoints
{
    private const string LinkPrefix = "missing.family.link.";
    private const string CodePrefix = "missing.family.code.";
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);

    internal static void Map(WebApplication app)
    {
        Route(app, "GET", "/api/family-center/@me", Overview);
        Route(app, "GET", "/api/family-center/@me/link-code", LinkCode);
        Route(app, "GET", "/api/users/@me/linked-users", GetLinkedUsers);
        Route(app, "POST", "/api/users/@me/linked-users", CreateLinkedUserRequest);
        Route(app, "PATCH", "/api/users/@me/linked-users", ModifyLinkedUser);
        Route(app, "DELETE", "/api/users/@me/linked-users", RemoveLinkedUser);
    }

    private static void Route(WebApplication app, string method, string pattern, Func<HttpContext, CancellationToken, Task<IResult>> handler) =>
        app.MapMethods(pattern, [method], (Func<HttpContext, Task<IResult>>)(http => handler(http, http.RequestAborted)))
            .Add(builder => ((RouteEndpointBuilder)builder).Order = -1);

    // ------------------------------------------------------------------ routes

    private static async Task<IResult> Overview(HttpContext http, CancellationToken ct)
    {
        if (await Caller(http) is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await Database(http).OpenAsync(ct);
        var links = await Links(db, userId, ct);
        var requestors = links.Where(l => l.Status is 1 or 2).Select(l => l.Requestor).Distinct().ToArray();
        return Results.Json(new Dictionary<string, object?>
        {
            ["linked_users"] = links.Select(l => LinkedUser(l, userId)).ToArray(),
            ["teen_audit_log"] = AuditLog(links, userId),
            ["users"] = await PartialUsers(db, requestors, ct),
        });
    }

    private static async Task<IResult> LinkCode(HttpContext http, CancellationToken ct)
    {
        if (await Caller(http) is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await Database(http).OpenAsync(ct);
        var now = DateTime.UtcNow;
        // Reuse the active code of this user, mirroring the row shape AgeMissing's
        // consents handler reads (code, user_id, created_at, expires_at ISO-8601).
        foreach (var (_, row) in await Rows(db, CodePrefix, ct))
        {
            if (Id(row, "user_id") != userId || Expired(row, now)) continue;
            if (row.TryGetProperty("code", out var existing) && existing.ValueKind == JsonValueKind.String && Time(row, "expires_at") is DateTime expires)
                return Results.Json(new { link_code = existing.GetString(), code = existing.GetString(), expires_at = new DateTimeOffset(expires).ToUnixTimeMilliseconds() });
        }
        var code = RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZ23456789", 8);
        var expiresAt = now.Add(CodeLifetime);
        await SetRow(db, CodePrefix + code, new Dictionary<string, object?>
        {
            ["code"] = code, ["user_id"] = AccountSql.Id(userId), ["created_at"] = Iso(now), ["expires_at"] = Iso(expiresAt),
        }, null, ct);
        return Results.Json(new { link_code = code, code, expires_at = new DateTimeOffset(expiresAt).ToUnixTimeMilliseconds() });
    }

    private static async Task<IResult> GetLinkedUsers(HttpContext http, CancellationToken ct)
    {
        if (await Caller(http) is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await Database(http).OpenAsync(ct);
        return Results.Json(await LinkedUsersObject(db, userId, ct));
    }

    private static async Task<IResult> CreateLinkedUserRequest(HttpContext http, CancellationToken ct)
    {
        if (await Caller(http) is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await Body(http, ct);
        if (body is not JsonElement json) return InvalidBody();
        if (!Snowflake(json, "recipient_id", out var recipient, out var recipientPresent))
            return Field("recipient_id", recipientPresent ? "BASE_TYPE_INVALID" : "BASE_TYPE_REQUIRED", recipientPresent ? "Value is not a snowflake" : "This field is required");
        if (!json.TryGetProperty("code", out var codeValue) || codeValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(codeValue.GetString()))
            return Field("code", "BASE_TYPE_REQUIRED", "This field is required");
        if (recipient == userId) return Field("recipient_id", "INVALID_USER", "You cannot connect to yourself");
        var code = codeValue.GetString()!;

        await using var db = await Database(http).OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (!await UserExists(db, tx, recipient, ct)) return Field("recipient_id", "UNKNOWN_USER", "Unknown user");
        var issued = await GetRow(db, CodePrefix + code, tx, ct);
        if (issued is not JsonElement issuedRow || Expired(issuedRow, DateTime.UtcNow) || Id(issuedRow, "user_id") != recipient)
            return Field("code", "INVALID_LINK_CODE", "Invalid or expired family link code");

        var key = LinkKey(userId, recipient);
        var existing = await GetRow(db, key, tx, ct);
        var parsed = existing is JsonElement prior ? ParseLink(key, prior) : null;
        if (parsed is { Status: 2 }) return Results.Json(await LinkedUsersObject(db, userId, ct));

        var now = DateTime.UtcNow;
        var created = existing is JsonElement row && Time(row, "created_at") is DateTime sent ? sent : now;
        await SetRow(db, key, new Dictionary<string, object?>
        {
            ["requestor_id"] = AccountSql.Id(userId),
            ["linked_user_id"] = AccountSql.Id(recipient),
            // AgeMissing's consents/prerequisites helpers read the sorted pair fields.
            ["parent_id"] = AccountSql.Id(Math.Min(userId, recipient)),
            ["child_id"] = AccountSql.Id(Math.Max(userId, recipient)),
            ["link_status"] = 1,
            ["status"] = "pending",
            ["created_at"] = Iso(created),
            ["updated_at"] = Iso(now),
        }, tx, ct);
        await tx.CommitAsync(ct);
        Emit(http, userId, recipient);
        return Results.Json(await LinkedUsersObject(db, userId, ct));
    }

    private static async Task<IResult> ModifyLinkedUser(HttpContext http, CancellationToken ct)
    {
        if (await Caller(http) is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await Body(http, ct);
        if (body is not JsonElement json) return InvalidBody();
        if (!Snowflake(json, "linked_user_id", out var other, out var otherPresent))
            return Field("linked_user_id", otherPresent ? "BASE_TYPE_INVALID" : "BASE_TYPE_REQUIRED", otherPresent ? "Value is not a snowflake" : "This field is required");
        if (!json.TryGetProperty("link_status", out var statusValue) || statusValue.ValueKind != JsonValueKind.Number || !statusValue.TryGetInt32(out var status) || status is < 1 or > 5)
            return Field("link_status", statusValue.ValueKind == JsonValueKind.Undefined ? "BASE_TYPE_REQUIRED" : "BASE_TYPE_INVALID", "Value must be between 1 and 5");

        await using var db = await Database(http).OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var key = LinkKey(userId, other);
        var existing = await GetRow(db, key, tx, ct);
        if (existing is not JsonElement row || ParseLink(key, row) is not { } link) return UnknownUser(http);

        var updated = new Dictionary<string, object?>();
        foreach (var property in row.EnumerateObject()) updated[property.Name] = property.Value.Clone();
        updated["requestor_id"] = AccountSql.Id(link.Requestor);
        updated["linked_user_id"] = AccountSql.Id(link.Linked);
        updated["parent_id"] = AccountSql.Id(Math.Min(link.Requestor, link.Linked));
        updated["child_id"] = AccountSql.Id(Math.Max(link.Requestor, link.Linked));
        updated["link_status"] = status;
        updated["status"] = status switch { 1 => "pending", 2 => "linked", 3 => "disconnected", 4 => "rejected", _ => "expired" };
        updated["updated_at"] = Iso(DateTime.UtcNow);
        await SetRow(db, key, updated, tx, ct);
        await tx.CommitAsync(ct);
        Emit(http, userId, other);
        return Results.Json((await Links(db, userId, ct)).Select(l => LinkedUser(l, userId)).ToArray());
    }

    private static async Task<IResult> RemoveLinkedUser(HttpContext http, CancellationToken ct)
    {
        if (await Caller(http) is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await Body(http, ct);
        if (body is not JsonElement json) return InvalidBody();
        if (!Snowflake(json, "linked_user_id", out var other, out var otherPresent))
            return Field("linked_user_id", otherPresent ? "BASE_TYPE_INVALID" : "BASE_TYPE_REQUIRED", otherPresent ? "Value is not a snowflake" : "This field is required");

        await using var db = await Database(http).OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var key = LinkKey(userId, other);
        var existing = await GetRow(db, key, tx, ct);
        if (existing is not JsonElement row || ParseLink(key, row) is null) return UnknownUser(http);
        await DeleteRow(db, key, tx, ct);
        await tx.CommitAsync(ct);
        Emit(http, userId, other);
        return Results.Json((await Links(db, userId, ct)).Select(l => LinkedUser(l, userId)).ToArray());
    }

    // ------------------------------------------------------------------ projections

    private sealed record Link(string Key, long Requestor, long Linked, int Status, DateTime CreatedAt, DateTime UpdatedAt);

    private static async Task<Dictionary<string, object?>> LinkedUsersObject(SqlConnection db, long userId, CancellationToken ct)
    {
        var links = await Links(db, userId, ct);
        var requestors = links.Where(l => l.Status is 1 or 2).Select(l => l.Requestor).Distinct().ToArray();
        return new Dictionary<string, object?>
        {
            ["linked_users"] = links.Select(l => LinkedUser(l, userId)).ToArray(),
            ["users"] = await PartialUsers(db, requestors, ct),
        };
    }

    // Linked User object: link_type 2 when the viewer sent the request (requestor), 1 when
    // the viewer accepted it (linked user); for link_type 1 the docs state user_id and
    // requestor_id are the same, so both carry the requestor's id.
    private static Dictionary<string, object?> LinkedUser(Link link, long viewer)
    {
        var requestor = link.Requestor == viewer;
        return new Dictionary<string, object?>
        {
            ["created_at"] = Iso(link.CreatedAt),
            ["updated_at"] = Iso(link.UpdatedAt),
            ["link_status"] = link.Status,
            ["link_type"] = requestor ? 2 : 1,
            ["requestor_id"] = AccountSql.Id(link.Requestor),
            ["user_id"] = AccountSql.Id(requestor ? link.Linked : link.Requestor),
        };
    }

    // Teen Audit Log object. There is no client activity feed to log here, so it stays an
    // empty log with the documented fields and zero totals per Teen Action Type, and it is
    // null for accounts without a connected link (matching upstream's empty fixture).
    private static object? AuditLog(List<Link> links, long viewer)
    {
        var active = links.Where(l => l.Status == 2).ToList();
        if (active.Count == 0) return null;
        var teen = active.Any(l => l.Linked == viewer) ? viewer : active[0].Linked;
        return new Dictionary<string, object?>
        {
            ["teen_user_id"] = AccountSql.Id(teen),
            ["range_start_id"] = null,
            ["actions"] = Array.Empty<object>(),
            ["users"] = Array.Empty<object>(),
            ["guilds"] = Array.Empty<object>(),
            ["totals"] = Enumerable.Range(1, 13).ToDictionary(i => i.ToString(CultureInfo.InvariantCulture), _ => 0),
        };
    }

    private static async Task<object[]> PartialUsers(SqlConnection db, long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var names = string.Join(",", ids.Select((_, i) => "@u" + i));
        await using var cmd = AccountSql.Command(db, $"""
            SELECT CONVERT(varchar(20),u.id) AS id,u.username,u.discriminator,u.avatar,
                   JSON_VALUE(u.data,'$.global_name') AS global_name,u.public_flags,u.bot,
                   u.avatar_decoration_data,u.primary_guild
            FROM dbo.users u WHERE u.id IN ({names});
            """, null, ids.Select((id, i) => ("u" + i, (object?)id)).ToArray());
        var users = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            users.Add(new Dictionary<string, object?>
            {
                ["id"] = reader.GetString(0),
                ["username"] = reader.GetString(1),
                ["discriminator"] = reader.IsDBNull(2) ? "0" : reader.GetString(2),
                ["avatar"] = reader.IsDBNull(3) ? null : reader.GetString(3),
                ["global_name"] = reader.IsDBNull(4) ? null : reader.GetString(4),
                ["public_flags"] = reader.IsDBNull(5) ? 0 : Convert.ToInt64(reader.GetValue(5), CultureInfo.InvariantCulture),
                ["bot"] = !reader.IsDBNull(6) && Convert.ToBoolean(reader.GetValue(6), CultureInfo.InvariantCulture),
                ["avatar_decoration_data"] = reader.IsDBNull(7) ? null : JsonColumn(reader.GetString(7)),
                ["primary_guild"] = reader.IsDBNull(8) ? null : JsonColumn(reader.GetString(8)),
            });
        }
        return users.ToArray();
    }

    private static JsonElement? JsonColumn(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    // ------------------------------------------------------------------ storage

    private static async Task<List<Link>> Links(SqlConnection db, long userId, CancellationToken ct)
    {
        var links = new List<Link>();
        foreach (var (key, value) in await Rows(db, LinkPrefix, ct))
            if (ParseLink(key, value) is { } link && (link.Requestor == userId || link.Linked == userId)) links.Add(link);
        return links.OrderBy(l => l.CreatedAt).ThenBy(l => l.Key, StringComparer.Ordinal).ToList();
    }

    private static Link? ParseLink(string key, JsonElement row)
    {
        var requestor = Id(row, "requestor_id");
        var linked = Id(row, "linked_user_id");
        if (requestor is null || linked is null)
        {
            // Rows written by AgeMissing's consents flow only store the sorted pair.
            requestor = Id(row, "parent_id");
            linked = Id(row, "child_id");
        }
        if (requestor is null || linked is null || requestor == linked) return null;
        var status = row.TryGetProperty("link_status", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is >= 1 and <= 5
            ? number
            : row.TryGetProperty("status", out var legacy) && legacy.ValueKind == JsonValueKind.String
                ? legacy.GetString() switch { "pending" => 1, "disconnected" => 3, "rejected" => 4, "expired" => 5, _ => 2 }
                : 2;
        var created = Time(row, "created_at") ?? DateTime.UnixEpoch;
        return new Link(key, requestor.Value, linked.Value, status, created, Time(row, "updated_at") ?? created);
    }

    private static string LinkKey(long first, long second) =>
        LinkPrefix + AccountSql.Id(Math.Min(first, second)) + "." + AccountSql.Id(Math.Max(first, second));

    private static async Task SetRow(SqlConnection db, string key, object value, SqlTransaction? tx, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(value);
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.config WITH (HOLDLOCK) AS target
            USING (SELECT @key AS [key]) AS source ON target.[key] = source.[key]
            WHEN MATCHED THEN UPDATE SET [value] = @value
            WHEN NOT MATCHED THEN INSERT ([key], [value]) VALUES (@key, @value);
            """, tx, ("key", key), ("value", json));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<JsonElement?> GetRow(SqlConnection db, string key, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WITH (UPDLOCK, HOLDLOCK) WHERE [key]=@key;", tx, ("key", key));
        if (await cmd.ExecuteScalarAsync(ct) is not string raw) return null;
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

    private static async Task DeleteRow(SqlConnection db, string key, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.config WHERE [key]=@key;", tx, ("key", key));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<(string Key, JsonElement Value)>> Rows(SqlConnection db, string prefix, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @prefix + '%';", null, ("prefix", prefix));
        var rows = new List<(string, JsonElement)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            using var document = JsonDocument.Parse(reader.GetString(1));
            rows.Add((reader.GetString(0), document.RootElement.Clone()));
        }
        return rows;
    }

    private static async Task<bool> UserExists(SqlConnection db, SqlTransaction? tx, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT CASE WHEN EXISTS(SELECT 1 FROM dbo.users WHERE id=@id) THEN 1 ELSE 0 END;", tx, ("id", id));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
    }

    // ------------------------------------------------------------------ helpers

    private static SpacebarDatabase Database(HttpContext http) => http.RequestServices.GetRequiredService<SpacebarDatabase>();

    private static async Task<long?> Caller(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>().FindUserAsync(http.Request.Headers.Authorization, http.RequestAborted);

    private static void Emit(HttpContext http, long first, long second)
    {
        var events = http.RequestServices.GetService<SpacebarEvents>();
        if (events is null) return;
        events.PublishToUser(first, "USER_UPDATE", new { id = AccountSql.Id(first) });
        if (second != first) events.PublishToUser(second, "USER_UPDATE", new { id = AccountSql.Id(second) });
    }

    private static async Task<JsonElement?> Body(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return JsonSerializer.SerializeToElement(new { });
        try { return await http.Request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return null; }
    }

    private static bool Snowflake(JsonElement body, string name, out long id, out bool present)
    {
        id = 0;
        present = body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out _);
        if (!present) return false;
        var value = body.GetProperty(name);
        var text = value.ValueKind switch { JsonValueKind.String => value.GetString(), JsonValueKind.Number => value.GetRawText(), _ => null };
        return text is not null && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    private static long? Id(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static DateTime? Time(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed.UtcDateTime : null;

    private static bool Expired(JsonElement row, DateTime now) => Time(row, "expires_at") is not DateTime expires || expires <= now;

    private static string Iso(DateTime when) => when.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static IResult InvalidBody() =>
        Results.Json(new { code = 50035, message = "Invalid Form Body" }, statusCode: 400);

    private static IResult Field(string name, string code, string message) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [name] = new { _errors = new[] { new { code, message } } } }
        }, statusCode: 400);

    private static IResult UnknownUser(HttpContext http) =>
        Results.Json(new { code = 10013, message = "Unknown User", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 404);
}
