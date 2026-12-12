// SPDX-License-Identifier: AGPL-3.0-or-later
// Admin system surface, ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/api/routes/admin/index.ts, audit-log.ts, stats/timeseries.ts and system/*.ts:
//   GET  /api/admin                      dashboard overview + which areas the caller may open
//   GET  /api/admin/audit-log            staff actions, newest first, filtered and paged
//   GET  /api/admin/stats/timeseries     one metric over 24h/7d/30d/90d in hourly/daily buckets
//   GET  /api/admin/system/client        test-client / Vencord / patch-check status
//   GET  /api/admin/system/collectibles  Shop catalogue source and refresh state
//   POST /api/admin/system/collectibles/refresh
//   GET  /api/admin/system/network       outbound proxy and link-preview health
//   GET  /api/admin/system/performance   process memory, event loop and DB round trip
//   GET  /api/admin/system/voice         voice server and SFU health
//
// Gates are upstream's: `/` and `/stats/timeseries` need any ADMIN_PANEL_RIGHTS, each
// timeseries metric additionally needs its own right, `/audit-log` needs VIEW_AUDIT_LOG
// and every `/system/*` route needs OPERATOR.
//
// Differences forced by what this port has (see .opencode-findings/admin-surface-implementation.md):
//  * upstream reads staff actions from `audit_logs` (guild_id IS NULL, action_type in
//    STAFF_AUDIT_ACTIONS). This port's staff actions are written to dbo.staff_audit_log
//    (Admin/StaffEndpoints.cs, Community/AdminUsersAndConfig.cs), so that table is read
//    and projected into the same response shape.
//  * there is no test-client asset cache, Vencord build, SOCKS transport, collectibles
//    catalogue engine or storage-quota accounting in this port. Those reports keep the
//    upstream shape and say so with null/false/"not configured" values instead of
//    inventing numbers.
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static class AdminSystem
{
    public static void MapAdminSystem(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin").AddEndpointFilter(InstanceEndpoints.RequireSession);
        admin.MapGet("/", Overview).AddEndpointFilter(AdminAccess.Gate(AdminAccess.AdminPanel));
        admin.MapGet("/audit-log", AuditLog).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ViewAuditLog));
        admin.MapGet("/stats/timeseries", Timeseries).AddEndpointFilter(AdminAccess.Gate(AdminAccess.AdminPanel));

        var system = app.MapGroup("/api/admin/system").AddEndpointFilter(InstanceEndpoints.RequireSession);
        // A method group whose only parameter is HttpContext binds as RequestDelegate and its
        // Task<IResult> is discarded (ASP0016); cast to Delegate so the result is written.
        system.MapGet("/client", (Delegate)Client).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        system.MapGet("/collectibles", (Delegate)Collectibles).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        system.MapPost("/collectibles/refresh", (Delegate)CollectiblesRefresh).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        system.MapGet("/network", (Delegate)Network).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        system.MapGet("/performance", (Delegate)Performance).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        system.MapGet("/voice", (Delegate)Voice).AddEndpointFilter(AdminAccess.Gate(AdminAccess.Operator));
        // Program.cs already calls MapAdminSystem, so the store catalogue and the scam-list
        // refresh ride along without a new registration line.
        AdminCommerce.Map(app);
        ScamListRefresh.Start(app);
    }

    // =========================================================================
    // GET /api/admin -- instance overview
    // =========================================================================

    private static async Task<IResult> Overview(HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var actor = AdminAccess.Actor(http);
        var rights = actor.Effective;
        bool Has(long right) => (rights & right) != 0;

        // adminCounts(): eight figures. upstream caches them for 30s; here they are read
        // per request, so counts_sampled_at is "now" and the refresh figure is reported as 0.
        var counts = await ReadCounts(db, ct);
        var now = DateTimeOffset.UtcNow;

        // rolesOf(): the caller's staff roles, highest position first.
        var roleRows = await EfAdminReads.Read(db, null, ctx =>
            (from m in ctx.StaffRoleMembers.AsNoTracking()
             join r in ctx.StaffRoles.AsNoTracking() on m.RoleId equals r.Id
             where m.UserId == ClientCompatibility.UserId(http)
             orderby r.Position descending, r.Id
             select new { r.Id, r.Name, r.Color, r.Position }).ToListAsync(ct));
        var roles = roleRows.Select(r => (object)new { id = AccountSql.Id(r.Id), name = r.Name, color = r.Color, position = r.Position }).ToList();

        return Results.Json(new
        {
            instance = new
            {
                id = settings.Id,
                name = settings.Name,
                description = settings.Description,
                // brandImageUrls().icon ?? general.image: the dashboard puts this straight into an <img src>,
                // so it has to be a URL; the embedded logo is the instance icon here.
                image = "/static/logo.png"
            },
            counts,
            counts_sampled_at = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            counts_refresh_seconds = 0,
            uptime = UpTime().TotalSeconds,
            revision = "5ca66ac39edc4083cf2c20243ae1d5972e2a2577",
            access = new
            {
                @operator = Has(AdminAccess.Operator),
                settings = Has(AdminAccess.Operator),
                status = Has(AdminAccess.Operator),
                users = Has(AdminAccess.ViewUsers),
                manage_users = Has(AdminAccess.ManageUsers),
                moderate = Has(AdminAccess.ModerateUsers),
                support = Has(AdminAccess.SupportUsers),
                guilds = Has(AdminAccess.ManageGuilds),
                reports = Has(AdminAccess.ViewModeration),
                messages = Has(AdminAccess.ManageMessages),
                staff = Has(AdminAccess.ManageStaff),
                audit = Has(AdminAccess.ViewAuditLog),
                system = Has(AdminAccess.Operator)
            },
            rights = rights.ToString(CultureInfo.InvariantCulture),
            staff_roles = roles
        });
        });

    // Process uptime: milliseconds since this process started, from the same monotonic clock.
    private static readonly long ProcessStartMs = Environment.TickCount64;
    private static TimeSpan UpTime() => TimeSpan.FromMilliseconds(Environment.TickCount64 - ProcessStartMs);

    /// <summary>adminCounts(): users (non-bot), guilds, messages, members, disabled users, open incidents, open reports, online.</summary>
    private static async Task<object> ReadCounts(SqlConnection db, CancellationToken ct)
    {
        var users = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().LongCountAsync(u => !u.Bot, ct));
        var guilds = await EfAdminReads.Read(db, null, ctx => ctx.Guilds.AsNoTracking().LongCountAsync(ct));
        var messages = await EfAdminReads.Read(db, null, ctx => ctx.Messages.AsNoTracking().LongCountAsync(ct));
        var members = await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking().LongCountAsync(ct));
        var disabled = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().LongCountAsync(u => u.Disabled, ct));
        var openIncidents = await EfAdminReads.Read(db, null, ctx => ctx.StatusIncidents.AsNoTracking().LongCountAsync(i => i.Status != "resolved" && i.Status != "completed", ct));
        var openReports = await EfAdminReads.Read(db, null, ctx => ctx.Reports.AsNoTracking().LongCountAsync(r => r.Status == "open", ct));
        // online: distinct non-admin sessions seen in the last PRESENCE_STALE_AFTER_MS (5 min) that are not offline.
        var staleBefore = DateTime.UtcNow.AddSeconds(-300);
        var online = await EfAdminReads.Read(db, null, ctx =>
            (from s in ctx.Sessions.AsNoTracking()
             join u in ctx.Users.AsNoTracking() on s.UserId equals u.Id
             where s.Status != "offline" && !s.IsAdminSession && s.LastSeen > staleBefore && !u.Deleted
             select s.UserId).Distinct().LongCountAsync(ct));
        return new { users, guilds, messages, members, disabled_users = disabled, open_incidents = openIncidents, open_reports = openReports, online };
    }

    // =========================================================================
    // GET /api/admin/audit-log
    // =========================================================================

    // audit-log.ts TARGET_TYPES: the `params` option names a target's kind.
    private static readonly Dictionary<string, string> TargetTypes = new(StringComparer.Ordinal)
    {
        ["user_id"] = "user", ["member_id"] = "user", ["guild_id"] = "guild", ["report_id"] = "report",
        ["action_id"] = "automod_action", ["incident_id"] = "raid", ["violation_id"] = "violation",
        ["role_id"] = "role", ["ban_id"] = "ban", ["channel_id"] = "channel", ["message_id"] = "message",
    };

    private static string? TargetType(string? targetId, string? parameters, bool isUser)
    {
        if (targetId == null) return null;
        var named = (parameters ?? "").Split(',').Select(pair => pair.Split('=')).FirstOrDefault(pair => pair.Length == 2 && pair[1] == targetId);
        if (named != null && TargetTypes.TryGetValue(named[0], out var type)) return type;
        return isUser ? "user" : null;
    }

    private static async Task<IResult> AuditLog(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var actor = AdminAccess.QuerySnowflake(http.Request.Query["actor_id"], "actor_id");
        var target = AdminAccess.QuerySnowflake(http.Request.Query["target_id"], "target_id");
        var beforeId = AdminAccess.QuerySnowflake(http.Request.Query["before_id"], "before_id");
        var area = AdminAccess.QueryText(http.Request.Query["area"], "area");
        var action = AdminAccess.QueryText(http.Request.Query["action"], "action");
        var after = TimeBound(http.Request.Query["after"], "after");
        var before = TimeBound(http.Request.Query["before"], "before");
        var limitText = AdminAccess.QueryText(http.Request.Query["limit"], "limit") ?? "50";
        if (!Regex.IsMatch(limitText, @"^\d{1,3}$")) throw new AdminAccess.Invalid("limit must be a number");
        var limit = Math.Clamp(int.Parse(limitText, CultureInfo.InvariantCulture), 1, 100);

        await using var db = await database.OpenAsync(ct);
        // Newest first, limit+1 rows so has_more is known; each optional filter is a parameter.
        var rows = await EfAdminReads.Read(db, null, ctx =>
        {
            var query = ctx.StaffAuditLogs.AsNoTracking().AsQueryable();
            if (actor is long a) query = query.Where(x => x.ActorId == a);
            if (target is long t) query = query.Where(x => x.TargetId == AdminAccess.Id(t));
            if (beforeId is long b) query = query.Where(x => x.Id < b);
            if (after is string af) { var afterId = long.Parse(af, CultureInfo.InvariantCulture); query = query.Where(x => x.Id >= afterId); }
            if (before is string bf) { var beforeTime = long.Parse(bf, CultureInfo.InvariantCulture); query = query.Where(x => x.Id < beforeTime); }
            if (area is string ar) query = query.Where(x => x.Area == ar);
            if (action is string ac) query = query.Where(x => x.Action == ac);
            return query.OrderByDescending(x => x.Id).Take(limit + 1)
                .Select(x => new { x.Id, x.ActorId, x.Action, x.Area, x.ActionType, x.TargetId, x.Options, x.Changes, x.CreatedAt })
                .ToListAsync(ct);
        });
        var shaped = rows.Select(row => (
            row.Id, Actor: row.ActorId, row.Action, row.Area, Type: row.ActionType, row.TargetId,
            Options: row.Options is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(row.Options),
            Changes: row.Changes is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(row.Changes),
            Created: DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc))).ToList();

        var hasMore = shaped.Count > limit;
        var page = shaped.Take(limit).ToList();

        // The actor and target users named on the page (actor is an id; target is a string id when numeric).
        var userIds = new List<long>();
        foreach (var row in page)
        {
            userIds.Add(row.Actor);
            if (row.TargetId != null && long.TryParse(row.TargetId, NumberStyles.None, CultureInfo.InvariantCulture, out var targetNumber)) userIds.Add(targetNumber);
        }
        var users = await Summaries(db, userIds.Distinct().ToArray(), ct);

        var entries = page.Select(row =>
        {
            var options = row.Options is JsonElement o && o.ValueKind == JsonValueKind.Object ? o : JsonSerializer.SerializeToElement(new { });
            var parametersJson = options.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var targetId = row.TargetId;
            long.TryParse(targetId, NumberStyles.None, CultureInfo.InvariantCulture, out var targetNumber);
            var targetType = TargetType(targetId, parametersJson, users.ContainsKey(targetNumber));
            return (object)new
            {
                id = AccountSql.Id(row.Id),
                created_at = new DateTimeOffset(row.Created, TimeSpan.Zero).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                action_type = row.Type,
                action = options.TryGetProperty("action", out var act) && act.ValueKind == JsonValueKind.String ? act.GetString() : row.Action,
                area = options.TryGetProperty("area", out var ar) && ar.ValueKind == JsonValueKind.String ? ar.GetString() : row.Area,
                actor = users.TryGetValue(row.Actor, out var actorSummary) ? actorSummary : (object)new { id = AccountSql.Id(row.Actor) },
                target_id = targetId,
                target_type = (object?)targetType,
                target = targetType == "user" && targetId != null && users.TryGetValue(targetNumber, out var targetSummary) ? targetSummary : null,
                target_guild = (object?)null,
                options,
                changes = row.Changes is JsonElement c && c.ValueKind == JsonValueKind.Array ? c : JsonSerializer.SerializeToElement(Array.Empty<object>()),
                reason = (string?)null
            };
        }).ToList();

        return Results.Json(new { entries, has_more = hasMore });
        });

    // audit-log.ts timeBound(): a date becomes the first snowflake id carrying that timestamp.
    private static string? TimeBound(string? value, string name)
    {
        var raw = AdminAccess.QueryText(value, name);
        if (raw is null) return null;
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
            throw new AdminAccess.Invalid($"{name} must be a date");
        const long epoch = 1420070400000L;
        return ((Math.Max(time.ToUnixTimeMilliseconds(), epoch) - epoch) << 22).ToString(CultureInfo.InvariantCulture);
    }

    private static async Task<Dictionary<long, object>> Summaries(SqlConnection db, IReadOnlyList<long> ids, CancellationToken ct)
    {
        var result = new Dictionary<long, object>();
        if (ids.Count == 0) return result;
        var rows = await EfAdminReads.Read(db, null, ctx => ctx.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Username, u.Discriminator, u.Data, u.Avatar })
            .ToListAsync(ct));
        foreach (var row in rows)
            result[row.Id] = new
            {
                id = AccountSql.Id(row.Id), username = row.Username, discriminator = row.Discriminator,
                global_name = OfficialCommunications.UserDataText(row.Data, "global_name"), avatar = row.Avatar
            };
        return result;
    }

    // =========================================================================
    // GET /api/admin/stats/timeseries
    // =========================================================================

    // adminTimeseries.ts TIMESERIES_METRICS / TIMESERIES_RANGES.
    private static readonly Dictionary<string, (string Access, string Unit)> Metrics = new(StringComparer.Ordinal)
    {
        ["accounts"] = ("ADMIN_PANEL", "count"), ["messages"] = ("ADMIN_PANEL", "count"), ["active_users"] = ("ADMIN_PANEL", "count"),
        ["servers"] = ("ADMIN_PANEL", "count"), ["reports_opened"] = ("VIEW_MODERATION", "count"), ["reports_closed"] = ("VIEW_MODERATION", "count"),
        ["automod_actions"] = ("VIEW_MODERATION", "count"), ["attachment_bytes"] = ("OPERATOR", "bytes"),
    };
    private static readonly Dictionary<string, (int Buckets, long BucketMs, string Bucket)> Ranges = new(StringComparer.Ordinal)
    {
        ["24h"] = (24, 3600000, "hour"), ["7d"] = (7, 86400000, "day"), ["30d"] = (30, 86400000, "day"), ["90d"] = (90, 86400000, "day"),
    };

    private static async Task<IResult> Timeseries(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var query = http.Request.Query;
        var metric = AdminAccess.QueryText(query["metric"], "metric");
        if (metric is null || !Metrics.ContainsKey(metric))
            throw new AdminAccess.Invalid($"metric must be one of {string.Join(", ", Metrics.Keys)}");
        var range = AdminAccess.QueryText(query["range"], "range") ?? "7d";
        if (!Ranges.ContainsKey(range)) throw new AdminAccess.Invalid($"range must be one of {string.Join(", ", Ranges.Keys)}");
        var rawOffset = AdminAccess.QueryText(query["utc_offset"], "utc_offset") ?? "0";
        if (!Regex.IsMatch(rawOffset, @"^-?\d{1,3}$") || !int.TryParse(rawOffset, NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset))
            throw new AdminAccess.Invalid("utc_offset must be a whole number of minutes between -720 and 840 in steps of 15");
        if (offset is < -720 or > 840 || offset % 15 != 0)
            throw new AdminAccess.Invalid("utc_offset must be a whole number of minutes between -720 and 840 in steps of 15");

        // canReadMetric(): the dashboard gate already ran; each metric needs its own right.
        var actor = AdminAccess.Actor(http);
        var access = Metrics[metric].Access;
        if (access == "OPERATOR" && !actor.IsOperator) throw new AdminAccess.Invalid("This account can't read this metric", 403);
        if (access == "VIEW_MODERATION" && !actor.IsOperator && (actor.Effective & AdminAccess.ViewModeration) == 0)
            throw new AdminAccess.Invalid("This account can't read this metric", 403);

        await using var db = await database.OpenAsync(ct);
        long? storedBytes = metric == "attachment_bytes" ? StorageBytes(http) : null;
        var result = await LoadTimeseries(db, metric, range, offset, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), storedBytes, ct);
        return Results.Json(result);
        });

    private const long SnowflakeEpoch = 1420070400000L;
    private static long SnowflakeAt(long time) => (Math.Max(time, SnowflakeEpoch) - SnowflakeEpoch) << 22;

    // SNOWFLAKE_SOURCES: metric -> mapped set, aggregate and filter. `automod_actions`
    // and `attachments` have no such table in this port; see the notes in LoadTimeseries.
    // The aggregate is integer division of the snowflake (id / 4194304), which LINQ's shift
    // does not reproduce, so the grouped query stays a parameterized top-level batch.
    private enum SeriesSource { Users, Messages, ActiveUsers, Guilds, Reports, AutomodActions, AttachmentBytes }

    private static int[] FillBuckets(int buckets, long start, long bucketMs, IEnumerable<(long? Bucket, long Value)> rows)
    {
        var points = new int[buckets];
        foreach (var (bucket, value) in rows)
        {
            if (bucket == null || bucket < 0 || bucket >= buckets) continue;
            points[bucket.Value] += (int)Math.Min(value, int.MaxValue);
        }
        return points;
    }

    private static string Iso(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private sealed class SeriesPoint
    {
        public long? Bucket { get; set; }
        public long Value { get; set; }
    }

    private static string SeriesSql(SeriesSource source, bool grouped)
    {
        var (table, value, filter) = source switch
        {
            SeriesSource.Users => ("dbo.users", "COUNT(*)", " AND bot = 0"),
            SeriesSource.ActiveUsers => ("dbo.messages", "COUNT(DISTINCT author_id)", ""),
            SeriesSource.Messages => ("dbo.messages", "COUNT(*)", ""),
            SeriesSource.Guilds => ("dbo.guilds", "COUNT(*)", ""),
            // Upstream reads an automod_actions table; this port's automod ledger is
            // dbo.instance_automod_log (0004) and its ids are snowflakes.
            SeriesSource.AutomodActions => ("dbo.instance_automod_log", "COUNT(*)", ""),
            // Upstream attachments.size; the native attachments table has the same column.
            SeriesSource.AttachmentBytes => ("dbo.attachments", "COALESCE(SUM(size), 0)", ""),
            _ => ("dbo.reports", "COUNT(*)", ""),
        };
        var bucket = $"({table}.id / 4194304 - @origin) / @bucketMs";
        return grouped
            ? $"SELECT {bucket} AS bucket, {value} AS value FROM {table} WHERE {table}.id >= @lower AND {table}.id < @upper{filter} GROUP BY {bucket};"
            : $"SELECT CAST(NULL AS bigint) AS bucket, {value} AS value FROM {table} WHERE {table}.id >= @lower AND {table}.id < @upper{filter};";
    }

    private static SqlParameter[] SeriesParameters(long lower, long upper, long origin, long bucketMs) =>
    [
        new("@lower", SqlDbType.BigInt) { Value = lower }, new("@upper", SqlDbType.BigInt) { Value = upper },
        new("@origin", SqlDbType.BigInt) { Value = origin }, new("@bucketMs", SqlDbType.BigInt) { Value = bucketMs },
    ];

    private static SqlParameter[] ReportParameters(long bucketMs, DateTime start, DateTime from, DateTime to) =>
    [
        new("@bucketMs", SqlDbType.BigInt) { Value = bucketMs }, new("@start", SqlDbType.DateTime2) { Value = start },
        new("@from", SqlDbType.DateTime2) { Value = from }, new("@to", SqlDbType.DateTime2) { Value = to },
    ];

    private static long? StorageBytes(HttpContext http)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        if (configuration["STORAGE_PROVIDER"] == "s3") return null;
        var root = Path.GetFullPath(configuration["STORAGE_LOCATION"] ?? "files",
            http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath);
        if (!Directory.Exists(root)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                try { total += new FileInfo(file).Length; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return total;
    }

    private static async Task<object> LoadTimeseries(SqlConnection db, string metric, string range, int utcOffset, long now, long? storedBytes, CancellationToken ct)
    {
        var (buckets, bucketMs, bucket) = Ranges[range];
        // timeseriesWindow(): the current (utc_offset shifted) bucket plus the preceding ones.
        var offsetMs = utcOffset * 60000L;
        var current = (long)Math.Floor((decimal)(now + offsetMs) / bucketMs) * bucketMs - offsetMs;
        var start = current - (buckets - 1) * bucketMs;
        var span = (long)buckets * bucketMs;
        var previousStart = start - span;
        var previousEnd = now - span;

        SeriesSource? source = metric switch
        {
            "accounts" => SeriesSource.Users, "messages" => SeriesSource.Messages, "active_users" => SeriesSource.ActiveUsers,
            "servers" => SeriesSource.Guilds, "reports_opened" => SeriesSource.Reports,
            "automod_actions" => SeriesSource.AutomodActions, "attachment_bytes" => SeriesSource.AttachmentBytes, _ => null,
        };
        int[] points;
        long total, previousTotal;
        var seriesKey = metric;
        await using var ctx = EfAdminReads.Bound(db);
        if (source is SeriesSource kind)
        {
            // snowflakeRange(): ids are timestamps shifted 22 bits, so a bucket is (id / 4194304 - ms) / bucketMs.
            // bigint division is integer division, exactly like Postgres here.
            var lower = SnowflakeAt(start); var upper = SnowflakeAt(now + 1);
            var origin = start - SnowflakeEpoch;
            var rows = await ctx.Database.QueryAsync<SeriesPoint>(SeriesSql(kind, grouped: true), ct, SeriesParameters(lower, upper, origin, bucketMs));
            points = FillBuckets(buckets, start, bucketMs, rows.Select(row => ((long?)row.Bucket, row.Value)));
            if (kind == SeriesSource.ActiveUsers)
            {
                var totals = await ctx.Database.QueryAsync<SeriesPoint>(SeriesSql(kind, grouped: false), ct, SeriesParameters(lower, upper, origin, bucketMs));
                total = totals.Count > 0 ? totals[0].Value : 0;
            }
            else total = points.Select(p => (long)p).Sum();
            var previous = await ctx.Database.QueryAsync<SeriesPoint>(SeriesSql(kind, grouped: false), ct, SeriesParameters(SnowflakeAt(previousStart), SnowflakeAt(previousEnd + 1), origin, bucketMs));
            previousTotal = previous.Count > 0 ? previous[0].Value : 0;
        }
        else if (metric == "reports_closed")
        {
            // reportsClosed(): by resolved_at, status not open. DATEDIFF_BIG has no EF translation.
            var from = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime;
            var to = DateTimeOffset.FromUnixTimeMilliseconds(now + 1).UtcDateTime;
            var rows = await ctx.Database.QueryAsync<SeriesPoint>("""
                SELECT (DATEDIFF_BIG(second, @start, resolved_at) * 1000) / @bucketMs AS bucket, COUNT(*) AS value
                FROM dbo.reports WHERE resolved_at >= @from AND resolved_at < @to AND status <> 'open'
                GROUP BY (DATEDIFF_BIG(second, @start, resolved_at) * 1000) / @bucketMs;
                """, ct, ReportParameters(bucketMs, from, from, to));
            points = FillBuckets(buckets, start, bucketMs, rows.Select(row => ((long?)row.Bucket, row.Value)));
            total = points.Select(p => (long)p).Sum();
            var previous = await ctx.Database.QueryAsync<SeriesPoint>("SELECT NULL AS bucket, COUNT(*) AS value FROM dbo.reports WHERE resolved_at >= @from AND resolved_at < @to AND status <> 'open';", ct,
                ReportParameters(bucketMs, from, DateTimeOffset.FromUnixTimeMilliseconds(previousStart).UtcDateTime, DateTimeOffset.FromUnixTimeMilliseconds(previousEnd + 1).UtcDateTime));
            previousTotal = previous.Count > 0 ? previous[0].Value : 0;
        }
        else
        {
            // reports_closed is the only metric left with its own timestamp window.
            points = new int[buckets];
            total = 0;
            previousTotal = 0;
        }

        var bucketStarts = Enumerable.Range(0, buckets).Select(i => Iso(start + i * bucketMs)).ToList();
        var series = new List<object> { new { key = seriesKey, points, total, previous_total = previousTotal } };
        var response = new Dictionary<string, object?>
        {
            ["metric"] = metric, ["range"] = range, ["bucket"] = bucket, ["unit"] = Metrics[metric].Unit, ["utc_offset"] = utcOffset,
            ["start"] = Iso(start), ["end"] = Iso(now), ["buckets"] = bucketStarts, ["series"] = series
        };
        // storedBytes(): there is no storage_quota_accounts table. For the file provider the
        // bytes actually on disk under STORAGE_LOCATION are reported; S3 has no local metadata,
        // so the key stays null there rather than inventing a number.
        if (metric == "attachment_bytes") response["stored_bytes"] = storedBytes;
        return response;
    }

    // =========================================================================
    // /api/admin/system/* -- OPERATOR-only diagnostics
    // =========================================================================

    private static async Task<IResult> Client(HttpContext http) =>
        await AdminAccess.Guard(async () =>
        {
        await Task.CompletedTask;
        var contentRoot = http.RequestServices.GetRequiredService<IHostEnvironment>().ContentRootPath;
        // upstream reads the test-client cache under ASSETS_FOLDER/cache. This port serves the
        // built-in client from Protocol/Assets; none of those optional files exist here.
        var index = Path.Combine(contentRoot, "assets", "cache", "index.html");
        bool present = File.Exists(index);
        string? versionHash = null; int? buildNumber = null; string? generatedAt = null;
        if (present)
        {
            var html = await File.ReadAllTextAsync(index, http.RequestAborted);
            var build = Regex.Match(html, "\"BUILD_NUMBER\":\"(\\d+)\"");
            buildNumber = build.Success ? int.Parse(build.Groups[1].Value, CultureInfo.InvariantCulture) : null;
            var hash = Regex.Match(html, "\"VERSION_HASH\":\"(\\w+)\"");
            versionHash = hash.Success ? hash.Groups[1].Value : null;
            generatedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(index), TimeSpan.Zero).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }
        int? Count(string relative)
        {
            var path = Path.Combine(contentRoot, relative);
            return Directory.Exists(path) ? Directory.EnumerateFiles(path).Count() : null;
        }
        return Results.Json(new
        {
            client = new
            {
                enabled = false,
                present,
                build_number = buildNumber,
                version_hash = versionHash,
                generated_at = generatedAt,
                files = Count(Path.Combine("assets", "cache")),
                compressed_files = Count(Path.Combine("assets", "cache_compressed")),
                failures = new { count = 0, items = Array.Empty<string>() },
                misses = new { count = 0, items = Array.Empty<string>() },
                patches = Array.Empty<string>()
            },
            vencord = new { present = false, size = (long?)null, commit = (string?)null, version = (string?)null, plugins = Array.Empty<string>(), built_at = (string?)null, reporter_built_at = (string?)null },
            patch_check = (object?)null
        });
        });

    private static IResult CollectiblesStatus() => Results.Json(new
    {
        catalog = new { url = (string?)null, external_refresh_enabled = false, file = (string?)null, size = (long?)null, updated_at = (string?)null },
        effects = new { url = (string?)null, external_refresh_enabled = false, file = (string?)null, size = (long?)null, updated_at = (string?)null },
        refresh_interval_hours = 6,
        loaded = new { categories = 0, products = 0, items = 0 },
        last_refresh = (object?)null,
        cache = new { bytes = 0, objects = 0, limit_bytes = (long?)null, limit_objects = (int?)null, evicted_objects = 0, evicted_bytes = 0, last_evicted_at = (string?)null }
    });

    private static Task<IResult> Collectibles(HttpContext http) => AdminAccess.Guard(async () => CollectiblesStatus());

    private static Task<IResult> CollectiblesRefresh(HttpContext http) =>
        AdminAccess.Guard(async () =>
        {
        // Collectibles.refresh() downloads a catalogue this port does not ship or configure;
        // the refresh is reported as refused for that reason instead of pretending to succeed.
        return Results.Json(new
        {
            catalog = new { url = (string?)null, external_refresh_enabled = false, file = (string?)null, size = (long?)null, updated_at = (string?)null },
            effects = new { url = (string?)null, external_refresh_enabled = false, file = (string?)null, size = (long?)null, updated_at = (string?)null },
            refresh_interval_hours = 6,
            loaded = new { categories = 0, products = 0, items = 0 },
            last_refresh = new { at = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture), ok = false, error = "No collectibles catalogue source is configured on this instance" },
            cache = new { bytes = 0, objects = 0, limit_bytes = (long?)null, limit_objects = (int?)null, evicted_objects = 0, evicted_bytes = 0, last_evicted_at = (string?)null }
        });
        });

    private static Task<IResult> Network(HttpContext http) =>
        AdminAccess.Guard(async () =>
        {
        await Task.CompletedTask;
        // network.ts: no SOCKS proxy transport exists in this port, so mode is "direct",
        // nothing to probe, and third_party comes from the instance's external-request policy.
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var thirdParty = configuration["Spacebar:externalRequests:thirdParty"] ?? "0";
        return Results.Json(new { mode = "direct", proxy = (string?)null, reachable = (bool?)null, problem = (string?)null, third_party = int.TryParse(thirdParty, out var value) ? value : 0 });
        });

    private static async Task<IResult> Performance(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var started = Stopwatch.GetTimestamp();
        bool connected; double roundTrip;
        try
        {
            await using var db = await database.OpenAsync(ct);
            await using var ctx = EfAdminReads.Bound(db);
            await ctx.Database.QueryScalarsAsync<int>("SELECT 1;", ct);
            connected = true;
        }
        catch (SqlException) { connected = false; }
        roundTrip = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        // Monitoring.snapshot(): process memory and uptime are the figures .NET exposes;
        // there is no JS event loop, so event_loop_ms is reported as absent.
        var process = Process.GetCurrentProcess();
        try
        {
            // Monitoring.snapshot() field names: the dashboard reads memory.*, event_loop.p95_ms and
            // requests directly. .NET has no JS event loop, so those delays are zero.
            var memory = new
            {
                rss = process.WorkingSet64, heapTotal = GC.GetGCMemoryInfo().HeapSizeBytes, heapUsed = GC.GetTotalMemory(false),
                rss_bytes = process.WorkingSet64, heap_bytes = GC.GetGCMemoryInfo().HeapSizeBytes, heap_used_bytes = GC.GetTotalMemory(false),
            };
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(new
            {
                sampled_at = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                scope = "This API process, since startup",
                node = ".NET " + Environment.Version,
                uptime_seconds = UpTime().TotalSeconds,
                memory,
                event_loop = new { mean_ms = 0d, p95_ms = 0d, p99_ms = 0d, max_ms = 0d },
                event_loop_ms = (double?)null,
                requests = 0,
                errors = 0,
                rate_limited = 0,
                routes = Array.Empty<object>(),
                database = new { connected, round_trip_ms = Math.Round(roundTrip, 3) }
            });
        }
        finally { process.Dispose(); }
        });

    private static async Task<IResult> Voice(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var voice = await EfAdminReads.Read(db, null, ctx => ctx.VoiceStates.AsNoTracking().Where(v => v.ChannelId != null)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Users = g.LongCount(),
                Channels = g.Select(v => v.ChannelId).Distinct().LongCount(),
                DmCalls = g.Where(v => v.GuildId == null).Select(v => v.ChannelId).Distinct().LongCount(),
                Video = g.LongCount(v => v.SelfVideo),
                Streams = g.LongCount(v => v.SelfStream == true)
            }).FirstOrDefaultAsync(ct));
        long users = voice?.Users ?? 0, channels = voice?.Channels ?? 0, dmCalls = voice?.DmCalls ?? 0, video = voice?.Video ?? 0, streams = voice?.Streams ?? 0;

        var defaultRegion = configuration["Spacebar:regions:default"] ?? "spacebar";
        var available = configuration.GetSection("Spacebar:regions:available").GetChildren()
            .Select(section => new { id = section["id"] ?? section.Key, name = section["name"] ?? section.Key, endpoint = section["endpoint"], deprecated = bool.TryParse(section["deprecated"], out var deprecated) && deprecated })
            .ToList();
        return Results.Json(new
        {
            in_process = true,
            server = new { enabled = true, library = "pion", reason = (string?)null },
            voice_states = new { users, channels, dm_calls = dmCalls, video, streams },
            regions = new { @default = defaultRegion, available }
        });
        });
}
