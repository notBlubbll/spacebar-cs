using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

internal static partial class TeamEndpoints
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
        teams.MapPost("", Create);
        teams.MapDelete("{teamId:long}", Delete);
        teams.MapGet("{teamId:long}/members", ListMembers);
        teams.MapDelete("{teamId:long}/members/{userId:long}", RemoveMember);
        teams.MapPost("{teamId:long}/applications/{appId:long}", TransferAppOwnership);
        // The documented shapes (TeamEndpoints.DocGaps.cs) own GET /teams, GET/PATCH /teams/{teamId},
        // POST /teams/{teamId}/members and PATCH /teams/{teamId}/members/{userId}; the native
        // handlers for those templates were removed so each route has a single registration.
        MapTeamDocGaps(app);
    }

    private static string Snow(long n) => n.ToString(CultureInfo.InvariantCulture);

    private static async Task<string> ReadJsonResult(SqlDataReader reader, CancellationToken ct)
    {
        // FOR JSON can split a large response across multiple rows. Read every fragment.
        var json = new System.Text.StringBuilder();
        while (await reader.ReadAsync(ct)) json.Append(reader.GetString(0));
        return json.ToString();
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
