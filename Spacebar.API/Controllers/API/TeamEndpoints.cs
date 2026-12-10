using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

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

    private readonly record struct LockedOwner(bool Found, long? UserId);

    // SELECT owner_user_id FROM dbo.teams WITH (UPDLOCK). The hint is on the base scan and is held
    // until the caller's transaction ends, same as the previous scalar command.
    private static async Task<LockedOwner> LockTeamOwner(SqlConnection db, SqlTransaction tx, long teamId, CancellationToken ct)
    {
        await using var locked = EfProtocolReads.Bound(db, tx);
        var row = await locked.Teams.WithHints("UPDLOCK").AsNoTracking()
            .Where(t => t.Id == teamId)
            .Select(t => new { t.OwnerUserId })
            .FirstOrDefaultAsync(ct);
        return row is null ? default : new LockedOwner(true, row.OwnerUserId);
    }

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
        // teams.ts: TeamEntity.find({ where: { owner_user_id: req.user_id }, relations: { members: true } }).
        // A developer's team access is the native GET /teams/{id} route, not this owner list.
        command.CommandText = """
            SELECT CONVERT(varchar(20), t.id) AS id, t.icon, t.name, CONVERT(varchar(20), t.owner_user_id) AS owner_user_id,
                JSON_QUERY((SELECT CONVERT(varchar(20), m.id) AS id, m.membership_state, JSON_QUERY(m.permissions) AS permissions,
                                   m.role, CONVERT(varchar(20), m.team_id) AS team_id, CONVERT(varchar(20), m.user_id) AS user_id
                            FROM dbo.team_members AS m WHERE m.team_id = t.id ORDER BY m.id
                            FOR JSON PATH, INCLUDE_NULL_VALUES)) AS members
            FROM dbo.teams AS t
            WHERE t.owner_user_id = @user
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
        // TeamCreateSchema: name is a string of 1..100 characters.
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
            || name.GetString() is not { Length: >= 1 and <= 100 } teamName)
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
        cmd.Parameters.Add("@name", SqlDbType.NVarChar, -1).Value = teamName;
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { id = Snow(id), name = teamName, owner_user_id = Snow(owner) });
    }

    private static async Task<IResult> Get(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();
        // Check membership first
        await using (var members = EfProtocolReads.Bound(db))
            if (!await members.TeamMembers.AsNoTracking().AnyAsync(m => m.TeamId == teamId && m.UserId == user && m.MembershipState == 2, ct))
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
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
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
        var owner = await LockTeamOwner(db, tx, teamId, ct);
        if (!owner.Found)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if (owner.UserId != user)
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;

        // EF twin of UPDATE dbo.teams SET name/icon/owner_user_id WHERE id=@teamId. Only supplied fields change.
        string? nextName = null;
        string? nextIcon = null;
        bool setIcon = false, setName = false, setOwner = false;
        long nextOwner = 0;
        if (body.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
        {
            setName = true;
            nextName = nameEl.GetString()!;
        }
        if (body.TryGetProperty("icon", out var iconEl))
        {
            setIcon = true;
            nextIcon = iconEl.ValueKind == JsonValueKind.Null ? null : iconEl.GetString();
        }
        if (body.TryGetProperty("owner_user_id", out var ownerEl) && ownerEl.ValueKind == JsonValueKind.String &&
            long.TryParse(ownerEl.GetString(), out var newOwner))
        {
            await using (var admins = EfProtocolReads.Bound(db, tx))
                if (!await admins.TeamMembers.AsNoTracking().AnyAsync(m => m.TeamId == teamId && m.UserId == newOwner && m.MembershipState == 2 && m.Role == RoleAdmin, ct))
                    return Results.Json(new { code = 50001, message = "New owner must be an admin member of the team" }, statusCode: 400);
            setOwner = true;
            nextOwner = newOwner;
        }

        if (setName || setIcon || setOwner)
        {
            await using var teams = EfProtocolReads.Bound(db, tx);
            var team = await teams.Teams.SingleAsync(t => t.Id == teamId, ct);
            if (setName) team.Name = nextName!;
            if (setIcon) team.Icon = nextIcon;
            if (setOwner) team.OwnerUserId = nextOwner;
            await teams.SaveChangesAsync(ct);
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

        // Only owner can delete team
        var owner = await LockTeamOwner(db, tx, teamId, ct);
        if (!owner.Found)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if (owner.UserId != user)
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

        // Check no applications are owned by this team
        await using (var apps = EfProtocolReads.Bound(db, tx))
            if (await apps.Applications.AsNoTracking().AnyAsync(a => a.TeamId == teamId, ct))
                return Results.Json(new { code = 50074, message = "Cannot delete a team with applications" }, statusCode: 400);

        // DELETE FROM dbo.teams WHERE id=@teamId. The FK cascade still removes members.
        await using (var teams = EfProtocolReads.Bound(db, tx))
            await teams.Teams.Where(t => t.Id == teamId).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);

        return Results.NoContent();
    }

    private static async Task<IResult> ListMembers(long teamId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var cmd = db.CreateCommand();

        // EF twin of SELECT 1 FROM dbo.team_members WHERE team_id=@teamId AND user_id=@user AND membership_state=2.
        await using (var members = EfProtocolReads.Bound(db))
            if (!await members.TeamMembers.AsNoTracking().AnyAsync(m => m.TeamId == teamId && m.UserId == user && m.MembershipState == 2, ct))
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
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;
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
        string? roleObj;
        await using (var callers = EfProtocolReads.Bound(db, tx))
            roleObj = await callers.TeamMembers.AsNoTracking().Where(m => m.TeamId == teamId && m.UserId == user && m.MembershipState == 2).Select(m => m.Role).FirstOrDefaultAsync(ct);
        if (roleObj == null)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if (roleObj != RoleAdmin)
            return Results.Json(new { code = 50001, message = "Missing Access: Only admins can add members" }, statusCode: 403);

        // Find target user
        if (targetUserId == null && username != null)
        {
            long? foundUser;
            await using (var named = EfProtocolReads.Bound(db, tx))
                foundUser = await named.Users.AsNoTracking().Where(u => u.Username == username && u.Discriminator == discriminator && !u.Deleted).Select(u => (long?)u.Id).FirstOrDefaultAsync(ct);
            if (foundUser == null)
                return Results.Json(new { code = 10013, message = "Unknown User" }, statusCode: 404);
            targetUserId = foundUser;
        }
        else
        {
            await using (var people = EfProtocolReads.Bound(db, tx))
                if (!await people.Users.AsNoTracking().AnyAsync(u => u.Id == targetUserId!.Value && !u.Deleted, ct))
                    return Results.Json(new { code = 10013, message = "Unknown User" }, statusCode: 404);
        }

        // Check if already a member
        await using (var existing = EfProtocolReads.Bound(db, tx))
            if (await existing.TeamMembers.AsNoTracking().AnyAsync(m => m.TeamId == teamId && m.UserId == targetUserId, ct))
                return Results.Json(new { code = 30001, message = "User is already a member of this team" }, statusCode: 400);

        // Add member with INVITED state (pending acceptance)
        var memberId = snowflake.Next();
        var role = body.TryGetProperty("role", out var roleEl) && roleEl.ValueKind == JsonValueKind.String &&
                   (roleEl.GetString() == RoleDeveloper || roleEl.GetString() == RoleReadOnly)
            ? roleEl.GetString()! : RoleDeveloper; // Default to developer role

        await using (var invited = EfProtocolReads.Bound(db, tx))
        {
            invited.TeamMembers.Add(new TeamMember
            {
                Id = memberId, TeamId = teamId, UserId = targetUserId, MembershipState = MemberStateInvited,
                Permissions = "[\"*\"]", Role = role,
            });
            await invited.SaveChangesAsync(ct);
        }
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
        var owner = await LockTeamOwner(db, tx, teamId, ct);
        if (!owner.Found)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if (owner.UserId is not long ownerId)
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);
        cmd.Parameters.Add("@teamId", SqlDbType.BigInt).Value = teamId;

        string? callerRole;
        await using (var callers = EfProtocolReads.Bound(db, tx))
            callerRole = await callers.TeamMembers.AsNoTracking().Where(m => m.TeamId == teamId && m.UserId == user && m.MembershipState == 2).Select(m => m.Role).FirstOrDefaultAsync(ct);
        // An invited user has no accepted membership yet, but may still accept their own invite.
        var acceptingOwnInvite = callerRole == null && userId == user &&
            body.TryGetProperty("membership_state", out var wantedState) && wantedState.TryGetInt32(out var wantedValue) && wantedValue == MemberStateAccepted;
        if (callerRole == null && !acceptingOwnInvite)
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
            await using var edited = EfProtocolReads.Bound(db, tx);
            var member = await edited.TeamMembers.SingleAsync(m => m.Id == memberId, ct);
            if (newRole != null) member.Role = newRole;
            if (newState != null) member.MembershipState = newState.Value;
            if (updates.Exists(column => column.StartsWith("permissions", StringComparison.Ordinal))) member.Permissions = permsEl.GetRawText();
            await edited.SaveChangesAsync(ct);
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

        // Get team owner
        var owner = await LockTeamOwner(db, tx, teamId, ct);
        if (!owner.Found)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if (owner.UserId is not long ownerId)
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

        // Can't remove the owner
        if (userId == ownerId)
            return Results.Json(new { code = 50015, message = "Cannot remove team owner" }, statusCode: 400);

        // Check permissions: user can remove themselves, or admin/owner can remove others
        if (userId != user)
        {
            string? callerRole;
            await using (var callers = EfProtocolReads.Bound(db, tx))
                callerRole = await callers.TeamMembers.AsNoTracking().Where(m => m.TeamId == teamId && m.UserId == user && m.MembershipState == 2).Select(m => m.Role).FirstOrDefaultAsync(ct);
            if (callerRole != RoleAdmin && user != ownerId)
                return Results.Json(new { code = 50001, message = "Missing Access: Only admins can remove other members" }, statusCode: 403);
        }

        // Check target exists and remove
        int deleted;
        await using (var removed = EfProtocolReads.Bound(db, tx))
            deleted = await removed.TeamMembers.Where(m => m.TeamId == teamId && m.UserId == userId).ExecuteDeleteAsync(ct);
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
        var teamOwner = await LockTeamOwner(db, tx, teamId, ct);
        if (!teamOwner.Found)
            return Results.Json(new { code = 10004, message = "Unknown Team" }, statusCode: 404);
        if (teamOwner.UserId is not long teamOwnerId)
            return Results.Json(new { code = 50001, message = "Missing Access" }, statusCode: 403);

        string? memberRole;
        await using (var callers = EfProtocolReads.Bound(db, tx))
            memberRole = await callers.TeamMembers.AsNoTracking().Where(m => m.TeamId == teamId && m.UserId == user && m.MembershipState == 2).Select(m => m.Role).FirstOrDefaultAsync(ct);
        if (memberRole != RoleAdmin && user != teamOwnerId)
            return Results.Json(new { code = 50001, message = "Missing Access: You must be an admin of the team" }, statusCode: 403);

        // Transfer ownership: set team_id and change owner_id to team owner
        await using (var apps = EfProtocolReads.Bound(db, tx))
            await apps.Applications.Where(a => a.Id == appId).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.TeamId, teamId)
                .SetProperty(a => a.OwnerId, teamOwnerId), ct);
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
