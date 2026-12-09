// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3d373fe4b18621e6862300739814c600c
// src/api/util/handlers/AttachmentFiles.ts (sweepAttachmentFiles) and the attachment-files job:
// every minute, 10s slice, batches of 200, 30s grace. A queued file is removed from MediaStore
// only when neither dbo.attachments nor dbo.attachment_holds still names it (including the legacy
// attachments/{channel}/{message}/{filename} key). The queue row is always dropped on success;
// a failure bumps created_at so the grace window starts over.
//
// dbo.attachment_file_deletes / dbo.attachment_holds are not in the parent-owned migrations
// (needs-parent: Database/*.sql). The worker creates them. Nothing in this port enqueues rows,
// so the sweep is idle until a producer (or a test) does. Cross-process pg advisory locks are
// not ported; overlapping ticks in this process no-op on the gate.
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

public static class AttachmentFilesSweepWorkerRegistration
{
    public static IServiceCollection AddAttachmentFilesSweepWorker(this IServiceCollection services)
    {
        services.AddHostedService<AttachmentFilesSweepWorker>();
        return services;
    }

    internal static void Register(WebApplication app) => SweepHosting.Start<AttachmentFilesSweepWorker>(app);
}

public sealed class AttachmentFilesSweepWorker(
    SpacebarDatabase database,
    JobLease leases,
    IConfiguration configuration,
    IHostEnvironment environment,
    ILogger<AttachmentFilesSweepWorker> logger) : BackgroundService
{
    private const int Batch = 200;
    private const int GraceSeconds = 30;
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(10);
    private int gate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            do
            {
                try { await Sweep(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Attachment file sweep failed"); }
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
            await using var lease = await leases.TryAcquireAsync("attachment-files", TimeSpan.FromMinutes(1), ct);
            if (lease is null) return;
            await using var db = await database.OpenAsync(ct);
            if (!await SweepSchema.Ensure(db, logger, "dbo.attachment_file_deletes", """
                CREATE TABLE dbo.attachment_file_deletes (
                    attachment_id bigint NOT NULL CONSTRAINT pk_attachment_file_deletes PRIMARY KEY,
                    channel_id bigint NOT NULL,
                    message_id bigint NULL,
                    filename nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    created_at datetime2(6) NOT NULL CONSTRAINT df_attachment_file_deletes_created_at DEFAULT (SYSUTCDATETIME())
                );
                """, ct)) return;
            if (!await SweepSchema.Ensure(db, logger, "dbo.attachment_holds", """
                CREATE TABLE dbo.attachment_holds (
                    attachment_id bigint NOT NULL,
                    channel_id bigint NOT NULL,
                    message_id bigint NULL,
                    filename nvarchar(400) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    holder_message_id bigint NULL,
                    holder_report_id bigint NULL
                );
                CREATE INDEX ix_attachment_holds_attachment_id ON dbo.attachment_holds (attachment_id);
                """, ct)) return;
            // Upstream queues from triggers on the two tables; ensure them so the queue is fed.
            await SweepProducers.EnsureAttachment(db, logger, ct);
            var store = new MediaStore(configuration, environment.ContentRootPath);
            var until = DateTime.UtcNow + Slice;
            while (!ct.IsCancellationRequested && DateTime.UtcNow < until && await SweepBatch(db, store, until, ct) >= Batch) { }
        }
        finally { Interlocked.Exchange(ref gate, 0); }
    }

    private async Task<int> SweepBatch(SqlConnection db, MediaStore store, DateTime until, CancellationToken ct)
    {
        // Queue reads/writes are plain table operations: EF over the same open connection as the
        // raw reference checks below (bulk/locking SQL stays raw).
        await using var ef = EfSweepReads.Bound(db);
        var cutoff = DateTime.UtcNow.AddSeconds(-GraceSeconds);
        var queued = await ef.AttachmentFileDeletes.AsNoTracking()
            .Where(file => file.CreatedAt <= cutoff)
            .OrderBy(file => file.CreatedAt).ThenBy(file => file.AttachmentId)
            .Take(Batch)
            .Select(file => new { Id = file.AttachmentId, Channel = file.ChannelId, Message = file.MessageId, Name = file.Filename })
            .ToListAsync(ct);
        foreach (var file in queued)
        {
            if (ct.IsCancellationRequested || DateTime.UtcNow >= until) return 0;
            try
            {
                if (!await Exists(db, """
                    SELECT TOP (1) 1 FROM dbo.attachments WHERE id=@id
                    UNION ALL SELECT TOP (1) 1 FROM dbo.attachment_holds WHERE attachment_id=@id
                    """, ct, ("id", file.Id)))
                {
                    await store.DeleteAsync(Key(file.Channel, file.Id, file.Name), ct);
                    if (file.Message is long message && !await Exists(db, """
                        SELECT TOP (1) 1 FROM dbo.attachments WHERE channel_id=@channel AND message_id=@message AND filename=@name
                        UNION ALL SELECT TOP (1) 1 FROM dbo.attachment_holds WHERE channel_id=@channel AND message_id=@message AND filename=@name
                        """, ct, ("channel", file.Channel), ("message", message), ("name", file.Name)))
                        await store.DeleteAsync(Key(file.Channel, message, file.Name), ct);
                }
                await ef.AttachmentFileDeletes.Where(row => row.AttachmentId == file.Id).ExecuteDeleteAsync(ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "Couldn't delete the file of attachment {Id}", file.Id);
                try
                {
                    await ef.AttachmentFileDeletes.Where(row => row.AttachmentId == file.Id)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.CreatedAt, DateTime.UtcNow), ct);
                }
                catch (Exception nested) when (!ct.IsCancellationRequested) { logger.LogWarning(nested, "Couldn't reschedule attachment {Id}", file.Id); }
            }
        }
        return queued.Count;
    }

    private static string Key(long channel, long id, string filename) =>
        $"attachments/{channel.ToString(CultureInfo.InvariantCulture)}/{id.ToString(CultureInfo.InvariantCulture)}/{filename}";

    private static async Task<bool> Exists(SqlConnection db, string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var cmd = AccountSql.Command(db, sql, null, args);
        var found = await cmd.ExecuteScalarAsync(ct);
        return found is not null and not DBNull;
    }
}
