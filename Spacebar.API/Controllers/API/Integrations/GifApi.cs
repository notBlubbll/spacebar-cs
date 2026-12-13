// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/api/routes/gifs/{providers,search,suggest,trending,trending-gifs,trending-search}.ts
using System.Globalization;

namespace Spacebar.Server;

internal static class GifApi
{
    private const string NotConfiguredSearch = "This GIF provider is not configured. Ask the instance administrator to enable it.";
    private const string NotConfigured = "This GIF provider is not configured.";
    private const string Unavailable = "The GIF provider is temporarily unavailable.";
    private const string SearchFailed = "The GIF provider could not complete the search. Try again or choose another provider.";

    // Local fallback used when no provider is configured, so the picker still renders.
    private const string LocalGif = "/api/gifs/local/tile.gif";
    private static GifEntry[] LocalEntries(string title, int? limit)
    {
        int count = limit is int wanted && wanted > 0 ? Math.Min(wanted, 12) : 6;
        return Enumerable.Range(1, count).Select(n => new GifEntry(
            "local-" + n.ToString(CultureInfo.InvariantCulture),
            title + " " + n.ToString(CultureInfo.InvariantCulture),
            "https://gif.local/" + n.ToString(CultureInfo.InvariantCulture),
            LocalGif, LocalGif, 1, 1, LocalGif)).ToArray();
    }

    // GifMediaTypes enum names (src/schemas/api/integrations/Gifs.ts).
    private static readonly string[] MediaFormats =
        ["gif", "mediumgif", "tinygif", "nanogif", "mp4", "loopedmp4", "tinymp4", "nanomp4", "webm", "tinywebm", "nanowebm"];

    private sealed record Query(string? Q, string? MediaFormat, string? Locale, string? Provider, double? Limit);

    private static string? Param(HttpRequest request, string name) =>
        request.Query.TryGetValue(name, out var values) ? values.ToString() : null;

    private static (Query? Value, IResult? Error) Parse(HttpRequest request, bool requireQ, bool mediaChoices, bool withLimit)
    {
        // inputCaps.ts GIF_QUERY_LIMITS, applied by the handler after schema validation.
        foreach (var (field, max) in new[] { ("q", 200), ("locale", 16), ("media_format", 32), ("provider", 32) })
            if (Param(request, field) is { Length: > 0 } text && text.Length > max)
                return (null, IntegrationEndpoints.FieldError(request, field, $"Must be {max} or fewer in length.", "BASE_TYPE_BAD_LENGTH"));
        var q = Param(request, "q");
        if (requireQ && q is null)
            return (null, IntegrationEndpoints.FieldError(request, "q", "This field is required.", "BASE_TYPE_REQUIRED"));
        var format = Param(request, "media_format");
        if (mediaChoices && format is not null && !MediaFormats.Contains(format, StringComparer.Ordinal))
            return (null, IntegrationEndpoints.FieldError(request, "media_format", "Unknown GIF media format.", "BASE_TYPE_CHOICES"));
        double? limit = null;
        if (withLimit && Param(request, "limit") is { } count)
        {
            if (!double.TryParse(count, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) || !double.IsFinite(parsed))
                return (null, IntegrationEndpoints.FieldError(request, "limit", "Expected a number."));
            limit = parsed;
        }
        return (new Query(q, format, Param(request, "locale"), Param(request, "provider"), limit), null);
    }

    // gifLimit floors; JS slice() truncates. Both clamp into the int range first.
    private static int? Floor(double? value) =>
        value is not double number ? null : (int)Math.Clamp(Math.Floor(number), int.MinValue, int.MaxValue);

    private static int Truncate(double? value) =>
        value is not double number ? 0 : (int)Math.Clamp(Math.Truncate(number), int.MinValue, int.MaxValue);

    internal static async Task<IResult> ProvidersAsync(GifProviderManager manager, CancellationToken ct)
    {
        var config = await manager.SettingsAsync(ct);
        var providers = await manager.ProvidersAsync(ct);
        var fallback = await manager.DefaultProviderIdAsync(ct);
        return Results.Json(new { defaultProvider = fallback ?? config.DefaultProvider, providers });
    }

    internal static async Task<IResult> DiscoveryAsync(GifProviderManager manager, CancellationToken ct) =>
        Results.Json(new { providers = await manager.ProvidersAsync(ct) });

    internal static async Task<IResult> SearchAsync(GifProviderManager manager, HttpRequest request, CancellationToken ct)
    {
        var (query, error) = Parse(request, requireQ: true, mediaChoices: true, withLimit: true);
        if (error is not null) return error;
        var selection = await manager.FindProviderAsync(query!.Provider, ct);
        // No provider configured: an empty page keeps the picker usable instead of an error state.
        if (selection is null) return Results.Ok(LocalEntries(query.Q!, Floor(query.Limit)));
        try
        {
            return Results.Ok(await selection.Provider.SearchAsync(selection.Request, query.Q!, Floor(query.Limit), query.MediaFormat, query.Locale, ct));
        }
        catch (GifProviderException)
        {
            return Results.Json(new { message = SearchFailed }, statusCode: 502);
        }
    }

