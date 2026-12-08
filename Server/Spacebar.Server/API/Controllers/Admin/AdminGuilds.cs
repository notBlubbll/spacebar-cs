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
        await using var cmd = AccountSql.Command(db, "SELECT 1 FROM dbo.guilds WHERE id = @g;", null, ("g", guildId));
        if (await cmd.ExecuteScalarAsync(ct) is null) throw new AdminAccess.NotFound(10004, "Unknown server");
    }

    private static async Task Publish(HttpContext http, SqlConnection db, long guildId, string name, object payload, CancellationToken ct)
    {
        // The same recipient rule Community/Request.Publish applies: every member of the guild.
        var members = new List<long>();
        await using (var cmd = AccountSql.Command(db, "SELECT id FROM dbo.members WHERE guild_id = @g;", null, ("g", guildId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) members.Add(reader.GetInt64(0));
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
        var id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        await using var cmd = AccountSql.Command(db, """
            INSERT dbo.audit_logs (id, guild_id, target_id, user_id, action_type, changes, options, reason)
            VALUES (@id, @g, NULL, @u, @action, @changes, CASE WHEN @t IS NULL THEN NULL ELSE JSON_MODIFY('{}', '$._target', @t) END, @reason);
            """, tx, ("id", id), ("g", Snow(guildId)), ("t", target?.ToString(CultureInfo.InvariantCulture)), ("u", ClientCompatibility.UserId(http)),
            ("action", action), ("changes", JsonSerializer.Serialize(changes ?? Array.Empty<object>())), ("reason", reason));
        await cmd.ExecuteNonQueryAsync(ct);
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

        var where = ""; var parameters = new List<(string, object?)>();
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^\d{15,20}$"))
        {
            if (!long.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var exact)) throw new AdminAccess.Invalid("The server id is outside the supported range");
            where = " WHERE g.id = @exact"; parameters.Add(("exact", exact));
        }
        else if (q.Length > 0) { where = " WHERE g.name LIKE @q ESCAPE '\\'"; parameters.Add(("q", AdminAccess.LikePattern(q))); }

        var orderBy = " ORDER BY " + string.Join(", ", order.Select(c => $"{c.Column} {(c.Descending ? "DESC" : "ASC")}"));
        var pageSql = "SELECT g.id, g.name, g.icon, g.owner_id, g.features, g.description, CONVERT(bigint, COALESCE(g.member_count, 0)) AS member_count FROM dbo.guilds g" + where;
        if (after != null)
        {
            pageSql += (where.Length > 0 ? " AND " : " WHERE ") + "(" + AdminAccess.Keyset(order) + ")";
            for (int i = 0; i < after.Count; i++) parameters.Add(($"k{i}", Convert.ToInt64(after[i], CultureInfo.InvariantCulture)));
        }
        pageSql += orderBy + " OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY;";

        await using var db = await database.OpenAsync(ct);
        var rows = new List<(long Id, string Name, string? Icon, long? Owner, string Features, string? Description, long Members)>();
        await using (var cmd = AccountSql.Command(db, pageSql, null, [.. parameters, ("offset", offset), ("limit", limit + 1)]))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                long id = reader.GetInt64(0);
                string name = reader.GetString(1);
                string? icon = reader.IsDBNull(2) ? null : reader.GetString(2);
                long? ownerId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                string features = reader.GetString(4);
                string? description = reader.IsDBNull(5) ? null : reader.GetString(5);
                long memberCount = reader.GetInt64(6);
                rows.Add((id, name, icon, ownerId, features, description, memberCount));
            }
        long total;
        // The count ignores the keyset parameters (@k0, @k1...): only the base filter applies.
        var baseParameters = parameters.Where(p => !(p.Item1.Length >= 2 && p.Item1[0] == 'k' && char.IsDigit(p.Item1[1]))).ToArray();
        await using (var count = AccountSql.Command(db, "SELECT COUNT_BIG(*) FROM dbo.guilds g" + where, null, baseParameters))
            total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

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
            var names = string.Join(',', guildIds.Select((_, i) => $"@g{i}"));
            await using var cmd = AccountSql.Command(db, $"SELECT guild_id, COUNT_BIG(*) FROM dbo.members WHERE guild_id IN ({names}) GROUP BY guild_id;",
                null, guildIds.Select((id, i) => ($"g{i}", (object?)id)).ToArray());
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) memberCounts[reader.GetInt64(0)] = reader.GetInt64(1);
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
        var names = string.Join(',', ids.Select((_, i) => $"@u{i}"));
        await using var cmd = AccountSql.Command(db, $"SELECT id, username, discriminator, JSON_VALUE(data, '$.global_name'), avatar FROM dbo.users WHERE id IN ({names});",
            tx, ids.Select((id, i) => ($"u{i}", (object?)id)).ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            result[reader.GetInt64(0)] = new
            {
                id = Snow(reader.GetInt64(0)), username = reader.GetString(1), discriminator = reader.GetString(2),
                global_name = reader.IsDBNull(3) ? null : reader.GetString(3), avatar = reader.IsDBNull(4) ? null : reader.GetString(4)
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
        GuildRow guild;
        await using (var cmd = AccountSql.Command(db, """
            SELECT id, name, icon, banner, description, owner_id, features, verification_level, nsfw, premium_tier, splash, discovery_splash,
                explicit_content_filter, default_message_notifications, preferred_locale, afk_timeout
            FROM dbo.guilds WHERE id = @g;
            """, tx, ("g", guildId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new AdminAccess.NotFound(10004, "Unknown server");
            string? S(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            int? I(int i) => reader.IsDBNull(i) ? null : reader.GetInt32(i);
            guild = new(reader.GetInt64(0), reader.GetString(1), S(2), S(3), S(4), reader.IsDBNull(5) ? null : reader.GetInt64(5), reader.GetString(6), I(7), reader.GetBoolean(8),
                I(9), S(10), S(11), I(12), I(13), S(14), I(15));
        }
        long members = 0, channels = 0;
        await using (var cmd = AccountSql.Command(db, "SELECT (SELECT COUNT_BIG(*) FROM dbo.members WHERE guild_id = @g), (SELECT COUNT_BIG(*) FROM dbo.channels WHERE guild_id = @g);", tx, ("g", guildId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { members = reader.GetInt64(0); channels = reader.GetInt64(1); }
        object? owner = null;
        if (guild.OwnerId.HasValue) owner = (await Owners(db, [guild.OwnerId.Value], tx, ct)).TryGetValue(guild.OwnerId.Value, out var value) ? value : new { id = Snow(guild.OwnerId.Value) };
        return (guild, members, channels, owner);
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
                    // The new owner must be a member of the server.
                    await using (var member = AccountSql.Command(db, "SELECT 1 FROM dbo.members WITH (UPDLOCK, HOLDLOCK) WHERE guild_id = @g AND id = @u;", tx, ("g", guildId), ("u", owner)))
                        if (await member.ExecuteScalarAsync(ct) is null) throw new AdminAccess.Invalid("The new owner must be a member of the server");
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
        {
            var setters = string.Join(", ", fields.Keys.Select(k => $"[{k}] = @{k}"));
            await using (var update = AccountSql.Command(db, $"UPDATE dbo.guilds SET {setters} WHERE id = @g;", tx, [.. fields.Select(p => (p.Key, p.Value)), ("g", guildId)]))
                await update.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        var described = await Describe(db, guildId, ct);
        await Publish(http, db, guildId, "GUILD_UPDATE", new { id = Snow(guildId) }, ct);
        return Results.Json(Project(described.Guild, described.Members, described.Channels, described.Owner));
        });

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
        await using (var delete = AccountSql.Command(db, "DELETE FROM dbo.guilds WHERE id = @g;", tx, ("g", guildId)))
            await delete.ExecuteNonQueryAsync(ct);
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
        var where = "b.guild_id = @g AND (b.executor_id IS NULL OR b.executor_id <> b.user_id)";
        var parameters = new List<(string, object?)> { ("g", guildId), ("limit", limit + 1) };
        if (after.HasValue) { where += " AND b.user_id > @after"; parameters.Add(("after", after.Value)); }
        var countable = where;
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^\d{15,20}$")) { where += " AND b.user_id = @exact"; parameters.Add(("exact", long.Parse(q, CultureInfo.InvariantCulture))); }
        else if (q.Length > 0) { where += " AND (u.username LIKE @q ESCAPE '\\' OR JSON_VALUE(u.data, '$.global_name') LIKE @q ESCAPE '\\')"; parameters.Add(("q", AdminAccess.LikePattern(q))); }

        var bans = new List<(long User, string? Reason, long? Executor, string? Username, string? Discriminator, string? GlobalName, string? Avatar)>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT TOP (@limit) b.user_id, b.reason, b.executor_id, u.username, u.discriminator, JSON_VALUE(u.data, '$.global_name'), u.avatar
            FROM dbo.bans b LEFT JOIN dbo.users u ON u.id = b.user_id
            """ + " WHERE " + where + " ORDER BY b.user_id;", null, parameters.ToArray()))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                bans.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));

        long? total = null;
        if (q.Length == 0)
        {
            await using (var count = AccountSql.Command(db, "SELECT COUNT_BIG(*) FROM dbo.bans b WHERE " + countable + ";", null, ("g", guildId)))
                total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }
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

    // loadGuild() in bans/#user_id.ts: the server must exist and the caller must be able to act on the target.
    private static async Task<(long OwnerId, AdminAccess.Access Target)> Target(SqlConnection db, HttpContext http, long guildId, long userId, CancellationToken ct)
    {
        await RequireGuild(db, guildId, ct);
        long? owner;
        await using (var cmd = AccountSql.Command(db, "SELECT owner_id FROM dbo.guilds WHERE id = @g;", null, ("g", guildId)))
            owner = await cmd.ExecuteScalarAsync(ct) as long?;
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
        await using (var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.bans WITH (UPDLOCK, HOLDLOCK) WHERE guild_id = @g AND user_id = @u;", tx, ("g", guildId), ("u", userId)))
            if (await exists.ExecuteScalarAsync(ct) is not null) throw new AdminAccess.Invalid("This account is already banned from the server", 409);
        await using (var insert = AccountSql.Command(db, "INSERT INTO dbo.bans (id, user_id, guild_id, executor_id, reason) VALUES (@id, @u, @g, @e, @r);", tx,
            ("id", http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next()), ("u", userId), ("g", guildId), ("e", actorId), ("r", reason)))
            await insert.ExecuteNonQueryAsync(ct);
        // Remove the account from the server if it is a member (Member.removeFromGuild).
        await using (var remove = AccountSql.Command(db, """
            DELETE FROM dbo.members WHERE guild_id = @g AND id = @u;
            UPDATE dbo.guilds SET member_count = CASE WHEN member_count > 0 THEN member_count - 1 ELSE 0 END WHERE id = @g;
            """, tx, ("g", guildId), ("u", userId)))
            await remove.ExecuteNonQueryAsync(ct);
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
        long? executor = null; bool exists = false;
        await using (var found = AccountSql.Command(db, "SELECT executor_id FROM dbo.bans WITH (UPDLOCK, HOLDLOCK) WHERE guild_id = @g AND user_id = @u;", tx, ("g", guildId), ("u", userId)))
        await using (var reader = await found.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { exists = true; executor = reader.IsDBNull(0) ? null : reader.GetInt64(0); }
        if (!exists || executor == userId) throw new AdminAccess.NotFound(10026, "This account isn't banned from the server");
        await using (var delete = AccountSql.Command(db, "DELETE FROM dbo.bans WHERE guild_id = @g AND user_id = @u;", tx, ("g", guildId), ("u", userId)))
            await delete.ExecuteNonQueryAsync(ct);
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
        long? owner;
        await using (var cmd = AccountSql.Command(db, "SELECT owner_id FROM dbo.guilds WHERE id = @g;", null, ("g", guildId)))
            owner = await cmd.ExecuteScalarAsync(ct) as long?;

        // Oldest account first (member id ascending), page of ids, then the member rows for that page.
        var where = "m.guild_id = @g"; var parameters = new List<(string, object?)> { ("g", guildId), ("limit", limit + 1) };
        if (after.HasValue) { where += " AND m.id > @after"; parameters.Add(("after", after.Value)); }
        if (System.Text.RegularExpressions.Regex.IsMatch(q, @"^\d{15,20}$")) { where += " AND m.id = @exact"; parameters.Add(("exact", long.Parse(q, CultureInfo.InvariantCulture))); }
        else if (q.Length > 0)
        {
            where += " AND (u.username LIKE @q ESCAPE '\\' OR JSON_VALUE(u.data, '$.global_name') LIKE @q ESCAPE '\\' OR m.nick LIKE @q ESCAPE '\\')";
            parameters.Add(("q", AdminAccess.LikePattern(q)));
        }
        var ids = new List<long>();
        await using (var cmd = AccountSql.Command(db, "SELECT TOP (@limit) m.id FROM dbo.members m JOIN dbo.users u ON u.id = m.id WHERE " + where + " ORDER BY m.id;", null, parameters.ToArray()))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        var more = ids.Count > limit;
        var page = more ? ids.Take(limit).ToList() : ids;
        long? total = null;
        if (q.Length == 0)
        {
            await using (var count = AccountSql.Command(db, "SELECT COUNT_BIG(*) FROM dbo.members WHERE guild_id = @g;", null, ("g", guildId)))
                total = Convert.ToInt64(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        var rows = new List<(long Id, string? Nick, DateTime? Joined, DateTime? Timeout, bool Pending, int Index)>();
        if (page.Count > 0)
        {
            var names = string.Join(',', page.Select((_, i) => $"@m{i}"));
            await using (var cmd = AccountSql.Command(db, """
                SELECT m.id, m.nick, m.joined_at, m.communication_disabled_until, m.pending, m.[index] FROM dbo.members m
                """ + $" WHERE m.guild_id = @g AND m.id IN ({names}) ORDER BY m.id;", null, [.. page.Select((id, i) => ($"m{i}", (object?)id)), ("g", guildId)]))
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                        reader.IsDBNull(3) ? null : DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc), reader.GetBoolean(4), reader.GetInt32(5)));
        }
        var users = await Owners(db, page, ct);
        var actor = await AdminAccess.ActorAsync(db, ClientCompatibility.UserId(http), ct);
        var members = new List<object>();
        foreach (var row in rows)
        {
            var roleIds = new List<string>();
            await using (var roles = AccountSql.Command(db, "SELECT mr.role_id FROM dbo.member_roles mr JOIN dbo.roles r ON r.id = mr.role_id WHERE mr.[index] = @i ORDER BY r.position DESC;", null, ("i", row.Index)))
            await using (var reader = await roles.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) roleIds.Add(Snow(reader.GetInt64(0)));
            var targetAccess = await AdminAccess.Of(db, row.Id, ct);
            var timeout = row.Timeout.HasValue && row.Timeout.Value > DateTime.UtcNow ? row.Timeout.Value.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture) : null;
            members.Add(new
            {
                id = Snow(row.Id),
                user = users.TryGetValue(row.Id, out var user) ? user : new { id = Snow(row.Id) },
                nick = row.Nick,
                roles = roleIds.Where(r => r != Snow(guildId)),
                joined_at = row.Joined,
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
        await using (var cmd = AccountSql.Command(db, "SELECT [index] FROM dbo.members WHERE guild_id = @g AND id = @u;", null, ("g", guildId), ("u", userId)))
            return await cmd.ExecuteScalarAsync(ct) is int index ? index : throw new AdminAccess.NotFound(10007, "This account isn't a member of the server");
    }

    private static async Task<IResult> PatchMember(long guildId, long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        await AdminAccess.Guard(async () =>
        {
        await using var db = await database.OpenAsync(ct);
        var index = await RequireMember(db, http, guildId, userId, ct);
        if (!body.EnumerateObject().Any()) throw new AdminAccess.Invalid("No fields to update");
        long? owner;
        await using (var cmd = AccountSql.Command(db, "SELECT owner_id FROM dbo.guilds WHERE id = @g;", null, ("g", guildId)))
            owner = await cmd.ExecuteScalarAsync(ct) as long?;
        var reason = Reason(http);

        var before = new Dictionary<string, object?> { ["nick"] = null, ["communication_disabled_until"] = null };
        var rolesBefore = new List<string>();
        await using (var read = AccountSql.Command(db, "SELECT nick, communication_disabled_until FROM dbo.members WHERE [index] = @i;", null, ("i", index)))
        await using (var reader = await read.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct))
            {
                before["nick"] = reader.IsDBNull(0) ? null : reader.GetString(0);
                before["communication_disabled_until"] = reader.IsDBNull(1) ? null : DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            }
        await using (var roles = AccountSql.Command(db, "SELECT mr.role_id FROM dbo.member_roles mr WHERE mr.[index] = @i;", null, ("i", index)))
        await using (var reader = await roles.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rolesBefore.Add(Snow(reader.GetInt64(0)));
        rolesBefore = rolesBefore.Where(r => r != Snow(guildId)).ToList();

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
                            // A role granting ADMINISTRATOR ignores timeouts.
                            await using (var admin = AccountSql.Command(db, """
                                SELECT TOP (1) 1 FROM dbo.member_roles mr JOIN dbo.roles r ON r.id = mr.role_id
                                WHERE mr.[index] = @i AND (CONVERT(bigint, r.permissions) & 8) = 8;
                                """, null, ("i", index)))
                                if (await admin.ExecuteScalarAsync(ct) is not null) throw new AdminAccess.Invalid("Members with the Administrator permission ignore timeouts. Remove the role that grants it first");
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
        {
            var setters = string.Join(", ", fields.Keys.Select(k => $"[{k}] = @{k}"));
            await using (var update = AccountSql.Command(db, $"UPDATE dbo.members SET {setters} WHERE [index] = @i;", tx, [.. fields.Select(p => (p.Key, p.Value)), ("i", index)]))
                await update.ExecuteNonQueryAsync(ct);
        }
        var rolesAfter = rolesBefore;
        if (requestedRoles != null)
        {
            // Every requested role must exist in the server and not be integration-managed.
            foreach (var roleId in requestedRoles.Concat(rolesBefore).Distinct())
            {
                long parsed = long.Parse(roleId, CultureInfo.InvariantCulture);
                await using (var role = AccountSql.Command(db, "SELECT managed FROM dbo.roles WHERE guild_id = @g AND id = @r;", tx, ("g", guildId), ("r", parsed)))
                    if (await role.ExecuteScalarAsync(ct) is not bool managed) throw new AdminAccess.Invalid($"These roles aren't in the server: {roleId}");
                    else if (managed && requestedRoles.Contains(roleId) != rolesBefore.Contains(roleId)) throw new AdminAccess.Invalid("Integration-managed roles must be changed through their integration");
            }
            foreach (var roleId in requestedRoles.Except(rolesBefore))
                await using (var add = AccountSql.Command(db, "INSERT INTO dbo.member_roles ([index], role_id) VALUES (@i, @r);", tx, ("i", index), ("r", long.Parse(roleId, CultureInfo.InvariantCulture))))
                    await add.ExecuteNonQueryAsync(ct);
            foreach (var roleId in rolesBefore.Except(requestedRoles))
                await using (var remove = AccountSql.Command(db, "DELETE FROM dbo.member_roles WHERE [index] = @i AND role_id = @r;", tx, ("i", index), ("r", long.Parse(roleId, CultureInfo.InvariantCulture))))
                    await remove.ExecuteNonQueryAsync(ct);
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
            await using (var cmd = AccountSql.Command(db, "SELECT name FROM dbo.roles WHERE guild_id = @g AND id = @r;", tx, ("g", guildId), ("r", long.Parse(roleId, CultureInfo.InvariantCulture))))
                names[roleId] = await cmd.ExecuteScalarAsync(ct) as string;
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
        await using (var member = AccountSql.Command(db, "SELECT 1 FROM dbo.members WHERE guild_id = @g AND id = @u;", null, ("g", guildId), ("u", userId)))
            if (await member.ExecuteScalarAsync(ct) is null) throw new AdminAccess.NotFound(10007, "This account isn't a member of the server");
        if (owner == userId) throw new AdminAccess.Invalid("Transfer the server to someone else before removing its owner");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var delete = AccountSql.Command(db, """
            DELETE FROM dbo.members WHERE guild_id = @g AND id = @u;
            UPDATE dbo.guilds SET member_count = CASE WHEN member_count > 0 THEN member_count - 1 ELSE 0 END WHERE id = @g;
            """, tx, ("g", guildId), ("u", userId)))
            await delete.ExecuteNonQueryAsync(ct);
        await Audit(db, http, guildId, userId, MemberKick, Reason(http), tx: tx, ct: ct);
        await tx.CommitAsync(ct);
        var user = await Owners(db, [userId], ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(userId, "GUILD_DELETE", new { id = Snow(guildId) });
        await Publish(http, db, guildId, "GUILD_MEMBER_REMOVE", new { guild_id = Snow(guildId), user = user.GetValueOrDefault(userId) ?? new { id = Snow(userId) } }, ct);
        return Results.NoContent();
        });
}
