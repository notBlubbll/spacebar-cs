// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal readonly record struct RateIdentity(long UserId, long Rights, bool Bot)
{
    internal bool Exempt => (Rights & (1L | (1L << 9))) != 0; // OPERATOR or BYPASS_RATE_LIMITS
}

// All durations the wire sees are epoch SECONDS with three decimals (X-RateLimit-Reset is an epoch
// timestamp, Reset-After the seconds left in the window), never milliseconds.
internal readonly record struct RateHeader(string Bucket, int Limit, int Remaining, double ResetSeconds, double AfterSeconds, bool Global);

// All acquisition, expiry, reservations and completion charging share one short lock. Never hold it
// across authentication, a handler, logging, or network I/O. The cache contains no credentials.
internal sealed class RateWindows : IDisposable
{
    private readonly record struct Actor(string Executor);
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
        internal StoredCharge? Charge;
    }
    // A deferred (success-scoped) limiter's pending charge: the key to move when the request
    // completes with a 2xx status.
    internal readonly record struct StoredCharge(string Key, string Executor, int Limit, int Window);

    private readonly Dictionary<Key, Counter> buckets = [];
    private readonly Lock gate = new();
    private readonly TimeProvider clock;
    private readonly StoredRateWindows stored;
    private readonly long origin;
    private readonly ITimer? timer;
    private long lastSweep = -TimeSpan.TicksPerSecond;
    internal RatePolicy Policy { get; }

    internal RateWindows(RatePolicy policy, TimeProvider clock, StoredRateWindows stored)
    {
        Policy = policy;
        this.clock = clock;
        this.stored = stored;
        origin = clock.GetTimestamp();
        if (policy.Enabled)
            timer = clock.CreateTimer(_ => { lock (gate) Sweep(Now); _ = PruneAsync(); }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private long Now => clock.GetElapsedTime(origin).Ticks;
    internal int BucketCount { get { lock (gate) return buckets.Count; } }

    private void Sweep(long now)
    {
        foreach (var (key, counter) in buckets)
            if (counter.InFlight == 0 && counter.Expires <= now) buckets.Remove(key);
        lastSweep = now;
    }

    /// <summary>
    /// Check-and-charge one request. <paramref name="userExecutor"/> is the caller's executor id for
    /// user-scoped limiters (the account id, or the hashed address bucket when anonymous);
    /// <paramref name="ipExecutor"/> is the address-bucket id the onlyIp limiters always use.
    /// </summary>
    // Compatibility overload for callers that have no anonymous bucket (gateway identify).
    internal System.Threading.Tasks.ValueTask<Admission> BeginAsync(string userExecutor, string ipExecutor, string method, string label, bool bot, RateScope? route, long major, CancellationToken ct)
        => BeginAsync(userExecutor, ipExecutor, method, label, bot, route, major, null, ct);

    internal async System.Threading.Tasks.ValueTask<Admission> BeginAsync(string userExecutor, string ipExecutor, string method, string label, bool bot, RateScope? route, long major, string? bucket, CancellationToken ct)
    {
        var result = new Admission();
        var user = new Actor(userExecutor);
        var ip = new Actor(ipExecutor);
        // RateLimit.ts: the ip bucket is onlyAnonymous and the global bucket onlyUsers; the
        // error bucket is onlyIp and applies to everyone.
        if (userExecutor == ipExecutor) Visit(result, RateScope.Ip, ip, method, label, bot, major, bucket);
        else Visit(result, RateScope.Global, user, method, label, bot, major, bucket);
        if (!result.Rejected) Visit(result, RateScope.Error, ip, method, label, bot, major, bucket);
        if (!result.Rejected && route.HasValue)
        {
            var scope = route.Value;
            // Upstream's registration limiter and the suspended age-verification buckets are onlyIp
            // (anonymousRouteLimits); the detectable-executables download is one too. Every other
            // route limiter follows the user.
            var actor = scope is RateScope.Register or RateScope.AgeAppealStatus or RateScope.AgeWallet or RateScope.GamesDetectable or RateScope.ErrorProxy or RateScope.Ping or RateScope.Cap ? ip : user;
            if (Policy.Persisted(scope, bucket)) await VisitStoredAsync(result, scope, actor, method, label, bucket, bot, ct);
            else Visit(result, scope, actor, method, label, bot, major, bucket);
        }
        return result;
    }

    private void Visit(Admission result, RateScope scope, Actor actor, string method, string label, bool bot, long major, string? bucket)
    {
        // Guild/webhook/channel counters are keyed by the resource id; anonymousRouteLimits are
        // keyed by the path shape (upstream routeBucket), so two anonymous families never share.
        bool perRoute = scope is RateScope.Guild or RateScope.Webhook or RateScope.Channel || scope == RateScope.Anonymous;
        string path = scope == RateScope.Anonymous ? bucket ?? label : label;
        var key = new Key(scope, actor, perRoute ? path : "", perRoute ? major : 0);
        var rule = Policy.Rule(scope, bucket);
        int limit = rule.Limit(method, bot);
        lock (gate)
        {
            long now = Now;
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
            long consumed = counter.Hits + counter.InFlight;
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
            else
            {
                counter.Hits++;
                consumed++;
            }
            string name = perRoute ? RatePolicy.Limiter(scope) + ":" + path : RatePolicy.Limiter(scope);
            result.Header = Header(name, limit, (int)Math.Max(0, limit - consumed), counter.Expires - now, scope is RateScope.Ip or RateScope.Global or RateScope.Error);
        }
    }

    private async System.Threading.Tasks.ValueTask VisitStoredAsync(Admission result, RateScope scope, Actor actor, string method, string label, string? bucket, bool bot, CancellationToken ct)
    {
        var rule = Policy.Rule(scope, bucket);
        int limit = rule.Limit(method, bot);
        int window = (int)rule.Window.TotalSeconds;
        string limiter = RatePolicy.Limiter(scope);
        string windowLabel = scope == RateScope.Anonymous ? bucket ?? label : label;
        string name = scope == RateScope.Anonymous ? limiter + ":" + windowLabel : limiter;
        // Upstream's google-wallet entries name an explicit bucket ("age-wallet"), so start and
        // verify share one window per executor. The route label would split them into two windows,
        // so the two age buckets key their stored window on the limiter alone.
        string key = StoredRateWindows.Key(actor.Executor, limiter, scope is RateScope.AgeAppealStatus or RateScope.AgeWallet or RateScope.Identify ? "" : windowLabel);
        try
        {
            if (Policy.Deferred(scope))
            {
                // Check now, charge on a 2xx completion: an abandoned or failed request never
                // spends the caller's budget (RateLimit.ts:138-144).
                var seen = await stored.PeekAsync(key, ct);
                bool active = seen is { Active: true };
                int hits = active ? seen!.Value.Hits : 0;
                var expiry = active ? seen!.Value.ExpiresAt : DateTime.UtcNow.Add(rule.Window);
                if (hits >= limit)
                {
                    await stored.PenaliseAsync(key, window, ct);
                    result.Rejected = true;
                    result.Header = StoredHeader(name, limit, 0, expiry);
                    return;
                }
                result.Header = StoredHeader(name, limit, limit - hits, expiry);
                result.Charge = new(key, actor.Executor, limit, window);
                return;
            }
            var current = await stored.ChargeAsync(key, actor.Executor, limit, window, ct);
            result.Header = StoredHeader(name, limit, Math.Max(0, limit - current.Hits), current.ExpiresAt);
            if (current.Hits > limit) result.Rejected = true;
        }
        catch (SqlException)
        {
            // A stored-window outage must not fail the API: admit with an estimated header and keep
            // serving. The database being down takes the rest of the instance with it anyway.
            var expiry = DateTime.UtcNow.Add(rule.Window);
            result.Header = new(name, limit, limit, Epoch(expiry), rule.Window.TotalSeconds, false);
        }
    }

    internal async System.Threading.Tasks.ValueTask FinishAsync(Admission admission, int? completedStatus, CancellationToken ct)
    {
        var error = admission.Error;
        var charge = admission.Charge;
        admission.Error = null;
        admission.Charge = null;
        lock (gate) Complete(error, completedStatus >= 400);
        if (charge is { } pending && completedStatus is >= 200 and < 300)
        {
            try { await stored.ChargeAsync(pending.Key, pending.Executor, pending.Limit, pending.Window, ct); }
            catch (SqlException) { /* The window keeps its previous count; the account is created either way. */ }
        }
    }

    // The cancellation path cannot await SQL, and a cancelled request never completed successfully,
    // so a pending deferred charge is simply dropped.
    internal void Finish(Admission admission, int? completedStatus)
    {
        var error = admission.Error;
        admission.Error = null;
        admission.Charge = null;
        lock (gate) Complete(error, completedStatus >= 400);
    }

    private void Complete(Counter? counter, bool charge)
    {
        if (counter is null) return;
        counter.InFlight--;
        if (!charge) return;
        long now = Now;
        Renew(counter, now);
        if (counter.Hits++ == 0) counter.Expires = now + counter.Window;
    }

    private async System.Threading.Tasks.ValueTask PruneAsync()
    {
        try { await stored.PruneAsync(CancellationToken.None); }
        catch (SqlException) { /* The periodic sweep retries in a minute. */ }
    }

    private RateHeader Header(string name, int limit, int remaining, long ticks, bool global)
    {
        long seconds = ticks > 0 ? 1 + (ticks - 1) / TimeSpan.TicksPerSecond : 0;
        double reset = clock.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0 + ticks / (double)TimeSpan.TicksPerMillisecond;
        return new(name, limit, remaining, reset, seconds, global);
    }

    private static RateHeader StoredHeader(string name, int limit, int remaining, DateTime expiresAtUtc)
    {
        double after = Math.Max(0, (expiresAtUtc - DateTime.UtcNow).TotalSeconds);
        return new(name, limit, remaining, Epoch(expiresAtUtc), after, false);
    }

    private static double Epoch(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds() / 1000.0;

    private static void Renew(Counter counter, long now)
    {
        if (counter.Expires > now) return;
        counter.Hits = 0;
        counter.Expires = now + counter.Window;
    }

    public void Dispose() => timer?.Dispose();
}