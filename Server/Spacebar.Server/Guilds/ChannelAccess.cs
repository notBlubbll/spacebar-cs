// SPDX-License-Identifier: AGPL-3.0-or-later
// Permission flag definitions and DM mask follow Spacebar fb69198a, src/util/util/Permissions.ts
// (derived from discord.js, Copyright 2015–2021 Amish Shah, Apache-2.0).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class GuildPerm
{
    internal const ulong Kick = 1UL << 1, Admin = 1UL << 3, Channels = 1UL << 4, Guild = 1UL << 5,
        View = 1UL << 10, History = 1UL << 16, Nick = 1UL << 26, Nicknames = 1UL << 27, Roles = 1UL << 28,
        Threads = 1UL << 34, Moderate = 1UL << 40;
    internal const ulong All = (1UL << 54) - 1;
    internal const ulong Dm = View | History | Channels | (1UL << 6) | (1UL << 9) | (1UL << 11) | (1UL << 14) |
        (1UL << 15) | (1UL << 17) | (1UL << 18) | (1UL << 20) | (1UL << 21) | (1UL << 51);
}

internal sealed record GuildAuthority(bool Owner, long MemberIndex, int Highest, HashSet<long> Roles, ulong Base, ulong Restriction)
{
    internal ulong Bits => Base & Restriction;
}

internal static class ChannelProbe
{
    internal const string Sql = "SELECT id, guild_id, owner_id, type, parent_id, permission_overwrites AS acl FROM dbo.channels WHERE id=@c";
}

internal sealed record GuildOverwrite([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("type")] int Type,
    [property: JsonPropertyName("allow")] string Allow, [property: JsonPropertyName("deny")] string Deny)
{
    internal static GuildOverwrite Parse(JsonElement item, string? target = null)
    {
        GuildInput.Only(item, "id", "type", "allow", "deny");
        if (!item.TryGetProperty("type", out var type)) throw GuildError.Invalid("type");
        long id = target == null && item.TryGetProperty("id", out var idProp) ? GuildInput.Id(idProp, "id") : GuildInput.Id(target, "id");
        if (target != null && item.TryGetProperty("id", out var supplied) && GuildInput.Id(supplied, "id") != id) throw GuildError.Invalid("id");
        ulong allow = item.TryGetProperty("allow", out var a) ? GuildInput.Bits(a, "allow") : 0;
        ulong deny = item.TryGetProperty("deny", out var d) ? GuildInput.Bits(d, "deny") : 0;
        return new(GuildInput.Snow(id), GuildInput.Number(type, "type", 0, 1), allow.ToString(CultureInfo.InvariantCulture), deny.ToString(CultureInfo.InvariantCulture));
    }
}

public static class ChannelAccess
{
    // A loop-scoped BitsAsync memo. Callers sweep ONE channel's audience or ONE guild's channel
    // list with no writes between iterations, so the repeated dbo.channels probe (and, for a
    // fixed caller+guild sweep, the member/roles authority) is identical on every iteration.
    // Instances never outlive their loop, so there is no invalidation to miss.
    internal sealed class LoopCache
    {
        internal readonly Dictionary<long, GuildRow?> Rows = [];
        internal readonly Dictionary<(long User, long Guild), GuildAuthority?> Authorities = [];
        internal GuildStore? Store;
    }

    internal static async Task<GuildRow?> ProbeAsync(GuildStore db, long channelId, LoopCache? memo)
    {
        if (memo is null) return (await db.Rows(ChannelProbe.Sql, ("c", channelId))).FirstOrDefault();
        if (!memo.Rows.TryGetValue(channelId, out var row)) memo.Rows[channelId] = row = (await db.Rows(ChannelProbe.Sql, ("c", channelId))).FirstOrDefault();
        return row;
    }

    public static async Task<bool> HasAsync(SqlConnection connection, long userId, long channelId, ulong permission, CancellationToken cancellationToken)
    {
        var bits = await BitsAsync(new GuildStore(connection, null, cancellationToken), userId, channelId);
        var required = permission | GuildPerm.View;
        return (bits & required) == required;
    }

    internal static async Task<bool> HasAsync(GuildStore db, long userId, long channelId, ulong permission, LoopCache? memo = null)
    {
        var bits = await BitsAsync(db, userId, channelId, memo);
        var required = permission | GuildPerm.View;
        return (bits & required) == required;
    }

