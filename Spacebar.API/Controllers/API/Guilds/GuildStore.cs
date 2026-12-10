// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

internal sealed class GuildError(int status, int code, string message) : Exception(message), IResult
{
    internal IResult Result => this;
    public Task ExecuteAsync(HttpContext http) => Results.Json(new { code, message = Message, request = SpacebarHttp.RequestLine(http.Request) }, statusCode: status).ExecuteAsync(http);
    internal static GuildError Invalid(string field) => new(400, 50035, $"Invalid form body: {field}");
    internal static GuildError Denied() => new(403, 50013, "Missing Permissions");
    internal static GuildError NotMember() => new(403, 50001, "Missing Access");
    internal static GuildError Guild() => new(404, 10004, "Unknown Guild");
    internal static GuildError Channel() => new(404, 10003, "Unknown Channel");
    internal static GuildError Role() => new(404, 10011, "Unknown Role");
    internal static GuildError Member() => new(404, 10007, "Unknown Member");
}

internal sealed class GuildRow : Dictionary<string, object?>
{
    internal long Id(string key = "id") => Convert.ToInt64(this[key], CultureInfo.InvariantCulture);
    internal int Int(string key) => Convert.ToInt32(this[key], CultureInfo.InvariantCulture);
}

internal sealed class GuildStore(SqlConnection db, SqlTransaction? transaction, CancellationToken ct)
{
    // Exposed so EF can bind to this store's connection and local transaction (GuildEfWrites.Bound).
    // Invite joins build a GuildRequest without the Map HttpContext items, and still must not open
    // a second connection inside the caller's transaction.
    internal SqlConnection Connection => db;
    internal SqlTransaction? Transaction => transaction;
    internal CancellationToken Token => ct;

    private static readonly HashSet<string> JsonFields = new(StringComparer.Ordinal) {
        "features", "colors", "tags", "theme", "theme_colors", "permission_overwrites", "thread_metadata", "applied_tags",
        "welcome_screen", "badge_ids", "avatar_decoration_data", "display_name_styles", "collectibles", "primary_guild", "roles", "user"
    };

    internal SqlCommand Command(string sql, params (string key, object? value)[] args)
    {
        var command = new SqlCommand(sql, db, transaction);
        foreach (var (key, value) in args)
        {
            if (value is string text) command.Parameters.Add("@" + key, System.Data.SqlDbType.NVarChar, text.Length > 4000 ? -1 : Math.Max(1, text.Length)).Value = text;
            else command.Parameters.AddWithValue("@" + key, value ?? DBNull.Value);
        }
        return command;
    }

    internal async Task<int> Write(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    internal async Task<object?> Scalar(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is DBNull ? null : value;
    }

    internal async Task<List<GuildRow>> Rows(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<GuildRow>();
        while (await reader.ReadAsync(ct))
        {
            var row = new GuildRow();
            for (int i = 0; i < reader.FieldCount; ++i)
            {
                string key = reader.GetName(i);
                object? value = reader.IsDBNull(i) ? null : reader.GetValue(i);
                if (value != null && (key == "id" || key.EndsWith("_id", StringComparison.Ordinal) || key == "permissions"))
                    value = Convert.ToString(value, CultureInfo.InvariantCulture);
                else if (value is string json && JsonFields.Contains(key))
                {
                    // The JsonFields set is keyed by column name, but some columns share a name with a
                    // JSON column elsewhere and hold plain text (stickers.tags is a string, roles.tags
                    // is JSON). Keep the raw string when it is not JSON instead of failing the request.
                    try { value = JsonSerializer.Deserialize<JsonElement>(json); }
                    catch (JsonException) { }
                }
                else if (value is DateTime timestamp)
                    value = DateTime.SpecifyKind(timestamp, DateTimeKind.Utc);
                row.Add(key, value);
            }
            rows.Add(row);
        }
        return rows;
    }

    // Table, predicate and column names are constants selected in code, never request properties.
    internal Task Update(string table, Dictionary<string, object?> fields, string predicate, params (string, object?)[] keys)
    {
        if (fields.Count == 0) return Task.CompletedTask;
        var assignments = fields.Keys.Select(key => $"[{key}] = @field_{key}");
        return Write($"UPDATE dbo.[{table}] SET {string.Join(", ", assignments)} WHERE {predicate}",
            keys.Concat(fields.Select(p => ("field_" + p.Key, p.Value))).ToArray());
    }
}

internal sealed class GuildRequest(HttpContext http, GuildStore store, long userId, SpacebarSnowflake ids)
{
    internal HttpContext Http => http;
    internal GuildStore Db => store;
    internal long User => userId;
    internal long Next() => ids.Next();
    internal string Route(string key) => (string)http.Request.RouteValues[key]!;
    internal long Id(string key) => GuildInput.Id(Route(key), key);
    internal long Guild => Id("guildId");
    internal long Member => Route("memberId") == "@me" ? User : Id("memberId");
    internal readonly List<(long recipient, string name, object data)> Events = [];

    internal async Task<JsonElement> Body(JsonValueKind kind = JsonValueKind.Object)
    {
        using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
        if (document.RootElement.ValueKind != kind) throw GuildError.Invalid("body");
        return document.RootElement.Clone();
    }

