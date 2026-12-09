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
        routes.MapGet("/changelogs/config_{platform}.json", (Func<HttpContext, Task<IResult>>)(ctx => ChangelogConfig(ctx)));
        // changelogs.ts registers /:locale.json. The bare locale stays so an extension-less URL still resolves.
        routes.MapGet("/changelogs/{platform}/{changelogId}/{locale}.json", ChangelogDocument);
        routes.MapGet("/changelogs/{platform}/{changelogId}/{locale}", ChangelogDocument);
        routes.MapGet("/content-assets/{file}", async (HttpContext ctx, string file) => {
            if (!Regex.IsMatch(file, "^[0-9a-f]{32,64}(\\.[a-z0-9]{2,6})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return MediaContent.NotFound(ctx);
            return await UpstreamAsset(ctx, store, $"content-assets/{file}", $"{DiscordCdn(ctx)}/assets/content/{file}", file);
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
        byte[]? body = null;
        if (ExternalRequestPolicy.Load(ctx).DiscordBadDomains)
        {
            lock (BadDomainCache) if (BadDomainCache.TryGetValue(file, out var entry) && entry.Expires > DateTime.UtcNow) body = entry.Body;
            if (body == null)
            {
                await BadDomainLock.WaitAsync(ctx.RequestAborted);
                try
                {
                    lock (BadDomainCache) if (BadDomainCache.TryGetValue(file, out var entry) && entry.Expires > DateTime.UtcNow) body = entry.Body;
                    body ??= await FetchUpstreamBytes($"{DiscordCdn(ctx)}/bad-domains/{file}", ctx.RequestAborted);
                    if (body != null) lock (BadDomainCache) BadDomainCache[file] = (body, DateTime.UtcNow.Add(BadDomainTtl));
                }
                finally { BadDomainLock.Release(); }
            }
        }
        ctx.Response.Headers.CacheControl = "public, max-age=3600";
        return Results.Bytes(body ?? Encoding.UTF8.GetBytes(known.Fallback), known.Type);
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
    var remote = await FetchUpstreamBytes($"{DiscordCdn(ctx)}/detectables/{file}", ct);
    if (remote == null) return null;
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
            data = await FetchUpstreamBytes(url, ctx.RequestAborted);
            if (data == null) return MediaContent.NotFound(ctx);
            // A failed cache write is not fatal: the asset is still served, just not cached (upstream behaviour).
            try { await store.Write(path, data, ctx.RequestAborted); } catch (Exception e) when (e is IOException or HttpRequestException) { }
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
    private static readonly HttpClient Http = new(new SocketsHttpHandler {
        AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = TimeSpan.FromSeconds(15) };

    private static async Task<byte[]?> FetchUpstreamBytes(string url, CancellationToken ct)
    {
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > 10 * 1024 * 1024) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await MediaStore.ReadBounded(stream, 10 * 1024 * 1024, ct);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or TaskCanceledException) { return null; }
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

    private static int[]? ParseHex(string? value)
    {
        string hex = (value ?? "").TrimStart('#');
        string full = hex.Length is 3 or 4 ? string.Concat(hex[..3].Select(c => "" + c + c)) : hex[..Math.Min(6, hex.Length)];
        if (!Regex.IsMatch(full, "^[0-9a-f]{6}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return null;
        return new[] { Convert.ToInt32(full.Substring(0, 2), 16), Convert.ToInt32(full.Substring(2, 2), 16), Convert.ToInt32(full.Substring(4, 2), 16) };
    }

    // Same maths as chroma-js, which the client uses: relative luminance; luminance(x) bisects towards black or
    // white in RGB until within 1e-7 (or 20 steps).
    private static double Channel(double x) { double c = x / 255; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
    private static double Luminance(int[] rgb) => 0.2126 * Channel(rgb[0]) + 0.7152 * Channel(rgb[1]) + 0.0722 * Channel(rgb[2]);

    private static int[] WithLuminance(int[] rgb, double target)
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

    private static string ToHex(int[] rgb) => "#" + string.Concat(rgb.Select(v => Math.Clamp((int)Math.Round((double)v), 0, 255).ToString("x2", CultureInfo.InvariantCulture)));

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
