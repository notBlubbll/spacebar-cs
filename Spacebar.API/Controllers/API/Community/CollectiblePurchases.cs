// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 collectible grants (src/api/util/utility/collectiblePurchases.ts).
//   POST /api/virtual-currency/skus/{sku_id}/redeem
//        An orb-priced SKU is granted; the body is one type-12 entitlement per grantable sku.
//        Any other SKU is 404 / 10027 Unknown SKU. A new snowflake id is minted on every call.
//   PUT  /api/users/@me/claim-premium-collectibles-product
//        sku_id must be a string. grantable() empty is 404 / 10027. Success is the purchase list.
//   GET  /api/users/@me/collectibles-purchases
//        listCollectiblePurchases: owned products, newest first, bundles and variant groups omitted.
// Rows live in dbo.user_collectibles (Database/0005_discord_oss_features.sql). The synthesized Orbs
// Apprentice Badge (sku 1342211853484429445, currency discord_orb) also grants dbo.badges icon
// 83d8a1eb09a8d64e59233eec5d4d5c2d and appends that badge id to users.badge_ids.
using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class AccountEndpoints
{
    private const string OrbsBadgeSku = "1342211853484429445";
    private const string OrbsApprenticeIcon = "83d8a1eb09a8d64e59233eec5d4d5c2d";
    private const long CollectiblesRedemptionApplication = 521842831262875670;

    public static void MapCollectiblePurchases(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
            catch (Microsoft.Data.SqlClient.SqlException e) when (e.Number == 1205)
            {
                return Results.Json(new { code = 0, message = "Concurrent update. Retry the request." }, statusCode: 409);
            }
        });
        // Same session resolution as CommunityEndpoints.Route: the buyer is the Authorization bearer.
        api.MapPost("/virtual-currency/skus/{sku_id}/redeem", RedeemCollectible).AddEndpointFilter(InstanceEndpoints.RequireSession);
        // Shop item modal "Claim with Orbs" posts the product claim directly.
        api.MapPost("/collectibles-products/{sku_id}/claim", RedeemCollectible).AddEndpointFilter(InstanceEndpoints.RequireSession);
        var me = api.MapGroup("/users/@me").AddEndpointFilter(InstanceEndpoints.RequireSession);
        me.MapPut("/claim-premium-collectibles-product", ClaimCollectible);
        me.MapGet("/collectibles-purchases", ListCollectiblePurchases);
        // collectibles.mdx: PUT {category_id} -> owned products. Moved from Docs/CollectiblesDocGaps.cs.
        me.MapPut("/claim-reward-category-product", ClaimRewardCategoryProduct);
        MapEntitlements(api);
    }

    // redeem.ts: the product must exist and sell for discord_orb. The grant is idempotent; the
    // entitlement ids are not.
    private static async Task<IResult> RedeemCollectible(string sku_id, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        var catalog = await LoadCollectibleCatalog(db, null, http, ct);
        if (!catalog.TryGetValue(sku_id, out var product) || !SellsForOrbs(product))
            return UnknownSku();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var granted = await GrantCollectible(db, tx, user, sku_id, catalog, http, ct);
        var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        var entitlements = new List<Dictionary<string, object?>>();
        foreach (var grantedSku in granted)
            entitlements.Add(await GrantEntitlement(db, tx, snowflakes, user, grantedSku, catalog[grantedSku],
                CollectiblesRedemptionApplication, EntitlementVirtualCurrencyRedemption, ct));
        await tx.CommitAsync(ct);
        return Results.Json(entitlements);
    }

    // claim-premium-collectibles-product.ts: typeof sku_id !== "string" is UNKNOWN_SKU.
    private static async Task<IResult> ClaimCollectible(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("sku_id", out var sku)
            || sku.ValueKind != JsonValueKind.String || sku.GetString() is not string skuId)
            return UnknownSku();
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var catalog = await LoadCollectibleCatalog(db, tx, http, ct);
        var granted = await GrantCollectible(db, tx, user, skuId, catalog, http, ct);
        var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        foreach (var grantedSku in granted)
            await GrantEntitlement(db, tx, snowflakes, user, grantedSku, catalog[grantedSku], CollectiblesRedemptionApplication, EntitlementCollectible, ct);
        var list = await OwnedCollectibles(db, tx, user, http, ct);
        await tx.CommitAsync(ct);
        return Results.Json(list);
    }

    // BillingSignOrder: an orbs checkout line for a shop product grants the product exactly like
    // RedeemCollectible (type-12 entitlements). Unknown or app SKUs are handled by the billing path.
    internal static async Task<List<Dictionary<string, object?>>> GrantOrbsLine(SqlConnection db, SqlTransaction tx,
        long user, string skuId, Dictionary<string, Dictionary<string, object?>> catalog, HttpContext http, CancellationToken ct)
    {
        var entitlements = new List<Dictionary<string, object?>>();
        if (!catalog.TryGetValue(skuId, out var product)) return entitlements;
        var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        foreach (var grantedSku in await GrantCollectible(db, tx, user, skuId, catalog, http, ct))
            entitlements.Add(await GrantEntitlement(db, tx, snowflakes, user, grantedSku, catalog[grantedSku],
                CollectiblesRedemptionApplication, EntitlementVirtualCurrencyRedemption, ct));
        return entitlements;
    }

    private static async Task<IResult> ListCollectiblePurchases(HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        await using var db = await database.OpenAsync(ct);
        return Results.Json(await OwnedCollectibles(db, null, ClientCompatibility.UserId(http), http, ct));
    }

    // grantCollectible: an empty grantable() list is UNKNOWN_SKU. Inserts use the composite primary
    // key as orIgnore. The Orbs Apprentice sku also grants its profile badge, once.
    private static async Task<string[]> GrantCollectible(SqlConnection db, SqlTransaction tx, long user, string skuId,
        Dictionary<string, Dictionary<string, object?>> catalog, HttpContext http, CancellationToken ct)
    {
        var granted = GrantableSkus(catalog, skuId);
        if (granted.Length == 0) throw new AccountError(UnknownSku());
        var at = DateTime.UtcNow;
        foreach (var sku in granted)
        {
            await using var insert = AccountSql.Command(db, """
                INSERT INTO dbo.user_collectibles (user_id, sku_id, item_type, purchased_at)
                SELECT @user, @sku, @type, @at
                WHERE NOT EXISTS (SELECT 1 FROM dbo.user_collectibles WITH (UPDLOCK, HOLDLOCK) WHERE user_id=@user AND sku_id=@sku);
                """, tx, ("user", user), ("sku", sku), ("type", CollectibleItemType(catalog[sku])), ("at", at));
            await insert.ExecuteNonQueryAsync(ct);
        }
        if (granted.Contains(OrbsBadgeSku, StringComparer.Ordinal))
            await GrantOrbsApprenticeBadge(db, tx, user, http, ct);
        return granted;
    }

    // Collectibles.grantable: a bundle grants itself and its bundled products, a variants group
    // grants only its variants, and every other product grants itself.
    private static string[] GrantableSkus(Dictionary<string, Dictionary<string, object?>> catalog, string skuId)
    {
        if (!catalog.TryGetValue(skuId, out var product)) return [];
        var type = CollectibleType(product);
        if (type == 1000)
            return [skuId, ..NestedSkus(product, "bundled_products").Where(catalog.ContainsKey)];
        if (type == 2000)
            return NestedSkus(product, "variants").Where(catalog.ContainsKey).ToArray();
        return [skuId];
    }

    private static IEnumerable<string> NestedSkus(Dictionary<string, object?> product, string key) =>
        product.GetValueOrDefault(key) is object[] rows
            ? rows.OfType<Dictionary<string, object?>>().Select(row => row.GetValueOrDefault("sku_id") as string).OfType<string>()
            : [];

    // listCollectiblePurchases drops bundles (1000) and variant groups (2000). Everything else is
    // the catalog product plus purchased_at, purchase_type 0 and expires_at null.
    private static async Task<List<Dictionary<string, object?>>> OwnedCollectibles(SqlConnection db, SqlTransaction? tx, long user, HttpContext http, CancellationToken ct)
    {
        var catalog = await LoadCollectibleCatalog(db, tx, http, ct);
        var rows = new List<(string Sku, DateTime At)>();
        await using (var query = AccountSql.Command(db, """
            SELECT sku_id, purchased_at FROM dbo.user_collectibles WHERE user_id=@user ORDER BY purchased_at DESC, sku_id;
            """, tx, ("user", user)))
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetString(0), DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc)));
        var owned = new List<Dictionary<string, object?>>();
        foreach (var (sku, at) in rows)
        {
            if (!catalog.TryGetValue(sku, out var product)) continue;
            var type = CollectibleType(product);
            if (type is 1000 or 2000) continue;
            owned.Add(new Dictionary<string, object?>(product)
            {
                ["purchased_at"] = at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                ["purchase_type"] = 0,
                ["expires_at"] = null,
            });
        }
        return owned;
    }

    // Collectibles.sellsForOrbs: prices["0"].country_prices.prices includes discord_orb.
    private static bool SellsForOrbs(Dictionary<string, object?> product)
    {
        if (product.GetValueOrDefault("prices") is not Dictionary<string, object?> prices) return false;
        if (prices.GetValueOrDefault("0") is not Dictionary<string, object?> group) return false;
        if (group.GetValueOrDefault("country_prices") is not Dictionary<string, object?> country) return false;
        return country.GetValueOrDefault("prices") is object[] listed
            && listed.OfType<Dictionary<string, object?>>().Any(price => price.GetValueOrDefault("currency") as string == "discord_orb");
    }

    private static int CollectibleType(Dictionary<string, object?> product) =>
        product.GetValueOrDefault("type") is int type ? type : -1;

    // user_collectibles.item_type is the 0005 column; upstream stores only user, sku and time.
    private static string CollectibleItemType(Dictionary<string, object?> product) => CollectibleType(product) switch
    {
        0 => "avatar_decoration",
        1 => "profile_effect",
        2 => "nameplate",
        3 => "profile_frame",
        3000 => "external_sku",
        _ => "collectible",
    };

    // ensureOrbsApprenticeBadge, then grantOrbsApprenticeBadge. The private user (including the
    // new badge id) is pushed to the buyer's sessions. Guild fan-out stays with the member routes.
    private static async Task GrantOrbsApprenticeBadge(SqlConnection db, SqlTransaction tx, long user, HttpContext http, CancellationToken ct)
    {
        string? badgeId;
        await using (var existing = AccountSql.Command(db, """
            SELECT TOP (1) id FROM dbo.badges WITH (UPDLOCK, HOLDLOCK) WHERE icon=@icon ORDER BY id;
            """, tx, ("icon", OrbsApprenticeIcon)))
            badgeId = await existing.ExecuteScalarAsync(ct) as string;
        if (badgeId is null)
        {
            // The badge directory encodes badge_id as a 32-bit number, so the Orbs badge keeps
            // upstream's fixed directory id instead of a snowflake.
            badgeId = "16";
            await using var create = AccountSql.Command(db, """
                INSERT INTO dbo.badges (id, description, icon) VALUES (@id, N'Orbs Apprentice', @icon);
                """, tx, ("id", badgeId), ("icon", OrbsApprenticeIcon));
            await create.ExecuteNonQueryAsync(ct);
        }
        await using var append = AccountSql.Command(db, """
            UPDATE dbo.users SET badge_ids = JSON_MODIFY(COALESCE(badge_ids, N'[]'), 'append $', @badge)
            WHERE id=@user AND NOT EXISTS (
                SELECT 1 FROM OPENJSON(COALESCE(badge_ids, N'[]')) WITH (value nvarchar(850) '$') j
                WHERE j.value COLLATE Latin1_General_100_BIN2 = @badge);
            """, tx, ("user", user), ("badge", badgeId));
        var added = await append.ExecuteNonQueryAsync(ct);
        if (added == 1)
            http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(user, "USER_UPDATE", await ReadUser(db, user, true, tx, ct));
    }

    // The grant index is the shop's merged index: mirrored builtin products (hidden packs included,
    // matching Collectibles.product over the full index) plus custom packs overriding a colliding
    // sku. Custom rows come from the database; the mirror is the embedded asset snapshot.
    internal static async Task<Dictionary<string, Dictionary<string, object?>>> LoadCollectibleCatalog(SqlConnection db, SqlTransaction? tx, HttpContext http, CancellationToken ct)
    {
        var custom = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        var packs = await CollectibleRows(db, tx, """
            SELECT CONVERT(varchar(20),id) id, name, summary FROM dbo.store_packs
            """, ct);
        var items = await CollectibleRows(db, tx, """
            SELECT CONVERT(varchar(20),id) id, CONVERT(varchar(20),pack_id) pack_id, type, name, summary, label, data
            FROM dbo.store_items
            """, ct);
        var packsById = packs.ToDictionary(row => (string)row["id"]!, row => row);
        foreach (var item in items)
        {
            if (item["pack_id"] is not string packId || !packsById.TryGetValue(packId, out var pack)) continue;
            if (CollectibleProduct(pack, item) is not { } product || product["sku_id"] is not string sku) continue;
            custom[sku] = product;
        }
        custom.TryAdd(OrbsBadgeSku, OrbsApprenticeProduct());
        return CommunityEndpoints.GrantCatalog(custom.Values, http.RequestServices.GetRequiredService<InstanceSettings>());
    }

    private static Dictionary<string, object?> OrbsApprenticeProduct() => new()
    {
        ["sku_id"] = OrbsBadgeSku,
        ["store_listing_id"] = OrbsBadgeSku,
        ["name"] = "Orbs Apprentice Badge",
        ["summary"] = "Show the Orbs Apprentice badge on your profile.",
        ["type"] = 3000,
        ["category_sku_id"] = "8100000000000000000",
        ["items"] = Array.Empty<object>(),
        ["prices"] = new Dictionary<string, object?> { ["0"] = OrbPrice(), ["4"] = OrbPrice() },
        ["styles"] = CollectibleStyles(),
        ["preview_assets"] = null,
        ["google_sku_ids"] = new Dictionary<string, object?>(),
        ["is_first_party"] = true,
        ["unpublished_at"] = null,
        ["premium_type"] = 2,
        ["hide_badge"] = false,
    };

    private static Dictionary<string, object?> OrbPrice() => new()
    {
        ["country_prices"] = new Dictionary<string, object?>
        {
            ["country_code"] = "US",
            ["prices"] = new object[] { new Dictionary<string, object?> { ["amount"] = 0, ["currency"] = "discord_orb", ["exponent"] = 0 } },
        },
    };

    private static Dictionary<string, object?> CollectibleStyles() => new()
    {
        ["background_colors"] = new[] { 5793266, 2303786 },
        ["button_colors"] = new[] { 5793266, 5793266 },
        ["confetti_colors"] = new[] { 43772, 15774258, 16414587, 3000177, 9739511 },
    };

    // StoreCatalog.CustomProduct for the two types the shop indexes (avatar decoration and nameplate).
    private static Dictionary<string, object?>? CollectibleProduct(Dictionary<string, object?> pack, Dictionary<string, object?> item)
    {
        if (item["data"] is not string json) return null;
        JsonElement data;
        try { data = JsonSerializer.Deserialize<JsonElement>(json); }
        catch (JsonException) { return null; }
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Object)
            return null;
        var type = Convert.ToInt32(item["type"], CultureInfo.InvariantCulture);
        var sku = item["id"] as string;
        string? Hash(string slot) => assets.TryGetProperty(slot, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } hash ? hash : null;
        Dictionary<string, object?>? catalog = type switch
        {
            0 when (Hash("animated") ?? Hash("static")) is string hash => new()
            {
                ["type"] = 0, ["sku_id"] = sku, ["asset"] = Hash("animated") != null ? "a_" + hash : hash, ["label"] = item["label"] as string ?? "",
            },
            2 when Hash("static") != null => new()
            {
                ["type"] = 2, ["sku_id"] = sku, ["asset"] = "nameplates/custom/" + sku + "/", ["label"] = item["label"] as string ?? "",
                ["palette"] = data.TryGetProperty("palette", out var palette) && palette.ValueKind == JsonValueKind.String ? palette.GetString() ?? "violet" : "violet",
            },
            _ => null,
        };
        if (catalog is null) return null;
        var summary = item["summary"] is string { Length: > 0 } text ? text
            : type == 2 ? "Make your name stand out in servers and chats." : "Give your avatar a new look.";
        var price = new Dictionary<string, object?>
        {
            ["country_prices"] = new Dictionary<string, object?>
            {
                ["country_code"] = "US",
                ["prices"] = new object[] { new Dictionary<string, object?> { ["amount"] = 0, ["currency"] = "usd", ["exponent"] = 2 } },
            },
        };
        return new Dictionary<string, object?>
        {
            ["sku_id"] = sku,
            ["store_listing_id"] = sku,
            ["name"] = item["name"],
            ["summary"] = summary,
            ["styles"] = CollectibleStyles(),
            ["preview_assets"] = null,
            ["items"] = new object[] { catalog },
            ["type"] = type,
            ["premium_type"] = 2,
            ["hide_badge"] = true,
            ["unpublished_at"] = null,
            ["category_sku_id"] = pack["id"],
            ["prices"] = new Dictionary<string, object?> { ["0"] = price, ["4"] = price },
            ["google_sku_ids"] = new Dictionary<string, object?>(),
            ["is_first_party"] = true,
        };
    }

    private static async Task<List<Dictionary<string, object?>>> CollectibleRows(SqlConnection db, SqlTransaction? tx, string sql, CancellationToken ct)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = AccountSql.Command(db, sql, tx);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(AccountSql.Row(reader));
        return rows;
    }

    private static IResult UnknownSku() => Results.Json(new { code = 10027, message = "Unknown SKU" }, statusCode: 404);

    // collectibles.mdx (docs.discord.food pages/resources/collectibles): PUT
    // /users/@me/claim-reward-category-product with {category_id}. A reward category is a store
    // category (pack) that hands out its products for free. The first claimable product the
    // caller does not own yet is granted exactly like a premium claim (collection row plus a
    // type-13 entitlement) and the owned products are returned. An unknown category is
    // UNKNOWN_SKU (10027, 404), the same error claim-premium uses.
    private static async Task<IResult> ClaimRewardCategoryProduct(JsonElement body, HttpContext http, SpacebarDatabase database, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("category_id", out var category)
            || category.ValueKind != JsonValueKind.String || category.GetString() is not string categoryId)
            return UnknownSku();
        var user = ClientCompatibility.UserId(http);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var catalog = await LoadCollectibleCatalog(db, tx, http, ct);
        var products = catalog.Values
            .Where(product => product.GetValueOrDefault("category_sku_id") as string == categoryId)
            .ToList();
        if (products.Count == 0) return UnknownSku();
        var owned = await OwnedCollectibles(db, tx, user, http, ct);
        var ownedSkus = owned.Select(product => product.GetValueOrDefault("sku_id") as string)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        // Bundles and variants groups are not projected by OwnedCollectibles, so claiming them
        // again would mint a new entitlement on every call. Their members are claimable instead.
        var reward = products
            .Where(product => CollectibleType(product) is not (1000 or 2000))
            .Where(product => !ownedSkus.Contains(product.GetValueOrDefault("sku_id") as string ?? ""))
            .OrderBy(product => product.GetValueOrDefault("sku_id") as string, StringComparer.Ordinal)
            .FirstOrDefault();
        if (reward is not null)
        {
            var sku = (string)reward["sku_id"]!;
            await GrantCollectible(db, tx, user, sku, catalog, http, ct);
            await GrantEntitlement(db, tx, http.RequestServices.GetRequiredService<SpacebarSnowflake>(), user, sku,
                reward, CollectiblesRedemptionApplication, EntitlementCollectible, ct);
            owned = await OwnedCollectibles(db, tx, user, http, ct);
        }
        await tx.CommitAsync(ct);
        return Results.Json(owned);
    }
}
