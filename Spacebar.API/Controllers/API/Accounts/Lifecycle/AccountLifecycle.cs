// SPDX-License-Identifier: AGPL-3.0-or-later
// Spacebar protocol: Copyright (C) Spacebar and Spacebar Contributors.
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private static void MapLifecycle(RouteGroupBuilder auth)
    {
        auth.MapPost("/users/@me/delete", DeleteSelf);
        auth.MapPost("/users/{userId:long}/delete", DeleteManagedUser);
        auth.MapPatch("/users/{userId:long}/profile", PatchOwnProfile);
    }

    private static Task<IResult> PatchOwnProfile(long userId, JsonElement body, HttpContext http, SpacebarDatabase database,
        SpacebarSessions sessions, IConfiguration config, SpacebarSnowflake snowflakes, CancellationToken ct) =>
        userId == Me(http).UserId ? PatchProfile(body, http, database, sessions, config, snowflakes, ct)
            : Task.FromResult(Error(403, 50001, "Missing Access"));

    private static Task<IResult> DeleteSelf(JsonElement? body, HttpContext http, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, CancellationToken ct) => DeleteAccount(null, body, http, database, snowflakes, ct);

    private static Task<IResult> DeleteManagedUser(long userId, JsonElement? body, HttpContext http, SpacebarDatabase database,
        SpacebarSnowflake snowflakes, CancellationToken ct) => DeleteAccount(userId, body, http, database, snowflakes, ct);

    private static async Task<IResult> DeleteAccount(long? managedTarget, JsonElement? body, HttpContext http,
        SpacebarDatabase database, SpacebarSnowflake snowflakes, CancellationToken ct)
    {
        var actor = Me(http);
        long target = managedTarget ?? actor.UserId;
        bool managed = managedTarget.HasValue;
        const long manageUsersOrOperator = (1L << 7) | 1L;
        if (managed && (actor.Rights & manageUsersOrOperator) == 0) return MissingManageUsers();
        if (managed && target == actor.UserId) return Error(403, 50013, "Use /users/@me/delete to delete your own account.");

        string? password = null, reason = null;
        bool persistBan = managed;
        if (body is JsonElement form && form.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            Object(form);
            if (!managed) password = Text(form, "password", 72);
            else
            {
                reason = Text(form, "reason", int.MaxValue);
                if (form.TryGetProperty("persistInstanceBan", out _)) persistBan = Flag(form, "persistInstanceBan");
            }
        }

        bool mfaRequired = false;
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // The filter verified the signature. Lock the live session and rights until the deletion commits:
        // permission changes, password rotation, logout and instance bans must serialize with this action.
        await using (var cmd = AccountSql.Command(db, """
            SELECT u.rights, CASE WHEN @managed=0 THEN u.data END, CASE WHEN @managed=0 THEN u.mfa_enabled ELSE 0 END
            FROM dbo.users u WITH (UPDLOCK) JOIN dbo.sessions s ON s.user_id=u.id
            WHERE u.id=@actor AND u.disabled=0 AND u.deleted=0 AND s.session_id=@session AND s.is_admin_session=0
              AND DATEDIFF_BIG(second,'19700101',TRY_CONVERT(datetimeoffset,JSON_VALUE(u.data,'$.valid_tokens_since'))) <= @iat
              AND NOT EXISTS (SELECT 1 FROM dbo.instance_bans WHERE is_allowlisted=0 AND (user_id=@actor OR ip_address=@ip OR ip_address=@ipHash OR fingerprint=@fp));
            """, tx, ("actor", actor.UserId), ("session", actor.DeviceId), ("iat", actor.IssuedAt.ToUnixTimeSeconds()),
                ("managed", managed), ("ip", Ip(http)), ("ipHash", IpIdentity.Hash(http.RequestServices.GetRequiredService<IConfiguration>(), Ip(http))), ("fp", Fingerprint(http))))
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct)) return SpacebarHttp.Unauthenticated(http.Request);
            if (managed && (reader.GetInt64(0) & manageUsersOrOperator) == 0) return MissingManageUsers();
            if (!managed)
            {
                using var credentials = JsonDocument.Parse(reader.GetString(1));
                var data = credentials.RootElement;
                if (data.ValueKind != JsonValueKind.Object || data.TryGetProperty("hash", out var hash) && hash.ValueKind != JsonValueKind.Null &&
                    (hash.ValueKind != JsonValueKind.String || !Matches(password, hash.GetString())))
                    return Error(400, 50018, "Password does not match.");
                mfaRequired = !reader.IsDBNull(2) && Convert.ToInt32(reader.GetValue(2), System.Globalization.CultureInfo.InvariantCulture) != 0;
            }
        }
        // requireAccountPassword: an MFA-enabled account also needs a recent mfa_verified ticket.
        // Checked after the reader closes: the ticket lookup runs SQL on the same connection.
        if (mfaRequired && !await HasRecentMfa(db, tx, http, actor.UserId, ct))
            return Error(401, 60003, "Two factor is required for this operation");

        var user = await ReadUser(db, target, false, tx, ct);
        var notices = new List<(long Recipient, string Event, object Data)>();
        try
        {
            await using var delete = AccountSql.Command(db, DeleteAccountSql, tx, ("target", target), ("managed", managed),
                ("persistBan", persistBan), ("banId", snowflakes.Next()), ("reason", reason ?? "<legacy instance ban API - no reason specified>"));
            await using var rows = await delete.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                string id = AccountSql.Id(rows.GetInt64(1));
                string name = rows.GetString(2);
                object data = name switch
                {
                    "GUILD_MEMBER_REMOVE" => new { guild_id = id, user },
                    "CHANNEL_RECIPIENT_REMOVE" => new { channel_id = id, user },
                    "CHANNEL_DELETE" => new { id, type = rows.GetInt32(3) },
                    _ => throw new InvalidDataException("Unexpected deletion event: " + name)
                };
                notices.Add((rows.GetInt64(0), name, data));
            }
        }
        catch (SqlException ex) when (ex.Number == 51001) { return Error(400, 40011, "You must transfer ownership of any owned servers before deleting your account."); }
        catch (SqlException ex) when (ex.Number == 51002) { return Error(409, 0, "Transfer ownership of the team or application before deleting this account."); }
        catch (SqlException ex) when (ex.Number == 51003) { return Error(409, 0, "The guild has members but no eligible successor."); }
        catch (SqlException ex) when (ex.Number == 547) { return Error(409, 0, "Other resources still reference this account. No changes were committed."); }

        await tx.CommitAsync(ct);
        // delete.ts -> revokeSessions -> revokeStaleE2eeDevices (self and managed deletion).
        await E2eeEndpoints.RevokeStaleE2eeDevices(db, target, http.RequestServices, ct);
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        foreach (var (recipient, name, data) in notices) events.PublishToUser(recipient, name, data);
        var removed = new { user_id = AccountSql.Id(target) };
        // A queued dispatch wakes active sockets; GatewayConnection revalidates the revoked session before delivery.
        events.PublishToUser(target, "USER_DELETE", removed);
        if (managed) events.PublishToUser(actor.UserId, "USER_DELETE", removed);
        return Results.NoContent();
    }

    private static IResult MissingManageUsers() => Error(403, 50013, "You lack rights to perform that action (MANAGE_USERS)");
}
