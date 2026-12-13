// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/cdn/routes/{bad-domains,changelogs,content-assets,detectables,
// krisp_browser_models,media_channel,assets/collectibles}.ts and src/cdn/util/{upstream,responseSafety,middlewares}.ts.
// Static assets the instance does not ship are read from storage first and otherwise fetched from Discord's CDN
// once (when the externalRequests policy allows it), written back through MediaStore so object-storage backends
// cache them too, and served from there afterwards.
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SkiaSharp;

namespace Spacebar.Server;

public static class CdnAssetRoutes
{
    /// <summary>Maps the asset routes against the application root (the CDN group under /cdn is mapped by MediaEndpoints).</summary>
    public static void MapCdnAssets(this WebApplication app) => Map(app.MapGroup("").AddEndpointFilter(MediaEndpoints.ErrorResult), new MediaStore(app.Configuration, app.Environment.ContentRootPath));

    /// <summary>Called from <see cref="MediaEndpoints.MapMedia(WebApplication)"/> for both the root and the /cdn prefix.</summary>
    internal static void Map(RouteGroupBuilder routes, MediaStore store)
    {
        // Handlers taking only HttpContext must be typed as route handlers (not RequestDelegate) so the IResult is written.
        routes.MapGet("/cdn-cache", (HttpContext ctx) => Results.Json(new { cachedBytes = CdnImageVariants.CacheBytesUsed, entries = CdnImageVariants.CacheEntryCount }));
        routes.MapPost("/cdn-cache/clear", (HttpContext ctx) => { CdnImageVariants.ClearCache(); return Results.Json(new { cachedBytes = CdnImageVariants.CacheBytesUsed, entries = CdnImageVariants.CacheEntryCount }); });
        routes.MapPost("/cdn-cache/seed", (HttpContext ctx) => {
            int count = int.TryParse(ctx.Request.Query["count"], out var c) ? c : 0;
            int size = int.TryParse(ctx.Request.Query["size"], out var s) ? s : 0;
            CdnImageVariants.SeedCache(count, size);
            return Results.Json(new { cachedBytes = CdnImageVariants.CacheBytesUsed, entries = CdnImageVariants.CacheEntryCount });
        });
        routes.MapGet("/bad-domains/{file}", (Func<HttpContext, Task<IResult>>)BadDomains);
        // The client addresses the CDN through the API origin as well (/api/bad-domains, /api/changelogs).
        routes.MapGet("/api/bad-domains/{file}", (Func<HttpContext, Task<IResult>>)BadDomains);
        routes.MapGet("/bad-hash-delta", (Func<HttpContext, Task<IResult>>)BadHashDelta);
        routes.MapGet("/changelogs/config_{platform}.json", (Func<HttpContext, Task<IResult>>)(ctx => ChangelogConfig(ctx)));
        routes.MapGet("/api/changelogs/config_{platform}.json", (Func<HttpContext, Task<IResult>>)(ctx => ChangelogConfig(ctx)));
        // changelogs.ts registers /:locale.json. The bare locale stays so an extension-less URL still resolves.
        routes.MapGet("/changelogs/{platform}/{changelogId}/{locale}.json", ChangelogDocument);
        routes.MapGet("/api/changelogs/{platform}/{changelogId}/{locale}.json", ChangelogDocument);
        routes.MapGet("/changelogs/{platform}/{changelogId}/{locale}", ChangelogDocument);
        async Task<IResult> ContentAsset(HttpContext ctx, string file)
        {
            if (!Regex.IsMatch(file, "^[0-9a-f]{32,64}(\\.[a-z0-9]{2,6})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return MediaContent.NotFound(ctx);
            return await UpstreamAsset(ctx, store, $"content-assets/{file}", $"{DiscordCdn(ctx)}/assets/content/{file}", file);
        }
        routes.MapGet("/content-assets/{file}", ContentAsset);
        // The canonical Discord CDN path (cdn.discordapp.com/assets/content/<file>): clients address content
        // assets there, so this host must answer it too (same storage key, so the cache is shared).
        routes.MapGet("/assets/content/{file}", ContentAsset);
        // Client bundle assets (icons, fonts, sounds) addressed at the origin. The instance does
        // not ship them: proxy Discord's CDN once and cache, like the content assets above.
        routes.MapGet("/assets/{file}", async (HttpContext ctx, string file) =>
        {
            if (!Regex.IsMatch(file, "^[0-9a-f]{16,64}\\.[a-z0-9]{2,6}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return MediaContent.NotFound(ctx);
            // Webapp assets (emoji art, icons) are addressed on the origin, not the CDN host.
            return await UpstreamAsset(ctx, store, $"client-assets/{file}", $"{DiscordWebapp(ctx)}/assets/{file}", file);
        });
        routes.MapGet("/detectables/games-v1.json", (Func<HttpContext, Task<IResult>>)(ctx => Detectables(ctx, "games-v1.json")));
        routes.MapGet("/detectables/non-games-v1.json", (Func<HttpContext, Task<IResult>>)(ctx => Detectables(ctx, "non-games-v1.json")));
        routes.MapGet("/krisp_browser_models/{version}/{file}", async (HttpContext ctx, string version, string file) => {
            if (!Regex.IsMatch(version, "^v[\\w.-]{1,32}$", RegexOptions.CultureInvariant) || !Regex.IsMatch(file, "^[\\w-]{1,64}\\.kw$", RegexOptions.CultureInvariant)) return MediaContent.NotFound(ctx);
            return await UpstreamAsset(ctx, store, $"krisp_browser_models/{version}/{file}", $"{DiscordCdn(ctx)}/assets/krisp_browser_models/{version}/{file}", file);
        });
        routes.MapGet("/media_channel/{file}", async (HttpContext ctx, string file) => {
            if (!Regex.IsMatch(file, "^[a-z0-9_]{1,64}\\.(?:mp4|webm|png|webp|gif|jpg)$", RegexOptions.CultureInvariant)) return MediaContent.NotFound(ctx);
            return await UpstreamAsset(ctx, store, $"media_channel/{file}", $"{DiscordCdn(ctx)}/assets/media_channel/{file}", file);
        });
        routes.MapGet("/assets/collectibles/{**path}", async (HttpContext ctx, string path) => {
            // Nameplate art. Admin-panel nameplates come from the store's own uploads; everything else from upstream.
            var segments = path.Split('/');
            if (segments.Length is < 2 or > 5 || !segments.All(x => Regex.IsMatch(x, "^[a-z0-9_.-]{1,64}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && !Regex.IsMatch(x, "^\\.+$", RegexOptions.CultureInvariant))) return MediaContent.NotFound(ctx);
            var custom = Regex.Match(path, "^nameplates/custom/(\\d{1,20})/([a-z.]+)$", RegexOptions.CultureInvariant);
            if (custom.Success)
            {
                string? slot = custom.Groups[2].Value switch { "static.png" => "static", "asset.webm" => "video", _ => null };
                var file = slot == null ? null : await store.OpenAsync($"collectibles-shop/{custom.Groups[1].Value}/{slot}", false, ctx.RequestAborted);
                if (file == null) return MediaContent.NotFound(ctx);
                return await ServeStored(ctx, file, custom.Groups[2].Value);
            }
            return await UpstreamAsset(ctx, store, $"collectibles-assets-upstream/{path}", $"{DiscordCdn(ctx)}/assets/collectibles/{path}", path);
        });
        // Clan badge previews for the admin panel. The templates are a generated client cache
        // (scripts/clan-badges.js writes assets/cache/clan-badges.json); without them upstream lists nothing and 404s.
        routes.MapGet("/clan-badges/preview", (HttpContext ctx) => {
            ctx.Response.Headers.CacheControl = "no-cache";
            return Results.Json(ClanBadgeTemplates.List(ctx.RequestServices.GetRequiredService<IWebHostEnvironment>().ContentRootPath));
        });
        routes.MapGet("/clan-badges/preview/{badge}", (HttpContext ctx, string badge) => {
            ctx.Response.Headers.CacheControl = "public, max-age=300";
            int size = Math.Clamp(double.TryParse(ctx.Request.Query["size"], NumberStyles.Float, CultureInfo.InvariantCulture, out var requested) ? (int)requested : 64, 8, 512);
            string? svg = ClanBadgeTemplates.Render(ctx.RequestServices.GetRequiredService<IWebHostEnvironment>().ContentRootPath, badge, Colour(ctx.Request.Query["primary"].ToString(), ""), Colour(ctx.Request.Query["secondary"].ToString(), ""), size);
            return svg == null ? MediaContent.NotFound(ctx) : Results.Text(svg, "image/svg+xml");
        });
    }

    /// <summary>
    /// rigel-server src/routes/media.rs aliases: /media serves the same assets as /cdn. The handlers come from
    /// <see cref="MediaEndpoints.MapImageRead(RouteGroupBuilder, MediaStore, string, string, bool, bool, bool)"/>,
    /// so the response, headers and caching are identical to the CDN routes.
    /// </summary>
    internal static void MapMedia(RouteGroupBuilder media, MediaStore store)
    {
        foreach (var category in new[] { "avatars", "banners", "icons", "role-icons", "splashes" })
            MediaEndpoints.MapImageRead(media, store, "/" + category + "/{id}", category, flat: false, hashOnly: true);
        foreach (var category in new[] { "emojis", "stickers" })
            MediaEndpoints.MapImageRead(media, store, "/" + category + "/{id}", category, flat: true);
        foreach (var kind in new[] { "avatars", "banners" })
            MediaEndpoints.MapImageRead(media, store, "/guilds/{guild}/users/{id}/" + kind, kind, flat: false, guild: true, hashOnly: true);
        // There is no embed-splash object store: the guild embed splash is served from the splash objects.
        MediaEndpoints.MapImageRead(media, store, "/embed-splashes/{id}", "splashes", flat: false, hashOnly: true);
    }

    // discord-oss src/cdn/routes/clan-badges.ts GET /:guild_id/:hash: the guild's stored badge profile
    // renders the server-tag badge. The hash must be the profile's badge hash; an unknown extension is SVG,
    // png/webp/jpg/jpeg rasterise (jpg/jpeg answer image/png, exactly like upstream's RASTER_FORMATS map).
    internal static async Task<IResult> RenderClanBadge(HttpContext ctx, long guildId, string hash)
    {
        string stem = hash.Split('.')[0];
        int size = Math.Clamp(double.TryParse(ctx.Request.Query["size"], NumberStyles.Float, CultureInfo.InvariantCulture, out var requested) ? (int)requested : 64, 8, 512);
        int? badge = null;
        string? primary = null, secondary = null, badgeHash = null;
        bool guildExists = false;
        await using (var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ctx.RequestAborted))
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT g.id,p.badge,p.badge_color_primary,p.badge_color_secondary,
                       JSON_VALUE(p.discovery_metadata,'$._badge_hash')
                FROM dbo.guilds g LEFT JOIN dbo.guild_misc_profiles p ON p.guild_id=g.id WHERE g.id=@g
                """;
            cmd.Parameters.AddWithValue("@g", guildId);
            await using var reader = await cmd.ExecuteReaderAsync(ctx.RequestAborted);
            if (await reader.ReadAsync(ctx.RequestAborted))
            {
                guildExists = true;
                badge = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                primary = reader.IsDBNull(2) ? null : reader.GetString(2);
                secondary = reader.IsDBNull(3) ? null : reader.GetString(3);
                badgeHash = reader.IsDBNull(4) ? null : reader.GetString(4);
            }
        }
        if (!guildExists || string.IsNullOrEmpty(badgeHash) || badgeHash != stem) return MediaContent.NotFound(ctx);
        string rawPrimary = primary ?? "", rawSecondary = secondary ?? "";
        string primaryColor = Colour(primary, "#5865f2"), secondaryColor = Colour(secondary, "#ffffff");
        string root = ctx.RequestServices.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        string badgeId = (badge ?? 0).ToString(CultureInfo.InvariantCulture);
        string svg = ClanBadgeTemplates.Render(root, badgeId, rawPrimary, rawSecondary, size)
            ?? $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 16 16\" width=\"64\" height=\"64\" shape-rendering=\"crispEdges\"><path fill=\"{primaryColor}\" d=\"M3 2h10v1h1v10h-1v1H3v-1H2V3h1z\"/><path fill=\"{secondaryColor}\" d=\"M6 5h4v1h1v4h-1v1H6v-1H5V6h1z\"/></svg>";
        ctx.Response.Headers.CacheControl = MediaContent.CacheControl;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        string extension = hash.Contains('.') ? hash.Split('.')[1].ToLowerInvariant() : "";
        if (extension is not ("png" or "webp" or "jpg" or "jpeg")) return Results.Text(svg, "image/svg+xml");
        byte[] raster = ClanBadgeRaster.Render(ClanBadgeTemplates.Template(root, badgeId), size, primaryColor, secondaryColor, extension == "webp");
        return Results.Bytes(raster, extension == "webp" ? "image/webp" : "image/png");
    }

    // Upstream color(): a value is used only when it is a #rrggbb-style hex, otherwise the fallback.
    private static string Colour(string? value, string fallback) => value != null && Regex.IsMatch(value, "^#[0-9a-f]{3,8}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ? value : fallback;

    // ---- bad-domains -------------------------------------------------------------

    private static readonly Dictionary<string, (string Type, string Fallback)> BadDomainFiles = new(StringComparer.Ordinal) {
        ["current_revision.txt"] = ("text/plain", "0"), ["updated_hashes.json"] = ("application/json", "[]"), ["hashes.json"] = ("application/json", "[]") };
    private static readonly TimeSpan BadDomainTtl = TimeSpan.FromHours(1);
    private static readonly Dictionary<string, (byte[] Body, DateTime Expires)> BadDomainCache = new();
    private static readonly SemaphoreSlim BadDomainLock = new(1, 1);

    private static async Task<IResult> BadDomains(HttpContext ctx)
    {
        string file = ctx.Request.RouteValues["file"]?.ToString() ?? "";
        if (!BadDomainFiles.TryGetValue(file, out var known)) return MediaContent.NotFound(ctx);
        var body = await BadDomainBody(ctx, file);
        ctx.Response.Headers.CacheControl = "public, max-age=3600";
        return Results.Bytes(body ?? Encoding.UTF8.GetBytes(known.Fallback), known.Type);
    }

    // The upstream body for a bad-domains file (1h cache), or null when external requests are off or the fetch failed.
    private static async Task<byte[]?> BadDomainBody(HttpContext ctx, string file)
    {
        if (!ExternalRequestPolicy.Load(ctx).DiscordBadDomains) return null;
        lock (BadDomainCache) if (BadDomainCache.TryGetValue(file, out var entry) && entry.Expires > DateTime.UtcNow) return entry.Body;
        await BadDomainLock.WaitAsync(ctx.RequestAborted);
        try
        {
            lock (BadDomainCache) if (BadDomainCache.TryGetValue(file, out var hit) && hit.Expires > DateTime.UtcNow) return hit.Body;
            var fetched = await FetchUpstreamBytes($"{DiscordCdn(ctx)}/bad-domains/{file}", ctx.RequestAborted, "bad-domains/" + file);
            if (fetched.Length == 0) return null;
            lock (BadDomainCache) BadDomainCache[file] = (fetched, DateTime.UtcNow.Add(BadDomainTtl));
            return fetched;
        }
        finally { BadDomainLock.Release(); }
    }

    // GET /bad-hash-delta?revision=<r>&targetRevision=<t>: real discord.com web shape, verified live -
    // 200 {"ADDED":[...],"REMOVED":[...]} for a known pair, 500 text for missing/unknown revisions.
    // The CDN app has no such route (discord-oss bad-domains.ts serves only the three files above).
    // Clients treat any delta failure as "fetch the whole list" (updated_hashes.json), so an unknown
    // pair is a 404 no-store here; the instance's own served revision answers the empty delta.
    private static async Task<IResult> BadHashDelta(HttpContext ctx)
    {
        if (!long.TryParse(ctx.Request.Query["revision"], NumberStyles.None, CultureInfo.InvariantCulture, out long revision)
            || !long.TryParse(ctx.Request.Query["targetRevision"], NumberStyles.None, CultureInfo.InvariantCulture, out long targetRevision))
        {
            // The web client also calls the route bare; an empty delta is a valid answer.
            if (!ctx.Request.Query.ContainsKey("revision") && !ctx.Request.Query.ContainsKey("targetRevision"))
                return Results.Bytes(Encoding.UTF8.GetBytes("{\"ADDED\":[],\"REMOVED\":[]}"), "application/json");
            return Results.Text("Missing revision parameter in URL", "text/plain;charset=UTF-8", statusCode: 500);
        }
        var served = await BadDomainBody(ctx, "current_revision.txt");
        long servedRevision = served != null && long.TryParse(Encoding.UTF8.GetString(served).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long parsed) ? parsed : 0;
        if (revision == targetRevision && targetRevision == servedRevision)
        {
            ctx.Response.Headers.CacheControl = "public, max-age=3600";
            return Results.Bytes(Encoding.UTF8.GetBytes("{\"ADDED\":[],\"REMOVED\":[]}"), "application/json");
        }
        string configured = ctx.RequestServices.GetRequiredService<IConfiguration>()["Spacebar:Cdn:UpstreamBaseUrl"]?.TrimEnd('/') ?? "";
        string url = $"{(configured.Length > 0 ? configured : "https://discord.com")}/bad-hash-delta?revision={revision}&targetRevision={targetRevision}";
        if (await ExternalRequestPolicy.AllowsUpstreamAsync(ctx, url))
        {
            var delta = await FetchUpstreamBytes(url, ctx.RequestAborted, $"bad-hash-delta-{revision}-{targetRevision}");
            if (delta.Length > 0)
            {
                ctx.Response.Headers.CacheControl = "public, max-age=3600";
                return Results.Bytes(delta, "application/json");
            }
        }
        return MediaContent.NotFound(ctx);
    }



    // ---- changelogs --------------------------------------------------------------

    private static readonly Regex Locale = new("^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})?$", RegexOptions.CultureInvariant);

    private static async Task<IResult> ChangelogConfig(HttpContext ctx)
    {
        var config = new Dictionary<string, object>();
        // dbo.changelogs belongs to the admin changelog module; without it nothing is published, so the config is empty.
        foreach (var row in await PublishedChangelogs(ctx))
            config[row.Id] = new { min_version = config.Count + 1, show_on_startup = row.Show };
        ctx.Response.Headers.CacheControl = "public, max-age=60";
        return Results.Json(config);
    }

    private static async Task<IResult> ChangelogDocument(HttpContext ctx, string changelogId, string locale)
    {
        if (!Regex.IsMatch(changelogId, "^\\d{1,20}$", RegexOptions.CultureInvariant) || !Locale.IsMatch(locale)) return Results.NotFound();
        var row = await OneChangelog(ctx, changelogId);
        if (row == null) return Results.NotFound();
        string? video = string.IsNullOrEmpty(row.Video) ? null : row.Video;
        string? image = video == null && !string.IsNullOrEmpty(row.Image) ? SiteImageUrl(ctx, row.Image) : null;
        ctx.Response.Headers.CacheControl = "public, max-age=60";
        return Results.Json(new {
            date = row.Date, locale, content = NormalizeMarkdown(row.Body.Replace("{instance}", ctx.RequestServices.GetRequiredService<InstanceSettings>().Name)),
            asset = video ?? image ?? "", asset_type = video != null ? 0 : 1 });
    }

    private sealed record ChangelogRow(string Id, bool Show, string Date, string Body, string? Image, string? Video);

    // dbo.changelogs is created by a later migration; a fresh database has no such table, and both
    // routes answer as if nothing were published (the raw reader swallowed error 208 the same way).
    private static async Task<List<ChangelogRow>> PublishedChangelogs(HttpContext ctx)
    {
        try
        {
            await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ctx.RequestAborted);
            await using var ef = EfMediaReads.Bound(db);
            return (await EfMediaReads.PublishedChangelogs(ef, ctx.RequestAborted, DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))
                .Select(c => new ChangelogRow(c.Id, c.Show, "", "", null, null)).ToList();
        }
        catch (SqlException e) when (e.Number is 208 or 207 || e.Class >= 20) { return []; }
    }

    private static async Task<ChangelogRow?> OneChangelog(HttpContext ctx, string changelogId)
    {
        if (!long.TryParse(changelogId, NumberStyles.None, CultureInfo.InvariantCulture, out long id)) return null;
        try
        {
            await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ctx.RequestAborted);
            await using var ef = EfMediaReads.Bound(db);
            var row = await EfMediaReads.Changelog(ef, ctx.RequestAborted, id, DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            return row == null ? null : new ChangelogRow(row.Value.Id, false, row.Value.Date, row.Value.Body, row.Value.Image, row.Value.Video);
        }
        catch (SqlException e) when (e.Number is 208 or 207 || e.Class >= 20) { return null; }
    }

    // Column order: id, show_on_startup, [date, body, image, youtube_video_id].
    private static async Task<List<ChangelogRow>> ChangelogRows(HttpContext ctx, string sql, params (string Key, object? Value)[] args)
    {
        var result = new List<ChangelogRow>();
        try
        {
            await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ctx.RequestAborted);
            await using var cmd = MediaAttachments.Command(db, sql, null, args);
            await using var reader = await cmd.ExecuteReaderAsync(ctx.RequestAborted);
            while (await reader.ReadAsync(ctx.RequestAborted))
                result.Add(new(reader.GetInt64(0).ToString(), reader.GetBoolean(1), reader.FieldCount > 2 ? reader.GetString(2) : "", reader.FieldCount > 3 ? reader.GetString(3) : "",
                    reader.FieldCount > 4 && !reader.IsDBNull(4) ? reader.GetString(4) : null, reader.FieldCount > 5 && !reader.IsDBNull(5) ? reader.GetString(5) : null));
        }
        catch (SqlException e) when (e.Number is 208 or 207 || e.Class >= 20) { /* table or column absent: nothing is published */ }
        return result;
    }

    private static string SiteImageUrl(HttpContext ctx, string file) => ctx.RequestServices.GetRequiredService<InstanceSettings>().Cdn.TrimEnd('/') + "/site-images/" + file;

    // Upstream normalizeChangelogMarkdown: a blank line between blocks; fenced code is kept verbatim.
    internal static string NormalizeMarkdown(string body)
    {
        string? Previous(List<string> lines) => lines.Count > 0 ? lines[^1] : null;
        bool Blank(string? line) => string.IsNullOrWhiteSpace(line);
        bool Heading(string? line) => line != null && Regex.IsMatch(line, "^ {0,3}#{1,6}\\s", RegexOptions.CultureInvariant);
        bool Item(string? line) => line != null && Regex.IsMatch(line, "^ {0,3}(?:[*+-]|\\d{1,9}[.)])\\s", RegexOptions.CultureInvariant);
        bool Fence(string? line) => line != null && Regex.IsMatch(line, "^ {0,3}(?:```|~~~)", RegexOptions.CultureInvariant);
        bool Indented(string? line) => line != null && Regex.IsMatch(line, "^\\s+\\S", RegexOptions.CultureInvariant);
        var lines = new List<string>();
        bool fenced = false, inList = false;
        foreach (var line in body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (fenced)
            {
                lines.Add(line);
                if (Fence(line)) { fenced = false; lines.Add(""); }
                continue;
            }
            var previous = Previous(lines);
            if (Blank(line)) { inList = false; lines.Add(""); continue; }
            bool heading = Heading(line), item = Item(line), continuesList = inList && (item || Indented(line));
            bool separate = Fence(line) || heading || Heading(previous) || (item && !inList) || (inList && !continuesList);
            if (separate && !Blank(previous)) lines.Add("");
            if (Fence(line)) { fenced = true; inList = false; }
            else inList = continuesList || item;
            lines.Add(line);
        }
        var text = string.Join("\n", lines);
        while (text.Contains("\n\n\n", StringComparison.Ordinal)) text = text.Replace("\n\n\n", "\n\n", StringComparison.Ordinal);
        return text.Trim() + "\n\n";
    }

    // discord-oss src/cdn/routes/detectables.ts -> minimalDetectables (e9d908f3): the minimal catalogs
// are Discord's own list (redirects refused, bounded read), cached at upstream's 6h TTL and for one
// minute after a failed or blocked fetch, and the games catalog merges this instance's custom games
// ahead of the remote rows. Nothing is fetched while externalRequests:discordGames is off, exactly
// like upstream's fetchMinimalCatalog gate; upstream's cache-control is 300s.
private static readonly TimeSpan DetectablesTtl = TimeSpan.FromHours(6);
private static readonly Dictionary<string, (byte[] Body, DateTimeOffset Expires)> DetectableCache = new(StringComparer.Ordinal);
private static readonly Lock DetectableGate = new();

private static async Task<IResult> Detectables(HttpContext ctx, string file)
{
    ctx.Response.Headers.CacheControl = "public, max-age=300";
    lock (DetectableGate)
        if (DetectableCache.TryGetValue(file, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return Results.Bytes(cached.Body, "application/json");
    return Results.Bytes(await MinimalCatalogAsync(ctx, file, ctx.RequestAborted), "application/json");
}

private static async Task<byte[]> MinimalCatalogAsync(HttpContext ctx, string file, CancellationToken ct)
{
    // Upstream's minimalDetectable: keep id/name and the array fields only when they carry values.
    var policy = ExternalRequestPolicy.Load(ctx);
    JsonElement? fetched = policy.DiscordGames ? await FetchMinimalListAsync(ctx, file, ct) : null;
    bool remote = fetched is JsonElement;
    var items = remote ? MinimalCatalog(fetched!.Value) : new List<Dictionary<string, object?>>();
    if (remote && file.StartsWith("games-", StringComparison.Ordinal)) items = await MergeCustomGames(ctx, items, ct);
    var body = JsonSerializer.SerializeToUtf8Bytes(items);
    lock (DetectableGate) DetectableCache[file] = (body, DateTimeOffset.UtcNow.Add(remote ? DetectablesTtl : TimeSpan.FromMinutes(1)));
    return body;
}

private static async Task<JsonElement?> FetchMinimalListAsync(HttpContext ctx, string file, CancellationToken ct)
{
    var remote = await FetchUpstreamBytes($"{DiscordCdn(ctx)}/detectables/{file}", ct, "detectables/" + file);
    if (remote.Length == 0) return null;
    try
    {
        var list = JsonSerializer.Deserialize<JsonElement>(remote);
        if (list.ValueKind != JsonValueKind.Array ||
            list.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.Object ||
                !x.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                !x.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)) return null;
        return list;
    }
    catch (JsonException) { return null; }
}

private static List<Dictionary<string, object?>> MinimalCatalog(JsonElement list) =>
    list.EnumerateArray().Select(MinimalDetectable).ToList();

private static Dictionary<string, object?> MinimalDetectable(JsonElement item)
{
    var mapped = new Dictionary<string, object?> { ["id"] = item.GetProperty("id").GetString()!, ["name"] = item.GetProperty("name").GetString()! };
    foreach (var key in new[] { "aliases", "executables", "third_party_skus" })
        if (item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0)
            mapped[key] = value; // upstream passes the raw array through when it has entries
    return mapped;
}

// upstream minimalDetectables("games"): custom games (dbo.custom_games, when the table exists) list
// first and Discord rows whose id a custom game already owns are dropped.
private static async Task<List<Dictionary<string, object?>>> MergeCustomGames(HttpContext ctx, List<Dictionary<string, object?>> remote, CancellationToken ct)
{
    await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
    await using (var probe = AccountSql.Command(db, "SELECT OBJECT_ID(N'dbo.custom_games', N'U')"))
        if (await probe.ExecuteScalarAsync(ct) == null) return remote;
    var local = new List<Dictionary<string, object?>>();
    List<(long Id, string Name, string Aliases)> games;
    await using (var ef = EfMediaReads.Bound(db))
        games = await EfMediaReads.CustomGames(ef, ct);
    foreach (var game in games)
    {
        var mapped = new Dictionary<string, object?> { ["id"] = game.Id.ToString(CultureInfo.InvariantCulture), ["name"] = game.Name };
        if (JsonSerializer.Deserialize<JsonElement>(game.Aliases) is { ValueKind: JsonValueKind.Array } aliases && aliases.GetArrayLength() > 0)
            mapped["aliases"] = aliases;
        local.Add(mapped);
    }
    var known = local.Select(x => x["id"] as string).OfType<string>().ToHashSet(StringComparer.Ordinal);
    return [.. local, .. remote.Where(x => x["id"] is string id && !known.Contains(id))];
}

    // ---- shared asset helpers ----------------------------------------------------

    /// <summary>
    /// The base of Discord's CDN for upstream asset fetches. Production uses the real host; an operator (or a
    /// contract) can point <c>Spacebar:Cdn:UpstreamBaseUrl</c> at a local stub so the fetch/cache path is testable.
    /// </summary>
    internal static string DiscordCdn(HttpContext ctx) =>
        (ctx.RequestServices.GetRequiredService<IConfiguration>()["Spacebar:Cdn:UpstreamBaseUrl"] ?? "https://cdn.discordapp.com").TrimEnd('/');

    /// <summary>Discord's webapp origin for bundle assets (the client addresses /assets there).</summary>
    internal static string DiscordWebapp(HttpContext ctx) =>
        (ctx.RequestServices.GetRequiredService<IConfiguration>()["Spacebar:Webapp:UpstreamBaseUrl"] ?? "https://discord.com").TrimEnd('/');

    private static readonly Dictionary<string, string> ExtensionTypes = new(StringComparer.OrdinalIgnoreCase) {
        ["svg"] = "image/svg+xml", ["json"] = "application/json", ["lottie"] = "application/json", ["riv"] = "application/octet-stream",
        ["webm"] = "video/webm", ["mp4"] = "video/mp4", ["mp3"] = "audio/mpeg", ["ogg"] = "audio/ogg" };

    // Upstream sendAsset: sniff the bytes, else the extension, else SVG detection, else octet-stream.
    internal static string AssetMime(byte[] data, string name)
    {
        string detected = MediaContent.Detect(data).Mime;
        if (detected != "application/octet-stream") return MediaContent.SafeMime(detected);
        if (ExtensionTypes.TryGetValue(name.Split('.').Last().ToLowerInvariant(), out var byExtension)) return byExtension;
        return Encoding.UTF8.GetString(data, 0, Math.Min(256, data.Length)).Contains("<svg") ? "image/svg+xml" : "application/octet-stream";
    }

    /// <summary>Reads <paramref name="path"/> from storage, otherwise fetches it (when policy allows) and stores it for next time.</summary>
    internal static async Task<IResult> UpstreamAsset(HttpContext ctx, MediaStore store, string path, string url, string name)
    {
        var file = await store.OpenAsync(path, false, ctx.RequestAborted);
        byte[]? data = null;
        if (file != null) { data = await MediaStore.ReadBounded(file, int.MaxValue, ctx.RequestAborted); await file.DisposeAsync(); }
        if (data == null)
        {
            if (!await ExternalRequestPolicy.AllowsUpstreamAsync(ctx, url)) return MediaContent.NotFound(ctx);
            data = await FetchUpstreamBytes(url, ctx.RequestAborted, path);
            if (data.Length == 0) return MediaContent.NotFound(ctx);
            // A failed cache write is not fatal: the asset is still served, just not cached (upstream behaviour).
            try { await store.Write(path, data, ctx.RequestAborted); } catch (Exception e) when (e is IOException or HttpRequestException or UnauthorizedAccessException) { }
        }
        return ServeStored(ctx, data, name);
    }

    private static async Task<IResult> ServeStored(HttpContext ctx, Stream file, string name)
    {
        var data = await MediaStore.ReadBounded(file, int.MaxValue, ctx.RequestAborted);
        await file.DisposeAsync();
        return ServeStored(ctx, data, name);
    }

    private static IResult ServeStored(HttpContext ctx, byte[] data, string name)
    {
        ctx.Response.Headers.CacheControl = MediaContent.CacheControl;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers.ContentSecurityPolicy = MediaContent.CdnContentSecurityPolicy;
        return Results.Bytes(data, AssetMime(data, name));
    }

    // Upstream fetchUpstreamAsset: Discord's CDN is contacted directly (no redirects), bounded to 10 MiB.
    private static readonly HttpClient Http = CreateUpstreamClient();

    private static HttpClient CreateUpstreamClient()
    {
        var client = new HttpClient(new SocketsHttpHandler {
            AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) })
        { Timeout = TimeSpan.FromSeconds(15) };
        // discord.com resolves to this instance through the hosts file; the terminator only forwards to real
        // Discord for this user agent, so every server-side asset fetch must send it.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 ZircordPatcher");
        return client;
    }

    // Upstream keeps one in-flight fetch per storage path and a 30s negative cache (bounded to 1024) so a
    // burst of misses cannot stampede Discord's CDN. A success clears the negative entry; a failure keeps it.
    private static readonly ConcurrentDictionary<string, Task<byte[]>> FetchInflight = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> FetchUnavailable = new(StringComparer.Ordinal);
    private static readonly TimeSpan FetchUnavailableTtl = TimeSpan.FromSeconds(30);
    private const int FetchUnavailableMax = 1024;

    private static readonly object FetchGate = new();

    private static Task<byte[]> FetchUpstreamBytes(string url, CancellationToken ct, string? key = null)
    {
        string cacheKey = key ?? url;
        // Atomic check-then-register: in-flight work wins over the negative entry the same fetch just wrote,
        // so concurrent callers join it instead of seeing the 30s miss marker.
        lock (FetchGate)
        {
            if (FetchInflight.TryGetValue(cacheKey, out var pending)) return pending;
            if (FetchUnavailable.TryGetValue(cacheKey, out var unavailableUntil) && unavailableUntil > DateTimeOffset.UtcNow) return Task.FromResult(Array.Empty<byte>());
            var task = FetchUpstreamOnce(url, cacheKey, ct);
            FetchInflight[cacheKey] = task;
            return task;
        }
    }

    private static async Task<byte[]> FetchUpstreamOnce(string url, string cacheKey, CancellationToken ct)
    {
        if (FetchUnavailable.Count >= FetchUnavailableMax) FetchUnavailable.TryRemove(FetchUnavailable.Keys.First(), out _);
        FetchUnavailable[cacheKey] = DateTimeOffset.UtcNow.Add(FetchUnavailableTtl);
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 10 * 1024 * 1024) return Array.Empty<byte>();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var bytes = await MediaStore.ReadBounded(stream, 10 * 1024 * 1024, ct);
            FetchUnavailable.TryRemove(cacheKey, out _);
            return bytes;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or TaskCanceledException) { return Array.Empty<byte>(); }
        finally { lock (FetchGate) FetchInflight.TryRemove(cacheKey, out _); }
    }
}

/// <summary>
/// externalRequests policy (src/util/config/types/ExternalRequestConfiguration.ts). Defaults match upstream:
/// Discord decoration, asset, client and bad-domain requests are on; third-party requests are off.
/// Values are read from configuration and cached briefly: Spacebar:externalRequests:&lt;flag&gt;.
/// </summary>
internal sealed class ExternalRequestPolicy
{
    private const string Section = "Spacebar:externalRequests:";
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<string, (ExternalRequestPolicy Value, DateTime Expires)> Cache = new();
    private static readonly object Gate = new();

    private ExternalRequestPolicy(IConfiguration config)
    {
        bool Flag(string key, bool fallback) => config.GetValue(Section + key, fallback);
        DiscordDecorations = Flag("discordDecorations", true);
        DiscordAssetFallback = Flag("discordAssetFallback", true);
        DiscordClientAssets = Flag("discordClientAssets", true);
        DiscordGames = Flag("discordGames", true);
        DiscordTemplates = Flag("discordTemplates", true);
        DiscordStickerPacks = Flag("discordStickerPacks", true);
        DiscordBadDomains = Flag("discordBadDomains", true);
        ThirdParty = Flag("thirdParty", false);
    }

    internal bool DiscordDecorations { get; }
    internal bool DiscordAssetFallback { get; }
    internal bool DiscordClientAssets { get; }
    internal bool DiscordGames { get; }
    internal bool DiscordTemplates { get; }
    internal bool DiscordStickerPacks { get; }
    internal bool DiscordBadDomains { get; }
    internal bool ThirdParty { get; }

    internal static ExternalRequestPolicy Load(HttpContext ctx)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        lock (Gate)
        {
            if (Cache.TryGetValue("", out var hit) && hit.Expires > DateTime.UtcNow) return hit.Value;
            var policy = new ExternalRequestPolicy(config);
            Cache[""] = (policy, DateTime.UtcNow.Add(Ttl));
            return policy;
        }
    }

    // Upstream allowsCdnUpstream: HTTPS on 443 only, no credentials or encoded slashes; Discord's CDN is
    // classified by asset type, any other host needs third-party requests enabled.
    internal bool AllowsCdnUpstream(string raw, bool? thirdParty = null)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || url.Scheme != "https" || url.UserInfo.Length > 0 || url.Port != 443 ||
            Regex.IsMatch(url.AbsolutePath, "%2f|%5c", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        if (url.Host is "discord.com" or "www.discord.com")
            return url.AbsolutePath.StartsWith("/assets/", StringComparison.Ordinal) ? DiscordClientAssets : DiscordAssetFallback;
        if (url.Host != "cdn.discordapp.com") return thirdParty ?? ThirdParty;
        string path = url.AbsolutePath;
        if (Regex.IsMatch(path, "^/stickers/\\d+\\.(?:png|json|gif)$", RegexOptions.CultureInvariant)) return DiscordStickerPacks;
        bool decoration = new[] { "/avatar-decoration-presets/", "/assets/collectibles/", "/assets/profile_effects/", "/media/v1/collectibles-shop/" }
            .Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length);
        return decoration ? DiscordDecorations : DiscordAssetFallback;
    }

    // IConfiguration wins when the key is set. Otherwise dbo.config externalRequests_thirdParty, written by PATCH /api/admin/connections.
    internal static async Task<bool> ThirdPartyAsync(HttpContext ctx)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var configured = config["Spacebar:externalRequests:thirdParty"];
        if (configured is not null)
        {
            if (bool.TryParse(configured, out var flag)) return flag;
            if (int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return number != 0;
            return false;
        }
        try
        {
            await using var db = await ctx.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ctx.RequestAborted);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT [value] FROM dbo.config WHERE [key]=N'externalRequests_thirdParty' AND [value] IS NOT NULL";
            if (await cmd.ExecuteScalarAsync(ctx.RequestAborted) is not string json) return false;
            using var document = JsonDocument.Parse(json);
            var value = document.RootElement;
            if (value.ValueKind == JsonValueKind.True) return true;
            if (value.ValueKind == JsonValueKind.False) return false;
            return value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var stored) && stored;
        }
        catch (Exception e) when (e is SqlException or JsonException) { return false; }
    }

    internal static async Task<bool> AllowsUpstreamAsync(HttpContext ctx, string raw)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        // An operator-configured upstream base is trusted: it is server configuration, never a client URL.
        if (config["Spacebar:Cdn:UpstreamBaseUrl"] is { Length: > 0 } configured &&
            raw.StartsWith(configured.TrimEnd('/') + "/", StringComparison.Ordinal)) return true;
        var policy = Load(ctx);
        if (config["Spacebar:externalRequests:thirdParty"] is not null)
            return policy.AllowsCdnUpstream(raw);
        return policy.AllowsCdnUpstream(raw, await ThirdPartyAsync(ctx));
    }
}

/// <summary>
/// Server tag badges, ported from discord-oss src/cdn/util/clanBadges.ts. The templates are a cache that
/// <c>scripts/clan-badges.js</c> extracts from the downloaded web client into <c>assets/cache/clan-badges.json</c>;
/// when it is absent (the default) nothing is listed and nothing renders, exactly as upstream behaves.
/// </summary>
internal static class ClanBadgeTemplates
{
    private static readonly object Gate = new();
    private static Dictionary<string, (string Name, System.Text.Json.JsonElement Svg)>? templates;
    private static DateTime loadedFrom;

    internal static JsonElement? Template(string root, string badge) => Load(root) is { } loaded && loaded.TryGetValue(badge, out var entry) ? entry.Svg : null;

    private static (string Name, int First, int Last)[] Packs => [("Pets", 21, 25), ("Flex", 26, 30), ("Plants", 31, 35), ("Creepy Crawlies", 36, 40)];

    private static Dictionary<string, (string Name, System.Text.Json.JsonElement Svg)>? Load(string root)
    {
        string path = Path.Combine(root, "assets", "cache", "clan-badges.json");
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(path); } catch (IOException) { return null; } catch (UnauthorizedAccessException) { return null; }
        lock (Gate)
        {
            // Re-read when the generator rewrites the file, without a restart.
            if (templates != null && loadedFrom == stamp) return templates;
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                var parsed = new Dictionary<string, (string, System.Text.Json.JsonElement)>(StringComparer.Ordinal);
                foreach (var entry in document.RootElement.GetProperty("badges").EnumerateObject())
                    if (entry.Value.TryGetProperty("name", out var name) && entry.Value.TryGetProperty("svg", out var svg)) parsed[entry.Name] = (name.GetString() ?? "", svg.Clone());
                templates = parsed;
                loadedFrom = stamp;
                return templates;
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or UnauthorizedAccessException or KeyNotFoundException) { return null; }
        }
    }

    internal static object[] List(string root) => Load(root) is not { } loaded ? Array.Empty<object>() :
        loaded.Select(pair => (Id: long.Parse(pair.Key, CultureInfo.InvariantCulture), pair.Value.Name)).OrderBy(x => x.Id)
            .Select(x => (object)new { id = x.Id, name = x.Name, pack = Pack(x.Id) }).ToArray();

    private static string Pack(long id)
    {
        foreach (var (name, first, last) in Packs) if (id >= first && id <= last) return name;
        return "Discord";
    }

    internal static int[]? ParseHex(string? value)
    {
        string hex = (value ?? "").TrimStart('#');
        string full = hex.Length is 3 or 4 ? string.Concat(hex[..3].Select(c => "" + c + c)) : hex[..Math.Min(6, hex.Length)];
        if (!Regex.IsMatch(full, "^[0-9a-f]{6}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return null;
        return new[] { Convert.ToInt32(full.Substring(0, 2), 16), Convert.ToInt32(full.Substring(2, 2), 16), Convert.ToInt32(full.Substring(4, 2), 16) };
    }

    // Same maths as chroma-js, which the client uses: relative luminance; luminance(x) bisects towards black or
    // white in RGB until within 1e-7 (or 20 steps).
    private static double Channel(double x) { double c = x / 255; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
    internal static double Luminance(int[] rgb) => 0.2126 * Channel(rgb[0]) + 0.7152 * Channel(rgb[1]) + 0.0722 * Channel(rgb[2]);

    internal static int[] WithLuminance(int[] rgb, double target)
    {
        if (target <= 0) return [0, 0, 0];
        if (target >= 1) return [255, 255, 255];
        int iterations = 20;
        int[] Bisect(int[] low, int[] high)
        {
            var mid = low.Zip(high, (a, b) => a + (b - a) * 0.5).ToArray();
            double lum = Luminance(mid.Select(v => (int)v).ToArray());
            if (Math.Abs(target - lum) < 1e-7 || iterations-- <= 0) return mid.Select(v => (int)v).ToArray();
            return lum > target ? Bisect(low, mid.Select(v => (int)v).ToArray()) : Bisect(mid.Select(v => (int)v).ToArray(), high);
        }
        return Luminance(rgb) > target ? Bisect([0, 0, 0], rgb) : Bisect(rgb, [255, 255, 255]);
    }

    internal static string ToHex(int[] rgb) => "#" + string.Concat(rgb.Select(v => Math.Clamp((int)Math.Round((double)v), 0, 255).ToString("x2", CultureInfo.InvariantCulture)));

    private static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace("\"", "&quot;");

    /// <summary>Draws a badge as standalone SVG, or null when the templates are absent or the badge is unknown.</summary>
    internal static string? Render(string root, string badge, string? primary, string? secondary, int size)
    {
        var loaded = Load(root);
        if (loaded == null || !loaded.TryGetValue(badge, out var template)) return null;
        int[]? primaryRgb = string.IsNullOrEmpty(primary) ? null : ParseHex(primary), secondaryRgb = string.IsNullOrEmpty(secondary) ? null : ParseHex(secondary);
        string Shade(System.Text.Json.JsonElement shade)
        {
            var tint = shade.GetProperty("ch").GetString() == "P" ? primaryRgb : secondaryRgb;
            return tint == null ? shade.GetProperty("def").GetString() ?? "" : ToHex(WithLuminance(tint, shade.GetProperty("c0").GetDouble() + shade.GetProperty("c1").GetDouble() * Luminance(tint)));
        }
        string Draw(System.Text.Json.JsonElement node, bool rootNode)
        {
            if (node.ValueKind == System.Text.Json.JsonValueKind.String) return Escape(node.GetString() ?? "");
            var attributes = new List<(string Name, string Value)>();
            if (node.TryGetProperty("a", out var attrs) && attrs.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var attribute in attrs.EnumerateObject())
                {
                    if (attribute.Value.ValueKind == System.Text.Json.JsonValueKind.Object) attributes.Add((attribute.Name, Shade(attribute.Value)));
                    else if (attribute.Value.ValueKind is System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number)
                        attributes.Add((attribute.Name, attribute.Value.ValueKind == System.Text.Json.JsonValueKind.String ? attribute.Value.GetString() ?? "" : attribute.Value.GetRawText()));
                }
            if (rootNode) { attributes.Insert(0, ("width", size.ToString(CultureInfo.InvariantCulture))); attributes.Insert(1, ("height", size.ToString(CultureInfo.InvariantCulture))); }
            // Upstream ATTRIBUTE_NAMES: the camelCase template keys become their hyphenated SVG names.
            static string Name(string key) => key switch { "clipPath" => "clip-path", "clipRule" => "clip-rule", "fillRule" => "fill-rule", "stopColor" => "stop-color", _ => key };
            string rendered = string.Join(" ", attributes.Select(a => $"{Name(a.Name)}=\"{Escape(a.Value)}\""));
            string tag = node.GetProperty("t").GetString() ?? "";
            string children = node.TryGetProperty("c", out var kids) && kids.ValueKind == System.Text.Json.JsonValueKind.Array ? string.Concat(kids.EnumerateArray().Select(kid => Draw(kid, false))) : "";
            return $"<{tag}{(rendered.Length > 0 ? " " + rendered : "")}>{children}</{tag}>";
        }
        return Draw(template.Svg, true);
    }
}


/// <summary>
/// Best-effort SVG-to-raster renderer for clan badges. The templates are SVG node trees; SkiaSharp has no
/// SVG parser, so the common drawing elements are walked directly (path data goes through Skia's own SVG
/// path parser). Gradients and clip paths are not resolved; a node that cannot be drawn falls back to the
/// same two-shape placeholder the SVG route uses.
/// </summary>
internal static class ClanBadgeRaster
{
    private static readonly Regex TransformFunction = new("([a-zA-Z]+)\\s*\\(([^)]*)\\)", RegexOptions.CultureInvariant);

    internal static byte[] Render(JsonElement? svg, int size, string primary, string secondary, bool webp)
    {
        int pixels = Math.Max(size, 64);
        using var bitmap = new SKBitmap(pixels, pixels, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            bool drawn = false;
            if (svg is JsonElement root)
            {
                try { drawn = DrawRoot(canvas, root, pixels, primary, secondary); }
                catch (Exception e) when (e is not OutOfMemoryException) { drawn = false; }
            }
            if (!drawn) Fallback(canvas, pixels, primary, secondary);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(webp ? SKEncodedImageFormat.Webp : SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static bool DrawRoot(SKCanvas canvas, JsonElement root, int pixels, string primary, string secondary)
    {
        var view = ViewBox(root);
        float scale = pixels / Math.Max(1f, Math.Max(view.Width, view.Height));
        canvas.Save();
        canvas.Translate(-view.Left, -view.Top);
        canvas.Scale(scale);
        bool drawn = DrawNode(canvas, root, primary, secondary, null, null);
        canvas.Restore();
        return drawn;
    }

    private static SKRect ViewBox(JsonElement root)
    {
        if (Attribute(root, "viewBox", null, null, null) is { Length: > 0 } raw)
        {
            var parts = raw.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 4 && parts.All(x => float.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
                return SKRect.Create(float.Parse(parts[0], CultureInfo.InvariantCulture), float.Parse(parts[1], CultureInfo.InvariantCulture),
                    float.Parse(parts[2], CultureInfo.InvariantCulture), float.Parse(parts[3], CultureInfo.InvariantCulture));
        }
        return SKRect.Create(0, 0, 16, 16);
    }

    private static bool DrawNode(SKCanvas canvas, JsonElement node, string primary, string secondary, string? inheritedFill, string? inheritedStroke)
    {
        if (node.ValueKind != JsonValueKind.Object) return false;
        string tag = node.TryGetProperty("t", out var t) ? t.GetString() ?? "" : "";
        string? fill = Attribute(node, "fill", primary, secondary, inheritedFill);
        string? stroke = Attribute(node, "stroke", primary, secondary, inheritedStroke);
        bool drew = false;
        canvas.Save();
        if (Attribute(node, "transform", primary, secondary, null) is { Length: > 0 } transform) ApplyTransform(canvas, transform);
        using var fillPaint = Paint(fill, SKPaintStyle.Fill);
        using var strokePaint = Paint(stroke, SKPaintStyle.Stroke);
        strokePaint.StrokeWidth = Number(node, "stroke-width", 1);
        switch (tag)
        {
            case "rect":
            {
                var rect = SKRect.Create(Number(node, "x", 0), Number(node, "y", 0), Number(node, "width", 0), Number(node, "height", 0));
                float radius = Number(node, "rx", Number(node, "ry", 0));
                if (rect.Width > 0 && rect.Height > 0)
                {
                    if (radius > 0) { using var rounded = new SKRoundRect(rect, radius); Draw(canvas, rounded, fill, stroke, fillPaint, strokePaint); }
                    else Draw(canvas, rect, fill, stroke, fillPaint, strokePaint);
                    drew = true;
                }
                break;
            }
            case "circle":
            {
                float cx = Number(node, "cx", 0), cy = Number(node, "cy", 0), r = Number(node, "r", 0);
                if (r > 0) { if (fill != null) canvas.DrawCircle(cx, cy, r, fillPaint); if (stroke != null) canvas.DrawCircle(cx, cy, r, strokePaint); drew = true; }
                break;
            }
            case "ellipse":
            {
                var oval = SKRect.Create(Number(node, "cx", 0) - Number(node, "rx", 0), Number(node, "cy", 0) - Number(node, "ry", 0), Number(node, "rx", 0) * 2, Number(node, "ry", 0) * 2);
                if (oval.Width > 0 && oval.Height > 0) { if (fill != null) canvas.DrawOval(oval, fillPaint); if (stroke != null) canvas.DrawOval(oval, strokePaint); drew = true; }
                break;
            }
            case "path":
            {
                if (Attribute(node, "d", primary, secondary, null) is { Length: > 0 } data && SKPath.ParseSvgPathData(data) is { } path)
                {
                    using (path)
                    {
                        if (fill != null) canvas.DrawPath(path, fillPaint);
                        if (stroke != null) canvas.DrawPath(path, strokePaint);
                    }
                    drew = true;
                }
                break;
            }
            case "polygon":
            case "polyline":
            {
                if (Attribute(node, "points", primary, secondary, null) is { Length: > 0 } points && Points(points, tag == "polygon") is { } path)
                {
                    using (path)
                    {
                        if (fill != null) canvas.DrawPath(path, fillPaint);
                        if (stroke != null) canvas.DrawPath(path, strokePaint);
                    }
                    drew = true;
                }
                break;
            }
            case "line":
            {
                if (stroke != null) { canvas.DrawLine(Number(node, "x1", 0), Number(node, "y1", 0), Number(node, "x2", 0), Number(node, "y2", 0), strokePaint); drew = true; }
                break;
            }
        }
        if (node.TryGetProperty("c", out var children) && children.ValueKind == JsonValueKind.Array)
            foreach (var child in children.EnumerateArray())
                drew |= DrawNode(canvas, child, primary, secondary, fill ?? inheritedFill, stroke ?? inheritedStroke);
        canvas.Restore();
        return drew;
    }

    private static void Draw(SKCanvas canvas, SKRect rect, string? fill, string? stroke, SKPaint fillPaint, SKPaint strokePaint)
    {
        if (fill != null) canvas.DrawRect(rect, fillPaint);
        if (stroke != null) canvas.DrawRect(rect, strokePaint);
    }

    private static void Draw(SKCanvas canvas, SKRoundRect rect, string? fill, string? stroke, SKPaint fillPaint, SKPaint strokePaint)
    {
        if (fill != null) canvas.DrawRoundRect(rect, fillPaint);
        if (stroke != null) canvas.DrawRoundRect(rect, strokePaint);
    }

    private static SKPath? Points(string points, bool close)
    {
        var numbers = points.Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => float.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : float.NaN).ToArray();
        if (numbers.Length < 4 || numbers.Any(float.IsNaN)) return null;
        var path = new SKPath();
        path.MoveTo(numbers[0], numbers[1]);
        for (int i = 2; i + 1 < numbers.Length; i += 2) path.LineTo(numbers[i], numbers[i + 1]);
        if (close) path.Close();
        return path;
    }

    private static SKPaint Paint(string? spec, SKPaintStyle style)
    {
        var paint = new SKPaint { IsAntialias = true, Style = style };
        if (spec == null || spec == "none" || spec.StartsWith("url(", StringComparison.Ordinal)) paint.Color = SKColors.Gray;
        else if (Color(spec) is SKColor color) paint.Color = color;
        else paint.Color = SKColors.Black;
        return paint;
    }

    private static SKColor? Color(string value)
    {
        string hex = value.TrimStart('#');
        if (hex.Length is 3 or 4) hex = string.Concat(hex[..3].Select(c => "" + c + c));
        if (hex.Length < 6) return null;
        return int.TryParse(hex[..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)
            ? new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : null;
    }

    private static float Number(JsonElement node, string name, float fallback) =>
        float.TryParse(Attribute(node, name, null, null, null), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static string? Attribute(JsonElement node, string name, string? primary, string? secondary, string? fallback)
    {
        if (!node.TryGetProperty("a", out var attributes) || attributes.ValueKind != JsonValueKind.Object || !attributes.TryGetProperty(name, out var value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.Object => Shade(value, primary, secondary),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => fallback,
        };
    }

    private static string Shade(JsonElement shade, string? primary, string? secondary)
    {
        string channel = shade.TryGetProperty("ch", out var ch) ? ch.GetString() ?? "P" : "P";
        var tint = ClanBadgeTemplates.ParseHex(channel == "P" ? primary : secondary);
        if (tint == null) return shade.TryGetProperty("def", out var def) ? def.GetString() ?? "" : "";
        double target = (shade.TryGetProperty("c0", out var c0) ? c0.GetDouble() : 0) + (shade.TryGetProperty("c1", out var c1) ? c1.GetDouble() : 0) * ClanBadgeTemplates.Luminance(tint);
        return ClanBadgeTemplates.ToHex(ClanBadgeTemplates.WithLuminance(tint, target));
    }

    private static void ApplyTransform(SKCanvas canvas, string value)
    {
        foreach (Match match in TransformFunction.Matches(value))
        {
            var args = match.Groups[2].Value.Split(new[] { ' ', ',', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => float.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
            SKMatrix matrix = match.Groups[1].Value switch
            {
                "translate" => SKMatrix.CreateTranslation(args.ElementAtOrDefault(0), args.ElementAtOrDefault(1)),
                "scale" => SKMatrix.CreateScale(args.ElementAtOrDefault(0), args.Length > 1 ? args[1] : args.ElementAtOrDefault(0)),
                "rotate" when args.Length >= 3 => SKMatrix.CreateRotationDegrees(args[0], args[1], args[2]),
                "rotate" => SKMatrix.CreateRotationDegrees(args.ElementAtOrDefault(0)),
                "matrix" when args.Length >= 6 => new SKMatrix { ScaleX = args[0], SkewX = args[2], TransX = args[4], SkewY = args[1], ScaleY = args[3], TransY = args[5], Persp2 = 1 },
                _ => SKMatrix.Identity,
            };
            canvas.Concat(ref matrix);
        }
    }

    // The same two-shape placeholder the SVG route answers when no template is available.
    private static void Fallback(SKCanvas canvas, int pixels, string primary, string secondary)
    {
        canvas.Save();
        canvas.Scale(pixels / 16f);
        using var outer = SKPath.ParseSvgPathData("M3 2h10v1h1v10h-1v1H3v-1H2V3h1z");
        using var inner = SKPath.ParseSvgPathData("M6 5h4v1h1v4h-1v1H6v-1H5V6h1z");
        using var primaryPaint = new SKPaint { IsAntialias = false, Color = Color(primary) ?? new SKColor(0x58, 0x65, 0xf2) };
        using var secondaryPaint = new SKPaint { IsAntialias = false, Color = Color(secondary) ?? SKColors.White };
        if (outer != null) canvas.DrawPath(outer, primaryPaint);
        if (inner != null) canvas.DrawPath(inner, secondaryPaint);
        canvas.Restore();
    }
}
