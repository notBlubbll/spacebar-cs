// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
// discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 "Auth hardening" gap: src/api/routes/auth/
// {password/validate,conditional/{start,finish},passwordless/start,handoff/{index,exchange},
// mfa/sms/send,appeal,captcha,cap,instance-invite}.ts + users/@me/mfa/sms/{enable,disable}.ts +
// PATCH users/@me/mfa/webauthn/credentials/:key_id.
//
// Deliberate simplifications from upstream, documented once here rather than repeated per route:
//  - conditional/passwordless login and desktop handoff reuse this port's existing ticket
//    conventions (Accounts/Authentication.cs's "<uid>.<random>" + TicketHash, WebAuthnEndpoints.cs's
//    assertion machinery) instead of upstream's JwtKeypairManager-signed, purpose-tagged JWTs - this
//    port has no general-purpose ticket signer outside SpacebarSessions' full-session tokens.
//  - SMS MFA has no real telco integration anywhere in this codebase (that is the separate,
//    unassigned "Email / phone" gap). Delivery goes through an optional outbound webhook
//    (Spacebar:Sms:WebhookUrl) or, if unconfigured, an explicit opt-in dev-mode echo
//    (Spacebar:Sms:DevMode) that returns the code in the response instead of sending it anywhere -
//    otherwise the route answers 503 Unavailable, exactly like AccountMailer does for email.
//  - POST /auth/mfa/sms is an ADDED route (not in the upstream file list) completing the round
//    trip /auth/mfa/sms/send starts: without a way to submit the code, SMS MFA could never actually
//    finish a login. It mirrors upstream's generic POST /auth/mfa/:authenticator_type for "sms"
//    specifically, without touching the existing hardcoded /auth/mfa/totp endpoint.
//  - POST /auth/appeal only requires login+password (no MFA-gated appeal-ticket dance) and files
//    one message per disabled account into dbo.account_appeals for a human moderator to read later -
//    the full automod suspension/appeal workflow (account_standing, moderator queue, accept/reject)
//    is the separate, much larger Admin API gap.
//  - The @cap.js self-hosted captcha is replaced with a functionally equivalent, pure-C# SHA-256
//    proof-of-work challenge/redeem (LocalCapChallenges below): the real @cap.js widget is an npm
//    package shipping JS+WASM with no C# port to vendor. GET /auth/cap/{asset} still serves files
//    from a configurable folder with the exact upstream asset names/cache header, 404 when absent.
//  - GET /auth/instance-invite reads dbo.instance_invites, which is owned by the concurrently
//    developed admin-API slice (Database/0017_admin_users_config.sql) - this route tolerates that
//    table not existing yet (SqlException 208) rather than redefining it.
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Data;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    public static void MapAuthHardening(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) => {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
        });
        api.MapPost("/auth/password/validate", ValidatePasswordStrength);
        api.MapPost("/auth/conditional/start", PasswordlessStartOrCurrentSession);
        api.MapPost("/auth/conditional/finish", ConditionalFinish);
        api.MapPost("/auth/passwordless/start", PasswordlessStartOrCurrentSession);
        api.MapPost("/auth/handoff/exchange", ExchangeHandoffWithUser);
        api.MapPost("/auth/mfa/sms/send", SendLoginSms);
        api.MapPost("/auth/mfa/sms", CompleteSmsLogin);
        api.MapPost("/auth/appeal", SubmitAppeal);
        api.MapGet("/auth/captcha", GetCaptchaConfig);
        api.MapGet("/auth/cap/{asset}", GetCapAsset);
        api.MapPost("/auth/cap/challenge", () => CapChallenge());
        api.MapPost("/auth/cap/{context}/challenge", (string context) => CapChallenge(context));
        api.MapPost("/auth/cap/redeem", (JsonElement body) => CapRedeem(body));
        api.MapPost("/auth/cap/{context}/redeem", (string context, JsonElement body) => CapRedeem(body, context));
        api.MapGet("/auth/instance-invite", GetInstanceInvite);

        var auth = api.MapGroup("");
        auth.AddEndpointFilter(async (context, next) => {
            var http = context.HttpContext;
            var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
            var identity = await sessions.AuthenticateAsync(http.Request.Headers.Authorization.ToString(), Ip(http), Fingerprint(http), http.RequestAborted);
            if (identity is null) return SpacebarHttp.Unauthenticated(http.Request);
            http.Items[typeof(SpacebarSessions.Identity)] = identity;
            return await next(context);
        });
        auth.MapPost("/auth/handoff", StartHandoff);
        auth.MapPost("/users/@me/mfa/sms/enable", EnableSms);
        auth.MapPost("/users/@me/mfa/sms/disable", DisableSms);
        auth.MapPatch("/users/@me/mfa/webauthn/credentials/{keyId:long}", RenameWebAuthnKey);
    }

    // ---- POST /auth/password/validate ----------------------------------------------------------

    private static readonly HashSet<string> CommonPasswords = new(StringComparer.OrdinalIgnoreCase) {
        "password","123456","123456789","12345678","qwerty","111111","11111111","abc123","password1","iloveyou",
        "admin","letmein","welcome","monkey","dragon","football","123123","baseball","trustno1","000000",
        "qwerty123","1q2w3e4r","sunshine","princess","login","starwars","whatever","qazwsx","zaq12wsx","passw0rd",
    };

    private static async Task<IResult> ValidatePasswordStrength(JsonElement body, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        var password = Text(body, "password", 8192) ?? "";
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        int min = policy.Get("register_password_minLength", 8);
        int classes = 0;
        if (password.Any(char.IsLower)) classes++;
        if (password.Any(char.IsUpper)) classes++;
        if (password.Any(char.IsDigit)) classes++;
        if (password.Any(c => !char.IsLetterOrDigit(c))) classes++;
        int unique = password.Distinct().Count();
        bool breached = CommonPasswords.Contains(password.Trim());
        int score = password.Length < min || breached ? 0
            : Math.Min(4, classes / 2 + (password.Length >= 12 ? 1 : 0) + (password.Length >= 16 ? 1 : 0) + (unique >= 8 ? 1 : 0));
        bool valid = password.Length >= min && Encoding.UTF8.GetByteCount(password) <= 72 && !breached;
        return Results.Json(new { valid, password_strength = score, breached });
    }

    // ---- POST /auth/conditional/start, /auth/passwordless/start, /auth/conditional/finish -------
    // A "conditional"/"passwordless" login is a discoverable-credential ("usernameless") WebAuthn
    // assertion ceremony: no user is known at start time, so the credential/response.userHandle
    // identifies the account once the assertion comes back. The assertion STATE itself can't live
    // on a dbo.users row (no row is known yet) - it lives in dbo.passwordless_challenges instead,
    // keyed by a hash of the opaque ticket handed to the client, single-use (deleted on redemption).

    private static async Task<string> SavePasswordlessChallenge(SqlConnection db, SqlTransaction tx, WebAuthnParty rp, string? state, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(state);
        var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        await using var insert = AccountSql.Command(db, """
            DELETE FROM dbo.passwordless_challenges WHERE expires_at<SYSUTCDATETIME();
            INSERT INTO dbo.passwordless_challenges (ticket_hash,rp,origin,state,expires_at)
            VALUES (@hash,@rp,@origin,@state,DATEADD(minute,5,SYSUTCDATETIME()));
            """, tx, ("hash", TicketHash(ticket)), ("rp", rp.Id), ("origin", rp.Origin), ("state", state));
        await insert.ExecuteNonQueryAsync(ct);
        return ticket;
    }

    private static async Task<string?> TakePasswordlessChallenge(SqlConnection db, SqlTransaction tx, string ticket, WebAuthnParty rp, CancellationToken ct)
    {
        await using var take = AccountSql.Command(db, """
            DELETE FROM dbo.passwordless_challenges OUTPUT deleted.state
            WHERE ticket_hash COLLATE Latin1_General_100_BIN2=@hash AND rp COLLATE Latin1_General_100_BIN2=@rp
              AND origin COLLATE Latin1_General_100_BIN2=@origin AND expires_at>SYSUTCDATETIME();
            """, tx, ("hash", TicketHash(ticket)), ("rp", rp.Id), ("origin", rp.Origin));
        return await take.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<IResult> PasswordlessStart(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var rp = WebAuthnParty.From(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // Account 0 is never real; MakeRequestOptionsAsync(null, ...) never dereferences it for a
        // usernameless request (it only calls GetPasskeysAsync when a non-null user is supplied).
        using var store = new WebAuthnStore(db, tx, 0, ct);
        using var manager = store.Manager(http);
        var options = await rp.Handler(manager).MakeRequestOptionsAsync(null, http);
        var publicKey = JsonNode.Parse(options.RequestOptionsJson)!.AsObject();
        publicKey["userVerification"] = "required";
        var envelope = new JsonObject { ["publicKey"] = publicKey };
        if (http.Request.Path.Value!.EndsWith("/conditional/start", StringComparison.OrdinalIgnoreCase)) envelope["mediation"] = "conditional";
        var challenge = envelope.ToJsonString();
        var ticket = await SavePasswordlessChallenge(db, tx, rp, options.AssertionState, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { challenge, ticket });
    }

    private static async Task<IResult> ConditionalFinish(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        var ticket = Text(body, "ticket", 128, true)!;
        var credentialJson = Text(body, "credential", 65536, true)!;
        var invalid = InvalidWebAuthn();
        var rp = WebAuthnParty.From(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var state = await TakePasswordlessChallenge(db, tx, ticket, rp, ct);
        if (state is null) { await tx.CommitAsync(ct); return invalid; }
        var assertion = WebAuthnCredential.Parse(credentialJson, false);
        IResult? refusal = null;
        long ownerId = 0;
        // Passwordless requires user verification (UV), not just user presence. The flags
        // are part of the authenticator data whose signature PerformAssertionAsync checks.
        if (assertion is not null && (WebEncoders.Base64UrlDecode((string)assertion.Json["response"]!["authenticatorData"]!)[32] & 0x04) != 0)
        {
            await using var resolve = AccountSql.Command(db, "SELECT TOP (1) COALESCE(user_id,0) FROM dbo.security_keys WHERE key_id=@key;",
                tx, ("key", Convert.ToBase64String(assertion.Id)));
            ownerId = await resolve.ExecuteScalarAsync(ct) is long id ? id : 0;
        }
        if (ownerId > 0)
        {
            using var store = new WebAuthnStore(db, tx, ownerId, ct);
            if (await store.LoadAssertionKey(assertion!))
            {
                using var manager = store.Manager(http);
                var verified = await rp.Handler(manager).PerformAssertionAsync(new PasskeyAssertionContext {
                    AssertionState = state, CredentialJson = assertion!.Json.ToJsonString(), HttpContext = http
                });
                if (verified.Succeeded && verified.User == AccountSql.Id(ownerId))
                {
                    // conditional/finish.ts checks the account after the assertion: deleted is 20011,
                    // disabled is 20013. The ticket was already deleted above, so both still commit.
                    bool exists = false, disabled = false, deleted = false;
                    await using (var check = AccountSql.Command(db, "SELECT disabled,deleted FROM dbo.users WITH (UPDLOCK) WHERE id=@id;", tx, ("id", ownerId)))
                    await using (var reader = await check.ExecuteReaderAsync(ct))
                        if (await reader.ReadAsync(ct)) { disabled = reader.GetBoolean(0); deleted = reader.GetBoolean(1); exists = true; }
                    if (exists && !disabled && !deleted)
                    {
                        await store.SaveAssertion(verified.Passkey);
                        var token = await sessions.IssueAsync(db, tx, ownerId, Ip(http), ct);
                        var settings = await ReadSettings(db, ownerId, tx, ct);
                        await tx.CommitAsync(ct);
                        return Results.Json(new { user_id = AccountSql.Id(ownerId), token, user_settings = new { locale = settings["locale"], theme = settings["theme"] } });
                    }
                    refusal = deleted ? Error(400, 20011, "This account is scheduled for deletion.")
                        : exists ? Error(400, 20013, "This account is disabled.") : null;
                }
            }
        }
        await tx.CommitAsync(ct); // A failed/unresolved assertion also spends the matching ticket.
        return refusal ?? invalid;
    }

    // ---- POST /auth/handoff (authenticated), /auth/handoff/exchange (unauth) --------------------
    // Discord's desktop handoff: a desktop app opens /handoff?rpc=<port>&key=<key> in the browser,
    // the signed-in web client posts the key here, and the app trades ticket+key for a session at
    // /auth/handoff/exchange. Reuses this codebase's "<uid>.<random>"+TicketHash ticket convention
    // (Authentication.cs) with the state (key hash + expiry) stashed on the user row - like every
    // other short-lived, per-user ticket in this port (reset_mail/verify_mail/webauthn tickets).

    [GeneratedRegex(@"^[\w-]{16,128}$")]
    private static partial Regex HandoffKeyShape();

    private static async Task<IResult> StartHandoff(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var key = Text(body, "key", 128, true)!;
        if (!HandoffKeyShape().IsMatch(key)) throw Field("key", "BASE_TYPE_INVALID", "Invalid handoff key.");
        var me = Me(http);
        var ticket = AccountSql.Id(me.UserId) + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var kh = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var save = AccountSql.Command(db, """
            UPDATE dbo.users SET data=JSON_MODIFY(data,'$.handoff',JSON_QUERY((SELECT @hash AS hash,@kh AS kh,
              DATEADD(second,120,SYSUTCDATETIME()) AS expires FOR JSON PATH,WITHOUT_ARRAY_WRAPPER))) WHERE id=@id;
            """, tx, ("hash", TicketHash(ticket)), ("kh", kh), ("id", me.UserId));
        await save.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { handoff_token = ticket });
    }

    private static async Task<IResult> ExchangeHandoff(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        var key = Text(body, "key", 128, true)!;
        var token = Text(body, "handoff_token", 256, true)!;
        var invalid = Error(400, 50035, "Invalid handoff token.");
        if (!HandoffKeyShape().IsMatch(key)) return invalid;
        int dot = token.IndexOf('.');
        if (dot <= 0 || token.Length != dot + 65 || !long.TryParse(token.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            return invalid;
        var kh = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var consume = AccountSql.Command(db, """
            DECLARE @out TABLE (id bigint);
            UPDATE u SET data=JSON_MODIFY(data,'$.handoff',NULL) OUTPUT inserted.id INTO @out FROM dbo.users u
            WHERE id=@id AND JSON_VALUE(data,'$.handoff.hash') COLLATE Latin1_General_100_BIN2=@hash
              AND JSON_VALUE(data,'$.handoff.kh') COLLATE Latin1_General_100_BIN2=@kh
              AND TRY_CONVERT(datetime2,JSON_VALUE(data,'$.handoff.expires'))>SYSUTCDATETIME()
              AND disabled=0 AND deleted=0;
            SELECT id FROM @out;
            """, tx, ("id", id), ("hash", TicketHash(token)), ("kh", kh));
        if (await consume.ExecuteScalarAsync(ct) is not long) { await tx.CommitAsync(ct); return invalid; }
        var sessionToken = await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token = sessionToken });
    }

    // ---- SMS MFA: /auth/mfa/sms/send (login), /auth/mfa/sms (verify, ADDED), users/@me/mfa/sms/* -
    // Reuses dbo.users.phone/mfa_enabled (already present for TOTP/WebAuthn) plus JSON slots on
    // dbo.users.data, exactly like totp_last_ticket/backup_code_salt/webauthn_* already do. No new
    // table: a third MFA factor type does not need one, only a third set of JSON paths.

    [GeneratedRegex(@"^\+[1-9]\d{6,14}$")]
    private static partial Regex PhoneShape();

    // mfa.ts redactPhone: keep the leading + and the last four digits.
    private static string RedactPhone(string phone) => "+" + new string('*', Math.Max(phone.Length - 5, 0)) + (phone.Length > 4 ? phone[^4..] : phone);

    private static async Task SendSms(IConfiguration configuration, string phone, string code, CancellationToken ct)
    {
        var webhook = configuration["Spacebar:Sms:WebhookUrl"];
        using var client = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try
        {
            using var response = await client.PostAsJsonAsync(webhook, new { phone, code }, linked.Token);
            if (!response.IsSuccessStatusCode) throw Unavailable("SMS delivery");
        }
        catch (HttpRequestException) { throw Unavailable("SMS delivery"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw Unavailable("SMS delivery"); }
    }

    // Returns the plaintext code when a dev-mode echo stands in for real delivery (so the caller can
    // surface it in the response for testing), otherwise sends it and returns null.
    private static async Task<string?> DeliverSmsCode(IConfiguration configuration, string phone, string code, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(configuration["Spacebar:Sms:WebhookUrl"])) { await SendSms(configuration, phone, code, ct); return null; }
        if (configuration.GetValue<bool>("Spacebar:Sms:DevMode")) return code;
        throw Unavailable("SMS delivery");
    }

    private static bool CurrentSmsTicket(string ticket)
    {
        var pieces = ticket.Split('.');
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return pieces.Length == 2 && pieces[1].Length == 80 && long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long issued) && issued <= now && issued >= now - 300;
    }

    private static async Task<IResult> SendLoginSms(JsonElement body, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        var ticket = Text(body, "ticket", 128, true)!;
        var invalidTicket = Error(400, 60006, "Invalid two-factor auth ticket");
        if (!CurrentSmsTicket(ticket)) return invalidTicket;
        await using var db = await database.OpenAsync(ct);
        long id; string? phone; bool mfaEnabled, smsEnabled;
        await using (var lookup = AccountSql.Command(db, """
            SELECT id,phone,mfa_enabled,CASE WHEN JSON_VALUE(data,'$.sms_mfa_enabled')=N'true' THEN 1 ELSE 0 END
            FROM dbo.users WHERE totp_last_ticket=@hash AND disabled=0 AND deleted=0;
            """, null, ("hash", TicketHash(ticket))))
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return invalidTicket;
            id = reader.GetInt64(0); phone = reader.IsDBNull(1) ? null : reader.GetString(1);
            mfaEnabled = reader.GetBoolean(2); smsEnabled = reader.GetInt32(3) == 1;
        }
        // mfa/sms/send.ts: smsPhone() is null unless a phone is set, MFA is on and the SMS flag is set.
        if (!mfaEnabled || !smsEnabled || phone is null) return Error(400, 60002, "SMS authentication is not enabled.");
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var payload = JsonSerializer.Serialize(new { hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(ticket + code))), expires = DateTimeOffset.UtcNow.AddMinutes(5) });
        await using var save = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.sms_login_code',JSON_QUERY(@payload)) WHERE id=@id;", null, ("id", id), ("payload", payload));
        await save.ExecuteNonQueryAsync(ct);
        var devCode = await DeliverSmsCode(configuration, phone, code, ct);
        return Results.Json(new { phone = RedactPhone(phone), dev_code = devCode });
    }

    private static async Task<IResult> CompleteSmsLogin(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        var ticket = Text(body, "ticket", 128, true)!;
        var code = Text(body, "code", 6, true)!;
        var invalid = Error(400, 60008, "Invalid two-factor code.");
        if (!CurrentSmsTicket(ticket)) return invalid;
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        long id; string? codeHash; DateTime? expires; bool undelete;
        await using (var consume = AccountSql.Command(db, """
            DECLARE @out TABLE (id bigint, code_hash nvarchar(max), expires datetime2, undelete int);
            UPDATE u SET totp_last_ticket=NULL, data=JSON_MODIFY(JSON_MODIFY(data,'$.sms_login_code',NULL),'$.undelete_ticket',NULL)
            OUTPUT inserted.id, JSON_VALUE(deleted.data,'$.sms_login_code.hash'), TRY_CONVERT(datetime2,JSON_VALUE(deleted.data,'$.sms_login_code.expires')),
              CASE WHEN JSON_VALUE(deleted.data,'$.undelete_ticket')=@hash THEN 1 ELSE 0 END INTO @out
            FROM dbo.users u WHERE totp_last_ticket=@hash AND mfa_enabled=1
              AND (disabled=0 AND deleted=0 OR JSON_VALUE(data,'$.undelete_ticket')=@hash)
              AND JSON_VALUE(data,'$.sms_mfa_enabled')=N'true' AND (@verification=0 OR verified=1)
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            SELECT id, code_hash, expires, undelete FROM @out;
            """, tx, ("hash", TicketHash(ticket)), ("verification", policy.Get("login_requireVerification", false)), ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(configuration, Ip(http))), ("fp", Fingerprint(http))))
        await using (var reader = await consume.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return invalid;
            id = reader.GetInt64(0); codeHash = reader.IsDBNull(1) ? null : reader.GetString(1); expires = reader.IsDBNull(2) ? null : reader.GetDateTime(2); undelete = reader.GetInt32(3) == 1;
        }
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(ticket + code)));
        bool ok = codeHash is not null && expires is { } exp && exp > DateTime.UtcNow &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expectedHash), Encoding.ASCII.GetBytes(codeHash));
        if (!ok) { await tx.CommitAsync(ct); return invalid; } // A failed attempt also spends this challenge.
        if (undelete)
        {
            await using var restore = AccountSql.Command(db,"UPDATE dbo.users SET disabled=0,deleted=0 WHERE id=@id;",tx,("id",id));
            await restore.ExecuteNonQueryAsync(ct);
        }
        var token = await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        var settings = await ReadSettings(db, id, tx, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { user_id = AccountSql.Id(id), token, user_settings = new { locale = settings["locale"], theme = settings["theme"] } });
    }

    private static async Task<IResult> EnableSms(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        var phone = Text(body, "phone", 32, true)!.Trim();
        if (!PhoneShape().IsMatch(phone)) throw Field("phone", "BASE_TYPE_INVALID", "Expected an E.164 phone number.");
        var code = Text(body, "code", 8);
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        if (code is null)
        {
            var password = Text(body, "password", 72, true)!;
            await using var check = AccountSql.Command(db, """
                SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WITH (UPDLOCK,HOLDLOCK)
                WHERE id=@id AND mfa_enabled=0 AND webauthn_enabled=0 AND disabled=0 AND deleted=0;
                """, tx, ("id", me.UserId));
            if (await check.ExecuteScalarAsync(ct) is not string hash) return Error(403, 60002, "Password-based account without MFA required.");
            if (!Matches(password, hash)) throw Field("password", "INVALID_PASSWORD", "Invalid password.");
            var generated = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            var payload = JsonSerializer.Serialize(new {
                phone, hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(phone + generated))), expires = DateTimeOffset.UtcNow.AddMinutes(10)
            });
            await using var save = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.sms_pending',JSON_QUERY(@payload)) WHERE id=@id;", tx, ("id", me.UserId), ("payload", payload));
            await save.ExecuteNonQueryAsync(ct);
            var devCode = await DeliverSmsCode(configuration, phone, generated, ct);
            await tx.CommitAsync(ct);
            return Results.Json(new { sent = true, phone = RedactPhone(phone), dev_code = devCode });
        }
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(phone + code)));
        await using var verify = AccountSql.Command(db, """
            DECLARE @out TABLE (id bigint);
            UPDATE u SET mfa_enabled=1, phone=@phone, flags=flags|CONVERT(bigint,16), data=JSON_MODIFY(JSON_MODIFY(data,'$.sms_pending',NULL),'$.sms_mfa_enabled',CAST(1 AS bit))
            OUTPUT inserted.id INTO @out FROM dbo.users u
            WHERE id=@id AND mfa_enabled=0 AND webauthn_enabled=0 AND disabled=0 AND deleted=0
              AND JSON_VALUE(data,'$.sms_pending.phone') COLLATE Latin1_General_100_BIN2=@phone
              AND JSON_VALUE(data,'$.sms_pending.hash') COLLATE Latin1_General_100_BIN2=@hash
              AND TRY_CONVERT(datetime2,JSON_VALUE(data,'$.sms_pending.expires'))>SYSUTCDATETIME();
            SELECT id FROM @out;
            """, tx, ("id", me.UserId), ("phone", phone), ("hash", expectedHash));
        if (await verify.ExecuteScalarAsync(ct) is not long) { await tx.CommitAsync(ct); return Error(400, 60008, "Invalid two-factor code."); }
        // Single-statement delete on the caller's connection and transaction.
        await using (var ef = EfAccountReads.Bound(db, tx))
            await EfAccountReads.DeleteSessions(ef, me.UserId, ct);
        var token = await sessions.IssueAsync(db, tx, me.UserId, Ip(http), ct);
        await tx.CommitAsync(ct);
        // The native SMS enable rotates sessions, so the stale E2EE devices are revoked like TOTP enable.
        await E2eeEndpoints.RevokeStaleE2eeDevices(db, me.UserId, http.RequestServices, ct);
        return Results.Json(new { token });
    }

    private static async Task<IResult> DisableSms(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        var password = Text(body, "password", 72, true)!;
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var check = AccountSql.Command(db, """
            SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WITH (UPDLOCK,HOLDLOCK)
            WHERE id=@id AND mfa_enabled=1 AND webauthn_enabled=0 AND disabled=0 AND deleted=0 AND JSON_VALUE(data,'$.sms_mfa_enabled')=N'true';
            """, tx, ("id", me.UserId));
        if (await check.ExecuteScalarAsync(ct) is not string hash) return Error(400, 60002, "SMS authentication is not enabled.");
        if (!Matches(password, hash)) throw Field("password", "INVALID_PASSWORD", "Invalid password.");
        await using var clear = AccountSql.Command(db, """
            UPDATE dbo.users SET mfa_enabled=0, flags=flags&~CONVERT(bigint,16), data=JSON_MODIFY(JSON_MODIFY(data,'$.sms_mfa_enabled',NULL),'$.sms_pending',NULL) WHERE id=@id;
            DELETE FROM dbo.sessions WHERE user_id=@id;
            """, tx, ("id", me.UserId));
        await clear.ExecuteNonQueryAsync(ct);
        var token = await sessions.IssueAsync(db, tx, me.UserId, Ip(http), ct);
        await tx.CommitAsync(ct);
        // Same session rotation as enable, so E2EE devices tied to the deleted sessions are revoked.
        await E2eeEndpoints.RevokeStaleE2eeDevices(db, me.UserId, http.RequestServices, ct);
        return Results.Json(new { token });
    }

    // ---- PATCH /users/@me/mfa/webauthn/credentials/{keyId} --------------------------------------

    private static async Task<IResult> RenameWebAuthnKey(long keyId, JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var name = Text(body, "name", 32, true)!.Trim();
        if (name.Length == 0) throw Field("name", "BASE_TYPE_BAD_LENGTH", "Must be between 1 and 32 in length.");
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        if (await LockWebAuthnAccount(db, tx, http, ct) is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var update = AccountSql.Command(db, "UPDATE dbo.security_keys SET name=@name OUTPUT inserted.key_id WHERE id=@key AND user_id=@id;", tx, ("name", name), ("key", keyId), ("id", me.UserId));
        if (await update.ExecuteScalarAsync(ct) is not string credentialId) return Error(404, 10066, "Unknown authenticator");
        var result = new { id = AccountSql.Id(keyId), type = 1, name, last_used = (string?)null, cred_id = WebEncoders.Base64UrlEncode(Convert.FromBase64String(credentialId)) };
        await tx.CommitAsync(ct);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(me.UserId, "AUTHENTICATOR_UPDATE", result);
        return Results.Json(result);
    }

    // ---- POST /auth/appeal -----------------------------------------------------------------------

    private sealed record AppealSubject(long Id, string Username, string? Hash, bool Disabled, string? JoinStatus,
        DateTime? SuspendedUntil, int? Standing, long Flags, DateTime? AgeUntil, bool MfaEnabled, string? TotpSecret);

    private static async Task<IResult?> StartAppealMfa(SqlConnection db, SqlTransaction tx, long id, HttpContext http, CancellationToken ct)
    {
        bool totp; int keys;
        await using (var factors = AccountSql.Command(db, """
            SELECT CASE WHEN mfa_enabled=1 AND totp_secret IS NOT NULL THEN 1 ELSE 0 END,
              (SELECT COUNT(*) FROM dbo.security_keys WHERE user_id=@id)
            FROM dbo.users WHERE id=@id;
            """, tx, ("id", id)))
        await using (var reader = await factors.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            totp = reader.GetInt32(0) == 1; keys = reader.GetInt32(1);
        }
        // loginMfaResponse returns null when there is neither TOTP nor a security key (SMS alone is not enough).
        if (!totp && keys == 0) return null;
        string minted = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(40));
        string? webauthn = null;
        if (keys > 0)
        {
            var rp = WebAuthnParty.From(http);
            using var store = new WebAuthnStore(db, tx, id, ct);
            using var manager = store.Manager(http);
            var options = await rp.Handler(manager).MakeRequestOptionsAsync(AccountSql.Id(id), http);
            webauthn = SpacebarOptions(options.RequestOptionsJson, false);
            await SaveWebAuthnState(db, tx, id, rp, options.AssertionState, null, ct, minted);
        }
        else
        {
            await using var stamp = AccountSql.Command(db, "UPDATE dbo.users SET totp_last_ticket=@ticket WHERE id=@id;", tx, ("ticket", TicketHash(minted)), ("id", id));
            await stamp.ExecuteNonQueryAsync(ct);
        }
        // appeal.ts returns exactly mfa/ticket/totp/backup/webauthn (no sms).
        return Results.Json(new { mfa = true, ticket = minted, totp, backup = true, webauthn });
    }

    // Returns null when the ticket verified; otherwise the exact MFA error to send.
    private static async Task<IResult?> VerifyAppealMfa(SqlConnection db, SqlTransaction tx, long id, string ticket, string method,
        string? code, HttpContext http, CancellationToken ct)
    {
        var invalidTicket = Error(400, 60006, "Invalid two-factor auth ticket");
        var invalidCode = Error(400, 60008, "Invalid two-factor code");
        var pieces = ticket.Split('.');
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pieces.Length != 2 || pieces[1].Length != 80 || !long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long issued)
            || issued > now || issued < now - 300) return invalidTicket;
        if (method == "webauthn")
        {
            var rp = WebAuthnParty.From(http);
            var state = await TakeWebAuthnState(db, tx, id, ticket, rp, null, false, http, ct);
            if (state is null) return invalidTicket;
            if (code is not null && WebAuthnCredential.Parse(code, false) is { } assertion)
            {
                using var store = new WebAuthnStore(db, tx, id, ct);
                if (await store.LoadAssertionKey(assertion))
                {
                    using var manager = store.Manager(http);
                    var result = await rp.Handler(manager).PerformAssertionAsync(new PasskeyAssertionContext {
                        AssertionState = state, CredentialJson = assertion.Json.ToJsonString(), HttpContext = http
                    });
                    if (result.Succeeded && result.User == AccountSql.Id(id))
                    {
                        await store.SaveAssertion(result.Passkey);
                        return null;
                    }
                }
            }
            return invalidCode;
        }
        string? secret = null;
        await using (var consume = AccountSql.Command(db, """
            DECLARE @out TABLE (totp_secret nvarchar(max));
            UPDATE u SET totp_last_ticket=NULL OUTPUT inserted.totp_secret INTO @out FROM dbo.users u
            WHERE id=@id AND totp_last_ticket=@ticket AND mfa_enabled=1 AND disabled=0 AND deleted=0;
            SELECT totp_secret FROM @out;
            """, tx, ("id", id), ("ticket", TicketHash(ticket))))
            secret = await consume.ExecuteScalarAsync(ct) as string;
        if (secret is null) return invalidTicket;
        if (code is null || !await UseFactor(db, tx, id, secret, code, now, ct)) return invalidCode;
        return null;
    }

    private static async Task<IResult> SubmitAppeal(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSnowflake snowflakes, IConfiguration configuration, CancellationToken ct)
    {
        var login = Text(body, "login", 254, true)!.Trim();
        var password = Text(body, "password", 72, true)!;
        var message = Text(body, "message", 1000);
        var ticket = Text(body, "ticket", 4096);
        var method = Text(body, "method", 32) ?? "totp";
        var code = Text(body, "code", 65536);
        var appealTicket = Text(body, "appeal_ticket", 4096);
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        long id = 0; string? hash = null;
        await using (var lookup = AccountSql.Command(db, "SELECT id,JSON_VALUE(data,'$.hash') FROM dbo.users WHERE email=@login OR phone=@login;", null, ("login", login)))
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { id = reader.GetInt64(0); hash = reader.IsDBNull(1) ? null : reader.GetString(1); }
        var ipHash = IpIdentity.Hash(configuration, Ip(http));
        if (id != 0) await AssertLoginNotLocked(db, id, ipHash, policy, ct);
        if (!Matches(password, hash))
        {
            if (id != 0) await RecordFailedLogin(db, id, ipHash, policy, ct);
            return InvalidLogin();
        }
        if (id != 0) await ClearFailedLogins(db, id, ipHash, ct);

        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        AppealSubject subject;
        await using (var read = AccountSql.Command(db, """
            SELECT u.id,u.username,JSON_VALUE(u.data,'$.hash'),u.disabled,s.join_status,s.suspended_until,u.account_standing,u.flags,
              u.age_restricted_until,u.mfa_enabled,u.totp_secret
            FROM dbo.users u WITH (UPDLOCK,HOLDLOCK) LEFT JOIN dbo.automod_user_state s ON s.user_id=u.id WHERE u.id=@id;
            """, tx, ("id", id)))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return InvalidLogin();
            subject = new(reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : AccountSql.Utc(reader.GetValue(5)).UtcDateTime,
                reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetInt64(7),
                reader.IsDBNull(8) ? null : AccountSql.Utc(reader.GetValue(8)).UtcDateTime, reader.GetBoolean(9), reader.IsDBNull(10) ? null : reader.GetString(10));
        }

        var ticketSecret = await SignedTicket.Secret(db, tx, "security_accountTicketKey", ct);
        bool appealVerified = false;
        if (appealTicket is not null && SignedTicket.Read(ticketSecret, "appeal", appealTicket) is { } claims
            && claims.TryGetValue("uid", out var claimedUser) && claimedUser == AccountSql.Id(id)) appealVerified = true;
        if (!appealVerified)
        {
            if (ticket is not null)
            {
                var mfa = await VerifyAppealMfa(db, tx, id, ticket, method, code, http, ct);
                if (mfa is not null) { await tx.CommitAsync(ct); return mfa; }
            }
            else if (await StartAppealMfa(db, tx, id, http, ct) is { } challenge)
            {
                await tx.CommitAsync(ct);
                return challenge;
            }
        }
        string issuedAppealTicket = appealVerified && appealTicket is not null
            ? appealTicket
            : SignedTicket.Issue(ticketSecret, "appeal", new() { ["uid"] = AccountSql.Id(id) }, TimeSpan.FromMinutes(30));

        var now = DateTime.UtcNow;
        bool ageActive = subject.AgeUntil is { } age && age > now;
        bool suspended = subject.SuspendedUntil is { } until && until > now;
        bool held = subject.JoinStatus == "pending";
        string? restriction = subject.Disabled ? "disabled" : held ? "held" : suspended ? "suspended" : null;
        var text = message?.Trim();
        if (message is not null && string.IsNullOrEmpty(text))
            throw Field("message", "BASE_TYPE_REQUIRED", "Write a message for the moderators.");
        if (text is null)
        {
            // appeal.ts: the age appeal branch runs after the MFA gate and only while automod has
            // not restricted the account. AgeVerification opens its own transaction, so this one
            // must be committed before handing over.
            await tx.CommitAsync(ct);
            if (restriction is null && ageActive && await AgeVerification.AgeRestrictedAppeal(db, id, configuration, ct) is { } ageResult)
                return ageResult;
            return Results.Json(new { restricted = restriction is not null, appeal_submitted = false, appeal_ticket = issuedAppealTicket });
        }
        if (restriction is null)
        {
            await tx.CommitAsync(ct);
            return Results.Json(new { restricted = false, appeal_submitted = false, appeal_ticket = issuedAppealTicket });
        }
        string reason = restriction switch
        {
            "held" => "New accounts on this instance wait for a moderator to approve them.",
            "suspended" => "A moderator suspended this account.",
            _ => "A moderator disabled this account."
        };
        try
        {
            // appeal.ts submitAppeal -> AutomodAppeal; the admin queue reads dbo.automod_appeals.
            await using var insert = AccountSql.Command(db, """
                INSERT dbo.automod_appeals (id,user_id,username,restriction,action_id,[rule],reason,message,status)
                VALUES (@newId,@id,@username,@restriction,NULL,NULL,@reason,@message,N'pending');
                """, tx, ("newId", snowflakes.Next()), ("id", id), ("username", subject.Username), ("restriction", restriction),
                ("reason", reason), ("message", text[..Math.Min(text.Length, 1000)]));
            await insert.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException e) when (e.Number is 2601 or 2627)
        {
            await tx.CommitAsync(ct);
            throw Field("message", "APPEAL_ALREADY_SENT", "You already sent an appeal for this. A moderator will look at it.");
        }
        await tx.CommitAsync(ct);
        return Results.Json(new { restricted = true, appeal_submitted = true, appeal_ticket = issuedAppealTicket });
    }

    // ---- GET /auth/captcha, GET /auth/cap/{asset}, POST /auth/cap/(":context/")(challenge|redeem) -

    private static async Task<IResult> GetCaptchaConfig(SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        bool registerRequired = policy.Get("register_requireCaptcha", true);
        const string core = "/api/v9/auth/cap/";
        string? endpoint = core;
        string? sitekey = "fosscord";
        if (policy.Get("security_captcha_capMode", "core") == "standalone")
        {
            var instance = policy.Get<string?>("security_captcha_instance", null);
            sitekey = policy.Get<string?>("security_captcha_sitekey", null);
            endpoint = string.IsNullOrEmpty(instance) || string.IsNullOrEmpty(sitekey) || string.IsNullOrEmpty(policy.Get<string?>("security_captcha_secret", null))
                ? null : instance.TrimEnd('/') + "/" + Uri.EscapeDataString(sitekey) + "/";
            if (endpoint is null && registerRequired) throw Unavailable("CAPTCHA configuration");
        }
        bool selfHosted = endpoint is not null && policy.Get("security_captcha_enabled", false);
        if (!registerRequired && !selfHosted)
            return Results.Json(new { service = (string?)null, sitekey = (string?)null, endpoint = (string?)null, register = false, login = false, password_reset = false });
        bool loginRequired = policy.Get("login_requireCaptcha", false) && selfHosted;
        bool resetRequired = policy.Get("passwordReset_requireCaptcha", false) && selfHosted;
        return Results.Json(new {
            service = "cap", sitekey, endpoint,
            register = registerRequired, login = loginRequired, password_reset = resetRequired,
            endpoints = new { register = endpoint, login = endpoint == core ? core + "login/" : endpoint, password_reset = endpoint == core ? core + "password_reset/" : endpoint }
        });
    }

    private static readonly HashSet<string> CapAssetNames = new(StringComparer.Ordinal) { "widget.js", "wasm-hashes.min.js", "cap_wasm_bg.wasm", "hashwx.wasm", "pako.js" };

    // The real @cap.js widget ships JS+WASM from an npm package with no C# equivalent to vendor;
    // this serves whatever an operator places under the configured folder with the right names/
    // cache header, 404 for anything else - same observable contract, no fake binary content.
    private static IResult GetCapAsset(string asset, IConfiguration configuration, IHostEnvironment env, HttpContext http)
    {
        if (!CapAssetNames.Contains(asset)) return Results.NotFound();
        var root = Path.GetFullPath(configuration["Spacebar:Captcha:AssetsPath"] ?? Path.Combine(env.ContentRootPath, "Protocol", "Assets", "Cap"));
        var path = Path.GetFullPath(Path.Combine(root, asset));
        if (!path.StartsWith(root, StringComparison.Ordinal) || !File.Exists(path)) return Results.NotFound();
        http.Response.Headers.CacheControl = "public, max-age=3600";
        return Results.File(path, asset.EndsWith(".wasm", StringComparison.Ordinal) ? "application/wasm" : "text/javascript");
    }

    private static IResult UnknownCapContext() => Results.Json(new { success = false, reason = "unknown_context" }, statusCode: 404);

    private static IResult CapChallenge(string context = "register")
    {
        if (context is not ("register" or "login" or "password_reset")) return UnknownCapContext();
        var (token, challenge, expires) = LocalCapChallenges.Create(context);
        return Results.Json(new { challenge, token, expires });
    }

    private static IResult CapRedeem(JsonElement body, string context = "register")
    {
        if (context is not ("register" or "login" or "password_reset")) return UnknownCapContext();
        var token = Text(body, "token", 128);
        string[]? solutions = body.TryGetProperty("solutions", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "").ToArray() : null;
        var (success, redeemed, expires) = LocalCapChallenges.Redeem(token, solutions, context);
        return success ? Results.Json(new { success = true, token = redeemed, expires }) : Results.Json(new { success = false }, statusCode: 400);
    }

    // ---- GET /auth/instance-invite ----------------------------------------------------------------

    private static async Task<IResult> GetInstanceInvite(string? code, HttpContext http, SpacebarDatabase database, IConfiguration configuration, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        bool inviteOnly = policy.Get("register_requireInvite", false);
        var trimmed = code?.Trim();
        bool validShape = trimmed is { Length: >= 6 and <= 32 } && trimmed.All(char.IsAsciiLetterOrDigit);
        if (!validShape) return Results.Json(new { invite_only = inviteOnly, code = (string?)null, valid = false, inviter = (object?)null });
        try
        {
            await using var cmd = AccountSql.Command(db, """
                SELECT i.staff,u.username,JSON_VALUE(u.data,'$.global_name') FROM dbo.instance_invites i LEFT JOIN dbo.users u ON u.id=i.creator_id
                WHERE i.code=@code AND i.revoked_at IS NULL AND (i.expires_at IS NULL OR i.expires_at>SYSUTCDATETIME()) AND (i.max_uses=0 OR i.uses<i.max_uses)
                  AND (i.creator_id IS NULL OR (u.disabled=0 AND u.deleted=0));
                """, null, ("code", trimmed));
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.Json(new { invite_only = inviteOnly, code = trimmed, valid = false, inviter = (object?)null });
            bool staff = reader.GetBoolean(0);
            object? inviter = staff || reader.IsDBNull(1) ? null : new { username = reader.GetString(1), global_name = reader.IsDBNull(2) ? null : reader.GetString(2) };
            return Results.Json(new { invite_only = inviteOnly, code = trimmed, valid = true, inviter });
        }
        catch (SqlException e) when (e.Number == 208)
        {
            // dbo.instance_invites belongs to the concurrently developed admin-API slice
            // (Database/0017_admin_users_config.sql); tolerate it not existing yet.
            return Results.Json(new { invite_only = inviteOnly, code = trimmed, valid = false, inviter = (object?)null });
        }
    }
}

