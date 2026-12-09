// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac3 src/api/util/utility/statusMetrics.ts: 5-minute response-time buckets,
// reservoir-sampled to 2000 values, flushed as (bucket_at, requests, median_ms) and aggregated
// into day/week/month charts. Samples live in dbo.api_response_metrics (0037) because
// dbo.status_metrics is the per-component uptime table and cannot hold this row shape.
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class StatusMetrics
{
    internal const int DefaultBucketMs = 5 * 60 * 1000;
    // Native test overrides (Spacebar:Status:MetricsBucketSeconds / MetricsRotationSeconds) so a
    // contract can observe the idle rotation flush without waiting five minutes. Defaults match
    // statusMetrics.ts (METRIC_BUCKET_MS and the 60 s startStatusMetrics interval).
    private static long bucketMs = DefaultBucketMs;
    private static long rotationMs = 60_000;
    private static int configured;
    private static long BucketMs => Interlocked.Read(ref bucketMs);
    private const int SampleLimit = 2000;
    private const long RetentionMs = 32L * 24 * 60 * 60 * 1000;
    private const long PruneEveryMs = 60L * 60 * 1000;

    private static readonly ConcurrentDictionary<long, Bucket> Buckets = new();
    private static long lastPrune;

    internal readonly record struct Point(string At, int? Ms);
    internal readonly record struct Chart(string Period, long IntervalMs, int? AverageMs, Point[] Points);

    /// <summary>recordApiResponseTime: skip OPTIONS and /status, /science, /metrics, /track.</summary>
    internal static bool Timed(HttpRequest request)
    {
        if (HttpMethods.IsOptions(request.Method)) return false;
        var path = request.Path.Value ?? "";
        // Upstream mounts recordApiResponseTime on the /api router only (Server.ts api.use), so
        // top-level pages (/blog, /support, /static, ...) are never timed. ApiVersionPath has
        // already folded /api/v9 into /api.
        if (path != "/api" && !path.StartsWith("/api/", StringComparison.Ordinal)) return false;
        path = path.Length == 4 ? "/" : path[4..];
        return path is not ("/status" or "/science" or "/metrics" or "/track")
            && !path.StartsWith("/status/", StringComparison.Ordinal)
            && !path.StartsWith("/science/", StringComparison.Ordinal)
            && !path.StartsWith("/metrics/", StringComparison.Ordinal)
            && !path.StartsWith("/track/", StringComparison.Ordinal);
    }

    /// <summary>Middleware body. Registered from MapStatus so Program.cs stays untouched.</summary>
    internal static async Task Observe(HttpContext http, RequestDelegate next)
    {
        if (!Timed(http.Request)) { await next(http); return; }
        Configure(http);
        App.Seen(http);
        EnsureRotation();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { await next(http); }
        finally
        {
            // statusMetrics.ts hooks res.on("finish"): an aborted request never finishes, so its
            // elapsed time is not recorded.
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (!http.RequestAborted.IsCancellationRequested && ms >= 0 && ms < 60_000)
                Observe(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ms);
        }
    }

    internal static void Observe(long nowMs, double elapsedMs)
    {
        var start = nowMs / BucketMs * BucketMs;
        Buckets.GetOrAdd(start, static s => new Bucket(s)).Add(elapsedMs);
        FlushDue(nowMs);
    }

    /// <summary>statusMetrics.ts aggregateMetrics. Empty windows keep null points and a null average.</summary>
    internal static Chart Aggregate(IReadOnlyList<(DateTime BucketAt, int Requests, int MedianMs)> rows, string period, long nowMs)
    {
        var (span, step) = Period(period);
        var end = nowMs / step * step + step;
        var first = end - span;
        int count = (int)(span / step);
        var requests = new long[count];
        var weighted = new long[count];
        long totalRequests = 0, totalWeighted = 0;
        foreach (var row in rows)
        {
            if (row.Requests <= 0) continue;
            var at = new DateTimeOffset(DateTime.SpecifyKind(row.BucketAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            if (at < first || at >= end) continue;
            int slot = (int)((at - first) / step);
            if ((uint)slot >= (uint)count) continue;
            requests[slot] += row.Requests;
            weighted[slot] += (long)row.MedianMs * row.Requests;
            totalRequests += row.Requests;
            totalWeighted += (long)row.MedianMs * row.Requests;
        }
        var points = new Point[count];
        for (int i = 0; i < count; i++)
            points[i] = new(Iso(first + i * step), requests[i] == 0 ? null : (int)Math.Round((double)weighted[i] / requests[i]));
        return new(period, step, totalRequests == 0 ? null : (int)Math.Round((double)totalWeighted / totalRequests), points);
    }

    internal static async Task<Chart> LoadAsync(SpacebarDatabase database, string period, CancellationToken ct)
    {
        // statusMetrics.ts getStatusMetrics reads the stored buckets only: the bucket still open in
        // this process is not flushed (or shown) until the next rotate closes it.
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (span, step) = Period(period);
        var end = now / step * step + step;
        var from = DateTimeOffset.FromUnixTimeMilliseconds(end - span).UtcDateTime;
        var to = DateTimeOffset.FromUnixTimeMilliseconds(end).UtcDateTime;
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            "SELECT bucket_at, requests, median_ms FROM dbo.api_response_metrics WHERE bucket_at>=@from AND bucket_at<=@to;",
            null, ("from", from), ("to", to));
        var rows = new List<(DateTime, int, int)>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetDateTime(0), reader.GetInt32(1), reader.GetInt32(2)));
        return Aggregate(rows, period, now);
    }

    private static (long Span, long Step) Period(string name) => name switch
    {
        "week" => (7L * 24 * 60 * 60 * 1000, 60L * 60 * 1000),
        "month" => (30L * 24 * 60 * 60 * 1000, 6L * 60 * 60 * 1000),
        _ => (24L * 60 * 60 * 1000, BucketMs)
    };

    private static string Iso(long unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static int flushing;
    private static readonly Lock RotationGate = new();
    private static Timer? rotation;

    /// <summary>statusMetrics.ts startStatusMetrics: rotate once a minute so a closed bucket is
    /// flushed even when no request arrives after it. Started lazily from the first timed request;
    /// the flush no-ops until a database is known.</summary>
    private static void Configure(HttpContext http)
    {
        if (Volatile.Read(ref configured) == 1) return;
        var config = http.RequestServices.GetService<IConfiguration>();
        Interlocked.Exchange(ref bucketMs, (long)Math.Round(Math.Max(0.1, config?.GetValue<double?>("Spacebar:Status:MetricsBucketSeconds") ?? 300) * 1000));
        Interlocked.Exchange(ref rotationMs, (long)Math.Round(Math.Max(0.05, config?.GetValue<double?>("Spacebar:Status:MetricsRotationSeconds") ?? 60) * 1000));
        Volatile.Write(ref configured, 1);
    }

    private static void EnsureRotation()
    {
        if (rotation is not null) return;
        lock (RotationGate)
        {
            long period = Interlocked.Read(ref rotationMs);
            rotation ??= new Timer(
                _ =>
                {
                    try { FlushDue(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); }
                    catch (Exception error) { Console.Error.WriteLine("[Status] Could not save API response times: " + error.Message); }
                },
                null, period, period);
        }
    }

    private static void FlushDue(long nowMs)
    {
        if (!Buckets.Keys.Any(start => start + BucketMs <= nowMs)) return;
        if (Interlocked.CompareExchange(ref flushing, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await FlushAsync(App.Database, CancellationToken.None, force: false); }
            catch (Exception error) { Console.Error.WriteLine("[Status] Could not save API response times: " + error.Message); }
            finally { Interlocked.Exchange(ref flushing, 0); }
        });
    }

    internal static async Task FlushAsync(SpacebarDatabase? database, CancellationToken ct, bool force)
    {
        if (database is null) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var due = new List<Bucket>();
        foreach (var (start, bucket) in Buckets)
            if (force || start + BucketMs <= now)
                if (Buckets.TryRemove(start, out var removed)) due.Add(removed);
        if (due.Count == 0) return;
        try
        {
            await using var db = await database.OpenAsync(ct);
            foreach (var bucket in due)
            {
                var summary = bucket.Summary();
                if (summary.Requests == 0) continue;
                long id = App.Snowflakes?.Next() ?? summary.Start;
                await using var insert = AccountSql.Command(db, """
                    INSERT INTO dbo.api_response_metrics (id, bucket_at, requests, median_ms) VALUES (@id, @at, @requests, @median);
                    """, null,
                    ("id", id),
                    ("at", DateTimeOffset.FromUnixTimeMilliseconds(summary.Start).UtcDateTime),
                    ("requests", summary.Requests),
                    ("median", summary.MedianMs));
                await insert.ExecuteNonQueryAsync(ct);
            }
            if (now - Interlocked.Read(ref lastPrune) > PruneEveryMs)
            {
                Interlocked.Exchange(ref lastPrune, now);
                var cutoff = DateTimeOffset.FromUnixTimeMilliseconds(now - RetentionMs).UtcDateTime;
                await using var prune = AccountSql.Command(db, "DELETE FROM dbo.api_response_metrics WHERE bucket_at<@cutoff;", null, ("cutoff", cutoff));
                await prune.ExecuteNonQueryAsync(ct);
            }
        }
        catch
        {
            // A failed flush must not drop the samples; the next flush retries them.
            foreach (var bucket in due) Buckets.AddOrUpdate(bucket.Start, bucket, (_, existing) => { existing.Merge(bucket); return existing; });
            throw;
        }
    }

    /// <summary>Resolved once, from the first status request. Program.cs is not edited.</summary>
    private static class App
    {
        private static SpacebarDatabase? database;
        internal static SpacebarSnowflake? Snowflakes { get; private set; }
        internal static SpacebarDatabase? Database => database;

        internal static void Initialize(IServiceProvider services)
        {
            database ??= services.GetService<SpacebarDatabase>();
            Snowflakes ??= services.GetService<SpacebarSnowflake>();
        }

        internal static void Seen(HttpContext http)
        {
            if (database is null || Snowflakes is null) Initialize(http.RequestServices);
        }
    }

    internal static void Bind(HttpContext http) => App.Seen(http);

    /// <summary>Resolved once from the host's services when the status routes are mapped, not per request.</summary>
    internal static void Initialize(IServiceProvider services) => App.Initialize(services);

    /// <summary>Reservoir sample matching ResponseTimeBucket: every request counts, at most 2000 samples.</summary>
    private sealed class Bucket(long start)
    {
        private readonly Lock gate = new();
        private readonly List<double> samples = new(Math.Min(SampleLimit, 64));
        private int requests;
        internal long Start => start;

        internal void Add(double ms)
        {
            lock (gate)
            {
                requests++;
                if (samples.Count < SampleLimit) samples.Add(ms);
                else
                {
                    int slot = Random.Shared.Next(requests);
                    if (slot < SampleLimit) samples[slot] = ms;
                }
            }
        }

        internal void Merge(Bucket other)
        {
            lock (gate)
            {
                double[] taken;
                int count;
                lock (other.gate) { taken = [.. other.samples]; count = other.requests; }
                requests += count;
                foreach (var sample in taken)
                {
                    if (samples.Count < SampleLimit) samples.Add(sample);
                }
            }
        }

        internal (long Start, int Requests, int MedianMs) Summary()
        {
            lock (gate)
            {
                var copy = samples.ToArray();
                Array.Sort(copy);
                double median = copy.Length == 0 ? 0
                    : copy.Length % 2 == 1 ? copy[copy.Length / 2]
                    : (copy[copy.Length / 2 - 1] + copy[copy.Length / 2]) / 2;
                return (start, requests, (int)Math.Round(median));
            }
        }
    }
}