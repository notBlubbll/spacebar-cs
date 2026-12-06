// SPDX-License-Identifier: AGPL-3.0-or-later
// Admin user directory, ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/api/routes/admin/users/index.ts, bulk.ts and #user_id/{mfa,settings,staff-roles}.ts
// and #user_id/instance-bans/#ban_id.ts:
//   GET    /api/admin/users                                  search/list, newest first, cursor paged
//   GET    /api/admin/users/bulk                             ids of every account matching a search
//   POST   /api/admin/users/bulk                             disable or delete up to 500 accounts
//   GET    /api/admin/users/{userId}                         one account, admin projection
//   PATCH  /api/admin/users/{userId}                         tag / rights / flags of one account
//   GET    /api/admin/users/{userId}/mfa                    which second factors are set up
//   GET    /api/admin/users/{userId}/settings               client preferences (legacy shape)
//   PATCH  /api/admin/users/{userId}/settings               edit them
//   GET    /api/admin/users/{userId}/staff-roles            roles the user holds, highest first
//   DELETE /api/admin/users/{userId}/instance-bans/{banId}  lift a user ban and its spread rows
//
// Gates are upstream's: VIEW_USERS to read, MANAGE_USERS to edit, MODERATE_USERS for bulk
// and instance-ban lift. The staff hierarchy (canActOn / assertCanViewUser) applies on
// every {userId} route. Differences from upstream are listed in
// .opencode-findings/admin-surface-implementation.md.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class AdminUserDirectory
{
    public static void MapAdminUserDirectory(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin/users").AddEndpointFilter(InstanceEndpoints.RequireSession);
        admin.MapGet("/", Search).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        admin.MapGet("/bulk", BulkIds).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        admin.MapPost("/bulk", BulkRemove).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ModerateUsers));

        // Same {userId:long} constraint as Community/AdminUsersAndConfig.cs, so /bulk never
        // collides with /{userId} and the two files' routes compose without ambiguity.
        var user = app.MapGroup("/api/admin/users/{userId:long}").AddEndpointFilter(InstanceEndpoints.RequireSession);
        user.MapGet("/", Get).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        user.MapPatch("/", Patch).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageUsers));
        user.MapGet("/mfa", Mfa).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        user.MapGet("/settings", GetSettings).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        user.MapPatch("/settings", PatchSettings).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageUsers));
        user.MapGet("/staff-roles", StaffRoles).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        user.MapDelete("/instance-bans/{banId:long}", LiftInstanceBan).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ModerateUsers));
    }

    // ADMIN_USER_COLUMNS + the derived `tag` (userTag()).
    private const string UserColumns = """
        u.id,u.username,u.discriminator,JSON_VALUE(u.data,'$.global_name') AS global_name,u.avatar,u.email,u.created_at,u.disabled,u.deleted,
        u.verified,u.premium_type,u.rights,u.bot,u.flags,u.public_flags,u.badge_ids,u.account_standing,s.suspended_until,s.join_status,s.join_reason
        """;

    private static readonly long TagVerified = 1L << 16, TagAi = 1L << 26, TagOfficial = 1L << 22, TagSystem = 1L << 13;
    private static readonly long TagMask = TagVerified | TagAi | TagOfficial | TagSystem;

    private static string Tag(long publicFlags)
    {
        if ((publicFlags & TagOfficial) != 0) return "official";
        if ((publicFlags & TagSystem) != 0) return "system";
        bool verified = (publicFlags & TagVerified) != 0;
        if ((publicFlags & TagAi) != 0) return verified ? "verified_ai" : "ai";
        return verified ? "verified_bot" : "none";
    }

    // pickAdminUser(): only the selected columns, string ids, nulls for missing values.
    private static object Project(SqlDataReader reader)
    {
        string? String(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        long? Long(int i) => reader.IsDBNull(i) ? null : reader.GetInt64(i);
        int? Int(int i) => reader.IsDBNull(i) ? null : reader.GetInt32(i);
        bool? Bool(int i) => reader.IsDBNull(i) ? null : reader.GetBoolean(i);
        DateTime? Time(int i) => reader.IsDBNull(i) ? null : DateTime.SpecifyKind(reader.GetDateTime(i), DateTimeKind.Utc);
        var flags = Long(14) ?? 0;
        return new Dictionary<string, object?>
        {
            ["id"] = AdminAccess.Id(reader.GetInt64(0)), ["username"] = String(1), ["discriminator"] = String(2), ["global_name"] = String(3),
            ["avatar"] = String(4), ["email"] = String(5), ["created_at"] = Time(6), ["disabled"] = Bool(7), ["deleted"] = Bool(8),
            ["verified"] = Bool(9), ["premium_type"] = Int(10), ["rights"] = Long(11)?.ToString(CultureInfo.InvariantCulture), ["bot"] = Bool(12),
            ["flags"] = Long(13)?.ToString(CultureInfo.InvariantCulture), ["public_flags"] = flags.ToString(CultureInfo.InvariantCulture),
            ["badge_ids"] = reader.IsDBNull(15) ? null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(15)),
            ["hide_premium_badge"] = null, ["account_standing"] = Int(16), ["suspended_until"] = Time(17), ["join_status"] = String(18),
            ["join_reason"] = String(19), ["tag"] = Tag(flags)
        };
    }

    // userSearchQuery(): q matches an exact id, a handle `name#1234`, or part of username /
    // global name / email. Filters and sorts are upstream's USER_FILTERS / USER_SORTS.
    private static readonly string[] Filters = ["all", "disabled", "suspended", "pending", "with_reason", "bots", "verified", "unverified"];
    private static readonly Dictionary<string, (string Column, bool Descending)[]> Sorts = new(StringComparer.Ordinal)
    {
        ["newest"] = [("u.created_at", true), ("u.id", true)],
        ["oldest"] = [("u.created_at", false), ("u.id", false)],
        ["name"] = [("u.username", false), ("u.id", false)],
    };

    private sealed record UserSearch(string Where, List<(string, object?)> Parameters, (string Column, bool Descending)[] Order, string? Ip);

    private static UserSearch BuildSearch(HttpContext http)
    {
        var query = http.Request.Query;
        string? Scalar(string name, string fallback) =>
            query.TryGetValue(name, out var values) && values.Count > 0 ? values[0] is string text && values.Count == 1 ? text : throw new AdminAccess.Invalid($"{name} must be supplied once as a string") : fallback;
        var q = (Scalar("q", "") ?? "").Trim();
        if (q.Length > 256) throw new AdminAccess.Invalid("q must be no longer than 256 characters");
        var filter = Scalar("filter", "all");
        if (!Filters.Contains(filter)) throw new AdminAccess.Invalid("filter must be all, disabled, suspended, pending, with_reason, bots, verified or unverified");
        var ipText = (Scalar("ip", "") ?? "").Trim();
        var sort = Scalar("sort", "newest");
        if (!Sorts.TryGetValue(sort, out var order)) throw new AdminAccess.Invalid("sort must be newest, oldest or name");

        // addressQuery(): this port stores session addresses in plain text (dbo.sessions.last_seen_ip),
        // so the address is matched as stored rather than hashed.
        string? ip = null;
        if (ipText.Length > 0)
        {
            if (!System.Net.IPAddress.TryParse(ipText, out var parsed)) throw new AdminAccess.Invalid("ip must be a full IPv4 or IPv6 address or an address hash");
            ip = parsed.ToString();
        }

        var clauses = new List<string>();
        var parameters = new List<(string, object?)>();
        var pattern = AdminAccess.LikePattern(Handle(q)) + " ESCAPE '\\'";
        if (ip != null)
        {
            clauses.Add("(u.registration_ip = @ip OR u.id IN (SELECT s.user_id FROM dbo.sessions s WHERE s.last_seen_ip = @ip))");
            parameters.Add(("ip", ip));
            if (ipText.Length > 0 && q.Length > 0)
            {
                clauses.Add($"(u.username LIKE @q0 ESCAPE '\\' OR JSON_VALUE(u.data,'$.global_name') LIKE @q0 ESCAPE '\\')");
                parameters.Add(("q0", pattern));
            }
        }
        else if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^\d{15,20}$"))
        {
            if (!long.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var exact)) throw new AdminAccess.Invalid("The user id is outside the supported range");
            clauses.Add("u.id = @exact"); parameters.Add(("exact", exact));
        }
        else
        {
            var handle = System.Text.RegularExpressions.Regex.Match(q, @"^@?(.+?)#(\d{1,4})$");
            if (handle.Success)
            {
                clauses.Add("u.username LIKE @q0 ESCAPE '\\'"); parameters.Add(("q0", AdminAccess.LikePattern(Handle(handle.Groups[1].Value)) + " ESCAPE '\\'"));
                clauses.Add("u.discriminator = @discriminator"); parameters.Add(("discriminator", handle.Groups[2].Value));
            }
            else if (q.Length > 0)
            {
                var text = q.StartsWith('@') && q.Length > 1 ? q[1..] : q;
                clauses.Add("(u.username LIKE @q0 ESCAPE '\\' OR JSON_VALUE(u.data,'$.global_name') LIKE @q0 ESCAPE '\\' OR u.email LIKE @q0 ESCAPE '\\')");
                parameters.Add(("q0", AdminAccess.LikePattern(text)));
            }
        }

        switch (filter)
        {
            case "disabled": clauses.Add("u.disabled = 1"); break;
            case "suspended": clauses.Add("s.suspended_until > SYSUTCDATETIME()"); break;
            case "pending": clauses.Add("s.join_status = 'pending'"); break;
            case "with_reason": clauses.Add("s.join_reason IS NOT NULL"); break;
            case "bots": clauses.Add("u.bot = 1"); break;
            case "verified": clauses.Add("u.verified = 1"); break;
            case "unverified": clauses.Add("u.verified = 0"); break;
        }
        return new UserSearch(clauses.Count > 0 ? " WHERE " + string.Join(" AND ", clauses) : "", parameters, order, ip);
    }

    private static string Handle(string q) => q.StartsWith('@') && q.Length > 1 ? q[1..] : q;

    private static string OrderBy((string Column, bool Descending)[] order) => " ORDER BY " + string.Join(", ", order.Select(c => $"{c.Column} {(c.Descending ? "DESC" : "ASC")}"));

    // =========================================================================
    // GET /api/admin/users
    // =========================================================================

    private static async Task<IResult> Search(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var limit = (int)Math.Clamp(AdminAccess.PaginationQuery(http.Request.Query["limit"], "limit", 50), 1, 100);
        var after = AdminAccess.DecodeCursor(http.Request.Query["after"], 2);
        var offset = after == null ? AdminAccess.ListOffset(http.Request.Query["offset"]) : 0;
        var search = BuildSearch(http);
        await using var db = await database.OpenAsync(ct);

        var pageSql = "SELECT " + UserColumns + " FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id = u.id" + search.Where;
        if (after != null)
        {
            // keysetClause(): created_at compares as a datetime, id as a bigint.
            pageSql += (search.Where.Length > 0 ? " AND " : " WHERE ") + AdminAccess.Keyset(search.Order);
            search.Parameters.Add(("k0", search.Order[0].Column == "u.created_at" ? DateTime.Parse((string)after[0], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal) : Convert.ToInt64(after[0], CultureInfo.InvariantCulture)));
            if (after.Count > 1) search.Parameters.Add(("k1", Convert.ToInt64(after[1], CultureInfo.InvariantCulture)));
        }
        pageSql += OrderBy(search.Order) + " OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;";

        var users = new List<Dictionary<string, object?>>();
        await using (var cmd = AccountSql.Command(db, pageSql, null, [.. search.Parameters, ("offset", offset), ("limit", limit + 1)]))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) users.Add((Dictionary<string, object?>)Project(reader));

        var countSql = "SELECT COUNT_BIG(*) FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id = u.id" + search.Where;
        long total;
        await using (var count = AccountSql.Command(db, countSql, null, [.. search.Parameters]))
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        var more = users.Count > limit;
        var page = more ? users.Take(limit).ToList() : users;
        string? next = more && page.Count > 0 ? AdminAccess.EncodeCursor(CursorKey(page[^1], search.Order)) : null;
        return Results.Json(new { total, next, users = page });
        });

    private static object[] CursorKey(Dictionary<string, object?> user, (string Column, bool Descending)[] order) =>
        order.Select(c => c.Column == "u.created_at"
            ? (object)((DateTime)user["created_at"]!).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
            : user[c.Column[2..]]!).ToArray();

    // =========================================================================
    // GET /api/admin/users/bulk  (ids) and POST /api/admin/users/bulk
    // =========================================================================

    private const int BulkSelectionLimit = 5000, BulkAccountLimit = 500;

    private static async Task<IResult> BulkIds(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var search = BuildSearch(http);
        await using var db = await database.OpenAsync(ct);
        // Take(BULK_SELECTION_LIMIT).getManyAndCount(): the count is of every match, the ids are the first 5000.
        var sql = "SELECT u.id, u.created_at FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id = u.id" + search.Where
            + " ORDER BY u.created_at DESC" + " OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY;";
        var ids = new List<string>();
        await using (var cmd = AccountSql.Command(db, sql, null, [.. search.Parameters, ("limit", BulkSelectionLimit)]))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(AdminAccess.Id(reader.GetInt64(0)));
        long total;
        await using (var count = AccountSql.Command(db, "SELECT COUNT_BIG(*) FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id = u.id" + search.Where, null, [.. search.Parameters]))
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        return Results.Json(new { total, ids, truncated = total > ids.Count });
        });

    private static async Task<IResult> BulkRemove(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var body = await AdminAccess.Body(http, ct);
        if (!body.TryGetProperty("user_ids", out var idsProp) || idsProp.ValueKind != JsonValueKind.Array)
            throw new AdminAccess.Invalid("user_ids must be a list of user ids");
        var ids = new List<long>();
        foreach (var item in idsProp.EnumerateArray())
        {
            var text = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ValueKind == JsonValueKind.Number ? item.GetRawText() : null;
            if (text == null || !System.Text.RegularExpressions.Regex.IsMatch(text, @"^\d{1,20}$") || !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                throw new AdminAccess.Invalid("user_ids must be user ids");
            ids.Add(id);
        }
        ids = ids.Distinct().ToList();
        if (ids.Count is < 1 or > BulkAccountLimit) throw new AdminAccess.Invalid($"Choose between 1 and {BulkAccountLimit} accounts");
        var action = body.TryGetProperty("action", out var actionProp) && actionProp.ValueKind == JsonValueKind.String ? actionProp.GetString() : null;
        if (action is not ("delete" or "disable")) throw new AdminAccess.Invalid("action must be delete or disable");
        bool deleteMessages = body.TryGetProperty("delete_messages", out var dm) && dm.ValueKind == JsonValueKind.True;
        bool ban = body.TryGetProperty("ban", out var b) && b.ValueKind == JsonValueKind.True;

        var actor = AdminAccess.Actor(http);
        if (action == "delete" && !actor.IsOperator && (actor.Effective & AdminAccess.ManageUsers) == 0)
            throw new AdminAccess.Invalid("Deleting accounts needs the MANAGE_USERS right", 403);
        if (deleteMessages && action == "disable" && !actor.IsOperator && (actor.Effective & AdminAccess.ManageMessages) == 0)
            throw new AdminAccess.Invalid("Deleting their messages needs the MANAGE_MESSAGES right", 403);
        var reason = body.TryGetProperty("reason", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String && reasonProp.GetString()!.Trim().Length > 0
            ? reasonProp.GetString()!.Trim() : null;

        await using var db = await database.OpenAsync(ct);
        var actorId = ClientCompatibility.UserId(http);
        if (reason == null)
        {
            await using var name = AccountSql.Command(db, "SELECT username FROM dbo.users WHERE id = @id;", null, ("id", actorId));
            reason = $"Bulk {(action == "delete" ? "deleted" : "disabled")} from the admin dashboard by {await name.ExecuteScalarAsync(ct) ?? actorId}";
        }

        if (action == "delete")
            // Account removal in this port lives in Accounts/Lifecycle/AccountDeletionSql.cs behind the
            // per-account managed-delete route (DELETE /users/{id}/delete), which checks the caller's own
            // session and rights. It is not callable from here without a forwarding helper (see the
            // findings file); disabling is performed instead of silently leaving accounts untouched.
            return AdminAccess.BadRequest("Bulk account deletion is not available; disable the accounts or delete them one at a time through DELETE /users/{id}/delete.");

        // bulkRemoveAccounts(): unknown, self and protected-staff accounts are skipped.
        var known = new HashSet<long>();
        foreach (var id in ids)
            if (await AccountSql.Command(db, "SELECT 1 FROM dbo.users WHERE id = @id;", null, ("id", id)).ExecuteScalarAsync(ct) is not null) known.Add(id);
        var skipped = new List<object>();
        var targets = new List<long>();
        foreach (var id in ids)
        {
            if (!known.Contains(id)) { skipped.Add(new { id = AdminAccess.Id(id), reason = "unknown" }); continue; }
            if (id == actorId) { skipped.Add(new { id = AdminAccess.Id(id), reason = "self" }); continue; }
            if (!AdminAccess.CanActOn(actor, await AdminAccess.Of(db, id, ct))) { skipped.Add(new { id = AdminAccess.Id(id), reason = "operator" }); continue; }
            targets.Add(id);
        }
        var processed = new List<string>();
        long messagesDeleted = 0, sessionsEnded = 0;
        if (targets.Count > 0)
        {
            var (placeholders, parameters) = InClause("u", targets);
            // staffDisableColumns(): disabled = true and the DISABLED flag set.
            await using (var update = AccountSql.Command(db, $"UPDATE dbo.users SET disabled = 1, flags = flags | @flag WHERE id IN ({placeholders});", null, [.. parameters, ("flag", 1L << 18)]))
                await update.ExecuteNonQueryAsync(ct);
            await using (var sessions = AccountSql.Command(db, "SELECT session_id FROM dbo.sessions WHERE user_id IN (" + placeholders + ") AND is_admin_session = 0;", null, parameters))
            await using (var reader = await sessions.ExecuteReaderAsync(ct))
            {
                var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
                var ended = new List<(long, string)>();
                while (await reader.ReadAsync(ct)) ended.Add((reader.GetInt64(0), reader.GetString(1)));
                await using var delete = AccountSql.Command(db, $"DELETE FROM dbo.sessions WHERE user_id IN ({placeholders}) AND is_admin_session = 0;", null, parameters);
                sessionsEnded = await delete.ExecuteNonQueryAsync(ct);
                foreach (var (user, session) in ended) events.PublishToSession(user, session, "SB_SESSION_REMOVE", new { });
            }
            if (deleteMessages)
            {
                var (mplaceholders, mparameters) = InClause("a", targets);
                await using var messages = AccountSql.Command(db, $"DELETE FROM dbo.messages WHERE author_id IN ({mplaceholders});", null, mparameters);
                messagesDeleted = await messages.ExecuteNonQueryAsync(ct);
            }
            processed = targets.Select(AdminAccess.Id).ToList();
            foreach (var id in targets) http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(id, "USER_UPDATE", new { id = AdminAccess.Id(id) });
        }
        return Results.Json(new { processed, skipped, messages_deleted = messagesDeleted, sessions_ended = sessionsEnded });
        });

    private static (string Placeholders, (string Name, object? Value)[] Parameters) InClause(string prefix, IReadOnlyList<long> ids) =>
        (string.Join(",", ids.Select((_, i) => $"@{prefix}{i}")), ids.Select((id, i) => ($"{prefix}{i}", (object?)id)).ToArray());

    // =========================================================================
    // GET / PATCH /api/admin/users/{userId}
    // =========================================================================

    // assertCanViewUser(): the caller's level must exceed the target's staff level.
    private static async Task<AdminAccess.Access> Viewable(SqlConnection db, HttpContext http, long userId, string verb, CancellationToken ct)
    {
        var actorId = ClientCompatibility.UserId(http);
        if (!await EfAccountReads.UserExists(http, userId, ct)) throw new AdminAccess.NotFound(10013, "Unknown User");
        var actor = await AdminAccess.ActorAsync(db, actorId, ct);
        var target = await AdminAccess.Of(db, userId, ct);
        if (!AdminAccess.CanActOn(actor, target, userId == actorId))
            throw new AdminAccess.Invalid($"You can't {verb} staff at or above your own role", 403);
        return target;
    }

    private static async Task<IResult> Get(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "view", ct);
        await using var cmd = AccountSql.Command(db, "SELECT " + UserColumns + " FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id = u.id WHERE u.id = @id;", null, ("id", userId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new AdminAccess.NotFound(10013, "Unknown User");
        return Results.Json(Project(reader));
        });

    // AdminUserUpdateSchema: tag (applied to public_flags and flags), rights, flags.
    private static async Task<IResult> Patch(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var target = await Viewable(db, http, userId, "edit", ct);
        if (!body.EnumerateObject().Any()) throw new AdminAccess.Invalid("No fields to update");

        // assertCanManage(): only operators may manage other staff accounts.
        if (userId != ClientCompatibility.UserId(http) && !AdminAccess.Actor(http).IsOperator && (target.Raw & AdminAccess.StaffRights) != 0)
            throw new AdminAccess.Invalid("Only operators can manage other staff accounts", 403);

        var fields = new Dictionary<string, object?>();
        long? publicFlags = null, flags = null, rights = null;
        if (body.TryGetProperty("tag", out var tag))
        {
            if (tag.ValueKind != JsonValueKind.String || tag.GetString() is not ("none" or "verified_bot" or "ai" or "verified_ai" or "official" or "system"))
                throw new AdminAccess.Invalid("tag must be none, verified_bot, ai, verified_ai, official or system");
            var wanted = tag.GetString() switch
            {
                "verified_bot" or "verified_ai" => TagVerified, "ai" or "verified_ai" => TagAi, "official" => TagOfficial, "system" => TagSystem, _ => 0L
            };
            await using var read = AccountSql.Command(db, "SELECT public_flags, flags FROM dbo.users WHERE id = @id;", null, ("id", userId));
            await using (var reader = await read.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) throw new AdminAccess.NotFound(10013, "Unknown User");
                publicFlags = (reader.IsDBNull(0) ? 0 : reader.GetInt64(0)) & ~TagMask | wanted;
                flags = (reader.IsDBNull(1) ? 0 : reader.GetInt64(1)) & ~TagMask | wanted;
            }
            fields["public_flags"] = publicFlags.Value;
            fields["flags"] = flags.Value;
        }
        if (body.TryGetProperty("rights", out var rightsProp))
        {
            if (rightsProp.ValueKind == JsonValueKind.String && long.TryParse(rightsProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || rightsProp.ValueKind == JsonValueKind.Number && rightsProp.TryGetInt64(out parsed))
                rights = parsed;
            else throw new AdminAccess.Invalid("rights must be an integer bitfield");
            // Only an operator may grant OPERATOR or any right the caller does not hold.
            var actor = AdminAccess.Actor(http);
            if (!actor.IsOperator && (rights.Value & ~actor.Effective) != 0)
                throw new AdminAccess.Invalid("You can only grant rights you hold yourself", 403);
            fields["rights"] = rights.Value;
        }
        if (body.TryGetProperty("flags", out var flagsProp))
        {
            long parsedFlags;
            if (flagsProp.ValueKind == JsonValueKind.String && long.TryParse(flagsProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedFlags)
                || flagsProp.ValueKind == JsonValueKind.Number && flagsProp.TryGetInt64(out parsedFlags)) { }
            else throw new AdminAccess.Invalid("flags must be an integer bitfield");
            // A tag in the same request decides the tag bits of flags; otherwise they are kept as stored.
            var kept = flags ?? await StoredFlags(db, userId, ct);
            fields["flags"] = (parsedFlags & ~TagMask) | (kept & TagMask);
        }
        if (fields.Count == 0) throw new AdminAccess.Invalid("No fields to update");
        var setters = string.Join(", ", fields.Keys.Select(k => $"[{k}] = @{k}"));
        await using (var update = AccountSql.Command(db, $"UPDATE dbo.users SET {setters} WHERE id = @id;", null, [.. fields.Select(p => (p.Key, p.Value)), ("id", userId)]))
            await update.ExecuteNonQueryAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(userId, "USER_UPDATE", new { id = AdminAccess.Id(userId) });
        return await Get(userId, http, database, ct);
        });

    private static async Task<long> StoredFlags(SqlConnection db, long userId, CancellationToken ct) =>
        await AccountSql.Command(db, "SELECT flags FROM dbo.users WHERE id = @id;", null, ("id", userId)).ExecuteScalarAsync(ct) is long value ? value : 0;

    // =========================================================================
    // GET /api/admin/users/{userId}/mfa
    // =========================================================================

    private static async Task<IResult> Mfa(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "view", ct);
        // mfa_enabled, totp, security_keys, backup_codes (not expired, not consumed).
        bool enabled, totp; long keys, codes;
        await using (var cmd = AccountSql.Command(db, """
            SELECT u.mfa_enabled, CASE WHEN u.totp_secret IS NULL OR u.totp_secret = '' THEN 0 ELSE 1 END,
                (SELECT COUNT_BIG(*) FROM dbo.security_keys k WHERE k.user_id = u.id),
                (SELECT COUNT_BIG(*) FROM dbo.backup_codes b WHERE b.user_id = u.id AND b.expired = 0 AND b.consumed = 0)
            FROM dbo.users u WHERE u.id = @id;
            """, null, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new AdminAccess.NotFound(10013, "Unknown User");
            enabled = reader.GetBoolean(0); totp = reader.GetBoolean(1); keys = reader.GetInt64(2); codes = reader.GetInt64(3);
        }
        return Results.Json(new { mfa_enabled = enabled, totp, security_keys = keys, backup_codes = codes });
        });

    // =========================================================================
    // GET / PATCH /api/admin/users/{userId}/settings
    // =========================================================================

    // The same fixed column set Accounts/UserSettings.cs reads and writes, so an admin edit
    // lands in the same place the user's own client stores its preferences.
    private const string SettingColumns = "afk_timeout,allow_accessibility_detection,animate_emoji,animate_stickers,contact_sync_enabled,convert_emoticons,custom_status,default_guilds_restricted,detect_platform_accounts,developer_mode,disable_games_tab,enable_tts_command,explicit_content_filter,friend_discovery_flags,friend_source_flags,gateway_connected,gif_auto_play,guild_folders,guild_positions,inline_attachment_media,inline_embed_media,locale,message_display_compact,native_phone_integration_enabled,render_embeds,render_reactions,restricted_guilds,show_current_game,status,stream_notifications_enabled,theme,timezone_offset,view_nsfw_guilds";
    private static readonly string[] SettingJson = ["custom_status", "friend_source_flags", "guild_folders", "guild_positions", "restricted_guilds"];

    private static async Task<IResult> GetSettings(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "view", ct);
        await using (var bot = AccountSql.Command(db, "SELECT bot FROM dbo.users WHERE id = @id;", null, ("id", userId)))
            if (await bot.ExecuteScalarAsync(ct) is true) throw new AdminAccess.Invalid("Bot accounts do not have client preferences");
        var settings = await ReadSettings(db, userId, ct);
        return Results.Json(settings);
        });

    private static async Task<Dictionary<string, object?>> ReadSettings(SqlConnection db, long userId, CancellationToken ct)
    {
        var columns = string.Join(",", SettingColumns.Split(',').Select(c => "s.[" + c + "]"));
        await using var cmd = AccountSql.Command(db, $"SELECT {columns} FROM dbo.users u JOIN dbo.user_settings s ON s.[index] = u.settings_index WHERE u.id = @id;", null, ("id", userId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var values = new Dictionary<string, object?>();
        if (!await reader.ReadAsync(ct)) return values;
        var row = AccountSql.Row(reader, SettingJson);
        foreach (var (key, value) in row) values[key] = value;
        return values;
    }

    private static async Task<IResult> PatchSettings(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "edit", ct);
        await using (var bot = AccountSql.Command(db, "SELECT bot FROM dbo.users WHERE id = @id;", null, ("id", userId)))
            if (await bot.ExecuteScalarAsync(ct) is true) throw new AdminAccess.Invalid("Bot accounts do not have client preferences");

        var fields = new Dictionary<string, object?>();
        foreach (var property in body.EnumerateObject())
        {
            if (!SettingColumns.Split(',').Contains(property.Name))
            {
                if (property.Name == "protocol") continue; // UserSettingsUpdateSchema's proto section is not stored here
                throw new AdminAccess.Invalid($"Unknown user setting: {property.Name}");
            }
            var value = property.Value;
            object? stored;
            if (SettingJson.Contains(property.Name))
            {
                if (value.ValueKind == JsonValueKind.Null) stored = null;
                else if (value.ValueKind == (property.Name == "custom_status" || property.Name == "friend_source_flags" ? JsonValueKind.Object : JsonValueKind.Array) && value.GetRawText().Length <= 131072) stored = value.GetRawText();
                else throw new AdminAccess.Invalid($"Invalid setting value: {property.Name}");
            }
            else if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) stored = value.GetBoolean();
            else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) stored = number;
            else if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 32 } text)
            {
                // The same value sets Accounts/UserSettings.cs accepts: theme is one of four names.
                if (property.Name == "theme" && text is not ("light" or "dark" or "darker" or "midnight"))
                    throw new AdminAccess.Invalid($"Invalid setting value: {property.Name}");
                stored = text;
            }
            else throw new AdminAccess.Invalid($"Invalid setting value: {property.Name}");
            fields[property.Name] = stored;
        }
        if (fields.Count > 0)
        {
            // The same upsert Accounts/UserSettings.cs performs: link a settings row to the user if none is.
            await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
            await using (var lookup = AccountSql.Command(db, "SELECT settings_index FROM dbo.users WITH (UPDLOCK, HOLDLOCK) WHERE id = @id AND bot = 0;", tx, ("id", userId)))
            {
                var existing = await lookup.ExecuteScalarAsync(ct);
                int index;
                if (existing is int n) index = n;
                else
                {
                    // First edit for this account: create the row with the same defaults
                    // Accounts/UserSettings.cs's SettingsDefaults uses, then link it.
                    var defaults = new Dictionary<string, object?>
                    {
                        ["afk_timeout"] = 3600, ["allow_accessibility_detection"] = true, ["animate_emoji"] = true, ["animate_stickers"] = 0,
                        ["contact_sync_enabled"] = false, ["convert_emoticons"] = false, ["custom_status"] = null, ["default_guilds_restricted"] = false,
                        ["detect_platform_accounts"] = false, ["developer_mode"] = true, ["disable_games_tab"] = true, ["enable_tts_command"] = false,
                        ["explicit_content_filter"] = 0, ["friend_discovery_flags"] = 0, ["friend_source_flags"] = "{\"all\":true}", ["gateway_connected"] = false,
                        ["gif_auto_play"] = false, ["guild_folders"] = "[]", ["guild_positions"] = "[]", ["inline_attachment_media"] = true,
                        ["inline_embed_media"] = true, ["locale"] = "en-US", ["message_display_compact"] = false, ["native_phone_integration_enabled"] = true,
                        ["render_embeds"] = true, ["render_reactions"] = true, ["restricted_guilds"] = "[]", ["show_current_game"] = true,
                        ["status"] = "online", ["stream_notifications_enabled"] = false, ["theme"] = "dark", ["timezone_offset"] = 0, ["view_nsfw_guilds"] = true
                    };
                    var columns = string.Join(',', defaults.Keys.Select(c => $"[{c}]"));
                    var names = string.Join(',', defaults.Keys.Select(c => $"@{c}"));
                    await using var create = AccountSql.Command(db, $"INSERT INTO dbo.user_settings ({columns}) OUTPUT inserted.[index] VALUES ({names});", tx, defaults.Select(p => (p.Key, p.Value)).ToArray());
                    index = Convert.ToInt32(await create.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
                    await using var link = AccountSql.Command(db, "UPDATE dbo.users SET settings_index = @s WHERE id = @id;", tx, ("s", index), ("id", userId));
                    await link.ExecuteNonQueryAsync(ct);
                }
                var setters = string.Join(',', fields.Keys.Select(k => $"[{k}] = @{k}"));
                await using (var update = AccountSql.Command(db, $"UPDATE dbo.user_settings SET {setters} WHERE [index] = @s;", tx, [.. fields.Select(p => (p.Key, p.Value)), ("s", index)]))
                    await update.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        return Results.Json(await ReadSettings(db, userId, ct));
        });

    // =========================================================================
    // GET /api/admin/users/{userId}/staff-roles
    // =========================================================================

    private static async Task<IResult> StaffRoles(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "view", ct);
        // describe(): rolesOf(), highest position first.
        var roles = new List<object>();
        await using var cmd = AccountSql.Command(db, """
            SELECT r.id, r.name, r.color, r.position, r.show_badge FROM dbo.staff_role_members m
            JOIN dbo.staff_roles r ON r.id = m.role_id WHERE m.user_id = @id ORDER BY r.position DESC, r.id;
            """, null, ("id", userId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            roles.Add(new
            {
                id = AdminAccess.Id(reader.GetInt64(0)), name = reader.GetString(1), color = reader.IsDBNull(2) ? null : (int?)reader.GetInt32(2),
                position = reader.GetInt32(3), show_badge = reader.GetBoolean(4)
            });
        return Results.Json(new { roles });
        });

    // =========================================================================
    // DELETE /api/admin/users/{userId}/instance-bans/{banId}
    // =========================================================================

    private static async Task<IResult> LiftInstanceBan(long userId, long banId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        // The ban must exist on this account; its spread rows (origin_instance_ban_id) go with it.
        await using var tx = (Microsoft.Data.SqlClient.SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var found = AccountSql.Command(db, "SELECT 1 FROM dbo.instance_bans WITH (UPDLOCK, HOLDLOCK) WHERE id = @id AND user_id = @user;", tx, ("id", banId), ("user", userId)))
            if (await found.ExecuteScalarAsync(ct) is null) throw new AdminAccess.NotFound(0, "Unknown instance ban");
        await using (var spread = AccountSql.Command(db, "DELETE FROM dbo.instance_bans WHERE origin_instance_ban_id = @id AND is_from_other_instance_ban = 1;", tx, ("id", banId)))
            await spread.ExecuteNonQueryAsync(ct);
        await using (var delete = AccountSql.Command(db, "DELETE FROM dbo.instance_bans WHERE id = @id;", tx, ("id", banId)))
            await delete.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
        });
}
