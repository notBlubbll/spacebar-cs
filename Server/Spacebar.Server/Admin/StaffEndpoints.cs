// SPDX-License-Identifier: AGPL-3.0-or-later
// Staff Roles System - 4 default roles: Admin, Moderator, Support, Read-only with rights system
// Ported from discord-oss (github.com/wypiek/discord-oss)

using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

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
        
        // Role member management
        admin.MapGet("/roles/{roleId:long}/members", GetRoleMembers);
        admin.MapPut("/roles/{roleId:long}/members/{userId:long}", AddRoleMember);
        admin.MapDelete("/roles/{roleId:long}/members/{userId:long}", RemoveRoleMember);
        
        // Audit log
        admin.MapGet("/audit-log", GetAuditLog);
    }

    // Rights flags: AdminAccess (discord-oss src/util/util/Rights.ts numbering, the same
    // numbering Database/0005 seeds the default staff roles with). The former local
    // constant `1L << 46` matched no upstream right and no seeded role.
    private const long ManageStaffRight = AdminAccess.ManageStaff;   // bit 55
    private const long OperatorRight = AdminAccess.Operator;         // bit 0
    private const int MaxStaffRoles = 50;

    /// <summary>
    /// Assignable rights - rights that can be granted to staff roles (excludes OPERATOR)
    /// </summary>
    private const long AssignableRights = 0x1FFFFFFFFFFFFFF & ~OperatorRight;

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

    /// <summary>
    /// GET /api/admin/staff/roles - List all staff roles with members
    /// </summary>
    private static async Task<IResult> ListRoles(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var actorRights = GetActorRights(http);
        await using var db = await database.OpenAsync(ct);
        
        // Get roles
        await using var rolesCmd = db.CreateCommand();
        rolesCmd.CommandText = "SELECT id, name, color, rights, position, show_badge, created_at FROM dbo.staff_roles ORDER BY position DESC, id ASC;";
        
        var roles = new List<Dictionary<string, object?>>();
        await using (var reader = await rolesCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                roles.Add(new Dictionary<string, object?>
                {
                    ["id"] = reader.GetInt64(0).ToString(),
                    ["name"] = reader.GetString(1),
                    ["color"] = reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    ["rights"] = reader.GetInt64(3).ToString(),
                    ["position"] = reader.GetInt32(4),
                    ["show_badge"] = reader.GetBoolean(5),
                    ["created_at"] = reader.GetDateTime(6),
                    ["members"] = new List<object>()
                });
            }
        }

        // Get members
        await using var membersCmd = db.CreateCommand();
        membersCmd.CommandText = """
            SELECT m.role_id, m.user_id, m.assigned_by, m.assigned_at, 
                   u.username, u.discriminator, u.global_name, u.avatar, u.rights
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

        // Get actor's level (highest role position, or null if operator)
        var actorLevel = IsOperator(actorRights) ? (int?)null : 0;
        if (!IsOperator(actorRights))
        {
            var actorId = ClientCompatibility.UserId(http);
            await using var levelCmd = AccountSql.Command(db, """
                SELECT MAX(r.position) FROM dbo.staff_role_members m
                JOIN dbo.staff_roles r ON r.id = m.role_id
                WHERE m.user_id = @id;
                """, null, ("id", actorId));
            var level = await levelCmd.ExecuteScalarAsync(ct);
            actorLevel = level is int l ? l : 0;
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
            return Results.BadRequest(new { code = 50035, message = "name cannot be empty" });

        var actorRights = GetActorRights(http);
        var actorId = ClientCompatibility.UserId(http);

        // Parse rights
        long rights = 0;
        if (body.TryGetProperty("rights", out var rightsProp))
        {
            if (rightsProp.ValueKind == JsonValueKind.String && long.TryParse(rightsProp.GetString(), out var r))
                rights = r;
            else if (rightsProp.ValueKind == JsonValueKind.Number)
                rights = rightsProp.GetInt64();
        }

        // Can't include OPERATOR in role rights
        if ((rights & OperatorRight) != 0)
            return Results.BadRequest(new { code = 50035, message = "A staff role can't include OPERATOR" });
        
        // Can only grant rights you have
        if (!IsOperator(actorRights) && (rights & ~actorRights) != 0)
            return Results.Json(new { code = 50013, message = "You can only grant rights you hold yourself" }, statusCode: 403);

        await using var db = await database.OpenAsync(ct);
        
        // Check role count
        await using var countCmd = db.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM dbo.staff_roles;";
        var count = (int)await countCmd.ExecuteScalarAsync(ct);
        if (count >= MaxStaffRoles)
            return Results.BadRequest(new { code = 50035, message = $"An instance can have at most {MaxStaffRoles} staff roles" });

        // Get actor's level
        int? actorLevel = null;
        if (!IsOperator(actorRights))
        {
            await using var levelCmd = AccountSql.Command(db, """
                SELECT MAX(r.position) FROM dbo.staff_role_members m
                JOIN dbo.staff_roles r ON r.id = m.role_id
                WHERE m.user_id = @id;
                """, null, ("id", actorId));
            actorLevel = (int?)(await levelCmd.ExecuteScalarAsync(ct) as int?) ?? 0;
        }

        // Parse position
        int position;
        if (body.TryGetProperty("position", out var posProp) && posProp.ValueKind == JsonValueKind.Number)
        {
            position = posProp.GetInt32();
        }
        else
        {
            await using var maxPosCmd = db.CreateCommand();
            maxPosCmd.CommandText = "SELECT ISNULL(MAX(position), 0) + 1 FROM dbo.staff_roles;";
            position = (int)await maxPosCmd.ExecuteScalarAsync(ct);
        }

        // Can only create roles below your own
        if (!IsOperator(actorRights) && actorLevel.HasValue && position >= actorLevel.Value)
            return Results.Json(new { code = 50013, message = "You can only create roles below your own" }, statusCode: 403);

        // Parse optional fields
        int? color = body.TryGetProperty("color", out var colorProp) && colorProp.ValueKind == JsonValueKind.Number 
            ? colorProp.GetInt32() : null;
        bool showBadge = body.TryGetProperty("show_badge", out var badgeProp) && badgeProp.ValueKind == JsonValueKind.True;

        var roleId = snowflakes.Next();
        await using var createCmd = AccountSql.Command(db, """
            INSERT INTO dbo.staff_roles (id, name, color, rights, position, show_badge)
            VALUES (@id, @name, @color, @rights, @position, @showBadge);
            """, null, 
            ("id", roleId), ("name", name), ("color", (object?)color ?? DBNull.Value),
            ("rights", rights), ("position", position), ("showBadge", showBadge));
        await createCmd.ExecuteNonQueryAsync(ct);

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
            
            if (!long.TryParse(idProp.GetString(), out var id))
                return Results.BadRequest(new { code = 50035, message = "Invalid role id" });
            
            updates.Add((id, posProp.GetInt32()));
        }

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);

        // Get actor's level
        int actorLevel = int.MaxValue;
        if (!IsOperator(actorRights))
        {
            await using var levelCmd = AccountSql.Command(db, """
                SELECT ISNULL(MAX(r.position), 0) FROM dbo.staff_role_members m
                JOIN dbo.staff_roles r ON r.id = m.role_id
                WHERE m.user_id = @id;
                """, tx, ("id", actorId));
            actorLevel = (int?)(await levelCmd.ExecuteScalarAsync(ct) as int?) ?? 0;
        }

        foreach (var (id, newPosition) in updates)
        {
            // Get current position
            await using var currentCmd = AccountSql.Command(db, "SELECT position FROM dbo.staff_roles WHERE id = @id;", tx, ("id", id));
            var currentPos = await currentCmd.ExecuteScalarAsync(ct);
            if (currentPos is null)
                return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
            
            var oldPosition = (int)currentPos;
            
            // Verify actor can move this role
            if (!IsOperator(actorRights) && (oldPosition >= actorLevel || newPosition >= actorLevel))
                return Results.Json(new { code = 50013, message = "You can only reorder roles below your own" }, statusCode: 403);

            await using var updateCmd = AccountSql.Command(db, 
                "UPDATE dbo.staff_roles SET position = @pos WHERE id = @id;", 
                tx, ("pos", newPosition), ("id", id));
            await updateCmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return await ListRoles(http, database, ct);
    }

    /// <summary>
    /// GET /api/admin/staff/roles/{roleId} - Get a role
    /// </summary>
    private static async Task<IResult> GetRole(long roleId, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT id, name, color, rights, position, show_badge, created_at 
            FROM dbo.staff_roles WHERE id = @id;
            """, null, ("id", roleId));
        
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return Results.NotFound(new { code = 10041, message = "Unknown staff role" });

        return Results.Json(new
        {
            id = reader.GetInt64(0).ToString(),
            name = reader.GetString(1),
            color = reader.IsDBNull(2) ? null : (int?)reader.GetInt32(2),
            rights = reader.GetInt64(3).ToString(),
            position = reader.GetInt32(4),
            show_badge = reader.GetBoolean(5),
            created_at = reader.GetDateTime(6)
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

        // Get role and verify permissions
        await using var getCmd = AccountSql.Command(db, 
            "SELECT position, name FROM dbo.staff_roles WHERE id = @id;", tx, ("id", roleId));
        await using var reader = await getCmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
        
        var rolePosition = reader.GetInt32(0);
        var roleName = reader.GetString(1);
        await reader.CloseAsync();

        // Check if actor can modify this role
        if (!IsOperator(actorRights))
        {
            await using var levelCmd = AccountSql.Command(db, """
                SELECT ISNULL(MAX(r.position), 0) FROM dbo.staff_role_members m
                JOIN dbo.staff_roles r ON r.id = m.role_id
                WHERE m.user_id = @id;
                """, tx, ("id", actorId));
            var actorLevel = (int?)(await levelCmd.ExecuteScalarAsync(ct) as int?) ?? 0;
            if (rolePosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only modify roles below your own" }, statusCode: 403);
        }

        var updates = new List<string>();
        var parameters = new List<(string, object?)> { ("id", roleId) };

        if (body.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
        {
            updates.Add("name = @name");
            parameters.Add(("name", nameProp.GetString()!.Trim()));
        }
        if (body.TryGetProperty("color", out var colorProp))
        {
            updates.Add("color = @color");
            parameters.Add(("color", colorProp.ValueKind == JsonValueKind.Number ? (object)colorProp.GetInt32() : DBNull.Value));
        }
        if (body.TryGetProperty("rights", out var rightsProp))
        {
            long rights = 0;
            if (rightsProp.ValueKind == JsonValueKind.String && long.TryParse(rightsProp.GetString(), out var r))
                rights = r;
            else if (rightsProp.ValueKind == JsonValueKind.Number)
                rights = rightsProp.GetInt64();
            
            if ((rights & OperatorRight) != 0)
                return Results.BadRequest(new { code = 50035, message = "A staff role can't include OPERATOR" });
            if (!IsOperator(actorRights) && (rights & ~actorRights) != 0)
                return Results.Json(new { code = 50013, message = "You can only grant rights you hold yourself" }, statusCode: 403);
            
            updates.Add("rights = @rights");
            parameters.Add(("rights", rights));
        }
        if (body.TryGetProperty("show_badge", out var badgeProp))
        {
            updates.Add("show_badge = @showBadge");
            parameters.Add(("showBadge", badgeProp.ValueKind == JsonValueKind.True));
        }

        if (updates.Count == 0)
            return Results.BadRequest(new { code = 50035, message = "No fields to update" });

        await using var updateCmd = AccountSql.Command(db,
            $"UPDATE dbo.staff_roles SET {string.Join(", ", updates)} WHERE id = @id;",
            tx, parameters.ToArray());
        await updateCmd.ExecuteNonQueryAsync(ct);

        await LogStaffAction(db, actorId, "staff_role.update", "staff", roleId.ToString(), new { role_name = roleName }, ct, tx);
        await tx.CommitAsync(ct);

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
        
        // Get role and verify permissions
        await using var getCmd = AccountSql.Command(db, 
            "SELECT position, name FROM dbo.staff_roles WHERE id = @id;", null, ("id", roleId));
        string? roleName = null;
        int rolePosition = 0;
        await using (var reader = await getCmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
            rolePosition = reader.GetInt32(0);
            roleName = reader.GetString(1);
        }

        // Check if actor can delete this role
        if (!IsOperator(actorRights))
        {
            await using var levelCmd = AccountSql.Command(db, """
                SELECT ISNULL(MAX(r.position), 0) FROM dbo.staff_role_members m
                JOIN dbo.staff_roles r ON r.id = m.role_id
                WHERE m.user_id = @id;
                """, null, ("id", actorId));
            var actorLevel = (int?)(await levelCmd.ExecuteScalarAsync(ct) as int?) ?? 0;
            if (rolePosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only delete roles below your own" }, statusCode: 403);
        }

        await using var deleteCmd = AccountSql.Command(db, "DELETE FROM dbo.staff_roles WHERE id = @id;", null, ("id", roleId));
        await deleteCmd.ExecuteNonQueryAsync(ct);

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
                   u.username, u.discriminator, u.global_name, u.avatar, u.rights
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
        
        // Get role position
        await using var roleCmd = AccountSql.Command(db, 
            "SELECT position, name FROM dbo.staff_roles WHERE id = @id;", null, ("id", roleId));
        int rolePosition;
        string? roleName;
        await using (var reader = await roleCmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
            rolePosition = reader.GetInt32(0);
            roleName = reader.GetString(1);
        }

        // Check if actor can assign this role
        if (!IsOperator(actorRights))
        {
            await using var levelCmd = AccountSql.Command(db, """
                SELECT ISNULL(MAX(r.position), 0) FROM dbo.staff_role_members m
                JOIN dbo.staff_roles r ON r.id = m.role_id
                WHERE m.user_id = @id;
                """, null, ("id", actorId));
            var actorLevel = (int?)(await levelCmd.ExecuteScalarAsync(ct) as int?) ?? 0;
            if (rolePosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only assign roles below your own" }, statusCode: 403);
        }

        // Verify target user exists
        if (!await EfAccountReads.UserExists(http, userId, ct))
            return Results.NotFound(new { code = 10013, message = "Unknown User" });

        await using var insertCmd = AccountSql.Command(db, """
            IF NOT EXISTS (SELECT 1 FROM dbo.staff_role_members WHERE user_id = @userId AND role_id = @roleId)
                INSERT INTO dbo.staff_role_members (user_id, role_id, assigned_by) VALUES (@userId, @roleId, @actorId);
            """, null, ("userId", userId), ("roleId", roleId), ("actorId", actorId));
        await insertCmd.ExecuteNonQueryAsync(ct);

        await LogStaffAction(db, actorId, "staff_role.member.add", "staff", userId.ToString(), 
            new { role_id = roleId.ToString(), role_name = roleName }, ct);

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
        
        // Get role position
        await using var roleCmd = AccountSql.Command(db, 
            "SELECT position, name FROM dbo.staff_roles WHERE id = @id;", null, ("id", roleId));
        int rolePosition;
        string? roleName;
        await using (var reader = await roleCmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
                return Results.NotFound(new { code = 10041, message = "Unknown staff role" });
            rolePosition = reader.GetInt32(0);
            roleName = reader.GetString(1);
        }

        // Check if actor can remove from this role
        if (!IsOperator(actorRights))
        {
            await using var levelCmd = AccountSql.Command(db, """
                SELECT ISNULL(MAX(r.position), 0) FROM dbo.staff_role_members m
                JOIN dbo.staff_roles r ON r.id = m.role_id
                WHERE m.user_id = @id;
                """, null, ("id", actorId));
            var actorLevel = (int?)(await levelCmd.ExecuteScalarAsync(ct) as int?) ?? 0;
            if (rolePosition >= actorLevel)
                return Results.Json(new { code = 50013, message = "You can only remove from roles below your own" }, statusCode: 403);
        }

        await using var deleteCmd = AccountSql.Command(db, 
            "DELETE FROM dbo.staff_role_members WHERE user_id = @userId AND role_id = @roleId;", 
            null, ("userId", userId), ("roleId", roleId));
        await deleteCmd.ExecuteNonQueryAsync(ct);

        await LogStaffAction(db, actorId, "staff_role.member.remove", "staff", userId.ToString(), 
            new { role_id = roleId.ToString(), role_name = roleName }, ct);

        return Results.NoContent();
    }

    /// <summary>
    /// GET /api/admin/staff/audit-log - Get staff audit log
    /// </summary>
    private static async Task<IResult> GetAuditLog(HttpContext http, SpacebarDatabase database, int? limit, long? before, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 50, 1, 100);
        
        await using var db = await database.OpenAsync(ct);
        
        var sql = "SELECT TOP (@take) id, actor_id, action, area, action_type, target_id, options, changes, created_at FROM dbo.staff_audit_log";
        var parameters = new List<(string, object?)> { ("take", take) };
        
        if (before.HasValue)
        {
            sql += " WHERE id < @before";
            parameters.Add(("before", before.Value));
        }
        sql += " ORDER BY id DESC;";

        await using var cmd = AccountSql.Command(db, sql, null, parameters.ToArray());
        var entries = new List<object>();
        
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            entries.Add(new
            {
                id = reader.GetInt64(0).ToString(),
                actor_id = reader.GetInt64(1).ToString(),
                action = reader.GetString(2),
                area = reader.GetString(3),
                action_type = reader.GetInt32(4),
                target_id = reader.IsDBNull(5) ? null : reader.GetString(5),
                options = reader.IsDBNull(6) ? null : JsonSerializer.Deserialize<object>(reader.GetString(6)),
                changes = reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<object>(reader.GetString(7)),
                created_at = reader.GetDateTime(8)
            });
        }

        return Results.Json(new { entries });
    }

    private static async Task LogStaffAction(SqlConnection db, long actorId, string action, string area, string? targetId, object? options, CancellationToken ct, SqlTransaction? tx = null)
    {
        // Generate snowflake-like ID using timestamp (Discord epoch: 2015-01-01)
        const long DiscordEpoch = 1420070400000L;
        var id = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - DiscordEpoch) << 22;
        
        var optionsJson = options != null ? JsonSerializer.Serialize(options) : (object)DBNull.Value;
        
        await using var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.staff_audit_log (id, actor_id, action, area, action_type, target_id, options)
            VALUES (@id, @actor, @action, @area, 0, @target, @options);
            """, tx, 
            ("id", id), ("actor", actorId), ("action", action), ("area", area), 
            ("target", (object?)targetId ?? DBNull.Value), 
            ("options", optionsJson));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
