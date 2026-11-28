// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from spacebarchat/server fb69198a src/cdn/routes and extra/admin-api/Spacebar.Cdn/Controllers.
using System.Security.Cryptography;

namespace Spacebar.Server;

public static class MediaEndpoints
{
    private static readonly string[] Images = ["avatars", "icons", "app-icons", "app-assets", "banners", "channel-icons", "team-icons", "role-icons", "splashes", "discover-splashes", "discovery-splashes", "emojis", "stickers"];
    private static readonly string[] Avatars = ["4a8562cf00887030c416d3ec2d46385a", "9b0bb198936784c45c72833cc426cc55", "22341bdb500c7b63a93bbce957d1601e", "d9977836b82058bf2f74eebd50edc095", "9d6ddb4e4d899a533a8cc617011351c9", "7213ab6677377974697dfdfbaf5f6a6f"];
    private static readonly string[] Groups = ["3b70bb66089c60f8be5e214bf8574c9d", "9581acd31832465bdeaa5385b0e919a3", "a8a4727cf2dc2939bd3c657fad4463fa", "2e46fe14586f8e95471c0917f56726b5", "fac7e78de9753d4a37083bba74c1d9ef", "4ab900144b0865430dc9be825c838faa", "1276374a404452756f3c9cc2601508a5", "904bf9f1b61f53ef4a3b7a893afeabe3"];
    internal static readonly string[] ReadMethods = ["GET", "HEAD"];

    public static void MapMedia(this WebApplication app)
    {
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
            routes.MapGet("/ping", () => Results.Text("pong"));
            foreach (var category in Images)
            {
                bool flat = category is "emojis" or "stickers";
                MapImage(routes, store, $"/{category}/{{id}}", category, flat);
            }
            foreach (var kind in new[] { "avatars", "banners" })
                MapImage(routes, store, "/guilds/{guild}/users/{id}/" + kind, kind, false, guild: true);
            routes.MapMethods("/badge-icons/{id}", ReadMethods, async (HttpContext ctx, string id) => await MediaContent.Serve(ctx, await store.OpenAsync($"badge-icons/{id}",false,ctx.RequestAborted)));
            routes.MapMethods("/avatar-decoration-presets/{id}", ReadMethods, async (HttpContext ctx, string id, SpacebarDatabase database) => {
                var file = await store.OpenAsync($"avatar-decoration-presets/{id}",false,ctx.RequestAborted);
                if (file == null)
                {
                    await using var db = await database.OpenAsync(ctx.RequestAborted);
                    await using var cmd = MediaAttachments.Command(db, "SELECT TOP(1) id FROM dbo.avatar_decorations WHERE asset=@asset AND approved=1 AND [public]=1", null, ("asset",id));
                    if (await cmd.ExecuteScalarAsync(ctx.RequestAborted) is long sku) file = await store.OpenAsync($"collectibles-shop/{sku}/animated",false,ctx.RequestAborted) ?? await store.OpenAsync($"collectibles-shop/{sku}/static",false,ctx.RequestAborted);
                }
                return await MediaContent.Serve(ctx,file);
            });
            foreach (var kind in new[] { "static", "animated" })
            {
                var route = "/media/v1/collectibles-shop/{id}/" + kind;
                routes.MapMethods(route, ReadMethods, async (HttpContext ctx, string id) => await MediaContent.Serve(ctx, await store.OpenAsync($"collectibles-shop/{id}/{kind}",false,ctx.RequestAborted) ?? await store.OpenAsync($"collectibles-shop/{id}/{(kind == "static" ? "animated" : "static")}",false,ctx.RequestAborted)));
                routes.MapPost(route, (HttpContext ctx, string id) => SaveImage(ctx, store, $"collectibles-shop/{id}/{kind}", false, "collectible", kind));
            }
            foreach (var (path, hashes) in new[] { ("avatars", Avatars), ("group-avatars", Groups) })
                routes.MapMethods($"/embed/{path}/{{id}}", ReadMethods, (HttpContext ctx, string id) => {
                    var index = Original(id);
                    var stream = index.Length == 1 && index[0] >= '0' && index[0] < '0' + hashes.Length
                        ? typeof(MediaEndpoints).Assembly.GetManifestResourceStream("Spacebar.Media." + hashes[index[0] - '0'] + ".png") : null;
                    return MediaContent.Serve(ctx, stream);
                });
            MediaAttachments.MapCdn(routes, store);
        }
        MediaAttachments.MapApi(app.MapGroup("/api").AddEndpointFilter(ErrorResult), store);
        AttachmentIndex.Map(app);
        StageVoice.Map(app);
        VoiceEndpoint.Map(app);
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
        string Key(HttpContext ctx)
        {
            string id = Original((string)ctx.Request.RouteValues["id"]!);
            string? guildId = ctx.Request.RouteValues["guild"] as string;
            if (!MediaStore.Id(id) || guild && !MediaStore.Id(guildId)) throw new BadHttpRequestException("Invalid snowflake.");
            return guild ? $"guilds/{guildId}/users/{id}/{category}" : $"{category}/{id}";
        }
        string ObjectKey(HttpContext ctx, string hash) => Key(ctx) + "/" + Original(hash) + (category == "role-icons" ? ".png" : "");
        routes.MapPost(route, (Func<HttpContext,Task<IResult>>)(ctx => SaveImage(ctx, store, Key(ctx), !flat, category)));
        routes.MapMethods(route, ReadMethods, (Func<HttpContext,Task<IResult>>)(async ctx => await MediaContent.Serve(ctx, await store.OpenAsync(Key(ctx), !flat,ctx.RequestAborted))));
        if (!flat) routes.MapMethods(route + "/{hash}", ReadMethods, async (HttpContext ctx, string hash) => await MediaContent.Serve(ctx, await store.OpenAsync(ObjectKey(ctx, hash),false,ctx.RequestAborted)));
        routes.MapDelete(flat ? route : route + "/{hash}", async (HttpContext ctx) => {
            if (!(await CdnPolicy.Load(ctx)).Internal(ctx.Request)) return Results.StatusCode(403);
            await store.DeleteAsync(flat ? Key(ctx) : ObjectKey(ctx, (string)ctx.Request.RouteValues["hash"]!),ctx.RequestAborted);
            return Results.Ok(new { success = true });
        });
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
