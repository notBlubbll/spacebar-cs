// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3d373fe4b18621e6862300739814c600c
// src/api/util/handlers/MessagePurge.ts (purgeDeletedChannels) and the message-purge row in
// workers/api/src/jobs.ts: every minute, 10s slice, 500 messages per channel, then the queue row
// is dropped (or its created_at bumped when the channel still has a full batch left).
// Also the hourly guild_entity_deletes prune (GUILD_VERSION_HORIZON = 30 days).
//
// Native channel DELETE already removes messages inside tr_channels_delete, and dbo.message_purges /
// dbo.guild_entity_deletes are not in the parent-owned Database migrations. This worker creates those
// two tables on first tick (needs-parent: a real migration) and drains them. Without a producer that
// inserts message_purges when a channel is deleted, a stock database has nothing to purge.
using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class MessagePurgeWorkerRegistration
{
    public static IServiceCollection AddMessagePurgeWorker(this IServiceCollection services)
    {
        services.AddHostedService<MessagePurgeWorker>();
        return services;
    }

    // MapChat runs after the host is built, so this cannot call AddHostedService. The extension above
    // is the PushDispatcher shape for a Program.cs line this slice must not add; Start is what runs it.
    internal static void Register(WebApplication app) => SweepHosting.Start<MessagePurgeWorker>(app);
}

public sealed class MessagePurgeWorker(SpacebarDatabase database, JobLease leases, ILogger<MessagePurgeWorker> logger) : BackgroundService
{
    private const int Batch = 500;
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Horizon = TimeSpan.FromDays(30);
    private int gate;
    private DateTime prunedAt = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            do
            {
                try { await Sweep(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Message purge failed to purge messages of deleted channels"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task Sweep(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref gate, 1) == 1) return;
        try
        {
            await using var lease = await leases.TryAcquireAsync("message-purge", TimeSpan.FromMinutes(1), ct);
            if (lease is null) return;
            await using var db = await database.OpenAsync(ct);
            if (!await SweepSchema.Ensure(db, logger, "dbo.message_purges", """
                CREATE TABLE dbo.message_purges (
                    channel_id bigint NOT NULL CONSTRAINT pk_message_purges PRIMARY KEY,
                    created_at datetime2(6) NOT NULL CONSTRAINT df_message_purges_created_at DEFAULT (SYSUTCDATETIME())
                );
                """, ct)) return;
            if (await SweepSchema.Ensure(db, logger, "dbo.guild_entity_deletes", """
                CREATE TABLE dbo.guild_entity_deletes (
                    guild_id bigint NOT NULL,
                    entity_type smallint NOT NULL,
                    entity_id bigint NOT NULL,
                    version bigint NOT NULL
                );
                CREATE INDEX ix_guild_entity_deletes_guild_version ON dbo.guild_entity_deletes (guild_id, version);
                """, ct) && DateTime.UtcNow - prunedAt > TimeSpan.FromHours(1))
            {
                prunedAt = DateTime.UtcNow;
                long cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (long)Horizon.TotalMilliseconds;
                await using var prune = AccountSql.Command(db, "DELETE FROM dbo.guild_entity_deletes WHERE version < @cutoff", null, ("cutoff", cutoff));
                await prune.ExecuteNonQueryAsync(ct);
            }
            var until = DateTime.UtcNow + Slice;
            while (!ct.IsCancellationRequested && DateTime.UtcNow < until)
                if (!await DrainOne(db, ct)) return;
        }
        finally { Interlocked.Exchange(ref gate, 0); }
    }

    private static async Task<bool> DrainOne(SqlConnection db, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        long channel;
        await using (var next = AccountSql.Command(db, """
            SELECT TOP (1) channel_id FROM dbo.message_purges WITH (UPDLOCK, ROWLOCK)
            ORDER BY created_at, channel_id;
            """, tx))
        {
            var id = await next.ExecuteScalarAsync(ct);
            if (id is null or DBNull) { await tx.CommitAsync(ct); return false; }
            channel = Convert.ToInt64(id, CultureInfo.InvariantCulture);
        }
        int gone;
        await using (var delete = AccountSql.Command(db, """
            SET NOCOUNT ON;
            DECLARE @batch TABLE (id bigint PRIMARY KEY);
            INSERT @batch SELECT TOP (500) id FROM dbo.messages WITH (UPDLOCK, ROWLOCK) WHERE channel_id=@channel ORDER BY id;
            DECLARE @gone int = @@ROWCOUNT;
            DELETE m FROM dbo.messages m INNER JOIN @batch b ON b.id = m.id;
            SELECT @gone;
            """, tx, ("channel", channel)))
            gone = Convert.ToInt32(await delete.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        var sql = gone >= Batch
            ? "UPDATE dbo.message_purges SET created_at=SYSUTCDATETIME() WHERE channel_id=@channel"
            : "DELETE FROM dbo.message_purges WHERE channel_id=@channel";
        await using (var finish = AccountSql.Command(db, sql, tx, ("channel", channel)))
            await finish.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}

internal static class SweepHosting
{
    internal static void Start<TWorker>(WebApplication app) where TWorker : BackgroundService
    {
        if (app.Services.GetServices<IHostedService>().OfType<TWorker>().Any()) return;
        var worker = ActivatorUtilities.CreateInstance<TWorker>(app.Services);
        app.Lifetime.ApplicationStarted.Register(() => _ = worker.StartAsync(app.Lifetime.ApplicationStopping));
        app.Lifetime.ApplicationStopping.Register(() => worker.StopAsync(CancellationToken.None).GetAwaiter().GetResult());
    }
}

internal static class SweepSchema
{
    internal static async Task<bool> Ensure(SqlConnection db, ILogger logger, string name, string ddl, CancellationToken ct)
    {
        await using (var probe = AccountSql.Command(db, "SELECT OBJECT_ID(@name, N'U')", null, ("name", name)))
        {
            var id = await probe.ExecuteScalarAsync(ct);
            if (id is not null and not DBNull) return true;
        }
        try
        {
            await using var create = new SqlCommand(ddl, db) { CommandTimeout = 30 };
            await create.ExecuteNonQueryAsync(ct);
            return true;
        }
        catch (SqlException error) when (error.Number is 2714 or 1913)
        {
            return true;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(error, "Could not ensure {Table}; sweep skipped", name);
            return false;
        }
    }
}
