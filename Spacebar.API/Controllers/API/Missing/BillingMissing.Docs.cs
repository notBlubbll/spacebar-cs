// SPDX-License-Identifier: AGPL-3.0-or-later
// Billing documentation gaps for https://docs.discord.food/resources/billing
// (discord-userdoccers pages/resources/billing.mdx, RouteHeader blocks), consolidated from
// Docs/BillingDocGaps.cs into Missing/BillingMissing.cs's partial. Provider-backed flows stay
// fixtures: this instance contacts no payment provider and charges nothing, and every account
// keeps the free-Nitro model (premium_type 2, fake payment source/subscription rows).
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{

    // ---- payment source creation -------------------------------------------------------------

    // docs: store_country ?string, allowed_payment_source_types array[integer],
    // allowed_billing_address_countries array[string]. No payment provider is configured, so the
    // creatable set is the card/wallet fixture the rest of the billing surface accepts.
    private static Task<IResult> PaymentSourceCreationContext(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            store_country = "US",
            allowed_payment_source_types = new[] { 1, 2, 11, 17 },
            allowed_billing_address_countries = new[] { "US" },
        }));

    // docs: POST {billing_address} -> {token}. The token is what Create Payment Source echoes
    // back as billing_address_token; nothing is sent to a validator.

    // ---- provider-backed checkout fixtures ----------------------------------------------------

    // docs: POST {regional_payment_element_source_types?} -> {client_secret}. No Stripe account is
    // configured; the secret is a local fixture the client can hold without a network round trip.
    private static async Task<IResult> StripeSetupIntent(HttpContext http)
    {
        var body = await BillingDocBody(http);
        if (body is null) return BillingDocInvalid("Expected a JSON object");
        if (body.Value.TryGetProperty("regional_payment_element_source_types", out var types) && types.ValueKind != JsonValueKind.Array)
            return BillingDocInvalid("regional_payment_element_source_types must be an array");
        return Results.Json(new { client_secret = "seti_free_nitro_" + Guid.NewGuid().ToString("N") + "_secret_" + Guid.NewGuid().ToString("N") });
    }

    // docs: POST {return_url?, cancel_url?} -> {token}; the client then opens
    // https://www.paypal.com/agreements/approve?nolegacy=1&ba_token={token}. No PayPal account is
    // configured, so the token is a local fixture and the approval page is never contacted.
    private static async Task<IResult> PaypalBillingAgreementToken(HttpContext http)
    {
        var body = await BillingDocBody(http);
        if (body is null) return BillingDocInvalid("Expected a JSON object");
        foreach (var name in new[] { "return_url", "cancel_url" })
            if (BillingDocText(body, name) is { Length: > 2048 })
                return BillingDocInvalid($"{name} must be 2048 characters or fewer");
        return Results.Json(new { token = "BA-" + Guid.NewGuid().ToString("N") });
    }

    // ---- popup bridge -------------------------------------------------------------------------

    // docs: POST /billing/popup-bridge/{payment_source.type} -> {state}. The canary client also
    // reads the bridge id and expects the popup to be complete immediately (there is no third-party
    // provider here), so both keys are served.
    private static Task<IResult> PopupBridge(HttpContext http) =>
        Task.FromResult(HttpMethods.IsPost(http.Request.Method)
            ? Results.Json(new { id = http.Request.RouteValues["id"]?.ToString(), state = "complete" })
            : MissingClientRoutes.MissingShape(http, "/api/billing/popup-bridge/{id}"));

    // docs: POST /billing/popup-bridge/{payment_source.type}/callback
    // {state, path, query?, insecure?} -> 204 and a Billing Popup Bridge Callback gateway event.
    private static async Task<IResult> PopupBridgeCallback(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        // GET is the redirect leg (.../callback/{state}/{response_type}); POST is the client callback.
        if (HttpMethods.IsGet(http.Request.Method))
            return Results.Json(new
            {
                ok = true,
                callback_id = BillingDocRouteValue(http, "id2"),
                result = BillingDocRouteValue(http, "id3"),
            });
        var body = await BillingDocBody(http);
        if (body is null) return BillingDocInvalid("Expected a JSON object");
        var state = BillingDocText(body, "state") ?? BillingDocRouteValue(http, "id");
        var path = BillingDocText(body, "path");
        var query = BillingDocQueryMap(body, "query");
        _ = BillingDocBool(body, "insecure");
        var data = new Dictionary<string, object?>
        {
            ["payment_source_type"] = int.TryParse(BillingDocRouteValue(http, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var type) ? type : null,
            ["state"] = state,
            ["path"] = path,
            ["query"] = query,
        };
        http.RequestServices.GetRequiredService<SpacebarEvents>()
            .PublishToUser(user.Value, "BILLING_POPUP_BRIDGE_CALLBACK", data);
        return Results.Json(new { ok = true });
    }

    // docs: POST {purchase_request_id?, sku_id?} -> {verified, sku_id, purchase_request_id}.
    // There is no store backend, so every locally plausible purchase verifies.
    private static async Task<IResult> VerifyPurchaseRequest(HttpContext http)
    {
        var body = await BillingDocBody(http);
        if (body is null) return BillingDocInvalid("Expected a JSON object");
        string sku = BillingDocText(body, "sku_id") ?? "";
        string request = BillingDocText(body, "purchase_request_id") ?? Guid.NewGuid().ToString("N");
        return Results.Json(new { verified = true, sku_id = sku, purchase_request_id = request });
    }

    // ---- pricing and offers -------------------------------------------------------------------

    // docs: GET -> {country_code, localized_pricing_promo ?object}. No localized promotion is
    // configured on this instance.
    private static Task<IResult> LocalizedPricingPromo(HttpContext http) =>
        Task.FromResult(Results.Json(new
        {
            country_code = "US",
            localized_pricing_promo = (object?)null,
        }));

    // Offers only exist for users the billing backend decides to entice. Every account here is
    // permanently Nitro, so the offer slots are present but empty; acknowledged trial offers are
    // kept per user in memory so the deprecated ack round trip stays consistent.
    private static readonly ConcurrentDictionary<long, (long TrialId, DateTimeOffset ExpiresAt)> TrialOffers = new();

    // docs: POST {payment_gateway?, offer_id?} ->
    // {user_trial_offer ?object, user_discount_offer ?object, user_discount ?object}
    private static async Task<IResult> UserOffer(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http) ?? 0;
        var body = await BillingDocBody(http);
        if (body is null) return BillingDocInvalid("Expected a JSON object");
        return Results.Json(new
        {
            user_trial_offer = CurrentTrialOffer(user),
            user_discount_offer = (object?)null,
            user_discount = (object?)null,
        });
    }

    // docs: POST {user_trial_offer_id?, user_discount_offer_id?} -> acknowledged offers
    private static async Task<IResult> AcknowledgeUserOffer(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http) ?? 0;
        var body = await BillingDocBody(http);
        if (body is null) return BillingDocInvalid("Expected a JSON object");
        if (BillingDocLong(body, "user_trial_offer_id") is { } trialId) AcknowledgeTrial(user, trialId);
        return Results.NoContent();
    }

    // docs: POST {user_discount_offer_id} -> array[applied user discount offer]
    private static async Task<IResult> RedeemUserOffer(HttpContext http)
    {
        var body = await BillingDocBody(http);
        if (body is null) return BillingDocInvalid("Expected a JSON object");
        return Results.Json(Array.Empty<object>());
    }

    // docs: GET/POST -> {offer} for a user in a non-renewing state. The fixture subscription is
    // active and never cancels, so there is nothing to retain.
    private static Task<IResult> ChurnUserOffer(HttpContext http) =>
        Task.FromResult(Results.Json(new { offer = (object?)null }));

    // docs (deprecated): GET -> user trial offer object, if any
    private static async Task<IResult> UserTrialOffer(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http) ?? 0;
        return Results.Json(CurrentTrialOffer(user));
    }

    // docs (deprecated): POST /{user_trial_offer.id}/ack -> acknowledged user trial offer
    private static async Task<IResult> AcknowledgeUserTrialOffer(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http) ?? 0;
        if (!long.TryParse(BillingDocRouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out var trialId))
            return BillingDocInvalid("BillingDocInvalid user trial offer id");
        AcknowledgeTrial(user, trialId);
        return Results.Json(TrialOfferJson(user, TrialOffers[user]));
    }

    // docs: GET -> {is_eligible?}. No premium checkout is in progress on this instance.
    private static Task<IResult> CheckoutRecovery(HttpContext http) =>
        Task.FromResult(Results.Json(new { is_eligible = false }));

    // docs: GET -> up to 3 partial user objects for premium friends. Affinity is a real-user
    // recommendation surface; without premium friends to recommend the list is empty.
    private static Task<IResult> NitroAffinity(HttpContext http) =>
        Task.FromResult(Results.Json(Array.Empty<object>()));

    // ---- offer helpers ------------------------------------------------------------------------

    private static void AcknowledgeTrial(long user, long trialId) =>
        TrialOffers[user] = (trialId, DateTimeOffset.UtcNow.AddDays(14));

    private static object? CurrentTrialOffer(long user) =>
        TrialOffers.TryGetValue(user, out var offer) ? TrialOfferJson(user, offer) : null;

    private static Dictionary<string, object?> TrialOfferJson(long user, (long TrialId, DateTimeOffset ExpiresAt) offer)
    {
        var id = offer.TrialId.ToString(CultureInfo.InvariantCulture);
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["user_id"] = user.ToString(CultureInfo.InvariantCulture),
            ["trial_id"] = id,
            ["subscription_trial"] = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["interval"] = 3,
                ["interval_count"] = 14,
                ["sku_id"] = "521847234246082599",
            },
            ["expires_at"] = offer.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        };
    }

    // ---- request helpers ----------------------------------------------------------------------

    private static string BillingDocRouteValue(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    private static async Task<JsonElement?> BillingDocBody(HttpContext http, bool required = false)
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

    private static IResult BillingDocInvalid(string message) =>
        Results.Json(new { code = 50035, message }, statusCode: 400);

    private static string? BillingDocText(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static long? BillingDocLong(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static bool BillingDocBool(JsonElement? body, string key, bool fallback = false)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback,
        };
    }

    private static Dictionary<string, string>? BillingDocQueryMap(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } text)
                map[property.Name] = text;
        return map;
    }

    // ------------------------------------------------------------------ payment.mdx

    // ---- purchase verification ----------------------------------------------------------------

    // docs: POST {token} -> 204, then a User Payment Client Add gateway event. There is no
    // verification-token store and no purchase client registry, so any non-empty token is
    // accepted: the event's purchase_token_hash is the SHA-256 of the submitted token (the
    // fixture treats it as the client token) and the client expires 60 days out, matching the
    // documented purchase-token lifetime.
    private static async Task<IResult> PaymentDocVerifyPurchaseRequest(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await PaymentDocBody(http, required: true);
        if (body is null) return PaymentDocInvalid("Expected a JSON object");
        var token = PaymentDocText(body, "token");
        if (token is null) return PaymentDocInvalid("token is required");

        var expires = DateTimeOffset.UtcNow.AddDays(60);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(user.Value, "USER_PAYMENT_CLIENT_ADD",
            new Dictionary<string, object?>
            {
                ["purchase_token_hash"] = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                ["expires_at"] = PaymentDocStamp(expires),
            });
        return Results.NoContent();
    }

    // docs: POST {purchase_token} (max 1024 characters) -> {}. No mail transport exists for
    // payment verification, so nothing is sent; the fixture only validates the documented body.
    private static async Task<IResult> PaymentDocResendPaymentVerification(HttpContext http)
    {
        var body = await PaymentDocBody(http, required: true);
        if (body is null) return PaymentDocInvalid("Expected a JSON object");
        var token = PaymentDocText(body, "purchase_token");
        if (token is null) return PaymentDocInvalid("purchase_token is required");
        if (token.Length > 1024) return PaymentDocInvalid("purchase_token must be 1024 characters or fewer");
        return Results.Json(new { });
    }

    // ---- payments ------------------------------------------------------------------------------

    // PaymentDocVoided payment ids and when they were voided. No payment table exists in this tree, so the
    // state is process-local.
    private static readonly ConcurrentDictionary<long, DateTimeOffset> PaymentDocVoided = new();

    // docs: GET -> payment object. Every snowflake names a synthetic payment; the id's embedded
    // timestamp is its created_at and nothing was charged, so the money fields are zero and the
    // sku/gateway/source optionals are absent. A payment reads as completed (status 1) until it
    // is voided, after which it reads as canceled (status 5).
    private static Task<IResult> PaymentDocGetPayment(HttpContext http) =>
        Task.FromResult(PaymentDocSnowflake(PaymentDocRouteValue(http, "id")) is { } id
            ? Results.Json(PaymentDocObject(id, PaymentDocVoided.TryGetValue(id, out var at) ? at : null))
            : PaymentDocUnknown());

    // docs: POST -> 204 and a Payment Update gateway event whose payload is the payment object.
    // The synthetic payment has no pending state to check, so void is idempotent and records
    // status 5 (CANCELED) the first time.
    private static async Task<IResult> PaymentDocVoidPayment(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (PaymentDocSnowflake(PaymentDocRouteValue(http, "id")) is not { } id) return PaymentDocUnknown();
        var voidedAt = PaymentDocVoided.GetOrAdd(id, _ => DateTimeOffset.UtcNow);
        http.RequestServices.GetRequiredService<SpacebarEvents>()
            .PublishToUser(user.Value, "PAYMENT_UPDATE", PaymentDocObject(id, voidedAt));
        return Results.NoContent();
    }

    // Payment object (payment.mdx Payment Structure). id, amount, tax, tax_inclusive, currency,
    // amount_refunded, description, status, created_at, flags and metadata are the required
    // fields; optional sku/gateway/source/subscription fields are omitted because the fake local
    // payment source has none.
    private static Dictionary<string, object?> PaymentDocObject(long id, DateTimeOffset? voidedAt) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["amount"] = 0,
        ["tax"] = 0,
        ["tax_inclusive"] = false,
        ["currency"] = "usd",
        ["amount_refunded"] = 0,
        ["description"] = "Nitro",
        ["status"] = voidedAt is null ? 1 : 5,
        ["created_at"] = PaymentDocStamp(PaymentDocCreatedAt(id)),
        ["flags"] = 0,
        ["metadata"] = new Dictionary<string, object?> { ["billing_error_code"] = null },
    };

    // ---- invoices ------------------------------------------------------------------------------

    // docs: GET ?payment_id=snowflake (mfa) -> {invoiceLink?, refundInvoiceLinks?}. No VAT
    // invoice is generated for a synthetic payment, so both optional links are absent.
    private static Task<IResult> PaymentDocInvoiceBreakdown(HttpContext http)
    {
        var paymentId = http.Request.Query.TryGetValue("payment_id", out var value) ? value.ToString() : null;
        if (string.IsNullOrEmpty(paymentId)) return Task.FromResult(PaymentDocInvalid("payment_id is required"));
        if (PaymentDocSnowflake(paymentId) is null) return Task.FromResult(PaymentDocInvalid("payment_id must be a snowflake"));
        return Task.FromResult(Results.Json(new { }));
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static IResult PaymentDocUnknown() =>
        Results.Json(new { code = 10004, message = "Unknown Payment" }, statusCode: 404);

    private static long? PaymentDocSnowflake(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    // Discord epoch plus the 42-bit millisecond timestamp a snowflake carries.
    private static DateTimeOffset PaymentDocCreatedAt(long id)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1420070400000 + (id >> 22));
        var now = DateTimeOffset.UtcNow;
        return at > now || at.Year < 2015 ? now.AddDays(-7) : at;
    }

    private static string PaymentDocStamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string PaymentDocRouteValue(HttpContext http, string name) =>
        http.Request.RouteValues.TryGetValue(name, out var value) ? value?.ToString() ?? "" : "";

    private static async Task<JsonElement?> PaymentDocBody(HttpContext http, bool required = false)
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

    private static IResult PaymentDocInvalid(string message) =>
        Results.Json(new { code = 50035, message }, statusCode: 400);

    private static string? PaymentDocText(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    // Registration entry points called from RegisterBillingMissing / RegisterUsersMissing.
    private static void RegisterBillingDocs()
    {
        // docs.discord.food billing.mdx popup bridge. The hub already maps these patterns.
        Handle("/api/billing/popup-bridge/{id}", PopupBridge);
        Handle("/api/billing/verify-purchase-request", VerifyPurchaseRequest);
        Handle("/api/store/email/resend-payment-verification", _ => Task.FromResult<IResult>(Results.Json(new { ok = true, sent = false })));
        Handle("/api/billing/popup-bridge/{id}/callback", PopupBridgeCallback);
    }

    private static void RegisterUserBillingDocs()
    {
        // docs.discord.food billing.mdx / payment.mdx user billing routes. The hub already maps
        // these patterns; the handlers replace the earlier empty shapes.
        Handle("/api/users/@me/billing/payment-source-creation-context", PaymentSourceCreationContext);
        Handle("/api/users/@me/billing/stripe/setup-intents", StripeSetupIntent);
        Handle("/api/users/@me/billing/paypal/billing-agreement-tokens", PaypalBillingAgreementToken);
        Handle("/api/users/@me/billing/localized-pricing-promo", LocalizedPricingPromo);
        Handle("/api/users/@me/billing/user-offer", UserOffer);
        Handle("/api/users/@me/billing/user-offer/ack", AcknowledgeUserOffer);
        Handle("/api/users/@me/billing/user-offer/redeem", RedeemUserOffer);
        Handle("/api/users/@me/billing/churn-user-offer", ChurnUserOffer);
        Handle("/api/users/@me/billing/user-trial-offer", UserTrialOffer);
        Handle("/api/users/@me/billing/user-trial-offer/{id}/ack", AcknowledgeUserTrialOffer);
        Handle("/api/users/@me/billing/checkout-recovery", CheckoutRecovery);
        Handle("/api/users/@me/billing/nitro-affinity", NitroAffinity);
        // payment.mdx: payment detail, void and invoice breakdown.
        Handle("/api/users/@me/billing/payments/{id}", PaymentDocGetPayment);
        Handle("/api/users/@me/billing/payments/{id}/void", PaymentDocVoidPayment);
        Handle("/api/users/@me/billing/invoice/breakdown", PaymentDocInvoiceBreakdown);
    }
}
