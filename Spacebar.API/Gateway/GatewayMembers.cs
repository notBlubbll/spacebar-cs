// SPDX-License-Identifier: AGPL-3.0-or-later
// Adapted from spacebar/server fb69198a gateway/opcodes/{GuildSync,RequestGuildMembers,LazyRequest,GuildSubscriptionsBulk,PresenceUpdate}.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Spacebar.Server;

internal sealed partial class GatewayState
{
    private const string RelevantSession = """
        OUTER APPLY (SELECT TOP (1) s.status,s.client_status,s.activities,s.last_seen FROM dbo.sessions s
          WHERE s.user_id=u.id AND s.is_admin_session=0
          ORDER BY CASE s.status WHEN 'online' THEN 0 WHEN 'idle' THEN 1 WHEN 'dnd' THEN 2 WHEN 'invisible' THEN 3 WHEN 'offline' THEN 4 ELSE 5 END
            + 2*(SELECT COUNT(*) FROM OPENJSON(s.activities)),s.last_seen DESC,s.session_id) presence
        """;

    internal sealed record MemberInfo(JsonObject Member, JsonObject Presence, bool HasSession, string Group, int Position, bool Recent);

    private const string MemberFields = """
        m.id,m.guild_id,m.nick,m.avatar,m.banner,m.bio,m.joined_at,m.premium_since,m.deaf,m.mute,m.pending,m.flags,
        m.pronouns,m.theme_colors,m.communication_disabled_until,m.avatar_decoration_data,m.display_name_styles,m.collectibles
        """;
    private static readonly string[] MemberJson = ["user", "roles", "activities", "client_status", "theme_colors", "avatar_decoration_data", "display_name_styles", "collectibles"];

    internal async Task<List<MemberInfo>> Members(long guild, long[]? ids, string? prefix, int offset, int count, bool sorted = false, bool large = false)
    {
        var rows = await Rows($"""
            SELECT {MemberFields},
                {PublicUser} [user],
                (SELECT CONVERT(varchar(20),r.id) id,r.position FROM dbo.member_roles mr JOIN dbo.roles r ON r.id=mr.role_id
                 WHERE mr.[index]=m.[index] AND r.guild_id=m.guild_id AND r.id<>m.guild_id ORDER BY r.position DESC,r.id FOR JSON PATH) roles,
                presence.status,presence.activities,presence.client_status,
                CONVERT(bit,CASE WHEN presence.last_seen>DATEADD(minute,-15,SYSUTCDATETIME()) THEN 1 ELSE 0 END) recent
            FROM dbo.members m JOIN dbo.users u ON u.id=m.id {RelevantSession}
            OUTER APPLY (SELECT MAX(r.position) position FROM dbo.member_roles mr JOIN dbo.roles r ON r.id=mr.role_id
                WHERE mr.[index]=m.[index] AND r.guild_id=m.guild_id AND r.id<>m.guild_id) rank_role
            WHERE m.guild_id=@g AND (@ids IS NULL OR m.id IN (SELECT id FROM OPENJSON(@ids) WITH(id bigint '$')))
              AND (@prefix IS NULL OR LEFT(u.username,LEN(@prefix)) COLLATE Latin1_General_100_CI_AS=@prefix)
              AND (@large=0 OR m.nick IS NOT NULL OR rank_role.position IS NOT NULL OR presence.status IN ('online','idle','dnd'))
            ORDER BY CASE WHEN @sort=1 AND presence.status IN ('online','idle','dnd') THEN 0 ELSE 1 END,
                CASE WHEN @sort=1 THEN rank_role.position END DESC,u.username,m.id OFFSET @start ROWS FETCH NEXT @count ROWS ONLY
            """, MemberJson,
            ("g", guild), ("ids", ids is null ? null : JsonSerializer.Serialize(ids)), ("prefix", prefix), ("count", count), ("start", offset), ("sort", sorted), ("large", large));
        return rows.Select(ToMemberInfo).ToList();
    }

