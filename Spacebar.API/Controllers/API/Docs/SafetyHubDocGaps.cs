// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: https://docs.discord.food/resources/safety-hub (pages/resources/safety-hub.mdx)
//   GET  /api/safety-hub/@me                                        Get User Safety Hub
//   POST /api/safety-hub/suspended/@me                              Get Suspended User Safety Hub          (anonymous, body token)
//   PUT  /api/safety-hub/request-review/{classification.id}         Request Classification Review
//   PUT  /api/safety-hub/suspended/request-review/{classification.id} Request Classification Review for Suspended User (anonymous, body token)
//   POST /api/safety-hub/suspended/check-verification               Check Age Verification for Suspended User (anonymous, body token)
//   POST /api/safety-hub/suspended/request-verification             Request Age Verification for Suspended User (anonymous, body token)
//
// GET /@me is already served by StandingAndAppeals.Standing with the documented object. The
// suspended routes were served by the canary-client hub (Extras/MissingClientRoutes.cs with
// Missing/SafetyMissing.cs) behind a normal session and with client-internal shapes; the docs
// describe them as anonymous routes that carry a suspended-user token in the JSON body. They are
// mapped here with Order -1, so the documented contract wins for the documented method while the
// existing hub handlers keep every other method and non-numeric ids.
//
// The suspended-user token is the signed "appeal" ticket POST /auth/appeal returns to a
// suspended/disabled account (SignedTicket purpose "appeal", claim uid) -- the same ticket the
// /safety-hub/suspended/*/v2 age routes in AgeVerification.cs trust. It is read without a session.
//
// unverified: no third-party age-verification provider is configured on this instance. The
// request-verification route records the request locally and returns the documented K_ID shape
// with a local webview path; it never claims the provider verified anything.
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class SafetyHubDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // POST /safety-hub/suspended/@me is not registered elsewhere: StandingAndAppeals maps the
        // authenticated GET of the same path.
        app.MapPost("/api/safety-hub/suspended/@me", SuspendedHub);

        Route(app, "PUT", "/api/safety-hub/request-review/{classificationId:long}", RequestReview, authenticated: true);
        Route(app, "PUT", "/api/safety-hub/suspended/request-review/{classificationId:long}", SuspendedRequestReview);
        Route(app, "POST", "/api/safety-hub/suspended/check-verification", CheckVerification);
        Route(app, "POST", "/api/safety-hub/suspended/request-verification", RequestVerification);
    }

    private static void Route(WebApplication app, string method, string pattern, Delegate handler, bool authenticated = false)
    {
        var route = app.MapMethods(pattern, [method], handler);
        if (authenticated) route.AddEndpointFilter(InstanceEndpoints.RequireSession);
        // Lower Order than the all-method canary-client routes in MissingClientRoutes.
        route.Add(builder => ((RouteEndpointBuilder)builder).Order = -1);
    }

    // ------------------------------------------------------------------ errors / body helpers

    private static IResult Error(int status, int code, string message) => Results.Json(new { code, message }, statusCode: status);

    // The anonymous suspended routes answer a bad or expired ticket the way Discord's anonymous
    // routes do: 401 with an empty code, never a session redirect.
    private static IResult Unauthorized() => Error(401, 0, "401: Unauthorized");

    private static IResult Field(string name, string code, string message) => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new Dictionary<string, object> { [name] = new { _errors = new[] { new { code, message } } } }
    }, statusCode: 400);

    private static string? Text(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static long? Snowflake(JsonElement body, string name)
    {
        var text = Text(body, name);
        return text is { Length: > 0 and <= 20 } && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static JsonObject Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        try { return JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    // Serialized read/modify/write of one key on users.data (same technique as SafetyMissing).
    private static async Task<JsonObject> MutateState(SqlConnection db, long user, string key, Action<JsonObject> mutate, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        JsonObject data;
        await using (var read = AccountSql.Command(db, "SELECT data FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", user)))
            data = Parse(await read.ExecuteScalarAsync(ct) as string);
        var state = data[key] is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
        mutate(state);
        data[key] = state;
        await using (var write = AccountSql.Command(db, "UPDATE dbo.users SET data=@data WHERE id=@id;", tx, ("data", data.ToJsonString()), ("id", user)))
            await write.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return state;
    }

    // Reads the suspended-user token (a signed "appeal" ticket) and resolves its uid claim.
    private static async Task<long?> TicketUser(SqlConnection db, JsonElement body, CancellationToken ct)
    {
        var token = Text(body, "token");
        if (string.IsNullOrEmpty(token)) return null;
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        var claims = SignedTicket.Read(secret, "appeal", token);
        if (claims is null || !claims.TryGetValue("uid", out var uid) ||
            !long.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) || userId <= 0)
            return null;
        await using var exists = AccountSql.Command(db, "SELECT 1 FROM dbo.users WHERE id=@id AND deleted=0;", null, ("id", userId));
        return await exists.ExecuteScalarAsync(ct) is null ? null : userId;
    }

    // ------------------------------------------------------------------ GET suspended safety hub

    private static async Task<IResult> SuspendedHub(JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        if (await TicketUser(db, body, ct) is not long user) return Unauthorized();
        return await Hub(db, user, ct);
    }

    private sealed record Violation(long Id, int Type, string Description, JsonElement Actions, DateTime Expires, JsonElement Flagged, int? AppealStatus);

    // Same rule names as accountStanding.ts VIOLATION_TYPE_LABELS (StandingAndAppeals has the
    // authenticated copy; this file must not depend on that controller).
    private static readonly Dictionary<int, string> ViolationLabels = new()
    {
        [1] = "Other", [100] = "Unsolicited adult content", [200] = "Non-consensual adult content", [210] = "Glorifying violence",
        [220] = "Hate speech", [230] = "Cracked accounts", [240] = "Illicit goods", [250] = "Social engineering", [280] = "Child safety",
        [290] = "Harassment and bullying", [310] = "Harassment and bullying", [320] = "Hateful conduct", [390] = "Harassment and bullying",
        [711] = "Impersonation", [720] = "Ban evasion", [3010] = "Malicious conduct", [3030] = "Spam", [4000] = "Non-consensual adult content",
        [4010] = "Fraud", [5090] = "Self-harm", [5305] = "Doxxing", [5411] = "Underage user", [5440] = "Copyright infringement"
    };

    private static JsonElement JsonArray(string text) => string.IsNullOrEmpty(text)
        ? JsonSerializer.SerializeToElement(Array.Empty<object>())
        : JsonSerializer.Deserialize<JsonElement>(text);

    private static bool IsActive(Violation violation, DateTime now) => violation.Expires > now && violation.AppealStatus != AgeVerification.AppealClassificationInvalidated;

    private static async Task<IResult> Hub(SqlConnection db, long user, CancellationToken ct)
    {
        bool disabled; DateTime? suspendedUntil; int? overrideState; string username; DateTime? ageRestrictedUntil;
        await using (var cmd = AccountSql.Command(db, """
            SELECT u.disabled,s.suspended_until,u.account_standing,u.username,u.age_restricted_until FROM dbo.users u
            LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id WHERE u.id=@id;
            """, null, ("id", user)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Unauthorized();
            disabled = reader.GetBoolean(0);
            suspendedUntil = reader.IsDBNull(1) ? null : AccountSql.Utc(reader.GetValue(1)).UtcDateTime;
            overrideState = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            username = reader.GetString(3);
            ageRestrictedUntil = reader.IsDBNull(4) ? null : AccountSql.Utc(reader.GetValue(4)).UtcDateTime;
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
        int automatic = disabled || (suspendedUntil.HasValue && suspendedUntil.Value > now) ? 500 : active switch { 0 => 100, 1 => 200, 2 => 300, _ => 400 };
        bool ageRestricted = ageRestrictedUntil is { } until && until > now;
        int state = ageRestricted ? 500 : overrideState ?? automatic;

        var classifications = violations.Select(v => (object)new
        {
            id = AccountSql.Id(v.Id),
            classification_type = v.Type,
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
            appeal_status = v.AppealStatus is int appealStatus ? (object)new { status = appealStatus } : null,
            is_coppa = false,
            is_spam = v.Type == 3030,
            // Spam/COPPA cannot be appealed in-app; underage goes through age verification.
            appeal_ingestion_type = v.Type == AgeVerification.ClassificationUnderage ? 1 : v.Type == 3030 ? 0 : 2
        }).ToList();

        bool appealable = violations.Any(v => IsActive(v, now) && v.AppealStatus is null);
        bool underage = violations.Any(v => IsActive(v, now) && v.Type == AgeVerification.ClassificationUnderage);
        var appealEligibility = new List<int>();
        if (appealable || underage) appealEligibility.Add(1); // DSA_ELIGIBLE
        if (appealable) appealEligibility.Add(2);             // IN_APP_ELIGIBLE
        if (underage) appealEligibility.Add(3);               // AGE_VERIFY_ELIGIBLE

        return Results.Json(new
        {
            classifications,
            guild_classifications = Array.Empty<object>(),
            account_standing = new { state },
            is_dsa_eligible = true,
            is_appeal_eligible = appealEligibility.Count > 0,
            username,
            appeal_eligibility = appealEligibility
        });
    }

    // ------------------------------------------------------------------ request-review

    private static async Task<IResult> RequestReview(long classificationId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        return await Appeal(db, user, classificationId, body, ct);
    }

    private static async Task<IResult> SuspendedRequestReview(long classificationId, JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        if (await TicketUser(db, body, ct) is not long user) return Unauthorized();
        return await Appeal(db, user, classificationId, body, ct);
    }

    // The documented 200 body is { appeal_id }. There is no separate appeal table: an appeal is
    // stored on the violation row, so its appeal id is the classification id.
    private static async Task<IResult> Appeal(SqlConnection db, long user, long classificationId, JsonElement body, CancellationToken ct)
    {
        int? signal = null;
        string? input = null;
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("signal", out var signalElement) && signalElement.ValueKind == JsonValueKind.Number &&
                signalElement.TryGetInt32(out var picked) && picked is >= 0 and <= 3) signal = picked;
            input = Text(body, "user_input");
        }
        // safety-hub.mdx: user_input is at most 1000 characters.
        if (input is { Length: > 1000 }) return Field("user_input", "BASE_TYPE_BAD_LENGTH", "Enter 1 to 1000 characters.");

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        object? current;
        await using (var lookup = AccountSql.Command(db, "SELECT appeal_status FROM dbo.user_violations WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND user_id=@u;", tx, ("id", classificationId), ("u", user)))
            current = await lookup.ExecuteScalarAsync(ct);
        // No row -> null; a row whose appeal_status is NULL -> DBNull. Only the former is unknown.
        if (current is null) return Error(404, 404, "Unknown violation");
        if (current is not DBNull) return Error(400, 400, "This violation has already been appealed");
        await using (var appeal = AccountSql.Command(db, """
            UPDATE dbo.user_violations SET appeal_status=1,appealed_at=SYSUTCDATETIME(),appeal_signal=@signal,appeal_user_input=@input
            WHERE id=@id AND user_id=@u AND appeal_status IS NULL;
            """, tx, ("id", classificationId), ("u", user), ("signal", signal), ("input", input)))
            if (await appeal.ExecuteNonQueryAsync(ct) == 0) return Error(400, 400, "This violation has already been appealed");
        await tx.CommitAsync(ct);
        return Results.Json(new { appeal_id = AccountSql.Id(classificationId) });
    }

    // ------------------------------------------------------------------ age verification

    // "Checks if the suspended user has verified their age." Success means the account is no
    // longer age-restricted and has no active underage classification left.
    private static async Task<IResult> CheckVerification(JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        if (await TicketUser(db, body, ct) is not long user) return Unauthorized();
        DateTime? ageUntil = null;
        await using (var cmd = AccountSql.Command(db, "SELECT age_restricted_until FROM dbo.users WHERE id=@id;", null, ("id", user)))
        {
            var value = await cmd.ExecuteScalarAsync(ct);
            if (value is DateTime or DateTimeOffset) ageUntil = AccountSql.Utc(value).UtcDateTime;
        }
        bool ageBlocked = ageUntil is { } until && until > DateTime.UtcNow;
        bool activeUnderage;
        await using (var cmd = AccountSql.Command(db, """
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.user_violations WHERE user_id=@id AND classification_type=@type
                  AND expires_at>SYSUTCDATETIME() AND (appeal_status IS NULL OR appeal_status<>@invalidated)) THEN 1 ELSE 0 END;
            """, null, ("id", user), ("type", AgeVerification.ClassificationUnderage), ("invalidated", AgeVerification.AppealClassificationInvalidated)))
            activeUnderage = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 1;
        return Results.Json(new { success = !ageBlocked && !activeUnderage });
    }

    // "Starts the age verification process using a third-party age verification provider."
    // No provider is configured here, so the request is persisted locally and the documented
    // K_ID shape is returned with a local webview path. Nothing is marked verified.
    private static async Task<IResult> RequestVerification(JsonElement body, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        if (await TicketUser(db, body, ct) is not long user) return Unauthorized();
        long? from = Snowflake(body, "from_classification_id");
        long? violation;
        await using (var cmd = AccountSql.Command(db, """
            SELECT TOP (1) id FROM dbo.user_violations
            WHERE user_id=@id AND classification_type=@type AND expires_at>SYSUTCDATETIME()
              AND (appeal_status IS NULL OR appeal_status<>@invalidated) AND (@from IS NULL OR id=@from)
            ORDER BY created_at DESC, id DESC;
            """, null, ("id", user), ("type", AgeVerification.ClassificationUnderage), ("invalidated", AgeVerification.AppealClassificationInvalidated), ("from", from)))
            violation = await cmd.ExecuteScalarAsync(ct) is long id ? id : null;
        if (violation is not long violationId) return Error(404, 0, "Age review unavailable");

        var requestId = Guid.NewGuid().ToString();
        var requestedAt = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        await MutateState(db, user, "age_verification_request", stored =>
        {
            stored["status"] = "pending";
            stored["method"] = "k_id";
            stored["vendor"] = "K_ID";
            stored["request_id"] = requestId;
            stored["from_classification_id"] = AccountSql.Id(violationId);
            stored["requested_at"] = requestedAt;
        }, ct);
        return Results.Json(new
        {
            verification_request_id = requestId,
            verification_vendor_name = "K_ID",
            verification_webview_url = "/age-verification/k-id?request=" + requestId
        });
    }
}
