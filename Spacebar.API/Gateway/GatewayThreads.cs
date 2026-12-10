// SPDX-License-Identifier: AGPL-3.0-or-later
// Thread list sync for op 14, after discord-oss e9d908f3 src/gateway/util/ThreadSync.ts.
// The reference sends THREAD_LIST_SYNC for `threads: true` once per socket+guild and a
// THREAD_MEMBER_LIST_UPDATE per requested thread id (at most 10, 100 members each).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal sealed partial class GatewayState
{
    // Permission bit MANAGE_THREADS (1 << 34), used by ThreadSync.ts for private threads.
    private const ulong ManageThreads = 1UL << 34;

    private static bool IsThread(GuildRow channel) => channel.Int("type") is 10 or 11 or 12;

    private async Task<List<long>> ThreadIds(long guild)
    {
        var rows = await Rows("""
            SELECT id FROM dbo.channels WHERE guild_id=@g AND type IN (10,11,12)
              AND ISNULL(JSON_VALUE(thread_metadata,'$.archived'),'false')='false' ORDER BY id
            """, [], ("g", guild));
        return rows.Select(row => Convert.ToInt64(row["id"]!.ToString(), CultureInfo.InvariantCulture)).ToList();
    }

    private static long? ParentId(GuildRow thread) =>
        thread["parent_id"] is null ? null : thread.Id("parent_id");

    private async Task<HashSet<long>> JoinedThreads(long guild, long[] threadIds)
    {
        if (threadIds.Length == 0) return [];
        var rows = await Rows("""
            SELECT t.id FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx
            WHERE m.guild_id=@g AND m.id=@u
              AND t.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids) WITH(value nvarchar(32) '$'))
            """, [], ("g", guild), ("u", User), ("ids", JsonSerializer.Serialize(threadIds)));
        return rows.Select(row => Convert.ToInt64(row["id"]!.ToString(), CultureInfo.InvariantCulture)).ToHashSet();
    }

    // ThreadSync.ts syncThreadList: deduped per socket+guild, parent VIEW required, private threads
    // only for their members (or MANAGE_THREADS), then THREAD_LIST_SYNC with the visible threads,
    // the caller's thread-member rows and the most recent messages.
    private async Task SyncThreadList(long guild, Func<string, object, Task> send, SpacebarEvents.Subscription sub)
    {
        if (sub.SyncedThreadGuilds.Contains(guild)) return;
        if (!await EfGatewayReads.MemberExists(EfGatewayReads.Context(http), ct, guild, User)) return;
        sub.SyncedThreadGuilds.Add(guild);
        var request = new GuildRequest(http, store, User, http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        // ThreadSync.ts loads every thread of the guild (Channel.find by type), then checks the
        // parent's VIEW_CHANNEL itself; it does not start from the socket's visible channels.
        var candidates = new List<GuildRow>();
        foreach (long threadId in await ThreadIds(guild))
        {
            try { candidates.Add(await GuildEndpoints.ThreadChannel(request, threadId)); }
            catch (GuildError) { }
        }
        var joined = await JoinedThreads(guild, candidates.Select(c => c.Id()).ToArray());
        var memo = new ChannelAccess.LoopCache();
        var visible = new List<GuildRow>();
        foreach (var thread in candidates)
        {
            long parent = ParentId(thread)!.Value;
            ulong bits = await ChannelAccess.BitsAsync(store, User, parent, memo);
            if ((bits & GuildPerm.View) == 0) continue;
            if (thread.Int("type") == 12 && !joined.Contains(thread.Id()) && (bits & ManageThreads) == 0) continue;
            visible.Add(thread);
        }
        var visibleIds = visible.Select(c => c.Id()).ToArray();
        var members = new List<object>();
        if (visibleIds.Length > 0)
        {
            var rows = await Rows("""
                SELECT t.id,m.id user_id,t.join_timestamp,t.muted,t.mute_config,t.flags
                FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx
                WHERE m.guild_id=@g AND m.id=@u
                  AND t.id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids) WITH(value nvarchar(32) '$'))
                ORDER BY t.[index]
                """, ["mute_config"], ("g", guild), ("u", User), ("ids", JsonSerializer.Serialize(visibleIds)));
            foreach (var row in rows)
                members.Add(new {
                    id = row["id"], user_id = row["user_id"], join_timestamp = row["join_timestamp"],
                    flags = row["flags"], muted = row["muted"], mute_config = row["mute_config"] });
        }
        // ThreadSync.ts:46-56: most_recent_messages is the public REST message object for each
        // thread's last_message_id (one per thread, deduplicated by id, in id order).
        long[] lastMessageIds = visible
            .Select(thread => thread["last_message_id"]?.ToString())
            .Where(value => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .Select(value => long.Parse(value!, CultureInfo.InvariantCulture))
            .Distinct().Order().ToArray();
        List<JsonObject> mostRecent = [];
        if (lastMessageIds.Length > 0)
        {
            await using var messageDb = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            mostRecent = await ChatEndpoints.GatewayMostRecentMessages(http, messageDb, User, lastMessageIds, visibleIds);
        }
        await send("THREAD_LIST_SYNC", new {
            guild_id = AccountSql.Id(guild), threads = visible, members, most_recent_messages = mostRecent });
    }

    // ThreadSync.ts sendThreadMemberLists: at most 10 threads, parent VIEW, private-thread
    // membership, 100 thread members; each THREAD_MEMBER_LIST_UPDATE carries the thread-member
    // row plus the public guild member and its aggregated presence (null when offline).
    private async Task SendThreadMemberLists(long guild, JsonElement idsValue, Func<string, object, Task> send)
    {
        if (idsValue.ValueKind != JsonValueKind.Array) return;
        var ids = idsValue.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String && long.TryParse(x.GetString(), out _))
            .Select(x => long.Parse(x.GetString()!, CultureInfo.InvariantCulture)).Take(10).ToArray();
        if (ids.Length == 0) return;
        var request = new GuildRequest(http, store, User, http.RequestServices.GetRequiredService<SpacebarSnowflake>());
        var joined = await JoinedThreads(guild, ids);
        var memo = new ChannelAccess.LoopCache();
        foreach (long threadId in ids)
        {
            GuildRow thread;
            try { thread = await GuildEndpoints.ThreadChannel(request, threadId); }
            catch (GuildError) { continue; }
            if (!IsThread(thread) || ParentId(thread) is not long parent) continue;
            ulong bits = await ChannelAccess.BitsAsync(store, User, parent, memo);
            if ((bits & GuildPerm.View) == 0) continue;
            if (thread.Int("type") == 12 && !joined.Contains(threadId) && (bits & ManageThreads) == 0) continue;
            var rows = await Rows("""
                SELECT TOP (100) t.id,m.id user_id,t.join_timestamp,t.muted,t.mute_config,t.flags
                FROM dbo.thread_members t JOIN dbo.members m ON m.[index]=t.member_idx
                WHERE t.id=@c AND m.guild_id=@g ORDER BY t.[index]
                """, ["mute_config"], ("c", threadId), ("g", guild));
            var userIds = rows.Select(row => Convert.ToInt64(row["user_id"]!.ToString(), CultureInfo.InvariantCulture)).Distinct().ToArray();
            var listed = userIds.Length == 0 ? new List<MemberInfo>() : await Members(guild, userIds, null, 0, userIds.Length);
            var byId = listed.ToDictionary(m => long.Parse(m.Member["id"]!.ToString(), CultureInfo.InvariantCulture));
            var members = new JsonArray();
            foreach (var row in rows)
            {
                long userId = Convert.ToInt64(row["user_id"]!.ToString(), CultureInfo.InvariantCulture);
                if (!byId.TryGetValue(userId, out var member)) continue;
                var item = new JsonObject {
                    ["id"] = row["id"]!.DeepClone(), ["user_id"] = row["user_id"]!.DeepClone(),
                    ["join_timestamp"] = row["join_timestamp"]?.DeepClone(), ["flags"] = row["flags"]?.DeepClone(),
                    ["muted"] = row["muted"]?.DeepClone(), ["mute_config"] = row["mute_config"]?.DeepClone()
                };
                var publicMember = member.Member.DeepClone().AsObject();
                var roles = (publicMember["roles"] as JsonArray ?? []).Where(r => r?.ToString() != guild.ToString(CultureInfo.InvariantCulture)).ToArray();
                publicMember["roles"] = new JsonArray(roles.Select(r => r!.DeepClone()).ToArray());
                item["member"] = publicMember;
                item["presence"] = member.HasSession ? new JsonObject {
                    ["user"] = new JsonObject { ["id"] = AccountSql.Id(userId) },
                    ["guild_id"] = AccountSql.Id(guild),
                    ["status"] = member.Presence["status"]?.DeepClone(),
                    ["activities"] = member.Presence["activities"]?.DeepClone() ?? new JsonArray(),
                    ["client_status"] = member.Presence["client_status"]?.DeepClone() ?? new JsonObject()
                } : null;
                members.Add(item);
            }
            await send("THREAD_MEMBER_LIST_UPDATE", new {
                guild_id = AccountSql.Id(guild), thread_id = AccountSql.Id(threadId), members });
        }
    }
}