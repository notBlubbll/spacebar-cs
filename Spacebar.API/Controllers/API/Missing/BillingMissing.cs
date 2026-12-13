// SPDX-License-Identifier: AGPL-3.0-or-later
// Canary-client billing, store, quest and entitlement routes. These endpoints are client-internal
// (they are not in discord-oss), so each handler returns the shape the client tolerates and keeps
// real local state where a native table exists.
//
// Local persistence:
//   dbo.store_skus / dbo.entitlements back SKU reads and local grants (purchase, gift cards, orders).
//   Orders, gift-card codes and quest progress have no native table in this tree, so they live in a
//   process-local ledger. Nothing here contacts Apple, Google, Stripe or PayPal and nothing charges
//   money; the provider-backed routes below return fixtures only and are marked unverified in the
//   contract.
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    static partial void RegisterBillingMissing()
    {
        RegisterBillingDocs();
        // Billing: Apple / provider-backed fixtures.
        Handle("/api/billing/apple/acom-subscriptions/migrate", BillingAppleMigrate);
        Handle("/api/billing/apple/apply-receipt", BillingAppleApplyReceipt);
        Handle("/api/billing/apple/jwt-token", BillingAppleJwtToken);
        Handle("/api/billing/apple/subscriptions/{id}", BillingAppleSubscription);

        // Billing: gift cards, orders, past-due payment, popup bridge, country and verification.
        Handle("/api/billing/gift-card/redeem", BillingGiftCardRedeem);
        Handle("/api/billing/gift-card/view", BillingGiftCardView);
        Handle("/api/billing/orders", BillingOrdersRoute);
        Handle("/api/billing/orders/{id}", BillingOrderRoute);
        Handle("/api/billing/orders/{id}/cancel-signing", BillingCancelSigning);
        Handle("/api/billing/orders/{id}/discard", BillingDiscardOrder);
        Handle("/api/billing/orders/{id}/entitlements", BillingOrderEntitlements);
        Handle("/api/billing/orders/{id}/line-items/{id2}", BillingOrderLineItem);
        Handle("/api/billing/orders/{id}/sign", BillingSignOrder);
        Handle("/api/billing/past-due-payment/invoice", BillingPastDueInvoice);
        Handle("/api/billing/past-due-payment/pay", BillingPastDuePay);
        Handle("/api/billing/past-due-payment/payment-intent", BillingPastDuePaymentIntent);
        Handle("/api/billing/past-due-payment/payment-source", BillingPastDuePaymentSource);
        Handle("/api/billing/past-due-payment/setup-intent", BillingPastDueSetupIntent);
        Handle("/api/billing/past-due-payment/validate-billing-address", BillingPastDueValidateAddress);
        // The nested callback shares the documented handler; its extra segments are ignored.
        Handle("/api/billing/popup-bridge/{id}/callback/{id2}/{id3}", PopupBridgeCallback);
        Handle("/api/billing/store-country", BillingStoreCountry);

        // Entitlements and outbound promotions.
        Handle("/api/entitlements/gift-codes/{id}", BillingGiftCode);
        Handle("/api/entitlements/gift-codes/{id}/redeem", BillingGiftCodeRedeem);
        Handle("/api/entitlements/partner-promotions/{id}", BillingPartnerPromotion);
        Handle("/api/outbound-promotions/{id}/claim", BillingOutboundPromotionClaim);

        // Quests.
        Handle("/api/quests/{id}/claim-reward", BillingQuestClaimReward);
        Handle("/api/quests/{id}/console/start", BillingQuestConsoleStart);
        Handle("/api/quests/{id}/console/stop", BillingQuestConsoleStop);
        Handle("/api/quests/{id}/dismissible-content/{id2}/dismiss", BillingQuestDismissContent);
        Handle("/api/quests/{id}/enroll", BillingQuestEnroll);
        Handle("/api/quests/{id}/heartbeat", BillingQuestHeartbeat);
        Handle("/api/quests/{id}/preview", BillingQuestPreview);
        Handle("/api/quests/{id}/preview/complete", BillingQuestPreviewComplete);
        Handle("/api/quests/{id}/preview/dismissibility", BillingQuestPreviewDismissibility);
        Handle("/api/quests/{id}/preview/status", BillingQuestPreviewStatus);
        Handle("/api/quests/{id}/reward-code", BillingQuestRewardCode);
        Handle("/api/quests/{id}/video-progress", BillingQuestVideoProgress);
        Handle("/api/quests/appstore-metadata", BillingQuestAppStoreMetadata);
        Handle("/api/quests/creatives/{id}/claim-reward", BillingQuestClaimReward);
        Handle("/api/quests/creatives/{id}/dismiss", BillingQuestCreativeDismiss);
        Handle("/api/quests/earned-decision", BillingQuestEarnedDecision);
        Handle("/api/quests/preview", BillingQuestPreviewList);
        Handle("/api/quests/reset-recent-quest-completions", BillingQuestResetCompletions);

        // Store.
        Handle("/api/store/applications/{id}/assets/{id2}.{ext}", BillingStoreApplicationAsset);
        Handle("/api/store/directory-layouts/{id}", BillingStoreDirectoryLayout);
        Handle("/api/store/directory/{id}", BillingStoreDirectory);
        Handle("/api/store/eulas/{id}", BillingStoreEula);        Handle("/api/store/published-listings/skus/{id}/guild/join", BillingStoreGuildJoin);        Handle("/api/store/skus/{id}/public", BillingStoreSkuPublic);
        // Storefront, subscription plans and user offers.
        Handle("/api/storefront/pricing", BillingStorefrontPricing);
        Handle("/api/storefront/products", BillingStorefrontProducts);        Handle("/api/storefront/promotions/{id}/claim", BillingStorefrontPromotionClaim);
        Handle("/api/subscription-plans/{id}/guild-role-subscription-group-listing", BillingGuildRoleSubscriptionGroupListing);        Handle("/api/user-offers", BillingUserOffers);
        Handle("/api/user-offers/{id}/{id2}", BillingUserOffer);
        Handle("/api/user-offers/create/{id}/{id2}", BillingUserOfferCreate);
        Handle("/api/user-offers/reverse-trial", BillingUserOfferReverseTrial);
    }

    // ---- shared request / database helpers -------------------------------------------------------

    private static string BillingParam(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    private static string? BillingQuery(HttpContext http, string name) =>
        http.Request.Query.TryGetValue(name, out var value) ? value.ToString() : null;

    private static async Task<long> BillingUser(HttpContext http) => await User(http) ?? 0;

    private static async Task<JsonElement?> BillingBody(HttpContext http, bool required = false)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return required ? null : JsonSerializer.SerializeToElement(new { });
        try
        {
            using var doc = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static IResult BillingInvalid(string message) =>
        Results.Json(new { code = 50035, message }, statusCode: 400);

    private static IResult BillingNotFound(int code, string message) =>
        Results.Json(new { code, message }, statusCode: 404);

    private static string? BillingText(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static long BillingLong(JsonElement? body, string key, long fallback)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value)) return fallback;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : fallback;
    }

    private static int BillingInt(JsonElement? body, string key, int fallback)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value)) return fallback;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : fallback;
    }

    private static string BillingStamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string? BillingIso(object? value) => value switch
    {
        DateTimeOffset dto => BillingStamp(dto),
        DateTime dt => BillingStamp(new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc))),
        string text when text.Length > 0 => text,
        _ => null,
    };

    private static long BillingId(object? value) => value switch
    {
        long number => number,
        int number => number,
        string text when long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
        _ => 0,
    };

    private static async Task<SqlConnection> BillingOpen(HttpContext http) =>
        await http.RequestServices.GetRequiredService<SpacebarDatabase>().OpenAsync(http.RequestAborted);

    private static async Task<List<Dictionary<string, object?>>> BillingRows(SqlConnection db, SqlTransaction? tx,
        string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = AccountSql.Command(db, sql, tx, args);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(AccountSql.Row(reader));
        return rows;
    }

    private static async Task<int> BillingExecute(SqlConnection db, SqlTransaction? tx, string sql, CancellationToken ct,
        params (string Name, object? Value)[] args)
    {
        await using var cmd = AccountSql.Command(db, sql, tx, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<object?> BillingScalar(SqlConnection db, SqlTransaction? tx, string sql, CancellationToken ct,
        params (string Name, object? Value)[] args)
    {
        await using var cmd = AccountSql.Command(db, sql, tx, args);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is DBNull ? null : value;
    }

    // ---- SKU projections (dbo.store_skus) --------------------------------------------------------

    private const string BillingSkuColumns =
        "id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type, created_at";

    private const string BillingEntitlementColumns =
        "id, sku_id, application_id, user_id, guild_id, type, deleted, consumed, gift_code_flags, starts_at, ends_at";

    private static Dictionary<string, object?> BillingSkuJson(Dictionary<string, object?> row) => new()
    {
        ["id"] = row.GetValueOrDefault("id")?.ToString(),
        ["application_id"] = row.GetValueOrDefault("application_id")?.ToString(),
        ["type"] = row.GetValueOrDefault("type") is int type ? type : 0,
        ["product_line"] = row.GetValueOrDefault("product_line") is int line ? line : 0,
        ["name"] = row.GetValueOrDefault("name") as string ?? "",
        ["slug"] = row.GetValueOrDefault("slug") as string,
        ["premium"] = row.GetValueOrDefault("premium") is bool premium && premium,
        ["exclusive"] = row.GetValueOrDefault("exclusive") is bool exclusive && exclusive,
        ["flags"] = row.GetValueOrDefault("flags") is long flags ? flags : 0L,
        ["access_type"] = row.GetValueOrDefault("access_type") is int access ? access : 1,
        ["created_at"] = BillingIso(row.GetValueOrDefault("created_at")),
    };

    private static async Task<Dictionary<string, object?>?> BillingSkuRow(SqlConnection db, SqlTransaction? tx,
        string sku, CancellationToken ct)
    {
        var rows = await BillingRows(db, tx, $"SELECT {BillingSkuColumns} FROM dbo.store_skus WHERE id=@id", ct, ("id", sku));
        return rows.Count == 0 ? null : rows[0];
    }

    private static IResult BillingSkuMissing() => BillingNotFound(10027, "Unknown SKU");

    private static async Task<List<Dictionary<string, object?>>> BillingEntitlements(SqlConnection db, SqlTransaction? tx,
        long user, IEnumerable<string> ids, CancellationToken ct)
    {
        var list = ids.Where(id => id.Length > 0).ToArray();
        if (list.Length == 0) return [];
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = AccountSql.Command(db,
            $"""
            SELECT {BillingEntitlementColumns} FROM dbo.entitlements
            WHERE user_id=@user AND deleted=0 AND id IN (SELECT CAST(value AS bigint) FROM OPENJSON(@ids))
            ORDER BY id;
            """, tx, ("user", user), ("ids", JsonSerializer.Serialize(list)));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(AccountEndpoints.ReadEntitlement(reader));
        return rows;
    }

    // ---- Apple / provider-backed fixtures -------------------------------------------------------

    private static async Task<IResult> BillingAppleMigrate(HttpContext http)
    {
        var body = await BillingBody(http);
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "orderbody.log"), (body?.GetRawText() ?? "null") + "\n"); } catch (Exception e) { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "orderbody.err"), e.ToString()); }
        if (body is null) return BillingInvalid("Expected a JSON object");
        return Results.Json(new { migrated = false, subscriptions = Array.Empty<object>() });
    }

    private static async Task<IResult> BillingAppleApplyReceipt(HttpContext http)
    {
        var body = await BillingBody(http, true);
        if (body is null) return BillingInvalid("Expected a JSON object");
        if (BillingText(body, "receipt_data") is null && BillingText(body, "receipt") is null && BillingText(body, "transaction_id") is null)
            return BillingInvalid("receipt_data is required");
        return Results.Json(new
        {
            status = 0,
            environment = "local",
            latest_receipt_info = Array.Empty<object>(),
            pending_renewal_info = Array.Empty<object>(),
            entitlements = Array.Empty<object>(),
        });
    }

    private static Task<IResult> BillingAppleJwtToken(HttpContext http) =>
        Task.FromResult(Results.Json(new { token = "", expires_at = (string?)null }));

    private static Task<IResult> BillingAppleSubscription(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = BillingParam(http, "id"),
            subscription = (object?)null,
            status = "none",
            entitlements = Array.Empty<object>(),
        }));

    // ---- gift cards -----------------------------------------------------------------------------

    private sealed class BillingGiftCard
    {
        public long Amount { get; init; }
        public string Currency { get; init; } = "usd";
        public long? RedeemedBy { get; set; }
        public DateTimeOffset? RedeemedAt { get; set; }
    }

    // Local demo codes only. There is no gift-card table in this tree and no provider is contacted.
    private static readonly ConcurrentDictionary<string, BillingGiftCard> BillingGiftCards =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ZIRCORD-GIFT-10"] = new() { Amount = 1000 },
            ["ZIRCORD-GIFT-25"] = new() { Amount = 2500 },
        };

    private static Dictionary<string, object?> BillingGiftCardJson(string code, BillingGiftCard card) => new()
    {
        ["code"] = code,
        ["valid"] = true,
        ["redeemed"] = card.RedeemedBy is not null,
        ["redeemed_by"] = card.RedeemedBy?.ToString(CultureInfo.InvariantCulture),
        ["redeemed_at"] = card.RedeemedAt is DateTimeOffset at ? BillingStamp(at) : null,
        ["amount"] = card.Amount,
        ["currency"] = card.Currency,
    };

    private static IResult BillingUnknownGiftCode() => BillingNotFound(10038, "Unknown Gift Code");

    private static async Task<IResult> BillingGiftCardView(HttpContext http)
    {
        var body = await BillingBody(http);
        if (body is null) return BillingInvalid("Expected a JSON object");
        var code = BillingText(body, "code") ?? BillingQuery(http, "code");
        if (code is null) return BillingInvalid("code is required");
        return BillingGiftCards.TryGetValue(code, out var card)
            ? Results.Json(BillingGiftCardJson(code, card))
            : BillingUnknownGiftCode();
    }

    private static async Task<IResult> BillingGiftCardRedeem(HttpContext http)
    {
        var body = await BillingBody(http, true);
        if (body is null) return BillingInvalid("Expected a JSON object");
        var code = BillingText(body, "code");
        if (code is null) return BillingInvalid("code is required");
        if (!BillingGiftCards.TryGetValue(code, out var card)) return BillingUnknownGiftCode();
        var user = await BillingUser(http);
        lock (card)
        {
            if (card.RedeemedBy is not null)
                return Results.Json(new { code = 10038, message = "Gift code already redeemed" }, statusCode: 400);
            card.RedeemedBy = user;
            card.RedeemedAt = DateTimeOffset.UtcNow;
        }

        var ct = http.RequestAborted;
        var skuId = "gift-card:" + code.ToUpperInvariant();
        await using var db = await BillingOpen(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await BillingExecute(db, tx, """
            INSERT INTO dbo.store_skus (id, application_id, type, product_line, name, slug, premium, exclusive, flags, access_type)
            SELECT @sku, 0, 0, 0, @name, @slug, 0, 0, 0, 1
            WHERE NOT EXISTS (SELECT 1 FROM dbo.store_skus WITH (UPDLOCK, HOLDLOCK) WHERE id=@sku);
            """, ct, ("sku", skuId), ("name", "Gift Card " + code), ("slug", skuId.ToLowerInvariant()));
        var product = new Dictionary<string, object?> { ["name"] = "Gift Card " + code, ["type"] = 0 };
        var entitlement = await AccountEndpoints.GrantEntitlement(db, tx,
            http.RequestServices.GetRequiredService<SpacebarSnowflake>(), user, skuId, product, 0, 6, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new
        {
            code,
            redeemed = true,
            amount = card.Amount,
            currency = card.Currency,
            entitlement,
        });
    }

    // ---- billing orders -------------------------------------------------------------------------

    private sealed class BillingLineItem
    {
        public required string Id { get; init; }
        public required string SkuId { get; set; }
        public int Quantity { get; set; } = 1;
        public long Amount { get; set; }
        public string? Description { get; set; }
        public int PurchaseType { get; set; } = 1;
    }

    // Order v2 status (client module 26279.Re): the checkout reads status as a number, 2 = signed.
    private const int BillingStatusDraft = 1;
    private const int BillingStatusSigned = 2;
    private const int BillingStatusDiscarded = 3;
    private const int BillingStatusSigningInProgress = 4;
    private const int BillingStatusSigningFailed = 5;
    private const int BillingStatusCanceled = 6;

    private sealed class BillingOrder
    {
        public required string Id { get; init; }
        public required long UserId { get; init; }
        public int Status { get; set; } = BillingStatusDraft;
        public string Currency { get; set; } = "discord_orb";
        public long Amount { get; set; }
        public string? PaymentSourceId { get; set; }
        public string? SubscriptionPlanId { get; set; }
        public string? Signature { get; set; }
        public int Revision { get; set; }
        public int PurchaseType { get; set; } = 1;
        public int? PaymentGateway { get; set; }
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
        public Dictionary<string, BillingLineItem> Items { get; } = new(StringComparer.Ordinal);
        public List<string> EntitlementIds { get; } = [];
    }

    private static readonly ConcurrentDictionary<string, BillingOrder> BillingOrders = new(StringComparer.Ordinal);

    // The checkout's Order model reads order_line_items (types-models billing.rs); the same rows
    // are mirrored under line_items for the older shape, with the invoice fields the UI renders.
    private static Dictionary<string, object?> BillingLineItemJson(BillingLineItem item) => new()
    {
        ["id"] = item.Id,
        ["ref_order_line_item_id"] = item.Id,
        ["sku_id"] = item.SkuId,
        ["quantity"] = item.Quantity,
        ["amount"] = item.Amount,
        ["unit_price"] = item.Amount,
        ["currency"] = "usd",
        ["subtotal"] = item.Amount,
        ["tax"] = 0,
        ["tax_inclusive"] = true,
        ["total"] = item.Amount,
        ["discounts"] = Array.Empty<object>(),
        ["orbs_reward"] = 0,
        ["purchase_type"] = item.PurchaseType,
        ["subscription_plan_id"] = (string?)null,
        ["sku"] = new Dictionary<string, object?>
        {
            ["id"] = item.SkuId,
            ["name"] = item.Description ?? item.SkuId,
            ["flags"] = 4,
            ["external_purchase_url"] = null,
            ["application"] = null,
        },
        ["description"] = item.Description,
    };

    private static Dictionary<string, object?> BillingOrderJson(BillingOrder order)
    {
        lock (order) return new Dictionary<string, object?>
        {
            ["id"] = order.Id,
            ["user_id"] = order.UserId.ToString(CultureInfo.InvariantCulture),
            ["status"] = order.Status,
            ["currency"] = order.Currency,
            ["amount"] = order.Amount,
            ["payment_source_id"] = order.PaymentSourceId,
            ["subscription_plan_id"] = order.SubscriptionPlanId,
            ["signature"] = order.Signature,
            ["revision"] = order.Revision,
            ["purchase_type"] = order.PurchaseType,
            ["billing_facet"] = order.PaymentGateway is int gateway
                ? new Dictionary<string, object?> { ["payment_gateway"] = gateway }
                : new Dictionary<string, object?>(),
            ["checkout_context"] = (object?)null,
            ["error"] = (object?)null,
            ["unsatisfied_constraints"] = Array.Empty<object>(),
            ["promotions_facet"] = new Dictionary<string, object?>(),
            ["external_gateway_facet"] = new Dictionary<string, object?>(),
            ["location_facet"] = new Dictionary<string, object?>(),
            ["gifting_facet"] = new Dictionary<string, object?>(),
            ["line_items"] = order.Items.Values.OrderBy(item => item.Id, StringComparer.Ordinal).Select(BillingLineItemJson).ToArray(),
            ["order_line_items"] = order.Items.Values.OrderBy(item => item.Id, StringComparer.Ordinal).Select(BillingLineItemJson).ToArray(),
            ["entitlement_ids"] = order.EntitlementIds.ToArray(),
            ["created_at"] = BillingStamp(order.CreatedAt),
            ["updated_at"] = BillingStamp(order.UpdatedAt),
        };
    }

    private static BillingOrder? BillingOwnedOrder(HttpContext http, long user) =>
        BillingOrders.TryGetValue(BillingParam(http, "id"), out var order) && order.UserId == user ? order : null;

    private static IResult BillingOrderMissing() => BillingNotFound(10004, "Unknown Order");

    private static void BillingAddItem(HttpContext http, BillingOrder order, string sku, int quantity, long amount, string? description, int purchaseType = 1)
    {
        var id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture);
        order.Items[id] = new BillingLineItem
        {
            Id = id,
            SkuId = sku,
            Quantity = Math.Max(1, quantity),
            Amount = amount,
            Description = description,
            PurchaseType = purchaseType,
        };
    }

    private static async Task<IResult> BillingOrdersRoute(HttpContext http)
    {
        Console.WriteLine("BILLINGCREATE " + http.Request.Method + " " + (http.Request.ContentLength ?? -1));
        var user = await BillingUser(http);
        if (HttpMethods.IsGet(http.Request.Method))
        {
            var orders = BillingOrders.Values.Where(order => order.UserId == user)
                .OrderByDescending(order => order.CreatedAt).Select(BillingOrderJson).ToArray();
            return Results.Json(new { orders, has_more = false });
        }
        if (!HttpMethods.IsPost(http.Request.Method)) return Results.Json(new { });

        var body = await BillingBody(http);
        try { File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "orderbody.log"), (body?.GetRawText() ?? "null") + "\n"); } catch (Exception e) { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "orderbody.err"), e.ToString()); }
        if (body is null) return BillingInvalid("Expected a JSON object");
        var order = new BillingOrder
        {
            Id = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture),
            UserId = user,
            Amount = BillingLong(body, "amount", 0),
            PaymentSourceId = BillingText(body, "payment_source_id"),
            SubscriptionPlanId = BillingText(body, "subscription_plan_id"),
            // The checkout's order store patches by revision: a create answers expected_revision + 1.
            Revision = BillingInt(body, "expected_revision", 0) + 1,
            PurchaseType = BillingInt(body, "purchase_type", 1),
        };
        if (body is JsonElement facets && facets.TryGetProperty("billing_facet", out var facet)
            && facet.ValueKind == JsonValueKind.Object && facet.TryGetProperty("payment_gateway", out var gatewayValue)
            && gatewayValue.ValueKind == JsonValueKind.Number && gatewayValue.TryGetInt32(out var gatewayId))
            order.PaymentGateway = gatewayId;
        if (BillingText(body, "currency") is string currency) order.Currency = currency.Length > 8 ? currency[..8] : currency;
        if (BillingText(body, "sku_id") is string sku)
            BillingAddItem(http, order, sku, BillingInt(body, "quantity", 1), BillingLong(body, "unit_amount", 0), BillingText(body, "description"));
        if (body is JsonElement obj)
            foreach (var key in new[] { "items", "line_items", "order_line_items" })
                if (obj.TryGetProperty(key, out var items) && items.ValueKind == JsonValueKind.Array)
                    foreach (var item in items.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.Object && BillingText(item, "sku_id") is string itemSku)
                            BillingAddItem(http, order, itemSku, BillingInt(item, "quantity", 1),
                                BillingLong(item, "amount", BillingLong(item, "unit_price", 0)), BillingText(item, "description"),
                                BillingInt(item, "purchase_type", 1));
        BillingOrders[order.Id] = order;
        return Results.Json(BillingOrderJson(order));
    }

    private static async Task<IResult> BillingOrderRoute(HttpContext http)
    {
        var user = await BillingUser(http);
        var order = BillingOwnedOrder(http, user);
        if (order is null) return BillingOrderMissing();
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            BillingOrders.TryRemove(order.Id, out _);
            return Results.NoContent();
        }
        if (HttpMethods.IsPatch(http.Request.Method) || HttpMethods.IsPut(http.Request.Method))
        {
            var body = await BillingBody(http);
            if (body is null) return BillingInvalid("Expected a JSON object");
            lock (order)
            {
                if (BillingText(body, "currency") is string currency) order.Currency = currency.Length > 8 ? currency[..8] : currency;
                if (BillingText(body, "payment_source_id") is string source) order.PaymentSourceId = source;
                if (BillingText(body, "subscription_plan_id") is string plan) order.SubscriptionPlanId = plan;
                order.UpdatedAt = DateTimeOffset.UtcNow;
            }
        }
        return Results.Json(BillingOrderJson(order));
    }

    private static async Task<IResult> BillingOrderLineItem(HttpContext http)
    {
        var user = await BillingUser(http);
        var order = BillingOwnedOrder(http, user);
        if (order is null) return BillingOrderMissing();
        var itemId = BillingParam(http, "id2");
        lock (order)
        {
            order.Items.TryGetValue(itemId, out var item);
            if (HttpMethods.IsDelete(http.Request.Method))
            {
                if (item is null) return BillingNotFound(10004, "Unknown Order Line Item");
                order.Items.Remove(itemId);
                order.UpdatedAt = DateTimeOffset.UtcNow;
                return Results.NoContent();
            }
            if (HttpMethods.IsGet(http.Request.Method) || !(HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method) || HttpMethods.IsPatch(http.Request.Method)))
                return item is null ? BillingNotFound(10004, "Unknown Order Line Item") : Results.Json(BillingLineItemJson(item));
        }

        var body = await BillingBody(http, true);
        if (body is null) return BillingInvalid("Expected a JSON object");
        lock (order)
        {
            if (!order.Items.TryGetValue(itemId, out var item))
            {
                if (BillingText(body, "sku_id") is not string sku) return BillingNotFound(10004, "Unknown Order Line Item");
                item = new BillingLineItem { Id = itemId, SkuId = sku };
                order.Items[itemId] = item;
            }
            if (BillingText(body, "sku_id") is string updatedSku) item.SkuId = updatedSku;
            item.Quantity = Math.Max(1, BillingInt(body, "quantity", item.Quantity));
            item.Amount = BillingLong(body, "amount", item.Amount);
            if (BillingText(body, "description") is string description) item.Description = description;
            order.UpdatedAt = DateTimeOffset.UtcNow;
            return Results.Json(BillingLineItemJson(item));
        }
    }

    private static async Task BillingRevokeOrderEntitlements(HttpContext http, BillingOrder order)
    {
        string[] ids;
        lock (order)
        {
            ids = order.EntitlementIds.ToArray();
            order.EntitlementIds.Clear();
        }
        if (ids.Length == 0) return;
        var ct = http.RequestAborted;
        await using var db = await BillingOpen(http);
        foreach (var id in ids)
        {
            if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var entitlement)) continue;
            await BillingExecute(db, null, "UPDATE dbo.entitlements SET deleted=1 WHERE id=@id AND user_id=@user", ct,
                ("id", entitlement), ("user", order.UserId));
        }
    }

    private static async Task<IResult> BillingCancelSigning(HttpContext http)
    {
        var user = await BillingUser(http);
        var order = BillingOwnedOrder(http, user);
        if (order is null) return BillingOrderMissing();
        await BillingRevokeOrderEntitlements(http, order);
        lock (order)
        {
            order.Signature = null;
            order.Status = BillingStatusDraft;
            order.UpdatedAt = DateTimeOffset.UtcNow;
        }
        return Results.Json(BillingOrderJson(order));
    }

    private static async Task<IResult> BillingDiscardOrder(HttpContext http)
    {
        var user = await BillingUser(http);
        var order = BillingOwnedOrder(http, user);
        if (order is null) return BillingOrderMissing();
        await BillingRevokeOrderEntitlements(http, order);
        lock (order)
        {
            order.Signature = null;
            order.Status = BillingStatusDiscarded;
            order.Revision++;
            order.UpdatedAt = DateTimeOffset.UtcNow;
        }
        return Results.Json(BillingOrderJson(order));
    }

    private static async Task<IResult> BillingOrderEntitlements(HttpContext http)
    {
        var user = await BillingUser(http);
        var order = BillingOwnedOrder(http, user);
        if (order is null) return BillingOrderMissing();
        string[] ids;
        lock (order) ids = order.EntitlementIds.ToArray();
        await using var db = await BillingOpen(http);
        return Results.Json(await BillingEntitlements(db, null, user, ids, http.RequestAborted));
    }

    private static async Task<IResult> BillingSignOrder(HttpContext http)
    {
        var user = await BillingUser(http);
        var order = BillingOwnedOrder(http, user);
        if (order is null) return BillingOrderMissing();
        lock (order)
        {
            if (order.Status is BillingStatusDiscarded or BillingStatusCanceled)
                return Results.Json(new { code = 50035, message = "Order cannot be signed" }, statusCode: 400);
            if (order.Signature is not null) return Results.Json(BillingSignResponse(order, null));
        }

        var ct = http.RequestAborted;
        var signedAt = DateTimeOffset.UtcNow;
        var signature = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(order.Id + ":" + signedAt.ToUnixTimeMilliseconds())));
        var granted = new List<Dictionary<string, object?>>();
        Dictionary<string, Dictionary<string, object?>>? catalog = null;
        await using (var db = await BillingOpen(http))
        await using (var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            BillingLineItem[] items;
            lock (order) items = order.Items.Values.ToArray();
            foreach (var item in items)
            {
                // Orbs shop products live in the collectibles catalog (store_packs/store_items), not
                // in dbo.store_skus, and grant exactly like the collectible claim route.
                catalog ??= await AccountEndpoints.LoadCollectibleCatalog(db, tx, http, ct);
                if (catalog.ContainsKey(item.SkuId))
                {
                    granted.AddRange(await AccountEndpoints.GrantOrbsLine(db, tx, user, item.SkuId, catalog, http, ct));
                    continue;
                }
                var sku = await BillingSkuRow(db, tx, item.SkuId, ct);
                if (sku is null) continue;
                var product = new Dictionary<string, object?>
                {
                    ["name"] = sku.GetValueOrDefault("name") as string ?? item.SkuId,
                    ["type"] = sku.GetValueOrDefault("type") is int type ? type : 0,
                };
                granted.Add(await AccountEndpoints.GrantEntitlement(db, tx,
                    http.RequestServices.GetRequiredService<SpacebarSnowflake>(), user, item.SkuId, product,
                    BillingId(sku.GetValueOrDefault("application_id")), 1, ct));
            }
            await tx.CommitAsync(ct);
        }
        lock (order)
        {
            order.Signature = signature;
            order.Status = BillingStatusSigned;
            order.Revision++;
            order.UpdatedAt = signedAt;
            foreach (var entitlement in granted)
                if (entitlement.GetValueOrDefault("id") is string id) order.EntitlementIds.Add(id);
        }
        // The checkout UI subscribes to the entitlement bus only after the sign response is parsed,
        // so the dispatch is delayed slightly; the response itself also carries the entitlement ids.
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        var payloads = new List<Dictionary<string, object?>>();
        foreach (var entitlement in granted)
        {
            var skuId = entitlement.GetValueOrDefault("sku_id") as string;
            Dictionary<string, object?>? product = null;
            if (skuId is not null && catalog is not null) catalog.TryGetValue(skuId, out product);
            payloads.Add(new Dictionary<string, object?>(entitlement)
            {
                // The client's entitlement model names the type field kind; both are sent.
                ["kind"] = entitlement.GetValueOrDefault("type"),
                ["source_type"] = 12,
                ["sku"] = skuId is null ? null : new Dictionary<string, object?>
                {
                    ["id"] = skuId,
                    ["name"] = product?.GetValueOrDefault("name") as string ?? skuId,
                    ["flags"] = 4,
                    ["external_purchase_url"] = null,
                    ["application"] = null,
                },
                ["subscription_plan"] = null,
            });
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(400);
            // The checkout's wallet step waits for the balance event as well as the entitlements.
            events.PublishToUser(user, "VIRTUAL_CURRENCY_BALANCE_UPDATE", new { balance = 1000000 });
            foreach (var payload in payloads) events.PublishToUser(user, "ENTITLEMENT_CREATE", payload);
        });
        return Results.Json(BillingSignResponse(order, granted));
    }

    // Sign response: the checkout reads the order from a nested envelope, while older paths read
    // the flattened order; both shapes are present so either decoder works.
    private static Dictionary<string, object?> BillingSignResponse(BillingOrder order, IEnumerable<Dictionary<string, object?>>? granted)
    {
        var json = BillingOrderJson(order);
        json["order"] = BillingOrderJson(order);
        json["entitlements"] = granted?.ToArray() ?? Array.Empty<object>();
        json["payment_id"] = null;
        json["adyen_redirect_url"] = null;
        return json;
    }

    // ---- past-due payment fixtures --------------------------------------------------------------

    private static Task<IResult> BillingPastDueInvoice(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            invoice = (object?)null,
            subscription = (object?)null,
            amount_due = 0,
            currency = "usd",
            status = "open",
            line_items = Array.Empty<object>(),
        }));

    private static Task<IResult> BillingPastDuePay(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            paid = false,
            status = "requires_payment_method",
            payment_intent = (object?)null,
            error = (object?)null,
        }));

    private static Task<IResult> BillingPastDuePaymentIntent(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = (string?)null,
            client_secret = (string?)null,
            status = "requires_payment_method",
            amount = 0,
            currency = "usd",
        }));

    private static Task<IResult> BillingPastDuePaymentSource(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            payment_sources = Array.Empty<object>(),
            default_payment_source_id = (string?)null,
        }));

    private static Task<IResult> BillingPastDueSetupIntent(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = (string?)null,
            client_secret = (string?)null,
            status = "requires_payment_method",
        }));

    private static async Task<IResult> BillingPastDueValidateAddress(HttpContext http)
    {
        var body = await BillingBody(http, true);
        if (body is null) return BillingInvalid("Expected a JSON object");
        return Results.Json(new
        {
            valid = true,
            errors = Array.Empty<object>(),
            normalized_address = new
            {
                line1 = BillingText(body, "line1") ?? "",
                line2 = BillingText(body, "line2"),
                city = BillingText(body, "city") ?? "",
                state = BillingText(body, "state"),
                postal_code = BillingText(body, "postal_code") ?? "",
                country = BillingText(body, "country") ?? "US",
            },
        });
    }

    // ---- popup bridge, country and purchase verification -----------------------------------------


    private static Task<IResult> BillingStoreCountry(HttpContext http) =>
        Task.FromResult(Results.Json(new { country_code = "US", currency = "USD" }));



    // ---- gift codes, partner promotions and outbound promotions ---------------------------------

    private static async Task<Dictionary<string, object?>?> BillingSingleEntitlement(SqlConnection db, long user,
        long id, CancellationToken ct)
    {
        var rows = new List<Dictionary<string, object?>>();
        await using var cmd = AccountSql.Command(db,
            $"SELECT {BillingEntitlementColumns} FROM dbo.entitlements WHERE id=@id AND user_id=@user AND deleted=0",
            null, ("id", id), ("user", user));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(AccountEndpoints.ReadEntitlement(reader));
        return rows.Count == 0 ? null : rows[0];
    }

    private static async Task<IResult> BillingGiftCode(HttpContext http)
    {
        if (!long.TryParse(BillingParam(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return BillingNotFound(10004, "Unknown Entitlement");
        var user = await BillingUser(http);
        await using var db = await BillingOpen(http);
        var entitlement = await BillingSingleEntitlement(db, user, id, http.RequestAborted);
        return entitlement is null ? BillingNotFound(10004, "Unknown Entitlement") : Results.Json(entitlement);
    }

    private static async Task<IResult> BillingGiftCodeRedeem(HttpContext http)
    {
        if (!long.TryParse(BillingParam(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return BillingNotFound(10004, "Unknown Entitlement");
        var user = await BillingUser(http);
        var ct = http.RequestAborted;
        await using var db = await BillingOpen(http);
        var changed = await BillingExecute(db, null,
            "UPDATE dbo.entitlements SET consumed=1 WHERE id=@id AND user_id=@user AND deleted=0", ct,
            ("id", id), ("user", user));
        if (changed == 0) return BillingNotFound(10004, "Unknown Entitlement");
        var entitlement = await BillingSingleEntitlement(db, user, id, ct);
        if (entitlement is null) return BillingNotFound(10004, "Unknown Entitlement");
        entitlement["redeemed"] = true;
        return Results.Json(entitlement);
    }

    private static Task<IResult> BillingPartnerPromotion(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = BillingParam(http, "id"),
            name = "",
            summary = "",
            active = false,
            sku_ids = Array.Empty<string>(),
            entitlements = Array.Empty<object>(),
        }));

    // promotions.mdx Claim Promotion. Moved from Docs/PromotionDocGaps.cs: the response is the
    // documented Claimed Promotion object; the legacy keys stay because the missing-billing
    // contract asserts claimed on this route. Codes are deterministic per (user, promotion) and
    // claims last for the process lifetime, like the other in-memory billing fixtures.
    private static readonly ConcurrentDictionary<(long User, string Promotion), BillingOutboundClaim> BillingOutboundClaims = new();

    private sealed record BillingOutboundClaim(string Code, DateTimeOffset ClaimedAt);

    private static async Task<IResult> BillingOutboundPromotionClaim(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var id = BillingParam(http, "id");
        // The promotion id is a snowflake; anything else cannot name a promotion.
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return Results.Json(new { code = 10002, message = "Unknown Promotion" }, statusCode: 404);

        (long User, string Promotion) key = (user.Value, id);
        var now = DateTimeOffset.UtcNow;
        var fresh = new BillingOutboundClaim(BillingPromotionCode(key.User, key.Promotion), now);
        var added = BillingOutboundClaims.TryAdd(key, fresh);
        var claim = added ? fresh : BillingOutboundClaims[key];

        return Results.Json(new Dictionary<string, object?>
        {
            // Claimed Promotion Object (promotions.mdx): code, user_id, claimed_at, promotion.
            ["code"] = claim.Code,
            ["user_id"] = user.Value.ToString(CultureInfo.InvariantCulture),
            ["claimed_at"] = BillingStamp(claim.ClaimedAt),
            ["promotion"] = BillingPromotionObject(id),
            // Legacy projection kept from the hub handler the missing-billing contract pins.
            ["id"] = id,
            ["claimed"] = true,
            ["already_claimed"] = !added,
            ["entitlement"] = null,
        });
    }

    // Promotion Object (promotions.mdx). No catalog exists, so the required fields are derived
    // from the claimed snowflake: its embedded timestamp is the start, and outbound promotions
    // run for a quarter. Optional marketing text is empty.
    private static Dictionary<string, object?> BillingPromotionObject(string id)
    {
        var created = long.Parse(id, CultureInfo.InvariantCulture) >> 22;
        var start = DateTimeOffset.FromUnixTimeMilliseconds(1420070400000 + created);
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["start_date"] = BillingStamp(start),
            ["end_date"] = BillingStamp(start.AddDays(90)),
            ["promotion_type"] = 4, // THIRD_PARTY_OUTBOUND
            ["flags"] = 0,
            ["outbound_title"] = "",
            ["outbound_redemption_modal_body"] = "",
            ["outbound_terms_and_conditions"] = "",
            ["inbound_restricted_countries"] = Array.Empty<string>(),
            ["outbound_restricted_countries"] = Array.Empty<string>(),
            ["marketing_components"] = Array.Empty<object>(),
        };
    }

    // Deterministic per (user, promotion) so a repeated claim returns the same code. Base32 of
    // a SHA-256 digest, grouped the way Discord prints redemption codes.
    private static string BillingPromotionCode(long user, string promotion)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(user.ToString(CultureInfo.InvariantCulture) + ":" + promotion));
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var text = new StringBuilder(19);
        for (var i = 0; i < 16; i++)
        {
            if (i is 4 or 8 or 12) text.Append('-');
            text.Append(alphabet[digest[i] % 32]);
        }
        return text.ToString();
    }

    // ---- quests ---------------------------------------------------------------------------------

    private sealed class BillingQuestState
    {
        public required string QuestId { get; init; }
        public required long UserId { get; init; }
        public DateTimeOffset? EnrolledAt { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public int Heartbeats { get; set; }
        public int VideoProgress { get; set; }
        public bool Completed { get; set; }
        public bool Claimed { get; set; }
        public string? RewardCode { get; set; }
        public bool Dismissed { get; set; }
    }

    private static readonly ConcurrentDictionary<string, BillingQuestState> BillingQuests = new(StringComparer.Ordinal);

    private static BillingQuestState BillingQuest(long user, string id) =>
        BillingQuests.GetOrAdd(user.ToString(CultureInfo.InvariantCulture) + ":" + id,
            _ => new BillingQuestState { QuestId = id, UserId = user });

    private static async Task<IResult> BillingQuestClaimReward(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state)
        {
            state.Claimed = true;
            state.RewardCode ??= "QUEST-" + id + "-" + user.ToString(CultureInfo.InvariantCulture);
            return Results.Json(new { quest_id = id, claimed = true, reward_code = state.RewardCode, entitlement = (object?)null });
        }
    }

    private static async Task<IResult> BillingQuestConsoleStart(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state) state.StartedAt = DateTimeOffset.UtcNow;
        var session = http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next().ToString(CultureInfo.InvariantCulture);
        return Results.Json(new { quest_id = id, session_id = session, active = true, started_at = BillingStamp(state.StartedAt!.Value) });
    }

    private static async Task<IResult> BillingQuestConsoleStop(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state) state.StartedAt = null;
        return Results.Json(new { quest_id = id, active = false, stopped_at = BillingStamp(DateTimeOffset.UtcNow) });
    }

    private static async Task<IResult> BillingQuestDismissContent(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state) state.Dismissed = true;
        return Results.Json(new { quest_id = id, content_id = BillingParam(http, "id2"), dismissed = true });
    }

    private static async Task<IResult> BillingQuestEnroll(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state) state.EnrolledAt ??= DateTimeOffset.UtcNow;
        return Results.Json(new { quest_id = id, enrolled = true, enrolled_at = BillingStamp(state.EnrolledAt!.Value) });
    }

    private static async Task<IResult> BillingQuestHeartbeat(HttpContext http)
    {
        var body = await BillingBody(http);
        if (body is null) return BillingInvalid("Expected a JSON object");
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        int count;
        lock (state) count = ++state.Heartbeats;
        return Results.Json(new
        {
            quest_id = id,
            session_id = BillingText(body, "session_id") ?? BillingQuery(http, "session_id"),
            heartbeat_count = count,
            active = true,
            next_heartbeat_seconds = 20,
        });
    }

    private static Task<IResult> BillingQuestPreview(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = BillingParam(http, "id"),
            quest = (object?)null,
            preview = true,
            status = "preview",
        }));

    private static async Task<IResult> BillingQuestPreviewComplete(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state) state.Completed = true;
        return Results.Json(new { quest_id = id, completed = true });
    }

    private static Task<IResult> BillingQuestPreviewDismissibility(HttpContext http) =>
        Task.FromResult(Results.Json(new { quest_id = BillingParam(http, "id"), dismissible = true }));

    private static async Task<IResult> BillingQuestPreviewStatus(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state) return Results.Json(new
        {
            quest_id = id,
            status = state.Completed ? "completed" : "preview",
            heartbeat_count = state.Heartbeats,
            video_progress = state.VideoProgress,
            claimed = state.Claimed,
        });
    }

    private static async Task<IResult> BillingQuestRewardCode(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state) return Results.Json(new { quest_id = id, code = state.RewardCode, claimed = state.Claimed });
    }

    private static async Task<IResult> BillingQuestVideoProgress(HttpContext http)
    {
        var body = await BillingBody(http);
        if (body is null) return BillingInvalid("Expected a JSON object");
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        int progress;
        bool completed;
        lock (state)
        {
            state.VideoProgress = Math.Max(state.VideoProgress, Math.Max(0, BillingInt(body, "progress", state.VideoProgress)));
            progress = state.VideoProgress;
            completed = progress >= 100;
        }
        return Results.Json(new { quest_id = id, progress, completed });
    }

    private static Task<IResult> BillingQuestAppStoreMetadata(HttpContext http) =>
        Task.FromResult(Results.Json(new { apps = Array.Empty<object>() }));

    private static async Task<IResult> BillingQuestCreativeDismiss(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var state = BillingQuest(user, id);
        lock (state) state.Dismissed = true;
        return Results.Json(new { quest_id = id, dismissed = true });
    }

    private static async Task<IResult> BillingQuestEarnedDecision(HttpContext http)
    {
        var body = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method) ? null : await BillingBody(http);
        if (body is null && !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
            return BillingInvalid("Expected a JSON object");
        var raw = BillingQuery(http, "quest_ids");
        string[] questIds = raw is null
            ? Array.Empty<string>()
            : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (body is JsonElement obj && obj.TryGetProperty("quest_ids", out var list) && list.ValueKind == JsonValueKind.Array)
            questIds = list.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()!).ToArray();
        return Results.Json(new
        {
            decision = "none",
            earned = false,
            quest_ids = questIds,
            content = BillingQuery(http, "content"),
            client_heartbeat_session_id = BillingQuery(http, "client_heartbeat_session_id"),
            quests = Array.Empty<object>(),
        });
    }

    private static Task<IResult> BillingQuestPreviewList(HttpContext http) =>
        Task.FromResult(Results.Json(new { quests = Array.Empty<object>() }));

    private static async Task<IResult> BillingQuestResetCompletions(HttpContext http)
    {
        var user = await BillingUser(http);
        var prefix = user.ToString(CultureInfo.InvariantCulture) + ":";
        var reset = 0;
        foreach (var entry in BillingQuests)
        {
            if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            lock (entry.Value)
            {
                if (!entry.Value.Completed) continue;
                if (BillingQuests.TryRemove(entry.Key, out _)) reset++;
            }
        }
        return Results.Json(new { ok = true, reset });
    }

    // ---- store ----------------------------------------------------------------------------------

    private static async Task<IResult> BillingStoreSku(HttpContext http)
    {
        await using var db = await BillingOpen(http);
        var sku = await BillingSkuRow(db, null, BillingParam(http, "id"), http.RequestAborted);
        return sku is null ? BillingSkuMissing() : Results.Json(BillingSkuJson(sku));
    }

    private static async Task<IResult> BillingStoreSkuListings(HttpContext http)
    {
        var id = BillingParam(http, "id");
        await using var db = await BillingOpen(http);
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric))
            return Results.Json(Array.Empty<object>());
        var rows = await BillingRows(db, null,
            "SELECT id, pack_id, type, name, summary, label, position, created_at FROM dbo.store_items WHERE id=@id",
            http.RequestAborted, ("id", numeric));
        return Results.Json(rows.Select(row => new Dictionary<string, object?>
        {
            ["id"] = row.GetValueOrDefault("id")?.ToString(),
            ["sku_id"] = row.GetValueOrDefault("id")?.ToString(),
            ["pack_id"] = row.GetValueOrDefault("pack_id")?.ToString(),
            ["type"] = row.GetValueOrDefault("type"),
            ["name"] = row.GetValueOrDefault("name"),
            ["summary"] = row.GetValueOrDefault("summary"),
            ["label"] = row.GetValueOrDefault("label"),
            ["position"] = row.GetValueOrDefault("position"),
            ["published"] = true,
            ["created_at"] = BillingIso(row.GetValueOrDefault("created_at")),
        }).ToArray());
    }

    private static async Task<IResult> BillingStoreSkuPublic(HttpContext http)
    {
        await using var db = await BillingOpen(http);
        var sku = await BillingSkuRow(db, null, BillingParam(http, "id"), http.RequestAborted);
        if (sku is null) return BillingSkuMissing();
        var json = BillingSkuJson(sku);
        json["published"] = true;
        json["listings"] = Array.Empty<object>();
        return Results.Json(json);
    }

    private static async Task<IResult> BillingStoreSkuPurchase(HttpContext http)
    {
        if (!HttpMethods.IsPost(http.Request.Method)) return Results.Json(new { });
        var id = BillingParam(http, "id");
        var user = await BillingUser(http);
        var ct = http.RequestAborted;
        await using var db = await BillingOpen(http);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var sku = await BillingSkuRow(db, tx, id, ct);
        if (sku is null) return BillingSkuMissing();
        var product = new Dictionary<string, object?>
        {
            ["name"] = sku.GetValueOrDefault("name") as string ?? id,
            ["type"] = sku.GetValueOrDefault("type") is int type ? type : 0,
        };
        var entitlement = await AccountEndpoints.GrantEntitlement(db, tx,
            http.RequestServices.GetRequiredService<SpacebarSnowflake>(), user, id, product,
            BillingId(sku.GetValueOrDefault("application_id")), 1, ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { sku_id = id, entitlement, subscription = (object?)null });
    }

    private static Task<IResult> BillingStoreDirectoryLayout(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = BillingParam(http, "id"),
            layout = "default",
            sections = Array.Empty<object>(),
        }));

    private static Task<IResult> BillingStoreDirectory(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = BillingParam(http, "id"),
            application_id = BillingParam(http, "id"),
            listings = Array.Empty<object>(),
            categories = Array.Empty<object>(),
            skus = Array.Empty<object>(),
        }));



    private sealed class BillingEula
    {
        public string Content { get; set; } = "";
        public int Version { get; set; } = 1;
    }

    private static readonly ConcurrentDictionary<string, BillingEula> BillingEulas = new(StringComparer.Ordinal);

    private static async Task<IResult> BillingStoreEula(HttpContext http)
    {
        var id = BillingParam(http, "id");
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            BillingEulas.TryRemove(id, out _);
            return Results.NoContent();
        }
        if (HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method) || HttpMethods.IsPatch(http.Request.Method))
        {
            var body = await BillingBody(http, true);
            if (body is null) return BillingInvalid("Expected a JSON object");
            var eula = BillingEulas.GetOrAdd(id, _ => new BillingEula());
            lock (eula)
            {
                if (BillingText(body, "content") is string content) eula.Content = content;
                eula.Version = BillingInt(body, "version", eula.Version);
            }
        }
        var current = BillingEulas.TryGetValue(id, out var stored) ? stored : new BillingEula();
        lock (current) return Results.Json(new { id, content = current.Content, version = current.Version, accepted = false });
    }

    private static async Task<IResult> BillingStoreListing(HttpContext http)
    {
        var id = BillingParam(http, "id");
        await using var db = await BillingOpen(http);
        if (long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric))
        {
            var rows = await BillingRows(db, null,
                "SELECT id, pack_id, type, name, summary, label, position, created_at FROM dbo.store_items WHERE id=@id",
                http.RequestAborted, ("id", numeric));
            if (rows.Count > 0)
            {
                var row = rows[0];
                return Results.Json(new Dictionary<string, object?>
                {
                    ["id"] = row.GetValueOrDefault("id")?.ToString(),
                    ["sku_id"] = row.GetValueOrDefault("id")?.ToString(),
                    ["pack_id"] = row.GetValueOrDefault("pack_id")?.ToString(),
                    ["type"] = row.GetValueOrDefault("type"),
                    ["name"] = row.GetValueOrDefault("name"),
                    ["summary"] = row.GetValueOrDefault("summary"),
                    ["label"] = row.GetValueOrDefault("label"),
                    ["published"] = true,
                    ["products"] = Array.Empty<object>(),
                });
            }
        }
        return Results.Json(new { id, sku_id = id, published = false, products = Array.Empty<object>() });
    }

    private static Task<IResult> BillingStorePriceTiers(HttpContext http) =>
        Task.FromResult(HttpMethods.IsGet(http.Request.Method)
            ? Results.Json(Array.Empty<object>())
            : Results.Json(new { }));

    private static async Task<IResult> BillingStoreGuildJoin(HttpContext http)
    {
        var body = await BillingBody(http);
        if (body is null) return BillingInvalid("Expected a JSON object");
        return Results.Json(new
        {
            sku_id = BillingParam(http, "id"),
            guild_id = BillingText(body, "guild_id") ?? BillingQuery(http, "guild_id"),
            joined = true,
        });
    }

    private static Task<IResult> BillingStoreApplicationAsset(HttpContext http)
    {
        // The client only deletes application assets through this route. There is no asset table,
        // so the delete is a local no-op; other methods still serve a placeholder.
        if (HttpMethods.IsDelete(http.Request.Method)) return Task.FromResult(Results.NoContent());
        var ext = BillingParam(http, "ext").ToLowerInvariant();
        var contentType = ext switch
        {
            "png" => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "gif" => "image/gif",
            "webp" => "image/webp",
            "svg" => "image/svg+xml",
            _ => "application/octet-stream",
        };
        // A 1x1 transparent PNG stands in for image assets; other types get an empty body.
        byte[] data = ext is "png" or "jpg" or "jpeg" or "gif" or "webp"
            ? Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==")
            : [];
        return Task.FromResult(Results.Bytes(data, contentType));
    }

    // ---- storefront, subscription plans, user offers --------------------------------------------

    private static Task<IResult> BillingStorefrontPricing(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            country_code = "US",
            currency = "USD",
            price_tiers = Array.Empty<object>(),
            tiers = Array.Empty<object>(),
        }));

    private static async Task<IResult> BillingStorefrontProducts(HttpContext http)
    {
        await using var db = await BillingOpen(http);
        var rows = await BillingRows(db, null,
            $"SELECT {BillingSkuColumns} FROM dbo.store_skus ORDER BY created_at, id", http.RequestAborted);
        return Results.Json(rows.Select(BillingSkuJson).ToArray());
    }

    private static async Task<IResult> BillingStorefrontProductSku(HttpContext http)
    {
        await using var db = await BillingOpen(http);
        var sku = await BillingSkuRow(db, null, BillingParam(http, "id"), http.RequestAborted);
        return sku is null ? BillingSkuMissing() : Results.Json(BillingSkuJson(sku));
    }

    private static readonly ConcurrentDictionary<string, DateTimeOffset> BillingPromotionClaims = new(StringComparer.Ordinal);

    private static async Task<IResult> BillingStorefrontPromotionClaim(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var key = user.ToString(CultureInfo.InvariantCulture) + ":storefront:" + id;
        var now = DateTimeOffset.UtcNow;
        var added = BillingPromotionClaims.TryAdd(key, now);
        return Results.Json(new
        {
            id,
            claimed = true,
            already_claimed = !added,
            claimed_at = BillingStamp(added ? now : BillingPromotionClaims[key]),
        });
    }

    private static Task<IResult> BillingSubscriptionGroupListing(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = BillingParam(http, "id"),
            subscription_plans = Array.Empty<object>(),
            subscription_groups = Array.Empty<object>(),
            listing = (object?)null,
        }));

    private static Task<IResult> BillingGuildRoleSubscriptionGroupListing(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = BillingParam(http, "id"),
            guild_id = BillingQuery(http, "guild_id"),
            subscription_plans = Array.Empty<object>(),
            role_subscription_listing = (object?)null,
        }));

    private static readonly ConcurrentDictionary<string, DateTimeOffset> BillingUserOfferClaims = new(StringComparer.Ordinal);

    private static Task<IResult> BillingUserOffers(HttpContext http) =>
        Task.FromResult(Results.Json(Array.Empty<object>()));

    private static async Task<IResult> BillingUserOffer(HttpContext http)
    {
        var user = await BillingUser(http);
        var id = BillingParam(http, "id");
        var offerId = BillingParam(http, "id2");
        var key = user.ToString(CultureInfo.InvariantCulture) + ":" + id + ":" + offerId;
        if (HttpMethods.IsDelete(http.Request.Method))
        {
            BillingUserOfferClaims.TryRemove(key, out _);
            return Results.Json(new { id, offer_id = offerId, claimed = false });
        }
        var now = DateTimeOffset.UtcNow;
        var added = BillingUserOfferClaims.TryAdd(key, now);
        return Results.Json(new
        {
            id,
            offer_id = offerId,
            claimed = true,
            already_claimed = !added,
            claimed_at = BillingStamp(added ? now : BillingUserOfferClaims[key]),
        });
    }

    private static Task<IResult> BillingUserOfferCreate(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            id = BillingParam(http, "id"),
            offer_id = BillingParam(http, "id2"),
            created = true,
        }));

    private static Task<IResult> BillingUserOfferReverseTrial(HttpContext http) =>
        Task.FromResult(Results.Json(new { reversed = true, trial_reversed = true }));
}
