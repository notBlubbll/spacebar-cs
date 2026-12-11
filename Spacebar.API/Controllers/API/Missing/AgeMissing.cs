// SPDX-License-Identifier: AGPL-3.0-or-later
// Specific handlers for the canary-client age-verification / family-center / consoles /
// google-play / phone routes registered generically by Extras/MissingClientRoutes.cs.
//
// Local behavior is implemented where the semantics are clear (methods, manual review,
// family link rows, restricted-schedule rules, console pairing/commands, pending verification
// rows). Provider-backed steps (Google Wallet, Incode, Google Play, Xbox handoff, SMS) never
// contact the provider: they persist a pending row and return the client shape with an
// "unverified" marker.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    // The hub's handler signature is HttpContext only; every handler here also takes the
    // request's CancellationToken, so this adapter supplies it.
    private static void Register(string pattern, Func<HttpContext, CancellationToken, Task<IResult>> handler) =>
        Handle(pattern, http => handler(http, http.RequestAborted));

    static partial void RegisterAgeVerificationMissing()
    {
        // age-verification
        Register("/api/age-verification/methods", AgeMethods);
        Register("/api/age-verification/methods/v2", AgeMethods);
        Register("/api/age-verification/suspended/methods", AgeMethods);
        Register("/api/age-verification/suspended/methods/v2", AgeMethods);
        Register("/api/age-verification/manual-review", AgeManualReview);
        Register("/api/age-verification/suspended/manual-review", AgeManualReview);
        Register("/api/age-verification/verify", AgeVerify);
        Register("/api/age-verification/verify/v2", AgeVerify);
        Register("/api/age-verification/google-wallet/request", WalletRequest);
        Register("/api/age-verification/google-wallet/suspended/request", WalletRequest);
        Register("/api/age-verification/google-wallet/verify", WalletVerify);
        Register("/api/age-verification/google-wallet/suspended/verify", WalletVerify);
        Register("/api/age-verification/incode/session", IncodeSession);
        Register("/api/age-verification/incode/interview", IncodeInterview);

        // family-center
        Register("/api/family-center/@me/link-code", FamilyLinkCode);
        Register("/api/family-center/{id}/consents", FamilyConsents);
        Register("/api/family-center/{id}/settings-and-consents", FamilySettingsAndConsents);
        Register("/api/family-center/{id}/settings-proto", FamilySettingsProto);
        Register("/api/family-center/{id}/activity", FamilyActivity);
        Register("/api/family-center/{id}/restricted-schedule/rule", FamilyRule);
        Register("/api/family-center/{id}/restricted-schedule/rules/{id2}", FamilyRuleItem);
        Register("/api/family-center/connection-prerequisites", FamilyPrerequisites);
        Register("/api/family-center/more-activity/{id}/{id2}/{id3}/{id4}", FamilyMoreActivity);
        Register("/api/family-center/share-iar-with-parents", FamilyShareIar);
        Register("/api/family-center/teen-user/{id}", FamilyTeenUser);

        // consoles
        Register("/api/consoles/{id}/devices", ConsoleDevices);
        Register("/api/consoles/{id}/devices/{id2}/commands", ConsoleCommands);
        Register("/api/consoles/{id}/devices/{id2}/commands/{id3}", ConsoleCommand);
        Register("/api/consoles/connect-request", ConsoleConnectRequest);
        Register("/api/consoles/connect-request/{id}", ConsoleConnectRequestItem);
        Register("/api/consoles/xbox-handoff", ConsoleXboxHandoff);

        // google-play
        Register("/api/google-play/validate-purchase", GooglePlayValidatePurchase);
        Register("/api/google-play/verify-purchase-token", GooglePlayVerifyPurchaseToken);
        Register("/api/google-play/downgrade-subscription", GooglePlayDowngradeSubscription);

        // phone verify/reverify: the users batch owns these paths too; only fill them in when no
        // other area has registered a handler first (RegisterUsersMissing runs before this one).
        if (!Handlers.ContainsKey("/api/users/@me/phone/verify"))
            Register("/api/users/@me/phone/verify", PhoneVerify);
        if (!Handlers.ContainsKey("/api/users/@me/phone/reverify"))
            Register("/api/users/@me/phone/reverify", PhoneReverify);
    }

    // ------------------------------------------------------------------ shared helpers

    private static SpacebarDatabase Database(HttpContext http) => http.RequestServices.GetRequiredService<SpacebarDatabase>();
    private static IConfiguration Config(HttpContext http) => http.RequestServices.GetRequiredService<IConfiguration>();
    private static long NewId(HttpContext http) => http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next();
    private static string Iso(DateTime when) => when.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static IResult InvalidBody() => Results.Json(new { code = 50035, message = "Invalid Form Body" }, statusCode: 400);

    private static IResult Field(string name, string code, string message) => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new Dictionary<string, object> { [name] = new { _errors = new[] { new { code, message } } } }
    }, statusCode: 400);

    private static async Task<JsonElement?> RequestBody(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return JsonSerializer.SerializeToElement(new { });
        try { return await http.Request.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement body, string name, int max = 256)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return text is not null && text.Length <= max ? text : null;
    }

    private static long PathId(HttpContext http, string name) =>
        long.TryParse(http.Request.RouteValues[name]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;

    private static bool Has(HttpContext http, string fragment) =>
        http.Request.Path.Value?.Contains(fragment, StringComparison.OrdinalIgnoreCase) == true;

    private static async Task SetRow(SqlConnection db, string key, object value, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(value);
        await using var cmd = AccountSql.Command(db, """
            MERGE dbo.config WITH (HOLDLOCK) AS target
            USING (SELECT @key AS [key]) AS source ON target.[key] = source.[key]
            WHEN MATCHED THEN UPDATE SET [value] = @value
            WHEN NOT MATCHED THEN INSERT ([key], [value]) VALUES (@key, @value);
            """, null, ("key", key), ("value", json));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<JsonElement?> GetRow(SqlConnection db, string key, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WHERE [key]=@key;", null, ("key", key));
        if (await cmd.ExecuteScalarAsync(ct) is not string raw) return null;
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

    private static async Task DeleteRow(SqlConnection db, string key, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "DELETE FROM dbo.config WHERE [key]=@key;", null, ("key", key));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<(string Key, JsonElement Value)>> Rows(SqlConnection db, string prefix, CancellationToken ct)
    {
        var rows = new List<(string, JsonElement)>();
        await using var cmd = AccountSql.Command(db, "SELECT [key],[value] FROM dbo.config WHERE [key] LIKE @prefix + '%' ORDER BY [key];", null, ("prefix", prefix));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            using var document = JsonDocument.Parse(reader.GetString(1));
            rows.Add((reader.GetString(0), document.RootElement.Clone()));
        }
        return rows;
    }

    private static bool Expired(JsonElement row)
    {
        if (!row.TryGetProperty("expires_at", out var value) || value.ValueKind != JsonValueKind.String) return false;
        return !DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var expires) || expires <= DateTime.UtcNow;
    }

    // ------------------------------------------------------------------ age verification

    private static Task<IResult> AgeMethods(HttpContext http, CancellationToken ct)
    {
        // Gravecord decodes the response as a list of numeric AgeVerificationMethod ids and
        // filters Google Wallet locally. No provider is usable on this instance, so the local
        // answer is an empty list; the client treats that as "no methods available".
        _ = http;
        _ = ct;
        return Task.FromResult<IResult>(Results.Json(Array.Empty<int>()));
    }

    private static async Task<IResult> AgeManualReview(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var reason = Text(json, "reason", 1000) ?? Text(json, "user_input", 1000);
        if (reason is { Length: 0 }) return Field("reason", "BASE_TYPE_BAD_LENGTH", "Enter 1 to 1000 characters.");
        var suspended = Has(http, "/suspended/");
        var id = NewId(http);
        var now = DateTime.UtcNow;
        var row = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["method"] = "manual_review",
            ["suspended"] = suspended, ["status"] = "pending", ["reason"] = reason,
            ["created_at"] = Iso(now), ["updated_at"] = Iso(now),
        };
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.age.verification." + id, row, ct);
        return Results.Json(new
        {
            status = "pending", verification_id = AccountSql.Id(id), method = "manual_review",
            suspended, submitted_at = Iso(now),
        });
    }

    private static async Task<IResult> AgeVerify(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        // Gravecord sends { method: <u8>, vendor: "INCODE" }; the wallet/suspended flows send a
        // challenge, credential or ticket token. Validate the types of whichever fields arrive.
        if (json.TryGetProperty("method", out var method) && method.ValueKind != JsonValueKind.Number)
            return Field("method", "BASE_TYPE_INTEGER", "Expected an integer");
        if (json.TryGetProperty("vendor", out var vendor) && vendor.ValueKind != JsonValueKind.String)
            return Field("vendor", "BASE_TYPE_INVALID", "Expected a string");
        if (json.TryGetProperty("interview_id", out var interview) && interview.ValueKind != JsonValueKind.String)
            return Field("interview_id", "BASE_TYPE_INVALID", "Expected a string");
        if (json.TryGetProperty("previous_interview_id", out var previous) && previous.ValueKind != JsonValueKind.String)
            return Field("previous_interview_id", "BASE_TYPE_INVALID", "Expected a string");
        if (json.TryGetProperty("credential", out var credential) && credential.ValueKind is not (JsonValueKind.Object or JsonValueKind.String))
            return Field("credential", "BASE_TYPE_INVALID", "Expected an object or string");
        if (json.TryGetProperty("challenge", out var challenge) && challenge.ValueKind != JsonValueKind.String)
            return Field("challenge", "BASE_TYPE_INVALID", "Expected a string");
        if (json.TryGetProperty("token", out var token) && token.ValueKind != JsonValueKind.String)
            return Field("token", "BASE_TYPE_INVALID", "Expected a string");
        var hasAny = json.TryGetProperty("method", out _) || json.TryGetProperty("vendor", out _) ||
                     json.TryGetProperty("credential", out _) || json.TryGetProperty("challenge", out _) ||
                     json.TryGetProperty("token", out _) || json.TryGetProperty("interview_id", out _) ||
                     json.TryGetProperty("previous_interview_id", out _);
        if (!hasAny)
            return Field("method", "BASE_TYPE_REQUIRED", "This field is required");
        var id = NewId(http);
        var now = DateTime.UtcNow;
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.age.verification." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["method"] = "age_verification",
            ["status"] = "pending", ["provider_verified"] = false, ["v2"] = Has(http, "/v2"),
            ["created_at"] = Iso(now), ["updated_at"] = Iso(now),
        }, ct);
        // unverified: age_verification provider result is not checked or stored here.
        return Results.Json(new
        {
            status = "pending", verified = false, verification_id = AccountSql.Id(id),
            method = "age_verification", unverified = "age_verification", v2 = Has(http, "/v2"),
        });
    }

    private static async Task<IResult> WalletRequest(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        if (json.TryGetProperty("token", out var token) && token.ValueKind != JsonValueKind.String)
            return Field("token", "BASE_TYPE_INVALID", "Expected a string");
        if (json.TryGetProperty("age", out var age) && age.ValueKind != JsonValueKind.Number)
            return Field("age", "BASE_TYPE_INTEGER", "Expected an integer");
        var id = NewId(http);
        var now = DateTime.UtcNow;
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.age.wallet." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["method"] = "google_wallet",
            ["status"] = "pending", ["suspended"] = Has(http, "/suspended/"),
            ["created_at"] = Iso(now), ["updated_at"] = Iso(now), ["expires_at"] = Iso(now.AddMinutes(10)),
        }, ct);
        // unverified: no Google Wallet request is made; the client gets a placeholder session.
        return Results.Json(new
        {
            protocol = "openid4vp-v1-signed", request = (string?)null, challenge = (string?)null,
            status = "pending", verification_id = AccountSql.Id(id), method = "google_wallet",
            unverified = "google_wallet", suspended = Has(http, "/suspended/"),
        });
    }

    private static async Task<IResult> WalletVerify(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        if (json.TryGetProperty("credential", out var credential) && credential.ValueKind is not (JsonValueKind.Object or JsonValueKind.String))
            return Field("credential", "BASE_TYPE_INVALID", "Expected an object or string");
        if (!json.TryGetProperty("credential", out _) && !json.TryGetProperty("challenge", out _))
            return Field("challenge", "BASE_TYPE_REQUIRED", "This field is required");
        var id = NewId(http);
        var now = DateTime.UtcNow;
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.age.wallet." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["method"] = "google_wallet",
            ["status"] = "unverified", ["provider_verified"] = false, ["suspended"] = Has(http, "/suspended/"),
            ["created_at"] = Iso(now), ["updated_at"] = Iso(now),
        }, ct);
        // unverified: the credential is not sent to Google and no age attestation is recorded.
        return Results.Json(new
        {
            status = "unverified", verified = false, verification_id = AccountSql.Id(id),
            method = "google_wallet", unverified = "google_wallet", suspended = Has(http, "/suspended/"),
        });
    }

    private static async Task<IResult> IncodeSession(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        if (json.TryGetProperty("previous_interview_id", out var previous) && previous.ValueKind != JsonValueKind.String)
            return Field("previous_interview_id", "BASE_TYPE_INVALID", "Expected a string");
        var id = NewId(http);
        var now = DateTime.UtcNow;
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.age.incode." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["method"] = "incode",
            ["previous_interview_id"] = Text(json, "previous_interview_id", 64),
            ["status"] = "pending", ["created_at"] = Iso(now), ["updated_at"] = Iso(now),
        }, ct);
        // unverified: shape only, no Incode session is created.
        return Results.Json(new
        {
            session_id = AccountSql.Id(id), interview_url = (string?)null, status = "pending",
            expires_at = Iso(now.AddMinutes(30)), unverified = "incode",
        });
    }

    private static async Task<IResult> IncodeInterview(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        if (json.TryGetProperty("interview_id", out var interview) && interview.ValueKind != JsonValueKind.String)
            return Field("interview_id", "BASE_TYPE_INVALID", "Expected a string");
        if (json.TryGetProperty("session_id", out var session) && session.ValueKind != JsonValueKind.String)
            return Field("session_id", "BASE_TYPE_INVALID", "Expected a string");
        var id = NewId(http);
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.age.incode." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["method"] = "incode_interview",
            ["status"] = "pending", ["interview_id"] = Text(json, "interview_id", 64),
            ["session_id"] = Text(json, "session_id", 64), ["created_at"] = Iso(DateTime.UtcNow),
        }, ct);
        // unverified: shape only, no Incode interview is started.
        return Results.Json(new
        {
            interview_id = AccountSql.Id(id), client_interview_id = Text(json, "interview_id", 64),
            session_id = Text(json, "session_id", 64), status = "pending",
            interview_url = (string?)null, unverified = "incode",
        });
    }

    // ------------------------------------------------------------------ family center

    private static async Task<IResult> FamilyLinkCode(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await Database(http).OpenAsync(ct);
        // GET is the documented method (gravecord refreshes it every 300s): return the active
        // code, minting one when there is none. POST is accepted as an explicit refresh.
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
        {
            var active = (await Rows(db, "missing.family.code.", ct))
                .Where(row => !Expired(row.Value) && row.Value.TryGetProperty("user_id", out var owner) && owner.GetString() == AccountSql.Id(userId))
                .Select(row => row.Value).FirstOrDefault();
            if (active.ValueKind == JsonValueKind.Object)
                return Results.Json(new
                {
                    code = active.GetProperty("code").GetString(),
                    expires_at = active.GetProperty("expires_at").GetString(),
                });
        }
        var now = DateTime.UtcNow;
        // Gravecord's LINK_CODE_TTL_SECS is 300 seconds.
        var expires = now.AddMinutes(5);
        var code = RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZ23456789", 8);
        await SetRow(db, "missing.family.code." + code, new Dictionary<string, object?>
        {
            ["code"] = code, ["user_id"] = AccountSql.Id(userId), ["created_at"] = Iso(now), ["expires_at"] = Iso(expires),
        }, ct);
        return Results.Json(new { code, expires_at = Iso(expires) });
    }

    private static async Task<IResult> FamilyConsents(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var other = PathId(http, "id");
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json) return InvalidBody();
        await using var db = await Database(http).OpenAsync(ct);
        if (HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method) || HttpMethods.IsPatch(http.Request.Method))
        {
            if (json.TryGetProperty("link_code", out var codeValue))
            {
                if (codeValue.ValueKind != JsonValueKind.String) return Field("link_code", "BASE_TYPE_INVALID", "Expected a string");
                var code = codeValue.GetString() ?? "";
                var codeRow = await GetRow(db, "missing.family.code." + code, ct);
                if (codeRow is not JsonElement issued || Expired(issued) ||
                    !issued.TryGetProperty("user_id", out var ownerValue) ||
                    !long.TryParse(ownerValue.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ||
                    owner == userId)
                    return Field("link_code", "INVALID_LINK_CODE", "Invalid or expired family link code");
                var now = DateTime.UtcNow;
                var parent = Math.Min(owner, userId);
                var child = Math.Max(owner, userId);
                var existing = await GetRow(db, $"missing.family.link.{parent}.{child}", ct);
                var consentPayload = existing is JsonElement prior && prior.TryGetProperty("consents", out var priorConsents)
                    ? priorConsents : JsonSerializer.SerializeToElement(new { });
                await SetRow(db, $"missing.family.link.{parent}.{child}", new Dictionary<string, object?>
                {
                    ["parent_id"] = AccountSql.Id(parent), ["child_id"] = AccountSql.Id(child),
                    ["status"] = "linked", ["consents"] = consentPayload,
                    ["created_at"] = existing is JsonElement e && e.TryGetProperty("created_at", out var created) ? created.GetString() : Iso(now),
                    ["updated_at"] = Iso(now),
                }, ct);
            }
            var linkKey = await FindLinkKey(db, userId, other, ct);
            if (linkKey is not null && json.TryGetProperty("consents", out var consents) && consents.ValueKind == JsonValueKind.Object)
            {
                var existing = await GetRow(db, linkKey, ct) ?? JsonSerializer.SerializeToElement(new { });
                var merged = new Dictionary<string, object?>();
                foreach (var property in existing.EnumerateObject()) merged[property.Name] = property.Value.Clone();
                merged["consents"] = consents.Clone();
                merged["updated_at"] = Iso(DateTime.UtcNow);
                await SetRow(db, linkKey, merged, ct);
            }
            else if (linkKey is not null && json.TryGetProperty("consent", out var consent) && consent.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                var existing = await GetRow(db, linkKey, ct) ?? JsonSerializer.SerializeToElement(new { });
                var merged = new Dictionary<string, object?>();
                foreach (var property in existing.EnumerateObject()) merged[property.Name] = property.Value.Clone();
                merged["consents"] = JsonSerializer.SerializeToElement(new { data_sharing = consent.GetBoolean() });
                merged["updated_at"] = Iso(DateTime.UtcNow);
                await SetRow(db, linkKey, merged, ct);
            }
        }
        var link = await FindLink(db, userId, other, ct);
        return Results.Json(new
        {
            user_id = AccountSql.Id(other),
            linked = link is not null,
            consents = link is JsonElement row && row.TryGetProperty("consents", out var stored) ? stored : JsonSerializer.SerializeToElement(new { }),
            pending_consents = Array.Empty<object>(),
        });
    }

    private static async Task<IResult> FamilySettingsAndConsents(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var other = PathId(http, "id");
        await using var db = await Database(http).OpenAsync(ct);
        var link = await FindLink(db, userId, other, ct);
        return Results.Json(new
        {
            user_id = AccountSql.Id(other),
            linked = link is not null,
            settings = link is JsonElement row && row.TryGetProperty("settings", out var settings) ? settings : JsonSerializer.SerializeToElement(new { }),
            consents = link is JsonElement r && r.TryGetProperty("consents", out var consents) ? consents : JsonSerializer.SerializeToElement(new { }),
        });
    }

    private static async Task<IResult> FamilySettingsProto(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var other = PathId(http, "id");
        await using var db = await Database(http).OpenAsync(ct);
        // Gravecord: PATCH { settings: <base64 proto> } (FAMILY_CENTER_TEEN_SETTINGS).
        var key = $"missing.family.settings.{Math.Min(userId, other)}.{Math.Max(userId, other)}";
        if (HttpMethods.IsPatch(http.Request.Method) || HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method))
        {
            var body = await RequestBody(http, ct);
            if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
            if (!json.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.String)
                return Field("settings", "BASE_TYPE_REQUIRED", "This field is required");
            var encoded = settings.GetString() ?? "";
            if (encoded.Length > 20000) return Field("settings", "BASE_TYPE_BAD_LENGTH", "The settings proto is too large.");
            await SetRow(db, key, new Dictionary<string, object?>
            {
                ["settings"] = encoded, ["updated_by"] = AccountSql.Id(userId), ["updated_at"] = Iso(DateTime.UtcNow),
            }, ct);
            return Results.Json(new { settings = encoded, out_of_date = false, linked = true });
        }
        var link = await FindLink(db, userId, other, ct);
        var stored = await GetRow(db, key, ct);
        return Results.Json(new
        {
            settings = stored is JsonElement row && row.TryGetProperty("settings", out var proto) && proto.ValueKind == JsonValueKind.String
                ? proto.GetString()
                : link is JsonElement l && l.TryGetProperty("settings_proto", out var linkedProto) && linkedProto.ValueKind == JsonValueKind.String ? linkedProto.GetString() : "",
            out_of_date = false,
            linked = link is not null,
        });
    }

    private static async Task<IResult> FamilyActivity(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var other = PathId(http, "id");
        await using var db = await Database(http).OpenAsync(ct);
        var link = await FindLink(db, userId, other, ct);
        return Results.Json(new
        {
            activities = Array.Empty<object>(),
            page = 0,
            has_more = false,
            linked = link is not null,
            teen_audit_log = (object?)null,
        });
    }

    private static async Task<IResult> FamilyRule(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var family = PathId(http, "id");
        await using var db = await Database(http).OpenAsync(ct);
        if (HttpMethods.IsGet(http.Request.Method))
        {
            var rules = (await Rows(db, $"missing.family.rule.{family}.", ct)).Select(row => row.Value).ToArray();
            return Results.Json(new { rules });
        }
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var id = NewId(http);
        var now = DateTime.UtcNow;
        var row = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["family_id"] = AccountSql.Id(family), ["created_by"] = AccountSql.Id(userId),
            ["name"] = Text(json, "name", 100) ?? "Restricted schedule", ["status"] = "active",
            ["rule"] = json.Clone(), ["created_at"] = Iso(now), ["updated_at"] = Iso(now),
        };
        await SetRow(db, $"missing.family.rule.{family}.{id}", row, ct);
        return Results.Json(new { id = AccountSql.Id(id), family_id = AccountSql.Id(family), status = "active", rule = json, created_at = Iso(now) });
    }

    private static async Task<IResult> FamilyRuleItem(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var family = PathId(http, "id");
        var ruleId = PathId(http, "id2");
        var key = $"missing.family.rule.{family}.{ruleId}";
        await using var db = await Database(http).OpenAsync(ct);
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            await DeleteRow(db, key, ct);
            return Results.NoContent();
        }
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
        {
            var row = await GetRow(db, key, ct);
            return Results.Json(row is JsonElement value ? value : new { id = AccountSql.Id(ruleId), family_id = AccountSql.Id(family), status = "unknown", rule = new { } });
        }
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var existing = await GetRow(db, key, ct) ?? JsonSerializer.SerializeToElement(new { });
        var merged = new Dictionary<string, object?>();
        foreach (var property in existing.EnumerateObject()) merged[property.Name] = property.Value.Clone();
        merged["rule"] = json.Clone();
        merged["updated_at"] = Iso(DateTime.UtcNow);
        await SetRow(db, key, merged, ct);
        return Results.Json(new { id = AccountSql.Id(ruleId), family_id = AccountSql.Id(family), status = "active", rule = json, updated_at = Iso(DateTime.UtcNow) });
    }

    private static async Task<IResult> FamilyPrerequisites(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await Database(http).OpenAsync(ct);
        var links = (await Rows(db, "missing.family.link.", ct)).Count(row => Mentions(row.Value, userId));
        return Results.Json(new
        {
            eligible = true,
            prerequisites = Array.Empty<object>(),
            linked_family_members = links,
            region = (string?)null,
        });
    }

    private static async Task<IResult> FamilyMoreActivity(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        return Results.Json(new { activities = Array.Empty<object>(), has_more = false, cursor = (string?)null });
    }

    private static async Task<IResult> FamilyShareIar(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await Database(http).OpenAsync(ct);
        var key = "missing.family.share." + userId;
        var current = await GetRow(db, key, ct);
        if (HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method) || HttpMethods.IsPatch(http.Request.Method))
        {
            var body = await RequestBody(http, ct);
            if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
            var enabled = json.TryGetProperty("share_iar_with_parents", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean() : true;
            await SetRow(db, key, new { share_iar_with_parents = enabled, updated_at = Iso(DateTime.UtcNow) }, ct);
            return Results.Json(new { share_iar_with_parents = enabled });
        }
        return Results.Json(new
        {
            share_iar_with_parents = current is JsonElement row && row.TryGetProperty("share_iar_with_parents", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean() : false,
        });
    }

    private static async Task<IResult> FamilyTeenUser(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var teen = PathId(http, "id");
        await using var db = await Database(http).OpenAsync(ct);
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            await DeleteRow(db, $"missing.family.link.{Math.Min(userId, teen)}.{Math.Max(userId, teen)}", ct);
            return Results.Json(new { id = AccountSql.Id(teen), linked = false });
        }
        var link = await FindLink(db, userId, teen, ct);
        return Results.Json(new
        {
            id = AccountSql.Id(teen),
            linked = link is not null,
            is_teen = link is not null,
            consents = link is JsonElement row && row.TryGetProperty("consents", out var consents) ? consents : JsonSerializer.SerializeToElement(new { }),
            restricted_schedule_rules = (await Rows(db, $"missing.family.rule.{teen}.", ct)).Count,
        });
    }

    private static async Task<string?> FindLinkKey(SqlConnection db, long first, long second, CancellationToken ct)
    {
        var low = Math.Min(first, second);
        var high = Math.Max(first, second);
        var direct = $"missing.family.link.{low}.{high}";
        if (await GetRow(db, direct, ct) is not null) return direct;
        return null;
    }

    private static async Task<JsonElement?> FindLink(SqlConnection db, long first, long second, CancellationToken ct)
    {
        var key = await FindLinkKey(db, first, second, ct);
        return key is null ? null : await GetRow(db, key, ct);
    }

    private static bool Mentions(JsonElement row, long userId) =>
        (row.TryGetProperty("parent_id", out var parent) && parent.GetString() == AccountSql.Id(userId)) ||
        (row.TryGetProperty("child_id", out var child) && child.GetString() == AccountSql.Id(userId));

    // ------------------------------------------------------------------ consoles

    private static async Task<IResult> ConsoleDevices(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var console = PathId(http, "id");
        await using var db = await Database(http).OpenAsync(ct);
        var prefix = $"missing.console.device.{console}.";
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
            return Results.Json(new { devices = (await Rows(db, prefix, ct)).Select(row => row.Value).ToArray() });
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            foreach (var entry in await Rows(db, prefix, ct)) await DeleteRow(db, entry.Key, ct);
            return Results.NoContent();
        }
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var name = Text(json, "name", 100);
        if (name is not { Length: > 0 }) return Field("name", "BASE_TYPE_BAD_LENGTH", "Enter 1 to 100 characters.");
        var platform = Text(json, "platform", 32) ?? "unknown";
        var id = NewId(http);
        var now = DateTime.UtcNow;
        var device = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["console_id"] = AccountSql.Id(console), ["owner_id"] = AccountSql.Id(userId),
            ["name"] = name, ["platform"] = platform, ["status"] = "offline",
            ["created_at"] = Iso(now), ["updated_at"] = Iso(now),
        };
        await SetRow(db, prefix + id, device, ct);
        return Results.Json(device);
    }

    private static async Task<IResult> ConsoleCommands(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var console = PathId(http, "id");
        var device = PathId(http, "id2");
        await using var db = await Database(http).OpenAsync(ct);
        var prefix = $"missing.console.command.{console}.{device}.";
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
            return Results.Json(new { commands = (await Rows(db, prefix, ct)).Select(row => row.Value).ToArray() });
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            foreach (var entry in await Rows(db, prefix, ct)) await DeleteRow(db, entry.Key, ct);
            return Results.NoContent();
        }
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var command = Text(json, "command", 64);
        if (command is not { Length: > 0 }) return Field("command", "BASE_TYPE_BAD_LENGTH", "Enter 1 to 64 characters.");
        var id = NewId(http);
        var now = DateTime.UtcNow;
        var row = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["console_id"] = AccountSql.Id(console), ["device_id"] = AccountSql.Id(device),
            ["user_id"] = AccountSql.Id(userId), ["command"] = command, ["status"] = "pending",
            ["payload"] = json.TryGetProperty("payload", out var payload) ? payload.Clone() : null,
            ["created_at"] = Iso(now), ["updated_at"] = Iso(now),
        };
        await SetRow(db, prefix + id, row, ct);
        return Results.Json(row);
    }

    private static async Task<IResult> ConsoleCommand(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var console = PathId(http, "id");
        var device = PathId(http, "id2");
        var command = PathId(http, "id3");
        var key = $"missing.console.command.{console}.{device}.{command}";
        await using var db = await Database(http).OpenAsync(ct);
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            await DeleteRow(db, key, ct);
            return Results.NoContent();
        }
        var existing = await GetRow(db, key, ct);
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
            return Results.Json(existing is JsonElement row ? row : new { id = AccountSql.Id(command), status = "unknown" });
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var merged = new Dictionary<string, object?>();
        if (existing is JsonElement prior) foreach (var property in prior.EnumerateObject()) merged[property.Name] = property.Value.Clone();
        merged["status"] = Text(json, "status", 32) ?? "acknowledged";
        merged["updated_at"] = Iso(DateTime.UtcNow);
        await SetRow(db, key, merged, ct);
        return Results.Json(merged);
    }

    private static async Task<IResult> ConsoleConnectRequest(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await Database(http).OpenAsync(ct);
        var id = NewId(http);
        var now = DateTime.UtcNow;
        var code = RandomNumberGenerator.GetString("0123456789", 6);
        var row = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["code"] = code,
            ["status"] = "pending", ["created_at"] = Iso(now), ["expires_at"] = Iso(now.AddMinutes(10)),
        };
        await SetRow(db, "missing.console.connect." + id, row, ct);
        return Results.Json(row);
    }

    private static async Task<IResult> ConsoleConnectRequestItem(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var id = PathId(http, "id");
        var key = "missing.console.connect." + id;
        await using var db = await Database(http).OpenAsync(ct);
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            await DeleteRow(db, key, ct);
            return Results.NoContent();
        }
        var row = await GetRow(db, key, ct);
        if (row is JsonElement value) return Results.Json(value);
        return Results.Json(new { id = AccountSql.Id(id), status = "expired", code = (string?)null, expires_at = (string?)null });
    }

    private static async Task<IResult> ConsoleXboxHandoff(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        await using var db = await Database(http).OpenAsync(ct);
        var id = NewId(http);
        await SetRow(db, "missing.console.xbox." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["status"] = "unverified",
            ["created_at"] = Iso(DateTime.UtcNow),
        }, ct);
        // unverified: Microsoft/Xbox authentication is not performed.
        return Results.Json(new
        {
            handoff_id = AccountSql.Id(id), handoff_url = (string?)null, state = "unavailable",
            unverified = "xbox",
        });
    }

    // ------------------------------------------------------------------ google play

    private static async Task<IResult> GooglePlayValidatePurchase(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var token = Text(json, "purchase_token", 4096) ?? Text(json, "token", 4096);
        var product = Text(json, "product_id", 64) ?? Text(json, "sku", 64);
        if (token is null && product is null)
            return Field("purchase_token", "BASE_TYPE_REQUIRED", "This field is required");
        var id = NewId(http);
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.google.play." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["kind"] = "validate_purchase",
            ["product_id"] = product, ["status"] = "pending", ["provider_verified"] = false,
            ["created_at"] = Iso(DateTime.UtcNow),
        }, ct);
        // unverified: no Google Play Developer API call is made.
        return Results.Json(new
        {
            valid = false, purchase = (object?)null, entitlement = (object?)null,
            verification_id = AccountSql.Id(id), unverified = "google_play",
        });
    }

    private static async Task<IResult> GooglePlayVerifyPurchaseToken(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        if (Text(json, "purchase_token", 4096) is null && Text(json, "token", 4096) is null)
            return Field("purchase_token", "BASE_TYPE_REQUIRED", "This field is required");
        var id = NewId(http);
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.google.play." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["kind"] = "verify_purchase_token",
            ["status"] = "pending", ["provider_verified"] = false, ["created_at"] = Iso(DateTime.UtcNow),
        }, ct);
        // unverified: no Google Play Developer API call is made.
        return Results.Json(new
        {
            valid = false, token_valid = false, verification_id = AccountSql.Id(id), unverified = "google_play",
        });
    }

    private static async Task<IResult> GooglePlayDowngradeSubscription(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        if (Text(json, "subscription_id", 64) is null && Text(json, "sku", 64) is null)
            return Field("subscription_id", "BASE_TYPE_REQUIRED", "This field is required");
        var id = NewId(http);
        await using var db = await Database(http).OpenAsync(ct);
        await SetRow(db, "missing.google.play." + id, new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id), ["user_id"] = AccountSql.Id(userId), ["kind"] = "downgrade_subscription",
            ["status"] = "pending", ["provider_verified"] = false, ["created_at"] = Iso(DateTime.UtcNow),
        }, ct);
        // unverified: no Google Play Developer API call is made.
        return Results.Json(new
        {
            downgraded = false, subscription = (object?)null, verification_id = AccountSql.Id(id), unverified = "google_play",
        });
    }

    // ------------------------------------------------------------------ phone

    private static async Task<IResult> PhoneVerify(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var db = Database(http);
        var config = Config(http);
        // The owning endpoint normally has its auth filter set this item; the hub has already
        // authenticated the caller, so reproduce it for the reused AccountEndpoints helpers.
        http.Items[typeof(SpacebarSessions.Identity)] = new SpacebarSessions.Identity(userId, "", DateTimeOffset.UtcNow, 0, 0);
        var result = await AccountEndpoints.MissingPhoneVerify(json, http, db, config, ct);
        return ShapeSms(result);
    }

    private static async Task<IResult> PhoneReverify(HttpContext http, CancellationToken ct)
    {
        var user = await User(http);
        if (user is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await RequestBody(http, ct);
        if (body is not JsonElement json || json.ValueKind != JsonValueKind.Object) return InvalidBody();
        var db = Database(http);
        var config = Config(http);
        // unverified: the SMS provider is not contacted by this contract; the existing phone
        // helper persists the code row and only sends when a webhook is configured.
        http.Items[typeof(SpacebarSessions.Identity)] = new SpacebarSessions.Identity(userId, "", DateTimeOffset.UtcNow, 0, 0);
        var result = await AccountEndpoints.MissingPhoneReverify(json, http, db, config, ct);
        return ShapeSms(result);
    }

    private static IResult ShapeSms(IResult result) => result is IStatusCodeHttpResult { StatusCode: 204 }
        ? Results.Json(new { sent = true, unverified = "sms" })
        : result;
}

// The phone routes live in the users batch, but their behavior is already implemented by
// AccountEndpoints (EmailPhoneVerification.cs). This partial declaration only exposes thin
// wrappers so MissingClientRoutes can reuse that code without editing the owning file.
public static partial class AccountEndpoints
{
    // Both wrappers guard the body: PostPhone dereferences the JsonElement immediately, so a
    // default/unset element must become the upstream 400 instead of a NullReferenceException.
    private static IResult BadBody() => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new Dictionary<string, object> { ["body"] = new { _errors = new[] { new { code = "BASE_TYPE_INVALID", message = "Expected a JSON object." } } } }
    }, statusCode: 400);

    internal static async Task<IResult> MissingPhoneVerify(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return BadBody();
        try
        {
            if (body.TryGetProperty("phone_token", out _))
                return await PostPhone(body, http, database, config, ct);
            return await VerifyPhone(body, http, database, ct);
        }
        catch (AccountError error) { return error.Result; }
    }

    internal static async Task<IResult> MissingPhoneReverify(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object) return BadBody();
        try { return await PostPhone(body, http, database, config, ct); }
        catch (AccountError error) { return error.Result; }
    }
}