    // A point lookup of the caller's own member row for READY/voice/channel-access hydration. Members()
    // above is built for a paginated, sorted, prefix-searchable list: even with ids:[User] its
    // IN(OPENJSON(...)) + ORDER BY + OFFSET/FETCH shape does not reliably seek, and its OUTER APPLY then
    // touches every candidate guild member's own session row. Two IDENTIFYs for different guild members
    // each hold an X lock on their own session row (from UpdatePresence, same transaction) for the rest of
    // that scan; N members hydrating at once forms an N-way wait cycle on dbo.sessions (SQL error 1205).
    // This query's WHERE is a plain two-column equality, so it can only ever touch the caller's own rows.
    internal async Task<MemberInfo> SelfMember(long guild)
    {
        var rows = await Rows($"""
            SELECT {MemberFields},
                {PublicUser} [user],
                (SELECT CONVERT(varchar(20),r.id) id,r.position FROM dbo.member_roles mr JOIN dbo.roles r ON r.id=mr.role_id
                 WHERE mr.[index]=m.[index] AND r.guild_id=m.guild_id AND r.id<>m.guild_id ORDER BY r.position DESC,r.id FOR JSON PATH) roles,
                presence.status,presence.activities,presence.client_status,
                CONVERT(bit,CASE WHEN presence.last_seen>DATEADD(minute,-15,SYSUTCDATETIME()) THEN 1 ELSE 0 END) recent
            FROM dbo.members m JOIN dbo.users u ON u.id=m.id {RelevantSession}
            WHERE m.guild_id=@g AND m.id=@u
            """, MemberJson, ("g", guild), ("u", User));
        return ToMemberInfo(rows.Single());
    }

    private static MemberInfo ToMemberInfo(JsonObject row)
    {
        bool has = row["status"] != null;
        bool recent = row["recent"]!.GetValue<bool>();
        var presence = PublicPresence(row);
        foreach (string field in new[] { "status", "activities", "client_status", "recent" }) row.Remove(field);
        var roles = row["roles"]?.AsArray() ?? new JsonArray();
        var top = roles.FirstOrDefault();
        string group = presence["status"]!.ToString() == "offline" ? "offline" : top?["id"]?.ToString() ?? "online";
        row["roles"] = new JsonArray(roles.Select(r => r!["id"]!.DeepClone()).ToArray());
        return new(row, presence, has, group, top?["position"]?.GetValue<int>() ?? 0, recent);
    }

    private static JsonObject PublicPresence(JsonObject row)
    {
        string status = row["status"]?.ToString() switch { "online" => "online", "dnd" => "dnd", "idle" => "idle", _ => "offline" };
        return new() { ["user"] = row["user"]!.DeepClone(), ["status"] = status,
            ["activities"] = status == "offline" ? new JsonArray() : row["activities"]?.DeepClone() ?? new JsonArray(),
            ["client_status"] = status == "offline" ? new JsonObject() : row["client_status"]?.DeepClone() ?? new JsonObject() };
    }

    internal const string PresenceAudience = """
        SELECT from_id id FROM dbo.relationships WHERE to_id=@subject AND type=1
        UNION
        SELECT peer.user_id FROM dbo.recipients mine JOIN dbo.recipients peer ON peer.channel_id=mine.channel_id
        JOIN dbo.channels dm ON dm.id=mine.channel_id AND dm.guild_id IS NULL AND dm.type IN (1,3)
        WHERE mine.user_id=@subject AND peer.user_id<>@subject AND mine.closed=0 AND peer.closed=0
          AND NOT EXISTS(SELECT 1 FROM dbo.relationships blocked WHERE blocked.type=2 AND
            ((blocked.from_id=@subject AND blocked.to_id=peer.user_id) OR (blocked.to_id=@subject AND blocked.from_id=peer.user_id)))
        """;

    private async Task<List<JsonObject>> FriendPresences()
    {
        var rows = await Rows($"""
            SELECT {PublicUser} [user],presence.status,presence.activities,presence.client_status
            FROM dbo.relationships r JOIN dbo.users u ON u.id=r.to_id {RelevantSession}
            WHERE r.from_id=@u AND r.type=1 AND presence.status IN ('online','idle','dnd')
            """, ["user", "activities", "client_status"], ("u", User));
        return rows.Select(PublicPresence).ToList();
    }

    // Identify.ts:379-450 guild presences: members of this guild with a connected session, as
    // {user, status, activities, client_status}. Bounded like the reference's overall 1,000 cap.
    internal async Task<List<JsonObject>> GuildPresences(long guild, int limit = 1000)
    {
        var rows = await Rows($"""
            SELECT TOP (@limit) {PublicUser} [user],presence.status,presence.activities,presence.client_status
            FROM dbo.members m JOIN dbo.users u ON u.id=m.id {RelevantSession}
            WHERE m.guild_id=@g AND presence.status IN ('online','idle','dnd')
            ORDER BY m.id
            """, ["user", "activities", "client_status"], ("g", guild), ("limit", limit));
        return rows.Select(PublicPresence).ToList();
    }

