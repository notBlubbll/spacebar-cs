// SPDX-License-Identifier: AGPL-3.0-or-later
// Subscription documentation gaps for https://docs.discord.food/resources/subscription
// (discord-userdoccers pages/resources/subscription.mdx, RouteHeader blocks), consolidated
// from Docs/SubscriptionDocGaps.cs into Missing/UsersMissing.cs's partial.
//
// Already served natively (not re-registered here):
//   GET /users/@me/billing/subscriptions              UserClientEndpoints (one fake Nitro record)
//   GET /users/@me/guilds/premium/subscriptions       Guilds/GuildBoosts.cs
//   GET /users/@me/guilds/premium/subscription-slots  Guilds/GuildBoosts.cs
//
// There is no payment provider on this instance: every account keeps the free-Nitro fixture
// (one permanent PREMIUM subscription, the same deterministic id UserClientEndpoints returns
// from the list), nothing is charged, and invoices are zero-amount process-local records.
//
// Gateway events use the documented names (gateway-events.mdx): USER_SUBSCRIPTIONS_UPDATE
// (inner payload null), PAYMENT_UPDATE (payment object),
// USER_PREMIUM_GUILD_SUBSCRIPTION_SLOT_UPDATE and GUILD_APPLIED_BOOSTS_UPDATE (slot and
// premium guild subscription objects).
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{

    // The Nitro plan the native fake subscription (UserClientEndpoints.FakeNitro) carries.
    private const string SubscriptionDocPlanId = "511651856145973248";
    private const string SubscriptionDocSkuId = "521842865731534868";

    // ---- subscription object ------------------------------------------------------------------

    /// <summary>The one local subscription: the same deterministic id as the native list record.</summary>
    private static long SubscriptionDocSubscriptionId(long userId) => userId * 2 + 1;

    private static string SubscriptionDocTimestamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // docs: subscription structure. The legacy top-level user_id/sku_id/plan_id/payment_source
    // fields are kept so this matches the record the native list route already returns.
    private static Dictionary<string, object?> SubscriptionDocSubscriptionJson(long userId, int status = 1, string? canceledAt = null)
    {
        long id = SubscriptionDocSubscriptionId(userId);
        var now = DateTimeOffset.UtcNow;
        string created = SubscriptionDocTimestamp(now.AddMonths(-6));
        return new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id),
            ["type"] = 1,
            ["payment_gateway"] = null,
            ["currency"] = "usd",
            ["items"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = AccountSql.Id(id + 1),
                    ["quantity"] = 1,
                    ["plan_id"] = SubscriptionDocPlanId,
                },
            },
            ["payment_gateway_plan_id"] = null,
            ["payment_gateway_subscription_id"] = null,
            ["current_period_start"] = SubscriptionDocTimestamp(now.AddDays(-7)),
            ["current_period_end"] = SubscriptionDocTimestamp(now.AddDays(23)),
            ["streak_started_at"] = created,
            ["status"] = status,
            ["renewal_mutations"] = null,
            ["trial_id"] = null,
            ["payment_source_id"] = null,
            ["created_at"] = created,
            ["canceled_at"] = canceledAt,
            ["country_code"] = "US",
            ["trial_ends_at"] = null,
            ["metadata"] = null,
            ["latest_invoice"] = null,
            ["use_storekit_resubscribe"] = false,
            ["price"] = null,
            ["entitlements"] = Array.Empty<object>(),
            // legacy fields the native list fixture carries
            ["user_id"] = AccountSql.Id(userId),
            ["sku_id"] = SubscriptionDocSkuId,
            ["plan_id"] = SubscriptionDocPlanId,
            ["payment_source"] = null,
        };
    }

    private static IResult SubscriptionDocUnknownSubscription() =>
        Results.Json(new { code = 10004, message = "Unknown Subscription" }, statusCode: 404);

    private static bool SubscriptionDocIsLocalSubscription(HttpContext http, long userId) =>
        long.TryParse(SubscriptionDocRouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out long id) &&
        id == SubscriptionDocSubscriptionId(userId);

    // ---- GET/PATCH/DELETE /users/@me/billing/subscriptions/{id} --------------------------------

    private static Task<IResult> SubscriptionDocSubscriptionById(HttpContext http) => http.Request.Method switch
    {
        var method when HttpMethods.IsGet(method) => SubscriptionDocGetSubscription(http),
        var method when HttpMethods.IsPatch(method) => SubscriptionDocModifySubscription(http),
        var method when HttpMethods.IsDelete(method) => SubscriptionDocDeleteSubscription(http),
        _ => Task.FromResult(MissingClientRoutes.MissingShape(http, "/api/users/@me/billing/subscriptions/{id}")),
    };

    private static async Task<IResult> SubscriptionDocGetSubscription(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!SubscriptionDocIsLocalSubscription(http, user.Value)) return SubscriptionDocUnknownSubscription();
        return Results.Json(SubscriptionDocSubscriptionJson(user.Value));
    }

    // docs JSON params: items?, payment_source_id?, payment_source_token?, return_url?,
    // currency?, status?, pause_duration?, expected_invoice_price?, expected_renewal_price?,
    // purchase_token?, gateway_checkout_context?, load_id?. Nothing is charged or persisted:
    // the free-Nitro fixture is permanent, so only the documented response shape and the
    // USER_SUBSCRIPTIONS_UPDATE event are produced.
    private static async Task<IResult> SubscriptionDocModifySubscription(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!SubscriptionDocIsLocalSubscription(http, user.Value)) return SubscriptionDocUnknownSubscription();
        var body = await SubscriptionDocBody(http);
        if (body is null) return SubscriptionDocInvalid("Expected a JSON object");
        if (body.Value.TryGetProperty("items", out var items) &&
            items.ValueKind != JsonValueKind.Null && !SubscriptionDocValidItems(items))
            return SubscriptionDocInvalid("items: Each item requires a plan_id");
        if (SubscriptionDocText(body.Value, "purchase_token") is { Length: > 1024 })
            return SubscriptionDocInvalid("purchase_token: Must be 1024 or fewer in length");
        if (SubscriptionDocText(body.Value, "return_url") is { Length: > 2048 })
            return SubscriptionDocInvalid("return_url: Must be 2048 or fewer in length");
        int status = 1;
        if (body.Value.TryGetProperty("status", out var statusValue))
        {
            if (statusValue.ValueKind != JsonValueKind.Number || !statusValue.TryGetInt32(out status))
                return SubscriptionDocInvalid("status: Expected an integer");
        }
        if (body.Value.TryGetProperty("pause_duration", out var pause) && pause.ValueKind != JsonValueKind.Number)
            return SubscriptionDocInvalid("pause_duration: Expected an integer");
        SubscriptionDocPublish(http, user.Value, "USER_SUBSCRIPTIONS_UPDATE");
        return Results.Json(SubscriptionDocSubscriptionJson(user.Value, status, status == 3 ? SubscriptionDocTimestamp(DateTimeOffset.UtcNow) : null));
    }

    private static async Task<IResult> SubscriptionDocDeleteSubscription(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!SubscriptionDocIsLocalSubscription(http, user.Value)) return SubscriptionDocUnknownSubscription();
        SubscriptionDocPublish(http, user.Value, "USER_SUBSCRIPTIONS_UPDATE");
        return Results.NoContent();
    }

    // ---- POST /users/@me/billing/subscriptions -------------------------------------------------

    // docs JSON params: items (only plan_id required), payment_source_id?, payment_source_token?,
    // return_url?, currency?, trial_id?, expected_invoice_price?, expected_renewal_price?,
    // purchase_token?, gateway_checkout_context?, code?, metadata?, load_id?.
    private static async Task<IResult> SubscriptionDocCreateSubscription(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        var body = await SubscriptionDocBody(http, required: true);
        if (body is null) return SubscriptionDocInvalid("Expected a JSON object");
        if (!body.Value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return SubscriptionDocInvalid("items: Required");
        if (!SubscriptionDocValidItems(items)) return SubscriptionDocInvalid("items: Each item requires a plan_id");
        if (SubscriptionDocText(body.Value, "purchase_token") is { Length: > 1024 })
            return SubscriptionDocInvalid("purchase_token: Must be 1024 or fewer in length");
        if (SubscriptionDocText(body.Value, "return_url") is { Length: > 2048 })
            return SubscriptionDocInvalid("return_url: Must be 2048 or fewer in length");
        SubscriptionDocPublish(http, user, "USER_SUBSCRIPTIONS_UPDATE");
        SubscriptionDocPublish(http, user, "PAYMENT_UPDATE", SubscriptionDocPaymentJson(http));
        return Results.Json(SubscriptionDocSubscriptionJson(user));
    }

    // docs: payment structure, reduced to the fields a free local purchase has.
    private static Dictionary<string, object?> SubscriptionDocPaymentJson(HttpContext http)
    {
        var now = DateTimeOffset.UtcNow;
        return new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(http.RequestServices.GetRequiredService<SpacebarSnowflake>().Next()),
            ["amount"] = 0,
            ["tax"] = 0,
            ["tax_inclusive"] = false,
            ["currency"] = "usd",
            ["amount_refunded"] = 0,
            ["description"] = "Nitro",
            ["status"] = 1,
            ["created_at"] = SubscriptionDocTimestamp(now),
            ["sku_id"] = SubscriptionDocSkuId,
            ["sku_price"] = 0,
            ["sku_subscription_plan_id"] = SubscriptionDocPlanId,
        };
    }

    // ---- subscription previews -----------------------------------------------------------------

    // docs: POST /users/@me/billing/subscriptions/preview
    // JSON params: items (only plan_id required), currency?, payment_source_id?, trial_id?,
    // apply_entitlements?, renewal?, code?, metadata? -> invoice object.
    private static async Task<IResult> SubscriptionDocPreviewNewSubscription(HttpContext http)
    {
        if (!HttpMethods.IsPost(http.Request.Method))
            return MissingClientRoutes.MissingShape(http, "/api/users/@me/billing/subscriptions/preview");
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await SubscriptionDocBody(http, required: true);
        if (body is null) return SubscriptionDocInvalid("Expected a JSON object");
        if (!body.Value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return SubscriptionDocInvalid("items: Required");
        if (!SubscriptionDocValidItems(items)) return SubscriptionDocInvalid("items: Each item requires a plan_id");
        if (body.Value.TryGetProperty("metadata", out var metadata) &&
            metadata.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
            return SubscriptionDocInvalid("metadata: Expected an object");
        return Results.Json(SubscriptionDocPreviewInvoiceJson(http, user.Value, items, SubscriptionDocCurrency(body.Value)));
    }

    // docs: GET (next upcoming invoice) and PATCH (preview with kept items) on
    // /users/@me/billing/subscriptions/{subscription.id}/preview. PATCH JSON params: items?,
    // payment_source_id?, currency?, apply_entitlements?, renewal?, user_discount_offer_id?.
    private static Task<IResult> SubscriptionDocPreviewSubscription(HttpContext http) => http.Request.Method switch
    {
        var method when HttpMethods.IsGet(method) => SubscriptionDocNextInvoice(http),
        var method when HttpMethods.IsPatch(method) => SubscriptionDocModifyPreview(http),
        _ => Task.FromResult(MissingClientRoutes.MissingShape(http, "/api/users/@me/billing/subscriptions/{id}/preview")),
    };

    private static async Task<IResult> SubscriptionDocNextInvoice(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!SubscriptionDocIsLocalSubscription(http, user.Value)) return SubscriptionDocUnknownSubscription();
        var list = SubscriptionDocUserInvoices(http, user.Value);
        SubscriptionDocInvoice invoice;
        lock (SubscriptionDocInvoiceGate) invoice = list[0];
        return Results.Json(SubscriptionDocInvoiceJson(invoice));
    }

    private static async Task<IResult> SubscriptionDocModifyPreview(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!SubscriptionDocIsLocalSubscription(http, user.Value)) return SubscriptionDocUnknownSubscription();
        var body = await SubscriptionDocBody(http);
        if (body is null) return SubscriptionDocInvalid("Expected a JSON object");
        JsonElement? items = body.Value.TryGetProperty("items", out var kept) && kept.ValueKind != JsonValueKind.Null
            ? kept : null;
        if (items is JsonElement value && !SubscriptionDocValidItems(value))
            return SubscriptionDocInvalid("items: Each item requires a plan_id");
        return Results.Json(SubscriptionDocPreviewInvoiceJson(http, user.Value, items, SubscriptionDocCurrency(body.Value)));
    }

    private static Dictionary<string, object?> SubscriptionDocPreviewInvoiceJson(HttpContext http, long userId, JsonElement? items, string currency)
    {
        var now = DateTimeOffset.UtcNow;
        int quantity = SubscriptionDocItemQuantity(items);
        var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        return SubscriptionDocInvoiceJson(new SubscriptionDocInvoice
        {
            Id = snowflakes.Next(),
            SubscriptionDocSubscriptionId = SubscriptionDocSubscriptionId(userId),
            Currency = currency,
            Subtotal = 0,
            Tax = 0,
            Total = 0,
            PeriodStart = now.AddDays(-7),
            PeriodEnd = now.AddDays(23),
            ItemId = snowflakes.Next(),
            Quantity = quantity,
            CreatedAt = now,
        });
    }

    // ---- invoices ------------------------------------------------------------------------------

    private sealed class SubscriptionDocInvoice
    {
        public required long Id { get; init; }
        public required long SubscriptionDocSubscriptionId { get; init; }
        public required string Currency { get; init; }
        public required long Subtotal { get; init; }
        public required long Tax { get; init; }
        public required long Total { get; init; }
        public required DateTimeOffset PeriodStart { get; init; }
        public required DateTimeOffset PeriodEnd { get; init; }
        public required long ItemId { get; init; }
        public required int Quantity { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public int Status { get; set; } = 1; // OPEN
    }

    private static readonly ConcurrentDictionary<long, List<SubscriptionDocInvoice>> SubscriptionDocInvoiceLedger = new();
    private static readonly object SubscriptionDocInvoiceGate = new();

    private static List<SubscriptionDocInvoice> SubscriptionDocUserInvoices(HttpContext http, long userId)
    {
        var list = SubscriptionDocInvoiceLedger.GetOrAdd(userId, _ => []);
        lock (SubscriptionDocInvoiceGate)
        {
            if (list.Count == 0) list.Add(SubscriptionDocSeedInvoice(http, userId));
        }
        return list;
    }

    private static SubscriptionDocInvoice SubscriptionDocSeedInvoice(HttpContext http, long userId)
    {
        var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        var now = DateTimeOffset.UtcNow;
        return new SubscriptionDocInvoice
        {
            Id = snowflakes.Next(),
            SubscriptionDocSubscriptionId = SubscriptionDocSubscriptionId(userId),
            Currency = "usd",
            Subtotal = 0,
            Tax = 0,
            Total = 0,
            PeriodStart = now.AddDays(-7),
            PeriodEnd = now.AddDays(23),
            ItemId = snowflakes.Next(),
            Quantity = 1,
            CreatedAt = now,
        };
    }

    // docs: invoice structure (payment.mdx) with the zero-amount items a free instance bills.
    private static Dictionary<string, object?> SubscriptionDocInvoiceJson(SubscriptionDocInvoice invoice) => new()
    {
        ["id"] = AccountSql.Id(invoice.Id),
        ["status"] = invoice.Status,
        ["currency"] = invoice.Currency,
        ["subtotal"] = invoice.Subtotal,
        ["tax"] = invoice.Tax,
        ["total"] = invoice.Total,
        ["tax_inclusive"] = false,
        ["items"] = new[]
        {
            new Dictionary<string, object?>
            {
                ["id"] = AccountSql.Id(invoice.ItemId),
                ["quantity"] = invoice.Quantity,
                ["amount"] = invoice.Subtotal,
                ["proration"] = false,
                ["subscription_plan_id"] = SubscriptionDocPlanId,
                ["subscription_plan_price"] = 0,
                ["discounts"] = Array.Empty<object>(),
                ["sku_id"] = SubscriptionDocSkuId,
                ["unit_price"] = new Dictionary<string, object?>
                {
                    ["currency"] = invoice.Currency,
                    ["amount"] = 0,
                    ["exponent"] = 2,
                },
            },
        },
        ["subscription_period_start"] = SubscriptionDocTimestamp(invoice.PeriodStart),
        ["subscription_period_end"] = SubscriptionDocTimestamp(invoice.PeriodEnd),
    };

    // docs: GET /users/@me/billing/subscriptions/{subscription.id}/invoices -> invoice list
    private static async Task<IResult> SubscriptionDocListInvoices(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!SubscriptionDocIsLocalSubscription(http, user.Value)) return SubscriptionDocUnknownSubscription();
        SubscriptionDocInvoice[] invoices;
        var list = SubscriptionDocUserInvoices(http, user.Value);
        lock (SubscriptionDocInvoiceGate) invoices = list.ToArray();
        return Results.Json(invoices.Select(SubscriptionDocInvoiceJson).ToArray());
    }

    // docs: POST .../invoices/{subscription_invoice.id}/pay
    // JSON params: payment_source_id (required), payment_source_token?, currency?, return_url?
    // -> subscription object.
    private static async Task<IResult> SubscriptionDocPayInvoice(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!SubscriptionDocIsLocalSubscription(http, user.Value)) return SubscriptionDocUnknownSubscription();
        var body = await SubscriptionDocBody(http, required: true);
        if (body is null) return SubscriptionDocInvalid("Expected a JSON object");
        if (!body.Value.TryGetProperty("payment_source_id", out _))
            return SubscriptionDocInvalid("payment_source_id: Required");
        if (!long.TryParse(SubscriptionDocRouteValue(http, "id2"), NumberStyles.None, CultureInfo.InvariantCulture, out long invoiceId))
            return SubscriptionDocUnknownInvoice();
        SubscriptionDocInvoice? invoice;
        var list = SubscriptionDocUserInvoices(http, user.Value);
        lock (SubscriptionDocInvoiceGate) invoice = list.FirstOrDefault(item => item.Id == invoiceId);
        if (invoice is null) return SubscriptionDocUnknownInvoice();
        lock (SubscriptionDocInvoiceGate) invoice.Status = 2; // PAID
        return Results.Json(SubscriptionDocSubscriptionJson(user.Value));
    }

    private static IResult SubscriptionDocUnknownInvoice() =>
        Results.Json(new { code = 10004, message = "Unknown SubscriptionDocInvoice" }, statusCode: 404);

    // ---- promotion reward ----------------------------------------------------------------------

    // docs: POST /users/@me/billing/subscriptions/{subscription.id}/promotion-reward ->
    // {eligible, reason, entitlement?}. No promotion campaign exists on this instance, so the
    // user is never eligible and no entitlement is granted.
    private static async Task<IResult> SubscriptionDocClaimPromotionReward(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!SubscriptionDocIsLocalSubscription(http, user.Value)) return SubscriptionDocUnknownSubscription();
        return Results.Json(new { eligible = false, reason = "user_not_eligible_for_experiment" });
    }

    // ---- premium guild subscription slots -------------------------------------------------------

    // docs: GET /users/@me/guilds/premium/subscriptions/cooldown ->
    // {ends_at, limit, remaining}. A slot change (cancel/uncancel) starts a 7-day cooldown,
    // written to dbo.guild_boost_slots by GuildBoosts.
    private static async Task<IResult> SubscriptionDocPremiumCooldown(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        var ct = http.RequestAborted;
        await using var db = await database.OpenAsync(ct);
        await using var cmd = AccountSql.Command(db, """
            SELECT MAX(cooldown_ends_at), COUNT(*) FROM dbo.guild_boost_slots
            WHERE user_id=@u AND cooldown_ends_at > SYSUTCDATETIME();
            """, null, ("u", user.Value));
        await using var row = await cmd.ExecuteReaderAsync(ct);
        DateTime? ends = null;
        int active = 0;
        if (await row.ReadAsync(ct))
        {
            if (!row.IsDBNull(0)) ends = row.GetDateTime(0);
            if (!row.IsDBNull(1)) active = row.GetInt32(1);
        }
        const int limit = 2;
        return Results.Json(new Dictionary<string, object?>
        {
            ["ends_at"] = ends is DateTime until ? SubscriptionDocTimestamp(AccountSql.Utc(until)) : null,
            ["limit"] = limit,
            ["remaining"] = Math.Max(0, limit - active),
        });
    }

    // docs: POST .../subscription-slots/{id}/cancel|uncancel -> the slot object. GuildBoosts
    // performs the SQL update; this handler re-reads the row, returns the documented shape and
    // publishes the slot update (plus the applied-boosts update when a boost is attached).
    private static async Task<IResult> SubscriptionDocSetSlotCanceled(HttpContext http, bool canceled)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var outcome = await GuildBoosts.SetCanceled(http, canceled);
        if (outcome is not NoContent) return outcome;

        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        var ct = http.RequestAborted;
        await using var db = await database.OpenAsync(ct);
        if (!long.TryParse(SubscriptionDocRouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out long slotId))
            return Results.Json(new { code = 10004, message = "Unknown Boost slot" }, statusCode: 404);
        await using var cmd = AccountSql.Command(db, """
            SELECT id,subscription_id,guild_id,canceled,cooldown_ends_at FROM dbo.guild_boost_slots
            WHERE id=@s AND user_id=@u;
            """, null, ("s", slotId), ("u", user.Value));
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct))
            return Results.Json(new { code = 10004, message = "Unknown Boost slot" }, statusCode: 404);
        long id = row.GetInt64(0);
        long? subscriptionId = row.IsDBNull(1) ? null : row.GetInt64(1);
        long? guildId = row.IsDBNull(2) ? null : row.GetInt64(2);
        bool slotCanceled = row.GetBoolean(3);
        DateTime? cooldown = row.IsDBNull(4) ? null : row.GetDateTime(4);

        var slot = new Dictionary<string, object?>
        {
            ["id"] = AccountSql.Id(id),
            ["subscription_id"] = subscriptionId is long applied ? AccountSql.Id(applied) : null,
            ["canceled"] = slotCanceled,
            ["cooldown_ends_at"] = cooldown is DateTime until ? SubscriptionDocTimestamp(AccountSql.Utc(until)) : null,
            ["premium_guild_subscription"] = subscriptionId is long subscription && guildId is long guild
                ? new Dictionary<string, object?>
                {
                    ["id"] = AccountSql.Id(subscription),
                    ["user_id"] = AccountSql.Id(user.Value),
                    ["guild_id"] = AccountSql.Id(guild),
                    ["ended"] = false,
                    ["pause_ends_at"] = null,
                }
                : null,
        };
        var events = http.RequestServices.GetRequiredService<SpacebarEvents>();
        events.PublishToUser(user.Value, "USER_PREMIUM_GUILD_SUBSCRIPTION_SLOT_UPDATE", slot);
        if (canceled && slot["premium_guild_subscription"] is Dictionary<string, object?> premium && guildId is long guildIdValue)
            events.PublishToGuild(guildIdValue, "GUILD_APPLIED_BOOSTS_UPDATE", premium);
        return Results.Json(slot);
    }

    // ---- request helpers -----------------------------------------------------------------------

    private static void SubscriptionDocPublish(HttpContext http, long userId, string name, object? data = null)
    {
        var payload = data ?? JsonSerializer.SerializeToElement<object?>(null);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(userId, name, payload);
    }

    private static string SubscriptionDocRouteValue(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    private static async Task<JsonElement?> SubscriptionDocBody(HttpContext http, bool required = false)
    {
        if (http.Request.ContentLength is null or 0 && !http.Request.Headers.ContainsKey("Transfer-Encoding"))
            return required ? null : JsonSerializer.SerializeToElement(new { });
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static IResult SubscriptionDocInvalid(string message) =>
        Results.Json(new { code = 50035, message }, statusCode: 400);

    // docs ^1^: only the plan_id field is required in a partial subscription item.
    private static bool SubscriptionDocValidItems(JsonElement items)
    {
        if (items.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in items.EnumerateArray())
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("plan_id", out var plan) || plan.ValueKind != JsonValueKind.String)
                return false;
        return true;
    }

    private static int SubscriptionDocItemQuantity(JsonElement? items)
    {
        if (items is not JsonElement list || list.ValueKind != JsonValueKind.Array) return 1;
        int quantity = 0;
        foreach (var item in list.EnumerateArray())
            quantity += item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("quantity", out var value) &&
                        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) && count > 0
                ? count
                : 1;
        return Math.Max(1, quantity);
    }

    private static string SubscriptionDocCurrency(JsonElement body) =>
        body.TryGetProperty("currency", out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } currency
            ? currency.ToLowerInvariant()
            : "usd";

    private static string? SubscriptionDocText(JsonElement body, string key)
    {
        if (!body.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return value.GetString();
    }

    // Registration entry point called from RegisterUsersMissing; the hub already maps these
    // patterns. CreateSubscription is mapped directly in MapMissingClientRoutes because the
    // native controller owns GET /users/@me/billing/subscriptions.
    private static void RegisterSubscriptionDocs()
    {
        Handle("/api/users/@me/billing/subscriptions/{id}", SubscriptionDocSubscriptionById);
        Handle("/api/users/@me/billing/subscriptions/preview", SubscriptionDocPreviewNewSubscription);
        Handle("/api/users/@me/billing/subscriptions/{id}/preview", SubscriptionDocPreviewSubscription);
        Handle("/api/users/@me/billing/subscriptions/{id}/invoices", SubscriptionDocListInvoices);
        Handle("/api/users/@me/billing/subscriptions/{id}/invoices/{id2}/pay", SubscriptionDocPayInvoice);
        Handle("/api/users/@me/billing/subscriptions/{id}/promotion-reward", SubscriptionDocClaimPromotionReward);
        Handle("/api/users/@me/guilds/premium/subscriptions/cooldown", SubscriptionDocPremiumCooldown);
        Handle("/api/users/@me/guilds/premium/subscription-slots/{id}/cancel", http => SubscriptionDocSetSlotCanceled(http, true));
        Handle("/api/users/@me/guilds/premium/subscription-slots/{id}/uncancel", http => SubscriptionDocSetSlotCanceled(http, false));
    }
}
