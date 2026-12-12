// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs PR #598 "More slayer updates" (discord-userdoccers):
//   pages/resources/game.mdx      Game Object fields and Game Media / Content Classification
//   pages/resources/invite.mdx     Get Invite with_games query parameter
//   pages/resources/discovery.mdx  Guild Profile games field
//
// The PR adds no routes; it extends the shapes of two existing ones:
//   GET /api/invites/{code}?with_games=true   Community/Invites.cs + Docs/InviteDocGaps.cs
//   GET /api/games/{game.id}                  Docs/GameDocGaps.cs
//
// This batch must not edit those controllers, so the middleware below runs each existing
// handler and augments its JSON response (the same buffering pattern as Pr621DocGaps):
//   invites: profile.game_application_ids from dbo.guild_misc_profiles and the resolved
//            profile.games partial game objects (id, name, icon_hash, media).
//   games:   the documented Game Object fields the handler does not project yet: description,
//            third_party_skus, first_release_date, steam_release_status, reviews,
//            opencritic_url, game_flags, media and content_classification.
//
// No game metadata provider is configured on this instance, so provider-backed fields are
// filled with the same deterministic empty values GameDocGaps uses for game data
// (first_release_date null, steam_release_status 0, empty review objects, opencritic_url "").
// Media values are CDN URLs built from the catalog icon/cover hashes, matching
// Community/Games.cs ToGame. content_classification is only copied when the catalog has it.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class Pr598DocGapsEndpoints
{
    public static void Map(WebApplication app) => app.Use(Augment);

    private static async Task Augment(HttpContext http, RequestDelegate next)
    {
        bool game = IsGameObject(http);
        bool invite = !game && IsInviteWithGames(http);
        if (!game && !invite)
        {
            await next(http);
            return;
        }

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
            if (game) await AugmentGame(http, json);
            else await AugmentInvite(http, json);
            http.Response.ContentLength = null;
            await Results.Json(json).ExecuteAsync(http);
        }
        else
        {
            buffer.Position = 0;
            await buffer.CopyToAsync(original, http.RequestAborted);
        }
    }

    private static bool IsGameObject(HttpContext http) =>
        HttpMethods.IsGet(http.Request.Method)
        && http.GetEndpoint() is RouteEndpoint { RoutePattern.RawText: "/api/games/{gameId}" };

    private static bool IsInviteWithGames(HttpContext http)
    {
        if (!HttpMethods.IsGet(http.Request.Method)) return false;
        if (!string.Equals(http.Request.Query["with_games"].ToString(), "true", StringComparison.OrdinalIgnoreCase)) return false;
        var segments = http.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        return segments.Length == 3
            && string.Equals(segments[0], "api", StringComparison.OrdinalIgnoreCase)
            && string.Equals(segments[1], "invites", StringComparison.OrdinalIgnoreCase);
    }

    // ---- GET /games/{game.id} ----------------------------------------------------------------

    private static async Task AugmentGame(HttpContext http, JsonObject game)
    {
        string id = http.Request.RouteValues["gameId"]?.ToString() ?? "";
        if (id.Length == 0) return;
        Dictionary<string, object?>? application;
        try { application = await CommunityEndpoints.GameAsPublicApplication(http, id, http.RequestAborted); }
        catch (SqlException) { return; }
        if (application is null) return;

        string cdn = http.RequestServices.GetRequiredService<InstanceSettings>().Cdn.TrimEnd('/');
        string? icon = application.GetValueOrDefault("icon") as string;
        string? cover = application.GetValueOrDefault("cover_image") as string;

        Add(game, "description", JsonValue.Create(application.GetValueOrDefault("description") as string ?? ""));
        Add(game, "third_party_skus", ToNode(application.GetValueOrDefault("third_party_skus")) ?? new JsonArray());
        Add(game, "first_release_date", null);
        Add(game, "steam_release_status", 0);
        Add(game, "reviews", new JsonObject { ["steam"] = new JsonObject(), ["opencritic"] = new JsonObject() });
        Add(game, "opencritic_url", "");
        Add(game, "game_flags", 0);
        Add(game, "media", GameMedia(cdn, id, icon, cover));
        if (ToNode(application.GetValueOrDefault("content_classification")) is JsonNode classification)
            Add(game, "content_classification", classification);
    }

    // ---- GET /invites/{code}?with_games=true --------------------------------------------------

    // Guild Profile Structure: game_application_ids is the guild's configured game list, and
    // games resolves each of those ids to a partial Game Object (id, name, icon_hash, media).
    // The profile SQL in Community/Invites.cs projects an empty game list, so both fields are
    // filled here from dbo.guild_misc_profiles only when the caller asked for games.
    private static async Task AugmentInvite(HttpContext http, JsonObject invite)
    {
        if (invite["profile"] is not JsonObject profile) return;
        if ((Id(invite["guild_id"]) ?? Id(profile["id"])) is not long guildId) return;

        string? raw;
        await using (var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted))
        {
            await using var command = AccountSql.Command(db,
                "SELECT game_application_ids FROM dbo.guild_misc_profiles WHERE guild_id=@guild", null, ("guild", guildId));
            raw = await command.ExecuteScalarAsync(http.RequestAborted) as string;
        }

        var ids = StringArray(raw).Take(20).ToList();
        var idList = new JsonArray();
        foreach (string id in ids) idList.Add(id);
        profile["game_application_ids"] = idList;

        string cdn = http.RequestServices.GetRequiredService<InstanceSettings>().Cdn.TrimEnd('/');
        var games = new JsonArray();
        foreach (string id in ids)
        {
            Dictionary<string, object?>? application;
            try { application = await CommunityEndpoints.GameAsPublicApplication(http, id, http.RequestAborted); }
            catch (SqlException) { continue; }
            if (application is null) continue;
            string? icon = application.GetValueOrDefault("icon") as string;
            string? cover = application.GetValueOrDefault("cover_image") as string;
            games.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = application.GetValueOrDefault("name") as string,
                ["icon_hash"] = icon,
                ["media"] = GameMedia(cdn, id, icon, cover),
            });
        }
        profile["games"] = games;
    }

    // ---- helpers ----------------------------------------------------------------------------

    private static void Add(JsonObject target, string name, JsonNode? value)
    {
        if (!target.ContainsKey(name)) target[name] = value;
    }

    private static JsonNode? ToNode(object? value) => value is null ? null : JsonSerializer.SerializeToNode(value);

    private static JsonObject MediaValue(string type, string value) => new() { ["type"] = type, ["value"] = value };

    // Game Media Structure: icon/cover are typed values, cover_url is the same cover as a URL and
    // the artwork lists stay empty (the catalog has no artwork hashes).
    private static JsonObject GameMedia(string cdn, string id, string? icon, string? cover)
    {
        var media = new JsonObject { ["artwork_urls"] = new JsonArray(), ["artwork"] = new JsonArray() };
        if (!string.IsNullOrEmpty(icon))
            media["icon"] = MediaValue("url", cdn + "/app-icons/" + id + "/" + icon + ".png?size=1024");
        if (!string.IsNullOrEmpty(cover))
        {
            string url = cdn + "/app-icons/" + id + "/" + cover + ".png?size=1024";
            media["cover"] = MediaValue("url", url);
            media["cover_url"] = url;
        }
        return media;
    }

    private static long? Id(JsonNode? node)
    {
        if (node is null) return null;
        return long.TryParse(node.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;
    }

    private static List<string> StringArray(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return [];
            return document.RootElement.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .Where(id => id.Length > 0)
                .Distinct()
                .ToList();
        }
        catch (JsonException) { return []; }
    }
}
