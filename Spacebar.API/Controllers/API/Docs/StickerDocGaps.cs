// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for pages/resources/sticker.mdx
// (https://docs.discord.food/resources/sticker, discord-userdoccers master).
//
// RouteHeader inventory and where each route is served:
//   GET    /sticker-packs                          Community/Expressions.cs      (anonymous)
//   GET    /sticker-packs/{sticker_pack.id}         Community/StoreCatalog.cs
//   GET    /stickers/{sticker.id}                   Community/Expressions.cs      (re-mapped here)
//   GET    /stickers/{sticker.id}/guild             Community/Expressions.cs      (re-mapped here)
//   GET    /guilds/{guild.id}/stickers              Community/Expressions.cs      (re-mapped here)
//   GET    /guilds/{guild.id}/stickers/{sticker.id} Community/Expressions.cs      (re-mapped here)
//   POST   /guilds/{guild.id}/stickers              Community/Expressions.cs      (native)
//   PATCH  /guilds/{guild.id}/stickers/{sticker.id} Community/Expressions.cs      (native)
//   DELETE /guilds/{guild.id}/stickers/{sticker.id} Community/Expressions.cs      (native)
//
// The native guild read routes returned the internal user_id column instead of the
// documented partial user object (included only for CREATE_EXPRESSIONS or
// MANAGE_EXPRESSIONS callers), GET /stickers/{id} answered 200 null for an unknown id
// instead of UNKNOWN_STICKER, and Get Sticker Guild returned neither the documented
// sticker fields of the discoverable guild nor the expression-discoverability gate.
// The handlers below re-map those reads with Order = -1 so the documented shape wins
// without touching the shared controllers (concurrent work owns those files).
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;

namespace Spacebar.Server;