    internal async Task<GuildAuthority> Authority(long guildId, ulong needed = 0)
    {
        // discord-oss getPermission: without a member row the caller is EntityNotFound(Member),
        // which ErrorHandler.ts:18,62 maps to 404 10007 UNKNOWN_MEMBER (not 403 50001
        // MISSING_ACCESS). Lurkers are handled separately by the routes that opt into
        // ChannelAccess.LurkerAsync (e.g. the guild channel list).
        var auth = await ChannelAccess.GuildAsync(Db, User, guildId) ?? throw GuildError.Member();
        if ((auth.Bits & needed) != needed) throw GuildError.Denied();
        return auth;
    }

    internal async Task<GuildAuthority> RequireMember(long guildId)
    {
        // discord-oss Member.IsInGuildOrFail (e.g. guilds/#guild_id/top-emojis.ts:22): an actual
        // member row, never a DISCOVERABLE lurker. Missing -> 404 UNKNOWN_MEMBER.
        return await ChannelAccess.GuildAsync(Db, User, guildId) ?? throw GuildError.Member();
    }

    // For routes that explicitly load a Member and answer MISSING_ACCESS (403 50001) for a
    // non-member (discord-oss guilds/#guild_id/theme.ts:13) instead of getPermission's
    // 404 UNKNOWN_MEMBER. No lurker fallback: those routes check the member row directly.
    internal async Task<GuildAuthority> AuthorityOrMissingAccess(long guildId, ulong needed = 0)
    {
        var auth = await ChannelAccess.GuildAsync(Db, User, guildId) ?? throw GuildError.NotMember();
        if ((auth.Bits & needed) != needed) throw GuildError.Denied();
        return auth;
    }

    internal Task RequireMfa(long guildId, ulong permission) =>
        GuildMfa.RequireAsync(Db, guildId, User, permission, Http.RequestAborted);

    internal async Task<bool> HasRight(ulong right)
    {
        // EF twin of SELECT rights FROM dbo.users WHERE id=@u. A missing row stays a failed parse (false).
        long? rights;
        await using (var ctx = GuildEfWrites.Bound(this))
            rights = await ctx.Users.AsNoTracking().Where(u => u.Id == User).Select(u => (long?)u.Rights).FirstOrDefaultAsync(Http.RequestAborted);
        return ulong.TryParse(Convert.ToString(rights, CultureInfo.InvariantCulture), out ulong mask) &&
            ((mask & 1) != 0 || (mask & right) == right);
    }

    internal async Task<List<long>> Audience(long guildId, long? channel = null)
    {
        // EF twin of SELECT id FROM dbo.members WHERE guild_id=@g (no ORDER BY).
        List<long> members;
        await using (var ctx = GuildEfWrites.Bound(this))
            members = await ctx.Members.AsNoTracking().Where(m => m.GuildId == guildId).Select(m => m.Id).ToListAsync(Http.RequestAborted);
        var result = new List<long>(members.Count);
        // Same channel swept for every member: the identical dbo.channels row repeats per member.
        var memo = new ChannelAccess.LoopCache();
        foreach (var member in members)
            if (channel == null || (await ChannelAccess.BitsAsync(Db, member, channel.Value, memo) & GuildPerm.View) != 0)
                result.Add(member);
        return result;
    }

    internal void Emit(IEnumerable<long> audience, string name, object data)
    {
        foreach (var id in audience) Events.Add((id, name, data));
    }
}

// discord-oss Permissions.assertMfa (src/util/util/Permissions.ts:136-144): only an elevated
// permission needs MFA, only when the guild has mfa_level != 0, and only when the user has no
// second factor. TWO_FACTOR_REQUIRED is {message:"Two factor is required for this operation",
// code:60003} with HTTP 403 (src/util/util/Constants.ts:883-885).
internal static class GuildMfa
{
    internal static async Task RequireAsync(GuildStore db, long guildId, long userId, ulong permission, CancellationToken ct)
    {
        if ((permission & GuildPerm.Elevated) == 0) return;
        await using var ctx = GuildEfWrites.Bound(db);
        int? level = await ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId).Select(g => g.MfaLevel).SingleOrDefaultAsync(ct);
        if (level is null or 0) return;
        if (await ctx.Users.AsNoTracking().AnyAsync(u => u.Id == userId && (u.MfaEnabled || u.WebauthnEnabled), ct)) return;
        throw new GuildError(403, 60003, "Two factor is required for this operation");
    }
}

internal static class GuildInput
{
    internal static string Snow(long id) => id.ToString(CultureInfo.InvariantCulture);
    internal static long Id(string? text, string field) => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value) && value > 0
        ? value : throw GuildError.Invalid(field);
    internal static long Id(JsonElement element, string field) => element.ValueKind is JsonValueKind.Number or JsonValueKind.String
        ? Id(element.ToString(), field) : throw GuildError.Invalid(field);
    internal static ulong Bits(JsonElement value, string field) => value.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
        ulong.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var result) ? result : throw GuildError.Invalid(field);
    internal static string String(JsonElement value, string field, int min, int max) =>
        value.ValueKind == JsonValueKind.String && value.GetString() is string text && text.Length >= min && text.Length <= max ? text : throw GuildError.Invalid(field);
    internal static int Number(JsonElement value, string field, int min, int max) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= min && n <= max ? n : throw GuildError.Invalid(field);
    internal static bool Bool(JsonElement value, string field) => value.ValueKind switch {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => throw GuildError.Invalid(field)
    };
    internal static void Only(JsonElement obj, params string[] fields)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("body");
        var seen = new HashSet<string>();
        foreach (var field in obj.EnumerateObject())
            if (!fields.Contains(field.Name, StringComparer.Ordinal) || !seen.Add(field.Name)) throw GuildError.Invalid(field.Name);
    }
}
