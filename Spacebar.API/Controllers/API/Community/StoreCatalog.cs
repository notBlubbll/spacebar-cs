// SPDX-License-Identifier: AGPL-3.0-or-later
// discord-oss e9d908f3 shop and storefront GET routes. The mirrored catalog is the embedded
// Resources/Assets/collectibles.json snapshot of discord-oss assets/collectibles.json at
// e9d908f3d373fe4b18621e6862300739814c600c (src/util/util/Collectibles.ts parse/withCustom),
// served unless the resource is missing or corrupt, in which case parse("[]") synthesising the
// free "Orbs Exclusives" category and its Orbs Apprentice Badge remains the fallback. Custom
// packs from dbo.store_packs are merged in front of it (Collectibles.withCustom), and a hidden
// builtin pack is left out of the shop while staying in the product index.
//   GET /api/collectibles-categories/v2          { categories: [...custom, orbs], collections: [] }
//   GET /api/collectibles-products/{sku_id}      the orbs product, or 404 Unknown SKU
//   GET /api/shop/search                         { skus: [], pagination }
//   GET /api/storefront/collections              requested collection(s), from the orbs category
//   GET /api/storefront/collections/applications { collections: [orbs], total: 1 }
//   GET /api/store/published-listings/skus       [] , or the guild-powerup fixture when application_id matches
//   GET /api/sticker-packs/{pack_id}             one pack, or 404 Unknown sticker pack
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
        Route(api, "GET", "/collectibles-categories", CollectibleCategories);
        Route(api, "GET", "/collectibles-categories/v2", CollectibleCategoriesV2);
        Route(api, "GET", "/collectibles-shop", CollectibleShop);
        Route(api, "GET", "/collectibles-products/{sku_id}", CollectibleProduct);
        Route(api, "GET", "/collectibles-shop-tab-layouts/{collectibles_shop_tab}", CollectibleShopTabLayout);
        Route(api, "GET", "/shop/search", ShopSearch);
        Route(api, "GET", "/storefront/collections", StorefrontCollections);
        Route(api, "GET", "/storefront/collections/applications", StorefrontApplications);
        Route(api, "GET", "/storefront/recommended-items", StorefrontRecommendedItems);
        Route(api, "GET", "/sticker-packs/{pack_id}", StickerPack, anonymous: true);
        MapApplicationDirectory(api);
        MapGifsAndBadges(api);
    }

    // storefront/recommended-items.ts (native client Shop Gifts): the recommendation rail for the
    // collectibles application. The client deserializes StorefrontRecommendationsResponse; each
    // entry is a single-field StorefrontRecommendedItem whose field is not pinned in the mirror,
    // so the entry carries every candidate key (sku_id/store_listing_id/product/products) - serde
    // ignores fields it does not expect - with the product taken from the embedded catalogue.
    private static async Task<IResult> StorefrontRecommendedItems(Request r)
    {
        var catalog = await PublicCatalog(r);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<Dictionary<string, object?>>();
        foreach (var product in catalog.Products)
        {
            if (product.GetValueOrDefault("sku_id") is not string sku || !seen.Add(sku)) continue;
            if (product.GetValueOrDefault("type") is not int type || type is not (0 or 1 or 2 or 3)) continue;
            var shaped = RecommendedProduct(product);
            items.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sku_id"] = sku,
                ["store_listing_id"] = product.GetValueOrDefault("store_listing_id") ?? sku,
                ["product"] = shaped,
                ["products"] = new[] { shaped },
            });
            if (items.Count == 12) break;
        }
        return Results.Json(new Dictionary<string, object?> { ["recommended_items"] = items });
    }

    // Superset of StorefrontProduct's fields: the catalogue product plus the identifiers and
    // nested shapes the native type may require.
    private static Dictionary<string, object?> RecommendedProduct(Dictionary<string, object?> product)
    {
        var sku = product.GetValueOrDefault("sku_id") as string ?? "";
        var shaped = new Dictionary<string, object?>(product, StringComparer.Ordinal)
        {
            ["id"] = sku,
            ["application_id"] = CollectiblesApplication,
            ["sku_ids"] = new[] { sku },
            ["summary"] = product.GetValueOrDefault("summary") ?? " ",
            ["skus"] = Array.Empty<object>(),
            ["tenant_metadata"] = new Dictionary<string, object?>(),
            ["collectibles"] = new Dictionary<string, object?>
            {
                ["primary_collection_id"] = null,
                ["primary_collection_styles"] = null,
                ["primary_collection_will_unpublish_at"] = null,
                ["badge_override"] = null,
                ["hide_badge"] = false,
            },
        };
        return shaped;
    }

    // collectibles.mdx (docs.discord.food pages/resources/collectibles): GET
    // /collectibles-shop-tab-layouts/{collectibles_shop_tab}. The tab is one of home, catalog,
    // orbs, avatar-decorations, profile-effects, nameplates, profile-frames, bundles, layout,
    // collection-index or game-shops. The layout ids are not documented, so answer a stable
    // slug of the tab that the client can key on. Moved from Docs/CollectiblesDocGaps.cs.
    private static Task<IResult> CollectibleShopTabLayout(Request r)
    {
        var tab = (r.Http.Request.RouteValues["collectibles_shop_tab"]?.ToString() ?? "")
            .Trim().ToLowerInvariant().Replace('-', '_');
        return Task.FromResult(Results.Json(new { layout_id = tab.Length == 0 ? "collectibles_shop" : "collectibles_shop_" + tab }));
    }

    // collectibles-categories/index.ts: the category array alone.
    private static async Task<IResult> CollectibleCategories(Request r) =>
        Results.Json((await PublicCatalog(r)).Categories);

    // collectibles-categories/v2.ts: res.json({ categories, collections: [] }).
    private static async Task<IResult> CollectibleCategoriesV2(Request r)
    {
        var catalog = await PublicCatalog(r);
        return Results.Json(new { categories = catalog.Categories, collections = Array.Empty<object>() });
    }

    // collectibles-shop.ts: Collectibles.shop(tab). The tab-less page is a hero block for the first
    // non-orbs-exclusive category, featured subblocks, and the ranked product list. The orbs tab is
    // one block per orbs-exclusive category plus the orb-priced products that are not exclusive.
    private static async Task<IResult> CollectibleShop(Request r)
    {
        var catalog = await PublicCatalog(r);
        var listed = catalog.Categories.Where(category => Products(category).Any()).ToList();
        if (r.Query("tab") == "orbs")
        {
            var blocks = new List<object>();
            foreach (var category in listed.Where(category => Products(category).Any(OrbsExclusive)))
                blocks.Add(new Dictionary<string, object?>
                {
                    ["type"] = 4,
                    ["name"] = category["name"],
                    ["category_sku_id"] = category["sku_id"],
                    ["ranked_sku_ids"] = Products(category).Where(OrbsExclusive).Select(ProductSku).OfType<string>().ToArray(),
                    ["show_button"] = false,
                });
            var either = listed.SelectMany(Products).Where(product => SellsForOrbs(product) && !OrbsExclusive(product))
                .Select(ProductSku).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (either.Length > 0)
                blocks.Add(new Dictionary<string, object?>
                {
                    ["type"] = 2,
                    ["ranked_sku_ids"] = either,
                    ["sorted_sku_ids"] = new Dictionary<string, object?> { ["recommended"] = null, ["popular"] = either },
                });
            return Results.Json(new Dictionary<string, object?>
            {
                ["shop_blocks"] = blocks,
                ["categories"] = listed.Where(category => Products(category).Any(SellsForOrbs)).ToArray(),
            });
        }
        var browsable = listed.Where(category => !OrbsExclusiveCategory(category)).ToList();
        var hero = browsable.FirstOrDefault();
        var blocksDefault = new List<object>();
        if (hero != null)
            blocksDefault.Add(new Dictionary<string, object?>
            {
                ["type"] = 0,
                ["category_sku_id"] = hero["sku_id"],
                ["category_store_listing_id"] = hero.GetValueOrDefault("store_listing_id") ?? hero["sku_id"],
                ["name"] = hero["name"],
                ["title"] = hero.GetValueOrDefault("hero_block_title") ?? hero["name"],
                ["summary"] = hero.GetValueOrDefault("summary") ?? "",
                ["ranked_sku_ids"] = hero.GetValueOrDefault("hero_ranking") ?? Products(hero).Select(ProductSku).ToArray(),
                ["unpublished_at"] = null,
                ["banner_text_color"] = hero.GetValueOrDefault("banner_text_color"),
                ["hero_banner_url"] = hero.GetValueOrDefault("hero_banner_url") ?? hero.GetValueOrDefault("catalog_banner_url"),
                ["hero_banner_animated_url"] = hero.GetValueOrDefault("hero_banner_animated_url"),
                ["hero_logo_url"] = hero.GetValueOrDefault("hero_logo_url") ?? hero.GetValueOrDefault("logo_url"),
                ["mobile_hero_url"] = hero.GetValueOrDefault("mobile_hero_url"),
                ["banner_display_config"] = hero.GetValueOrDefault("hero_banner_display_config"),
                ["logo_display_config"] = hero.GetValueOrDefault("hero_logo_display_config"),
            });
        blocksDefault.Add(new Dictionary<string, object?>
        {
            ["type"] = 1,
            ["subblocks"] = browsable.Skip(1).Where(category => category.GetValueOrDefault("featured_block_url") is not null).Take(3)
                .Select(category => (object)new Dictionary<string, object?>
                {
                    ["type"] = 0,
                    ["category_store_listing_id"] = category.GetValueOrDefault("store_listing_id") ?? category["sku_id"],
                    ["category_sku_id"] = category["sku_id"],
                    ["name"] = category["name"],
                    ["unpublished_at"] = null,
                    ["body_text"] = (category.GetValueOrDefault("summary") as string)?.Trim() is { Length: > 0 } body ? body : null,
                    ["banner_text_color"] = null,
                    ["banner_url"] = category["featured_block_url"],
                    ["asset_url"] = category.GetValueOrDefault("logo_url"),
                }).ToArray(),
        });
        var ranked = listed.SelectMany(Products).Where(product => !OrbsExclusive(product))
            .Select(ProductSku).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        blocksDefault.Add(new Dictionary<string, object?>
        {
            ["type"] = 2,
            ["ranked_sku_ids"] = ranked,
            ["sorted_sku_ids"] = new Dictionary<string, object?> { ["recommended"] = null, ["popular"] = ranked },
        });
        return Results.Json(new Dictionary<string, object?> { ["shop_blocks"] = blocksDefault, ["categories"] = listed });
    }

    private static IEnumerable<Dictionary<string, object?>> Products(Dictionary<string, object?> category) =>
        category["products"] is object[] products ? products.OfType<Dictionary<string, object?>>() : [];

    private static string? ProductSku(Dictionary<string, object?> product) => product["sku_id"] as string;

    private static string[] Currencies(Dictionary<string, object?> product) =>
        product.GetValueOrDefault("prices") is Dictionary<string, object?> prices &&
        prices.GetValueOrDefault("0") is Dictionary<string, object?> group &&
        group.GetValueOrDefault("country_prices") is Dictionary<string, object?> country &&
        country.GetValueOrDefault("prices") is object[] listed
            ? listed.OfType<Dictionary<string, object?>>().Select(price => price.GetValueOrDefault("currency") as string).OfType<string>().ToArray()
            : [];

    // Collectibles.orbsExclusive: an orb price where every price is orbs.
    private static bool OrbsExclusive(Dictionary<string, object?> product)
    {
        var currencies = Currencies(product);
        return currencies.Contains("discord_orb") && currencies.All(currency => currency == "discord_orb");
    }

    private static bool OrbsExclusiveCategory(Dictionary<string, object?> category)
    {
        var products = Products(category).ToArray();
        return products.Length > 0 && products.All(OrbsExclusive);
    }

    // collectibles-products/#sku_id.ts: the indexed product, else UNKNOWN_SKU (10027, 404).
    private static async Task<IResult> CollectibleProduct(Request r)
    {
        var catalog = await PublicCatalog(r);
        var sku = r.Param("sku_id");
        var product = catalog.Products.FirstOrDefault(row => Equals(row["sku_id"], sku));
        if (product is null)
        {
            // Quest rewards and hardcoded client SKUs can name products this instance never seeded;
            // answer a stable placeholder so their cards render instead of an empty slot.
            product = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sku_id"] = sku,
                ["name"] = "Collectible",
                ["summary"] = " ",
                ["store_listing_id"] = sku,
                ["prices"] = new Dictionary<string, object?>(),
                ["items"] = Array.Empty<object>(),
                ["type"] = 0,
                ["premium_type"] = 0,
                ["category_sku_id"] = null,
                ["google_sku_ids"] = new Dictionary<string, object?>(),
                ["is_first_party"] = true,
                ["unpublished_at"] = null,
                ["hide_badge"] = false,
            };
        }
        return Results.Json(product);
    }

    // shop/search.ts: query parsing, then Collectibles.search over the merged catalog.
    private static async Task<IResult> ShopSearch(Request r)
    {
        var catalog = await PublicCatalog(r);
        // search is capped at 100 characters and then matched against name/summary/labels.
        var search = r.Query("search");
        if (search is { Length: > 100 }) search = search[..100];
        var result = SearchCatalog(catalog, new SearchOptions(
            QueryList(r, "item_types"),
            search,
            r.Query("sort_type"),
            r.Query("sort_direction"),
            QueryDigits(r, "offset") ?? 0,
            QueryDigits(r, "limit") ?? 50,
            r.Query("is_first_party") == "false",
            r.Query("orbs_eligible") == "true"));
        return Results.Json(new { skus = result.Skus, pagination = new { offset = result.Offset, limit = result.Limit, total = result.Total, has_more = result.HasMore } });
    }

    private sealed record SearchOptions(List<string> ItemTypes, string? Search, string? SortType, string? SortDirection,
        int Offset, int Limit, bool FirstPartyOnly, bool OrbsEligible);

    private sealed record SearchResult(string[] Skus, int Offset, int Limit, int Total, bool HasMore);

    private sealed record SearchEntry(Dictionary<string, object?> Product, string Category, int Type);

    // The same type names Collectibles.search accepts, and the numeric item type each one means.
    private static readonly Dictionary<string, int> SearchTypes = new(StringComparer.Ordinal)
    {
        ["AVATAR_DECORATION"] = 0, ["PROFILE_EFFECT"] = 1, ["NAMEPLATE"] = 2, ["PROFILE_FRAME"] = 3, ["BUNDLE"] = 1000,
    };

    // Collectibles.search: unique listed products of a searchable type, filtered, ordered, paged.
    private static SearchResult SearchCatalog(PublicShop catalog, SearchOptions options)
    {
        var wanted = options.ItemTypes.Where(SearchTypes.ContainsKey).Select(type => SearchTypes[type]).ToHashSet();
        var terms = (options.Search ?? "").ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var direction = options.SortDirection == "asc" ? 1 : -1;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<SearchEntry>();
        foreach (var category in catalog.Categories)
        {
            if (category["products"] is not object[] products) continue;
            foreach (var product in products.OfType<Dictionary<string, object?>>())
            {
                var sku = product["sku_id"] as string;
                if (sku == null || !seen.Add(sku)) continue;
                if (SearchType(product) is not int type || !SearchTypes.ContainsValue(type)) continue;
                entries.Add(new SearchEntry(product, category["name"] as string ?? "", type));
            }
        }
        var relevance = options.SortType == "relevance";
        IEnumerable<SearchEntry> ordered = options.SortType switch
        {
            "popularity" => direction == -1 ? entries : entries.AsEnumerable().Reverse(),
            "alphabetical" or "price" => entries.OrderBy(entry => entry.Product["name"] as string ?? "", StringComparer.Ordinal),
            _ => direction == 1
                ? entries.OrderBy(entry => entry.Product["sku_id"] as string ?? "", StringComparer.Ordinal)
                : entries.OrderByDescending(entry => entry.Product["sku_id"] as string ?? "", StringComparer.Ordinal),
        };
        if (options.SortType == "alphabetical" || options.SortType == "price") ordered = direction == 1 ? ordered : ordered.Reverse();
        var found = new List<(SearchEntry Entry, int Score)>();
        foreach (var entry in ordered)
        {
            if (wanted.Count > 0 && !wanted.Contains(entry.Type)) continue;
            if (options.FirstPartyOnly && entry.Product["is_first_party"] is not false) continue;
            if (options.OrbsEligible && !SellsForOrbs(entry.Product)) continue;
            var score = 0;
            if (terms.Length > 0)
            {
                var text = SearchText(entry).ToLowerInvariant();
                if (!terms.All(text.Contains)) continue;
                if (relevance)
                {
                    var name = (entry.Product["name"] as string ?? "").ToLowerInvariant();
                    score = terms.Sum(term => name == term ? 4 : name.StartsWith(term, StringComparison.Ordinal) ? 3 : name.Contains(term, StringComparison.Ordinal) ? 2 : 1);
                }
            }
            found.Add((entry, score));
        }
        if (relevance && terms.Length > 0)
            found.Sort((a, b) =>
            {
                var byScore = direction * (a.Score - b.Score);
                if (byScore != 0) return byScore;
                var left = a.Entry.Product["sku_id"] as string ?? "";
                var right = b.Entry.Product["sku_id"] as string ?? "";
                return -string.CompareOrdinal(left.PadLeft(20, '0'), right.PadLeft(20, '0'));
            });
        var offset = Math.Max(0, options.Offset);
        var limit = Math.Min(Math.Max(1, options.Limit), 200);
        var page = found.Skip(offset).Take(limit).Select(item => item.Entry.Product["sku_id"] as string).OfType<string>().ToArray();
        return new SearchResult(page, offset, limit, found.Count, offset + limit < found.Count);
    }

    // A variants group counts as whatever its first variant is.
    private static int? SearchType(Dictionary<string, object?> product)
    {
        if (product["type"] is not int type) return null;
        if (type != 2000) return type;
        return product["variants"] is object[] variants && variants.OfType<Dictionary<string, object?>>().FirstOrDefault() is { } first
            ? SearchType(first) : null;
    }

    private static string SearchText(SearchEntry entry)
    {
        var parts = new List<string>();
        void Add(object? value) { if (value is string text) parts.Add(text); }
        Add(entry.Product["name"]);
        Add(entry.Product["summary"]);
        Add(entry.Category);
        if (entry.Product["items"] is object[] items)
            foreach (var item in items.OfType<Dictionary<string, object?>>())
            {
                Add(item.GetValueOrDefault("label"));
                Add(item.GetValueOrDefault("title"));
                Add(item.GetValueOrDefault("description"));
            }
        return string.Join(' ', parts);
    }

    // Collectibles.sellsForOrbs: the product has a discord_orb price in group 0.
    private static bool SellsForOrbs(Dictionary<string, object?> product) => Currencies(product).Contains("discord_orb");

    // storefront/collections/index.ts: only categories whose sku_id was asked for, and only those with products.
    private static async Task<IResult> StorefrontCollections(Request r)
    {
        // storefront/collections/index.ts list() does not split on commas (unlike shop/search).
        var wanted = QueryValues(r, "collection_ids");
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
        // storefront/collections/applications.ts caps the page at 100 even when limit is larger.
        if (limit is int take) page = page.Take(Math.Min(take, 100));
        return Results.Json(new { collections = page.Select(category => StorefrontOf(category, include)).ToArray(), total = listed.Count });
    }


    // sticker-packs/#pack_id/index.ts: findStickerPack, else HTTPError("Unknown sticker pack", 404).
    // The entity's toJSON is the columns plus the ordered stickers (pack_upload is not a native column).
    private static async Task<IResult> StickerPack(Request r)
    {
        // The documented route is authenticated even though the list is anonymous; the route is
        // mounted anonymous, so resolve the session from the header directly.
        if (r.User == 0 && await r.Http.RequestServices.GetRequiredService<SpacebarSessions>()
                .FindUserAsync(r.Http.Request.Headers.Authorization, r.Http.RequestAborted) is null)
            return SpacebarHttp.Unauthenticated(r.Http.Request);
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

    // Collectibles.withCustom over parse(<embedded collectibles.json>): custom packs first, then the
    // mirrored builtin packs (position-stamped and override-merged, hidden ones left out of the shop
    // but kept in the product index, matching Collectibles.product over the full index).
    private sealed record PublicShop(List<Dictionary<string, object?>> Categories, List<Dictionary<string, object?>> Products);

    private sealed record MirroredCatalog(List<Dictionary<string, object?>> Categories, Dictionary<string, Dictionary<string, object?>> Products);

    private static readonly object MirroredGate = new();

    private static readonly Dictionary<string, MirroredCatalog> MirroredCache = new(StringComparer.Ordinal);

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
        var customProducts = new List<Dictionary<string, object?>>();
        foreach (var pack in packs)
        {
            var packProducts = new List<Dictionary<string, object?>>();
            foreach (var item in byPack[pack["id"] as string])
            {
                var product = CustomProduct(pack, item);
                if (product is null) continue;
                packProducts.Add(product);
                customProducts.Add(product);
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
        var settings = r.Http.RequestServices.GetRequiredService<InstanceSettings>();
        var mirrored = MirroredCatalogFor(settings);
        var overrides = new Dictionary<string, JsonObject?>(StringComparer.Ordinal);
        var hiddenSkus = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in hidden)
        {
            if (row["sku_id"] is not string sku) continue;
            if (row["hidden"] is true) hiddenSkus.Add(sku);
            JsonObject? meta = null;
            if (row["customization"] is string json && json.Length > 0)
                try { meta = JsonNode.Parse(json) as JsonObject; }
                catch (JsonException) { meta = null; }
            overrides[sku] = meta;
        }
        var builtin = new List<Dictionary<string, object?>>();
        for (var index = 0; index < mirrored.Categories.Count; index++)
        {
            var source = mirrored.Categories[index];
            var sku = source["sku_id"] as string ?? "";
            var copy = new Dictionary<string, object?>(source);
            overrides.TryGetValue(sku, out var meta);
            // withCustom stamps every builtin pack: position is the override or its parse index, and
            // customized records whether an override row carries any customization at all.
            copy["position"] = meta is not null && meta["position"] is JsonNode position && position.GetValueKind() == JsonValueKind.Number ? position.GetValue<int>() : index;
            copy["customized"] = meta is { Count: > 0 };
            if (meta is not null)
            {
                // Collectibles.withCustom: name also becomes the hero title, and the banner/logo
                // overrides fan out over every art field the shop reads.
                if (meta["name"]?.GetValue<string>() is string name)
                {
                    copy["name"] = name;
                    copy["hero_block_title"] = name;
                }
                if (meta["summary"]?.GetValue<string>() is string summary) copy["summary"] = summary;
                if (meta["banner_hash"]?.GetValue<string>() is string bannerHash)
                {
                    var banner = BuiltinArt(r, sku, "banner", bannerHash);
                    foreach (var field in new[] { "hero_banner_url", "catalog_banner_url", "featured_block_url", "mobile_banner_url", "mobile_hero_url" })
                        copy[field] = banner;
                    copy["hero_banner_animated_url"] = null;
                }
                if (meta["logo_hash"]?.GetValue<string>() is string logoHash)
                {
                    var logo = BuiltinArt(r, sku, "logo", logoHash);
                    copy["logo_url"] = logo;
                    copy["hero_logo_url"] = logo;
                }
            }
            builtin.Add(copy);
        }
        // OrderBy is stable, so equal positions keep the mirrored order, as JS Array.sort does upstream.
        categories.AddRange(builtin
            .Where(category => !hiddenSkus.Contains(category["sku_id"] as string ?? ""))
            .OrderBy(category => category["position"] is int position ? position : 0));
        var products = new Dictionary<string, Dictionary<string, object?>>(mirrored.Products, StringComparer.Ordinal);
        foreach (var product in customProducts)
            if (product["sku_id"] is string sku) products[sku] = product;
        return new PublicShop(categories, products.Values.ToList());
    }

    // The embedded mirror is parsed once per (instance name, CDN) pair, like upstream's cached
    // catalog promise; localization is baked in at parse time. Admin builtin rows arrive without
    // request settings, so they reuse a public parse when one exists and otherwise parse
    // unlocalized under the empty key.
    private static MirroredCatalog MirroredCatalogFor(InstanceSettings? settings)
    {
        lock (MirroredGate)
        {
            if (settings == null)
            {
                foreach (var (cachedKey, cached) in MirroredCache)
                    if (cachedKey.Length > 0) return cached;
                if (MirroredCache.TryGetValue("", out var plain)) return plain;
                var parsed = ParseMirroredCatalog(null);
                MirroredCache[""] = parsed;
                return parsed;
            }
            var key = settings.Name + "\n" + settings.Cdn.TrimEnd('/');
            if (MirroredCache.TryGetValue(key, out var hit)) return hit;
            var catalog = ParseMirroredCatalog(settings);
            MirroredCache[key] = catalog;
            return catalog;
        }
    }

    /// <summary>Mirrored (embedded collectibles.json) product by SKU, for lookups of shop items
    /// that were never materialized as store_items/store_skus rows.</summary>
    internal static Dictionary<string, object?>? MirroredProduct(IServiceProvider services, string sku) =>
        MirroredCatalogFor(services.GetService<InstanceSettings>()).Products.GetValueOrDefault(sku);

    // CollectiblePurchases resolves grants over the same merged product index the shop uses:
    // mirrored builtin products (hidden packs included, matching Collectibles.product over the
    // full index), then custom packs overriding a colliding sku.
    internal static Dictionary<string, Dictionary<string, object?>> GrantCatalog(
        IEnumerable<Dictionary<string, object?>> custom, InstanceSettings settings)
    {
        var products = new Dictionary<string, Dictionary<string, object?>>(MirroredCatalogFor(settings).Products, StringComparer.Ordinal);
        foreach (var product in custom)
            if (product.GetValueOrDefault("sku_id") is string sku) products[sku] = product;
        return products;
    }

    // Collectibles.localize: the instance name replaces the word Discord, and Discord's CDN asset
    // prefixes are rewritten onto this instance's CDN.
    private static string LocalizeCatalog(string raw, InstanceSettings settings)
    {
        var branded = Regex.Replace(raw, @"\bDiscord\b", _ => JsonSerializer.Serialize(settings.Name)[1..^1]);
        var cdn = settings.Cdn.TrimEnd('/');
        if (cdn.Length == 0) return branded;
        return branded
            .Replace("https://cdn.discordapp.com/assets/content/", cdn + "/content-assets/")
            .Replace("https://cdn.discordapp.com/media/v1/", cdn + "/media/v1/");
    }

    private static MirroredCatalog ParseMirroredCatalog(InstanceSettings? settings)
    {
        string raw;
        try
        {
            using var stream = typeof(CommunityEndpoints).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.collectibles.json");
            if (stream == null) raw = "[]";
            else
            {
                using var reader = new StreamReader(stream);
                raw = reader.ReadToEnd();
            }
        }
        catch (IOException) { raw = "[]"; }
        if (settings != null) raw = LocalizeCatalog(raw, settings);
        List<Dictionary<string, object?>> categories;
        try
        {
            var root = JsonNode.Parse(raw) as JsonArray ?? [];
            categories = root.OfType<JsonObject>().Select(node => (Dictionary<string, object?>)NodeToObject(node)!).ToList();
        }
        catch (JsonException) { categories = []; }
        // Collectibles.parse sorts the mirror by descending sku_id (BigInt), then appends the
        // synthetic Orbs category only when no mirrored product is the Orbs badge.
        categories = categories.OrderByDescending(category => CatalogSkuId(category)).ToList();
        if (!categories.Any(category => Products(category).Any(product => Equals(product.GetValueOrDefault("sku_id"), OrbsBadgeSku))))
            categories.Add(OrbsCategory());
        var effects = CatalogEffects();
        var products = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        var items = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
        foreach (var category in categories)
        {
            category["unpublished_at"] = null;
            foreach (var product in Products(category)) IndexCatalogProduct(product, products, items, effects);
        }
        var hydrated = new HashSet<Dictionary<string, object?>>(ReferenceEqualityComparer.Instance);
        foreach (var sku in products.Keys.ToArray())
            if (!CatalogUsable(products[sku], items, hydrated)) products.Remove(sku);
        foreach (var sku in items.Keys.ToArray())
            if (ItemType(items[sku]) == 1 && items[sku].GetValueOrDefault("effects") is not object[]) items.Remove(sku);
        foreach (var category in categories)
        {
            category["products"] = Products(category).Where(product => CatalogUsable(product, items, hydrated)).ToArray();
            if (category.GetValueOrDefault("hero_ranking") is object[] ranking)
                category["hero_ranking"] = ranking.OfType<string>().Where(products.ContainsKey).ToArray();
        }
        return new MirroredCatalog(categories, products);
    }

    private static BigInteger CatalogSkuId(Dictionary<string, object?> category) =>
        BigInteger.TryParse(category["sku_id"] as string, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sku) ? sku : BigInteger.Zero;

    // profile-effects.json (the second Collectibles source) is not committed at e9d908f3 and every
    // PROFILE_EFFECT item in the embedded mirror already carries its effects inline, so this map is
    // normally empty; it fills effect items lacking effects only when the resource is present.
    private static Dictionary<string, Dictionary<string, object?>> CatalogEffects()
    {
        try
        {
            using var stream = typeof(CommunityEndpoints).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.profile-effects.json");
            if (stream == null) return new(StringComparer.Ordinal);
            using var reader = new StreamReader(stream);
            if (JsonNode.Parse(reader.ReadToEnd()) is not JsonArray rows) return new(StringComparer.Ordinal);
            var map = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
            foreach (var row in rows.OfType<JsonObject>())
                if (NodeToObject(row) is Dictionary<string, object?> item && item["sku_id"] is string sku) map[sku] = item;
            return map;
        }
        catch (Exception e) when (e is JsonException or IOException) { return new(StringComparer.Ordinal); }
    }

    // JSON -> the dictionary/array/scalar shape the shop handlers read (type stays an int, sku ids stay strings).
    private static object? NodeToObject(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, value) in obj) dict[key] = NodeToObject(value);
                return dict;
            case JsonArray arr:
                var list = new object[arr.Count];
                for (var i = 0; i < arr.Count; i++) list[i] = NodeToObject(arr[i]);
                return list;
            case JsonValue val:
                return val.GetValueKind() switch
                {
                    JsonValueKind.String => val.GetValue<string>(),
                    JsonValueKind.Number => CatalogNumber(val),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                };
            default:
                return null;
        }
    }

    // Boxed as the narrowest numeric type that holds the value: the shop handlers test `is int`
    // for a product's type, so numbers must not widen to long/double through a common-type ternary.
    private static object CatalogNumber(JsonValue val)
    {
        if (val.TryGetValue<int>(out var i)) return i;
        if (val.TryGetValue<long>(out var l)) return l;
        return val.GetValue<double>();
    }

    private static Dictionary<string, object?>[] CatalogItems(Dictionary<string, object?> product) =>
        product.GetValueOrDefault("items") is object[] items ? items.OfType<Dictionary<string, object?>>().ToArray() : [];

    private static Dictionary<string, object?>[] CatalogChildren(Dictionary<string, object?> product, string key) =>
        product.GetValueOrDefault(key) is object[] rows ? rows.OfType<Dictionary<string, object?>>().ToArray() : [];

    private static int ItemType(Dictionary<string, object?> item) => item.GetValueOrDefault("type") is int type ? type : -1;

    private static bool CatalogDetailed(Dictionary<string, object?> product) =>
        CatalogItems(product).Any(item =>
            item.GetValueOrDefault("asset") is string { Length: > 0 } ||
            item.GetValueOrDefault("effects") is object[] ||
            item.GetValueOrDefault("layers") is object[]);

    // Collectibles.parse index(): effects fill-in, free prices, listing/premium/badge stamps, and
    // the detailed-copy-wins product/item maps. Bundled and variant children index recursively.
    private static void IndexCatalogProduct(Dictionary<string, object?> product, Dictionary<string, Dictionary<string, object?>> products, Dictionary<string, Dictionary<string, object?>> items, Dictionary<string, Dictionary<string, object?>> effects)
    {
        if (product.GetValueOrDefault("items") is object[] rawItems)
        {
            var merged = new object[rawItems.Length];
            for (var i = 0; i < rawItems.Length; i++)
            {
                if (rawItems[i] is Dictionary<string, object?> item && ItemType(item) == 1 && item.GetValueOrDefault("effects") is not object[]
                    && item.GetValueOrDefault("sku_id") is string effectSku && effects.TryGetValue(effectSku, out var fill))
                {
                    var combined = new Dictionary<string, object?>(fill);
                    foreach (var (key, value) in item) combined[key] = value;
                    merged[i] = combined;
                }
                else merged[i] = rawItems[i];
            }
            product["items"] = merged;
        }
        // parse() rebuilds prices through Object.fromEntries, so a missing prices becomes {}.
        if (product.GetValueOrDefault("prices") is not Dictionary<string, object?> prices) product["prices"] = prices = new();
        foreach (var group in prices.Values.OfType<Dictionary<string, object?>>())
            if (group.GetValueOrDefault("country_prices") is Dictionary<string, object?> country && country["prices"] is object[] listed)
                foreach (var price in listed.OfType<Dictionary<string, object?>>()) price["amount"] = 0;
        product["unpublished_at"] = null;
        if (product.GetValueOrDefault("store_listing_id") is null) product["store_listing_id"] = product.GetValueOrDefault("sku_id");
        product["premium_type"] = 2;
        product["hide_badge"] = !OrbsExclusive(product);
        if (product.GetValueOrDefault("sku_id") is string sku)
        {
            var known = products.GetValueOrDefault(sku);
            if (known == null || (CatalogDetailed(product) && !CatalogDetailed(known)) || CatalogItems(product).Length > CatalogItems(known).Length)
                products[sku] = product;
        }
        foreach (var item in CatalogItems(product))
        {
            if (item.GetValueOrDefault("sku_id") is not string itemSku) continue;
            var known = items.GetValueOrDefault(itemSku);
            if (known == null || item.Count > known.Count) items[itemSku] = item;
        }
        foreach (var child in CatalogChildren(product, "bundled_products")) IndexCatalogProduct(child, products, items, effects);
        foreach (var child in CatalogChildren(product, "variants")) IndexCatalogProduct(child, products, items, effects);
    }

    // Collectibles.parse usable(): hydrate items from the items map (once per product object), then
    // the external-SKU gate (the Orbs badge is the one exception) and the profile-effect gate,
    // recursing into bundled and variant children.
    private static bool CatalogUsable(Dictionary<string, object?> product, Dictionary<string, Dictionary<string, object?>> items, HashSet<Dictionary<string, object?>> hydrated)
    {
        if (hydrated.Add(product))
            product["items"] = CatalogItems(product).Select(item => item.GetValueOrDefault("sku_id") is string sku && items.TryGetValue(sku, out var canonical) ? (object)canonical : item).ToArray();
        if (product.GetValueOrDefault("type") is int type && type == 3000 && !Equals(product["sku_id"], OrbsBadgeSku)) return false;
        if (CatalogItems(product).Any(item => ItemType(item) == 1 && item.GetValueOrDefault("effects") is not object[])) return false;
        return CatalogChildren(product, "bundled_products").All(child => CatalogUsable(child, items, hydrated))
            && CatalogChildren(product, "variants").All(child => CatalogUsable(child, items, hydrated));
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

    private static readonly HashSet<string> StorefrontCategoryFields = new(StringComparer.Ordinal)
    {
        "sku_id", "name", "summary", "store_listing_id", "products", "unpublished_at",
        "hero_banner_display_config", "position", "customized",
    };

    // storefront.ts storefrontCollection: the category plus everything not in CATEGORY_FIELDS as
    // tenant metadata, and each product in its SKU form. hero_banner_display_config is renamed.
    private static Dictionary<string, object?> StorefrontOf(Dictionary<string, object?> category, bool includeProducts)
    {
        var id = category["sku_id"]?.ToString() ?? "";
        var created = StoreTimestamp(id);
        var products = (category["products"] as object[] ?? []).OfType<Dictionary<string, object?>>().ToArray();
        var ids = products.Select(entry => entry["sku_id"]?.ToString()).OfType<string>().ToArray();
        var metadata = new Dictionary<string, object?>();
        foreach (var (key, value) in category)
            if (!StorefrontCategoryFields.Contains(key)) metadata[key] = value;
        if (category.TryGetValue("hero_banner_display_config", out var heroConfig)) metadata["hero_display_config"] = heroConfig;
        var result = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["application_id"] = CollectiblesApplication,
            ["name"] = category["name"],
            ["description"] = category["summary"] ?? " ",
            ["product_ids"] = ids,
            ["created_at"] = created,
            ["updated_at"] = created,
            ["is_orbs_exclusive"] = OrbsExclusiveCategory(category),
            ["tenant_metadata"] = new Dictionary<string, object?> { ["collectibles"] = metadata },
            ["products"] = includeProducts ? products.Select(entry => StorefrontProduct(category, entry)).ToArray() : Array.Empty<object>(),
        };
        if (category["unpublished_at"] is not null)
            result["unpublish_settings"] = new Dictionary<string, object?> { ["will_unpublish_at"] = category["unpublished_at"] };
        return result;
    }

    private static Dictionary<string, object?> StorefrontProduct(Dictionary<string, object?> category, Dictionary<string, object?> entry)
    {
        var variants = StorefrontType(entry) == 2000 && entry["variants"] is object[] rows
            ? rows.OfType<Dictionary<string, object?>>().ToArray() : [];
        var options = variants.Length > 0
            ? new object[] { new Dictionary<string, object?> { ["name"] = entry["name"], ["option_values"] = variants.Select(VariantLabel).ToArray() } }
            : new object[] { new Dictionary<string, object?> { ["name"] = "default", ["option_values"] = new[] { "default" } } };
        var skus = variants.Length > 0
            ? variants.Select((variant, index) => StorefrontSku(variant, entry["sku_id"] as string ?? "", entry["name"] as string ?? "", VariantLabel(variant), index)).ToArray()
            : new[] { StorefrontSku(entry, entry["sku_id"] as string ?? "", "default", "default", 0) };
        var at = StoreTimestamp(entry["sku_id"]?.ToString() ?? "");
        var collectibles = new Dictionary<string, object?>
        {
            ["primary_collection_id"] = category["sku_id"],
            ["primary_collection_styles"] = entry.GetValueOrDefault("styles") ?? category.GetValueOrDefault("styles"),
            ["primary_collection_pdp_bg_url"] = category.GetValueOrDefault("pdp_bg_url"),
            ["primary_collection_will_unpublish_at"] = entry.GetValueOrDefault("unpublished_at"),
        };
        if (entry.ContainsKey("hide_badge")) collectibles["hide_badge"] = entry["hide_badge"];
        if (entry.ContainsKey("badge_override")) collectibles["badge_override"] = entry["badge_override"];
        return new Dictionary<string, object?>
        {
            ["id"] = entry["sku_id"],
            ["application_id"] = CollectiblesApplication,
            ["sku_ids"] = skus.Select(sku => sku["id"]).ToArray(),
            ["name"] = entry["name"],
            ["summary"] = entry["summary"] ?? "",
            ["options"] = options,
            ["created_at"] = at,
            ["updated_at"] = at,
            ["tenant_metadata"] = new Dictionary<string, object?> { ["collectibles"] = collectibles },
            ["skus"] = skus,
        };
    }

    private static Dictionary<string, object?> StorefrontSku(Dictionary<string, object?> product, string productId,
        string optionName, string optionValue, int position)
    {
        var type = StorefrontType(product);
        var bundle = type == 1000;
        var first = (product["items"] as object[] ?? []).OfType<Dictionary<string, object?>>().FirstOrDefault();
        var collectibles = new Dictionary<string, object?>
        {
            ["type"] = type,
            ["premium_type"] = product.GetValueOrDefault("premium_type") ?? 0,
        };
        if (type < 1000 && first is not null) collectibles["item"] = first;
        collectibles["option_selector_display_value"] = product.GetValueOrDefault("variant_value");
        collectibles["source_type"] = 1;
        collectibles["is_first_party"] = product.GetValueOrDefault("is_first_party") ?? false;
        var result = new Dictionary<string, object?>
        {
            ["id"] = product["sku_id"],
            ["type"] = bundle ? 4 : 2,
            ["product_line"] = 7,
            ["application_id"] = CollectiblesApplication,
            ["name"] = product["name"],
            ["description"] = product.GetValueOrDefault("summary") ?? "",
            ["flags"] = 4,
            ["slug"] = CollectibleSlug(product["name"] as string ?? ""),
            ["premium"] = false,
            ["exclusive"] = false,
            ["selected_options"] = new object[]
            {
                new Dictionary<string, object?> { ["option_name"] = optionName, ["option_value"] = optionValue },
            },
            ["product_id"] = productId,
            ["position"] = position,
            ["hierarchy_order"] = position,
            ["thumbnail_asset_id"] = null,
            ["tenant_metadata"] = new Dictionary<string, object?> { ["collectibles"] = collectibles },
            ["prices"] = product.GetValueOrDefault("prices") ?? new Dictionary<string, object?>(),
        };
        if (product.GetValueOrDefault("preview_assets") is object preview) result["preview_asset_paths"] = preview;
        if (bundle)
            result["bundled_skus"] = (product["bundled_products"] as object[] ?? []).OfType<Dictionary<string, object?>>()
                .Select(part =>
                {
                    var copy = new Dictionary<string, object?>(part);
                    copy.Remove("preview_assets");
                    return (object)StorefrontSku(copy, part["sku_id"] as string ?? "", "default", "default", 0);
                }).ToArray();
        return result;
    }

    private static int StorefrontType(Dictionary<string, object?> product) =>
        product.GetValueOrDefault("type") is int type ? type : -1;

    private static string VariantLabel(Dictionary<string, object?> variant) =>
        (variant.GetValueOrDefault("variant_label") ?? variant.GetValueOrDefault("name"))?.ToString() ?? "";

    // storefront.ts slug(): lowercase, NFKD, drop anything that is not a word, space or dash,
    // trim, then collapse whitespace and underscores into dashes.
    private static string CollectibleSlug(string name)
    {
        var normalized = Regex.Replace(name.ToLowerInvariant().Normalize(NormalizationForm.FormKD), "[^a-zA-Z0-9_\\s-]", "");
        return Regex.Replace(normalized.Trim(), "[\\s_]+", "-");
    }

    // storefront.ts timestamp(): a snowflake timestamp, or the epoch when the id is not one.
    private static string StoreTimestamp(string id) =>
        ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(value >> 22) + DiscordEpoch).UtcDateTime
                .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
            : DateTimeOffset.UnixEpoch.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string BuiltinArt(Request r, string sku, string slot, string hash) =>
        r.Http.RequestServices.GetRequiredService<InstanceSettings>().Cdn.TrimEnd('/') +
        "/media/v1/collectibles-shop/builtin/" + sku + "/" + slot + "?v=" + hash;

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
            // Collectibles.withCustom stamps every builtin pack with these before sorting.
            ["position"] = 0,
            ["customized"] = false,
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

    // admin/store/index.ts builtin rows over Collectibles.builtinCategories(): every mirrored pack
    // with its counted item types and catalog art. StoreIndex/PatchBuiltinPack overlay the local
    // customization rows (hidden/name/summary/position/art hashes) on top of these base rows, and
    // PatchBuiltinPack treats this list as the known-pack check, as upstream does.
    internal static object[] BuiltinStorePacks()
    {
        var mirrored = MirroredCatalogFor(null);
        var rows = new object[mirrored.Categories.Count];
        for (var i = 0; i < mirrored.Categories.Count; i++)
        {
            var category = mirrored.Categories[i];
            var counted = Products(category).Sum(product => CatalogItems(product).Count(item => ItemType(item) is 0 or 1 or 2 or 3));
            rows[i] = new Dictionary<string, object?>
            {
                ["sku_id"] = category["sku_id"],
                ["name"] = category.GetValueOrDefault("name") ?? "",
                ["summary"] = category.GetValueOrDefault("summary") ?? "",
                ["position"] = i,
                ["customized"] = false,
                ["logo"] = category.GetValueOrDefault("logo_url"),
                ["banner"] = category.GetValueOrDefault("catalog_banner_url") ?? category.GetValueOrDefault("hero_banner_url"),
                ["items"] = counted,
                ["hidden"] = false,
            };
        }
        return rows;
    }

    // shop/search.ts list(): one or many values, each split on commas, empties dropped.
    private static List<string> QueryList(Request r, string name)
    {
        var values = new List<string>();
        if (!r.Http.Request.Query.TryGetValue(name, out var raw)) return values;
        foreach (var value in raw)
            if (value != null)
                values.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries));
        return values;
    }

    // One entry per query value, kept whole (storefront/collections/index.ts list()).
    private static List<string> QueryValues(Request r, string name)
    {
        var values = new List<string>();
        if (!r.Http.Request.Query.TryGetValue(name, out var raw)) return values;
        foreach (var value in raw)
            if (value != null) values.Add(value);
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

    internal static object PowerupListings() => GuildPowerupListings();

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
