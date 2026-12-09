// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/integrations/gifs/{GifProviderManager,GifRequest,GifCache}.ts
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Spacebar.Server;

internal sealed record GifEntry(string Id, string Title, string Url, string Src,
    [property: JsonPropertyName("gif_src")] string GifSrc, int Width, int Height, string Preview);

internal sealed record GifCategory(string Name, string Src);

// A provider as configured (IntegrationConfiguration.GifIntegrationConfiguration +
// GenericGifIntegrationConfiguration). Enabled defaults to true upstream.
internal sealed record GifProviderConfig(string Id, bool Enabled, string? ApiKey, string? ApiKeyPath, string? BaseUrl)
{
    // admin/gifs.ts key_set: !!(apiKey || apiKeyPath), regardless of whether the key resolves.
    internal bool KeySet => !string.IsNullOrEmpty(ApiKey) || !string.IsNullOrEmpty(ApiKeyPath);
    internal string Base => string.IsNullOrEmpty(BaseUrl)
        ? Id == "klipy" ? "https://api.klipy.com" : "https://api.tenor.com"
        : BaseUrl.TrimEnd('/');
}

internal sealed record GifSettings(bool Enabled, string DefaultProvider, GifProviderConfig Klipy, GifProviderConfig Tenor)
{
    internal IEnumerable<GifProviderConfig> All => [Klipy, Tenor];
}

// One resolved provider: its configuration, the API key that was read, and the implementation.
internal sealed record GifSelection(GifProviderConfig Config, string Key, IGifProvider Provider)
{
    internal GifRequest Request => new(Config.Base, Key);
}

internal sealed record GifRequest(string BaseUrl, string ApiKey);

internal sealed class GifProviderException(string message) : Exception(message);

internal interface IGifProvider
{
    bool SupportsSuggest { get; }
    Task<IReadOnlyList<GifEntry>> SearchAsync(GifRequest request, string q, int? limit, string? mediaFormat, string? locale, CancellationToken ct);
    Task<IReadOnlyList<GifEntry>> TrendingGifsAsync(GifRequest request, string? mediaFormat, string? locale, CancellationToken ct);
    Task<IReadOnlyList<GifCategory>> TrendingCategoriesAsync(GifRequest request, string? locale, CancellationToken ct);
    Task<IReadOnlyList<string>> SuggestAsync(GifRequest request, string q, int limit, string? locale, CancellationToken ct);
}

// GifCache.ts: a single value with a fixed lifetime, one in-flight factory shared by concurrent callers.
internal sealed class GifCache<T>(TimeSpan duration)
{
    private readonly object gate = new();
    private DateTimeOffset expires;
    private T? value;
    private Task<T>? pending;

    internal Task<T> GetOrUpdateAsync(Func<Task<T>> factory)
    {
        lock (gate)
        {
            if (expires > DateTimeOffset.UtcNow) return Task.FromResult(value!);
            if (pending is not null) return pending;
            pending = RunAsync(factory);
            return pending;
        }
    }

    private async Task<T> RunAsync(Func<Task<T>> factory)
    {
        try
        {
            var result = await factory();
            lock (gate)
            {
                value = result;
                expires = DateTimeOffset.UtcNow + duration;
            }
            return result;
        }
        finally
        {
            lock (gate) pending = null;
        }
    }
}

// The provider's Map<string, GifCache<T>>: at most 16 keys, cleared when a 17th arrives.
internal sealed class GifCacheMap<T>
{
    private readonly Dictionary<string, GifCache<T>> map = new(StringComparer.Ordinal);
    private readonly object gate = new();

    internal Task<T> GetOrUpdateAsync(string key, TimeSpan duration, Func<Task<T>> factory)
    {
        GifCache<T> cache;
        lock (gate)
        {
            if (!map.TryGetValue(key, out cache!))
            {
                if (map.Count >= 16) map.Clear();
                cache = new GifCache<T>(duration);
                map[key] = cache;
            }
        }
        return cache.GetOrUpdateAsync(factory);
    }

    internal void Clear()
    {
        lock (gate) map.Clear();
    }
}

// GifProviderManager.ts: deterministic provider order (Klipy then Tenor), availability from the
// master switch + provider switch + a resolvable key, and fallback to the first available provider.
internal sealed class GifProviderManager(IntegrationSettings settings, IHttpClientFactory clients)
{
    private readonly KlipyGifProvider klipy = new(clients);
    private readonly TenorGifProvider tenor = new(clients);

    internal void Reset()
    {
        klipy.Reset();
        tenor.Reset();
    }

    internal async Task<GifSettings> SettingsAsync(CancellationToken ct) => await settings.GifSettingsAsync(ct);

    private IGifProvider Implementation(string id) => id == "klipy" ? klipy : tenor;

