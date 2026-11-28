// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;

namespace Spacebar.Server;

internal readonly record struct RateIdentity(long UserId, long Rights, bool Bot)
{
    internal bool Exempt => (Rights & (1L | (1L << 9))) != 0; // OPERATOR or BYPASS_RATE_LIMITS
}

internal readonly record struct RateHeader(string Bucket, int Limit, int Remaining, long ResetMillis, long AfterSeconds, bool Global);

// All acquisition, expiry, reservations and completion charging share one short lock. Never hold it
// across authentication, a handler, logging, or network I/O. The cache contains no credentials.
internal sealed class RateWindows : IDisposable
{
    private readonly record struct Actor(long User, IPAddress? Address);
    private readonly record struct Key(RateScope Scope, Actor Actor, string Path, long Major);
    internal sealed class Counter(long expiry, long window)
    {
        internal long Expires = expiry;
        internal readonly long Window = window;
        internal long Hits;
        internal int InFlight;
    }
    internal sealed class Admission
    {
        internal RateHeader Header;
        internal bool Rejected;
        internal Counter? Error;
        internal Counter? Registration;
    }

    private readonly Dictionary<Key, Counter> buckets = [];
    private readonly Lock gate = new();
    private readonly TimeProvider clock;
    private readonly long origin;
    private readonly ITimer? timer;
    private long lastSweep = -TimeSpan.TicksPerSecond;
    internal RatePolicy Policy { get; }

    internal RateWindows(RatePolicy policy, TimeProvider clock)
    {
        Policy = policy;
        this.clock = clock;
        origin = clock.GetTimestamp();
        if (policy.Enabled)
            timer = clock.CreateTimer(_ => { lock (gate) Sweep(Now); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private long Now => clock.GetElapsedTime(origin).Ticks;
    internal int BucketCount { get { lock (gate) return buckets.Count; } }

    private void Sweep(long now)
    {
        foreach (var (key, counter) in buckets)
            if (counter.InFlight == 0 && counter.Expires <= now) buckets.Remove(key);
        lastSweep = now;
    }

    internal Admission Begin(IPAddress? peer, RateIdentity? identity, string method, string label, RateScope? route, long major)
    {
        var ip = new Actor(0, peer?.IsIPv4MappedToIPv6 == true ? peer.MapToIPv4() : peer ?? IPAddress.Loopback);
        var actor = identity is { } user ? new Actor(user.UserId, null) : ip;
        var result = new Admission();
        lock (gate)
        {
            long now = Now;
            Visit(RateScope.Ip, ip);
            if (!result.Rejected) Visit(RateScope.Global, actor);
            if (!result.Rejected) Visit(RateScope.Error, ip);
            if (!result.Rejected && route.HasValue) Visit(route.Value, route == RateScope.Register ? ip : actor);
            return result;

            void Visit(RateScope scope, Actor executor)
            {
                bool resource = scope is RateScope.Guild or RateScope.Webhook or RateScope.Channel;
                var key = new Key(scope, executor, resource ? label : "", resource ? major : 0);
                var rule = Policy[scope];
                int limit = rule.Limit(method, identity?.Bot == true);
                if (!buckets.TryGetValue(key, out var counter))
                {
                    if (buckets.Count >= Policy.Capacity && now - lastSweep >= TimeSpan.TicksPerSecond) Sweep(now);
                    if (buckets.Count >= Policy.Capacity)
                    {
                        result.Rejected = true;
                        result.Header = Header("capacity", 1, 0, TimeSpan.TicksPerSecond, global: true);
                        return;
                    }
                    counter = new(now + rule.Window.Ticks, rule.Window.Ticks);
                    buckets.Add(key, counter);
                }
                Renew(counter, now);
                long consumed = counter.Hits + (scope == RateScope.Register ? counter.InFlight : 0);
                if (consumed >= limit)
                {
                    result.Rejected = true;
                    // Upstream adds one whole window for another blocked attempt. Pending-only
                    // registration contention must not create a penalty if registration fails.
                    if (counter.Hits >= limit)
                        counter.Expires = Math.Min(counter.Expires, long.MaxValue - counter.Window) + counter.Window;
                }
                else if (scope == RateScope.Error)
                {
                    counter.InFlight++;
                    result.Error = counter;
                }
                else if (scope == RateScope.Register)
                {
                    counter.InFlight++;
                    result.Registration = counter;
                    consumed++;
                }
                else
                {
                    counter.Hits++;
                    consumed++;
                }
                string name = resource ? scope.ToString().ToLowerInvariant() + ":" + label : scope.ToString().ToLowerInvariant();
                result.Header = Header(name, limit, (int)Math.Max(0, limit - consumed), counter.Expires - now, scope is RateScope.Ip or RateScope.Global);
            }
        }
    }

    private RateHeader Header(string name, int limit, int remaining, long ticks, bool global)
    {
        long seconds = ticks > 0 ? 1 + (ticks - 1) / TimeSpan.TicksPerSecond : 0;
        long millis = clock.GetUtcNow().ToUnixTimeMilliseconds() + ticks / TimeSpan.TicksPerMillisecond;
        return new(name, limit, remaining, millis, seconds, global);
    }

    private static void Renew(Counter counter, long now)
    {
        if (counter.Expires > now) return;
        counter.Hits = 0;
        counter.Expires = now + counter.Window;
    }

    internal void Finish(Admission admission, int? completedStatus)
    {
        lock (gate)
        {
            Complete(admission.Error, completedStatus >= 400);
            Complete(admission.Registration, completedStatus is >= 200 and < 300);
            admission.Error = admission.Registration = null;
        }

        void Complete(Counter? counter, bool charge)
        {
            if (counter is null) return;
            counter.InFlight--;
            if (!charge) return;
            long now = Now;
            Renew(counter, now);
            if (counter.Hits++ == 0) counter.Expires = now + counter.Window;
        }
    }

    public void Dispose() => timer?.Dispose();
}
