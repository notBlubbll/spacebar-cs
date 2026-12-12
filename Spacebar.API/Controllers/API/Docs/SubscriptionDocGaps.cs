// SPDX-License-Identifier: AGPL-3.0-or-later
// Subscription documentation gaps for https://docs.discord.food/resources/subscription
// (discord-userdoccers pages/resources/subscription.mdx, RouteHeader blocks).
//
// Already served natively (documented in the page, not re-registered here):
//   GET /users/@me/billing/subscriptions              UserClientEndpoints (one fake Nitro record)
//   GET /users/@me/guilds/premium/subscriptions       Guilds/GuildBoosts.cs
//   GET /users/@me/guilds/premium/subscription-slots  Guilds/GuildBoosts.cs
//
// The canary hub (Extras/MissingClientRoutes.cs + Missing/UsersMissing.cs) registers the
// remaining patterns for every method behind auth with empty stubs; Handle() below replaces
// those stubs with the documented shapes. There is no payment provider on this instance:
// every account keeps the free-Nitro fixture (one permanent PREMIUM subscription, the same
// deterministic id UserClientEndpoints returns from the list), nothing is charged, and
// invoices are zero-amount process-local records.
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

public static class SubscriptionDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // GET/PATCH/DELETE /users/@me/billing/subscriptions/{subscription.id}
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}", SubscriptionById);
        // POST /users/@me/billing/subscriptions/preview
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/preview", PreviewNewSubscription);
        // GET/PATCH /users/@me/billing/subscriptions/{subscription.id}/preview
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/preview", PreviewSubscription);
        // GET /users/@me/billing/subscriptions/{subscription.id}/invoices
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/invoices", ListInvoices);
        // POST /users/@me/billing/subscriptions/{subscription.id}/invoices/{subscription_invoice.id}/pay
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/invoices/{id2}/pay", PayInvoice);
        // POST /users/@me/billing/subscriptions/{subscription.id}/promotion-reward
        MissingClientRoutes.Handle("/api/users/@me/billing/subscriptions/{id}/promotion-reward", ClaimPromotionReward);
        // GET /users/@me/guilds/premium/subscriptions/cooldown
        MissingClientRoutes.Handle("/api/users/@me/guilds/premium/subscriptions/cooldown", PremiumCooldown);
        // POST /users/@me/guilds/premium/subscription-slots/{premium_guild_subscription_slot.id}/cancel
        MissingClientRoutes.Handle("/api/users/@me/guilds/premium/subscription-slots/{id}/cancel", http => SetSlotCanceled(http, true));
        // POST /users/@me/guilds/premium/subscription-slots/{premium_guild_subscription_slot.id}/uncancel
        MissingClientRoutes.Handle("/api/users/@me/guilds/premium/subscription-slots/{id}/uncancel", http => SetSlotCanceled(http, false));

        // POST /users/@me/billing/subscriptions: the native controller maps only the GET list.
        var users = app.MapGroup("/api/users/@me").AddEndpointFilter(InstanceEndpoints.RequireSession);
        users.MapPost("/billing/subscriptions", (Func<HttpContext, Task<IResult>>)CreateSubscription);
    }

    // The Nitro plan the native fake subscription (UserClientEndpoints.FakeNitro) carries.
    private const string PlanId = "511651856145973248";
    private const string SkuId = "521842865731534868";

    // ---- subscription object ------------------------------------------------------------------

    /// <summary>The one local subscription: the same deterministic id as the native list record.</summary>
    private static long SubscriptionId(long userId) => userId * 2 + 1;

    private static string Timestamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // docs: subscription structure. The legacy top-level user_id/sku_id/plan_id/payment_source
    // fields are kept so this matches the record the native list route already returns.
    private static Dictionary<string, object?> SubscriptionJson(long userId, int status = 1, string? canceledAt = null)
    {
        long id = SubscriptionId(userId);
        var now = DateTimeOffset.UtcNow;
        string created = Timestamp(now.AddMonths(-6));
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
                    ["plan_id"] = PlanId,
                },
            },
            ["payment_gateway_plan_id"] = null,
            ["payment_gateway_subscription_id"] = null,
            ["current_period_start"] = Timestamp(now.AddDays(-7)),
            ["current_period_end"] = Timestamp(now.AddDays(23)),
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
            ["sku_id"] = SkuId,
            ["plan_id"] = PlanId,
            ["payment_source"] = null,
        };
    }

    private static IResult UnknownSubscription() =>
        Results.Json(new { code = 10004, message = "Unknown Subscription" }, statusCode: 404);

    private static bool IsLocalSubscription(HttpContext http, long userId) =>
        long.TryParse(RouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out long id) &&
        id == SubscriptionId(userId);

    // ---- GET/PATCH/DELETE /users/@me/billing/subscriptions/{id} --------------------------------

    private static Task<IResult> SubscriptionById(HttpContext http) => http.Request.Method switch
    {
        var method when HttpMethods.IsGet(method) => GetSubscription(http),
        var method when HttpMethods.IsPatch(method) => ModifySubscription(http),
        var method when HttpMethods.IsDelete(method) => DeleteSubscription(http),
        _ => Task.FromResult(MissingClientRoutes.MissingShape(http, "/api/users/@me/billing/subscriptions/{id}")),
    };

    private static async Task<IResult> GetSubscription(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!IsLocalSubscription(http, user.Value)) return UnknownSubscription();
        return Results.Json(SubscriptionJson(user.Value));
    }

    // docs JSON params: items?, payment_source_id?, payment_source_token?, return_url?,
    // currency?, status?, pause_duration?, expected_invoice_price?, expected_renewal_price?,
    // purchase_token?, gateway_checkout_context?, load_id?. Nothing is charged or persisted:
    // the free-Nitro fixture is permanent, so only the documented response shape and the
    // USER_SUBSCRIPTIONS_UPDATE event are produced.
    private static async Task<IResult> ModifySubscription(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!IsLocalSubscription(http, user.Value)) return UnknownSubscription();
        var body = await Body(http);
        if (body is null) return Invalid("Expected a JSON object");
        if (body.Value.TryGetProperty("items", out var items) &&
            items.ValueKind != JsonValueKind.Null && !ValidItems(items))
            return Invalid("items: Each item requires a plan_id");
        if (Text(body.Value, "purchase_token") is { Length: > 1024 })
            return Invalid("purchase_token: Must be 1024 or fewer in length");
        if (Text(body.Value, "return_url") is { Length: > 2048 })
            return Invalid("return_url: Must be 2048 or fewer in length");
        int status = 1;
        if (body.Value.TryGetProperty("status", out var statusValue))
        {
            if (statusValue.ValueKind != JsonValueKind.Number || !statusValue.TryGetInt32(out status))
                return Invalid("status: Expected an integer");
        }
        if (body.Value.TryGetProperty("pause_duration", out var pause) && pause.ValueKind != JsonValueKind.Number)
            return Invalid("pause_duration: Expected an integer");
        Publish(http, user.Value, "USER_SUBSCRIPTIONS_UPDATE");
        return Results.Json(SubscriptionJson(user.Value, status, status == 3 ? Timestamp(DateTimeOffset.UtcNow) : null));
    }

    private static async Task<IResult> DeleteSubscription(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!IsLocalSubscription(http, user.Value)) return UnknownSubscription();
        Publish(http, user.Value, "USER_SUBSCRIPTIONS_UPDATE");
        return Results.NoContent();
    }

    // ---- POST /users/@me/billing/subscriptions -------------------------------------------------

    // docs JSON params: items (only plan_id required), payment_source_id?, payment_source_token?,
    // return_url?, currency?, trial_id?, expected_invoice_price?, expected_renewal_price?,
    // purchase_token?, gateway_checkout_context?, code?, metadata?, load_id?.
    private static async Task<IResult> CreateSubscription(HttpContext http)
    {
        long user = ClientCompatibility.UserId(http);
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        if (!body.Value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return Invalid("items: Required");
        if (!ValidItems(items)) return Invalid("items: Each item requires a plan_id");
        if (Text(body.Value, "purchase_token") is { Length: > 1024 })
            return Invalid("purchase_token: Must be 1024 or fewer in length");
        if (Text(body.Value, "return_url") is { Length: > 2048 })
            return Invalid("return_url: Must be 2048 or fewer in length");
        Publish(http, user, "USER_SUBSCRIPTIONS_UPDATE");
        Publish(http, user, "PAYMENT_UPDATE", PaymentJson(http));
        return Results.Json(SubscriptionJson(user));
    }

    // docs: payment structure, reduced to the fields a free local purchase has.
    private static Dictionary<string, object?> PaymentJson(HttpContext http)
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
            ["created_at"] = Timestamp(now),
            ["sku_id"] = SkuId,
            ["sku_price"] = 0,
            ["sku_subscription_plan_id"] = PlanId,
        };
    }

    // ---- subscription previews -----------------------------------------------------------------

    // docs: POST /users/@me/billing/subscriptions/preview
    // JSON params: items (only plan_id required), currency?, payment_source_id?, trial_id?,
    // apply_entitlements?, renewal?, code?, metadata? -> invoice object.
    private static async Task<IResult> PreviewNewSubscription(HttpContext http)
    {
        if (!HttpMethods.IsPost(http.Request.Method))
            return MissingClientRoutes.MissingShape(http, "/api/users/@me/billing/subscriptions/preview");
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        if (!body.Value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return Invalid("items: Required");
        if (!ValidItems(items)) return Invalid("items: Each item requires a plan_id");
        if (body.Value.TryGetProperty("metadata", out var metadata) &&
            metadata.ValueKind is not (JsonValueKind.Null or JsonValueKind.Object))
            return Invalid("metadata: Expected an object");
        return Results.Json(PreviewInvoiceJson(http, user.Value, items, Currency(body.Value)));
    }

    // docs: GET (next upcoming invoice) and PATCH (preview with kept items) on
    // /users/@me/billing/subscriptions/{subscription.id}/preview. PATCH JSON params: items?,
    // payment_source_id?, currency?, apply_entitlements?, renewal?, user_discount_offer_id?.
    private static Task<IResult> PreviewSubscription(HttpContext http) => http.Request.Method switch
    {
        var method when HttpMethods.IsGet(method) => NextInvoice(http),
        var method when HttpMethods.IsPatch(method) => ModifyPreview(http),
        _ => Task.FromResult(MissingClientRoutes.MissingShape(http, "/api/users/@me/billing/subscriptions/{id}/preview")),
    };

    private static async Task<IResult> NextInvoice(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!IsLocalSubscription(http, user.Value)) return UnknownSubscription();
        var list = UserInvoices(http, user.Value);
        Invoice invoice;
        lock (InvoiceGate) invoice = list[0];
        return Results.Json(InvoiceJson(invoice));
    }

    private static async Task<IResult> ModifyPreview(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!IsLocalSubscription(http, user.Value)) return UnknownSubscription();
        var body = await Body(http);
        if (body is null) return Invalid("Expected a JSON object");
        JsonElement? items = body.Value.TryGetProperty("items", out var kept) && kept.ValueKind != JsonValueKind.Null
            ? kept : null;
        if (items is JsonElement value && !ValidItems(value))
            return Invalid("items: Each item requires a plan_id");
        return Results.Json(PreviewInvoiceJson(http, user.Value, items, Currency(body.Value)));
    }

    private static Dictionary<string, object?> PreviewInvoiceJson(HttpContext http, long userId, JsonElement? items, string currency)
    {
        var now = DateTimeOffset.UtcNow;
        int quantity = ItemQuantity(items);
        var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        return InvoiceJson(new Invoice
        {
            Id = snowflakes.Next(),
            SubscriptionId = SubscriptionId(userId),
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

    private sealed class Invoice
    {
        public required long Id { get; init; }
        public required long SubscriptionId { get; init; }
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

    private static readonly ConcurrentDictionary<long, List<Invoice>> InvoiceLedger = new();
    private static readonly object InvoiceGate = new();

    private static List<Invoice> UserInvoices(HttpContext http, long userId)
    {
        var list = InvoiceLedger.GetOrAdd(userId, _ => []);
        lock (InvoiceGate)
        {
            if (list.Count == 0) list.Add(SeedInvoice(http, userId));
        }
        return list;
    }

    private static Invoice SeedInvoice(HttpContext http, long userId)
    {
        var snowflakes = http.RequestServices.GetRequiredService<SpacebarSnowflake>();
        var now = DateTimeOffset.UtcNow;
        return new Invoice
        {
            Id = snowflakes.Next(),
            SubscriptionId = SubscriptionId(userId),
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
    private static Dictionary<string, object?> InvoiceJson(Invoice invoice) => new()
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
                ["subscription_plan_id"] = PlanId,
                ["subscription_plan_price"] = 0,
                ["discounts"] = Array.Empty<object>(),
                ["sku_id"] = SkuId,
                ["unit_price"] = new Dictionary<string, object?>
                {
                    ["currency"] = invoice.Currency,
                    ["amount"] = 0,
                    ["exponent"] = 2,
                },
            },
        },
        ["subscription_period_start"] = Timestamp(invoice.PeriodStart),
        ["subscription_period_end"] = Timestamp(invoice.PeriodEnd),
    };

    // docs: GET /users/@me/billing/subscriptions/{subscription.id}/invoices -> invoice list
    private static async Task<IResult> ListInvoices(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!IsLocalSubscription(http, user.Value)) return UnknownSubscription();
        Invoice[] invoices;
        var list = UserInvoices(http, user.Value);
        lock (InvoiceGate) invoices = list.ToArray();
        return Results.Json(invoices.Select(InvoiceJson).ToArray());
    }

    // docs: POST .../invoices/{subscription_invoice.id}/pay
    // JSON params: payment_source_id (required), payment_source_token?, currency?, return_url?
    // -> subscription object.
    private static async Task<IResult> PayInvoice(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!IsLocalSubscription(http, user.Value)) return UnknownSubscription();
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        if (!body.Value.TryGetProperty("payment_source_id", out _))
            return Invalid("payment_source_id: Required");
        if (!long.TryParse(RouteValue(http, "id2"), NumberStyles.None, CultureInfo.InvariantCulture, out long invoiceId))
            return UnknownInvoice();
        Invoice? invoice;
        var list = UserInvoices(http, user.Value);
        lock (InvoiceGate) invoice = list.FirstOrDefault(item => item.Id == invoiceId);
        if (invoice is null) return UnknownInvoice();
        lock (InvoiceGate) invoice.Status = 2; // PAID
        return Results.Json(SubscriptionJson(user.Value));
    }

    private static IResult UnknownInvoice() =>
        Results.Json(new { code = 10004, message = "Unknown Invoice" }, statusCode: 404);

    // ---- promotion reward ----------------------------------------------------------------------

    // docs: POST /users/@me/billing/subscriptions/{subscription.id}/promotion-reward ->
    // {eligible, reason, entitlement?}. No promotion campaign exists on this instance, so the
    // user is never eligible and no entitlement is granted.
    private static async Task<IResult> ClaimPromotionReward(HttpContext http)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (!IsLocalSubscription(http, user.Value)) return UnknownSubscription();
        return Results.Json(new { eligible = false, reason = "user_not_eligible_for_experiment" });
    }

    // ---- premium guild subscription slots -------------------------------------------------------

    // docs: GET /users/@me/guilds/premium/subscriptions/cooldown ->
    // {ends_at, limit, remaining}. A slot change (cancel/uncancel) starts a 7-day cooldown,
    // written to dbo.guild_boost_slots by GuildBoosts.
    private static async Task<IResult> PremiumCooldown(HttpContext http)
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
            ["ends_at"] = ends is DateTime until ? Timestamp(AccountSql.Utc(until)) : null,
            ["limit"] = limit,
            ["remaining"] = Math.Max(0, limit - active),
        });
    }

    // docs: POST .../subscription-slots/{id}/cancel|uncancel -> the slot object. GuildBoosts
    // performs the SQL update; this handler re-reads the row, returns the documented shape and
    // publishes the slot update (plus the applied-boosts update when a boost is attached).
    private static async Task<IResult> SetSlotCanceled(HttpContext http, bool canceled)
    {
        long? user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var outcome = await GuildBoosts.SetCanceled(http, canceled);
        if (outcome is not NoContent) return outcome;

        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        var ct = http.RequestAborted;
        await using var db = await database.OpenAsync(ct);
        if (!long.TryParse(RouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out long slotId))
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
            ["cooldown_ends_at"] = cooldown is DateTime until ? Timestamp(AccountSql.Utc(until)) : null,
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

    private static void Publish(HttpContext http, long userId, string name, object? data = null)
    {
        var payload = data ?? JsonSerializer.SerializeToElement<object?>(null);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(userId, name, payload);
    }

    private static string RouteValue(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    private static async Task<JsonElement?> Body(HttpContext http, bool required = false)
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

    private static IResult Invalid(string message) =>
        Results.Json(new { code = 50035, message }, statusCode: 400);

    // docs ^1^: only the plan_id field is required in a partial subscription item.
    private static bool ValidItems(JsonElement items)
    {
        if (items.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in items.EnumerateArray())
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("plan_id", out var plan) || plan.ValueKind != JsonValueKind.String)
                return false;
        return true;
    }

    private static int ItemQuantity(JsonElement? items)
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

    private static string Currency(JsonElement body) =>
        body.TryGetProperty("currency", out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { Length: > 0 } currency
            ? currency.ToLowerInvariant()
            : "usd";

    private static string? Text(JsonElement body, string key)
    {
        if (!body.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        return value.GetString();
    }
}
