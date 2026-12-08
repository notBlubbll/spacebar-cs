// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

// One physical SQL session per replicated host, regardless of the number of WebSockets. Shared device locks
// prevent a closing socket on host A from marking an active device on host B offline or revoking its voice ticket.
internal sealed class GatewayDeviceLocks(IConfiguration config, SpacebarEvents events) : IDisposable
{
    internal sealed record Lease(string Key, long Generation);
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string,int> counts = new(StringComparer.Ordinal);
    private SqlConnection? connection;
    private long generation;

    internal async Task<Lease> Acquire(long user, string session, CancellationToken ct)
    {
        var key = $"spacebar:gateway:device:{user}:{session}";
        await gate.WaitAsync(ct);
        try
        {
            if (connection?.State != System.Data.ConnectionState.Open)
            {
                Reset();
                // Session-owned locks must be dropped on connection failure, not retained in a connection pool.
                var options = new SqlConnectionStringBuilder(config.GetConnectionString("Spacebar")) { Pooling = false, ConnectRetryCount = 0 };
                connection = new SqlConnection(options.ConnectionString);
                await connection.OpenAsync(ct);
                connection.StateChange += Changed;
            }
            if (!counts.TryGetValue(key,out int count) && await Lock(key,"Shared",5000,ct) < 0)
                throw new IOException("Could not acquire gateway device lease");
            counts[key] = count+1;
            return new(key,generation);
        }
        catch { Reset(); throw; }
        finally { gate.Release(); }
    }

    internal async Task Release(Lease lease, Func<Task> lastSocket)
    {
        // Releasing a lease cannot depend on the aborted request token.
        await gate.WaitAsync();
        try
        {
            if (lease.Generation != generation || !counts.TryGetValue(lease.Key,out int count)) return;
            if (count > 1) { counts[lease.Key] = count-1; return; }
            counts.Remove(lease.Key);
            await Unlock(lease.Key);
            if (await Lock(lease.Key,"Exclusive",0,CancellationToken.None) < 0) return;
            try { await lastSocket(); }
            finally { await Unlock(lease.Key); }
        }
        catch { Reset(); throw; }
        finally { gate.Release(); }
    }

    private async Task<int> Lock(string key,string mode,int timeout,CancellationToken ct)
    {
        using var cmd = AccountSql.Command(connection!,"""
            DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode=@mode,@LockOwner='Session',@LockTimeout=@timeout,@DbPrincipal='public'; SELECT @r
            """, null,("key",key),("mode",mode),("timeout",timeout));
        cmd.CommandTimeout = 10;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private async Task Unlock(string key)
    {
        using var cmd = AccountSql.Command(connection!,"""
            DECLARE @r int; EXEC @r=sys.sp_releaseapplock @Resource=@key,@LockOwner='Session',@DbPrincipal='public'; SELECT @r
            """, null,("key",key));
        cmd.CommandTimeout = 5;
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) < 0) throw new IOException("Lost gateway device lease");
    }

    private void Changed(object sender, StateChangeEventArgs change)
    {
        if (change.CurrentState is System.Data.ConnectionState.Broken or System.Data.ConnectionState.Closed) events.SignalGap();
    }

    private void Reset()
    {
        generation++;
        if (counts.Count != 0) { counts.Clear(); events.SignalGap(); }
        if (connection == null) return;
        connection.StateChange -= Changed;
        connection.Dispose(); connection = null;
    }

    public void Dispose() { gate.Wait(); try { Reset(); } finally { gate.Release(); } }
}
