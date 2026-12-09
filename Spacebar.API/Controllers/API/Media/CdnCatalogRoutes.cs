// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 src/cdn/routes/{guild-events,guild-space,home-headers,
// site-images,soundboard-sounds}.ts. Uploads are internal (the `signature` service header) and go through
// MediaStore, so filesystem and S3 backends behave identically.
using System.Security.Cryptography;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

public static class CdnCatalogRoutes
{
    private static readonly string[] Animated = ["image/apng", "image/gif", "image/gifv"];
    private static readonly string[] StaticImages = ["image/png", "image/jpeg", "image/webp", "image/avif"];
    private static readonly string[] EventImages = ["image/png", "image/jpeg", "image/webp", "image/avif", "image/gif"];
    // Home headers and guild-space widgets also accept SVG (upstream STATIC_MIME_TYPES).
    private static readonly string[] HeaderImages = [.. StaticImages, "image/svg+xml", "image/svg"];

    /// <summary>Maps the catalog routes against the application root. The CDN group under /cdn reuses <see cref="Map(RouteGroupBuilder, MediaStore)"/>.</summary>
    public static void MapCdnCatalog(this WebApplication app) => Map(app.MapGroup("").AddEndpointFilter(MediaEndpoints.ErrorResult), new MediaStore(app.Configuration, app.Environment.ContentRootPath));
    /// <summary>Called from <see cref="MediaEndpoints.MapMedia(WebApplication)"/> for both the root and the /cdn prefix.</summary>
    internal static void Map(RouteGroupBuilder routes, MediaStore store)
    {
        // guild-events: POST /:event_id (internal), GET/DELETE /:event_id/:hash.
        routes.MapPost("/guild-events/{eventId}", (HttpContext ctx, string eventId) => Upload(ctx, store, $"guild-events/{eventId}", EventImages));
        routes.MapMethods("/guild-events/{eventId}/{hash}", MediaEndpoints.ReadMethods, async (HttpContext ctx, string eventId, string hash) => {
            var file = await store.OpenAsync($"guild-events/{eventId}/{hash.Split('.')[0]}", false, ctx.RequestAborted);
            return file == null ? MediaContent.NotFound(ctx) : await ServeDetected(ctx, file);
        });
        routes.MapDelete("/guild-events/{eventId}/{hash}", async (HttpContext ctx, string eventId, string hash) => {
            if (!(await CdnPolicy.Load(ctx)).Internal(ctx.Request)) return Results.StatusCode(403);
            await store.DeleteAsync($"guild-events/{eventId}/{hash}", ctx.RequestAborted);
            return Results.Ok(new { success = true });
        });

        // guild-space: banners and image-text widgets, each with POST/GET/DELETE.
        foreach (var route in new[] { "guild-space/{guildId}/banner", "guild-space/{guildId}/image-text-widget/{widgetId}" }) Space(route, routes, store);

        // home-headers: POST /:guild_id, GET /:guild_id, GET /:guild_id/:hash, DELETE /:guild_id/:id.
        routes.MapPost("/home-headers/{guildId}", (HttpContext ctx, string guildId) => Upload(ctx, store, $"home-headers/{guildId}", HeaderImages));
        routes.MapMethods("/home-headers/{guildId}", MediaEndpoints.ReadMethods, async (HttpContext ctx, string guildId) => {
            var file = await store.OpenAsync($"home-headers/{guildId.Split('.')[0]}", true, ctx.RequestAborted);
            return file == null ? MediaContent.NotFound(ctx) : await MediaContent.ServeImage(ctx, $"home-headers/{guildId}", file);
        });
        routes.MapMethods("/home-headers/{guildId}/{hash}", MediaEndpoints.ReadMethods, async (HttpContext ctx, string guildId, string hash) => {
            var file = await store.OpenAsync($"home-headers/{guildId}/{hash.Split('.')[0]}", false, ctx.RequestAborted);
            return file == null ? MediaContent.NotFound(ctx) : await MediaContent.ServeImage(ctx, $"home-headers/{guildId}/{hash}", file);
        });
        routes.MapDelete("/home-headers/{guildId}/{id}", async (HttpContext ctx, string guildId, string id) => {
            if (!(await CdnPolicy.Load(ctx)).Internal(ctx.Request)) return Results.StatusCode(403);
            await store.DeleteAsync($"home-headers/{guildId}/{id}", ctx.RequestAborted);
            return Results.Ok(new { success = true });
        });

        // site-images: POST / (internal), GET /:file.
        routes.MapPost("/site-images", (Func<HttpContext, Task<IResult>>)(ctx => SiteImage(ctx, store)));
        routes.MapMethods("/site-images/{file}", MediaEndpoints.ReadMethods, async (HttpContext ctx, string file) => {
            if (!Regex.IsMatch(file, "^[0-9a-f]{32}\\.(png|jpg|webp|avif|gif)$", RegexOptions.CultureInvariant)) return MediaContent.NotFound(ctx);
            var stored = await store.OpenAsync($"site-images/{file}", false, ctx.RequestAborted);
            return stored == null ? MediaContent.NotFound(ctx) : await ServeDetected(ctx, stored);
        });

        // soundboard-sounds: POST/GET/DELETE /:sound_id. Default sounds 1-7 come from Discord's CDN.
        routes.MapPost("/soundboard-sounds/{soundId}", (HttpContext ctx, string soundId) => Sound(ctx, store, soundId));
        routes.MapMethods("/soundboard-sounds/{soundId}", MediaEndpoints.ReadMethods, async (HttpContext ctx, string soundId) => {
            string id = soundId.Split('.')[0];
            var file = await store.OpenAsync($"soundboard-sounds/{id}", false, ctx.RequestAborted);
            if (file == null)
            {
                if (id is not ("1" or "2" or "3" or "4" or "5" or "6" or "7")) return MediaContent.NotFound(ctx);
                return await CdnAssetRoutes.UpstreamAsset(ctx, store, $"soundboard-sounds/{id}", CdnAssetRoutes.DiscordCdn(ctx) + "/soundboard-sounds/" + id, id);
            }
            return await ServeDetected(ctx, file);
        });
        routes.MapDelete("/soundboard-sounds/{soundId}", async (HttpContext ctx, string soundId) => {
            if (!(await CdnPolicy.Load(ctx)).Internal(ctx.Request)) return Results.StatusCode(403);
            await store.DeleteAsync($"soundboard-sounds/{soundId}", ctx.RequestAborted);
            return Results.Ok(new { success = true });
        });
    }

