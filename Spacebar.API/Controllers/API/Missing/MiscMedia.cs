// SPDX-License-Identifier: AGPL-3.0-or-later
// API-prefixed media routes the client also addresses through the API origin. The CDN root has
// the same handlers; these must answer image bytes, not the hub's empty JSON shape.
using Microsoft.Extensions.Primitives;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private static MediaStore MiscMediaStore(HttpContext http) => new(
        http.RequestServices.GetRequiredService<IConfiguration>(),
        http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);

    private static string MiscMediaStem(string file) =>
        Path.GetFileNameWithoutExtension(file);

    // /api/badge-icons/{id}.png: bundled art, then instance uploads, then Discord's CDN.
    private static async Task<IResult> ApiBadgeIcon(HttpContext http)
    {
        string file = http.Request.RouteValues["id"] + ".png";
        var store = MiscMediaStore(http);
        if (BadgeArt.Void(http, file) is { } voidArt) return Results.File(voidArt.Data, voidArt.Mime);
        if (BadgeArt.Bundled(http, file) is { } bundled) return Results.File(bundled.Data, bundled.Mime);
        var stored = await store.OpenAsync($"badge-icons/{file}", false, http.RequestAborted);
        if (stored != null) return await MediaContent.Serve(http, stored);
        if (!System.Text.RegularExpressions.Regex.IsMatch(file, "^[0-9a-f]{32}\\.png$")) return MediaContent.NotFound(http);
        return await CdnAssetRoutes.UpstreamAsset(http, store, $"badge-icons-upstream/{file}",
            CdnAssetRoutes.DiscordCdn(http) + "/badge-icons/" + file, file);
    }

    // /api/avatar-decoration-presets/{id}.{ext}: stored preset, else the collectible's shop art.
    private static async Task<IResult> ApiAvatarDecoration(HttpContext http)
    {
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        string id = MiscMediaStem((string)http.Request.RouteValues["id"]!);
        var store = MiscMediaStore(http);
        var file = await store.OpenAsync($"avatar-decoration-presets/{id}", false, http.RequestAborted);
        if (file == null)
        {
            await using var db = await database.OpenAsync(http.RequestAborted);
            await using var ef = EfMediaReads.Bound(db);
            if (await EfMediaReads.PublicDecoration(ef, http.RequestAborted, id) is long sku)
                file = await store.OpenAsync($"collectibles-shop/{sku}/animated", false, http.RequestAborted)
                    ?? await store.OpenAsync($"collectibles-shop/{sku}/static", false, http.RequestAborted);
        }
        return await MediaContent.Serve(http, file);
    }

    // /api/users/{id}/video-filter-assets/{asset}/{hash}.{ext}: the stored filter asset.
    private static async Task<IResult> ApiVideoFilterAsset(HttpContext http)
    {
        string file = http.Request.RouteValues["id3"] + "." + http.Request.RouteValues["ext"];
        var stored = await MiscMediaStore(http).OpenAsync(
            $"video-filter-assets/{http.Request.RouteValues["id"]}/{http.Request.RouteValues["id2"]}/{file}", false, http.RequestAborted);
        return await MediaContent.Serve(http, stored);
    }

    // /api/users/{id}/banners/{hash}.{ext}: the user's banner object.
    private static async Task<IResult> ApiUserBanner(HttpContext http)
    {
        string hash = MiscMediaStem((string)http.Request.RouteValues["id2"]!);
        var store = MiscMediaStore(http);
        var file = await store.OpenAsync($"users/{http.Request.RouteValues["id"]}/banners/{hash}", false, http.RequestAborted);
        return await MediaContent.Serve(http, file);
    }
}
