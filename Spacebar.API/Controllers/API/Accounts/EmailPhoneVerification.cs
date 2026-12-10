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
