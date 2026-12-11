// SPDX-License-Identifier: AGPL-3.0-or-later
// Official discord/discord-api-spec permission reads:
//   GET /channels/{channel_id}/permissions/member/{user_id}
//   GET /channels/{channel_id}/permissions/role/{role_id}
// The member route returns the member's fully cascaded channel permissions (guild roles,
// @everyone and the member overwrite); the role route returns the target role together with
// @everyone only (other roles and member overwrites excluded). Both apply the channel's
// overwrites, use the parent channel for threads, and honour ?implicit (default true): a
// member without VIEW_CHANNEL, or without CONNECT in a voice/stage channel, has the other
// permissions masked. The member route never masks when the subject is a bot.
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private const ulong ConnectPermission = 1UL << 20;

    private static bool ImplicitMasking(GuildRequest r)
    {
        if (!r.Http.Request.Query.TryGetValue("implicit", out var raw)) return true;
        return raw.ToString().ToLowerInvariant() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => throw GuildError.Invalid("implicit")
        };
    }

    // Caller gate shared by both routes (docs.discord.com "Get Channel Member/Role Permissions"):
    // VIEW_CHANNEL, plus CONNECT for voice and stage channels. The discord-api-spec documents no
    // such gate for these reads; the native visibility requirement is kept deliberately and is
    // asserted (with the bot-masking exemption, DM/group-DM and stage CONNECT) in
    // app_channels_contract.py.
    private static async Task<GuildRow> RequirePermissionChannel(GuildRequest r, long channelId)
    {
        var bits = await RequireChannel(r, channelId);
        var row = await ChannelAccess.ProbeAsync(r.Db, channelId, new ChannelAccess.LoopCache()) ?? throw GuildError.Channel();
        if (row.Int("type") is 2 or 13 && (bits & ConnectPermission) == 0) throw GuildError.Denied();
        return row;
    }

    // Threads use their parent channel's overwrites (and the parent's kind for implicit masking).
    private static async Task<GuildRow> PermissionChannel(GuildRequest r, GuildRow row)
    {
        if (row.Int("type") is 10 or 11 or 12 && row["parent_id"] != null)
            return await ChannelAccess.ProbeAsync(r.Db, row.Id("parent_id"), new ChannelAccess.LoopCache()) ?? row;
        return row;
    }

    private static async Task<bool> IsBot(GuildRequest r, long userId)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        return await ctx.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.Bot, r.Http.RequestAborted);
    }

    private static ulong Implicit(ulong bits, int channelType)
    {
        if ((bits & GuildPerm.View) == 0) return 0;
        if (channelType is 2 or 13 && (bits & ConnectPermission) == 0) return bits & GuildPerm.View;
        return bits;
    }

    private static async Task<IResult> ChannelMemberPermissions(GuildRequest r)
    {
        long channelId = r.Id("channelId");
        bool implicitPermissions = ImplicitMasking(r);
        var row = await RequirePermissionChannel(r, channelId);
        long target = r.Id("userId");
        ulong bits;
        if (row["guild_id"] is null)
        {
            // DM/group DM: only recipients have access; there are no roles to cascade.
            bits = await ChannelAccess.BitsAsync(r.Db, target, channelId);
            if (bits == 0) throw GuildError.Member();
        }
        else
        {
            long guildId = row.Id("guild_id");
            if (await ChannelAccess.GuildAsync(r.Db, target, guildId) is null) throw GuildError.Member();
            bits = await ChannelAccess.BitsAsync(r.Db, target, channelId);
        }
        if (implicitPermissions && !await IsBot(r, target))
            bits = Implicit(bits, (await PermissionChannel(r, row)).Int("type"));
        return Results.Json(new { permissions = bits.ToString(CultureInfo.InvariantCulture) });
    }

    private static async Task<IResult> ChannelRolePermissions(GuildRequest r)
    {
        long channelId = r.Id("channelId");
        bool implicitPermissions = ImplicitMasking(r);
        var row = await RequirePermissionChannel(r, channelId);
        long roleId = r.Id("roleId");
        if (row["guild_id"] is null) throw GuildError.Role();
        long guildId = row.Id("guild_id");
        var roles = await r.Db.Rows("SELECT id,permissions FROM dbo.roles WHERE guild_id=@g AND id IN (@everyone,@role)",
            ("g", guildId), ("everyone", guildId), ("role", roleId));
        string? everyone = roles.FirstOrDefault(x => x.Id() == guildId)?["permissions"]?.ToString();
        string? target = roleId == guildId ? everyone : roles.FirstOrDefault(x => x.Id() == roleId)?["permissions"]?.ToString();
        if (everyone is null || target is null) throw GuildError.Role();
        if (!ulong.TryParse(everyone, NumberStyles.None, CultureInfo.InvariantCulture, out ulong everyoneBits) ||
            !ulong.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out ulong targetBits))
            throw GuildError.Role();
        ulong bits = everyoneBits | targetBits;
        var permissionRow = await PermissionChannel(r, row);
        if ((bits & GuildPerm.Admin) != 0) bits = GuildPerm.All;
        else bits = ApplyRoleOverwrites(bits, guildId, roleId, permissionRow["acl"] as string);
        if (implicitPermissions) bits = Implicit(bits, permissionRow.Int("type"));
        return Results.Json(new { permissions = bits.ToString(CultureInfo.InvariantCulture) });
    }

    // discord-oss Permissions.channelPermission order for a role view: @everyone first, then the
    // target role. Member (type 1) overwrites and unrelated roles are ignored.
    private static ulong ApplyRoleOverwrites(ulong bits, long guildId, long roleId, string? json)
    {
        if (json is null) return bits;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return 0;
            var everyone = (Allow: 0UL, Deny: 0UL);
            var role = (Allow: 0UL, Deny: 0UL);
            var seen = new HashSet<(long, int)>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("id", out var idValue) ||
                    !long.TryParse(idValue.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 ||
                    !item.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.Number ||
                    !typeValue.TryGetInt32(out int type) || type is not (0 or 1) || !seen.Add((id, type)) ||
                    !item.TryGetProperty("allow", out var allowValue) || !item.TryGetProperty("deny", out var denyValue) ||
                    !ulong.TryParse(allowValue.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var allow) ||
                    !ulong.TryParse(denyValue.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var deny)) return 0;
                // Overwrite type 0 is a role (the @everyone role is the guild id); type 1 is a
                // member and is deliberately ignored by the role view.
                if (type == 0 && id == guildId) { everyone.Allow |= allow; everyone.Deny |= deny; }
                else if (type == 0 && id == roleId && roleId != guildId) { role.Allow |= allow; role.Deny |= deny; }
            }
            foreach (var bucket in new[] { everyone, role })
                bits = (bits & ~bucket.Deny) | (bucket.Allow & ~GuildPerm.Admin);
            return bits;
        }
        catch (JsonException) { return 0; }
    }
}
