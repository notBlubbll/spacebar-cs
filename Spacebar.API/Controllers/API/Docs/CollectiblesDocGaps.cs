// SPDX-License-Identifier: AGPL-3.0-or-later
// Discord API docs: https://docs.discord.food/resources/collectibles (pages/resources/collectibles.mdx)
//   PUT /api/users/@me/claim-reward-category-product
//   GET /api/collectibles-shop-tab-layouts/{collectibles_shop_tab}
// The rest of the page is already served elsewhere: collectibles-categories (v1/v2),
// collectibles-shop, shop/search and collectibles-products/{sku_id} in
// Community/StoreCatalog.cs; collectibles-purchases and claim-premium-collectibles-product in
// Community/CollectiblePurchases.cs; collectibles-marketing in UserClientEndpoints.cs; and the
// gift-recipient stubs in Missing/UsersMissing.cs (their shapes are pinned by
// missing_users_contract.py).
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static class CollectiblesDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        AccountEndpoints.MapCollectibleDocGaps(app);

        // collectibles.mdx: GET /collectibles-shop-tab-layouts/{collectibles_shop_tab}. The tab is
        // one of home, catalog, orbs, avatar-decorations, profile-effects, nameplates,
        // profile-frames, bundles, layout, collection-index or game-shops. The layout ids are not
        // documented, so answer a stable slug of the tab that the client can key on.
        app.MapGet("/api/collectibles-shop-tab-layouts/{collectibles_shop_tab}", (string collectibles_shop_tab) =>
        {
            var tab = collectibles_shop_tab.Trim().ToLowerInvariant().Replace('-', '_');
            return Results.Json(new { layout_id = tab.Length == 0 ? "collectibles_shop" : "collectibles_shop_" + tab });
        }).AddEndpointFilter(InstanceEndpoints.RequireSession);
    }
}

public static partial class AccountEndpoints
{
    internal static void MapCollectibleDocGaps(WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(async (context, next) =>
        {
            try { return await next(context); }
            catch (AccountError e) { return e.Result; }
            catch (SqlException e) when (e.Number == 1205) { return Error(409, 0, "Concurrent update. Retry the request."); }
        });
        var me = api.MapGroup("/users/@me").AddEndpointFilter(InstanceEndpoints.RequireSession);
        me.MapPut("/claim-reward-category-product", ClaimRewardCategoryProduct);
    }

    // collectibles.mdx: PUT /users/@me/claim-reward-category-product with {category_id}.
    // A reward category is a store category (pack) that hands out its products for free. The
    // first claimable product the caller does not own yet is granted exactly like a premium
    // claim (collection row plus a type-13 entitlement) and the owned products are returned.
    // An unknown category is UNKNOWN_SKU (10027, 404), the same error claim-premium uses.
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