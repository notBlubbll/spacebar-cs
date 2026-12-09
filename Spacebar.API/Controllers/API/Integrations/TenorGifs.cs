// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/integrations/gifs/providers/TenorGifProvider.ts
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal sealed class TenorGifProvider(IHttpClientFactory clients) : IGifProvider
{
    private static readonly TimeSpan TrendingGifsCache = TimeSpan.FromHours(1);
    private static readonly TimeSpan TrendingCategoriesCache = TimeSpan.FromHours(24);
    private readonly GifCacheMap<IReadOnlyList<GifEntry>> trendingGifs = new();
    private readonly GifCacheMap<IReadOnlyList<GifCategory>> trendingCategories = new();

    public bool SupportsSuggest => true;

    internal void Reset()
    {
        trendingGifs.Clear();
        trendingCategories.Clear();
    }

    public async Task<IReadOnlyList<GifEntry>> SearchAsync(GifRequest request, string q, int? limit, string? mediaFormat, string? locale, CancellationToken ct)
    {
        var capped = GifJson.Limit(limit, 50);
        var data = await RequestAsync(request, "search", new Dictionary<string, string?>
        {
            ["q"] = q, ["limit"] = capped.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["locale"] = string.IsNullOrEmpty(locale) ? "en_US" : locale,
        }, ct);
        return ConvertMany(data, mediaFormat, capped);
    }

    public async Task<IReadOnlyList<GifEntry>> TrendingGifsAsync(GifRequest request, string? mediaFormat, string? locale, CancellationToken ct)
    {
        var language = string.IsNullOrEmpty(locale) ? "en_US" : locale;
        var format = string.IsNullOrEmpty(mediaFormat) ? "gif" : mediaFormat;
        var cacheKey = request.ApiKey + "|" + language + ":" + format;
        return await trendingGifs.GetOrUpdateAsync(cacheKey, TrendingGifsCache, async () =>
        {
            var data = await RequestAsync(request, "trending", new Dictionary<string, string?> { ["limit"] = "50", ["locale"] = language }, ct);
            return ConvertMany(data, format, 50);
        });
    }

    public async Task<IReadOnlyList<GifCategory>> TrendingCategoriesAsync(GifRequest request, string? locale, CancellationToken ct)
    {
        var language = string.IsNullOrEmpty(locale) ? "en_US" : locale;
        var cacheKey = request.ApiKey + "|" + language;
        return await trendingCategories.GetOrUpdateAsync(cacheKey, TrendingCategoriesCache, async () =>
        {
            var data = await RequestAsync(request, "categories", new Dictionary<string, string?> { ["type"] = "featured", ["locale"] = language }, ct);
            var tags = data.Optional("tags");
            if (tags is not { ValueKind: JsonValueKind.Array } array) throw new GifProviderException("Invalid Tenor response");
            var result = new List<GifCategory>();
            foreach (var tag in array.EnumerateArray())
            {
                var name = tag.TextOrNull("searchterm");
                var src = tag.TextOrNull("image", 2048);
                if (!GifJson.Text(name) || !GifJson.Url(src)) throw new GifProviderException("Invalid Tenor category");
                result.Add(new GifCategory(name!, src!));
                if (result.Count == 100) break;
            }
            return result;
        });
    }

    public async Task<IReadOnlyList<string>> SuggestAsync(GifRequest request, string q, int limit, string? locale, CancellationToken ct)
    {
        var capped = GifJson.Limit(limit, 10);
        var data = await RequestAsync(request, "search_suggestions", new Dictionary<string, string?>
        {
            ["q"] = q, ["limit"] = capped.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["locale"] = string.IsNullOrEmpty(locale) ? "en_US" : locale,
        }, ct);
        var results = data.Optional("results");
        if (results is not { ValueKind: JsonValueKind.Array } array) throw new GifProviderException("Invalid Tenor response");
        var suggestions = new List<string>();
        foreach (var value in array.EnumerateArray())
        {
            if (suggestions.Count == capped) break;
            if (value.ValueKind != JsonValueKind.String || !GifJson.Text(value.GetString())) throw new GifProviderException("Invalid Tenor suggestions");
            suggestions.Add(value.GetString()!);
        }
        return suggestions;
    }

    private async Task<JsonElement> RequestAsync(GifRequest request, string endpoint, Dictionary<string, string?> parameters, CancellationToken ct)
    {
        var query = new Dictionary<string, string?> { ["key"] = request.ApiKey };
        foreach (var (name, value) in parameters) query[name] = value;
        var uri = QueryHelpers.AddQueryString(request.BaseUrl + "/v1/" + endpoint, query);
        using var client = clients.CreateClient(ProviderHttp.ClientName);
        var data = await GifJson.GetAsync(client, uri, "Tenor", ct);
        if (endpoint == "categories")
        {
            if (data.Optional("tags") is not { ValueKind: JsonValueKind.Array }) throw new GifProviderException("Invalid Tenor response");
        }
        else if (data.Optional("results") is not { ValueKind: JsonValueKind.Array })
        {
            throw new GifProviderException("Invalid Tenor response");
        }
        return data;
    }

    private static IReadOnlyList<GifEntry> ConvertMany(JsonElement data, string? format, int limit)
    {
        var results = data.Optional("results");
        if (results is not { ValueKind: JsonValueKind.Array } array) throw new GifProviderException("Invalid Tenor response");
        var converted = new List<GifEntry>();
        var processed = 0;
        // slice(0, limit) happens before flatMap, so invalid-media items still consume a slot.
        foreach (var item in array.EnumerateArray())
        {
            if (processed == limit) break;
            processed++;
            if (Convert(item, format) is { } entry) converted.Add(entry);
        }
        return converted;
    }

    private static GifEntry? Convert(JsonElement item, string? format)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new GifProviderException("Invalid Tenor media");
        var id = item.TextOrNull("id");
        if (!GifJson.Text(id) || string.IsNullOrEmpty(id)) throw new GifProviderException("Invalid Tenor media");
        var title = FirstNonEmpty(item.TextOrNull("title", 512), item.TextOrNull("h1_title", 512)) ?? "";
        if (!GifJson.Text(title, 512)) throw new GifProviderException("Invalid Tenor media");
        var itemUrl = item.TextOrNull("itemurl", 2048);
        if (!GifJson.Url(itemUrl)) throw new GifProviderException("Invalid Tenor media");
        var media = item.Optional("media");
        var first = media is { ValueKind: JsonValueKind.Array } array && array.GetArrayLength() > 0 ? array[0] : (JsonElement?)null;
        var gif = first.Optional("gif");
        var selected = first.Optional(format == "gif" ? "gif" : format == "tinywebp" ? "webp" : "tinywebm")
                       ?? first.Optional("mp4") ?? gif;
        if (gif is null || selected is null) return null;
        var gifUrl = gif.Optional("url") is { ValueKind: JsonValueKind.String } g ? g.GetString() : null;
        var selectedUrl = selected.Optional("url") is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
        var preview = selected.Optional("preview") is { ValueKind: JsonValueKind.String } p ? p.GetString() : null;
        var dims = selected.Optional("dims");
        var width = dims is { ValueKind: JsonValueKind.Array } d && d.GetArrayLength() > 0 && d[0].ValueKind == JsonValueKind.Number && d[0].TryGetInt32(out var w) ? w : 0;
        var height = dims is { ValueKind: JsonValueKind.Array } e && e.GetArrayLength() > 1 && e[1].ValueKind == JsonValueKind.Number && e[1].TryGetInt32(out var h) ? h : 0;
        if (!GifJson.Url(gifUrl) || !GifJson.Url(selectedUrl) || !GifJson.Dimension(width) || !GifJson.Dimension(height)
            || (!string.IsNullOrEmpty(preview) && !GifJson.Url(preview)))
            throw new GifProviderException("Invalid Tenor media");
        return new GifEntry(id!, title, itemUrl!, selectedUrl!, gifUrl!, width, height, string.IsNullOrEmpty(preview) ? gifUrl! : preview);
    }

    private static string? FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrEmpty(first) ? first : !string.IsNullOrEmpty(second) ? second : null;
}
