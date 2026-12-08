// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

// SQL-backed rate windows. dbo.rate_windows (Database/0029_rate_policy.sql) holds one row per
// "<executor>:<limiter>:<bucket>" key, so every process sharing the database enforces ONE window
// per limiter: upstream's PersistedWindow behaviour (src/api/middlewares/RateLimit.ts). Only the
// limiters whose window reaches a minute, plus the success-charged registration limiter, touch the
// table; the error limiter and the sub-minute windows stay in memory (Operations/RateWindows.cs).
// Every mutation is a single MERGE ... OUTPUT statement, so hits, the over-budget flag and the
// expiry move atomically under contention from any number of processes.
internal sealed class StoredRateWindows
{
    private readonly SpacebarDatabase database;

    internal StoredRateWindows(SpacebarDatabase database) => this.database = database;

    internal static string Key(string executor, string limiter, string bucket) => $"{executor}:{limiter}:{bucket}";

    // Atomic check-and-charge. The MERGE's first matching branch decides what this call means:
    //   1. an expired window restarts: one hit, not over budget;
    //   2. an over-budget window counts nothing more -- each blocked attempt pushes the expiry one
    //      whole window further, exactly like the in-memory limiter (RateLimit.ts:103-105);
    //   3. otherwise the hit is counted, and the row turns over-budget one hit past the limit;
    //   4. an absent row starts a fresh window.
    // A returned hit count at or below the limit admits the caller; anything over it rejects.
    internal async Task<StoredWindow> ChargeAsync(string key, string executor, int limit, int windowSeconds, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var command = AccountSql.Command(db, """
            -- One WHEN MATCHED only. This LocalDB rejects a MERGE that updates from more than one
            -- WHEN MATCHED clause ("cannot appear more than once in a UPDATE clause").
            MERGE dbo.rate_windows AS target
            USING (SELECT @key AS [key]) AS source ON target.[key] = source.[key]
            WHEN MATCHED THEN
                UPDATE SET
                    hits = CASE
                        WHEN target.expires_at <= SYSUTCDATETIME() THEN 1
                        WHEN target.blocked = 1 THEN target.hits
                        ELSE target.hits + 1 END,
                    blocked = CASE
                        WHEN target.expires_at <= SYSUTCDATETIME() THEN 0
                        WHEN target.blocked = 1 THEN 1
                        WHEN target.hits + 1 > @limit THEN 1
                        ELSE 0 END,
                    expires_at = CASE
                        WHEN target.expires_at <= SYSUTCDATETIME() THEN DATEADD(second, @window, SYSUTCDATETIME())
                        WHEN target.blocked = 1 THEN DATEADD(second, @window, target.expires_at)
                        ELSE target.expires_at END
            WHEN NOT MATCHED THEN
                INSERT ([key], executor_id, hits, blocked, expires_at)
                VALUES (@key, @executor, 1, 0, DATEADD(second, @window, SYSUTCDATETIME()))
            OUTPUT inserted.hits, inserted.blocked, inserted.expires_at;
            """, null, ("key", key), ("executor", executor), ("limit", limit), ("window", windowSeconds));
        command.CommandTimeout = 15;
        await using var rows = await command.ExecuteReaderAsync(ct);
        if (!await rows.ReadAsync(ct)) throw new InvalidOperationException("The rate window MERGE returned no row.");
        return new(rows.GetInt32(0), rows.GetBoolean(1), DateTime.SpecifyKind(rows.GetDateTime(2), DateTimeKind.Utc));
    }

    // Reading a window without charging it: the deferred success limiter checks here and charges
    // only when the request actually completes in the 2xx range (RateLimit.ts:138-144).
    internal async Task<StoredWindow?> PeekAsync(string key, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var command = AccountSql.Command(db, """
            SELECT hits, blocked, expires_at FROM dbo.rate_windows WHERE [key] = @key;
            """, null, ("key", key));
        command.CommandTimeout = 15;
        await using var rows = await command.ExecuteReaderAsync(ct);
        StoredWindow? window = await rows.ReadAsync(ct)
            ? new StoredWindow(rows.GetInt32(0), rows.GetBoolean(1), DateTime.SpecifyKind(rows.GetDateTime(2), DateTimeKind.Utc))
            : null;
        return window;
    }

    // A blocked attempt on a deferred limiter: no hit is counted, one window is added to the expiry.
    internal async Task PenaliseAsync(string key, int windowSeconds, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var command = AccountSql.Command(db, """
            UPDATE dbo.rate_windows SET expires_at = DATEADD(second, @window, expires_at)
            WHERE [key] = @key AND blocked = 1 AND expires_at > SYSUTCDATETIME();
            """, null, ("key", key), ("window", windowSeconds));
        command.CommandTimeout = 15;
        await command.ExecuteNonQueryAsync(ct);
    }

    internal async Task<int> PruneAsync(CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var command = AccountSql.Command(db, "DELETE FROM dbo.rate_windows WHERE expires_at <= SYSUTCDATETIME();", null);
        command.CommandTimeout = 60;
        return await command.ExecuteNonQueryAsync(ct);
    }
}

internal readonly record struct StoredWindow(int Hits, bool Blocked, DateTime ExpiresAt)
{
    internal bool Active => ExpiresAt > DateTime.UtcNow;
}