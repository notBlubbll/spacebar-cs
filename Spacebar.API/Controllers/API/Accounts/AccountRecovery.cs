// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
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
            UPDATE dbo.users SET data=JSON_MODIFY(data,@path,JSON_QUERY(@challenge))
            WHERE id=@id AND email=@email AND (JSON_VALUE(data,@address)<>@email OR COALESCE(TRY_CONVERT(bigint,JSON_VALUE(data,@created)),0)<@cutoff);
            """, tx, ("path", path), ("challenge", challenge), ("id", user), ("email", email), ("address", path + ".email"), ("created", path + ".created"), ("cutoff", now - 60));
        if (await cmd.ExecuteNonQueryAsync(ct) == 0) return; // A recent, usable challenge is already in the user's inbox.
        string page = reset ? "/reset-password" : "/verify-email";
        string link = new Uri(mailer.Origin, page).AbsoluteUri + "#token=" + token;
        await mailer.Send(email, reset ? "Reset your Spacebar password" : "Verify your Spacebar email address",
            (reset ? "Use this link to choose a new password within 30 minutes:" : "Use this link to verify your email address within 24 hours:") + "\n\n" + link, ct);
    }

    private static async Task<IResult> ForgotPassword(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        string login = Text(body, "login", 254, true)!;
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        await RequireCaptcha(policy, "passwordReset_requireCaptcha", false, body, http, ct);
        var mailer = await AccountMailer.Open(db, null, config, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        long id; string email;
        await using (var cmd = AccountSql.Command(db, """
            SELECT id,email FROM dbo.users u WITH (UPDLOCK,HOLDLOCK) WHERE (email=@login OR phone=@login) AND email IS NOT NULL AND disabled=0 AND deleted=0
              AND NOT EXISTS(SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            """, tx, ("login", login), ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(config, Ip(http))), ("fp", Fingerprint(http))))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Results.NoContent();
            id = reader.GetInt64(0); email = reader.GetString(1);
        }
        await SendAction(db, tx, mailer, id, email, true, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ResendVerification(HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        var me = Me(http);
        if ((me.Rights & (1L | 1L << 49)) == 0) return Error(403, 50013, "Missing rights.");
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT email FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND verified=0;", tx, ("id", me.UserId));
        if (await cmd.ExecuteScalarAsync(ct) is not string email) return Error(400, 0, "No email address awaiting verification.");
        var mailer = await AccountMailer.Open(db, tx, config, ct);
        await SendAction(db, tx, mailer, me.UserId, email, false, ct);
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static Task<IResult> VerifyAddress(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration config, CancellationToken ct) =>
        RedeemAction(body, http, database, sessions, config, false, ct);
    private static Task<IResult> ResetPassword(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration config, CancellationToken ct) =>
        RedeemAction(body, http, database, sessions, config, true, ct);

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
        bool needsLogin, verified; string email;
        await using (var cmd = AccountSql.Command(db, """
            UPDATE u SET data=JSON_MODIFY(data,@path,NULL) OUTPUT inserted.email,inserted.mfa_enabled,inserted.webauthn_enabled,inserted.verified
            FROM dbo.users u WHERE id=@id AND JSON_VALUE(data,@hashPath)=@hash AND JSON_VALUE(data,@emailPath)=email
              AND TRY_CONVERT(bigint,JSON_VALUE(data,@expiresPath))>@now AND disabled=0 AND deleted=0
              AND NOT EXISTS(SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=@id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            """, tx, ("path", path), ("hashPath", path + ".hash"), ("emailPath", path + ".email"), ("expiresPath", path + ".expires"), ("hash", TicketHash(token)),
            ("id", id), ("now", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(config, Ip(http))), ("fp", Fingerprint(http))))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) throw InvalidToken();
            email = reader.GetString(0); needsLogin = reader.GetBoolean(1) || reader.GetBoolean(2); verified = reader.GetBoolean(3);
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
        // Proving control of an email address does not satisfy a second authentication factor.
        string? sessionToken = needsLogin ? null : await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        await tx.CommitAsync(ct);
        return needsLogin ? Results.Json(new { token = (string?)null, login_required = true }) : Results.Json(new { token = sessionToken });
    }
}
