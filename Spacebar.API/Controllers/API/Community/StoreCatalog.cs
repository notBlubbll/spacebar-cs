// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 shop and storefront GET routes. The mirrored catalog is the empty snapshot
// Collectibles.parse("[]") produces, which still synthesises the free "Orbs Exclusives" category and
// its Orbs Apprentice Badge. Custom packs from dbo.store_packs are merged in front of it
// (Collectibles.withCustom), and a hidden builtin pack is left out of the shop.
//   GET /api/collectibles-categories/v2          { categories: [...custom, orbs], collections: [] }
//   GET /api/collectibles-products/{sku_id}      the orbs product, or 404 Unknown SKU
//   GET /api/shop/search                         { skus: [], pagination }
//   GET /api/storefront/collections              requested collection(s), from the orbs category
//   GET /api/storefront/collections/applications { collections: [orbs], total: 1 }
//   GET /api/store/published-listings/skus       [] , or the guild-powerup fixture when application_id matches
//   GET /api/sticker-packs/{pack_id}             one pack, or 404 Unknown sticker pack
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Spacebar.Server.Data;

namespace Spacebar.Server;

public static partial class CommunityEndpoints
{
    // Upstream constants: Collectibles.ts (ORBS_* ids) and utility/storefront.ts (application id).
    private const string CollectiblesApplication = "1096190356233670716";
    private const string OrbsCategorySku = "8100000000000000000";
    private const string OrbsBadgeSku = "1342211853484429445";
    private const long DiscordEpoch = 1420070400000L;

    // Collectibles.parse("[]") still appends orbsApprenticeCategory() when the mirror has no Orbs badge.

    // Reads bind the request's connection (and its transaction, when one is pending) so the EF
    // context never opens a second connection inside an ambient SQL Server transaction.
    private static SpacebarDbContext EfStore(Request r) => EfCommunityReads.Bound(r.Db, r.Tx);

    private static void MapStoreDirectory(RouteGroupBuilder api)
    {
        Route(api, "GET", "/collectibles-categories/v2", CollectibleCategoriesV2);
        Route(api, "GET", "/collectibles-products/{sku_id}", CollectibleProduct);
        Route(api, "GET", "/shop/search", ShopSearch);
        Route(api, "GET", "/storefront/collections", StorefrontCollections);
        Route(api, "GET", "/storefront/collections/applications", StorefrontApplications);
        Route(api, "GET", "/store/published-listings/skus", PublishedListingSkus);
        Route(api, "GET", "/sticker-packs/{pack_id}", StickerPack);
        MapApplicationDirectory(api);
        MapGifsAndBadges(api);
    }

    // collectibles-categories/v2.ts: res.json({ categories, collections: [] }).
    private static async Task<IResult> CollectibleCategoriesV2(Request r)
    {
        var catalog = await PublicCatalog(r);
        return Results.Json(new { categories = catalog.Categories, collections = Array.Empty<object>() });
    }

    // collectibles-products/#sku_id.ts: the indexed product, else UNKNOWN_SKU (10027, 404).
    private static async Task<IResult> CollectibleProduct(Request r)
    {
        var catalog = await PublicCatalog(r);
        var sku = r.Param("sku_id");
        var product = catalog.Products.FirstOrDefault(row => Equals(row["sku_id"], sku))
            ?? throw new Failure(404, 10027, "Unknown SKU");
        return Results.Json(product);
    }

    // shop/search.ts: query parsing, then Collectibles.search. An empty catalog matches every filter
    // with zero hits, so the page is always empty; the pagination numbers still follow the parser.
    private static Task<IResult> ShopSearch(Request r)
    {
        _ = QueryList(r, "item_types");
        // search is capped at 100 characters and then matched; an empty catalog has no names to match.
        _ = r.Query("search") is { Length: > 100 } text ? text[..100] : r.Query("search");
        _ = r.Query("sort_type");
        _ = r.Query("sort_direction");
        var offset = QueryDigits(r, "offset") ?? 0;
        var limit = Math.Min(Math.Max(1, QueryDigits(r, "limit") ?? 50), 200);
        _ = r.Query("is_first_party") == "false";
        _ = r.Query("orbs_eligible") == "true";
        return Task.FromResult(Results.Json(new
        {
            skus = Array.Empty<string>(),
            pagination = new { offset, limit, total = 0, has_more = false },
        }));
    }