    private async Task<List<GifSelection>> AvailableAsync(GifSettings config, CancellationToken ct)
    {
        var available = new List<GifSelection>();
        if (!config.Enabled) return available;
        foreach (var provider in config.All)
        {
            if (!provider.Enabled) continue;
            if (await settings.GifKeyAsync(provider, ct) is not { } key) continue;
            available.Add(new GifSelection(provider, key, Implementation(provider.Id)));
        }
        return available;
    }

    internal static string? DefaultProviderId(GifSettings config, IReadOnlyList<GifSelection> available)
    {
        if (!config.Enabled) return null;
        if (available.Any(x => x.Config.Id == config.DefaultProvider)) return config.DefaultProvider;
        return available.Count > 0 ? available[0].Config.Id : null;
    }

    internal async Task<string?> DefaultProviderIdAsync(CancellationToken ct)
    {
        var config = await SettingsAsync(ct);
        return DefaultProviderId(config, await AvailableAsync(config, ct));
    }

    // findProvider(id): a known id wins, otherwise the default provider. None when nothing is available.
    internal async Task<GifSelection?> FindProviderAsync(string? id, CancellationToken ct)
    {
        var config = await SettingsAsync(ct);
        var available = await AvailableAsync(config, ct);
        var wanted = available.FirstOrDefault(x => x.Config.Id == id);
        if (wanted is not null) return wanted;
        var fallback = DefaultProviderId(config, available);
        return available.FirstOrDefault(x => x.Config.Id == fallback);
    }

    // getProviders(): {} while disabled, otherwise every initialised provider.
    internal async Task<Dictionary<string, object>> ProvidersAsync(CancellationToken ct)
    {
        var config = await SettingsAsync(ct);
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var provider in await AvailableAsync(config, ct)) result[provider.Config.Id] = new { available = true };
        return result;
    }

    // getProvider(id): the upstream thrown errors (no route surfaces them; kept for parity).
    internal async Task<GifSelection> GetProviderAsync(string id, CancellationToken ct)
    {
        var config = await SettingsAsync(ct);
        if (!config.Enabled) throw new GifProviderException("External GIF providers are disabled by instance policy");
        var available = await AvailableAsync(config, ct);
        if (available.FirstOrDefault(x => x.Config.Id == id) is { } found) return found;
        throw new GifProviderException($"Unknown GIF provider, or it is not enabled: {id}, known GIF providers: {string.Join(", ", available.Select(x => x.Config.Id))}");
    }
}

// GifRequest.ts helpers.
internal static class GifJson
{
    internal const int MaxResponseBytes = 2 * 1024 * 1024;

    internal static JsonElement? Optional(this JsonElement obj, string property) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null
            ? value : null;

    internal static JsonElement? Optional(this JsonElement? obj, string property) => obj is { } value ? value.Optional(property) : null;

    internal static string? TextOrNull(this JsonElement obj, string property, int max = 256)
    {
        if (obj.Optional(property) is not { ValueKind: JsonValueKind.String } value) return null;
        var text = value.GetString()!;
        return text.Length <= max ? text : null;
    }

    internal static bool Text(string? value, int max = 256) => value is not null && value.Length <= max;

    internal static bool Url(string? value)
    {
        if (!Text(value, 2048)) return false;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http" && uri.UserInfo.Length == 0;
    }

    internal static bool Dimension(int value) => value > 0 && value <= 16384;

    // JavaScript truthiness for a JSON value (a provider `result` flag is checked with `!result`).
    internal static bool Truthy(JsonElement? value) => value?.ValueKind switch
    {
        null or JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Undefined => false,
        JsonValueKind.True => true,
        JsonValueKind.String => ((JsonElement)value).GetString()!.Length > 0,
        JsonValueKind.Number => ((JsonElement)value).TryGetDouble(out var number) && number != 0,
        _ => true,
    };

    // gifLimit: floor, then 1..maximum; a zero or non-number is the maximum.
    internal static int Limit(int? value, int maximum)
    {
        if (value is not int number) return maximum;
        return Math.Max(1, Math.Min(number == 0 ? maximum : number, maximum));
    }

    internal static int? IntOrNull(this JsonElement obj, string property) =>
        obj.Optional(property) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    internal static int? IntOrNull(this JsonElement? obj, string property) => obj is { } value ? value.IntOrNull(property) : null;

    internal static async Task<JsonElement> GetAsync(HttpClient client, string url, string provider, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new GifProviderException($"{provider} request failed ({(int)response.StatusCode})");
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                throw new GifProviderException($"Invalid {provider} response");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes) throw new GifProviderException($"Invalid {provider} response");
                buffer.Write(chunk, 0, read);
            }
            buffer.Position = 0;
            using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: timeout.Token);
            return document.RootElement.Clone();
        }
        catch (GifProviderException) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new GifProviderException($"{provider} request failed");
        }
    }
}