/// <summary>
/// In-memory SHA-256 proof-of-work captcha standing in for the self-hosted @cap.js widget (which
/// ships JS+WASM from an npm package with no C# port available). A challenge is a random salt plus
/// a difficulty (required leading hex-zero nibbles); redeeming requires one nonce whose
/// SHA-256(salt+nonce) meets that difficulty. Every row here is single-attempt and minutes-lived.
/// </summary>
internal static class LocalCapChallenges
{
    private sealed record Challenge(string Salt, int Difficulty, int Count, DateTimeOffset Expires, string Context);
    private static readonly ConcurrentDictionary<string, Challenge> Pending = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> Redeemed = new(StringComparer.Ordinal);

    internal static (string Token, object Challenge, long ExpiresUnixMs) Create(string context)
    {
        Sweep();
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        const int difficulty = 4;
        const int count = 1;
        var expires = DateTimeOffset.UtcNow.AddSeconds(300);
        Pending[token] = new(salt, difficulty, count, expires, context);
        return (token, new { c = count, s = salt, d = difficulty }, expires.ToUnixTimeMilliseconds());
    }

    internal static (bool Success, string? Token, long? ExpiresUnixMs) Redeem(string? token, string[]? solutions, string context)
    {
        if (token is null || !Pending.TryGetValue(token, out var challenge) || challenge.Context != context || !Pending.TryRemove(new KeyValuePair<string, Challenge>(token, challenge)) || challenge.Expires < DateTimeOffset.UtcNow || solutions is null || solutions.Length != challenge.Count)
            return (false, null, null);
        var prefix = new string('0', challenge.Difficulty);
        foreach (var solution in solutions)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(challenge.Salt + solution)));
            if (!hash.StartsWith(prefix, StringComparison.Ordinal)) return (false, null, null);
        }
        Sweep();
        var redeemed = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var expires = DateTimeOffset.UtcNow.AddMinutes(20);
        Redeemed[redeemed] = expires;
        return (true, redeemed, expires.ToUnixTimeMilliseconds());
    }

    private static void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in Pending) if (value.Expires < now) Pending.TryRemove(key, out _);
        foreach (var (key, value) in Redeemed) if (value < now) Redeemed.TryRemove(key, out _);
    }
}
