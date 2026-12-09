// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 src/util/connections/LastFm.ts. The API key stays in the query to
// ws.audioscrobbler.com and is never written into a log or an error response.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal static class LastFmNowPlaying
{
    private const string DefaultApi = "https://ws.audioscrobbler.com/2.0/";
    private const string DefaultAuthorizeUrl = "https://www.last.fm/api/auth/";
    private static string Api(IConfiguration configuration) => configuration["Spacebar:Connections:lastfm:apiBase"] ?? DefaultApi;
    private static string AuthorizeUrl(IConfiguration configuration) => configuration["Spacebar:Connections:lastfm:authorizeUrl"] ?? DefaultAuthorizeUrl;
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
    private static readonly Regex SessionToken = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant);

    // auth.getSession signs every parameter except format/callback, in key order, then MD5(base + secret).
    // The secret is only appended for the digest. It is never placed in the query or an error body.
    internal static string Signature(IEnumerable<KeyValuePair<string, string>> parameters, string secret)
    {
        var ordered = parameters.Where(pair => pair.Key is not ("format" or "callback")).OrderBy(pair => pair.Key, StringComparer.Ordinal);
        var text = string.Concat(ordered.Select(pair => pair.Key + pair.Value)) + secret;
        return Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    // LastFm/index.ts getAuthorizationUrl. No outbound call: the browser is sent to last.fm/api/auth.
    internal static async Task<IResult> AuthorizeAsync(HttpContext http, IntegrationSettings settings, ConnectionState states, IConfiguration configuration, CancellationToken ct)
    {
        var (available, apiKey, _) = await settings.LastFmAsync(ct);
        if (!available || apiKey is null) return IntegrationEndpoints.DisabledProvider(http.Request);
        var redirect = await settings.RedirectUriAsync("lastfm", ct);
        if (redirect is null) return IntegrationEndpoints.FieldError(http.Request, "provider_id", "This connection has no valid frontend callback configured.");
        var state = states.Issue("lastfm", new ConnectionGrant(ClientCompatibility.UserId(http), apiKey, redirect, null));
        if (state is null) return IntegrationEndpoints.Error(http.Request, 429, 0, "Too many pending connection requests.");
        var callback = QueryHelpers.AddQueryString(redirect, "state", state);
        var url = QueryHelpers.AddQueryString(AuthorizeUrl(configuration), new Dictionary<string, string?> { ["api_key"] = apiKey, ["cb"] = callback });
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { url });
    }

    // LastFm/index.ts handleCallback. A token that is not Last.fm's shape never leaves the process.
    // A well-formed token is exchanged with auth.getSession. The session key is discarded: the link
    // stores only the account name, matching the upstream createConnection call.
    internal static async Task<IResult> CallbackAsync(HttpContext http, IntegrationSettings settings, ConnectionState states,
        IHttpClientFactory clients, SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events, IConfiguration configuration, CancellationToken ct)
    {
        var (available, apiKey, secret) = await settings.LastFmAsync(ct);
        if (!available || apiKey is null || secret is null) return IntegrationEndpoints.DisabledProvider(http.Request);
        if (!http.Request.HasJsonContentType()) return Results.StatusCode(415);
        JsonElement body;
        try { body = await http.Request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return IntegrationEndpoints.Error(http.Request, 400, 50109, "The request body contains invalid JSON."); }
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("state", out var stateEl) || stateEl.ValueKind != JsonValueKind.String)
            return IntegrationEndpoints.FieldError(http.Request, "state", "A state is required.");
        // ConnectionCallbackSchema marks friend_sync optional; only a present value is type-checked.
        bool friendSync=false;
        if (body.TryGetProperty("friend_sync", out var sync))
        {
            if (sync.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return IntegrationEndpoints.FieldError(http.Request, "friend_sync", "Expected a boolean.");
            friendSync=sync.GetBoolean();
        }
        var grant = states.Take("lastfm", stateEl.GetString()!);
        if (grant is null || grant.ClientId != apiKey) return IntegrationEndpoints.Error(http.Request, 400, 50012, "Invalid OAuth2 state");
        var token = body.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null;
        if (token is null || !SessionToken.IsMatch(token))
            return IntegrationEndpoints.Error(http.Request, 400, 0, "Last.fm: the sign in was cancelled.");
        var query = new Dictionary<string, string> { ["method"] = "auth.getSession", ["api_key"] = apiKey, ["token"] = token };
        query["api_sig"] = Signature(query, secret);
        string? name;
        try
        {
            using var client = clients.CreateClient(ProviderHttp.ClientName);
            using var document = await GetAsync(client, query, Api(configuration), ct);
            name = document.RootElement.TryGetProperty("session", out var session) && session.TryGetProperty("name", out var raw) && raw.ValueKind == JsonValueKind.String
                ? raw.GetString()?.Trim() : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            name = null;
        }
        if (!SafeUser(name)) return IntegrationEndpoints.Error(http.Request, 400, 0, "Last.fm: the sign in couldn't be confirmed. Try again.");
        return await LinkAccount(http, database, snowflakes, events, grant.UserId, "lastfm", name!, name!, friendSync, showActivity: 1, verified: true, ct);
    }

    private static async Task<IResult> LinkAccount(HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, SpacebarEvents events,
        long userId, string provider, string externalId, string name, bool friendSync, int showActivity, bool verified, CancellationToken ct)
    {
        var id = snowflakes.Next();
        await using var db = await database.OpenAsync(ct);
        await using var tx = db.BeginTransaction();
        await using var command = AccountSql.Command(db, """
            IF EXISTS (SELECT 1 FROM dbo.users WITH (UPDLOCK, ROWLOCK) WHERE id=@user AND deleted=0 AND disabled=0)
                INSERT INTO dbo.connected_accounts (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,
                                                    visibility,integrations,metadata_visibility,two_way_link)
                OUTPUT inserted.id
                SELECT @id,@user,@external,@provider,@name,@sync,0,@activity,@verified,1,N'[]',0,0
                WHERE NOT EXISTS (SELECT 1 FROM dbo.connected_accounts WHERE user_id=@user AND type=@provider AND external_id=@external);
            """, tx, ("id", id), ("user", userId), ("external", externalId), ("provider", provider), ("name", name),
            ("sync", friendSync), ("activity", showActivity), ("verified", verified));
        var inserted = await command.ExecuteScalarAsync(ct) is long;
        await tx.CommitAsync(ct);
        if (inserted)
            events.PublishToUser(userId, "USER_CONNECTIONS_UPDATE", new
            {
                id = AccountSql.Id(id), user_id = AccountSql.Id(userId), external_id = externalId, type = provider, name,
                friend_sync = friendSync, verified, revoked = false, show_activity = showActivity,
                visibility = 1, integrations = Array.Empty<string>(), metadata_visibility = 0, two_way_link = false
            });
        return Results.NoContent();
    }

    internal static async Task<Dictionary<string, object?>?> TrackAsync(HttpClient client, string username, string apiKey, string apiBase, CancellationToken ct)
    {
        var user = username.ToLowerInvariant();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (Gate)
            if (Recent.TryGetValue(user, out var cached) && now - cached.At < 10_000)
                return WithElapsed(cached.Track, now);
        Dictionary<string, object?>? track = null;
        try { track = await ReadAsync(client, username, apiKey, apiBase, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or BadHttpRequestException or TaskCanceledException) { track = null; }
        lock (Gate) Remember(Recent, user, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), track), 2000);
        return WithElapsed(track, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static async Task<Dictionary<string, object?>?> ReadAsync(HttpClient client, string username, string apiKey, string apiBase, CancellationToken ct)
    {
        using var recent = await GetAsync(client, new Dictionary<string, string>
        {
            ["method"] = "user.getRecentTracks", ["user"] = username, ["api_key"] = apiKey, ["limit"] = "1",
        }, apiBase, ct);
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
        var duration = await DurationAsync(client, (string)track["artist"]!, (string)track["title"]!, apiKey, apiBase, ct);
        if (duration is long ms) track["duration_ms"] = ms;
        return track;
    }

    private static async Task<long?> DurationAsync(HttpClient client, string artist, string title, string apiKey, string apiBase, CancellationToken ct)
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
            }, apiBase, ct);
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

    private static async Task<JsonDocument> GetAsync(HttpClient client, Dictionary<string, string> query, string apiBase, CancellationToken ct)
    {
        var parameters = string.Join("&", query.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)).Append("format=json"));
        using var request = new HttpRequestMessage(HttpMethod.Get, apiBase + "?" + parameters);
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