    internal static async Task<GuildAuthority?> GuildAsync(GuildStore db, long userId, long guildId)
    {
        var rows = await db.Rows("""
            SELECT m.[index] AS member_index, g.owner_id, u.flags, m.communication_disabled_until,
                   r.id AS role_id, r.permissions, r.position
            FROM dbo.members m JOIN dbo.guilds g ON g.id=m.guild_id JOIN dbo.users u ON u.id=m.id
            JOIN dbo.roles r ON r.guild_id=m.guild_id AND (r.id=g.id OR EXISTS
                (SELECT 1 FROM dbo.member_roles mr WHERE mr.[index]=m.[index] AND mr.role_id=r.id))
            WHERE m.guild_id=@g AND m.id=@u
            """, ("g", guildId), ("u", userId));
        var first = rows.FirstOrDefault();
        if (first == null) return null;
        ulong bits = 0;
        int highest = 0;
        var roles = new HashSet<long>();
        foreach (var row in rows)
        {
            if (!ulong.TryParse(row["permissions"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong grants)) return null;
            bits |= grants;
            roles.Add(row.Id("role_id"));
            highest = Math.Max(highest, row.Int("position"));
        }
        if (!roles.Contains(guildId)) return null;
        bool owner = first["owner_id"] != null && first.Id("owner_id") == userId;
        if (owner || (bits & GuildPerm.Admin) != 0) bits = GuildPerm.All;
        ulong restriction = GuildPerm.All;
        var until = first["communication_disabled_until"];
        if (!owner && (until is DateTime utc && utc > DateTime.UtcNow || until is DateTimeOffset offset && offset > DateTimeOffset.UtcNow))
            restriction = GuildPerm.View | GuildPerm.History;
        if (!ulong.TryParse(first["flags"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong flags)) return null;
        if (!owner && (flags & (1UL << 44)) != 0) restriction &= GuildPerm.View | GuildPerm.History | GuildPerm.Nick;
        return new(owner, first.Id("member_index"), highest, roles, bits, restriction);
    }

    internal static async Task<ulong> BitsAsync(GuildStore db, long userId, long channelId, LoopCache? memo = null)
    {
        var row = memo is null ? (await db.Rows(ChannelProbe.Sql, ("c", channelId))).FirstOrDefault() : await ProbeAsync(db, channelId, memo);
        if (row == null) return 0;
        int type = row.Int("type");
        if (row["guild_id"] == null)
        {
            if (type is not (1 or 3)) return 0;
            // Closing a DM hides it in the sidebar; the recipient relation is still its access boundary.
            if (await db.Scalar("SELECT 1 FROM dbo.recipients WHERE channel_id=@c AND user_id=@u", ("c", channelId), ("u", userId)) == null) return 0;
            return type == 3 && row["owner_id"] != null && row.Id("owner_id") == userId ? GuildPerm.All : GuildPerm.Dm;
        }
        if (type is 1 or 3) return 0;
        long guildId = row.Id("guild_id");
        var auth = memo is null ? await GuildAsync(db, userId, guildId) : await CachedAsync(db, userId, guildId, memo);
        if (auth == null) return 0;
        if (type is 10 or 11 or 12)
        {
            if (row["parent_id"] == null) return 0;
            row = await ProbeAsync(db, row.Id("parent_id"), memo);
            if (row == null || row["guild_id"] == null || row.Id("guild_id") != guildId || row.Int("type") is not (0 or 5 or 15 or 16)) return 0;
        }
        var bits = ApplyOverwrites(auth, guildId, userId, row["acl"] as string);
        if (type == 12 && (bits & GuildPerm.Threads) == 0 &&
            await db.Scalar("SELECT 1 FROM dbo.thread_members WHERE id=@c AND member_idx=@i", ("c", channelId), ("i", auth.MemberIndex)) == null) return 0;
        return bits;
    }

    private static async Task<GuildAuthority?> CachedAsync(GuildStore db, long userId, long guildId, LoopCache memo)
    {
        if (!memo.Authorities.TryGetValue((userId, guildId), out var auth)) memo.Authorities[(userId, guildId)] = auth = await GuildAsync(db, userId, guildId);
        return auth;
    }

    private static ulong ApplyOverwrites(GuildAuthority auth, long guildId, long userId, string? json)
    {
        if (auth.Owner || (auth.Base & GuildPerm.Admin) != 0 || json == null) return auth.Bits;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return 0;
            // Apply @everyone first, aggregate role denies/allows, and apply the member override last.
            var buckets = new (ulong allow, ulong deny)[3];
            var seen = new HashSet<(long, int)>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idValue) ||
                    !long.TryParse(idValue.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 ||
                    !item.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.Number || !t.TryGetInt32(out int type) || type is not (0 or 1) ||
                    !seen.Add((id, type)) || !item.TryGetProperty("allow", out var a) || !item.TryGetProperty("deny", out var d) ||
                    !ulong.TryParse(a.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var allow) ||
                    !ulong.TryParse(d.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var deny)) return 0;
                int bucket = type == 1 ? (id == userId ? 2 : -1) : id == guildId ? 0 : auth.Roles.Contains(id) ? 1 : -1;
                if (bucket < 0) continue;
                buckets[bucket].allow |= allow;
                buckets[bucket].deny |= deny;
            }
            ulong bits = auth.Base;
            foreach (var bucket in buckets) bits = (bits & ~bucket.deny) | (bucket.allow & ~GuildPerm.Admin);
            return bits & auth.Restriction;
        }
        catch (JsonException) { return 0; }
    }
}