    // storefront/collections/index.ts: only categories whose sku_id was asked for, and only those with products.
    private static async Task<IResult> StorefrontCollections(Request r)
    {
        var wanted = QueryList(r, "collection_ids");
        var catalog = await PublicCatalog(r);
        var collections = catalog.Categories
            .Where(category => wanted.Contains(category["sku_id"]?.ToString()) && category["products"] is object[] { Length: > 0 })
            .Select(category => StorefrontOf(category, true))
            .ToArray();
        return Results.Json(new { collections });
    }

    // storefront/collections/applications.ts: a foreign application_id short-circuits to an empty page.
    private static async Task<IResult> StorefrontApplications(Request r)
    {
        if (r.Query("application_id") is { } application && application != CollectiblesApplication)
            return Results.Json(new { collections = Array.Empty<object>(), total = 0 });
        var catalog = await PublicCatalog(r);
        var include = r.Query("include_products") != "false";
        var listed = catalog.Categories.Where(category => category["products"] is object[] { Length: > 0 }).ToList();
        var start = Math.Max(0, QueryDigits(r, "offset") ?? 0);
        if (r.Query("anchor_collection_id") is { } anchor)
        {
            var at = listed.FindIndex(category => Equals(category["sku_id"], anchor));
            start = at < 0 ? listed.Count : at + 1;
        }
        var limit = QueryDigits(r, "limit");
        var page = listed.Skip(start);
        if (limit is int take) page = page.Take(take);
        return Results.Json(new { collections = page.Select(category => StorefrontOf(category, include)).ToArray(), total = listed.Count });
    }

    // store/published-listings/skus.ts: the guild-powerups application returns its fixture listings;
    // every other application_id (including none) returns []. The sibling /:sku_id route is not in this slice.
    private static Task<IResult> PublishedListingSkus(Request r)
    {
        const string powerupsApplication = "1340102344645283891";
        if (r.Query("application_id") == powerupsApplication)
            return Task.FromResult(Results.Json(GuildPowerupListings(), PowerupListingJson));
        return Task.FromResult(Results.Json(Array.Empty<object>()));
    }