    internal async Task<bool> CanReceivePresence(long subject, long? guild)
    {
        if (subject == User) return true;
        if (guild == null) return await store.Scalar($"SELECT 1 FROM ({PresenceAudience}) peers WHERE peers.id=@u", ("u", User), ("subject", subject)) != null;
        return await CanViewGuild(guild.Value) && await EfGatewayReads.MemberExists(EfGatewayReads.Context(http), ct, guild.Value, subject);
    }

    internal async Task<bool> CanViewGuild(long guild) => await ChannelAccess.GuildAsync(store, User, guild) is { } authority && (authority.Bits & GuildPerm.View) != 0;

    internal async Task UpdatePresence(JsonElement data, bool identify, JsonElement properties = default)
    {
        string? status = GatewayInput.Text(data, "status");
        if ((status == null && !identify) || status is not (null or "unknown" or "online" or "dnd" or "offline" or "idle" or "invisible")) throw GatewayInput.Invalid();
        if (status == "unknown") status = null;
        if (identify && status == "offline") status = "online";
        var activities = new List<JsonObject>();
        if (GatewayInput.Property(data, "activities") is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } values)
        {
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() > 16) throw GatewayInput.Invalid();
            foreach (var activity in values.EnumerateArray())
            {
                var name = GatewayInput.Text(activity, "name");
                var type = GatewayInput.Property(activity, "type");
                if (name is not { Length: > 0 and <= 128 } || type.ValueKind != JsonValueKind.Number || !type.TryGetInt32(out int n) || n is < 0 or > 6) throw GatewayInput.Invalid();
                var result = new JsonObject { ["name"] = name, ["type"] = n };
                foreach (string key in new[] { "id", "url", "application_id", "details", "state" })
                    if (GatewayInput.Text(activity, key) is { Length: <= 512 } text) result[key] = text;
                if (GatewayInput.Property(activity, "emoji") is { ValueKind: JsonValueKind.Object } emoji)
                {
                    result["emoji"] = new JsonObject { ["id"] = GatewayInput.Text(emoji, "id"), ["name"] = GatewayInput.Text(emoji, "name"),
                        ["animated"] = GatewayInput.Property(emoji, "animated").ValueKind == JsonValueKind.True };
                }
                activities.Add(result);
            }
        }

        var info = new { platform = GatewayInput.Text(properties, "$device") ?? GatewayInput.Text(properties, "device"),
            os = GatewayInput.Text(properties, "os") ?? GatewayInput.Text(properties, "$os") };
        int updated;
        await using (var ef = EfGatewayReads.Bound(db, tx))
            updated = await EfGatewayReads.UpdatePresence(ef, ct, User, identity.DeviceId, status, JsonSerializer.Serialize(activities), identify, JsonSerializer.Serialize(info));
        if (updated != 1) throw new GatewayError(4004, "Authentication failed");
    }

    internal async Task DistributePresence(SpacebarEvents events, SpacebarEvents.Subscription? exclude = null)
    {
        var rows = await Rows($"""
            SELECT {PublicUser} [user],presence.status,presence.activities,presence.client_status
            FROM dbo.users u {RelevantSession} WHERE u.id=@u
            """, ["user", "activities", "client_status"], ("u", User));
        if (rows.Count == 0) return;
        var presence = PublicPresence(rows[0]);
        var audience = await store.Rows(PresenceAudience, ("subject", User));
        events.PublishPresence(User, presence, audience.Select(peer => peer.Id()).ToHashSet(), exclude);
        // Presence.ts broadcastPresence: the same presence also goes to every guild the user is in,
        // carrying guild_id. Each receiver is resolved from current membership by the guild fan-out.
        foreach (var guild in await store.Rows("SELECT guild_id FROM dbo.members WHERE id=@u", ("u", User)))
        {
            long id = guild.Id("guild_id");
            var scoped = presence.DeepClone().AsObject();
            scoped["guild_id"] = AccountSql.Id(id);
            events.PublishGuild(id, "PRESENCE_UPDATE", scoped, exclude);
        }
    }

    internal async Task HandleGuildOp(int op, JsonElement data, int threshold, Func<string, object, Task> send, SpacebarEvents events, SpacebarEvents.Subscription sub,
        bool isBot = false, long intents = 0)
    {
        if (op == 12)
        {
            foreach (long id in GatewayInput.Ids(data, 250).Distinct())
            {
                if (!await CanViewGuild(id)) continue;
                // GuildSync.ts:51,71: a bot needs GUILD_MEMBERS for the member list and GUILD_PRESENCES
                // for presences; a user always gets both.
                if (isBot && (intents & GatewayIntents.GuildMembers) == 0) continue;
                var members = await Members(id, null, null, 0, int.MaxValue);
                var presences = !isBot || (intents & GatewayIntents.GuildPresences) != 0
                    ? members.Where(m => m.HasSession).Select(m => { m.Presence["guild_id"] = AccountSql.Id(id); return m.Presence; })
                    : Enumerable.Empty<JsonObject>();
                await send("GUILD_SYNC", new { id = AccountSql.Id(id), members = members.Select(m => m.Member), presences });
            }
            return;
        }
        if (op == 37)
        {
            var subscriptions = GatewayInput.Property(data, "subscriptions");
            if (subscriptions.ValueKind != JsonValueKind.Object) throw GatewayInput.Invalid();
            // GuildSubscriptionsBulk.ts MAX_BULK_SUBSCRIPTIONS: extra guilds are ignored, not rejected.
            foreach (var (name, value) in subscriptions.EnumerateObject().Take(100).Select(p => (p.Name, p.Value)))
                await Lazy(GatewayInput.Id(name), value, send, events, sub);
            return;
        }
        var guildValue = GatewayInput.Property(data, "guild_id");
        if (op == 8 && guildValue.ValueKind == JsonValueKind.Array && guildValue.GetArrayLength() > 0) guildValue = guildValue[0];
        long guild = GatewayInput.Id(guildValue.ToString());
        if (!await CanViewGuild(guild)) return;
        if (op == 8) { await RequestMembers(guild, data, threshold, send, sub!, isBot, intents); return; }
        if (op == 14) { await Lazy(guild, data, send, events, sub); return; }
        if (op == 36)
        {
            // RequestChannelStatuses.ts: every guild channel with a non-null status the caller can view.
            var listed = await EfGatewayReads.ChannelsWithStatus(EfGatewayReads.Context(http), ct, guild);
            var visible = new List<object>();
            foreach (var channel in listed)
            {
                // getPermission().catch(() => null): a lookup failure skips that channel instead of failing the opcode.
                ulong bits;
                try { bits = await ChannelAccess.BitsAsync(store, User, channel.Id()); }
                catch (Exception ex) when (ex is not GatewayError) { continue; }
                if ((bits & GuildPerm.View) == 0) continue;
                visible.Add(new { id = channel["id"], status = channel["status"] });
            }
            await send("CHANNEL_STATUSES", new { guild_id = AccountSql.Id(guild), channels = visible });
            return;
        }
        var fields = GatewayInput.Property(data, "fields");
        if (fields.ValueKind != JsonValueKind.Array) throw GatewayInput.Invalid();
        bool Asked(string name) => fields.EnumerateArray().Any(f => f.ValueKind == JsonValueKind.String && f.GetString() == name);
        bool wantStatus = Asked("status");
        bool wantStart = Asked("voice_start_time");
        var channels = await EfGatewayReads.VoiceChannels(EfGatewayReads.Context(http), ct, guild);
        var result = new List<object>();
        foreach (var channel in channels)
        {
            if ((await ChannelAccess.BitsAsync(store, User, channel.Id()) & GuildPerm.View) == 0) continue;
            var item = new Dictionary<string,object?> { ["id"] = channel["id"] };
            // RequestChannelInfo.ts: a field the caller did not ask for is omitted, not null.
            if (wantStatus) item["status"] = channel["status"];
            if (wantStart)
            {
                // VoiceChannels.startTime: MIN(connected_at). Unstamped rows stay null rather than "now".
                EfGatewayReads.VoiceOccupancy occupancy;
                await using (var ef = EfGatewayReads.Bound(db, tx))
                    occupancy = await EfGatewayReads.VoiceStart(ef, ct, channel.Id());
                item["voice_start_time"] = occupancy.Count == 0 ? null : occupancy.Start;
            }
            result.Add(item);
        }
        await send("CHANNEL_INFO", new { guild_id = AccountSql.Id(guild), channels = result });
    }

