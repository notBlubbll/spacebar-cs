// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
// Auth extras harvested from discord-oss e9d908f3 / meowcord src/api/routes/auth/**.
//
// Every concrete method+path in this slice is already registered by Accounts/*.cs
// (fingerprint, location-metadata, instance-invite, conditional/{start,finish},
// passwordless/start, mfa/{totp,backup,sms,webauthn}, mfa/sms/send,
// verify/view-backup-codes-challenge, appeal). Re-registering any of them would create an
// ambiguous duplicate, so this hook only adds the one genuinely absent shape:
// POST /auth/mfa/:authenticator_type for authenticator types that have no dedicated route
// (upstream throws 60008 for "password" and for unknown types). The regex constraint excludes
// the four literal routes, so those keep winning regardless of registration order.
//
// auth/cap and auth/captcha are the instance's own captcha provider (meowcord/discord-oss
// localCap); they are already mounted and are not deepened here.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class ExtrasRegistration
{
    static partial void MapAuthExtras(WebApplication app) => AccountEndpoints.MapAuthExtrasRoutes(app);
}

public static partial class AccountEndpoints
{
    internal static void MapAuthExtrasRoutes(WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) => {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
        });
        // Literal /auth/mfa/{totp,backup,sms,webauthn} endpoints own those types.
        api.MapPost("/auth/mfa/{authenticatorType:regex(^(?!totp$|backup$|sms$|webauthn$).+$)}", CompleteMfaType);
    }

    // mfa/#authenticator_type.ts: read the login ticket, reject "password" explicitly, verify the
    // named factor, then issue the same session shape as the dedicated handlers.
    private static async Task<IResult> CompleteMfaType(string authenticatorType, JsonElement body, HttpContext http,
        SpacebarDatabase database, SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        var ticket = Text(body, "ticket", 128);
        var code = Text(body, "code", 16384);
        var invalidCode = Error(400, 60008, "Invalid two-factor code");
        var invalidTicket = Error(400, 60006, "Invalid two-factor auth ticket");
        // readTicket(undefined) is null upstream, so a missing ticket is the same 60006 as a bad one.
        if (ticket is null || !CurrentBackupTicket(ticket)) return invalidTicket;
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        long id; string? secret; bool disabled, deleted, mfaEnabled; long flags;
        await using (var lookup = AccountSql.Command(db, """
            SELECT id,totp_secret,disabled,deleted,mfa_enabled,flags FROM dbo.users WITH (UPDLOCK)
            WHERE totp_last_ticket=@hash;
            """, tx, ("hash", TicketHash(ticket))))
        await using (var reader = await lookup.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                await tx.CommitAsync(ct);
                return invalidTicket;
            }
            id = reader.GetInt64(0);
            secret = reader.IsDBNull(1) ? null : reader.GetString(1);
            disabled = reader.GetBoolean(2);
            deleted = reader.GetBoolean(3);
            mfaEnabled = reader.GetBoolean(4);
            flags = reader.GetInt64(5);
        }
        // mfa/#authenticator_type.ts: a password is never accepted through this route.
        if (authenticatorType == "password")
        {
            await tx.CommitAsync(ct);
            return invalidCode;
        }
        bool verified = false;
        if (code is not null)
        {
            if (authenticatorType == "totp" && mfaEnabled)
                verified = await UseFactor(db, tx, id, secret, code, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct);
            else if (authenticatorType == "backup")
            {
                await using var saltQuery = AccountSql.Command(db, "SELECT JSON_VALUE(data,'$.backup_code_salt') FROM dbo.users WHERE id=@id;", tx, ("id", id));
                var salt = await saltQuery.ExecuteScalarAsync(ct) as string;
                var normalized = new string(code.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToLowerInvariant();
                verified = await ConsumeBackupOnly(db, tx, id, salt, normalized, ct);
            }
        }
        if (!verified)
        {
            await tx.CommitAsync(ct);
            return invalidCode;
        }
        // A disabled staff account cannot finish a login (upstream isStaffDisabled).
        if ((disabled || deleted) && (flags & AdminAccess.StaffRights) != 0)
        {
            await tx.CommitAsync(ct);
            return invalidTicket;
        }
        await using (var clear = AccountSql.Command(db, "UPDATE dbo.users SET totp_last_ticket=NULL WHERE id=@id;", tx, ("id", id)))
            await clear.ExecuteNonQueryAsync(ct);
        var token = await sessions.IssueAsync(db, tx, id, Ip(http), ct);
        var settings = await ReadSettings(db, id, tx, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { user_id = AccountSql.Id(id), token, user_settings = new { locale = settings["locale"], theme = settings["theme"] } });
    }
}
