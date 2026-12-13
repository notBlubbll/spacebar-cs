// SPDX-License-Identifier: AGPL-3.0-or-later
// Store documentation gaps for https://docs.discord.food/resources/store
// (pages/resources/store.mdx, RouteHeader blocks), consolidated from Docs/StoreDocGaps.cs into
// Community/StoreDocs.cs next to StoreCatalog and registered from CommunityEndpoints.MapCommunity.
// The native server already serves the SKU/entitlement-backed subset (dbo.store_skus,
// dbo.entitlements, StoreCatalog, ClientCompatibility and MissingClientRoutes); this controller
// owns the documented routes and replaced the generic hub/fixture answers for the store routes
// whose documented shape differs.
//
// State that has no native table (store listings, store assets, storefronts, EULAs, publish
// states, price overrides, subscription plans) is kept in process-local registries: the schema
// has no upstream table to mirror (discord-oss ships most of these as fixtures) and a restart
// clears them, exactly like the existing partner/storefront registries.
//
// unverified: Discord's store back end (pricing, payment providers, promotions) is not reachable
// from this host. Amounts are read from the local SKU catalog (or 0), no payment is charged, and
// gateway events for purchases/consumables are not emitted.
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Spacebar.Server;

internal static class StoreDocs
{
    private const string StoreScope = "applications.store.update";
    private const string HdStreamingSku = "1285377810587979827";
    private const string ConfettiSku = "1316162456959057920";
    private const string SkuColumns = "id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type, created_at";
    private const string EntitlementColumns = "id, sku_id, application_id, user_id, guild_id, type, deleted, consumed, gift_code_flags, starts_at, ends_at";

    private static IConfiguration? Configuration;

    // ---- registration -------------------------------------------------------------------------

    public static void Map(WebApplication app)
    {
        Configuration = app.Configuration;

        // Application / SKU / listing management (session, bot token or OAuth2 store scope).
        Route(app, "POST", "/api/store/skus", CreateSku, oauthScope: StoreScope);
        Route(app, "GET", "/api/store/skus/{skuId}", GetSku, oauthScope: StoreScope);
        Route(app, "PATCH", "/api/store/skus/{skuId}", ModifySku, oauthScope: StoreScope);
        Route(app, "GET", "/api/store/skus/{skuId}/listings", SkuListings, oauthScope: StoreScope);
        Route(app, "POST", "/api/store/listings", CreateListing, oauthScope: StoreScope);
        Route(app, "GET", "/api/store/listings/{listingId}", GetListing, oauthScope: StoreScope);
        Route(app, "PATCH", "/api/store/listings/{listingId}", ModifyListing, oauthScope: StoreScope);
        Route(app, "DELETE", "/api/store/listings/{listingId}", DeleteListing, oauthScope: StoreScope);

        // Published listings are public.
        Route(app, "GET", "/api/store/published-listings/skus", PublishedListings, anonymous: true);
        Route(app, "GET", "/api/store/published-listings/applications/{applicationId}", ApplicationListing, anonymous: true);
        Route(app, "GET", "/api/store/published-listings/applications", BulkApplicationListings, anonymous: true);
        Route(app, "GET", "/api/store/published-listings/skus/{skuId}", SkuListing, anonymous: true);

        // Subscription plans. The bulk route sits below the single-SKU override ({skuId} matches
        // the literal "subscription-plans" segment otherwise).
        Route(app, "GET", "/api/store/skus/{skuId}/plans", SkuPlans, oauthScope: StoreScope);
        Route(app, "GET", "/api/store/published-listings/skus/{skuId}/subscription-plans", PublishedSkuPlans, anonymous: true);
        Route(app, "GET", "/api/store/published-listings/skus/subscription-plans", BulkPublishedSkuPlans, anonymous: true);
        Route(app, "GET", "/api/subscription-plans/{planId}/subscription-group-listing", SubscriptionGroupListing);

        // Purchase preview / purchase.
        Route(app, "GET", "/api/store/skus/{skuId}/purchase", PurchasePreview);
        Route(app, "POST", "/api/store/skus/{skuId}/purchase", CreatePurchase);

        // Store assets.
        Route(app, "GET", "/api/store/applications/{applicationId}/assets", ListAssets, oauthScope: StoreScope);
        Route(app, "POST", "/api/store/applications/{applicationId}/assets", CreateAsset, oauthScope: StoreScope);
        Route(app, "DELETE", "/api/store/applications/{applicationId}/assets/{assetId}", DeleteAsset, oauthScope: StoreScope);

        // Price tiers, EULA, store layout and publish states.
        Route(app, "GET", "/api/store/price-tiers", PriceTiers);
        Route(app, "GET", "/api/store/price-tiers/{priceTier}", PriceTier);
        Route(app, "GET", "/api/store/eulas/{eulaId}", GetEula);
        Route(app, "POST", "/api/store/eulas/{eulaId}", UpsertEula);
        Route(app, "PUT", "/api/store/eulas/{eulaId}", UpsertEula);
        Route(app, "PATCH", "/api/store/eulas/{eulaId}", UpsertEula);
        Route(app, "DELETE", "/api/store/eulas/{eulaId}", DeleteEula);
        Route(app, "GET", "/api/applications/{applicationId}/store-layout", StoreLayout);
        Route(app, "POST", "/api/applications/{applicationId}/storefront/publish", PublishStorefront);

        // Consumables.
        Route(app, "GET", "/api/store/consumable/pricing/{skuId}", ConsumablePricing);
        Route(app, "GET", "/api/users/@me/consumable/hd-streaming", GetHdStreaming);
        Route(app, "POST", "/api/users/@me/consumable/hd-streaming", ApplyHdStreaming);
        Route(app, "GET", "/api/users/@me/consumable/confetti", GetConfetti);
        Route(app, "POST", "/api/users/@me/consumable/confetti", ApplyConfetti);

        // Storefront.
        Route(app, "GET", "/api/applications/storefront/interactions/premium-button/{listingId}", PremiumButton);
        Route(app, "GET", "/api/storefront/collections/{collectionId}", StorefrontCollection);
        Route(app, "GET", "/api/storefront/products/{productId}", StorefrontProduct);
        Route(app, "GET", "/api/storefront/products/sku/{skuId}", StorefrontProductSku);
        Route(app, "GET", "/api/storefront/products/skus", StorefrontProducts);
        Route(app, "GET", "/api/storefront/skus/prices", StorefrontSkuPrices);

        // Partner SDK (Social Layer).
        Route(app, "GET", "/api/partner-sdk/application/{applicationId}/skus", SocialLayerSkus);
        Route(app, "POST", "/api/partner-sdk/application/{applicationId}/skus", CreateSocialLayerSku);
        Route(app, "GET", "/api/partner-sdk/applications/{applicationId}/storefront", GetStorefront);
        Route(app, "PUT", "/api/partner-sdk/applications/{applicationId}/storefront", PutStorefront);
        Route(app, "DELETE", "/api/partner-sdk/applications/{applicationId}/storefront", DeleteStorefront);
        Route(app, "GET", "/api/partner-sdk/applications/{applicationId}/storefront/skus/{skuId}", ApplicationSkuStorefront);
        Route(app, "GET", "/api/partner-sdk/guilds/{guildId}/application-storefront/skus/{skuId}", GuildSkuStorefront);
        app.MapMethods("/api/partner-sdk/guilds/{guildId}/application-storefront/skus/{skuId}/eligibility", ["GET", "POST"],
            (Func<HttpContext, Task<IResult>>)(context => Run(context, GuildSkuEligibility, false, null)));
        Route(app, "GET", "/api/partner-sdk/storefront-config", StorefrontConfig);
        Route(app, "GET", "/api/partner-sdk/storefront-eligibility", StorefrontEligibility);
        app.MapMethods("/api/partner-sdk/applications/{applicationId}/storefront/skus/{skuId}/eligibility", ["GET", "POST"],
            (Func<HttpContext, Task<IResult>>)(context => Run(context, ApplicationSkuEligibility, false, null)));
    }

    // ---- plumbing ------------------------------------------------------------------------------

    private static void Route(WebApplication app, string method, string path,
        Func<GuildRequest, Task<IResult>> handler, bool anonymous = false, string? oauthScope = null)
    {
        app.MapMethods(path, [method],
            (Func<HttpContext, Task<IResult>>)(http => Run(http, handler, anonymous, oauthScope)));
    }

