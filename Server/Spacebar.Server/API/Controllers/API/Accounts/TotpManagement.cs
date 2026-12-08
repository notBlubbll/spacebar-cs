// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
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

    private static async Task<IResult> EnableTotp(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions,
        SpacebarSnowflake snowflakes, IConfiguration configuration, CancellationToken ct)
    {
        string password = Text(body, "password", 72, true)!;
        string secret = Text(body, "secret", 128, true)!;
        string code = Text(body, "code", 6, true)!;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!ValidTotp(secret, code, now)) return Error(400, 60008, "Invalid two-factor code.");
        long id = Me(http).UserId;
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        var count = policy.Get("security_mfaBackupCodeCount", 10);
        if (count is < 1 or > 100) throw new InvalidOperationException("Invalid security_mfaBackupCodeCount.");
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var check = AccountSql.Command(db, """
            SELECT JSON_VALUE(data,'$.hash') FROM dbo.users WITH (UPDLOCK,HOLDLOCK)
            WHERE id=@id AND mfa_enabled=0 AND webauthn_enabled=0 AND disabled=0 AND deleted=0;
            """, tx, ("id", id));
        if (await check.ExecuteScalarAsync(ct) is not string hash) return Error(403, 60002, "Password-based account without MFA required.");
        if (!Matches(password, hash)) throw Field("password", "INVALID_PASSWORD", "Invalid password.");

        await using var set = AccountSql.Command(db, """
            UPDATE dbo.users SET mfa_enabled=1,totp_secret=@secret,totp_last_ticket=NULL,
              data=JSON_MODIFY(JSON_MODIFY(data,'$.legacy_disabled',CAST(1 AS bit)),'$.last_totp_step',@step) WHERE id=@id;
            DELETE FROM dbo.sessions WHERE user_id=@id;
            """, tx, ("secret", secret), ("step", now / 30), ("id", id));
        await set.ExecuteNonQueryAsync(ct);
        var codes = await ReplaceCodes(db, tx, id, count, sessions, snowflakes, ct);
        string token = await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        await tx.CommitAsync(ct);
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
            WHERE id=@id AND mfa_enabled=1 AND webauthn_enabled=0 AND disabled=0 AND deleted=0;
            """, tx, ("id", id));
        var secret = await lookup.ExecuteScalarAsync(ct);
        if (secret is null || !await UseFactor(db, tx, id, secret as string, code, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct))
            return Error(400, 60008, "Invalid two-factor code.");
        await using var clear = AccountSql.Command(db, """
            UPDATE dbo.users SET mfa_enabled=0,totp_secret=NULL,totp_last_ticket=NULL,
              data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.backup_code_salt',NULL),'$.backup_code_archive',NULL),'$.backup_challenge',NULL),'$.last_totp_step',NULL),'$.legacy_disabled',CAST(1 AS bit)) WHERE id=@id;
            UPDATE dbo.backup_codes SET expired=1 WHERE user_id=@id;
            DELETE FROM dbo.sessions WHERE user_id=@id;
            """, tx, ("id", id));
        await clear.ExecuteNonQueryAsync(ct);
        string token = await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token });
    }
}
