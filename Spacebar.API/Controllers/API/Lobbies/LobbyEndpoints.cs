// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord Social SDK lobbies (specs/openapi.json: /lobbies/**).
// Native storage lives in dbo.lobbies, dbo.lobby_members, dbo.lobby_invites,
// dbo.lobby_messages and dbo.lobby_message_moderation (Sql/0075_lobbies.sql).
//
// Every route shares the ordinary session filter. Upstream splits this surface across bot and
// OAuth2 tokens; here the application identity of a lobby is derived from the caller
// (bot_user_id or owner_id in dbo.applications, 0 otherwise), so one token type can drive the
// whole surface and membership/ownership still gates every operation.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

public static partial class DiscordSpecRegistration
{
    static partial void MapLobbies(WebApplication app) => LobbyEndpoints.Map(app);
}

internal static class LobbyEndpoints
{
    private const int MaxMembers = 25, MaxMetadataProperties = 25, MaxMetadataLength = 1024;
    private const int MaxModerationProperties = 5, MaxModerationLength = 2000;
    private const string CodeAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);
        api.MapPut("/lobbies", (Func<HttpContext, JsonElement, SpacebarDatabase, SpacebarSnowflake, CancellationToken, Task<IResult>>)CreateOrJoin);
        api.MapPost("/lobbies", (Func<HttpContext, JsonElement, SpacebarDatabase, SpacebarSnowflake, CancellationToken, Task<IResult>>)Create);
        api.MapGet("/lobbies/{lobbyId:long}", (Func<HttpContext, long, SpacebarDatabase, CancellationToken, Task<IResult>>)Get);
        api.MapDelete("/lobbies/{lobbyId:long}", (Func<HttpContext, long, SpacebarDatabase, CancellationToken, Task<IResult>>)Delete);
        api.MapPatch("/lobbies/{lobbyId:long}", (Func<HttpContext, long, JsonElement, SpacebarDatabase, CancellationToken, Task<IResult>>)Edit);
        api.MapPatch("/lobbies/{lobbyId:long}/channel-linking", (Func<HttpContext, long, JsonElement, SpacebarDatabase, CancellationToken, Task<IResult>>)ChannelLink);
        api.MapDelete("/lobbies/{lobbyId:long}/members/@me", (Func<HttpContext, long, SpacebarDatabase, CancellationToken, Task<IResult>>)Leave);
        api.MapPost("/lobbies/{lobbyId:long}/members/@me/invites", (Func<HttpContext, long, SpacebarDatabase, CancellationToken, Task<IResult>>)InviteSelf);
        api.MapPost("/lobbies/{lobbyId:long}/members/bulk", (Func<HttpContext, long, JsonElement, SpacebarDatabase, CancellationToken, Task<IResult>>)BulkMembers);
        api.MapPut("/lobbies/{lobbyId:long}/members/{userId:long}", (Func<HttpContext, long, long, JsonElement, SpacebarDatabase, CancellationToken, Task<IResult>>)AddMember);
        api.MapDelete("/lobbies/{lobbyId:long}/members/{userId:long}", (Func<HttpContext, long, long, SpacebarDatabase, CancellationToken, Task<IResult>>)RemoveMember);
        api.MapPost("/lobbies/{lobbyId:long}/members/{userId:long}/invites", (Func<HttpContext, long, long, SpacebarDatabase, CancellationToken, Task<IResult>>)InviteUser);
        api.MapGet("/lobbies/{lobbyId:long}/messages", (Func<HttpContext, long, int?, SpacebarDatabase, CancellationToken, Task<IResult>>)Messages);
        api.MapPost("/lobbies/{lobbyId:long}/messages", (Func<HttpContext, long, JsonElement, SpacebarDatabase, SpacebarSnowflake, CancellationToken, Task<IResult>>)SendMessage);
        api.MapPut("/lobbies/{lobbyId:long}/messages/{messageId:long}/moderation-metadata", (Func<HttpContext, long, long, JsonElement, SpacebarDatabase, CancellationToken, Task<IResult>>)ModerationMetadata);
        // SweepHosting starts background services after the host has started; it needs no
        // Program.cs registration.
        SweepHosting.Start<LobbyIdleWorker>(app);
    }

    private sealed record LobbyData(long Id, long ApplicationId, long OwnerId, string? Name, string? Secret,
        string? Metadata, int Flags, int? IdleTimeout, string? OverrideUrl, long? LinkedChannelId);

    private static long Self(HttpContext http) => ClientCompatibility.UserId(http);

    private static IResult Error(HttpRequest request, int status, int code, string message) =>
        Results.Json(new { code, message, request = SpacebarHttp.RequestLine(request) }, statusCode: status);

    private static IResult Invalid(HttpRequest request, string field, string message) =>
        Results.Json(new
        {
            code = 50035, message = "Invalid Form Body",
            errors = new Dictionary<string, object> { [field] = new { _errors = new[] { new { code = "BASE_TYPE_INVALID", message } } } },
            request = SpacebarHttp.RequestLine(request)
        }, statusCode: 400);

    private static bool TryProperty(JsonElement body, string name, out JsonElement value)
    {
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out value)) return true;
        value = default;
        return false;
    }

    private static bool TrySnowflake(JsonElement value, out long id)
    {
        id = 0;
        if (value.ValueKind == JsonValueKind.String)
            return long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id >= 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out id) && id >= 0;
    }

    private static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    // metadata fields in responses are objects: a missing or non-object value becomes {}.
    private static JsonElement Object(string? json)
    {
        if (Parse(json) is { ValueKind: JsonValueKind.Object } element) return element;
        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    private static bool TryMetadata(JsonElement value, int maxProperties, int maxLength, out string? json)
    {
        json = null;
        if (value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.Object) return false;
        int count = 0;
        foreach (var property in value.EnumerateObject())
            if (++count > maxProperties || property.Value.ValueKind != JsonValueKind.String ||
                property.Value.GetString()!.Length > maxLength) return false;
        json = value.GetRawText();
        return true;
    }

    // ---- shared field validation ---------------------------------------------------------

    private static IResult? MergeName(JsonElement body, HttpRequest request, ref string? name)
    {
        if (!TryProperty(body, "name", out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) { name = null; return null; }
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: >= 1 and <= 100 } text)
            return Invalid(request, "name", "Must be between 1 and 100 in length");
        name = text;
        return null;
    }

    private static IResult? MergeIdleTimeout(JsonElement body, HttpRequest request, ref int? idle)
    {
        if (!TryProperty(body, "idle_timeout_seconds", out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) { idle = null; return null; }
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var seconds) || seconds is < 5 or > 604800)
            return Invalid(request, "idle_timeout_seconds", "Must be between 5 and 604800");
        idle = seconds;
        return null;
    }

    private static IResult? MergeFlags(JsonElement body, HttpRequest request, ref int flags)
    {
        if (!TryProperty(body, "flags", out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) { flags = 0; return null; }
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out flags) || flags != 1)
            return Invalid(request, "flags", "Value must be 1");
        return null;
    }

    private static IResult? MergeMetadata(JsonElement body, string field, HttpRequest request, ref string? metadata)
    {
        if (!TryProperty(body, field, out var value)) return null;
        if (!TryMetadata(value, MaxMetadataProperties, MaxMetadataLength, out metadata))
            return Invalid(request, field, "Metadata must be an object of at most 25 strings of 1024 characters");
        return null;
    }

    private static IResult? MergeOverrideUrl(JsonElement body, HttpRequest request, ref string? url)
    {
        if (!TryProperty(body, "override_event_webhooks_url", out var value)) return null;
        if (value.ValueKind == JsonValueKind.Null) { url = null; return null; }
        if (value.ValueKind != JsonValueKind.String || value.GetString()!.Length > 512)
            return Invalid(request, "override_event_webhooks_url", "Must be at most 512 characters");
        url = value.GetString();
        return null;
    }

    private static IResult? MergeMemberFlags(JsonElement body, HttpRequest request, ref int flags)
    {
        if (!TryProperty(body, "flags", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out flags) || flags != 1)
            return Invalid(request, "flags", "Value must be 1");
        return null;
    }

    private static IResult? MergeAdditionalName(JsonElement body, HttpRequest request, ref string? additionalName)
    {
        if (!TryProperty(body, "additional_name", out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: >= 1 and <= 80 } text)
            return Invalid(request, "additional_name", "Must be between 1 and 80 in length");
        additionalName = text;
        return null;
    }

    private static IResult? ReadMemberEntry(JsonElement entry, HttpRequest request, bool allowRemove,
        out long userId, out string? metadata, out int flags, out string? additionalName, out bool remove)
    {
        userId = 0; metadata = null; flags = 0; additionalName = null; remove = false;
        if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("id", out var id) || !TrySnowflake(id, out userId))
            return Invalid(request, "id", "Value is not snowflake");
        if (TryProperty(entry, "metadata", out var md) && !TryMetadata(md, MaxMetadataProperties, MaxMetadataLength, out metadata))
            return Invalid(request, "metadata", "Metadata must be an object of at most 25 strings of 1024 characters");
        if (MergeMemberFlags(entry, request, ref flags) is { } flagError) return flagError;
        if (MergeAdditionalName(entry, request, ref additionalName) is { } nameError) return nameError;
        if (allowRemove && TryProperty(entry, "remove_member", out var rm) && rm.ValueKind != JsonValueKind.Null)
        {
            if (rm.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Invalid(request, "remove_member", "Value must be a boolean");
            remove = rm.GetBoolean();
        }
        return null;
    }

    // ---- database helpers ----------------------------------------------------------------

    private static async Task<LobbyData?> LobbyRow(SqlConnection db, string where, (string, object?) parameter, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, $"""
            SELECT id, application_id, owner_id, name, secret, metadata, flags, idle_timeout_seconds,
                   override_event_webhooks_url, linked_channel_id
            FROM dbo.lobbies WHERE {where}
            """, null, parameter);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new LobbyData(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetInt32(7), reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetInt64(9));
    }

    private static Task<LobbyData?> LobbyRow(SqlConnection db, long lobbyId, CancellationToken ct) =>
        LobbyRow(db, "id=@value", ("value", lobbyId), ct);

    private static Task<LobbyData?> LobbyBySecret(SqlConnection db, string secret, CancellationToken ct) =>
        LobbyRow(db, "secret=@value", ("value", secret), ct);

    // BotToken-only operations additionally require a bot account; OAuth2-allowed operations
    // accept any authenticated actor with lobby access (owner, member or the application's bot).
    private static async Task<(LobbyData? Lobby, IResult? Denied)> Access(HttpContext http, SqlConnection db, long lobbyId, bool botOnly, CancellationToken ct)
    {
        long self = Self(http);
        bool bot = await IsBot(db, self, ct);
        if (botOnly && !bot) return (null, Error(http.Request, 403, 50001, "Missing Access"));
        var lobby = await LobbyRow(db, lobbyId, ct);
        if (lobby is null) return (null, Error(http.Request, 404, 10057, "Unknown Lobby"));
        bool application = bot && lobby.ApplicationId != 0 && lobby.ApplicationId == await Application(db, self, ct);
        if (lobby.OwnerId != self && !application && !await IsMember(db, lobbyId, self, ct))
            return (null, Error(http.Request, 403, 50001, "Missing Access"));
        // Activity keeps an idle lobby alive; the sweep only removes lobbies nobody touched.
        await using (var touch = AccountSql.Command(db, "UPDATE dbo.lobbies SET updated_at=SYSUTCDATETIME() WHERE id=@lobby", null, ("lobby", lobbyId)))
            await touch.ExecuteNonQueryAsync(ct);
        return (lobby, null);
    }

    private static async Task<bool> IsBot(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT bot FROM dbo.users WHERE id=@id", null, ("id", userId));
        return await cmd.ExecuteScalarAsync(ct) is bool bot && bot;
    }

    private static async Task<bool> IsMember(SqlConnection db, long lobbyId, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT 1 FROM dbo.lobby_members WHERE lobby_id=@lobby AND user_id=@user", null,
            ("lobby", lobbyId), ("user", userId));
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    private static async Task<long> MemberCount(SqlConnection db, long lobbyId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT COUNT_BIG(*) FROM dbo.lobby_members WHERE lobby_id=@lobby", null, ("lobby", lobbyId));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<bool> UserExists(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT 1 FROM dbo.users WHERE id=@id AND deleted=0", null, ("id", userId));
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    // The application a bot token acts for: the one whose bot account is the caller. A plain
    // OAuth2 user token carries no application here, so it derives 0.
    private static async Task<long> Application(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT id FROM dbo.applications WHERE bot_user_id=@user", null, ("user", userId));
        return await cmd.ExecuteScalarAsync(ct) is long id ? id : 0;
    }

    private static async Task UpsertMember(SqlConnection db, long lobbyId, long userId, string? metadata, int flags,
        string? additionalName, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            UPDATE dbo.lobby_members SET metadata=@metadata, flags=@flags, additional_name=@name
            WHERE lobby_id=@lobby AND user_id=@user;
            IF @@ROWCOUNT=0
                INSERT INTO dbo.lobby_members (lobby_id,user_id,metadata,flags,additional_name,joined_at)
                VALUES (@lobby,@user,@metadata,@flags,@name,SYSUTCDATETIME());
            """, null, ("lobby", lobbyId), ("user", userId), ("metadata", metadata), ("flags", flags), ("name", additionalName));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task DeleteLobby(SqlConnection db, long lobbyId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            DELETE FROM dbo.lobby_message_moderation WHERE lobby_id=@lobby;
            DELETE FROM dbo.lobby_messages WHERE lobby_id=@lobby;
            DELETE FROM dbo.lobby_invites WHERE lobby_id=@lobby;
            DELETE FROM dbo.lobby_members WHERE lobby_id=@lobby;
            DELETE FROM dbo.lobbies WHERE id=@lobby;
            """, null, ("lobby", lobbyId));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Removes lobbies whose idle window elapsed, together with their members, invites, messages
    // and moderation rows. Lobby reads sweep lazily and LobbyIdleWorker sweeps in the background.
    internal static async Task SweepIdle(SqlConnection db, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            DECLARE @expired TABLE (id bigint PRIMARY KEY);
            INSERT INTO @expired SELECT id FROM dbo.lobbies
                WHERE idle_timeout_seconds IS NOT NULL
                  AND DATEADD(second, idle_timeout_seconds, updated_at) <= SYSUTCDATETIME();
            DELETE FROM dbo.lobby_message_moderation WHERE lobby_id IN (SELECT id FROM @expired);
            DELETE FROM dbo.lobby_messages WHERE lobby_id IN (SELECT id FROM @expired);
            DELETE FROM dbo.lobby_invites WHERE lobby_id IN (SELECT id FROM @expired);
            DELETE FROM dbo.lobby_members WHERE lobby_id IN (SELECT id FROM @expired);
            DELETE FROM dbo.lobbies WHERE id IN (SELECT id FROM @expired);
            """, null);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task AfterMemberRemoved(SqlConnection db, long lobbyId, long removedUser, CancellationToken ct)
    {
        if (await MemberCount(db, lobbyId, ct) == 0) { await DeleteLobby(db, lobbyId, ct); return; }
        await using var cmd = AccountSql.Command(db, """
            UPDATE dbo.lobbies SET owner_id = (
                SELECT TOP (1) user_id FROM dbo.lobby_members WHERE lobby_id=@lobby ORDER BY joined_at, user_id
            ), updated_at=SYSUTCDATETIME()
            WHERE id=@lobby AND owner_id=@removed;
            """, null, ("lobby", lobbyId), ("removed", removedUser));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---- response projections ------------------------------------------------------------

    private static async Task<object?> Channel(HttpContext http, SqlConnection db, long channelId, CancellationToken ct)
    {
        // Exactly the Channel.toJSON projection of the guild channel GET (permission overwrites
        // decoded, parent id as a snowflake, forum tags attached). A lobby links a channel without
        // a guild route context, so the request object is built directly.
        var request = new GuildRequest(http, new GuildStore(db, null, ct), 0,
            http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        try { return await GuildEndpoints.ThreadChannel(request, channelId); }
        catch (GuildError) { return null; }
    }

    private static Dictionary<string, object?> ReadMember(SqlDataReader reader)
    {
        var member = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(reader.GetInt64(0)),
            ["metadata"] = Parse(reader.IsDBNull(1) ? null : reader.GetString(1)),
            ["flags"] = reader.GetInt32(2)
        };
        if (!reader.IsDBNull(3)) member["additional_name"] = reader.GetString(3);
        return member;
    }

    private static async Task<List<object>> Members(SqlConnection db, long lobbyId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT user_id, metadata, flags, additional_name FROM dbo.lobby_members
            WHERE lobby_id=@lobby ORDER BY joined_at, user_id
            """, null, ("lobby", lobbyId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var members = new List<object>();
        while (await reader.ReadAsync(ct)) members.Add(ReadMember(reader));
        return members;
    }

    private static async Task<Dictionary<string, object?>> Payload(HttpContext http, SqlConnection db, long lobbyId, CancellationToken ct)
    {
        var lobby = await LobbyRow(db, lobbyId, ct) ?? throw new DataException("Lobby disappeared while building its response.");
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(lobby.Id),
            ["application_id"] = AccountSql.Id(lobby.ApplicationId),
            ["metadata"] = Parse(lobby.Metadata),
            ["members"] = await Members(db, lobbyId, ct),
            ["flags"] = lobby.Flags,
            ["override_event_webhooks_url"] = lobby.OverrideUrl
        };
        if (lobby.LinkedChannelId is { } linked && await Channel(http, db, linked, ct) is { } channel)
            payload["linked_channel"] = channel;
        return payload;
    }

    private static async Task<Dictionary<string, object?>?> MessagePayload(SqlConnection db, long messageId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT m.id, m.type, m.content, m.lobby_id, m.channel_id, m.author_id, m.metadata, m.flags, m.application_id,
                   (SELECT metadata FROM dbo.lobby_message_moderation mm WHERE mm.message_id=m.id) AS moderation,
                   u.username, u.discriminator, u.avatar, u.public_flags, u.flags, u.bot, u.system,
                   JSON_VALUE(u.data, '$.global_name') AS global_name, u.avatar_decoration_data, lm.additional_name, m.payload
            FROM dbo.lobby_messages m
            JOIN dbo.users u ON u.id=m.author_id
            LEFT JOIN dbo.lobby_members lm ON lm.lobby_id=m.lobby_id AND lm.user_id=m.author_id
            WHERE m.id=@id
            """, null, ("id", messageId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var message = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = AccountSql.Id(reader.GetInt64(0)),
            ["type"] = reader.GetInt32(1),
            ["content"] = reader.GetString(2),
            ["lobby_id"] = AccountSql.Id(reader.GetInt64(3)),
            ["channel_id"] = AccountSql.Id(reader.GetInt64(4)),
            ["author"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = AccountSql.Id(reader.GetInt64(5)),
                ["username"] = reader.GetString(10),
                ["discriminator"] = reader.GetString(11),
                ["avatar"] = reader.IsDBNull(12) ? null : reader.GetString(12),
                ["public_flags"] = reader.GetInt64(13),
                ["flags"] = reader.GetInt64(14),
                ["bot"] = reader.GetBoolean(15),
                ["system"] = reader.GetBoolean(16),
                ["global_name"] = reader.IsDBNull(17) ? null : reader.GetString(17),
                ["avatar_decoration_data"] = reader.IsDBNull(18) ? null : Parse(reader.GetString(18)),
                ["primary_guild"] = null
            },
            ["metadata"] = Object(reader.IsDBNull(6) ? null : reader.GetString(6)),
            ["flags"] = reader.GetInt32(7),
            ["application_id"] = AccountSql.Id(reader.GetInt64(8)),
            ["moderation_metadata"] = Object(reader.IsDBNull(9) ? null : reader.GetString(9))
        };
        if (!reader.IsDBNull(19)) message["lobby_member"] = new { additional_name = reader.GetString(19) };
        // Echo every SDKMessageRequest field that was stored (allowed_mentions, sticker_ids,
        // components, attachments, poll, message_reference, nonce, tts, shared_client_theme, ...).
        if (Parse(reader.IsDBNull(20) ? null : reader.GetString(20)) is { ValueKind: JsonValueKind.Object } request)
            foreach (var property in request.EnumerateObject())
                if (property.Name is not ("content" or "flags"))
                    message[property.Name] = property.Value.Clone();
        return message;
    }

    // ---- lobby lifecycle -----------------------------------------------------------------

    private static async Task<IResult> CreateOrJoin(HttpContext http, JsonElement body, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        long self = Self(http);
        if (!TryProperty(body, "secret", out var secretValue) || secretValue.ValueKind != JsonValueKind.String ||
            secretValue.GetString() is not { Length: >= 1 and <= 250 } secret)
            return Invalid(http.Request, "secret", "This field is required");
        string? name = null, lobbyMetadata = null, memberMetadata = null;
        int? idle = null;
        int flags = 0;
        var failure = MergeName(body, http.Request, ref name) ?? MergeIdleTimeout(body, http.Request, ref idle)
            ?? MergeFlags(body, http.Request, ref flags)
            ?? MergeMetadata(body, "lobby_metadata", http.Request, ref lobbyMetadata)
            ?? MergeMetadata(body, "member_metadata", http.Request, ref memberMetadata);
        if (failure is not null) return failure;

        await using var db = await database.OpenAsync(ct);
        if (await LobbyBySecret(db, secret, ct) is { } existing)
        {
            bool joined = false;
            if (!await IsMember(db, existing.Id, self, ct))
            {
                if (await MemberCount(db, existing.Id, ct) >= MaxMembers)
                    return Error(http.Request, 400, 0, "Lobby is full");
                await UpsertMember(db, existing.Id, self, memberMetadata, 0, null, ct);
                joined = true;
            }
            if (joined && await MemberPayload(db, existing.Id, self, ct) is { } member)
                EmitLobby(http, existing, await MemberIds(db, existing.Id, ct), "LOBBY_MEMBER_ADD", MemberEvent(member, existing));
            return Results.Json(await Payload(http, db, existing.Id, ct));
        }

        long id = snowflakes.Next();
        await using (var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.lobbies (id,application_id,owner_id,name,secret,metadata,flags,idle_timeout_seconds,
                override_event_webhooks_url,linked_channel_id,created_at,updated_at)
            VALUES (@id,@app,@owner,@name,@secret,@metadata,@flags,@idle,NULL,NULL,SYSUTCDATETIME(),SYSUTCDATETIME());
            """, null, ("id", id), ("app", await Application(db, self, ct)), ("owner", self), ("name", name),
            ("secret", secret), ("metadata", lobbyMetadata), ("flags", flags), ("idle", idle)))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await UpsertMember(db, id, self, memberMetadata, 0, null, ct);
        if (await LobbyRow(db, id, ct) is { } createdLobby)
            EmitLobby(http, createdLobby, await MemberIds(db, id, ct), "LOBBY_CREATE", await GatewayLobby(http, db, id, ct));
        return Results.Json(await Payload(http, db, id, ct));
    }

    private static async Task<IResult> Create(HttpContext http, JsonElement body, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        long self = Self(http);
        await using var db = await database.OpenAsync(ct);
        if (!await IsBot(db, self, ct)) return Error(http.Request, 403, 50001, "Missing Access");
        string? name = null, metadata = null, overrideUrl = null;
        int? idle = null;
        int flags = 0;
        var failure = MergeName(body, http.Request, ref name) ?? MergeIdleTimeout(body, http.Request, ref idle)
            ?? MergeFlags(body, http.Request, ref flags)
            ?? MergeMetadata(body, "metadata", http.Request, ref metadata)
            ?? MergeOverrideUrl(body, http.Request, ref overrideUrl);
        if (failure is not null) return failure;

        var requested = new List<(long User, string? Metadata, int Flags, string? Additional)>();
        if (TryProperty(body, "members", out var members) && members.ValueKind != JsonValueKind.Null)
        {
            if (members.ValueKind != JsonValueKind.Array || members.GetArrayLength() > MaxMembers)
                return Invalid(http.Request, "members", "Must be an array of at most 25 members");
            foreach (var entry in members.EnumerateArray())
            {
                if (ReadMemberEntry(entry, http.Request, false, out var user, out var memberMetadata, out var memberFlags, out var additionalName, out _) is { } error)
                    return error;
                requested.Add((user, memberMetadata, memberFlags, additionalName));
            }
        }
        if (requested.All(m => m.User != self) && requested.Count >= MaxMembers)
            return Invalid(http.Request, "members", "Must be an array of at most 25 members");

        foreach (var member in requested.Append((User: self, Metadata: (string?)null, Flags: 0, Additional: (string?)null)).DistinctBy(m => m.User))
            if (!await UserExists(db, member.User, ct))
                return Error(http.Request, 404, 10013, "Unknown User");

        long id = snowflakes.Next();
        await using (var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.lobbies (id,application_id,owner_id,name,secret,metadata,flags,idle_timeout_seconds,
                override_event_webhooks_url,linked_channel_id,created_at,updated_at)
            VALUES (@id,@app,@owner,@name,NULL,@metadata,@flags,@idle,@override,NULL,SYSUTCDATETIME(),SYSUTCDATETIME());
            """, null, ("id", id), ("app", await Application(db, self, ct)), ("owner", self), ("name", name),
            ("metadata", metadata), ("flags", flags), ("idle", idle), ("override", overrideUrl)))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        foreach (var member in requested)
            await UpsertMember(db, id, member.User, member.Metadata, member.Flags, member.Additional, ct);
        if (requested.All(m => m.User != self))
            await UpsertMember(db, id, self, null, 0, null, ct);
        if (await LobbyRow(db, id, ct) is { } createdLobby)
            EmitLobby(http, createdLobby, await MemberIds(db, id, ct), "LOBBY_CREATE", await GatewayLobby(http, db, id, ct));
        return Results.Json(await Payload(http, db, id, ct), statusCode: 201);
    }

    private static async Task<IResult> Get(HttpContext http, long lobbyId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await SweepIdle(db, ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: true, ct);
        if (denied is not null) return denied;
        return Results.Json(await Payload(http, db, lobby!.Id, ct));
    }

    private static async Task<IResult> Delete(HttpContext http, long lobbyId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        long self = Self(http);
        if (!await IsBot(db, self, ct)) return Error(http.Request, 403, 50001, "Missing Access");
        var lobby = await LobbyRow(db, lobbyId, ct);
        if (lobby is null) return Results.NoContent(); // "safe to call even if the lobby is already deleted"
        if (lobby.OwnerId != self && (lobby.ApplicationId == 0 || lobby.ApplicationId != await Application(db, self, ct)))
            return Error(http.Request, 403, 50001, "Missing Access");
        var members = await MemberIds(db, lobbyId, ct);
        await DeleteLobby(db, lobbyId, ct);
        EmitLobby(http, lobby, members, "LOBBY_DELETE", new { id = AccountSql.Id(lobbyId), reason = "deleted" });
        return Results.NoContent();
    }

    private static async Task<IResult> Edit(HttpContext http, long lobbyId, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: true, ct);
        if (denied is not null) return denied;
        if (lobby!.OwnerId != Self(http)) return Error(http.Request, 403, 50001, "Missing Access");

        string? name = lobby.Name, metadata = lobby.Metadata, overrideUrl = lobby.OverrideUrl;
        int? idle = lobby.IdleTimeout;
        int flags = lobby.Flags;
        var failure = MergeName(body, http.Request, ref name) ?? MergeIdleTimeout(body, http.Request, ref idle)
            ?? MergeFlags(body, http.Request, ref flags)
            ?? MergeMetadata(body, "metadata", http.Request, ref metadata)
            ?? MergeOverrideUrl(body, http.Request, ref overrideUrl);
        if (failure is not null) return failure;

        var requested = new List<(long User, string? Metadata, int Flags, string? Additional)>();
        if (TryProperty(body, "members", out var members) && members.ValueKind != JsonValueKind.Null)
        {
            if (members.ValueKind != JsonValueKind.Array || members.GetArrayLength() > MaxMembers)
                return Invalid(http.Request, "members", "Must be an array of at most 25 members");
            foreach (var entry in members.EnumerateArray())
            {
                if (ReadMemberEntry(entry, http.Request, false, out var user, out var memberMetadata, out var memberFlags, out var additionalName, out _) is { } error)
                    return error;
                if (!await UserExists(db, user, ct)) return Error(http.Request, 404, 10013, "Unknown User");
                requested.Add((user, memberMetadata, memberFlags, additionalName));
            }
        }

        await using (var cmd = AccountSql.Command(db, """
            UPDATE dbo.lobbies SET name=@name, metadata=@metadata, flags=@flags, idle_timeout_seconds=@idle,
                override_event_webhooks_url=@override, updated_at=SYSUTCDATETIME() WHERE id=@id;
            """, null, ("id", lobbyId), ("name", name), ("metadata", metadata), ("flags", flags),
            ("idle", idle), ("override", overrideUrl)))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        foreach (var member in requested)
        {
            bool existed = await IsMember(db, lobbyId, member.User, ct);
            await UpsertMember(db, lobbyId, member.User, member.Metadata, member.Flags, member.Additional, ct);
            if (await LobbyRow(db, lobbyId, ct) is { } current && await MemberPayload(db, lobbyId, member.User, ct) is { } payload)
                EmitLobby(http, current, await MemberIds(db, lobbyId, ct),
                    existed ? "LOBBY_MEMBER_UPDATE" : "LOBBY_MEMBER_ADD", MemberEvent(payload, current));
        }
        await EmitLobbyUpdate(http, db, lobbyId, ct);
        return Results.Json(await Payload(http, db, lobbyId, ct));
    }

    private static async Task<IResult> ChannelLink(HttpContext http, long lobbyId, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: false, ct);
        if (denied is not null) return denied;
        if (lobby!.OwnerId != Self(http)) return Error(http.Request, 403, 50001, "Missing Access");

        long? linked = lobby.LinkedChannelId;
        if (TryProperty(body, "channel_id", out var value))
        {
            if (value.ValueKind == JsonValueKind.Null) linked = null;
            else
            {
                if (!TrySnowflake(value, out var channelId)) return Invalid(http.Request, "channel_id", "Value is not snowflake");
                await using var probe = AccountSql.Command(db, "SELECT guild_id FROM dbo.channels WHERE id=@id", null, ("id", channelId));
                var guild = await probe.ExecuteScalarAsync(ct);
                if (guild is null || guild is DBNull) return Error(http.Request, 404, 10003, "Unknown Channel");
                linked = channelId;
            }
        }
        await using (var cmd = AccountSql.Command(db, "UPDATE dbo.lobbies SET linked_channel_id=@channel, updated_at=SYSUTCDATETIME() WHERE id=@id", null,
            ("id", lobbyId), ("channel", linked)))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await EmitLobbyUpdate(http, db, lobbyId, ct);
        return Results.Json(await Payload(http, db, lobbyId, ct));
    }

    // ---- members -------------------------------------------------------------------------

    private static async Task<IResult> Leave(HttpContext http, long lobbyId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var lobby = await LobbyRow(db, lobbyId, ct);
        if (lobby is null) return Error(http.Request, 404, 10057, "Unknown Lobby");
        long self = Self(http);
        if (await IsMember(db, lobbyId, self, ct))
        {
            var before = await MemberIds(db, lobbyId, ct);
            var left = await MemberPayload(db, lobbyId, self, ct);
            await using (var cmd = AccountSql.Command(db, "DELETE FROM dbo.lobby_members WHERE lobby_id=@lobby AND user_id=@user", null,
                ("lobby", lobbyId), ("user", self)))
                await cmd.ExecuteNonQueryAsync(ct);
            await AfterMemberRemoved(db, lobbyId, self, ct);
            if (await LobbyRow(db, lobbyId, ct) is { } remaining)
            {
                if (left is not null)
                    EmitLobby(http, remaining, await MemberIds(db, lobbyId, ct), "LOBBY_MEMBER_REMOVE", MemberEvent(left, remaining));
                // The leaving user is told the lobby is gone for them; everyone else gets the update.
                EmitLobby(http, remaining, new[] { self }, "LOBBY_DELETE", new { id = AccountSql.Id(lobbyId), reason = "removed" });
                await EmitLobbyUpdate(http, db, lobbyId, ct);
            }
            else
                EmitLobby(http, lobby, before, "LOBBY_DELETE", new { id = AccountSql.Id(lobbyId), reason = "deleted" });
        }
        return Results.NoContent();
    }

    private static async Task<IResult> BulkMembers(HttpContext http, long lobbyId, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: true, ct);
        if (denied is not null) return denied;
        if (lobby!.OwnerId != Self(http)) return Error(http.Request, 403, 50001, "Missing Access");

        var entries = new List<(long User, string? Metadata, int Flags, string? Additional, bool Remove)>();
        if (body.ValueKind != JsonValueKind.Null)
        {
            if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() is < 1 or > MaxMembers)
                return Invalid(http.Request, "members", "Must be an array of 1 to 25 members");
            foreach (var entry in body.EnumerateArray())
            {
                if (ReadMemberEntry(entry, http.Request, true, out var user, out var metadata, out var flags, out var additionalName, out var remove) is { } error)
                    return error;
                entries.Add((user, metadata, flags, additionalName, remove));
            }
        }
        foreach (var entry in entries)
        {
            if (entry.Remove)
            {
                var before = await MemberIds(db, lobbyId, ct);
                var removedMember = await MemberPayload(db, lobbyId, entry.User, ct);
                await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.lobby_members WHERE lobby_id=@lobby AND user_id=@user", null,
                    ("lobby", lobbyId), ("user", entry.User));
                await cmd.ExecuteNonQueryAsync(ct);
                await AfterMemberRemoved(db, lobbyId, entry.User, ct);
                if (await LobbyRow(db, lobbyId, ct) is not { } remaining)
                {
                    EmitLobby(http, lobby, before, "LOBBY_DELETE", new { id = AccountSql.Id(lobbyId), reason = "deleted" });
                    return Results.Json(Array.Empty<object>());
                }
                if (removedMember is not null)
                    EmitLobby(http, remaining, await MemberIds(db, lobbyId, ct), "LOBBY_MEMBER_REMOVE", MemberEvent(removedMember, remaining));
            }
            else
            {
                if (!await UserExists(db, entry.User, ct)) return Error(http.Request, 404, 10013, "Unknown User");
                if (await MemberCount(db, lobbyId, ct) >= MaxMembers && !await IsMember(db, lobbyId, entry.User, ct))
                    return Error(http.Request, 400, 0, "Lobby is full");
                bool existed = await IsMember(db, lobbyId, entry.User, ct);
                await UpsertMember(db, lobbyId, entry.User, entry.Metadata, entry.Flags, entry.Additional, ct);
                if (await LobbyRow(db, lobbyId, ct) is { } current && await MemberPayload(db, lobbyId, entry.User, ct) is { } payload)
                    EmitLobby(http, current, await MemberIds(db, lobbyId, ct),
                        existed ? "LOBBY_MEMBER_UPDATE" : "LOBBY_MEMBER_ADD", MemberEvent(payload, current));
            }
        }
        if (await LobbyRow(db, lobbyId, ct) is not null) await EmitLobbyUpdate(http, db, lobbyId, ct);
        return Results.Json(await Members(db, lobbyId, ct));
    }

    private static async Task<IResult> AddMember(HttpContext http, long lobbyId, long userId, JsonElement body,
        SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: true, ct);
        if (denied is not null) return denied;
        if (lobby!.OwnerId != Self(http)) return Error(http.Request, 403, 50001, "Missing Access");

        string? metadata = null, additionalName = null;
        int flags = 0;
        var failure = MergeMetadata(body, "metadata", http.Request, ref metadata)
            ?? MergeMemberFlags(body, http.Request, ref flags)
            ?? MergeAdditionalName(body, http.Request, ref additionalName);
        if (failure is not null) return failure;
        if (!await UserExists(db, userId, ct)) return Error(http.Request, 404, 10013, "Unknown User");
        if (await MemberCount(db, lobbyId, ct) >= MaxMembers && !await IsMember(db, lobbyId, userId, ct))
            return Error(http.Request, 400, 0, "Lobby is full");
        bool existed = await IsMember(db, lobbyId, userId, ct);
        await UpsertMember(db, lobbyId, userId, metadata, flags, additionalName, ct);

        Dictionary<string, object?> added;
        await using (var cmd = AccountSql.Command(db, "SELECT user_id, metadata, flags, additional_name FROM dbo.lobby_members WHERE lobby_id=@lobby AND user_id=@user",
            null, ("lobby", lobbyId), ("user", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            added = ReadMember(reader);
        }
        if (await LobbyRow(db, lobbyId, ct) is { } current)
            EmitLobby(http, current, await MemberIds(db, lobbyId, ct),
                existed ? "LOBBY_MEMBER_UPDATE" : "LOBBY_MEMBER_ADD", MemberEvent(added, current));
        return Results.Json(added);
    }

    private static async Task<IResult> RemoveMember(HttpContext http, long lobbyId, long userId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: true, ct);
        if (denied is not null) return denied;
        if (lobby!.OwnerId != Self(http)) return Error(http.Request, 403, 50001, "Missing Access");
        var before = await MemberIds(db, lobbyId, ct);
        var removedMember = await MemberPayload(db, lobbyId, userId, ct);
        await using (var cmd = AccountSql.Command(db, "DELETE FROM dbo.lobby_members WHERE lobby_id=@lobby AND user_id=@user", null,
            ("lobby", lobbyId), ("user", userId)))
            await cmd.ExecuteNonQueryAsync(ct);
        await AfterMemberRemoved(db, lobbyId, userId, ct);
        if (await LobbyRow(db, lobbyId, ct) is not { } remaining)
            EmitLobby(http, lobby, before, "LOBBY_DELETE", new { id = AccountSql.Id(lobbyId), reason = "deleted" });
        else
        {
            if (removedMember is not null)
                EmitLobby(http, remaining, await MemberIds(db, lobbyId, ct), "LOBBY_MEMBER_REMOVE", MemberEvent(removedMember, remaining));
            await EmitLobbyUpdate(http, db, lobbyId, ct);
        }
        return Results.NoContent();
    }

    // ---- guild invites -------------------------------------------------------------------

    private static async Task<(long Guild, long Channel)?> LinkedGuild(SqlConnection db, long? channelId, CancellationToken ct)
    {
        if (channelId is not { } id) return null;
        await using var cmd = AccountSql.Command(db, "SELECT guild_id FROM dbo.channels WHERE id=@id", null, ("id", id));
        return await cmd.ExecuteScalarAsync(ct) is long guild ? (guild, id) : null;
    }

    private static async Task<string> NextInviteCode(SqlConnection db, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var bytes = RandomNumberGenerator.GetBytes(8);
            string code = new(bytes.Select(b => CodeAlphabet[b % CodeAlphabet.Length]).ToArray());
            await using var cmd = AccountSql.Command(db, "SELECT 1 FROM dbo.invites WHERE code=@code", null, ("code", code));
            if (await cmd.ExecuteScalarAsync(ct) == null) return code;
        }
        throw new InvalidOperationException("Could not allocate a unique invite code.");
    }

    private static async Task<string> CreateGuildInvite(SqlConnection db, long lobbyId, long inviter, long? target,
        (long Guild, long Channel) linked, CancellationToken ct)
    {
        string code = await NextInviteCode(db, ct);
        await using var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.invites (code,temporary,uses,max_uses,max_age,created_at,expires_at,guild_id,channel_id,
                inviter_id,target_user_id,target_user_type,vanity_url,flags)
            VALUES (@code,0,0,0,0,SYSUTCDATETIME(),NULL,@guild,@channel,@inviter,@target,NULL,0,0);
            INSERT INTO dbo.lobby_invites (code,lobby_id,inviter_id,target_user_id,created_at)
            VALUES (@code,@lobby,@inviter,@target,SYSUTCDATETIME());
            """, null, ("code", code), ("guild", linked.Guild), ("channel", linked.Channel), ("inviter", inviter),
            ("target", target), ("lobby", lobbyId));
        await cmd.ExecuteNonQueryAsync(ct);
        return code;
    }

    private static async Task<IResult> InviteSelf(HttpContext http, long lobbyId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: false, ct);
        if (denied is not null) return denied;
        if (await LinkedGuild(db, lobby!.LinkedChannelId, ct) is not { } linked)
            return Error(http.Request, 400, 0, "Lobby is not linked to a guild channel");
        return Results.Json(new { code = await CreateGuildInvite(db, lobbyId, Self(http), null, linked, ct) });
    }

    private static async Task<IResult> InviteUser(HttpContext http, long lobbyId, long userId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: true, ct);
        if (denied is not null) return denied;
        if (!await UserExists(db, userId, ct)) return Error(http.Request, 404, 10013, "Unknown User");
        if (await LinkedGuild(db, lobby!.LinkedChannelId, ct) is not { } linked)
            return Error(http.Request, 400, 0, "Lobby is not linked to a guild channel");
        return Results.Json(new { code = await CreateGuildInvite(db, lobbyId, Self(http), userId, linked, ct) });
    }

    // ---- messages ------------------------------------------------------------------------

    private static async Task<IResult> Messages(HttpContext http, long lobbyId, int? limit, SpacebarDatabase database, CancellationToken ct)
    {
        if (limit is < 1 or > 200) return Invalid(http.Request, "limit", "Must be between 1 and 200");
        await using var db = await database.OpenAsync(ct);
        await SweepIdle(db, ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: false, ct);
        if (denied is not null) return denied;
        _ = lobby;
        var ids = new List<long>();
        await using (var cmd = AccountSql.Command(db, "SELECT TOP (@limit) id FROM dbo.lobby_messages WHERE lobby_id=@lobby ORDER BY id DESC",
            null, ("limit", limit ?? 50), ("lobby", lobbyId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        var messages = new List<object>(ids.Count);
        foreach (var id in ids)
            if (await MessagePayload(db, id, ct) is { } message) messages.Add(message);
        return Results.Json(messages);
    }

    // SDKMessageRequest: the SDK's fields are stored verbatim and echoed back, so only the
    // documented shapes and bounds are checked here.
    private static IResult? ValidateMessage(JsonElement body, HttpRequest request)
    {
        if (body.ValueKind != JsonValueKind.Object) return Invalid(request, "body", "Must be an object");
        if (TryProperty(body, "content", out var content) && content.ValueKind != JsonValueKind.Null &&
            (content.ValueKind != JsonValueKind.String || content.GetString()!.Length > 4000))
            return Invalid(request, "content", "Must be at most 4000 characters");
        if (TryProperty(body, "embeds", out var embeds) && embeds.ValueKind != JsonValueKind.Null &&
            (embeds.ValueKind != JsonValueKind.Array || embeds.GetArrayLength() > 10))
            return Invalid(request, "embeds", "Must be an array of at most 10 embeds");
        if (TryProperty(body, "sticker_ids", out var stickers) && stickers.ValueKind != JsonValueKind.Null &&
            (stickers.ValueKind != JsonValueKind.Array || stickers.GetArrayLength() > 3 ||
             stickers.EnumerateArray().Any(sticker => !TrySnowflake(sticker, out _))))
            return Invalid(request, "sticker_ids", "Must be an array of at most 3 snowflakes");
        foreach (var (field, max) in new[] { ("components", 40), ("attachments", 10) })
            if (TryProperty(body, field, out var array) && array.ValueKind != JsonValueKind.Null &&
                (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > max))
                return Invalid(request, field, $"Must be an array of at most {max}");
        foreach (var field in new[] { "allowed_mentions", "poll", "message_reference", "shared_client_theme" })
            if (TryProperty(body, field, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
                return Invalid(request, field, "Must be an object");
        foreach (var field in new[] { "tts", "enforce_nonce" })
            if (TryProperty(body, field, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False))
                return Invalid(request, field, "Must be a boolean");
        if (TryProperty(body, "nonce", out var nonce) && nonce.ValueKind != JsonValueKind.Null &&
            nonce.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            return Invalid(request, "nonce", "Must be a string or integer");
        if (nonce.ValueKind == JsonValueKind.String && nonce.GetString()!.Length > 25)
            return Invalid(request, "nonce", "Must be at most 25 characters");
        if (TryProperty(body, "flags", out var flags) && flags.ValueKind != JsonValueKind.Null && flags.ValueKind != JsonValueKind.Number)
            return Invalid(request, "flags", "Must be an integer");
        return null;
    }

    private static async Task<IResult> SendMessage(HttpContext http, long lobbyId, JsonElement body, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var (lobby, denied) = await Access(http, db, lobbyId, botOnly: false, ct);
        if (denied is not null) return denied;

        if (ValidateMessage(body, http.Request) is { } invalid) return invalid;
        string content = TryProperty(body, "content", out var contentValue) && contentValue.ValueKind == JsonValueKind.String ? contentValue.GetString()! : "";
        string? embeds = TryProperty(body, "embeds", out var embedsValue) && embedsValue.ValueKind == JsonValueKind.Array ? embedsValue.GetRawText() : null;
        int flags = TryProperty(body, "flags", out var flagsValue) && flagsValue.ValueKind == JsonValueKind.Number ? flagsValue.GetInt32() : 0;
        if (content.Length == 0 && embeds is null) return Invalid(http.Request, "content", "Cannot send an empty message");

        long id = snowflakes.Next();
        long channel = lobby!.LinkedChannelId ?? lobbyId;
        await using (var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.lobby_messages (id,lobby_id,channel_id,author_id,type,content,embeds,metadata,payload,flags,application_id,created_at)
            VALUES (@id,@lobby,@channel,@author,0,@content,@embeds,NULL,@payload,@flags,@app,SYSUTCDATETIME());
            """, null, ("id", id), ("lobby", lobbyId), ("channel", channel), ("author", Self(http)), ("content", content),
            ("embeds", embeds), ("payload", body.GetRawText()), ("flags", flags), ("app", lobby.ApplicationId)))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return Results.Json(await MessagePayload(db, id, ct), statusCode: 201);
    }

    private static async Task<IResult> ModerationMetadata(HttpContext http, long lobbyId, long messageId, JsonElement body,
        SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        if (!await IsBot(db, Self(http), ct)) return Error(http.Request, 403, 50001, "Missing Access");
        await using (var probe = AccountSql.Command(db, "SELECT author_id FROM dbo.lobby_messages WHERE id=@message AND lobby_id=@lobby",
            null, ("message", messageId), ("lobby", lobbyId)))
        {
            var author = await probe.ExecuteScalarAsync(ct);
            if (author is not long authorId) return Error(http.Request, 404, 10008, "Unknown Message");
            var lobby = await LobbyRow(db, lobbyId, ct);
            if (authorId != Self(http) && lobby?.OwnerId != Self(http)) return Error(http.Request, 403, 50001, "Missing Access");
        }
        if (body.ValueKind != JsonValueKind.Object) return Invalid(http.Request, "moderation_metadata", "Must be an object");
        if (!TryMetadata(body, MaxModerationProperties, MaxModerationLength, out var metadata))
            return Invalid(http.Request, "moderation_metadata", "Must be an object of at most 5 strings of 2000 characters");

        await using var cmd = AccountSql.Command(db, """
            UPDATE dbo.lobby_message_moderation SET metadata=@metadata, updated_at=SYSUTCDATETIME(), updated_by=@user
            WHERE message_id=@message;
            IF @@ROWCOUNT=0
                INSERT INTO dbo.lobby_message_moderation (message_id,lobby_id,metadata,updated_at,updated_by)
                VALUES (@message,@lobby,@metadata,SYSUTCDATETIME(),@user);
            """, null, ("message", messageId), ("lobby", lobbyId), ("metadata", metadata!), ("user", Self(http)));
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.NoContent();
    }

    // ---- gateway / override-webhook events ------------------------------------------------
    // discord-oss e9d908f3 has no lobby implementation, so the event shapes come from the
    // Discord Social SDK / gateway documentation and are marked unverified where noted:
    //   LOBBY_CREATE, LOBBY_UPDATE  -> gateway lobby object (REST lobby + voice_states + region)
    //   LOBBY_DELETE               -> {id, reason: "deleted" | "removed"}
    //   LOBBY_MEMBER_ADD/UPDATE/REMOVE -> {member, lobby_id, application_id}
    // The override_event_webhooks_url receives the same events wrapped in Discord's webhook
    // event envelope ({version, application_id, type, event:{type,timestamp,data}}).

    private static readonly HttpClient EventWebhookClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(5) };

    private static async Task<List<long>> MemberIds(SqlConnection db, long lobbyId, CancellationToken ct)
    {
        var ids = new List<long>();
        await using var cmd = AccountSql.Command(db, "SELECT user_id FROM dbo.lobby_members WHERE lobby_id=@lobby ORDER BY joined_at, user_id",
            null, ("lobby", lobbyId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    private static async Task<Dictionary<string, object?>?> MemberPayload(SqlConnection db, long lobbyId, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT user_id, metadata, flags, additional_name FROM dbo.lobby_members WHERE lobby_id=@lobby AND user_id=@user",
            null, ("lobby", lobbyId), ("user", userId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadMember(reader) : null;
    }

    private static async Task<Dictionary<string, object?>> GatewayLobby(HttpContext http, SqlConnection db, long lobbyId, CancellationToken ct)
    {
        var payload = await Payload(http, db, lobbyId, ct);
        payload["voice_states"] = Array.Empty<object>();
        payload["region"] = http.RequestServices.GetRequiredService<IConfiguration>()["Spacebar:regions:default"] ?? "spacebar";
        return payload;
    }

    private static void Publish(HttpContext http, IEnumerable<long> users, string name, object data)
    {
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (long user in users.Distinct()) events.PublishToUser(user, name, data);
    }

    private static void DeliverOverrideWebhook(LobbyData lobby, string name, object data)
    {
        if (lobby.OverrideUrl is not { Length: > 0 } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https")) return;
        var envelope = new Dictionary<string, object?>
        {
            ["version"] = 1, ["application_id"] = AccountSql.Id(lobby.ApplicationId), ["type"] = 1,
            ["event"] = new Dictionary<string, object?>
            {
                ["type"] = name,
                ["timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                ["data"] = data
            }
        };
        string json = JsonSerializer.Serialize(envelope);
        // Fire-and-forget like Discord's webhook events: a slow endpoint never delays the lobby
        // response, and this native port does not retry failed deliveries.
        _ = Task.Run(async () =>
        {
            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                using var _ = await EventWebhookClient.PostAsync(uri, content);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException) { }
        });
    }

    private static void EmitLobby(HttpContext http, LobbyData lobby, IEnumerable<long> users, string name, object data)
    {
        Publish(http, users, name, data);
        DeliverOverrideWebhook(lobby, name, data);
    }

    private static object MemberEvent(Dictionary<string, object?> member, LobbyData lobby) =>
        new { member, lobby_id = AccountSql.Id(lobby.Id), application_id = AccountSql.Id(lobby.ApplicationId) };

    private static async Task EmitLobbyUpdate(HttpContext http, SqlConnection db, long lobbyId, CancellationToken ct)
    {
        if (await LobbyRow(db, lobbyId, ct) is not { } lobby) return;
        EmitLobby(http, lobby, await MemberIds(db, lobbyId, ct), "LOBBY_UPDATE", await GatewayLobby(http, db, lobbyId, ct));
    }
}

// Background idle sweep for lobbies (the spec's idle_timeout_seconds). SweepHosting starts it
// from MapLobbies after the host starts, so Program.cs needs no registration.
internal sealed class LobbyIdleWorker(SpacebarDatabase database, JobLease leases, IConfiguration configuration,
    ILogger<LobbyIdleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue<double?>("Spacebar:Operations:LobbyIdleSweepSeconds") ?? 60));
        var initial = TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue<double?>("Spacebar:Operations:LobbyIdleSweepInitialSeconds") ?? 15));
        using var timer = new PeriodicTimer(interval);
        try
        {
            await Task.Delay(initial, stoppingToken);
            do
            {
                try
                {
                    // Cross-process lease: one host sweeps a cadence, like the other sweep workers.
                    var ttl = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue<double?>("Spacebar:Operations:JobLeaseSeconds") ?? interval.TotalSeconds));
                    await using var lease = await leases.TryAcquireAsync("lobby-idle-sweep", ttl, stoppingToken);
                    if (lease is null) continue;
                    await using var db = await database.OpenAsync(stoppingToken);
                    await LobbyEndpoints.SweepIdle(db, stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(error, "Lobby idle sweep failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