    // sticker-packs/#pack_id/index.ts: findStickerPack, else HTTPError("Unknown sticker pack", 404).
    // The entity's toJSON is the columns plus the ordered stickers (pack_upload is not a native column).
    private static async Task<IResult> StickerPack(Request r)
    {
        await EnsureStandardStickerPacks(r);
        var raw = r.Param("pack_id");
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 || Id(id) != raw)
            throw new Failure(404, 0, "Unknown sticker pack");
        var pack = (await r.Rows("""
            SELECT CONVERT(varchar(20),id) id,name,description,banner_asset_id,
                   COALESCE(cover_sticker_id,CONVERT(varchar(20),cover_sticker_fk_id)) cover_sticker_id,
                   CONVERT(varchar(20),sku_id) sku_id, position, hidden
            FROM dbo.sticker_packs WHERE id=@id
            """, ("id", id))).SingleOrDefault() ?? throw new Failure(404, 0, "Unknown sticker pack");
        var stickers = await r.Rows("""
            SELECT CONVERT(varchar(20),id) id,name,description,available,tags,CONVERT(varchar(20),pack_id) pack_id,
                   CONVERT(varchar(20),guild_id) guild_id,CONVERT(varchar(20),user_id) user_id,type,format_type,
                   sort_value, version
            FROM dbo.stickers WHERE pack_id=@id ORDER BY sort_value, id
            """, ("id", id));
        // Sticker.toJSON drops pack_upload. The user relation is not loaded, so user stays absent.
        pack["stickers"] = stickers;
        return Results.Json(pack, DirectoryJson);
    }

    // Collectibles.withCustom over parse("[]"): custom packs first, then the Orbs fixture unless hidden.
    private sealed record PublicShop(List<Dictionary<string, object?>> Categories, List<Dictionary<string, object?>> Products);

    private static async Task<PublicShop> PublicCatalog(Request r)
    {
        var packs = await r.Rows("""
            SELECT CONVERT(varchar(20),id) id,name,summary,banner_hash,logo_hash,position,created_at
            FROM dbo.store_packs ORDER BY position, created_at, id
            """);
        var items = await r.Rows("""
            SELECT CONVERT(varchar(20),id) id,CONVERT(varchar(20),pack_id) pack_id,type,name,summary,label,data,position,created_at
            FROM dbo.store_items ORDER BY position, created_at, id
            """);
        var hidden = await r.Rows("SELECT CONVERT(varchar(20),sku_id) sku_id,hidden,customization FROM dbo.store_hidden_packs");
        var byPack = items.ToLookup(row => row["pack_id"] as string);
        var categories = new List<Dictionary<string, object?>>();
        var products = new List<Dictionary<string, object?>>();
        foreach (var pack in packs)
        {
            var packProducts = new List<Dictionary<string, object?>>();
            foreach (var item in byPack[pack["id"] as string])
            {
                var product = CustomProduct(pack, item);
                if (product is null) continue;
                packProducts.Add(product);
                products.Add(product);
            }
            var id = pack["id"] as string;
            var banner = PackArt(id, "banner", pack["banner_hash"] as string);
            categories.Add(new Dictionary<string, object?>
            {
                ["sku_id"] = id,
                ["store_listing_id"] = id,
                ["name"] = pack["name"],
                ["summary"] = pack["summary"] is string { Length: > 0 } summary ? summary : " ",
                ["hero_ranking"] = packProducts.Select(product => product["sku_id"]).ToArray(),
                ["unpublished_at"] = null,
                ["products"] = packProducts.ToArray(),
                ["styles"] = ShopStyles(),
                ["hero_banner_url"] = banner,
                ["catalog_banner_url"] = banner,
                ["featured_block_url"] = banner,
                ["mobile_banner_url"] = banner,
                ["logo_url"] = PackArt(id, "logo", pack["logo_hash"] as string),
                ["pdp_bg_url"] = null,
                ["mobile_bg_url"] = null,
            });
        }
        var orbsHidden = hidden.Any(row => Equals(row["sku_id"], OrbsCategorySku) && row["hidden"] is true);
        if (!orbsHidden)
        {
            var orbs = OrbsCategory();
            var over = hidden.FirstOrDefault(row => Equals(row["sku_id"], OrbsCategorySku));
            if (over?["customization"] is string json && JsonNode.Parse(json) is JsonObject meta)
            {
                if (meta["name"]?.GetValue<string>() is string name) orbs["name"] = name;
                if (meta["summary"]?.GetValue<string>() is string summary) orbs["summary"] = summary;
            }
            categories.Add(orbs);
            products.Add((Dictionary<string, object?>)((object[])orbs["products"]!)[0]);
        }
        return new PublicShop(categories, products);
    }

    private static Dictionary<string, object?> ShopStyles() => new()
    {
        ["background_colors"] = new[] { 5793266, 2303786 },
        ["button_colors"] = new[] { 5793266, 5793266 },
        ["confetti_colors"] = new[] { 43772, 15774258, 16414587, 3000177, 9739511 },
    };

    private static string? PackArt(string? packId, string slot, string? hash) =>
        hash == null || packId == null ? null : "/media/v1/collectibles-shop/" + packId + "/" + slot + "?v=" + hash;

    private static Dictionary<string, object?>? CustomProduct(Dictionary<string, object?> pack, Dictionary<string, object?> item)
    {
        if (item["data"] is not string json || JsonNode.Parse(json) is not JsonObject data) return null;
        var assets = data["assets"] as JsonObject;
        if (assets is null) return null;
        var type = Convert.ToInt32(item["type"], CultureInfo.InvariantCulture);
        var sku = item["id"] as string;
        Dictionary<string, object?>? catalog = type switch
        {
            0 when (AssetHash(assets, "animated") ?? AssetHash(assets, "static")) is string hash => new()
            {
                ["type"] = 0, ["sku_id"] = sku, ["asset"] = assets["animated"] != null ? "a_" + hash : hash, ["label"] = item["label"] as string ?? "",
            },
            2 when AssetHash(assets, "static") != null => new()
            {
                ["type"] = 2, ["sku_id"] = sku, ["asset"] = "nameplates/custom/" + sku + "/", ["label"] = item["label"] as string ?? "",
                ["palette"] = data["palette"]?.GetValue<string>() ?? "violet",
            },
            1 when AssetHash(assets, "effect") is string effect => EffectItem(item, sku, effect, assets, data),
            3 when FrameItem(item, sku, data, assets) is Dictionary<string, object?> frame => frame,
            _ => null,
        };
        if (catalog is null) return null;
        var summary = item["summary"] is string { Length: > 0 } text ? text : type == 2 ? "Make your name stand out in servers and chats." : "Give your avatar a new look.";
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
            ["styles"] = ShopStyles(),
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

    private static string? AssetHash(JsonObject assets, string slot) =>
        assets[slot]?.GetValue<string>() is { Length: > 0 } hash ? hash : null;

    private static string? Art(string? sku, string slot, string hash) =>
        sku == null ? null : "/media/v1/collectibles-shop/" + sku + "/" + slot + "?v=" + hash;

    private static Dictionary<string, object?> EffectItem(Dictionary<string, object?> item, string? sku, string effect, JsonObject assets, JsonObject data)
    {
        var src = Art(sku, "effect", effect);
        var thumb = AssetHash(assets, "thumbnail") is string thumbnail ? Art(sku, "thumbnail", thumbnail) : src;
        return new Dictionary<string, object?>
        {
            ["type"] = 1, ["sku_id"] = sku, ["id"] = sku, ["title"] = item["name"],
            ["description"] = item["summary"] is string { Length: > 0 } text ? text : "Show this effect when others view your profile.",
            ["accessibilityLabel"] = item["label"] as string ?? "", ["animationType"] = 2,
            ["thumbnailPreviewSrc"] = thumb,
            ["reducedMotionSrc"] = AssetHash(assets, "reduced") is string reduced ? Art(sku, "reduced", reduced) : thumb,
            ["effects"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["src"] = src, ["loop"] = data["loop"]?.GetValue<bool>() ?? true, ["height"] = 880, ["width"] = 450,
                    ["duration"] = data["duration"]?.GetValue<int>() ?? 3000, ["start"] = 0, ["loopDelay"] = 0,
                    ["position"] = new Dictionary<string, object?> { ["x"] = 0, ["y"] = 0 }, ["zIndex"] = 100, ["randomizedSources"] = Array.Empty<object>(),
                },
            },
        };
    }

    private static Dictionary<string, object?>? FrameItem(Dictionary<string, object?> item, string? sku, JsonObject data, JsonObject assets)
    {
        var layers = new List<Dictionary<string, object?>>();
        if (data["layers"] is JsonArray rows)
            foreach (var row in rows.OfType<JsonObject>())
            {
                var id = row["id"]?.GetValue<string>();
                if (id == null || AssetHash(assets, "layer:" + id) == null) continue;
                layers.Add(new Dictionary<string, object?>
                {
                    ["id"] = id, ["type"] = "staple", ["order"] = row["order"]?.GetValue<string>(), ["anchor"] = row["anchor"]?.GetValue<string>(), ["responsive"] = false,
                });
            }
        if (layers.Count == 0) return null;
        return new Dictionary<string, object?>
        {
            ["type"] = 3, ["sku_id"] = sku, ["label"] = item["label"] as string ?? "", ["layers"] = layers.ToArray(),
            ["inner_width"] = 1200, ["overflow_top"] = data["overflow_top"]?.GetValue<int>() ?? 0,
            ["overflow_bottom"] = data["overflow_bottom"]?.GetValue<int>() ?? 0, ["overflow_horizontal"] = 56,
        };
    }

    private static Dictionary<string, object?> StorefrontOf(Dictionary<string, object?> category, bool includeProducts)
    {
        var id = category["sku_id"]?.ToString();
        if (id == OrbsCategorySku && category["name"] as string == "Orbs Exclusives") return StorefrontCollection(includeProducts);
        var created = SnowflakeIso(id!);
        var products = category["products"] as object[] ?? [];
        var ids = products.OfType<Dictionary<string, object?>>().Select(product => product["sku_id"]?.ToString()!).ToArray();
        var mapped = products.OfType<Dictionary<string, object?>>().Select(product =>
        {
            var sku = product["sku_id"]?.ToString();
            var at = SnowflakeIso(sku!);
            var item = (product["items"] as object[])?.OfType<Dictionary<string, object?>>().FirstOrDefault();
            return (object)new Dictionary<string, object?>
            {
                ["id"] = sku, ["application_id"] = CollectiblesApplication, ["sku_ids"] = new[] { sku },
                ["name"] = product["name"], ["summary"] = product["summary"],
                ["options"] = new object[] { new Dictionary<string, object?> { ["name"] = "default", ["option_values"] = new[] { "default" } } },
                ["created_at"] = at, ["updated_at"] = at,
                ["tenant_metadata"] = new Dictionary<string, object?>
                {
                    ["collectibles"] = new Dictionary<string, object?>
                    {
                        ["primary_collection_id"] = id, ["primary_collection_styles"] = product["styles"],
                        ["primary_collection_pdp_bg_url"] = null, ["primary_collection_will_unpublish_at"] = null, ["hide_badge"] = true,
                    },
                },
                ["skus"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["id"] = sku, ["type"] = 2, ["product_line"] = 7, ["application_id"] = CollectiblesApplication,
                        ["name"] = product["name"], ["description"] = product["summary"], ["flags"] = 4,
                        ["slug"] = string.Join('-', (product["name"] as string ?? "").ToLowerInvariant().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)),
                        ["premium"] = false, ["exclusive"] = false,
                        ["selected_options"] = new object[] { new Dictionary<string, object?> { ["option_name"] = "default", ["option_value"] = "default" } },
                        ["product_id"] = sku, ["position"] = 0, ["hierarchy_order"] = 0, ["thumbnail_asset_id"] = null,
                        ["tenant_metadata"] = new Dictionary<string, object?>
                        {
                            ["collectibles"] = new Dictionary<string, object?>
                            {
                                ["type"] = product["type"], ["premium_type"] = 2, ["option_selector_display_value"] = item?["asset"],
                                ["source_type"] = 1, ["is_first_party"] = true,
                            },
                        },
                        ["prices"] = product["prices"],
                    },
                },
            };
        }).ToArray();
        return new Dictionary<string, object?>
        {
            ["id"] = id, ["application_id"] = CollectiblesApplication, ["name"] = category["name"], ["description"] = category["summary"],
            ["product_ids"] = ids, ["created_at"] = created, ["updated_at"] = created, ["is_orbs_exclusive"] = false,
            ["tenant_metadata"] = new Dictionary<string, object?> { ["collectibles"] = new Dictionary<string, object?> { ["hero_ranking"] = ids } },
            ["products"] = includeProducts ? mapped : Array.Empty<object>(),
        };
    }

    // Collectibles.ts orbsApprenticeCategory after parse(): prices stay free, premium_type 2, hide_badge false.
    private static Dictionary<string, object?> OrbsProduct() => new()
    {
        ["sku_id"] = OrbsBadgeSku,
        ["store_listing_id"] = OrbsBadgeSku,
        ["name"] = "Orbs Apprentice Badge",
        ["summary"] = "Show the Orbs Apprentice badge on your profile.",
        ["type"] = 3000,
        ["category_sku_id"] = OrbsCategorySku,
        ["items"] = Array.Empty<object>(),
        ["prices"] = OrbPrices(),
        ["styles"] = new Dictionary<string, object?>
        {
            ["background_colors"] = new[] { 5793266, 2303786 },
            ["button_colors"] = new[] { 5793266, 5793266 },
            ["confetti_colors"] = new[] { 43772, 15774258, 16414587, 3000177, 9739511 },
        },
        ["preview_assets"] = null,
        ["google_sku_ids"] = new Dictionary<string, object?>(),
        ["is_first_party"] = true,
        ["unpublished_at"] = null,
        ["premium_type"] = 2,
        ["hide_badge"] = false,
    };

    private static Dictionary<string, object?> OrbsCategory()
    {
        var product = OrbsProduct();
        return new Dictionary<string, object?>
        {
            ["sku_id"] = OrbsCategorySku,
            ["store_listing_id"] = OrbsCategorySku,
            ["name"] = "Orbs Exclusives",
            ["summary"] = "Free to claim, like everything else in the Shop.",
            ["hero_ranking"] = new[] { OrbsBadgeSku },
            ["unpublished_at"] = null,
            ["products"] = new object[] { product },
        };
    }

    private static Dictionary<string, object?> OrbPrices()
    {
        var price = new Dictionary<string, object?>
        {
            ["country_prices"] = new Dictionary<string, object?>
            {
                ["country_code"] = "US",
                ["prices"] = new object[] { new Dictionary<string, object?> { ["amount"] = 0, ["currency"] = "discord_orb", ["exponent"] = 0 } },
            },
        };
        return new Dictionary<string, object?> { ["0"] = price, ["4"] = price };
    }

    // storefront.ts storefrontCollection for the single Orbs category.
    private static Dictionary<string, object?> StorefrontCollection(bool includeProducts)
    {
        var created = SnowflakeIso(OrbsCategorySku);
        var productAt = SnowflakeIso(OrbsBadgeSku);
        var sku = new Dictionary<string, object?>
        {
            ["id"] = OrbsBadgeSku, ["type"] = 2, ["product_line"] = 7, ["application_id"] = CollectiblesApplication,
            ["name"] = "Orbs Apprentice Badge", ["description"] = "Show the Orbs Apprentice badge on your profile.",
            ["flags"] = 4, ["slug"] = "orbs-apprentice-badge", ["premium"] = false, ["exclusive"] = false,
            ["selected_options"] = new object[] { new Dictionary<string, object?> { ["option_name"] = "default", ["option_value"] = "default" } },
            ["product_id"] = OrbsBadgeSku, ["position"] = 0, ["hierarchy_order"] = 0, ["thumbnail_asset_id"] = null,
            ["tenant_metadata"] = new Dictionary<string, object?>
            {
                ["collectibles"] = new Dictionary<string, object?>
                {
                    ["type"] = 3000, ["premium_type"] = 2, ["option_selector_display_value"] = null,
                    ["source_type"] = 1, ["is_first_party"] = true,
                },
            },
            ["prices"] = OrbPrices(),
        };
        var product = new Dictionary<string, object?>
        {
            ["id"] = OrbsBadgeSku, ["application_id"] = CollectiblesApplication, ["sku_ids"] = new[] { OrbsBadgeSku },
            ["name"] = "Orbs Apprentice Badge", ["summary"] = "Show the Orbs Apprentice badge on your profile.",
            ["options"] = new object[] { new Dictionary<string, object?> { ["name"] = "default", ["option_values"] = new[] { "default" } } },
            ["created_at"] = productAt, ["updated_at"] = productAt,
            ["tenant_metadata"] = new Dictionary<string, object?>
            {
                ["collectibles"] = new Dictionary<string, object?>
                {
                    ["primary_collection_id"] = OrbsCategorySku,
                    ["primary_collection_styles"] = OrbsProduct()["styles"],
                    ["primary_collection_pdp_bg_url"] = null,
                    ["primary_collection_will_unpublish_at"] = null,
                    ["hide_badge"] = false,
                },
            },
            ["skus"] = new object[] { sku },
        };
        return new Dictionary<string, object?>
        {
            ["id"] = OrbsCategorySku, ["application_id"] = CollectiblesApplication, ["name"] = "Orbs Exclusives",
            ["description"] = "Free to claim, like everything else in the Shop.",
            ["product_ids"] = new[] { OrbsBadgeSku }, ["created_at"] = created, ["updated_at"] = created,
            ["is_orbs_exclusive"] = true,
            ["tenant_metadata"] = new Dictionary<string, object?>
            {
                ["collectibles"] = new Dictionary<string, object?> { ["hero_ranking"] = new[] { OrbsBadgeSku } },
            },
            ["products"] = includeProducts ? new object[] { product } : Array.Empty<object>(),
        };
    }

    private static string SnowflakeIso(string id)
    {
        var ms = (long)(ulong.Parse(id, CultureInfo.InvariantCulture) >> 22) + DiscordEpoch;
        return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
    }

    // admin/store/index.ts builtin row for a listed category. The Orbs product has no counted item types.
    internal static object[] BuiltinStorePacks() =>
    [
        new Dictionary<string, object?>
        {
            ["sku_id"] = OrbsCategorySku, ["name"] = "Orbs Exclusives",
            ["summary"] = "Free to claim, like everything else in the Shop.",
            ["position"] = 0, ["customized"] = false, ["logo"] = null, ["banner"] = null, ["items"] = 0, ["hidden"] = false,
        },
    ];

    // shop/search.ts list(): one or many values, each split on commas, empties dropped.
    private static List<string> QueryList(Request r, string name)
    {
        var values = new List<string>();
        if (!r.Http.Request.Query.TryGetValue(name, out var raw)) return values;
        foreach (var value in raw)
            if (value != null)
                values.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return values;
    }

    // shop/search.ts number(): a string of digits, otherwise undefined (the caller supplies the default).
    private static int? QueryDigits(Request r, string name)
    {
        var text = r.Query(name);
        return text != null && text.Length > 0 && text.All(char.IsAsciiDigit) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    // guildPowerupListings() (src/api/util/utility/GuildPowerups.ts). The level SKUs are part of that
    // listing even though GET /api/guilds/{}/powerups only entitles the perk rows.
    private static readonly JsonSerializerOptions PowerupListingJson = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never };

    private static object GuildPowerupListings() => new object[]
    {
        Listing("1341586379779604621", "Level 1", "level", 2, null, "More emoji, sticker and soundboard slots, an animated server icon and a custom invite background.", null, ["ANIMATED_ICON", "INVITE_SPLASH", "AUDIO_BITRATE_128_KBPS"], 50, 10, 16),
        Listing("1341586379779604622", "Level 2", "level", 5, "1341586379779604621", "A server banner, role icons, 1080p streams and 50MB uploads for everyone.", null, ["BANNER", "ROLE_ICONS", "AUDIO_BITRATE_256_KBPS", "VIDEO_QUALITY_1080_60FPS", "MAX_FILE_SIZE_50_MB"], 50, 15, 12),
        Listing("1341586379779604623", "Level 3", "level", 7, "1341586379779604622", "An animated banner, a custom invite link, 384kbps audio and 100MB uploads for everyone.", null, ["ANIMATED_BANNER", "VANITY_URL", "AUDIO_BITRATE_384_KBPS", "MAX_FILE_SIZE_100_MB"], 100, 30, 12),
        Listing("1493634428604252161", "Server Theme", "perk", 3, null, "Give your server its own colors that everyone sees while they're in it.", "theme", ["GUILD_THEME"], 0, 0, 0),
        Listing("1351706802684952639", "Server Tag", "perk", 3, null, "Let members rep your server with a tag and badge next to their name.", "tag", ["GUILD_TAGS"], 0, 0, 0),
        Listing("1395150519886024775", "Pets Badge Pack", "perk", 3, null, "Extra badges for your Server Tag.", "tag", ["GUILD_TAGS_BADGE_PACK_PETS"], 0, 0, 0),
        Listing("1395150923734581339", "Flex Badge Pack", "perk", 5, null, "Extra badges for your Server Tag.", "tag", ["GUILD_TAGS_BADGE_PACK_FLEX"], 0, 0, 0),
        Listing("1466209416922667288", "Plant Badge Pack", "perk", 3, null, "Extra badges for your Server Tag.", "tag", ["GUILD_TAGS_BADGE_PACK_PLANT"], 0, 0, 0),
        Listing("1466209416931055898", "Creepy Crawlies Badge Pack", "perk", 2, null, "Extra badges for your Server Tag.", "tag", ["GUILD_TAGS_BADGE_PACK_CREEPY_CRAWLIES"], 0, 0, 0),
        Listing("1354906318279807056", "Enhanced Role Styles", "perk", 3, null, "Gradient and holographic role colors for every role in your server.", "roles", ["ENHANCED_ROLE_COLORS"], 0, 0, 0),
        Listing("1387197800336330924", "Custom Invite Link", "perk", 5, null, "Pick a memorable invite link for your server.", "invite", ["VANITY_URL"], 0, 0, 0),
        Listing("1479204648718958665", "250MB Uploads", "perk", 3, null, "Everyone in your server can upload files up to 250MB.", "uploads", ["MAX_FILE_SIZE_250_MB"], 0, 0, 0),
    };

    private static object Listing(string sku, string name, string category, int price, string? dependent, string description, string? image, string[] features, int emoji, int stickers, int sounds)
    {
        var art = image == null ? null : "/assets/powerups/" + image + ".svg";
        var slug = string.Join('-', name.ToLowerInvariant().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return new
        {
            id = sku,
            summary = name,
            description,
            published = true,
            benefits = Array.Empty<object>(),
            powerup_metadata = new
            {
                category_type = category,
                animated_image_url = art,
                static_image_url = art,
                store_removal_date = (string?)null,
                deactivation_cooldown_period_days = 0,
            },
            sku = new
            {
                id = sku,
                type = 5,
                application_id = "1340102344645283891",
                product_line = 9,
                name,
                slug,
                flags = 0,
                access_type = 1,
                features = Array.Empty<string>(),
                show_age_gate = false,
                premium = false,
                dependent_sku_id = dependent,
                manifest_labels = (string?)null,
                release_date = (string?)null,
                powerup_metadata = new
                {
                    boost_price = price,
                    guild_features = new
                    {
                        features,
                        additional_emoji_slots = emoji,
                        additional_sticker_slots = stickers,
                        additional_sound_slots = sounds,
                    },
                    animated_image_url = art,
                    static_image_url = art,
                },
            },
        };
    }
}
