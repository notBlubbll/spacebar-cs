// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss e9d908f3d373fe4b18621e6862300739814c600c
// src/api/middlewares/RateLimit.ts pruneRateLimits (the "rate-limit-prune" row in
// workers/api/src/jobs.ts: every minute, 5s slice).
//
// Native rate limiting already prunes lazily: Operations/RateWindows.cs starts a one-minute timer
// whose callback sweeps the in-memory buckets and calls StoredRateWindows.PruneAsync
// (DELETE FROM dbo.rate_windows WHERE expires_at <= SYSUTCDATETIME()). This worker therefore does
// NOT duplicate that work. It only drains the legacy upstream dbo.rate_limits table (0001_schema.sql),
// which native code never writes but imported databases may still hold; the upstream job's exact
// DELETE ... WHERE expires_at <= now. The one in-process gate makes overlapping ticks a no-op.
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

public sealed class RateLimitPruneWorker(IServiceScopeFactory scopes, ILogger<RateLimitPruneWorker> logger) : BackgroundService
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
            using var scope = scopes.CreateScope();
            var ef = scope.ServiceProvider.GetRequiredService<SpacebarDbContext>();
            var now = DateTime.UtcNow;
            await ef.RateLimits.Where(limit => limit.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        }
        finally { Interlocked.Exchange(ref gate, 0); }
    }
}
