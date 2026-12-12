// SPDX-License-Identifier: AGPL-3.0-or-later
// Doc parity: https://docs.discord.food/topics/phone-verification
// (pages/topics/phone-verification.mdx, discord-userdoccers master).
//
// RouteHeader blocks on the page and where each is served:
//   POST   /phone-verifications/verify    Accounts/EmailPhoneVerification.cs (VerifyPhone, optional auth)
//   POST   /phone-verifications/resend    Accounts/EmailPhoneVerification.cs (ResendPhoneVerification)
//   POST   /users/@me/phone               Accounts/EmailPhoneVerification.cs (PostPhone)
//   POST   /users/@me/phone/reverify      THIS FILE (ReverifyPhone) -- the one missing route
//   DELETE /users/@me/phone               Accounts/EmailPhoneVerification.cs (DeletePhone)
//
// Two documented shapes the existing controllers do not enforce are fixed here without editing
// them (this slice owns only this file):
//  - /phone-verifications/resend is marked `unauthenticated` but is mapped inside the session-filtered
//    group. Requests WITHOUT an Authorization header are answered here anonymously before the
//    endpoint filter runs; authenticated requests keep using the existing handler.
//  - DELETE /users/@me/phone is marked `mfa` ("MFA may be required"). When the caller's account has
//    MFA enabled, the delete is handled here after the password check and requires the same live
//    mfa_verified ticket (X-Discord-MFA-Authorization or __Secure-recent_mfa) as BackupCodes/
//    GuildClientRemainder. Accounts without MFA pass through to the existing handler unchanged.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

internal static class PhoneVerificationDocGapsEndpoints
{
    private const string ResendPath = "/api/phone-verifications/resend";
    private const string PhonePath = "/api/users/@me/phone";

