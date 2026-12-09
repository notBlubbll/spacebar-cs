// SPDX-License-Identifier: AGPL-3.0-or-later
// GIF wire formats: Copyright (C) Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;

namespace Spacebar.Server;

internal sealed record KlipyGif(string Id, string Title, string Url, string Src, [property: JsonPropertyName("gif_src")] string GifSrc, int Width, int Height, string Preview);
internal sealed record KlipyCategory(string Name, string Src);

internal sealed class KlipyGifs(IntegrationSettings settings, IHttpClientFactory clients) : IDisposable
{
    private static readonly string[] MediaFormats = ["gif", "mediumgif", "tinygif", "nanogif", "mp4", "loopedmp4", "tinymp4", "nanomp4", "webm", "tinywebm", "nanowebm"];
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 64 });

    internal async Task<IResult> DiscoverAsync(CancellationToken ct)
    {
        var providers = new Dictionary<string, object>();
        if (await settings.KlipyKeyAsync(ct) is not null) providers.Add("klipy", new { available = true });
        return Results.Ok(new { providers });
    }

    internal async Task<IResult> ResultsAsync(string operation, HttpRequest request, CancellationToken ct)
    {
        string? Param(string name) => request.Query.TryGetValue(name, out var values) ? values.ToString() : null;
        // src/api/util/utility/inputCaps.ts GIF_QUERY_LIMITS: q 200, locale 16, media_format 32, provider 32.
        var search = Param("q");
        if (operation == "search" && search is null)
            return IntegrationEndpoints.FieldError(request, "q", "This field is required.", "BASE_TYPE_REQUIRED");
        foreach (var (field, max) in new[] { ("q", 200), ("locale", 16), ("media_format", 32), ("provider", 32) })
            if (Param(field) is { Length: > 0 } text && text.Length > max)
                return IntegrationEndpoints.FieldError(request, field, $"Must be {max} or fewer in length.", "BASE_TYPE_BAD_LENGTH");
        if (Param("media_format") is { } format && !MediaFormats.Contains(format, StringComparer.Ordinal))
            return IntegrationEndpoints.FieldError(request, "media_format", "Unknown GIF media format.", "BASE_TYPE_CHOICES");
        // GifRequest.gifLimit: floor(Number(value)), then 1..50 (a zero or non-number is the maximum).
        var limit = 50;
        if (Param("limit") is { } count)
        {
            if (!double.TryParse(count, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed))
                return IntegrationEndpoints.FieldError(request, "limit", "Expected a number.");
            limit = (int)Math.Clamp((int)Math.Floor(parsed) is var floored && floored != 0 ? floored : 50, 1, 50);
        }
        var locale = Param("locale") ?? "en";
        if ((Param("provider") ?? "klipy") is not ("klipy" or "tenor") || await settings.KlipyKeyAsync(ct) is not { } key)
            return operation == "search"
                ? Results.Json(new { message = "This GIF provider is not configured. Ask the instance administrator to enable it." }, statusCode: 503)
                : Results.Json(new { message = "This GIF provider is not configured." }, statusCode: 503);

        using var client = clients.CreateClient(ProviderHttp.ClientName);
        try
        {
            if (operation == "search")
            {
                var result = await FetchAsync(client, key, "search", locale, search, ct);
                return Results.Ok(Gifs(result).Take(limit));
            }
            var gifs = CachedTrendingAsync(client, key, locale, ct);
            if (operation == "trending-gifs") return Results.Ok((await gifs).Take(limit));
            var categories = CachedCategoriesAsync(client, key, locale, ct);
            await Task.WhenAll(gifs, categories);
            // trending.ts has no limit query parameter: the provider applies its own cap.
            return Results.Ok(new { categories = await categories, gifs = await gifs });
        }
        catch (ProviderResponseException)
        {
            return operation == "search"
                ? Results.Json(new { message = "The GIF provider could not complete the search. Try again or choose another provider." }, statusCode: 502)
                : Results.Json(new { message = "The GIF provider is temporarily unavailable." }, statusCode: 502);
        }
    }

    private async Task<KlipyGif[]> CachedTrendingAsync(HttpClient client, string key, string locale, CancellationToken ct)
    {
        var cacheKey = ("trending", key, locale);
        if (cache.TryGetValue(cacheKey, out KlipyGif[]? value) && value is not null) return value;
        var result = Gifs(await FetchAsync(client, key, "trending", locale, null, ct));
        return cache.Set(cacheKey, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1) });
    }

    private async Task<KlipyCategory[]> CachedCategoriesAsync(HttpClient client, string key, string locale, CancellationToken ct)
    {
        var cacheKey = ("categories", key, locale);
        if (cache.TryGetValue(cacheKey, out KlipyCategory[]? value) && value is not null) return value;
        var result = ArrayField(await FetchAsync(client, key, "categories", locale, null, ct), "categories")
            .Select(x => new KlipyCategory(x.Text("query"), MediaUrl(x, "preview_url"))).ToArray();
        return cache.Set(cacheKey, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1) });
    }

    private static async Task<JsonElement> FetchAsync(HttpClient client, string key, string endpoint, string locale, string? search, CancellationToken ct)
    {
        var uri = QueryHelpers.AddQueryString($"https://api.klipy.com/api/v1/{Uri.EscapeDataString(key)}/gifs/{endpoint}", "locale", locale);
        if (search is not null) uri = QueryHelpers.AddQueryString(uri, "q", search);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        var response = await ProviderHttp.ReadAsync(client, request, ct);
        if (response.Field("result").ValueKind != JsonValueKind.True) throw new ProviderResponseException();
        return response.Field("data");
    }

    private static JsonElement.ArrayEnumerator ArrayField(JsonElement obj, string field)
    {
        var list = obj.Field(field);
        return list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : throw new ProviderResponseException();
    }

    private static KlipyGif[] Gifs(JsonElement data) => ArrayField(data, "data").Select(item =>
    {
        var hd = item.Field("file").Field("hd");
        var gif = hd.Field("gif");
        var preview = MediaUrl(gif, "url");
        var title = item.Field("title");
        var slug = item.Text("slug", 1024);
        if (title.ValueKind != JsonValueKind.String || slug is "." or "..") throw new ProviderResponseException();
        return new KlipyGif(item.Identifier("id"), title.GetString()!, "https://klipy.com/gifs/" + Uri.EscapeDataString(slug),
            MediaUrl(hd.Field("mp4"), "url"), preview, Dimension(gif, "width"), Dimension(gif, "height"), preview);
    }).ToArray();

    private static int Dimension(JsonElement obj, string field)
    {
        var value = obj.Field(field);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= 0 ? n : throw new ProviderResponseException();
    }

    private static string MediaUrl(JsonElement obj, string field)
    {
        var text = obj.Text(field, 4096);
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0 ? text : throw new ProviderResponseException();
    }

    public void Dispose() => cache.Dispose();
}
