// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar guild API port; upstream copyright (C) 2023 Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        // rigel roles.rs: separate hoist ordering, independent of the permission position.
        Map(app, "PATCH", GuildPath + "/roles/hoist-positions", ModifyHoistPositions);
        Map(app, "DELETE", GuildPath + "/roles/hoist-positions", ResetHoistPositions);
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

    // discord-oss roleAuthorization.authorizeRolePermissions: a non-owner may only add permission
    // bits they already hold (bits being removed are unrestricted), and never exceed their own.
    private static string AuthorizeRolePermissions(GuildAuthority auth, ulong requested, ulong previous = 0)
    {
        if (!auth.Owner && (requested & ~previous & ~auth.Bits) != 0) throw GuildError.Denied();
        return requested.ToString(CultureInfo.InvariantCulture);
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
        await r.RequireMfa(gid, GuildPerm.Roles);
        long id = r.Next();
        await InsertRole(r, gid, id, await r.Body(), auth);
        var role = await RoleRow(r, gid, id);
        await AuditRole(r, gid, 30, id, null, role);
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
        if (!fields.ContainsKey("permissions")) fields["permissions"] = AuthorizeRolePermissions(auth, ulong.Parse((string)everyone["permissions"]!, CultureInfo.InvariantCulture));
        await ResolveRoleIcon(r, id, fields, body);
        int pos = body.TryGetProperty("position", out var position) ? Number(position, "position", 1, 999) : 1;
        // discord-oss roles/index.ts assertRolePosition: no cap to the role count.
        if (!auth.Owner && pos > auth.Highest) throw GuildError.Denied();
        await r.Db.Write("""
            -- discord-oss roles/index.ts moves EVERY non-@everyone role up one position,
            -- regardless of the requested position.
            UPDATE dbo.roles SET position=position+1 WHERE guild_id=@g AND id<>@g;
            INSERT dbo.roles(id,guild_id,name,color,colors,position,hoist,managed,mentionable,permissions,flags)
            VALUES(@r,@g,'new role',0,N'{"primary_color":0}',@pos,0,0,0,'0',0)
            """, ("g", gid), ("r", id), ("pos", pos));
        await r.Db.Update("roles", fields, "id=@r AND guild_id=@g", ("r", id), ("g", gid));
    }

    private static async Task CreateInitialRoles(GuildRequest r, long gid, JsonElement roles, Dictionary<string, long> aliases)
    {
        if (roles.ValueKind != JsonValueKind.Array || roles.GetArrayLength() > 999) throw GuildError.Invalid("roles");
        var auth = await r.Authority(gid, GuildPerm.Roles);
        await r.RequireMfa(gid, GuildPerm.Roles);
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
                    fields[p.Name] = AuthorizeRolePermissions(auth, value, old); break;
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
        await r.RequireMfa(gid, GuildPerm.Roles);
        var old = await RoleRow(r, gid, id);
        CanManageRole(auth, old, true);
        var body = await r.Body();
        var fields = RoleFields(body, auth, old);
        await ResolveRoleIcon(r, id, fields, body);
        if (id == gid && fields.TryGetValue("name", out var name) && !Equals(name, "@everyone")) throw GuildError.Invalid("name");
        if (body.TryGetProperty("position", out var pos)) await MoveRole(r, gid, old, Number(pos, "position", 0, 999), auth);
        await r.Db.Update("roles", fields, "id=@id AND guild_id=@g", ("g", gid), ("id", id));
        var role = await RoleRow(r, gid, id);
        await AuditRole(r, gid, 31, id, old, role);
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
        await r.RequireMfa(gid, GuildPerm.Roles);
        var body = await r.Body(JsonValueKind.Array);
        var seen = new HashSet<long>();
        var updates = new List<(long Id, int Position)>();
        foreach (var item in body.EnumerateArray())
        {
            Only(item, "id", "position");
            if (!item.TryGetProperty("id", out var i) || !item.TryGetProperty("position", out var pos)) throw GuildError.Invalid("position");
            long id = Id(i, "id");
            // authorizeRolePositions: duplicate ids and bad positions are MISSING_PERMISSIONS, not a 400.
            if (!seen.Add(id)) throw GuildError.Denied();
            var role = await RoleRow(r, gid, id);
            int position = Number(pos, "position", 0, 999);
            if (position != role.Int("position"))
            {
                // assertRoleEditable(..., allowEveryone: false, allowManaged: true): managed roles may be
                // reordered, @everyone may not.
                if (role.Id() == gid) throw GuildError.Denied();
                if (!auth.Owner && (role.Int("position") >= auth.Highest || position >= auth.Highest)) throw GuildError.Denied();
                if (position < 1) throw GuildError.Denied();
            }
            updates.Add((id, position));
        }
        // Upstream assigns each requested position directly (no shifting of neighbours).
        await using (var ctx = GuildEfWrites.Bound(r))
            foreach (var (id, position) in updates)
                await ctx.Roles.Where(x => x.GuildId == gid && x.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Position, position), r.Http.RequestAborted);
        // discord-oss roles/index.ts PATCH answers every guild role ordered by position, not just the
        // ones this request touched; every role named in the body gets GUILD_ROLE_UPDATE.
        var all = await RoleRows(r, gid);
        var audience = await r.Audience(gid);
        foreach (var role in all.Where(x => seen.Contains(x.Id()))) r.Emit(audience, "GUILD_ROLE_UPDATE", new { guild_id = Snow(gid), role });
        return Results.Json(all);
    }

    private static async Task<IResult> DeleteRole(GuildRequest r)
    {
        long gid = r.Guild, id = r.Id("roleId");
        var auth = await r.Authority(gid, GuildPerm.Roles);
        await r.RequireMfa(gid, GuildPerm.Roles);
        var role = await RoleRow(r, gid, id);
        // discord-oss roles/#role_id/index.ts rejects the @everyone role with a plain 400 HTTPError.
        if (id == gid) throw new GuildError(400, 0, "You can't delete the @everyone role");
        CanManageRole(auth, role);
        await AuditRole(r, gid, 32, id, role, null);
        // discord-oss roles/#role_id/index.ts deletes the row and leaves the position gap.
        await r.Db.Write("DELETE FROM dbo.roles WHERE id=@id AND guild_id=@g", ("id", id), ("g", gid));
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
        // discord-oss member-ids.ts never loads the role: an unknown role id simply matches no
        // member_roles rows and answers []. @g==@id (the @everyone role) short-circuits to [].
        if (gid == id) return Results.Json(Array.Empty<string>());
        await using var ctx = GuildEfWrites.Bound(r);
        var members = await ctx.Members.AsNoTracking().Where(m => m.GuildId == gid)
            .Join(ctx.MemberRoles.Where(mr => mr.RoleId == id), m => m.Index, mr => mr.Index, (m, _) => m.Id)
            .OrderBy(memberId => memberId).Take(100).ToListAsync(r.Http.RequestAborted);
        return Results.Json(members.Select(Snow));
    }

    // discord-oss roles/#role_id/members.ts: member_ids must be at most 30 numeric strings; the
    // role is only ever added (never removed), and the response maps every found member id to its
    // public member row (with @everyone filtered out of roles).
    private static async Task<IResult> BulkRoleMembers(GuildRequest r)
    {
        long gid = r.Guild, roleId = r.Id("roleId");
        var auth = await r.Authority(gid, GuildPerm.Roles);
        await r.RequireMfa(gid, GuildPerm.Roles);
        var body = await r.Body();
        Only(body, "member_ids");
        if (!body.TryGetProperty("member_ids", out var ids) || ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() > 30)
            throw GuildError.Invalid("member_ids");
        var wanted = new List<long>();
        foreach (var value in ids.EnumerateArray())
        {
            // Upstream requires strings matching /^[0-9]{1,20}$/, not numbers or arbitrary ids.
            string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (text == null || text.Length is < 1 or > 20 || !text.All(char.IsAsciiDigit)) throw GuildError.Invalid("member_ids");
            long id = long.Parse(text, CultureInfo.InvariantCulture);
            if (!wanted.Contains(id)) wanted.Add(id);
        }
        if (roleId == gid) throw new GuildError(400, 50028, "Invalid role");
        var role = await RoleRow(r, gid, roleId);
        CanManageRole(auth, role);
        var audience = await r.Audience(gid);
        HashSet<long> holders;
        Dictionary<long, long> indexes;
        await using (var ctx = GuildEfWrites.Bound(r))
        {
            indexes = await ctx.Members.AsNoTracking().Where(m => m.GuildId == gid && wanted.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, m => (long)m.Index, r.Http.RequestAborted);
            holders = (await ctx.Members.AsNoTracking().Where(m => m.GuildId == gid)
                .Join(ctx.MemberRoles.Where(mr => mr.RoleId == roleId), m => m.Index, mr => mr.Index, (m, _) => m.Id)
                .ToListAsync(r.Http.RequestAborted)).ToHashSet();
        }
        foreach (long id in wanted.Where(indexes.ContainsKey).Where(id => !holders.Contains(id)))
        {
            await SetRole(r, indexes[id], roleId, true);
            r.Emit(audience, "GUILD_MEMBER_UPDATE", await MemberRow(r, gid, id));
        }
        var result = new Dictionary<string, object?>();
        foreach (long id in wanted.Where(indexes.ContainsKey))
        {
            var row = await MemberRow(r, gid, id);
            row["roles"] = MemberRoleIds(row, gid);
            result[Snow(id)] = row;
        }
        return Results.Json(result);
    }

    // Discord filters the implicit @everyone role out of member role arrays.
    private static List<string> MemberRoleIds(GuildRow row, long gid) =>
        row["roles"] is JsonElement roles && roles.ValueKind == JsonValueKind.Array
            ? roles.EnumerateArray().Select(x => x.GetString()!).Where(x => x != Snow(gid)).ToList()
            : [];

    // discord-oss guilds/#guild_id/bulk/role.ts: one request applies/removes up to 250 roles
    // across up to limits.guild.maxBulkBanUsers members, with per-member hierarchy checks and
    // MEMBER_ROLE_UPDATE audit rows.
    private static async Task<IResult> BulkRole(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Roles);
        await r.RequireMfa(gid, GuildPerm.Roles);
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

    // ROLE_CREATE/UPDATE/DELETE audit entries: AuditLog.diff over the same keys upstream lists.
    private static readonly string[] RoleAuditKeys = ["name", "permissions", "color", "colors", "hoist", "mentionable", "icon", "unicode_emoji"];

    private static async Task AuditRole(GuildRequest r, long gid, int action, long target, GuildRow? before, GuildRow? after)
    {
        var changes = new List<Dictionary<string, object?>>();
        foreach (string key in RoleAuditKeys)
        {
            object? oldValue = before?[key];
            object? newValue = after?[key];
            if (JsonSerializer.Serialize(oldValue) == JsonSerializer.Serialize(newValue)) continue;
            changes.Add(new Dictionary<string, object?> { ["key"] = key, ["old_value"] = oldValue, ["new_value"] = newValue });
        }
        if (changes.Count == 0) return;
        // target_id is polymorphic (0048 dropped the stray user FK), so a role id goes there like upstream.
        await r.Db.Write("""
            INSERT dbo.audit_logs(id,guild_id,user_id,target_id,action_type,changes,options,reason)
            VALUES(@id,@g,@u,@target,@action,@changes,NULL,@reason)
            """, ("id", r.Next()), ("g", gid), ("u", r.User), ("target", target), ("action", action),
            ("changes", JsonSerializer.Serialize(changes)), ("reason", Reason(r)));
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

    // rigel services/role/positions.rs modify_role_hoist_positions: MANAGE_ROLES, a JSON array of
    // {id, hoist_position}, @everyone/unknown ids are a 400 and a role at/above the actor's highest
    // position is MISSING_PERMISSIONS. 204, one GUILD_ROLE_UPDATE per changed role.
    private static async Task<IResult> ModifyHoistPositions(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Roles);
        await r.RequireMfa(gid, GuildPerm.Roles);
        var body = await r.Body(JsonValueKind.Array);
        var updates = new List<(long Id, int Hoist)>();
        foreach (var item in body.EnumerateArray())
        {
            Only(item, "id", "hoist_position");
            if (!item.TryGetProperty("id", out var idValue) || !item.TryGetProperty("hoist_position", out var hoistValue))
                throw GuildError.Invalid(item.TryGetProperty("id", out _) ? "hoist_position" : "id");
            long id = Id(idValue, "id");
            int hoist = Number(hoistValue, "hoist_position", int.MinValue, int.MaxValue);
            if (id == gid || updates.Any(x => x.Id == id)) throw GuildError.Invalid("id");
            updates.Add((id, hoist));
        }
        if (updates.Count > await Setting(r, "limits_guild_maxRoles", 1000)) throw GuildError.Invalid("roles");
        var changed = new List<(long Id, int? Old, int New)>();
        foreach (var (id, hoist) in updates)
        {
            var row = (await r.Db.Rows("SELECT id,position,hoist_position FROM dbo.roles WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND guild_id=@g", ("id", id), ("g", gid)))
                .SingleOrDefault() ?? throw GuildError.Invalid("id");
            if (!auth.Owner && row.Int("position") >= auth.Highest) throw GuildError.Denied();
            int? old = row["hoist_position"] is null ? null : Convert.ToInt32(row["hoist_position"], CultureInfo.InvariantCulture);
            if (old == hoist) continue;
            await r.Db.Write("UPDATE dbo.roles SET hoist_position=@h WHERE id=@id AND guild_id=@g", ("h", hoist), ("id", id), ("g", gid));
            changed.Add((id, old, hoist));
        }
        if (changed.Count == 0) return Results.NoContent();
        var audience = await r.Audience(gid);
        foreach (var (id, old, hoist) in changed)
        {
            var role = await RoleRow(r, gid, id);
            r.Emit(audience, "GUILD_ROLE_UPDATE", new { guild_id = Snow(gid), role });
            await AuditHoistPosition(r, gid, id, old, hoist);
        }
        return Results.NoContent();
    }

    // rigel reset_role_hoist_positions: clear every stored hoist position; a non-owner must
    // outrank all of the affected roles. 204 with GUILD_ROLE_UPDATE for each cleared role.
    private static async Task<IResult> ResetHoistPositions(GuildRequest r)
    {
        long gid = r.Guild;
        var auth = await r.Authority(gid, GuildPerm.Roles);
        await r.RequireMfa(gid, GuildPerm.Roles);
        var rows = await r.Db.Rows("SELECT id,position,hoist_position FROM dbo.roles WITH (UPDLOCK,HOLDLOCK) WHERE guild_id=@g AND hoist_position IS NOT NULL ORDER BY position", ("g", gid));
        if (rows.Count == 0) return Results.NoContent();
        if (!auth.Owner && rows.Any(row => row.Int("position") >= auth.Highest)) throw GuildError.Denied();
        await r.Db.Write("UPDATE dbo.roles SET hoist_position=NULL WHERE guild_id=@g AND hoist_position IS NOT NULL", ("g", gid));
        var audience = await r.Audience(gid);
        foreach (var row in rows)
        {
            long id = row.Id();
            var role = await RoleRow(r, gid, id);
            r.Emit(audience, "GUILD_ROLE_UPDATE", new { guild_id = Snow(gid), role });
            await AuditHoistPosition(r, gid, id, row["hoist_position"] is null ? null : Convert.ToInt32(row["hoist_position"], CultureInfo.InvariantCulture), null);
        }
        return Results.NoContent();
    }

    private static Task AuditHoistPosition(GuildRequest r, long gid, long roleId, int? oldValue, int? newValue) =>
        r.Db.Write("""
            INSERT dbo.audit_logs(id,guild_id,user_id,target_id,action_type,changes,options,reason)
            VALUES(@id,@g,@u,@target,31,@changes,NULL,@reason)
            """, ("id", r.Next()), ("g", gid), ("u", r.User), ("target", roleId),
            ("changes", JsonSerializer.Serialize(new[] { new { key = "hoist_position", old_value = oldValue, new_value = newValue } })),
            ("reason", Reason(r)));
}
