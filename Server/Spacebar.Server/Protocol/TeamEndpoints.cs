using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class TeamEndpoints
{
    // TeamMemberState enum values (from upstream)
    private const int MemberStateInvited = 1;
    private const int MemberStateAccepted = 2;

    // TeamMemberRole values (from upstream)
    private const string RoleAdmin = "admin";
    private const string RoleDeveloper = "developer";
    private const string RoleReadOnly = "read_only";

    public static void MapTeams(this WebApplication app)
    {
        var teams = app.MapGroup("/api/teams").AddEndpointFilter(InstanceEndpoints.RequireSession);
        teams.MapGet("", List);
        teams.MapPost("", Create);
        teams.MapGet("{teamId:long}", Get);
        teams.MapPatch("{teamId:long}", Update);
        teams.MapDelete("{teamId:long}", Delete);
        teams.MapGet("{teamId:long}/members", ListMembers);
        teams.MapPost("{teamId:long}/members", AddMember);
        teams.MapPatch("{teamId:long}/members/{userId:long}", UpdateMember);
        teams.MapDelete("{teamId:long}/members/{userId:long}", RemoveMember);
        teams.MapPost("{teamId:long}/applications/{appId:long}", TransferAppOwnership);
    }

    private static string Snow(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static async Task<string> ReadJsonResult(SqlDataReader reader, CancellationToken ct)
    {
        // FOR JSON can split a large response across multiple rows. Read every fragment.
        var json = new System.Text.StringBuilder();
        while (await reader.ReadAsync(ct)) json.Append(reader.GetString(0));
        return json.ToString();
    }

    private static async Task<IResult> List(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var command = db.CreateCommand();
        // List teams where user is a member (not just owner) with membership_state = ACCEPTED
        command.CommandText = """
            SELECT CONVERT(varchar(20), t.id) AS id, t.icon, t.name, CONVERT(varchar(20), t.owner_user_id) AS owner_user_id,
                JSON_QUERY((SELECT CONVERT(varchar(20), m.id) AS id, m.membership_state, JSON_QUERY(m.permissions) AS permissions,
                                   m.role, CONVERT(varchar(20), m.team_id) AS team_id, CONVERT(varchar(20), m.user_id) AS user_id
                            FROM dbo.team_members AS m WHERE m.team_id = t.id ORDER BY m.id
                            FOR JSON PATH, INCLUDE_NULL_VALUES)) AS members
            FROM dbo.teams AS t
            WHERE EXISTS (SELECT 1 FROM dbo.team_members AS tm WHERE tm.team_id = t.id AND tm.user_id = @user AND tm.membership_state = 2)
            ORDER BY t.id
            FOR JSON PATH, INCLUDE_NULL_VALUES;
            """;
        command.Parameters.Add("@user", SqlDbType.BigInt).Value = ClientCompatibility.UserId(http);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var json = await ReadJsonResult(reader, ct);
        return Results.Content(json.Length == 0 ? "[]" : json, "application/json");
    }

    private static async Task<IResult> Create(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflake, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(http.Request) });
        var owner = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT mfa_enabled FROM dbo.users WITH (HOLDLOCK) WHERE id = @owner";
        cmd.Parameters.Add("@owner", SqlDbType.BigInt).Value = owner;
        if (await cmd.ExecuteScalarAsync(ct) is not true)
            return Results.BadRequest(new { code = 400, message = "Error: You must enable MFA to create a team", request = SpacebarHttp.RequestLine(http.Request) });
        var id = snowflake.Next();
        cmd.CommandText = """
            INSERT INTO dbo.teams (id, name, owner_user_id) VALUES (@id, @name, @owner);
            INSERT INTO dbo.team_members (id, team_id, user_id, membership_state, permissions, role)
                VALUES (@member, @id, @owner, 2, N'["*"]', N'admin');
            """;
        cmd.Parameters.Add("@id", SqlDbType.BigInt).Value = id;
        cmd.Parameters.Add("@member", SqlDbType.BigInt).Value = snowflake.Next();
        cmd.Parameters.Add("@name", SqlDbType.NVarChar, -1).Value = name.GetString()!;
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { id = Snow(id), name = name.GetString(), owner_user_id = Snow(owner) });
    }

    private static async Task<IResult> Get(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        // Check membership first
        cmd.CommandText = "SELECT 1 FROM dbo.team_members WHERE team_id = @teamId AND user_id = @user AND membership_state = 2";
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        cmd.Parameters.Add("@user", SqlDbType.BigInt).Value = user;
        if (await cmd.ExecuteScalarAsync(ct) == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);

        cmd.CommandText = """
            SELECT CONVERT(varchar(20), t.id) AS id, t.icon, t.name, CONVERT(varchar(20), t.owner_user_id) AS owner_user_id,
                JSON_QUERY((SELECT CONVERT(varchar(20), m.id) AS id, m.membership_state, JSON_QUERY(m.permissions) AS permissions,
                                   m.role, CONVERT(varchar(20), m.team_id) AS team_id, CONVERT(varchar(20), m.user_id) AS user_id
                            FROM dbo.team_members AS m WHERE m.team_id = t.id ORDER BY m.id
                            FOR JSON PATH, INCLUDE_NULL_VALUES)) AS members
            FROM dbo.teams AS t WHERE t.id = @teamId
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var json = await ReadJsonResult(reader, ct);
        return json.Length == 0 ? Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404)
            : Results.Content(json, "application/json");
    }

    private static async Task<IResult> Update(long teamId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(http.Request) });

        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;

        // Only owner can update team
        cmd.CommandText = "SELECT owner_user_id FROM dbo.teams WITH (UPDLOCK) WHERE id = @teamId";
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        var ownerObj = await cmd.ExecuteScalarAsync(ct);
        if (ownerObj == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if ((long)ownerObj != user)
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

        // Build update query
        var updates = new List<string>();
        if (body.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
        {
            updates.Add("name = @name");
            cmd.Parameters.Add("@name", SqlDbType.NVarChar, -1).Value = nameEl.GetString()!;
        }
        if (body.TryGetProperty("icon", out var iconEl))
        {
            updates.Add("icon = @icon");
            cmd.Parameters.Add("@icon", SqlDbType.NVarChar, -1).Value = iconEl.ValueKind == JsonValueKind.Null ? DBNull.Value : iconEl.GetString()!;
        }
        if (body.TryGetProperty("owner_user_id", out var ownerEl) && ownerEl.ValueKind == JsonValueKind.String &&
            long.TryParse(ownerEl.GetString(), out var newOwner))
        {
            // Validate new owner is an admin member
            cmd.CommandText = "SELECT 1 FROM dbo.team_members WHERE team_id = @teamId AND user_id = @newOwner AND membership_state = 2 AND role = @adminRole";
            cmd.Parameters.Add("@newOwner", SqlDbType.BigInt).Value = newOwner;
            cmd.Parameters.Add("@adminRole", SqlDbType.NVarChar, 50).Value = RoleAdmin;
            if (await cmd.ExecuteScalarAsync(ct) == null)
                return Results.Json(new { code = 50001, message = "New owner must be an admin member of the team" }, statusCode: 400);
            updates.Add("owner_user_id = @newOwner");
        }

        if (updates.Count > 0)
        {
            cmd.CommandText = $"UPDATE dbo.teams SET {string.Join(", ", updates)} WHERE id = @teamId";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);

        // Return updated team
        cmd.CommandText = """
            SELECT CONVERT(varchar(20), t.id) AS id, t.icon, t.name, CONVERT(varchar(20), t.owner_user_id) AS owner_user_id,
                JSON_QUERY((SELECT CONVERT(varchar(20), m.id) AS id, m.membership_state, JSON_QUERY(m.permissions) AS permissions,
                                   m.role, CONVERT(varchar(20), m.team_id) AS team_id, CONVERT(varchar(20), m.user_id) AS user_id
                            FROM dbo.team_members AS m WHERE m.team_id = t.id ORDER BY m.id
                            FOR JSON PATH, INCLUDE_NULL_VALUES)) AS members
            FROM dbo.teams AS t WHERE t.id = @teamId
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var json = await ReadJsonResult(reader, ct);
        return Results.Content(json, "application/json");
    }

    private static async Task<IResult> Delete(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;

        // Only owner can delete team
        cmd.CommandText = "SELECT owner_user_id FROM dbo.teams WITH (UPDLOCK) WHERE id = @teamId";
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        var ownerObj = await cmd.ExecuteScalarAsync(ct);
        if (ownerObj == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if ((long)ownerObj != user)
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

        // Check no applications are owned by this team
        cmd.CommandText = "SELECT 1 FROM dbo.applications WHERE team_id = @teamId";
        if (await cmd.ExecuteScalarAsync(ct) != null)
            return Results.Json(new { code = 50074, message = "Cannot delete a team with applications" }, statusCode: 400);

        // Delete team (cascade deletes members)
        cmd.CommandText = "DELETE FROM dbo.teams WHERE id = @teamId";
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);

        return Results.NoContent();
    }

    private static async Task<IResult> ListMembers(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();

        // Check membership
        cmd.CommandText = "SELECT 1 FROM dbo.team_members WHERE team_id = @teamId AND user_id = @user AND membership_state = 2";
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        cmd.Parameters.Add("@user", SqlDbType.BigInt).Value = user;
        if (await cmd.ExecuteScalarAsync(ct) == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);

        cmd.CommandText = """
            SELECT CONVERT(varchar(20), m.id) AS id, m.membership_state, JSON_QUERY(m.permissions) AS permissions,
                   m.role, CONVERT(varchar(20), m.team_id) AS team_id, CONVERT(varchar(20), m.user_id) AS user_id,
                   JSON_QUERY((SELECT CONVERT(varchar(20), u.id) AS id, u.username, u.discriminator, u.avatar,
                                      u.bot, u.system, u.banner, u.accent_color, u.public_flags, u.avatar_decoration_data
                               FROM dbo.users u WHERE u.id = m.user_id
                               FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)) AS [user]
            FROM dbo.team_members AS m WHERE m.team_id = @teamId ORDER BY m.id
            FOR JSON PATH, INCLUDE_NULL_VALUES;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var json = await ReadJsonResult(reader, ct);
        return Results.Content(json.Length == 0 ? "[]" : json, "application/json");
    }

    private static async Task<IResult> AddMember(long teamId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflake, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(http.Request) });

        // Get username/discriminator or user_id from body
        string? username = null;
        string? discriminator = null;
        long? targetUserId = null;

        if (body.TryGetProperty("username", out var usernameEl) && usernameEl.ValueKind == JsonValueKind.String)
        {
            username = usernameEl.GetString();
            discriminator = body.TryGetProperty("discriminator", out var discEl) && discEl.ValueKind == JsonValueKind.String
                ? discEl.GetString() : "0";
        }
        else if (body.TryGetProperty("user_id", out var userIdEl) && userIdEl.ValueKind == JsonValueKind.String &&
                 long.TryParse(userIdEl.GetString(), out var uid))
        {
            targetUserId = uid;
        }
        else
        {
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body: username or user_id required", request = SpacebarHttp.RequestLine(http.Request) });
        }

        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;

        // Check user is admin of team
        cmd.CommandText = "SELECT role FROM dbo.team_members WHERE team_id = @teamId AND user_id = @user AND membership_state = 2";
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        cmd.Parameters.Add("@user", SqlDbType.BigInt).Value = user;
        var roleObj = await cmd.ExecuteScalarAsync(ct);
        if (roleObj == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if ((string)roleObj != RoleAdmin)
            return Results.Json(new { code = 50001, message = "Missing Access: Only admins can add members" }, statusCode: 403);

        // Find target user
        if (targetUserId == null && username != null)
        {
            cmd.CommandText = "SELECT id FROM dbo.users WHERE username = @username AND discriminator = @discriminator AND deleted = 0";
            cmd.Parameters.Add("@username", SqlDbType.NVarChar, 256).Value = username;
            cmd.Parameters.Add("@discriminator", SqlDbType.NVarChar, 4).Value = discriminator!;
            var foundUser = await cmd.ExecuteScalarAsync(ct);
            if (foundUser == null)
                return Results.Json(new { code = 10013, message = "Unknown User" }, statusCode: 404);
            targetUserId = (long)foundUser;
        }
        else
        {
            cmd.Parameters.Add("@targetUserId", SqlDbType.BigInt).Value = targetUserId!.Value;
            cmd.CommandText = "SELECT 1 FROM dbo.users WHERE id = @targetUserId AND deleted = 0";
            if (await cmd.ExecuteScalarAsync(ct) == null)
                return Results.Json(new { code = 10013, message = "Unknown User" }, statusCode: 404);
        }

        // Check if already a member
        cmd.Parameters.Clear();
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        cmd.Parameters.Add("@targetUserId", SqlDbType.BigInt).Value = targetUserId!.Value;
        cmd.CommandText = "SELECT 1 FROM dbo.team_members WHERE team_id = @teamId AND user_id = @targetUserId";
        if (await cmd.ExecuteScalarAsync(ct) != null)
            return Results.Json(new { code = 30001, message = "User is already a member of this team" }, statusCode: 400);

        // Add member with INVITED state (pending acceptance)
        var memberId = snowflake.Next();
        var role = body.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String &&
                   (roleEl.GetString() == RoleDeveloper || roleEl.GetString() == RoleReadOnly)
            ? roleEl.GetString()! : RoleDeveloper; // Default to developer role

        cmd.CommandText = """
            INSERT INTO dbo.team_members (id, team_id, user_id, membership_state, permissions, role)
            VALUES (@memberId, @teamId, @targetUserId, @state, N'["*"]', @role);
            """;
        cmd.Parameters.Add("@memberId", SqlDbType.BigInt).Value = memberId;
        cmd.Parameters.Add("@state", SqlDbType.Int).Value = MemberStateInvited;
        cmd.Parameters.Add("@role", SqlDbType.NVarChar, 50).Value = role;
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);

        // Return the new member
        return Results.Json(new
        {
            id = Snow(memberId),
            membership_state = MemberStateInvited,
            permissions = new[] { "*" },
            role,
            team_id = Snow(teamId),
            user_id = Snow(targetUserId.Value)
        });
    }

    private static async Task<IResult> UpdateMember(long teamId, long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(http.Request) });

        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;

        // Check requesting user is admin of team (or owner for certain changes)
        cmd.CommandText = "SELECT owner_user_id FROM dbo.teams WITH (UPDLOCK) WHERE id = @teamId";
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        var ownerObj = await cmd.ExecuteScalarAsync(ct);
        if (ownerObj == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        var ownerId = (long)ownerObj;

        cmd.CommandText = "SELECT role FROM dbo.team_members WHERE team_id = @teamId AND user_id = @user AND membership_state = 2";
        cmd.Parameters.Add("@user", SqlDbType.BigInt).Value = user;
        var callerRole = await cmd.ExecuteScalarAsync(ct) as string;
        if (callerRole == null)
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

        // Get target member
        cmd.CommandText = "SELECT id, role, membership_state FROM dbo.team_members WITH (UPDLOCK) WHERE team_id = @teamId AND user_id = @targetUserId";
        cmd.Parameters.Add("@targetUserId", SqlDbType.BigInt).Value = userId;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            await reader.CloseAsync();
            return Results.Json(new { code = 10004, message = "Unknown Team Member" }, statusCode: 404);
        }
        var memberId = reader.GetInt64(0);
        var memberRole = reader.GetString(1);
        var memberState = reader.GetInt32(2);
        await reader.CloseAsync();

        // Build update
        var updates = new List<string>();
        string? newRole = null;
        int? newState = null;

        if (body.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String)
        {
            newRole = roleEl.GetString();
            if (newRole != RoleAdmin && newRole != RoleDeveloper && newRole != RoleReadOnly)
                return Results.BadRequest(new { code = 50035, message = "Invalid role", request = SpacebarHttp.RequestLine(http.Request) });

            // Only owner can change roles to/from admin, or admin can change non-admin roles
            if ((memberRole == RoleAdmin || newRole == RoleAdmin) && user != ownerId)
                return Results.Json(new { code = 50001, message = "Only owner can modify admin roles" }, statusCode: 403);
            if (callerRole != RoleAdmin && user != ownerId)
                return Results.Json(new { code = 50001, message = "Only admins can change roles" }, statusCode: 403);

            updates.Add("role = @newRole");
            cmd.Parameters.Add("@newRole", SqlDbType.NVarChar, 50).Value = newRole;
        }

        if (body.TryGetProperty("membership_state", out var stateEl) && stateEl.TryGetInt32(out var state))
        {
            // User can only accept their own invitation
            if (state == MemberStateAccepted && memberState == MemberStateInvited)
            {
                if (userId != user)
                    return Results.Json(new { code = 50001, message = "Can only accept your own invitation" }, statusCode: 403);
                newState = MemberStateAccepted;
                updates.Add("membership_state = @newState");
                cmd.Parameters.Add("@newState", SqlDbType.Int).Value = newState.Value;
            }
        }

        if (body.TryGetProperty("permissions", out var permsEl) && permsEl.ValueKind == JsonValueKind.Array)
        {
            if (callerRole != RoleAdmin && user != ownerId)
                return Results.Json(new { code = 50001, message = "Only admins can change permissions" }, statusCode: 403);
            updates.Add("permissions = @permissions");
            cmd.Parameters.Add("@permissions", SqlDbType.NVarChar, -1).Value = permsEl.GetRawText();
        }

        if (updates.Count > 0)
        {
            cmd.CommandText = $"UPDATE dbo.team_members SET {string.Join(", ", updates)} WHERE id = @memberId";
            cmd.Parameters.Add("@memberId", SqlDbType.BigInt).Value = memberId;
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);

        // Return updated member
        cmd.Parameters.Clear();
        cmd.Parameters.Add("@memberId", SqlDbType.BigInt).Value = memberId;
        cmd.CommandText = """
            SELECT CONVERT(varchar(20), m.id) AS id, m.membership_state, JSON_QUERY(m.permissions) AS permissions,
                   m.role, CONVERT(varchar(20), m.team_id) AS team_id, CONVERT(varchar(20), m.user_id) AS user_id
            FROM dbo.team_members AS m WHERE m.id = @memberId
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES;
            """;
        await using var resultReader = await cmd.ExecuteReaderAsync(ct);
        var json = await ReadJsonResult(resultReader, ct);
        return Results.Content(json, "application/json");
    }

    private static async Task<IResult> RemoveMember(long teamId, long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;

        // Get team owner
        cmd.CommandText = "SELECT owner_user_id FROM dbo.teams WITH (UPDLOCK) WHERE id = @teamId";
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        var ownerObj = await cmd.ExecuteScalarAsync(ct);
        if (ownerObj == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        var ownerId = (long)ownerObj;

        // Can't remove the owner
        if (userId == ownerId)
            return Results.Json(new { code = 50015, message = "Cannot remove team owner" }, statusCode: 400);

        // Check permissions: user can remove themselves, or admin/owner can remove others
        if (userId != user)
        {
            cmd.CommandText = "SELECT role FROM dbo.team_members WHERE team_id = @teamId AND user_id = @user AND membership_state = 2";
            cmd.Parameters.Add("@user", SqlDbType.BigInt).Value = user;
            var callerRole = await cmd.ExecuteScalarAsync(ct) as string;
            if (callerRole != RoleAdmin && user != ownerId)
                return Results.Json(new { code = 50001, message = "Missing Access: Only admins can remove other members" }, statusCode: 403);
        }

        // Check target exists and remove
        cmd.CommandText = "DELETE FROM dbo.team_members WHERE team_id = @teamId AND user_id = @targetUserId";
        cmd.Parameters.Add("@targetUserId", SqlDbType.BigInt).Value = userId;
        var deleted = await cmd.ExecuteNonQueryAsync(ct);
        if (deleted == 0)
        {
            await tx.RollbackAsync(ct);
            return Results.Json(new { code = 10004, message = "Unknown Team Member" }, statusCode: 404);
        }
        await tx.CommitAsync(ct);

        return Results.NoContent();
    }

    private static async Task<IResult> TransferAppOwnership(long teamId, long appId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;

        // Check user is owner of the application
        cmd.CommandText = "SELECT owner_id FROM dbo.applications WITH (UPDLOCK) WHERE id = @appId";
        cmd.Parameters.Add("@appId", SqlDbType.BigInt).Value = appId;
        var appOwnerObj = await cmd.ExecuteScalarAsync(ct);
        if (appOwnerObj == null)
            return Results.Json(new { code = 10002, message = "Unknown Application" }, statusCode: 404);
        if ((long)appOwnerObj != user)
            return Results.Json(new { code = 50001, message = "Missing Access: You must own the application" }, statusCode: 403);

        // Check user is admin member of the team
        cmd.CommandText = "SELECT owner_user_id FROM dbo.teams WITH (UPDLOCK) WHERE id = @teamId";
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
        var teamOwnerObj = await cmd.ExecuteScalarAsync(ct);
        if (teamOwnerObj == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        var teamOwnerId = (long)teamOwnerObj;

        cmd.CommandText = "SELECT role FROM dbo.team_members WHERE team_id = @teamId AND user_id = @user AND membership_state = 2";
        cmd.Parameters.Add("@user", SqlDbType.BigInt).Value = user;
        var memberRole = await cmd.ExecuteScalarAsync(ct) as string;
        if (memberRole != RoleAdmin && user != teamOwnerId)
            return Results.Json(new { code = 50001, message = "Missing Access: You must be an admin of the team" }, statusCode: 403);

        // Transfer ownership: set team_id and change owner_id to team owner
        cmd.CommandText = "UPDATE dbo.applications SET team_id = @teamId, owner_id = @teamOwnerId WHERE id = @appId";
        cmd.Parameters.Add("@teamOwnerId", SqlDbType.BigInt).Value = teamOwnerId;
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);

        // Return the updated application (minimal response)
        return Results.Json(new
        {
            id = Snow(appId),
            team_id = Snow(teamId),
            owner_id = Snow(teamOwnerId)
        });
    }
}
