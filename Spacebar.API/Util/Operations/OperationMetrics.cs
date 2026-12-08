// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Spacebar.Server;

internal sealed class OperationMetrics
{
    // Pinned src/util/monitoring/Monitoring.ts histogram boundaries, in seconds.
    private static readonly double[] Bounds = [0, .001, .005, .01, .025, .05, .1, .2, .3, .4, .5, .75, 1, 1.25, 1.5, 2, 2.5, 3, 3.5, 4, 4.5, 5, 10];
    private const int MaxSeries = 4096;
    private readonly record struct Labels(string Path, string Method, string Status);
    private static readonly Labels Overflow = new("overflow", "OTHER", "other");
    private sealed class Series
    {
        internal long[] Buckets = new long[Bounds.Length + 1];
        internal long Count;
        internal double Seconds;
        internal Series Snapshot() => new() { Buckets = (long[])Buckets.Clone(), Count = Count, Seconds = Seconds };
    }

    private readonly Lock gate = new();
    private readonly Dictionary<Labels, Series> series = [];
    private long aborted;
    private long inProgress;
    internal void Begin() => Interlocked.Increment(ref inProgress);

    internal void Finish(string allowlistedPath, string allowlistedMethod, int? status, TimeSpan elapsed)
    {
        Interlocked.Decrement(ref inProgress);
        if (status is null) { Interlocked.Increment(ref aborted); return; }
        string code = string.IsNullOrEmpty(ReasonPhrases.GetReasonPhrase(status.Value)) ? "other" : status.Value.ToString(CultureInfo.InvariantCulture);
        var key = new Labels(allowlistedPath, allowlistedMethod, code);
        double seconds = Math.Max(0, elapsed.TotalSeconds);
        int bin = Array.BinarySearch(Bounds, seconds);
        if (bin < 0) bin = ~bin;
        lock (gate)
        {
            if (series.Count >= MaxSeries && !series.ContainsKey(key)) key = Overflow;
            if (!series.TryGetValue(key, out var sample)) series.Add(key, sample = new());
            sample.Buckets[bin]++;
            sample.Count++;
            sample.Seconds += seconds;
        }
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\"", "\\\"");

    internal string Scrape(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        KeyValuePair<Labels, Series>[] snapshot;
        lock (gate) snapshot = series.Select(kv => KeyValuePair.Create(kv.Key, kv.Value.Snapshot())).ToArray();
        var text = new StringBuilder();
        void Describe(string name, string description, string type) => text.Append("# HELP ").Append(name).Append(' ').Append(description).Append('\n')
            .Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        void Single(string name, string description, string type, double value)
        {
            Describe(name, description, type);
            text.Append(name).Append(' ').Append(Number(value)).Append('\n');
        }
        static string Tags(Labels key) => $"path=\"{Escape(key.Path)}\",method=\"{key.Method}\",status_code=\"{key.Status}\"";

        Describe("spacebar_http_request_total", "Completed HTTP requests.", "counter");
        foreach (var (key, result) in snapshot)
            text.Append("spacebar_http_request_total{").Append(Tags(key)).Append("} ").Append(result.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');

        Describe("spacebar_http_duration", "HTTP request duration in seconds.", "histogram");
        foreach (var (key, result) in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            string tags = Tags(key);
            long cumulative = 0;
            for (int i = 0; i < result.Buckets.Length; i++)
            {
                cumulative += result.Buckets[i];
                text.Append("spacebar_http_duration_bucket{").Append(tags).Append(",le=\"").Append(i == Bounds.Length ? "+Inf" : Number(Bounds[i]))
                    .Append("\"} ").Append(cumulative.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            text.Append("spacebar_http_duration_sum{").Append(tags).Append("} ").Append(Number(result.Seconds)).Append('\n');
            text.Append("spacebar_http_duration_count{").Append(tags).Append("} ").Append(result.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        Single("spacebar_http_requests_in_progress", "HTTP requests currently executing.", "gauge", Interlocked.Read(ref inProgress));
        Single("spacebar_http_requests_aborted_total", "Requests abandoned by their client.", "counter", Interlocked.Read(ref aborted));
        using var process = Process.GetCurrentProcess();
        Single("spacebar_process_cpu_seconds_total", "CPU time consumed by the native server in seconds.", "counter", process.TotalProcessorTime.TotalSeconds);
        Single("spacebar_process_resident_memory_bytes", "Resident process working set in bytes.", "gauge", process.WorkingSet64);
        Single("spacebar_dotnet_managed_memory_bytes", "Estimated managed memory currently allocated in bytes.", "gauge", GC.GetTotalMemory(false));
        return text.ToString();
    }
}
