// SPDX-License-Identifier: AGPL-3.0-or-later
// Port of discord-oss 5ca66ac3 src/api/routes/users/@me/notification-settings.ts (modern category-based
// notification prefs proto, stored in the shared account_preferences JSON blob alongside email prefs) and
// src/api/routes/users/@me/notification-center/items.ts (upstream's own handler is a fixture stub that
// always returns {items:[],cursor:null,has_more:false}; this port keeps a real backing table, see
// Database/0020_accounts_apps_extra.sql, so the inbox is a genuine paginated feed of whatever other code
// pushes into dbo.notification_center_items).
//
// Partial file of AccountEndpoints to reuse its private helpers (Me/Error/Field/Object); owns its own
// MapNotificationPrefs(app) entry point for the same reason EmailPhoneVerification.cs does.
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private const int AccountNotificationFlags = 16 | 32;

    public static void MapNotificationPrefs(this WebApplication app)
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

        auth.MapGet("/users/@me/notification-settings", GetNotificationSettings);
        auth.MapPatch("/users/@me/notification-settings", PatchNotificationSettings);
        auth.MapGet("/users/@me/notification-center/items", GetNotificationCenterItems);
    }

    private static async Task<long> ReadNotificationFlags(SqlConnection db, long userId, CancellationToken ct)
    {
        var prefs = await ReadAccountPreferences(db, null, userId, ct);
        return prefs.TryGetValue("notification_flags", out var flags) && flags.ValueKind == JsonValueKind.Number ? flags.GetInt64() : 0;
    }

    private static async Task<IResult> GetNotificationSettings(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        await using var db = await database.OpenAsync(ct);
        return Results.Json(new { flags = await ReadNotificationFlags(db, me.UserId, ct) });
    }

    private static async Task<IResult> PatchNotificationSettings(JsonElement body, HttpContext http, SpacebarDatabase database, SpacebarEvents events, CancellationToken ct)
    {
        var me = Me(http);
        Object(body);
        if (!body.TryGetProperty("flags", out var raw) || raw.ValueKind != JsonValueKind.Number || !raw.TryGetInt64(out var requested) || requested < 0)
            throw Field("flags", "NUMBER_TYPE_COERCE", "Value is not a valid integer.");
        var flags = requested & AccountNotificationFlags;

        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using (var _ = AccountSql.Command(db, "SELECT 1 FROM dbo.users WITH (UPDLOCK) WHERE id=@id;", tx, ("id", me.UserId)))
            if (await _.ExecuteScalarAsync(ct) is null) { await tx.RollbackAsync(ct); return Error(404, 10013, "Unknown user."); }
        var prefs = await ReadAccountPreferences(db, tx, me.UserId, ct);
        prefs["notification_flags"] = JsonSerializer.SerializeToElement(flags);
        await using (var update = AccountSql.Command(db, "UPDATE dbo.users SET account_preferences=@prefs WHERE id=@id;", tx, ("prefs", JsonSerializer.Serialize(prefs)), ("id", me.UserId)))
            await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        events.PublishToUser(me.UserId, "NOTIFICATION_SETTINGS_UPDATE", new { flags });
        return Results.Json(new { flags });
    }

    private static async Task<IResult> GetNotificationCenterItems(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var me = Me(http);
        var requestedLimit = http.Request.Query.TryGetValue("limit", out var limitValue) && int.TryParse(limitValue, NumberStyles.None, CultureInfo.InvariantCulture, out var l) ? l : 0;
        var limit = requestedLimit > 0 ? Math.Min(requestedLimit, 100) : 20;
        long? before = http.Request.Query.TryGetValue("cursor", out var cursorValue) && long.TryParse(cursorValue, NumberStyles.None, CultureInfo.InvariantCulture, out var c) ? c : null;

        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT TOP (@take) id, type, body, created_at FROM dbo.notification_center_items
            WHERE user_id=@user AND dismissed_at IS NULL AND (@before IS NULL OR id < @before)
            ORDER BY id DESC;
            """, null, ("take", limit + 1), ("user", me.UserId), ("before", before));
        var rows = new List<object>();
        long? nextCursor = null;
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
        {
            var count = 0;
            while (await reader.ReadAsync(ct))
            {
                count++;
                if (count > limit) break;
                if (count == limit) nextCursor = reader.GetInt64(0);
                rows.Add(new
                {
                    id = AccountSql.Id(reader.GetInt64(0)),
                    type = reader.GetString(1),
                    body = JsonSerializer.Deserialize<JsonElement>(reader.GetString(2)),
                    created_at = AccountSql.Utc(reader.GetDateTime(3)),
                });
            }
            if (count <= limit) nextCursor = null;
        }
        return Results.Json(new { limit, items = rows, cursor = nextCursor is long n ? AccountSql.Id(n) : null, has_more = nextCursor is not null });
    }
}
