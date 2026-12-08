// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Spacebar.Server.Data;
using Spacebar.Server.Data.Entities;
using static Spacebar.Server.ScheduledEventsValidation;

namespace Spacebar.Server;

internal static class ScheduledEventsLifecycle
{
    internal sealed record Dispatch(long[] Audience, object Data);

    internal static void SetStatus(GuildScheduledEvent item, int status, DateTime now)
    {
        if (status == 3 && item.RecurrenceRule != null && Next(item, now) is DateTime next)
        {
            var duration = item.ScheduledEndTime - item.ScheduledStartTime;
            item.ScheduledStartTime = next;
            item.ScheduledEndTime = duration.HasValue ? next.Add(duration.Value) : null;
            item.EntityId = null;
            item.Status = 1;
        }
        else item.Status = status;
    }

    private static void RequireTransaction(SpacebarDbContext db)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Scheduled event lifecycle hooks require the caller's transaction.");
    }

    private static async Task<Dispatch> CaptureOne(SpacebarDbContext db, GuildScheduledEvent item, CancellationToken ct)
    {
        var store = new GuildStore((SqlConnection)db.Database.GetDbConnection(), db.Database.CurrentTransaction?.GetDbTransaction() as SqlTransaction, ct);
        var members = await db.Members.Where(m => m.GuildId == item.GuildId).Select(m => m.Id).ToListAsync(ct);
        var recipients = new List<long>();
        foreach (long user in members)
            if (await ScheduledEventsEndpoints.CanSee(db, store, user, item, ct)) recipients.Add(user);
        return new Dispatch(recipients.ToArray(), await ScheduledEventsEndpoints.Serialize(db, item, ct));
    }

    // Integration point for Media/StageInstances.cs: call from inside its own open transaction,
    // right after it saves the newly-created stage row (pass that row's own Id as stageInstanceId).
    // Matches upstream database/voice/ScheduledEvents.ts#stageStarted exactly: eventId may be
    // null/absent (no-op), and a non-matching event (wrong guild or not currently SCHEDULED) is
    // ALSO a silent no-op, never an error -- attaching a stage must never fail because of this hook.
    // Returns the payload to publish; call Publish(events, dispatch) only AFTER the caller commits.
    internal static async Task<Dispatch?> StageStartedAsync(SpacebarDbContext db, long? eventId, long guildId, long stageInstanceId, CancellationToken ct)
    {
        RequireTransaction(db);
        if (eventId is not long id) return null;
        var item = await db.GuildScheduledEvents.SingleOrDefaultAsync(e => e.Id == id && e.GuildId == guildId, ct);
        if (item == null || item.Status != 1) return null;
        item.Status = 2;
        item.EntityId = stageInstanceId;
        await db.SaveChangesAsync(ct);
        return await CaptureOne(db, item, ct);
    }

    // Integration point for Media/StageInstances.cs: call from inside its own open transaction,
    // when a stage instance on this channel is deleted/ends. Matches upstream's #channelEnded:
    // completes every still-ACTIVE, non-EXTERNAL event on that channel (recurring ones roll
    // forward to their next occurrence via SetStatus). Returns zero or more payloads to publish;
    // call Publish(events, dispatches) only AFTER the caller commits.
    internal static async Task<List<Dispatch>> ChannelEndedAsync(SpacebarDbContext db, long guildId, long channelId, CancellationToken ct)
    {
        RequireTransaction(db);
        var items = await db.GuildScheduledEvents.Where(e => e.GuildId == guildId && e.ChannelId == channelId && e.EntityType != 3 && e.Status == 2).ToListAsync(ct);
        if (items.Count == 0) return [];
        foreach (var item in items) SetStatus(item, 3, DateTime.UtcNow);
        await db.SaveChangesAsync(ct);
        var result = new List<Dispatch>(items.Count);
        foreach (var item in items) result.Add(await CaptureOne(db, item, ct));
        return result;
    }

    internal static void Publish(SpacebarEvents gateway, Dispatch? dispatch)
    {
        if (dispatch == null) return;
        foreach (long user in dispatch.Audience) gateway.PublishToUser(user, "GUILD_SCHEDULED_EVENT_UPDATE", dispatch.Data);
    }

    internal static void Publish(SpacebarEvents gateway, IEnumerable<Dispatch> dispatches)
    {
        foreach (var dispatch in dispatches) Publish(gateway, dispatch);
    }

    internal static async Task Sweep(IServiceProvider services, CancellationToken ct)
    {
        await using var connection = await services.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
        await using var probe = EfCommunityReads.Bound(connection);
        DateTime now = DateTime.UtcNow;
        // Source: at most ten 100-event batches per phase, every 30 seconds.
        for (int phase = 0; phase < 2; phase++)
        {
            for (int batch = 0; batch < 10; batch++)
            {
                var query = probe.GuildScheduledEvents.AsNoTracking();
                query = phase == 0
                    ? query.Where(e => e.Status == 1 && (e.EntityType == 3 || e.AutoStart) && e.ScheduledStartTime <= now)
                    : query.Where(e => e.Status == 2 && e.EntityType == 3 && e.ScheduledEndTime <= now);
                var candidates = await query.OrderBy(e => e.ScheduledStartTime).ThenBy(e => e.Id).Select(e => new { e.Id, e.GuildId }).Take(100).ToListAsync(ct);
                foreach (var candidate in candidates)
                {
                    await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                    await using var db = EfCommunityReads.Bound(connection, tx);
                    var store = new GuildStore(connection, tx, ct);
                    _ = await store.Scalar("SELECT id FROM dbo.guilds WITH (UPDLOCK,HOLDLOCK) WHERE id=@g", ("g", candidate.GuildId));
                    var item = await db.GuildScheduledEvents.SingleOrDefaultAsync(e => e.Id == candidate.Id && e.GuildId == candidate.GuildId, ct);
                    bool due = item != null && (phase == 0 ? item.Status == 1 && (item.EntityType == 3 || item.AutoStart) && item.ScheduledStartTime <= now
                        : item.Status == 2 && item.EntityType == 3 && item.ScheduledEndTime <= now);
                    Dispatch? dispatch = null;
                    if (due)
                    {
                        SetStatus(item!, phase == 0 ? 2 : 3, now);
                        await db.SaveChangesAsync(ct);
                        dispatch = await CaptureOne(db, item!, ct);
                    }
                    await tx.CommitAsync(ct);
                    Publish(services.GetRequiredService<SpacebarEvents>(), dispatch);
                }
                if (candidates.Count < 100) break;
            }
        }
        // The source does not auto-cancel late scheduled events or create stages from its sweep.
        // Canceled exceptions are skipped when advancing a completed recurring series.
    }
}

internal sealed class ScheduledEventsSweep(IServiceProvider services, ILogger<ScheduledEventsSweep> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await ScheduledEventsLifecycle.Sweep(services, stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception error) { logger.LogError(error, "Scheduled event sweep failed"); }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