    private static async Task<IResult> Run(HttpContext http, Func<GuildRequest, Task<IResult>> handler,
        bool anonymous, string? oauthScope)
    {
        var services = http.RequestServices;
        var ct = http.RequestAborted;
        try
        {
            var database = services.GetRequiredService<SpacebarDatabase>();
            var ids = services.GetRequiredService<SpacebarSnowflake>();
            await using var db = await database.OpenAsync(ct);
            long user = 0;
            if (!anonymous)
            {
                var sessions = services.GetRequiredService<SpacebarSessions>();
                user = await sessions.FindUserAsync(http.Request.Headers.Authorization.ToString(), ct)
                    ?? (oauthScope is null ? null : await OAuthUser(http, db, oauthScope, ct))
                    ?? 0;
                if (user == 0) return SpacebarHttp.Unauthenticated(http.Request);
            }
            if (anonymous)
                return await handler(new GuildRequest(http, new GuildStore(db, null, ct), 0, ids));
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var request = new GuildRequest(http, new GuildStore(db, tx, ct), user, ids);
            var result = await handler(request);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (GuildError error) { return error.Result; }
        catch (JsonException) { return GuildError.Invalid("Invalid JSON").Result; }
        catch (BadHttpRequestException error)
        {
            return Results.Json(new { code = 50035, message = error.Message }, statusCode: error.StatusCode);
        }
        catch (SqlException error) when (error.Number is 1205 or 2601 or 2627)
        {
            return Results.Json(new { code = 0, message = "Conflicting change; retry" }, statusCode: 409);
        }
    }

    // Opaque OAuth2 bearer tokens are stored hashed in dbo.oauth2_tokens. JWT-shaped tokens are
    // not opaque access tokens and are left to the session resolver.
    private static async Task<long?> OAuthUser(HttpContext http, SqlConnection db, string? requiredScope, CancellationToken ct)
    {
        string header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || header.Length <= 7) return null;
        string token = header[7..];
        if (token.Contains('.')) return null;
        await using var cmd = AccountSql.Command(db,
            "SELECT user_id, scopes FROM dbo.oauth2_tokens WHERE access_token_hash=@hash AND expires_at>SYSUTCDATETIME()",
            null, ("hash", OAuth2Routes.Hash(token)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        long user = reader.GetInt64(0);
        string scopes = reader.IsDBNull(1) ? "[]" : reader.GetString(1);
        if (requiredScope is not null)
        {
            string[] parsed;
            try { parsed = JsonSerializer.Deserialize<string[]>(scopes) ?? []; }
            catch (JsonException) { parsed = []; }
            if (!parsed.Contains(requiredScope, StringComparer.Ordinal)) throw new GuildError(403, 50001, "Missing Access");
        }
        return user;
    }

    // ---- shared projections --------------------------------------------------------------------

    private static string Str(object? value) => value?.ToString() ?? "";
    private static int Int(object? value) => value is null or DBNull ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    private static long Long(object? value) => value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    private static bool Bool(object? value) => value is bool flag && flag;
    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);
    private static long? ParseId(object? value) =>
        long.TryParse(value?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    private static string? Iso(object? value) => value switch
    {
        DateTime at => DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        DateTimeOffset at => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        string text when text.Length > 0 => text,
        _ => null,
    };

    private static string Query(GuildRequest r, string name) => r.Http.Request.Query[name].ToString();

    private static bool Localize(GuildRequest r) => !string.Equals(Query(r, "localize"), "false", StringComparison.OrdinalIgnoreCase);

    private static string Country(GuildRequest r)
    {
        var code = Query(r, "country_code");
        return code.Length == 2 && code.All(char.IsLetter) ? code.ToUpperInvariant() : "US";
    }

    // Localized strings serialize as the plain string for a localized request and as the
    // { default, localizations? } object for an unlocalized one (reference.mdx).
    private static object LocalizedOut(string text, bool localize) =>
        localize ? text : new Dictionary<string, object?> { ["default"] = text };

    private static string LocalizedIn(JsonElement value, string field, int min, int max)
    {
        if (value.ValueKind == JsonValueKind.String) return CheckLength(value.GetString()!, field, min, max);
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("default", out var fallback) && fallback.ValueKind == JsonValueKind.String)
            return CheckLength(fallback.GetString()!, field, min, max);
        throw GuildError.Invalid(field);
    }

    private static string CheckLength(string text, string field, int min, int max) =>
        text.Length >= min && text.Length <= max ? text : throw GuildError.Invalid(field);

    private static string RequiredLocalized(JsonElement body, string field, int min, int max) =>
        body.TryGetProperty(field, out var value) ? LocalizedIn(value, field, min, max) : throw GuildError.Invalid(field);

    private static string[] StringArray(JsonElement value, string field, int max = 100)
    {
        if (value.ValueKind != JsonValueKind.Array) throw GuildError.Invalid(field);
        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (result.Count >= max || item.ValueKind != JsonValueKind.String) throw GuildError.Invalid(field);
            result.Add(item.GetString()!);
        }
        return result.ToArray();
    }

    private static int[] IntArray(JsonElement value, string field, int max = 100)
    {
        if (value.ValueKind != JsonValueKind.Array) throw GuildError.Invalid(field);
        var result = new List<int>();
        foreach (var item in value.EnumerateArray())
        {
            if (result.Count >= max) throw GuildError.Invalid(field);
            result.Add(GuildInput.Number(item, field, 0, int.MaxValue));
        }
        return result.ToArray();
    }

