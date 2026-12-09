// SPDX-License-Identifier: AGPL-3.0-or-later
// Permission flag definitions and DM mask follow Spacebar fb69198a, src/util/util/Permissions.ts
// (derived from discord.js, Copyright 2015–2021 Amish Shah, Apache-2.0).
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

internal static class GuildPerm
{
    internal const ulong Kick = 1UL << 1, Ban = 1UL << 2, Admin = 1UL << 3, Channels = 1UL << 4, Guild = 1UL << 5,
        View = 1UL << 10, ManageMessages = 1UL << 13, History = 1UL << 16, Nick = 1UL << 26, Nicknames = 1UL << 27, Roles = 1UL << 28,
        Webhooks = 1UL << 29, Emojis = 1UL << 30, Threads = 1UL << 34, Moderate = 1UL << 40,
        CreateExpressions = 1UL << 43;
    // discord-oss Permissions.ALL_PERMISSIONS is the OR of the defined flags, bits 0..52
    // (src/util/util/Permissions.ts:50-94); bit 53 is undefined and must stay clear.
    internal const ulong All = (1UL << 53) - 1;
    // discord-oss Permissions.ELEVATED_PERMISSIONS (src/util/util/Permissions.ts:96-107).
    internal const ulong Elevated = Admin | Kick | Ban | Channels | Guild | ManageMessages | Roles | Webhooks | Emojis | Threads | Moderate;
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

    // EF twin of ChannelProbe.Sql. permission_overwrites is aliased "acl" and left as text
    // (GuildStore does not treat "acl" as a JSON field). Bound to the caller's transaction.
    private static async Task<GuildRow?> LoadChannel(GuildStore db, long channelId)
    {
        await using var ctx = GuildEfWrites.Bound(db);
        var found = await ctx.Channels.AsNoTracking().Where(c => c.Id == channelId)
            .Select(c => new { c.Id, c.GuildId, c.OwnerId, c.Type, c.ParentId, c.PermissionOverwrites })
            .FirstOrDefaultAsync(db.Token);
        return found == null ? null : EfGuildReads.Row(
            ("id", (object?)found.Id), ("guild_id", (object?)found.GuildId), ("owner_id", (object?)found.OwnerId),
            ("type", (object?)found.Type), ("parent_id", (object?)found.ParentId), ("acl", (object?)found.PermissionOverwrites));
    }

    internal static async Task<GuildRow?> ProbeAsync(GuildStore db, long channelId, LoopCache? memo)
    {
        if (memo is null) return await LoadChannel(db, channelId);
        if (!memo.Rows.TryGetValue(channelId, out var row)) memo.Rows[channelId] = row = await LoadChannel(db, channelId);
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
        // EF twin of the member/guild/user/role join. No ORDER BY in the raw query; every row shares
        // the same member, so FirstOrDefault's member columns do not depend on row order.
        List<GuildRow> rows;
        await using (var ctx = GuildEfWrites.Bound(db))
        {
            var found = await (
                from m in ctx.Members.AsNoTracking()
                join g in ctx.Guilds.AsNoTracking() on m.GuildId equals g.Id
                join u in ctx.Users.AsNoTracking() on m.Id equals u.Id
                join r in ctx.Roles.AsNoTracking() on m.GuildId equals r.GuildId
                where m.GuildId == guildId && m.Id == userId &&
                      (r.Id == g.Id || ctx.MemberRoles.Any(mr => mr.Index == m.Index && mr.RoleId == r.Id))
                select new { m.Index, g.OwnerId, u.Flags, MemberFlags = m.Flags, m.CommunicationDisabledUntil, RoleId = r.Id, r.Permissions, r.Position }
            ).ToListAsync(db.Token);
            rows = found.Select(x => EfGuildReads.Row(
                ("member_index", (object?)x.Index), ("owner_id", (object?)x.OwnerId), ("flags", (object?)x.Flags),
                ("member_flags", (object?)x.MemberFlags),
                ("communication_disabled_until", (object?)x.CommunicationDisabledUntil), ("role_id", (object?)x.RoleId),
                ("permissions", (object?)x.Permissions), ("position", (object?)x.Position))).ToList();
        }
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
        // discord-oss Permissions.AUTOMOD_QUARANTINE_MEMBER_FLAGS (128|256|1024) applies the same
        // QUARANTINED_MASK from the member row, independently of the user-flag check above.
        long memberFlags = Convert.ToInt64(first["member_flags"] ?? 0);
        if (!owner && (memberFlags & (128 | 256 | 1024)) != 0) restriction &= GuildPerm.View | GuildPerm.History | GuildPerm.Nick;
        return new(owner, first.Id("member_index"), highest, roles, bits, restriction);
    }

    // discord-oss getPermission: without a member row the caller is a lurker only in a
    // DISCOVERABLE guild, where @everyone's permissions apply masked to VIEW_CHANNEL |
    // READ_MESSAGE_HISTORY. Channel-list callers use this instead of GuildRequest.Authority so the
    // lurker path stays scoped to that route.
    internal static async Task<GuildAuthority?> LurkerAsync(GuildStore db, long userId, long guildId)
    {
        if (await GuildAsync(db, userId, guildId) is GuildAuthority member) return member;
        string? featuresJson;
        int? everyonePosition;
        string? everyonePermissions;
        await using (var ctx = GuildEfWrites.Bound(db))
        {
            featuresJson = await ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId)
                .Select(g => g.Features).FirstOrDefaultAsync(db.Token);
            if (featuresJson == null) return null;
            var everyone = await ctx.Roles.AsNoTracking()
                .Where(role => role.Id == guildId && role.GuildId == guildId)
                .Select(role => new { role.Position, role.Permissions }).FirstOrDefaultAsync(db.Token);
            if (everyone == null) return null;
            everyonePosition = everyone.Position;
            everyonePermissions = everyone.Permissions;
        }
        var features = JsonSerializer.Deserialize<HashSet<string>>(featuresJson) ?? [];
        if (!features.Contains("DISCOVERABLE")) return null;
        if (!ulong.TryParse(everyonePermissions, NumberStyles.None, CultureInfo.InvariantCulture, out ulong bits)) return null;
        if ((bits & GuildPerm.Admin) != 0) bits = GuildPerm.All;
        return new GuildAuthority(false, -1, everyonePosition ?? 0, [guildId], bits, GuildPerm.View | GuildPerm.History);
    }

    internal static async Task<ulong> BitsAsync(GuildStore db, long userId, long channelId, LoopCache? memo = null)
    {
        var row = memo is null ? await LoadChannel(db, channelId) : await ProbeAsync(db, channelId, memo);
        if (row == null) return 0;
        int type = row.Int("type");
        if (row["guild_id"] == null)
        {
            if (type is not (1 or 3)) return 0;
            // Closing a DM hides it in the sidebar; the recipient relation is still its access boundary.
            bool recipient;
            await using (var ctx = GuildEfWrites.Bound(db))
                recipient = await ctx.Recipients.AsNoTracking().AnyAsync(x => x.ChannelId == channelId && x.UserId == userId, db.Token);
            if (!recipient) return 0;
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
        if (type == 12 && (bits & GuildPerm.Threads) == 0)
        {
            bool joined;
            await using (var threadCtx = GuildEfWrites.Bound(db))
                joined = await threadCtx.ThreadMembers.AsNoTracking().AnyAsync(t => t.Id == channelId && t.MemberIdx == (int)auth.MemberIndex, db.Token);
            if (!joined) return 0;
        }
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
