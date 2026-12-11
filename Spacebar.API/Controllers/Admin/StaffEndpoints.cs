// SPDX-License-Identifier: AGPL-3.0-or-later
// Staff Roles System - 4 default roles: Admin, Moderator, Support, Read-only with rights system
// Ported from discord-oss (github.com/wypiek/discord-oss)

using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class StaffEndpoints
{
    public static void MapStaff(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin/staff").AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(RequireManageStaff);
        
        // Staff roles CRUD
        admin.MapGet("/roles", ListRoles);
        admin.MapPost("/roles", CreateRole);
        admin.MapPatch("/roles", ReorderRoles);
        admin.MapGet("/roles/{roleId:long}", GetRole);
        admin.MapPatch("/roles/{roleId:long}", UpdateRole);
        admin.MapDelete("/roles/{roleId:long}", DeleteRole);
        
        // Role member management is native extra surface kept deliberately (ADM-02):
        // upstream e9d908f3 has no /admin/staff/roles/{id}/members routes -- assignment
        // there is PUT /admin/users/{userId}/staff-roles -- but these routes are the only
        // assignment path in this file that runs StaffAlumniBadge sync, and the native
        // admin panel uses them. They apply the same rules as upstream's staff-roles PUT
        // (below-actor roles only, no self-change, no bot/deleted targets, alumni sync).
        // The former GET /admin/staff/audit-log was removed: it duplicated upstream
        // GET /api/admin/audit-log (Admin/AdminSystem.cs, VIEW_AUDIT_LOG, same
        // staff_audit_logs table), so there are no longer two audit surfaces.
        admin.MapGet("/roles/{roleId:long}/members", GetRoleMembers);
        admin.MapPut("/roles/{roleId:long}/members/{userId:long}", AddRoleMember);
        admin.MapDelete("/roles/{roleId:long}/members/{userId:long}", RemoveRoleMember);
    }

    // Rights flags: AdminAccess (discord-oss src/util/util/Rights.ts numbering, the same
    // numbering Database/0005 seeds the default staff roles with). The former local
    // constant `1L << 46` matched no upstream right and no seeded role.
    private const long ManageStaffRight = AdminAccess.ManageStaff;   // bit 55
    private const long OperatorRight = AdminAccess.Operator;         // bit 0
    private const int MaxStaffRoles = 50;

    /// <summary>
    /// Assignable rights - every named right except OPERATOR and the UNUSED_* gaps, exactly
    /// staffRoleRules.ts ASSIGNABLE_RIGHTS. The old 0x1FFFFFFFFFFFFFF mask also admitted the
    /// UNUSED bits, which upstream refuses as "rights contains unknown bits".
    /// </summary>
    private const long AssignableRights =
        AdminAccess.ManageGuilds | AdminAccess.ManageMessages | AdminAccess.ManageUsers | AdminAccess.BypassRateLimits
        | (1L << 14) | (1L << 15) | (1L << 19) | (1L << 21) | (1L << 22) | (1L << 23) | (1L << 25) | (1L << 33)
        | (1L << 34) | (1L << 35) | AdminAccess.SendBackdatedEvents | (1L << 43) | (1L << 48) | (1L << 49)
        | AdminAccess.CreateRegistrationTokens | AdminAccess.ViewUsers | AdminAccess.ModerateUsers | AdminAccess.ViewModeration
        | AdminAccess.SupportUsers | AdminAccess.ManageStaff | AdminAccess.ViewAuditLog | (1L << 57);

    // StaffRoles.ts isModeratorRole / roleBadge: moderation-only roles carry the alumni badge.
    private static bool IsModeratorRole(long rights) => StaffAlumniBadge.IsModeratorRole(rights);

    private static string? RoleBadge(long rights, bool showBadge) =>
        !showBadge ? null : IsModeratorRole(rights) ? "moderator_alumni" : "staff";

    private static async ValueTask<object?> RequireManageStaff(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        // Effective rights: raw users.rights OR the rights of the caller's assigned staff roles,
        // so staff holding a role that grants MANAGE_STAFF reach this surface too.
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var access = await AdminAccess.Of(db, ClientCompatibility.UserId(http), http.RequestAborted);

        // Allow OPERATOR or MANAGE_STAFF
        if (!access.IsOperator && (access.Effective & ManageStaffRight) == 0)
            return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);
        
        http.Items["StaffActorRights"] = access.Effective;
        return await next(context);
    }

    private static long GetActorRights(HttpContext http) => 
        http.Items.TryGetValue("StaffActorRights", out var r) ? (long)r! : 0;

    private static bool IsOperator(long rights) => (rights & OperatorRight) != 0;

    // ISNULL(MAX(position), 0): an actor with no staff role is level 0. Bound to tx when one is open.
    private static async Task<int> ActorLevel(SqlConnection db, SqlTransaction? tx, long actorId, CancellationToken ct) =>
        await EfAdminReads.Read(db, tx, ctx => ctx.StaffRoleMembers.AsNoTracking().Where(m => m.UserId == actorId)
            .Join(ctx.StaffRoles, m => m.RoleId, r => r.Id, (m, r) => (int?)r.Position).MaxAsync(ct)) ?? 0;

    private static async Task SyncAlumniForRole(SqlConnection db, long roleId, CancellationToken ct)
    {
        await using var read = AccountSql.Command(db, "SELECT user_id FROM dbo.staff_role_members WHERE role_id=@id;", null, ("id", roleId));
        var ids = new List<long>();
        await using (var reader = await read.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        await StaffAlumniBadge.SyncAsync(db, null, ids, ct);
    }

    // staffRoleRules.ts parseRoleRights(): a decimal string, no OPERATOR, no unknown bits.
    // A JSON number is tolerated as well because the earlier handler accepted one.
    private static long ParseRoleRights(JsonElement body)
    {
        if (!body.TryGetProperty("rights", out var prop)) return 0;
        string text;
        if (prop.ValueKind == JsonValueKind.String) text = prop.GetString()!;
        else if (prop.ValueKind == JsonValueKind.Number) text = prop.GetRawText();
        else throw new AdminAccess.Invalid("rights must be a decimal bitfield string");
        if (text.Length is < 1 or > 20 || !text.All(c => c is >= '0' and <= '9'))
            throw new AdminAccess.Invalid("rights must be a decimal bitfield string");
        if (!long.TryParse(text, out var rights)) throw new AdminAccess.Invalid("rights must be a decimal bitfield string");
        if ((rights & OperatorRight) != 0) throw new AdminAccess.Invalid("A staff role can't include OPERATOR");
        if ((rights & ~AssignableRights) != 0) throw new AdminAccess.Invalid("rights contains unknown bits");
        return rights;
    }

    private static void AssignStaffRole(EfAdminReads.Sets<Data.Entities.StaffRole> sets, string key, object? value)
    {
        switch (key)
        {
            case "name": sets.Set(r => r.Name, (string)value!); break;
            case "color": sets.Set(r => r.Color, value is DBNull ? null : (int?)value); break;
            case "rights": sets.Set(r => r.Rights, (long)value!); break;
            case "position": sets.Set(r => r.Position, (int)value!); break;
            case "showBadge": sets.Set(r => r.ShowBadge, value is true); break;
            default: throw new InvalidOperationException($"Unknown staff role field: {key}");
        }
    }

    private static async Task<(int Position, string Name)?> RoleAt(SqlConnection db, SqlTransaction? tx, long id, CancellationToken ct)
    {
        var row = await EfAdminReads.Read(db, tx, ctx => ctx.StaffRoles.AsNoTracking()
            .Where(r => r.Id == id).Select(r => new { r.Position, r.Name }).FirstOrDefaultAsync(ct));
        return row is null ? null : (row.Position, row.Name);
    }

    /// <summary>
    /// GET /api/admin/staff/roles - List all staff roles with members
    /// </summary>
    private static async Task<IResult> ListRoles(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var actorRights = GetActorRights(http);
        await using var db = await database.OpenAsync(ct);
        
        var roles = await LoadRolesWithMembers(db, ct);

        // Get actor's level (highest role position, or null if operator)
        var actorLevel = IsOperator(actorRights) ? (int?)null : 0;
        if (!IsOperator(actorRights))
        {
            var actorId = ClientCompatibility.UserId(http);
            actorLevel = await ActorLevel(db, null, actorId, ct);
        }

        return Results.Json(new
        {
            roles,
            level = actorLevel,
            @operator = IsOperator(actorRights),
            assignable_rights = AssignableRights.ToString(),
            grantable_rights = (actorRights & AssignableRights).ToString()
        });
    }

    private static async Task<List<Dictionary<string, object?>>> LoadRolesWithMembers(SqlConnection db, CancellationToken ct)
    {
        // position DESC, id ASC — the same order the raw list used.
        var roleRows = await EfAdminReads.Read(db, null, ctx => ctx.StaffRoles.AsNoTracking()
            .OrderByDescending(r => r.Position).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.Name, r.Color, r.Rights, r.Position, r.ShowBadge, r.CreatedAt })
            .ToListAsync(ct));
        var roles = roleRows.Select(r => new Dictionary<string, object?>
        {
            ["id"] = r.Id.ToString(),
            ["name"] = r.Name,
            ["color"] = r.Color,
            ["rights"] = r.Rights.ToString(),
            ["position"] = r.Position,
            ["show_badge"] = r.ShowBadge,
            ["badge"] = RoleBadge(r.Rights, r.ShowBadge),
            ["created_at"] = r.CreatedAt,
            ["members"] = new List<object>()
        }).ToList();

        // Get members
        await using var membersCmd = db.CreateCommand();
        membersCmd.CommandText = """
            SELECT m.role_id, m.user_id, m.assigned_by, m.assigned_at, 
                   u.username, u.discriminator, JSON_VALUE(u.data, '$.global_name') AS global_name, u.avatar, u.rights
            FROM dbo.staff_role_members m
            JOIN dbo.users u ON u.id = m.user_id
            ORDER BY m.role_id, m.assigned_at;
            """;

        await using (var reader = await membersCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var roleId = reader.GetInt64(0).ToString();
                var role = roles.FirstOrDefault(r => (string)r["id"]! == roleId);
                if (role == null) continue;

                var members = (List<object>)role["members"]!;
                var userRights = reader.IsDBNull(8) ? 0L : reader.GetInt64(8);
                members.Add(new
                {
                    id = reader.GetInt64(1).ToString(),
                    username = reader.IsDBNull(4) ? null : reader.GetString(4),
                    discriminator = reader.IsDBNull(5) ? null : reader.GetString(5),
                    global_name = reader.IsDBNull(6) ? null : reader.GetString(6),
                    avatar = reader.IsDBNull(7) ? null : reader.GetString(7),
                    @operator = (userRights & OperatorRight) != 0,
                    assigned_by = reader.IsDBNull(2) ? null : reader.GetInt64(2).ToString(),
                    assigned_at = reader.GetDateTime(3)
                });
            }
        }

        return roles;
    }

    /// <summary>
    /// POST /api/admin/staff/roles - Create a new staff role
    /// </summary>
    private static async Task<IResult> CreateRole(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        if (!body.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "name is required" });
        var name = nameProp.GetString()!.Trim();
        if (string.IsNullOrEmpty(name))
            return Results.BadRequest(new { code = 50035, message = "Give the role a name" });
        if (name.Length > 64)
            return Results.BadRequest(new { code = 50035, message = "name must be 64 or fewer characters" });

        var actorRights = GetActorRights(http);
        var actorId = ClientCompatibility.UserId(http);

        long rights;
        try { rights = ParseRoleRights(body); }
        catch (AdminAccess.Invalid error) { return Results.BadRequest(new { code = 50035, message = error.Message }); }

        // Can only grant rights you have
        if (!IsOperator(actorRights) && (rights & ~actorRights) != 0)
            return Results.Json(new { code = 50013, message = "You can only grant rights you hold yourself" }, statusCode: 403);

        await using var db = await database.OpenAsync(ct);
        
        // Check role count
        var count = await EfAdminReads.Read(db, null, ctx => ctx.StaffRoles.CountAsync(ct));
        if (count >= MaxStaffRoles)
            return Results.BadRequest(new { code = 50035, message = $"An instance can have at most {MaxStaffRoles} staff roles" });

        // Get actor's level
        int? actorLevel = null;
        if (!IsOperator(actorRights))
        {
            actorLevel = await ActorLevel(db, null, actorId, ct);
        }

        // Parse position
        int position;
        if (body.TryGetProperty("position", out var posProp))
        {
            if (posProp.ValueKind != JsonValueKind.Number || !posProp.TryGetInt32(out position))
                return Results.BadRequest(new { code = 50035, message = "position must be between 1 and 1000" });
            if (position is < 1 or > 1000)
                return Results.BadRequest(new { code = 50035, message = "position must be between 1 and 1000" });
        }
        else if (actorLevel.HasValue)
        {
            // staffRoleRules.ts: a non-operator creates just below their own highest role.
            position = actorLevel.Value - 1;
            if (position < 1) return Results.BadRequest(new { code = 50035, message = "There is no room below your own role for a new one" });
        }
        else
        {
            position = (await EfAdminReads.Read(db, null, ctx => ctx.StaffRoles.MaxAsync(r => (int?)r.Position, ct)) ?? 0) + 1;
        }

        // Can only create roles below your own
        if (!IsOperator(actorRights) && actorLevel.HasValue && position >= actorLevel.Value)
            return Results.Json(new { code = 50013, message = "You can only manage staff roles below your own highest role" }, statusCode: 403);

        // Parse optional fields
        int? color = body.TryGetProperty("color", out var colorProp) && colorProp.ValueKind == JsonValueKind.Number 
            ? colorProp.GetInt32() : null;
        if (color is < 0 or > 16777215)
            return Results.BadRequest(new { code = 50035, message = "color must be between 0 and 16777215" });
        bool showBadge = body.TryGetProperty("show_badge", out var badgeProp) && badgeProp.ValueKind == JsonValueKind.True;

        var roleId = snowflakes.Next();
        // created_at is omitted so the column default (SYSUTCDATETIME()) applies, exactly like the raw INSERT.
        await EfAdminReads.Write(db, null, ctx =>
        {
            ctx.StaffRoles.Add(new Data.Entities.StaffRole { Id = roleId, Name = name, Color = color, Rights = rights, Position = position, ShowBadge = showBadge });
            return ctx.SaveChangesAsync(ct);
        });

        // Log action
        await LogStaffAction(db, actorId, "staff_role.create", "staff", roleId.ToString(), new { role_name = name }, ct);

        return Results.Json(new
        {
            id = roleId.ToString(),
            name,
            color,
            rights = rights.ToString(),
            position,
            show_badge = showBadge,
            badge = RoleBadge(rights, showBadge),
            created_at = DateTime.UtcNow
        }, statusCode: 201);
    }

    /// <summary>
    /// PATCH /api/admin/staff/roles - Reorder roles
    /// </summary>
    private static async Task<IResult> ReorderRoles(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Array || body.GetArrayLength() == 0)
            return Results.BadRequest(new { code = 50035, message = "Send at least one role" });

        var actorRights = GetActorRights(http);
        var actorId = ClientCompatibility.UserId(http);

        var updates = new List<(long id, int position)>();
        foreach (var item in body.EnumerateArray())
        {
            if (!item.TryGetProperty("id", out var idProp) || !item.TryGetProperty("position", out var posProp))
                return Results.BadRequest(new { code = 50035, message = "Each entry must have id and position" });
            
            if (idProp.ValueKind != JsonValueKind.String || !long.TryParse(idProp.GetString(), out var id))
                return Results.BadRequest(new { code = 50035, message = "Invalid role id" });
            
            if (posProp.ValueKind != JsonValueKind.Number || !posProp.TryGetInt32(out var position) || position is < 1 or > 1000)
                return Results.BadRequest(new { code = 50035, message = "position must be between 1 and 1000" });
            updates.Add((id, position));
        }
        if (updates.Select(entry => entry.id).Distinct().Count() != updates.Count)
            return Results.BadRequest(new { code = 50035, message = "Each role can appear once" });

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);

        // Get actor's level
        int actorLevel = int.MaxValue;
        if (!IsOperator(actorRights))
        {
            actorLevel = await ActorLevel(db, tx, actorId, ct);
        }

        // Upstream resolves every id first (404 if any is unknown) and only asserts,
        // moves, audits and alumni-syncs the roles whose position actually changes.
        var ids = updates.Select(entry => entry.id).ToList();
        var existing = await EfAdminReads.Read(db, tx, ctx => ctx.StaffRoles.AsNoTracking()
            .Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, r.Position }).ToListAsync(ct));
        if (existing.Count != ids.Count)
            return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
        var currentById = existing.ToDictionary(r => r.Id, r => r.Position);
        var changed = updates.Where(entry => currentById[entry.id] != entry.position).ToList();

        foreach (var (id, newPosition) in changed)
        {
            var oldPosition = currentById[id];
            // Verify actor can move this role
            if (!IsOperator(actorRights) && (oldPosition >= actorLevel || newPosition >= actorLevel))
                return Results.Json(new { code = 50013, message = "You can only reorder roles below your own" }, statusCode: 403);
        }
        foreach (var (id, newPosition) in changed)
        {
            await EfAdminReads.Write(db, tx, ctx => ctx.StaffRoles.Where(r => r.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Position, newPosition), ct));
        }

        await tx.CommitAsync(ct);
        foreach (var (id, _) in changed) await SyncAlumniForRole(db, id, ct);
        // staff/roles/index.ts PATCH answers { roles } only; the listing superset stays on GET.
        return Results.Json(new { roles = await LoadRolesWithMembers(db, ct) });
    }

    /// <summary>
    /// GET /api/admin/staff/roles/{roleId} - Get a role
    /// </summary>
    private static async Task<IResult> GetRole(long roleId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var role = await EfAdminReads.Read(db, null, ctx => ctx.StaffRoles.AsNoTracking()
            .Where(r => r.Id == roleId)
            .Select(r => new { r.Id, r.Name, r.Color, r.Rights, r.Position, r.ShowBadge, r.CreatedAt })
            .FirstOrDefaultAsync(ct));
        if (role is null)
            return Results.NotFound(new { code = 10041, message = "Unknown staff role" });

        return Results.Json(new
        {
            id = role.Id.ToString(),
            name = role.Name,
            color = role.Color,
            rights = role.Rights.ToString(),
            position = role.Position,
            show_badge = role.ShowBadge,
            badge = RoleBadge(role.Rights, role.ShowBadge),
            created_at = role.CreatedAt
        });
    }

    /// <summary>
    /// PATCH /api/admin/staff/roles/{roleId} - Update a role
    /// </summary>
    private static async Task<IResult> UpdateRole(long roleId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });

        var actorRights = GetActorRights(http);
        var actorId = ClientCompatibility.UserId(http);

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);

        var role = await RoleAt(db, tx, roleId, ct);
        if (role is null)
            return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
        
        var rolePosition = role.Value.Position;
        var roleName = role.Value.Name;

        // Check if actor can modify this role
        var actorLevel = int.MaxValue;
        if (!IsOperator(actorRights))
        {
            actorLevel = await ActorLevel(db, tx, actorId, ct);
            if (rolePosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only manage staff roles below your own highest role" }, statusCode: 403);
        }

        var updates = new List<string>();
        var parameters = new List<(string, object?)> { ("id", roleId) };

        if (body.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
        {
            var nextName = nameProp.GetString()!.Trim();
            if (nextName.Length == 0) return Results.BadRequest(new { code = 50035, message = "Give the role a name" });
            if (nextName.Length > 64) return Results.BadRequest(new { code = 50035, message = "name must be 64 or fewer characters" });
            updates.Add("name = @name");
            parameters.Add(("name", nextName));
        }
        if (body.TryGetProperty("color", out var colorProp))
        {
            updates.Add("color = @color");
            parameters.Add(("color", colorProp.ValueKind == JsonValueKind.Number ? (object)colorProp.GetInt32() : DBNull.Value));
        }
        if (body.TryGetProperty("rights", out _))
        {
            long rights;
            try { rights = ParseRoleRights(body); }
            catch (AdminAccess.Invalid error) { return Results.BadRequest(new { code = 50035, message = error.Message }); }
            if (!IsOperator(actorRights) && (rights & ~actorRights) != 0)
                return Results.Json(new { code = 50013, message = "You can only grant rights you hold yourself" }, statusCode: 403);

            updates.Add("rights = @rights");
            parameters.Add(("rights", rights));
        }
        if (body.TryGetProperty("position", out var positionProp))
        {
            if (positionProp.ValueKind != JsonValueKind.Number || !positionProp.TryGetInt32(out var nextPosition) || nextPosition is < 1 or > 1000)
                return Results.BadRequest(new { code = 50035, message = "position must be between 1 and 1000" });
            if (nextPosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only manage staff roles below your own highest role" }, statusCode: 403);
            updates.Add("position = @position");
            parameters.Add(("position", nextPosition));
        }
        if (body.TryGetProperty("show_badge", out var badgeProp))
        {
            updates.Add("show_badge = @showBadge");
            parameters.Add(("showBadge", badgeProp.ValueKind == JsonValueKind.True));
        }

        if (updates.Count == 0)
            return Results.BadRequest(new { code = 50035, message = "No fields to update" });

        // Same dynamic column set (only the fields the body supplied): one UPDATE, untouched columns stay untouched.
        await EfAdminReads.Update(db, tx, ctx => ctx.StaffRoles.Where(r => r.Id == roleId), s =>
        {
            foreach (var (key, value) in parameters.Where(p => p.Item1 != "id")) AssignStaffRole(s, key, value);
        }, ct);

        await LogStaffAction(db, actorId, "staff_role.update", "staff", roleId.ToString(), new { role_name = roleName }, ct, tx);
        await tx.CommitAsync(ct);
        await SyncAlumniForRole(db, roleId, ct);

        return await GetRole(roleId, database, ct);
    }

    /// <summary>
    /// DELETE /api/admin/staff/roles/{roleId} - Delete a role
    /// </summary>
    private static async Task<IResult> DeleteRole(long roleId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var actorRights = GetActorRights(http);
        var actorId = ClientCompatibility.UserId(http);

        await using var db = await database.OpenAsync(ct);
        
        var role = await RoleAt(db, null, roleId, ct);
        if (role is null)
            return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
        var rolePosition = role.Value.Position;
        var roleName = role.Value.Name;

        // Check if actor can delete this role
        if (!IsOperator(actorRights))
        {
            var actorLevel = await ActorLevel(db, null, actorId, ct);
            if (rolePosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only delete roles below your own" }, statusCode: 403);
        }

        // Upstream deletes the assignments first; the role row goes after, then the alumni flags
        // of the former members are recomputed.
        var formerMembers = await EfAdminReads.Read(db, null, ctx => ctx.StaffRoleMembers.AsNoTracking()
            .Where(m => m.RoleId == roleId).Select(m => m.UserId).ToListAsync(ct));
        await EfAdminReads.Write(db, null, ctx => ctx.StaffRoleMembers.Where(m => m.RoleId == roleId).ExecuteDeleteAsync(ct));
        await EfAdminReads.Write(db, null, ctx => ctx.StaffRoles.Where(r => r.Id == roleId).ExecuteDeleteAsync(ct));
        await StaffAlumniBadge.SyncAsync(db, null, formerMembers, ct);

        await LogStaffAction(db, actorId, "staff_role.delete", "staff", roleId.ToString(), new { role_name = roleName }, ct);
        return Results.NoContent();
    }

    /// <summary>
    /// GET /api/admin/staff/roles/{roleId}/members - Get role members
    /// </summary>
    private static async Task<IResult> GetRoleMembers(long roleId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT m.user_id, m.assigned_by, m.assigned_at, 
                   u.username, u.discriminator, JSON_VALUE(u.data, '$.global_name') AS global_name, u.avatar, u.rights
            FROM dbo.staff_role_members m
            JOIN dbo.users u ON u.id = m.user_id
            WHERE m.role_id = @roleId
            ORDER BY m.assigned_at;
            """, null, ("roleId", roleId));

        var members = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var userRights = reader.IsDBNull(7) ? 0L : reader.GetInt64(7);
            members.Add(new
            {
                id = reader.GetInt64(0).ToString(),
                username = reader.IsDBNull(3) ? null : reader.GetString(3),
                discriminator = reader.IsDBNull(4) ? null : reader.GetString(4),
                global_name = reader.IsDBNull(5) ? null : reader.GetString(5),
                avatar = reader.IsDBNull(6) ? null : reader.GetString(6),
                @operator = (userRights & OperatorRight) != 0,
                assigned_by = reader.IsDBNull(1) ? null : reader.GetInt64(1).ToString(),
                assigned_at = reader.GetDateTime(2)
            });
        }

        return Results.Json(new { members });
    }
    /// <summary>
    /// PUT /api/admin/staff/roles/{roleId}/members/{userId} - Add a member to a role
    /// </summary>
    private static async Task<IResult> AddRoleMember(long roleId, long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var actorId = ClientCompatibility.UserId(http);
        var actorRights = GetActorRights(http);

        await using var db = await database.OpenAsync(ct);
        
        var role = await RoleAt(db, null, roleId, ct);
        if (role is null)
            return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
        var rolePosition = role.Value.Position;
        var roleName = role.Value.Name;

        // Check if actor can assign this role
        if (!IsOperator(actorRights))
        {
            var actorLevel = await ActorLevel(db, null, actorId, ct);
            if (rolePosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only assign roles below your own" }, statusCode: 403);
        }

        // Verify target user exists, mirroring upstream's user staff-roles PUT:
        // only active human accounts, no self-change (unless OPERATOR), and the
        // target must sit below the actor (canActOn).
        var target = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking()
            .Where(u => u.Id == userId).Select(u => new { u.Bot, u.Deleted, u.Rights }).FirstOrDefaultAsync(ct));
        if (target is null)
            return Results.NotFound(new { code = 10013, message = "Unknown User" });
        if (target.Bot || target.Deleted)
            return Results.BadRequest(new { code = 50035, message = "Only active human accounts can hold staff roles" });
        if (!IsOperator(actorRights))
        {
            if (userId == actorId)
                return Results.Json(new { code = 50013, message = "You can't change your own staff roles" }, statusCode: 403);
            var actorLevel = await ActorLevel(db, null, actorId, ct);
            var targetLevel = await ActorLevel(db, null, userId, ct);
            if ((target.Rights & OperatorRight) != 0 || targetLevel >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can't change the roles of staff at or above your own role" }, statusCode: 403);
        }

        await using var insertCmd = AccountSql.Command(db, """
            IF NOT EXISTS (SELECT 1 FROM dbo.staff_role_members WHERE user_id = @userId AND role_id = @roleId)
                INSERT INTO dbo.staff_role_members (user_id, role_id, assigned_by) VALUES (@userId, @roleId, @actorId);
            """, null, ("userId", userId), ("roleId", roleId), ("actorId", actorId));
        await insertCmd.ExecuteNonQueryAsync(ct);

        await LogStaffAction(db, actorId, "staff_role.member.add", "staff", userId.ToString(), 
            new { role_id = roleId.ToString(), role_name = roleName }, ct);
        await StaffAlumniBadge.SyncAsync(db, null, [userId], ct);

        return Results.NoContent();
    }

    /// <summary>
    /// DELETE /api/admin/staff/roles/{roleId}/members/{userId} - Remove a member from a role
    /// </summary>
    private static async Task<IResult> RemoveRoleMember(long roleId, long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var actorId = ClientCompatibility.UserId(http);
        var actorRights = GetActorRights(http);

        await using var db = await database.OpenAsync(ct);
        
        var role = await RoleAt(db, null, roleId, ct);
        if (role is null)
            return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
        var rolePosition = role.Value.Position;
        var roleName = role.Value.Name;

        // Check if actor can remove from this role. Same target rules as the
        // upstream user staff-roles PUT: no self-change (unless OPERATOR), and
        // the target must sit below the actor (canActOn).
        if (!IsOperator(actorRights))
        {
            var actorLevel = await ActorLevel(db, null, actorId, ct);
            if (rolePosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only remove from roles below your own" }, statusCode: 403);
            if (userId == actorId)
                return Results.Json(new { code = 50013, message = "You can't change your own staff roles" }, statusCode: 403);
            var target = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking()
                .Where(u => u.Id == userId).Select(u => new { u.Rights }).FirstOrDefaultAsync(ct));
            if (target is not null)
            {
                var targetLevel = await ActorLevel(db, null, userId, ct);
                if ((target.Rights & OperatorRight) != 0 || targetLevel >= actorLevel)
                    return Results.Json(new { code = 50013, message = "You can't change the roles of staff at or above your own role" }, statusCode: 403);
            }
        }

        await EfAdminReads.Write(db, null, ctx => ctx.StaffRoleMembers.Where(m => m.UserId == userId && m.RoleId == roleId).ExecuteDeleteAsync(ct));

        await LogStaffAction(db, actorId, "staff_role.member.remove", "staff", userId.ToString(), 
            new { role_id = roleId.ToString(), role_name = roleName }, ct);
        await StaffAlumniBadge.SyncAsync(db, null, [userId], ct);

        return Results.NoContent();
    }

    private static async Task LogStaffAction(SqlConnection db, long actorId, string action, string area, string? targetId, object? options, CancellationToken ct, SqlTransaction? tx = null)
    {
        // Generate snowflake-like ID using timestamp (Discord epoch: 2015-01-01)
        const long DiscordEpoch = 1420070400000L;
        var id = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - DiscordEpoch) << 22;
        
        // changes is omitted so it stays NULL exactly like the raw INSERT.
        await EfAdminReads.Write(db, tx, ctx =>
        {
            ctx.StaffAuditLogs.Add(new Data.Entities.StaffAuditLog
            {
                Id = id, ActorId = actorId, Action = action, Area = area, ActionType = 0, TargetId = targetId,
                Options = options != null ? JsonSerializer.Serialize(options) : null
            });
            return ctx.SaveChangesAsync(ct);
        });
    }
}
