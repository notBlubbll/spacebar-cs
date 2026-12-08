// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 gateway/util/Utils.ts startPresenceSweep / expirePresencesOnce.
// Every 15s, sessions that are not offline and whose last_seen is missing or older than 90s
// (PRESENCE_STALE_AFTER_MS) are marked offline and their presence is broadcast. A live socket
// refreshes last_seen from CheckIdentity on heartbeat (at most every 15s), so this only catches
// sessions whose gateway died without Disconnect.
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

internal static class PresenceSweepRegistration
{
    internal static void Register(WebApplication app)
    {
        SweepHosting.Start<PresenceSweepService>(app);
        // GameTimeSampler.ts, started beside the presence sweep in gateway/Server.ts.
        SweepHosting.Start<GameTimeSampler>(app);
    }
}

// discord-oss e9d908f3 gateway/Server.ts calls cleanupOnStartup before listen. That deletes leftover
// voice states, streams and stage instances, ends open private calls, and marks every non-offline
// session offline with no broadcast (expirePresences(singleProcess), all=true). It is a single-process
// cleanup: a replicated host must not wipe peers' live rows. It runs before app.Run, never from
// ApplicationStarted, which races the first IDENTIFY.
internal static class StartupCallState
{
    internal static async Task Wipe(WebApplication app)
    {
        var config = app.Configuration;
        var mode = config["Spacebar:Events:Mode"] ?? config["EVENT_TRANSMISSION"] ?? "local";
        var database = app.Services.GetRequiredService<SpacebarDatabase>();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("StartupCallState");
        var ct = app.Lifetime.ApplicationStopping;
        await using var db = await database.OpenAsync(ct);
        if (mode is "local" or "process")
        {
            // clearCallStateOnStartup + expirePresences(all: true). No broadcast: nothing is listening yet.
            logger.LogInformation("Clearing voice states, streams and calls left from the last run");
            await using var wipe = AccountSql.Command(db, """
                DELETE FROM dbo.stream_sessions;
                DELETE FROM dbo.streams;
                DELETE FROM dbo.voice_states;
                IF OBJECT_ID(N'dbo.stage_instances', N'U') IS NOT NULL DELETE FROM dbo.stage_instances;
                UPDATE dbo.sessions SET status=N'offline', activities=N'[]', client_status=N'{}' WHERE status <> N'offline';
                """, null);
            await wipe.ExecuteNonQueryAsync(ct);
            logger.LogInformation("Cleared voice states, streams, calls and leftover sessions");
        }
        // ActivityInstances.sweep, once at activity init (src/api/activities/index.ts). Participants
        // whose voice state is gone, then instances with nobody left. Runs in every event mode:
        // a replicated host only drops rows the surviving voice states do not cover.
        await using var sweep = AccountSql.Command(db, """
            IF OBJECT_ID(N'dbo.activity_instance_participants', N'U') IS NULL RETURN;
            DELETE p FROM dbo.activity_instance_participants p
            WHERE EXISTS (
                SELECT 1 FROM dbo.activity_instances i
                WHERE p.instance_id = i.id
                  AND NOT EXISTS (
                      SELECT 1 FROM dbo.voice_states v
                      WHERE v.user_id = p.user_id AND v.channel_id = i.channel_id AND v.session_id = p.session_id));
            DELETE i FROM dbo.activity_instances i
            WHERE NOT EXISTS (SELECT 1 FROM dbo.activity_instance_participants p WHERE p.instance_id = i.id);
            """, null);
        await sweep.ExecuteNonQueryAsync(ct);
    }
}

internal sealed class PresenceSweepService(IServiceScopeFactory scopes, SpacebarEvents events, SpacebarDatabase database, ILogger<PresenceSweepService> logger) : BackgroundService
{
    internal const int StaleSeconds = 90;
    private int gate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await Sweep(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Presence sweep failed"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task Sweep(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref gate, 1) == 1) return;
        try { await ExpireStale(scopes, events, database, logger, ct); }
        finally { Interlocked.Exchange(ref gate, 0); }
    }

    internal static async Task<int> ExpireStale(IServiceScopeFactory scopes, SpacebarEvents events, SpacebarDatabase database, ILogger logger, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var users = new List<long>();
        await using (var update = AccountSql.Command(db, """
            UPDATE dbo.sessions SET status=N'offline', activities=N'[]', client_status=N'{}'
            OUTPUT INSERTED.user_id
            WHERE status <> N'offline'
              AND (last_seen IS NULL OR last_seen < DATEADD(second, -90, SYSUTCDATETIME()))
            """, null))
        await using (var reader = await update.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) users.Add(reader.GetInt64(0));
        var distinct = users.Distinct().ToArray();
        foreach (var user in distinct)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var background = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
                var identity = new SpacebarSessions.Identity(user, "", default, 0, 0);
                var state = new GatewayState(db, null, background, identity, ct);
                await state.DistributePresence(events);
                events.PublishToUser(user, "SESSIONS_REPLACE", await state.Sessions());
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "Presence expiry broadcast failed");
            }
        }
        return distinct.Length;
    }
}

