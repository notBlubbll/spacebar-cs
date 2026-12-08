// SPDX-License-Identifier: AGPL-3.0-or-later
// Admin guild management, ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
// src/api/routes/admin/guilds/index.ts, #guild_id/index.ts, #guild_id/bans/*.ts and
// #guild_id/members/*.ts:
//   GET    /api/admin/guilds                            search/list, cursor paged
//   GET    /api/admin/guilds/{guildId}                  one server with owner and counts
//   PATCH  /api/admin/guilds/{guildId}                  name, description, features, owner, ...
//   DELETE /api/admin/guilds/{guildId}                  delete regardless of ownership
//   GET    /api/admin/guilds/{guildId}/bans            list bans, cursor paged
//   PUT    /api/admin/guilds/{guildId}/bans/{userId}    ban from any server
//   DELETE /api/admin/guilds/{guildId}/bans/{userId}    lift a ban
//   GET    /api/admin/guilds/{guildId}/members         list/search members, cursor paged
//   PATCH  /api/admin/guilds/{guildId}/members/{userId} nick, roles, timeout
//   DELETE /api/admin/guilds/{guildId}/members/{userId} remove from any server
//
// Every route needs MANAGE_GUILDS (upstream `right: "MANAGE_GUILDS"`). Member and ban
// routes also apply assertCanActOnUser (the staff hierarchy) to the target account.
//
// These handlers write the same tables, emit the same gateway event names and write the
// same audit action types as the public guild routes in Guilds/ and Community/, but they
// cannot call those handlers: every one of them is private and begins with a check of
// the caller's own guild membership and role (GuildRequest.Authority / Request.GuildPermission),
// which an administrator who is not a member of the server cannot satisfy. See
// .opencode-findings/admin-surface-implementation.md for the small forwarding helpers that
// would let these routes share that code.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data.Entities;

namespace Spacebar.Server;

public static class AdminGuilds
{
    // Upstream AuditLogEvents values used here (src/schemas/api/guilds/AuditLog.ts).
    private const int MemberKick = 20, MemberBanAdd = 22, MemberBanRemove = 23, MemberUpdate = 24, MemberRoleUpdate = 25;
    private const int MaxTimeoutDays = 28;

