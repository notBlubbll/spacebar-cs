// SPDX-License-Identifier: AGPL-3.0-or-later
// Stateful guild member lists: discord-oss e9d908f3 src/gateway/opcodes/LazyRequest.ts.
// One shared list per (guild, list id), per-socket views of the rows they hold, and the
// SYNC/INVALIDATE/INSERT/UPDATE/DELETE diff ops sent as GUILD_MEMBER_LIST_UPDATE.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal sealed class MemberListEntry
{
    internal required string Key { get; init; }
    internal required string Compare { get; init; }
    internal required JsonObject Item { get; init; }
}

internal sealed record MemberListGroup(string Id, int Count);

internal sealed class MemberListData
{
    internal required string Id { get; init; }
    internal required long GuildId { get; init; }
    internal int MemberCount { get; set; }
    internal int OnlineCount { get; set; }
    internal List<MemberListGroup> Groups { get; } = [];
    internal List<MemberListEntry> Entries { get; } = [];
}

internal sealed class MemberListView
{
    internal MemberListData? Base { get; set; }
    internal List<string?> Rows { get; set; } = [];
}

// One socket's subscription to a guild's member list. Lives on SpacebarEvents.Subscription so it
// survives a resume (the reference keeps socket.member_lists[guild].views across reconnect too).
internal sealed class MemberListSubscription
{
    internal long GuildId { get; set; }
    internal long ChannelId { get; set; }
    internal string Key { get; set; } = "";
    internal List<(int Start, int End)> Ranges { get; set; } = [];
    internal Dictionary<string, MemberListView> Views { get; } = new(StringComparer.Ordinal);
}

internal sealed class MemberListState
{
    internal required string Key { get; init; }
    internal required long GuildId { get; init; }
    internal required long ChannelId { get; init; }
    internal required Func<CancellationToken, Task<SqlConnection>> Factory { get; init; }
    internal MemberListData? List { get; set; }
    internal string? Staleness { get; set; }
    // Incremented on every staleness mark so a refresh that started earlier cannot clear a newer mark.
    internal long Version { get; set; }
    internal bool RefreshScheduled { get; set; }
    internal Task<MemberListData>? Pending { get; set; }
    // LazyRequest.ts keeps the loaded member rows and visible set and only reloads them when the
    // staleness is "members"; a presence-only refresh re-layouts with fresh presences.
    internal List<GatewayState.MemberInfo>? CachedMembers;
    internal HashSet<MemberListSubscription> Subscribers { get; } = [];
}

