// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac src/webrtc/util/AfkMover.ts and util/StreamTimeSampler.ts, both started
// from WebrtcServer.start() (Server.ts:87-88). Each is its own hosted service with its own Add...
// extension so Program.cs can wire them independently.
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Spacebar.Server;

/// <summary>Registry seam between the voice endpoint (which owns the live sessions) and the two
/// hosted services, which are constructed by DI and have no other handle on the endpoint.</summary>
internal static class VoiceMaintenance
{
    /// <summary>Installed by VoiceEndpoint.Map. Returns the live, non-superseded sessions.</summary>
    internal static volatile Func<VoiceSession[]>? LiveSessions;
    internal static VoiceSession[] Sessions => LiveSessions?.Invoke() ?? [];

    // StreamTimeSampler keeps the per-stream watch credit in-process, exactly like upstream's
    // module-level timer feeding a badge counter; nothing durable is written, so no table exists.
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> StreamSeconds = new();
    internal const int StreamSampleSeconds = 60;

    /// <summary>Personalization consent, read from the same account_preferences blob as the
    /// game-time sampler (creditActivity only counts a user who granted it).</summary>
    internal static bool Personalization(string? preferences)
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
    /// <summary>Port of streamCredits: for every stream that has the owner plus at least one other
    /// viewer connected, credit the owner with one sample's worth of watch time.</summary>
    internal static ActivityCredit[] StreamCredits(IEnumerable<VoiceSession> sockets, IReadOnlyDictionary<long, long> owners, int seconds)
    {
        var watchers = new Dictionary<long, HashSet<long>>();
        foreach (var socket in sockets)
        {
            if (socket.Type != VoiceSessionType.Stream || socket.SessionEnded) continue;
            if (!watchers.TryGetValue(socket.ServerId, out var users)) watchers[socket.ServerId] = users = [];
            users.Add(socket.UserId);
        }
        var credits = new List<ActivityCredit>();
        foreach (var (streamId, users) in watchers)
            if (owners.TryGetValue(streamId, out long owner) && users.Contains(owner) && users.Count > 1)
                credits.Add(new(owner, seconds) { StreamId = streamId });
        return [.. credits];
    }
}

/// <summary>One user's worth of recorded activity (upstream util/ActivityBadges ActivityCredit).</summary>
internal sealed record ActivityCredit(long UserId, int StreamSeconds)
{
    internal long StreamId { get; init; }
}

