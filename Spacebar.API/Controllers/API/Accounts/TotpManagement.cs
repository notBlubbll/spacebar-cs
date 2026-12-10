// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    // A user's backup codes share a random per-enrollment salt so checking one code costs one derivation.
    // The format prefix distinguishes these irreversible verifiers from imported upstream codes.
    private static string BackupVerifier(string code, byte[] salt) => "pbkdf2-v1:" + Convert.ToHexStringLower(
        Rfc2898DeriveBytes.Pbkdf2(code, salt, 600_000, HashAlgorithmName.SHA256, 32));

    private static async Task<bool> UseFactor(SqlConnection db, SqlTransaction tx, long id, string? secret, string code, long now, CancellationToken ct)
    {
        if (ValidTotp(secret, code, now))
        {
            await using var replay = AccountSql.Command(db, """
                UPDATE dbo.users SET data=JSON_MODIFY(data,'$.last_totp_step',@step)
                WHERE id=@id AND COALESCE(TRY_CONVERT(bigint,JSON_VALUE(data,'$.last_totp_step')),-1)<@step;
                """, tx, ("id", id), ("step", now / 30));
            return await replay.ExecuteNonQueryAsync(ct) == 1;
        }
        if (code.Length != 8 || !code.All(char.IsAsciiHexDigit)) return false;
        await using var readSalt = AccountSql.Command(db, "SELECT JSON_VALUE(data,'$.backup_code_salt') FROM dbo.users WHERE id=@id;", tx, ("id", id));
        var salt = await readSalt.ExecuteScalarAsync(ct) as string;
        string verifier = salt is null ? code : BackupVerifier(code, Convert.FromBase64String(salt));
        await using var backup = AccountSql.Command(db, """
            UPDATE dbo.backup_codes SET consumed=1 WHERE user_id=@id AND code COLLATE Latin1_General_100_BIN2=@verifier
              AND consumed=0 AND expired=0;
            """, tx, ("id", id), ("verifier", verifier));
        return await backup.ExecuteNonQueryAsync(ct) == 1;
    }

    // mfa/#authenticator_type.ts for type "backup". Same ticket as CompleteTotp (mfa on,
    // webauthn off), then one unexpired backup code is consumed. TOTP and a password are not codes,
    // and a wrong code still spends the ticket.
    private static async Task<IResult> CompleteBackup(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        var ticket = Text(body, "ticket", 128, true)!;
        var code = Text(body, "code", 16, true)!;
        var invalid = Error(400, 60008, "Invalid two-factor code.");
        if (!CurrentBackupTicket(ticket)) return invalid;
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var consume = AccountSql.Command(db, $"""
            DECLARE @out TABLE (id bigint, backup_code_salt nvarchar(max), undelete int);
            UPDATE u SET totp_last_ticket=NULL, data=JSON_MODIFY(data,'$.undelete_ticket',NULL)
            OUTPUT inserted.id, JSON_VALUE(inserted.data,'$.backup_code_salt'),
              CASE WHEN JSON_VALUE(deleted.data,'$.undelete_ticket')=@ticket THEN 1 ELSE 0 END INTO @out
            FROM dbo.users u
            WHERE totp_last_ticket=@ticket AND mfa_enabled=1 AND webauthn_enabled=0
              AND (disabled=0 AND deleted=0 OR JSON_VALUE(data,'$.undelete_ticket')=@ticket)
              AND (@verification=0 OR verified=1)
              AND {AgeVerification.SignInOpen}
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=u.id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            SELECT id, backup_code_salt, undelete FROM @out;
            """, tx, ("ticket", TicketHash(ticket)), ("verification", policy.Get("login_requireVerification", false)),
            ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(configuration, Ip(http))), ("fp", Fingerprint(http)));
        long id; string? salt; bool undelete;
        await using (var reader = await consume.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return invalid;
            id = reader.GetInt64(0);
            salt = reader.IsDBNull(1) ? null : reader.GetString(1);
            undelete = reader.GetInt32(2) == 1;
        }
        var normalized = new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToLowerInvariant();
        if (normalized.Length != 8 || !normalized.All(char.IsAsciiHexDigit) || !await ConsumeBackupOnly(db, tx, id, salt, normalized, ct))
        {
            await tx.CommitAsync(ct); // A failed attempt spends this challenge too. TOTP and passwords are not codes.
            return invalid;
        }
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

    private static bool CurrentBackupTicket(string ticket)
    {
        var pieces = ticket.Split('.');
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return pieces.Length == 2 && pieces[1].Length == 80
            && long.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out long issued)
            && issued <= now && issued >= now - 300;
    }

    // consumeBackupCode, without the TOTP branch UseFactor tries first.
    private static async Task<bool> ConsumeBackupOnly(SqlConnection db, SqlTransaction tx, long id, string? salt, string code, CancellationToken ct)
    {
        string verifier;
        try { verifier = salt is null ? code : BackupVerifier(code, Convert.FromBase64String(salt)); }
        catch (FormatException) { return false; }
        await using var backup = AccountSql.Command(db, """
            UPDATE dbo.backup_codes SET consumed=1 WHERE user_id=@id AND code COLLATE Latin1_General_100_BIN2=@verifier
              AND consumed=0 AND expired=0;
            """, tx, ("id", id), ("verifier", verifier));
        return await backup.ExecuteNonQueryAsync(ct) == 1;
    }

    private static async Task<IResult> EnableTotp(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions,
        SpacebarSnowflake snowflakes, IConfiguration configuration, CancellationToken ct)
    {
        string password = Text(body, "password", 72, true)!;
        string secret = Text(body, "secret", 128, true)!;
        string code = Text(body, "code", 6, true)!;
        long id = Me(http).UserId;
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        var count = policy.Get("security_mfaBackupCodeCount", 10);
        if (count is < 1 or > 100) throw new InvalidOperationException("Invalid security_mfaBackupCodeCount.");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var check = AccountSql.Command(db, """
            SELECT JSON_VALUE(data,'$.hash'),mfa_enabled,totp_secret FROM dbo.users WITH (UPDLOCK,HOLDLOCK)
            WHERE id=@id AND webauthn_enabled=0 AND disabled=0 AND deleted=0;
            """, tx, ("id", id));
        string? hash; bool mfaEnabled; string? existingSecret;
        await using (var reader = await check.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return Error(403, 60002, "Password-based account without MFA required.");
            hash = reader.IsDBNull(0) ? null : reader.GetString(0);
            mfaEnabled = reader.GetBoolean(1);
            existingSecret = reader.IsDBNull(2) ? null : reader.GetString(2);
        }
        // totp/enable.ts: already-enrolled and malformed-secret errors come before the code check.
        if (mfaEnabled && existingSecret is not null) return Error(400, 60001, "Two factor is already enabled.");
        if (!Matches(password, hash)) throw Field("password", "INVALID_PASSWORD", "Invalid password.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(secret, "^[A-Za-z2-7]{16,64}$"))
            return Error(400, 60005, "Invalid two-factor secret");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!ValidTotp(secret, code, now)) return Error(400, 60008, "Invalid two-factor code.");

        await using var set = AccountSql.Command(db, """
            UPDATE dbo.users SET mfa_enabled=1,totp_secret=@secret,totp_last_ticket=NULL,
              data=JSON_MODIFY(JSON_MODIFY(data,'$.legacy_disabled',CAST(1 AS bit)),'$.last_totp_step',@step) WHERE id=@id;
            DELETE FROM dbo.sessions WHERE user_id=@id;
            """, tx, ("secret", secret), ("step", now / 30), ("id", id));
        await set.ExecuteNonQueryAsync(ct);
        var codes = await ReplaceCodes(db, tx, id, count, sessions, snowflakes, ct);
        string token = await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        await tx.CommitAsync(ct);
        // totp/enable.ts -> restartOtherSessions -> revokeSessions -> revokeStaleE2eeDevices.
        await E2eeEndpoints.RevokeStaleE2eeDevices(db, id, http.RequestServices, ct);
        return Results.Json(new { token, backup_codes = codes });
    }

    private static async Task<IResult> DisableTotp(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, CancellationToken ct)
    {
        string code = Text(body, "code", 8, true)!;
        long id = Me(http).UserId;
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var lookup = AccountSql.Command(db, """
            SELECT totp_secret FROM dbo.users WITH (UPDLOCK,HOLDLOCK)
            WHERE id=@id AND mfa_enabled=1 AND disabled=0 AND deleted=0;
            """, tx, ("id", id));
        var secret = await lookup.ExecuteScalarAsync(ct) as string;
        if (secret is null) return Error(400, 60002, "Two factor is not enabled.");
        // A backup code is accepted too: UseFactor tries TOTP first, then the eight-hex code.
        if (!await UseFactor(db, tx, id, secret, code, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct))
            return Error(400, 60008, "Invalid two-factor code.");
        int keys;
        await using (var count = AccountSql.Command(db, "SELECT COUNT(*) FROM dbo.security_keys WHERE user_id=@id;", tx, ("id", id)))
            keys = Convert.ToInt32(await count.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        // totp/disable.ts keeps MFA on when security keys remain, clears the SMS flag, expires the
        // backup codes only when no key remains, and returns the caller's current token.
        await using var clear = AccountSql.Command(db, """
            UPDATE dbo.users SET mfa_enabled=CASE WHEN @keys>0 THEN 1 ELSE 0 END,flags=flags&~CONVERT(bigint,16),totp_secret=NULL,totp_last_ticket=NULL,
              data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.backup_code_salt',NULL),'$.backup_code_archive',NULL),'$.backup_challenge',NULL),'$.last_totp_step',NULL),'$.legacy_disabled',CAST(1 AS bit)),'$.sms_mfa_enabled',NULL)
            WHERE id=@id;
            UPDATE dbo.backup_codes SET expired=1 WHERE user_id=@id AND @keys=0;
            """, tx, ("id", id), ("keys", keys));
        await clear.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token = CurrentToken(http) });
    }

    private static string CurrentToken(HttpContext http) =>
        System.Text.RegularExpressions.Regex.Replace(http.Request.Headers.Authorization.ToString(), "^(Bot|Bearer) ", "");
}