    public static void MapAdminGuilds(this WebApplication app)
    {
        var admin = app.MapGroup("/api/admin/guilds").AddEndpointFilter(InstanceEndpoints.RequireSession);
        admin.MapGet("/", Search).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));

        // {guildId:long} as in Guilds/GuildEndpoints.cs; /{guildId} is constrained so it never
        // competes with any literal child path.
        var guild = app.MapGroup("/api/admin/guilds/{guildId:long}").AddEndpointFilter(InstanceEndpoints.RequireSession);
        guild.MapGet("/", Get).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPatch("/", Patch).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapDelete("/", Delete).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapGet("/bans", ListBans).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPut("/bans/{userId:long}", Ban).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapDelete("/bans/{userId:long}", Unban).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapGet("/members", ListMembers).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapPatch("/members/{userId:long}", PatchMember).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        guild.MapDelete("/members/{userId:long}", RemoveMember).AddEndpointFilter(AdminAccess.Gate(AdminAccess.ManageGuilds));
        AdminGuildResources.Map(guild);
    }

    private static string Snow(long id) => AdminAccess.Id(id);

    private static async Task RequireGuild(SqlConnection db, long guildId, CancellationToken ct)
    {
        if (!await EfAdminReads.Read(db, null, ctx => ctx.Guilds.AsNoTracking().AnyAsync(g => g.Id == guildId, ct)))
            throw new AdminAccess.NotFound(10004, "Unknown server");
    }

    private static async Task Publish(HttpContext http, SqlConnection db, long guildId, string name, object payload, CancellationToken ct)
    {
        // The same recipient rule Community/Request.Publish applies: every member of the guild.
        var members = await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking().Where(m => m.GuildId == guildId).Select(m => m.Id).ToListAsync(ct));
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var member in members) events.PublishToUser(member, name, payload);
    }

    /// <summary>The x-audit-log-reason header (URL-decoded, at most 512 characters), as Community/Request.Audit reads it.</summary>
    private static string? Reason(HttpContext http)
    {
        if (!http.Request.Headers.TryGetValue("X-Audit-Log-Reason", out var header)) return null;
        var reason = Uri.UnescapeDataString(header.ToString());
        return reason.Length > 512 ? throw new AdminAccess.Invalid("Audit reason exceeds 512 characters") : reason;
    }

    /// <summary>INSERT into dbo.audit_logs with the same shape Community/Request.Audit writes.</summary>
    private static async Task Audit(SqlConnection db, HttpContext http, long guildId, long? target, int action, string? reason, object? changes = null, SqlTransaction? tx = null, CancellationToken ct = default)
    {
        // Retained raw: options is JSON_MODIFY('{}', '$._target', @t), which has no helper.
        // The batch is top-level so the transaction sees the insert before the caller commits.
        await using var ctx = EfAdminReads.Bound(db, tx);
        await ctx.Database.QueryScalarsAsync<int>("""
            INSERT dbo.audit_logs (id, guild_id, target_id, user_id, action_type, changes, options, reason)
            VALUES (@id, @g, NULL, @u, @action, @changes, CASE WHEN @t IS NULL THEN NULL ELSE JSON_MODIFY('{}', '$._target', @t) END, @reason);
            SELECT @@ROWCOUNT;
            """, ct,
            new SqlParameter("@id", SqlDbType.BigInt) { Value = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next() },
            new SqlParameter("@g", SqlDbType.NVarChar, 20) { Value = Snow(guildId) },
            new SqlParameter("@t", SqlDbType.NVarChar, 20) { Value = (object?)target?.ToString(CultureInfo.InvariantCulture) ?? DBNull.Value },
            new SqlParameter("@u", SqlDbType.BigInt) { Value = ClientCompatibility.UserId(http) },
            new SqlParameter("@action", SqlDbType.Int) { Value = action },
            new SqlParameter("@changes", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(changes ?? Array.Empty<object>()) },
            new SqlParameter("@reason", SqlDbType.NVarChar, -1) { Value = (object?)reason ?? DBNull.Value });
    }

    private static string? Q(HttpContext http, string name) => http.Request.Query.TryGetValue(name, out var v) ? v.ToString() : null;

    // =========================================================================
    // GET /api/admin/guilds
    // =========================================================================

    private static readonly Dictionary<string, (string Column, bool Descending)[]> GuildSorts = new(StringComparer.Ordinal)
    {
        ["newest"] = [("g.id", true)], ["oldest"] = [("g.id", false)],
        ["name"] = [("g.name", false), ("g.id", false)],
        ["members"] = [("COALESCE(g.member_count, 0)", true), ("g.id", true)],
    };

    private sealed class GuildPage
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string? Icon { get; set; }
        [System.ComponentModel.DataAnnotations.Schema.Column("owner_id")] public long? Owner { get; set; }
        public string Features { get; set; } = "";
        public string? Description { get; set; }
        [System.ComponentModel.DataAnnotations.Schema.Column("member_count")] public long Members { get; set; }
    }

    private static async Task<IResult> Search(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var q = (AdminAccess.QueryText(Q(http, "q"), "q") ?? "").Trim();
        var sort = AdminAccess.QueryText(Q(http, "sort"), "sort") ?? "newest";
        if (!GuildSorts.TryGetValue(sort, out var order)) throw new AdminAccess.Invalid("sort must be newest, oldest, name or members");
        var limit = (int)Math.Clamp(AdminAccess.PaginationQuery(Q(http, "limit"), "limit", 50), 1, 100);
        var after = AdminAccess.DecodeCursor(Q(http, "after"), order.Length);
        if (Q(http, "after") is { Length: > 0 } && after == null) throw new AdminAccess.Invalid("after must be the next value of a previous page");
        var offset = after == null ? AdminAccess.ListOffset(Q(http, "offset")) : 0;

        var where = ""; var parameters = new List<SqlParameter>();
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^\d{15,20}$"))
        {
            if (!long.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var exact)) throw new AdminAccess.Invalid("The server id is outside the supported range");
            where = " WHERE g.id = @exact"; parameters.Add(new SqlParameter("@exact", SqlDbType.BigInt) { Value = exact });
        }
        // Retained raw: LIKE ... ESCAPE '\\' has no helper. OFFSET/FETCH plus a dynamic keyset is a top-level batch.
        else if (q.Length > 0) { where = " WHERE g.name LIKE @q ESCAPE '\\'"; parameters.Add(new SqlParameter("@q", SqlDbType.NVarChar, -1) { Value = AdminAccess.LikePattern(q) }); }

        var orderBy = " ORDER BY " + string.Join(", ", order.Select(c => $"{c.Column} {(c.Descending ? "DESC" : "ASC")}"));
        var pageSql = "SELECT g.id, g.name, g.icon, g.owner_id, g.features, g.description, CONVERT(bigint, COALESCE(g.member_count, 0)) AS member_count FROM dbo.guilds g" + where;
        if (after != null)
        {
            pageSql += (where.Length > 0 ? " AND " : " WHERE ") + "(" + AdminAccess.Keyset(order) + ")";
            for (int i = 0; i < after.Count; i++) parameters.Add(new SqlParameter("@k" + i, SqlDbType.BigInt) { Value = Convert.ToInt64(after[i], CultureInfo.InvariantCulture) });
        }
        pageSql += orderBy + " OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;";
        SqlParameter Copy(SqlParameter p) => new(p.ParameterName, p.SqlDbType) { Value = p.Value, Size = p.Size };
        var pageParameters = parameters.Append(new SqlParameter("@offset", SqlDbType.Int) { Value = offset }).Append(new SqlParameter("@limit", SqlDbType.Int) { Value = limit + 1 }).Select(Copy).ToArray();

        await using var db = await database.OpenAsync(ct);
        List<GuildPage> rows; long total;
        await using (var ctx = EfAdminReads.Bound(db))
        {
            rows = await ctx.Database.QueryAsync<GuildPage>(pageSql, ct, pageParameters);
            // The count ignores the keyset parameters (@k0, @k1...): only the base filter applies.
            var baseParameters = parameters.Where(p => !(p.ParameterName.Length >= 3 && p.ParameterName[1] == 'k' && char.IsDigit(p.ParameterName[2]))).Select(Copy).ToArray();
            total = (await ctx.Database.QueryScalarsAsync<long>("SELECT COUNT_BIG(*) FROM dbo.guilds g" + where, ct, baseParameters)).Single();
        }

        var more = rows.Count > limit;
        var page = more ? rows.Take(limit).ToList() : rows;
        string? next = more ? AdminAccess.EncodeCursor(page[^1] is var last && order[0].Column.StartsWith("COALESCE", StringComparison.Ordinal)
            ? last.Members : order[0].Column == "g.name" ? (object)last.Name : last.Id) : null;

        // Owners of the page, and the live member count per guild (upstream counts members itself).
        var ownerIds = page.Where(r => r.Owner.HasValue).Select(r => r.Owner!.Value).Distinct().ToArray();
        var owners = await Owners(db, ownerIds, ct);
        var guildIds = page.Select(r => r.Id).ToArray();
        var memberCounts = new Dictionary<long, long>();
        if (guildIds.Length > 0)
        {
            var counted = await EfAdminReads.Read(db, null, read => read.Members.AsNoTracking()
                .Where(m => guildIds.Contains(m.GuildId))
                .GroupBy(m => m.GuildId)
                .Select(g => new { g.Key, Count = g.LongCount() })
                .ToListAsync(ct));
            foreach (var row in counted) memberCounts[row.Key] = row.Count;
        }

        return Results.Json(new
        {
            total,
            next,
            guilds = page.Select(g => new
            {
                id = Snow(g.Id), name = g.Name, icon = g.Icon, description = g.Description,
                features = JsonSerializer.Deserialize<JsonElement>(g.Features),
                member_count = memberCounts.GetValueOrDefault(g.Id),
                tag = (object?)null, // no guild profile tag storage in this port (guild_misc_profiles has no tag/badge)
                owner = g.Owner.HasValue ? owners.TryGetValue(g.Owner.Value, out var owner) ? owner : (object)new { id = Snow(g.Owner.Value) } : null
            })
        });
        });

    private static Task<Dictionary<long, object>> Owners(SqlConnection db, IReadOnlyList<long> ids, CancellationToken ct) =>
        Owners(db, ids, null, ct);

    private static async Task<Dictionary<long, object>> Owners(SqlConnection db, IReadOnlyList<long> ids, SqlTransaction? tx, CancellationToken ct)
    {
        var result = new Dictionary<long, object>();
        if (ids.Count == 0) return result;
        var rows = await EfAdminReads.Read(db, tx, ctx => ctx.Users.AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Username, u.Discriminator, u.Data, u.Avatar })
            .ToListAsync(ct));
        foreach (var row in rows)
            result[row.Id] = new
            {
                id = Snow(row.Id), username = row.Username, discriminator = row.Discriminator,
                global_name = OfficialCommunications.UserDataText(row.Data, "global_name"), avatar = row.Avatar
            };
        return result;
    }

    // =========================================================================
    // GET / PATCH / DELETE /api/admin/guilds/{guildId}
    // =========================================================================

    private sealed record GuildRow(long Id, string Name, string? Icon, string? Banner, string? Description, long? OwnerId, string Features, int? VerificationLevel,
        bool Nsfw, int? PremiumTier, string? Splash, string? DiscoverySplash, int? ExplicitContentFilter, int? DefaultMessageNotifications,
        string? PreferredLocale, int? AfkTimeout);

    private static Task<(GuildRow Guild, long Members, long Channels, object? Owner)> Describe(SqlConnection db, long guildId, CancellationToken ct) =>
        Describe(db, guildId, null, ct);

    private static async Task<(GuildRow Guild, long Members, long Channels, object? Owner)> Describe(SqlConnection db, long guildId, SqlTransaction? tx, CancellationToken ct)
    {
        var row = await EfAdminReads.Read(db, tx, ctx => ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId)
            .Select(g => new GuildRow(g.Id, g.Name, g.Icon, g.Banner, g.Description, g.OwnerId, g.Features, g.VerificationLevel, g.Nsfw, g.PremiumTier, g.Splash, g.DiscoverySplash,
                g.ExplicitContentFilter, g.DefaultMessageNotifications, g.PreferredLocale, g.AfkTimeout))
            .FirstOrDefaultAsync(ct));
        if (row is null) throw new AdminAccess.NotFound(10004, "Unknown server");
        var members = await EfAdminReads.Read(db, tx, ctx => ctx.Members.AsNoTracking().LongCountAsync(m => m.GuildId == guildId, ct));
        var channels = await EfAdminReads.Read(db, tx, ctx => ctx.Channels.AsNoTracking().LongCountAsync(c => c.GuildId == guildId, ct));
        object? owner = null;
        if (row.OwnerId.HasValue) owner = (await Owners(db, [row.OwnerId.Value], tx, ct)).TryGetValue(row.OwnerId.Value, out var value) ? value : new { id = Snow(row.OwnerId.Value) };
        return (row, members, channels, owner);
    }

    private static object Project(GuildRow g, long members, long channels, object? owner) => new
    {
        id = Snow(g.Id), name = g.Name, icon = g.Icon, banner = g.Banner, description = g.Description,
        features = JsonSerializer.Deserialize<JsonElement>(g.Features), verification_level = g.VerificationLevel ?? 0, nsfw = g.Nsfw,
        premium_tier = g.PremiumTier ?? 0, splash = g.Splash, discovery_splash = g.DiscoverySplash,
        explicit_content_filter = g.ExplicitContentFilter, default_message_notifications = g.DefaultMessageNotifications,
        preferred_locale = g.PreferredLocale, afk_timeout = g.AfkTimeout, member_count = members, channel_count = channels,
        tag = (object?)null, owner
    };

    private static async Task<IResult> Get(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var (guild, members, channels, owner) = await Describe(db, guildId, ct);
        return Results.Json(Project(guild, members, channels, owner));
        });

    private static async Task<IResult> Patch(long guildId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var (guild, _, _, _) = await Describe(db, guildId, tx, ct);
        var fields = new Dictionary<string, object?>();
        var allowed = new[] { "name", "description", "verification_level", "explicit_content_filter", "default_message_notifications", "premium_tier", "nsfw",
            "preferred_locale", "afk_timeout", "owner_id", "features", "icon", "banner", "splash", "discovery_splash", "tag", "badge", "badge_color_primary", "badge_color_secondary" };
        foreach (var property in body.EnumerateObject())
        {
            if (!allowed.Contains(property.Name)) throw new AdminAccess.Invalid($"Unknown field: {property.Name}");
            var v = property.Value;
            switch (property.Name)
            {
                case "owner_id":
                    if (v.ValueKind == JsonValueKind.Null) throw new AdminAccess.Invalid("owner_id must be a user id");
                    var owner = Id(v, "owner_id");
                    // The new owner must be a member of the server. The hints are held until this transaction ends.
                    await using (var locked = EfAdminReads.Bound(db, tx))
                        if (!await locked.Members.WithHints("UPDLOCK", "HOLDLOCK").AsNoTracking().AnyAsync(m => m.GuildId == guildId && m.Id == owner, ct))
                            throw new AdminAccess.Invalid("The new owner must be a member of the server");
                    fields["owner_id"] = owner; break;
                case "name":
                    if (v.ValueKind != JsonValueKind.String || v.GetString()!.Trim().Length < 2) throw new AdminAccess.Invalid("Server name must contain at least two characters");
                    fields["name"] = v.GetString()!.Trim(); break;
                case "description": fields["description"] = v.ValueKind == JsonValueKind.Null ? null : v.GetString()!.Trim() is { Length: > 0 } text ? text : null; break;
                case "features":
                    if (v.ValueKind != JsonValueKind.Array) throw new AdminAccess.Invalid("features must be an array");
                    var features = v.EnumerateArray().Select(f => f.ValueKind == JsonValueKind.String ? f.GetString()!.Trim().ToUpperInvariant() : throw new AdminAccess.Invalid("features must be strings"))
                        .Where(f => f.Length > 0).ToHashSet(StringComparer.Ordinal);
                    fields["features"] = JsonSerializer.Serialize(features); break;
                case "icon": case "banner": case "splash": case "discovery_splash":
                    // handleFile() stores an uploaded image; this port's guild edit route rejects image uploads the same way.
                    if (v.ValueKind != JsonValueKind.Null) throw new AdminAccess.Invalid("Image uploads are not supported here; set the field to null to clear it");
                    fields[property.Name] = null; break;
                case "tag": case "badge": case "badge_color_primary": case "badge_color_secondary":
                    throw new AdminAccess.Invalid("Server tags are not supported on this instance");
                case "verification_level": case "explicit_content_filter": case "default_message_notifications": case "premium_tier": case "afk_timeout":
                    if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var number)) throw new AdminAccess.Invalid($"{property.Name} must be a number");
                    fields[property.Name] = number; break;
                case "nsfw":
                    if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw new AdminAccess.Invalid("nsfw must be a boolean");
                    fields["nsfw"] = v.GetBoolean(); break;
                case "preferred_locale":
                    if (v.ValueKind != JsonValueKind.String) throw new AdminAccess.Invalid("preferred_locale must be a locale string");
                    fields["preferred_locale"] = v.GetString(); break;
            }
        }
        if (fields.Count > 0)
            await EfAdminReads.Update(db, tx, ctx => ctx.Guilds.Where(g => g.Id == guildId), s =>
            {
                foreach (var (key, value) in fields) AssignGuild(s, key, value);
            }, ct);
        await tx.CommitAsync(ct);
        var described = await Describe(db, guildId, ct);
        await Publish(http, db, guildId, "GUILD_UPDATE", new { id = Snow(guildId) }, ct);
        return Results.Json(Project(described.Guild, described.Members, described.Channels, described.Owner));
        });

    private static void AssignGuild(EfAdminReads.Sets<Data.Entities.Guild> sets, string key, object? value)
    {
        switch (key)
        {
            case "owner_id": sets.Set(g => g.OwnerId, (long?)value); break;
            case "name": sets.Set(g => g.Name, (string)value!); break;
            case "description": sets.Set(g => g.Description, (string?)value); break;
            case "features": sets.Set(g => g.Features, (string)value!); break;
            case "icon": sets.Set(g => g.Icon, (string?)value); break;
            case "banner": sets.Set(g => g.Banner, (string?)value); break;
            case "splash": sets.Set(g => g.Splash, (string?)value); break;
            case "discovery_splash": sets.Set(g => g.DiscoverySplash, (string?)value); break;
            case "verification_level": sets.Set(g => g.VerificationLevel, (int?)value); break;
            case "explicit_content_filter": sets.Set(g => g.ExplicitContentFilter, (int?)value); break;
            case "default_message_notifications": sets.Set(g => g.DefaultMessageNotifications, (int?)value); break;
            case "premium_tier": sets.Set(g => g.PremiumTier, (int)value!); break;
            case "afk_timeout": sets.Set(g => g.AfkTimeout, (int?)value); break;
            case "nsfw": sets.Set(g => g.Nsfw, value is true); break;
            case "preferred_locale": sets.Set(g => g.PreferredLocale, (string?)value); break;
            default: throw new AdminAccess.Invalid($"Unknown field: {key}");
        }
    }

    private static long Id(JsonElement value, string field) =>
        value.ValueKind is JsonValueKind.Number or JsonValueKind.String && long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new AdminAccess.Invalid($"{field} must be a user id");

    private static async Task<IResult> Delete(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // Guild.delete() cascades through dbo.tr_guilds_delete, the trigger the public DELETE /guilds/{id} relies on.
        await EfAdminReads.Write(db, tx, ctx => ctx.Guilds.Where(g => g.Id == guildId).ExecuteDeleteAsync(ct));
        await tx.CommitAsync(ct);
        await Publish(http, db, guildId, "GUILD_DELETE", new { id = Snow(guildId) }, ct);
        return Results.NoContent();
        });

    // =========================================================================
    // GET /api/admin/guilds/{guildId}/bans, PUT / DELETE .../bans/{userId}
    // =========================================================================

    private static async Task<IResult> ListBans(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var q = AdminAccess.QueryText(Q(http, "q"), "q") ?? "";
        var after = AdminAccess.QuerySnowflake(Q(http, "after"), "after");
        var limit = AdminAccess.CursorLimit(Q(http, "limit"), 50, 100);
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);

        // "user_id IS DISTINCT FROM executor_id": a ban row whose executor is the banned user is not listed.
        long? exact = null; string? pattern = null;
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^\d{15,20}$")) exact = long.Parse(q, CultureInfo.InvariantCulture);
        // Retained raw: LIKE ... ESCAPE '\' has no helper. JSON_VALUE itself is EF.Functions.JsonValue.
        else if (q.Length > 0) pattern = AdminAccess.LikePattern(q);

        var bans = await EfAdminReads.Read(db, null, ctx =>
            (from b in ctx.Bans.AsNoTracking()
             join u in ctx.Users.AsNoTracking() on b.UserId equals u.Id into users
             from u in users.DefaultIfEmpty()
             where b.GuildId == guildId && (b.ExecutorId == null || b.ExecutorId != b.UserId)
                && (!after.HasValue || b.UserId > after.Value)
                && (!exact.HasValue || b.UserId == exact.Value)
                && (pattern == null || EF.Functions.Like(u.Username, pattern, "\\") || EF.Functions.Like(EF.Functions.JsonValue(u.Data, "$.global_name"), pattern, "\\"))
             orderby b.UserId
             select new BanPage(b.UserId ?? 0, b.Reason, b.ExecutorId, u.Username, u.Discriminator, EF.Functions.JsonValue(u.Data, "$.global_name"), u.Avatar))
            .Take(limit + 1).ToListAsync(ct));

        long? total = null;
        if (q.Length == 0)
            total = await EfAdminReads.Read(db, null, ctx => ctx.Bans.AsNoTracking().LongCountAsync(
                b => b.GuildId == guildId && (b.ExecutorId == null || b.ExecutorId != b.UserId) && (!after.HasValue || b.UserId > after.Value), ct));
        var more = bans.Count > limit;
        var page = more ? bans.Take(limit).ToList() : bans;
        var executors = await Owners(db, page.Where(b => b.Executor.HasValue).Select(b => b.Executor!.Value).Distinct().ToArray(), ct);
        object Summary(long id, string? username, string? discriminator, string? globalName, string? avatar) =>
            username == null ? new { id = Snow(id), username = (string?)null, discriminator = (string?)null, global_name = (string?)null, avatar = (string?)null }
            : new { id = Snow(id), username, discriminator, global_name = globalName, avatar };
        return Results.Json(new
        {
            total,
            next = more ? Snow(page[^1].User) : null,
            bans = page.Select(b => new
            {
                user = Summary(b.User, b.Username, b.Discriminator, b.GlobalName, b.Avatar),
                reason = b.Reason,
                executor = b.Executor.HasValue ? executors.TryGetValue(b.Executor.Value, out var executor) ? executor : Summary(b.Executor.Value, null, null, null, null) : null
            })
        });
        });

    private sealed record BanPage(long User, string? Reason, long? Executor, string? Username, string? Discriminator, string? GlobalName, string? Avatar);

    // loadGuild() in bans/#user_id.ts: the server must exist and the caller must be able to act on the target.
    private static async Task<(long OwnerId, AdminAccess.Access Target)> Target(SqlConnection db, HttpContext http, long guildId, long userId, CancellationToken ct)
    {
        await RequireGuild(db, guildId, ct);
        var owner = await EfAdminReads.Read(db, null, ctx => ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId).Select(g => g.OwnerId).FirstOrDefaultAsync(ct));
        if (!await EfAccountReads.UserExists(http, userId, ct)) throw new AdminAccess.NotFound(10013, "Unknown User");
        var target = await AdminAccess.Of(db, userId, ct);
        var actor = await AdminAccess.ActorAsync(db, ClientCompatibility.UserId(http), ct);
        if (!AdminAccess.CanActOn(actor, target, userId == ClientCompatibility.UserId(http)))
            throw new AdminAccess.Invalid(AdminAccess.ProtectedMessage, 403);
        return (owner ?? 0, target);
    }

    private static async Task<IResult> Ban(long guildId, long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var (owner, _) = await Target(db, http, guildId, userId, ct);
        if (owner == userId) throw new AdminAccess.Invalid("Transfer the server to someone else before banning its owner");
        var actorId = ClientCompatibility.UserId(http);
        if (userId == actorId) throw new AdminAccess.Invalid("You can't ban yourself");
        var reason = Reason(http) ?? (body.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString()!.Trim() : null);
        var days = body.TryGetProperty("delete_message_days", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : 0;
        var seconds = days == 0 ? (body.TryGetProperty("delete_message_seconds", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0) : days * 86400;

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await using (var locked = EfAdminReads.Bound(db, tx))
            if (await locked.Bans.WithHints("UPDLOCK", "HOLDLOCK").AsNoTracking().AnyAsync(b => b.GuildId == guildId && b.UserId == userId, ct))
                throw new AdminAccess.Invalid("This account is already banned from the server", 409);
        var banId = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        await EfAdminReads.Write(db, tx, ctx =>
        {
            ctx.Bans.Add(new Data.Entities.Ban { Id = banId, UserId = userId, GuildId = guildId, ExecutorId = actorId, Reason = reason });
            return ctx.SaveChangesAsync(ct);
        });
        // Remove the account from the server if it is a member (Member.removeFromGuild).
        await EfAdminReads.Write(db, tx, async ctx =>
        {
            await ctx.Members.Where(m => m.GuildId == guildId && m.Id == userId).ExecuteDeleteAsync(ct);
            return await ctx.Guilds.Where(g => g.Id == guildId).ExecuteUpdateAsync(
                s => s.SetProperty(g => g.MemberCount, g => g.MemberCount > 0 ? g.MemberCount - 1 : 0), ct);
        });
        await Audit(db, http, guildId, userId, MemberBanAdd, reason, tx: tx, ct: ct);
        await tx.CommitAsync(ct);

        var user = await Owners(db, [userId], ct);
        await Publish(http, db, guildId, "GUILD_BAN_ADD", new { guild_id = Snow(guildId), user = user.GetValueOrDefault(userId) ?? new { id = Snow(userId) }, delete_message_secs = seconds }, ct);
        return Results.NoContent();
        });

    private static async Task<IResult> Unban(long guildId, long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        await Target(db, http, guildId, userId, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // The ban must exist, and a row whose executor is the banned user itself is not a ban to lift.
        long? executor; bool exists;
        await using (var locked = EfAdminReads.Bound(db, tx))
        {
            var found = await locked.Bans.WithHints("UPDLOCK", "HOLDLOCK").AsNoTracking()
                .Where(b => b.GuildId == guildId && b.UserId == userId).Select(b => new { b.ExecutorId }).FirstOrDefaultAsync(ct);
            exists = found is not null; executor = found?.ExecutorId;
        }
        if (!exists || executor == userId) throw new AdminAccess.NotFound(10026, "This account isn't banned from the server");
        await EfAdminReads.Write(db, tx, ctx => ctx.Bans.Where(b => b.GuildId == guildId && b.UserId == userId).ExecuteDeleteAsync(ct));
        await Audit(db, http, guildId, userId, MemberBanRemove, Reason(http), tx: tx, ct: ct);
        await tx.CommitAsync(ct);
        var user = await Owners(db, [userId], ct);
        await Publish(http, db, guildId, "GUILD_BAN_REMOVE", new { guild_id = Snow(guildId), user = user.GetValueOrDefault(userId) ?? new { id = Snow(userId) } }, ct);
        return Results.NoContent();
        });

    // =========================================================================
    // GET /api/admin/guilds/{guildId}/members, PATCH / DELETE .../members/{userId}
    // =========================================================================

    private static async Task<IResult> ListMembers(long guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        var q = AdminAccess.QueryText(Q(http, "q"), "q") ?? "";
        var after = AdminAccess.QuerySnowflake(Q(http, "after"), "after");
        var limit = AdminAccess.CursorLimit(Q(http, "limit"), 50, 100);
        await using var db = await database.OpenAsync(ct);
        await RequireGuild(db, guildId, ct);
        var owner = await EfAdminReads.Read(db, null, ctx => ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId).Select(g => g.OwnerId).FirstOrDefaultAsync(ct));

        // Oldest account first (member id ascending), page of ids, then the member rows for that page.
        long? exact = null; string? pattern = null;
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^\d{15,20}$")) exact = long.Parse(q, CultureInfo.InvariantCulture);
        // Retained raw: LIKE ... ESCAPE '\' has no helper. JSON_VALUE itself is EF.Functions.JsonValue.
        else if (q.Length > 0) pattern = AdminAccess.LikePattern(q);
        var ids = await EfAdminReads.Read(db, null, ctx =>
            (from m in ctx.Members.AsNoTracking()
             join u in ctx.Users.AsNoTracking() on m.Id equals u.Id
             where m.GuildId == guildId
                && (!after.HasValue || m.Id > after.Value)
                && (!exact.HasValue || m.Id == exact.Value)
                && (pattern == null || EF.Functions.Like(u.Username, pattern, "\\")
                    || EF.Functions.Like(EF.Functions.JsonValue(u.Data, "$.global_name"), pattern, "\\")
                    || EF.Functions.Like(m.Nick, pattern, "\\"))
             orderby m.Id
             select m.Id).Take(limit + 1).ToListAsync(ct));
        var more = ids.Count > limit;
        var page = more ? ids.Take(limit).ToList() : ids;
        long? total = q.Length == 0
            ? await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking().LongCountAsync(m => m.GuildId == guildId, ct))
            : null;

        var rows = page.Count == 0 ? [] : await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking()
            .Where(m => m.GuildId == guildId && page.Contains(m.Id))
            .OrderBy(m => m.Id)
            .Select(m => new { m.Id, m.Nick, m.JoinedAt, m.CommunicationDisabledUntil, m.Pending, m.Index })
            .ToListAsync(ct));

        var users = await Owners(db, page, ct);
        var actor = await AdminAccess.ActorAsync(db, ClientCompatibility.UserId(http), ct);
        var members = new List<object>();
        foreach (var row in rows)
        {
            var roleIds = await EfAdminReads.Read(db, null, ctx =>
                (from mr in ctx.MemberRoles.AsNoTracking()
                 join r in ctx.Roles.AsNoTracking() on mr.RoleId equals r.Id
                 where mr.Index == row.Index
                 orderby r.Position descending
                 select mr.RoleId).ToListAsync(ct));
            var targetAccess = await AdminAccess.Of(db, row.Id, ct);
            var joined = DateTime.SpecifyKind(row.JoinedAt, DateTimeKind.Utc);
            var until = row.CommunicationDisabledUntil is { } raw ? DateTime.SpecifyKind(raw, DateTimeKind.Utc) : (DateTime?)null;
            var timeout = until.HasValue && until.Value > DateTime.UtcNow ? until.Value.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) : null;
            members.Add(new
            {
                id = Snow(row.Id),
                user = users.TryGetValue(row.Id, out var user) ? user : new { id = Snow(row.Id) },
                nick = row.Nick,
                roles = roleIds.Select(Snow).Where(r => r != Snow(guildId)),
                joined_at = joined,
                pending = row.Pending,
                communication_disabled_until = timeout,
                owner = owner == row.Id,
                @protected = !AdminAccess.CanActOn(actor, targetAccess)
            });
        }
        return Results.Json(new { total, next = more ? Snow(page[^1]) : null, members });
        });

    // loadTarget(): the server, then the member, then the staff hierarchy.
    private static async Task<int> RequireMember(SqlConnection db, HttpContext http, long guildId, long userId, CancellationToken ct)
    {
        await Target(db, http, guildId, userId, ct);
        var index = await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking().Where(m => m.GuildId == guildId && m.Id == userId).Select(m => (int?)m.Index).FirstOrDefaultAsync(ct));
        return index ?? throw new AdminAccess.NotFound(10007, "This account isn't a member of the server");
    }

    private static async Task<IResult> PatchMember(long guildId, long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var index = await RequireMember(db, http, guildId, userId, ct);
        if (!body.EnumerateObject().Any()) throw new AdminAccess.Invalid("No fields to update");
        var owner = await EfAdminReads.Read(db, null, ctx => ctx.Guilds.AsNoTracking().Where(g => g.Id == guildId).Select(g => g.OwnerId).FirstOrDefaultAsync(ct));
        var reason = Reason(http);

        var before = new Dictionary<string, object?> { ["nick"] = null, ["communication_disabled_until"] = null };
        var current = await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking().Where(m => m.Index == index)
            .Select(m => new { m.Nick, m.CommunicationDisabledUntil }).FirstOrDefaultAsync(ct));
        if (current != null)
        {
            before["nick"] = current.Nick;
            before["communication_disabled_until"] = current.CommunicationDisabledUntil is { } until
                ? DateTime.SpecifyKind(until, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) : null;
        }
        var rolesBefore = (await EfAdminReads.Read(db, null, ctx => ctx.MemberRoles.AsNoTracking().Where(mr => mr.Index == index).Select(mr => mr.RoleId).ToListAsync(ct)))
            .Select(Snow).Where(r => r != Snow(guildId)).ToList();

        var fields = new Dictionary<string, object?>();
        List<string>? requestedRoles = null;
        foreach (var property in body.EnumerateObject())
        {
            switch (property.Name)
            {
                case "nick": fields["nick"] = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.GetString()!.Trim() is { Length: > 0 } nick ? nick : null; break;
                case "roles":
                    if (property.Value.ValueKind != JsonValueKind.Array) throw new AdminAccess.Invalid("roles must be an array");
                    requestedRoles = property.Value.EnumerateArray().Select(r => Id(r, "roles")).Select(Snow).Where(r => r != Snow(guildId)).Distinct().ToList(); break;
                case "communication_disabled_until":
                    if (property.Value.ValueKind == JsonValueKind.Null) fields["communication_disabled_until"] = null;
                    else if (property.Value.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(property.Value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until))
                    {
                        if (until > DateTimeOffset.UtcNow.AddDays(MaxTimeoutDays) + TimeSpan.FromMinutes(1)) throw new AdminAccess.Invalid("Timeouts can last at most 28 days");
                        if (until > DateTimeOffset.UtcNow)
                        {
                            if (owner == userId) throw new AdminAccess.Invalid("The server owner can't be timed out");
                            // A role granting ADMINISTRATOR ignores timeouts. permissions is a numeric string.
                            var permissions = await EfAdminReads.Read(db, null, ctx =>
                                (from mr in ctx.MemberRoles.AsNoTracking()
                                 join r in ctx.Roles.AsNoTracking() on mr.RoleId equals r.Id
                                 where mr.Index == index
                                 select r.Permissions).ToListAsync(ct));
                            if (permissions.Any(p => (Convert.ToInt64(p, CultureInfo.InvariantCulture) & 8) == 8))
                                throw new AdminAccess.Invalid("Members with the Administrator permission ignore timeouts. Remove the role that grants it first");
                        }
                        fields["communication_disabled_until"] = until > DateTimeOffset.UtcNow ? until.UtcDateTime : null;
                    }
                    else throw new AdminAccess.Invalid("communication_disabled_until must be a date");
                    break;
                default: throw new AdminAccess.Invalid($"Unknown field: {property.Name}");
            }
        }

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        if (fields.Count > 0)
            await EfAdminReads.Update(db, tx, ctx => ctx.Members.Where(m => m.Index == index), s =>
            {
                foreach (var (key, value) in fields) AssignMember(s, key, value);
            }, ct);
        var rolesAfter = rolesBefore;
        if (requestedRoles != null)
        {
            // Every requested role must exist in the server and not be integration-managed.
            foreach (var roleId in requestedRoles.Concat(rolesBefore).Distinct())
            {
                long parsed = long.Parse(roleId, CultureInfo.InvariantCulture);
                var managed = await EfAdminReads.Read(db, tx, ctx => ctx.Roles.AsNoTracking().Where(r => r.GuildId == guildId && r.Id == parsed).Select(r => (bool?)r.Managed).FirstOrDefaultAsync(ct));
                if (managed is not bool flag) throw new AdminAccess.Invalid($"These roles aren't in the server: {roleId}");
                if (flag && requestedRoles.Contains(roleId) != rolesBefore.Contains(roleId)) throw new AdminAccess.Invalid("Integration-managed roles must be changed through their integration");
            }
            foreach (var roleId in requestedRoles.Except(rolesBefore))
            {
                var parsed = long.Parse(roleId, CultureInfo.InvariantCulture);
                await EfAdminReads.Write(db, tx, ctx => { ctx.MemberRoles.Add(new Data.Entities.MemberRole { Index = index, RoleId = parsed }); return ctx.SaveChangesAsync(ct); });
            }
            foreach (var roleId in rolesBefore.Except(requestedRoles))
            {
                var parsed = long.Parse(roleId, CultureInfo.InvariantCulture);
                await EfAdminReads.Write(db, tx, ctx => ctx.MemberRoles.Where(mr => mr.Index == index && mr.RoleId == parsed).ExecuteDeleteAsync(ct));
            }
            rolesAfter = requestedRoles;
        }
        // The audit entries the public route writes for the same changes.
        var after = new Dictionary<string, object?> { ["nick"] = fields.TryGetValue("nick", out var n) ? n : before["nick"] };
        if (fields.TryGetValue("communication_disabled_until", out var timeoutValue))
            after["communication_disabled_until"] = timeoutValue is DateTime t ? t.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) : null;
        else after["communication_disabled_until"] = before["communication_disabled_until"];
        var changes = Diff(before, after, ["nick", "communication_disabled_until"]);
        if (changes.Count > 0) await Audit(db, http, guildId, userId, MemberUpdate, reason, changes, tx, ct);
        var added = rolesAfter.Where(r => !rolesBefore.Contains(r)).ToList();
        var removed = rolesBefore.Where(r => !rolesAfter.Contains(r)).ToList();
        if (added.Count > 0 || removed.Count > 0)
        {
            var roleChanges = await RoleChanges(db, guildId, added, removed, tx, ct);
            await Audit(db, http, guildId, userId, MemberRoleUpdate, reason, roleChanges, tx, ct);
        }
        await tx.CommitAsync(ct);

        var user = await Owners(db, [userId], ct);
        await Publish(http, db, guildId, "GUILD_MEMBER_UPDATE", new { id = Snow(userId), guild_id = Snow(guildId), user = user.GetValueOrDefault(userId) ?? new { id = Snow(userId) }, roles = rolesAfter }, ct);
        var finalTimeout = after["communication_disabled_until"] as string;
        return Results.Json(new { id = Snow(userId), nick = after["nick"], roles = rolesAfter, communication_disabled_until = finalTimeout });
        });


    private static void AssignMember(EfAdminReads.Sets<Data.Entities.Member> sets, string key, object? value)
    {
        switch (key)
        {
            case "nick": sets.Set(m => m.Nick, (string?)value); break;
            case "communication_disabled_until": sets.Set(m => m.CommunicationDisabledUntil, (DateTime?)value); break;
            default: throw new AdminAccess.Invalid($"Unknown field: {key}");
        }
    }

    private static List<object> Diff(Dictionary<string, object?> before, Dictionary<string, object?> after, string[] keys)
    {
        var changes = new List<object>();
        foreach (var key in keys)
            if (!Equals(before.GetValueOrDefault(key)?.ToString(), after.GetValueOrDefault(key)?.ToString()))
                changes.Add(new { key, old_value = before.GetValueOrDefault(key), new_value = after.GetValueOrDefault(key) });
        return changes;
    }

    private static async Task<object> RoleChanges(SqlConnection db, long guildId, List<string> added, List<string> removed, SqlTransaction? tx, CancellationToken ct)
    {
        var names = new Dictionary<string, string?>();
        foreach (var roleId in added.Concat(removed).Distinct())
        {
            var parsed = long.Parse(roleId, CultureInfo.InvariantCulture);
            names[roleId] = await EfAdminReads.Read(db, tx, ctx => ctx.Roles.AsNoTracking().Where(r => r.GuildId == guildId && r.Id == parsed).Select(r => r.Name).FirstOrDefaultAsync(ct));
        }
        var changes = new List<object>();
        if (added.Count > 0) changes.Add(new { key = "$add", new_value = added.Select(r => new { id = r, name = names.GetValueOrDefault(r) }) });
        if (removed.Count > 0) changes.Add(new { key = "$remove", new_value = removed.Select(r => new { id = r, name = names.GetValueOrDefault(r) }) });
        return changes;
    }

    private static async Task<IResult> RemoveMember(long guildId, long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var (owner, _) = await Target(db, http, guildId, userId, ct);
        // A member row must exist (member_roles cascade from dbo.members).
        if (!await EfAdminReads.Read(db, null, ctx => ctx.Members.AsNoTracking().AnyAsync(m => m.GuildId == guildId && m.Id == userId, ct)))
            throw new AdminAccess.NotFound(10007, "This account isn't a member of the server");
        if (owner == userId) throw new AdminAccess.Invalid("Transfer the server to someone else before removing its owner");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await EfAdminReads.Write(db, tx, async ctx =>
        {
            await ctx.Members.Where(m => m.GuildId == guildId && m.Id == userId).ExecuteDeleteAsync(ct);
            return await ctx.Guilds.Where(g => g.Id == guildId).ExecuteUpdateAsync(
                s => s.SetProperty(g => g.MemberCount, g => g.MemberCount > 0 ? g.MemberCount - 1 : 0), ct);
        });
        await Audit(db, http, guildId, userId, MemberKick, Reason(http), tx: tx, ct: ct);
        await tx.CommitAsync(ct);
        var user = await Owners(db, [userId], ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(userId, "GUILD_DELETE", new { id = Snow(guildId) });
        await Publish(http, db, guildId, "GUILD_MEMBER_REMOVE", new { guild_id = Snow(guildId), user = user.GetValueOrDefault(userId) ?? new { id = Snow(userId) } }, ct);
        return Results.NoContent();
        });
}
