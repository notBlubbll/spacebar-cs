// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for pages/resources/emoji.mdx
// (https://docs.discord.food/resources/emoji, discord-userdoccers master).
//
// Every RouteHeader on that page is already served by the native server:
//   GET    /guilds/{guild.id}/emojis                 Community/Expressions.cs
//   GET    /guilds/{guild.id}/emojis/{emoji.id}      Community/Expressions.cs
//   GET    /guilds/{guild.id}/top-emojis             Guilds/GuildClientRemainder.cs
//   GET    /emojis/{emoji.id}/guild                  Guilds/GuildClientRemainder.cs
//   GET    /emojis/{emoji.id}/source                 Community/Expressions.cs
//   POST   /guilds/{guild.id}/emojis                 Community/Expressions.cs
//   PATCH  /guilds/{guild.id}/emojis/{emoji.id}      Community/Expressions.cs
//   DELETE /guilds/{guild.id}/emojis/{emoji.id}      Community/Expressions.cs
//   GET    /applications/{application.id}/emojis     Applications/ApplicationMedia.cs
//   GET    /applications/{application.id}/emojis/{emoji.id}  Applications/ApplicationMedia.cs
//   POST   /applications/{application.id}/emojis     Applications/ApplicationMedia.cs
//   PATCH  /applications/{application.id}/emojis/{emoji.id}  Applications/ApplicationMedia.cs
//   DELETE /applications/{application.id}/emojis/{emoji.id}  Applications/ApplicationMedia.cs
//
// The guild read routes returned internal columns (guild_id/application_id/groups/user_id),
// always attached the uploader even without MANAGE_EXPRESSIONS, and /source omitted the
// documented guild "emojis" array, the null "application" key and the discovery gate. The
// handlers below re-map those reads with Order = -1 so the documented shape wins without
// touching the shared controllers (concurrent work owns those files).
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;

namespace Spacebar.Server;

