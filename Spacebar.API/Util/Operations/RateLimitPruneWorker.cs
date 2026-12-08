// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3d373fe4b18621e6862300739814c600c
// src/api/middlewares/RateLimit.ts pruneRateLimits (the "rate-limit-prune" row in
// workers/api/src/jobs.ts: every minute, 5s slice).
//
// The jobs host runs pruneRateLimits unconditionally (jobs.ts has no limits.rate.enabled check);
// only the API process's own in-process timer is gated (RateLimit.ts:296 inside initRateLimits).
// So this worker prunes both stores every minute even when rate limiting is disabled:
//   * dbo.rate_windows (0029_rate_policy.sql) - the native persisted windows. When limits are
//     enabled RateWindows.cs also prunes them on its one-minute timer, so this is idempotent;
//     when limits are disabled that timer is never created and this is the only prune.
//   * dbo.rate_limits (0001_schema.sql) - the legacy upstream table, which native code never
//     writes but imported databases may still hold; the upstream job's exact DELETE.
// The one in-process gate makes overlapping ticks a no-op.
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

public static class RateLimitPruneWorkerRegistration
{
    public static IServiceCollection AddRateLimitPruneWorker(this IServiceCollection services)
    {
        services.AddHostedService<RateLimitPruneWorker>();
        return services;
    }

    internal static void Register(WebApplication app) => SweepHosting.Start<RateLimitPruneWorker>(app);
}

public sealed class RateLimitPruneWorker(IServiceScopeFactory scopes, SpacebarDatabase database, ILogger<RateLimitPruneWorker> logger) : BackgroundService
{
    private int gate;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            do
            {
                try { await Sweep(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested) { logger.LogWarning(error, "Rate-limit prune failed"); }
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
            await using (var db = await database.OpenAsync(ct))
            {
                await using var stored = AccountSql.Command(db, "DELETE FROM dbo.rate_windows WHERE expires_at <= SYSUTCDATETIME();", null);
                stored.CommandTimeout = 60;
                await stored.ExecuteNonQueryAsync(ct);
            }
            using var scope = scopes.CreateScope();
            var ef = scope.ServiceProvider.GetRequiredService<SpacebarDbContext>();
            var now = DateTime.UtcNow;
            await ef.RateLimits.Where(limit => limit.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        }
        finally { Interlocked.Exchange(ref gate, 0); }
    }
}
