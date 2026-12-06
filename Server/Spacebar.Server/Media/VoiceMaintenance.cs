// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac src/webrtc/util/AfkMover.ts and util/StreamTimeSampler.ts, both started
// from WebrtcServer.start() (Server.ts:87-88). Each is its own hosted service with its own Add...
// extension so Program.cs can wire them independently.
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
            var row = (await store.Rows("SELECT afk_channel_id,afk_timeout FROM dbo.guilds WHERE id=@g", ("g", guild))).SingleOrDefault();
            if (row is null) continue;
            settings[guild] = (row["afk_channel_id"] is null ? null : Convert.ToInt64(row["afk_channel_id"]!, System.Globalization.CultureInfo.InvariantCulture),
                row["afk_timeout"] is null ? null : Convert.ToInt32(row["afk_timeout"]!, System.Globalization.CultureInfo.InvariantCulture));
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

/// <summary>StreamTimeSampler: every 60 s credit the owner of each watched Go Live stream with a
/// minute of watch time while someone other than the owner is watching (StreamTimeSampler.sample).</summary>
internal sealed class VoiceStreamTimeSampler(IServiceProvider services, ILogger<VoiceStreamTimeSampler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(VoiceMaintenance.StreamSampleSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await Sample(services, logger, stoppingToken); }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(e, "Could not record stream time"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static async Task<int> Sample(IServiceProvider services, ILogger? logger, CancellationToken ct)
    {
        var sockets = VoiceMaintenance.Sessions;
        var streamIds = sockets.Select(s => s.ServerId).Distinct().ToArray();
        if (streamIds.Length == 0 || services is null) return 0;
        var owners = new Dictionary<long, long>();
        using (var scope = services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Spacebar.Server.Data.SpacebarDbContext>();
            owners = (await db.VoiceStreams.Where(s => streamIds.Contains(s.Id)).Select(s => new { s.Id, s.OwnerId }).ToListAsync(ct)).ToDictionary(o => o.Id, o => o.OwnerId);
        }
        int credited = 0;
        foreach (var credit in VoiceMaintenance.StreamCredits(sockets, owners, VoiceMaintenance.StreamSampleSeconds))
        {
            // Upstream creditActivity feeds the activity badge tally; this port records the same
            // seconds per stream in-process (no badge ledger exists natively yet).
            VoiceMaintenance.StreamSeconds.AddOrUpdate(credit.StreamId, credit.StreamSeconds, (_, total) => total + credit.StreamSeconds);
            credited++;
        }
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
