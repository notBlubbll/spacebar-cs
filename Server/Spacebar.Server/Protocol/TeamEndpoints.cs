using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class TeamEndpoints
{
    public static void MapTeams(this WebApplication app)
    {
        var teams = app.MapGroup("/api/teams").AddEndpointFilter(InstanceEndpoints.RequireSession);
        teams.MapGet("", List);
        teams.MapPost("", Create);
    }

    private static async Task<IResult> List(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var command = db.CreateCommand();
        command.CommandText = """
            SELECT CONVERT(varchar(20), t.id) AS id, t.icon, t.name, CONVERT(varchar(20), t.owner_user_id) AS owner_user_id,
                JSON_QUERY((SELECT CONVERT(varchar(20), m.id) AS id, m.membership_state, JSON_QUERY(m.permissions) AS permissions,
                                   m.role, CONVERT(varchar(20), m.team_id) AS team_id, CONVERT(varchar(20), m.user_id) AS user_id
                            FROM dbo.team_members AS m WHERE m.team_id = t.id ORDER BY m.id
                            FOR JSON PATH, INCLUDE_NULL_VALUES)) AS members
            FROM dbo.teams AS t WHERE t.owner_user_id = @owner ORDER BY t.id
            FOR JSON PATH, INCLUDE_NULL_VALUES;
            """;
        command.Parameters.Add("@owner", SqlDbType.BigInt).Value = ClientCompatibility.UserId(http);
        // FOR JSON can split a large response across multiple rows. Read every fragment.
        await using var reader = await command.ExecuteReaderAsync(ct);
        var json = new System.Text.StringBuilder();
        while (await reader.ReadAsync(ct)) json.Append(reader.GetString(0));
        return Results.Content(json.Length == 0 ? "[]" : json.ToString(), "application/json");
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
        return Results.Ok(new { id = id.ToString(), name = name.GetString(), owner_user_id = owner.ToString() });
    }
}
