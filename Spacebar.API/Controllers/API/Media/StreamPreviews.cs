// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac3 src/api/routes/streams/#stream_key/{notify,preview}.ts.
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

internal static class StreamPreviewEndpoints
{
    private const int MaxThumbnail = 2 * 1024 * 1024;
    private const int MaxJson = 10 * 1024 * 1024;

    internal static void MapStreamPreviews(this WebApplication app)
    {
        var cache = new PreviewCache();
        foreach (var prefix in new[] { "/api/streams/{stream_key}", "/api/v9/streams/{stream_key}" })
        {
            var routes = app.MapGroup(prefix);
            routes.AddEndpointFilter(InstanceEndpoints.RequireSession);
            routes.MapPost("/notify", (Func<HttpContext, Task<IResult>>)(http => VoiceDocHandlers.NotifyStream(http)));
            routes.MapGet("/preview", (Func<HttpContext, string, Task<IResult>>)((http, stream_key) => Get(http, stream_key, cache)));
            routes.MapPost("/preview", (Func<HttpContext, string, Task<IResult>>)((http, stream_key) => Upload(http, stream_key, cache)));
            routes.MapPost("/preview/video", (Func<HttpContext, Task<IResult>>)(http => VoiceDocHandlers.UploadVideoPreview(http)));
        }
        _ = cache.Sweep(app.Services, app.Lifetime.ApplicationStopping);
    }

    private static GuildError Unknown() => new(404, 404, "Unknown stream preview");
    private static GuildError Invalid() => new(400, 400, "Invalid thumbnail");

    private sealed record Key(long? Guild, long Channel, long Owner)
    {
        internal static Key? Parse(string key)
        {
            var parts = key.Split(':');
            if (parts is not (["call", _, _] or ["guild", _, _, _])) return null;
            if (!Id(parts[^1], out long owner) || !Id(parts[^2], out long channel)) return null;
            if (parts.Length == 3) return new(null, channel, owner);
            return Id(parts[1], out long guild) ? new(guild, channel, owner) : null;
        }

        private static bool Id(string text, out long id) =>
            long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0 && text[0] != '0';
    }

    private static async Task<bool> CanWatch(HttpContext http, Key key, long user)
    {
        if (user == key.Owner) return true;
        var db = EfMediaReads.Context(http);
        var ct = http.RequestAborted;
        if (!await db.Channels.AnyAsync(c => c.Id == key.Channel && c.GuildId == key.Guild, ct)) return false;
        if (key.Guild is null)
            return await db.Recipients.AnyAsync(r => r.ChannelId == key.Channel && r.UserId == user, ct);
        if (!await db.Members.AnyAsync(m => m.GuildId == key.Guild && m.Id == user, ct)) return false;
        await using var conn = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        return await ChannelAccess.HasAsync(conn, user, key.Channel, 1UL << 20, ct); // CONNECT plus VIEW_CHANNEL
    }

    private static async Task<IResult> Get(HttpContext http, string text, PreviewCache cache)
    {
        var key = Key.Parse(text);
        if (key is null || !await CanWatch(http, key, ClientCompatibility.UserId(http))) return Unknown();
        var db = EfMediaReads.Context(http);
        long? stream = await db.VoiceStreams.Where(s => s.OwnerId == key.Owner && s.ChannelId == key.Channel)
            .Select(s => (long?)s.Id).FirstOrDefaultAsync(http.RequestAborted);
        if (stream is null) return Unknown();
        string? url = await cache.Wait(stream.Value, key, http.RequestAborted);
        return url == null ? Unknown() : Results.Json(new { url });
    }

