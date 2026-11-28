using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class AvatarDecorations
{
    private static readonly string[] AccessLists = ["allowed_user_ids", "allowed_guild_ids", "allowed_role_ids"];
    private const string Projection = """
        SELECT d.id, d.approved, d.[public], u.id, u.username, u.discriminator, u.avatar,
               u.bot, u.[system], u.banner, u.accent_color, u.public_flags
        FROM dbo.avatar_decorations d JOIN dbo.users u ON u.id = d.uploader_id
        """;

    public static void MapAvatarDecorations(this WebApplication app)
    {
        var catalog = app.MapGroup("/_spacebar/api/v1/avatar_decorations").AddEndpointFilter(InstanceEndpoints.RequireSession);
        catalog.MapGet("", List);
        catalog.MapPatch("/{id:long}", Update);
    }

    private static object PublicEntry(SqlDataReader row, bool available) => new
    {
        id = AccountSql.Id(row.GetInt64(0)), approved = row.GetBoolean(1), @public = row.GetBoolean(2), available,
        uploader = new
        {
            id = AccountSql.Id(row.GetInt64(3)), username = row.GetString(4), discriminator = row.GetString(5),
            avatar = row.IsDBNull(6) ? null : row.GetString(6), avatar_decoration_data = (object?)null,
            bot = row.GetBoolean(7), system = row.GetBoolean(8), banner = row.IsDBNull(9) ? null : row.GetString(9),
            accent_color = row.IsDBNull(10) ? (int?)null : row.GetInt32(10), public_flags = row.GetValue(11)
        }
    };

    private static async Task<IResult> List(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, Projection + "\n" + """
            WHERE d.approved = 1 AND (d.[public] = 1 OR d.uploader_id = @user
                OR EXISTS (SELECT 1 FROM OPENJSON(d.allowed_user_ids) a WHERE TRY_CONVERT(bigint, a.value) = @user)
                OR EXISTS (SELECT 1 FROM OPENJSON(d.allowed_guild_ids) a JOIN dbo.members m ON m.guild_id = TRY_CONVERT(bigint, a.value) WHERE m.id = @user)
                OR EXISTS (SELECT 1 FROM OPENJSON(d.allowed_role_ids) a JOIN dbo.member_roles mr ON mr.role_id = TRY_CONVERT(bigint, a.value)
                           JOIN dbo.members m ON m.[index] = mr.[index] WHERE m.id = @user))
            ORDER BY d.id DESC;
            """, null, ("user", ClientCompatibility.UserId(http)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var entries = new List<object>();
        while (await reader.ReadAsync(ct)) entries.Add(PublicEntry(reader, true));
        return Results.Ok(entries);
    }

    private static async Task<IResult> Update(long id, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        IResult Invalid() => Results.BadRequest(new { code = 50035, message = "Invalid Form Body", request = SpacebarHttp.RequestLine(http.Request) });
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any(p => p.Name != "public" && !AccessLists.Contains(p.Name))) return Invalid();
        bool? visibility = null;
        if (body.TryGetProperty("public", out var visible))
        {
            if (visible.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Invalid();
            visibility = visible.GetBoolean();
        }
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var select = AccountSql.Command(db, "SELECT uploader_id, allowed_user_ids, allowed_guild_ids, allowed_role_ids FROM dbo.avatar_decorations WITH (UPDLOCK, HOLDLOCK) WHERE id = @id", tx, ("id", id));
        var lists = new string[AccessLists.Length];
        await using (var reader = await select.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.NotFound(new { code = 404, message = "AvatarDecoration could not be found", request = SpacebarHttp.RequestLine(http.Request) });
            if (reader.IsDBNull(0) || reader.GetInt64(0) != ClientCompatibility.UserId(http))
                return Results.Json(new { code = 0, message = "You do not have permission to update this avatar decoration", request = SpacebarHttp.RequestLine(http.Request) }, statusCode: 403);
            for (var i = 0; i < lists.Length; i++)
            {
                lists[i] = reader.GetString(i + 1);
                if (!body.TryGetProperty(AccessLists[i], out var change)) continue;
                if (change.ValueKind != JsonValueKind.Object || change.EnumerateObject().Any(p => p.Name is not ("add" or "remove"))) return Invalid();
                var existing = JsonSerializer.Deserialize<List<JsonElement>>(lists[i])!;
                foreach (var operation in new[] { "add", "remove" })
                {
                    if (!change.TryGetProperty(operation, out var items)) continue;
                    if (items.ValueKind != JsonValueKind.Array) return Invalid();
                    var ids = new HashSet<long>();
                    foreach (var item in items.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String || !long.TryParse(item.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0) return Invalid();
                        if (operation == "add") existing.Add(JsonSerializer.SerializeToElement(n));
                        else ids.Add(n);
                    }
                    if (operation == "remove") existing.RemoveAll(e => long.TryParse(e.ToString(), out var n) && ids.Contains(n));
                }
                lists[i] = JsonSerializer.Serialize(existing);
            }
        }
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.avatar_decorations SET [public] = COALESCE(@visible,[public]),
                allowed_user_ids = @users, allowed_guild_ids = @guilds, allowed_role_ids = @roles WHERE id = @id;
            """, tx, ("users", lists[0]), ("guilds", lists[1]), ("roles", lists[2]), ("id", id));
        update.Parameters.Add("@visible", SqlDbType.Bit).Value = (object?)visibility ?? DBNull.Value;
        await update.ExecuteNonQueryAsync(ct);
        await using var lookup = AccountSql.Command(db, Projection + " WHERE d.id = @id", tx, ("id", id));
        object entry;
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            entry = PublicEntry(reader, reader.GetBoolean(2));
        }
        await tx.CommitAsync(ct);
        return Results.Ok(entry);
    }
}