/// <summary>AfkMover: every 15 s, move guild-voice members who have neither spoken nor published video
/// for afk_timeout seconds into the guild's AFK channel. Members already in the AFK channel are
/// never moved again (AfkMover.check).</summary>
internal sealed class VoiceAfkMover(IServiceProvider services, ILogger<VoiceAfkMover> logger) : BackgroundService
{
    private const int CheckIntervalMs = 15_000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(CheckIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await Check(services, logger, stoppingToken); }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(e, "AFK check failed"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static async Task<int> Check(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        var candidates = VoiceMaintenance.Sessions.Where(s => s.Type == VoiceSessionType.GuildVoice && !s.SessionEnded && s.ResumedBy is null
            && s.Speaking == 0 && s.VideoStream is null && s.LastActivity is >= 0 and < long.MaxValue).ToArray();
        if (candidates.Length == 0) return 0;
        var guildIds = candidates.Select(s => s.ServerId).Distinct().ToArray();
        await using var conn = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        var store = new GuildStore(conn, null, ct);
        var settings = new Dictionary<long, (long? Afk, int? Timeout)>();
        foreach (var guild in guildIds)
        {
            await using var ef = EfMediaReads.Bound(conn);
            var row = await EfMediaReads.AfkSettings(ef, ct, guild);
            if (row is null) continue;
            settings[guild] = row.Value;
        }
        int moved = 0;
        foreach (var socket in candidates)
        {
            if (!settings.TryGetValue(socket.ServerId, out var guild) || guild.Afk is not long afk || guild.Timeout is not int timeout) continue;
            if (socket.ChannelId == afk || timeout <= 0 || now - socket.LastActivity < timeout * 1000L) continue;
            socket.LastActivity = now; // AfkMover: reset first, so a failed move does not retry every tick
            logger.LogInformation("Moving user {User} to the AFK channel {Channel} of guild {Guild} after {Timeout}s without speaking", socket.UserId, afk, socket.ServerId, timeout);
            if (await GatewayState.MoveToAfk(conn, services, socket.UserId, socket.ServerId, afk, ct)) moved++;
        }
        return moved;
    }
}

/// <summary>StreamTimeSampler: every tick credit the owner of each watched Go Live stream with the
/// tick's watch time and persist it to dbo.user_activity_stats.streaming_seconds, the same per-user
/// row the game-time sampler updates. The interval defaults to that sampler's 60 s and is
/// overridable for contracts.</summary>
internal sealed class VoiceStreamTimeSampler(IServiceProvider services, ILogger<VoiceStreamTimeSampler> logger) : BackgroundService
{
    internal static int IntervalSeconds(IServiceProvider services) =>
        Math.Max(1, services.GetRequiredService<IConfiguration>().GetValue<int?>("Spacebar:Voice:StreamSampleIntervalSeconds") ?? VoiceMaintenance.StreamSampleSeconds);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int interval = IntervalSeconds(services);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(interval));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await Sample(services, logger, interval, stoppingToken); }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(e, "Could not record stream time"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static async Task<int> Sample(IServiceProvider services, ILogger? logger, int seconds, CancellationToken ct)
    {
        var sockets = VoiceMaintenance.Sessions;
        var streamIds = sockets.Select(s => s.ServerId).Distinct().ToArray();
        if (streamIds.Length == 0) return 0;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Spacebar.Server.Data.SpacebarDbContext>();
        var owners = (await db.VoiceStreams.Where(s => streamIds.Contains(s.Id)).Select(s => new { s.Id, s.OwnerId }).ToListAsync(ct)).ToDictionary(o => o.Id, o => o.OwnerId);
        var credits = VoiceMaintenance.StreamCredits(sockets, owners, seconds);
        if (credits.Length == 0) return 0;
        var userIds = credits.Select(c => c.UserId).Distinct().ToArray();
        var consenting = new HashSet<long>();
        foreach (var row in await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).Select(u => new { u.Id, u.AccountPreferences }).ToListAsync(ct))
            if (VoiceMaintenance.Personalization(row.AccountPreferences)) consenting.Add(row.Id);
        var existing = await db.UserActivityStats.Where(s => userIds.Contains(s.UserId)).ToDictionaryAsync(s => s.UserId, ct);
        var now = DateTime.UtcNow;
        int credited = 0;
        foreach (var credit in credits)
        {
            // Keep the in-process tally (the stand-in for upstream's badge ledger) and persist the
            // same seconds into the per-user activity row, exactly like the game-time sampler.
            VoiceMaintenance.StreamSeconds.AddOrUpdate(credit.StreamId, credit.StreamSeconds, (_, total) => total + credit.StreamSeconds);
            if (!consenting.Contains(credit.UserId)) continue;
            if (!existing.TryGetValue(credit.UserId, out var stats))
            {
                stats = new Spacebar.Server.Data.Entities.UserActivityStat { UserId = credit.UserId };
                db.UserActivityStats.Add(stats);
                existing[credit.UserId] = stats;
            }
            stats.StreamingSeconds += credit.StreamSeconds;
            stats.UpdatedAt = now;
            credited++;
        }
        if (credited > 0) await db.SaveChangesAsync(ct);
        return credited;
    }
}

internal static class VoiceMaintenanceRegistration
{
    /// <summary>Registers the AFK mover (AfkMover.start/stop).</summary>
    internal static void AddSpacebarVoiceAfkMover(this IServiceCollection services) => services.AddHostedService<VoiceAfkMover>();

    /// <summary>Registers the Go Live stream time sampler (startStreamTimeSampler/stopStreamTimeSampler).</summary>
    internal static void AddSpacebarVoiceStreamSampler(this IServiceCollection services) => services.AddHostedService<VoiceStreamTimeSampler>();
}