    private static void Space(string route, RouteGroupBuilder routes, MediaStore store)
    {
        routes.MapPost(route, (Func<HttpContext, Task<IResult>>)(ctx => Upload(ctx, store, Route(route, ctx), [.. Animated, .. StaticImages])));
        routes.MapMethods(route + "/{hash}", MediaEndpoints.ReadMethods, async (HttpContext ctx, string hash) => {
            var file = await store.OpenAsync(Route(route, ctx) + "/" + hash.Split('.')[0], false, ctx.RequestAborted);
            return file == null ? MediaContent.NotFound(ctx) : await MediaContent.ServeImage(ctx, Route(route, ctx) + "/" + hash, file);
        });
        routes.MapDelete(route + "/{hash}", async (HttpContext ctx, string hash) => {
            if (!(await CdnPolicy.Load(ctx)).Internal(ctx.Request)) return Results.StatusCode(403);
            await store.DeleteAsync(Route(route, ctx) + "/" + hash, ctx.RequestAborted);
            return Results.Ok(new { success = true });
        });
    }

    private static bool LooksLikeSvg(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data, 0, Math.Min(512, data.Length)).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        // A declaration or comments may precede the root element.
        int declaration = text.IndexOf("<?xml", StringComparison.Ordinal);
        if (declaration >= 0) { int end = text.IndexOf("?>", declaration, StringComparison.Ordinal); if (end < 0) return false; text = text[(end + 2)..].TrimStart(); }
        return text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) || text.StartsWith("<!--", StringComparison.Ordinal) && text.Contains("<svg", StringComparison.OrdinalIgnoreCase);
    }

    // Rebuilds the storage key from the route values, checking that each identifier is a snowflake.
    private static string Route(string route, HttpContext ctx) => route.Split('/').Select(part => {
        if (!part.StartsWith('{')) return part;
        string value = ctx.Request.RouteValues[part[1..^1]]?.ToString() ?? "";
        if (!MediaStore.Id(value)) throw new BadHttpRequestException("Invalid path.", 400);
        return value;
    }).Aggregate("", (a, b) => a.Length == 0 ? b : a + "/" + b);

    // Upstream storeImage: MD5 of the bytes, with an a_ prefix for animated images, as the object name.
    private static async Task<IResult> Upload(HttpContext ctx, MediaStore store, string key, string[] allowed)
    {
        var policy = await CdnPolicy.Load(ctx);
        if (!policy.Internal(ctx.Request)) return Results.StatusCode(403);
        var (_, data) = await MediaStore.Multipart(ctx.Request, policy.Max, ctx.RequestAborted);
        var info = MediaContent.Detect(data);
        // SVG has no magic number: recognise an <svg tag after optional whitespace, a BOM or an XML declaration.
        string mime = info.Mime == "image/svg+xml" || LooksLikeSvg(data) ? "image/svg+xml" : info.Mime;
        if (!allowed.Contains(mime)) return Results.BadRequest(new { message = "Invalid file type" });
        string hash = CdnImageVariants.Hash(data, mime);
        await store.Write(key + "/" + hash, data, ctx.RequestAborted);
        return Results.Json(new { id = hash, content_type = mime, size = data.Length, url = policy.Endpoint(ctx) + ctx.Request.PathBase + "/" + key + "/" + hash });
    }

    private static async Task<IResult> SiteImage(HttpContext ctx, MediaStore store)
    {
        var policy = await CdnPolicy.Load(ctx);
        if (!policy.Internal(ctx.Request)) return Results.StatusCode(403);
        var (_, data) = await MediaStore.Multipart(ctx.Request, policy.Max, ctx.RequestAborted);
        var type = MediaContent.Detect(data);
        string? extension = type.Mime switch { "image/png" => "png", "image/jpeg" => "jpg", "image/webp" => "webp", "image/avif" => "avif", "image/gif" => "gif", _ => null };
        if (extension == null) return Results.BadRequest(new { message = "Invalid file type" });
        string file = Convert.ToHexStringLower(MD5.HashData(data)) + "." + extension;
        await store.Write($"site-images/{file}", data, ctx.RequestAborted);
        return Results.Json(new { id = file, content_type = type.Mime, size = data.Length, url = policy.Endpoint(ctx).TrimEnd('/') + ctx.Request.PathBase + "/site-images/" + file });
    }

    private static async Task<IResult> Sound(HttpContext ctx, MediaStore store, string soundId)
    {
        var policy = await CdnPolicy.Load(ctx);
        if (!policy.Internal(ctx.Request)) return Results.StatusCode(403);
        var (_, data) = await MediaStore.Multipart(ctx.Request, policy.Max, ctx.RequestAborted);
        var type = MediaContent.Detect(data);
        if (!type.Mime.StartsWith("audio/", StringComparison.Ordinal) && type.Mime is not ("video/ogg" or "video/webm")) return Results.BadRequest(new { message = "Invalid file type" });
        await store.Write($"soundboard-sounds/{soundId}", data, ctx.RequestAborted);
        return Results.Json(new { id = Convert.ToHexStringLower(MD5.HashData(data)), content_type = type.Mime, size = data.Length, url = policy.Endpoint(ctx).TrimEnd('/') + "/soundboard-sounds/" + soundId });
    }

    // Serves stored bytes with their detected type, or octet-stream when the type must not render inline.
    private static async Task<IResult> ServeDetected(HttpContext ctx, Stream file)
    {
        var data = await MediaStore.ReadBounded(file, int.MaxValue, ctx.RequestAborted);
        await file.DisposeAsync();
        ctx.Response.Headers.CacheControl = MediaContent.CacheControl;
        ctx.Response.Headers.XContentTypeOptions = "nosniff";
        ctx.Response.Headers.ContentSecurityPolicy = MediaContent.CdnContentSecurityPolicy;
        return Results.Bytes(data, MediaContent.SafeMime(MediaContent.Detect(data).Mime));
    }
}
