// SPDX-License-Identifier: AGPL-3.0-or-later
// Background delivery of staff announcements (discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/api/util/utility/announcementDelivery.ts: deliverAnnouncement + startAnnouncementDeliveryWorker).
//
// Every 5 seconds, or as soon as POST /api/admin/announcements asks, this drains queued rows from
// dbo.announcement_deliveries: each row is claimed with a lease token (so two hosts, or a sweep that
// overlaps a manual trigger, can never deliver one row twice), the announcement is sent to that
// recipient as a DM from the official account through the system-DM path in
// Admin/OfficialCommunications.cs (OfficialDelivery.SendSystemDm), the DM is recorded in
// dbo.announcement_messages so DELETE /announcements/{id} can take it back, and the row is marked
// delivered. A failure requeues the row with the same backoff upstream uses (5s doubling to 5 min)
// and gives up after 10 attempts.
//
// Registration (parent-owned Program.cs): builder.Services.AddHostedService<OfficialDeliveryWorker>();
// Resolving it from DI is optional in the route (GetService), so the announcements routes keep working
// on a host that has not registered the worker; rows then simply wait for one that has.
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public sealed class OfficialDeliveryWorker : BackgroundService
{
    private readonly IServiceProvider services;
    private readonly SpacebarDatabase database;
    private readonly ILogger<OfficialDeliveryWorker> logger;
    // Replaced on every request, so a waiter left over from a previous loop iteration can never consume a
    // later pulse (which a shared SemaphoreSlim's stale waiter would do).
    private volatile TaskCompletionSource pulse = NewPulse();
    private int running;

    private static TaskCompletionSource NewPulse() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public OfficialDeliveryWorker(IServiceProvider services, SpacebarDatabase database, ILogger<OfficialDeliveryWorker> logger)
    {
        this.services = services;
        this.database = database;
        this.logger = logger;
    }

    /// <summary>
    /// Ask for a drain to start now instead of at the next tick. Safe to call from any thread.
    /// This only completes the pulse the loop is currently waiting on; the loop itself installs the
    /// next pulse before it starts sweeping, so a request that arrives during a sweep is seen right after.
    /// </summary>
    internal void RequestDelivery() => pulse.TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        // One outstanding tick wait for the whole loop. Re-arming PeriodicTimer while a previous
        // WaitForNextTickAsync is still pending is not allowed, so the tick task is created once and
        // re-created only after it has completed.
        var tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
        // A request that lands while a sweep is running completes the pulse the loop installed before
        // that sweep. `pending` remembers that so the next iteration sweeps again instead of waiting.
        var pending = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                // Install the next pulse first: any request from now on completes `current`.
                var current = Interlocked.Exchange(ref pulse, NewPulse());
                if (!pending)
                {
                    var woke = await Task.WhenAny(tick, current.Task);
                    if (woke == tick)
                    {
                        await tick; // surfaces cancellation
                        tick = timer.WaitForNextTickAsync(stoppingToken).AsTask();
                    }
                }
                pending = false;
                try { await DeliverDue(stoppingToken); }
                catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // Durable queue retained: the row stays queued and is retried on the next sweep.
                    logger.LogWarning(e, "Announcement delivery sweep failed; durable queue retained");
                }
                // A request that arrived during the sweep must not wait for the next tick.
                pending = current.Task.IsCompleted;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    /// <summary>One sweep: at most one sweep runs at a time within this process (the guard drops overlapping requests).</summary>
    private async Task<int> DeliverDue(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref running, 1) == 1) return 0;
        try
        {
            var services = this.services;
            var delivered = 0;
            await using var db = await database.OpenAsync(ct);
            var events = services.GetRequiredService<SpacebarEvents>();
            var snowflakes = services.GetRequiredService<SpacebarSnowflake>();
            var settings = services.GetRequiredService<InstanceSettings>();
            // One batch of 16 per sweep, in due order, exactly like upstream's worker query.
            var due = new List<(long Announcement, long User, int Attempts)>();
            await using (var select = AccountSql.Command(db, """
                SELECT TOP (16) d.announcement_id,d.user_id,d.attempts FROM dbo.announcement_deliveries d
                JOIN dbo.announcements a ON a.id=d.announcement_id
                WHERE a.durable=1 AND d.status IN ('queued','delivering') AND d.next_retry_at<=SYSUTCDATETIME()
                ORDER BY d.next_retry_at,d.announcement_id,d.user_id;
                """, null))
            await using (var reader = await select.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) due.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2)));

            foreach (var (announcementId, userId, attempts) in due)
            {
                if (ct.IsCancellationRequested) break;
                var token = Guid.NewGuid().ToString("N");
                // Claim: only a row still queued/delivering and past its retry time moves to "delivering".
                var claimed = 0;
                await using (var claim = AccountSql.Command(db, """
                    UPDATE dbo.announcement_deliveries WITH (UPDLOCK, HOLDLOCK)
                    SET status='delivering', attempts=attempts+1, message_id=COALESCE(message_id,@message), lease_token=@token, next_retry_at=@retry, updated_at=SYSUTCDATETIME()
                    WHERE announcement_id=@a AND user_id=@u AND status IN ('queued','delivering') AND next_retry_at<=SYSUTCDATETIME();
                    SELECT @@ROWCOUNT;
                    """, null, ("a", announcementId), ("u", userId), ("message", snowflakes.Next()), ("token", token), ("retry", DateTime.UtcNow.AddMinutes(10))))
                    claimed = Convert.ToInt32(await claim.ExecuteScalarAsync(ct));
                if (claimed == 0) continue;
                try
                {
                    await DeliverOne(db, events, snowflakes, settings, announcementId, userId, token, ct);
                    delivered++;
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // Upstream: requeue while attempts < 10 with 5s * 2^(attempts-1), capped at 5 minutes, else fail.
                    var retry = attempts + 1 < 10;
                    var delay = TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(attempts, 6))));
                    await using var fail = AccountSql.Command(db, """
                        UPDATE dbo.announcement_deliveries
                        SET status=@status, lease_token=NULL, last_error=@error, next_retry_at=@retry, updated_at=SYSUTCDATETIME()
                        WHERE announcement_id=@a AND user_id=@u AND lease_token=@token;
                        """, null, ("a", announcementId), ("u", userId), ("token", token), ("status", retry ? "queued" : "failed"),
                        ("error", "delivery_error"), ("retry", DateTime.UtcNow + delay));
                    await fail.ExecuteNonQueryAsync(CancellationToken.None);
                    logger.LogWarning(e, "Announcement {Announcement} delivery to {User} failed (attempt {Attempt})", announcementId, userId, attempts + 1);
                }
            }
            return delivered;
        }
        finally { Interlocked.Exchange(ref running, 0); }
    }

    private static async Task DeliverOne(SqlConnection db, SpacebarEvents events, SpacebarSnowflake snowflakes, InstanceSettings settings, long announcementId, long userId, string token, CancellationToken ct)
    {
        // The announcement may have been deleted while this row was queued.
        string body;
        long messageId;
        await using (var load = AccountSql.Command(db, """
            SELECT a.body,d.message_id FROM dbo.announcements a JOIN dbo.announcement_deliveries d ON d.announcement_id=a.id
            WHERE a.id=@a AND d.user_id=@u AND d.lease_token=@token AND a.durable=1;
            """, null, ("a", announcementId), ("u", userId), ("token", token)))
        await using (var reader = await load.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Announcement deleted");
            body = reader.GetString(0);
            messageId = reader.IsDBNull(1) ? snowflakes.Next() : reader.GetInt64(1);
        }
        // recipient_unavailable: a deleted/bot/system recipient is a terminal failure, like upstream.
        await using (var probe = AccountSql.Command(db, "SELECT 1 FROM dbo.users WHERE id=@u AND deleted=0 AND bot=0 AND system=0;", null, ("u", userId)))
            if (await probe.ExecuteScalarAsync(ct) is null)
            {
                await using var fail = AccountSql.Command(db, "UPDATE dbo.announcement_deliveries SET status='failed', last_error='recipient_unavailable', lease_token=NULL, updated_at=SYSUTCDATETIME() WHERE announcement_id=@a AND user_id=@u AND lease_token=@token;", null,
                    ("a", announcementId), ("u", userId), ("token", token));
                await fail.ExecuteNonQueryAsync(ct);
                return;
            }
        var official = await OfficialCommunications.GetOfficialAccount(db, settings.Name, snowflakes, ct);
        var channel = await OfficialDelivery.SendSystemDm(db, events, snowflakes, official, userId, messageId, body, ct);
        // Record the DM only if the announcement still exists, so a concurrent DELETE cannot leave an orphan.
        await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(ct))
        {
            var present = await AccountSql.Command(db, "SELECT 1 FROM dbo.announcements WITH (HOLDLOCK) WHERE id=@a;", tx, ("a", announcementId)).ExecuteScalarAsync(ct);
            if (present is null)
            {
                await tx.RollbackAsync(ct);
                // Take the just-posted DM back: the announcement was deleted mid-delivery.
                await OfficialCommunications.TakeBackMessages(db, events, [(messageId, channel, userId)], CancellationToken.None);
                return;
            }
            await AccountSql.Command(db, """
                IF NOT EXISTS (SELECT 1 FROM dbo.announcement_messages WITH (UPDLOCK, HOLDLOCK) WHERE message_id=@m)
                    INSERT dbo.announcement_messages (message_id,channel_id,user_id,announcement_id) VALUES (@m,@c,@u,@a);
                UPDATE dbo.announcement_deliveries SET status='delivered', last_error=NULL, lease_token=NULL, updated_at=SYSUTCDATETIME()
                WHERE announcement_id=@a AND user_id=@u AND lease_token=@token;
                """, tx, ("m", messageId), ("c", channel), ("u", userId), ("a", announcementId), ("token", token)).ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
    }
}
