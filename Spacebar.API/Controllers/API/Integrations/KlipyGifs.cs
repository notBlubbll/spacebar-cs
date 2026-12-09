// SPDX-License-Identifier: AGPL-3.0-or-later
// GIF wire formats: Copyright (C) Spacebar and Spacebar Contributors.
// discord-oss e9d908f3 src/integrations/gifs/providers/KlipyGifProvider.ts
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal sealed class KlipyGifProvider(IHttpClientFactory clients) : IGifProvider
{
    private static readonly TimeSpan TrendingCategoriesCache = TimeSpan.FromHours(24);
    private static readonly TimeSpan TrendingGifsCache = TimeSpan.FromHours(1);
    private readonly GifCacheMap<IReadOnlyList<GifCategory>> categories = new();
    private readonly GifCacheMap<IReadOnlyList<GifEntry>> gifs = new();

    public bool SupportsSuggest => false;

    // Admin re-init builds a fresh provider upstream, which starts with empty caches.
    internal void Reset()
    {
        categories.Clear();
        gifs.Clear();
    }

    public async Task<IReadOnlyList<GifEntry>> SearchAsync(GifRequest request, string q, int? limit, string? mediaFormat, string? locale, CancellationToken ct)
    {
        var format = mediaFormat ?? "gif";
        var language = locale ?? "en";
        var perPage = GifJson.Limit(limit, 50);
        var uri = QueryHelpers.AddQueryString(request.BaseUrl + "/api/v1/" + Uri.EscapeDataString(request.ApiKey) + "/gifs/search",
            new Dictionary<string, string?> { ["q"] = q, ["locale"] = language, ["per_page"] = perPage.ToString(CultureInfo.InvariantCulture) });
        using var client = clients.CreateClient(ProviderHttp.ClientName);
        var data = await GifJson.GetAsync(client, uri, "Klipy", ct);
        return Convert(data, format, perPage);
    }

    public async Task<IReadOnlyList<GifEntry>> TrendingGifsAsync(GifRequest request, string? mediaFormat, string? locale, CancellationToken ct)
    {
        var format = mediaFormat;
        var cacheKey = request.ApiKey + "|" + (string.IsNullOrEmpty(locale) ? "en" : locale) + ":" + (string.IsNullOrEmpty(mediaFormat) ? "gif" : mediaFormat);
        return await gifs.GetOrUpdateAsync(cacheKey, TrendingGifsCache, async () =>
        {
            var uri = QueryHelpers.AddQueryString(request.BaseUrl + "/api/v1/" + Uri.EscapeDataString(request.ApiKey) + "/gifs/trending",
                new Dictionary<string, string?> { ["locale"] = string.IsNullOrEmpty(locale) ? "en" : locale, ["per_page"] = "50" });
            using var client = clients.CreateClient(ProviderHttp.ClientName);
            var data = await GifJson.GetAsync(client, uri, "Klipy", ct);
            return Convert(data, format, 50);
        });
    }

    public async Task<IReadOnlyList<GifCategory>> TrendingCategoriesAsync(GifRequest request, string? locale, CancellationToken ct)
    {
        var cacheKey = request.ApiKey + "|" + (string.IsNullOrEmpty(locale) ? "en" : locale);
        return await categories.GetOrUpdateAsync(cacheKey, TrendingCategoriesCache, async () =>
        {
            var uri = QueryHelpers.AddQueryString(request.BaseUrl + "/api/v1/" + Uri.EscapeDataString(request.ApiKey) + "/gifs/categories",
                "locale", string.IsNullOrEmpty(locale) ? "en" : locale);
            using var client = clients.CreateClient(ProviderHttp.ClientName);
            var data = await GifJson.GetAsync(client, uri, "Klipy", ct);
            if (!GifJson.Truthy(data.Optional("result")))
                throw new GifProviderException("Invalid Klipy response");
            var list = data.Optional("data").Optional("categories");
            if (list is not { ValueKind: JsonValueKind.Array } array) throw new GifProviderException("Invalid Klipy response");
            var result = new List<GifCategory>();
            foreach (var x in array.EnumerateArray())
            {
                var name = x.TextOrNull("query");
                var src = x.TextOrNull("preview_url", 2048);
                if (!GifJson.Text(name) || !GifJson.Url(src)) throw new GifProviderException("Invalid Klipy category");
                result.Add(new GifCategory(name!, src!));
                if (result.Count == 100) break;
            }
            return result;
        });
    }

    public Task<IReadOnlyList<string>> SuggestAsync(GifRequest request, string q, int limit, string? locale, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    private static IReadOnlyList<GifEntry> Convert(JsonElement data, string? mediaFormat, int limit)
    {
        if (!GifJson.Truthy(data.Optional("result"))) throw new GifProviderException("Invalid Klipy response");
        var list = data.Optional("data").Optional("data");
        if (list is not { ValueKind: JsonValueKind.Array } array) throw new GifProviderException("Invalid Klipy response");
        var result = new List<GifEntry>();
        foreach (var item in array.EnumerateArray())
        {
            if (result.Count == limit) break;
            result.Add(ConvertItem(item, mediaFormat));
        }
        return result;
    }

    private static GifEntry ConvertItem(JsonElement item, string? mediaFormat)
    {
        var format = mediaFormat == "tinywebp" ? "webp" : mediaFormat == "webm" ? "webm" : mediaFormat == "gif" ? "gif" : "mp4";
        if (item.ValueKind != JsonValueKind.Object) throw new GifProviderException("Invalid Klipy media");
        var idElement = item.Optional("id");
        if (idElement is not { ValueKind: JsonValueKind.Number } id || !id.TryGetInt64(out var number) || number < 0 || number > 9007199254740991)
            throw new GifProviderException("Invalid Klipy media");
        var title = item.TextOrNull("title", 512);
        var slug = item.TextOrNull("slug");
        if (title is null || slug is null) throw new GifProviderException("Invalid Klipy media");
        if (item.Optional("file") is not { ValueKind: JsonValueKind.Object } file) throw new GifProviderException("Invalid Klipy media");
        var media = file.Optional("sm") ?? file.Optional("md") ?? file.Optional("hd");
        var gif = file.Optional("hd").Optional("gif") ?? media.Optional("gif");
        var selected = media.Optional(format) ?? media.Optional("mp4") ?? gif;
        var gifUrl = gif.Optional("url") is { ValueKind: JsonValueKind.String } g ? g.GetString() : null;
        var selectedUrl = selected.Optional("url") is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
        var width = selected.IntOrNull("width");
        var height = selected.IntOrNull("height");
        if (!GifJson.Url(gifUrl) || !GifJson.Url(selectedUrl) || !GifJson.Dimension(width ?? 0) || !GifJson.Dimension(height ?? 0))
            throw new GifProviderException("Invalid Klipy media");
        return new GifEntry(number.ToString(CultureInfo.InvariantCulture), title!, "https://klipy.com/gifs/" + slug,
            selectedUrl!, gifUrl!, width!.Value, height!.Value, gifUrl!);
    }
}