    internal static void Map(WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var path = http.Request.Path.Value?.TrimEnd('/');
            // Docs: Resend Verification Code is unauthenticated. Only anonymous calls are taken over;
            // a caller that sent a session keeps the existing authenticated behavior.
            if (HttpMethods.IsPost(http.Request.Method) && path == ResendPath &&
                string.IsNullOrWhiteSpace(http.Request.Headers.Authorization.ToString()))
            {
                var anonymous = await ResendAnonymously(http, http.RequestAborted);
                await anonymous.ExecuteAsync(http);
                return;
            }
            // Docs: Remove Phone Number is mfa-gated. Handle the MFA-enabled caller fully so the
            // password error still comes first, exactly like the existing handler's order.
            if (HttpMethods.IsDelete(http.Request.Method) && path == PhonePath)
            {
                var mfa = await DeletePhoneWithMfa(http, http.RequestAborted);
                if (mfa is not null)
                {
                    await mfa.ExecuteAsync(http);
                    return;
                }
            }
            await next(http);
        });

        // POST /users/@me/phone/reverify -- Reverify Phone Number.
        var me = app.MapGroup("/api/users/@me/phone").AddEndpointFilter(InstanceEndpoints.RequireSession);
        me.MapPost("/reverify", ReverifyPhone);
    }

    // ---- POST /users/@me/phone/reverify ---------------------------------------------------------

    // Reverify Phone Number: only valid while the account already has a phone. Sending `phone` (which
    // must match the stored number) texts a code; after /phone-verifications/verify returns a token,
    // the retry carries phone_token + password (and no phone). Fires USER_UPDATE and the optional
    // USER_REQUIRED_ACTION_UPDATE.
    private static async Task<IResult> ReverifyPhone(JsonElement body, HttpContext http, SpacebarDatabase database,
        IConfiguration config, CancellationToken ct)
    {
        try
        {
            var userId = ClientCompatibility.UserId(http);
            var phoneText = Text(body, "phone", 32);
            var token = Text(body, "phone_token", 512);
            var password = Text(body, "password", 256);
            // change_phone_reason is accepted but not persisted: this server has no phone-change audit trail.
            _ = Text(body, "change_phone_reason", 64);

            await using var db = await database.OpenAsync(ct);
            string? current;
            await using (var read = AccountSql.Command(db, "SELECT phone FROM dbo.users WHERE id=@id;", null, ("id", userId)))
                current = await read.ExecuteScalarAsync(ct) as string;
            if (current is null) return Field("phone", "PHONE_NUMBER_INVALID", "Invalid phone number.");

            if (phoneText is not null)
            {
                // The documented precondition: the number must match the one already on the account.
                if (NormalizePhone(phoneText) != current) return Field("phone", "PHONE_NUMBER_INVALID", "Invalid phone number.");
                await SendCode(db, current, userId, config, ct);
                return Results.NoContent();
            }

            if (token is null) return Field("phone_token", "BASE_TYPE_REQUIRED", "This field is required.");
            var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
            var claims = SignedTicket.Read(secret, "phone_verify", token);
            if (claims is null || !claims.TryGetValue("phone", out var verifiedPhone) || verifiedPhone != current ||
                (claims.TryGetValue("uid", out var uid) && uid.Length > 0 && uid != AccountSql.Id(userId)))
                return Field("phone_token", "PHONE_TOKEN_INVALID", "Invalid phone verification token.");

            string? hash;
            await using (var lookup = AccountSql.Command(db, "SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WHERE id=@id;", null, ("id", userId)))
                hash = await lookup.ExecuteScalarAsync(ct) as string;
            if (!string.IsNullOrEmpty(hash))
            {
                if (password is null || !BCrypt.Net.BCrypt.Verify(password, hash))
                    return Field("password", "INVALID_PASSWORD", "Password does not match.");
            }
            else if (password is not null)
            {
                // Docs: "The user's current password; if the account does not have a password, this sets it."
                await using var set = AccountSql.Command(db,
                    "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.hash',@hash) WHERE id=@id AND JSON_VALUE(data,'$.hash') IS NULL;",
                    null, ("hash", BCrypt.Net.BCrypt.HashPassword(password, 12)), ("id", userId));
                await set.ExecuteNonQueryAsync(ct);
            }

            await using (var consume = AccountSql.Command(db, "DELETE FROM dbo.phone_verifications WHERE phone=@phone AND user_id=@id;", null,
                ("phone", current), ("id", userId)))
                await consume.ExecuteNonQueryAsync(ct);

            await EmitUserUpdate(db, http, userId, ct);
            await EmitRequiredAction(db, config, http, userId, ct);
            return Results.NoContent();
        }
        catch (DocFieldError e)
        {
            return e.Result;
        }
    }

    // ---- anonymous POST /phone-verifications/resend ---------------------------------------------

    private static async Task<IResult> ResendAnonymously(HttpContext http, CancellationToken ct)
    {
        try
        {
            JsonElement body;
            if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
                body = JsonSerializer.SerializeToElement(new { });
            else
            {
                try { body = await http.Request.ReadFromJsonAsync<JsonElement>(ct); }
                catch (JsonException) { return Field("body", "BASE_TYPE_INVALID", "Expected a JSON object."); }
            }
            var phone = NormalizePhone(Text(body, "phone", 32));
            await using var db = await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(ct);
            await SendCode(db, phone, null, http.RequestServices.GetRequiredService<IConfiguration>(), ct);
            return Results.NoContent();
        }
        catch (DocFieldError e)
        {
            return e.Result;
        }
    }

    // ---- mfa-gated DELETE /users/@me/phone -------------------------------------------------------

    // Returns null to let the existing handler run (no session, or MFA not enabled on the account).
    private static async Task<IResult?> DeletePhoneWithMfa(HttpContext http, CancellationToken ct)
    {
        var caller = await http.RequestServices.GetRequiredService<SpacebarSessions>()
            .FindUserAsync(http.Request.Headers.Authorization.ToString(), ct);
        if (caller is null) return null;
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(ct);
        bool mfa;
        await using (var check = AccountSql.Command(db, "SELECT mfa_enabled FROM dbo.users WHERE id=@id;", null, ("id", caller.Value)))
            mfa = await check.ExecuteScalarAsync(ct) is true;
        if (!mfa) return null;

        try
        {
            JsonElement body;
            if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
                body = JsonSerializer.SerializeToElement(new { });
            else
            {
                try { body = await http.Request.ReadFromJsonAsync<JsonElement>(ct); }
                catch (JsonException) { return Field("body", "BASE_TYPE_INVALID", "Expected a JSON object."); }
            }
            var password = Text(body, "password", 256);
            // change_phone_reason is accepted but not persisted (no phone-change audit trail here).
            _ = Text(body, "change_phone_reason", 64);

            string? hash;
            await using (var lookup = AccountSql.Command(db, "SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WHERE id=@id;", null, ("id", caller.Value)))
                hash = await lookup.ExecuteScalarAsync(ct) as string;
            if (!string.IsNullOrEmpty(hash) && !BCrypt.Net.BCrypt.Verify(password ?? "", hash))
                return Field("password", "INVALID_PASSWORD", "Password does not match.");
            if (!await HasRecentMfa(db, http, caller.Value, ct))
                return Results.Json(new { code = 60003, message = "Two factor is required for this operation" }, statusCode: 401);

            await using (var clear = AccountSql.Command(db, "UPDATE dbo.users SET phone=NULL, flags=flags & ~CONVERT(bigint,16) WHERE id=@id;", null, ("id", caller.Value)))
                await clear.ExecuteNonQueryAsync(ct);
            await EmitUserUpdate(db, http, caller.Value, ct);
            await EmitRequiredAction(db, http.RequestServices.GetRequiredService<IConfiguration>(), http, caller.Value, ct);
            return Results.NoContent();
        }
        catch (DocFieldError e)
        {
            return e.Result;
        }
    }

    // ---- shared helpers -------------------------------------------------------------------------

    // Same normalization as EmailPhoneVerification.NormalizePhone: strip separators, require E.164.
    private static string NormalizePhone(string? raw)
    {
        var normalized = string.Concat((raw ?? "").Where(c => !char.IsWhiteSpace(c) && c is not ('(' or ')' or '.' or '-')));
        if (normalized.Length is < 8 or > 16 || normalized[0] != '+' || normalized[1] == '0' || !normalized.Skip(1).All(char.IsAsciiDigit))
            throw new DocFieldError(Field("phone", "PHONE_NUMBER_INVALID", "Invalid phone number"));
        return normalized;
    }

    // Stores the same SHA-256("phone\u0001<number>\u0001<code>") digest that /phone-verifications/verify
    // checks, keyed by number like the existing add-phone flow.
    private static async Task SendCode(SqlConnection db, string phone, long? userId, IConfiguration config, CancellationToken ct)
    {
        var webhook = config["Spacebar:Sms:WebhookUrl"];
        // No telco integration: with a webhook configured a random code is delivered; without one the
        // fixed local code 000000 stands in (same spirit as AuthHardening's DevMode echo), so the
        // documented send -> verify round trip stays testable locally.
        var code = string.IsNullOrWhiteSpace(webhook) ? "000000" : RandomNumberGenerator.GetString("0123456789", 6);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("phone\u0001" + phone + "\u0001" + code));
        var expires = DateTime.UtcNow.AddMinutes(10);
        await using (var upsert = AccountSql.Command(db, """
            MERGE dbo.phone_verifications AS target USING (SELECT @phone AS phone) AS source ON target.phone = source.phone
            WHEN MATCHED THEN UPDATE SET code_hash=@hash, created_at=SYSUTCDATETIME(), expires_at=@expires, attempts=0, user_id=@user
            WHEN NOT MATCHED THEN INSERT (phone, user_id, code_hash, expires_at) VALUES (@phone, @user, @hash, @expires);
            """, null, ("phone", phone), ("hash", hash), ("expires", expires), ("user", userId)))
            await upsert.ExecuteNonQueryAsync(ct);
        if (!string.IsNullOrWhiteSpace(webhook)) await DeliverSms(webhook, phone, code, ct);
    }

    private static async Task DeliverSms(string webhook, string phone, string code, CancellationToken ct)
    {
        using var client = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var response = await client.PostAsJsonAsync(webhook, new { phone, code }, linked.Token);
            if (!response.IsSuccessStatusCode) throw Unavailable();
        }
        catch (HttpRequestException) { throw Unavailable(); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unavailable(); }
    }

    private static DocFieldError Unavailable() =>
        new(Results.Json(new { code = 0, message = "SMS delivery is unavailable on this server." }, statusCode: 503));

    // mfa.ts hasRecentMfa: X-Discord-MFA-Authorization, else the __Secure-recent_mfa cookie, must be a
    // live mfa_verified ticket whose uid is the caller.
    private static async Task<bool> HasRecentMfa(SqlConnection db, HttpContext http, long userId, CancellationToken ct)
    {
        var token = http.Request.Headers["X-Discord-MFA-Authorization"].ToString();
        if (token.Length == 0 && http.Request.Headers.Cookie.ToString() is { Length: > 0 } cookie)
            foreach (var part in cookie.Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (part.StartsWith("__Secure-recent_mfa=", StringComparison.Ordinal))
                    token = part["__Secure-recent_mfa=".Length..];
        if (token.Length == 0) return false;
        var secret = await SignedTicket.Secret(db, null, "security_accountTicketKey", ct);
        var claims = SignedTicket.Read(secret, "mfa_verified", token);
        return claims is not null && claims.TryGetValue("uid", out var uid) && uid == AccountSql.Id(userId);
    }

    // mfa.ts emitUserUpdate: the private user projection plus authenticator types.
    private static async Task EmitUserUpdate(SqlConnection db, HttpContext http, long userId, CancellationToken ct)
    {
        var row = await AccountEndpoints.GatewayUser(db, userId, true, null, ct);
        row["authenticator_types"] = await AuthenticatorTypes(db, userId, ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(userId, "USER_UPDATE", row);
    }

    // RequiredAction.ts emitRequiredAction: the server only models the email action today, so the
    // phone action this endpoint just satisfied is cleared by re-emitting the remaining action.
    private static async Task EmitRequiredAction(SqlConnection db, IConfiguration config, HttpContext http, long userId, CancellationToken ct)
    {
        bool bot, verified;
        await using (var cmd = AccountSql.Command(db, "SELECT bot,verified FROM dbo.users WHERE id=@id;", null, ("id", userId)))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return;
            bot = reader.GetBoolean(0);
            verified = reader.GetBoolean(1);
        }
        var requireVerification = config.GetValue<bool?>("Spacebar:login:requireVerification")
            ?? await ConfigBool(db, "login_requireVerification", ct) ?? false;
        var action = requireVerification && !bot && !verified ? "REQUIRE_VERIFIED_EMAIL" : null;
        GatewayEventProducers.UserRequiredActionUpdate(http.RequestServices.GetRequiredService<SpacebarEvents>(), userId, action);
    }

    private static async Task<bool?> ConfigBool(SqlConnection db, string key, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT [value] FROM dbo.config WHERE [key]=@key;", null, ("key", key));
        if (await cmd.ExecuteScalarAsync(ct) is not string raw) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }
        catch (JsonException) { return null; }
    }

    // Same projection as AccountEndpoints.AuthenticatorTypes (private there): 1 = key, 2 = TOTP, 3 = SMS.
    private static async Task<List<int>> AuthenticatorTypes(SqlConnection db, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, """
            SELECT (SELECT COUNT(*) FROM dbo.security_keys WHERE user_id=@id) AS keys,
              CASE WHEN u.mfa_enabled=1 AND u.totp_secret IS NOT NULL THEN 1 ELSE 0 END AS totp,
              CASE WHEN u.mfa_enabled=1 AND u.totp_secret IS NOT NULL AND u.phone IS NOT NULL
                AND (CONVERT(bigint,u.flags) & 16) = 16 THEN 1 ELSE 0 END AS sms
            FROM dbo.users u WHERE u.id=@id;
            """, null, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return [];
        var types = new List<int>();
        if (reader.GetInt32(0) > 0) types.Add(1);
        if (reader.GetInt32(1) == 1) types.Add(2);
        if (reader.GetInt32(2) == 1) types.Add(3);
        return types;
    }

    // Same field-error shape as AccountEndpoints.Fields.
    private static IResult Field(string name, string code, string message) => Results.Json(new
    {
        code = 50035,
        message = "Invalid Form Body",
        errors = new Dictionary<string, object> { [name] = new { _errors = new[] { new { code, message } } } }
    }, statusCode: 400);

    private static string? Text(JsonElement body, string key, int max)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new DocFieldError(Field("body", "BASE_TYPE_INVALID", "Expected a JSON object."));
        if (!body.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not string text || text.Length > max)
            throw new DocFieldError(Field(key, "BASE_TYPE_INVALID", $"Expected a string of at most {max} characters."));
        return text;
    }

    private sealed class DocFieldError(IResult result) : Exception
    {
        internal IResult Result { get; } = result;
    }
}