    internal static async Task<IResult> TrendingGifsAsync(GifProviderManager manager, HttpRequest request, CancellationToken ct)
    {
        var (query, error) = Parse(request, requireQ: false, mediaChoices: true, withLimit: true);
        if (error is not null) return error;
        var selection = await manager.FindProviderAsync(query!.Provider, ct);
        if (selection is null) return Results.Ok(LocalEntries("trending", Floor(query.Limit)));
        try
        {
            // trending-gifs.ts validates limit but getTrendingGifs ignores it (the provider caps at 50).
            return Results.Ok(await selection.Provider.TrendingGifsAsync(selection.Request, query.MediaFormat, query.Locale, ct));
        }
        catch (GifProviderException)
        {
            return Results.Json(new { message = Unavailable }, statusCode: 502);
        }
    }

    internal static async Task<IResult> TrendingAsync(GifProviderManager manager, HttpRequest request, CancellationToken ct)
    {
        // trending.ts declares only locale and provider: limit and media_format are not validated,
        // but req.query is passed straight to the provider, so a media_format still takes effect.
        var (query, error) = Parse(request, requireQ: false, mediaChoices: false, withLimit: false);
        if (error is not null) return error;
        var selection = await manager.FindProviderAsync(query!.Provider, ct);
        if (selection is null) return Results.Ok(new { categories = new[] { new { name = "Trending", src = LocalGif } }, gifs = LocalEntries("featured", 6) });
        var categories = CategoriesOrNullAsync(selection, query.Locale, ct);
        var gifs = GifsOrNullAsync(selection, query.MediaFormat, query.Locale, ct);
        var categoryList = await categories;
        var gifList = await gifs;
        if (categoryList is null || gifList is null) return Results.Json(new { message = Unavailable }, statusCode: 502);
        return Results.Ok(new { categories = categoryList, gifs = gifList });
    }

    internal static async Task<IResult> TrendingSearchAsync(GifProviderManager manager, HttpRequest request, CancellationToken ct)
    {
        var (query, error) = Parse(request, requireQ: false, mediaChoices: false, withLimit: true);
        if (error is not null) return error;
        string[] localCategories = ["Trending", "Reactions", "Memes", "Animals", "Gaming"];
        if (await manager.FindProviderAsync(query!.Provider, ct) is not { } selection) return Results.Json(localCategories);
        IReadOnlyList<GifCategory> categories;
        try
        {
            categories = await selection.Provider.TrendingCategoriesAsync(selection.Request, query.Locale ?? "en", ct);
        }
        catch (GifProviderException)
        {
            return Results.Json(Array.Empty<string>());
        }
        var count = query.Limit is double number && number != 0 ? Truncate(number) : 5;
        IEnumerable<GifCategory> slice = count >= 0 ? categories.Take(count) : categories.Take((int)Math.Max(0, categories.Count + (long)count));
        return Results.Json(slice.Select(category => category.Name).ToArray());
    }

    internal static async Task<IResult> SuggestAsync(GifProviderManager manager, HttpRequest request, CancellationToken ct)
    {
        var (query, error) = Parse(request, requireQ: false, mediaChoices: false, withLimit: true);
        if (error is not null) return error;
        var q = (query!.Q ?? "").Trim();
        var selection = await manager.FindProviderAsync(query.Provider, ct);
        if (q.Length == 0) return Results.Json(Array.Empty<string>());
        if (selection is null) return Results.Json(new[] { q, q + " gif", q + " sticker" });
        if (!selection.Provider.SupportsSuggest) return Results.Json(Array.Empty<string>());
        var limit = query.Limit is double number && number != 0 ? Floor(number) ?? 5 : 5;
        try
        {
            return Results.Json(await selection.Provider.SuggestAsync(selection.Request, q, limit, query.Locale ?? "en", ct));
        }
        catch (GifProviderException)
        {
            return Results.Json(Array.Empty<string>());
        }
    }

    private static async Task<IReadOnlyList<GifCategory>?> CategoriesOrNullAsync(GifSelection selection, string? locale, CancellationToken ct)
    {
        try { return await selection.Provider.TrendingCategoriesAsync(selection.Request, locale, ct); }
        catch (GifProviderException) { return null; }
    }

    private static async Task<IReadOnlyList<GifEntry>?> GifsOrNullAsync(GifSelection selection, string? mediaFormat, string? locale, CancellationToken ct)
    {
        try { return await selection.Provider.TrendingGifsAsync(selection.Request, mediaFormat, locale, ct); }
        catch (GifProviderException) { return null; }
    }
}