    private static string[] IdArray(JsonElement value, string field, int max = 100)
    {
        if (value.ValueKind != JsonValueKind.Array) throw GuildError.Invalid(field);
        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (result.Count >= max) throw GuildError.Invalid(field);
            result.Add(Id(GuildInput.Id(item, field)));
        }
        return result.ToArray();
    }

    private static Dictionary<string, int> PriceMap(JsonElement value, string field)
    {
        if (value.ValueKind != JsonValueKind.Object) throw GuildError.Invalid(field);
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            if (result.Count >= 100 || property.Name.Length != 3) throw GuildError.Invalid(field);
            result[property.Name.ToLowerInvariant()] = GuildInput.Number(property.Value, field, 0, int.MaxValue);
        }
        return result;
    }

    private static string[] QueryIds(GuildRequest r, string name, int min, int max)
    {
        var raw = r.Http.Request.Query[name];
        var ids = new List<string>();
        foreach (var value in raw)
            foreach (var part in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                ids.Add(part);
        if (ids.Count < min || ids.Count > max || ids.Any(id => id.Length is < 1 or > 255)) throw GuildError.Invalid(name);
        return ids.ToArray();
    }

    private static long ApplicationId(GuildRequest r) =>
        long.TryParse(r.Route("applicationId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw new GuildError(404, 10002, "Unknown Application");

    private static long GuildId(GuildRequest r) =>
        long.TryParse(r.Route("guildId"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw GuildError.Guild();

    private static async Task<bool> ApplicationExists(GuildRequest r, long id) =>
        await r.Db.Scalar("SELECT 1 FROM dbo.applications WHERE id=@id", ("id", id)) is not null;

    private static async Task<GuildRow> RequireApplication(GuildRequest r, long id, bool requireOwner = true)
    {
        var application = (await r.Db.Rows("SELECT id,name,owner_id,bot_user_id FROM dbo.applications WHERE id=@id", ("id", id)))
            .SingleOrDefault() ?? throw new GuildError(404, 10002, "Unknown Application");
        if (requireOwner && r.User != 0)
        {
            var owner = ParseId(application.GetValueOrDefault("owner_id"));
            var bot = ParseId(application.GetValueOrDefault("bot_user_id"));
            if (owner != r.User && bot != r.User) throw new GuildError(403, 50001, "Missing Access");
        }
        return application;
    }

    private static GuildError UnknownSku() => new(404, 10027, "Unknown SKU");
    private static GuildError UnknownListing() => new(404, 10027, "Unknown Store Listing");

    private static async Task<GuildRow?> TrySkuRow(GuildRequest r, string sku) =>
        (await r.Db.Rows($"SELECT {SkuColumns} FROM dbo.store_skus WHERE id=@id", ("id", sku))).SingleOrDefault();

    private static async Task<GuildRow> SkuRow(GuildRequest r, string sku) =>
        await TrySkuRow(r, sku) ?? throw UnknownSku();

    private static async Task RequireChannel(GuildRequest r, long channelId)
    {
        if (await r.Db.Scalar("SELECT 1 FROM dbo.channels WHERE id=@id", ("id", channelId)) is null) throw GuildError.Channel();
    }

    private static async Task RequireMessage(GuildRequest r, long channelId, long messageId)
    {
        if (await r.Db.Scalar("SELECT 1 FROM dbo.messages WHERE id=@id AND channel_id=@channel",
                ("id", messageId), ("channel", channelId)) is null)
            throw new GuildError(404, 10008, "Unknown Message");
    }

    // ---- process-local state -------------------------------------------------------------------

    private static readonly object Gate = new();

    private sealed class SkuExtras
    {
        public string? LegalNotice;
        public int[] Features = [];
        public int[] Genres = [];
        public string[] Locales = ["en-US"];
        public string[]? ManifestLabels;
        public string? DependentSkuId;
        public string[] BundledSkuIds = [];
        public int? PriceTier;
        public int? SalePriceTier;
        public Dictionary<string, int>? Price;
        public Dictionary<string, int>? SalePrice;
        public string? ReleaseDate;
    }

    private sealed class ListingRow
    {
        public long Id;
        public string SkuId = "";
        public long ApplicationId;
        public string Summary = "";
        public string? Description;
        public string? Tagline;
        public bool Published;
        public long? GuildId;
        public object[]? CarouselItems;
        public Dictionary<string, string?> Assets = new(StringComparer.Ordinal);
    }

    private sealed class AssetRow
    {
        public long Id;
        public long ApplicationId;
        public string Filename = "";
        public string MimeType = "application/octet-stream";
        public long Size;
        public int Width;
        public int Height;
    }

    private sealed class EulaRow
    {
        public string Name = "End User License Agreement";
        public string Content = "";
        public int Version = 1;
    }

    private sealed class PlanRow
    {
        public string Id = "";
        public string SkuId = "";
        public string Name = "";
        public int Interval = 1;
        public int IntervalCount = 1;
        public bool TaxInclusive = true;
        public bool Published = true;
        public int Price;
        public int? PriceTier;
    }

    private sealed class StorefrontRow
    {
        public long ApplicationId;
        public string Title = "";
        public string? LogoAssetId;
        public string? LightLogoAssetId;
        public object[] Pages = [];
    }

    private static readonly Dictionary<string, SkuExtras> SkuExtraRows = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, ListingRow> ListingRows = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, AssetRow> AssetRows = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, EulaRow> Eulas = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, PlanRow> PlanRows = new(StringComparer.Ordinal);
    private static readonly Dictionary<long, StorefrontRow> StorefrontRows = new();
    private static readonly Dictionary<string, int> PublishStates = new(StringComparer.Ordinal);

    private static SkuExtras ExtrasFor(string skuId)
    {
        lock (Gate)
        {
            if (!SkuExtraRows.TryGetValue(skuId, out var extras))
            {
                extras = new SkuExtras();
                SkuExtraRows[skuId] = extras;
            }
            return extras;
        }
    }

    private static void ApplyExtras(SkuExtras extras, JsonElement body)
    {
        if (body.TryGetProperty("legal_notice", out var legal)) extras.LegalNotice = LocalizedIn(legal, "legal_notice", 0, 1024);
        if (body.TryGetProperty("dependent_sku_id", out var dependent))
            extras.DependentSkuId = dependent.ValueKind == JsonValueKind.Null ? null : Id(GuildInput.Id(dependent, "dependent_sku_id"));
        if (body.TryGetProperty("bundled_skus", out var bundled)) extras.BundledSkuIds = IdArray(bundled, "bundled_skus");
        if (body.TryGetProperty("manifest_labels", out var labels))
            extras.ManifestLabels = labels.ValueKind == JsonValueKind.Null ? null : IdArray(labels, "manifest_labels");
        if (body.TryGetProperty("features", out var features)) extras.Features = IntArray(features, "features");
        if (body.TryGetProperty("locales", out var locales)) extras.Locales = StringArray(locales, "locales", 100);
        if (body.TryGetProperty("genres", out var genres)) extras.Genres = IntArray(genres, "genres");
        if (body.TryGetProperty("price_tier", out var tier))
            extras.PriceTier = tier.ValueKind == JsonValueKind.Null ? null : GuildInput.Number(tier, "price_tier", 1, int.MaxValue);
        if (body.TryGetProperty("sale_price_tier", out var saleTier))
            extras.SalePriceTier = saleTier.ValueKind == JsonValueKind.Null ? null : GuildInput.Number(saleTier, "sale_price_tier", 1, int.MaxValue);
        if (body.TryGetProperty("price", out var price)) extras.Price = PriceMap(price, "price");
        if (body.TryGetProperty("sale_price", out var sale)) extras.SalePrice = PriceMap(sale, "sale_price");
        if (body.TryGetProperty("release_date", out var release))
            extras.ReleaseDate = release.ValueKind == JsonValueKind.Null ? null : GuildInput.String(release, "release_date", 1, 64);
    }

    // ---- SKU projection ------------------------------------------------------------------------

    private static Dictionary<string, object?> SkuJson(GuildRow row, bool localize = true, bool withBundled = false)
    {
        string skuId = Str(row.GetValueOrDefault("id"));
        var json = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = skuId,
            ["type"] = Int(row.GetValueOrDefault("type")),
            ["application_id"] = Str(row.GetValueOrDefault("application_id")),
            ["product_line"] = Int(row.GetValueOrDefault("product_line")),
            ["flags"] = Long(row.GetValueOrDefault("flags")),
            ["name"] = LocalizedOut(Str(row.GetValueOrDefault("name")), localize),
            ["slug"] = Str(row.GetValueOrDefault("slug")),
            ["access_type"] = Int(row.GetValueOrDefault("access_type")),
            ["premium"] = Bool(row.GetValueOrDefault("premium")),
            ["exclusive"] = Bool(row.GetValueOrDefault("exclusive")),
            ["show_age_gate"] = false,
            ["created_at"] = Iso(row.GetValueOrDefault("created_at")),
            ["updated_at"] = Iso(row.GetValueOrDefault("created_at")),
        };
        lock (Gate)
        {
            if (SkuExtraRows.TryGetValue(skuId, out var extras))
            {
                json["features"] = extras.Features;
                json["genres"] = extras.Genres;
                json["locales"] = extras.Locales;
                if (extras.LegalNotice is { } legal) json["legal_notice"] = LocalizedOut(legal, localize);
                if (extras.DependentSkuId is { } dependent) json["dependent_sku_id"] = dependent;
                if (extras.ManifestLabels is { } labels) json["manifest_labels"] = labels;
                if (withBundled) json["bundled_sku_ids"] = extras.BundledSkuIds;
                if (extras.PriceTier is { } tier) json["price_tier"] = tier;
                if (extras.SalePriceTier is { } saleTier) json["sale_price_tier"] = saleTier;
                if (extras.Price is { } price) json["price"] = price;
                if (extras.SalePrice is { } sale) json["sale_price"] = sale;
                if (extras.ReleaseDate is { } release) json["release_date"] = release;
            }
            else
            {
                json["features"] = Array.Empty<int>();
                json["genres"] = Array.Empty<int>();
                json["locales"] = new[] { "en-US" };
                if (withBundled) json["bundled_sku_ids"] = Array.Empty<string>();
            }
        }
        return json;
    }

    private static int SkuAmount(GuildRow sku)
    {
        var skuId = Str(sku.GetValueOrDefault("id"));
        lock (Gate)
        {
            if (!SkuExtraRows.TryGetValue(skuId, out var extras)) return 0;
            if (extras.Price is { } price && price.TryGetValue("usd", out var amount)) return amount;
            return extras.PriceTier ?? 0;
        }
    }

    private static Dictionary<string, object?> PriceJson(GuildRow sku)
    {
        var skuId = Str(sku.GetValueOrDefault("id"));
        int amount = SkuAmount(sku);
        int? sale = null;
        lock (Gate)
            if (SkuExtraRows.TryGetValue(skuId, out var extras) && extras.SalePrice is { } salePrice && salePrice.TryGetValue("usd", out var value))
                sale = value;
        var json = new Dictionary<string, object?>
        {
            ["currency"] = "usd",
            ["currency_exponent"] = 2,
            ["amount"] = amount,
            ["premium"] = new Dictionary<string, object?>(),
        };
        if (sale is int saleAmount)
        {
            json["sale_amount"] = saleAmount;
            if (amount > 0) json["sale_percentage"] = (int)Math.Round(100.0 * (amount - saleAmount) / amount);
        }
        return json;
    }

    // ---- listings projection -------------------------------------------------------------------

    private static Dictionary<string, object?> ListingJson(ListingRow listing, GuildRow sku, bool localize = true)
    {
        var json = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Id(listing.Id),
            ["sku"] = SkuJson(sku, localize),
            ["summary"] = LocalizedOut(listing.Summary, localize),
            ["description"] = listing.Description is null ? null : LocalizedOut(listing.Description, localize),
            ["tagline"] = listing.Tagline is null ? null : LocalizedOut(listing.Tagline, localize),
            ["published"] = listing.Published,
            ["benefits"] = Array.Empty<object>(),
            ["thumbnail"] = null,
        };
        if (listing.CarouselItems is { } carousel) json["carousel_items"] = carousel;
        return json;
    }

    private static Dictionary<string, object?> SyntheticListingJson(string listingId, GuildRow sku, bool published, bool localize)
    {
        var json = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = listingId,
            ["sku_id"] = listingId,
            ["sku"] = SkuJson(sku, localize),
            ["summary"] = LocalizedOut("", localize),
            ["description"] = null,
            ["published"] = published,
            ["benefits"] = Array.Empty<object>(),
            ["thumbnail"] = null,
        };
        return json;
    }

    private static async Task<List<Dictionary<string, object?>>> PublishedForApplication(GuildRequest r, long applicationId, bool localize)
    {
        var skus = await r.Db.Rows($"SELECT {SkuColumns} FROM dbo.store_skus WHERE application_id=@app ORDER BY created_at,id", ("app", applicationId));
        var result = new List<Dictionary<string, object?>>();
        foreach (var sku in skus)
        {
            var skuId = Str(sku.GetValueOrDefault("id"));
            ListingRow? listing;
            int state;
            lock (Gate)
            {
                listing = ListingRows.Values.Where(row => row.SkuId == skuId && row.Published).OrderBy(row => row.Id).FirstOrDefault();
                PublishStates.TryGetValue(applicationId + ":" + skuId, out state);
            }
            if (state == 1) continue;
            result.Add(listing is null ? SyntheticListingJson(skuId, sku, true, localize) : ListingJson(listing, sku, localize));
        }
        return result;
    }

    // ---- SKU routes ----------------------------------------------------------------------------

    private static async Task<IResult> ApplicationSkus(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        bool localize = Localize(r);
        bool withBundled = string.Equals(Query(r, "with_bundled_skus"), "true", StringComparison.OrdinalIgnoreCase);
        var rows = await r.Db.Rows($"SELECT {SkuColumns} FROM dbo.store_skus WHERE application_id=@app ORDER BY created_at,id", ("app", applicationId));
        return Results.Json(rows.Select(row => SkuJson(row, localize, withBundled)).ToArray());
    }

    private static async Task<IResult> CreateSku(GuildRequest r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "type", "application_id", "name", "flags", "legal_notice", "dependent_sku_id",
            "bundled_skus", "access_type", "manifest_labels", "features", "locales", "genres", "content_ratings",
            "system_requirements", "price_tier", "price", "sale_price_tier", "sale_price", "release_date");
        long applicationId = body.TryGetProperty("application_id", out var appValue)
            ? GuildInput.Id(appValue, "application_id") : throw GuildError.Invalid("application_id");
        await RequireApplication(r, applicationId);
        int type = body.TryGetProperty("type", out var typeValue) ? GuildInput.Number(typeValue, "type", 1, 6) : throw GuildError.Invalid("type");
        string name = RequiredLocalized(body, "name", 1, 256);
        long flags = 0;
        if (body.TryGetProperty("flags", out var flagsValue))
        {
            flags = GuildInput.Number(flagsValue, "flags", 0, int.MaxValue);
            // Only AVAILABLE (1 << 2) can be set by the API.
            if ((flags & ~4L) != 0) throw GuildError.Invalid("flags");
        }
        int accessType = body.TryGetProperty("access_type", out var accessValue) ? GuildInput.Number(accessValue, "access_type", 1, 2) : 1;
        string skuId = Id(r.Next());
        string slug = Slug(name);
        if (await r.Db.Scalar("SELECT 1 FROM dbo.store_skus WHERE slug=@slug", ("slug", slug)) is not null) slug += "-" + skuId;
        await r.Db.Write("""
            INSERT INTO dbo.store_skus (id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type)
            VALUES (@id, @app, @type, 6, @name, @slug, 0, 0, @flags, @access)
            """, ("id", skuId), ("app", applicationId), ("type", type), ("name", name), ("slug", slug),
            ("flags", flags), ("access", accessType));
        var extras = ExtrasFor(skuId);
        lock (Gate) ApplyExtras(extras, body);
        return Results.Json(SkuJson(await SkuRow(r, skuId)));
    }

    private static string Slug(string name)
    {
        var builder = new StringBuilder();
        foreach (var character in name.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character)) builder.Append(character);
            else if (builder.Length > 0 && builder[^1] != '-') builder.Append('-');
        }
        var slug = builder.ToString().Trim('-');
        if (slug.Length == 0) slug = "sku";
        return slug.Length > 240 ? slug[..240] : slug;
    }

    private static async Task<IResult> GetSku(GuildRequest r) =>
        Results.Json(SkuJson(await SkuRow(r, r.Route("skuId")), Localize(r)));

    private static async Task<IResult> ModifySku(GuildRequest r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "name", "flags", "legal_notice", "dependent_sku_id", "bundled_skus", "access_type",
            "manifest_labels", "features", "locales", "genres", "content_ratings", "system_requirements",
            "price_tier", "price", "sale_price_tier", "sale_price", "release_date");
        string skuId = r.Route("skuId");
        var row = await SkuRow(r, skuId);
        if (ParseId(row.GetValueOrDefault("application_id")) is long applicationId) await RequireApplication(r, applicationId);
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (body.TryGetProperty("name", out var nameValue)) fields["name"] = LocalizedIn(nameValue, "name", 1, 256);
        if (body.TryGetProperty("flags", out var flagsValue))
        {
            long flags = GuildInput.Number(flagsValue, "flags", 0, int.MaxValue);
            if ((flags & ~4L) != 0) throw GuildError.Invalid("flags");
            fields["flags"] = flags;
        }
        if (body.TryGetProperty("access_type", out var accessValue)) fields["access_type"] = GuildInput.Number(accessValue, "access_type", 1, 2);
        await r.Db.Update("store_skus", fields, "id=@id", ("id", skuId));
        lock (Gate) ApplyExtras(ExtrasFor(skuId), body);
        return Results.Json(SkuJson(await SkuRow(r, skuId)));
    }

    private static async Task<IResult> SkuListings(GuildRequest r)
    {
        var sku = await SkuRow(r, r.Route("skuId"));
        List<ListingRow> listings;
        string skuId = Str(sku.GetValueOrDefault("id"));
        lock (Gate) listings = ListingRows.Values.Where(row => row.SkuId == skuId).OrderBy(row => row.Id).ToList();
        if (listings.Count == 0)
            return Results.Json(new[] { SyntheticListingJson(skuId, sku, true, Localize(r)) });
        return Results.Json(listings.Select(row => ListingJson(row, sku, Localize(r))).ToArray());
    }

    // ---- listing routes ------------------------------------------------------------------------

    private static async Task<IResult> CreateListing(GuildRequest r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "application_id", "sku_id", "child_sku_ids", "summary", "description", "tagline", "published",
            "carousel_items", "guild_id", "thumbnail_asset_id", "preview_video_asset_id", "header_background_asset_id",
            "header_logo_dark_theme_asset_id", "header_logo_light_theme_asset_id", "box_art_asset_id",
            "hero_background_asset_id", "hero_video_asset_id");
        long applicationId = body.TryGetProperty("application_id", out var appValue)
            ? GuildInput.Id(appValue, "application_id") : throw GuildError.Invalid("application_id");
        await RequireApplication(r, applicationId);
        string skuId = body.TryGetProperty("sku_id", out var skuValue)
            ? GuildInput.String(skuValue, "sku_id", 1, 255) : throw GuildError.Invalid("sku_id");
        var sku = await SkuRow(r, skuId);
        if (ParseId(sku.GetValueOrDefault("application_id")) is long skuApplication && skuApplication != applicationId)
            throw UnknownSku();
        var listing = new ListingRow
        {
            Id = r.Next(),
            SkuId = skuId,
            ApplicationId = applicationId,
            Summary = RequiredLocalized(body, "summary", 1, 1024),
            Description = RequiredLocalized(body, "description", 1, 8192),
            Tagline = body.TryGetProperty("tagline", out var tagline) ? LocalizedIn(tagline, "tagline", 0, 1024) : null,
            Published = body.TryGetProperty("published", out var published) && GuildInput.Bool(published, "published"),
            GuildId = body.TryGetProperty("guild_id", out var guildValue) && guildValue.ValueKind != JsonValueKind.Null
                ? GuildInput.Id(guildValue, "guild_id") : null,
            CarouselItems = body.TryGetProperty("carousel_items", out var carousel) ? CarouselItems(carousel, "carousel_items") : null,
        };
        foreach (var field in new[] { "thumbnail_asset_id", "preview_video_asset_id", "header_background_asset_id",
                     "header_logo_dark_theme_asset_id", "header_logo_light_theme_asset_id", "box_art_asset_id",
                     "hero_background_asset_id", "hero_video_asset_id" })
            if (body.TryGetProperty(field, out var asset) && asset.ValueKind != JsonValueKind.Null)
                listing.Assets[field] = Id(GuildInput.Id(asset, field));
        lock (Gate) ListingRows[Id(listing.Id)] = listing;
        return Results.Json(ListingJson(listing, sku, Localize(r)));
    }

    private static object[]? CarouselItems(JsonElement value, string field)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Array) throw GuildError.Invalid(field);
        var items = new List<object>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || items.Count >= 100) throw GuildError.Invalid(field);
            GuildInput.Only(item, "youtube_video_id", "asset_id", "thumbnail_asset_id", "background_asset_id", "label", "label_icon_asset_id");
            bool hasVideo = item.TryGetProperty("youtube_video_id", out var video) && video.ValueKind == JsonValueKind.String;
            bool hasAsset = item.TryGetProperty("asset_id", out var asset) && asset.ValueKind == JsonValueKind.String;
            if (hasVideo == hasAsset) throw GuildError.Invalid(field);
            var shaped = new Dictionary<string, object?>();
            foreach (var property in item.EnumerateObject()) shaped[property.Name] = property.Value.Clone();
            items.Add(shaped);
        }
        return items.ToArray();
    }

    private static async Task<IResult> GetListing(GuildRequest r)
    {
        string listingId = r.Route("listingId");
        ListingRow? listing;
        lock (Gate) ListingRows.TryGetValue(listingId, out listing);
        if (listing is not null)
            return Results.Json(ListingJson(listing, await SkuRow(r, listing.SkuId), Localize(r)));
        // The published routes synthesize listing ids from SKU ids, so a SKU id is a valid lookup.
        var sku = await TrySkuRow(r, listingId) ?? throw UnknownListing();
        return Results.Json(SyntheticListingJson(listingId, sku, true, Localize(r)));
    }

    private static async Task<IResult> ModifyListing(GuildRequest r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "child_sku_ids", "summary", "description", "tagline", "published", "carousel_items", "guild_id",
            "thumbnail_asset_id", "preview_video_asset_id", "header_background_asset_id", "header_logo_dark_theme_asset_id",
            "header_logo_light_theme_asset_id", "box_art_asset_id", "hero_background_asset_id", "hero_video_asset_id");
        ListingRow listing;
        lock (Gate) listing = ListingRows.GetValueOrDefault(r.Route("listingId")) ?? throw UnknownListing();
        if (body.TryGetProperty("summary", out var summary)) listing.Summary = LocalizedIn(summary, "summary", 1, 1024);
        if (body.TryGetProperty("description", out var description)) listing.Description = LocalizedIn(description, "description", 1, 8192);
        if (body.TryGetProperty("tagline", out var tagline)) listing.Tagline = LocalizedIn(tagline, "tagline", 0, 1024);
        if (body.TryGetProperty("published", out var published)) listing.Published = GuildInput.Bool(published, "published");
        if (body.TryGetProperty("guild_id", out var guildValue))
            listing.GuildId = guildValue.ValueKind == JsonValueKind.Null ? null : GuildInput.Id(guildValue, "guild_id");
        if (body.TryGetProperty("carousel_items", out var carousel)) listing.CarouselItems = CarouselItems(carousel, "carousel_items");
        foreach (var field in new[] { "thumbnail_asset_id", "preview_video_asset_id", "header_background_asset_id",
                     "header_logo_dark_theme_asset_id", "header_logo_light_theme_asset_id", "box_art_asset_id",
                     "hero_background_asset_id", "hero_video_asset_id" })
            if (body.TryGetProperty(field, out var asset))
                listing.Assets[field] = asset.ValueKind == JsonValueKind.Null ? null : Id(GuildInput.Id(asset, field));
        return Results.Json(ListingJson(listing, await SkuRow(r, listing.SkuId), Localize(r)));
    }

    private static Task<IResult> DeleteListing(GuildRequest r)
    {
        lock (Gate)
        {
            if (!ListingRows.Remove(r.Route("listingId"))) throw UnknownListing();
        }
        return Task.FromResult(Results.NoContent());
    }

    // ---- published listings --------------------------------------------------------------------

    private static async Task<IResult> PublishedListings(GuildRequest r)
    {
        var raw = Query(r, "application_id");
        // The canary calls without a filter and expects the empty fixture.
        if (string.IsNullOrEmpty(raw)) return Results.Json(Array.Empty<object>());
        if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var applicationId) || applicationId <= 0)
            throw GuildError.Invalid("application_id");
        // Upstream fixture applications (Powerups, Collectibles) are not dbo.applications rows.
        if (applicationId == 1340102344645283891) return Results.Json(CommunityEndpoints.PowerupListings());
        if (!await ApplicationExists(r, applicationId)) return Results.Json(Array.Empty<object>());
        return Results.Json((await PublishedForApplication(r, applicationId, Localize(r))).ToArray());
    }

    private static async Task<IResult> ApplicationListing(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        if (!await ApplicationExists(r, applicationId)) throw new GuildError(404, 10002, "Unknown Application");
        var sku = (await r.Db.Rows($"SELECT TOP (1) {SkuColumns} FROM dbo.store_skus WHERE application_id=@app ORDER BY created_at,id",
            ("app", applicationId))).SingleOrDefault() ?? throw UnknownSku();
        return Results.Json(SyntheticListingJson(Str(sku.GetValueOrDefault("id")), sku, true, Localize(r)));
    }

    private static async Task<IResult> BulkApplicationListings(GuildRequest r)
    {
        var ids = QueryIds(r, "application_ids", 1, 100);
        bool localize = Localize(r);
        var result = new List<object>();
        foreach (var text in ids)
        {
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var applicationId) || applicationId <= 0)
                throw GuildError.Invalid("application_ids");
            var sku = (await r.Db.Rows($"SELECT TOP (1) {SkuColumns} FROM dbo.store_skus WHERE application_id=@app ORDER BY created_at,id",
                ("app", applicationId))).SingleOrDefault();
            if (sku is not null) result.Add(SyntheticListingJson(Str(sku.GetValueOrDefault("id")), sku, true, localize));
        }
        return Results.Json(result);
    }

    private static async Task<IResult> SkuListing(GuildRequest r)
    {
        var sku = await SkuRow(r, r.Route("skuId"));
        ListingRow? listing;
        lock (Gate) listing = ListingRows.Values.Where(row => row.SkuId == Str(sku.GetValueOrDefault("id")) && row.Published)
            .OrderBy(row => row.Id).FirstOrDefault();
        return Results.Json(listing is null
            ? SyntheticListingJson(Str(sku.GetValueOrDefault("id")), sku, true, Localize(r))
            : ListingJson(listing, sku, Localize(r)));
    }

    // ---- subscription plans --------------------------------------------------------------------

    private static List<PlanRow> PlansFor(GuildRequest r, GuildRow sku, bool includeUnpublished)
    {
        string skuId = Str(sku.GetValueOrDefault("id"));
        lock (Gate)
        {
            var plans = PlanRows.Values.Where(plan => plan.SkuId == skuId && (includeUnpublished || plan.Published))
                .OrderBy(plan => plan.Id, StringComparer.Ordinal).ToList();
            if (plans.Count == 0 && Int(sku.GetValueOrDefault("type")) is 5 or 6)
            {
                var plan = new PlanRow
                {
                    Id = Id(r.Next()), SkuId = skuId, Name = Str(sku.GetValueOrDefault("name")),
                    Price = SkuAmount(sku), PriceTier = SkuExtraRows.TryGetValue(skuId, out var extras) ? extras.PriceTier : null,
                };
                PlanRows[plan.Id] = plan;
                plans.Add(plan);
            }
            return plans;
        }
    }

    private static Dictionary<string, object?> PlanJson(PlanRow plan, bool publishedShape)
    {
        var json = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = plan.Id,
            ["name"] = plan.Name,
            ["sku_id"] = plan.SkuId,
            ["interval"] = plan.Interval,
            ["interval_count"] = plan.IntervalCount,
            ["tax_inclusive"] = plan.TaxInclusive,
            ["price_tier"] = plan.PriceTier,
        };
        if (publishedShape)
        {
            json["currency"] = "usd";
            json["price"] = plan.Price;
            json["prices"] = new Dictionary<string, object?>
            {
                ["0"] = new Dictionary<string, object?>
                {
                    ["country_prices"] = new Dictionary<string, object?>
                    {
                        ["country_code"] = "US",
                        ["prices"] = new object[]
                        {
                            new Dictionary<string, object?> { ["currency"] = "usd", ["amount"] = plan.Price, ["exponent"] = 2 },
                        },
                    },
                    ["payment_source_prices"] = new Dictionary<string, object?>(),
                },
            };
        }
        else
        {
            json["price"] = new Dictionary<string, int> { ["usd"] = plan.Price };
        }
        return json;
    }

    private static async Task<IResult> SkuPlans(GuildRequest r)
    {
        var sku = await SkuRow(r, r.Route("skuId"));
        return Results.Json(PlansFor(r, sku, true).Select(plan => PlanJson(plan, false)).ToArray());
    }

    private static async Task<IResult> PublishedSkuPlans(GuildRequest r)
    {
        // subscription-plans.ts answers res.sendStatus(404): Express sends text/plain.
        var sku = await TrySkuRow(r, r.Route("skuId"));
        string skuId = r.Route("skuId");
        if (sku is null && NitroPlans(skuId) is { } nitro)
            return Results.Json(SkuListingJson(skuId, null, nitro.EnumerateArray().Select(node => (object)node.Clone()).ToArray()));
        if (sku is null) return Results.Text("Not Found", statusCode: 404);
        return Results.Json(SkuListingJson(skuId, sku, PlansFor(r, sku, false).Select(plan => (object)PlanJson(plan, true)).ToArray()));
    }

    // The client decodes one SubscriptionListing (struct field list), not a bare plan array.
    private static Dictionary<string, object?> SkuListingJson(string skuId, GuildRow? sku, object[] plans) => new(StringComparer.Ordinal)
    {
        ["id"] = skuId,
        ["sku_id"] = skuId,
        ["application_id"] = sku is null ? null : sku.GetValueOrDefault("application_id"),
        ["image_asset"] = null,
        ["cover_image_asset"] = null,
        ["role_id"] = null,
        ["published"] = true,
        ["archived"] = false,
        ["soft_deleted"] = false,
        ["subscription_plans"] = plans,
        ["role_benefits"] = Array.Empty<object>(),
        ["full_server_gate"] = false,
        ["store_page_enabled"] = true,
        ["store_page_primary_color"] = null,
        ["store_page_trailer_url"] = null,
        ["store_page_show_subscriber_count"] = false,
        ["store_page_guild_products_default_sort"] = 0,
        ["server_shop_tab_order"] = 0,
        ["store_page_slug"] = null,
    };

    // The legacy free-Nitro SKUs only exist in the upstream store fixture.
    private static JsonElement? NitroPlans(string skuId)
    {
        using var stream = typeof(StoreDocs).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.store.json")
            ?? throw new InvalidDataException("Missing upstream store fixtures.");
        using var store = JsonDocument.Parse(stream);
        return store.RootElement.GetProperty("skuPlans").TryGetProperty(skuId, out var plans) ? plans.Clone() : null;
    }

    private static async Task<IResult> BulkPublishedSkuPlans(GuildRequest r)
    {
        var ids = QueryIds(r, "sku_ids", 1, 16);
        var plans = new List<object>();
        foreach (var skuId in ids)
            if (await TrySkuRow(r, skuId) is { } sku)
                plans.AddRange(PlansFor(r, sku, false).Select(plan => PlanJson(plan, true)));
        return Results.Json(plans);
    }

    private static Task<IResult> SubscriptionGroupListing(GuildRequest r)
    {
        string planId = r.Route("planId");
        PlanRow? plan;
        lock (Gate) PlanRows.TryGetValue(planId, out plan);
        string skuId = plan?.SkuId ?? planId;
        var listing = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = skuId,
            ["application_id"] = null,
            ["published"] = plan?.Published ?? false,
            ["soft_deleted"] = false,
            ["sku_flags"] = 0,
            ["image_asset"] = null,
            ["subscription_plans"] = plan is null ? Array.Empty<object>() : new object[] { PlanJson(plan, true) },
            ["store_listing_benefits"] = null,
        };
        return Task.FromResult<IResult>(Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = skuId,
            ["subscription_groups"] = Array.Empty<object>(),
            ["application_id"] = null,
            ["sku_flags"] = 0,
            ["published"] = plan?.Published ?? false,
            ["name"] = plan?.Name,
            ["description"] = null,
            ["subscription_listings_ids"] = new[] { skuId },
            ["subscription_listings"] = new object[] { listing },
        }));
    }

    // ---- purchase ------------------------------------------------------------------------------

    private static async Task<IResult> PurchasePreview(GuildRequest r)
    {
        var sku = await SkuRow(r, r.Route("skuId"));
        if (Int(sku.GetValueOrDefault("type")) is 5 or 6 && Query(r, "sku_subscription_plan_id").Length == 0)
            throw GuildError.Invalid("sku_subscription_plan_id");
        var currency = Query(r, "currency").ToLowerInvariant();
        if (currency.Length > 0 && (currency.Length != 3 || !currency.All(char.IsLetter))) throw GuildError.Invalid("currency");
        if (currency.Length == 0) currency = "usd";
        int amount = SkuAmount(sku);
        return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["id"] = Id(r.Next()),
            ["status"] = 1,
            ["currency"] = currency,
            ["subtotal"] = amount,
            ["tax"] = 0,
            ["total"] = amount,
            ["tax_inclusive"] = true,
            ["items"] = new object[]
            {
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["id"] = "0",
                    ["quantity"] = 1,
                    ["amount"] = amount,
                    ["proration"] = false,
                    ["subscription_plan_id"] = Query(r, "sku_subscription_plan_id").Length == 0 ? null : Query(r, "sku_subscription_plan_id"),
                    ["subscription_plan_price"] = null,
                    ["discounts"] = Array.Empty<object>(),
                    ["sku_id"] = Str(sku.GetValueOrDefault("id")),
                    ["unit_price"] = new Dictionary<string, object?> { ["currency"] = currency, ["amount"] = amount, ["exponent"] = 2 },
                    ["tenant_metadata"] = new Dictionary<string, object?>(),
                },
            },
            ["subscription_period_start"] = null,
            ["subscription_period_end"] = null,
        });
    }

    private static async Task<IResult> CreatePurchase(GuildRequest r)
    {
        var body = r.Http.Request.ContentLength is null or 0 ? JsonSerializer.SerializeToElement(new { }) : await r.Body();
        GuildInput.Only(body, "payment_source_id", "payment_source_token", "return_url", "country_code", "currency",
            "sku_subscription_plan_id", "gift", "gift_info_options", "test_mode", "expected_amount", "expected_currency",
            "purchase_token", "gateway_checkout_context", "load_id");
        string skuId = r.Route("skuId");
        var sku = await SkuRow(r, skuId);
        if (body.TryGetProperty("load_id", out var loadValue)) _ = GuildInput.String(loadValue, "load_id", 1, 255);
        if (Int(sku.GetValueOrDefault("type")) is 5 or 6 && !body.TryGetProperty("sku_subscription_plan_id", out _))
            throw GuildError.Invalid("sku_subscription_plan_id");
        int amount = SkuAmount(sku);
        if (body.TryGetProperty("expected_amount", out var expectedAmount) &&
            (expectedAmount.ValueKind != JsonValueKind.Number || !expectedAmount.TryGetInt32(out var expected) || expected != amount))
            throw GuildError.Invalid("expected_amount");
        if (body.TryGetProperty("expected_currency", out var expectedCurrency) &&
            (expectedCurrency.ValueKind != JsonValueKind.String ||
             !string.Equals(expectedCurrency.GetString(), "usd", StringComparison.OrdinalIgnoreCase)))
            throw GuildError.Invalid("expected_currency");
        bool gift = body.TryGetProperty("gift", out var giftValue) && GuildInput.Bool(giftValue, "gift");
        long applicationId = ParseId(sku.GetValueOrDefault("application_id")) ?? 0;
        var product = new Dictionary<string, object?> { ["name"] = Str(sku.GetValueOrDefault("name")), ["type"] = Int(sku.GetValueOrDefault("type")) };
        var entitlement = await AccountEndpoints.GrantEntitlement(r.Db.Connection, r.Db.Transaction!,
            r.Http.RequestServices.GetRequiredService<SpacebarSnowflake>(), r.User, skuId, product, applicationId, 1, r.Http.RequestAborted);
        return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["sku_id"] = skuId,
            ["entitlement"] = entitlement,
            ["subscription"] = null,
            ["entitlements"] = new[] { entitlement },
            ["applied_user_discounts"] = Array.Empty<object>(),
            ["gift_code"] = gift ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : null,
        });
    }

    // ---- store assets ---------------------------------------------------------------------------

    private static Dictionary<string, object?> AssetJson(AssetRow asset) => new(StringComparer.Ordinal)
    {
        ["id"] = Id(asset.Id),
        ["size"] = asset.Size,
        ["mime_type"] = asset.MimeType,
        ["filename"] = asset.Filename,
        ["width"] = asset.Width,
        ["height"] = asset.Height,
    };

    private static async Task<IResult> ListAssets(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        lock (Gate)
            return Results.Json(AssetRows.Values.Where(asset => asset.ApplicationId == applicationId)
                .OrderBy(asset => asset.Id).Select(AssetJson).ToArray());
    }

    private static async Task<IResult> CreateAsset(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        int max = Math.Clamp(Configuration!.GetValue("Spacebar:Store:MaxAssetBytes", 25 * 1024 * 1024), 1, 100 * 1024 * 1024);
        var (uploadedName, bytes) = await MediaStore.Multipart(r.Http.Request, max, r.Http.RequestAborted);
        var info = MediaContent.Detect(bytes);
        if (!info.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
            !info.Mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            throw GuildError.Invalid("files");
        var asset = new AssetRow
        {
            Id = r.Next(),
            ApplicationId = applicationId,
            Filename = MediaStore.CleanName(uploadedName),
            MimeType = info.Mime,
            Size = bytes.LongLength,
            Width = info.Width ?? 0,
            Height = info.Height ?? 0,
        };
        lock (Gate) AssetRows[Id(asset.Id)] = asset;
        return Results.Json(AssetJson(asset));
    }

    private static async Task<IResult> DeleteAsset(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        lock (Gate)
        {
            if (!AssetRows.TryGetValue(r.Route("assetId"), out var asset) || asset.ApplicationId != applicationId)
                throw new GuildError(404, 10002, "Unknown Store Asset");
            AssetRows.Remove(r.Route("assetId"));
        }
        return Results.NoContent();
    }

    // ---- price tiers, EULA, store layout, publish ----------------------------------------------

    private static Task<IResult> PriceTiers(GuildRequest r)
    {
        // Optional price_tier_type filter (1 guild role subscriptions, 2 guild products) narrows
        // nothing on this instance: tiers come from the catalog's own price overrides.
        lock (Gate)
        {
            var tiers = SkuExtraRows.Values.Where(extras => extras.PriceTier is not null)
                .Select(extras => extras.PriceTier!.Value).Distinct().OrderBy(tier => tier).ToArray();
            return Task.FromResult<IResult>(Results.Json(tiers));
        }
    }

    private static async Task<IResult> PriceTier(GuildRequest r)
    {
        if (!int.TryParse(r.Route("priceTier"), NumberStyles.None, CultureInfo.InvariantCulture, out var tier) || tier <= 0)
            throw new GuildError(404, 0, "Unknown price tier");
        Dictionary<string, int>? prices;
        lock (Gate)
            prices = SkuExtraRows.Values.Where(extras => extras.PriceTier == tier && extras.Price is not null)
                .Select(extras => extras.Price!).FirstOrDefault();
        return Results.Json(prices ?? new Dictionary<string, int>());
    }

    private static Task<IResult> GetEula(GuildRequest r)
    {
        string eulaId = r.Route("eulaId");
        lock (Gate)
        {
            Eulas.TryGetValue(eulaId, out var eula);
            return Task.FromResult<IResult>(Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = eulaId,
                ["name"] = eula?.Name ?? "End User License Agreement",
                ["content"] = eula?.Content ?? "",
                ["version"] = eula?.Version ?? 1,
            }));
        }
    }

    private static async Task<IResult> UpsertEula(GuildRequest r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "name", "content", "version");
        string eulaId = r.Route("eulaId");
        lock (Gate)
        {
            if (!Eulas.TryGetValue(eulaId, out var eula))
            {
                eula = new EulaRow();
                Eulas[eulaId] = eula;
            }
            if (body.TryGetProperty("name", out var name)) eula.Name = GuildInput.String(name, "name", 1, 256);
            if (body.TryGetProperty("content", out var content)) eula.Content = GuildInput.String(content, "content", 0, 1_000_000);
            if (body.TryGetProperty("version", out var version)) eula.Version = GuildInput.Number(version, "version", 1, int.MaxValue);
            return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = eulaId,
                ["name"] = eula.Name,
                ["content"] = eula.Content,
            });
        }
    }

    private static Task<IResult> DeleteEula(GuildRequest r)
    {
        lock (Gate) Eulas.Remove(r.Route("eulaId"));
        return Task.FromResult(Results.NoContent());
    }

    private static async Task<IResult> StoreLayout(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        var skus = await r.Db.Rows($"SELECT {SkuColumns} FROM dbo.store_skus WHERE application_id=@app ORDER BY created_at,id", ("app", applicationId));
        var subscriptions = new List<object>();
        var otps = new List<object>();
        var plans = new List<object>();
        foreach (var sku in skus)
        {
            var listing = SyntheticListingJson(Str(sku.GetValueOrDefault("id")), sku, true, true);
            if (Int(sku.GetValueOrDefault("type")) is 5 or 6)
            {
                subscriptions.Add(listing);
                plans.AddRange(PlansFor(r, sku, true).Select(plan => (object)PlanJson(plan, false)));
            }
            else otps.Add(listing);
        }
        return Results.Json(new { subscriptions, otps, subscription_plans = plans });
    }

    private static async Task<IResult> PublishStorefront(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        var body = await r.Body();
        GuildInput.Only(body, "publish_state", "sku_ids");
        int state = body.TryGetProperty("publish_state", out var stateValue)
            ? GuildInput.Number(stateValue, "publish_state", 1, 3) : throw GuildError.Invalid("publish_state");
        var skuIds = body.TryGetProperty("sku_ids", out var idsValue) ? IdArray(idsValue, "sku_ids", 255) : throw GuildError.Invalid("sku_ids");
        if (skuIds.Length == 0) throw GuildError.Invalid("sku_ids");
        var listings = new List<object>();
        foreach (var skuId in skuIds)
        {
            var sku = await SkuRow(r, skuId);
            if (ParseId(sku.GetValueOrDefault("application_id")) is long skuApplication && skuApplication != applicationId)
                throw UnknownSku();
            lock (Gate) PublishStates[applicationId + ":" + skuId] = state;
            listings.Add(SyntheticListingJson(skuId, sku, state != 1, true));
        }
        return Results.Json(new
        {
            store_layout_sku_ids = skuIds.Where(skuId =>
            {
                lock (Gate) return PublishStates.TryGetValue(applicationId + ":" + skuId, out var current) && current == 3;
            }).ToArray(),
            store_listings = listings,
        });
    }

    // ---- consumables ---------------------------------------------------------------------------

    private static async Task<Dictionary<string, object?>?> ActiveEntitlement(GuildRequest r, string sku)
    {
        await using var cmd = AccountSql.Command(r.Db.Connection,
            $"SELECT TOP (1) {EntitlementColumns} FROM dbo.entitlements WHERE user_id=@user AND sku_id=@sku AND deleted=0 AND consumed=0 ORDER BY created_at DESC, id DESC",
            r.Db.Transaction, ("user", r.User), ("sku", sku));
        await using var reader = await cmd.ExecuteReaderAsync(r.Http.RequestAborted);
        return await reader.ReadAsync(r.Http.RequestAborted) ? AccountEndpoints.ReadEntitlement(reader) : null;
    }

    private static async Task<long?> ActiveEntitlementId(GuildRequest r, string sku) =>
        await r.Db.Scalar("""
            SELECT TOP (1) id FROM dbo.entitlements
            WHERE user_id=@user AND sku_id=@sku AND deleted=0 AND consumed=0
            ORDER BY created_at DESC, id DESC
            """, ("user", r.User), ("sku", sku)) is long id ? id : null;

    private static async Task<IResult> ConsumablePricing(GuildRequest r)
    {
        string skuId = r.Route("skuId");
        var sku = await TrySkuRow(r, skuId);
        if (sku is null && skuId is not (HdStreamingSku or ConfettiSku)) throw UnknownSku();
        var price = sku is null
            ? new Dictionary<string, object?>
            {
                ["currency"] = "usd", ["currency_exponent"] = 2, ["amount"] = 0,
                ["premium"] = new Dictionary<string, object?>(),
            }
            : PriceJson(sku);
        return Results.Json(new { price });
    }

    private static async Task<IResult> GetHdStreaming(GuildRequest r) =>
        Results.Json(new { entitlement = await ActiveEntitlement(r, HdStreamingSku) });

    private static async Task<IResult> ApplyHdStreaming(GuildRequest r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "channel_id");
        long channelId = body.TryGetProperty("channel_id", out var channelValue)
            ? GuildInput.Id(channelValue, "channel_id") : throw GuildError.Invalid("channel_id");
        await RequireChannel(r, channelId);
        long entitlementId = await ActiveEntitlementId(r, HdStreamingSku) ?? throw new GuildError(404, 10004, "Unknown Entitlement");
        await r.Db.Write("UPDATE dbo.entitlements SET consumed=1 WHERE id=@id", ("id", entitlementId));
        return Results.NoContent();
    }

    private static async Task<IResult> GetConfetti(GuildRequest r)
    {
        var entitlement = await ActiveEntitlement(r, ConfettiSku);
        var count = await r.Db.Scalar("""
            SELECT COUNT(*) FROM dbo.entitlements
            WHERE user_id=@user AND sku_id=@sku AND deleted=0 AND consumed=0
            """, ("user", r.User), ("sku", ConfettiSku));
        return Results.Json(new { entitlement, num_potions = count is int potions ? potions : 0 });
    }

    private static async Task<IResult> ApplyConfetti(GuildRequest r)
    {
        var body = await r.Body();
        GuildInput.Only(body, "channel_id", "message_id", "emoji_name");
        long channelId = body.TryGetProperty("channel_id", out var channelValue)
            ? GuildInput.Id(channelValue, "channel_id") : throw GuildError.Invalid("channel_id");
        long messageId = body.TryGetProperty("message_id", out var messageValue)
            ? GuildInput.Id(messageValue, "message_id") : throw GuildError.Invalid("message_id");
        if (!body.TryGetProperty("emoji_name", out var emojiValue)) throw GuildError.Invalid("emoji_name");
        _ = GuildInput.String(emojiValue, "emoji_name", 1, 128);
        await RequireMessage(r, channelId, messageId);
        long entitlementId = await ActiveEntitlementId(r, ConfettiSku) ?? throw new GuildError(404, 10004, "Unknown Entitlement");
        await r.Db.Write("UPDATE dbo.entitlements SET consumed=1 WHERE id=@id", ("id", entitlementId));
        return Results.NoContent();
    }

    // ---- storefront ----------------------------------------------------------------------------

    private static Dictionary<string, object?> ProductSkuJson(GuildRow sku) => new(StringComparer.Ordinal)
    {
        ["id"] = Str(sku.GetValueOrDefault("id")),
        ["type"] = Int(sku.GetValueOrDefault("type")),
        ["product_line"] = Int(sku.GetValueOrDefault("product_line")),
        ["application_id"] = Str(sku.GetValueOrDefault("application_id")),
        ["name"] = Str(sku.GetValueOrDefault("name")),
        ["thumbnail_asset_id"] = null,
        ["slug"] = Str(sku.GetValueOrDefault("slug")),
        ["premium"] = Bool(sku.GetValueOrDefault("premium")),
        ["selected_options"] = Array.Empty<object>(),
        ["product_id"] = Str(sku.GetValueOrDefault("id")),
        ["position"] = 0,
        ["tenant_metadata"] = new Dictionary<string, object?>(),
    };

    private static Dictionary<string, object?> ProductJson(GuildRow sku) => new(StringComparer.Ordinal)
    {
        ["id"] = Str(sku.GetValueOrDefault("id")),
        ["application_id"] = Str(sku.GetValueOrDefault("application_id")),
        ["sku_ids"] = new[] { Str(sku.GetValueOrDefault("id")) },
        ["name"] = Str(sku.GetValueOrDefault("name")),
        ["options"] = Array.Empty<object>(),
        ["created_at"] = Iso(sku.GetValueOrDefault("created_at")),
        ["updated_at"] = Iso(sku.GetValueOrDefault("created_at")),
        ["tenant_metadata"] = new Dictionary<string, object?>(),
        ["skus"] = new object[] { ProductSkuJson(sku) },
    };

    private static async Task<IResult> PremiumButton(GuildRequest r)
    {
        string identifier = r.Route("listingId");
        ListingRow? listing;
        lock (Gate) ListingRows.TryGetValue(identifier, out listing);
        var sku = await TrySkuRow(r, listing?.SkuId ?? identifier);
        if (sku is null)
            return Results.Json(new Dictionary<string, object?>
            {
                ["skus"] = Array.Empty<object>(), ["store_listings"] = Array.Empty<object>(),
                ["subscription_plans"] = Array.Empty<object>(),
            });
        return Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["skus"] = new object[] { SkuJson(sku) },
            ["store_listings"] = new object[]
            {
                listing is null
                    ? SyntheticListingJson(identifier, sku, true, true)
                    : ListingJson(listing, sku),
            },
            ["subscription_plans"] = PlansFor(r, sku, true).Select(plan => (object)PlanJson(plan, true)).ToArray(),
        });
    }

    private static Task<IResult> StorefrontCollection(GuildRequest r) =>
        Task.FromResult<IResult>(new GuildError(404, 10027, "Unknown Collection"));

    private static async Task<IResult> StorefrontProduct(GuildRequest r)
    {
        var sku = await TrySkuRow(r, r.Route("productId")) ?? throw new GuildError(404, 10027, "Unknown Product");
        return Results.Json(ProductJson(sku));
    }

    private static async Task<IResult> StorefrontProductSku(GuildRequest r)
    {
        var sku = await TrySkuRow(r, r.Route("skuId")) ?? throw new GuildError(404, 10027, "Unknown Product");
        return Results.Json(ProductJson(sku));
    }

    private static async Task<IResult> StorefrontProducts(GuildRequest r)
    {
        if (!r.Http.Request.Query.ContainsKey("sku_ids")) return Results.Json(new { products = Array.Empty<object>() });
        var ids = QueryIds(r, "sku_ids", 1, 100);
        var products = new List<object>();
        foreach (var skuId in ids)
            if (await TrySkuRow(r, skuId) is { } sku)
                products.Add(ProductJson(sku));
        return Results.Json(new { products });
    }

    private static async Task<IResult> StorefrontSkuPrices(GuildRequest r)
    {
        var ids = QueryIds(r, "sku_ids", 1, 100);
        var prices = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var skuId in ids)
        {
            if (await TrySkuRow(r, skuId) is not { } sku) continue;
            prices[skuId] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["country_prices"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["country_code"] = Country(r),
                    ["prices"] = new object[]
                    {
                        new Dictionary<string, object?> { ["currency"] = "usd", ["amount"] = SkuAmount(sku), ["exponent"] = 2 },
                    },
                },
                ["payment_source_prices"] = new Dictionary<string, object?>(),
            };
        }
        return Results.Json(new { sku_prices = prices });
    }

    // ---- partner SDK ---------------------------------------------------------------------------

    private static async Task<IResult> SocialLayerSkus(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        var rows = await r.Db.Rows($"SELECT {SkuColumns} FROM dbo.store_skus WHERE application_id=@app AND product_line=14 ORDER BY created_at,id",
            ("app", applicationId));
        return Results.Json(rows.Select(row => SkuJson(row)).ToArray());
    }

    private static async Task<IResult> CreateSocialLayerSku(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        var body = await r.Body();
        GuildInput.Only(body, "name", "price_tier");
        string name = body.TryGetProperty("name", out var nameValue)
            ? GuildInput.String(nameValue, "name", 1, 256) : throw GuildError.Invalid("name");
        int priceTier = body.TryGetProperty("price_tier", out var tierValue)
            ? GuildInput.Number(tierValue, "price_tier", 1, int.MaxValue) : throw GuildError.Invalid("price_tier");
        string skuId = Id(r.Next());
        string slug = Slug(name);
        if (await r.Db.Scalar("SELECT 1 FROM dbo.store_skus WHERE slug=@slug", ("slug", slug)) is not null) slug += "-" + skuId;
        await r.Db.Write("""
            INSERT INTO dbo.store_skus (id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type)
            VALUES (@id, @app, 2, 14, @name, @slug, 0, 0, 4, 1)
            """, ("id", skuId), ("app", applicationId), ("name", name), ("slug", slug));
        lock (Gate) ExtrasFor(skuId).PriceTier = priceTier;
        return Results.Json(SkuJson(await SkuRow(r, skuId)));
    }

    private static Dictionary<string, object?> StorefrontJson(StorefrontRow row) => new(StringComparer.Ordinal)
    {
        ["application_id"] = Id(row.ApplicationId),
        ["title"] = row.Title,
        ["logo_asset_id"] = row.LogoAssetId,
        ["light_theme_logo_asset_id"] = row.LightLogoAssetId,
        ["pages"] = row.Pages,
        ["store_listings"] = Array.Empty<object>(),
        ["assets"] = Array.Empty<object>(),
        ["storefront_pricing"] = null,
    };

    private static async Task<IResult> GetStorefront(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        lock (Gate)
        {
            if (!StorefrontRows.TryGetValue(applicationId, out var row))
            {
                row = new StorefrontRow { ApplicationId = applicationId };
                StorefrontRows[applicationId] = row;
            }
            return Results.Json(StorefrontJson(row));
        }
    }

    private static async Task<IResult> PutStorefront(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        await RequireApplication(r, applicationId);
        var body = await r.Body();
        GuildInput.Only(body, "title", "logo_asset_id", "light_theme_logo_asset_id", "pages");
        var row = new StorefrontRow
        {
            ApplicationId = applicationId,
            Title = body.TryGetProperty("title", out var title) ? GuildInput.String(title, "title", 1, 256) : throw GuildError.Invalid("title"),
            LogoAssetId = OptionalAssetId(body, "logo_asset_id"),
            LightLogoAssetId = OptionalAssetId(body, "light_theme_logo_asset_id"),
            Pages = body.TryGetProperty("pages", out var pages) ? StorefrontPages(pages) : throw GuildError.Invalid("pages"),
        };
        lock (Gate) StorefrontRows[applicationId] = row;
        return Results.Json(StorefrontJson(row));
    }

    private static string? OptionalAssetId(JsonElement body, string field)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return Id(GuildInput.Id(value, field));
    }

    private static object[] StorefrontPages(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 5) throw GuildError.Invalid("pages");
        var pages = new List<object>();
        foreach (var page in value.EnumerateArray())
        {
            if (page.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("pages");
            GuildInput.Only(page, "title", "leaderboard", "sku_ids", "custom_sku_ids", "sections");
            var shaped = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (page.TryGetProperty("title", out var title)) shaped["title"] = GuildInput.String(title, "title", 1, 256);
            if (page.TryGetProperty("leaderboard", out var leaderboard)) shaped["leaderboard"] = StorefrontLeaderboard(leaderboard);
            shaped["sku_ids"] = page.TryGetProperty("sku_ids", out var skus) ? StringArray(skus, "sku_ids") : Array.Empty<string>();
            shaped["custom_sku_ids"] = page.TryGetProperty("custom_sku_ids", out var custom) ? StringArray(custom, "custom_sku_ids") : Array.Empty<string>();
            if (page.TryGetProperty("sections", out var sections)) shaped["sections"] = StorefrontSections(sections);
            pages.Add(shaped);
        }
        return pages.ToArray();
    }

    private static Dictionary<string, object?> StorefrontLeaderboard(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("leaderboard");
        GuildInput.Only(value, "title", "description", "background_image_asset_id");
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["title"] = value.TryGetProperty("title", out var title) ? GuildInput.String(title, "title", 1, 256) : null,
            ["description"] = value.TryGetProperty("description", out var description) ? GuildInput.String(description, "description", 1, 512) : null,
            ["background_image_asset_id"] = value.TryGetProperty("background_image_asset_id", out var background)
                ? Id(GuildInput.Id(background, "background_image_asset_id")) : null,
        };
    }

    private static object[] StorefrontSections(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 5) throw GuildError.Invalid("sections");
        var sections = new List<object>();
        foreach (var section in value.EnumerateArray())
        {
            if (section.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("sections");
            GuildInput.Only(section, "title", "sku_ids", "custom_sku_ids");
            sections.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["title"] = section.TryGetProperty("title", out var title) ? GuildInput.String(title, "title", 1, 256) : null,
                ["sku_ids"] = section.TryGetProperty("sku_ids", out var skus) ? StringArray(skus, "sku_ids") : Array.Empty<string>(),
                ["custom_sku_ids"] = section.TryGetProperty("custom_sku_ids", out var custom) ? StringArray(custom, "custom_sku_ids") : Array.Empty<string>(),
            });
        }
        return sections.ToArray();
    }

    private static Task<IResult> DeleteStorefront(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        lock (Gate) StorefrontRows.Remove(applicationId);
        return Task.FromResult(Results.NoContent());
    }

    private static Dictionary<string, object?> SkuStorefrontJson(GuildRequest r, long applicationId, GuildRow sku)
    {
        StorefrontRow? storefront;
        lock (Gate) StorefrontRows.TryGetValue(applicationId, out storefront);
        string skuId = Str(sku.GetValueOrDefault("id"));
        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["store_listing"] = SyntheticListingJson(skuId, sku, true, Localize(r)),
            ["assets"] = Array.Empty<object>(),
            ["storefront_metadata"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["logo_asset_id"] = storefront?.LogoAssetId,
                ["light_theme_logo_asset_id"] = storefront?.LightLogoAssetId,
            },
            ["storefront_pricing"] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["sku_price_map"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    [skuId] = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["pricing_result_id"] = "0",
                        ["storefront_promotion_ids"] = Array.Empty<string>(),
                        ["reward_result_ids"] = Array.Empty<string>(),
                    },
                },
                ["pricing_result_id_map"] = new Dictionary<string, object?>(),
                ["reward_result_id_map"] = new Dictionary<string, object?>(),
            },
        };
    }

    // The storefront answers a synthetic SKU for ids that were never persisted locally.
    private static GuildRow SyntheticSku(GuildRequest r, long? applicationId)
    {
        var row = new GuildRow
        {
            ["id"] = r.Route("skuId"),
            ["application_id"] = applicationId is long app ? Id(app) : r.Route("applicationId"),
            ["type"] = 0,
            ["product_line"] = 0,
            ["name"] = "",
            ["created_at"] = DateTime.UtcNow,
        };
        return row;
    }

    private static async Task<IResult> ApplicationSkuStorefront(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        if (!await ApplicationExists(r, applicationId)) throw new GuildError(404, 10002, "Unknown Application");
        var sku = await TrySkuRow(r, r.Route("skuId")) ?? SyntheticSku(r, applicationId);
        return Results.Json(SkuStorefrontJson(r, applicationId, sku));
    }

    private static async Task<IResult> GuildSkuStorefront(GuildRequest r)
    {
        long guildId = GuildId(r);
        if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@id", ("id", guildId)) is null) throw GuildError.Guild();
        var sku = await TrySkuRow(r, r.Route("skuId")) ?? SyntheticSku(r, null);
        return Results.Json(SkuStorefrontJson(r, ParseId(sku.GetValueOrDefault("application_id")) ?? 0, sku));
    }

    private static async Task<IResult> GuildSkuEligibility(GuildRequest r)
    {
        long guildId = GuildId(r);
        if (await r.Db.Scalar("SELECT 1 FROM dbo.guilds WHERE id=@id", ("id", guildId)) is null) throw GuildError.Guild();
        _ = await TrySkuRow(r, r.Route("skuId"));
        // A SOCIAL_LAYER_SKU_PURCHASE_ELIGIBILITY interaction would be created upstream; this
        // instance has no interaction queue, so the id is minted and returned as documented.
        return Results.Json(new { sku_id = r.Route("skuId"), eligible = false, reasons = Array.Empty<string>(), interaction_id = Id(r.Next()) });
    }

    private static async Task<IResult> ApplicationSkuEligibility(GuildRequest r)
    {
        long applicationId = ApplicationId(r);
        if (!await ApplicationExists(r, applicationId)) throw new GuildError(404, 10002, "Unknown Application");
        _ = await TrySkuRow(r, r.Route("skuId"));
        return Results.Json(new { sku_id = r.Route("skuId"), eligible = false, reasons = Array.Empty<string>(), interaction_id = Id(r.Next()) });
    }

    private static Task<IResult> StorefrontConfig(GuildRequest r) =>
        Task.FromResult<IResult>(Results.Json(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["promotional_sku_ids"] = Array.Empty<string>(),
            ["promotion_end_datetime"] = null,
            ["storefronts"] = Array.Empty<object>(),
        }));

    private static Task<IResult> StorefrontEligibility(GuildRequest r)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        lock (Gate)
            foreach (var row in StorefrontRows.Values)
                map[Id(row.ApplicationId)] = new Dictionary<string, object?> { ["is_eligible"] = true };
        return Task.FromResult<IResult>(Results.Json(map));
    }
}