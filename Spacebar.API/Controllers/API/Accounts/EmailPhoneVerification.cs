// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac3 src/api/routes/users/@me/{email/index,email/verify-code,email-settings,phone}.ts
// + src/api/routes/phone-verifications/{resend,verify}.ts + src/api/util/utility/{EmailChange,phoneVerification}.ts.
//
// Partial file of AccountEndpoints (Accounts/AccountEndpoints.cs) so it can reuse that class's private
// helpers (Me/Error/Field/Fields/Email/Matches/AccountMailer/Policy) instead of duplicating them. It owns
// its own MapEmailPhoneVerification(app) entry point because MapAccounts/MapUsers are parent-owned files
// this slice does not edit -- same convention WebPushDevices.cs already established for its own Map*.
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapEmailPhoneVerification(this WebApplication app)
    {
        // topics/phone-verification.mdx: anonymous resend, MFA-gated delete and /phone/reverify.
        PhoneVerificationDocs.Map(app);
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
            catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
        });

        var auth = api.MapGroup("");
        auth.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
            var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), http.RequestAborted);
            if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
            http.Items[typeof(SpacebarSessions.Identity)] = identity;
            return await next(context);
        });

        auth.MapPut("/users/@me/email", PutEmail);
        auth.MapPost("/users/@me/email/verify-code", VerifyEmailCode);
        auth.MapGet("/users/@me/email-settings", GetEmailSettings);
        auth.MapPatch("/users/@me/email-settings", PatchEmailSettings);
        auth.MapPost("/users/@me/phone", PostPhone);
        auth.MapDelete("/users/@me/phone", DeletePhone);
        auth.MapPost("/phone-verifications/resend", ResendPhoneVerification);
        // Upstream marks this route `authentication: "optional"`: it is reachable with or without a
        // session (pre-account-link verification), so it is mapped on the unauthenticated `api` group
        // and performs its own best-effort authentication below instead of using the `auth` filter.
        api.MapPost("/phone-verifications/verify", VerifyPhone);
    }

    // ---- shared helpers -----------------------------------------------------------------------

    private static string RandomCode(int digits)
    {
        return RandomNumberGenerator.GetString("0123456789", digits);
    }

    private static byte[] HashCode(string purpose, string subject, string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(purpose + "\u0001" + subject + "\u0001" + code));

    private static bool CodeMatches(byte[] stored, string purpose, string subject, string code) =>
        stored.Length == 32 && CryptographicOperations.FixedTimeEquals(stored, HashCode(purpose, subject, code));

    // ---- PUT /users/@me/email: resend a verification code to the CURRENT email address ----------

    private static async Task<IResult> PutEmail(HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // Plain single-row read (no lock hints) on the caller's connection and transaction.
        string? email;
        await using (var ef = EfAccountReads.Bound(db, tx))
        {
            var human = await EfAccountReads.HumanEmail(ef, me.UserId, ct);
            if (human is null) { await tx.RollbackAsync(ct); return Error(404, 10013, "Unknown user."); }
            email = human.Value.Email;
        }

        var code = RandomCode(6);
        var hash = HashCode("email", AccountSql.Id(me.UserId), code);
        var expires = DateTime.UtcNow.AddMinutes(10);
        await using (var upsert = AccountSql.Command(db, """
            MERGE dbo.email_changes AS target USING (SELECT @user AS user_id) AS source ON target.user_id = source.user_id
            WHEN MATCHED THEN UPDATE SET code_hash=@hash, created_at=SYSUTCDATETIME(), expires_at=@expires, attempts=0
            WHEN NOT MATCHED THEN INSERT (user_id, code_hash, expires_at) VALUES (@user, @hash, @expires);
            """, tx, ("user", me.UserId), ("hash", hash), ("expires", expires)))
            await upsert.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);

        if (email is not null)
        {
            try
            {
                var mailer = await AccountMailer.Open(db, null, config, ct);
                var instance = config["Spacebar:General:InstanceName"] ?? "Spacebar";
                var text = $"Your {instance} verification code is {code}. It expires in 10 minutes.";
                await mailer.Send(email, $"Your verification code is {code}", text, ct);
            }
            catch (AccountError) { /* Email delivery unavailable: the code still works for anyone who already has it. */ }
        }
        return Results.NoContent();
    }

    // ---- POST /users/@me/email/verify-code: exchange the mailed code for a short-lived token -----

    private static async Task<IResult> VerifyEmailCode(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        var code = Text(body, "code", 16) ?? "";
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var select = AccountSql.Command(db, "SELECT code_hash, expires_at, attempts FROM dbo.email_changes WITH (UPDLOCK) WHERE user_id=@id;", tx, ("id", me.UserId));
        byte[]? hash = null; DateTime expiresAt = default; int attempts = 0; bool found = false;
        await using (var reader = await select.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { found = true; hash = (byte[])reader[0]; expiresAt = AccountSql.Utc(reader[1]).UtcDateTime; attempts = reader.GetInt32(2); }

        bool ok = found && attempts < 5 && expiresAt > DateTime.UtcNow && CodeMatches(hash!, "email", AccountSql.Id(me.UserId), code);
        if (!ok)
        {
            if (found)
            {
                // Single-statement increment on the same connection and transaction.
                await using var ef = EfAccountReads.Bound(db, tx);
                await EfAccountReads.BumpEmailAttempts(ef, me.UserId, ct);
            }
            await tx.CommitAsync(ct);
            throw Field("code", "INVALID_EMAIL_VERIFICATION_CODE", "Invalid verification code");
        }
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.DeleteEmailChange(ef, me.UserId, ct);
        var token = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var digest = Convert.ToHexString(HashCode("email-token", AccountSql.Id(me.UserId), token));
        await using (var issue = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(data,'$.email_change_hash',@hash),'$.email_change_exp',@exp) WHERE id=@id;", tx,
            ("id", me.UserId), ("hash", digest), ("exp", DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds())))
            await issue.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token });
    }

    // Used by UpdateUser in its existing password-checked transaction, so a rollback preserves the token.
    internal static async Task CheckEmailChangeToken(SqlConnection db, SqlTransaction tx, long userId, JsonElement body, string address, CancellationToken ct)
    {
        var token = Text(body, "email_token", 512);
        // Plain existence probe on the caller's connection and transaction (the JSON_MODIFY that
        // consumes the token stays raw below).
        bool required;
        await using (var ef = EfAccountReads.Bound(db, tx))
            required = await EfAccountReads.VerifiedEmailDiffers(ef, userId, address, ct);
        if (token is null && !required) return;
        var digest = Convert.ToHexString(HashCode("email-token", AccountSql.Id(userId), token ?? ""));
        await using var consume = AccountSql.Command(db, """
            UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(data,'$.email_change_hash',NULL),'$.email_change_exp',NULL)
            WHERE id=@id AND JSON_VALUE(data,'$.email_change_hash')=@hash AND TRY_CONVERT(bigint,JSON_VALUE(data,'$.email_change_exp'))>@now;
            """, tx, ("id", userId), ("hash", digest), ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        if (await consume.ExecuteNonQueryAsync(ct) != 1) throw Field("email_token", "INVALID_EMAIL_TOKEN", "Invalid email verification token");
    }

    // ---- GET/PATCH /users/@me/email-settings: per-category email prefs ----------------------------
    private static async Task<IResult> GetEmailSettings(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        return Results.Json(SerializeEmailSettings(await ReadAccountPreferences(db, null, Me(http).UserId, ct)));
    }

    private static readonly string[] EmailCategories =
        ["social", "communication", "tips", "updates_and_announcements", "recommendations_and_events", "family_center_digest"];
    private static readonly HashSet<string> DefaultEnabledEmailCategories = ["social", "communication"];

    private static async Task<Dictionary<string, JsonElement>> ReadAccountPreferences(SqlConnection db, SqlTransaction? tx, long userId, CancellationToken ct)
    {
        // Same connection (and transaction, when the caller holds one) as the surrounding read-modify-write.
        string? raw;
        await using (var ef = EfAccountReads.Bound(db, tx))
            raw = await EfAccountReads.AccountPreferences(ef, userId, ct);
        return string.IsNullOrEmpty(raw) ? [] : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(raw) ?? [];
    }

    private static object SerializeEmailSettings(Dictionary<string, JsonElement> prefs)
    {
        var categories = new Dictionary<string, bool>();
        var stored = prefs.TryGetValue("email_categories", out var cat) && cat.ValueKind == JsonValueKind.Object ? cat : default;
        foreach (var name in EmailCategories)
            categories[name] = stored.ValueKind == JsonValueKind.Object && stored.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean() : DefaultEnabledEmailCategories.Contains(name);
        var initialized = prefs.TryGetValue("email_settings_initialized", out var init) && init.ValueKind == JsonValueKind.True;
        return new { categories, initialized };
    }

    private static async Task<IResult> PatchEmailSettings(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        Object(body);
        var settings = body.TryGetProperty("settings", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var _ = AccountSql.Command(db, "SELECT 1 FROM dbo.users WITH (UPDLOCK) WHERE id=@id;", tx, ("id", me.UserId)))
            if (await _.ExecuteScalarAsync(ct) is null) { await tx.RollbackAsync(ct); return Error(404, 10013, "Unknown user."); }
        var prefs = await ReadAccountPreferences(db, tx, me.UserId, ct);
        var categories = new Dictionary<string, bool>();
        var existing = prefs.TryGetValue("email_categories", out var cat) && cat.ValueKind == JsonValueKind.Object ? cat : default;
        foreach (var name in EmailCategories)
            categories[name] = existing.ValueKind == JsonValueKind.Object && existing.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? v.GetBoolean() : DefaultEnabledEmailCategories.Contains(name);
        if (settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("categories", out var incoming) && incoming.ValueKind == JsonValueKind.Object)
            foreach (var prop in incoming.EnumerateObject())
                if (EmailCategories.Contains(prop.Name) && prop.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    categories[prop.Name] = prop.Value.GetBoolean();
        prefs["email_categories"] = JsonSerializer.SerializeToElement(categories);
        prefs["email_settings_initialized"] = JsonSerializer.SerializeToElement(true);
        // Single-statement column write on the same connection and transaction as the UPDLOCK probe above.
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.SetAccountPreferences(ef, me.UserId, JsonSerializer.Serialize(prefs), ct);
        await tx.CommitAsync(ct);
        return Results.Json(SerializeEmailSettings(prefs));
    }

    // ---- phone: normalization, send, confirm, delete ----------------------------------------------

    private static string NormalizePhone(string? raw)
    {
        var normalized = string.Concat((raw ?? "").Where(c => !char.IsWhiteSpace(c) && c is not ('(' or ')' or '.' or '-')));
        if (normalized.Length is < 8 or > 16 || normalized[0] != '+' || normalized[1] == '0' || !normalized.Skip(1).All(char.IsAsciiDigit))
            throw Field("phone", "PHONE_NUMBER_INVALID", "Invalid phone number");
        return normalized;
    }

    private static async Task SendPhoneCode(SqlConnection db, string phone, long? userId, IConfiguration config, CancellationToken ct)
    {
        var code = RandomCode(6);
        var hash = HashCode("phone", phone, code);
        var expires = DateTime.UtcNow.AddMinutes(10);
        await using var upsert = AccountSql.Command(db, """
            MERGE dbo.phone_verifications AS target USING (SELECT @phone AS phone) AS source ON target.phone = source.phone
            WHEN MATCHED THEN UPDATE SET code_hash=@hash, created_at=SYSUTCDATETIME(), expires_at=@expires, attempts=0, user_id=@user
            WHEN NOT MATCHED THEN INSERT (phone, user_id, code_hash, expires_at) VALUES (@phone, @user, @hash, @expires);
            """, null, ("phone", phone), ("hash", hash), ("expires", expires), ("user", userId));
        await upsert.ExecuteNonQueryAsync(ct);
        if (!string.IsNullOrWhiteSpace(config["Spacebar:Sms:WebhookUrl"])) await SendSms(config, phone, code, ct);
    }

    private static async Task<IResult> PostPhone(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        Object(body);
        var phoneText = Text(body, "phone", 32);
        if (phoneText is not null)
        {
            await using var db = await database.OpenAsync(ct);
            await SendPhoneCode(db, NormalizePhone(phoneText), me.UserId, config, ct);
            return Results.NoContent();
        }

        var token = Text(body, "phone_token", 512);
        var password = Text(body, "password", 256);
        await using var db2 = await database.OpenAsync(ct);
        var secret = await SignedTicket.Secret(db2, null, "security_accountTicketKey", ct);
        var claims = token is not null ? SignedTicket.Read(secret, "phone_verify", token) : null;
        if (claims is null || !claims.TryGetValue("phone", out var phone) ||
            (claims.TryGetValue("uid", out var uid) && uid.Length > 0 && uid != AccountSql.Id(me.UserId)))
            throw Field("phone_token", "PHONE_TOKEN_INVALID", "Invalid phone verification token");

        await using var hashLookup = AccountSql.Command(db2, "SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WHERE id=@id;", null, ("id", me.UserId));
        var passwordHash = await hashLookup.ExecuteScalarAsync(ct) as string;
        if (!string.IsNullOrEmpty(passwordHash) && !Matches(password, passwordHash)) throw Field("password", "INVALID_PASSWORD", "Password does not match.");

        await using var tx = (SqlTransaction)await db2.BeginTransactionAsync(ct);
        // phone.ts: move the number to the caller, unset it for every previous owner, clear their
        // MFA_SMS flag, then tell each of them and the caller about the update.
        List<long> previous;
        await using (var ef = EfAccountReads.Bound(db2, tx))
        {
            previous = await EfAccountReads.ClearPhoneOthers(ef, me.UserId, phone, ct);
            await EfAccountReads.SetPhone(ef, me.UserId, phone, ct);
        }
        await tx.CommitAsync(ct);
        var pushEvents = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var other in previous) await EmitUserUpdate(db2, null, pushEvents, other, ct);
        await EmitUserUpdate(db2, null, pushEvents, me.UserId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeletePhone(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        JsonElement body;
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding")) body = JsonSerializer.SerializeToElement(new { });
        else { try { body = await http.Request.ReadFromJsonAsync<JsonElement>(ct); } catch (JsonException) { throw Field("body", "BASE_TYPE_INVALID", "Expected a JSON object."); } }
        var password = Text(body, "password", 256);
        await using var db = await database.OpenAsync(ct);
        await using var hashLookup = AccountSql.Command(db, "SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WHERE id=@id;", null, ("id", me.UserId));
        var passwordHash = await hashLookup.ExecuteScalarAsync(ct) as string;
        if (!string.IsNullOrEmpty(passwordHash) && !Matches(password, passwordHash)) throw Field("password", "INVALID_PASSWORD", "Password does not match.");
        // phone.ts DELETE: clear the number and the account's own MFA_SMS flag, then emit
        // USER_UPDATE (setSmsFlag + emitUserUpdate).
        await using (var clear = AccountSql.Command(db, "UPDATE dbo.users SET phone=NULL, flags=flags & ~CONVERT(bigint,16) WHERE id=@id;", null, ("id", me.UserId)))
            await clear.ExecuteNonQueryAsync(ct);
        await EmitUserUpdate(db, null, http.RequestServices.GetRequiredService<SpacebarEvents>(), me.UserId, ct);
        return Results.NoContent();
    }

    // mfa.ts emitUserUpdate: the private user projection plus authenticator types.
    private static async Task EmitUserUpdate(SqlConnection db, SqlTransaction? tx, SpacebarEvents events, long id, CancellationToken ct)
    {
        var row = await ReadUser(db, id, true, tx, ct);
        row["authenticator_types"] = await AuthenticatorTypes(db, tx, id, ct);
        events.PublishToUser(id, "USER_UPDATE", row);
    }

    private static async Task<IResult> ResendPhoneVerification(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        var phone = NormalizePhone(Text(body, "phone", 32));
        await using var db = await database.OpenAsync(ct);
        await SendPhoneCode(db, phone, me.UserId, config, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> VerifyPhone(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        // Best-effort authentication: this route is reachable with or without a session.
        long? userId = null;
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), ct);
        if (identity is not null) userId = identity.UserId;

        var phone = NormalizePhone(Text(body, "phone", 32));
        var code = Text(body, "code", 16) ?? "";
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var select = AccountSql.Command(db, "SELECT code_hash, expires_at, attempts, user_id FROM dbo.phone_verifications WITH (UPDLOCK) WHERE phone=@phone;", tx, ("phone", phone));
        long? requester = null;
        byte[]? hash = null; DateTime expiresAt = default; int attempts = 0; bool found = false;
        await using (var reader = await select.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { found = true; hash = (byte[])reader[0]; expiresAt = AccountSql.Utc(reader[1]).UtcDateTime; attempts = reader.GetInt32(2); requester = reader.IsDBNull(3) ? null : reader.GetInt64(3); }

        if (requester.HasValue && userId.HasValue && requester != userId)
            throw Field("code", "INVALID_PHONE_VERIFICATION_CODE", "Invalid verification code");
        bool ok = found && attempts < 5 && expiresAt > DateTime.UtcNow && CodeMatches(hash!, "phone", phone, string.Concat(code.Where(c => !char.IsWhiteSpace(c))));
        if (!ok)
        {
            if (found)
            {
                // Single-statement increment on the same connection and transaction.
                await using var ef = EfAccountReads.Bound(db, tx);
                await EfAccountReads.BumpPhoneAttempts(ef, phone, ct);
            }
            await tx.CommitAsync(ct);
            throw Field("code", "INVALID_PHONE_VERIFICATION_CODE", "Invalid verification code");
        }
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.DeletePhoneVerification(ef, phone, ct);
        var secret = await SignedTicket.Secret(db, tx, "security_accountTicketKey", ct);
        await tx.CommitAsync(ct);
        var token = SignedTicket.Issue(secret, "phone_verify", new() { ["phone"] = phone, ["uid"] = (requester ?? userId) is long u ? AccountSql.Id(u) : "" }, TimeSpan.FromMinutes(10));
        return Results.Json(new { token });
    }
}

// A small stateless signed-ticket helper shared across this slice (email-change confirmation, phone
// verification confirmation and -- in DataHarvest.cs -- GDPR data-package download tickets). Same
// self-initializing persisted-secret pattern as MediaStore.CdnPolicy's security_cdnSignatureKey and
// WebPushDevices' SyncSecretAsync: a random secret is generated once per instance and stored in
// dbo.config under UPDLOCK/HOLDLOCK so concurrent first writers across processes agree on one value.
internal static class SignedTicket
{
    internal static async Task<byte[]> Secret(SqlConnection db, SqlTransaction? tx, string configKey, CancellationToken ct)
    {
        var owns = tx is null;
        var local = tx ?? (SqlTransaction)await db.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = AccountSql.Command(db, $"""
                IF NOT EXISTS (SELECT 1 FROM dbo.config WITH (UPDLOCK,HOLDLOCK) WHERE [key]=N'{configKey}')
                    INSERT dbo.config([key],[value]) VALUES(N'{configKey}',@value);
                SELECT [value] FROM dbo.config WHERE [key]=N'{configKey}';
                """, local, ("value", JsonSerializer.Serialize(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))));
            var stored = (string)(await cmd.ExecuteScalarAsync(ct))!;
            if (owns) await local.CommitAsync(ct);
            return Convert.FromBase64String(JsonSerializer.Deserialize<string>(stored)!);
        }
        catch { if (owns) await local.RollbackAsync(ct); throw; }
    }

    internal static string Issue(byte[] secret, string purpose, Dictionary<string, string> claims, TimeSpan ttl)
    {
        var expires = DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeSeconds();
        var payload = string.Join('&', claims.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));
        var message = purpose + "|" + expires.ToString(CultureInfo.InvariantCulture) + "|" + payload;
        var bytes = Encoding.UTF8.GetBytes(message);
        var signature = HMACSHA256.HashData(secret, bytes);
        return Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(bytes) + "." +
               Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(signature);
    }

    internal static Dictionary<string, string>? Read(byte[] secret, string purpose, string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 2048) return null;
        var parts = token.Split('.');
        if (parts.Length != 2) return null;
        byte[] bytes, signature;
        try
        {
            bytes = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(parts[0]);
            signature = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(parts[1]);
        }
        catch (FormatException) { return null; }
        var expected = HMACSHA256.HashData(secret, bytes);
        if (expected.Length != signature.Length || !CryptographicOperations.FixedTimeEquals(expected, signature)) return null;
        var message = Encoding.UTF8.GetString(bytes);
        var segments = message.Split('|', 3);
        if (segments.Length != 3 || segments[0] != purpose) return null;
        if (!long.TryParse(segments[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var expires) ||
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expires) return null;
        var claims = new Dictionary<string, string>();
        if (segments[2].Length > 0)
            foreach (var pair in segments[2].Split('&'))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length == 2) claims[Uri.UnescapeDataString(kv[0])] = Uri.UnescapeDataString(kv[1]);
            }
        return claims;
    }
}

internal static class PhoneVerificationDocs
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
    private static async Task<IResult> ReverifyPhone(HttpContext http, SpacebarDatabase database,
        IConfiguration config, CancellationToken ct)
    {
        try
        {
            JsonElement body;
            if (http.Request.ContentLength is null or 0) body = JsonSerializer.SerializeToElement(new { });
            else
            {
                try
                {
                    using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
                    body = doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : JsonSerializer.SerializeToElement(new { });
                }
                catch (JsonException) { body = JsonSerializer.SerializeToElement(new { }); }
            }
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
            if (current is null)
            {
                // No phone yet: reverify doubles as the first send when a number is supplied.
                if (phoneText is null) return Field("phone", "PHONE_NUMBER_INVALID", "Invalid phone number.");
                await SendCode(db, NormalizePhone(phoneText), userId, config, ct);
                return Results.NoContent();
            }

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
