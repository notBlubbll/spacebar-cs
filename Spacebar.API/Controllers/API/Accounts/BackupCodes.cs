// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    // discord-oss serializeBackupCodes: {user_id, code, consumed}.
    private sealed record BackupCodeView(string user_id, string code, bool consumed);
    private sealed record BackupEmailChallenge(string Device, string Address, string View, string Regenerate, long Expires);

    private static async Task<List<BackupCodeView>> ReplaceCodes(SqlConnection db, SqlTransaction tx, long id, int count, SpacebarSessions sessions, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        if (count is < 1 or > 100) throw new InvalidOperationException("Invalid security_mfaBackupCodeCount.");
        var codes = new HashSet<string>(StringComparer.Ordinal);
        while (codes.Count < count) codes.Add(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)));
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        var codesById = codes.ToDictionary(_ => snowflakes.Next(), c => c);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = JsonSerializer.SerializeToUtf8Bytes(codesById);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        var key = sessions.DeriveBackupProtectionKey();
        try
        {
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plain, cipher, tag, Encoding.ASCII.GetBytes(AccountSql.Id(id)));
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
        // Sealed display copies are only opened after a fresh password or emailed challenge. Login uses the slow verifiers instead.
        await using var expire = AccountSql.Command(db, """
            UPDATE dbo.users SET data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.backup_code_salt',@salt),'$.backup_code_archive',@sealed),'$.backup_challenge',NULL) WHERE id=@id;
            UPDATE dbo.backup_codes SET expired=1 WHERE user_id=@id AND expired=0;
            """, tx, ("salt", Convert.ToBase64String(salt)), ("sealed", Convert.ToBase64String([.. nonce, .. tag, .. cipher])), ("id", id));
        await expire.ExecuteNonQueryAsync(ct);
        foreach (var (row, code) in codesById)
        {
            await using var add = AccountSql.Command(db, "INSERT dbo.backup_codes (id,user_id,code,expired,consumed) VALUES (@row,@id,@verifier,0,0);",
                tx, ("row", row), ("id", id), ("verifier", BackupVerifier(code, salt)));
            await add.ExecuteNonQueryAsync(ct);
        }
        return codes.Select(c => new BackupCodeView(AccountSql.Id(id), c, false)).ToList();
    }

    private static async Task<List<BackupCodeView>> ReadCodes(SqlConnection db, SqlTransaction tx, long id, SpacebarSessions sessions, CancellationToken ct)
    {
        // OPENJSON WITH nvarchar(max) also supports instances which configured more codes than fit in JSON_VALUE's 4000 characters.
        await using var query = AccountSql.Command(db, "SELECT a.archive FROM dbo.users u CROSS APPLY OPENJSON(u.data) WITH (archive nvarchar(max) '$.backup_code_archive') a WHERE u.id=@id;", tx, ("id", id));
        Dictionary<long, string>? clear = null;
        if (await query.ExecuteScalarAsync(ct) is string envelope)
        {
            var key = sessions.DeriveBackupProtectionKey();
            try
            {
                var blob = Convert.FromBase64String(envelope);
                if (blob.Length < 28) throw new CryptographicException();
                using var aes = new AesGcm(key, 16);
                var plain = new byte[blob.Length - 28];
                try
                {
                    aes.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), plain, Encoding.ASCII.GetBytes(AccountSql.Id(id)));
                    clear = JsonSerializer.Deserialize<Dictionary<long, string>>(plain);
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            catch (Exception e) when (e is CryptographicException or FormatException or JsonException) { throw RegenerateRequired(); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        // Plain ordered read on the caller's connection and transaction.
        List<(long Id, string Code, bool Consumed)> rows;
        await using (var ef = EfAccountReads.Bound(db, tx))
            rows = await EfAccountReads.ActiveBackupCodes(ef, id, ct);
        var list = new List<BackupCodeView>();
        foreach (var (rowId, stored, consumed) in rows)
        {
            string code = clear?.GetValueOrDefault(rowId) ?? stored;
            if (code.Length != 8 || !code.All(char.IsAsciiHexDigit)) throw RegenerateRequired();
            list.Add(new(AccountSql.Id(id), code, consumed));
        }
        return list;
    }
    private static AccountError RegenerateRequired() => new(Error(409, 0, "These backup codes cannot be displayed. Regenerate them to receive a new set."));

    private static async Task<(string Email, string? Hash)> LockMfaUser(SqlConnection db, SqlTransaction tx, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT email,JSON_VALUE(data,'$.hash') FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND (mfa_enabled=1 OR webauthn_enabled=1) AND disabled=0 AND deleted=0;", tx, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new AccountError(Error(400, 60003, "Two-factor authentication is required."));
        return (reader.IsDBNull(0) ? "" : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static async Task<IResult> PasswordBackupCodes(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, SpacebarSnowflake snowflakes, IConfiguration config, CancellationToken ct)
    {
        var password = Text(body, "password", 72, true);
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var user = await LockMfaUser(db, tx, me.UserId, ct);
        if (!Matches(password, user.Hash)) throw Field("password", "INVALID_PASSWORD", "Invalid password.");
        // codes.ts calls requireMfa after the password: an MFA-enabled caller needs a recent
        // mfa_verified ticket (header or cookie), not just the password.
        if (!await HasRecentMfa(db, tx, http, me.UserId, ct))
            throw new AccountError(Error(401, 60003, "Two factor is required for this operation"));
        var codes = Flag(body, "regenerate") ? await ReplaceCodes(db, tx, me.UserId, policy.Get("security_mfaBackupCodeCount", 10), sessions, snowflakes, ct) : await ReadCodes(db, tx, me.UserId, sessions, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { backup_codes = codes });
    }

    // mfa.ts hasRecentMfa: X-Discord-MFA-Authorization, else the __Secure-recent_mfa cookie,
    // must be a live mfa_verified ticket whose uid is the caller.
    private static async Task<bool> HasRecentMfa(SqlConnection db, SqlTransaction tx, HttpContext http, long id, CancellationToken ct)
    {
        string token = http.Request.Headers["X-Discord-MFA-Authorization"].ToString();
        if (token.Length == 0 && http.Request.Headers.Cookie.ToString() is string cookie && cookie.Length > 0)
            foreach (var part in cookie.Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (part.StartsWith("__Secure-recent_mfa=", StringComparison.Ordinal))
                    token = part["__Secure-recent_mfa=".Length..];
        if (token.Length == 0) return false;
        var secret = await SignedTicket.Secret(db, tx, "security_accountTicketKey", ct);
        var claims = SignedTicket.Read(secret, "mfa_verified", token);
        return claims is not null && claims.TryGetValue("uid", out var uid) && uid == AccountSql.Id(id);
    }

    // view-backup-codes-challenge.ts only reads the caller's own email/hash: it does not require MFA to
    // be enabled. The challenge is protected by the password plus the account's authenticated session.
    private static async Task<(string Email, string? Hash)> LockAccount(SqlConnection db, SqlTransaction tx, long id, CancellationToken ct)
    {
        await using var cmd = AccountSql.Command(db, "SELECT email,JSON_VALUE(data,'$.hash') FROM dbo.users WITH (UPDLOCK,HOLDLOCK) WHERE id=@id AND disabled=0 AND deleted=0;", tx, ("id", id));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new AccountError(Error(404, 10013, "Unknown User"));
        return (reader.IsDBNull(0) ? "" : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static async Task<IResult> BackupChallenge(JsonElement body, HttpContext http, SpacebarDatabase database, IConfiguration config, CancellationToken ct)
    {
        string? password = Text(body, "password", 72, true);
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var user = await LockAccount(db, tx, me.UserId, ct);
        if (!Matches(password, user.Hash)) throw Field("password", "INVALID_PASSWORD", "Invalid password.");
        string nonce = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        string regen = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        string code = RandomNumberGenerator.GetInt32(100_000_000).ToString("D8", CultureInfo.InvariantCulture);
        var ticket = new BackupEmailChallenge(me.DeviceId, user.Email, TicketHash(nonce + ":" + code), TicketHash(regen + ":" + code), DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds());
        await using var save = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.backup_challenge',JSON_QUERY(@ticket)) WHERE id=@id;", tx, ("id", me.UserId), ("ticket", JsonSerializer.Serialize(ticket)));
        await save.ExecuteNonQueryAsync(ct);
        // Upstream only logs when email delivery is unavailable; the nonces are still returned so the
        // client can show the same challenge screen.
        try
        {
            if (string.IsNullOrEmpty(user.Email)) throw Unavailable("Email delivery");
            var mailer = await AccountMailer.Open(db, tx, config, ct);
            await mailer.Send(user.Email, "Confirm access to Spacebar backup codes", "Your five-minute verification code is: " + code, ct);
        }
        catch (Exception e) when (e is AccountError or InvalidOperationException)
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Spacebar.Accounts").LogWarning(
                "[Email] Skipped backup codes verification delivery for user {UserId}: email delivery is unavailable ({Reason})", me.UserId, e.Message);
        }
        await tx.CommitAsync(ct);
        return Results.Json(new { nonce, regenerate_nonce = regen });
    }

    private static async Task<IResult> VerifyBackupChallenge(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarSessions sessions, SpacebarSnowflake snowflakes, IConfiguration config, CancellationToken ct)
    {
        string? nonce = Text(body, "nonce", 128, true), code = Text(body, "key", 16, true);
        bool regenerate = Flag(body, "regenerate");
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, config, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var user = await LockAccount(db, tx, me.UserId, ct);
        await using var take = AccountSql.Command(db, "DECLARE @out TABLE (challenge nvarchar(max)); UPDATE dbo.users SET data=JSON_MODIFY(data,'$.backup_challenge',NULL) OUTPUT JSON_QUERY(deleted.data,'$.backup_challenge') INTO @out WHERE id=@id AND JSON_VALUE(data,'$.backup_challenge.Device')=@device; SELECT challenge FROM @out;", tx, ("id", me.UserId), ("device", me.DeviceId));
        var ticket = await take.ExecuteScalarAsync(ct) is string json ? JsonSerializer.Deserialize<BackupEmailChallenge>(json) : null;
        if (ticket is null || ticket.Address != user.Email || ticket.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(regenerate ? ticket.Regenerate : ticket.View), Encoding.ASCII.GetBytes(TicketHash(nonce + ":" + code))))
        {
            await tx.CommitAsync(ct);
            return Error(400, 60008, "Invalid or expired verification code.");
        }
        var codes = regenerate ? await ReplaceCodes(db, tx, me.UserId, policy.Get("security_mfaBackupCodeCount", 10), sessions, snowflakes, ct) : await ReadCodes(db, tx, me.UserId, sessions, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { backup_codes = codes });
    }
}
