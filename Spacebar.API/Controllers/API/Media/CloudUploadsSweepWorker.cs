// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3d373fe4b18621e6862300739814c600c
// src/api/util/handlers/CloudUploads.ts sweepExpiredCloudUploads and the "cloud-uploads" row in
// workers/api/src/jobs.ts: every five minutes, 10s slice, batches of 100, 24h TTL.
//
// A cloud attachment older than CLOUD_UPLOAD_TTL_MS is deleted from MediaStore; its
// dbo.cloud_attachments row stays (upstream also only removes the file). Upstream skips uploads
// still referenced by a queued scheduled message's payload.attachments[].uploaded_filename; the
// native dbo.scheduled_messages table (Database/0006_discord_oss_more.sql) has no payload column
// and native scheduling accepts content only, so no native row can hold an upload -- documented as
// a deliberate gap in .opencode-findings/background-sweeps.md. One in-process gate stands in for
// the upstream job lease.
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

public static class CloudUploadsSweepWorkerRegistration
{
    public static IServiceCollection AddCloudUploadsSweepWorker(this IServiceCollection services)
    {
        services.AddHostedService<CloudUploadsSweepWorker>();
        return services;
    }

    internal static void Register(WebApplication app) => SweepHosting.Start<CloudUploadsSweepWorker>(app);
}

public sealed class CloudUploadsSweepWorker(
    IConfiguration configuration,
    JobLease leases,
    IHostEnvironment environment,
    IServiceScopeFactory scopes,
    ILogger<CloudUploadsSweepWorker> logger) : BackgroundService
{
    private const int Batch = 100;
    private const long TtlMilliseconds = 24 * 60 * 60 * 1000;
    private const long SnowflakeEpoch = 1420070400000;
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(10);
    private int gate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            do
            {
                try { await Sweep(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Cloud upload sweep failed"); }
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
            await using var lease = await leases.TryAcquireAsync("cloud-uploads", TimeSpan.FromMinutes(5), ct);
            if (lease is null) return;
            var store = new MediaStore(configuration, environment.ContentRootPath);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long cutoff = Math.Max(0, now - TtlMilliseconds - SnowflakeEpoch) << 22;
            long after = 0;
            var until = DateTime.UtcNow + Slice;
            while (!ct.IsCancellationRequested && DateTime.UtcNow < until)
            {
                using var scope = scopes.CreateScope();
                var ef = scope.ServiceProvider.GetRequiredService<SpacebarDbContext>();
                var expired = await ef.CloudAttachments.AsNoTracking()
                    .Where(upload => upload.Id < cutoff && upload.Id > after)
                    .OrderBy(upload => upload.Id)
                    .Take(Batch)
                    .Select(upload => new { upload.Id, upload.UploadFilename })
                    .ToListAsync(ct);
                if (expired.Count == 0) return;
                foreach (var upload in expired)
                {
                    if (ct.IsCancellationRequested || DateTime.UtcNow >= until) return;
                    after = upload.Id;
                    try
                    {
                        // Upstream: deleteFile('/attachments/' + upload_filename.split('/').map(encodeURIComponent).join('/')).
                        // Native MediaStore keys are the already-clean upload path (MediaAttachments.cs writes
                        // "attachments/{channel}/{batch}/{clientId}/{filename}"), so no URL encoding round trip.
                        await store.DeleteAsync("attachments/" + upload.UploadFilename, ct);
                    }
                    catch (Exception error) when (!ct.IsCancellationRequested)
                    {
                        if (await ef.CloudAttachments.AnyAsync(row => row.Id == upload.Id, ct))
                            logger.LogWarning(error, "Couldn't delete expired upload {Id}", upload.Id);
                    }
                }
                if (expired.Count < Batch) return;
            }
        }
        finally { Interlocked.Exchange(ref gate, 0); }
    }
}
