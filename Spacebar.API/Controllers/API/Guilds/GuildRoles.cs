// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using static Spacebar.Server.GuildInput;

namespace Spacebar.Server;

public static partial class GuildEndpoints
{
    private static void MapRoles(WebApplication app)
    {
        Map(app, "GET", GuildPath + "/roles", async r => { await r.Authority(r.Guild); return Results.Json(await EfGuildReads.RoleRows(EfGuildReads.Context(r), r, r.Guild)); });
        Map(app, "GET", RolePath, async r => { await r.Authority(r.Guild); return Results.Json(await EfGuildReads.RoleRow(EfGuildReads.Context(r), r, r.Guild, r.Id("roleId"))); });
        Map(app, "POST", GuildPath + "/roles", CreateRole);
        Map(app, "PATCH", GuildPath + "/roles", MoveRoles);
        Map(app, "PATCH", RolePath, EditRole);
        Map(app, "DELETE", RolePath, DeleteRole);
        Map(app, "GET", GuildPath + "/roles/member-counts", RoleCounts);
        Map(app, "GET", RolePath + "/member-ids", RoleMemberIds);
        Map(app, "PATCH", RolePath + "/members", BulkRoleMembers);
        Map(app, "POST", GuildPath + "/bulk/role", BulkRole);
    }

