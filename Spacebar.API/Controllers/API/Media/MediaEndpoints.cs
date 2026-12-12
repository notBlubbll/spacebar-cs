// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from spacebarchat/server fb69198a src/cdn/routes and extra/admin-api/Spacebar.Cdn/Controllers.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class MediaEndpoints
{
    private static readonly string[] Images = ["avatars", "icons", "app-icons", "app-assets", "banners", "channel-icons", "team-icons", "role-icons", "splashes", "discover-splashes", "discovery-splashes", "emojis", "stickers"];
    private static readonly string[] Avatars = ["4a8562cf00887030c416d3ec2d46385a", "9b0bb198936784c45c72833cc426cc55", "22341bdb500c7b63a93bbce957d1601e", "d9977836b82058bf2f74eebd50edc095", "9d6ddb4e4d899a533a8cc617011351c9", "7213ab6677377974697dfdfbaf5f6a6f"];
    private static readonly string[] Groups = ["3b70bb66089c60f8be5e214bf8574c9d", "9581acd31832465bdeaa5385b0e919a3", "a8a4727cf2dc2939bd3c657fad4463fa", "2e46fe14586f8e95471c0917f56726b5", "fac7e78de9753d4a37083bba74c1d9ef", "4ab900144b0865430dc9be825c838faa", "1276374a404452756f3c9cc2601508a5", "904bf9f1b61f53ef4a3b7a893afeabe3"];
    internal static readonly string[] ReadMethods = ["GET", "HEAD"];

    public static void MapMedia(this WebApplication app)
    {
        AttachmentFilesSweepWorkerRegistration.Register(app);
        ImageFilesSweepWorkerRegistration.Register(app);
        CloudUploadsSweepWorkerRegistration.Register(app);
        var store = new MediaStore(app.Configuration, app.Environment.ContentRootPath);
        app.Lifetime.ApplicationStopped.Register(store.Shutdown);
        var uploads = new SemaphoreSlim(Math.Clamp(app.Configuration.GetValue("Spacebar:Cdn:ConcurrentUploads", 4), 1, 32));
        foreach (var prefix in new[] { "", "/cdn" })
        {
            var routes = app.MapGroup(prefix).AddEndpointFilter(ErrorResult);
            routes.AddEndpointFilter(async (call, next) => {
                string method = call.HttpContext.Request.Method;
                if (method is not ("POST" or "PUT")) return await next(call);
                if (!uploads.Wait(0)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
                try { return await next(call); }
                finally { uploads.Release(); }
            });
            // CDN `backend` query param (reference.mdx): only b1/b2 are valid. Anything else answers the
            // CDN's "no longer available" 404, whatever the signature says.
            routes.AddEndpointFilter(async (call, next) => {
                if (call.HttpContext.Request.Query.TryGetValue("backend", out var backend) && (backend.Count != 1 || backend[0] is not ("b1" or "b2")))
                {
                    call.HttpContext.Response.Headers.CacheControl = MediaContent.NotFoundCacheControl;
                    return Results.Text("This content is no longer available.", statusCode: StatusCodes.Status404NotFound);
                }
                return await next(call);
            });
            routes.MapGet("/ping", () => Results.Text("pong"));
            foreach (var category in Images)
            {
                bool flat = category is "emojis" or "stickers";
                MapImage(routes, store, $"/{category}/{{id}}", category, flat);
            }
            foreach (var kind in new[] { "avatars", "banners" })
                MapImage(routes, store, "/guilds/{guild}/users/{id}/" + kind, kind, false, guild: true);
            // There is no embed-splash object store: the guild embed splash is served from the splash objects.
            MapImageRead(routes, store, "/embed-splashes/{id}", "splashes", flat: false, hashOnly: true);
            routes.MapMethods("/badge-icons/{id}", ReadMethods, async (HttpContext ctx, string id) => {
                // badge-icons.ts: void-badge art from the public assets folder comes before the id pattern.
                if (BadgeArt.Void(ctx, id) is { } voidArt) return ServeArt(ctx, voidArt.Data, voidArt.Mime);
                if (!Regex.IsMatch(id, "^[A-Za-z0-9_-]+\\.png$", RegexOptions.CultureInvariant)) return MediaContent.NotFound(ctx);
                // Nitro tier art is a content-asset; upstream answers a 302 to it (setCacheControl is route-level).
                if (BadgeArt.Nitro(ctx, id) is { } nitroArt)
                {
                    ctx.Response.Headers.CacheControl = MediaContent.CacheControl;
                    return Results.Redirect((await CdnPolicy.Load(ctx)).Endpoint(ctx) + "/content-assets/" + nitroArt, permanent: false);
                }
                var stored = await store.OpenAsync($"badge-icons/{id}", false, ctx.RequestAborted);
                if (stored != null) return await MediaContent.Serve(ctx, stored);
                // Bundled badge art ships under assets/badge-icons; only then does a 32-hex id go upstream.
                if (BadgeArt.Bundled(ctx, id) is { } bundled) return ServeArt(ctx, bundled.Data, bundled.Mime);
                if (!Regex.IsMatch(id, "^[0-9a-f]{32}\\.png$", RegexOptions.CultureInvariant)) return MediaContent.NotFound(ctx);
                return await CdnAssetRoutes.UpstreamAsset(ctx, store, $"badge-icons-upstream/{id}", CdnAssetRoutes.DiscordCdn(ctx) + "/badge-icons/" + id, id);
            });
            // Custom instance badges: clients always request <icon>.png whatever the real format (upstream badge-icons POST).
            routes.MapPost("/badge-icons", (Func<HttpContext, Task<IResult>>)(ctx => SaveBadge(ctx, store)));
            routes.MapMethods("/avatar-decoration-presets/{id}", ReadMethods, async (HttpContext ctx, string id, SpacebarDatabase database) => {
                var file = await store.OpenAsync($"avatar-decoration-presets/{id}",false,ctx.RequestAborted);
                if (file == null)
                {
                    await using var db = await database.OpenAsync(ctx.RequestAborted);
                    await using var ef = EfMediaReads.Bound(db);
                    if (await EfMediaReads.PublicDecoration(ef, ctx.RequestAborted, id) is long sku) file = await store.OpenAsync($"collectibles-shop/{sku}/animated",false,ctx.RequestAborted) ?? await store.OpenAsync($"collectibles-shop/{sku}/static",false,ctx.RequestAborted);
                }
                return await MediaContent.Serve(ctx,file);
            });
            foreach (var kind in new[] { "static", "animated" })
            {
                var route = "/media/v1/collectibles-shop/{id}/" + kind;
                routes.MapMethods(route, ReadMethods, async (HttpContext ctx, string id) => await CollectibleKind(ctx, store, id, kind));
                routes.MapPost(route, (HttpContext ctx, string id) => SaveImage(ctx, store, $"collectibles-shop/{id}/{kind}", false, "collectible", kind));
            }
            // Any other art slot under a SKU (nameplate videos, frame layers, admin-panel uploads): upstream /*path.
            routes.MapMethods("/media/v1/collectibles-shop/{**path}", ReadMethods, async (HttpContext ctx, string path) => await CollectibleAsset(ctx, store, path));
            routes.MapPost("/media/v1/collectibles-shop/{**path}", (HttpContext ctx, string path) => SaveCollectibleAsset(ctx, store, path));
            routes.MapDelete("/media/v1/collectibles-shop/{**path}", async (HttpContext ctx, string path) => {
                if (!(await CdnPolicy.Load(ctx)).Internal(ctx.Request)) return Results.StatusCode(403);
                if (!ValidAssetPath(path)) return Results.BadRequest(new { message = "Invalid asset path" });
                await store.DeleteAsync("collectibles-shop/" + path, ctx.RequestAborted);
                return Results.Json(new { success = true });
            });
            foreach (var (path, hashes) in new[] { ("avatars", Avatars), ("group-avatars", Groups) })
                routes.MapMethods($"/embed/{path}/{{id}}", ReadMethods, (HttpContext ctx, string id) => {
                    // embed.ts: split the id at "." and accept any digit string below the table
                    // length ("01" is avatar 1, not a 404).
                    var index = Original(id);
                    var stream = int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out int slot) && slot >= 0 && slot < hashes.Length
                        ? typeof(MediaEndpoints).Assembly.GetManifestResourceStream("Spacebar.Media." + hashes[slot] + ".png") : null;
                    return MediaContent.Serve(ctx, stream);
                });
            MediaAttachments.MapCdn(routes, store);
            CdnAssetRoutes.Map(routes, store);
            CdnCatalogRoutes.Map(routes, store);
        }
        // rigel-server src/routes/media.rs serves the same assets under /media/*; the owning files
        // register thin read aliases so both prefixes answer identically.
        var media = app.MapGroup("/media").AddEndpointFilter(ErrorResult);
        MediaAttachments.MapMedia(media, store);
        CdnAssetRoutes.MapMedia(media, store);
        MediaAttachments.MapApi(app.MapGroup("/api").AddEndpointFilter(ErrorResult), store);
        AttachmentIndex.Map(app);
        // Cloud upload reservations/refresh/global delete (topics/cloud-uploads.mdx).
        CloudUploads.Map(app);
        StageVoice.Map(app);
        VoiceEndpoint.Map(app);
    }

    // Upstream validAssetPath: at most four segments, each [a-z0-9_-]{1,64}; no dots, slashes or separators.
    private static bool ValidAssetPath(string path) => path.Split('/') is { Length: > 0 and <= 4 } segments &&
        segments.All(x => x.Length is > 0 and <= 64 && x.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    // GET /{id}/{kind}: the requested slot, then the other slot, then the upstream Discord object (the
    // /*path wildcard below has always fallen back on upstream; the two-segment route must behave the same).
    private static async Task<IResult> CollectibleKind(HttpContext ctx, MediaStore store, string id, string kind)
    {
        var file = await store.OpenAsync($"collectibles-shop/{id}/{kind}", false, ctx.RequestAborted)
            ?? await store.OpenAsync($"collectibles-shop/{id}/{(kind == "static" ? "animated" : "static")}", false, ctx.RequestAborted);
        if (file != null) return await MediaContent.Serve(ctx, file);
        if (!ValidAssetPath($"{id}/{kind}")) return MediaContent.NotFound(ctx);
        return await CdnAssetRoutes.UpstreamAsset(ctx, store, $"collectibles-shop-upstream/{id}/{kind}", $"{CdnAssetRoutes.DiscordCdn(ctx)}/media/v1/collectibles-shop/{id}/{kind}", $"{id}/{kind}");
    }

    // GET /*path: storage first, otherwise the upstream Discord art cache (upstream sendUpstream).
    private static async Task<IResult> CollectibleAsset(HttpContext ctx, MediaStore store, string path)
    {
        if (!ValidAssetPath(path)) return MediaContent.NotFound(ctx);
        var file = await store.OpenAsync("collectibles-shop/" + path, false, ctx.RequestAborted);
        if (file != null) return await ServeAssetBytes(ctx, file, path);
        return await CdnAssetRoutes.UpstreamAsset(ctx, store, "collectibles-shop-upstream/" + path, CdnAssetRoutes.DiscordCdn(ctx) + "/media/v1/collectibles-shop/" + path, path);
    }

    private static async Task<IResult> ServeAssetBytes(HttpContext ctx, Stream file, string name)
    {
        var data = await MediaStore.ReadBounded(file, int.MaxValue, ctx.RequestAborted);
        await file.DisposeAsync();
        ctx.Response.Headers.CacheControl = MediaContent.CacheControl;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers.ContentSecurityPolicy = MediaContent.CdnContentSecurityPolicy;
        // Upstream sends the sniffed type directly here (not the "safe" subset), defaulting to octet-stream.
        string mime = MediaContent.Detect(data).Mime;
        return Results.Bytes(data, mime == "application/octet-stream" ? CdnAssetRoutes.AssetMime(data, name) : mime);
    }

    // POST /*path (the admin panel's store uploads): at least two segments, any art slot, image or video types.
    private static async Task<IResult> SaveCollectibleAsset(HttpContext ctx, MediaStore store, string path)
    {
        if (!ValidAssetPath(path) || path.Split('/').Length < 2) return Results.BadRequest(new { message = "Invalid asset path" });
        var policy = await CdnPolicy.Load(ctx);
        if (!policy.Internal(ctx.Request)) return Results.StatusCode(403);
        var (_, data) = await MediaStore.Multipart(ctx.Request, policy.Max, ctx.RequestAborted);
        var info = MediaContent.Detect(data);
        if (!info.Mime.StartsWith("image/", StringComparison.Ordinal) && info.Mime is not ("video/webm" or "video/mp4")) return Results.BadRequest(new { message = "Invalid file type" });
        await store.Write("collectibles-shop/" + path, data, ctx.RequestAborted);
        return Results.Json(new { id = path, hash = Convert.ToHexStringLower(MD5.HashData(data)), content_type = info.Mime, size = data.Length });
    }

    private static async Task<IResult> SaveBadge(HttpContext ctx, MediaStore store)
    {
        var policy = await CdnPolicy.Load(ctx);
        if (!policy.Internal(ctx.Request)) return Results.StatusCode(403);
        var (_, data) = await MediaStore.Multipart(ctx.Request, policy.Max, ctx.RequestAborted);
        var info = MediaContent.Detect(data);
        if (info.Mime is not ("image/png" or "image/jpeg" or "image/webp" or "image/avif" or "image/gif")) return Results.BadRequest(new { message = "Invalid file type" });
        string hash = Convert.ToHexStringLower(MD5.HashData(data));
        await store.Write("badge-icons/" + hash + ".png", data, ctx.RequestAborted);
        return Results.Json(new { id = hash, content_type = info.Mime, size = data.Length, url = policy.Endpoint(ctx) + ctx.Request.PathBase + "/badge-icons/" + hash + ".png" });
    }

    internal static async ValueTask<object?> ErrorResult(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try { return await next(ctx); }
        catch (BadHttpRequestException e) { return Results.Json(new { message = e.Message, code = e.StatusCode }, statusCode: e.StatusCode); }
    }

    private static string Original(string value)
    {
        if (!MediaStore.Safe(value)) throw new BadHttpRequestException("Invalid media identifier.");
        return value.Split('.')[0];
    }

    private static void MapImage(RouteGroupBuilder routes, MediaStore store, string route, string category, bool flat, bool guild = false)
    {
        var (read, readHash) = ImageReaders(store, category, flat, guild);
        routes.MapPost(route, (Func<HttpContext,Task<IResult>>)(ctx => SaveImage(ctx, store, ImageKey(ctx, category, guild), !flat, category)));
        routes.MapMethods(route, ReadMethods, read);
        if (!flat) routes.MapMethods(route + "/{hash}", ReadMethods, readHash);
        // Upstream avatars.ts also serves /:user_id/archived/:avatar_id/:hash from the same objects.
        if (category == "avatars" && !guild) routes.MapMethods(route + "/archived/{avatarId}/{hash}", ReadMethods, async (HttpContext ctx, string avatarId, string hash) => await Avatar(ctx, store, hash));
        routes.MapDelete(flat ? route : route + "/{hash}", async (HttpContext ctx) => {
            if (!(await CdnPolicy.Load(ctx)).Internal(ctx.Request)) return Results.StatusCode(403);
            await store.DeleteAsync(flat ? ImageKey(ctx, category, guild) : ImageObjectKey(ctx, category, guild, (string)ctx.Request.RouteValues["hash"]!),ctx.RequestAborted);
            return Results.Ok(new { success = true });
        });
    }

    /// <summary>
    /// Registers the read side of one image family only. Used by the /media aliases in
    /// <see cref="CdnAssetRoutes.MapMedia(RouteGroupBuilder, MediaStore)"/> so both prefixes share one handler.
    /// <paramref name="hashOnly"/> mirrors routes that exist only in their hashed form (rigel's /media routes).
    /// </summary>
    internal static void MapImageRead(RouteGroupBuilder routes, MediaStore store, string route, string category, bool flat, bool guild = false, bool hashOnly = false)
    {
        var (read, readHash) = ImageReaders(store, category, flat, guild);
        if (!hashOnly) routes.MapMethods(route, ReadMethods, read);
        if (!flat) routes.MapMethods(route + "/{hash}", ReadMethods, readHash);
    }

    private static string ImageKey(HttpContext ctx, string category, bool guild)
    {
        string id = Original((string)ctx.Request.RouteValues["id"]!);
        string? guildId = ctx.Request.RouteValues["guild"] as string;
        if (!MediaStore.Id(id) || guild && !MediaStore.Id(guildId)) throw new BadHttpRequestException("Invalid snowflake.");
        return guild ? $"guilds/{guildId}/users/{id}/{category}" : $"{category}/{id}";
    }

    private static string ImageObjectKey(HttpContext ctx, string category, bool guild, string hash) =>
        ImageKey(ctx, category, guild) + "/" + Original(hash) + (category == "role-icons" ? ".png" : "");

    private static (Func<HttpContext, Task<IResult>> Read, Func<HttpContext, string, Task<IResult>> ReadHash) ImageReaders(MediaStore store, string category, bool flat, bool guild)
    {
        Func<HttpContext, Task<IResult>> read = async ctx => {
            string key = ImageKey(ctx, category, guild);
            var file = await store.OpenAsync(key, !flat, ctx.RequestAborted);
            // Standard sticker art is not stored locally: upstream stickers.ts fetches it from Discord's CDN once.
            if (file == null && category == "stickers" && !guild) return await StandardSticker(ctx, store, key);
            return await MediaContent.Serve(ctx, file);
        };
        Func<HttpContext, string, Task<IResult>> readHash = async (ctx, hash) =>
            category == "avatars" && !guild
                ? await Avatar(ctx, store, hash)
                : await MediaContent.Serve(ctx, await store.OpenAsync(ImageObjectKey(ctx, category, guild, hash), false, ctx.RequestAborted));
        return (read, readHash);
    }

    // The badge route's setCacheControl middleware applies to bundled/void art as well as stored files.
    private static IResult ServeArt(HttpContext ctx, byte[] data, string mime)
    {
        ctx.Response.Headers.CacheControl = MediaContent.CacheControl;
        return Results.Bytes(data, mime);
    }

    // avatars.ts CLIENT_WUMPUS_USER_ID: the client's own wumpus avatar falls back to default avatar 0
    // (the bundled default-avatars/0.png, or the generated SVG) when no uploaded art exists.
    private const string WumpusUserId = "47835198259242069";

    private static async Task<IResult> Avatar(HttpContext ctx, MediaStore store, string hash)
    {
        string id = Original((string)ctx.Request.RouteValues["id"]!);
        var file = await store.OpenAsync($"avatars/{id}/{Original(hash)}", false, ctx.RequestAborted);
        if (file != null) return await MediaContent.Serve(ctx, file);
        // Client-compat: an id unknown to both the user table and the avatar store (a
        // stale cached account from another instance) gets its default avatar instead
        // of a broken-image 404. A known user with a missing or wrong hash keeps the
        // upstream 404. Wumpus always falls back to default 0.
        int index = id == WumpusUserId ? 0 : await DefaultAvatarIndex(ctx, store, id);
        if (index < 0) return await MediaContent.Serve(ctx, null);
        var stream = typeof(MediaEndpoints).Assembly.GetManifestResourceStream("Spacebar.Media." + Avatars[index] + ".png");
        if (stream == null) return await MediaContent.Serve(ctx, null);
        ctx.Response.Headers.CacheControl = MediaContent.CacheControl;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers.ContentSecurityPolicy = MediaContent.CdnContentSecurityPolicy;
        return Results.Stream(stream, "image/png");
    }

    private static async Task<int> DefaultAvatarIndex(HttpContext ctx, MediaStore store, string id)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out long userId) || userId <= 0) return -1;
        if (await EfMediaReads.Context(ctx).Users.AnyAsync(u => u.Id == userId, ctx.RequestAborted)) return -1;
        try { if (Directory.EnumerateFiles(store.PathFor($"avatars/{id}")).Any()) return -1; }
        catch (DirectoryNotFoundException) { }
        return (int)(((ulong)userId >> 22) % 6);
    }

    // discord-oss stickers.ts fetchStandardSticker: only a STANDARD sticker row is proxied, with the
    // extension chosen by its format (Lottie json, GIF gif, anything else png).
    private static async Task<IResult> StandardSticker(HttpContext ctx, MediaStore store, string key)
    {
        string id = key["stickers/".Length..];
        if (!MediaStore.Id(id)) return MediaContent.NotFound(ctx);
        long snowflake = long.Parse(id, System.Globalization.CultureInfo.InvariantCulture);
        int format = await EfMediaReads.Context(ctx).Stickers
            .Where(s => s.Id == snowflake && s.Type == 1)
            .Select(s => s.FormatType).FirstOrDefaultAsync(ctx.RequestAborted);
        if (format == 0) return MediaContent.NotFound(ctx);
        string extension = format switch { 3 => "json", 4 => "gif", _ => "png" };
        return await CdnAssetRoutes.UpstreamAsset(ctx, store, key, CdnAssetRoutes.DiscordCdn(ctx) + "/stickers/" + id + "." + extension, id + "." + extension);
    }

    private static async Task<IResult> SaveImage(HttpContext ctx, MediaStore store, string key, bool hashed, string category, string? kind = null)
    {
        var policy = await CdnPolicy.Load(ctx);
        if (!policy.Internal(ctx.Request)) return Results.StatusCode(403);
        var (_, data) = await MediaStore.Multipart(ctx.Request, policy.Max, ctx.RequestAborted);
        var info = MediaContent.Detect(data);
        if (!info.Mime.StartsWith("image/", StringComparison.Ordinal) || (kind == "static" || category == "role-icons") && info.Animated || kind == "animated" && !info.Animated)
            return Results.BadRequest(new { message = "Invalid image format." });
        var hash = (info.Animated ? "a_" : "") + Convert.ToHexStringLower(MD5.HashData(data)); // Spacebar content ID, not authentication
        if (hashed) key += "/" + hash;
        await store.Write(category == "role-icons" ? key + ".png" : key, info.StripMetadata(data), ctx.RequestAborted);
        var url = policy.Endpoint(ctx) + "/" + (kind == null ? key : "media/v1/" + key);
        return kind == null ? Results.Ok(new { id = hash, content_type = info.Mime, size = data.Length, url }) :
            Results.Ok(new { id = ctx.Request.RouteValues["id"], hash, content_type = info.Mime, size = data.Length, url });
    }
}
