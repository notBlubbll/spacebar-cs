// SPDX-License-Identifier: AGPL-3.0-or-later
// Cross-process background-job lease over dbo.job_leases (0072_job_leases.sql).
//
// discord-oss wraps each entry of workers/api/src/jobs.ts in pg_try_advisory_xact_lock, so two job
// hosts cannot run the same job at once. SQL Server's sp_getapplock is session-scoped, not tied to
// the work a BackgroundService does after its transaction commits, so the durable form is a row:
// the owner writes its identity and an expiry, and every other host skips while that row is live.
//
// Acquire is one short serializable transaction: a range lock on the job name makes concurrent
// first-time inserts serialize, an expired row is taken over in place, and a live row is left
// alone. The returned handle is renewed by the caller (Renew) for work that outlives its TTL; a
// crashed owner simply stops renewing and the next tick takes the lease over after expiry.
using System.Data;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public sealed class JobLease(SpacebarDatabase database, IConfiguration configuration)
{
    internal static readonly string Owner =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    // The default TTL is one long sweep. Callers pass their own cadence; this is the fallback for
    // a job that does not know it, and the contract can shorten it.
    internal TimeSpan DefaultTtl => TimeSpan.FromSeconds(Math.Max(1,
        configuration.GetValue<double?>("Spacebar:Operations:JobLeaseSeconds") ?? 300));

    internal async Task<JobLeaseHandle?> TryAcquireAsync(string job, TimeSpan ttl, CancellationToken ct)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(ttl.TotalSeconds));
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        bool acquired;
        await using (var probe = AccountSql.Command(db, """
            SELECT expires_at FROM dbo.job_leases WITH (UPDLOCK, HOLDLOCK) WHERE [name]=@name;
            """, tx, ("name", job)))
        {
            var expiry = await probe.ExecuteScalarAsync(ct);
            if (expiry is null or DBNull)
            {
                await using var insert = AccountSql.Command(db, """
                    INSERT INTO dbo.job_leases ([name],[owner],acquired_at,expires_at,runs)
                    VALUES (@name,@owner,SYSUTCDATETIME(),DATEADD(second,@ttl,SYSUTCDATETIME()),1);
                    """, tx, ("name", job), ("owner", Owner), ("ttl", seconds));
                await insert.ExecuteNonQueryAsync(ct);
                acquired = true;
            }
            else if (Convert.ToDateTime(expiry) <= DateTime.UtcNow)
            {
                await using var take = AccountSql.Command(db, """
                    UPDATE dbo.job_leases
                    SET [owner]=@owner, acquired_at=SYSUTCDATETIME(),
                        expires_at=DATEADD(second,@ttl,SYSUTCDATETIME()), runs=runs+1
                    WHERE [name]=@name AND expires_at<=SYSUTCDATETIME();
                    """, tx, ("name", job), ("owner", Owner), ("ttl", seconds));
                acquired = await take.ExecuteNonQueryAsync(ct) == 1;
            }
            else acquired = false;
        }
        await tx.CommitAsync(ct);
        return acquired ? new JobLeaseHandle(database, job, seconds) : null;
    }
}

// A held lease. Dispose does not release it: the TTL is the cadence guard, so the next tick of any
// host can run only after it expires. Renew extends the expiry while slow work is still running.
internal sealed class JobLeaseHandle(SpacebarDatabase database, string job, int seconds) : IAsyncDisposable
{
    private int disposed;

    internal async Task<bool> RenewAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref disposed) != 0) return false;
        await using var db = await database.OpenAsync(ct);
        await using var renew = AccountSql.Command(db, """
            UPDATE dbo.job_leases SET expires_at=DATEADD(second,@ttl,SYSUTCDATETIME())
            WHERE [name]=@name AND [owner]=@owner AND expires_at>SYSUTCDATETIME();
            """, null, ("name", job), ("owner", JobLease.Owner), ("ttl", seconds));
        return await renew.ExecuteNonQueryAsync(ct) == 1;
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref disposed, 1);
        return ValueTask.CompletedTask;
    }
}
