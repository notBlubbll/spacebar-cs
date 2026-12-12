// SPDX-License-Identifier: AGPL-3.0-or-later
// Specific handlers for the canary-client reporting/safety/checkpoint/debug/mod-report batch.
// The generic hub in Extras/MissingClientRoutes.cs already registers every pattern for all
// methods behind the shared auth gate; this partial supplies the local behavior and shape.
//
// Reused native pieces: ReportIntake.Create (report target resolution, snapshot, dbo.reports),
// AccountSql/SpacebarDatabase, AdminAccess (operator gate) and the dbo.user_violations appeal
// columns StandingAndAppeals reads. State with no dedicated table is kept as JSON on
// dbo.users.data (checkpoint, safety flows, email reverification, age-verification request).
//
// unverified: captcha, email delivery, age-verification providers and the Temporal/debug
// backends are external services. Those handlers answer a local state/shape instead of 501.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    // Same order as ReportEndpoints.Fields / ReportMenu.ts.
    private static readonly string[] SafetyReportTypes =
        ["guild", "guild_discovery", "guild_directory_entry", "guild_scheduled_event", "message",
         "stage_channel", "first_dm", "user", "application", "widget"];

    private static readonly HashSet<string> SafetyCheckpointStates =
        new(StringComparer.Ordinal) { "none", "started", "pending", "verification", "completed", "failed", "expired" };

    // The hub authenticates before dispatching but does not populate the item the native
    // ClientCompatibility.UserId reads; set it from the already-resolved user.
    private static void SafetyHandle(string pattern, Func<HttpContext, Task<IResult>> handler) =>
        Handle(pattern, async http =>
        {
            var user = await User(http);
            if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
            http.Items[ClientCompatibility.AuthenticatedUser] = user.Value;
            return await handler(http);
        });

    static partial void RegisterSafetyMissing()
    {
        // ---- reporting / reports -------------------------------------------------------------
        SafetyHandle("/api/report/options", SafetyReportOptions);
        SafetyHandle("/api/reporting/review", SafetyReportingReview);
        SafetyHandle("/api/reporting/unauthenticated/{id}", SafetyUnauthenticatedSubmit);
        SafetyHandle("/api/reporting/unauthenticated/{id}/code", SafetyUnauthenticatedCode);
        SafetyHandle("/api/reporting/unauthenticated/{id}/verify", SafetyUnauthenticatedVerify);
        SafetyHandle("/api/reporting/unauthenticated/capabilities", SafetyUnauthenticatedCapabilities);
        SafetyHandle("/api/reporting/unauthenticated/experiment", SafetyUnauthenticatedExperiment);
        SafetyHandle("/api/reporting/unauthenticated/menu/{id}", SafetyUnauthenticatedMenu);
        SafetyHandle("/api/reports", SafetyReports);
        SafetyHandle("/api/reports/channels/{id}/messages/{id2}", SafetyChannelMessageReport);

        // ---- safety-hub / safety-flows -------------------------------------------------------
        SafetyHandle("/api/safety-flows/resend/email/reverification/pincode", SafetyResendEmailPincode);
        SafetyHandle("/api/safety-flows/task", SafetyFlowTask);
        SafetyHandle("/api/safety-hub/suspended/check-verification", SafetyCheckVerification);
        SafetyHandle("/api/safety-hub/suspended/request-review/{id}", SafetySuspendedRequestReview);
        SafetyHandle("/api/safety-hub/suspended/request-verification", SafetyRequestVerification);

        // ---- checkpoint ----------------------------------------------------------------------
        SafetyHandle("/api/checkpoint", SafetyCheckpoint);
        SafetyHandle("/api/checkpoint/complete", SafetyCheckpointComplete);
        SafetyHandle("/api/checkpoint/reset", SafetyCheckpointReset);

        // ---- debug / debug-logs / private -----------------------------------------------------
        SafetyHandle("/api/debug-logs/{id}/{id2}", SafetyDebugLog);
        SafetyHandle("/api/debug-logs/multi/{id}", SafetyDebugLogs);
        SafetyHandle("/api/debug/applied-boosts/ends-at", SafetyAppliedBoosts);
        SafetyHandle("/api/debug/temporal/infra-proof-of-concept", SafetyTemporalPoc);
        SafetyHandle("/api/private/bug-reports", SafetyBugReports);
        SafetyHandle("/api/private/clip-feedback", SafetyClipFeedback);

        // ---- captcha / prompts ---------------------------------------------------------------
        SafetyHandle("/api/captcha/decider", SafetyCaptchaDecider);
        SafetyHandle("/api/initiate-prompts", SafetyInitiatePrompts);
        // The legacy V1 "dirt" API (pages/topics/reports.mdx): GET is the reason catalog, POST creates.
        Extra("/api/report", LegacyReport);
    }

    // ------------------------------------------------------------------ shared plumbing

    private static IResult SafetyError(int status, int code, string message) =>
        Results.Json(new { code, message }, statusCode: status);

    private static string SafetyRoute(HttpContext http, string key) =>
        http.Request.RouteValues.TryGetValue(key, out var value) ? value?.ToString() ?? "" : "";

    private static async Task<JsonElement> SafetyBody(HttpContext http)
    {
        var request = http.Request;
        if (request.ContentLength is null or 0 && !request.Headers.ContainsKey("Transfer-Encoding"))
            return JsonSerializer.SerializeToElement(new { });
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(new { });
        }
    }

    private static string? SafetyField(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static long? SafetySnowflake(JsonElement body, string name)
    {
        var text = SafetyField(body, name);
        return text is { Length: > 0 and <= 20 } && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static string SafetyTruncate(string? value, int max) =>
        value is null ? "" : value.Length <= max ? value : value[..max];

    private static JsonObject SafetyParse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new JsonObject();
        try { return JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static string? SafetyText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool SafetyFlag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static async Task<JsonObject> SafetyReadState(SqlConnection db, long userId, string key, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT data FROM dbo.users WHERE id=@id;", null, ("id", userId));
        var data = SafetyParse(await cmd.ExecuteScalarAsync(ct) as string);
        return data[key] is JsonObject state ? (JsonObject)state.DeepClone() : new JsonObject();
    }

    // Serialized read/modify/write of one key on users.data; the row lock keeps concurrent
    // checkpoint or safety-flow writes from losing each other.
    private static async Task<JsonObject> SafetyMutateState(SqlConnection db, long userId, string key, Action<JsonObject> mutate, CancellationToken ct)
    {
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        JsonObject data;
        await using (var read = AccountSql.Command(db, "SELECT data FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", userId)))
            data = SafetyParse(await read.ExecuteScalarAsync(ct) as string);
        var state = data[key] is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
        mutate(state);
        data[key] = state;
        await using (var write = AccountSql.Command(db, "UPDATE dbo.users SET data=@data WHERE id=@id;", tx,
                         ("data", data.ToJsonString()), ("id", userId)))
            await write.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return state;
    }

    private static async Task<bool> SafetyOperator(HttpContext http, SqlConnection db, long userId, CancellationToken ct)
    {
        var access = await AdminAccess.Of(db, userId, ct);
        return access.IsOperator || (access.Effective & (AdminAccess.ViewModeration | AdminAccess.ManageMessages)) != 0;
    }

    private static IResult SafetyForbidden() => SafetyError(403, 50013, "Missing Permissions");

    private static string SafetyIso(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static string SafetyIso(DateTime value) =>
        DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ report menus

    private static JsonElement SafetyMenu(string type)
    {
        using var stream = typeof(MissingClientRoutes).Assembly
            .GetManifestResourceStream($"Spacebar.Server.API.Resources.Assets.Reporting.{type}.json");
        if (stream is null) return default;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }

    private static bool SafetyKnownReportType(string type) => SafetyReportTypes.Contains(type, StringComparer.Ordinal);

    // Fills the fields ReportIntake.Create reads (name/version/variant/language/breadcrumbs)
    // when a caller submits a bare target body, and keeps the submitted menu path otherwise.
    private static JsonElement SafetyNormalizeReport(string type, JsonElement body)
    {
        var menu = SafetyMenu(type);
        var root = menu.GetProperty("root_node_id").GetInt32();
        int first = root;
        if (menu.GetProperty("nodes").GetProperty(root.ToString(CultureInfo.InvariantCulture)) is var rootNode
            && rootNode.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array
            && children.GetArrayLength() > 0 && children[0].ValueKind == JsonValueKind.Array
            && children[0].GetArrayLength() > 1 && children[0][1].TryGetInt32(out var child))
            first = child;

        var node = body.ValueKind == JsonValueKind.Object ? JsonNode.Parse(body.GetRawText()) as JsonObject : null;
        node ??= new JsonObject();
        node["name"] = type;
        if (SafetyText(node["version"]) is null) node["version"] = menu.GetProperty("version").GetString();
        if (SafetyText(node["variant"]) is null) node["variant"] = menu.GetProperty("variant").GetString();
        if (SafetyText(node["language"]) is null) node["language"] = "en";
        if (node["breadcrumbs"] is not JsonArray)
        {
            var breadcrumbs = new JsonArray();
            foreach (var item in new[] { root, first }) breadcrumbs.Add(item);
            node["breadcrumbs"] = breadcrumbs;
        }
        return JsonSerializer.SerializeToElement(node);
    }

    private static async Task<IResult> SafetySubmitReport(HttpContext http, string type, JsonElement body)
    {
        if (!SafetyKnownReportType(type)) return SafetyError(404, 10014, "Unknown report type");
        var normalized = SafetyNormalizeReport(type, body);
        var menu = SafetyMenu(type);
        return await ReportIntake.Create(http, type, menu, normalized,
            http.RequestServices.GetRequiredService<SpacebarDatabase>(),
            http.RequestServices.GetRequiredService<SpacebarSnowflake>(),
            http.RequestServices.GetRequiredService<IConfiguration>(),
            http.RequestAborted);
    }

    private static async Task<IResult> SafetyReportOptions(HttpContext http)
    {
        var options = new List<object>();
        foreach (var type in SafetyReportTypes)
        {
            var menu = SafetyMenu(type);
            options.Add(new
            {
                name = type,
                version = menu.GetProperty("version").GetString(),
                variant = menu.GetProperty("variant").GetString(),
                root_node_id = menu.GetProperty("root_node_id").GetInt32(),
                success_node_id = menu.TryGetProperty("success_node_id", out var success) ? success.GetInt32() : (int?)null
            });
        }
        return Results.Json(new
        {
            report_types = SafetyReportTypes,
            options,
            report_to_mod = new[] { "message" },
            can_report_to_mod = true,
            dsa_enabled = true
        });
    }

    private static async Task<IResult> SafetyReportingReview(HttpContext http)
    {
        var body = await SafetyBody(http);
        var token = SafetyField(body, "token");
        if (token is null || token.Length is 0 or > 256) return SafetyError(400, 50035, "Invalid token");
        long? reportId = long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        string? type = null, status = null;
        if (reportId is long id)
        {
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
            await using var cmd = AccountSql.Command(db, "SELECT type,status FROM dbo.reports WHERE id=@id;", null, ("id", id));
            await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
            if (await reader.ReadAsync(http.RequestAborted)) { type = reader.GetString(0); status = reader.GetString(1); }
        }
        return Results.Json(new
        {
            token,
            report_id = reportId is long known ? AccountSql.Id(known) : token,
            type,
            status = status ?? "submitted",
            second_look = true,
            reviewed_at = SafetyIso(DateTimeOffset.UtcNow)
        });
    }

    private static async Task<IResult> SafetyUnauthenticatedSubmit(HttpContext http)
    {
        var id = SafetyRoute(http, "id");
        var body = await SafetyBody(http);
        if (SafetyKnownReportType(id)) return await SafetySubmitReport(http, id, body);
        // A numeric id is an already-created anonymous report; answer its local state.
        if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var reportId))
        {
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
            await using var cmd = AccountSql.Command(db, "SELECT type,status FROM dbo.reports WHERE id=@id;", null, ("id", reportId));
            await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
            if (await reader.ReadAsync(http.RequestAborted))
                return Results.Json(new { report_id = id, type = reader.GetString(0), status = reader.GetString(1), verified = true });
            return Results.Json(new { report_id = id, type = (string?)null, status = "unknown", verified = false });
        }
        return SafetyError(404, 10014, "Unknown report type");
    }

    private static async Task<IResult> SafetyUnauthenticatedCode(HttpContext http)
    {
        var id = SafetyRoute(http, "id");
        var body = await SafetyBody(http);
        var email = SafetyTruncate(SafetyField(body, "email"), 254);
        var name = SafetyTruncate(SafetyField(body, "name") ?? id, 100);
        var code = RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6", CultureInfo.InvariantCulture);
        var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        await SafetyMutateState(db, user, "report_verification_" + id, state =>
        {
            state["name"] = name;
            state["email"] = email;
            state["code"] = code;
            state["expires_at"] = SafetyIso(expires);
            state["attempts"] = 0;
        }, http.RequestAborted);
        return Results.Json(new { sent = true, name, email, expires_at = SafetyIso(expires) });
    }

    private static async Task<IResult> SafetyUnauthenticatedVerify(HttpContext http)
    {
        var id = SafetyRoute(http, "id");
        var body = await SafetyBody(http);
        var code = SafetyField(body, "code");
        var email = SafetyTruncate(SafetyField(body, "email"), 254);
        if (code is not { Length: 6 } || !code.All(char.IsAsciiDigit)) return SafetyError(400, 50035, "Invalid code");
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var state = await SafetyReadState(db, user, "report_verification_" + id, http.RequestAborted);
        var stored = SafetyText(state["code"]);
        var expires = SafetyText(state["expires_at"]);
        bool expired = expires is null || !DateTimeOffset.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var until) || until <= DateTimeOffset.UtcNow;
        if (stored is null || expired || !CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(stored), System.Text.Encoding.UTF8.GetBytes(code)))
            return SafetyError(400, 50035, "Invalid or expired code");
        await SafetyMutateState(db, user, "report_verification_" + id, value =>
        {
            value.Clear();
            value["verified_at"] = SafetyIso(DateTimeOffset.UtcNow);
        }, http.RequestAborted);
        return Results.Json(new { verified = true, name = id, email, token = Guid.NewGuid().ToString("N") });
    }

    private static Task<IResult> SafetyUnauthenticatedCapabilities(HttpContext http) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            dsa_eligible = true,
            unauthenticated_reporting = true,
            email_verification_required = true,
            capabilities = new[] { "report", "menu", "verify" },
            report_types = SafetyReportTypes,
            experiment = "dsa_unauthenticated_reporting"
        }));

    private static Task<IResult> SafetyUnauthenticatedExperiment(HttpContext http) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            name = "dsa_unauthenticated_reporting",
            enabled = true,
            variant = "control",
            assignment = (string?)null,
            treatments = System.Array.Empty<object>()
        }));

    private static Task<IResult> SafetyUnauthenticatedMenu(HttpContext http)
    {
        var id = SafetyRoute(http, "id");
        if (!SafetyKnownReportType(id)) return Task.FromResult(SafetyError(404, 10014, "Unknown report type"));
        return Task.FromResult<IResult>(Results.Json(SafetyMenu(id)));
    }

    private static async Task<IResult> SafetyReports(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        if (HttpMethods.IsGet(http.Request.Method)) return await SafetyMyReports(db, user, http.RequestAborted);
        var body = await SafetyBody(http);
        if (body.ValueKind != JsonValueKind.Object) return SafetyError(400, 50035, "Invalid Form Body");
        string type;
        if (SafetyField(body, "name") is { } named && SafetyKnownReportType(named)) type = named;
        else if (SafetyField(body, "report_type") is { } declared && SafetyKnownReportType(declared)) type = declared;
        else if (body.TryGetProperty("message_id", out _)) type = "message";
        else if (body.TryGetProperty("guild_id", out _)) type = "guild";
        else if (body.TryGetProperty("application_id", out _)) type = "application";
        else type = "user";
        return await SafetySubmitReport(http, type, body);
    }

    private static async Task<IResult> SafetyChannelMessageReport(HttpContext http)
    {
        var channel = SafetyRoute(http, "id");
        var message = SafetyRoute(http, "id2");
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        if (HttpMethods.IsGet(http.Request.Method))
        {
            await using var cmd = AccountSql.Command(db, """
                SELECT id,type,status,reason,created_at FROM dbo.reports
                WHERE reporter_id=@u AND channel_id=@c AND message_id=@m ORDER BY created_at DESC;
                """, null, ("u", user), ("c", long.TryParse(channel, out var c) ? c : 0), ("m", long.TryParse(message, out var m) ? m : 0));
            var rows = new List<object>();
            await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
            while (await reader.ReadAsync(http.RequestAborted))
                rows.Add(new { id = AccountSql.Id(reader.GetInt64(0)), type = reader.GetString(1), status = reader.GetString(2),
                    reason = reader.IsDBNull(3) ? null : reader.GetString(3), created_at = SafetyIso(AccountSql.Utc(reader.GetValue(4)).UtcDateTime) });
            return Results.Json(rows);
        }
        var body = await SafetyBody(http);
        var node = body.ValueKind == JsonValueKind.Object ? JsonNode.Parse(body.GetRawText()) as JsonObject : null;
        node ??= new JsonObject();
        node["channel_id"] = channel;
        node["message_id"] = message;
        return await SafetySubmitReport(http, "message", JsonSerializer.SerializeToElement(node));
    }

    private static async Task<IResult> SafetyMyReports(SqlConnection db, long userId, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT id,type,status,reason,created_at,resolved_at FROM dbo.reports
            WHERE reporter_id=@u ORDER BY created_at DESC OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY;
            """, null, ("u", userId));
        var rows = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new
            {
                id = AccountSql.Id(reader.GetInt64(0)), type = reader.GetString(1), status = reader.GetString(2),
                reason = reader.IsDBNull(3) ? null : reader.GetString(3),
                created_at = SafetyIso(AccountSql.Utc(reader.GetValue(4)).UtcDateTime),
                resolved_at = reader.IsDBNull(5) ? null : SafetyIso(AccountSql.Utc(reader.GetValue(5)).UtcDateTime)
            });
        return Results.Json(rows);
    }

    // ------------------------------------------------------------------ checkpoint

    private static JsonObject SafetyCheckpoint(JsonObject stored) => new()
    {
        ["required"] = SafetyFlag(stored["required"]),
        ["state"] = SafetyText(stored["state"]) ?? "none",
        ["step"] = SafetyText(stored["step"]),
        ["steps"] = stored["steps"] is JsonArray steps ? steps.DeepClone() : new JsonArray(),
        ["token"] = SafetyText(stored["token"]),
        ["traits"] = stored["traits"] is JsonObject traits ? traits.DeepClone() : new JsonObject(),
        ["updated_at"] = SafetyText(stored["updated_at"]),
        ["completed_at"] = SafetyText(stored["completed_at"])
    };

    private static async Task<IResult> SafetyCheckpoint(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        if (HttpMethods.IsGet(http.Request.Method))
            return Results.Json(SafetyCheckpoint(await SafetyReadState(db, user, "checkpoint", http.RequestAborted)));

        var body = await SafetyBody(http);
        if (body.ValueKind != JsonValueKind.Object) return SafetyError(400, 50035, "Invalid Form Body");
        var requested = SafetyField(body, "state");
        if (requested is not null && !SafetyCheckpointStates.Contains(requested)) return SafetyError(400, 50035, "Invalid checkpoint state");
        var step = SafetyField(body, "step");
        if (step is { Length: > 64 }) return SafetyError(400, 50035, "Invalid checkpoint step");
        var token = SafetyField(body, "token");
        if (token is { Length: > 256 }) return SafetyError(400, 50035, "Invalid checkpoint token");
        bool? required = body.TryGetProperty("required", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : null;
        var state = await SafetyMutateState(db, user, "checkpoint", stored =>
        {
            if (required is bool value) stored["required"] = value;
            if (requested is not null) stored["state"] = requested;
            if (step is not null) stored["step"] = SafetyTruncate(step, 64);
            if (token is not null) stored["token"] = SafetyTruncate(token, 256);
            if (body.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array) stored["steps"] = JsonNode.Parse(steps.GetRawText());
            if (body.TryGetProperty("traits", out var traits) && traits.ValueKind == JsonValueKind.Object) stored["traits"] = JsonNode.Parse(traits.GetRawText());
            stored["updated_at"] = SafetyIso(DateTimeOffset.UtcNow);
        }, http.RequestAborted);
        return Results.Json(SafetyCheckpoint(state));
    }

    private static async Task<IResult> SafetyCheckpointComplete(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        var body = await SafetyBody(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var state = await SafetyMutateState(db, user, "checkpoint", stored =>
        {
            // Gravecord sends CheckpointTraits.to_json() here; keep the traits for the client.
            if (body.ValueKind == JsonValueKind.Object) stored["traits"] = JsonNode.Parse(body.GetRawText());
            stored["state"] = "completed";
            stored["required"] = false;
            stored["completed_at"] = SafetyIso(DateTimeOffset.UtcNow);
            stored["updated_at"] = SafetyIso(DateTimeOffset.UtcNow);
        }, http.RequestAborted);
        return Results.Json(SafetyCheckpoint(state));
    }

    private static async Task<IResult> SafetyCheckpointReset(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var state = await SafetyMutateState(db, user, "checkpoint", stored =>
        {
            stored.Clear();
            stored["state"] = "none";
            stored["updated_at"] = SafetyIso(DateTimeOffset.UtcNow);
        }, http.RequestAborted);
        return Results.Json(SafetyCheckpoint(state));
    }

    // ------------------------------------------------------------------ safety hub / flows

    private static async Task<IResult> SafetyCheckVerification(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        await using var cmd = AccountSql.Command(db, """
            SELECT u.disabled,u.age_restricted_until,s.suspended_until FROM dbo.users u
            LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id WHERE u.id=@id;
            """, null, ("id", user));
        await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted)) return Results.Unauthorized();
        bool disabled = reader.GetBoolean(0);
        DateTime? ageRestricted = reader.IsDBNull(1) ? null : AccountSql.Utc(reader.GetValue(1)).UtcDateTime;
        DateTime? suspended = reader.IsDBNull(2) ? null : AccountSql.Utc(reader.GetValue(2)).UtcDateTime;
        var now = DateTime.UtcNow;
        bool ageBlocked = ageRestricted is { } age && age > now;
        bool suspendedNow = disabled || suspended is { } until && until > now;
        return Results.Json(new
        {
            verified = !ageBlocked && !suspendedNow,
            suspended = suspendedNow,
            age_restricted = ageBlocked,
            disabled,
            can_request_verification = ageBlocked,
            can_request_review = suspendedNow,
            methods = System.Array.Empty<object>(),
            checked_at = SafetyIso(DateTimeOffset.UtcNow)
        });
    }

    private static async Task<IResult> SafetyRequestVerification(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        var body = await SafetyBody(http);
        // Gravecord sends the AgeVerificationMethod enum as a number; the web client sends a name.
        var method = SafetyField(body, "method")
            ?? (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("method", out var numeric) && numeric.TryGetInt32(out var methodId)
                ? methodId.ToString(CultureInfo.InvariantCulture) : null);
        if (method is { Length: > 64 }) return SafetyError(400, 50035, "Invalid verification method");
        var classification = SafetySnowflake(body, "from_classification_id");
        var token = SafetyField(body, "token");
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        var state = await SafetyMutateState(db, user, "age_verification_request", stored =>
        {
            stored["status"] = "pending";
            stored["method"] = method ?? "email";
            stored["from_classification_id"] = classification is long id ? AccountSql.Id(id) : null;
            stored["has_token"] = token is not null;
            stored["requested_at"] = SafetyIso(DateTimeOffset.UtcNow);
        }, http.RequestAborted);
        // unverified: the actual age-verification provider is external; this records the local request.
        return Results.Json(new
        {
            status = SafetyText(state["status"]) ?? "pending",
            method = SafetyText(state["method"]),
            request_id = Guid.NewGuid().ToString("N"),
            methods = System.Array.Empty<object>(),
            can_check = true,
            requested_at = SafetyText(state["requested_at"])
        });
    }

    private static async Task<IResult> SafetySuspendedRequestReview(HttpContext http)
    {
        var idText = SafetyRoute(http, "id");
        if (!long.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var classificationId))
            return SafetyError(404, 404, "Unknown violation");
        long user = ClientCompatibility.UserId(http);
        var body = await SafetyBody(http);
        int? signal = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("signal", out var s) && s.TryGetInt32(out var picked) && picked is >= 0 and <= 3 ? picked : null;
        var input = SafetyTruncate(SafetyField(body, "user_input"), 2000);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, http.RequestAborted);
        object? current;
        await using (var lookup = AccountSql.Command(db, "SELECT appeal_status FROM dbo.user_violations WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND user_id=@u;", tx, ("id", classificationId), ("u", user)))
            current = await lookup.ExecuteScalarAsync(http.RequestAborted);
        if (current is null) return SafetyError(404, 404, "Unknown violation");
        if (current is not DBNull) return SafetyError(400, 400, "This violation has already been appealed");
        await using (var appeal = AccountSql.Command(db, """
            UPDATE dbo.user_violations SET appeal_status=1,appealed_at=SYSUTCDATETIME(),appeal_signal=@signal,appeal_user_input=@input
            WHERE id=@id AND user_id=@u AND appeal_status IS NULL;
            """, tx, ("id", classificationId), ("u", user), ("signal", signal), ("input", input)))
            if (await appeal.ExecuteNonQueryAsync(http.RequestAborted) == 0) return SafetyError(400, 400, "This violation has already been appealed");
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> SafetyFlowTask(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        if (HttpMethods.IsGet(http.Request.Method))
            return Results.Json(SafetyFlowState(await SafetyReadState(db, user, "safety_flows", http.RequestAborted)));
        var body = await SafetyBody(http);
        if (body.ValueKind != JsonValueKind.Object) return SafetyError(400, 50035, "Invalid Form Body");
        var action = SafetyField(body, "action");
        var status = SafetyField(body, "status");
        if (status is not null && status is not ("pending" or "completed" or "dismissed")) return SafetyError(400, 50035, "Invalid task status");
        var task = SafetyField(body, "task") ?? SafetyField(body, "task_id");
        var state = await SafetyMutateState(db, user, "safety_flows", stored =>
        {
            if (action == "reset")
            {
                stored.Clear();
                stored["status"] = "none";
            }
            else
            {
                if (task is not null) stored["task"] = SafetyTruncate(task, 128);
                stored["status"] = status ?? (action == "complete" ? "completed" : action == "dismiss" ? "dismissed" : "pending");
                if (body.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array) stored["steps"] = JsonNode.Parse(steps.GetRawText());
            }
            stored["updated_at"] = SafetyIso(DateTimeOffset.UtcNow);
        }, http.RequestAborted);
        return Results.Json(SafetyFlowState(state));
    }

    private static JsonObject SafetyFlowState(JsonObject stored) => new()
    {
        ["task"] = SafetyText(stored["task"]),
        ["status"] = SafetyText(stored["status"]) ?? "none",
        ["steps"] = stored["steps"] is JsonArray steps ? steps.DeepClone() : new JsonArray(),
        ["updated_at"] = SafetyText(stored["updated_at"])
    };

    private static async Task<IResult> SafetyResendEmailPincode(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        string? email;
        await using (var lookup = AccountSql.Command(db, "SELECT email FROM dbo.users WHERE id=@id;", null, ("id", user)))
            email = await lookup.ExecuteScalarAsync(http.RequestAborted) as string;
        var code = RandomNumberGenerator.GetInt32(0, 1000000).ToString("D6", CultureInfo.InvariantCulture);
        var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        await SafetyMutateState(db, user, "email_reverification", stored =>
        {
            stored["email"] = email;
            stored["code"] = code;
            stored["expires_at"] = SafetyIso(expires);
            stored["sent_at"] = SafetyIso(DateTimeOffset.UtcNow);
            stored["attempts"] = 0;
        }, http.RequestAborted);
        // unverified: no mail transport is configured here; the code is queued in local state only.
        return Results.Json(new { sent = true, email, expires_at = SafetyIso(expires) });
    }

    // ------------------------------------------------------------------ debug / private

    private static async Task<IResult> SafetyDebugLog(HttpContext http)
    {
        var id = SafetyRoute(http, "id");
        var kind = SafetyRoute(http, "id2");
        long user = ClientCompatibility.UserId(http);
        if (HttpMethods.IsGet(http.Request.Method))
        {
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
            if (!await SafetyOperator(http, db, user, http.RequestAborted)) return SafetyForbidden();
            // Never echo an uploaded log: only the identifying pair and an empty entry list.
            return Results.Json(new { id, kind, entries = System.Array.Empty<object>() });
        }
        using var reader = new StreamReader(http.Request.Body);
        var text = await reader.ReadToEndAsync(http.RequestAborted);
        return Results.Json(new { id, kind, success_count = 1, stored = false, bytes = Math.Min(text.Length, int.MaxValue) });
    }

    private static async Task<IResult> SafetyDebugLogs(HttpContext http)
    {
        var id = SafetyRoute(http, "id");
        long user = ClientCompatibility.UserId(http);
        if (HttpMethods.IsGet(http.Request.Method))
        {
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
            if (!await SafetyOperator(http, db, user, http.RequestAborted)) return SafetyForbidden();
            return Results.Json(new { id, logs = System.Array.Empty<object>() });
        }
        int files = 0;
        try { files = http.Request.HasFormContentType ? (await http.Request.ReadFormAsync(http.RequestAborted)).Files.Count : 0; }
        catch (InvalidDataException) { files = 0; }
        return Results.Json(new { id, success_count = files, store_success = true, id_match = true, all_success = true });
    }

    private static async Task<IResult> SafetyAppliedBoosts(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        if (!await SafetyOperator(http, db, user, http.RequestAborted)) return SafetyForbidden();
        var body = await SafetyBody(http);
        var endsAt = SafetyField(body, "ends_at");
        if (endsAt is { Length: > 64 }) return SafetyError(400, 50035, "Invalid ends_at");
        return Results.Json(new { applied_boosts = System.Array.Empty<object>(), ends_at = endsAt, updated = endsAt is not null });
    }

    private static async Task<IResult> SafetyTemporalPoc(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        if (!await SafetyOperator(http, db, user, http.RequestAborted)) return SafetyForbidden();
        // unverified: no Temporal cluster is configured; the proof of concept reports local reachability only.
        return Results.Json(new
        {
            ok = true,
            temporal = new { @namespace = (string?)null, task_queue = (string?)null, connected = false },
            workflow = (object?)null,
            checked_at = SafetyIso(DateTimeOffset.UtcNow)
        });
    }

    private static async Task<IResult> SafetyBugReports(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        if (HttpMethods.IsGet(http.Request.Method)) return await SafetyPrivateRows(db, user, "bug_report", http.RequestAborted);
        var body = await SafetyBody(http);
        if (body.ValueKind != JsonValueKind.Object) return SafetyError(400, 50035, "Invalid Form Body");
        var title = SafetyTruncate(SafetyField(body, "title") ?? SafetyField(body, "subject") ?? "Bug report", 200);
        var id = await SafetyStorePrivate(http, db, user, "bug_report", title, body, http.RequestAborted);
        return Results.Json(new { id = AccountSql.Id(id), status = "open" });
    }

    private static async Task<IResult> SafetyClipFeedback(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);
        if (HttpMethods.IsGet(http.Request.Method)) return await SafetyPrivateRows(db, user, "clip_feedback", http.RequestAborted);
        var body = await SafetyBody(http);
        if (body.ValueKind != JsonValueKind.Object) return SafetyError(400, 50035, "Invalid Form Body");
        var clip = SafetyTruncate(SafetyField(body, "clip_id") ?? SafetyField(body, "id") ?? "clip", 200);
        var id = await SafetyStorePrivate(http, db, user, "clip_feedback", clip, body, http.RequestAborted);
        return Results.Json(new { id = AccountSql.Id(id), status = "open" });
    }

    // Private feedback shares dbo.reports with moderation reports; the type column keeps it
    // out of the report menus while the admin queue can still read it.
    private static async Task<long> SafetyStorePrivate(HttpContext http, SqlConnection db, long user, string type, string reason, JsonElement body, CancellationToken ct)
    {
        long id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
        var snapshot = JsonSerializer.Serialize(new { payload = body, stored_at = SafetyIso(DateTimeOffset.UtcNow) });
        await using var cmd = AccountSql.Command(db, """
            INSERT INTO dbo.reports (id,type,status,reporter_id,reason,snapshot)
            VALUES (@id,@type,N'open',@reporter,@reason,@snapshot);
            """, null, ("id", id), ("type", type), ("reporter", user), ("reason", reason), ("snapshot", snapshot));
        await cmd.ExecuteNonQueryAsync(ct);
        return id;
    }

    private static async Task<IResult> SafetyPrivateRows(SqlConnection db, long user, string type, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT id,status,reason,created_at FROM dbo.reports WHERE reporter_id=@u AND type=@t
            ORDER BY created_at DESC OFFSET 0 ROWS FETCH NEXT 100 ROWS ONLY;
            """, null, ("u", user), ("t", type));
        var rows = new List<object>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            rows.Add(new { id = AccountSql.Id(reader.GetInt64(0)), status = reader.GetString(1), reason = reader.IsDBNull(2) ? null : reader.GetString(2),
                created_at = SafetyIso(AccountSql.Utc(reader.GetValue(3)).UtcDateTime) });
        return Results.Json(rows);
    }

    // ------------------------------------------------------------------ captcha / prompts

    private static Task<IResult> SafetyCaptchaDecider(HttpContext http) =>
        Task.FromResult<IResult>(Results.Json(new
        {
            required = false,
            captcha_required = false,
            service = (string?)null,
            sitekey = (string?)null,
            challenge = (object?)null,
            can_verify = false,
            // unverified: no external captcha provider is configured; the client gets a no-op decision.
            decider = "local"
        }));

    private static async Task<IResult> SafetyInitiatePrompts(HttpContext http)
    {
        var body = await SafetyBody(http);
        return Results.Json(new
        {
            prompts = System.Array.Empty<object>(),
            channel_prompts = System.Array.Empty<object>(),
            accepted = body.ValueKind == JsonValueKind.Object,
            next_prompt_at = (string?)null
        });
    }

    // ---- legacy V1 /report ----------------------------------------------------------------

    private static readonly (int Reason, string Label, string Description)[] LegacyReportReasons =
    [
        (1, "Illegal Content", "Content that may violate the law."),
        (2, "Spam or Phishing Links", "Fake links, invites to a server via bot, malicious links or attachments."),
        (3, "Harassment", "Targeted abuse, threats, or bullying."),
        (4, "Self Harm", "Content that encourages or depicts self-harm."),
        (5, "NSFW Content", "Sexually explicit or otherwise not safe for work content.")
    ];

    private static async Task<IResult> LegacyReport(HttpContext http)
    {
        var user = await User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (HttpMethods.IsGet(http.Request.Method)) return LegacyReportCatalog(http.Request);
        if (!HttpMethods.IsPost(http.Request.Method))
        {
            http.Response.Headers.Allow = "GET, POST";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }
        return await LegacyReportCreate(http, user.Value);
    }

    private static IResult LegacyReportCatalog(HttpRequest request)
    {
        var query = request.Query;
        long? userId = LegacyQueryId(query, "user_id");
        long? messageId = LegacyQueryId(query, "message_id");
        long? channelId = LegacyQueryId(query, "channel_id");
        if (userId is null && (messageId is null || channelId is null))
            return LegacyReportInvalid("Either channel_id and message_id, or user_id must be provided.");
        return Results.Json(LegacyReportReasons.Select(reason => new { reason = reason.Reason, label = reason.Label, description = reason.Description }));
    }

    private static async Task<IResult> LegacyReportCreate(HttpContext http, long user)
    {
        JsonElement body;
        try { body = await http.Request.ReadFromJsonAsync<JsonElement>(http.RequestAborted); }
        catch (JsonException) { return LegacyReportInvalid("Expected a JSON object."); }
        if (body.ValueKind != JsonValueKind.Object) return LegacyReportInvalid("Expected a JSON object.");

        long? messageId = LegacyBodyId(body, "message_id");
        long? channelId = LegacyBodyId(body, "channel_id");
        long? userId = LegacyBodyId(body, "user_id");
        string type;
        var normalized = new JsonObject();
        if (messageId is long message && channelId is long channel)
        {
            type = "message";
            normalized["message_id"] = AccountSql.Id(message);
            normalized["channel_id"] = AccountSql.Id(channel);
        }
        else if (userId is long target)
        {
            type = "user";
            normalized["user_id"] = AccountSql.Id(target);
        }
        else return LegacyReportInvalid("Either channel_id and message_id, or user_id must be provided.");

        // The stored reason is the label of the breadcrumb path, like a V3 submission.
        int reason = body.TryGetProperty("reason", out var value) && value.TryGetInt32(out var id) ? id : 0;
        normalized["breadcrumbs"] = new JsonArray(1, LegacyReportReasons.Any(x => x.Reason == reason) ? reason : 6);
        return await ReportIntake.Create(http, type, LegacyReportMenu(), JsonSerializer.SerializeToElement(normalized),
            http.RequestServices.GetRequiredService<SpacebarDatabase>(),
            http.RequestServices.GetRequiredService<SpacebarSnowflake>(),
            http.RequestServices.GetRequiredService<IConfiguration>(), http.RequestAborted);
    }

    // Minimal menu so ReportIntake's pathLabels can turn [1, reason] into the reason label.
    private static JsonElement LegacyReportMenu()
    {
        var children = new JsonArray();
        foreach (var (reason, label, _) in LegacyReportReasons) children.Add(new JsonArray(label, reason));
        children.Add(new JsonArray("Other", 6));
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["root_node_id"] = 1,
            ["nodes"] = new JsonObject { ["1"] = new JsonObject { ["children"] = children } }
        });
    }

    private static long? LegacyQueryId(IQueryCollection query, string name) =>
        query.TryGetValue(name, out var value) && long.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;

    private static long? LegacyBodyId(JsonElement body, string name)
    {
        if (!body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is not null && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    private static IResult LegacyReportInvalid(string message) =>
        Results.Json(new { code = 50035, message = "Invalid Form Body", errors = new { target = new { _errors = new[] { new { code = "BASE_TYPE_REQUIRED", message } } } } }, statusCode: 400);
}
