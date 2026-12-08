// SPDX-License-Identifier: AGPL-3.0-or-later
// Background auto-archive of inactive threads.
// Port of discord-oss src/api/util/handlers/Thread.ts archiveInactiveThreadsOnce / startThreadArchiver
// (pin e9d908f3d373fe4b18621e6862300739814c600c, same body as 5ca66ac for this function).
// Schedule: first pass 10s after the host starts accepting traffic, then every 60s.
// A thread is archived when it is not channel-flag PINNED (bit 1) and
// now - max(last_message snowflake, archive_timestamp, create_timestamp)
// >= (auto_archive_duration || 4320) minutes. The claim update only matches a still-active row.
// THREAD_UPDATE is emitted after that claim commits. Started from MapChat, the same way poll
// expiry is, because Program.cs is owned by another worker.
using System.Globalization;
using System.Text.Json.Nodes;
using System.Transactions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class ChatEndpoints
{
    private const int ThreadArchiveBatch = 500;
    private const int PinnedChannelFlag = 1 << 1;
    private const int DefaultArchiveMinutes = 4320;

    private static void StartThreadArchiver(WebApplication app)
    {
        Task runner = Task.CompletedTask;
        app.Lifetime.ApplicationStarted.Register(() => runner = Task.Run(() => SweepThreads(app.Services, app.Lifetime.ApplicationStopping)));
        app.Lifetime.ApplicationStopped.Register(() => runner.GetAwaiter().GetResult());
    }

    private static async Task SweepThreads(IServiceProvider services, CancellationToken ct)
    {
        var database = services.GetRequiredService<SpacebarDatabase>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.ThreadArchiver");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(60));
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            do
            {
                try { await ArchiveInactiveThreads(services, database, log, ct); }
                catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e, "Thread auto-archive sweep failed"); }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }

    private static async Task ArchiveInactiveThreads(IServiceProvider services, SpacebarDatabase database, ILogger log, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        long after = 0;
        while (!ct.IsCancellationRequested)
        {
            var probe = new Request(services, db, ct);
            var page = await probe.Rows("""
                SELECT TOP (@take) id FROM dbo.channels
                WHERE type IN (10,11,12) AND id>@after AND JSON_VALUE(thread_metadata,'$.archived')='false'
                ORDER BY id
                """, row => row.GetInt64(0), ("@take", ThreadArchiveBatch), ("@after", after));
            if (page.Count == 0) return;
            foreach (var id in page)
            {
                after = id;
                if (ct.IsCancellationRequested) return;
                try
                {
                    var r = new Request(services, db, ct);
                    using (var tx = new TransactionScope(TransactionScopeOption.Required, new TransactionOptions
                        { IsolationLevel = IsolationLevel.ReadCommitted }, TransactionScopeAsyncFlowOption.Enabled))
                    {
                        db.EnlistTransaction(Transaction.Current);
                        if (await ClaimArchivedThread(r, id)) tx.Complete();
                    }
                    await r.FlushEvents();
                }
                catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning(e, "Could not auto-archive thread {Id}", id); }
            }
            if (page.Count < ThreadArchiveBatch) return;
        }
    }

    // Returns true only after this call flipped the row from active to archived.
    private static async Task<bool> ClaimArchivedThread(Request r, long id)
    {
        var locked = await r.Rows("""
            SELECT flags, last_message_id, thread_metadata
            FROM dbo.channels WITH (UPDLOCK, HOLDLOCK)
            WHERE id=@id AND type IN (10,11,12) AND JSON_VALUE(thread_metadata,'$.archived')='false'
            """, row => (Flags: row.GetInt32(0), Last: Long(row, 1), Meta: row.IsDBNull(2) ? null : row.GetString(2)), ("@id", id));
        if (locked.Count != 1) return false;
        var row = locked[0];
        if (row.Meta is not string metadata || (row.Flags & PinnedChannelFlag) != 0) return false;
        var meta = JsonNode.Parse(metadata) as JsonObject ?? new JsonObject();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long last = Math.Max(SnowflakeMillis(row.Last ?? 0), Math.Max(MetaMillis(meta, "archive_timestamp"), MetaMillis(meta, "create_timestamp")));
        if (now - last < (long)ArchiveMinutes(meta) * 60_000) return false;
        meta["archived"] = true;
        meta["archive_timestamp"] = DateTime.UtcNow;
        int claimed = await r.Execute("""
            UPDATE dbo.channels SET thread_metadata=@meta, flags=(flags & ~2)
            WHERE id=@id AND type IN (10,11,12) AND JSON_VALUE(thread_metadata,'$.archived')='false'
            """, ("@meta", meta.ToJsonString()), ("@id", id));
        if (claimed == 0) return false;
        var channel = await r.FindChannel(id);
        if (channel == null) return true;
        var payload = await ThreadUpdatePayload(r, id);
        if (payload != null) r.Notify(channel, "THREAD_UPDATE", payload);
        return true;
    }

    // Channel JSON for THREAD_UPDATE. GuildEndpoints.ChannelRow is private and needs an HTTP user,
    // so the worker selects the same public columns and lets GuildStore decode ids and thread_metadata.
    private static async Task<GuildRow?> ThreadUpdatePayload(Request r, long id)
    {
        var store = new GuildStore(r.Db, null, r.Ct);
        return (await store.Rows("""
            SELECT c.id,c.guild_id,c.parent_id,c.name,c.type,c.owner_id,c.last_message_id,c.flags,
                c.rate_limit_per_user,c.thread_metadata,c.applied_tags,c.member_count,c.message_count,c.total_message_sent,c.nsfw
            FROM dbo.channels c WHERE c.id=@c
            """, ("c", id))).FirstOrDefault();
    }

    private static long SnowflakeMillis(long id) => id > 0 ? (id >> 22) + Epoch : 0;

    private static int ArchiveMinutes(JsonObject meta)
    {
        switch (meta["auto_archive_duration"])
        {
            case JsonValue v when v.TryGetValue<int>(out var n) && n > 0: return n;
            case JsonValue v when v.TryGetValue<long>(out var wide) && wide > 0 && wide <= int.MaxValue: return (int)wide;
            case JsonValue v when v.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0:
                return parsed;
            default: return DefaultArchiveMinutes;
        }
    }

    private static long MetaMillis(JsonObject meta, string key)
    {
        switch (meta[key])
        {
            case JsonValue v when v.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed):
                return parsed.ToUnixTimeMilliseconds();
            case JsonValue v when v.TryGetValue<DateTime>(out var date):
                return new DateTimeOffset(DateTime.SpecifyKind(date, date.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : date.Kind)).ToUnixTimeMilliseconds();
            default: return 0;
        }
    }
}
