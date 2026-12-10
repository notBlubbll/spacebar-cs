// SPDX-License-Identifier: AGPL-3.0-or-later
// Official Discord API invite target-users surface (discord/discord-api-spec 6542300):
//   GET    /invites/{code}/target-users                 CSV of allowed user ids
//   PUT    /invites/{code}/target-users                 replace the list from a CSV upload
//   POST   /invites/{code}/target-users/bulk-add        up to 1000 ids
//   POST   /invites/{code}/target-users/bulk-delete     up to 1000 ids
//   GET    /invites/{code}/target-users/job-status      CSV-processing job
//   PUT    /invites/{code}/target-users/{user_id}       add one id
//   DELETE /invites/{code}/target-users/{user_id}       remove one id
// Documented gate: the caller must be the invite's inviter or hold MANAGE_GUILD;
// the two read routes also accept VIEW_AUDIT_LOG.
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    private const int TargetJobUnspecified = 0, TargetJobProcessing = 1, TargetJobCompleted = 2, TargetJobFailed = 3;
    // Neither discord-oss (target-users is still a TODO there) nor the pinned spec sets a row
    // ceiling, so this is a native defensive bound: the whole CSV is parsed in memory.
    private const int TargetUsersCsvMaxRows = 10000;

    private static void MapInviteTargetUsers(RouteGroupBuilder api)
    {
        const string code = "/invites/{code}/target-users";
        Route(api, "GET", code, GetInviteTargetUsers);
        Route(api, "PUT", code, UpdateInviteTargetUsers);
        Route(api, "POST", code + "/bulk-add", BulkAddInviteTargetUsers);
        Route(api, "POST", code + "/bulk-delete", BulkDeleteInviteTargetUsers);
        Route(api, "GET", code + "/job-status", GetInviteTargetUsersJobStatus);
        Route(api, "PUT", code + "/{user_id}", AddInviteTargetUser);
        Route(api, "DELETE", code + "/{user_id}", RemoveInviteTargetUser);
    }

    // Resolves the guild invite and enforces the documented permission gate. Group DM invites have
    // no guild (and no MANAGE_GUILD surface) and are treated as unknown here, like other guild-only
    // invite administration.
    private static async Task<(long Guild, long Inviter)> TargetInvite(Request r, bool read)
    {
        var row = (await r.Rows("SELECT guild_id,inviter_id FROM dbo.invites WHERE code=@code", ("code", r.Param("code"))))
            .SingleOrDefault() ?? throw Missing(10006, "Invite");
        if (row["guild_id"] is not string guildText) throw Missing(10006, "Invite");
        long guild = ParseId(guildText, "guild_id");
        long inviter = row["inviter_id"] is string inviterText ? ParseId(inviterText, "inviter_id") : 0;
        if (r.User != inviter)
        {
            bool allowed = await r.HasGuild(guild, r.User, ManageGuild)
                || (read && await r.HasGuild(guild, r.User, ViewAudit));
            if (!allowed) throw Forbidden();
        }
        return (guild, inviter);
    }

    private static IResult TargetFileErrors(IEnumerable<string> errors) =>
        Results.Json(new { target_users_file = errors.ToArray() }, statusCode: 400);

    private static string? IsoTimestamp(object? value) => value switch
    {
        DateTimeOffset dto => dto.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'+00:00'", CultureInfo.InvariantCulture),
        DateTime dt => DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'+00:00'", CultureInfo.InvariantCulture),
        _ => null
    };

    private static Task<int> SaveTargetJob(Request r, string code, int status, int total, int processed, string? error) =>
        r.Execute("""
            MERGE dbo.invite_target_users_jobs AS t
            USING (SELECT @code AS invite_code) AS s ON t.invite_code=s.invite_code
            WHEN MATCHED THEN UPDATE SET status=@status,total_users=@total,processed_users=@processed,
                created_at=SYSUTCDATETIME(),
                completed_at=CASE WHEN @status IN (2,3) THEN SYSUTCDATETIME() ELSE NULL END,
                error_message=@error
            WHEN NOT MATCHED THEN INSERT (invite_code,status,total_users,processed_users,created_at,completed_at,error_message)
                VALUES (@code,@status,@total,@processed,SYSUTCDATETIME(),
                    CASE WHEN @status IN (2,3) THEN SYSUTCDATETIME() ELSE NULL END,@error);
            """, ("code", code), ("status", status), ("total", total), ("processed", processed), ("error", error));

    private static async Task<IResult> GetInviteTargetUsers(Request r)
    {
        await TargetInvite(r, read: true);
        var rows = await r.Rows("SELECT user_id FROM dbo.invite_target_users WHERE invite_code=@code ORDER BY user_id", ("code", r.Param("code")));
        var csv = new StringBuilder("user_id\n");
        foreach (var row in rows)
            if (row["user_id"] is string id) csv.Append(id).Append('\n');
        // Documented response: text/csv with the header user_id and one id per line.
        return Results.Text(csv.ToString(), "text/csv", Encoding.UTF8);
    }

    private static async Task<IResult> UpdateInviteTargetUsers(Request r)
    {
        await TargetInvite(r, read: false);
        string code = r.Param("code");
        if (!r.Http.Request.HasFormContentType)
            return TargetFileErrors(["This field is required"]);
        var form = await r.Http.Request.ReadFormAsync(r.Ct);
        var file = form.Files.GetFile("target_users_file");
        if (file is null) return TargetFileErrors(["This field is required"]);

        string text;
        using (var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8))
            text = await reader.ReadToEndAsync(r.Ct);

        var errors = new List<string>();
        var candidates = new List<(int Line, long Id)>();
        var seen = new HashSet<long>();
        bool firstLine = true;
        int lineNumber = 0, dataRows = 0;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            lineNumber++;
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (firstLine)
            {
                firstLine = false;
                // The GET response (and the documented file shape) may carry the header.
                if (line.Equals("user_id", StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (++dataRows > TargetUsersCsvMaxRows)
            {
                errors.Add($"The file contains more than {TargetUsersCsvMaxRows} rows");
                break;
            }
            if (!long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            {
                errors.Add($"Line {lineNumber}: invalid user ID format");
                continue;
            }
            // Duplicate user IDs in the file are ignored.
            if (seen.Add(id)) candidates.Add((lineNumber, id));
        }

        var existing = new HashSet<long>();
        if (candidates.Count > 0)
        {
            string ids = JsonSerializer.Serialize(candidates.Select(c => Id(c.Id)));
            foreach (var row in await r.Rows(
                "SELECT CONVERT(varchar(20),id) id FROM dbo.users WHERE id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))", ("ids", ids)))
                existing.Add(ParseId(row["id"] as string, "id"));
        }
        foreach (var (line, id) in candidates)
            if (!existing.Contains(id)) errors.Add($"Line {line}: invalid user ID - must be a valid Discord snowflake");

        if (errors.Count > 0)
        {
            await r.Begin();
            await SaveTargetJob(r, code, TargetJobFailed, candidates.Count, 0, errors[0]);
            await r.Commit();
            return TargetFileErrors(errors);
        }

        // Processing is synchronous inside this request: the PROCESSING row is written and then
        // overwritten with COMPLETED/FAILED in the same transaction, which commits before the HTTP
        // response. An API caller therefore cannot observe status 1 from a PUT it issued; the
        // job-status endpoint still returns 1 if a PROCESSING row exists (seeded in the contract).
        await r.Begin();
        await SaveTargetJob(r, code, TargetJobProcessing, candidates.Count, 0, null);
        await r.Execute("DELETE FROM dbo.invite_target_users WHERE invite_code=@code", ("code", code));
        if (candidates.Count > 0)
            await r.Execute("""
                INSERT dbo.invite_target_users (invite_code,user_id)
                SELECT @code, CONVERT(bigint,value) FROM OPENJSON(@ids);
                """, ("code", code), ("ids", JsonSerializer.Serialize(candidates.Select(c => Id(c.Id)))));
        await SaveTargetJob(r, code, TargetJobCompleted, candidates.Count, candidates.Count, null);
        await r.Commit();
        return Results.NoContent();
    }

    private static async Task<long[]> TargetUserIds(Request r)
    {
        var body = await r.Body();
        if (!body.TryGetProperty("user_ids", out var value) || value.ValueKind != JsonValueKind.Array)
            throw Invalid("user_ids is required");
        var ids = new List<long>();
        foreach (var item in value.EnumerateArray())
        {
            long id = item.ValueKind switch
            {
                JsonValueKind.String => ParseId(item.GetString(), "user_ids"),
                JsonValueKind.Number when item.TryGetInt64(out long n) && n > 0 => n,
                _ => throw Invalid("Invalid user_ids")
            };
            if (!ids.Contains(id)) ids.Add(id);
        }
        if (ids.Count is < 1 or > 1000) throw Invalid("user_ids must contain between 1 and 1000 users");
        return ids.ToArray();
    }

    private static async Task RequireTargetUsersExist(Request r, long[] ids)
    {
        int found = Convert.ToInt32(await r.Scalar(
            "SELECT COUNT(*) FROM dbo.users WHERE id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids))",
            ("ids", JsonSerializer.Serialize(ids.Select(Id)))), CultureInfo.InvariantCulture);
        if (found != ids.Length) throw Invalid("Invalid user_ids");
    }

    private static async Task<IResult> BulkAddInviteTargetUsers(Request r)
    {
        await TargetInvite(r, read: false);
        string code = r.Param("code");
        long[] ids = await TargetUserIds(r);
        await RequireTargetUsersExist(r, ids);
        await r.Execute("""
            INSERT dbo.invite_target_users (invite_code,user_id)
            SELECT @code, CONVERT(bigint,value) FROM OPENJSON(@ids) src
            WHERE NOT EXISTS (SELECT 1 FROM dbo.invite_target_users t
                              WHERE t.invite_code=@code AND t.user_id=CONVERT(bigint,src.value));
            """, ("code", code), ("ids", JsonSerializer.Serialize(ids.Select(Id))));
        return Results.NoContent();
    }

    private static async Task<IResult> BulkDeleteInviteTargetUsers(Request r)
    {
        await TargetInvite(r, read: false);
        long[] ids = await TargetUserIds(r);
        await r.Execute("""
            DELETE t FROM dbo.invite_target_users t
            WHERE t.invite_code=@code AND t.user_id IN (SELECT CONVERT(bigint,value) FROM OPENJSON(@ids));
            """, ("code", r.Param("code")), ("ids", JsonSerializer.Serialize(ids.Select(Id))));
        return Results.NoContent();
    }

    private static async Task<IResult> AddInviteTargetUser(Request r)
    {
        await TargetInvite(r, read: false);
        long user = r.Key("user_id");
        if (await r.Scalar("SELECT 1 FROM dbo.users WHERE id=@u", ("u", user)) is null) throw Missing(10013, "User");
        await r.Execute("""
            IF NOT EXISTS (SELECT 1 FROM dbo.invite_target_users WHERE invite_code=@code AND user_id=@u)
                INSERT dbo.invite_target_users (invite_code,user_id) VALUES (@code,@u);
            """, ("code", r.Param("code")), ("u", user));
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveInviteTargetUser(Request r)
    {
        await TargetInvite(r, read: false);
        await r.Execute("DELETE FROM dbo.invite_target_users WHERE invite_code=@code AND user_id=@u",
            ("code", r.Param("code")), ("u", r.Key("user_id")));
        return Results.NoContent();
    }

    private static async Task<IResult> GetInviteTargetUsersJobStatus(Request r)
    {
        await TargetInvite(r, read: true);
        var row = (await r.Rows(
            "SELECT status,total_users,processed_users,created_at,completed_at,error_message FROM dbo.invite_target_users_jobs WHERE invite_code=@code",
            ("code", r.Param("code")))).SingleOrDefault();
        // InviteTargetUsersJob response: status, total_users, processed_users, created_at,
        // completed_at, error_message -- all required, timestamps/error nullable.
        return Results.Json(new Dictionary<string, object?>
        {
            ["status"] = row?["status"] ?? TargetJobUnspecified,
            ["total_users"] = row?["total_users"] ?? 0,
            ["processed_users"] = row?["processed_users"] ?? 0,
            ["created_at"] = IsoTimestamp(row?["created_at"]),
            ["completed_at"] = IsoTimestamp(row?["completed_at"]),
            ["error_message"] = row?["error_message"]
        });
    }
}
