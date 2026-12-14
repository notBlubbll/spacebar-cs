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
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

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
        // users/#user_id/index.ts gates the route on VIEW_USERS and checks per-field rights in the handler.
        user.MapPatch("/", Patch).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        user.MapGet("/mfa", Mfa).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        user.MapGet("/settings", GetSettings).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        user.MapPatch("/settings", PatchSettings).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageUsers));
        user.MapGet("/staff-roles", StaffRoles).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewUsers));
        user.MapDelete("/instance-bans/{banId:long}", LiftInstanceBan).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ModerateUsers));
    }

    // ADMIN_USER_COLUMNS + the derived `tag` (userTag()). global_name is JSON_VALUE(data, '$.global_name').
    private sealed class DirectoryUser
    {
        public long Id { get; set; }
        public string Username { get; set; } = "";
        public string Discriminator { get; set; } = "";
        public string? GlobalName { get; set; }
        public string? Avatar { get; set; }
        public string? Email { get; set; }
        public DateTime CreatedAt { get; set; }
        public bool Disabled { get; set; }
        public bool Deleted { get; set; }
        public bool Verified { get; set; }
        public int PremiumType { get; set; }
        public long Rights { get; set; }
        public bool Bot { get; set; }
        public long Flags { get; set; }
        public long PublicFlags { get; set; }
        public string? BadgeIds { get; set; }
        public int? AccountStanding { get; set; }
        public DateTime? SuspendedUntil { get; set; }
        public string? JoinStatus { get; set; }
        public string? JoinReason { get; set; }
        public bool HidePremiumBadge { get; set; }
        public string Bio { get; set; } = "";
        public string? Banner { get; set; }
        public int? AccentColor { get; set; }
        public string? ThemeColors { get; set; }
        public string? Pronouns { get; set; }
        public DateTime? PremiumSince { get; set; }
        public long? AvatarDecorationId { get; set; }
        public string? AvatarDecorationData { get; set; }
        public string? Collectibles { get; set; }
        public string? ProfileCollectibles { get; set; }
        public string? RegistrationIp { get; set; }
    }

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
    private static object Project(DirectoryUser row)
    {
        var created = DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc);
        DateTime? suspended = row.SuspendedUntil is { } until ? DateTime.SpecifyKind(until, DateTimeKind.Utc) : null;
        return new Dictionary<string, object?>
        {
            ["id"] = AdminAccess.Id(row.Id), ["username"] = row.Username, ["discriminator"] = row.Discriminator, ["global_name"] = row.GlobalName,
            ["avatar"] = row.Avatar, ["email"] = row.Email, ["created_at"] = created, ["disabled"] = row.Disabled, ["deleted"] = row.Deleted,
            ["verified"] = row.Verified, ["premium_type"] = row.PremiumType, ["rights"] = row.Rights.ToString(CultureInfo.InvariantCulture), ["bot"] = row.Bot,
            ["flags"] = row.Flags.ToString(CultureInfo.InvariantCulture), ["public_flags"] = row.PublicFlags.ToString(CultureInfo.InvariantCulture),
            ["badge_ids"] = row.BadgeIds is null ? null : JsonSerializer.Deserialize<JsonElement>(row.BadgeIds),
            ["hide_premium_badge"] = row.HidePremiumBadge, ["account_standing"] = row.AccountStanding, ["suspended_until"] = suspended, ["join_status"] = row.JoinStatus,
            ["join_reason"] = row.JoinReason, ["tag"] = Tag(row.PublicFlags)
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

    private sealed record UserQuery(string Q, string Filter, string? Ip, string IpText, string Sort, (string Column, bool Descending)[] Order);

    private static UserQuery ReadQuery(HttpContext http)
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

        // addressQuery() is hashIp of the supplied address or of an already-stored iph1_ hash.
        // registration_ip and sessions.last_seen_ip persist that hash (Database/0032_ip_identity.sql).
        string? ip = null;
        if (ipText.Length > 0)
        {
            ip = IpIdentity.Hash(http.RequestServices.GetRequiredService<IConfiguration>(), ipText);
            if (ip is null) throw new AdminAccess.Invalid("ip must be a full IPv4 or IPv6 address or an address hash");
        }
        return new UserQuery(q, filter!, ip, ipText, sort!, order);
    }

    private static string Handle(string q) => q.StartsWith('@') && q.Length > 1 ? q[1..] : q;

    // The ip+q and handle forms previously appended the ESCAPE clause to the bound pattern as well as
    // writing it in the SQL. EF.Functions.Like's escape argument is the clause; the pattern keeps that suffix.
    private static string BoundPattern(string text, bool includeClause) => AdminAccess.LikePattern(text) + (includeClause ? " ESCAPE '\\'" : "");

    private static IQueryable<DirectoryUser> Matching(SpacebarDbContext ctx, UserQuery spec)
    {
        var joined =
            from u in ctx.Users.AsNoTracking()
            join s in ctx.AutomodUserStates.AsNoTracking() on u.Id equals s.UserId into states
            from s in states.DefaultIfEmpty()
            select new { u, s };
        var q = spec.Q;
        if (spec.Ip is string ip)
        {
            joined = joined.Where(x => x.u.RegistrationIp == ip || ctx.Sessions.Any(session => session.UserId == x.u.Id && session.LastSeenIp == ip));
            if (spec.IpText.Length > 0 && q.Length > 0)
            {
                var pattern = BoundPattern(Handle(q), includeClause: true);
                joined = joined.Where(x => EF.Functions.Like(x.u.Username, pattern, "\\") || EF.Functions.Like(EF.Functions.JsonValue(x.u.Data, "$.global_name"), pattern, "\\"));
            }
        }
        else if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^\d{15,20}$"))
        {
            if (!long.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var exact)) throw new AdminAccess.Invalid("The user id is outside the supported range");
            joined = joined.Where(x => x.u.Id == exact);
        }
        else
        {
            var handle = System.Text.RegularExpressions.Regex.Match(q, @"^@?(.+?)#(\d{1,4})$");
            if (handle.Success)
            {
                var pattern = BoundPattern(Handle(handle.Groups[1].Value), includeClause: true);
                var discriminator = handle.Groups[2].Value;
                joined = joined.Where(x => EF.Functions.Like(x.u.Username, pattern, "\\") && x.u.Discriminator == discriminator);
            }
            else if (q.Length > 0)
            {
                var text = q.StartsWith('@') && q.Length > 1 ? q[1..] : q;
                var pattern = BoundPattern(text, includeClause: false);
                joined = joined.Where(x => EF.Functions.Like(x.u.Username, pattern, "\\") || EF.Functions.Like(EF.Functions.JsonValue(x.u.Data, "$.global_name"), pattern, "\\") || EF.Functions.Like(x.u.Email, pattern, "\\"));
            }
        }
        joined = spec.Filter switch
        {
            "disabled" => joined.Where(x => x.u.Disabled),
            "suspended" => joined.Where(x => x.s.SuspendedUntil > SqlClock.SysUtcDateTime()),
            "pending" => joined.Where(x => x.s.JoinStatus == "pending"),
            "with_reason" => joined.Where(x => x.s.JoinReason != null),
            "bots" => joined.Where(x => x.u.Bot),
            "verified" => joined.Where(x => x.u.Verified),
            "unverified" => joined.Where(x => !x.u.Verified),
            _ => joined,
        };
        return joined.Select(x => new DirectoryUser
        {
            Id = x.u.Id, Username = x.u.Username, Discriminator = x.u.Discriminator, GlobalName = EF.Functions.JsonValue(x.u.Data, "$.global_name"),
            Avatar = x.u.Avatar, Email = x.u.Email, CreatedAt = x.u.CreatedAt, Disabled = x.u.Disabled, Deleted = x.u.Deleted, Verified = x.u.Verified,
            PremiumType = x.u.PremiumType, Rights = x.u.Rights, Bot = x.u.Bot, Flags = x.u.Flags, PublicFlags = x.u.PublicFlags, BadgeIds = x.u.BadgeIds,
            AccountStanding = x.u.AccountStanding, SuspendedUntil = x.s.SuspendedUntil, JoinStatus = x.s.JoinStatus, JoinReason = x.s.JoinReason,
            HidePremiumBadge = x.u.HidePremiumBadge, Bio = x.u.Bio, Banner = x.u.Banner, AccentColor = x.u.AccentColor, ThemeColors = x.u.ThemeColors,
            Pronouns = x.u.Pronouns, PremiumSince = x.u.PremiumSince, AvatarDecorationId = x.u.AvatarDecorationId, AvatarDecorationData = x.u.AvatarDecorationData,
            Collectibles = x.u.Collectibles, ProfileCollectibles = x.u.ProfileCollectibles, RegistrationIp = x.u.RegistrationIp,
        });
    }

    private static IQueryable<DirectoryUser> Ordered(IQueryable<DirectoryUser> query, string sort) => sort switch
    {
        "oldest" => query.OrderBy(u => u.CreatedAt).ThenBy(u => u.Id),
        "name" => query.OrderBy(u => u.Username).ThenBy(u => u.Id),
        _ => query.OrderByDescending(u => u.CreatedAt).ThenByDescending(u => u.Id),
    };

    private static IQueryable<DirectoryUser> Keyset(IQueryable<DirectoryUser> query, UserQuery spec, List<object> after)
    {
        if (spec.Order[0].Column == "u.created_at")
        {
            var created = DateTime.SpecifyKind(DateTime.ParseExact((string)after[0], "yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), DateTimeKind.Utc);
            var id = Convert.ToInt64(after[1], CultureInfo.InvariantCulture);
            return spec.Order[0].Descending
                ? query.Where(u => u.CreatedAt < created || (u.CreatedAt == created && u.Id < id))
                : query.Where(u => u.CreatedAt > created || (u.CreatedAt == created && u.Id > id));
        }
        // The previous binder converted a username cursor with Convert.ToInt64, which rejects a normal name.
        var name = Convert.ToInt64(after[0], CultureInfo.InvariantCulture);
        var second = Convert.ToInt64(after[1], CultureInfo.InvariantCulture);
        return name == name ? query.Where(u => u.Id > second) : query;
    }

    // =========================================================================
    // GET /api/admin/users
    // =========================================================================

    private static async Task<IResult> Search(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var limit = (int)Math.Clamp(AdminAccess.PaginationQuery(http.Request.Query["limit"], "limit", 50), 1, 100);
        var spec = ReadQuery(http);
        var after = AdminAccess.DecodeCursor(http.Request.Query["after"], spec.Order.Length);
        var offset = after == null ? AdminAccess.ListOffset(http.Request.Query["offset"]) : 0;
        await using var db = await database.OpenAsync(ct);
        var (rows, total) = await EfAdminReads.Read(db, null, async ctx =>
        {
            var filtered = Matching(ctx, spec);
            var count = await filtered.LongCountAsync(ct);
            var page = after == null ? filtered : Keyset(filtered, spec, after);
            var taken = await Ordered(page, spec.Sort).Skip(offset).Take(limit + 1).ToListAsync(ct);
            return (taken, count);
        });
        var users = rows.Select(row => (Dictionary<string, object?>)Project(row)).ToList();
        var more = users.Count > limit;
        var page = more ? users.Take(limit).ToList() : users;
        string? next = more && page.Count > 0 ? AdminAccess.EncodeCursor(CursorKey(page[^1], spec.Order)) : null;
        return Results.Json(new { total, next, users = page });
        });

    private static object[] CursorKey(Dictionary<string, object?> user, (string Column, bool Descending)[] order) =>
        order.Select(c => c.Column == "u.created_at"
            ? (object)((DateTime)user["created_at"]!).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture)
            : user[c.Column[2..]]!).ToArray();

    // =========================================================================
    // GET /api/admin/users/bulk  (ids) and POST /api/admin/users/bulk
    // =========================================================================

    private const int BulkSelectionLimit = 5000, BulkAccountLimit = 500;

    private static async Task<IResult> BulkIds(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var spec = ReadQuery(http);
        await using var db = await database.OpenAsync(ct);
        // Take(BULK_SELECTION_LIMIT).getManyAndCount(): the count is of every match, the ids are the first 5000.
        var (ids, total) = await EfAdminReads.Read(db, null, async ctx =>
        {
            var filtered = Matching(ctx, spec);
            var taken = await filtered.OrderByDescending(u => u.CreatedAt).Take(BulkSelectionLimit).Select(u => u.Id).ToListAsync(ct);
            var count = await filtered.LongCountAsync(ct);
            return (taken.Select(AdminAccess.Id).ToList(), count);
        });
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
            var name = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == actorId).Select(u => u.Username).FirstOrDefaultAsync(ct));
            reason = $"Bulk {(action == "delete" ? "deleted" : "disabled")} from the admin dashboard by {name ?? actorId.ToString(CultureInfo.InvariantCulture)}";
        }

        // bulkRemoveAccounts(): unknown, self and protected-staff accounts are skipped.
        var known = (await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => u.Id).ToListAsync(ct))).ToHashSet();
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
        if (action == "delete")
        {
            // removeAccount(): the same per-account deletion the managed route uses, so its events,
            // E2EE revocation and instance-ban option are identical. The summary is upstream's.
            var deletionBody = JsonSerializer.SerializeToElement(new { reason, persistInstanceBan = ban });
            var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
            foreach (var id in targets)
            {
                var messageCount = await EfAdminReads.Read(db, null, ctx => ctx.Messages.AsNoTracking().LongCountAsync(m => m.AuthorId == id, ct));
                var sessionCount = await EfAdminReads.Read(db, null, ctx => ctx.Sessions.AsNoTracking().LongCountAsync(s => s.UserId == id, ct));
                var result = await AccountEndpoints.AdminDeleteAccount(id, deletionBody, http, database, snowflakes, ct);
                if (result is IStatusCodeHttpResult { StatusCode: 204 })
                {
                    messagesDeleted += messageCount;
                    sessionsEnded += sessionCount;
                    processed.Add(AdminAccess.Id(id));
                }
                else skipped.Add(new { id = AdminAccess.Id(id), reason = "failed" });
            }
            return Results.Json(new { processed, skipped, messages_deleted = messagesDeleted, sessions_ended = sessionsEnded });
        }
        if (targets.Count > 0)
        {
            const long disabledFlag = 1L << 18;
            // staffDisableColumns(): disabled = true and the DISABLED flag set.
            await EfAdminReads.Write(db, null, ctx => ctx.Users.Where(u => targets.Contains(u.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true).SetProperty(u => u.Flags, u => u.Flags | disabledFlag), ct));
            var ended = await EfAdminReads.Read(db, null, ctx => ctx.Sessions.AsNoTracking()
                .Where(s => targets.Contains(s.UserId) && !s.IsAdminSession)
                .Select(s => new { s.UserId, s.SessionId }).ToListAsync(ct));
            sessionsEnded = await EfAdminReads.Write(db, null, ctx => ctx.Sessions.Where(s => targets.Contains(s.UserId) && !s.IsAdminSession).ExecuteDeleteAsync(ct));
            var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
            foreach (var row in ended) events.PublishToSession(row.UserId, row.SessionId, "SB_SESSION_REMOVE", new { });
            if (deleteMessages)
                messagesDeleted = await EfAdminReads.Write(db, null, ctx => ctx.Messages.Where(m => m.AuthorId != null && targets.Contains(m.AuthorId.Value)).ExecuteDeleteAsync(ct));
            processed = targets.Select(AdminAccess.Id).ToList();
            foreach (var id in targets) http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(id, "USER_UPDATE", new { id = AdminAccess.Id(id) });
        }
        return Results.Json(new { processed, skipped, messages_deleted = messagesDeleted, sessions_ended = sessionsEnded });
        });

    private static async Task<AdminAccess.Access> Viewable(SqlConnection db, HttpContext http, long userId, string verb, CancellationToken ct)
    {
        var actorId = ClientCompatibility.UserId(http);
        if (!await EfAccountReads.UserExists(http, userId, ct)) throw new AdminAccess.NotFound(10013, "Unknown User");
        var actor = await AdminAccess.ActorAsync(db, actorId, ct);
        var target = await AdminAccess.Of(db, userId, ct);
        if (!AdminAccess.CanActOn(actor, target, userId == actorId))
            throw new AdminAccess.Denied($"You can't {verb} staff at or above your own role");
        return target;
    }

    private static async Task<IResult> Get(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "view", ct);
        var row = await EfAdminReads.Read(db, null, ctx =>
            (from u in ctx.Users.AsNoTracking()
             join s in ctx.AutomodUserStates.AsNoTracking() on u.Id equals s.UserId into states
             from s in states.DefaultIfEmpty()
             where u.Id == userId
             select new DirectoryUser
             {
                 Id = u.Id, Username = u.Username, Discriminator = u.Discriminator, GlobalName = EF.Functions.JsonValue(u.Data, "$.global_name"),
                 Avatar = u.Avatar, Email = u.Email, CreatedAt = u.CreatedAt, Disabled = u.Disabled, Deleted = u.Deleted, Verified = u.Verified,
                 PremiumType = u.PremiumType, Rights = u.Rights, Bot = u.Bot, Flags = u.Flags, PublicFlags = u.PublicFlags, BadgeIds = u.BadgeIds,
                 AccountStanding = u.AccountStanding, SuspendedUntil = s.SuspendedUntil, JoinStatus = s.JoinStatus, JoinReason = s.JoinReason,
                 HidePremiumBadge = u.HidePremiumBadge, Bio = u.Bio, Banner = u.Banner, AccentColor = u.AccentColor, ThemeColors = u.ThemeColors,
                 Pronouns = u.Pronouns, PremiumSince = u.PremiumSince, AvatarDecorationId = u.AvatarDecorationId, AvatarDecorationData = u.AvatarDecorationData,
                 Collectibles = u.Collectibles, ProfileCollectibles = u.ProfileCollectibles, RegistrationIp = u.RegistrationIp,
             }).FirstOrDefaultAsync(ct));
        if (row is null) throw new AdminAccess.NotFound(10013, "Unknown User");

        // #user_id/index.ts: the admin projection plus the profile fields, the account's servers,
        // session count and addresses, and its instance bans.
        var detail = (Dictionary<string, object?>)Project(row);
        detail["bio"] = row.Bio;
        detail["premium_since"] = Utc(row.PremiumSince);
        detail["pronouns"] = row.Pronouns ?? "";
        detail["banner"] = row.Banner;
        detail["accent_color"] = row.AccentColor;
        detail["theme_colors"] = JsonValue(row.ThemeColors);
        detail["avatar_decoration_sku_id"] = Sku(JsonValue(row.AvatarDecorationData)) ?? row.AvatarDecorationId;
        detail["nameplate_sku_id"] = Sku(JsonValue(row.Collectibles), "nameplate");
        detail["collectibles_sku_ids"] = Skus(JsonValue(row.ProfileCollectibles));
        detail["profile_collectibles"] = JsonValue(row.ProfileCollectibles);
        detail["registration_ip"] = IpIdentity.IsHash(row.RegistrationIp) ? row.RegistrationIp : null;
        detail["registration_ip_fingerprint"] = IpIdentity.Fingerprint(row.RegistrationIp);

        var memberships = await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking()
            .Where(m => m.Id == userId).Select(m => new { m.GuildId, m.JoinedAt }).ToListAsync(ct));
        var guildIds = memberships.Select(m => m.GuildId).ToList();
        var guilds = await EfAdminReads.Read(db, null, ctx => ctx.Guilds.AsNoTracking()
            .Where(g => guildIds.Contains(g.Id)).Select(g => new { g.Id, g.Name, g.Icon, g.OwnerId }).ToListAsync(ct));
        var sessions = await EfAdminReads.Read(db, null, ctx => ctx.Sessions.AsNoTracking()
            .Where(s => s.UserId == userId).Select(s => new { s.SessionId, s.LastSeenIp, s.LastSeen, s.CreatedAt }).ToListAsync(ct));
        var bans = await EfAdminReads.Read(db, null, ctx => ctx.InstanceBans.AsNoTracking()
            .Where(b => b.UserId == userId).Select(b => new { b.Id, b.Reason, b.CreatedAt, b.IsFromOtherInstanceBan, b.IpAddress }).ToListAsync(ct));

        detail["guilds"] = guilds.Select(g => (object)new { id = AdminAccess.Id(g.Id), name = g.Name, icon = g.Icon, owner = g.OwnerId == userId }).ToList();
        detail["session_count"] = sessions.Count;
        detail["instance_bans"] = bans.Select(b => (object)new
        {
            id = AdminAccess.Id(b.Id), reason = b.Reason, created_at = Utc(b.CreatedAt), spread = b.IsFromOtherInstanceBan,
            ip = b.IpAddress, fingerprint = IpIdentity.Fingerprint(b.IpAddress),
        }).ToList();

        var seen = new Dictionary<string, (string Ip, string? Fingerprint, int Sessions, DateTime? LastSeen, bool Registration)>(StringComparer.Ordinal);
        void Note(string? ip, DateTime? at, bool registration)
        {
            if (!IpIdentity.IsHash(ip)) return;
            var entry = seen.TryGetValue(ip!, out var found) ? found : (ip!, IpIdentity.Fingerprint(ip), 0, null, false);
            if (registration) entry.Registration = true;
            else entry.Sessions++;
            if (at is { } stamp && (entry.LastSeen is null || stamp > entry.LastSeen)) entry.LastSeen = stamp;
            seen[ip!] = entry;
        }
        Note(detail["registration_ip"] as string, Utc(row.CreatedAt), true);
        foreach (var session in sessions) Note(session.LastSeenIp, Utc(session.LastSeen ?? session.CreatedAt), false);
        var accountsByIp = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var ip in seen.Keys)
            // listIps(): an account counts when it registered from the address or signed in from it.
            accountsByIp[ip] = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking()
                .CountAsync(u => u.RegistrationIp == ip || ctx.Sessions.Any(s => s.UserId == u.Id && s.LastSeenIp == ip), ct));
        detail["ips"] = seen.Values
            .OrderByDescending(entry => entry.LastSeen ?? DateTime.MinValue)
            .Select(entry => (object)new
            {
                ip = entry.Ip, fingerprint = entry.Fingerprint, sessions = entry.Sessions,
                last_seen = entry.LastSeen, registration = entry.Registration,
                accounts = accountsByIp.GetValueOrDefault(entry.Ip, 1),
                ban_id = bans.Where(b => b.IpAddress == entry.Ip).Select(b => (string?)AdminAccess.Id(b.Id)).FirstOrDefault(),
            }).ToList();

        return Results.Json(detail);
        });

    private static DateTime? Utc(DateTime? value) => value is { } stamp ? DateTime.SpecifyKind(stamp, DateTimeKind.Utc) : null;
    private static DateTime? Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static JsonElement? JsonValue(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        try { using var document = JsonDocument.Parse(text); return document.RootElement.Clone(); }
        catch (JsonException) { return null; }
    }

    private static object? Sku(JsonElement? value, string? objectName = null)
    {
        if (value is not { ValueKind: JsonValueKind.Object } element) return null;
        if (objectName is not null && (!element.TryGetProperty(objectName, out element) || element.ValueKind != JsonValueKind.Object)) return null;
        return element.TryGetProperty("sku_id", out var sku) && sku.ValueKind == JsonValueKind.String ? sku.GetString() : null;
    }

    private static List<string?> Skus(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Array } array
            ? array.EnumerateArray().Select(item => Sku(item) as string).ToList()
            : [];

    // AdminUserUpdateSchema: tag (applied to public_flags and flags), rights, flags, and the
    // profile/moderation fields below (bio, pronouns, accent_color, theme_colors, global_name,
    // premium_type, hide_premium_badge, badge_ids, username, account_standing, disabled,
    // verified, suspended_until, join_status).
    private static async Task<IResult> Patch(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var target = await Viewable(db, http, userId, "edit", ct);
        if (!body.EnumerateObject().Any()) throw new AdminAccess.Invalid("No fields to update");

        var actor = AdminAccess.Actor(http);
        // ADMIN_USER_FIELD_RIGHTS: the route only needs VIEW_USERS; each field then needs its own right.
        var missing = body.EnumerateObject().Select(property => FieldRight(property.Name)).Distinct()
            .Where(right => !actor.IsOperator && (actor.Effective & right) == 0).ToList();
        if (missing.Count > 0) throw new AdminAccess.Denied($"You are missing the following rights {string.Join(", ", missing.Select(RightName))}");

        // assertCanManage(): only operators may manage other staff accounts.
        if (userId != ClientCompatibility.UserId(http) && !actor.IsOperator && (target.Raw & AdminAccess.StaffRights) != 0)
            throw new AdminAccess.Invalid("Only operators can manage other staff accounts", 403);

        var fields = new Dictionary<string, object?>();
        long? publicFlags = null, flags = null, rights = null;
        bool rightsChanged = false, badgeTouched = false;
        long newRights = 0;
        bool hadAdminAccess = false;
        if (body.TryGetProperty("tag", out var tag))
        {
            if (tag.ValueKind != JsonValueKind.String || tag.GetString() is not ("none" or "verified_bot" or "ai" or "verified_ai" or "official" or "system"))
                throw new AdminAccess.Invalid("tag must be none, verified_bot, ai, verified_ai, official or system");
            var wanted = tag.GetString() switch
            {
                "verified_bot" or "verified_ai" => TagVerified, "ai" or "verified_ai" => TagAi, "official" => TagOfficial, "system" => TagSystem, _ => 0L
            };
            var stored = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.PublicFlags, u.Flags }).FirstOrDefaultAsync(ct))
                ?? throw new AdminAccess.NotFound(10013, "Unknown User");
            // Only operators can give or remove the official and system tags.
            var wantedTag = tag.GetString()!;
            var storedTag = Tag(stored.PublicFlags);
            if (!actor.IsOperator && (wantedTag is "official" or "system" || storedTag is "official" or "system"))
                throw new AdminAccess.Denied("Only operators can give or remove the official and system tags");
            publicFlags = stored.PublicFlags & ~TagMask | wanted;
            flags = stored.Flags & ~TagMask | wanted;
            fields["public_flags"] = publicFlags.Value;
            fields["flags"] = flags.Value;
        }
        if (body.TryGetProperty("rights", out var rightsProp))
        {
            if (rightsProp.ValueKind == JsonValueKind.String && long.TryParse(rightsProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                || rightsProp.ValueKind == JsonValueKind.Number && rightsProp.TryGetInt64(out parsed))
                rights = parsed;
            else throw new AdminAccess.Invalid("rights must be an integer bitfield");
            // Rights.ts: only an operator may change rights, and nobody may remove their own OPERATOR.
            if (!actor.IsOperator)
                throw new AdminAccess.Denied("Only operators can change rights");
            if (userId == ClientCompatibility.UserId(http) && (rights.Value & AdminAccess.Operator) == 0)
                throw new AdminAccess.Invalid("You can't remove OPERATOR from yourself");
            if (!actor.IsOperator && (rights.Value & ~actor.Effective) != 0)
                throw new AdminAccess.Invalid("You can only grant rights you hold yourself", 403);
            fields["rights"] = rights.Value;
            rightsChanged = true;
            newRights = rights.Value;
            hadAdminAccess = (target.Raw & AdminAccess.AdminPanel) != 0;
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
        var actorId = ClientCompatibility.UserId(http);

        // The profile / moderation fields AdminUserUpdateSchema accepts and this port stores.
        if (body.TryGetProperty("disabled", out var disabledProp))
        {
            if (disabledProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminAccess.Invalid("disabled must be a boolean");
            var disabled = disabledProp.GetBoolean();
            if (disabled && userId == actorId) throw new AdminAccess.Invalid("You can't disable your own account");
            fields["disabled"] = disabled;
            const long disabledFlag = 1L << 18;
            var current = fields.TryGetValue("flags", out var written) ? (long)written! : await StoredFlags(db, userId, ct);
            fields["flags"] = disabled ? current | disabledFlag : current & ~disabledFlag;
        }
        if (body.TryGetProperty("verified", out var verifiedProp))
        {
            if (verifiedProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminAccess.Invalid("verified must be a boolean");
            fields["verified"] = verifiedProp.GetBoolean();
        }
        if (body.TryGetProperty("premium_type", out var premiumProp))
        {
            if (premiumProp.ValueKind != JsonValueKind.Number || !premiumProp.TryGetInt32(out var premium) || premium is < 0 or > 3)
                throw new AdminAccess.Invalid("premium_type must be 0, 1, 2 or 3");
            var had = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.PremiumType).FirstAsync(ct));
            fields["premium_type"] = premium;
            fields["premium"] = premium > 0;
            if (premium > 0 && had == 0) fields["premium_since"] = DateTime.UtcNow;
        }
        if (body.TryGetProperty("hide_premium_badge", out var hideProp))
        {
            if (hideProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminAccess.Invalid("hide_premium_badge must be a boolean");
            fields["hide_premium_badge"] = hideProp.GetBoolean();
        }
        if (body.TryGetProperty("bio", out var bioProp))
        {
            if (bioProp.ValueKind != JsonValueKind.String || bioProp.GetString()!.Length > 190) throw new AdminAccess.Invalid("bio must be a string of at most 190 characters");
            fields["bio"] = bioProp.GetString()!;
        }
        if (body.TryGetProperty("pronouns", out var pronounsProp))
        {
            if (pronounsProp.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) || (pronounsProp.ValueKind == JsonValueKind.String && pronounsProp.GetString()!.Length > 40))
                throw new AdminAccess.Invalid("pronouns must be a string of at most 40 characters or null");
            fields["pronouns"] = pronounsProp.ValueKind == JsonValueKind.Null ? null : pronounsProp.GetString();
        }
        if (body.TryGetProperty("accent_color", out var accentProp))
        {
            if (accentProp.ValueKind == JsonValueKind.Null) fields["accent_color"] = null;
            else if (accentProp.ValueKind == JsonValueKind.Number && accentProp.TryGetInt32(out var accent) && accent is >= 0 and <= 16777215) fields["accent_color"] = accent;
            else throw new AdminAccess.Invalid("accent_color must be an integer between 0 and 16777215");
        }
        if (body.TryGetProperty("theme_colors", out var themeProp))
        {
            if (themeProp.ValueKind == JsonValueKind.Null) fields["theme_colors"] = null;
            else if (themeProp.ValueKind == JsonValueKind.Array && themeProp.GetArrayLength() == 2
                && themeProp.EnumerateArray().All(color => color.ValueKind == JsonValueKind.Number && color.TryGetInt32(out var n) && n is >= 0 and <= 16777215))
                fields["theme_colors"] = themeProp.GetRawText();
            else throw new AdminAccess.Invalid("Theme colors must be integers between 0 and 16777215");
        }
        if (body.TryGetProperty("badge_ids", out var badgeProp))
        {
            if (badgeProp.ValueKind != JsonValueKind.Array || badgeProp.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                throw new AdminAccess.Invalid("badge_ids must be a list of badge ids");
            var ids = badgeProp.EnumerateArray().Select(item => item.GetString()!).Distinct().ToList();
            var known = ids.Count == 0 ? [] : await EfAdminReads.Read(db, null, ctx => ctx.Badges.AsNoTracking().Where(b => ids.Contains(b.Id)).Select(b => b.Id).ToListAsync(ct));
            var unknown = ids.Where(id => !known.Contains(id)).ToList();
            if (unknown.Count > 0) throw new AdminAccess.Invalid($"Unknown badge: {string.Join(", ", unknown)}");
            fields["badge_ids"] = JsonSerializer.Serialize(ids);
            badgeTouched = true;
        }
        // staffBadge.ts syncStaffBadge: gaining admin-panel access hands out badge "1",
        // losing all of it takes the badge away. Then moderatorBadge.ts syncModeratorAlumni
        // recomputes CERTIFIED_MODERATOR for the same user.
        if (rightsChanged)
        {
            var badges = fields.TryGetValue("badge_ids", out var explicitBadges) && explicitBadges is string explicitJson
                ? JsonSerializer.Deserialize<List<string>>(explicitJson) ?? []
                : await StoredBadgeIds(db, userId, ct);
            bool hasAccess = (newRights & AdminAccess.AdminPanel) != 0;
            if (hasAccess && !hadAdminAccess && !badges.Contains("1"))
            {
                await EnsureStaffBadge(db, settings.Name, ct);
                badges.Insert(0, "1");
            }
            else if (!hasAccess && hadAdminAccess) badges.RemoveAll(id => id == "1");
            fields["badge_ids"] = JsonSerializer.Serialize(badges);
            badgeTouched = true;
        }
        if (body.TryGetProperty("username", out var usernameProp))
        {
            if (usernameProp.ValueKind != JsonValueKind.String) throw new AdminAccess.Invalid("username must be a string");
            var username = usernameProp.GetString()!.Trim();
            if (username.Length is < 2 or > 32) throw new AdminAccess.Invalid("Username must contain between 2 and 32 characters");
            var discriminator = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Discriminator).FirstAsync(ct));
            if (await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().AnyAsync(u => u.Id != userId && u.Username == username && u.Discriminator == discriminator, ct)))
                throw new AdminAccess.Invalid("This username is already in use");
            fields["username"] = username;
        }
        var standingSet = body.TryGetProperty("account_standing", out var standingProp);
        int? standingBefore = null;
        if (standingSet)
        {
            // AccountStandingState: 100 all good, 200 limited, 300 very limited, 400 at risk, 500 suspended.
            if (standingProp.ValueKind == JsonValueKind.Null) fields["account_standing"] = null;
            else if (standingProp.ValueKind == JsonValueKind.Number && standingProp.TryGetInt32(out var standing) && standing is >= 0 and <= 500) fields["account_standing"] = standing;
            else throw new AdminAccess.Invalid("account_standing must be an integer between 0 and 500");
            if (userId == actorId && fields["account_standing"] is 500) throw new AdminAccess.Invalid("You can't disable or suspend your own account");
            if (userId == actorId) throw new AdminAccess.Invalid("You can't change your own standing or approval", 403);
            standingBefore = await CurrentStanding(db, userId, ct);
        }

        var suspendedSet = false;
        DateTime? suspendedUntil = null;
        if (body.TryGetProperty("suspended_until", out var suspendedProp))
        {
            if (suspendedProp.ValueKind == JsonValueKind.Null) suspendedSet = true;
            else if (suspendedProp.ValueKind == JsonValueKind.String
                && DateTime.TryParse(suspendedProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var until))
            {
                if (userId == actorId) throw new AdminAccess.Invalid("You can't suspend yourself");
                suspendedUntil = DateTime.SpecifyKind(until, DateTimeKind.Utc);
                suspendedSet = true;
            }
            else throw new AdminAccess.Invalid("Choose a valid suspension end");
        }
        var joinSet = false;
        string? joinStatus = null;
        if (body.TryGetProperty("join_status", out var joinProp))
        {
            if (joinProp.ValueKind == JsonValueKind.Null) joinSet = true;
            else if (joinProp.ValueKind == JsonValueKind.String && joinProp.GetString() is "pending" or "approved" or "rejected")
            {
                joinStatus = joinProp.GetString();
                joinSet = true;
            }
            else throw new AdminAccess.Invalid("join_status must be pending, approved, rejected or null");
        }
        var globalNameSet = body.TryGetProperty("global_name", out var globalNameProp);
        if (globalNameSet && globalNameProp.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            throw new AdminAccess.Invalid("global_name must be a string or null");

        // Avatar/banner uploads use cdn.ts handleFile semantics (raw bytes, CDN content type
        // and hash); the collectible SKU fields reuse the account profile helpers.
        var images = new List<(string Category, string Hash, byte[] Bytes)>();
        foreach (var field in new[] { "avatar", "banner" })
        {
            if (!body.TryGetProperty(field, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Null) { fields[field] = null; continue; }
            var decoded = await AccountEndpoints.AdminHandleFile(http, field, value);
            if (decoded.Error is not null) return decoded.Error;
            images.Add(decoded.Value);
            fields[field] = decoded.Value.Hash;
        }
        long? decorationId = null;
        var decorationChanged = false;
        if (body.TryGetProperty("avatar_decoration_sku_id", out var decorationProp))
        {
            decorationChanged = true;
            if (decorationProp.ValueKind != JsonValueKind.Null)
            {
                if (decorationProp.ValueKind != JsonValueKind.String
                    || !long.TryParse(decorationProp.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var sku) || sku <= 0)
                    throw new AdminAccess.Invalid("Invalid SKU.");
                decorationId = sku;
            }
        }
        var nameplateSet = body.TryGetProperty("nameplate_sku_id", out var nameplateProp);
        string? nameplateSku = null;
        if (nameplateSet && nameplateProp.ValueKind != JsonValueKind.Null)
        {
            if (nameplateProp.ValueKind != JsonValueKind.String || nameplateProp.GetString()!.Length > 64) throw new AdminAccess.Invalid("Invalid SKU");
            nameplateSku = nameplateProp.GetString();
            if (nameplateSku!.Length == 0) nameplateSku = null;
        }
        var collectiblesSet = body.TryGetProperty("collectibles_sku_ids", out var collectiblesProp);
        if (decorationChanged || nameplateSet || collectiblesSet)
        {
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            if (decorationChanged)
            {
                string? decorationData = null;
                if (decorationId is long decoration)
                {
                    var data = await AccountEndpoints.AdminDecorationData(db, tx, userId, decoration, ct);
                    if (data.Error is not null) return data.Error;
                    decorationData = data.Value;
                }
                // avatar_decoration_id is a foreign key: an unknown SKU clears both columns.
                fields["avatar_decoration_id"] = decorationData is null ? null : decorationId;
                fields["avatar_decoration_data"] = decorationData;
            }
            if (nameplateSet)
            {
                var plate = await AccountEndpoints.AdminNameplate(db, tx, userId, nameplateSku, ct);
                if (plate.Error is not null) return plate.Error;
                fields["collectibles"] = plate.Value;
            }
            if (collectiblesSet)
            {
                if (collectiblesProp.ValueKind == JsonValueKind.Array)
                    foreach (var entry in collectiblesProp.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.String) throw new AdminAccess.Invalid("collectibles_sku_ids must be a list of SKU strings");
                        string sku = entry.GetString()!;
                        if (!await AccountEndpoints.AdminCollectibleExists(db, tx, http.RequestServices, sku, ct))
                            throw new AdminAccess.Invalid($"Unknown collectible SKU: {sku}");
                    }
                var effects = await AccountEndpoints.AdminProfileCollectibles(db, tx, userId, true, collectiblesProp, false, null, ct);
                if (effects.Error is not null) return effects.Error;
                fields["profile_collectibles"] = effects.Value;
            }
            await tx.CommitAsync(ct);
        }

        if (fields.Count == 0 && !suspendedSet && !joinSet && !globalNameSet) throw new AdminAccess.Invalid("No fields to update");
        if (fields.Count > 0)
            await EfAdminReads.Update(db, null, ctx => ctx.Users.Where(u => u.Id == userId), s =>
            {
                foreach (var (key, value) in fields) AssignUser(s, key, value);
            }, ct);
        if (images.Count > 0)
        {
            var store = new MediaStore(http.RequestServices.GetRequiredService<IConfiguration>(),
                http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
            foreach (var image in images) await store.Write($"{image.Category}/{userId}/{image.Hash}", image.Bytes, ct);
        }
        if (suspendedSet || joinSet)
        {
            await EfAdminReads.Write(db, null, async ctx =>
            {
                var state = await ctx.AutomodUserStates.FirstOrDefaultAsync(s => s.UserId == userId, ct);
                if (state is null)
                {
                    state = new Data.Entities.AutomodUserState { UserId = userId };
                    ctx.AutomodUserStates.Add(state);
                }
                if (suspendedSet) state.SuspendedUntil = suspendedUntil;
                if (joinSet) state.JoinStatus = joinStatus;
                state.UpdatedAt = DateTime.UtcNow;
                return await ctx.SaveChangesAsync(ct);
            });
        }
        if (globalNameSet)
        {
            await using var raw = AccountSql.Command(db,
                "UPDATE dbo.users SET data = JSON_MODIFY(COALESCE(NULLIF(data, ''), '{}'), '$.global_name', @name) WHERE id = @id;",
                null, ("name", globalNameProp.ValueKind == JsonValueKind.Null ? DBNull.Value : globalNameProp.GetString()), ("id", userId));
            await raw.ExecuteNonQueryAsync(ct);
        }
        // index.ts: disabled, a suspended standing, a future suspension or a rejected join ends sessions.
        var state = await EfAdminReads.Read(db, null, ctx =>
            (from u in ctx.Users.AsNoTracking()
             join s in ctx.AutomodUserStates.AsNoTracking() on u.Id equals s.UserId into states
             from s in states.DefaultIfEmpty()
             where u.Id == userId
             select new { u.Disabled, u.AccountStanding, u.Bot, u.Verified, SuspendedUntil = s.SuspendedUntil, JoinStatus = s.JoinStatus }).FirstAsync(ct));
        var now = DateTime.UtcNow;
        var endSessions = state.Disabled
            || state.AccountStanding == 500
            || state.SuspendedUntil is { } suspensionEnd && suspensionEnd > now
            || state.JoinStatus == "rejected";
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        if (endSessions)
        {
            // accountRemoval.ts endUserSessions deletes every session of the account.
            var ended = await EfAdminReads.Read(db, null, ctx => ctx.Sessions.AsNoTracking()
                .Where(s => s.UserId == userId).Select(s => s.SessionId).ToListAsync(ct));
            await EfAdminReads.Write(db, null, ctx => ctx.Sessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct));
            foreach (var session in ended) events.PublishToSession(userId, session, "SB_SESSION_REMOVE", new { });
        }
        if (badgeTouched) await StaffAlumniBadge.SyncAsync(db, null, [userId], ct);
        if (standingSet)
        {
            var standingAfter = await CurrentStanding(db, userId, ct);
            await NotifyStandingDrop(http, db, settings, userId, standingBefore!.Value, standingAfter, ct);
        }
        events.PublishToUser(userId, "USER_UPDATE", new { id = AdminAccess.Id(userId) });
        if (body.TryGetProperty("verified", out _))
        {
            var requireVerification = await AccountEndpoints.GatewayRequireVerification(db, http.RequestServices.GetRequiredService<IConfiguration>(), ct);
            var requiredAction = requireVerification && !state.Bot && !state.Verified ? "REQUIRE_VERIFIED_EMAIL" : null;
            GatewayEventProducers.UserRequiredActionUpdate(events, userId, requiredAction!);
        }
        return await Get(userId, http, database, ct);
        });

    // users/#user_id/index.ts ADMIN_USER_FIELD_RIGHTS; anything else needs MANAGE_USERS.
    private static long FieldRight(string field) => field switch
    {
        "disabled" or "suspended_until" or "account_standing" or "join_status" => AdminAccess.ModerateUsers,
        "verified" => AdminAccess.SupportUsers,
        "rights" => AdminAccess.Operator,
        _ => AdminAccess.ManageUsers,
    };

    private static string RightName(long right) => right switch
    {
        AdminAccess.Operator => "OPERATOR",
        AdminAccess.ManageUsers => "MANAGE_USERS",
        AdminAccess.ModerateUsers => "MODERATE_USERS",
        AdminAccess.SupportUsers => "SUPPORT_USERS",
        _ => "MANAGE_USERS",
    };

    private static void AssignUser(EfAdminReads.Sets<Data.Entities.User> sets, string key, object? value)
    {
        switch (key)
        {
            case "public_flags": sets.Set(u => u.PublicFlags, (long)value!); break;
            case "flags": sets.Set(u => u.Flags, (long)value!); break;
            case "rights": sets.Set(u => u.Rights, (long)value!); break;
            case "disabled": sets.Set(u => u.Disabled, (bool)value!); break;
            case "verified": sets.Set(u => u.Verified, (bool)value!); break;
            case "premium_type": sets.Set(u => u.PremiumType, (int)value!); break;
            case "premium": sets.Set(u => u.Premium, (bool)value!); break;
            case "premium_since": sets.Set(u => u.PremiumSince, (DateTime?)value); break;
            case "hide_premium_badge": sets.Set(u => u.HidePremiumBadge, (bool)value!); break;
            case "bio": sets.Set(u => u.Bio, (string)value!); break;
            case "pronouns": sets.Set(u => u.Pronouns, (string?)value); break;
            case "accent_color": sets.Set(u => u.AccentColor, (int?)value); break;
            case "theme_colors": sets.Set(u => u.ThemeColors, (string?)value); break;
            case "badge_ids": sets.Set(u => u.BadgeIds, (string?)value); break;
            case "username": sets.Set(u => u.Username, (string)value!); break;
            case "account_standing": sets.Set(u => u.AccountStanding, (int?)value); break;
            case "avatar": sets.Set(u => u.Avatar, (string?)value); break;
            case "banner": sets.Set(u => u.Banner, (string?)value); break;
            case "avatar_decoration_id": sets.Set(u => u.AvatarDecorationId, (long?)value); break;
            case "avatar_decoration_data": sets.Set(u => u.AvatarDecorationData, (string?)value); break;
            case "collectibles": sets.Set(u => u.Collectibles, (string?)value); break;
            case "profile_collectibles": sets.Set(u => u.ProfileCollectibles, (string?)value); break;
            default: throw new AdminAccess.Invalid($"Unknown field: {key}");
        }
    }

    private static async Task<long> StoredFlags(SqlConnection db, long userId, CancellationToken ct) =>
        await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => (long?)u.Flags).FirstOrDefaultAsync(ct)) ?? 0;

    private static async Task<List<string>> StoredBadgeIds(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT badge_ids FROM dbo.users WHERE id=@id;", null, ("id", userId));
        if (await cmd.ExecuteScalarAsync(ct) is not string text || string.IsNullOrWhiteSpace(text)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(text) ?? []; }
        catch (JsonException) { return []; }
    }

    // staffBadge.ts ensureStaffBadge: fixed id "1", text and icon editable in the dashboard.
    private const string StaffBadgeIcon = "5e74e9b61934fc1f67c65515d1f7e60d";
    private static async Task EnsureStaffBadge(SqlConnection db, string instanceName, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            IF NOT EXISTS (SELECT 1 FROM dbo.badges WITH (UPDLOCK, HOLDLOCK) WHERE id=N'1')
                INSERT INTO dbo.badges (id, description, icon) VALUES (N'1', @description, @icon);
            """, null, ("description", $"{instanceName} Staff"), ("icon", StaffBadgeIcon));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // accountStanding.ts accountStanding: explicit override, else the automatic state. A current
    // age restriction is SUSPENDED even when staff set another override.
    private static async Task<int> CurrentStanding(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT u.disabled,u.account_standing,u.age_restricted_until,s.suspended_until,
                (SELECT COUNT(*) FROM dbo.user_violations v WHERE v.user_id=u.id
                    AND v.expires_at>SYSUTCDATETIME() AND (v.appeal_status IS NULL OR v.appeal_status<>3))
            FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id WHERE u.id=@id;
            """, null, ("id", userId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new AdminAccess.NotFound(10013, "Unknown User");
        bool disabled = reader.GetBoolean(0);
        int? standing = reader.IsDBNull(1) ? null : reader.GetInt32(1);
        DateTime? ageUntil = reader.IsDBNull(2) ? null : reader.GetDateTime(2);
        DateTime? suspendedUntil = reader.IsDBNull(3) ? null : reader.GetDateTime(3);
        int active = reader.GetInt32(4);
        var now = DateTime.UtcNow;
        if (ageUntil is { } age && age > now) return 500;
        if (standing is int value) return value;
        if (disabled || suspendedUntil is { } suspended && suspended > now) return 500;
        return active switch { 0 => 100, 1 => 200, 2 => 300, _ => 400 };
    }

    // safetyNotices.ts notifyStandingDrop + systemNotification: the official account DMs a
    // safety_system_notification embed when the standing gets worse.
    private static async Task NotifyStandingDrop(HttpContext http, SqlConnection db, InstanceSettings settings, long userId, int before, int after, CancellationToken ct)
    {
        Dictionary<int, string> names = new() { [200] = "limited", [300] = "very limited", [400] = "at risk", [500] = "suspended" };
        if (after <= before || !names.TryGetValue(after, out var name)) return;
        try
        {
            var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
            var official = await OfficialCommunications.GetOfficialAccount(db, settings.Name, snowflakes, ct);
            var fields = new object[]
            {
                new { name = "icon_type", value = "danger" },
                new { name = "theme", value = "danger" },
                new { name = "header", value = $"Your account is {name}" },
                new { name = "body", value = $"Because of violations of our community guidelines, your account standing is now {name}. Violations stop affecting your standing once they expire. You can review them, and appeal ones you think are wrong, on your Account Standing page." },
                new { name = "timestamp", value = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) },
                new { name = "ctas", value = "learn_more_link" },
                new { name = "learn_more_link", value = "https://meowcord.invalid/settings/account/account-standing" },
            };
            var embeds = JsonSerializer.Serialize(new object[] { new { type = "safety_system_notification", fields } });
            var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
            await OfficialDelivery.SendSystemDm(db, events, snowflakes, official, userId, snowflakes.Next(), "", null, null, settings.Cdn, ct, embeds);
        }
        catch (Exception) { /* quietly(): a notice failure never fails the admin edit */ }
    }

    // =========================================================================
    // GET /api/admin/users/{userId}/mfa
    // =========================================================================

    private static async Task<IResult> Mfa(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "view", ct);
        // mfa_enabled, totp, security_keys, backup_codes (not expired, not consumed).
        var account = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.MfaEnabled, u.TotpSecret }).FirstOrDefaultAsync(ct))
            ?? throw new AdminAccess.NotFound(10013, "Unknown User");
        bool enabled = account.MfaEnabled;
        bool totp = !string.IsNullOrEmpty(account.TotpSecret);
        var keys = await EfAdminReads.Read(db, null, ctx => ctx.SecurityKeys.AsNoTracking().LongCountAsync(k => k.UserId == userId, ct));
        var codes = await EfAdminReads.Read(db, null, ctx => ctx.BackupCodes.AsNoTracking().LongCountAsync(b => b.UserId == userId && !b.Expired && !b.Consumed, ct));
        return Results.Json(new { mfa_enabled = enabled, totp, security_keys = keys, backup_codes = codes });
        });

    // =========================================================================
    // GET / PATCH /api/admin/users/{userId}/settings
    // =========================================================================

    // The same fixed column set Accounts/UserSettings.cs reads and writes, so an admin edit
    // lands in the same place the user's own client stores its preferences.
    private sealed class SettingIndex { [System.ComponentModel.DataAnnotations.Schema.Column("index")] public int Index { get; set; } }

    private const string SettingColumns = "afk_timeout,allow_accessibility_detection,animate_emoji,animate_stickers,contact_sync_enabled,convert_emoticons,custom_status,default_guilds_restricted,detect_platform_accounts,developer_mode,disable_games_tab,enable_tts_command,explicit_content_filter,friend_discovery_flags,friend_source_flags,gateway_connected,gif_auto_play,guild_folders,guild_positions,inline_attachment_media,inline_embed_media,locale,message_display_compact,native_phone_integration_enabled,render_embeds,render_reactions,restricted_guilds,show_current_game,status,stream_notifications_enabled,theme,timezone_offset,view_nsfw_guilds";
    private static readonly string[] SettingJson = ["custom_status", "friend_source_flags", "guild_folders", "guild_positions", "restricted_guilds"];

    private static async Task<IResult> GetSettings(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "view", ct);
        if (await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Bot).FirstOrDefaultAsync(ct)))
            throw new AdminAccess.Invalid("Bot accounts do not have client preferences");
        var settings = await ReadSettings(db, userId, ct);
        return Results.Json(settings);
        });

    private static async Task<Dictionary<string, object?>> ReadSettings(SqlConnection db, long userId, CancellationToken ct)
    {
        var row = await EfAdminReads.Read(db, null, ctx =>
            (from u in ctx.Users.AsNoTracking()
             join s in ctx.UserSettings.AsNoTracking() on u.SettingsIndex equals s.Index
             where u.Id == userId
             select s).FirstOrDefaultAsync(ct));
        var values = new Dictionary<string, object?>();
        if (row is null) return values;
        foreach (var column in SettingColumns.Split(',')) values[column] = SettingValue(row, column);
        return values;
    }

    private static object? SettingValue(Data.Entities.UserSetting row, string column)
    {
        object? value = column switch
        {
            "afk_timeout" => row.AfkTimeout,
            "allow_accessibility_detection" => row.AllowAccessibilityDetection,
            "animate_emoji" => row.AnimateEmoji,
            "animate_stickers" => row.AnimateStickers,
            "contact_sync_enabled" => row.ContactSyncEnabled,
            "convert_emoticons" => row.ConvertEmoticons,
            "custom_status" => row.CustomStatus,
            "default_guilds_restricted" => row.DefaultGuildsRestricted,
            "detect_platform_accounts" => row.DetectPlatformAccounts,
            "developer_mode" => row.DeveloperMode,
            "disable_games_tab" => row.DisableGamesTab,
            "enable_tts_command" => row.EnableTtsCommand,
            "explicit_content_filter" => row.ExplicitContentFilter,
            "friend_discovery_flags" => row.FriendDiscoveryFlags,
            "friend_source_flags" => row.FriendSourceFlags,
            "gateway_connected" => row.GatewayConnected,
            "gif_auto_play" => row.GifAutoPlay,
            "guild_folders" => row.GuildFolders,
            "guild_positions" => row.GuildPositions,
            "inline_attachment_media" => row.InlineAttachmentMedia,
            "inline_embed_media" => row.InlineEmbedMedia,
            "locale" => row.Locale,
            "message_display_compact" => row.MessageDisplayCompact,
            "native_phone_integration_enabled" => row.NativePhoneIntegrationEnabled,
            "render_embeds" => row.RenderEmbeds,
            "render_reactions" => row.RenderReactions,
            "restricted_guilds" => row.RestrictedGuilds,
            "show_current_game" => row.ShowCurrentGame,
            "status" => row.Status,
            "stream_notifications_enabled" => row.StreamNotificationsEnabled,
            "theme" => row.Theme,
            "timezone_offset" => row.TimezoneOffset,
            "view_nsfw_guilds" => row.ViewNsfwGuilds,
            _ => null
        };
        // AccountSql.Row deserializes the JSON columns and leaves the scalar nulls as null.
        return value is string json && SettingJson.Contains(column) ? JsonSerializer.Deserialize<JsonElement>(json) : value;
    }

    private static async Task<IResult> PatchSettings(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "edit", ct);
        if (await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Bot).FirstOrDefaultAsync(ct)))
            throw new AdminAccess.Invalid("Bot accounts do not have client preferences");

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
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            await using (var locked = EfAdminReads.Bound(db, tx))
            {
                var existing = await locked.Users.WithHints("UPDLOCK", "HOLDLOCK").AsNoTracking()
                    .Where(u => u.Id == userId && !u.Bot).Select(u => u.SettingsIndex).FirstOrDefaultAsync(ct);
                int index;
                if (existing is int n) index = n;
                else
                {
                    // First edit for this account: create the row with the same defaults
                    // Accounts/UserSettings.cs's SettingsDefaults uses, then link it. OUTPUT INSERTED.[index]
                    // returns the sequence value the column default assigns.
                    var created = await locked.Database.InsertOutputAsync<SettingIndex>("user_settings",
                    [
                        new SqlColumn("afk_timeout", 3600), new SqlColumn("allow_accessibility_detection", true), new SqlColumn("animate_emoji", true), new SqlColumn("animate_stickers", 0),
                        new SqlColumn("contact_sync_enabled", false), new SqlColumn("convert_emoticons", false), new SqlColumn("custom_status", null), new SqlColumn("default_guilds_restricted", false),
                        new SqlColumn("detect_platform_accounts", false), new SqlColumn("developer_mode", true), new SqlColumn("disable_games_tab", true), new SqlColumn("enable_tts_command", false),
                        new SqlColumn("explicit_content_filter", 0), new SqlColumn("friend_discovery_flags", 0), new SqlColumn("friend_source_flags", "{\"all\":true}"), new SqlColumn("gateway_connected", false),
                        new SqlColumn("gif_auto_play", false), new SqlColumn("guild_folders", "[]"), new SqlColumn("guild_positions", "[]"), new SqlColumn("inline_attachment_media", true),
                        new SqlColumn("inline_embed_media", true), new SqlColumn("locale", "en-US"), new SqlColumn("message_display_compact", false), new SqlColumn("native_phone_integration_enabled", true),
                        new SqlColumn("render_embeds", true), new SqlColumn("render_reactions", true), new SqlColumn("restricted_guilds", "[]"), new SqlColumn("show_current_game", true),
                        new SqlColumn("status", "online"), new SqlColumn("stream_notifications_enabled", false), new SqlColumn("theme", "dark"), new SqlColumn("timezone_offset", 0), new SqlColumn("view_nsfw_guilds", true),
                    ], ["index"], cancellationToken: ct);
                    index = created[0].Index;
                    await EfAdminReads.Write(db, tx, ctx => ctx.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(s => s.SetProperty(u => u.SettingsIndex, index), ct));
                }
                await EfAdminReads.Update(db, tx, ctx => ctx.UserSettings.Where(s => s.Index == index), sets =>
                {
                    foreach (var (key, value) in fields) AssignSetting(sets, key, value);
                }, ct);
            }
            await tx.CommitAsync(ct);
        }
        return Results.Json(await ReadSettings(db, userId, ct));
        });


    private static void AssignSetting(EfAdminReads.Sets<Data.Entities.UserSetting> sets, string key, object? value)
    {
        switch (key)
        {
            case "afk_timeout": sets.Set(s => s.AfkTimeout, (int?)value); break;
            case "allow_accessibility_detection": sets.Set(s => s.AllowAccessibilityDetection, (bool?)value); break;
            case "animate_emoji": sets.Set(s => s.AnimateEmoji, (bool?)value); break;
            case "animate_stickers": sets.Set(s => s.AnimateStickers, (int?)value); break;
            case "contact_sync_enabled": sets.Set(s => s.ContactSyncEnabled, (bool?)value); break;
            case "convert_emoticons": sets.Set(s => s.ConvertEmoticons, (bool?)value); break;
            case "custom_status": sets.Set(s => s.CustomStatus, (string?)value); break;
            case "default_guilds_restricted": sets.Set(s => s.DefaultGuildsRestricted, (bool?)value); break;
            case "detect_platform_accounts": sets.Set(s => s.DetectPlatformAccounts, (bool?)value); break;
            case "developer_mode": sets.Set(s => s.DeveloperMode, (bool?)value); break;
            case "disable_games_tab": sets.Set(s => s.DisableGamesTab, (bool?)value); break;
            case "enable_tts_command": sets.Set(s => s.EnableTtsCommand, (bool?)value); break;
            case "explicit_content_filter": sets.Set(s => s.ExplicitContentFilter, (int?)value); break;
            case "friend_discovery_flags": sets.Set(s => s.FriendDiscoveryFlags, (int?)value); break;
            case "friend_source_flags": sets.Set(s => s.FriendSourceFlags, (string?)value); break;
            case "gateway_connected": sets.Set(s => s.GatewayConnected, (bool?)value); break;
            case "gif_auto_play": sets.Set(s => s.GifAutoPlay, (bool?)value); break;
            case "guild_folders": sets.Set(s => s.GuildFolders, (string?)value); break;
            case "guild_positions": sets.Set(s => s.GuildPositions, (string?)value); break;
            case "inline_attachment_media": sets.Set(s => s.InlineAttachmentMedia, (bool?)value); break;
            case "inline_embed_media": sets.Set(s => s.InlineEmbedMedia, (bool?)value); break;
            case "locale": sets.Set(s => s.Locale, (string?)value); break;
            case "message_display_compact": sets.Set(s => s.MessageDisplayCompact, (bool?)value); break;
            case "native_phone_integration_enabled": sets.Set(s => s.NativePhoneIntegrationEnabled, (bool?)value); break;
            case "render_embeds": sets.Set(s => s.RenderEmbeds, (bool?)value); break;
            case "render_reactions": sets.Set(s => s.RenderReactions, (bool?)value); break;
            case "restricted_guilds": sets.Set(s => s.RestrictedGuilds, (string?)value); break;
            case "show_current_game": sets.Set(s => s.ShowCurrentGame, (bool?)value); break;
            case "status": sets.Set(s => s.Status, (string?)value); break;
            case "stream_notifications_enabled": sets.Set(s => s.StreamNotificationsEnabled, (bool?)value); break;
            case "theme": sets.Set(s => s.Theme, (string?)value); break;
            case "timezone_offset": sets.Set(s => s.TimezoneOffset, (int?)value); break;
            case "view_nsfw_guilds": sets.Set(s => s.ViewNsfwGuilds, (bool?)value); break;
            default: throw new AdminAccess.Invalid($"Unknown user setting: {key}");
        }
    }

    // =========================================================================
    // GET /api/admin/users/{userId}/staff-roles
    // =========================================================================

    private static async Task<IResult> StaffRoles(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Viewable(db, http, userId, "view", ct);
        // describe(): rolesOf(), highest position first.
        var rows = await EfAdminReads.Read(db, null, ctx =>
            (from m in ctx.StaffRoleMembers.AsNoTracking()
             join r in ctx.StaffRoles.AsNoTracking() on m.RoleId equals r.Id
             where m.UserId == userId
             orderby r.Position descending, r.Id
             select new { r.Id, r.Name, r.Color, r.Position, r.ShowBadge }).ToListAsync(ct));
        var roles = rows.Select(r => (object)new { id = AdminAccess.Id(r.Id), name = r.Name, color = r.Color, position = r.Position, show_badge = r.ShowBadge }).ToList();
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
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var locked = EfAdminReads.Bound(db, tx))
            if (!await locked.InstanceBans.WithHints("UPDLOCK", "HOLDLOCK").AsNoTracking().AnyAsync(b => b.Id == banId && b.UserId == userId, ct))
                throw new AdminAccess.NotFound(0, "Unknown instance ban");
        await EfAdminReads.Write(db, tx, ctx => ctx.InstanceBans.Where(b => b.OriginInstanceBanId == banId && b.IsFromOtherInstanceBan).ExecuteDeleteAsync(ct));
        await EfAdminReads.Write(db, tx, ctx => ctx.InstanceBans.Where(b => b.Id == banId).ExecuteDeleteAsync(ct));
        await tx.CommitAsync(ct);
        return Results.NoContent();
        });
}
