// SPDX-License-Identifier: AGPL-3.0-or-later
// Account standing, appeals and consent. Ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577:
//   routes/safety-hub/@me/index.ts, routes/safety-hub/request-review/#classification_id.ts,
//   util/utility/accountStanding.ts (toClassification / automaticAccountStanding / isActiveViolation)
//   and routes/users/@me/consent.ts (account preferences).
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static partial class StandingAndAppeals
{
    private static IResult Error(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);

    /// <summary>Single entry point for this slice; the host adds exactly one line for it.</summary>
    public static void MapUserSafety(this WebApplication app)
    {
        // Age check/request/wallet routes trust a signed appeal ticket, not a session. They must be
        // mapped on the application itself, outside the RequireSession group below.
        app.MapAgeRoutes();
        var api = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);
        api.MapGet("/safety-hub/@me", Standing);
        // Anonymous suspended-user routes carry a signed appeal ticket in the body (docs
        // safety-hub.mdx); they cannot sit inside the RequireSession group.
        app.MapPost("/api/safety-hub/suspended/@me", DocsSuspendedHub);
        app.MapPut("/api/safety-hub/suspended/request-review/{classificationId:long}", DocsSuspendedRequestReview);
        app.MapPost("/api/safety-hub/suspended/check-verification", DocsCheckVerification);
        app.MapPost("/api/safety-hub/suspended/request-verification", DocsRequestVerification);
        api.MapGet("/safety-hub/suspended/@me", Standing);
        api.MapPut("/safety-hub/request-review/{classificationId:long}", DocsRequestReview);
        api.MapPost("/safety-hub/request-review/{classificationId:long}", RequestReview);
        api.MapGet("/users/@me/consent", GetConsent);
        api.MapPost("/users/@me/consent", PostConsent);
        api.MapPost("/mfa/finish", MfaFinish);
        api.MapGet("/users/@me/instance-invites", ListInstanceInvites);
        api.MapPost("/users/@me/instance-invites", CreateInstanceInvite);
        api.MapDelete("/users/@me/instance-invites/{code}", RevokeInstanceInvite);
    }

    // ------------------------------------------------------------------ account standing

    // The rule name shown for each classification type (accountStanding.ts VIOLATION_TYPE_LABELS).
    private static readonly Dictionary<int, string> ViolationLabels = new()
    {
        [1] = "Other", [100] = "Unsolicited adult content", [200] = "Non-consensual adult content", [210] = "Glorifying violence",
        [220] = "Hate speech", [230] = "Cracked accounts", [240] = "Illicit goods", [250] = "Social engineering", [280] = "Child safety",
        [290] = "Harassment and bullying", [310] = "Harassment and bullying", [320] = "Hateful conduct", [390] = "Harassment and bullying",
        [711] = "Impersonation", [720] = "Ban evasion", [3010] = "Malicious conduct", [3030] = "Spam", [4000] = "Non-consensual adult content",
        [4010] = "Fraud", [5090] = "Self-harm", [5305] = "Doxxing", [5411] = "Underage user", [5440] = "Copyright infringement"
    };

    private sealed record Violation(long Id, int Type, string Description, JsonElement Actions, DateTime Expires, JsonElement Flagged, int? AppealStatus);

    // A violation counts against the user until it expires, unless an appeal overturned it (CLASSIFICATION_INVALIDATED = 3).
    private static bool IsActive(Violation v, DateTime now) => v.Expires > now && v.AppealStatus != 3;

    // actions and flagged_content are JSON arrays. JsonNode.GetValue only accepts a JsonValue, so an
    // array (including the column default []) has to be deserialized as an element, not unwrapped.
    private static JsonElement JsonArray(string text) => string.IsNullOrEmpty(text)
        ? JsonSerializer.SerializeToElement(Array.Empty<object>())
        : JsonSerializer.Deserialize<JsonElement>(text);

    private static async Task<IResult> Standing(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        bool disabled; DateTime? suspendedUntil; int? overrideState; string username, discriminator; DateTime? ageRestrictedUntil;
        await using (var cmd = AccountSql.Command(db, """
            SELECT u.disabled,s.suspended_until,u.account_standing,u.username,u.discriminator,u.age_restricted_until FROM dbo.users u
            LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id WHERE u.id=@id;
            """, null, ("id", user)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.Unauthorized();
            disabled = reader.GetBoolean(0);
            suspendedUntil = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
            overrideState = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            username = reader.GetString(3);
            discriminator = reader.GetString(4);
            ageRestrictedUntil = reader.IsDBNull(5) ? null : AccountSql.Utc(reader.GetValue(5)).UtcDateTime;
        }

        var violations = new List<Violation>();
        await using (var rows = AccountSql.Command(db, """
            SELECT id,classification_type,description,actions,expires_at,flagged_content,appeal_status FROM dbo.user_violations
            WHERE user_id=@id ORDER BY created_at DESC;
            """, null, ("id", user)))
        await using (var reader = await rows.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                violations.Add(new Violation(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), JsonArray(reader.GetString(3)),
                    AccountSql.Utc(reader.GetValue(4)).UtcDateTime, JsonArray(reader.GetString(5)), reader.IsDBNull(6) ? null : reader.GetInt32(6)));

        string explainer;
        await using (var link = AccountSql.Command(db, "SELECT [value] FROM dbo.config WHERE [key]=N'general_tosPage';", null))
        {
            var raw = await link.ExecuteScalarAsync(ct) as string;
            explainer = raw is not null && JsonNode.Parse(raw) is JsonValue value ? value.GetValue<string>() ?? "" : "";
        }

        var now = DateTime.UtcNow;
        int active = violations.Count(v => IsActive(v, now));
        // automaticAccountStanding: suspended for disabled/suspended accounts, otherwise one step down per active violation.
        int automatic = disabled || (suspendedUntil.HasValue && suspendedUntil.Value > now) ? 500 : active switch { 0 => 100, 1 => 200, 2 => 300, _ => 400 };
        // accountStanding.ts: a still-active age_restricted_until is SUSPENDED even when staff set account_standing.
        // Compare ticks, not Kind: SQL datetime2 comes back Unspecified and must not be shifted through local time.
        bool ageRestricted = ageRestrictedUntil is { } until && until > now;
        int state = ageRestricted ? 500 : overrideState ?? automatic;

        var classifications = violations.Select(v => (object)new
        {
            id = AccountSql.Id(v.Id),
            classification_type = v.Type,
            // The client prints this after "You broke the rules for", so it is the rule; staff's own words go in staff_message.
            description = ViolationLabels.GetValueOrDefault(v.Type, ViolationLabels[1]),
            staff_message = v.Description,
            explainer_link = explainer,
            actions = v.Actions.ValueKind == JsonValueKind.Array
                ? v.Actions.EnumerateArray().Select((action, i) => (object)new
                {
                    id = AccountSql.Id(v.Id) + i.ToString(CultureInfo.InvariantCulture),
                    action_type = action.ValueKind == JsonValueKind.Object && action.TryGetProperty("action_type", out var kind) && kind.TryGetInt32(out var number) ? number : 0,
                    descriptions = action.ValueKind == JsonValueKind.Object && action.TryGetProperty("descriptions", out var descriptions) && descriptions.ValueKind == JsonValueKind.Array
                        ? descriptions.EnumerateArray().Select(x => x.ToString()).ToArray()
                        : Array.Empty<string>()
                }).ToArray()
                : Array.Empty<object>(),
            max_expiration_time = v.Expires.ToString("O", CultureInfo.InvariantCulture),
            flagged_content = v.Flagged,
            // null tells the client the user can still appeal.
            appeal_status = v.AppealStatus is int appealStatus ? (object)new { status = appealStatus } : null,
            is_coppa = false,
            is_spam = v.Type == 3030,
            appeal_ingestion_type = 2
        }).ToList();
        return Results.Json(new
        {
            classifications,
            guild_classifications = Array.Empty<object>(),
            account_standing = new { state },
            is_dsa_eligible = true,
            username,
            discriminator,
            is_appeal_eligible = true,
            appeal_eligibility = new[] { 1, 2, 3 }
        });
    }

    // ------------------------------------------------------------------ appeals

    // Pinned #classification_id.ts: a user appealing one of their own violations. signal is the reason they picked
    // (0 didn't break the rules, 1 too strict, 2 disagree with the penalty, 3 something else).
    private static async Task<IResult> RequestReview(long classificationId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long user = ClientCompatibility.UserId(http);
        // Upstream throws a plain HTTPError: ErrorHandler keeps the HTTP status as code and adds the
        // request line, so the body is {code: status, message, request} - not a code 0.
        IResult ReviewError(int status, string message) =>
            Results.Json(new { code = status, message, request = SpacebarHttp.RequestLine(http.Request) }, statusCode: status);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // No row -> null; a row whose appeal_status column is NULL -> DBNull. Only the former is "unknown".
        await using (var lookup = AccountSql.Command(db, "SELECT appeal_status FROM dbo.user_violations WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND user_id=@u;", tx, ("id", classificationId), ("u", user)))
        {
            var current = await lookup.ExecuteScalarAsync(ct);
            if (current is null) return ReviewError(404, "Unknown violation");
            if (current is not DBNull) return ReviewError(400, "This violation has already been appealed");
        }

        int? signal = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("signal", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var picked) && picked is >= 0 and <= 3 ? picked : null;
        string? input = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("user_input", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        await using (var appeal = AccountSql.Command(db, """
            UPDATE dbo.user_violations SET appeal_status=1,appealed_at=SYSUTCDATETIME(),appeal_signal=@signal,appeal_user_input=LEFT(@input,2000)
            WHERE id=@id AND user_id=@u AND appeal_status IS NULL;
            """, tx, ("id", classificationId), ("u", user), ("signal", signal), ("input", input)))
        {
            // Compare-and-set: the serializable lookup above already holds the row lock, and
            // upstream's safetyNotices appeal write predicates on appeal_status IS NULL too.
            // Zero affected rows means a concurrent appeal won between the read and the write.
            if (await appeal.ExecuteNonQueryAsync(ct) == 0) return ReviewError(400, "This violation has already been appealed");
        }
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    // ------------------------------------------------------------------ consent

    private static readonly string[] ConsentTypes = ["usage_statistics", "personalization"];

    private static Dictionary<string, bool> Consents(JsonElement preferences)
    {
        var consents = new Dictionary<string, bool>();
        if (preferences.ValueKind == JsonValueKind.Object && preferences.TryGetProperty("consents", out var stored) && stored.ValueKind == JsonValueKind.Object)
            foreach (var type in ConsentTypes)
                consents[type] = stored.TryGetProperty(type, out var value) && value.ValueKind == JsonValueKind.True;
        return consents;
    }

    private static object Serialize(Dictionary<string, bool> consents) => ConsentTypes.ToDictionary(type => type, type => new { consented = consents.GetValueOrDefault(type) });

    private static JsonElement Parse(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return JsonSerializer.SerializeToElement(new { });
        // JsonNode.GetValue<JsonElement>() only works on JsonValue; an object/array blob needs
        // a cloned document root instead (the document itself is disposed here).
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

    private static async Task<IResult> GetConsent(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT account_preferences FROM dbo.users WHERE id=@id;", null, ("id", ClientCompatibility.UserId(http)));
        return Results.Json(Serialize(Consents(Parse(await cmd.ExecuteScalarAsync(ct) as string))));
    }

    private static async Task<IResult> PostConsent(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        JsonObject document;
        await using (var read = AccountSql.Command(db, "SELECT account_preferences FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", user)))
        {
            var raw = await read.ExecuteScalarAsync(ct) as string;
            // The column is a JSON blob; a legacy scalar/array value is replaced by an empty object.
            document = JsonNode.Parse(raw ?? "{}") as JsonObject ?? new JsonObject();
        }
        using var snapshot = JsonDocument.Parse(document.ToJsonString());
        var consents = Consents(snapshot.RootElement);
        // grant/revoke are lists of consent types; unknown names are ignored exactly like upstream.
        if (body.ValueKind == JsonValueKind.Object)
            foreach (var (field, grant) in new[] { ("grant", true), ("revoke", false) })
                if (body.TryGetProperty(field, out var list) && list.ValueKind == JsonValueKind.Array)
                    foreach (var item in list.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && item.GetString() is { } type && ConsentTypes.Contains(type)) consents[type] = grant;
        var merged = new JsonObject();
        foreach (var (type, granted) in consents) merged[type] = granted;
        document["consents"] = merged;
        await using (var write = AccountSql.Command(db, "UPDATE dbo.users SET account_preferences=@prefs WHERE id=@id;", tx, ("prefs", document.ToJsonString()), ("id", user)))
            await write.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(Serialize(consents));
    }

    // ------------------------------------------------------------------ MFA step-up

    // Pinned routes/mfa/finish.ts: re-verifies the signed-in user with one of their factors and returns a
    // recent-MFA token. This port issues MFA tickets as "<unix seconds>.<80 hex>" stored hashed on the user row
    // (Accounts/Authentication.cs), so the ticket must be the caller's own current challenge.
    private static async Task<IResult> MfaFinish(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long user = ClientCompatibility.UserId(http);
        var invalidTicket = Error(400, 60006, "Invalid two-factor auth ticket");
        if (body.ValueKind != JsonValueKind.Object) return invalidTicket;
        string? ticket = body.TryGetProperty("ticket", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        string? type = body.TryGetProperty("mfa_type", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
        string? data = body.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        if (string.IsNullOrEmpty(ticket) || ticket.Length > 4096 || string.IsNullOrEmpty(type) || string.IsNullOrEmpty(data) || data.Length > 16384) return invalidTicket;

        var pieces = ticket.Split('.');
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pieces.Length != 2 || pieces[1].Length != 80 || !long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long issued) || issued > now || issued < now - 300)
            return invalidTicket;

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        string? secret; bool totp;
        await using (var consume = AccountSql.Command(db, """
            DECLARE @out TABLE (totp_secret nvarchar(max), mfa_enabled bit);
            UPDATE u SET totp_last_ticket=NULL OUTPUT inserted.totp_secret,inserted.mfa_enabled INTO @out FROM dbo.users u
            WHERE u.totp_last_ticket=@ticket AND u.id=@id AND u.disabled=0 AND u.deleted=0;
            SELECT totp_secret, mfa_enabled FROM @out;
            """, tx, ("ticket", TicketHash(ticket)), ("id", user)))
        await using (var reader = await consume.ExecuteReaderAsync(ct))
        {
            // The challenge is spent whether or not the code is right, exactly like the login MFA endpoint.
            if (!await reader.ReadAsync(ct)) { await tx.CommitAsync(ct); return invalidTicket; }
            secret = reader.IsDBNull(0) ? null : reader.GetString(0);
            totp = reader.GetBoolean(1);
        }
        bool verified = type is "totp" or "backup" && await UseFactor(db, tx, user, secret, data, now, ct);
        string token = await RecentMfaTicket(db, tx, user, ct);
        await tx.CommitAsync(ct);
        if (!verified)
            return type == "password"
                ? Results.Json(new { message = "Password does not match.", code = 50035, errors = new Dictionary<string, object>
                    { ["data"] = new { _errors = new[] { new { code = "PASSWORD_DOES_NOT_MATCH", message = "Password does not match." } } } } }, statusCode: 400)
                : Error(400, 60008, "Invalid two-factor code");
        return Results.Json(new { token });
    }

    private static string TicketHash(string ticket) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(ticket)));

    // The TOTP branch of Accounts/TotpManagement.cs UseFactor: a valid code for the current 30-second step, or
    // one replay-protected step either side. Backup-code verification lives in that private method too; see the
    // slice report for the one-word visibility change that lets this delegate to it instead.
    private static async Task<bool> UseFactor(SqlConnection db, SqlTransaction tx, long user, string? secret, string code, long now, CancellationToken ct)
    {
        if (!AccountEndpoints.ValidTotp(secret, code, now)) return false;
        await using var replay = AccountSql.Command(db, """
            UPDATE dbo.users SET data=JSON_MODIFY(data,'$.last_totp_step',@step)
            WHERE id=@id AND COALESCE(TRY_CONVERT(bigint,JSON_VALUE(data,'$.last_totp_step')),-1)<@step;
            """, tx, ("id", user), ("step", now / 30));
        return await replay.ExecuteNonQueryAsync(ct) == 1;
    }

    // issueRecentMfa: a five-minute signed ticket carrying only the user id, returned in the body (upstream also
    // sets it as the __Secure-recent_mfa cookie). A route that requires a recent MFA check can verify it with
    // SignedTicket.Read(secret, "mfa_verified", token) and compare the uid claim.
    private static async Task<string> RecentMfaTicket(SqlConnection db, SqlTransaction tx, long user, CancellationToken ct)
    {
        var secret = await SignedTicket.Secret(db, tx, "security_accountTicketKey", ct);
        return SignedTicket.Issue(secret, "mfa_verified", new() { ["uid"] = AccountSql.Id(user) }, TimeSpan.FromMinutes(5));
    }

    // ------------------------------------------------------------------ instance invites (member-facing)

    // inviteSettings() defaults: perUser 3, minAccountAgeDays 7, maxUsesPerInvite 3, maxAgeDays 30.
    private const int PerUser = 3, MinAccountAgeDays = 7, MaxUsesPerInvite = 3, MaxAgeDays = 30;
    private const string InviteAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
    private static readonly Regex InviteCode = new("^[A-Za-z0-9]{6,32}$", RegexOptions.Compiled);

    private static string NewInviteCode()
    {
        Span<char> code = stackalloc char[10];
        for (int i = 0; i < code.Length; i++) code[i] = InviteAlphabet[RandomNumberGenerator.GetInt32(InviteAlphabet.Length)];
        return new string(code);
    }

    private sealed record InviteRow(string Code, long? CreatorId, bool Staff, string? Note, int MaxUses, int Uses, DateTime Created, DateTime? Expires, DateTime? Revoked);

    // inviteState(): revoked beats expired beats used_up; max_uses 0 means unlimited.
    private static string State(InviteRow invite, DateTime now) =>
        invite.Revoked.HasValue ? "revoked" : invite.Expires.HasValue && invite.Expires.Value <= now ? "expired" : invite.MaxUses > 0 && invite.Uses >= invite.MaxUses ? "used_up" : "active";

    private static object Serialize(InviteRow invite, DateTime now) => new
    {
        code = invite.Code,
        creator_id = invite.CreatorId is long creator ? AccountSql.Id(creator) : null,
        staff = invite.Staff,
        note = invite.Note,
        max_uses = invite.MaxUses,
        uses = invite.Uses,
        created_at = Iso(invite.Created),
        expires_at = invite.Expires is DateTime expires ? Iso(expires) : null,
        revoked_at = invite.Revoked is DateTime revoked ? Iso(revoked) : null,
        state = State(invite, now)
    };

    private static string Iso(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    private static async Task<bool> IsBot(SqlConnection db, long user, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT CONVERT(int,bot) FROM dbo.users WHERE id=@id;", null, ("id", user));
        return await cmd.ExecuteScalarAsync(ct) is int bot && bot == 1;
    }

    private static async Task<DateTime> CreatedAt(SqlConnection db, SqlTransaction? tx, long user, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT created_at FROM dbo.users WHERE id=@id;", tx, ("id", user));
        return AccountSql.Utc(await cmd.ExecuteScalarAsync(ct)).UtcDateTime;
    }

    // computeQuota(): a user's total is the per-user allowance once their account is old enough, plus any bonus;
    // active invites reserve their remaining uses until they expire or are used up.
    private sealed record Quota(int Total, int Used, int Reserved, int Available, int Bonus, bool Eligible, DateTime EligibleAt);

    private static async Task<Quota> UserInviteQuota(SqlConnection db, SqlTransaction? tx, long user, DateTime created, DateTime now, CancellationToken ct)
    {
        DateTime eligibleAt = created.AddDays(MinAccountAgeDays);
        bool eligible = eligibleAt <= now;
        int used = 0, bonus = 0, reserved = 0;
        await using (var counts = AccountSql.Command(db, """
            SELECT (SELECT COUNT(*) FROM dbo.instance_invite_users u JOIN dbo.instance_invites i ON i.code=u.invite_code WHERE u.inviter_id=@u AND i.staff=0),
              ISNULL((SELECT bonus_invites FROM dbo.instance_invite_users WHERE user_id=@u),0);
            """, tx, ("u", user)))
        await using (var reader = await counts.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { used = reader.GetInt32(0); bonus = reader.GetInt32(1); }
        await using (var active = AccountSql.Command(db, "SELECT max_uses,uses,expires_at,revoked_at FROM dbo.instance_invites WHERE creator_id=@u AND staff=0 AND revoked_at IS NULL;", tx, ("u", user)))
        await using (var reader = await active.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var invite = new InviteRow("", null, false, null, reader.GetInt32(0), reader.GetInt32(1), now,
                    reader.IsDBNull(2) ? null : AccountSql.Utc(reader.GetValue(2)).UtcDateTime, null);
                if (invite.MaxUses > 0 && State(invite, now) == "active") reserved += invite.MaxUses - invite.Uses;
            }
        int total = Math.Max(0, (eligible ? PerUser : 0) + bonus);
        return new Quota(total, used, reserved, Math.Max(0, total - used - reserved), bonus, eligible, eligibleAt);
    }

    private static object QuotaJson(Quota quota) => new
    {
        total = quota.Total, used = quota.Used, reserved = quota.Reserved, available = quota.Available, bonus = quota.Bonus,
        eligible = quota.Eligible, eligible_at = Iso(quota.EligibleAt)
    };

    private static async Task<IResult> ListInstanceInvites(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        if (await IsBot(db, user, ct)) return Error(403, 0, "Bots can't invite people to the instance");
        var now = DateTime.UtcNow;
        var quota = await UserInviteQuota(db, null, user, await CreatedAt(db, null, user, ct), now, ct);

        var invites = new List<InviteRow>();
        await using (var cmd = AccountSql.Command(db, """
            SELECT code,creator_id,staff,note,max_uses,uses,created_at,expires_at,revoked_at FROM dbo.instance_invites
            WHERE creator_id=@u AND staff=0 ORDER BY created_at DESC OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY;
            """, null, ("u", user)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                invites.Add(ReadInvite(reader));

        var joined = new List<(string Code, long User, DateTime? At)>();
        await using (var cmd = AccountSql.Command(db, "SELECT invite_code,user_id,joined_at FROM dbo.instance_invite_users WHERE inviter_id=@u ORDER BY joined_at DESC OFFSET 0 ROWS FETCH NEXT 200 ROWS ONLY;", null, ("u", user)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                joined.Add((reader.IsDBNull(0) ? "" : reader.GetString(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : AccountSql.Utc(reader.GetValue(2)).UtcDateTime));

        var people = await InviteUserSummaries(db, joined.Select(j => j.User).Distinct().ToList(), ct);
        bool requireInvite;
        await using (var inviteOnly = AccountSql.Command(db, "SELECT [value] FROM dbo.config WHERE [key]=N'register_requireInvite';", null))
        {
            var raw = await inviteOnly.ExecuteScalarAsync(ct) as string;
            requireInvite = raw is not null && JsonNode.Parse(raw) is JsonValue value && value.GetValueKind() == JsonValueKind.True;
        }

        return Results.Json(new
        {
            invite_only = requireInvite,
            quota = QuotaJson(quota),
            limits = new { max_uses = Math.Min(MaxUsesPerInvite, quota.Available), max_age_seconds = MaxAgeDays * 86400 },
            invites = invites.Select(i => { var row = JsonSerializer.SerializeToNode(Serialize(i, now))!.AsObject(); row["joined"] = joined.Count(j => j.Code == i.Code); return row; }).ToList(),
            joined = joined.Where(j => people.ContainsKey(j.User)).Select(j => new { user = people[j.User], invite_code = j.Code, joined_at = j.At is DateTime at ? Iso(at) : null }).ToList()
        });
    }

    private static InviteRow ReadInvite(SqlDataReader reader) => new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), reader.GetBoolean(2),
        reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5), AccountSql.Utc(reader.GetValue(6)).UtcDateTime,
        reader.IsDBNull(7) ? null : AccountSql.Utc(reader.GetValue(7)).UtcDateTime, reader.IsDBNull(8) ? null : AccountSql.Utc(reader.GetValue(8)).UtcDateTime);

    private static async Task<Dictionary<long, object>> InviteUserSummaries(SqlConnection db, List<long> ids, CancellationToken ct)
    {
        var people = new Dictionary<long, object>();
        if (ids.Count == 0) return people;
        await using var cmd = AccountSql.Command(db, """
            SELECT id,username,JSON_VALUE(data,'$.global_name'),avatar FROM dbo.users
            WHERE id IN (SELECT id FROM OPENJSON(@ids) WITH(id bigint '$'));
            """, null, ("ids", JsonSerializer.Serialize(ids)));
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                people[reader.GetInt64(0)] = new { id = AccountSql.Id(reader.GetInt64(0)), username = reader.GetString(1), global_name = reader.IsDBNull(2) ? null : reader.GetString(2), avatar = reader.IsDBNull(3) ? null : reader.GetString(3) };
        return people;
    }

    // createUserInvite(): validates against the configured limits, then creates under a per-user lock so two
    // simultaneous requests cannot both spend the same remaining invite.
    private static async Task<IResult> CreateInstanceInvite(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long user = ClientCompatibility.UserId(http);
        int maxUses = 1, maxAgeSeconds = Math.Min(7, MaxAgeDays) * 86400;
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("max_uses", out var mu) && mu.ValueKind == JsonValueKind.Number) { if (!mu.TryGetInt32(out maxUses)) return Error(400, 0, $"An invite can let between 1 and {MaxUsesPerInvite} people join"); }
            if (body.TryGetProperty("max_age_seconds", out var ma) && ma.ValueKind == JsonValueKind.Number) { if (!ma.TryGetInt32(out maxAgeSeconds)) return Error(400, 0, "Choose how long the invite lasts"); }
        }
        if (maxUses < 1 || maxUses > MaxUsesPerInvite) return Error(400, 0, $"An invite can let between 1 and {MaxUsesPerInvite} people join");
        if (maxAgeSeconds < 0) return Error(400, 0, "Choose how long the invite lasts");
        if (maxAgeSeconds != 0 && (maxAgeSeconds < 3600 || maxAgeSeconds > MaxAgeDays * 86400)) return Error(400, 0, $"Invites last between 1 hour and {MaxAgeDays} days");

        await using var db = await database.OpenAsync(ct);
        if (await IsBot(db, user, ct)) return Error(403, 0, "Bots can't invite people to the instance");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // Same lock key as the upstream lockTransaction: one writer per user.
        await using (var locked = AccountSql.Command(db, "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@k,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", tx, ("k", "instance-invites:" + AccountSql.Id(user))))
            if (Convert.ToInt32(await locked.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) < 0) return Error(503, 0, "Could not acquire the invite lock; retry");
        var quota = await UserInviteQuota(db, tx, user, await CreatedAt(db, tx, user, ct), DateTime.UtcNow, ct);
        if (!quota.Eligible && quota.Total == 0) return Error(403, 0, $"You can invite people once your account is {MinAccountAgeDays} days old");
        if (quota.Available < maxUses)
            return Error(403, 0, quota.Available == 1 ? "You have 1 invite left" : quota.Available > 1 ? $"You have {quota.Available} invites left" : "You have no invites left");
        var now = DateTime.UtcNow;
        var invite = new InviteRow(NewInviteCode(), user, false, null, maxUses, 0, now, maxAgeSeconds > 0 ? now.AddSeconds(maxAgeSeconds) : null, null);
        await using (var insert = AccountSql.Command(db, """
            INSERT INTO dbo.instance_invites (code,creator_id,staff,note,max_uses,uses,created_at,expires_at)
            VALUES (@code,@creator,0,NULL,@maxUses,0,@created,@expires);
            """, tx, ("code", invite.Code), ("creator", user), ("maxUses", maxUses), ("created", now), ("expires", invite.Expires is DateTime expires ? expires : DBNull.Value)))
            await insert.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        var result = JsonSerializer.SerializeToNode(Serialize(invite, now))!.AsObject();
        result["joined"] = 0;
        return Results.Json(result, statusCode: 201);
    }

    // revokeInvite(): stamps revoked_at/by; the unused uses go back to the member's remaining allowance.
    private static async Task<IResult> RevokeInstanceInvite(string code, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        if (!InviteCode.IsMatch(code)) return Error(404, 0, "Unknown invite");
        await using (var owns = AccountSql.Command(db, "SELECT 1 FROM dbo.instance_invites WHERE code=@c AND creator_id=@u AND staff=0;", null, ("c", code), ("u", user)))
            if (await owns.ExecuteScalarAsync(ct) is null) return Error(404, 0, "Unknown invite");
        await using (var revoke = AccountSql.Command(db, "UPDATE dbo.instance_invites SET revoked_at=SYSUTCDATETIME(),revoked_by=@u WHERE code=@c AND revoked_at IS NULL;", null, ("c", code), ("u", user)))
            await revoke.ExecuteNonQueryAsync(ct);
        return Results.NoContent();
    }
}