    // Same projection as the old RoleSelect (NULL AS description, ORDER BY position,id), bound to the
    // request transaction so a role insert earlier in the handler is visible to the read-back.
    private static async Task<List<GuildRow>> RoleRows(GuildRequest r, long gid)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        return await EfGuildReads.RoleRows(ctx, r, gid);
    }

    private static async Task<GuildRow> RoleRow(GuildRequest r, long gid, long id)
    {
        await using var ctx = GuildEfWrites.Bound(r);
        return await EfGuildReads.RoleRow(ctx, r, gid, id);
    }

    private static void CanManageRole(GuildAuthority auth, GuildRow role, bool allowEveryone = false)
    {
        if ((bool)role["managed"]! || (!allowEveryone && role.Id() == role.Id("guild_id")) || (!auth.Owner && role.Int("position") >= auth.Highest)) throw GuildError.Denied();
    }

    // Resolves the pending-icon marker left by RoleFields into the stored content hash.
    private static async Task ResolveRoleIcon(GuildRequest r, long roleId, Dictionary<string, object?> fields, JsonElement body)
    {
        if (fields.TryGetValue("icon", out var pending) && pending is string marker && marker == RoleIconPending)
            fields["icon"] = await AccountEndpoints.SaveGuildImage(r.Http, "role-icons", roleId, body.GetProperty("icon"), r.Http.RequestAborted);
    }

    private static async Task<IResult> CreateRole(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Roles);
        long id = r.Next();
        await InsertRole(r, gid, id, await r.Body(), auth);
        var role = await RoleRow(r, gid, id);
        r.Emit(await r.Audience(gid), "GUILD_ROLE_CREATE", new { guild_id = Snow(gid), role });
        return Results.Json(role);
    }

    private static async Task InsertRole(GuildRequest r, long gid, long id, JsonElement body, GuildAuthority auth, bool template = false)
    {
        var everyone = await RoleRow(r, gid, gid);
        int count;
        await using (var ctx = GuildEfWrites.Bound(r))
            count = await ctx.Roles.AsNoTracking().CountAsync(role => role.GuildId == gid, r.Http.RequestAborted);
        if (count >= await Setting(r, "limits_guild_maxRoles", 1000)) throw new GuildError(400, 30005, "Maximum number of guild roles reached");
        var fields = RoleFields(body, auth, null, template);
        if (!fields.ContainsKey("permissions")) fields["permissions"] = (ulong.Parse((string)everyone["permissions"]!, CultureInfo.InvariantCulture) & auth.Bits).ToString(CultureInfo.InvariantCulture);
        await ResolveRoleIcon(r, id, fields, body);
        int pos = body.TryGetProperty("position", out var position) ? Number(position, "position", 1, 999) : 1;
        pos = Math.Min(pos, count);
        if (!auth.Owner && pos > auth.Highest) throw GuildError.Denied();
        await r.Db.Write("""
            UPDATE dbo.roles SET position=position+1 WHERE guild_id=@g AND position>=@pos AND id<>@g;
            INSERT dbo.roles(id,guild_id,name,color,colors,position,hoist,managed,mentionable,permissions,flags)
            VALUES(@r,@g,'new role',0,N'{"primary_color":0}',@pos,0,0,0,'0',0)
            """, ("g", gid), ("r", id), ("pos", pos));
        await r.Db.Update("roles", fields, "id=@r AND guild_id=@g", ("r", id), ("g", gid));
    }

    private static async Task CreateInitialRoles(GuildRequest r, long gid, JsonElement roles, Dictionary<string, long> aliases)
    {
        if (roles.ValueKind != JsonValueKind.Array || roles.GetArrayLength() > 999) throw GuildError.Invalid("roles");
        var auth = await r.Authority(gid, GuildPerm.Roles);
        bool hasEveryone = false;
        foreach (var body in roles.EnumerateArray())
        {
            if (body.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("roles");
            var alias = body.TryGetProperty("id", out var a) ? Alias(a) : null;
            if (alias == "0")
            {
                if (hasEveryone) throw GuildError.Invalid("duplicate role id");
                hasEveryone = true;
                var fields = RoleFields(body, auth, await RoleRow(r, gid, gid), true);
                fields.Remove("icon");
                fields["name"] = "@everyone";
                await r.Db.Update("roles", fields, "id=@g AND guild_id=@g", ("g", gid));
                continue;
            }
            long id = r.Next();
            if (alias != null && !aliases.TryAdd(alias, id)) throw GuildError.Invalid("duplicate role id");
            await InsertRole(r, gid, id, body, auth, true);
        }
    }

    // A non-null icon in RoleFields is a pending data-URI upload; the async callers resolve it to a hash.
    private const string RoleIconPending = "\u0001pending-role-icon";

    private static Dictionary<string, object?> RoleFields(JsonElement body, GuildAuthority auth, GuildRow? previous, bool template = false)
    {
        Only(body, "id", "name", "permissions", "color", "colors", "hoist", "mentionable", "unicode_emoji", "icon", "position");
        if (!template && body.TryGetProperty("id", out _)) throw GuildError.Invalid("id");
        var fields = new Dictionary<string, object?>();
        foreach (var p in body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "id": case "position": break;
                case "name": fields[p.Name] = String(p.Value, p.Name, 1, 255); break;
                case "permissions":
                    ulong value = Bits(p.Value, p.Name);
                    ulong old = previous == null ? 0 : ulong.Parse((string)previous["permissions"]!, CultureInfo.InvariantCulture);
                    if (((value ^ old) & ~auth.Bits) != 0) throw GuildError.Denied();
                    fields[p.Name] = value.ToString(CultureInfo.InvariantCulture); break;
                case "mentionable": case "hoist": fields[p.Name] = Bool(p.Value, p.Name); break;
                case "unicode_emoji": fields[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : String(p.Value, p.Name, 0, 32); break;
                case "icon":
                    // discord-oss roles/#role_id/index.ts: icon ? handleFile(`/role-icons/${role_id}`, icon) : null.
                    // RoleFields is synchronous; the caller (EditRole/CreateRole) resolves the upload and
                    // replaces this marker with the stored hash before writing.
                    fields[p.Name] = p.Value.ValueKind == JsonValueKind.Null ? null : RoleIconPending; break;
                case "color": case "colors": break;
            }
        }
        if (body.TryGetProperty("colors", out var colors))
        {
            Only(colors, "primary_color", "secondary_color", "tertiary_color");
            if (!colors.TryGetProperty("primary_color", out var primary)) throw GuildError.Invalid("primary_color");
            var values = new Dictionary<string, int?>();
            foreach (var p in colors.EnumerateObject()) values[p.Name] = p.Value.ValueKind == JsonValueKind.Null && p.Name != "primary_color" ? null : Number(p.Value, p.Name, 0, 0xffffff);
            fields["color"] = Number(primary, "primary_color", 0, 0xffffff);
            fields["colors"] = JsonSerializer.Serialize(values);
        }
        else if (body.TryGetProperty("color", out var color))
        {
            int value = Number(color, "color", 0, 0xffffff);
            fields["color"] = value;
            fields["colors"] = JsonSerializer.Serialize(new { primary_color = value });
        }
        return fields;
    }

    private static async Task<IResult> EditRole(GuildRequest r)
    {
        long gid = r.Guild, id = r.Id("roleId");
        var auth = await r.Authority(gid, GuildPerm.Roles);
        var old = await RoleRow(r, gid, id);
        CanManageRole(auth, old, true);
        var body = await r.Body();
        var fields = RoleFields(body, auth, old);
        await ResolveRoleIcon(r, id, fields, body);
        if (id == gid && fields.TryGetValue("name", out var name) && !Equals(name, "@everyone")) throw GuildError.Invalid("name");
        if (body.TryGetProperty("position", out var pos)) await MoveRole(r, gid, old, Number(pos, "position", 0, 999), auth);
        await r.Db.Update("roles", fields, "id=@id AND guild_id=@g", ("g", gid), ("id", id));
        var role = await RoleRow(r, gid, id);
        r.Emit(await r.Audience(gid), "GUILD_ROLE_UPDATE", new { guild_id = Snow(gid), role });
        return Results.Json(role);
    }

    private static async Task MoveRole(GuildRequest r, long gid, GuildRow role, int position, GuildAuthority auth)
    {
        long id = role.Id();
        if (position == role.Int("position")) return;
        CanManageRole(auth, role);
        if (position < 1 || !auth.Owner && position >= auth.Highest) throw GuildError.Denied();
        int max;
        int oldPos = role.Int("position");
        await using (var ctx = GuildEfWrites.Bound(r))
            max = await ctx.Roles.AsNoTracking().Where(x => x.GuildId == gid).MaxAsync(x => (int?)x.Position, r.Http.RequestAborted) ?? 0;
        int newPos = Math.Min(position, max);
        await using (var ctx = GuildEfWrites.Bound(r))
            await ctx.Roles.Where(x => x.GuildId == gid && (x.Id == id || (x.Position > oldPos && x.Position <= newPos) || (x.Position >= newPos && x.Position < oldPos)))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Position, x => x.Id == id ? newPos : newPos > oldPos ? x.Position - 1 : x.Position + 1), r.Http.RequestAborted);
    }

    private static async Task<IResult> MoveRoles(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Roles);
        var body = await r.Body(JsonValueKind.Array);
        var seen = new HashSet<long>();
        foreach (var item in body.EnumerateArray())
        {
            Only(item, "id", "position");
            if (!item.TryGetProperty("id", out var i) || !item.TryGetProperty("position", out var pos)) throw GuildError.Invalid("position");
            long id = Id(i, "id");
            if (!seen.Add(id)) throw GuildError.Invalid("duplicate role");
            await MoveRole(r, gid, await RoleRow(r, gid, id), Number(pos, "position", 0, 999), auth);
        }
        var changed = (await RoleRows(r, gid)).Where(x => seen.Contains(x.Id())).ToList();
        var audience = await r.Audience(gid);
        foreach (var role in changed) r.Emit(audience, "GUILD_ROLE_UPDATE", new { guild_id = Snow(gid), role });
        return Results.Json(changed);
    }

    private static async Task<IResult> DeleteRole(GuildRequest r)
    {
        long gid = r.Guild, id = r.Id("roleId");
        var auth = await r.Authority(gid, GuildPerm.Roles);
        var role = await RoleRow(r, gid, id);
        CanManageRole(auth, role);
        await r.Db.Write("DELETE FROM dbo.roles WHERE id=@id AND guild_id=@g; UPDATE dbo.roles SET position=position-1 WHERE guild_id=@g AND position>@p",
            ("id", id), ("g", gid), ("p", role.Int("position")));
        r.Emit(await r.Audience(gid), "GUILD_ROLE_DELETE", new { guild_id = Snow(gid), role_id = Snow(id) });
        return Results.NoContent();
    }

    private static async Task<IResult> RoleCounts(GuildRequest r)
    {
        long gid = r.Guild;
        await r.Authority(gid);
        // EF twin of the LEFT JOIN member_roles/members count: COUNT(m.id) ignores roles with no matching member.
        await using var ctx = GuildEfWrites.Bound(r);
        var counts = await ctx.Roles.AsNoTracking().Where(role => role.GuildId == gid)
            .Select(role => new
            {
                role.Id,
                Total = ctx.MemberRoles.Count(mr => mr.RoleId == role.Id &&
                    ctx.Members.Any(m => m.Index == mr.Index && m.GuildId == role.GuildId))
            })
            .ToListAsync(r.Http.RequestAborted);
        return Results.Json(counts.ToDictionary(row => Snow(row.Id), row => row.Total));
    }

    private static async Task<IResult> RoleMemberIds(GuildRequest r)
    {
        long gid = r.Guild, id = r.Id("roleId");
        await r.Authority(gid);
        await RoleRow(r, gid, id);
        // @g<>@id drops the @everyone role (its id is the guild id) to an empty list, matching the raw predicate.
        if (gid == id) return Results.Json(Array.Empty<string>());
        await using var ctx = GuildEfWrites.Bound(r);
        var members = await ctx.Members.AsNoTracking().Where(m => m.GuildId == gid)
            .Join(ctx.MemberRoles.Where(mr => mr.RoleId == id), m => m.Index, mr => mr.Index, (m, _) => m.Id)
            .OrderBy(memberId => memberId).Take(100).ToListAsync(r.Http.RequestAborted);
        return Results.Json(members.Select(Snow));
    }

    private static async Task<IResult> BulkRoleMembers(GuildRequest r)
    {
        long gid = r.Guild, roleId = r.Id("roleId");
        var auth = await r.Authority(gid, GuildPerm.Roles);
        var role = await RoleRow(r, gid, roleId);
        CanManageRole(auth, role);
        var body = await r.Body();
        Only(body, "member_ids");
        if (!body.TryGetProperty("member_ids", out var ids) || ids.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("member_ids");
        var desired = ids.EnumerateArray().Select(i => Id(i, "member_ids")).ToHashSet();
        HashSet<long> holders;
        await using (var ctx = GuildEfWrites.Bound(r))
            holders = (await ctx.Members.AsNoTracking().Where(m => m.GuildId == gid)
                .Join(ctx.MemberRoles.Where(mr => mr.RoleId == roleId), m => m.Index, mr => mr.Index, (m, _) => m.Id)
                .ToListAsync(r.Http.RequestAborted)).ToHashSet();
        var audience = await r.Audience(gid);
        foreach (long id in holders.Except(desired).Concat(desired.Except(holders))) await AssignRole(r, gid, id, role, auth, desired.Contains(id), audience);
        return Results.NoContent();
    }

    // discord-oss guilds/#guild_id/bulk/role.ts: one request applies/removes up to 250 roles
    // across up to limits.guild.maxBulkBanUsers members, with per-member hierarchy checks and
    // MEMBER_ROLE_UPDATE audit rows.
    private static async Task<IResult> BulkRole(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Roles);
        var body = await r.Body();
        Only(body, "user_ids", "role_ids", "action");
        string action = body.TryGetProperty("action", out var actionElement) && actionElement.ValueKind == JsonValueKind.String
            ? actionElement.GetString()! : throw GuildError.Invalid("action");
        if (action is not ("add" or "remove")) throw GuildError.Invalid("action");
        var userIds = IdList(body, "user_ids", await Setting(r, "limits_guild_maxBulkBanUsers", 200));
        var roleIds = IdList(body, "role_ids", 250);
        if (roleIds.Contains(gid)) throw GuildError.Denied();

        var roles = new List<GuildRow>(roleIds.Count);
        foreach (long roleId in roleIds)
        {
            var role = await RoleRow(r, gid, roleId);
            CanManageRole(auth, role);
            if (action == "add") CanGrant(auth, role);
            roles.Add(role);
        }

        var audience = await r.Audience(gid);
        var applied = new List<string>();
        var unchanged = new List<string>();
        var failed = new List<object>();
        foreach (long member in userIds)
        {
            var target = await ChannelAccess.GuildAsync(r.Db, member, gid);
            if (target is null) { failed.Add(new { user_id = Snow(member), reason = "UNKNOWN_MEMBER" }); continue; }
            if (member != r.User && !auth.Owner && (target.Owner || target.Highest >= auth.Highest))
            { failed.Add(new { user_id = Snow(member), reason = "MISSING_PERMISSIONS" }); continue; }

            var changed = roles.Where(role => target.Roles.Contains(role.Id()) == (action == "remove")).ToList();
            if (changed.Count == 0) { unchanged.Add(Snow(member)); continue; }
            foreach (var role in changed) await SetRole(r, target.MemberIndex, role.Id(), action == "add");
            await AuditBulkRole(r, gid, member, action, changed);
            r.Emit(audience, "GUILD_MEMBER_UPDATE", await MemberRow(r, gid, member));
            applied.Add(Snow(member));
        }
        return Results.Json(new { applied_user_ids = applied, unchanged_user_ids = unchanged, failed });
    }

    private static List<long> IdList(JsonElement body, string field, int max)
    {
        if (!body.TryGetProperty(field, out var values) || values.ValueKind != JsonValueKind.Array)
            throw GuildError.Invalid(field);
        // discord-oss rejects the raw array length before dedupe, so duplicates do not hide an over-long list.
        int length = values.GetArrayLength();
        if (length < 1 || length > max) throw GuildError.Invalid(field);
        var result = new List<long>();
        foreach (var value in values.EnumerateArray())
        {
            long id = Id(value, field);
            if (!result.Contains(id)) result.Add(id);
        }
        if (result.Count == 0) throw GuildError.Invalid(field);
        return result;
    }

    private static async Task AuditBulkRole(GuildRequest r, long gid, long member, string action, List<GuildRow> changed)
    {
        string? reason = r.Http.Request.Headers["x-audit-log-reason"].ToString();
        var changes = new[] { new Dictionary<string, object?> {
            ["key"] = action == "add" ? "$add" : "$remove",
            ["new_value"] = changed.Select(role => new { id = Snow(role.Id()), name = role["name"] }).ToArray()
        } };
        await r.Db.Write("""
            INSERT dbo.audit_logs(id,guild_id,user_id,target_id,action_type,changes,options,reason)
            VALUES(@id,@g,@u,NULL,25,@changes,CASE WHEN @target IS NULL THEN NULL ELSE JSON_MODIFY('{}', '$._target', @target) END,@reason)
            """, ("id", r.Next()), ("g", gid), ("u", r.User),
            ("changes", JsonSerializer.Serialize(changes)), ("target", Snow(member)),
            ("reason", string.IsNullOrWhiteSpace(reason) ? null : reason));
    }
}