    private static async Task<IResult> Upload(HttpContext http, string text, PreviewCache cache)
    {
        long user = ClientCompatibility.UserId(http);
        if (text[(text.LastIndexOf(':') + 1)..] != GuildInput.Snow(user))
            return new GuildError(403, 403, "Only the stream owner can upload a preview");
        if (http.Request.ContentType != null && !http.Request.HasJsonContentType()) return Invalid();
        string? thumbnail;
        try
        {
            MediaStore.Limit(http.Request, MaxJson);
            using var body = JsonDocument.Parse(await MediaStore.ReadBounded(http.Request.Body, MaxJson, http.RequestAborted));
            if (body.RootElement.ValueKind != JsonValueKind.Object || !body.RootElement.TryGetProperty("thumbnail", out var field)
                || field.ValueKind != JsonValueKind.String) return Invalid();
            thumbnail = field.GetString();
        }
        catch (JsonException) { return new GuildError(400, 400, "Invalid JSON body"); }
        catch (BadHttpRequestException e) when (e.StatusCode == 413) { return new GuildError(413, 40005, "Request entity too large"); }
        if (thumbnail == null || thumbnail.Length > MaxThumbnail ||
            !(thumbnail.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal) ||
              thumbnail.StartsWith("data:image/png;base64,", StringComparison.Ordinal) ||
              thumbnail.StartsWith("data:image/webp;base64,", StringComparison.Ordinal))) return Invalid();

        var key = Key.Parse(text);
        var unknown = new GuildError(404, 404, "Unknown stream");
        if (key == null) return unknown;
        var db = EfMediaReads.Context(http);
        long? stream = await (from s in db.VoiceStreams join c in db.Channels on s.ChannelId equals c.Id
                              where s.OwnerId == user && c.Id == key.Channel && c.GuildId == key.Guild
                              select (long?)s.Id).FirstOrDefaultAsync(http.RequestAborted);
        if (stream is null) return unknown;
        cache.Put(stream.Value, key, thumbnail);
        return Results.NoContent();
    }

    // A stream ID changes across disconnect/restart even when the public key is reused.
    // Checking it on every GET makes gateway deletion effective immediately without relying
    // on delivery of a gateway event (a viewer leaving also produces STREAM_DELETE).
    private sealed class PreviewCache
    {
        private readonly Lock gate = new();
        private readonly Dictionary<(long Stream, Key Key), string> images = [];
        private readonly Dictionary<(long Stream, Key Key), HashSet<TaskCompletionSource<string>>> waiting = [];

        internal async Task<string?> Wait(long stream, Key key, CancellationToken ct)
        {
            var id = (stream, key);
            var source = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (images.TryGetValue(id, out var ready)) return ready;
                if (!waiting.TryGetValue(id, out var listeners)) waiting[id] = listeners = [];
                listeners.Add(source);
            }
            try { return await source.Task.WaitAsync(TimeSpan.FromSeconds(10), ct); }
            catch (TimeoutException) { return null; }
            finally
            {
                lock (gate)
                    if (waiting.TryGetValue(id, out var listeners) && listeners.Remove(source) && listeners.Count == 0)
                        waiting.Remove(id);
            }
        }

        internal void Put(long stream, Key key, string url)
        {
            lock (gate)
            {
                images[(stream, key)] = url;
                if (waiting.Remove((stream, key), out var listeners))
                    foreach (var source in listeners) source.TrySetResult(url);
            }
        }

        internal async Task Sweep(IServiceProvider services, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    (long Stream, Key Key)[] snapshot;
                    lock (gate) snapshot = images.Keys.ToArray();
                    if (snapshot.Length == 0) continue;
                    try
                    {
                        await using var scope = services.CreateAsyncScope();
                        var db = scope.ServiceProvider.GetRequiredService<Data.SpacebarDbContext>();
                        var live = (await db.VoiceStreams.Select(s => s.Id).ToListAsync(ct)).ToHashSet();
                        lock (gate)
                            foreach (var entry in snapshot)
                                if (!live.Contains(entry.Stream)) images.Remove(entry);
                    }
                    catch (Microsoft.Data.SqlClient.SqlException e)
                    {
                        services.GetRequiredService<ILogger<PreviewCache>>().LogWarning(e, "Stream preview cleanup deferred");
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }
}