// MANAGE_ROLES | KICK_MEMBERS | BAN_MEMBERS (RequestGuildMembers.ts): the moderation bits whose
// holder is allowed to make the expensive full-list request at all.
private const ulong ModeratorBits = GuildPerm.Roles | GuildPerm.Kick | 1UL << 2;

private async Task RequestMembers(long guild, JsonElement data, int threshold, Func<string, object, Task> send, SpacebarEvents.Subscription sub,
    bool isBot, long intents)
{
    string? query = GatewayInput.Text(data, "query");
    var idsValue = GatewayInput.Property(data, "user_ids");
    long[]? ids = idsValue.ValueKind == JsonValueKind.Undefined ? null : GatewayInput.Ids(idsValue, 100, allowSingle: true);
    int limit = GatewayInput.Int(data, "limit", 0, 0, int.MaxValue);
    bool filtered = !string.IsNullOrEmpty(query) || ids?.Length > 0;
    if (!string.IsNullOrEmpty(query) && (ids != null || limit == 0)) throw GatewayInput.Invalid();
    string? nonce = GatewayInput.Text(data,"nonce") is { Length: <= 32 } text ? text : null;
    // RequestGuildMembers.ts:60-79: a full-list request with no limit is the one a non-moderator may
    // not make - it receives no chunk at all and must lazy-load instead. A moderator gets a 30s
    // per-socket-per-guild window: the first request is answered normally, and a second full-list
    // request inside the window is answered with RATE_LIMITED carrying the remaining seconds.
    ulong guildBits = (await ChannelAccess.GuildAsync(store, User, guild))?.Bits ?? 0;
    bool moderator = (guildBits & ModeratorBits) != 0;
    // RequestGuildMembers.ts:56: a bot full-list request needs GUILD_MEMBERS.
    if (isBot && !filtered && (intents & GatewayIntents.GuildMembers) == 0) return;
    // RequestGuildMembers.ts:58: a non-bot, non-moderator full list is capped at 100.
    if (!filtered && limit > 0 && !isBot && !moderator) limit = Math.Min(limit, 100);
    if (!filtered && limit == 0)
    {
        if (!moderator) return;
        long now = Environment.TickCount64;
        long last = sub.MemberListRequests.GetValueOrDefault(guild);
        if (now - last is > 0 and < 30_000)
        {
            var meta = new Dictionary<string,object?> { ["guild_id"] = AccountSql.Id(guild) };
            if (nonce != null) meta["nonce"] = nonce;
            await send("RATE_LIMITED", new { opcode = 8, retry_after = Math.Max(0.0, (30_000 - (now - last)) / 1000.0), meta });
            return;
        }
        sub.MemberListRequests[guild] = now;
    }
    // RequestGuildMembers.ts has no large-guild shortcut: an explicit request pages the real
    // result set in 1,000-member chunks.
    var members = await Members(guild, ids, query, 0,
        limit == 0 ? (filtered ? 100 : int.MaxValue) : filtered ? Math.Min(100, limit) : limit);
    var found = members.Select(m => m.Member["id"]!.ToString()).ToHashSet();
    var missing = (ids ?? []).Select(AccountSql.Id).Where(id => !found.Contains(id)).ToList();
    var total = Math.Max(1, (members.Count + 999) / 1000);
    for (int i = 0; i < total; i++)
    {
        var chunk = members.Skip(i * 1000).Take(1000).ToList();
        var payload = new Dictionary<string,object?> { ["guild_id"] = AccountSql.Id(guild), ["members"] = chunk.Select(m => m.Member), ["chunk_index"] = i, ["chunk_count"] = total };
        if (i == 0) payload["not_found"] = missing;
        if (nonce != null) payload["nonce"] = nonce;
        if (GatewayInput.Property(data,"presences").ValueKind == JsonValueKind.True && (!isBot || (intents & GatewayIntents.GuildPresences) != 0))
            payload["presences"] = chunk.Where(m => m.Recent).Select(m => m.Presence);
        await send("GUILD_MEMBERS_CHUNK", payload);
    }
}

    private async Task Lazy(long guild, JsonElement data, Func<string,object,Task> send, SpacebarEvents events, SpacebarEvents.Subscription sub)
    {
        if (!await CanViewGuild(guild)) return;
        var requested = GatewayInput.Property(data, "members");
        if (requested.ValueKind == JsonValueKind.Array && requested.GetArrayLength() > 0)
        {
            var members = await Members(guild, GatewayInput.Ids(requested, 1000), null, 0, 1000);
            foreach (var member in members)
            {
                if (!events.Watch(sub, guild, GatewayInput.Id(member.Member["id"]!.ToString()))) continue;
                member.Presence["guild_id"] = AccountSql.Id(guild);
                await send("PRESENCE_UPDATE", member.Presence);
            }
        }
        var channels = GatewayInput.Property(data, "channels");
        if (channels.ValueKind == JsonValueKind.Undefined) return;
        if (channels.ValueKind != JsonValueKind.Object) throw GatewayInput.Invalid();
        foreach (var channel in channels.EnumerateObject().Take(1)) // upstream uses the first channel only
        {
            long id = GatewayInput.Id(channel.Name);
            if (!await EfGatewayReads.ChannelInGuild(EfGatewayReads.Context(http), ct, id, guild) ||
                (await ChannelAccess.BitsAsync(store, User, id) & GuildPerm.View) == 0) return;
            if (channel.Value.ValueKind != JsonValueKind.Array || channel.Value.GetArrayLength() > 32) throw GatewayInput.Invalid();
            var ops = new List<object>(); var groups = new Dictionary<string,int>();
            foreach (var range in channel.Value.EnumerateArray())
            {
                if (range.ValueKind != JsonValueKind.Array || range.GetArrayLength() != 2 || !range[0].TryGetInt32(out int start) || !range[1].TryGetInt32(out int end) || start < 0 || end < start || end - start >= 1000) throw GatewayInput.Invalid();
                var members = await Members(guild, null, null, start, end - start + 1, sorted: true);
                var items = new List<object>();
                foreach (var grouped in members.GroupBy(m => m.Group))
                {
                    var group = new { id = grouped.Key, count = grouped.Count() };
                    groups[group.id] = groups.GetValueOrDefault(group.id) + group.count;
                    items.Add(new { group });
                    foreach (var m in grouped)
                    {
                        events.Watch(sub, guild, GatewayInput.Id(m.Member["id"]!.ToString()));
                        m.Member["presence"] = m.Presence; items.Add(new { member = m.Member });
                    }
                }
                ops.Add(new { op = "SYNC", items, range = new[] { start, end } });
            }
            var counts = (await store.Rows("""
                SELECT COUNT(*) members,COUNT(online.id) online FROM dbo.members m OUTER APPLY (SELECT TOP(1) s.user_id id FROM dbo.sessions s
                WHERE s.user_id=m.id AND s.is_admin_session=0 AND s.status IN ('online','dnd','idle')) online WHERE m.guild_id=@g
                """, ("g", guild))).Single();
            var overwrites = await EfGatewayReads.ChannelOverwrites(EfGatewayReads.Context(http), ct, id) as string;
            await send("GUILD_MEMBER_LIST_UPDATE", new { guild_id = AccountSql.Id(guild), id = ListId(overwrites), member_count = counts["members"], online_count = counts["online"],
                ops, groups = groups.Select(g => new { id = g.Key, count = g.Value }) });
        }
    }

    private static string ListId(string? overwrites)
    {
        // MurmurHash3 x86_32, seed 0, as in LazyRequest.ts (keys contain only ASCII).
        if (overwrites == null) return "everyone";
        var acl = JsonSerializer.Deserialize<GuildOverwrite[]>(overwrites) ?? [];
        var keys = new List<string>();
        foreach (var item in acl)
        {
            if ((ulong.Parse(item.Allow, CultureInfo.InvariantCulture) & GuildPerm.View) != 0) keys.Add("allow:" + item.Id);
            else if ((ulong.Parse(item.Deny, CultureInfo.InvariantCulture) & GuildPerm.View) != 0) keys.Add("deny:" + item.Id);
        }
        if (keys.Count == 0) return "everyone";
        var text = System.Text.Encoding.ASCII.GetBytes(string.Join(',', keys.Order(StringComparer.Ordinal)));
        uint hash = 0;
        static uint Mix(uint k) => System.Numerics.BitOperations.RotateLeft(k * 0xcc9e2d51u, 15) * 0x1b873593u;
        int n = 0;
        for (; n + 4 <= text.Length; n += 4)
        {
            hash ^= Mix(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(text.AsSpan(n)));
            hash = System.Numerics.BitOperations.RotateLeft(hash, 13) * 5 + 0xe6546b64u;
        }
        uint tail = 0;
        for (int i = n; i < text.Length; i++) tail |= (uint)text[i] << ((i-n)*8);
        hash ^= Mix(tail); hash ^= (uint)text.Length; hash ^= hash >> 16; hash *= 0x85ebca6bu; hash ^= hash >> 13; hash *= 0xc2b2ae35u; hash ^= hash >> 16;
        return hash.ToString(CultureInfo.InvariantCulture);
    }
}