public static class StickerDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        Override(app, "GET", "/api/stickers/{sticker_id:long}", GetSticker);
        Override(app, "GET", "/api/stickers/{sticker_id:long}/guild", StickerGuild);
        Override(app, "GET", "/api/guilds/{guild_id:long}/stickers", ListGuildStickers);
        Override(app, "GET", "/api/guilds/{guild_id:long}/stickers/{sticker_id:long}", GetGuildSticker);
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

    // Sticker object (pages/resources/sticker.mdx#sticker-object): id, pack_id?, name,
    // description, tags, type, format_type, available?, guild_id?, user?, sort_value?.
    // version? is gateway-only (Guild Stickers Update), so it never appears here.
    private const string StickerFields = """
        SELECT s.id,s.name,s.description,s.available,s.tags,s.pack_id,s.guild_id,s.user_id,s.type,s.format_type,s.sort_value,
          (SELECT CONVERT(varchar(20),u.id) id,u.username,u.discriminator,u.avatar,u.bot,u.[system],u.banner,u.accent_color,u.public_flags,
                  JSON_QUERY(u.avatar_decoration_data) avatar_decoration_data
           FROM dbo.users u WHERE u.id=s.user_id FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) [user]
        FROM dbo.stickers s
        """;

    private static bool CanReadUploader(GuildAuthority authority) =>
        (authority.Bits & (GuildPerm.CreateExpressions | GuildPerm.Emojis)) != 0;

    private static async Task<List<GuildRow>> ReadStickers(GuildStore store, CancellationToken ct, long? guild = null, long? sticker = null, bool includeUser = false)
    {
        var args = new List<(string, object?)>();
        string filter = "";
        if (guild is long g) { filter += " WHERE s.guild_id=@g"; args.Add(("g", g)); }
        if (sticker is long id) { filter += (filter.Length == 0 ? " WHERE" : " AND") + " s.id=@id"; args.Add(("id", id)); }
        var rows = await store.Rows(StickerFields + filter + " ORDER BY s.sort_value,s.id", args.ToArray());
        foreach (var row in rows)
        {
            row.Remove("user_id");
            // The uploader is only part of the documented object for the guild endpoints,
            // and only when the caller holds CREATE_EXPRESSIONS or MANAGE_EXPRESSIONS.
            if (!includeUser || row.TryGetValue("user", out var user) && user is null) row.Remove("user");
            // pack_id/sort_value belong to standard stickers; null optionals are omitted.
            if (guild != null) { row.Remove("pack_id"); row.Remove("sort_value"); }
            else if (row["pack_id"] is null) row.Remove("pack_id");
            if (row["sort_value"] is null) row.Remove("sort_value");
        }
        return rows;
    }

    // Get Sticker (pages/resources/sticker.mdx#get-sticker): a Sticker object, or
    // UNKNOWN_STICKER when the id does not resolve.
    private static async Task<IResult> GetSticker(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long sticker = GuildInput.Id((string?)http.Request.RouteValues["sticker_id"], "sticker_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var rows = await ReadStickers(new GuildStore(db, null, ct), ct, sticker: sticker);
        return rows.Count == 0 ? Missing(10060, "Sticker") : Results.Json(rows[0]);
    }

    // Get Sticker Guild (pages/resources/sticker.mdx#get-sticker-guild): the discoverable
    // guild that owns the sticker, carrying the sticker fields (footnote 1 of the
    // Discoverable Guild Object). The guild must be discoverable, not auto-removed, and
    // allow guild expression discoverability; otherwise it is UNKNOWN_GUILD.
    private static async Task<IResult> StickerGuild(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long sticker = GuildInput.Id((string?)http.Request.RouteValues["sticker_id"], "sticker_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(db, null, ct);
        var owner = (await store.Rows("SELECT guild_id FROM dbo.stickers WHERE id=@id", ("id", sticker))).SingleOrDefault();
        if (owner is null) return Missing(10060, "Sticker");
        if (owner["guild_id"] is not string guildText) return Missing(10004, "Guild");
        long guild = long.Parse(guildText, CultureInfo.InvariantCulture);
        bool showAll = await Setting(http, store, "guild_discovery_showAllGuilds", false);
        var row = (await store.Rows(DiscoverableGuildFields + """
             WHERE g.id=@g AND g.discovery_excluded=0
               AND (@all=1 OR EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE'))
            """, ("g", guild), ("all", showAll ? 1 : 0))).SingleOrDefault();
        if (row is null || !await ExpressionDiscoverable(store, guild)) return Missing(10004, "Guild");
        // GuildStore leaves primary_category as JSON text (CommunityEndpoints' reader parses it).
        if (row["primary_category"] is string category)
        {
            try { using var document = JsonDocument.Parse(category); row["primary_category"] = document.RootElement.Clone(); }
            catch (JsonException) { row["primary_category"] = null; }
        }
        CommunityEndpoints.CompleteDiscovery(row);
        var stickers = await ReadStickers(store, ct, guild: guild);
        row["stickers"] = stickers.Take(30).ToList();
        row["sticker_count"] = Convert.ToInt32(await store.Scalar("SELECT COUNT(*) FROM dbo.stickers WHERE guild_id=@g", ("g", guild)), CultureInfo.InvariantCulture);
        return Results.Json(row);
    }

    // List Guild Stickers / Get Guild Sticker (pages/resources/sticker.mdx#list-guild-stickers):
    // an array of Sticker objects (or one), including user only for callers with
    // CREATE_EXPRESSIONS or MANAGE_EXPRESSIONS.
    private static async Task<IResult> ListGuildStickers(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long guild = GuildInput.Id((string?)http.Request.RouteValues["guild_id"], "guild_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(db, null, ct);
        // The original route gates with GuildPermission(guild, 0): non-members get 403.
        var authority = await ChannelAccess.GuildAsync(store, user.Value, guild) ?? throw GuildError.Denied();
        return Results.Json(await ReadStickers(store, ct, guild: guild, includeUser: CanReadUploader(authority)));
    }

    private static async Task<IResult> GetGuildSticker(HttpContext http)
    {
        long? user = await Session(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var ct = http.RequestAborted;
        long guild = GuildInput.Id((string?)http.Request.RouteValues["guild_id"], "guild_id");
        long sticker = GuildInput.Id((string?)http.Request.RouteValues["sticker_id"], "sticker_id");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(db, null, ct);
        var authority = await ChannelAccess.GuildAsync(store, user.Value, guild) ?? throw GuildError.Denied();
        var rows = await ReadStickers(store, ct, guild: guild, sticker: sticker, includeUser: CanReadUploader(authority));
        return rows.Count == 0 ? Missing(10060, "Sticker") : Results.Json(rows[0]);
    }

    // Discoverable Guild projection (pages/resources/discovery.mdx#discoverable-guild-object),
    // same columns as Community/Discovery.cs DiscoveryFields.
    private const string DiscoverableGuildFields = """
        SELECT g.id,g.name,g.icon,g.description,g.banner,g.splash,g.discovery_splash,g.features,g.vanity_url_code,
          COALESCE(NULLIF(g.preferred_locale,''),'en') preferred_locale,COALESCE(g.premium_subscription_count,0) premium_subscription_count,
          COALESCE(g.member_count,1) approximate_member_count,COALESCE(g.presence_count,0) approximate_presence_count,
          CAST(0 AS bit) auto_removed,g.primary_category_id,
          CASE WHEN EXISTS(SELECT 1 FROM OPENJSON(g.features) f WHERE f.value=N'DISCOVERABLE') THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END is_published,
          (SELECT c.id,c.name,c.is_primary,c.icon,JSON_QUERY(c.localizations) localizations FROM dbo.categories c WHERE c.id=g.primary_category_id
           FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER) primary_category FROM dbo.guilds g
        """;

    // discovery_metadata.emoji_discoverability_enabled covers custom guild expressions
    // (emoji and stickers) and defaults to true (Guilds/GuildMiscExtra.cs).
    private static async Task<bool> ExpressionDiscoverable(GuildStore store, long guild)
    {
        if (await store.Scalar("SELECT discovery_metadata FROM dbo.guild_misc_profiles WHERE guild_id=@g", ("g", guild)) is not string metadata) return true;
        try
        {
            using var document = JsonDocument.Parse(metadata);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("emoji_discoverability_enabled", out var enabled) &&
                enabled.ValueKind == JsonValueKind.False) return false;
        }
        catch (JsonException) { }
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
