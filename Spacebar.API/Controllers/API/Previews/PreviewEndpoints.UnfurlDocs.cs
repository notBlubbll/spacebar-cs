// SPDX-License-Identifier: AGPL-3.0-or-later
// Documented-shape completion for the unfurler routes on pages/resources/message.mdx
// (https://docs.discord.food/resources/message, discord-userdoccers master), consolidated
// from Docs/MessageDocGaps.cs:
//   POST /unfurler/unfurl       Unfurl Embed
//   POST /unfurler/embed-urls   Unfurl Embed URLs
//
// /unfurler/unfurl had no registration. /unfurler/embed-urls used to be answered by the
// canary-client hub with a bare [] default; that is not the documented document.
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

public static partial class PreviewEndpoints
{
    public static void MapUnfurlDocs(this WebApplication app)
    {
        app.MapPost("/api/unfurler/unfurl", (Func<HttpContext, Task<IResult>>)Unfurl);
        app.MapPost("/api/unfurler/embed-urls", (Func<HttpContext, Task<IResult>>)EmbedUrls);
    }

    private static IResult InvalidBody() =>
        Results.Json(new { code = 50035, message = "Invalid JSON body" }, statusCode: 400);

    private static async Task<long?> Session(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);

    // ---- POST /unfurler/unfurl --------------------------------------------------------------
    // message.mdx: debug information about an embed for one URL:
    // { response?, error?, context_errors, embeds? }. The raw origin response (headers/body) is
    // not echoed: this instance only exposes the parsed embeds through its preview pipeline.
    private static async Task<IResult> Unfurl(HttpContext http)
    {
        if (await Session(http) is null) return SpacebarHttp.Unauthenticated(http.Request);
        JsonObject body;
        try { body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return InvalidBody(); }
        var policy = await PreviewPolicy.LoadAsync(
            http.RequestServices.GetRequiredService<IConfiguration>(),
            http.RequestServices.GetRequiredService<SpacebarDatabase>(), http.RequestAborted);
        if (!policy.Enabled)
            return Results.Json(new { context_errors = Array.Empty<string>(), error = "Previews are disabled on this instance" });
        var target = policy.Target(body["url"]?.ToString());
        if (target is null)
            return Results.Json(new { context_errors = Array.Empty<string>(), error = "The URL is not an allowed preview origin" });
        using var client = new PublicPreviewHttp(policy);
        try
        {
            var card = await new PreviewGenerator(policy, client).Generate(target, http.RequestAborted);
            return Results.Json(new { context_errors = Array.Empty<string>(), embeds = card is null ? new JsonArray() : new JsonArray(card) });
        }
        catch (PreviewFailure failure)
        {
            return Results.Json(new { context_errors = Array.Empty<string>(), error = $"Origin request failed with status {failure.Status}" });
        }
        catch (HttpRequestException)
        {
            return Results.Json(new { context_errors = Array.Empty<string>(), error = "Origin request failed" });
        }
    }

    // ---- POST /unfurler/embed-urls ----------------------------------------------------------
    // message.mdx: { embeds: [...] } for up to 4 URLs.
    private static async Task<IResult> EmbedUrls(HttpContext http)
    {
        if (await Session(http) is null) return SpacebarHttp.Unauthenticated(http.Request);
        JsonObject body;
        if (http.Request.ContentLength is null or 0) body = new JsonObject();
        else
        {
            try { body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { return InvalidBody(); }
        }
        if (body["urls"] is not JsonArray urls)
            return Results.Json(Array.Empty<object>());
        if (urls.Count > 4)
            return Results.Json(new { code = 50035, message = "urls must be an array of at most 4 strings" }, statusCode: 400);
        var policy = await PreviewPolicy.LoadAsync(
            http.RequestServices.GetRequiredService<IConfiguration>(),
            http.RequestServices.GetRequiredService<SpacebarDatabase>(), http.RequestAborted);
        var embeds = new JsonArray();
        if (policy.Enabled)
        {
            using var client = new PublicPreviewHttp(policy);
            var generator = new PreviewGenerator(policy, client);
            foreach (var item in urls)
            {
                var target = policy.Target(item?.ToString());
                if (target is null) continue;
                try { if (await generator.Generate(target, http.RequestAborted) is JsonObject card) embeds.Add(card); }
                catch (PreviewFailure) { }
                catch (HttpRequestException) { }
            }
        }
        return Results.Json(new { embeds });
    }
}
