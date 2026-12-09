// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3d373fe4b18621e6862300739814c600c
// src/api/util/handlers/Instance.ts pruneTemporarySessions and the temporary-sessions job
// (every 5 minutes, 5s slice). Deletes up to 500 sessions whose last_seen is the unix epoch
// (the upstream "never seen" sentinel) and whose created_at is older than one hour.
// Native login sessions are stamped with SYSUTCDATETIME(), so this does not touch them.
// The upstream starter waits for the interval; this loop also sweeps once 5s after start so a
// restarted host does not keep hour-old temporary rows for another full period. One in-process
// gate stands in for the upstream promise coalescing (no cross-process advisory lock).
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class TemporarySessionsWorkerRegistration
{
    public static IServiceCollection AddTemporarySessionsWorker(this IServiceCollection services)
    {
        services.AddHostedService<TemporarySessionsWorker>();
        return services;
    }

    internal static void Register(WebApplication app) => SweepHosting.Start<TemporarySessionsWorker>(app);
}

public sealed class TemporarySessionsWorker(SpacebarDatabase database, JobLease leases, ILogger<TemporarySessionsWorker> logger) : BackgroundService
{
    private const int Batch = 500;
    private static readonly DateTime Epoch = new(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private int gate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            do
            {
                try { await Sweep(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Temporary session cleanup failed"); }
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
            await using var lease = await leases.TryAcquireAsync("temporary-sessions", TimeSpan.FromMinutes(5), ct);
            if (lease is null) return;
            await using var db = await database.OpenAsync(ct);
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            if (DateTime.UtcNow >= until) return;
            await using var delete = AccountSql.Command(db, """
                DELETE s FROM dbo.sessions s
                WHERE s.session_id IN (
                    SELECT TOP (@take) session_id FROM dbo.sessions WITH (UPDLOCK, ROWLOCK)
                    WHERE last_seen=@epoch AND created_at < @cutoff
                    ORDER BY created_at, session_id)
                  AND s.last_seen=@epoch AND s.created_at < @cutoff;
                """, null, ("take", Batch), ("epoch", Epoch), ("cutoff", DateTime.UtcNow.AddHours(-1)));
            delete.CommandTimeout = 30;
            await delete.ExecuteNonQueryAsync(ct);
        }
        finally { Interlocked.Exchange(ref gate, 0); }
    }
}
