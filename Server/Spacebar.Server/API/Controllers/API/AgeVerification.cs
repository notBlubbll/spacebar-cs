// SPDX-License-Identifier: AGPL-3.0-or-later
// Age verification + appeals slice. Ported from discord-oss e9d908f3:
//   api/routes/safety-hub/suspended/check-verification/v2.ts, .../request-verification/v2.ts,
//   api/routes/safety-hub/suspended/google-wallet/index.ts, api/util/utility/ageAppeals.ts,
//   api/util/utility/googleWalletAge.ts, api/util/utility/accountStanding.ts
//   and src/api/routes/auth/login.ts (gating), src/util/util/Token.ts (isSignInBlocked).
//
// The two verification endpoints (v2 check/request) are ANONYMOUS: they carry no user bearer
// session and instead trust a signed age/appeal ticket in the request body, exactly like the
// upstream mfa.ts readTicket("appeal") flow. SignedTicket.Read enforces this. No route in this
// file ever calls SpacebarSessions.AuthenticateAsync, so a user token alone can never authorize
// them.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class AgeVerification
{
    // ------------------------------------------------------------------ registration

    /// <summary>
    /// Adds the four anonymous age routes. Called from StandingAndAppeals.MapUserSafety on the
    /// application, not on the session-filtered safety group, so a bearer token is neither
    /// required nor accepted. No Program.cs line is needed.
    /// </summary>
    public static void MapAgeRoutes(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.MapPost("/safety-hub/suspended/check-verification/v2", CheckVerification);
        api.MapPost("/safety-hub/suspended/request-verification/v2", RequestVerification);
        api.MapPost("/safety-hub/suspended/google-wallet/start", WalletStart);
        api.MapPost("/safety-hub/suspended/google-wallet/verify", WalletVerify);
    }

    // ------------------------------------------------------------------ appeal status model

    // AgeAppealStatus (ageAppeals.ts). The client renders PENDING as "waiting for a human",
    // MANUAL_REVIEW_AVAILABLE as the manual-review CTA, and RESOLVED/RESOLVED_RESTRICTED
    // as the closed states.
    public const int AgePending = 1, AgeResolved = 2, AgeResolvedRestricted = 3, AgeUpheld = 4, AgeManualReviewAvailable = 5;

    // AppealStatusValue (upstream schemas): the persisted appeal_status column states.
    public const int AppealReviewPending = 1, AppealClassificationUpheld = 2, AppealClassificationInvalidated = 3;
    // ClassificationType.UNDERAGE — the single classification this slice is keyed on.
    public const int ClassificationUnderage = 5411;
    public const int StandingSuspended = 500;

    // Token.ts isSignInBlocked, minus disabled/deleted (those are already on EligibleUser).
    // Alias u is the users row. aus is automod_user_state so callers can keep their own s alias.
    internal const string SignInOpen = """
        (u.age_restricted_until IS NULL OR u.age_restricted_until<=SYSUTCDATETIME())
        AND (u.account_standing IS NULL OR u.account_standing<>500)
        AND NOT EXISTS (
            SELECT 1 FROM dbo.automod_user_state aus
            WHERE aus.user_id=u.id AND (
                (aus.suspended_until IS NOT NULL AND aus.suspended_until>SYSUTCDATETIME())
                OR aus.join_status IN (N'pending', N'rejected')))
        """;

    private sealed record AppealViolation(long Id, long UserId, int ClassificationType, bool WalletAgeUnderage, DateTime ExpiresAt, int? AppealStatus);

    private sealed record AgeAppealState(AppealViolation Violation, int Status);

    // The subject columns upstream reads for ageAppealState/refresh (ageAppeals.ts AgeAppealSubject +
    // safetyNotices.ts StandingSubject): the user row plus the automod state row's suspended_until.
    // join_status and suspended_until live on dbo.automod_user_state, not dbo.users.
    private sealed record AgeSubject(long Id, bool Disabled, int? AccountStanding, DateTime? SuspendedUntil, string? JoinStatus, DateTime? AgeRestrictedUntil);

    private static bool IsActive(AppealViolation violation, DateTime now) =>
        violation.ExpiresAt > now && violation.AppealStatus != AppealClassificationInvalidated;

    private static bool IsSignInBlocked(AgeSubject user, DateTime now) =>
        user.Disabled
        || (user.AgeRestrictedUntil is { } age && age > now)
        || user.AccountStanding == StandingSuspended
        || (user.SuspendedUntil is { } suspended && suspended > now)
        || user.JoinStatus is "pending" or "rejected";

    // ageAppeals.ts ageAppealState. An invalidated underage violation is closed: RESOLVED, or
    // RESOLVED_RESTRICTED when the account still cannot sign in. Anything else is hidden unless
    // the account is blocked AND the violation is still active.
    private static AgeAppealState? AgeAppealStateOf(AgeSubject user, AppealViolation violation)
    {
        var now = DateTime.UtcNow;
        if (violation.AppealStatus == AppealClassificationInvalidated)
            return new(violation, IsSignInBlocked(user, now) ? AgeResolvedRestricted : AgeResolved);
        if (!IsSignInBlocked(user, now) || !IsActive(violation, now)) return null;
        var status = violation.AppealStatus == AppealReviewPending
            ? AgePending
            : violation.WalletAgeUnderage || violation.AppealStatus == AppealClassificationUpheld
                ? AgeUpheld
                : AgeManualReviewAvailable;
        return new(violation, status);
    }

    private static IResult Error(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);

    private static IResult Field(string name, string code, string message) => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new Dictionary<string, object> { [name] = new { _errors = new[] { new { code, message } } } }
    }, statusCode: 400);

    private static IResult Status(int value, HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { status = value });
    }

    // ------------------------------------------------------------------ signed appeal ticket

    private static async Task<AgeAppealState?> AuthenticatedAgeAppeal(SqlConnection db, JsonElement body, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("token", out var tokenEl) || tokenEl.ValueKind != JsonValueKind.String)
            return null;
        var token = tokenEl.GetString();
        if (string.IsNullOrEmpty(token)) return null;
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        var claims = SignedTicket.Read(secret, "appeal", token);
        if (claims is null || !claims.TryGetValue("uid", out var uid) ||
            !long.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) || userId <= 0)
            return null;
        var user = await LoadSubject(db, userId, ct);
        if (user is null) return null;
        var violation = await LoadViolation(db, userId, null, ct);
        return violation is null ? null : AgeAppealStateOf(user, violation);
    }

    private static async Task<AgeSubject?> LoadSubject(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT u.disabled,u.account_standing,s.suspended_until,s.join_status,u.age_restricted_until
            FROM dbo.users u
            LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id
            WHERE u.id=@id;
            """, null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(id, reader.GetBoolean(0), reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : AccountSql.Utc(reader.GetValue(2)).UtcDateTime,
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : AccountSql.Utc(reader.GetValue(4)).UtcDateTime);
    }

    private static async Task<AppealViolation?> LoadViolation(SqlConnection db, long userId, SqlTransaction? tx, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT TOP (1) id,user_id,classification_type,wallet_age_underage,expires_at,appeal_status
            FROM dbo.user_violations
            WHERE user_id=@id AND classification_type=@type
            ORDER BY created_at DESC, id DESC;
            """, tx, ("id", userId), ("type", ClassificationUnderage));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadViolation(reader) : null;
    }

    private static AppealViolation ReadViolation(SqlDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetBoolean(3),
        AccountSql.Utc(reader.GetValue(4)).UtcDateTime, reader.IsDBNull(5) ? null : reader.GetInt32(5));

    // ------------------------------------------------------------------ check / request v2

    private static async Task<IResult> CheckVerification(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var state = await AuthenticatedAgeAppeal(db, body, ct);
        return state is null ? Error(404, 0, "Age review unavailable") : Status(state.Status, http);
    }

    private static async Task<IResult> RequestVerification(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var state = await AuthenticatedAgeAppeal(db, body, ct);
        if (state is null) return Error(404, 0, "Age review unavailable");
        // request-verification/v2.ts: only a manual-review CTA, or an upheld wallet result that was
        // never appealed, accepts a new appeal. Every other state is echoed.
        if (state.Status != AgeManualReviewAvailable &&
            !(state.Status == AgeUpheld && state.Violation.AppealStatus is null))
            return Status(state.Status, http);
        var input = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("user_input", out var raw) && raw.ValueKind == JsonValueKind.String
            ? raw.GetString()?.Trim() ?? ""
            : "";
        if (input.Length is < 1 or > 1000)
            return Field("user_input", "BASE_TYPE_BAD_LENGTH", "Enter 1 to 1000 characters.");
        // safetyNotices.ts requestAppeal persists the appeal. Staff review DMs are not sent here.
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        int affected;
        await using (var appeal = AccountSql.Command(db, """
            UPDATE dbo.user_violations
            SET appeal_status=@pending, appealed_at=SYSUTCDATETIME(), appeal_signal=NULL, appeal_user_input=LEFT(@input,2000)
            WHERE id=@id AND user_id=@u AND appeal_status IS NULL;
            """, tx, ("pending", AppealReviewPending), ("input", input), ("id", state.Violation.Id), ("u", state.Violation.UserId)))
            affected = await appeal.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        if (affected > 0) return Status(AgePending, http);
        var again = await AuthenticatedAgeAppeal(db, body, ct);
        return again is null ? Error(404, 0, "Age review unavailable") : Status(again.Status, http);
    }

    // ------------------------------------------------------------------ google wallet

    // googleWalletAge.ts walletConfig. Present only when every piece is set and the origin is https.
    // The paths are read by WalletAge when a challenge is built or a credential is checked. Nothing here
    // contacts Google; LocalStub additionally lets a loopback test mint a credential with a local issuer key.
    private sealed record WalletConfig(string Origin, string SigningKeyPath, string CertificatesPath, string IssuerRootsPath, string Metadata, bool LocalStub, string? LocalIssuerKeyPath);

    private static WalletConfig? WalletConfigOf(IConfiguration configuration)
    {
        static string? Setting(IConfiguration configuration, string key, string env) =>
            configuration[key] is { Length: > 0 } configured ? configured : configuration[env];
        var site = Setting(configuration, "Spacebar:GoogleWallet:Origin", "GOOGLE_WALLET_ORIGIN");
        var signing = Setting(configuration, "Spacebar:GoogleWallet:SigningKeyPath", "GOOGLE_WALLET_SIGNING_KEY_PATH");
        var certificates = Setting(configuration, "Spacebar:GoogleWallet:CertificatesPath", "GOOGLE_WALLET_CERTIFICATES_PATH");
        var roots = Setting(configuration, "Spacebar:GoogleWallet:IssuerRootsPath", "GOOGLE_WALLET_ISSUER_ROOTS_PATH");
        var metadata = Setting(configuration, "Spacebar:GoogleWallet:RpMetadata", "GOOGLE_WALLET_RP_METADATA");
        if (site is null || signing is null || certificates is null || roots is null || metadata is null) return null;
        if (!Uri.TryCreate(site, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        if (!MetadataName(metadata)) return null;
        var stub = configuration.GetValue("Spacebar:GoogleWallet:LocalStub", false);
        var issuerKey = Setting(configuration, "Spacebar:GoogleWallet:LocalIssuerKeyPath", "GOOGLE_WALLET_LOCAL_ISSUER_KEY_PATH");
        return new(uri.GetLeftPart(UriPartial.Authority), signing, certificates, roots, metadata, stub, issuerKey);
    }

    // JS /^[\w-]+$/ — ASCII letters, digits, underscore, hyphen.
    private static bool MetadataName(string value) =>
        value.Length > 0 && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static bool WalletOriginOk(HttpContext http, IConfiguration configuration)
    {
        var config = WalletConfigOf(configuration);
        var origin = http.Request.Headers.Origin.ToString();
        return config is not null && origin.Length > 0 && origin == config.Origin;
    }

    private static async Task<IResult> WalletStart(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration configuration, IHostEnvironment environment, CancellationToken ct)
    {
        if (!WalletOriginOk(http, configuration)) return Error(404, 0, "Wallet age verification unavailable");
        var config = WalletConfigOf(configuration)!;
        await using var db = await database.OpenAsync(ct);
        var state = await AuthenticatedAgeAppeal(db, body, ct);
        if (state is null || state.Status is AgeResolved or AgeResolvedRestricted)
            return Error(404, 0, "Wallet age verification unavailable");
        try
        {
            var session = WalletAge.Begin(state.Violation.Id, await MinimumAge(db, configuration, ct), config.Origin,
                Resolve(environment, config.SigningKeyPath), Resolve(environment, config.CertificatesPath), config.Metadata);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { protocol = session.Protocol, data = new { request = session.Request }, challenge = session.Nonce });
        }
        catch (Exception e) when (e is WalletAge.UnavailableException or IOException or CryptographicException)
        {
            return Error(503, 0, "Wallet age verification is unavailable right now");
        }
    }

    private static async Task<IResult> WalletVerify(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration configuration, IHostEnvironment environment, CancellationToken ct)
    {
        if (!WalletOriginOk(http, configuration)) return Error(404, 0, "Wallet age verification unavailable");
        var config = WalletConfigOf(configuration)!;
        await using var db = await database.OpenAsync(ct);
        var state = await AuthenticatedAgeAppeal(db, body, ct);
        if (state is null || state.Status is AgeResolved or AgeResolvedRestricted)
            return Error(404, 0, "Wallet age verification unavailable");
        var challenge = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("challenge", out var challengeEl) && challengeEl.ValueKind == JsonValueKind.String
            ? challengeEl.GetString() : null;
        string? response = null;
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("credential", out var credential) && credential.ValueKind == JsonValueKind.Object &&
            credential.TryGetProperty("response", out var responseEl) && responseEl.ValueKind == JsonValueKind.String)
            response = responseEl.GetString();
        var minimum = await MinimumAge(db, configuration, ct);
        bool eligible;
        try
        {
            // The local presenter is off unless LocalStub is set. It still runs the credential through Verify,
            // so a tampered issuer signature, device signature, or digest is a 400 and writes nothing.
            if (response is null && config.LocalStub && config.LocalIssuerKeyPath is { Length: > 0 } issuerKey &&
                body.ValueKind == JsonValueKind.Object && body.TryGetProperty("stub", out var stub) && stub.ValueKind == JsonValueKind.Object)
                response = WalletAge.Present(state.Violation.Id, challenge, stub, minimum, Resolve(environment, issuerKey), Resolve(environment, config.IssuerRootsPath));
            eligible = WalletAge.Verify(state.Violation.Id, challenge, response, minimum, Resolve(environment, config.IssuerRootsPath));
        }
        catch (Exception e) when (e is WalletAge.RejectedException or WalletAge.UnavailableException or IOException or CryptographicException or JsonException or FormatException)
        {
            return Error(400, 0, "Could not verify this digital ID. Start a new verification or request manual review.");
        }
        if (!await RecordWalletAge(db, state.Violation.UserId, state.Violation.Id, eligible, ct))
            return Error(400, 0, "Age review has changed. Check its current status.");
        var again = await AuthenticatedAgeAppeal(db, body, ct);
        return again is null ? Error(404, 0, "Age review unavailable") : Status(again.Status, http);
    }

    // register.dateOfBirth.minimum. Configuration wins over dbo.config, matching Policy.Get.
    private static async Task<int> MinimumAge(SqlConnection db, IConfiguration configuration, CancellationToken ct)
    {
        if (configuration["Spacebar:register:dateOfBirth:minimum"] is { Length: > 0 } configured &&
            int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WHERE [key]=N'register_dateOfBirth_minimum';", null);
        if (await cmd.ExecuteScalarAsync(ct) is string stored)
        {
            try
            {
                using var json = JsonDocument.Parse(stored);
                if (json.RootElement.ValueKind == JsonValueKind.Number && json.RootElement.TryGetInt32(out var number)) return number;
                if (json.RootElement.ValueKind == JsonValueKind.String && int.TryParse(json.RootElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var text)) return text;
            }
            catch (JsonException) { }
        }
        return 13;
    }

    private static string Resolve(IHostEnvironment environment, string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(path, environment.ContentRootPath);

    // POST /auth/appeal, when the account is not disabled but age_restricted_until is still in the future.
    // Returns null for every other account so the disabled-account appeal response stays unchanged.
    internal static async Task<IResult?> AgeRestrictedAppeal(SqlConnection db, long userId, IConfiguration configuration, CancellationToken ct)
    {
        var user = await LoadSubject(db, userId, ct);
        if (user is null || user.Disabled || user.AgeRestrictedUntil is not { } until || until <= DateTime.UtcNow) return null;
        var violation = await LoadViolation(db, userId, null, ct);
        var state = violation is null ? null : AgeAppealStateOf(user, violation);
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        var ticket = SignedTicket.Issue(secret, "appeal", new Dictionary<string, string> { ["uid"] = userId.ToString(CultureInfo.InvariantCulture) }, TimeSpan.FromMinutes(30));
        return Results.Json(new
        {
            restricted = true,
            restriction = "suspended",
            reason = "This account has an active minimum age violation.",
            appeal_ticket = ticket,
            age_appeal_status = state?.Status,
            age_wallet_available = state is not null && WalletConfigOf(configuration) is not null,
            age_manual_available = state is not null && state.Violation.AppealStatus is null,
        });
    }

    // ageAppeals.ts recordWalletAge. Eligible invalidates every active underage violation and refreshes
    // age_restricted_until; ineligible only flags the latest violation. WalletVerify calls this only
    // after WalletAge.Verify has accepted the credential.
    private static async Task<bool> RecordWalletAge(SqlConnection db, long userId, long violationId, bool eligible, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        DateTime? restricted;
        await using (var lockUser = AccountSql.Command(db, """
            SELECT age_restricted_until FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;
            """, tx, ("id", userId)))
        {
            var value = await lockUser.ExecuteScalarAsync(ct);
            if (value is null) { await tx.RollbackAsync(ct); return false; }
            restricted = value is DBNull ? null : AccountSql.Utc(value).UtcDateTime;
        }
        var rows = new List<AppealViolation>();
        await using (var list = AccountSql.Command(db, """
            SELECT id,user_id,classification_type,wallet_age_underage,expires_at,appeal_status
            FROM dbo.user_violations WITH (UPDLOCK,HOLDLOCK)
            WHERE user_id=@id AND classification_type=@type
            ORDER BY created_at DESC, id DESC;
            """, tx, ("id", userId), ("type", ClassificationUnderage)))
        await using (var reader = await list.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) rows.Add(ReadViolation(reader));
        var now = DateTime.UtcNow;
        if (rows.Count == 0 || rows[0].Id != violationId || !IsActive(rows[0], now))
        {
            await tx.RollbackAsync(ct);
            return false;
        }
        if (eligible)
        {
            await using (var clear = AccountSql.Command(db, """
                UPDATE dbo.user_violations
                SET appeal_status=@invalidated, wallet_age_underage=0
                WHERE user_id=@id AND classification_type=@type
                  AND expires_at>SYSUTCDATETIME() AND (appeal_status IS NULL OR appeal_status<>@invalidated);
                """, tx, ("invalidated", AppealClassificationInvalidated), ("id", userId), ("type", ClassificationUnderage)))
                await clear.ExecuteNonQueryAsync(ct);
            if (restricted is not null)
            {
                await using var refresh = AccountSql.Command(db, """
                    UPDATE dbo.users SET age_restricted_until=(
                        SELECT MAX(expires_at) FROM dbo.user_violations
                        WHERE user_id=@id AND classification_type=@type
                          AND expires_at>SYSUTCDATETIME() AND (appeal_status IS NULL OR appeal_status<>@invalidated))
                    WHERE id=@id;
                    """, tx, ("id", userId), ("type", ClassificationUnderage), ("invalidated", AppealClassificationInvalidated));
                await refresh.ExecuteNonQueryAsync(ct);
            }
        }
        else
        {
            await using var mark = AccountSql.Command(db, "UPDATE dbo.user_violations SET wallet_age_underage=1 WHERE id=@id;", tx, ("id", rows[0].Id));
            await mark.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return true;
    }
}
