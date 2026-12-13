// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 admin API subset owned by this slice:
// users admin (sessions+logout, password-reset, violations CRUD, mfa delete, badge-overrides,
// pride-badges, staff-roles PUT, widgets, invites+disable-branch, customization-audit), instance
// invites (CRUD + :code/revoke), experiments (GET/PUT catalog + rollout + rollout/:name/users),
// settings (GET/PATCH instance config over API). Ported from discord-oss src/api/routes/admin/**.
//
// Auth convention mirrors Admin/StaffEndpoints.cs and Protocol/BadgeEndpoints.cs: a session filter
// (InstanceEndpoints.RequireSession) plus a rights-bit filter returning {code:50013,message:"Missing
// Permissions"} (403) on failure. The bit numbers here follow src/util/util/Rights.ts AND the default
// staff_roles seeded by Database/0005_discord_oss_features.sql (Admin role = bits 2,3,7,49,51-56) --
// NOT the local constants StaffEndpoints.cs (bit 46) / BadgeEndpoints.cs (bit 23) use, which predate
// or diverge from that seed data; today only the OPERATOR escape hatch (bit 0) actually grants those
// two files' surfaces to the seeded non-operator roles. New endpoints here use the numbering that
// agrees with the seeded roles so VIEW_USERS/MODERATE_USERS/etc. staff actually work as assigned.
using System.Buffers.Binary;
using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class AdminUsersAndConfig
{
    public static void MapAdminUsersAndConfig(this WebApplication app)
    {
        MapUsersAdmin(app);
        MapInstanceInvitesAdmin(app);
        MapExperimentsAdmin(app);
        MapSettingsAdmin(app);
    }

    private const long OperatorRight = 1L << 0;
    private const long ManageUsersRight = 1L << 7;
    private const long ViewUsersRight = 1L << 51;
    private const long ModerateUsersRight = 1L << 52;
    private const long ViewModerationRight = 1L << 53;
    private const long SupportUsersRight = 1L << 54;
    private const long ManageStaffRight = 1L << 55;
    private const long StaffMask = OperatorRight | (1L << 2) | (1L << 3) | ManageUsersRight | (1L << 9) | (1L << 42) | (1L << 50) | ViewUsersRight | ModerateUsersRight | ViewModerationRight | SupportUsersRight | ManageStaffRight | (1L << 56);

    private sealed record StaffAccess(long Raw, long Effective, int? Position);

    private static async Task<StaffAccess> Access(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT u.rights,r.rights,r.position FROM dbo.users u
            LEFT JOIN dbo.staff_role_members m ON m.user_id=u.id
            LEFT JOIN dbo.staff_roles r ON r.id=m.role_id WHERE u.id=@id;
            """, null, ("id", id));
        long raw = 0, granted = 0;
        int? position = null;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            raw = reader.GetInt64(0);
            if (reader.IsDBNull(1)) continue;
            granted |= reader.GetInt64(1) & ~OperatorRight;
            position = Math.Max(position ?? int.MinValue, reader.GetInt32(2));
        }
        return new(raw, raw | granted, position);
    }

    private static Func<EndpointFilterInvocationContext, EndpointFilterDelegate, ValueTask<object?>> RequireRight(long bit) => async (context, next) =>
    {
        var http = context.HttpContext;
        var userId = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var actor = await Access(db, userId, http.RequestAborted);
        if ((actor.Effective & OperatorRight) != 0) return await next(context);
        if ((actor.Effective & bit) == 0)
            return Results.Json(new { code = 50013, message = "Missing Permissions" }, statusCode: 403);
        if (long.TryParse(http.Request.RouteValues["userId"]?.ToString(), out var targetId) && targetId != userId)
        {
            var target = await Access(db, targetId, http.RequestAborted);
            if ((target.Raw & StaffMask) != 0 || (actor.Position ?? 0) <= (target.Position ?? -1))
                return ForbiddenError(50013, "You can't act on staff at or above your own role.");
            if (bit == SupportUsersRight && (http.Request.Path.Value!.EndsWith("/password-reset", StringComparison.OrdinalIgnoreCase) || HttpMethods.IsDelete(http.Request.Method)) &&
                (target.Effective & StaffMask & ~actor.Effective) != 0)
                return ForbiddenError(50013, "You can't reset sign-in for staff with rights you don't have.");
        }
        http.Items[typeof(StaffAccess)] = actor;
        return await next(context);
    };

    private static IResult NotFoundError(int code, string message) => Results.Json(new { code, message }, statusCode: 404);
    private static IResult BadRequestError(int code, string message) => Results.Json(new { code, message }, statusCode: 400);
    private static IResult ForbiddenError(int code, string message) => Results.Json(new { code, message }, statusCode: 403);

    private static readonly DateTime PermanentExpiry = new(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // =========================================================================================
    // Users admin: /api/admin/users/{userId}/*
    // =========================================================================================

    private static void MapUsersAdmin(WebApplication app)
    {
        var group = app.MapGroup("/api/admin/users/{userId:long}").AddEndpointFilter(InstanceEndpoints.RequireSession);

        group.MapGet("/sessions", GetUserSessions).AddEndpointFilter(RequireRight(ViewUsersRight));
        group.MapPost("/sessions/logout", LogoutUserSessions).AddEndpointFilter(RequireRight(SupportUsersRight));
        group.MapPost("/password-reset", PasswordResetUser).AddEndpointFilter(RequireRight(SupportUsersRight));
        group.MapGet("/violations", GetViolations).AddEndpointFilter(RequireRight(ViewModerationRight));
        group.MapPost("/violations", CreateViolation).AddEndpointFilter(RequireRight(ModerateUsersRight));
        group.MapPatch("/violations/{violationId:long}", UpdateViolation).AddEndpointFilter(RequireRight(ModerateUsersRight));
        group.MapDelete("/violations/{violationId:long}", DeleteViolation).AddEndpointFilter(RequireRight(ModerateUsersRight));
        group.MapDelete("/mfa", ResetUserMfa).AddEndpointFilter(RequireRight(SupportUsersRight));
        group.MapGet("/badge-overrides", GetBadgeOverrides).AddEndpointFilter(RequireRight(ViewUsersRight));
        group.MapPatch("/badge-overrides", PatchBadgeOverrides).AddEndpointFilter(RequireRight(ManageUsersRight));
        group.MapGet("/pride-badges", GetPrideBadgesAdmin).AddEndpointFilter(RequireRight(ViewUsersRight));
        group.MapPatch("/pride-badges", PatchPrideBadgesAdmin).AddEndpointFilter(RequireRight(ManageUsersRight));
        group.MapPut("/staff-roles", PutStaffRoles).AddEndpointFilter(RequireRight(ManageStaffRight));
        group.MapGet("/widgets", GetWidgets).AddEndpointFilter(RequireRight(ViewUsersRight));
        group.MapPut("/widgets", PutWidgets).AddEndpointFilter(RequireRight(ManageUsersRight));
        group.MapGet("/invites", GetUserInvitesOverview).AddEndpointFilter(RequireRight(ViewUsersRight));
        group.MapPatch("/invites", PatchUserInvitesBonus).AddEndpointFilter(RequireRight(ManageUsersRight));
        group.MapPost("/invites/disable-branch", DisableInviteBranch).AddEndpointFilter(RequireRight(ModerateUsersRight));
        group.MapGet("/customization-audit", GetCustomizationAudit).AddEndpointFilter(RequireRight(ViewUsersRight));
    }

    // --- sessions + logout ---

    private static async Task<IResult> GetUserSessions(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        await using var db = await database.OpenAsync(ct);
        // EF twin of the session scan. COALESCE(last_seen, created_at) DESC is last_seen ?? created_at;
        // client_info/client_status stay deserialized JSON and timestamps stay unspecified-kind DateTimes.
        var rows = await EfAccountReads.Bound(db).Sessions.AsNoTracking()
            .Where(s => s.UserId == userId)
            .OrderByDescending(s => s.LastSeen ?? s.CreatedAt)
            .Select(s => new { s.SessionId, s.Status, s.ClientInfo, s.ClientStatus, s.IsAdminSession, s.CreatedAt, s.LastSeen, s.LastSeenIp, s.LastSeenLocation, s.SessionNickname })
            .ToListAsync(ct);
        var sessions = rows.Select(s => new
        {
            id = s.SessionId,
            status = s.Status,
            client_info = JsonSerializer.Deserialize<JsonElement>(s.ClientInfo),
            client_status = JsonSerializer.Deserialize<JsonElement>(s.ClientStatus),
            is_admin_session = s.IsAdminSession,
            created_at = (DateTime?)s.CreatedAt,
            last_seen = s.LastSeen,
            last_seen_ip = s.LastSeenIp,
            // IpHash.ts ipFingerprint: first 10 digest characters, never the full persisted hash.
            last_seen_ip_fingerprint = IpIdentity.Fingerprint(s.LastSeenIp),
            last_seen_location = s.LastSeenLocation,
            nickname = s.SessionNickname
        }).ToList();
        return Results.Json(sessions);
    }

    private static async Task<IResult> LogoutUserSessions(long userId, JsonElement? body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        if (body.HasValue && body.Value.ValueKind != JsonValueKind.Object) return BadRequestError(50035, "Expected an object");
        string? ids = null;
        if (body is { } b && b.TryGetProperty("session_ids", out var arr))
        {
            if (arr.ValueKind != JsonValueKind.Array || arr.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                return BadRequestError(50035, "session_ids must be a list of strings");
            ids = arr.GetRawText();
        }

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var removed = new List<string>();
        await using (var del = AccountSql.Command(db, """
            DELETE FROM dbo.sessions OUTPUT deleted.session_id WHERE user_id=@id AND
                (@ids IS NULL OR session_id IN (SELECT [value] FROM OPENJSON(@ids)));
            IF @ids IS NULL UPDATE dbo.users SET data=JSON_MODIFY(data,'$.valid_tokens_since',CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z') WHERE id=@id;
            """, tx, ("id", userId), ("ids", ids)))
        await using (var reader = await del.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) removed.Add(reader.GetString(0));
        await tx.CommitAsync(ct);
        // sessions/index.ts: a device whose session was just removed can never be re-signed, so
        // revoke it (and tell the owner and their DM peers) before announcing the removal.
        if (removed.Count > 0) await E2eeEndpoints.RevokeStaleE2eeDevices(db, userId, http.RequestServices, ct);
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var session in removed) events.PublishToSession(userId, session, "SB_SESSION_REMOVE", new { });
        return Results.NoContent();
    }

    // --- password reset ---
    // Reuses the exact reset-mail token scheme Accounts/AccountRecovery.cs's SendAction writes
    // (data.reset_mail = {hash, email, created, expires}, token "{id}.{64 hex}", hashed with
    // SHA-256 over ASCII bytes) so the generated link is genuinely redeemable via POST /auth/reset.

    private static async Task<IResult> PasswordResetUser(long userId, JsonElement? body, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        bool sendEmail = body is { ValueKind: JsonValueKind.Object } b1 && b1.TryGetProperty("send_email", out var se) && se.ValueKind == JsonValueKind.True;
        bool revoke = body is { ValueKind: JsonValueKind.Object } b2 && b2.TryGetProperty("revoke_sessions", out var rv) && rv.ValueKind == JsonValueKind.True;

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // EF twin of SELECT email, rights FROM dbo.users WHERE id=@id, inside the reset transaction.
        var target = await EfAccountReads.Bound(db, tx).Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Email, u.Rights }).FirstOrDefaultAsync(ct);
        if (target is null) return NotFoundError(10013, "Unknown User");
        string? email = target.Email;
        long targetRights = target.Rights;
        if ((targetRights & OperatorRight) != 0)
        {
            var actorRights = await EfProtocolReads.Rights(EfProtocolReads.Context(http), ClientCompatibility.UserId(http), ct);
            if ((actorRights & OperatorRight) == 0) return ForbiddenError(50013, "Only an operator can reset sign-in for another operator's account.");
        }

        var token = AccountSql.Id(userId) + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var challenge = JsonSerializer.Serialize(new { hash, email, created = now, expires = now + 3600 });
        await using (var write = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.reset_mail',JSON_QUERY(@challenge)) WHERE id=@id;", tx, ("challenge", challenge), ("id", userId)))
            await write.ExecuteNonQueryAsync(ct);

        if (revoke)
        {
            await using var rv2 = AccountSql.Command(db, """
                DELETE FROM dbo.sessions WHERE user_id=@id;
                UPDATE dbo.users SET data=JSON_MODIFY(data,'$.valid_tokens_since',CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z') WHERE id=@id;
                """, tx, ("id", userId));
            await rv2.ExecuteNonQueryAsync(ct);
        }
        var link = settings.PublicOrigin.TrimEnd('/') + "/reset-password#token=" + token;
        var delivery = await AccountEndpoints.AdminResetMail(db, tx, http.RequestServices.GetRequiredService<IConfiguration>(), email, link, sendEmail, ct);
        if (delivery.Error != null) return delivery.Error;
        await tx.CommitAsync(ct);
        // password-reset.ts revokeSessions also revokes the user's stale E2EE devices.
        if (revoke) await E2eeEndpoints.RevokeStaleE2eeDevices(db, userId, http.RequestServices, ct);
        return Results.Json(new { link, expires_in = 3600, emailed = delivery.Available && sendEmail, email_available = delivery.Available });
    }

    // --- violations ---

    private sealed record ViolationRow(long Id, int Classification, string Description, string Actions, DateTime Created, DateTime Expires,
        int? AppealStatus, DateTime? AppealedAt, int? AppealSignal, string? AppealInput, long? AppealResolvedBy, long? IssuedBy);

    private static bool IsActiveViolation(ViolationRow v, DateTime now) => v.Expires > now && v.AppealStatus != 3;

    private static async Task<object> DescribeStanding(SpacebarDatabase database, long userId, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        bool disabled;
        DateTime? suspendedUntil;
        int? standingOverride;
        await using (var cmd = AccountSql.Command(db, "SELECT u.disabled, s.suspended_until, u.account_standing FROM dbo.users u LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id WHERE u.id=@id;", null, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("User vanished mid-request.");
            disabled = reader.GetBoolean(0);
            suspendedUntil = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
            standingOverride = reader.IsDBNull(2) ? null : reader.GetInt32(2);
        }

        // EF twin of the violation scan, ordered by created_at DESC like the raw statement. Timestamps
        // stay unspecified-kind DateTimes so the standing payload serializes exactly as the reader did.
        var violationRows = await EfAccountReads.Bound(db).UserViolations.AsNoTracking()
            .Where(v => v.UserId == userId).OrderByDescending(v => v.CreatedAt)
            .Select(v => new ViolationRow(v.Id, v.ClassificationType, v.Description, v.Actions, v.CreatedAt, v.ExpiresAt,
                v.AppealStatus, v.AppealedAt, v.AppealSignal, v.AppealUserInput, v.AppealResolvedBy, v.IssuedBy))
            .ToListAsync(ct);
        var violations = violationRows;

        var now = DateTime.UtcNow;
        var activeCount = violations.Count(v => IsActiveViolation(v, now));
        int automatic = disabled || (suspendedUntil.HasValue && suspendedUntil.Value > now) ? 500
            : activeCount switch { 0 => 100, 1 => 200, 2 => 300, _ => 400 };
        int state = standingOverride ?? automatic;

        var issuerIds = violations.Where(v => v.IssuedBy.HasValue).Select(v => v.IssuedBy!.Value).Distinct().ToList();
        var issuers = new Dictionary<long, (string Username, string? GlobalName)>();
        if (issuerIds.Count > 0)
        {
            var idList = string.Join(",", issuerIds.Select((_, i) => $"@u{i}"));
            await using var icmd = db.CreateCommand();
            icmd.CommandText = $"SELECT id, username, JSON_VALUE(data,'$.global_name') FROM dbo.users WHERE id IN ({idList});";
            for (int i = 0; i < issuerIds.Count; i++) icmd.Parameters.Add($"@u{i}", SqlDbType.BigInt).Value = issuerIds[i];
            await using var ireader = await icmd.ExecuteReaderAsync(ct);
            while (await ireader.ReadAsync(ct)) issuers[ireader.GetInt64(0)] = (ireader.GetString(1), ireader.IsDBNull(2) ? null : ireader.GetString(2));
        }

        return new
        {
            standing = new { state, @override = standingOverride, automatic },
            violations = violations.Select(v => new
            {
                id = AccountSql.Id(v.Id),
                classification_type = v.Classification,
                description = v.Description,
                actions = JsonSerializer.Deserialize<JsonElement>(v.Actions),
                created_at = v.Created,
                expires_at = v.Expires,
                permanent = v.Expires >= PermanentExpiry,
                active = IsActiveViolation(v, now),
                appeal_status = v.AppealStatus,
                appealed_at = v.AppealedAt,
                appeal_signal = v.AppealSignal,
                appeal_user_input = v.AppealInput,
                appeal_resolved_by = v.AppealResolvedBy.HasValue ? AccountSql.Id(v.AppealResolvedBy.Value) : null,
                issued_by = v.IssuedBy.HasValue
                    ? issuers.TryGetValue(v.IssuedBy.Value, out var issuer)
                        ? new { id = AccountSql.Id(v.IssuedBy.Value), username = (string?)issuer.Username, global_name = issuer.GlobalName }
                        : new { id = AccountSql.Id(v.IssuedBy.Value), username = (string?)null, global_name = (string?)null }
                    : null
            })
        };
    }

    private static async Task<IResult> GetViolations(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        return Results.Json(await DescribeStanding(database, userId, ct));
    }

    private static async Task<IResult> CreateViolation(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        if (body.ValueKind != JsonValueKind.Object) return BadRequestError(50035, "Invalid Form Body");
        if (!body.TryGetProperty("classification_type", out var ctProp) || ctProp.ValueKind != JsonValueKind.Number)
            return BadRequestError(50035, "classification_type is required");
        if (!body.TryGetProperty("description", out var descProp) || descProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(descProp.GetString()))
            return BadRequestError(50035, "description is required");
        var description = descProp.GetString()!.Trim();

        var actions = new List<object>();
        if (body.TryGetProperty("actions", out var actionsProp) && actionsProp.ValueKind == JsonValueKind.Array)
            foreach (var a in actionsProp.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("action_type", out var atProp) || atProp.ValueKind != JsonValueKind.Number) continue;
                var descriptions = new List<string>();
                if (a.TryGetProperty("descriptions", out var dsProp) && dsProp.ValueKind == JsonValueKind.Array)
                    foreach (var d in dsProp.EnumerateArray())
                        if (d.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(d.GetString())) descriptions.Add(d.GetString()!.Trim());
                actions.Add(new { action_type = atProp.GetInt32(), descriptions });
            }

        var expiresAt = PermanentExpiry;
        if (body.TryGetProperty("expires_in_days", out var expProp) && expProp.ValueKind == JsonValueKind.Number)
        {
            var days = expProp.GetDouble();
            if (days > 0) expiresAt = DateTime.UtcNow.AddDays(days);
        }

        var actorId = ClientCompatibility.UserId(http);
        var id = snowflakes.Next();
        await using var db = await database.OpenAsync(ct);
        // Single-statement INSERT. flagged_content and created_at keep the table defaults the raw column
        // list omitted ("[]" and SYSUTCDATETIME()).
        await using (var ins = EfAccountReads.Bound(db))
        {
            ins.UserViolations.Add(new Data.Entities.UserViolation
            {
                Id = id, UserId = userId, ClassificationType = ctProp.GetInt32(), Description = description,
                Actions = JsonSerializer.Serialize(actions), IssuedBy = actorId, ExpiresAt = expiresAt,
                FlaggedContent = "[]", CreatedAt = DateTime.UtcNow
            });
            await ins.SaveChangesAsync(ct);
        }
        return Results.Json(await DescribeStanding(database, userId, ct), statusCode: 201);
    }

    private static async Task<IResult> UpdateViolation(long userId, long violationId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (userId == ClientCompatibility.UserId(http)) return ForbiddenError(50013, "You can't change your own violations.");
        if (body.ValueKind != JsonValueKind.Object) return BadRequestError(50035, "Invalid Form Body");

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // EF twin of SELECT appeal_status ... WHERE id=@id AND user_id=@userId, inside the transaction.
        // The row wrapper distinguishes a missing violation from a stored NULL appeal_status.
        var appeal = await EfAccountReads.Bound(db, tx).UserViolations.AsNoTracking()
            .Where(v => v.Id == violationId && v.UserId == userId).Select(v => new { v.AppealStatus }).FirstOrDefaultAsync(ct);
        if (appeal is null) return NotFoundError(10070, "Unknown violation");
        int? currentAppeal = appeal.AppealStatus;

        var actorId = ClientCompatibility.UserId(http);
        var updates = new List<string>();
        var parameters = new List<(string, object?)> { ("id", violationId), ("userId", userId) };
        if (body.TryGetProperty("appeal_status", out var appealProp))
        {
            if (appealProp.ValueKind == JsonValueKind.Null)
            {
                updates.Add("appeal_status = NULL");
            }
            else if (appealProp.ValueKind == JsonValueKind.Number)
            {
                var requested = appealProp.GetInt32();
                if (currentAppeal == 1)
                {
                    var resolved = requested == 3 ? 3 : 2;
                    updates.Add("appeal_status = @appealStatus");
                    updates.Add("appealed_at = ISNULL(appealed_at, SYSUTCDATETIME())");
                    updates.Add("appeal_resolved_by = @resolvedBy");
                    parameters.Add(("appealStatus", resolved));
                    parameters.Add(("resolvedBy", actorId));
                }
                else
                {
                    updates.Add("appeal_status = @appealStatus");
                    parameters.Add(("appealStatus", requested));
                }
            }
            else return BadRequestError(50035, "appeal_status must be a number or null");
        }
        if (body.TryGetProperty("expires_at", out var expProp) && expProp.ValueKind == JsonValueKind.String)
        {
            if (!DateTime.TryParse(expProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
                return BadRequestError(50035, "expires_at must be an ISO timestamp");
            updates.Add("expires_at = @expiresAt");
            parameters.Add(("expiresAt", parsed));
        }

        if (updates.Count > 0)
        {
            await using var update = AccountSql.Command(db, $"UPDATE dbo.user_violations SET {string.Join(", ", updates)} WHERE id=@id AND user_id=@userId;", tx, parameters.ToArray());
            await update.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Results.Json(await DescribeStanding(database, userId, ct));
    }

    private static async Task<IResult> DeleteViolation(long userId, long violationId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (userId == ClientCompatibility.UserId(http)) return ForbiddenError(50013, "You can't change your own violations.");
        await using var db = await database.OpenAsync(ct);
        // Single-statement DELETE; a zero row count is still "Unknown violation".
        int affected = await EfAccountReads.Bound(db).UserViolations
            .Where(v => v.Id == violationId && v.UserId == userId).ExecuteDeleteAsync(ct);
        if (affected == 0) return NotFoundError(10070, "Unknown violation");
        return Results.Json(await DescribeStanding(database, userId, ct));
    }

    // --- mfa delete ---

    private static async Task<IResult> ResetUserMfa(long userId, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            DELETE FROM dbo.security_keys WHERE user_id=@id;
            UPDATE dbo.backup_codes SET expired=1 WHERE user_id=@id;
            UPDATE dbo.users SET mfa_enabled=0, totp_secret='', webauthn_enabled=0, totp_last_ticket=NULL,
                data=JSON_MODIFY(JSON_MODIFY(data,'$.sms_mfa_enabled',NULL),'$.sms_pending',NULL) WHERE id=@id;
            """, null, ("id", userId));
        await cmd.ExecuteNonQueryAsync(ct);
        events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId) });
        return Results.NoContent();
    }

    // --- badge overrides ---
    // Simplified against our actual badge system (Protocol/BadgeEndpoints.cs's tiered badges 1
    // account_age, 2 streaming, 3 game_time, 4 game_variety + custom badge rows): upstream's
    // Nitro-tier/"the Void" overrides have no equivalent feature in this port, so only level
    // overrides for the four tiered badges and a generic custom-badge rarity map are supported.

    private static readonly int[] ValidRarities = [1, 2, 3, 5];
    private static readonly string[] LevelledBadgeIds = ["1", "2", "3", "4"];
    private static readonly Regex RarityIdPattern = new(@"^[\w-]{1,64}$", RegexOptions.Compiled);

    private static async Task<IResult> GetBadgeOverrides(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        await using var db = await database.OpenAsync(ct);
        // EF twin of SELECT badge_overrides FROM dbo.users WHERE id=@id.
        var json = await EfAccountReads.Bound(db).Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.BadgeOverrides).FirstOrDefaultAsync(ct);
        var overrides = string.IsNullOrEmpty(json) ? new Dictionary<string, JsonElement>() : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        return Results.Json(new { overrides, rarities = ValidRarities, levelled_badge_ids = LevelledBadgeIds });
    }

    private static async Task<IResult> PatchBadgeOverrides(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        if (body.ValueKind != JsonValueKind.Object) return BadRequestError(50035, "Invalid Form Body");

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var getCmd = AccountSql.Command(db, "SELECT badge_overrides FROM dbo.users WITH (UPDLOCK) WHERE id=@id;", tx, ("id", userId));
        var currentJson = await getCmd.ExecuteScalarAsync(ct) as string;
        var current = string.IsNullOrEmpty(currentJson)
            ? new Dictionary<string, Dictionary<string, JsonElement>>()
            : JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(currentJson)!;

        if (body.TryGetProperty("levels", out var levelsProp) && levelsProp.ValueKind == JsonValueKind.Object)
        {
            var levels = current.TryGetValue("levels", out var existing) ? existing : new Dictionary<string, JsonElement>();
            foreach (var prop in levelsProp.EnumerateObject())
            {
                if (!LevelledBadgeIds.Contains(prop.Name)) return BadRequestError(50035, $"Levels can be set for badges {string.Join(", ", LevelledBadgeIds)}");
                if (prop.Value.ValueKind == JsonValueKind.Null) { levels.Remove(prop.Name); continue; }
                if (prop.Value.ValueKind != JsonValueKind.Number || !ValidRarities.Contains(prop.Value.GetInt32()))
                    return BadRequestError(50035, "levels values must be 1, 2, 3 or 5, or null to clear");
                levels[prop.Name] = prop.Value.Clone();
            }
            current["levels"] = levels;
        }
        if (body.TryGetProperty("rarity", out var rarityProp) && rarityProp.ValueKind == JsonValueKind.Object)
        {
            var rarity = current.TryGetValue("rarity", out var existingRarity) ? existingRarity : new Dictionary<string, JsonElement>();
            foreach (var prop in rarityProp.EnumerateObject())
            {
                if (!RarityIdPattern.IsMatch(prop.Name)) return BadRequestError(50035, "Badge ids are numbers or badge row ids");
                if (prop.Value.ValueKind == JsonValueKind.Null) { rarity.Remove(prop.Name); continue; }
                if (prop.Value.ValueKind != JsonValueKind.Number || !ValidRarities.Contains(prop.Value.GetInt32()))
                    return BadRequestError(50035, "rarity values must be 1, 2, 3 or 5, or null to clear");
                rarity[prop.Name] = prop.Value.Clone();
            }
            current["rarity"] = rarity;
        }
        foreach (var key in current.Keys.Where(k => current[k].Count == 0).ToList()) current.Remove(key);
        string? nextJson = current.Count == 0 ? null : JsonSerializer.Serialize(current);

        // Single-statement UPDATE inside the transaction. A null document writes NULL, matching the omitted value.
        await EfAccountReads.Bound(db, tx).Users.Where(u => u.Id == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.BadgeOverrides, nextJson), ct);
        await LogCustomizationAudit(db, tx, ClientCompatibility.UserId(http), userId, "badge_overrides", ct);
        await tx.CommitAsync(ct);
        events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId) });
        return Results.Json(new { overrides = current, rarities = ValidRarities, levelled_badge_ids = LevelledBadgeIds });
    }

    // --- pride badges ---

    private static readonly (string Slug, string Id, string Description, string Icon)[] PrideBadgeCatalog =
    [
        ("rainbow", "8000000000000000001", "Rainbow", "pride_rainbow"),
        ("original-rainbow", "8000000000000000002", "Original rainbow (eight stripes)", "pride_original_rainbow"),
        ("philadelphia", "8000000000000000003", "Philadelphia", "pride_philadelphia"),
        ("progress", "8000000000000000004", "Progress", "pride_progress"),
        ("intersex-progress", "8000000000000000005", "Intersex-inclusive Progress", "pride_intersex_progress"),
        ("transgender", "8000000000000000006", "Transgender", "pride_transgender"),
        ("bisexual", "8000000000000000007", "Bisexual", "pride_bisexual"),
        ("pansexual", "8000000000000000008", "Pansexual", "pride_pansexual"),
        ("lesbian-five", "8000000000000000009", "Lesbian (five stripes)", "pride_lesbian_five"),
        ("lesbian-seven", "8000000000000000010", "Lesbian (seven stripes)", "pride_lesbian_seven"),
        ("gay-five", "8000000000000000011", "Gay men (five stripes)", "pride_gay_five"),
        ("gay-seven", "8000000000000000012", "Gay men (seven stripes)", "pride_gay_seven"),
        ("asexual", "8000000000000000013", "Asexual", "pride_asexual"),
        ("aromantic", "8000000000000000014", "Aromantic", "pride_aromantic"),
        ("aroace", "8000000000000000015", "Aroace (sunset)", "pride_aroace"),
        ("agender", "8000000000000000016", "Agender", "pride_agender"),
        ("nonbinary", "8000000000000000017", "Nonbinary", "pride_nonbinary"),
        ("genderqueer", "8000000000000000018", "Genderqueer", "pride_genderqueer"),
        ("genderfluid", "8000000000000000019", "Genderfluid", "pride_genderfluid"),
        ("demiboy", "8000000000000000020", "Demiboy", "pride_demiboy"),
        ("demigirl", "8000000000000000021", "Demigirl", "pride_demigirl"),
        ("demigender", "8000000000000000022", "Demigender", "pride_demigender"),
        ("demisexual", "8000000000000000023", "Demisexual", "pride_demisexual"),
        ("demiromantic", "8000000000000000024", "Demiromantic", "pride_demiromantic"),
        ("gray-asexual", "8000000000000000025", "Gray-asexual", "pride_gray_asexual"),
        ("grayromantic", "8000000000000000026", "Grayromantic", "pride_grayromantic"),
        ("polysexual", "8000000000000000027", "Polysexual", "pride_polysexual"),
        ("omnisexual", "8000000000000000028", "Omnisexual", "pride_omnisexual"),
        ("intersex", "8000000000000000029", "Intersex", "pride_intersex"),
        ("abrosexual", "8000000000000000030", "Abrosexual", "pride_abrosexual"),
        ("unlabeled", "8000000000000000031", "Unlabeled", "pride_unlabeled"),
        ("neutrois", "8000000000000000032", "Neutrois", "pride_neutrois"),
        ("androgyne", "8000000000000000033", "Androgyne", "pride_androgyne"),
        ("achillean", "8000000000000000034", "Achillean", "pride_achillean"),
        ("androsexual", "8000000000000000035", "Androsexual", "pride_androsexual"),
        ("aspec", "8000000000000000036", "Aspec", "pride_aspec"),
        ("ceres", "8000000000000000037", "Ceres", "pride_ceres"),
        ("demiflux", "8000000000000000038", "Demiflux", "pride_demiflux"),
        ("femboy", "8000000000000000039", "Femboy", "pride_femboy"),
        ("genderflux", "8000000000000000040", "Genderflux", "pride_genderflux"),
        ("genderqueer-symbol", "8000000000000000041", "Genderqueer (symbol)", "pride_genderqueer_symbol"),
        ("gynesexual", "8000000000000000042", "Gynesexual", "pride_gynesexual"),
        ("polyamory-alternative", "8000000000000000044", "Polyamory (alternative)", "pride_polyamory_alternative"),
        ("polyamory", "8000000000000000045", "Polyamory", "pride_polyamory"),
        ("queer", "8000000000000000046", "Queer", "pride_queer"),
        ("sapphic", "8000000000000000047", "Sapphic", "pride_sapphic"),
        ("straight-ally", "8000000000000000048", "Straight ally", "pride_straight_ally"),
        ("transfeminine", "8000000000000000049", "Transfeminine", "pride_transfeminine"),
        ("transmasculine", "8000000000000000050", "Transmasculine", "pride_transmasculine"),
        ("abroromantic", "8000000000000000051", "Abroromantic", "pride_abroromantic"),
        ("aceflux", "8000000000000000052", "Aceflux", "pride_aceflux"),
        ("ambiamorous", "8000000000000000053", "Ambiamorous", "pride_ambiamorous"),
        ("androromantic", "8000000000000000054", "Androromantic", "pride_androromantic"),
        ("aporagender", "8000000000000000055", "Aporagender", "pride_aporagender"),
        ("aroflux", "8000000000000000056", "Aroflux", "pride_aroflux"),
        ("bigender", "8000000000000000057", "Bigender", "pride_bigender"),
        ("biromantic", "8000000000000000058", "Biromantic", "pride_biromantic"),
        ("ceteroromantic", "8000000000000000059", "Ceteroromantic", "pride_ceteroromantic"),
        ("ceterosexual", "8000000000000000060", "Ceterosexual", "pride_ceterosexual"),
        ("demifluid", "8000000000000000061", "Demifluid", "pride_demifluid"),
        ("diamoric", "8000000000000000062", "Diamoric", "pride_diamoric"),
        ("egogender", "8000000000000000063", "Egogender", "pride_egogender"),
        ("frayromantic", "8000000000000000064", "Frayromantic", "pride_frayromantic"),
        ("gender-neutral", "8000000000000000065", "Gender neutral", "pride_gender_neutral"),
        ("gender-questioning", "8000000000000000066", "Gender questioning", "pride_gender_questioning"),
        ("graygender", "8000000000000000067", "Graygender", "pride_graygender"),
        ("gyneromantic", "8000000000000000068", "Gyneromantic", "pride_gyneromantic"),
        ("hijra", "8000000000000000069", "Hijra", "pride_hijra"),
        ("intergender", "8000000000000000070", "Intergender", "pride_intergender"),
        ("maverique", "8000000000000000071", "Maverique", "pride_maverique"),
        ("mogai", "8000000000000000072", "MOGAI", "pride_mogai"),
        ("multigender", "8000000000000000073", "Multigender", "pride_multigender"),
        ("multisexual", "8000000000000000074", "Multisexual", "pride_multisexual"),
        ("neurogender", "8000000000000000075", "Neurogender", "pride_neurogender"),
        ("omniromantic", "8000000000000000076", "Omniromantic", "pride_omniromantic"),
        ("pangender", "8000000000000000077", "Pangender", "pride_pangender"),
        ("panromantic", "8000000000000000078", "Panromantic", "pride_panromantic"),
        ("polygender", "8000000000000000079", "Polygender", "pride_polygender"),
        ("polyromantic", "8000000000000000080", "Polyromantic", "pride_polyromantic"),
        ("pomosexual", "8000000000000000081", "Pomosexual", "pride_pomosexual"),
        ("transneutral", "8000000000000000082", "Transneutral", "pride_transneutral"),
        ("trigender", "8000000000000000083", "Trigender", "pride_trigender"),
        ("two-spirit", "8000000000000000084", "Two-spirit", "pride_two_spirit"),
        ("waria", "8000000000000000085", "Waria", "pride_waria"),
        ("xenogender", "8000000000000000086", "Xenogender", "pride_xenogender"),
    ];

    private static object[] BuildPrideCatalog(string cdnBase)
    {
        var baseUrl = cdnBase.TrimEnd('/');
        return PrideBadgeCatalog.Select(b => (object)new
        {
            slug = b.Slug,
            id = b.Id,
            description = b.Description,
            icon = b.Icon,
            icon_url = baseUrl + "/badge-icons/" + b.Icon + ".png"
        }).ToArray();
    }

    private static async Task<IResult> GetPrideBadgesAdmin(long userId, HttpContext http, SpacebarDatabase database, InstanceSettings settings, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        var flagsJson = await EfProtocolReads.PrideBadges(EfProtocolReads.Context(http), userId, ct);
        var parsed = string.IsNullOrEmpty(flagsJson) ? [] : JsonSerializer.Deserialize<string[]>(flagsJson) ?? [];
        return Results.Json(new { flags = parsed, catalog = BuildPrideCatalog(settings.PublicOrigin) });
    }

    private static async Task<IResult> PatchPrideBadgesAdmin(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, InstanceSettings settings, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("flags", out var flagsProp) || flagsProp.ValueKind != JsonValueKind.Array)
            return BadRequestError(50035, "Choose flags from the pride badge catalog.");
        var requested = new List<string>();
        foreach (var item in flagsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return BadRequestError(50035, "Choose flags from the pride badge catalog.");
            requested.Add(item.GetString()!);
        }
        if (requested.Count > PrideBadgeCatalog.Length || requested.Any(slug => PrideBadgeCatalog.All(b => b.Slug != slug)))
            return BadRequestError(50035, "Choose flags from the pride badge catalog.");

        var selected = requested.Distinct().ToArray();
        var json = JsonSerializer.Serialize(selected);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // Single-statement conditional UPDATE, same pride_badges<>@flags predicate, inside the transaction.
        int changedRows = await EfAccountReads.Bound(db, tx).Users.Where(u => u.Id == userId && u.PrideBadges != json)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.PrideBadges, json), ct);
        var changed = changedRows > 0;
        if (changed) await LogCustomizationAudit(db, tx, ClientCompatibility.UserId(http), userId, "pride_badges", ct);
        await tx.CommitAsync(ct);
        if (changed) events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId), pride_badges = selected });
        return Results.Json(new { flags = selected, catalog = BuildPrideCatalog(settings.PublicOrigin) });
    }

    // --- staff roles PUT ---

    private static async Task<IResult> PutStaffRoles(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("role_ids", out var idsProp) || idsProp.ValueKind != JsonValueKind.Array)
            return BadRequestError(50035, "role_ids must be an array of staff role ids");
        var wanted = new List<long>();
        foreach (var item in idsProp.EnumerateArray())
        {
            long id;
            if (item.ValueKind == JsonValueKind.String) { if (!long.TryParse(item.GetString(), out id)) return BadRequestError(50035, "Invalid role id"); }
            else if (item.ValueKind == JsonValueKind.Number) id = item.GetInt64();
            else return BadRequestError(50035, "Invalid role id");
            wanted.Add(id);
        }
        wanted = wanted.Distinct().ToList();

        var actorId = ClientCompatibility.UserId(http);

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);

        // EF twins of the user probe and the staff-role catalog, both inside the transaction.
        var target = await EfAccountReads.Bound(db, tx).Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Bot, u.Deleted }).FirstOrDefaultAsync(ct);
        if (target is null) return NotFoundError(10013, "Unknown User");
        bool targetIsHuman = !target.Bot && !target.Deleted;

        var roles = await EfAccountReads.Bound(db, tx).StaffRoles.AsNoTracking()
            .Select(r => new { r.Id, r.Name, r.Color, r.Position, r.ShowBadge }).ToListAsync(ct);
        var roleRows = roles.ToDictionary(r => r.Id, r => (Name: r.Name, Color: r.Color, Position: r.Position, ShowBadge: r.ShowBadge));
        var unknown = wanted.Where(id => !roleRows.ContainsKey(id)).ToList();
        if (unknown.Count > 0) return BadRequestError(50035, $"Unknown staff role: {string.Join(", ", unknown)}");

        // EF twin of SELECT role_id FROM dbo.staff_role_members WHERE user_id=@id.
        var current = await EfAccountReads.Bound(db, tx).StaffRoleMembers.AsNoTracking().Where(m => m.UserId == userId).Select(m => m.RoleId).ToListAsync(ct);

        var added = wanted.Where(id => !current.Contains(id)).ToList();
        var removed = current.Where(id => !wanted.Contains(id)).ToList();
        if (added.Count == 0 && removed.Count == 0)
        {
            await tx.CommitAsync(ct);
            return Results.Json(new { roles = current.Select(id => DescribeStaffRole(id, roleRows)) });
        }
        if (added.Count > 0 && !targetIsHuman) return BadRequestError(50035, "Only active human accounts can hold staff roles.");
        if (http.Items[typeof(StaffAccess)] is StaffAccess actor &&
            (userId == actorId || added.Concat(removed).Any(id => roleRows[id].Position >= (actor.Position ?? 0))))
            return ForbiddenError(50013, "You can only change staff roles below your own.");

        // Single-statement inserts/deletes over the shared transaction. assigned_at keeps the omitted
        // column's SYSUTCDATETIME() default by stamping UTC now.
        await using (var rolesCtx = EfAccountReads.Bound(db, tx))
        {
            foreach (var id in added)
                rolesCtx.StaffRoleMembers.Add(new Data.Entities.StaffRoleMember { UserId = userId, RoleId = id, AssignedBy = actorId, AssignedAt = DateTime.UtcNow });
            if (added.Count > 0) await rolesCtx.SaveChangesAsync(ct);
            foreach (var id in removed)
                await rolesCtx.StaffRoleMembers.Where(m => m.UserId == userId && m.RoleId == id).ExecuteDeleteAsync(ct);
        }
        foreach (var id in added) await LogStaffAuditEntry(db, tx, actorId, "staff_role.assign", userId, new { id = id.ToString(), role_name = roleRows[id].Name }, ct);
        foreach (var id in removed) await LogStaffAuditEntry(db, tx, actorId, "staff_role.remove", userId, new { id = id.ToString(), role_name = roleRows[id].Name }, ct);

        await tx.CommitAsync(ct);
        return Results.Json(new { roles = wanted.Select(id => DescribeStaffRole(id, roleRows)) });
    }

    private static object DescribeStaffRole(long id, Dictionary<long, (string Name, int? Color, int Position, bool ShowBadge)> rows) =>
        new { id = id.ToString(CultureInfo.InvariantCulture), name = rows[id].Name, color = rows[id].Color, position = rows[id].Position, show_badge = rows[id].ShowBadge };

    private static async Task LogStaffAuditEntry(SqlConnection db, SqlTransaction? tx, long actorId, string action, long targetId, object options, CancellationToken ct)
    {
        const long discordEpoch = 1420070400000L;
        var id = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - discordEpoch) << 22;
        // Single-statement INSERT over the caller's transaction. created_at keeps the omitted column's
        // SYSUTCDATETIME() default by stamping UTC now.
        await using (var ins = EfAccountReads.Bound(db, tx))
        {
            ins.StaffAuditLogs.Add(new Data.Entities.StaffAuditLog
            {
                Id = id, ActorId = actorId, Action = action, Area = "staff", ActionType = 0,
                TargetId = targetId.ToString(CultureInfo.InvariantCulture), Options = JsonSerializer.Serialize(options), CreatedAt = DateTime.UtcNow
            });
            await ins.SaveChangesAsync(ct);
        }
    }

    // --- widgets ---

    private static bool WidgetFieldsFit(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!.Length <= 256,
        JsonValueKind.Array => value.GetArrayLength() <= 50 && value.EnumerateArray().All(WidgetFieldsFit),
        JsonValueKind.Object => value.EnumerateObject().All(field => WidgetFieldsFit(field.Value)),
        _ => true
    };

    private static async Task<IResult> GetWidgets(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        await using var db = await database.OpenAsync(ct);
        // EF twin of SELECT profile_widgets FROM dbo.users WHERE id=@id. A missing row still yields "[]".
        var json = await EfAccountReads.Bound(db).Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.ProfileWidgets).FirstOrDefaultAsync(ct) ?? "[]";
        return Results.Json(new { widgets = JsonSerializer.Deserialize<JsonElement>(json) });
    }

    private static async Task<IResult> PutWidgets(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("widgets", out var widgetsProp) || widgetsProp.ValueKind != JsonValueKind.Array)
            return BadRequestError(50035, "widgets must be an array");
        if (widgetsProp.GetArrayLength() > 12) return BadRequestError(50035, "Choose at most 12 widgets");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var previous = AccountSql.Command(db, "SELECT profile_widgets FROM dbo.users WITH (UPDLOCK) WHERE id=@id;", tx, ("id", userId));
        var existing = JsonSerializer.Deserialize<JsonElement>((string)(await previous.ExecuteScalarAsync(ct))!)
            .EnumerateArray().Where(w => w.ValueKind == JsonValueKind.Object && w.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            .Select(w => w.GetProperty("id").GetString()).ToHashSet();
        var apps = new HashSet<long>();
        var selected = new List<object>();
        var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        foreach (var item in widgetsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || data.GetRawText().Length > 16384 || !WidgetFieldsFit(data))
                return BadRequestError(50035, "Invalid widget data");
            if (type.GetString() == "application")
            {
                if (!data.TryGetProperty("application_id", out var appId) || appId.ValueKind != JsonValueKind.String || !long.TryParse(appId.GetString(), out var app) || !apps.Add(app))
                    return BadRequestError(50035, "Invalid or repeated application widget");
                await using var access = AccountSql.Command(db, """
                    SELECT 1 FROM dbo.application_widget_configs c JOIN dbo.applications a ON a.id=c.application_id
                    WHERE a.id=@app AND (a.owner_id=@user OR c.is_public=1) AND JSON_QUERY(c.surfaces,'$.widget_top') IS NOT NULL
                      AND JSON_QUERY(c.surfaces,'$.widget_bottom') IS NOT NULL AND JSON_QUERY(c.surfaces,'$.add_widget_preview') IS NOT NULL;
                    """, tx, ("app", app), ("user", userId));
                if (await access.ExecuteScalarAsync(ct) == null) return BadRequestError(50035, "Application widget unavailable");
                data = JsonSerializer.SerializeToElement(new { type = "application", application_id = AccountSql.Id(app) });
            }
            var id = item.TryGetProperty("id", out var requested) && requested.ValueKind == JsonValueKind.String && existing.Contains(requested.GetString())
                ? requested.GetString() : AccountSql.Id(snowflakes.Next());
            selected.Add(new { id, data });
        }
        var json = JsonSerializer.Serialize(selected);
        // Single-statement conditional UPDATE, same `profile_widgets<>@widgets` predicate, inside the transaction.
        int changedRows = await EfAccountReads.Bound(db, tx).Users.Where(u => u.Id == userId && u.ProfileWidgets != json)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.ProfileWidgets, json), ct);
        var changed = changedRows > 0;
        if (changed) await LogCustomizationAudit(db, tx, ClientCompatibility.UserId(http), userId, "profile_widgets", ct);
        await tx.CommitAsync(ct);
        if (changed) events.PublishToUser(userId, "USER_UPDATE", new { id = AccountSql.Id(userId) });
        return Results.Json(new { widgets = selected });
    }

    // --- customization audit trail (shared by badge-overrides/pride-badges/widgets above) ---

    private static async Task LogCustomizationAudit(SqlConnection db, SqlTransaction? tx, long actorId, long targetId, string field, CancellationToken ct)
    {
        const long discordEpoch = 1420070400000L;
        var id = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - discordEpoch) << 22;
        // Single-statement INSERT over the caller's transaction (see LogStaffAuditEntry).
        await using (var ins = EfAccountReads.Bound(db, tx))
        {
            ins.StaffAuditLogs.Add(new Data.Entities.StaffAuditLog
            {
                Id = id, ActorId = actorId, Action = field + ".update", Area = "user_customization", ActionType = 0,
                TargetId = targetId.ToString(CultureInfo.InvariantCulture), Options = JsonSerializer.Serialize(new { field }), CreatedAt = DateTime.UtcNow
            });
            await ins.SaveChangesAsync(ct);
        }
    }

    private static async Task<IResult> GetCustomizationAudit(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        await using var db = await database.OpenAsync(ct);
        // EF twin of SELECT TOP (50) ... ORDER BY id DESC. options stays deserialized JSON, ids stay strings.
        string target = userId.ToString(CultureInfo.InvariantCulture);
        var audit = await EfAccountReads.Bound(db).StaffAuditLogs.AsNoTracking()
            .Where(a => a.Area == "user_customization" && a.TargetId == target)
            .OrderByDescending(a => a.Id).Take(50)
            .Select(a => new { a.Id, a.ActorId, a.Action, a.TargetId, a.Options, a.CreatedAt })
            .ToListAsync(ct);
        var entries = audit.Select(a => new
        {
            id = a.Id.ToString(CultureInfo.InvariantCulture),
            actor_id = a.ActorId.ToString(CultureInfo.InvariantCulture),
            action = a.Action,
            target_id = a.TargetId,
            options = a.Options is null ? null : JsonSerializer.Deserialize<object>(a.Options),
            created_at = a.CreatedAt
        }).Cast<object>().ToList();
        return Results.Json(new { entries });
    }

    // --- instance invites: user overview + bonus + disable-branch ---
    // branch_size/tree/chain are genuinely empty until something records dbo.instance_invite_users
    // rows: registration never redeems an instance invite code yet (Accounts/Authentication.cs's
    // Register explicitly rejects any supplied "invite" today), so this is an honest "nobody has
    // joined through tracked invites yet" rather than a fake zero. bonus_invites (set via PATCH
    // below) and the instance-invites admin CRUD group work fully regardless.

    private const int DefaultInvitesPerUser = 3;
    private const int MinInviteAccountAgeDays = 7;

    private static async Task<IResult> GetUserInvitesOverview(long userId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        return Results.Json(await BuildInviteOverview(database, userId, ct));
    }

    private static async Task<IResult> PatchUserInvitesBonus(long userId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("bonus_invites", out var bonusProp) || bonusProp.ValueKind != JsonValueKind.Number)
            return BadRequestError(50035, "bonus_invites must be a whole number");
        var bonus = bonusProp.GetInt32();
        if (bonus < -1000 || bonus > 10000) return BadRequestError(50035, "Extra invites must be a whole number between -1000 and 10000");
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.instance_invite_users AS t USING (SELECT @id AS user_id) AS s ON t.user_id=s.user_id
            WHEN MATCHED THEN UPDATE SET bonus_invites=@bonus
            WHEN NOT MATCHED THEN INSERT (user_id, bonus_invites) VALUES (@id, @bonus);
            """, null, ("id", userId), ("bonus", bonus));
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.Json(await BuildInviteOverview(database, userId, ct));
    }

    private static async Task<object> BuildInviteOverview(SpacebarDatabase database, long userId, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        // EF twins of the created_at and bonus_invites probes. A missing bonus row stays 0, and the
        // timestamp is stamped UTC exactly like the raw scalar's SpecifyKind.
        var created = await EfAccountReads.Bound(db).Users.AsNoTracking().Where(u => u.Id == userId).Select(u => (DateTime?)u.CreatedAt).FirstAsync(ct);
        DateTime createdAt = DateTime.SpecifyKind(created!.Value, DateTimeKind.Utc);
        int bonus = await EfAccountReads.Bound(db).InstanceInviteUsers.AsNoTracking().Where(u => u.UserId == userId).Select(u => (int?)u.BonusInvites).FirstOrDefaultAsync(ct) ?? 0;

        var now = DateTime.UtcNow;
        var eligibleAt = createdAt.AddDays(MinInviteAccountAgeDays);
        var eligible = eligibleAt <= now;
        var total = Math.Max(0, (eligible ? DefaultInvitesPerUser : 0) + bonus);

        // EF twin of the non-staff redemption count. A null invite code does not join, matching SQL.
        await using var usedCtx = EfAccountReads.Bound(db);
        int used = await usedCtx.InstanceInviteUsers.AsNoTracking()
            .Where(u => u.InviterId == userId)
            .Join(usedCtx.InstanceInvites.AsNoTracking().Where(i => !i.Staff), u => u.InviteCode, i => (string?)i.Code, (u, i) => u.UserId)
            .CountAsync(ct);

        // Retained raw: the expiry bound is SYSUTCDATETIME(), and a client UtcNow would drift from the server clock.
        int reserved;
        await using (var cmd = AccountSql.Command(db, """
            SELECT ISNULL(SUM(max_uses-uses),0) FROM dbo.instance_invites
            WHERE creator_id=@id AND staff=0 AND revoked_at IS NULL AND (expires_at IS NULL OR expires_at>SYSUTCDATETIME()) AND max_uses>0;
            """, null, ("id", userId)))
            reserved = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        var quota = new { total, used, reserved, available = Math.Max(0, total - used - reserved), bonus, eligible, eligible_at = eligibleAt };

        // EF twin of the creator's invite scan, ordered by created_at DESC like the raw statement.
        var invites = await EfAccountReads.Bound(db).InstanceInvites.AsNoTracking()
            .Where(i => i.CreatorId == userId).OrderByDescending(i => i.CreatedAt)
            .Select(i => new InviteRow(i.Code, i.CreatorId, i.Staff, i.Note, i.MaxUses, i.Uses, i.CreatedAt, i.ExpiresAt, i.RevokedAt, i.RevokedBy))
            .ToListAsync(ct);

        var chain = new List<object>();
        long? current = userId;
        var seen = new HashSet<long> { userId };
        for (int depth = 0; depth < 32 && current.HasValue; depth++)
        {
            long? inviter = null;
            string? code = null;
            DateTime? joinedAt = null;
            // EF twin of SELECT inviter_id, invite_code, joined_at WHERE user_id=@id.
            var link = await EfAccountReads.Bound(db).InstanceInviteUsers.AsNoTracking()
                .Where(u => u.UserId == current.Value).Select(u => new { u.InviterId, u.InviteCode, u.JoinedAt }).FirstOrDefaultAsync(ct);
            if (link is null) break;
            inviter = link.InviterId;
            code = link.InviteCode;
            joinedAt = link.JoinedAt;
            if (inviter.HasValue)
                chain.Add(new { user = await SummarizeUser(db, inviter.Value, ct), invite_code = code, joined_at = joinedAt });
            if (!inviter.HasValue || seen.Contains(inviter.Value)) break;
            seen.Add(inviter.Value);
            current = inviter;
        }

        var tree = new List<object>();
        await using (var cmd = AccountSql.Command(db, """
            WITH branch(user_id, inviter_id, invite_code, joined_at, depth) AS (
                SELECT user_id, inviter_id, invite_code, joined_at, 1 FROM dbo.instance_invite_users WHERE inviter_id=@id
                UNION ALL
                SELECT u.user_id, u.inviter_id, u.invite_code, u.joined_at, b.depth+1
                FROM dbo.instance_invite_users u JOIN branch b ON u.inviter_id=b.user_id WHERE b.depth<8
            )
            SELECT TOP (500) b.user_id, b.invite_code, b.joined_at, u.username, JSON_VALUE(u.data,'$.global_name'), u.avatar, u.disabled, u.created_at
            FROM branch b JOIN dbo.users u ON u.id=b.user_id ORDER BY depth, joined_at;
            """, null, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                tree.Add(new
                {
                    user = UserSummary(reader, reader.GetInt64(0), 3),
                    invite_code = reader.IsDBNull(1) ? null : reader.GetString(1),
                    joined_at = reader.IsDBNull(2) ? null : (DateTime?)reader.GetDateTime(2)
                });

        int branchSize;
        await using (var cmd = AccountSql.Command(db, """
            WITH branch(user_id, depth) AS (
                SELECT user_id, 1 FROM dbo.instance_invite_users WHERE inviter_id=@id
                UNION ALL
                SELECT u.user_id, b.depth+1 FROM dbo.instance_invite_users u JOIN branch b ON u.inviter_id=b.user_id WHERE b.depth<32
            )
            SELECT COUNT(DISTINCT user_id) FROM branch;
            """, null, ("id", userId)))
            branchSize = (int)(await cmd.ExecuteScalarAsync(ct))!;

        return new
        {
            quota,
            invited_by = chain.Count > 0 ? chain[0] : null,
            chain,
            invites = invites.Select(SerializeInvite),
            tree,
            tree_shown = tree.Count,
            branch_size = branchSize
        };
    }

    private static async Task<IResult> DisableInviteBranch(long userId, JsonElement? body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!await EfAccountReads.UserExists(http, userId, ct)) return NotFoundError(10013, "Unknown User");
        bool includeUser = body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty("include_user", out var inc) && inc.ValueKind == JsonValueKind.True;
        var actorId = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var branch = new List<long>();
        await using (var cmd = AccountSql.Command(db, """
            WITH branch(user_id, depth) AS (
                SELECT user_id, 1 FROM dbo.instance_invite_users WHERE inviter_id=@id
                UNION ALL
                SELECT u.user_id, b.depth+1 FROM dbo.instance_invite_users u JOIN branch b ON u.inviter_id=b.user_id WHERE b.depth<32
            )
            SELECT DISTINCT user_id FROM branch;
            """, null, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) branch.Add(reader.GetInt64(0));

        var targets = includeUser ? new[] { userId }.Concat(branch).Distinct().ToList() : branch;
        var (disabled, skipped) = await DisableAccounts(db, targets, actorId, ct);
        return Results.Json(new { branch_size = branch.Count, disabled, skipped });
    }

    private static async Task<(int Disabled, int Skipped)> DisableAccounts(SqlConnection db, List<long> ids, long actorId, CancellationToken ct)
    {
        var candidates = ids.Where(id => id != actorId).Distinct().ToList();
        if (candidates.Count == 0) return (0, ids.Contains(actorId) ? 1 : 0);
        var idList = string.Join(",", candidates.Select((_, i) => $"@u{i}"));
        var staffIds = new HashSet<long>();
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT u.id FROM dbo.users u WHERE u.id IN ({idList}) AND
                  (u.rights & {StaffMask} <> 0 OR EXISTS (SELECT 1 FROM dbo.staff_role_members m WHERE m.user_id=u.id));
                """;
            for (int i = 0; i < candidates.Count; i++) cmd.Parameters.Add($"@u{i}", SqlDbType.BigInt).Value = candidates[i];
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) staffIds.Add(reader.GetInt64(0));
        }
        var targets = candidates.Where(id => !staffIds.Contains(id)).ToList();
        if (targets.Count > 0)
        {
            var targetList = string.Join(",", targets.Select((_, i) => $"@t{i}"));
            await using var cmd = db.CreateCommand();
            cmd.CommandText = $"""
                UPDATE dbo.users SET disabled=1 WHERE id IN ({targetList});
                UPDATE dbo.instance_invites SET revoked_at=SYSUTCDATETIME() WHERE creator_id IN ({targetList}) AND staff=0 AND revoked_at IS NULL;
                DELETE FROM dbo.sessions WHERE user_id IN ({targetList});
                """;
            for (int i = 0; i < targets.Count; i++) cmd.Parameters.Add($"@t{i}", SqlDbType.BigInt).Value = targets[i];
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return (targets.Count, staffIds.Count + (ids.Contains(actorId) ? 1 : 0));
    }

    // =========================================================================================
    // Instance invites admin: /api/admin/instance-invites
    // =========================================================================================

    private sealed record InviteRow(string Code, long? CreatorId, bool Staff, string? Note, int MaxUses, int Uses, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? RevokedAt, long? RevokedBy);

    private static readonly Regex InviteCodePattern = new("^[A-Za-z0-9]{6,32}$", RegexOptions.Compiled);
    private const string InviteAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    private static string NewInviteCode()
    {
        Span<char> buffer = stackalloc char[10];
        for (int i = 0; i < buffer.Length; i++) buffer[i] = InviteAlphabet[RandomNumberGenerator.GetInt32(InviteAlphabet.Length)];
        return new string(buffer);
    }

    private static InviteRow ReadInviteRow(SqlDataReader reader) => new(
        reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetBoolean(2),
        reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5),
        reader.GetDateTime(6), reader.IsDBNull(7) ? null : reader.GetDateTime(7),
        reader.IsDBNull(8) ? null : reader.GetDateTime(8), reader.IsDBNull(9) ? null : reader.GetInt64(9));

    private static string InviteState(InviteRow invite, DateTime now) =>
        invite.RevokedAt.HasValue ? "revoked"
        : invite.ExpiresAt.HasValue && invite.ExpiresAt.Value <= now ? "expired"
        : invite.MaxUses > 0 && invite.Uses >= invite.MaxUses ? "used_up"
        : "active";

    private static object SerializeInvite(InviteRow invite) => new
    {
        code = invite.Code,
        creator_id = invite.CreatorId.HasValue ? AccountSql.Id(invite.CreatorId.Value) : null,
        staff = invite.Staff,
        note = invite.Note,
        max_uses = invite.MaxUses,
        uses = invite.Uses,
        created_at = invite.CreatedAt,
        expires_at = invite.ExpiresAt,
        revoked_at = invite.RevokedAt,
        revoked_by = invite.RevokedBy.HasValue ? AccountSql.Id(invite.RevokedBy.Value) : null,
        state = InviteState(invite, DateTime.UtcNow)
    };

    private static async Task<object> SummarizeUser(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT username, JSON_VALUE(data,'$.global_name'), avatar, disabled, created_at FROM dbo.users WHERE id=@id;", null, ("id", userId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new { id = AccountSql.Id(userId) };
        return UserSummary(reader, userId, 0);
    }

    private static object UserSummary(SqlDataReader reader, long userId, int offset) => new
        {
            id = AccountSql.Id(userId), username = reader.GetString(offset), global_name = reader.IsDBNull(offset+1) ? null : reader.GetString(offset+1),
            avatar = reader.IsDBNull(offset+2) ? null : reader.GetString(offset+2), disabled = reader.GetBoolean(offset+3), created_at = reader.GetDateTime(offset+4)
        };

    private static async Task<Dictionary<string, object?>> AdminInviteRow(SqlConnection db, InviteRow invite, CancellationToken ct)
    {
        var dict = new Dictionary<string, object?>
        {
            ["code"] = invite.Code,
            ["creator_id"] = invite.CreatorId.HasValue ? AccountSql.Id(invite.CreatorId.Value) : null,
            ["staff"] = invite.Staff,
            ["note"] = invite.Note,
            ["max_uses"] = invite.MaxUses,
            ["uses"] = invite.Uses,
            ["created_at"] = invite.CreatedAt,
            ["expires_at"] = invite.ExpiresAt,
            ["revoked_at"] = invite.RevokedAt,
            ["revoked_by"] = invite.RevokedBy.HasValue ? AccountSql.Id(invite.RevokedBy.Value) : null,
            ["state"] = InviteState(invite, DateTime.UtcNow),
            ["creator"] = invite.CreatorId.HasValue ? await SummarizeUser(db, invite.CreatorId.Value, ct) : null
        };
        // EF twin of SELECT COUNT(*) FROM dbo.instance_invite_users WHERE invite_code=@code.
        dict["joined"] = await EfAccountReads.Bound(db).InstanceInviteUsers.CountAsync(u => u.InviteCode == invite.Code, ct);
        return dict;
    }

    private static void MapInstanceInvitesAdmin(WebApplication app)
    {
        var group = app.MapGroup("/api/admin/instance-invites").AddEndpointFilter(InstanceEndpoints.RequireSession);
        group.MapGet("", ListInstanceInvites).AddEndpointFilter(RequireRight(ViewUsersRight));
        group.MapPost("", CreateInstanceInvite).AddEndpointFilter(RequireRight(ManageUsersRight));
        group.MapGet("/{code}", GetInstanceInvite).AddEndpointFilter(RequireRight(ViewUsersRight));
        group.MapPost("/{code}/revoke", RevokeInstanceInvite).AddEndpointFilter(RequireRight(ManageUsersRight));
    }

    private static async Task<IResult> ListInstanceInvites(SpacebarDatabase database, string? state, string? q, string? creator_id, int? offset, int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var skip = Math.Max(0, offset ?? 0);
        var conditions = new List<string>();
        var parameters = new List<(string, object?)>();
        var now = DateTime.UtcNow;
        const string activeClause = "revoked_at IS NULL AND (expires_at IS NULL OR expires_at>@now) AND (max_uses=0 OR uses<max_uses)";
        if (state == "active") { conditions.Add(activeClause); parameters.Add(("now", now)); }
        else if (state == "inactive") { conditions.Add($"NOT ({activeClause})"); parameters.Add(("now", now)); }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var trimmed = q.Trim();
            if (trimmed.Length > 100) trimmed = trimmed[..100];
            var like = "%" + trimmed.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            conditions.Add("(code=@q OR note LIKE @like ESCAPE '\\')");
            parameters.Add(("q", trimmed));
            parameters.Add(("like", like));
        }
        if (!string.IsNullOrEmpty(creator_id) && long.TryParse(creator_id, out var creatorIdValue))
        {
            conditions.Add("creator_id=@creator");
            parameters.Add(("creator", creatorIdValue));
        }
        var where = conditions.Count > 0 ? "WHERE " + string.Join(" AND ", conditions) : "";

        await using var db = await database.OpenAsync(ct);
        int total;
        await using (var countCmd = AccountSql.Command(db, $"SELECT COUNT(*) FROM dbo.instance_invites {where};", null, parameters.ToArray()))
            total = (int)(await countCmd.ExecuteScalarAsync(ct))!;

        var invites = new List<InviteRow>();
        var pageParams = parameters.Concat(new (string, object?)[] { ("skip", skip), ("take", take) }).ToArray();
        await using (var cmd = AccountSql.Command(db, $"""
            SELECT code, creator_id, staff, note, max_uses, uses, created_at, expires_at, revoked_at, revoked_by
            FROM dbo.instance_invites {where} ORDER BY created_at DESC OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;
            """, null, pageParams))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) invites.Add(ReadInviteRow(reader));

        var rows = new List<Dictionary<string, object?>>();
        foreach (var invite in invites) rows.Add(await AdminInviteRow(db, invite, ct));

        // EF twin of SELECT [value] FROM dbo.config WHERE [key]=N'register_requireInvite'.
        var requireInviteJson = await EfAccountReads.Bound(db).ConfigEntries.AsNoTracking().Where(c => c.Key == "register_requireInvite").Select(c => c.Value).FirstOrDefaultAsync(ct);
        var inviteOnly = !string.IsNullOrEmpty(requireInviteJson) && JsonSerializer.Deserialize<JsonElement>(requireInviteJson).ValueKind == JsonValueKind.True;

        return Results.Json(new { invites = rows, total, offset = skip, limit = take, invite_only = inviteOnly });
    }

    private static async Task<IResult> CreateInstanceInvite(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        int maxUses = 1;
        int maxAgeSeconds = 0;
        string? note = null;
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("max_uses", out var mu) && mu.ValueKind == JsonValueKind.Number) maxUses = mu.GetInt32();
            if (body.TryGetProperty("max_age_seconds", out var ma) && ma.ValueKind == JsonValueKind.Number) maxAgeSeconds = ma.GetInt32();
            if (body.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String) note = n.GetString()?.Trim();
        }
        if (maxUses < 0 || maxUses > 10000) return BadRequestError(50035, "Uses must be between 0 (unlimited) and 10000");
        if (maxAgeSeconds < 0 || maxAgeSeconds > 365 * 86400) return BadRequestError(50035, "Expiry must be between 0 (never) and 365 days");
        if (!string.IsNullOrEmpty(note) && note.Length > 200) note = note[..200];

        var actorId = ClientCompatibility.UserId(http);
        var now = DateTime.UtcNow;
        var code = NewInviteCode();
        DateTime? expiresAt = maxAgeSeconds > 0 ? now.AddSeconds(maxAgeSeconds) : null;
        await using var db = await database.OpenAsync(ct);
        // Single-statement INSERT. staff=1, uses=0 and a null note/expiry match the omitted raw values.
        await using (var ins = EfAccountReads.Bound(db))
        {
            ins.InstanceInvites.Add(new Data.Entities.InstanceInvite
            {
                Code = code, CreatorId = actorId, Staff = true, Note = note,
                MaxUses = maxUses, Uses = 0, CreatedAt = now, ExpiresAt = expiresAt
            });
            await ins.SaveChangesAsync(ct);
        }

        var row = new InviteRow(code, actorId, true, note, maxUses, 0, now, expiresAt, null, null);
        return Results.Json(await AdminInviteRow(db, row, ct), statusCode: 201);
    }

    private static async Task<IResult> GetInstanceInvite(string code, SpacebarDatabase database, CancellationToken ct)
    {
        if (!InviteCodePattern.IsMatch(code)) return NotFoundError(10041, "Unknown invite");
        await using var db = await database.OpenAsync(ct);
        // EF twin of the invite row. A missing code is still Unknown invite.
        var invite = await EfAccountReads.Bound(db).InstanceInvites.AsNoTracking().Where(i => i.Code == code)
            .Select(i => new InviteRow(i.Code, i.CreatorId, i.Staff, i.Note, i.MaxUses, i.Uses, i.CreatedAt, i.ExpiresAt, i.RevokedAt, i.RevokedBy))
            .FirstOrDefaultAsync(ct);
        if (invite is null) return NotFoundError(10041, "Unknown invite");

        var joined = new List<object>();
        await using (var cmd = AccountSql.Command(db, "SELECT i.user_id, i.joined_at, u.username, JSON_VALUE(u.data,'$.global_name'), u.avatar, u.disabled, u.created_at FROM dbo.instance_invite_users i JOIN dbo.users u ON i.user_id=u.id WHERE i.invite_code=@code ORDER BY i.joined_at DESC;", null, ("code", code)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                joined.Add(new { user = UserSummary(reader, reader.GetInt64(0), 2), joined_at = reader.IsDBNull(1) ? null : (DateTime?)reader.GetDateTime(1) });

        int branchSize;
        await using (var cmd = AccountSql.Command(db, """
            WITH branch(user_id, depth) AS (
                SELECT user_id, 1 FROM dbo.instance_invite_users WHERE invite_code=@code
                UNION ALL
                SELECT u.user_id, b.depth+1 FROM dbo.instance_invite_users u JOIN branch b ON u.inviter_id=b.user_id WHERE b.depth<32
            )
            SELECT COUNT(DISTINCT user_id) FROM branch;
            """, null, ("code", code)))
            branchSize = (int)(await cmd.ExecuteScalarAsync(ct))!;

        var row = await AdminInviteRow(db, invite, ct);
        row["branch_size"] = branchSize;
        row["joined_users"] = joined;
        return Results.Json(row);
    }

    private static async Task<IResult> RevokeInstanceInvite(string code, JsonElement? body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (!InviteCodePattern.IsMatch(code)) return NotFoundError(10041, "Unknown invite");
        var actorId = ClientCompatibility.UserId(http);
        string disable = "none";
        if (body is { ValueKind: JsonValueKind.Object } b && b.TryGetProperty("disable", out var d) && d.ValueKind == JsonValueKind.String)
            disable = d.GetString() ?? "none";

        await using var db = await database.OpenAsync(ct);
        // EF twin of SELECT 1 FROM dbo.instance_invites WHERE code=@code.
        if (!await EfAccountReads.Bound(db).InstanceInvites.AsNoTracking().AnyAsync(i => i.Code == code, ct)) return NotFoundError(10041, "Unknown invite");

        await using (var revoke = AccountSql.Command(db, "UPDATE dbo.instance_invites SET revoked_at=SYSUTCDATETIME(), revoked_by=@actor WHERE code=@code AND revoked_at IS NULL;", null, ("actor", actorId), ("code", code)))
            await revoke.ExecuteNonQueryAsync(ct);

        var targets = new List<long>();
        if (disable is "branch" or "joined")
        {
            if (disable == "joined")
            {
                // EF twin of SELECT user_id FROM dbo.instance_invite_users WHERE invite_code=@code.
                targets.AddRange(await EfAccountReads.Bound(db).InstanceInviteUsers.AsNoTracking().Where(u => u.InviteCode == code).Select(u => u.UserId).ToListAsync(ct));
            }
            else
            {
            var sql = """
                  WITH branch(user_id, depth) AS (
                      SELECT user_id, 1 FROM dbo.instance_invite_users WHERE invite_code=@code
                      UNION ALL
                      SELECT u.user_id, b.depth+1 FROM dbo.instance_invite_users u JOIN branch b ON u.inviter_id=b.user_id WHERE b.depth<32
                  )
                  SELECT DISTINCT user_id FROM branch;
                  """;
            await using var cmd = AccountSql.Command(db, sql, null, ("code", code));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) targets.Add(reader.GetInt64(0));
            }
        }
        var (disabledCount, skipped) = targets.Count > 0 ? await DisableAccounts(db, targets, actorId, ct) : (0, 0);

        // EF twin of the post-revoke invite row (the code was confirmed to exist above).
        var invite = await EfAccountReads.Bound(db).InstanceInvites.AsNoTracking().Where(i => i.Code == code)
            .Select(i => new InviteRow(i.Code, i.CreatorId, i.Staff, i.Note, i.MaxUses, i.Uses, i.CreatedAt, i.ExpiresAt, i.RevokedAt, i.RevokedBy))
            .FirstAsync(ct);

        return Results.Json(new { invite = await AdminInviteRow(db, invite!, ct), disabled = disabledCount, skipped });
    }

    // =========================================================================================
    // Experiments admin: /api/admin/experiments (backed by dbo.config, same table/convention as
    // Protocol/InstancePolicy.cs and Accounts/AccountEndpoints.cs's Policy reader)
    // =========================================================================================

    private static async Task<Dictionary<string, JsonElement>> ReadConfigObject(SqlConnection db, SqlTransaction? tx, string key, CancellationToken ct)
    {
        // EF twin of SELECT [value] FROM dbo.config WHERE [key]=@key, sharing the caller's transaction when one is open.
        var json = await EfAccountReads.Bound(db, tx).ConfigEntries.AsNoTracking().Where(c => c.Key == key).Select(c => c.Value).FirstOrDefaultAsync(ct);
        if (string.IsNullOrEmpty(json)) return new Dictionary<string, JsonElement>();
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? new Dictionary<string, JsonElement>();
    }

    private static async Task WriteConfigValue(SqlConnection db, SqlTransaction? tx, string key, string json, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.config AS t USING (SELECT @key AS [key]) AS s ON t.[key]=s.[key]
            WHEN MATCHED THEN UPDATE SET [value]=@value
            WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (@key,@value);
            """, tx, ("key", key), ("value", json));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task ApplyExperimentGrant(SqlConnection db, SqlTransaction tx, string configKey, string id, string name, int variant, CancellationToken ct)
    {
        var grants = await ReadConfigObject(db, tx, configKey, ct);
        var current = grants.TryGetValue(id, out var existing) && existing.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(existing.GetRawText())!
            : new Dictionary<string, JsonElement>();
        if (variant == 0) current.Remove(name); else current[name] = JsonSerializer.SerializeToElement(variant);
        if (current.Count == 0) grants.Remove(id); else grants[id] = JsonSerializer.SerializeToElement(current);
        await WriteConfigValue(db, tx, configKey, JsonSerializer.Serialize(grants), ct);
    }

    private static readonly Regex ExperimentNamePattern = new(@"\A[A-Za-z0-9_.-]{1,128}\z", RegexOptions.Compiled);
    private static bool IsReservedExperimentName(string name) => name is "__proto__" or "constructor" or "prototype";

    private static void MapExperimentsAdmin(WebApplication app)
    {
        // discord-oss src/api/routes/apex/experiments.ts (optional auth) → getApexExperiments.
        app.MapGet("/api/apex/experiments", GetApexExperiments);
        var group = app.MapGroup("/api/admin/experiments").AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(RequireRight(OperatorRight));
        group.MapGet("", GetExperiments);
        group.MapGet("/catalog", GetExperimentsCatalog);
        group.MapPut("", PutExperimentGrant);
        group.MapPut("/rollout", PutExperimentRollout);
        group.MapGet("/rollout/{name}/users", GetExperimentRolloutUsers);
    }

    private static async Task<IResult> GetExperiments(SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var global = await ReadConfigObject(db, null, "experiments_global", ct);
        var users = await ReadConfigObject(db, null, "experiments_users", ct);
        var guilds = await ReadConfigObject(db, null, "experiments_guilds", ct);
        var rollouts = await ReadConfigObject(db, null, "experiments_rollouts", ct);
        // EF twin of SELECT COUNT(*) FROM dbo.users WHERE bot=0.
        var usersTotal = await EfAccountReads.Bound(db).Users.CountAsync(u => !u.Bot, ct);
        return Results.Json(new { global, users, guilds, rollouts, users_total = usersTotal });
    }

    private static async Task<IResult> GetExperimentsCatalog(IWebHostEnvironment environment, CancellationToken ct)
    {
        var cache = Path.Combine(environment.ContentRootPath, "assets", "cache");
        var names = new SortedSet<string>(StringComparer.Ordinal);
        if (Directory.Exists(cache))
            foreach (var file in Directory.EnumerateFiles(cache, "*.js"))
                foreach (Match match in Regex.Matches(await File.ReadAllTextAsync(file, ct), "[\"'`]((?:20[0-9]{2})-[0-9]{2}-[a-z][a-z0-9]*(?:-[a-z0-9]+)*)[\"'`]"))
                    names.Add(match.Groups[1].Value);
        return Results.Json(names.Reverse());
    }

    private static async Task<IResult> PutExperimentGrant(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return BadRequestError(50035, "Invalid Form Body");
        var target = body.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (target is not ("user" or "guild" or "global")) return BadRequestError(50035, "target must be user, guild or global");

        string? id = null;
        if (target != "global")
        {
            id = body.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String ? idProp.GetString() : null;
            if (id == "@me") id = ClientCompatibility.UserId(http).ToString(CultureInfo.InvariantCulture);
            if (id is null || !Regex.IsMatch(id, @"^\d{1,32}$")) return BadRequestError(50035, "id must be a snowflake or @me");
        }
        var name = body.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String ? nameProp.GetString() : null;
        if (name is null || !ExperimentNamePattern.IsMatch(name) || IsReservedExperimentName(name))
            return BadRequestError(50035, "name must be an experiment name");
        var variant = body.TryGetProperty("variant", out var variantProp) && variantProp.ValueKind == JsonValueKind.Number ? variantProp.GetInt32() : 1;
        if (variant < 0 || variant > 1000) return BadRequestError(50035, "variant must be a non-negative integer");
        bool includeOwnedGuilds = body.TryGetProperty("include_owned_guilds", out var incProp) && incProp.ValueKind == JsonValueKind.True;

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var guildsTouched = new List<string>();

        if (target == "global")
        {
            var global = await ReadConfigObject(db, tx, "experiments_global", ct);
            if (variant == 0) global.Remove(name); else global[name] = JsonSerializer.SerializeToElement(variant);
            await WriteConfigValue(db, tx, "experiments_global", JsonSerializer.Serialize(global), ct);
        }
        else if (target == "guild")
        {
            await ApplyExperimentGrant(db, tx, "experiments_guilds", id!, name, variant, ct);
            guildsTouched.Add(id!);
        }
        else
        {
            await ApplyExperimentGrant(db, tx, "experiments_users", id!, name, variant, ct);
            if (includeOwnedGuilds)
            {
                // EF twin of SELECT id FROM dbo.guilds WHERE owner_id=@id, inside the experiment transaction.
                long ownerId = long.Parse(id!, CultureInfo.InvariantCulture);
                var owned = await EfAccountReads.Bound(db, tx).Guilds.AsNoTracking().Where(g => g.OwnerId == ownerId).Select(g => g.Id).ToListAsync(ct);
                foreach (var g in owned)
                {
                    await ApplyExperimentGrant(db, tx, "experiments_guilds", g.ToString(CultureInfo.InvariantCulture), name, variant, ct);
                    guildsTouched.Add(g.ToString(CultureInfo.InvariantCulture));
                }
            }
        }
        await tx.CommitAsync(ct);
        return Results.Json(new { target, id, name, variant, guilds = guildsTouched });
    }

    private static async Task<IResult> PutExperimentRollout(JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return BadRequestError(50035, "Invalid Form Body");
        var name = body.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String ? nameProp.GetString() : null;
        if (name is null || !ExperimentNamePattern.IsMatch(name) || IsReservedExperimentName(name))
            return BadRequestError(50035, "name must be an experiment name");
        var percent = body.TryGetProperty("percent", out var percentProp) && percentProp.ValueKind == JsonValueKind.Number ? percentProp.GetDouble() : double.NaN;
        if (double.IsNaN(percent) || percent < 0 || percent > 100) return BadRequestError(50035, "percent must be between 0 and 100");
        var variant = body.TryGetProperty("variant", out var variantProp) && variantProp.ValueKind == JsonValueKind.Number ? variantProp.GetInt32() : 1;
        if (variant < 1 || variant > 1000) return BadRequestError(50035, "variant must be a positive integer");
        var rounded = Math.Floor(percent * 100 + 0.5) / 100;

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var rollouts = await ReadConfigObject(db, tx, "experiments_rollouts", ct);
        if (rounded == 0) rollouts.Remove(name); else rollouts[name] = JsonSerializer.SerializeToElement(new { percent = rounded, variant });
        await WriteConfigValue(db, tx, "experiments_rollouts", JsonSerializer.Serialize(rollouts), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { name, percent = rounded, variant });
    }

    // ApexExperiments.ts: murmurhash-js/murmurhash3_gc, seed zero. The assignment id is the
    // unsigned 32-bit hash; the rollout bucket is that hash mod 10000 (one bucket per basis point).
    private static uint Murmur3(ReadOnlySpan<byte> bytes)
    {
        static uint Mix(uint word) => System.Numerics.BitOperations.RotateLeft(word * 0xcc9e2d51u, 15) * 0x1b873593u;
        uint hash = 0;
        int offset = 0;
        for (; offset + 4 <= bytes.Length; offset += 4)
        {
            hash ^= Mix(BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]));
            hash = System.Numerics.BitOperations.RotateLeft(hash, 13) * 5 + 0xe6546b64u;
        }
        uint tail = 0;
        for (int i = offset; i < bytes.Length; i++) tail |= (uint)bytes[i] << (8 * (i - offset));
        hash ^= Mix(tail) ^ (uint)bytes.Length;
        hash = (hash ^ (hash >> 16)) * 0x85ebca6bu;
        hash = (hash ^ (hash >> 13)) * 0xc2b2ae35u;
        return hash ^ (hash >> 16);
    }
    private static long ExperimentHash(string name) => Murmur3(Encoding.ASCII.GetBytes(name));
    private static int RolloutBucket(string name, long userId) => (int)(Murmur3(Encoding.ASCII.GetBytes(name + ":" + AccountSql.Id(userId))) % 10000);
    private static bool InRollout(string name, long userId, double percent) => RolloutBucket(name, userId) < Math.Round(percent * 100);

    // getApexExperiments defaults at e9d908f3. Config strings are JSON.stringify of the upstream
    // objects (no spaces). Guild defaults are eligibility-only here (flag 8); their per-guild
    // variant/config is getGuildExperiments, which READY does not yet attach.
    private readonly record struct ApexDefault(string Name, int Variant, string? Config);
    private const int UseAsEligibility = 8;
    private static readonly ApexDefault[] UserExperimentDefaults =
    [
        new("2026-08-scheduled-messages", 1, """{"limit":25}"""),
        new("2026-03-message-bookmarks", 1, null),
        new("2026-07-message-bookmarks-v2", 1, """{"b":500,"r":100}"""),
        new("2026-08-mark-channel-unread", 1, null),
        new("2026-03-soundmoji-rendering", 1, null),
        new("2026-03-soundmoji-sending", 2, null),
        new("2026-09-soundboard-favorites", 2, null),
        new("2026-03-friend-request-message", 1, null),
        new("2026-09-connected-thread-sidebar", 1, null),
        new("2026-03-arborium-highlight", 1, null),
        new("2026-05-badge-discovery-milestone-2", 1, null),
        new("2026-08-badge-management", 1, null),
        new("2026-03-wysiwyg-user-profile-editing", 1, null),
        new("2026-06-gummy-bears", 1, null),
        new("2026-10-add-server-join-first", 1, null),
        new("2026-10-stage-unified-call-user", 1, null),
        new("2026-09-game-search-row", 1, null),
        new("2026-09-friends-sidebar", 2, null),
        // Phoenix client access gate: treatment unlocks the new client.
        new("2026-11-phoenix-app-access", 1, null),
        new("2026-11-phoenix-rollout", 1, null),
        new("2026-12-phoenix-app-access-desktop", 1, null),
        new("2026-12-phoenix-rollout-desktop", 1, null),
    ];
    // getGuildExperiments defaults. Config strings are JSON.stringify of the upstream objects.
    private readonly record struct GuildExperimentDefault(string Name, int Variant, string? Config);
    private static readonly GuildExperimentDefault[] GuildExperimentDefaults =
    [
        new("2026-04_server_theme", 1, """{"enabled":true,"inExperiment":true,"gatesApex":false,"rollbackEnabled":false}"""),
        new("2026-09-guild-spaces", 1, """{"enabled":true}"""),
        new("2026-10-guild-bulk-role-actions", 1, null),
        new("2026-07-app-channels", 1, null),
        new("2026-09-automod-application-rules", 1, null),
    ];
    private static readonly string[] GuildExperimentNames = [.. GuildExperimentDefaults.Select(d => d.Name)];

    private static bool TryInt(JsonElement element, out int value)
    {
        value = 0;
        return element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out value);
    }

    private static readonly JsonSerializerOptions ApexJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    // Apex Experiment Surface (docs: topics/experiments#apex-experiment-surface).
    internal enum ApexExperimentSurface { Api = 1, App = 2, DeveloperPortal = 3, AdminPanel = 4, AdsBudgetAb = 5, AvWorker = 6, Seo = 7, Marketing = 8 }
    // GET /apex/experiments only serves the client-facing surfaces; API, ADMIN_PANEL,
    // ADS_BUDGET_AB and AV_WORKER are internal.
    private static readonly ApexExperimentSurface[] ApexExperimentQuerySurfaces =
        [ApexExperimentSurface.App, ApexExperimentSurface.DeveloperPortal, ApexExperimentSurface.Seo, ApexExperimentSurface.Marketing];

    private static object?[] Assign(string name, int variant, int flags, string? config) =>
        [ExperimentHash(name), variant, flags, 1, variant, config];

    // getUserExperiments: one fixed user-reporting assignment. The tuple is eight ints
    // (hash, 0, bucket, 0, 0, -1, 0, 0), not the six-cell apex assignment.
    internal static object[] UserExperiments(long userId) =>
        userId == 0 ? [] : [
            new object[] { ExperimentHash("2023-09_iar_user_reporting"), 0, 1, 0, 0, -1, 0, 0 },
            // Native client access gate (ops-surfaces/client_access.rs): the app is gated on these
            // two experiments; a missing assignment makes the gate fail closed with "No Access".
            new object[] { ExperimentHash("2026-11-phoenix-app-access"), 0, 1, 0, 0, -1, 0, 0 },
            new object[] { ExperimentHash("2026-11-phoenix-rollout"), 0, 1, 0, 0, -1, 0, 0 },
            // Hash-algorithm variants so the native gate matches whichever digest it uses.
            new object[] { unchecked((long)0xab23a967u), 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 2022898185L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { unchecked((long)0x8045dcb3u), 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 1480910896L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 912547394L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 1208182628L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 1898782242L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 1080966340L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 1767587857L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 423614900L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { unchecked((long)0xDF56A5C0u), 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 865574362L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 51942673L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 1201459052L, 0, 1, 0, 0, -1, 0, 0 }, new object[] { 1165298734L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 2449862875L, 0, 1, 0, 0, -1, 0, 0 }, new object[] { 919636605L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 2567563569L, 0, 1, 0, 0, -1, 0, 0 }, new object[] { 3454738111L, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 2208670926L, 0, 1, 0, 0, -1, 0, 0 }, new object[] { 3339844856L, 0, 1, 0, 0, -1, 0, 0 },
            // Full xxh64 digests: the client's experiment store keys by the 64-bit name hash.
            new object[] { 5004884769429742444UL, 0, 1, 0, 0, -1, 0, 0 }, new object[] { 3949804747083276507UL, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 14838550155510335793UL, 0, 1, 0, 0, -1, 0, 0 }, new object[] { 14326474849560081102UL, 0, 1, 0, 0, -1, 0, 0 },
            new object[] { 10672813662031473463UL, 0, 1, 0, 0, -1, 0, 0 }];

    internal static Task<Dictionary<string, JsonElement>> GuildExperimentGrants(SqlConnection db, SqlTransaction? tx, CancellationToken ct) =>
        ReadConfigObject(db, tx, "experiments_guilds", ct);

    // getGuildExperiments. A guild with every variant forced to 0 (or no defaults left) returns
    // null, which READY omits rather than sending an empty assignment list.
    internal static object? GuildExperiments(IReadOnlyDictionary<string, JsonElement> guilds, long guildId)
    {
        var grants = guilds.TryGetValue(AccountSql.Id(guildId), out var stored) && stored.ValueKind == JsonValueKind.Object
            ? stored : default;
        var rows = new List<object?[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var def in GuildExperimentDefaults)
        {
            seen.Add(def.Name);
            var variant = def.Variant;
            if (grants.ValueKind == JsonValueKind.Object && grants.TryGetProperty(def.Name, out var granted))
            {
                if (!TryInt(granted, out variant)) continue;
            }
            if (variant <= 0) continue;
            rows.Add(Assign(def.Name, variant, 0, def.Config));
        }
        if (grants.ValueKind == JsonValueKind.Object)
            foreach (var grant in grants.EnumerateObject())
            {
                if (!seen.Add(grant.Name) || !TryInt(grant.Value, out var variant) || variant <= 0) continue;
                rows.Add(Assign(grant.Name, variant, 0, null));
            }
        return rows.Count == 0 ? null : new { evaluation_id = (string?)null, assignments = rows };
    }

    // getApexExperiments. READY and GET /api/apex/experiments share this so the two payloads cannot drift.
    // An anonymous caller (userId 0) gets the empty assignments object upstream returns without a user.
    internal static async Task<object> ApexExperiments(SqlConnection db, SqlTransaction? tx, long userId, CancellationToken ct)
    {
        if (userId == 0) return new { assignments = new Dictionary<string, object>() };
        var global = await ReadConfigObject(db, tx, "experiments_global", ct);
        var users = await ReadConfigObject(db, tx, "experiments_users", ct);
        var guilds = await ReadConfigObject(db, tx, "experiments_guilds", ct);
        var rollouts = await ReadConfigObject(db, tx, "experiments_rollouts", ct);

        // Spread order matches getApexExperiments: rollout, then global, then this user's grants.
        var overrides = new Dictionary<string, int>(StringComparer.Ordinal);
        var suppressed = new HashSet<string>(StringComparer.Ordinal);
        void Note(string name, JsonElement element)
        {
            if (TryInt(element, out var variant)) { suppressed.Remove(name); overrides[name] = variant; }
            else { overrides.Remove(name); suppressed.Add(name); }
        }
        foreach (var (name, rollout) in rollouts)
        {
            if (rollout.ValueKind != JsonValueKind.Object || !rollout.TryGetProperty("percent", out var percent) || percent.ValueKind != JsonValueKind.Number
                || !rollout.TryGetProperty("variant", out var rolloutVariant)) continue;
            if (InRollout(name, userId, percent.GetDouble())) Note(name, rolloutVariant);
        }
        foreach (var (name, variant) in global) Note(name, variant);
        if (users.TryGetValue(AccountSql.Id(userId), out var grants) && grants.ValueKind == JsonValueKind.Object)
            foreach (var grant in grants.EnumerateObject()) Note(grant.Name, grant.Value);

        var rows = new List<object?[]>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var def in UserExperimentDefaults)
        {
            seen.Add(def.Name);
            if (suppressed.Contains(def.Name)) continue;
            var variant = overrides.TryGetValue(def.Name, out var over) ? over : def.Variant;
            if (variant <= 0) continue;
            rows.Add(Assign(def.Name, variant, 0, def.Config));
        }
        foreach (var (name, variant) in overrides)
        {
            if (!seen.Add(name) || suppressed.Contains(name) || variant <= 0) continue;
            rows.Add(Assign(name, variant, 0, null));
        }

        var guildNames = new List<string>();
        var guildSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in GuildExperimentNames)
            if (guildSeen.Add(name)) guildNames.Add(name);
        foreach (var (_, grantsEl) in guilds)
        {
            if (grantsEl.ValueKind != JsonValueKind.Object) continue;
            foreach (var grant in grantsEl.EnumerateObject())
                if (guildSeen.Add(grant.Name)) guildNames.Add(grant.Name);
        }
        foreach (var name in guildNames)
        {
            var hash = ExperimentHash(name);
            var existing = rows.Find(row => row[0] is long existingHash && existingHash == hash);
            if (existing is not null) existing[2] = (int)existing[2]! | UseAsEligibility;
            else rows.Add(Assign(name, 1, UseAsEligibility, null));
        }

        return new
        {
            assignments = new Dictionary<string, object>
            {
                ["1"] = new Dictionary<string, object>
                {
                    [AccountSql.Id(userId)] = new { evaluation_id = (string?)null, assignments = rows }
                }
            }
        };
    }

    private static async Task<IResult> GetApexExperiments(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        // The documented surface query is optional (older callers omit it); when sent it must
        // name a client-facing surface.
        if (http.Request.Query.TryGetValue("surface", out var surfaceValue)
            && (!int.TryParse(surfaceValue.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var surface)
                || !ApexExperimentQuerySurfaces.Contains((ApexExperimentSurface)surface)))
            return BadRequestError(50035, "Invalid Form Body");
        var user = await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
        await using var db = await database.OpenAsync(ct);
        return Results.Json(await ApexExperiments(db, null, user ?? 0, ct), ApexJson);
    }

    private static async Task<IResult> GetExperimentRolloutUsers(string name, long? after, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var rollouts = await ReadConfigObject(db, null, "experiments_rollouts", ct);
        if (!rollouts.TryGetValue(name, out var rolloutEl) || rolloutEl.ValueKind != JsonValueKind.Object)
            return NotFoundError(10041, "No rollout for that experiment");
        var percent = rolloutEl.GetProperty("percent").GetDouble();
        var variant = rolloutEl.GetProperty("variant").GetInt32();

        var sql = after.HasValue
            ? "SELECT TOP (2001) id, username, discriminator, JSON_VALUE(data,'$.global_name'), avatar FROM dbo.users WHERE bot=0 AND id>@after ORDER BY id ASC;"
            : "SELECT TOP (2001) id, username, discriminator, JSON_VALUE(data,'$.global_name'), avatar FROM dbo.users WHERE bot=0 ORDER BY id ASC;";
        var parameters = after.HasValue ? new (string, object?)[] { ("after", after.Value) } : [];
        var page = new List<(long Id, string Username, string Discriminator, string? GlobalName, string? Avatar)>();
        await using (var cmd = AccountSql.Command(db, sql, null, parameters))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                page.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));

        var scanned = page.Count > 2000 ? page.Take(2000).ToList() : page;
        var users = scanned.Where(u => InRollout(name, u.Id, percent)).Select(u => new
        {
            id = AccountSql.Id(u.Id), username = u.Username, discriminator = u.Discriminator, global_name = u.GlobalName, avatar = u.Avatar, bucket = RolloutBucket(name, u.Id)
        });
        return Results.Json(new { name, percent, variant, users, next_cursor = page.Count > 2000 ? AccountSql.Id(scanned[^1].Id) : null });
    }

    // =========================================================================================
    // Settings admin: GET/PATCH /api/admin/settings (instance config over API)
    // Reads/writes the same dbo.config key/value rows Accounts/AccountEndpoints.cs's Policy and
    // Protocol/InstanceSettings.cs already read per-request, so PATCHing e.g. register_requireInvite
    // takes effect on the very next registration attempt -- no caching to invalidate.
    // =========================================================================================

    private static async Task<Dictionary<string, JsonElement>> ReadSettingsRows(SqlConnection db, CancellationToken ct)
    {
        // EF twin of the settings key scan. [_] is a LIKE character class for a literal underscore,
        // so the patterns are passed through unchanged and the column collation still applies.
        string[] exact = ["passwordReset_requireCaptcha", "security_statsWorldReadable",
            "security_captcha_enabled", "security_captcha_capMode", "security_captcha_sitekey", "security_captcha_secret",
            "security_captcha_instance", "security_captcha_blockAutomatedBrowsers"];
        var found = await EfAccountReads.Bound(db).ConfigEntries.AsNoTracking()
            .Where(c => EF.Functions.Like(c.Key, "general[_]%") || EF.Functions.Like(c.Key, "register[_]%")
                || EF.Functions.Like(c.Key, "login[_]%") || EF.Functions.Like(c.Key, "defaults[_]user[_]%")
                || exact.Contains(c.Key))
            .Select(c => new { c.Key, c.Value }).ToListAsync(ct);
        var rows = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in found)
            if (row.Value is not null) rows[row.Key] = JsonSerializer.Deserialize<JsonElement>(row.Value);
        return rows;
    }

    private static bool GetSettingBool(Dictionary<string, JsonElement> rows, IConfiguration config, string key, bool fallback)
    {
        var native = config["Spacebar:" + key.Replace('_', ':')];
        if (native is not null) return bool.Parse(native);
        return rows.TryGetValue(key, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False ? el.GetBoolean() : fallback;
    }

    private static string? GetSettingString(Dictionary<string, JsonElement> rows, IConfiguration config, string key)
    {
        var native = config["Spacebar:" + key.Replace('_', ':')];
        if (native is not null) return native;
        return rows.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    }

    private static object BuildSettingsPayload(Dictionary<string, JsonElement> rows, IConfiguration configuration) => new
    {
        general = new
        {
            instanceName = GetSettingString(rows, configuration, "general_instanceName"),
            instanceDescription = GetSettingString(rows, configuration, "general_instanceDescription"),
            frontPage = GetSettingString(rows, configuration, "general_frontPage"),
            tosPage = GetSettingString(rows, configuration, "general_tosPage"),
            privacyPage = GetSettingString(rows, configuration, "general_privacyPage"),
            guidelinesPage = GetSettingString(rows, configuration, "general_guidelinesPage"),
            correspondenceEmail = GetSettingString(rows, configuration, "general_correspondenceEmail")
        },
        register = new
        {
            disabled = GetSettingBool(rows, configuration, "register_disabled", false),
            allowNewRegistration = GetSettingBool(rows, configuration, "register_allowNewRegistration", true),
            requireInvite = GetSettingBool(rows, configuration, "register_requireInvite", false),
            requireCaptcha = GetSettingBool(rows, configuration, "register_requireCaptcha", true),
            blacklistedUsernames = Array.Empty<string>(),
            guestsRequireInvite = GetSettingBool(rows, configuration, "register_guestsRequireInvite", true),
            allowMultipleAccounts = GetSettingBool(rows, configuration, "register_allowMultipleAccounts", true),
            email = new { required = GetSettingBool(rows, configuration, "register_email_required", false) },
            dateOfBirth = new { required = GetSettingBool(rows, configuration, "register_dateOfBirth_required", true) },
            password = new { required = GetSettingBool(rows, configuration, "register_password_required", false) }
        },
        client = new { instanceName = "", icon = (string?)null, logo = (string?)null, loadingTips = Array.Empty<string>(), loadingSvg = (string?)null },
        user = new { identityBlockedTerms = Array.Empty<string>() },
        guild = new { defaultFeatures = Array.Empty<string>(), publicThreadsInvitable = true },
        network = new { forwardedFor = (string?)null, trustedProxies = "" },
        rate = new Dictionary<string, object>
        {
            ["ip"] = new { count = 100, window = 60 },
            ["global"] = new { count = 1000, window = 60 },
            ["error"] = new { count = 50, window = 60 },
            ["login"] = new { count = 10, window = 60 },
            ["register"] = new { count = 10, window = 600 },
            ["OPERATOR"] = new { count = 100, window = 60 },
            ["MANAGE_GUILDS"] = new { count = 100, window = 60 },
            ["MANAGE_MESSAGES"] = new { count = 100, window = 60 },
            ["MANAGE_USERS"] = new { count = 100, window = 60 },
            ["BYPASS_RATE_LIMITS"] = new { count = 100, window = 60 },
            ["CREATE_GUILDS"] = new { count = 100, window = 60 },
            ["CREATE_INVITES"] = new { count = 100, window = 60 },
            ["JOIN_GUILDS"] = new { count = 100, window = 60 },
            ["SELF_ADD_REACTIONS"] = new { count = 100, window = 60 },
            ["SELF_DELETE_MESSAGES"] = new { count = 100, window = 60 },
            ["SELF_EDIT_MESSAGES"] = new { count = 100, window = 60 },
            ["SEND_MESSAGES"] = new { count = 100, window = 60 },
            ["KICK_BAN_MEMBERS"] = new { count = 100, window = 60 },
            ["SELF_LEAVE_GROUPS"] = new { count = 100, window = 60 },
            ["PRESENCE"] = new { count = 100, window = 60 },
            ["SEND_BACKDATED_EVENTS"] = new { count = 100, window = 60 },
            ["USE_MASS_INVITES"] = new { count = 100, window = 60 },
            ["VIEW_USERS"] = new { count = 100, window = 60 },
            ["MODERATE_USERS"] = new { count = 100, window = 60 },
            ["VIEW_MODERATION"] = new { count = 100, window = 60 },
            ["SUPPORT_USERS"] = new { count = 100, window = 60 },
            ["MANAGE_STAFF"] = new { count = 100, window = 60 },
            ["VIEW_AUDIT_LOG"] = new { count = 100, window = 60 },
            ["TESTING_PRESENCE"] = new { count = 100, window = 60 }
        },
        captcha = new
        {
            capMode = GetSettingString(rows, configuration, "security_captcha_capMode") ?? "core",
            enabled = GetSettingBool(rows, configuration, "security_captcha_enabled", false),
            sitekey = GetSettingString(rows, configuration, "security_captcha_sitekey"),
            instance = GetSettingString(rows, configuration, "security_captcha_instance"),
            secret_set = !string.IsNullOrEmpty(GetSettingString(rows, configuration, "security_captcha_secret")),
            active = GetSettingBool(rows, configuration, "security_captcha_enabled", false)
                && !string.IsNullOrEmpty(GetSettingString(rows, configuration, "security_captcha_sitekey")),
            blockAutomatedBrowsers = GetSettingBool(rows, configuration, "security_captcha_blockAutomatedBrowsers", true)
        },
        login = new
        {
            requireCaptcha = GetSettingBool(rows, configuration, "login_requireCaptcha", false),
            requireVerification = GetSettingBool(rows, configuration, "login_requireVerification", false),
            allowUsername = GetSettingBool(rows, configuration, "login_allowUsername", true)
        },
        defaults = new { user = new { verified = GetSettingBool(rows, configuration, "defaults_user_verified", true) } },
        passwordReset = new { requireCaptcha = GetSettingBool(rows, configuration, "passwordReset_requireCaptcha", false) },
        security = new { statsWorldReadable = GetSettingBool(rows, configuration, "security_statsWorldReadable", false) }
    };

    private static void MapSettingsAdmin(WebApplication app)
    {
        var group = app.MapGroup("/api/admin/settings").AddEndpointFilter(InstanceEndpoints.RequireSession).AddEndpointFilter(RequireRight(OperatorRight));
        group.MapGet("", GetSettings);
        group.MapPatch("", PatchSettings);
    }

    private static async Task<IResult> GetSettings(SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var rows = await ReadSettingsRows(db, ct);
        return Results.Json(BuildSettingsPayload(rows, configuration));
    }

    private static async Task<IResult> PatchSettings(JsonElement body, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return BadRequestError(50035, "Invalid Form Body");
        var writes = new List<(string Key, JsonElement Value)>();

        void Str(string section, string field, string key)
        {
            if (!body.TryGetProperty(section, out var s) || s.ValueKind != JsonValueKind.Object || !s.TryGetProperty(field, out var v)) return;
            if (v.ValueKind == JsonValueKind.String)
            {
                var value = v.GetString()!.Trim();
                writes.Add((key, JsonSerializer.SerializeToElement(value.Length == 0 ? null : value)));
            }
            else if (v.ValueKind == JsonValueKind.Null) writes.Add((key, JsonSerializer.SerializeToElement((string?)null)));
        }
        void Bool(string section, string field, string key)
        {
            if (body.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object &&
                s.TryGetProperty(field, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                writes.Add((key, JsonSerializer.SerializeToElement(v.GetBoolean())));
        }
        void NestedBool(string section, string nested, string field, string key)
        {
            if (body.TryGetProperty(section, out var s) && s.ValueKind == JsonValueKind.Object &&
                s.TryGetProperty(nested, out var n) && n.ValueKind == JsonValueKind.Object &&
                n.TryGetProperty(field, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False)
                writes.Add((key, JsonSerializer.SerializeToElement(v.GetBoolean())));
        }

        Str("general", "instanceName", "general_instanceName");
        Str("general", "instanceDescription", "general_instanceDescription");
        Str("general", "frontPage", "general_frontPage");
        Str("general", "tosPage", "general_tosPage");
        Str("general", "privacyPage", "general_privacyPage");
        Str("general", "guidelinesPage", "general_guidelinesPage");
        Str("general", "correspondenceEmail", "general_correspondenceEmail");
        Bool("register", "disabled", "register_disabled");
        Bool("register", "allowNewRegistration", "register_allowNewRegistration");
        Bool("register", "requireInvite", "register_requireInvite");
        Bool("register", "guestsRequireInvite", "register_guestsRequireInvite");
        Bool("register", "allowMultipleAccounts", "register_allowMultipleAccounts");
        NestedBool("register", "email", "required", "register_email_required");
        NestedBool("register", "dateOfBirth", "required", "register_dateOfBirth_required");
        NestedBool("register", "password", "required", "register_password_required");
        Str("captcha", "capMode", "security_captcha_capMode");
        Str("captcha", "sitekey", "security_captcha_sitekey");
        Str("captcha", "instance", "security_captcha_instance");
        Str("captcha", "secret", "security_captcha_secret");
        Bool("captcha", "enabled", "security_captcha_enabled");
        Bool("captcha", "blockAutomatedBrowsers", "security_captcha_blockAutomatedBrowsers");
        Bool("login", "requireCaptcha", "login_requireCaptcha");
        Bool("login", "requireVerification", "login_requireVerification");
        Bool("login", "allowUsername", "login_allowUsername");
        NestedBool("defaults", "user", "verified", "defaults_user_verified");
        Bool("passwordReset", "requireCaptcha", "passwordReset_requireCaptcha");
        Bool("security", "statsWorldReadable", "security_statsWorldReadable");

        var wantsVerification = writes.Any(w => w.Key == "login_requireVerification" && w.Value.ValueKind == JsonValueKind.True);
        if (wantsVerification)
        {
            var emailRequiredWrite = writes.FirstOrDefault(w => w.Key == "register_email_required");
            bool emailRequired;
            if (emailRequiredWrite.Key is not null) emailRequired = emailRequiredWrite.Value.GetBoolean();
            else
            {
                await using var probeDb = await database.OpenAsync(ct);
                emailRequired = GetSettingBool(await ReadSettingsRows(probeDb, ct), configuration, "register_email_required", false);
            }
            if (!emailRequired) return BadRequestError(50035, "Require an email address at sign-up before requiring a verified email");
        }

        if (writes.Count > 0)
        {
            await using var db = await database.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            foreach (var (key, value) in writes)
                await WriteConfigValue(db, tx, key, JsonSerializer.Serialize(value), ct);
            await tx.CommitAsync(ct);
        }
        return await GetSettings(database, configuration, ct);
    }
}

public static partial class AccountEndpoints
{
    internal static async Task<(bool Available, IResult? Error)> AdminResetMail(SqlConnection db, SqlTransaction tx,
        IConfiguration config, string? email, string link, bool send, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(email)) return (false, null);
        AccountMailer mailer;
        try { mailer = await AccountMailer.Open(db, tx, config, ct); }
        catch (AccountError) { return (false, null); }
        try
        {
            if (send) await mailer.Send(email, "Reset your Spacebar password", "Use this link within one hour:\n\n" + link, ct);
        }
        catch (AccountError error) { return (true, error.Result); }
        return (true, null);
    }
}