public static class EmojiDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        Override(app, "GET", "/api/guilds/{guild_id:long}/emojis", ListGuildEmojis);
        Override(app, "GET", "/api/guilds/{guild_id:long}/emojis/{emoji_id:long}", GetGuildEmoji);
        Override(app, "GET", "/api/emojis/{emoji_id:long}/source", EmojiSource);
    }

    // Duplicate templates are otherwise an AmbiguousMatchException; the lowest Order wins.
    private static void Override(WebApplication app, string method, string pattern, Func<HttpContext, Task<IResult>> handler) =>
        app.MapMethods(pattern, [method], Guarded(handler)).Add(builder =>
        {
            if (builder is RouteEndpointBuilder endpoint) endpoint.Order = -1;
        });

    private static Func<HttpContext, Task<IResult>> Guarded(Func<HttpContext, Task<IResult>> handler) => async http =>
    {
        try { return await handler(http); }
        catch (GuildError error) { return error.Result; }
    };

    private static async Task<long?> Session(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

    // Emoji object (pages/resources/emoji.mdx#emoji-object): id, name, roles, user?,
    // require_colons?, managed?, animated?, available?. No native bookkeeping columns.
    private const string EmojiFields = """
        SELECT e.id,e.name,e.roles,e.animated,e.available,e.managed,e.require_colons,
          (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.banner,u.accent_color,u.public_flags,
                  JSON_QUERY(u.avatar_decoration_data) avatar_decoration_data
           FROM dbo.users u WHERE u.id=e.user_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user]
        FROM dbo.emojis e
        """;

    private static bool CanReadUploader(GuildAuthority authority) =>
        (authority.Bits & (GuildPerm.CreateExpressions | GuildPerm.Emojis)) != 0;

    private static async Task<List<GuildRow>> ReadEmojis(GuildStore store, long guild, long? emoji, bool includeUser)
    {
        var args = new List<(string, object?)> { ("g", guild) };
        string filter = " WHERE e.guild_id=@g";
        if (emoji != null) { filter += " AND e.id=@e"; args.Add(("e", emoji.Value)); }
        var rows = await store.Rows(EmojiFields + filter + " ORDER BY e.id", args.ToArray());
        foreach (var row in rows)
        {
            row.Remove("user_id");
            if (!includeUser) row.Remove("user");
        }
        return rows;
    }

    private static async Task<IResult> ListGuildEmojis(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long guild = GuildInput.Id((string?)http.Request.RouteValues["guild_id"], "guild_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(db, null, ct);
        // The original route gates with GuildPermission(guild, 0): non-members get 403.
        var authority = await ChannelAccess.GuildAsync(store, user.Value, guild) ?? throw GuildError.Denied();
        return Results.Json(await ReadEmojis(store, guild, null, CanReadUploader(authority)));
    }

    private static async Task<IResult> GetGuildEmoji(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long guild = GuildInput.Id((string?)http.Request.RouteValues["guild_id"], "guild_id");
        long emoji = GuildInput.Id((string?)http.Request.RouteValues["emoji_id"], "emoji_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(db, null, ct);
        var authority = await ChannelAccess.GuildAsync(store, user.Value, guild) ?? throw GuildError.Denied();
        var rows = await ReadEmojis(store, guild, emoji, CanReadUploader(authority));
        return rows.Count == 0 ? Missing(10014, "Emoji") : Results.Json(rows[0]);
    }

    // Emoji source (pages/resources/emoji.mdx#get-emoji-source): type is GUILD|APPLICATION, both
    // keys are present with the unused one null, and the guild object carries the documented
    // emojis array. A guild source also requires the guild to be discoverable, not
    // auto-removed, and to allow guild expression discoverability.
    private static async Task<IResult> EmojiSource(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long emoji = GuildInput.Id((string?)http.Request.RouteValues["emoji_id"], "emoji_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(db, null, ct);
        var source = (await store.Rows("SELECT guild_id,application_id FROM dbo.emojis WHERE id=@id", ("id", emoji))).SingleOrDefault();
        if (source is null) return Missing(10014, "Emoji");
        if (source["guild_id"] is string guildId)
        {
            long guild = long.Parse(guildId, CultureInfo.InvariantCulture);
            if (!await GuildDiscoverable(http, store, guild, ct)) return Missing(10004, "Guild");
            var row = (await store.Rows("""
                SELECT g.id,g.name,g.icon,g.description,g.features,COALESCE(g.premium_tier,0) premium_tier,
                  COALESCE(g.premium_subscription_count,0) premium_subscription_count,
                  (SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=g.id) approximate_member_count,
                  (SELECT COUNT(*) FROM dbo.members m WHERE m.guild_id=g.id AND EXISTS(SELECT 1 FROM dbo.sessions s WHERE s.user_id=m.id AND s.status IN ('online','away','dnd'))) approximate_presence_count
                FROM dbo.guilds g WHERE g.id=@g
                """, ("g", guild))).Single();
            row["emojis"] = await ReadEmojis(store, guild, null, false);
            return Results.Json(new Dictionary<string, object?> { ["type"] = "GUILD", ["guild"] = row, ["application"] = null });
        }
        if (source["application_id"] is not string applicationId) return Missing(10002, "Application");
        long application = long.Parse(applicationId, CultureInfo.InvariantCulture);
        var app = (await store.Rows("SELECT id,name FROM dbo.applications WHERE id=@id", ("id", application))).SingleOrDefault();
        if (app is null) return Missing(10002, "Application");
        return Results.Json(new Dictionary<string, object?> { ["type"] = "APPLICATION", ["guild"] = null, ["application"] = app });
    }

    private static async Task<bool> GuildDiscoverable(HttpContext http, GuildStore store, long guild, CancellationToken ct)
    {
        bool showAll = await Setting(http, store, "guild_discovery_showAllGuilds", false);
        if (await store.Scalar("""
            SELECT 1 FROM dbo.guilds g WHERE g.id=@g AND g.discovery_excluded=0
              AND (@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))
            """, ("g", guild), ("all", showAll ? 1 : 0)) is null) return false;
        // discovery_metadata.emoji_discoverability_enabled defaults to true (Guilds/GuildMiscExtra.cs).
        if (await store.Scalar("SELECT discovery_metadata FROM dbo.guild_misc_profiles WHERE guild_id=@g", ("g", guild)) is string metadata)
        {
            try
            {
                using var document = JsonDocument.Parse(metadata);
                if (document.RootElement.ValueKind == JsonValueKind.Object &&
                    document.RootElement.TryGetProperty("emoji_discoverability_enabled", out var enabled) &&
                    enabled.ValueKind == JsonValueKind.False) return false;
            }
            catch (JsonException) { }
        }
        return true;
    }

    // Same lookup as GuildRequest.Setting: configuration (underscores -> colons), then dbo.config JSON.
    private static async Task<bool> Setting(HttpContext http, GuildStore store, string key, bool fallback)
    {
        var section = http.RequestServices.GetRequiredService<IConfiguration>().GetSection("Spacebar:" + key.Replace('_', ':'));
        if (section.Value != null) return section.Get<bool>();
        return await store.Scalar("SELECT [value] FROM dbo.config WHERE [key]=@key", ("key", key)) is string json
            ? JsonSerializer.Deserialize<bool>(json) : fallback;
    }

    private static IResult Missing(int code, string resource) =>
        Results.Json(new { code, message = "Unknown " + resource }, statusCode: 404);
}
