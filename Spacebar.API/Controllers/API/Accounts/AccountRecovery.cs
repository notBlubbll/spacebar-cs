// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static async Task SendAction(SqlConnection db, SqlTransaction tx, AccountMailer mailer, long user, string email, bool reset, CancellationToken ct)
    {
        var action = reset ? "reset" : "verify";
        var path = "$." + action + "_mail";
        var token = AccountSql.Id(user) + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var challenge = JsonSerializer.Serialize(new { hash = TicketHash(token), email, created = now, expires = now + (reset ? 1800 : 86400) });
        await using var cmd = AccountSql.Command(db, """
            DECLARE @out TABLE (username nvarchar(max));
            UPDATE dbo.users SET data=JSON_MODIFY(data,@path,JSON_QUERY(@challenge))
            OUTPUT inserted.username INTO @out
            WHERE id=@id AND email=@email AND (JSON_VALUE(data,@address)<>@email OR COALESCE(TRY_CONVERT(bigint,JSON_VALUE(data,@created)),0)<@cutoff);
            SELECT username FROM @out;
            """, tx, ("path", path), ("challenge", challenge), ("id", user), ("email", email), ("address", path + ".email"), ("created", path + ".created"), ("cutoff", now - 60));
        if (await cmd.ExecuteScalarAsync(ct) is not string username) return; // A recent, usable challenge is already in the user's inbox.
        string page = reset ? "/reset-password" : "/verify-email";
        string link = new Uri(mailer.Origin, page).AbsoluteUri + "#token=" + token;
        // email/index.ts renders the same templates the client expects for both actions.
        await mailer.Send(reset ? MailType.ResetPassword : MailType.VerifyEmail, email, username, null, user, link, ct);
    }

    private static async Task<IResult> ForgotPassword(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        string login = Text(body, "login", 254, true)!;
        var started = System.Diagnostics.Stopwatch.StartNew();
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        await RequireCaptcha(policy, "passwordReset_requireCaptcha", false, body, http, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        long id = 0; string email = "";
        await using var cmd = AccountSql.Command(db, """
            SELECT id,email FROM dbo.users u WITH (UPDLOCK,HOLDLOCK) WHERE (email=@login OR phone=@login) AND email IS NOT NULL AND disabled=0 AND deleted=0
              AND NOT EXISTS(SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            """, tx, ("login", login), ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(config, Ip(http))), ("fp", Fingerprint(http)));
        bool found;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            found = await reader.ReadAsync(ct);
            if (found) { id = reader.GetInt64(0); email = reader.GetString(1); }
        }
        if (found)
        {
            var mailer = await AccountMailer.Open(db, tx, config, ct);
            await SendAction(db, tx, mailer, id, email, true, ct);
            await tx.CommitAsync(ct);
        }
        // forgot.ts answers the same 200 {method} for a known and an unknown login (no enumeration)
        // after a 400ms floor, so the timing does not reveal which one it was either.
        var remaining = 400 - (int)started.ElapsedMilliseconds;
        if (remaining > 0) await Task.Delay(remaining, ct);
        return Results.Json(new { method = "password_reset" });
    }

    private static async Task<IResult> ResendVerification(HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // verify/resend.ts has no rights check (allowUnverified just means the caller may be unverified).
        await using var cmd = AccountSql.Command(db, "SELECT email,verified FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id;", tx, ("id", me.UserId));
        string? email; bool verified;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Error(404, 10013, "Unknown User");
            email = reader.IsDBNull(0) ? null : reader.GetString(0);
            verified = reader.GetBoolean(1);
        }
        if (email is null) return Error(400, 0, "User does not have an email address");
        if (verified) return Error(400, 0, "Email is already verified");
        var mailer = await AccountMailer.Open(db, tx, config, ct);
        await SendAction(db, tx, mailer, me.UserId, email, false, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static Task<IResult> VerifyAddress(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration config, CancellationToken ct) =>
        RedeemAction(body, http, database, sessions, config, false, ct);
    private static Task<IResult> ResetPassword(JsonElement? body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration config, CancellationToken ct) =>
        RedeemAction(body ?? JsonSerializer.SerializeToElement(new { }), http, database, sessions, config, true, ct);

    // reset.ts: after the link and the new password are validated, an MFA-enabled account gets a
    // login-style ticket (mfa.ts loginMfaResponse). The reset token is only consumed once the factor
    // verifies; a wrong code spends the ticket but leaves the link usable.
    private static async Task<IResult> ResetWithMfa(SqlConnection db, SqlTransaction tx, HttpContext http, SpacebarSessions sessions,
        IConfiguration config, Policy policy, string token, long id, string password, JsonElement body, CancellationToken ct)
    {
        var invalid = Field("password", "INVALID_TOKEN", "The link is invalid or expired.");
        string? email; bool mfa, webauthn, verified;
        await using (var read = AccountSql.Command(db, """
            SELECT email,mfa_enabled,webauthn_enabled,verified,
              CASE WHEN JSON_VALUE(data,'$.reset_mail.hash')=@hash AND JSON_VALUE(data,'$.reset_mail.email')=email
                AND TRY_CONVERT(bigint,JSON_VALUE(data,'$.reset_mail.expires'))>@now THEN 1 ELSE 0 END
            FROM dbo.users WITH (UPDLOCK,HOLDLOCK)
            WHERE id=@id AND disabled=0 AND deleted=0
              AND NOT EXISTS(SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=@id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            """, tx, ("id", id), ("hash", TicketHash(token)), ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(config, Ip(http))), ("fp", Fingerprint(http))))
        await using (var reader = await read.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct) || reader.GetInt32(4) != 1) throw invalid;
            email = reader.IsDBNull(0) ? null : reader.GetString(0);
            mfa = reader.GetBoolean(1); webauthn = reader.GetBoolean(2); verified = reader.GetBoolean(3);
        }
        bool needsMfa = mfa || webauthn;
        string? ticket = Text(body, "ticket", 128);
        string? code = Text(body, "code", 65536);
        string? method = Text(body, "method", 32);
        if (needsMfa && ticket is null)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string minted = now.ToString(CultureInfo.InvariantCulture) + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(40));
            bool totp, sms; int keys;
            await using (var factors = AccountSql.Command(db, """
                SELECT CASE WHEN totp_secret IS NULL THEN 0 ELSE 1 END,JSON_VALUE(data,'$.sms_mfa_enabled'),
                  (SELECT COUNT(*) FROM dbo.security_keys WHERE user_id=@id)
                FROM dbo.users WHERE id=@id;
                """, tx, ("id", id)))
            await using (var reader = await factors.ExecuteReaderAsync(ct))
            {
                await reader.ReadAsync(ct);
                totp = reader.GetInt32(0) == 1; sms = !reader.IsDBNull(1) && reader.GetString(1) == "true"; keys = reader.GetInt32(2);
            }
            // reset.ts -> loginMfaResponse(req, user, {reset}): a user with security keys gets a real
            // WebAuthn assertion challenge (not just webauthn:null), bound to this reset ticket.
            string? webauthnOptions = null;
            if (keys > 0)
            {
                var rp = WebAuthnParty.From(http);
                using var store = new WebAuthnStore(db, tx, id, ct);
                using var manager = store.Manager(http);
                var options = await rp.Handler(manager).MakeRequestOptionsAsync(AccountSql.Id(id), http);
                webauthnOptions = SpacebarOptions(options.RequestOptionsJson, false);
                await SaveWebAuthnState(db, tx, id, rp, options.AssertionState, null, ct, minted);
            }
            else
            {
                await using var stamp = AccountSql.Command(db, "UPDATE dbo.users SET totp_last_ticket=@ticket WHERE id=@id;", tx, ("ticket", TicketHash(minted)), ("id", id));
                await stamp.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct); // the reset token is deliberately untouched
            return Results.Json(new { user_id = AccountSql.Id(id), token = (string?)null, mfa = true, sms, totp, backup = true, webauthn = webauthnOptions, ticket = minted });
        }
        if (needsMfa)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // verifyMfaMethod(user.id, method ?? "totp", code, mfaTicket): the webauthn method verifies
            // the assertion against the challenge/origin saved with the ticket; every other method
            // uses the TOTP/backup ticket.
            if ((method ?? "totp") == "webauthn")
            {
                var rp = WebAuthnParty.From(http);
                var state = await TakeWebAuthnState(db, tx, id, ticket!, rp, null, false, http, ct);
                bool verifiedAssertion = false;
                if (state is not null && code is not null && WebAuthnCredential.Parse(code, false) is { } assertion)
                {
                    using var store = new WebAuthnStore(db, tx, id, ct);
                    if (await store.LoadAssertionKey(assertion))
                    {
                        using var manager = store.Manager(http);
                        var assertionResult = await rp.Handler(manager).PerformAssertionAsync(new PasskeyAssertionContext {
                            AssertionState = state, CredentialJson = assertion.Json.ToJsonString(), HttpContext = http
                        });
                        if (assertionResult.Succeeded && assertionResult.User == AccountSql.Id(id))
                        {
                            await store.SaveAssertion(assertionResult.Passkey);
                            verifiedAssertion = true;
                        }
                    }
                }
                if (!verifiedAssertion)
                {
                    await tx.CommitAsync(ct); // spend the ticket, never the reset token
                    return Error(400, 60008, "Invalid two-factor code.");
                }
            }
            else
            {
                var pieces = ticket!.Split('.');
                bool current = pieces.Length == 2 && pieces[1].Length == 80
                    && long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long issued) && issued <= now && issued >= now - 300;
                string? secret = null;
                if (current)
                {
                    await using var consume = AccountSql.Command(db, """
                        DECLARE @out TABLE (totp_secret nvarchar(max));
                        UPDATE u SET totp_last_ticket=NULL OUTPUT inserted.totp_secret INTO @out FROM dbo.users u
                        WHERE id=@id AND totp_last_ticket=@ticket AND mfa_enabled=1 AND disabled=0 AND deleted=0;
                        SELECT totp_secret FROM @out;
                        """, tx, ("id", id), ("ticket", TicketHash(ticket)));
                    secret = await consume.ExecuteScalarAsync(ct) as string;
                }
                if (secret is null || code is null || !await UseFactor(db, tx, id, secret, code, now, ct))
                {
                    await tx.CommitAsync(ct); // spend the ticket, never the reset token
                    return Error(400, 60008, "Invalid two-factor code.");
                }
            }
        }
        long changed;
        await using (var update = AccountSql.Command(db, """
            DECLARE @out TABLE (id bigint);
            UPDATE u SET data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.reset_mail',NULL),'$.hash',@hash),'$.valid_tokens_since',CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z'),
              totp_last_ticket=NULL
            OUTPUT inserted.id INTO @out
            FROM dbo.users u WHERE id=@id AND JSON_VALUE(data,'$.reset_mail.hash')=@tokenHash
              AND TRY_CONVERT(bigint,JSON_VALUE(data,'$.reset_mail.expires'))>@now;
            SELECT id FROM @out;
            """, tx, ("hash", BCrypt.Net.BCrypt.HashPassword(password, 12)), ("tokenHash", TicketHash(token)), ("id", id), ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds())))
            changed = await update.ExecuteScalarAsync(ct) is long row ? row : 0;
        if (changed == 0) { await tx.CommitAsync(ct); throw invalid; }
        await using (var kill = AccountSql.Command(db, "DELETE FROM dbo.sessions WHERE user_id=@id;", tx, ("id", id)))
            await kill.ExecuteNonQueryAsync(ct);
        // reset.ts sends the notice with .catch(() => {}): a missing mailer must not fail the reset.
        try
        {
            var mailer = await AccountMailer.Open(db, tx, config, ct);
            if (email is not null)
                await mailer.Send(email, "Your Spacebar password was changed", "The password for your Spacebar account was changed. Your previous device sessions have been signed out.", ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { _ = e; }
        bool needsLogin = !verified && policy.Get("login_requireVerification", false);
        string? sessionToken = needsLogin ? null : await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        await tx.CommitAsync(ct);
        // reset.ts -> revokeSessions -> revokeStaleE2eeDevices.
        await E2eeEndpoints.RevokeStaleE2eeDevices(db, id, http.RequestServices, ct);
        return needsLogin ? Results.Json(new { token = (string?)null, login_required = true }) : Results.Json(new { token = sessionToken });
    }

    private static async Task<IResult> RedeemAction(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration config, bool reset, CancellationToken ct)
    {
        var token = Text(body, "token", 256, true)!;
        var pieces = token.Split('.');
        AccountError InvalidToken() => Field(reset ? "password" : "token", "INVALID_TOKEN", "The link is invalid or expired.");
        if (pieces.Length != 2 || pieces[1].Length != 64 || !pieces[1].All(char.IsAsciiHexDigit) || !long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            throw InvalidToken();
        var path = reset ? "$.reset_mail" : "$.verify_mail";
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        if (!reset) await RequireCaptcha(policy, "register_requireCaptcha", true, body, http, ct);
        var password = reset ? Text(body, "password", 72, true) : null;
        if (password is not null) ValidatePassword(password, policy.Get("register_password_minLength", 8), "password");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        // reset.ts requires the same second factor as login before it changes the password, and a
        // failed attempt must not burn the emailed token.
        if (reset) return await ResetWithMfa(db, tx, http, sessions, config, policy, token, id, password!, body, ct);
        bool needsLogin, verified, firstUse = true; string email;
        await using (var cmd = AccountSql.Command(db, """
            DECLARE @out TABLE (email nvarchar(max), mfa_enabled bit, webauthn_enabled bit, verified bit, deleted_verified bit);
            UPDATE u SET data=JSON_MODIFY(data,@path,NULL) OUTPUT inserted.email,inserted.mfa_enabled,inserted.webauthn_enabled,inserted.verified,deleted.verified INTO @out
            FROM dbo.users u WHERE id=@id AND JSON_VALUE(data,@hashPath)=@hash AND JSON_VALUE(data,@emailPath)=email
              AND TRY_CONVERT(bigint,JSON_VALUE(data,@expiresPath))>@now AND disabled=0 AND deleted=0
              AND NOT EXISTS(SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=@id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            SELECT email, mfa_enabled, webauthn_enabled, verified, deleted_verified FROM @out;
            """, tx, ("path", path), ("hashPath", path + ".hash"), ("emailPath", path + ".email"), ("expiresPath", path + ".expires"), ("hash", TicketHash(token)),
            ("id", id), ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(config, Ip(http))), ("fp", Fingerprint(http))))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw InvalidToken();
            email = reader.GetString(0); needsLogin = reader.GetBoolean(1) || reader.GetBoolean(2); verified = reader.GetBoolean(3);
            firstUse = !reader.GetBoolean(4);
        }
        if (password is not null)
        {
            await using var update = AccountSql.Command(db, """
                UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.hash',@hash),'$.valid_tokens_since',CONVERT(varchar(33),SYSUTCDATETIME(),126)+'Z'),'$.legacy_disabled',CAST(1 AS bit)),totp_last_ticket=NULL WHERE id=@id;
                DELETE FROM dbo.sessions WHERE user_id=@id;
                """, tx, ("hash", BCrypt.Net.BCrypt.HashPassword(password, 12)), ("id", id));
            await update.ExecuteNonQueryAsync(ct);
            var mailer = await AccountMailer.Open(db, tx, config, ct);
            await mailer.Send(email, "Your Spacebar password was changed", "The password for your Spacebar account was changed. Your previous device sessions have been signed out.", ct);
            needsLogin |= !verified && policy.Get("login_requireVerification", false);
        }
        else
        {
            // Single-statement flag write on the caller's connection and transaction.
            await using (var ef = EfAccountReads.Bound(db, tx))
                await EfAccountReads.VerifyUser(ef, id, ct);
        }
        // Proving control of an email address does not satisfy a second authentication factor,
        // and verify/index.ts only issues a session on the first successful verification.
        string? sessionToken = needsLogin || (!reset && !firstUse) ? null : await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        await tx.CommitAsync(ct);
        // reset.ts -> revokeSessions -> revokeStaleE2eeDevices (email verification does not revoke).
        if (password is not null) await E2eeEndpoints.RevokeStaleE2eeDevices(db, id, http.RequestServices, ct);
        // verify/index.ts: the first successful verification emits USER_UPDATE and the
        // required-action notice (emitUserUpdate + emitRequiredAction).
        if (!reset && firstUse)
        {
            var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
            var update = await ReadUser(db, id, true, null, ct);
            update["authenticator_types"] = await AuthenticatorTypes(db, null, id, ct);
            events.PublishToUser(id, "USER_UPDATE", update);
            await EmitRequiredAction(db, null, http, config, id, ct);
        }
        // verify/index.ts: an already-verified account (or one with MFA) gets {user_id} and no token;
        // only the first successful verification issues a session.
        if (!reset)
            return sessionToken is null ? Results.Json(new { user_id = AccountSql.Id(id) }) : Results.Json(new { user_id = AccountSql.Id(id), token = sessionToken });
        return needsLogin ? Results.Json(new { token = (string?)null, login_required = true }) : Results.Json(new { token = sessionToken });
    }
}