internal static class GatewayMemberLists
{
    private const int MaxListMembers = 5000, OfflineGroupLimit = 1000, RangeSize = 100, MaxRanges = 5, MaxOps = 50, FillLimit = 20, MaxViews = 32;
    private const int RefreshDelayMs = 500;
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, MemberListState> Lists = new(StringComparer.Ordinal);
    private static readonly Dictionary<long, HashSet<string>> GuildLists = [];
    // LazyRequest.ts:477-479 cleanupTimer: a list with no live subscribers, no pending rebuild and
    // no scheduled refresh is dropped after the 60s tick (kept alive meanwhile for a quick resubscribe).
    private static readonly Timer CleanupTimer = new(_ => Cleanup(), null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    private static readonly MemberListEntry Placeholder = new() {
        Key = "", Compare = "", Item = new JsonObject { ["group"] = new JsonObject { ["id"] = "offline", ["count"] = 0 } }
    };

    // ------------------------------------------------------------------------------------------
    // Public entry points (called from GatewayState/GatewayConnection).
    // ------------------------------------------------------------------------------------------

    internal static List<(int Start, int End)> NormalizeRanges(JsonElement ranges)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(int, int)>();
        if (ranges.ValueKind != JsonValueKind.Array) return result;
        foreach (var range in ranges.EnumerateArray())
        {
            if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2) continue;
            int start = Math.Max(0, Number(range[0]));
            int end = Math.Min(Math.Max(start, Number(range[1])), start + RangeSize - 1);
            if (!seen.Add(start + ":" + end)) continue;
            result.Add((start, end));
            if (result.Count >= MaxRanges) break;
        }
        return result;
    }

    private static int Number(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) ? n : 0;

    internal static async Task Subscribe(MemberListSubscription subscription, long guild, long channel, List<(int Start, int End)> ranges,
        Func<string, object, Task> send, Func<CancellationToken, Task<SqlConnection>> factory,
        System.Threading.Channels.ChannelWriter<SpacebarEvents.Dispatch> queue, CancellationToken ct)
    {
        lock (Gate) Queues[subscription] = queue;
        subscription.GuildId = guild;
        subscription.ChannelId = channel;
        subscription.Ranges = ranges;
        MemberListState state;
        MemberListData list;
        string key;
        await using (var db = await factory(ct))
            key = await ListKey(db, null, guild, channel, ct);
        subscription.Key = key;
        lock (Gate)
        {
            if (!Lists.TryGetValue(key, out var found))
            {
                found = new MemberListState { Key = key, GuildId = guild, ChannelId = channel, Factory = factory };
                Lists[key] = found;
                if (!GuildLists.TryGetValue(guild, out var keys)) GuildLists[guild] = keys = new HashSet<string>(StringComparer.Ordinal);
                keys.Add(key);
            }
            state = found;
            state.Subscribers.Add(subscription);
        }
        list = await Build(state, force: state.List == null);
        await Deliver(subscription, list, requested: true, [], send);
    }

    internal static void Resubscribe(MemberListSubscription subscription)
    {
        lock (Gate)
        {
            if (!Lists.TryGetValue(subscription.Key, out var state)) return;
            state.Subscribers.Add(subscription);
            state.Staleness = "members";
        }
        Schedule(subscription.GuildId);
    }

    internal static void Drop(MemberListSubscription subscription)
    {
        lock (Gate)
        {
            if (!Lists.TryGetValue(subscription.Key, out var state)) return;
            state.Subscribers.Remove(subscription);
        }
    }

    private static void Cleanup()
    {
        lock (Gate)
        {
            foreach (var state in Lists.Values.ToArray())
            {
                if (state.Subscribers.Count != 0 || state.Pending != null || state.RefreshScheduled) continue;
                Lists.Remove(state.Key);
                if (!GuildLists.TryGetValue(state.GuildId, out var keys)) continue;
                keys.Remove(state.Key);
                if (keys.Count == 0) GuildLists.Remove(state.GuildId);
            }
        }
    }

    // MemberListEvents in listener.ts: a guild/channel change marks every list of that guild stale.
    internal static void MarkStale(long guild, bool members)
    {
        lock (Gate)
        {
            if (!GuildLists.TryGetValue(guild, out var keys) || keys.Count == 0) return;
            foreach (var key in keys)
            {
                if (!Lists.TryGetValue(key, out var state)) continue;
                if (members || state.Staleness == null) { state.Staleness = members ? "members" : "presence"; state.Version++; }
            }
        }
        Schedule(guild);
    }

    private static void Schedule(long guild)
    {
        List<MemberListState> todo = [];
        lock (Gate)
        {
            if (!GuildLists.TryGetValue(guild, out var keys)) return;
            foreach (var key in keys)
            {
                if (!Lists.TryGetValue(key, out var state) || state.RefreshScheduled) continue;
                state.RefreshScheduled = true;
                todo.Add(state);
            }
        }
        foreach (var state in todo)
            _ = Task.Run(async () => {
                try { await Task.Delay(RefreshDelayMs); await Refresh(state); }
                finally
                {
                    bool again;
                    lock (Gate) { state.RefreshScheduled = false; again = state.Staleness != null; }
                    if (again) Schedule(state.GuildId);
                }
            });
    }

    private static async Task Refresh(MemberListState state)
    {
        string? staleness;
        long version;
        lock (Gate) { staleness = state.Staleness; version = state.Version; }
        if (staleness == null) return;
        MemberListData list;
        try { list = await Build(state, force: true); }
        catch (Exception e) when (e is SqlException or IOException or OperationCanceledException or ObjectDisposedException) { return; }
        MemberListSubscription[] subscribers;
        lock (Gate)
        {
            // A mark that arrived while this build ran leaves Staleness set, so the finally below
            // schedules another refresh instead of silently dropping the newer members change.
            if (state.Version == version) state.Staleness = null;
            if (!Lists.TryGetValue(state.Key, out var current) || current != state) return;
            subscribers = state.Subscribers.ToArray();
        }
        // A changed list id means the permission window moved: drop the old state and resync each
        // subscriber from scratch (LazyRequest.ts refreshOnce).
        if (state.Key != state.GuildId + ":" + list.Id)
        {
            lock (Gate)
            {
                Lists.Remove(state.Key);
                if (GuildLists.TryGetValue(state.GuildId, out var keys)) keys.Remove(state.Key);
            }
            foreach (var subscription in subscribers)
            {
                System.Threading.Channels.ChannelWriter<SpacebarEvents.Dispatch>? queue;
                lock (Gate) queue = Queues.TryGetValue(subscription, out var bound) ? bound : null;
                if (queue == null) continue;
                await Subscribe(subscription, subscription.GuildId, subscription.ChannelId, subscription.Ranges,
                    (name, payload) => { Enqueue(subscription, name, payload); return Task.CompletedTask; }, state.Factory, queue, CancellationToken.None);
            }
            return;
        }
        var diffs = new Dictionary<MemberListData, List<DiffOp>?>();
        foreach (var subscription in subscribers)
        {
            // LazyRequest.ts liveSubscribers: a socket that moved to another list id is removed.
            if (subscription.Key != state.Key) { lock (Gate) state.Subscribers.Remove(subscription); continue; }
            try { await Deliver(subscription, list, requested: false, diffs, null); }
            catch (Exception e) when (e is SqlException or IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    private static void Enqueue(MemberListSubscription subscription, string name, object payload)
    {
        SubscriptionQueue(subscription)?.TryWrite(new SpacebarEvents.Dispatch(name, JsonSerializer.SerializeToElement(payload)));
    }

    // The subscription's owner queue is not directly reachable from the list state; the Enqueue
    // delegate is supplied by the connection that subscribed. Kept as a weak hook on the
    // subscription so a detached socket's updates still land in its resume buffer.
    private static System.Threading.Channels.ChannelWriter<SpacebarEvents.Dispatch>? SubscriptionQueue(MemberListSubscription subscription) =>
        Queues.TryGetValue(subscription, out var writer) ? writer : null;

    private static readonly Dictionary<MemberListSubscription, System.Threading.Channels.ChannelWriter<SpacebarEvents.Dispatch>> Queues = [];

    internal static void BindQueue(MemberListSubscription subscription, System.Threading.Channels.ChannelWriter<SpacebarEvents.Dispatch> writer)
    {
        lock (Gate) Queues[subscription] = writer;
    }

    internal static void UnbindQueue(MemberListSubscription subscription)
    {
        lock (Gate) Queues.Remove(subscription);
    }

    // ------------------------------------------------------------------------------------------
    // List construction
    // ------------------------------------------------------------------------------------------

    private static async Task<MemberListData> Build(MemberListState state, bool force)
    {
        Task<MemberListData>? pending;
        bool started = false;
        lock (Gate)
        {
            if (!force && state.List != null && state.Staleness == null) return state.List;
            if (state.Pending != null) pending = state.Pending;
            else { pending = BuildCore(state); state.Pending = pending; started = true; }
        }
        MemberListData list;
        try { list = await pending; }
        finally { lock (Gate) if (state.Pending == pending) state.Pending = null; }
        // A forced build that joined someone else's in-flight build may have missed a staleness
        // mark it was meant to address; rebuild now that the shared task is done.
        if (force && !started) return await Build(state, force: true);
        lock (Gate) state.List = list;
        return list;
    }

    private static async Task<MemberListData> BuildCore(MemberListState state)
    {
        await using var db = await state.Factory(CancellationToken.None);
        var store = new GatewayStore(db);
        var (owner, roles, everyonePermissions) = await GuildInfo(db, state.GuildId);
        var (channelType, overwrites) = await ChannelInfo(db, state.GuildId, state.ChannelId);
        if (channelType == null) throw new InvalidOperationException("Unknown channel");
        var identity = new SpacebarSessions.Identity(0, "", DateTimeOffset.UtcNow, 0, 0);
        var gateway = new GatewayState(db, null, null!, identity, CancellationToken.None);
        List<GatewayState.MemberInfo> members;
        bool presenceOnly;
        lock (Gate) presenceOnly = state.Staleness == "presence" && state.CachedMembers != null;
        if (presenceOnly)
        {
            // Reuse the cached member identities/rows and only refresh their aggregated presence,
            // the same split as layoutMembers(getUserPresences(...)) over a cached loaded set.
            var cached = state.CachedMembers!;
            var ids = cached.Select(m => long.Parse(m.Member["id"]!.ToString(), CultureInfo.InvariantCulture)).ToArray();
            var fresh = ids.Length == 0 ? new List<GatewayState.MemberInfo>() : await gateway.Members(state.GuildId, ids, null, 0, ids.Length);
            var byId = fresh.ToDictionary(m => long.Parse(m.Member["id"]!.ToString(), CultureInfo.InvariantCulture));
            members = cached.Select(m => byId.TryGetValue(long.Parse(m.Member["id"]!.ToString(), CultureInfo.InvariantCulture), out var found)
                ? m with { Presence = found.Presence, HasSession = found.HasSession, Recent = found.Recent } : m).ToList();
            // A members mark that arrived while this presence-only build was pending must not be
            // served from the cache: reload the member rows before laying the list out.
            bool reload;
            lock (Gate) reload = state.Staleness == "members";
            if (reload) members = await gateway.Members(state.GuildId, null, null, 0, MaxListMembers);
        }
        else members = await gateway.Members(state.GuildId, null, null, 0, MaxListMembers);
        lock (Gate) state.CachedMembers = members;
        var memo = new ChannelAccess.LoopCache();
        var list = new MemberListData { Id = ListId(overwrites, everyonePermissions), GuildId = state.GuildId, MemberCount = members.Count };
        var visible = new List<GatewayState.MemberInfo>();
        foreach (var member in members)
        {
            long id = long.Parse(member.Member["id"]!.ToString(), CultureInfo.InvariantCulture);
            if ((await ChannelAccess.BitsAsync(store.Store, id, state.ChannelId, memo) & GuildPerm.View) == 0) continue;
            visible.Add(member);
        }
        var online = visible.Where(m => IsOnline(m.Presence)).ToList();
        list.OnlineCount = online.Count;
        var hoisted = roles.Where(r => r.Hoist && r.Id != state.GuildId).OrderByDescending(r => r.Position).ToList();
        var groups = new Dictionary<string, List<GatewayState.MemberInfo>>(StringComparer.Ordinal);
        foreach (var role in hoisted) groups[AccountSql.Id(role.Id)] = [];
        groups["online"] = []; groups["offline"] = [];
        foreach (var member in visible)
        {
            if (!IsOnline(member.Presence)) { groups["offline"].Add(member); continue; }
            var roleIds = (member.Member["roles"] as JsonArray)?.Select(x => x?.ToString()).ToHashSet() ?? [];
            var hoistedRole = hoisted.FirstOrDefault(r => roleIds.Contains(AccountSql.Id(r.Id)));
            groups[hoistedRole.Id != 0 ? AccountSql.Id(hoistedRole.Id) : "online"].Add(member);
        }
        if (visible.Count > OfflineGroupLimit) groups["offline"] = [];
        foreach (var (id, groupMembers) in groups)
        {
            if (groupMembers.Count == 0) continue;
            var group = new MemberListGroup(id, groupMembers.Count);
            list.Groups.Add(group);
            list.Entries.Add(new MemberListEntry {
                Key = "group:" + id,
                Compare = JsonSerializer.Serialize(new { id, count = groupMembers.Count }),
                Item = new JsonObject { ["group"] = new JsonObject { ["id"] = id, ["count"] = groupMembers.Count } }
            });
            foreach (var member in groupMembers.OrderBy(DisplayName, StringComparer.Ordinal).ThenBy(m => m.Member["id"]!.ToString(), StringComparer.Ordinal))
                list.Entries.Add(ToEntry(member));
        }
        return list;
    }

    private sealed class GatewayStore(SqlConnection connection)
    {
        internal GuildStore Store { get; } = new(connection, null, CancellationToken.None);
    }

    private static bool IsOnline(JsonObject presence) => presence["status"]?.ToString() is "online" or "idle" or "dnd";

    private static string DisplayName(GatewayState.MemberInfo member)
    {
        var row = member.Member;
        var user = row["user"] as JsonObject;
        return (row["nick"]?.ToString() ?? user?["global_name"]?.ToString() ?? user?["username"]?.ToString() ?? "").ToLowerInvariant();
    }

    private static MemberListEntry ToEntry(GatewayState.MemberInfo member)
    {
        var data = member.Member.DeepClone().AsObject();
        var user = data["user"] as JsonObject ?? new JsonObject();
        var partial = new JsonObject();
        foreach (var key in new[] { "id", "username", "discriminator", "avatar", "public_flags", "bot", "global_name" })
            if (user[key] is { } value) partial[key] = value.DeepClone();
        data["user"] = partial;
        var status = member.Presence["status"]?.ToString() ?? "offline";
        var state = new JsonObject {
            ["user"] = new JsonObject { ["id"] = data["id"]?.DeepClone() },
            ["status"] = status,
            ["client_status"] = member.Presence["client_status"]?.DeepClone() ?? new JsonObject(),
            ["activities"] = member.Presence["activities"]?.DeepClone() ?? new JsonArray()
        };
        var compare = data.DeepClone().AsObject();
        compare["presence"] = state.DeepClone();
        var item = data.DeepClone().AsObject();
        var itemPresence = state.DeepClone().AsObject();
        itemPresence["processed_at_timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        item["presence"] = itemPresence;
        return new MemberListEntry {
            Key = "member:" + data["id"],
            Compare = compare.ToJsonString(),
            Item = new JsonObject { ["member"] = item }
        };
    }

    private static async Task<(long Owner, List<(long Id, int Position, bool Hoist)> Roles, string? EveryonePermissions)> GuildInfo(SqlConnection db, long guild)
    {
        long owner = 0;
        await using (var cmd = AccountSql.Command(db, "SELECT owner_id FROM dbo.guilds WHERE id=@g;", null, ("g", guild)))
        {
            await using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync() && !reader.IsDBNull(0)) owner = reader.GetInt64(0);
        }
        var roles = new List<(long, int, bool)>();
        string? everyone = null;
        await using (var cmd = AccountSql.Command(db, "SELECT id,position,hoist,permissions FROM dbo.roles WHERE guild_id=@g ORDER BY position DESC,id;", null, ("g", guild)))
        {
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                long id = reader.GetInt64(0);
                roles.Add((id, reader.GetInt32(1), reader.GetBoolean(2)));
                if (id == guild && !reader.IsDBNull(3)) everyone = reader.GetString(3);
            }
        }
        return (owner, roles, everyone);
    }

    private static async Task<(int? Type, string? Overwrites)> ChannelInfo(SqlConnection db, long guild, long channel)
    {
        await using var cmd = AccountSql.Command(db, "SELECT type,permission_overwrites FROM dbo.channels WHERE id=@c AND guild_id=@g;", null, ("c", channel), ("g", guild));
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return (null, null);
        return (reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static async Task<string> ListKey(SqlConnection db, SqlTransaction? tx, long guild, long channel, CancellationToken ct)
    {
        var (_, overwrites) = await ChannelInfo(db, guild, channel);
        string? everyone = null;
        await using var cmd = AccountSql.Command(db, "SELECT permissions FROM dbo.roles WHERE id=@g AND guild_id=@g;", tx, ("g", guild));
        if (await cmd.ExecuteScalarAsync(ct) is string permissions) everyone = permissions;
        return guild + ":" + ListId(overwrites, everyone);
    }

    // LazyRequest.ts getListId: the @everyone VIEW grant and the sorted allow/deny overwrite keys.
    private static string ListId(string? overwritesJson, string? everyonePermissions)
    {
        var overwrites = overwritesJson == null ? [] : JsonSerializer.Deserialize<GuildOverwrite[]>(overwritesJson) ?? [];
        bool everyoneViews = everyonePermissions == null ||
            (ulong.TryParse(everyonePermissions, NumberStyles.None, CultureInfo.InvariantCulture, out ulong everyoneBits) && (everyoneBits & GuildPerm.View) == GuildPerm.View);
        if (everyoneViews && !overwrites.Any(o => ulong.TryParse(o.Deny, out ulong deny) && (deny & GuildPerm.View) != 0)) return "everyone";
        var keys = new List<string>();
        foreach (var item in overwrites)
        {
            ulong allow = ulong.TryParse(item.Allow, NumberStyles.None, CultureInfo.InvariantCulture, out ulong a) ? a : 0;
            ulong deny = ulong.TryParse(item.Deny, NumberStyles.None, CultureInfo.InvariantCulture, out ulong d) ? d : 0;
            if ((allow & GuildPerm.View) != 0) keys.Add("allow:" + item.Id);
            else if ((deny & GuildPerm.View) != 0) keys.Add("deny:" + item.Id);
        }
        if (keys.Count == 0) return "everyone";
        return Murmur(string.Join(',', keys.Order(StringComparer.Ordinal))).ToString(CultureInfo.InvariantCulture);
    }

    private static uint Murmur(string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        static uint Mix(uint k) => System.Numerics.BitOperations.RotateLeft(k * 0xcc9e2d51u, 15) * 0x1b873593u;
        uint hash = 0; int n = 0;
        for (; n + 4 <= bytes.Length; n += 4)
        {
            hash ^= Mix(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(n)));
            hash = System.Numerics.BitOperations.RotateLeft(hash, 13) * 5 + 0xe6546b64u;
        }
        uint tail = 0;
        for (int i = n; i < bytes.Length; i++) tail |= (uint)bytes[i] << ((i - n) * 8);
        hash ^= Mix(tail); hash ^= (uint)bytes.Length; hash ^= hash >> 16; hash *= 0x85ebca6bu; hash ^= hash >> 13; hash *= 0xc2b2ae35u; hash ^= hash >> 16;
        return hash;
    }

    // ------------------------------------------------------------------------------------------
    // Per-socket delivery and diff planning (LazyRequest.ts diffEntries/planListOps)
    // ------------------------------------------------------------------------------------------

    private sealed record DiffOp(string Op, int Index, MemberListEntry? Entry);
    private sealed record ListOp(string Op, (int Start, int End)? Range = null, List<MemberListEntry>? Entries = null, int Index = -1, MemberListEntry? Entry = null);

    private static async Task Deliver(MemberListSubscription subscription, MemberListData list, bool requested,
        Dictionary<MemberListData, List<DiffOp>?> diffs, Func<string, object, Task>? send)
    {
        MemberListView? view;
        lock (Gate) view = subscription.Views.TryGetValue(subscription.Key, out var existing) ? existing : null;
        var (ops, planned) = PlanListOps(view, list, subscription.Ranges, requested, diffs);
        lock (Gate)
        {
            foreach (var other in subscription.Views.Values) other.Base = null;
            subscription.Views[subscription.Key] = planned;
            while (subscription.Views.Count > MaxViews) subscription.Views.Remove(subscription.Views.Keys.First());
        }
        if (!requested && view?.Base != null && ops.Count == 0 && SameSummary(view.Base, list)) return;
        var payload = new JsonObject {
            ["ops"] = OpsArray(ops), ["online_count"] = list.OnlineCount, ["member_count"] = list.MemberCount,
            ["id"] = list.Id, ["guild_id"] = AccountSql.Id(list.GuildId),
            ["groups"] = new JsonArray(list.Groups.Select(g => (JsonNode)new JsonObject { ["id"] = g.Id, ["count"] = g.Count }).ToArray())
        };
        if (send != null) await send("GUILD_MEMBER_LIST_UPDATE", payload);
        else Enqueue(subscription, "GUILD_MEMBER_LIST_UPDATE", payload);
    }

    private static bool SameSummary(MemberListData a, MemberListData b) =>
        a.OnlineCount == b.OnlineCount && a.MemberCount == b.MemberCount &&
        a.Groups.Select(g => g.Id + ":" + g.Count).SequenceEqual(b.Groups.Select(g => g.Id + ":" + g.Count));

    private static (List<ListOp> Ops, MemberListView View) PlanListOps(MemberListView? view, MemberListData list, List<(int Start, int End)> ranges,
        bool requested, Dictionary<MemberListData, List<DiffOp>?> diffs)
    {
        var baseList = view?.Base;
        if (baseList != null && !diffs.ContainsKey(baseList))
            diffs[baseList] = baseList == list ? [] : DiffEntries(baseList.Entries, list.Entries);
        List<DiffOp>? diff = baseList != null ? diffs[baseList] : null;
        if (view == null || diff == null) return ResetView(view, list, ranges);
        var rows = new List<string?>(view.Rows);
        var ops = new List<ListOp>();
        bool InRange(int index) => ranges.Any(r => index >= r.Start && index <= r.End);
        bool LoadedFrom(int index) { for (int i = rows.Count - 1; i >= index; i--) if (rows[i] != null) return true; return false; }
        foreach (var change in diff)
        {
            if (change.Op == "UPDATE")
            {
                if (change.Index >= rows.Count) continue;
                if (rows[change.Index] == null && !InRange(change.Index)) continue;
                ops.Add(new ListOp("UPDATE", Index: change.Index, Entry: change.Entry));
                rows[change.Index] = change.Entry!.Key;
                continue;
            }
            if (change.Index >= rows.Count || !LoadedFrom(change.Index)) continue;
            if (change.Op == "INSERT")
            {
                ops.Add(new ListOp("INSERT", Index: change.Index, Entry: change.Entry));
                rows.Insert(change.Index, change.Entry!.Key);
                continue;
            }
            if (rows[change.Index] == null) ops.Add(new ListOp("UPDATE", Index: change.Index, Entry: Placeholder));
            ops.Add(new ListOp("DELETE", Index: change.Index));
            rows.RemoveAt(change.Index);
        }
        while (rows.Count > list.Entries.Count) rows.RemoveAt(rows.Count - 1);
        while (rows.Count < list.Entries.Count) rows.Add(null);
        foreach (var range in ranges)
        {
            var missing = new List<int>();
            for (int i = range.Start; i <= Math.Min(range.End, list.Entries.Count - 1); i++)
                if (rows[i] != list.Entries[i].Key) missing.Add(i);
            if (requested || missing.Count > FillLimit)
            {
                ops.Add(SyncRange(list, range, rows));
                continue;
            }
            foreach (int index in missing) { ops.Add(new ListOp("UPDATE", Index: index, Entry: list.Entries[index])); rows[index] = list.Entries[index].Key; }
        }
        if (ops.Count(o => o.Op != "SYNC") > MaxOps) return ResetView(view, list, ranges);
        return (ops, new MemberListView { Base = list, Rows = rows });
    }

    private static (List<ListOp> Ops, MemberListView View) ResetView(MemberListView? view, MemberListData list, List<(int Start, int End)> ranges)
    {
        var ops = new List<ListOp>();
        var loaded = view?.Rows ?? [];
        for (int start = 0; start < loaded.Count; start++)
        {
            if (loaded[start] == null) continue;
            int end = start;
            while (end + 1 < loaded.Count && loaded[end + 1] != null) end++;
            ops.Add(new ListOp("INVALIDATE", Range: (start, end)));
            start = end;
        }
        var rows = new List<string?>(new string?[list.Entries.Count]);
        foreach (var range in ranges) ops.Add(SyncRange(list, range, rows));
        return (ops, new MemberListView { Base = list, Rows = rows });
    }

    private static ListOp SyncRange(MemberListData list, (int Start, int End) range, List<string?> rows)
    {
        var entries = list.Entries.Skip(range.Start).Take(range.End - range.Start + 1).ToList();
        for (int offset = 0; offset < entries.Count; offset++) rows[range.Start + offset] = entries[offset].Key;
        return new ListOp("SYNC", Range: range, Entries: entries);
    }

    private static List<DiffOp>? DiffEntries(List<MemberListEntry> before, List<MemberListEntry> after)
    {
        var keys = before.Select(x => x.Key).ToList();
        var compares = before.Select(x => x.Compare).ToList();
        var target = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < after.Count; i++) target[after[i].Key] = i;
        var ops = new List<DiffOp>();
        for (int i = keys.Count - 1; i >= 0; i--)
        {
            if (target.ContainsKey(keys[i])) continue;
            ops.Add(new DiffOp("DELETE", i, null));
            keys.RemoveAt(i); compares.RemoveAt(i);
        }
        for (int i = 0; i < after.Count; i++)
        {
            if (ops.Count > MaxOps) return null;
            var entry = after[i];
            if (i < keys.Count && keys[i] == entry.Key)
            {
                if (compares[i] != entry.Compare) ops.Add(new DiffOp("UPDATE", i, entry));
                compares[i] = entry.Compare;
                continue;
            }
            int from = keys.IndexOf(entry.Key, i + 1);
            int displaced = i < keys.Count ? target[keys[i]] - i : -1;
            if (from != -1 && displaced > from - i)
            {
                ops.Add(new DiffOp("DELETE", i, null));
                keys.RemoveAt(i); compares.RemoveAt(i);
                i--;
                continue;
            }
            if (from != -1) { ops.Add(new DiffOp("DELETE", from, null)); keys.RemoveAt(from); compares.RemoveAt(from); }
            ops.Add(new DiffOp("INSERT", i, entry));
            keys.Insert(i, entry.Key); compares.Insert(i, entry.Compare);
        }
        return ops.Count > MaxOps ? null : ops;
    }

    private static JsonArray OpsArray(List<ListOp> ops)
    {
        var result = new JsonArray();
        foreach (var op in ops)
        {
            var node = new JsonObject { ["op"] = op.Op };
            if (op.Range is { } range) node["range"] = new JsonArray(range.Start, range.End);
            if (op.Entries != null) node["items"] = new JsonArray(op.Entries.Select(e => (JsonNode)e.Item.DeepClone()).ToArray());
            if (op.Index >= 0) node["index"] = op.Index;
            if (op.Entry != null) node["item"] = op.Entry.Item.DeepClone();
            result.Add(node);
        }
        return result;
    }
}
