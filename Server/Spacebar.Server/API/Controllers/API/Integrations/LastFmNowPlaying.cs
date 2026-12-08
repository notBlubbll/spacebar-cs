// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/util/connections/LastFm.ts. The API key stays in the query to
// ws.audioscrobbler.com and is never written into a log or an error response.
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

internal static class LastFmNowPlaying
{
    private const string Api = "https://ws.audioscrobbler.com/2.0/";
    private const string Placeholder = "2a96cbd8b46e442fc41c2b86b821562f";
    private static readonly string[] ImageSizes = ["extralarge", "large", "medium", "small"];
    private static readonly Regex TrackUrlHost = new(@"(^|\.)last\.fm$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ImageHost = new(@"(^|\.)(last\.fm|lastfm\.freetls\.fastly\.net|fastly\.net)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, (long At, Dictionary<string, object?>? Track)> Recent = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (string Key, long Since)> Started = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, long?> Durations = new(StringComparer.Ordinal);

    internal static bool SafeKey(string? key) => key is { Length: > 0 and <= 128 } && key.All(char.IsAsciiLetterOrDigit);
    internal static bool SafeUser(string? name) => name is { Length: > 0 and <= 64 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static async Task<Dictionary<string, object?>?> TrackAsync(HttpClient client, string username, string apiKey, CancellationToken ct)
    {
        var user = username.ToLowerInvariant();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Gate)
            if (Recent.TryGetValue(user, out var cached) && now - cached.At < 10_000)
                return WithElapsed(cached.Track, now);
        Dictionary<string, object?>? track = null;
        try { track = await ReadAsync(client, username, apiKey, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or BadHttpRequestException or TaskCanceledException) { track = null; }
        lock (Gate) Remember(Recent, user, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), track), 2000);
        return WithElapsed(track, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static async Task<Dictionary<string, object?>?> ReadAsync(HttpClient client, string username, string apiKey, CancellationToken ct)
    {
        using var recent = await GetAsync(client, new Dictionary<string, string>
        {
            ["method"] = "user.getRecentTracks", ["user"] = username, ["api_key"] = apiKey, ["limit"] = "1",
        }, ct);
        var track = FromRecent(recent);
        var user = username.ToLowerInvariant();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (track is null)
        {
            lock (Gate) Started.Remove(user);
            return null;
        }
        var key = track["artist"] + "\n" + track["title"];
        long since;
        lock (Gate)
        {
            since = Started.TryGetValue(user, out var previous) && previous.Key == key ? previous.Since : now;
            Remember(Started, user, (key, since), 2000);
        }
        track["since"] = since;
        var duration = await DurationAsync(client, (string)track["artist"]!, (string)track["title"]!, apiKey, ct);
        if (duration is long ms) track["duration_ms"] = ms;
        return track;
    }

    private static async Task<long?> DurationAsync(HttpClient client, string artist, string title, string apiKey, CancellationToken ct)
    {
        var key = artist.ToLowerInvariant() + "\n" + title.ToLowerInvariant();
        lock (Gate)
            if (Durations.TryGetValue(key, out var cached)) return cached;
        long? duration = null;
        try
        {
            using var info = await GetAsync(client, new Dictionary<string, string>
            {
                ["method"] = "track.getInfo", ["api_key"] = apiKey, ["artist"] = artist, ["track"] = title, ["autocorrect"] = "1",
            }, ct);
            if (info.RootElement.TryGetProperty("track", out var track) && track.TryGetProperty("duration", out var raw))
            {
                var text = raw.ValueKind == JsonValueKind.String ? raw.GetString() : raw.ValueKind == JsonValueKind.Number ? raw.GetRawText() : null;
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is > 0 and < 86_400_000)
                    duration = (long)Math.Round(value);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or TaskCanceledException && !ct.IsCancellationRequested) { duration = null; }
        lock (Gate) Remember(Durations, key, duration, 1000);
        return duration;
    }

    private static async Task<JsonDocument> GetAsync(HttpClient client, Dictionary<string, string> query, CancellationToken ct)
    {
        var parameters = string.Join("&", query.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)).Append("format=json"));
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + "?" + parameters);
        request.Headers.UserAgent.ParseAdd("instance-connections");
        request.Headers.Accept.ParseAdd("application/json");
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(8));
        using var response = await client.SendAsync(request, wait.Token);
        if (response.Content.Headers.ContentLength > 256 * 1024) throw new HttpRequestException();
        await using var stream = await response.Content.ReadAsStreamAsync(wait.Token);
        var bytes = await MediaStore.ReadBounded(stream, 256 * 1024, wait.Token);
        var document = JsonDocument.Parse(bytes);
        if (!response.IsSuccessStatusCode && !document.RootElement.TryGetProperty("error", out _))
        {
            document.Dispose();
            throw new HttpRequestException();
        }
        return document;
    }

    private static Dictionary<string, object?>? FromRecent(JsonDocument document)
    {
        if (!document.RootElement.TryGetProperty("recenttracks", out var recent) || !recent.TryGetProperty("track", out var tracks)) return null;
        var first = tracks.ValueKind == JsonValueKind.Array ? tracks.GetArrayLength() > 0 ? tracks[0] : default : tracks;
        if (first.ValueKind != JsonValueKind.Object) return null;
        if (!first.TryGetProperty("@attr", out var attr) || !attr.TryGetProperty("nowplaying", out var playing) || playing.ValueKind != JsonValueKind.String || playing.GetString() != "true")
            return null;
        var title = Text(first, "name", 256);
        var artist = Text(first, "artist", 256);
        if (title is null || artist is null) return null;
        var result = new Dictionary<string, object?> { ["title"] = title, ["artist"] = artist };
        if (Text(first, "album", 256) is { } album) result["album"] = album;
        if (first.TryGetProperty("url", out var url) && Https(url.GetString(), TrackUrlHost) is { } href) result["url"] = href;
        if (Artwork(first) is { } artwork) result["artwork_url"] = artwork;
        return result;
    }

    private static string? Text(JsonElement owner, string property, int max)
    {
        if (!owner.TryGetProperty(property, out var value)) return null;
        string? raw = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object when value.TryGetProperty("#text", out var text) && text.ValueKind == JsonValueKind.String => text.GetString(),
            JsonValueKind.Object when value.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String => name.GetString(),
            _ => null,
        };
        var trimmed = raw?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static string? Artwork(JsonElement track)
    {
        if (!track.TryGetProperty("image", out var images) || images.ValueKind != JsonValueKind.Array) return null;
        var ordered = images.EnumerateArray().OrderBy(image =>
        {
            var size = image.TryGetProperty("size", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var index = Array.IndexOf(ImageSizes, size);
            return index < 0 ? -1 : index;
        });
        foreach (var image in ordered)
            if (image.TryGetProperty("#text", out var text) && Https(text.GetString(), ImageHost) is { } url && !url.Contains(Placeholder, StringComparison.Ordinal))
                return url;
        return null;
    }

    private static string? Https(string? value, Regex hosts)
    {
        if (value is not { Length: > 0 and <= 512 } || !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        return uri.Scheme == "https" && hosts.IsMatch(uri.IdnHost) ? uri.AbsoluteUri : null;
    }

    private static Dictionary<string, object?>? WithElapsed(Dictionary<string, object?>? track, long now)
    {
        if (track is null) return null;
        var copy = new Dictionary<string, object?>(track) { ["elapsed_ms"] = Math.Max(0, now - (long)track["since"]!) };
        return copy;
    }

    private static void Remember<T>(Dictionary<string, T> map, string key, T value, int max)
    {
        map.Remove(key);
        map[key] = value;
        while (map.Count > max) map.Remove(map.Keys.First());
    }
}