// discord-oss e9d908f3 gateway/util/GameTimeSampler.ts. Every 60s, each open gateway socket whose
// session lists a playing activity (type 0 with an application id or a name) credits that user 60
// seconds of game time, once, into dbo.user_activity_stats. creditActivity only counts a user who
// has granted personalization consent. A user with several games open still gets one sample.
internal sealed class GameTimeSampler(SpacebarDatabase database, SpacebarEvents events, ILogger<GameTimeSampler> logger) : BackgroundService
{
    internal const int SampleSeconds = 60;
    private int gate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(SampleSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await Sample(database, events, logger, stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Could not record game time"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static async Task<int> Sample(SpacebarDatabase database, SpacebarEvents events, ILogger logger, CancellationToken ct)
    {
        var live = events.GatewaySessions().Where(s => s.ReadyState == 1 && !s.Detached).Select(s => s.SessionId).Distinct().ToArray();
        if (live.Length == 0) return 0;
        await using var db = await database.OpenAsync(ct);
        await using var ctx = EfGatewayReads.Bound(db);
        var sessions = await ctx.Sessions.AsNoTracking().Where(s => live.Contains(s.SessionId)).Select(s => new { s.UserId, s.Activities }).ToListAsync(ct);
        var credits = new Dictionary<long, HashSet<string>>();
        foreach (var session in sessions)
        {
            if (!credits.TryGetValue(session.UserId, out var games)) credits[session.UserId] = games = new HashSet<string>(StringComparer.Ordinal);
            foreach (var game in GameKeys(session.Activities)) games.Add(game);
        }
        credits = credits.Where(c => c.Value.Count > 0).ToDictionary(c => c.Key, c => c.Value);
        if (credits.Count == 0) return 0;
        var ids = credits.Keys.ToArray();
        var consenting = new HashSet<long>();
        foreach (var row in await ctx.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.AccountPreferences }).ToListAsync(ct))
            if (Personalization(row.AccountPreferences)) consenting.Add(row.Id);
        var eligible = credits.Where(c => consenting.Contains(c.Key)).ToArray();
        if (eligible.Length == 0) return 0;
        var existing = await ctx.UserActivityStats.Where(s => ids.Contains(s.UserId)).ToDictionaryAsync(s => s.UserId, ct);
        var now = DateTime.UtcNow;
        foreach (var (user, games) in eligible)
        {
            if (!existing.TryGetValue(user, out var stats))
            {
                stats = new Data.Entities.UserActivityStat { UserId = user };
                ctx.UserActivityStats.Add(stats);
            }
            stats.GameTimeSeconds += SampleSeconds;
            var known = ReadGames(stats.TierUnlocks);
            foreach (var game in games)
                if (known.Count < 200) known.Add(game);
            stats.UniqueGames = known.Count;
            stats.TierUnlocks = WriteGames(stats.TierUnlocks, known);
            stats.UpdatedAt = now;
        }
        await ctx.SaveChangesAsync(ct);
        return eligible.Length;
    }

    // gameKey: type 0 (Playing) with an application id, otherwise name:<trimmed lower name>.
    internal static List<string> GameKeys(string? activities)
    {
        var keys = new List<string>();
        if (string.IsNullOrEmpty(activities)) return keys;
        try
        {
            using var doc = JsonDocument.Parse(activities);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return keys;
            foreach (var activity in doc.RootElement.EnumerateArray())
            {
                if (activity.ValueKind != JsonValueKind.Object || !activity.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.Number || type.GetInt32() != 0)
                    continue;
                if (activity.TryGetProperty("application_id", out var application) && application.ValueKind == JsonValueKind.String && application.GetString() is { Length: > 0 } id)
                { keys.Add(id); continue; }
                if (activity.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString()?.Trim() is { Length: > 0 } title)
                    keys.Add("name:" + title.ToLowerInvariant());
            }
        }
        catch (JsonException) { }
        return keys;
    }

    private static HashSet<string> ReadGames(string? tierUnlocks)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(tierUnlocks)) return known;
        try
        {
            using var doc = JsonDocument.Parse(tierUnlocks);
            if (doc.RootElement.TryGetProperty("games", out var stored) && stored.ValueKind == JsonValueKind.Array)
                foreach (var item in stored.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name) known.Add(name);
        }
        catch (JsonException) { }
        return known;
    }

    private static string WriteGames(string? tierUnlocks, HashSet<string> games)
    {
        var root = new JsonObject();
        if (!string.IsNullOrEmpty(tierUnlocks))
        {
            try { if (JsonNode.Parse(tierUnlocks) is JsonObject existing) root = existing; }
            catch (JsonException) { }
        }
        root["games"] = new JsonArray(games.Order(StringComparer.Ordinal).Select(g => (JsonNode)JsonValue.Create(g)!).ToArray());
        return root.ToJsonString();
    }

    private static bool Personalization(string? preferences)
    {
        if (string.IsNullOrEmpty(preferences)) return false;
        try
        {
            using var doc = JsonDocument.Parse(preferences);
            return doc.RootElement.TryGetProperty("consents", out var consents)
                && consents.TryGetProperty("personalization", out var granted)
                && granted.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }
}