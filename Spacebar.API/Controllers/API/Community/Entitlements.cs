// SPDX-License-Identifier: AGPL-3.0-or-later
// Native SKU/entitlement store for the monetization surface.
//
// discord-oss ships every entitlement listing as an empty fixture
// (applications/#application_id/entitlements.ts, applications/#application_id/skus.ts,
// users/@me/entitlements.ts, users/@me/applications/#application_id/entitlements.ts,
// guilds/#guild_id/entitlements.ts). The default responses therefore stay [] - the fixtures
// remain true for an account with no grants - but the real grant handlers (virtual-currency
// redemption and premium collectible claims) now persist rows, and these routes project them.
//
// Tables live in Spacebar.DbModel/Sql/0073_store_skus_entitlements.sql:
//   dbo.store_skus    one row per granted SKU (catalog metadata)
//   dbo.entitlements  one row per grant (sku, application, user/guild, type, state, validity)
//
// Payment-provider flows (checkout, subscriptions, refunds through Stripe/PayPal/Xsolla) are
// external and remain blocked: nothing here charges money or contacts a provider.
global using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    // Discord entitlement types: 6 user gift, 7 premium gift, 12 virtual-currency redemption,
    // 13 collectible. 1/2/4/5/8 are provider-backed purchases/subscriptions (blocked).
    private const int EntitlementUserGift = 6;
    private const int EntitlementPremiumGift = 7;
    private const int EntitlementVirtualCurrencyRedemption = 12;
    private const int EntitlementCollectible = 13;

    private static void MapEntitlements(RouteGroupBuilder api)
    {
        var me = api.MapGroup("/users/@me").AddEndpointFilter(InstanceEndpoints.RequireSession);
        me.MapGet("/entitlements", UserEntitlements);
        me.MapGet("/entitlements/gifts", GiftEntitlements);
        // The pinned handlers ignore the path id, so a non-numeric id is [] (200), not a route miss.
        me.MapGet("/applications/{appId}/entitlements", UserApplicationEntitlements);
        me.MapDelete("/entitlements/{entitlementId}", RevokeEntitlement);
        // The pinned guild fixture answers for any guild id without a membership check; keep that
        // permissive shape so an outsider still gets the empty list rather than a 403.
        api.MapGet("/guilds/{guildId}/entitlements", GuildEntitlements).AddEndpointFilter(InstanceEndpoints.RequireSession);
    }

    private static Task<IResult> UserEntitlements(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        ListEntitlements(http, database, "user_id=@owner", ct, ("owner", ClientCompatibility.UserId(http)));

    private static Task<IResult> UserApplicationEntitlements(string appId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        long.TryParse(appId, NumberStyles.None, CultureInfo.InvariantCulture, out var application) && application > 0
            ? ListEntitlements(http, database, "user_id=@owner AND application_id=@app", ct,
                ("owner", ClientCompatibility.UserId(http)), ("app", application))
            : Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));

    private static Task<IResult> GuildEntitlements(string guildId, HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        long.TryParse(guildId, NumberStyles.None, CultureInfo.InvariantCulture, out var guild) && guild > 0
            ? ListEntitlements(http, database, "guild_id=@guild", ct, ("guild", guild))
            : Task.FromResult<IResult>(Results.Json(Array.Empty<object>()));

    // Gift entitlements are the gift types (or anything flagged as a gift code); a fresh account
    // has none, which is the pinned fixture.
    private static Task<IResult> GiftEntitlements(HttpContext http, SpacebarDatabase database, CancellationToken ct) =>
        ListEntitlements(http, database,
            $"user_id=@owner AND (gift_code_flags<>0 OR type IN ({EntitlementUserGift},{EntitlementPremiumGift}))", ct,
            ("owner", ClientCompatibility.UserId(http)));

    private static async Task<IResult> ListEntitlements(HttpContext http, SpacebarDatabase database, string filter, CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        // applications/#application_id/entitlements.ts reads exclude_consumed but leaves it TODO.
        var excludeConsumed = http.Request.Query["exclude_consumed"].ToString() == "true";
        var where = excludeConsumed ? filter + " AND consumed=0" : filter;
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            $"""
            SELECT id, sku_id, application_id, user_id, guild_id, type, deleted, consumed, gift_code_flags, starts_at, ends_at
            FROM dbo.entitlements WHERE deleted=0 AND {where}
            ORDER BY created_at DESC, id DESC;
            """, null, parameters);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(ct)) rows.Add(ReadEntitlement(reader));
        return Results.Json(rows);
    }

    // Marks one of the caller's grants deleted. There is no upstream revoke route; this is the
    // native counterpart of the grant handlers and keeps the row for audit instead of deleting it.
    private static async Task<IResult> RevokeEntitlement(string entitlementId, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        // Native-only route: a malformed id is the same 404 as an unknown numeric one.
        if (!long.TryParse(entitlementId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return Results.NotFound(new { code = 10004, message = "Unknown Entitlement" });
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db,
            "UPDATE dbo.entitlements SET deleted=1 WHERE id=@id AND user_id=@owner AND deleted=0;", null,
            ("id", id), ("owner", ClientCompatibility.UserId(http)));
        return await cmd.ExecuteNonQueryAsync(ct) == 0
            ? Results.NotFound(new { code = 10004, message = "Unknown Entitlement" })
            : Results.NoContent();
    }

    // Persists a grant and returns its wire projection. The SKU row is created on first grant;
    // entitlements are never deduplicated (upstream: the grant is idempotent, the ids are not).
    internal static async Task<Dictionary<string, object?>> GrantEntitlement(SqlConnection db, SqlTransaction tx,
        SpacebarSnowflake ids, long user, string skuId, Dictionary<string, object?> product, long applicationId, int type, CancellationToken ct)
    {
        await EnsureStoreSku(db, tx, skuId, product, applicationId, ct);
        var id = ids.Next();
        await using var insert = AccountSql.Command(db,
            """
            INSERT INTO dbo.entitlements (id, sku_id, application_id, user_id, guild_id, type, deleted, consumed, gift_code_flags, starts_at, ends_at)
            VALUES (@id, @sku, @app, @user, NULL, @type, 0, 0, 0, NULL, NULL);
            """, tx, ("id", id), ("sku", skuId), ("app", applicationId), ("user", user), ("type", type));
        await insert.ExecuteNonQueryAsync(ct);
        return EntitlementJson(id, skuId, applicationId, user, null, type, false, false, 0, null, null);
    }

    private static async Task EnsureStoreSku(SqlConnection db, SqlTransaction? tx, string skuId,
        Dictionary<string, object?> product, long applicationId, CancellationToken ct)
    {
        var name = product.GetValueOrDefault("name") as string ?? skuId;
        var slug = string.Join('-', name.ToLowerInvariant().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
        var type = product.GetValueOrDefault("type") is int value ? value : 0;
        await using var cmd = AccountSql.Command(db,
            """
            INSERT INTO dbo.store_skus (id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type)
            SELECT @sku, @app, @type, 7, @name, @slug, 0, 0, 4, 1
            WHERE NOT EXISTS (SELECT 1 FROM dbo.store_skus WITH (UPDLOCK, HOLDLOCK) WHERE id=@sku);
            """, tx, ("sku", skuId), ("app", applicationId), ("type", type), ("name", name), ("slug", slug));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal static Dictionary<string, object?> ReadEntitlement(SqlDataReader reader) =>
        EntitlementJson(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetInt64(3),
            reader.IsDBNull(4) ? null : reader.GetInt64(4),
            reader.GetInt32(5),
            reader.GetBoolean(6),
            reader.GetBoolean(7),
            reader.GetInt32(8),
            reader.IsDBNull(9) ? null : reader.GetDateTime(9),
            reader.IsDBNull(10) ? null : reader.GetDateTime(10));

    internal static Dictionary<string, object?> EntitlementJson(long id, string skuId, long? applicationId, long? userId, long? guildId,
        int type, bool deleted, bool consumed, int giftCodeFlags, DateTime? startsAt, DateTime? endsAt) => new()
    {
        ["id"] = AccountSql.Id(id),
        ["sku_id"] = skuId,
        ["application_id"] = applicationId is long application ? AccountSql.Id(application) : null,
        ["user_id"] = userId is long user ? AccountSql.Id(user) : null,
        ["guild_id"] = guildId is long guild ? AccountSql.Id(guild) : null,
        ["type"] = type,
        ["deleted"] = deleted,
        ["consumed"] = consumed,
        ["gift_code_flags"] = giftCodeFlags,
        ["starts_at"] = IsoEntitlement(startsAt),
        ["ends_at"] = IsoEntitlement(endsAt),
    };

    internal static string? IsoEntitlement(DateTime? at) =>
        at?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
