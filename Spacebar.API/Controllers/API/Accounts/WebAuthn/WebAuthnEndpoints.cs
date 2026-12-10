// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private const string RegistrationPath = "$.webauthn_registration";
    private const string AssertionPath = "$.webauthn_login";

    private static void MapWebAuthn(RouteGroupBuilder api, RouteGroupBuilder auth)
    {
        const string credentials = "/users/@me/mfa/webauthn/credentials";
        api.MapPost("/auth/mfa/webauthn", CompleteWebAuthn);
        auth.MapGet(credentials, ListWebAuthnKeys);
        auth.MapPost(credentials, RegisterWebAuthnKey);
        auth.MapDelete(credentials + "/{keyId:long}", DeleteWebAuthnKey);
    }

    private static IResult InvalidWebAuthn() => Error(400, 60008, "Invalid or expired security key challenge.");

    // Called after the password, login policy and account state have been checked under the user-row lock.
    private static async Task<IResult> StartWebAuthn(SqlConnection db, SqlTransaction tx, long id, HttpContext http, bool totp, bool sms, bool undelete, CancellationToken ct)
    {
        var rp = WebAuthnParty.From(http);
        using var store = new WebAuthnStore(db, tx, id, ct);
        using var manager = store.Manager(http);
        var options = await rp.Handler(manager).MakeRequestOptionsAsync(AccountSql.Id(id), http);
        var webauthn = SpacebarOptions(options.RequestOptionsJson, false);
        var ticket = await SaveWebAuthnState(db, tx, id, rp, options.AssertionState, null, ct);
        // Only restore after the assertion verifies (mfa/#authenticator_type.ts).
        if (undelete)
        {
            await using var mark = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.undelete_ticket',@ticket) WHERE id=@id;", tx, ("ticket", TicketHash(ticket)), ("id", id));
            await mark.ExecuteNonQueryAsync(ct);
        }
        // mfa.ts loginMfaResponse: the client picks the challenge form from these flags.
        return Results.Json(new {
            user_id = AccountSql.Id(id), token = (string?)null, mfa = true, sms, totp, backup = true,
            webauthn, ticket, login_instance_id = Guid.NewGuid().ToString()
        });
    }

    private static async Task<string> SaveWebAuthnState(SqlConnection db, SqlTransaction tx, long id, WebAuthnParty rp,
        string? state, string? device, CancellationToken ct, string? ticket = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(state);
        ticket ??= AccountSql.Id(id) + "." + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await using var save = AccountSql.Command(db, """
            UPDATE dbo.users SET data=JSON_MODIFY(data,@path,JSON_QUERY((SELECT @hash AS ticket, @device AS device,
              @rp AS rp, @origin AS origin, DATEADD(minute,5,SYSUTCDATETIME()) AS expires, JSON_QUERY(@state) AS state
              FOR JSON PATH, WITHOUT_ARRAY_WRAPPER))),
              totp_last_ticket=CASE WHEN @device IS NULL THEN @hash ELSE totp_last_ticket END WHERE id=@id;
            """, tx, ("path", device is null ? AssertionPath : RegistrationPath), ("id", id), ("hash", TicketHash(ticket)),
            ("device", device), ("rp", rp.Id), ("origin", rp.Origin), ("state", state));
        await save.ExecuteNonQueryAsync(ct);
        return ticket;
    }

    private static long WebAuthnTicketUser(string ticket)
    {
        int dot = ticket.IndexOf('.');
        if (dot <= 0 || ticket.Length != dot + 44 || !long.TryParse(ticket.AsSpan(0, dot), NumberStyles.None,
            CultureInfo.InvariantCulture, out long user) || user <= 0) return 0;
        return user;
    }

    private static async Task<string?> TakeWebAuthnState(SqlConnection db, SqlTransaction tx, long id, string ticket,
        WebAuthnParty rp, string? device, bool verification, HttpContext http, CancellationToken ct)
    {
        var path = device is null ? AssertionPath : RegistrationPath;
        await using var take = AccountSql.Command(db, """
            DECLARE @out TABLE (state nvarchar(max));
            UPDATE u SET data=JSON_MODIFY(data,@path,NULL),
              totp_last_ticket=CASE WHEN @device IS NULL THEN NULL ELSE totp_last_ticket END
            OUTPUT JSON_QUERY(deleted.data,@statePath) INTO @out FROM dbo.users u
            WHERE id=@id AND (disabled=0 AND deleted=0 OR (@device IS NULL AND JSON_VALUE(data,'$.undelete_ticket')=@hash))
              AND (@verification=0 OR verified=1)
              AND JSON_VALUE(data,@hashPath) COLLATE Latin1_General_100_BIN2=@hash
              AND JSON_VALUE(data,@rpPath) COLLATE Latin1_General_100_BIN2=@rp
              AND JSON_VALUE(data,@originPath) COLLATE Latin1_General_100_BIN2=@origin
              AND TRY_CONVERT(datetime2,JSON_VALUE(data,@expiryPath))>SYSUTCDATETIME()
              AND ((@device IS NULL AND webauthn_enabled=1 AND totp_last_ticket=@hash) OR JSON_VALUE(data,@devicePath)=@device)
              AND NOT EXISTS(SELECT 1 FROM dbo.instance_bans WITH (HOLDLOCK) WHERE is_allowlisted=0 AND (user_id=@id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            SELECT state FROM @out;
            """, tx, ("id", id), ("hash", TicketHash(ticket)), ("path", path), ("hashPath", path + ".ticket"), ("statePath", path + ".state"),
            ("devicePath", path + ".device"), ("rpPath", path + ".rp"), ("originPath", path + ".origin"), ("expiryPath", path + ".expires"),
            ("device", device), ("rp", rp.Id), ("origin", rp.Origin), ("verification", verification), ("ip", Ip(http)),
            ("ipHash", IpIdentity.Hash(http.RequestServices.GetRequiredService<IConfiguration>(), Ip(http))), ("fp", Fingerprint(http)));
        return await take.ExecuteScalarAsync(ct) as string;
    }

    private static async Task<IResult> CompleteWebAuthn(JsonElement body, HttpContext http, SpacebarDatabase database,
        SpacebarSessions sessions, IConfiguration configuration, CancellationToken ct)
    {
        var ticket = Text(body, "ticket", 128, true)!;
        var code = Text(body, "code", 65536, true)!;
        long id = WebAuthnTicketUser(ticket);
        if (id == 0) return InvalidWebAuthn();
        var rp = WebAuthnParty.From(http);
        await using var db = await database.OpenAsync(ct);
        var policy = await Policy.Read(db, configuration, ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var state = await TakeWebAuthnState(db, tx, id, ticket, rp, null, policy.Get("login_requireVerification", false), http, ct);
        if (state is null) return InvalidWebAuthn();
        using var store = new WebAuthnStore(db, tx, id, ct);
        var assertion = WebAuthnCredential.Parse(code, false);
        if (assertion is not null && await store.LoadAssertionKey(assertion))
        {
            using var manager = store.Manager(http);
            var verified = await rp.Handler(manager).PerformAssertionAsync(new PasskeyAssertionContext {
                AssertionState = state, CredentialJson = assertion.Json.ToJsonString(), HttpContext = http
            });
            if (verified.Succeeded && verified.User == AccountSql.Id(id))
            {
                await store.SaveAssertion(verified.Passkey);
                // Undelete restore, only after the assertion proved the factor.
                await using (var marker = AccountSql.Command(db, "SELECT CASE WHEN JSON_VALUE(data,'$.undelete_ticket')=@h THEN 1 ELSE 0 END FROM dbo.users WHERE id=@id;", tx, ("h", TicketHash(ticket)), ("id", id)))
                if (Convert.ToInt32(await marker.ExecuteScalarAsync(ct) ?? 0) == 1)
                {
                    await using var restore = AccountSql.Command(db, "UPDATE dbo.users SET disabled=0,deleted=0,data=JSON_MODIFY(data,'$.undelete_ticket',NULL) WHERE id=@id;", tx, ("id", id));
                    await restore.ExecuteNonQueryAsync(ct);
                }
                var token = await sessions.IssueAsync(db, tx, id, Ip(http), ct);
                var settings = await ReadSettings(db, id, tx, ct);
                await tx.CommitAsync(ct);
                return Results.Json(new { token, user_settings = settings });
            }
        }
        await using (var clear = AccountSql.Command(db, "UPDATE dbo.users SET data=JSON_MODIFY(data,'$.undelete_ticket',NULL) WHERE id=@id AND JSON_VALUE(data,'$.undelete_ticket')=@h;", tx, ("id", id), ("h", TicketHash(ticket))))
            await clear.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct); // Failed proofs also spend the matching ticket.
        return InvalidWebAuthn();
    }

    private static async Task<IResult> ListWebAuthnKeys(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, "SELECT id,name FROM dbo.security_keys WHERE user_id=@id ORDER BY id;", null, ("id", Me(http).UserId));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var keys = new List<object>();
        while (await reader.ReadAsync(ct)) keys.Add(new { id = AccountSql.Id(reader.GetInt64(0)), name = reader.GetString(1) });
        return Results.Json(keys);
    }

    private sealed record WebAuthnAccount(string Username, string? Hash);

    private static async Task<WebAuthnAccount?> LockWebAuthnAccount(SqlConnection db, SqlTransaction tx, HttpContext http, CancellationToken ct)
    {
        var me = Me(http);
        await using var cmd = AccountSql.Command(db, """
            SELECT username,JSON_VALUE(data,'$.hash') FROM dbo.users WITH (UPDLOCK,HOLDLOCK)
            WHERE id=@id AND deleted=0 AND disabled=0
              AND DATEDIFF_BIG(second,'19700101',TRY_CONVERT(datetimeoffset,JSON_VALUE(data,'$.valid_tokens_since')))<=@iat
              AND (@legacy=0 OR JSON_PATH_EXISTS(data,'$.legacy_disabled')=0)
              AND EXISTS(SELECT 1 FROM dbo.sessions WITH (HOLDLOCK) WHERE user_id=@id AND session_id=@device AND is_admin_session=0)
              AND NOT EXISTS(SELECT 1 FROM dbo.instance_bans WITH (HOLDLOCK) WHERE is_allowlisted=0 AND (user_id=@id OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            """, tx, ("id", me.UserId), ("device", me.DeviceId), ("iat", me.IssuedAt.ToUnixTimeSeconds()),
            ("legacy", me.DeviceId.StartsWith("legacy_", StringComparison.Ordinal)), ("ip", Ip(http)),
            ("ipHash", IpIdentity.Hash(http.RequestServices.GetRequiredService<IConfiguration>(), Ip(http))), ("fp", Fingerprint(http)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)) : null;
    }

    private static async Task<IResult> RegisterWebAuthnKey(JsonElement body, HttpContext http, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        Object(body);
        var me = Me(http);
        var rp = WebAuthnParty.From(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var account = await LockWebAuthnAccount(db, tx, http, ct);
        if (account is null) return SpacebarHttp.Unauthenticated(http.Request);
        using var store = new WebAuthnStore(db, tx, me.UserId, ct);
        using var manager = store.Manager(http);
        var handler = rp.Handler(manager);
        if (body.TryGetProperty("password", out _))
        {
            if (!Matches(Text(body, "password", 72, true), account.Hash)) throw Field("password", "INVALID_PASSWORD", "Invalid password.");
            var options = await handler.MakeCreationOptionsAsync(new PasskeyUserEntity {
                Id = AccountSql.Id(me.UserId), Name = account.Username, DisplayName = account.Username
            }, http);
            var challenge = SpacebarOptions(options.CreationOptionsJson, true);
            var ticket = await SaveWebAuthnState(db, tx, me.UserId, rp, options.AttestationState, me.DeviceId, ct);
            await tx.CommitAsync(ct);
            return Results.Json(new { ticket, challenge });
        }
        var name = Text(body, "name", 100, true)!.Trim();
        if (name.Length == 0 || name.Any(char.IsControl)) throw Field("name", "BASE_TYPE_INVALID", "Expected a security key name.");
        var json = Text(body, "credential", 65536, true)!;
        var proofTicket = Text(body, "ticket", 128, true)!;
        if (WebAuthnTicketUser(proofTicket) != me.UserId) return InvalidWebAuthn();
        var state = await TakeWebAuthnState(db, tx, me.UserId, proofTicket, rp, me.DeviceId, false, http, ct);
        if (state is null) return InvalidWebAuthn();
        var credential = WebAuthnCredential.Parse(json, true);
        if (credential is not null)
        {
            var verified = await handler.PerformAttestationAsync(new PasskeyAttestationContext {
                AttestationState = state, CredentialJson = credential.Json.ToJsonString(), HttpContext = http
            });
            if (verified.Succeeded && verified.UserEntity.Id == AccountSql.Id(me.UserId) && WebAuthnKeys.ToPem(verified.Passkey.PublicKey) is string pem)
            {
                long row = snowflakes.Next();
                await using var insert = AccountSql.Command(db, """
                    INSERT dbo.security_keys (id,user_id,key_id,public_key,counter,name) VALUES (@row,@id,@key,@pem,@counter,@name);
                    """, tx, ("row", row), ("id", me.UserId), ("key", Convert.ToBase64String(verified.Passkey.CredentialId)),
                    ("pem", pem), ("counter", unchecked((int)verified.Passkey.SignCount)), ("name", name));
                await insert.ExecuteNonQueryAsync(ct);
                await WebAuthnKeysChanged(db, tx, me, row, verified.Passkey.IsBackupEligible, ct);
                var created = AuthenticatorPayload(row, name, Convert.ToBase64String(verified.Passkey.CredentialId));
                await tx.CommitAsync(ct);
                // credentials/index.ts: emitUserEvent(AUTHENTICATOR_CREATE, serializeAuthenticator(key)).
                http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(me.UserId, "AUTHENTICATOR_CREATE", created);
                return Results.Json(new { id = AccountSql.Id(row), name });
            }
        }
        await tx.CommitAsync(ct);
        return InvalidWebAuthn();
    }

    private static async Task<IResult> DeleteWebAuthnKey(long keyId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        if (await LockWebAuthnAccount(db, tx, http, ct) is null) return SpacebarHttp.Unauthenticated(http.Request);
        await using var delete = AccountSql.Command(db, """
            DELETE dbo.security_keys OUTPUT deleted.name,deleted.key_id WHERE id=@key AND user_id=@id;
            """, tx, ("id", me.UserId), ("key", keyId));
        string? name = null, credentialId = null;
        await using (var reader = await delete.ExecuteReaderAsync(ct))
            if (await reader.ReadAsync(ct)) { name = reader.GetString(0); credentialId = reader.GetString(1); }
        if (credentialId is not null)
        {
            await WebAuthnKeysChanged(db, tx, me, keyId, null, ct);
            await tx.CommitAsync(ct);
            // credentials/#key_id/index.ts: AUTHENTICATOR_DELETE with the route id overriding the
            // serialized numeric id (both are the same snowflake string).
            var payload = AuthenticatorPayload(keyId, name ?? "", credentialId);
            http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(me.UserId, "AUTHENTICATOR_DELETE", payload);
            return Results.NoContent();
        }
        await tx.CommitAsync(ct);
        return Results.NoContent();
    }

    private static object AuthenticatorPayload(long row, string name, string keyIdBase64) => new {
        id = AccountSql.Id(row), type = 1, name, last_used = (string?)null,
        cred_id = WebEncoders.Base64UrlEncode(Convert.FromBase64String(keyIdBase64))
    };

    private static string WebAuthnMetadata(long row) => "$.webauthn_key_" + AccountSql.Id(row);

    private static async Task WebAuthnKeysChanged(SqlConnection db, SqlTransaction tx, SpacebarSessions.Identity me, long row, bool? backupEligible, CancellationToken ct)
    {
        // The management response has no replacement token. Retain the performing v3 device; legacy tokens cannot be rotated in place.
        await using var update = AccountSql.Command(db, """
            UPDATE dbo.users SET webauthn_enabled=CASE WHEN EXISTS(SELECT 1 FROM dbo.security_keys WHERE user_id=@id) THEN 1 ELSE 0 END,
              totp_last_ticket=NULL, data=JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(data,'$.webauthn_login',NULL),
              '$.webauthn_registration',NULL),'$.legacy_disabled',CAST(1 AS bit)),@keyPath,@metadata) WHERE id=@id;
            DELETE dbo.sessions WHERE user_id=@id AND (session_id<>@device OR @legacy=1);
            """, tx, ("id", me.UserId), ("device", me.DeviceId), ("legacy", me.DeviceId.StartsWith("legacy_", StringComparison.Ordinal)), ("keyPath", WebAuthnMetadata(row)),
            ("metadata", backupEligible is null ? null : backupEligible.Value ? "native:be" : "native:single"));
        await update.ExecuteNonQueryAsync(ct);
    }
}
