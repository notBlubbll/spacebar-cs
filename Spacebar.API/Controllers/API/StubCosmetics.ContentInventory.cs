// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-userdoccers PR #621 "Redocument content inventory"
// (pages/resources/content-inventory.mdx), consolidated from Docs/Pr621DocGaps.cs next to the
// StubCosmetics fixture controller and registered from MapStubCosmetics.
//
// RouteHeader inventory on that page and where each route is served:
//   GET    /content-inventory/users/@me                     this helper (replaces the StubCosmetics fixture)
//   GET    /content-inventory/users/{user.id}/outbox        this helper (replaces the StubCosmetics fixture)
//   DELETE /content-inventory/users/@me/outbox/entries/id/{content_inventory_entry.id}/history
//                                                           this helper (replaces the ApplicationsMissing stub)
//   POST   /content-inventory/users/@me/spotify              this helper (replaces the ApplicationsMissing stub)
//   PATCH  /content-inventory/users/@me/applications/{application.id}
//                                                           this helper (replaces the ApplicationsMissing stub)
//   GET    /content-inventory/users/@me/similar-games/{game.id}
//                                                           GifsAndBadges.cs computes similar_games;
//                                                           this helper adds the documented game_id field
//
// Gateway event: CONTENT_INVENTORY_INBOX_STALE (refresh_after_ms?) is published to the user when
// a Spotify entry makes the inbox stale.
//
// These are client-internal routes with no native tables, so entries are JSON documents in
// dbo.config (same storage the other docs-gap batches use):
//   content_inventory:{user_id}            content inventory entries
//   content_inventory_outbox:{user_id}     entries shown by the outbox route
//   content_inventory_sharing:{user_id}:{application_id}
//                                          the is_sharing flag of the application route
//
// Middleware rather than new route registrations: every documented route already has a handler
// elsewhere, and middleware runs before endpoint execution, so it replaces the fixed fixtures
// without changing those files.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class ContentInventoryDocs
{
    private const string InventoryKey = "content_inventory:";
    private const string OutboxKey = "content_inventory_outbox:";
    private const string SharingKey = "content_inventory_sharing:";
    private const int WaitMsUntilNextFetch = 1_800_000;
    private static readonly HashSet<string> Features = new(StringComparer.Ordinal)
        { "inbox", "game_profile", "recent_activity", "overlay_invites", "admin" };

    // Registered from StubCosmetics.MapStubCosmetics; the middleware replaces the fixture
    // answers for the documented content-inventory routes without owning the templates.
    internal static void Map(WebApplication app) => app.Use(ContentInventory);

    private static async Task ContentInventory(HttpContext http, RequestDelegate next)
    {
        if (!http.Request.Path.StartsWithSegments("/api/content-inventory", StringComparison.OrdinalIgnoreCase, out var rest))
        {
            await next(http);
            return;
        }
        var segments = rest.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (segments.Length < 2 || !string.Equals(segments[0], "users", StringComparison.OrdinalIgnoreCase))
        {
            await next(http);
            return;
        }
        long? user;
        try
        {
            user = await http.RequestServices.GetRequiredService<SpacebarSessions>()
                .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);
        }
        catch (SqlException) { await next(http); return; }
        if (user is null)
        {
            await SpacebarHttp.Unauthenticated(http.Request).ExecuteAsync(http);
            return;
        }
        try
        {
            if (!await Handle(http, segments, user.Value, next)) await next(http);
        }
        catch (GuildError error) { await error.Result.ExecuteAsync(http); }
        catch (JsonException) { await Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400).ExecuteAsync(http); }
        catch (SqlException error) when (error.Number is 1205 or 2601 or 2627)
        {
            await Results.Json(new { code = 0, message = "Conflicting content inventory operation; retry" }, statusCode: 409).ExecuteAsync(http);
        }
    }

    private static async Task<bool> Handle(HttpContext http, string[] segments, long userId, RequestDelegate next)
    {
        var method = http.Request.Method;
        switch (segments)
        {
            case ["users", "@me"] when HttpMethods.IsGet(method):
                await GetInventory(http, userId);
                return true;
            case ["users", var who, "outbox"] when HttpMethods.IsGet(method):
                await GetOutbox(http, Target(who, userId));
                return true;
            case ["users", "@me", "spotify"] when HttpMethods.IsPost(method):
                await CreateSpotify(http, userId);
                return true;
            case ["users", "@me", "applications", var application] when HttpMethods.IsPatch(method):
                await ModifyApplication(http, userId, application);
                return true;
            case ["users", "@me", "similar-games", _] when HttpMethods.IsGet(method):
                await SimilarGames(http, next);
                return true;
            case ["users", "@me", "outbox", "entries", "id", var entry, "history"] when HttpMethods.IsDelete(method):
                await DeleteHistory(http, userId, entry);
                return true;
            default:
                return false;
        }
    }

    // The outbox route is scoped to the caller: @me or the caller's own id. Someone else's
    // inventory is not readable with a user token.
    private static long Target(string segment, long userId)
    {
        if (string.Equals(segment, "@me", StringComparison.Ordinal)) return userId;
        if (long.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id == userId) return userId;
        throw new GuildError(403, 50001, "Missing Access");
    }

    // ---- GET /content-inventory/users/@me -------------------------------------------------

    private static async Task GetInventory(HttpContext http, long userId)
    {
        var query = http.Request.Query;
        string feature = query["feature"].ToString();
        if (feature.Length > 0 && !Features.Contains(feature)) throw GuildError.Invalid("feature");
        bool forGameProfile = QueryFlag(query, "for_game_profile");
        string refreshToken = query["refresh_token"].ToString();

        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var entries = await ReadEntries(db, InventoryKey + Key(userId), http.RequestAborted);
        if (forGameProfile) entries = entries.Where(GameEntry).ToList();
        var ranked = new JsonArray();
        for (int index = 0; index < entries.Count; ++index)
            ranked.Add(new JsonObject { ["content"] = entries[index].DeepClone(), ["rank"] = index + 1 });
        string entriesJson = new JsonArray(entries.Select(entry => (JsonNode)entry.DeepClone()).ToArray()).ToJsonString();
        var response = new JsonObject
        {
            ["request_id"] = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture),
            ["entries"] = ranked,
            ["unranked_game_entries"] = new JsonArray(),
            ["entries_hash"] = EntriesHash(entriesJson),
            ["expired_at"] = null,
            ["refresh_stale_inbox_after_ms"] = null,
            ["refresh_token"] = refreshToken.Length > 0 ? refreshToken : null,
            ["wait_ms_until_next_fetch"] = WaitMsUntilNextFetch,
        };
        await Results.Json(response).ExecuteAsync(http);
    }

    // Content Inventory Entry Type: PLAYED_GAME (1), TOP_GAME (3) and LAUNCHED_ACTIVITY (8) are
    // the game entries a game profile asks for.
    private static bool GameEntry(JsonObject entry) =>
        entry["content_type"] is JsonValue value && value.TryGetValue<int>(out var type) && type is 1 or 3 or 8;

    private static int EntriesHash(string json)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return (int)(BitConverter.ToUInt32(digest, 0) & 0x7FFFFFFF);
    }

    private static bool QueryFlag(IQueryCollection query, string name)
    {
        if (!query.TryGetValue(name, out var values) || values.Count == 0) return false;
        return values.ToString() switch
        {
            "true" => true,
            "false" => false,
            _ => throw GuildError.Invalid(name),
        };
    }

    // ---- GET /content-inventory/users/{user.id}/outbox ------------------------------------

    private static async Task GetOutbox(HttpContext http, long target)
    {
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var entries = await ReadEntries(db, OutboxKey + Key(target), http.RequestAborted);
        var array = new JsonArray(entries.Select(entry => (JsonNode)entry.DeepClone()).ToArray());
        await Results.Json(new JsonObject { ["entries"] = array }).ExecuteAsync(http);
    }

    // ---- DELETE /content-inventory/users/@me/outbox/entries/id/{id}/history ----------------

    // Deletes the content inventory entry. The answer is always 204: deleting an entry that is
    // already gone is not an error.
    private static async Task DeleteHistory(HttpContext http, long userId, string entryId)
    {
        if (entryId.Length == 0) throw GuildError.Invalid("id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        await RemoveEntry(db, InventoryKey + Key(userId), entryId, http.RequestAborted);
        await RemoveEntry(db, OutboxKey + Key(userId), entryId, http.RequestAborted);
        await Results.NoContent().ExecuteAsync(http);
    }

    // ---- POST /content-inventory/users/@me/spotify -----------------------------------------

    // JSON Params: connection_id (max 512), tracks (1-8). Spotify Track Structure: id (max 64),
    // name (max 1024), type (only "track"), album? with id, name, image { url, width?, height? }
    // and type (only "album" or "show"). Returns 204.
    private static async Task CreateSpotify(HttpContext http, long userId)
    {
        var body = await Body(http);
        _ = RequiredString(body, "connection_id", 512);
        if (!body.TryGetProperty("tracks", out var tracks) || tracks.ValueKind != JsonValueKind.Array || tracks.GetArrayLength() is < 1 or > 8)
            throw GuildError.Invalid("tracks");

        var created = new List<JsonObject>();
        foreach (var track in tracks.EnumerateArray())
        {
            if (track.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("tracks");
            string trackId = RequiredString(track, "id", 64);
            string trackName = RequiredString(track, "name", 1024);
            if (!track.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "track")
                throw GuildError.Invalid("tracks.type");
            string? albumId = null, albumName = null, imageUrl = null;
            if (track.TryGetProperty("album", out var album) && album.ValueKind != JsonValueKind.Null)
            {
                if (album.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("tracks.album");
                albumId = RequiredString(album, "id", 64);
                albumName = RequiredString(album, "name", 1024);
                if (!album.TryGetProperty("type", out var albumType) || albumType.ValueKind != JsonValueKind.String || albumType.GetString() is not ("album" or "show"))
                    throw GuildError.Invalid("tracks.album.type");
                if (!album.TryGetProperty("image", out var image) || image.ValueKind != JsonValueKind.Object)
                    throw GuildError.Invalid("tracks.album.image");
                imageUrl = RequiredString(image, "url", 1024);
                OptionalRange(image, "width");
                OptionalRange(image, "height");
            }
            created.Add(ListenedMediaEntry(userId, trackId, trackName, albumId, albumName, imageUrl));
        }

        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        await AppendEntries(db, InventoryKey + Key(userId), created, http.RequestAborted);
        await AppendEntries(db, OutboxKey + Key(userId), created, http.RequestAborted);
        http.RequestServices.GetRequiredService<SpacebarEvents>()
            .PublishToUser(userId, "CONTENT_INVENTORY_INBOX_STALE", new { refresh_after_ms = (int?)null });
        await Results.NoContent().ExecuteAsync(http);
    }

    // Content Inventory Entry Object with a LISTENED_MEDIA (4) metadata object:
    // listened_media_extra { provider (1 = SPOTIFY), media_type, parent_title, title, image_url?,
    // artists, external_id, external_parent_id }.
    private static JsonObject ListenedMediaEntry(long userId, string trackId, string trackName, string? albumId, string? albumName, string? imageUrl)
    {
        var now = DateTimeOffset.UtcNow;
        var extra = new JsonObject
        {
            ["type"] = "listened_media_extra",
            ["provider"] = 1,
            ["media_type"] = 0,
            ["parent_title"] = albumName ?? trackName,
            ["title"] = trackName,
            ["image_url"] = imageUrl,
            ["artists"] = new JsonArray(),
            ["external_id"] = trackId,
            ["external_parent_id"] = albumId ?? "",
        };
        var entry = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("N"),
            ["author_id"] = Key(userId),
            ["author_type"] = 1,
            ["content_type"] = 4,
            ["traits"] = new JsonArray(),
            ["extra"] = extra,
            ["participants"] = new JsonArray(),
            ["started_at"] = Timestamp(now),
        };
        var signature = new JsonObject
        {
            ["signature"] = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(entry.ToJsonString()))),
            ["kid"] = "local",
            ["version"] = 1,
        };
        entry["signature"] = signature;
        return entry;
    }

    // ---- PATCH /content-inventory/users/@me/applications/{application.id} ------------------

    // JSON Params: is_sharing. Returns 204.
    private static async Task ModifyApplication(HttpContext http, long userId, string application)
    {
        if (!long.TryParse(application, NumberStyles.None, CultureInfo.InvariantCulture, out var applicationId) || applicationId <= 0)
            throw GuildError.Invalid("application_id");
        var body = await Body(http);
        GuildInput.Only(body, "is_sharing");
        if (!body.TryGetProperty("is_sharing", out var sharing) || sharing.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw GuildError.Invalid("is_sharing");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        await WriteConfig(db, SharingKey + Key(userId) + ":" + Key(applicationId), sharing.GetBoolean() ? "true" : "false", http.RequestAborted);
        await Results.NoContent().ExecuteAsync(http);
    }

    // ---- GET /content-inventory/users/@me/similar-games/{game.id} -------------------------

    // Response Body: { game_id, similar_games }. GifsAndBadges.cs already computes similar_games
    // from the detectable catalog; run that handler and add the documented game_id to its JSON
    // object instead of editing the other controller.
    private static async Task SimilarGames(HttpContext http, RequestDelegate next)
    {
        string gameId = http.Request.RouteValues["game_id"]?.ToString() ?? "";
        var original = http.Response.Body;
        await using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        try { await next(http); }
        finally { http.Response.Body = original; }

        JsonNode? node = null;
        if (http.Response.StatusCode == StatusCodes.Status200OK)
        {
            buffer.Position = 0;
            try { node = await JsonNode.ParseAsync(buffer, cancellationToken: http.RequestAborted); }
            catch (JsonException) { node = null; }
        }
        if (node is JsonObject json)
        {
            json["game_id"] = gameId;
            http.Response.ContentLength = null;
            await Results.Json(json).ExecuteAsync(http);
        }
        else
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(original, http.RequestAborted);
        }
    }

    // ---- request helpers ------------------------------------------------------------------

    private static async Task<JsonElement> Body(HttpContext http)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            throw GuildError.Invalid("body");
        using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("body");
        return document.RootElement.Clone();
    }

    private static string RequiredString(JsonElement body, string name, int max)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) throw GuildError.Invalid(name);
        string text = value.GetString() ?? "";
        if (text.Length == 0 || text.Length > max) throw GuildError.Invalid(name);
        return text;
    }

    private static void OptionalRange(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number) || number is < 16 or > 8192)
            throw GuildError.Invalid(name);
    }

    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static string Timestamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    // ---- storage (dbo.config) -------------------------------------------------------------

    private static async Task<List<JsonObject>> ReadEntries(SqlConnection db, string key, CancellationToken ct)
    {
        await using var command = AccountSql.Command(db,
            "SELECT [value] FROM dbo.config WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key)", null, ("key", key));
        if (await command.ExecuteScalarAsync(ct) is not string json) return [];
        try
        {
            if (JsonNode.Parse(json) is JsonArray array)
                return array.OfType<JsonObject>().Select(entry => (JsonObject)entry.DeepClone()).ToList();
        }
        catch (JsonException) { }
        return [];
    }

    private static async Task WriteConfig(SqlConnection db, string key, string value, CancellationToken ct)
    {
        await using var command = AccountSql.Command(db, """
            UPDATE dbo.config WITH (UPDLOCK, HOLDLOCK) SET [value]=@value
            WHERE [key]=@key AND DATALENGTH([key])=DATALENGTH(@key);
            IF @@ROWCOUNT=0 INSERT dbo.config ([key], [value]) VALUES (@key, @value);
            """, null, ("key", key), ("value", value));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task AppendEntries(SqlConnection db, string key, List<JsonObject> entries, CancellationToken ct)
    {
        var existing = await ReadEntries(db, key, ct);
        existing.AddRange(entries);
        await WriteConfig(db, key, new JsonArray(existing.Select(entry => (JsonNode)entry).ToArray()).ToJsonString(), ct);
    }

    private static async Task RemoveEntry(SqlConnection db, string key, string entryId, CancellationToken ct)
    {
        var existing = await ReadEntries(db, key, ct);
        var remaining = existing.Where(entry => !(entry["id"] is JsonValue value && value.TryGetValue<string>(out var id) && id == entryId)).ToList();
        if (remaining.Count == existing.Count) return;
        await WriteConfig(db, key, new JsonArray(remaining.Select(entry => (JsonNode)entry).ToArray()).ToJsonString(), ct);
    }
}
