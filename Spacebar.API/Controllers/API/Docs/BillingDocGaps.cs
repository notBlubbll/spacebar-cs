// SPDX-License-Identifier: AGPL-3.0-or-later
// Billing documentation gaps for https://docs.discord.food/resources/billing
// (discord-userdoccers pages/resources/billing.mdx, RouteHeader blocks).
//
// The canary billing hub (Extras/MissingClientRoutes.cs and Missing/BillingMissing.cs) already
// registers these patterns for every method behind auth. Its dispatcher resolves the handler per
// request, so re-registering a pattern here replaces the hub's empty stub with the documented
// shape without editing the hub or any other controller. Provider-backed flows stay fixtures:
// this instance contacts no payment provider and charges nothing, and every account keeps the
// free-Nitro model (premium_type 2, fake payment source/subscription rows).
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

public static class BillingDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // GET /users/@me/billing/payment-source-creation-context
        MissingClientRoutes.Handle("/api/users/@me/billing/payment-source-creation-context", PaymentSourceCreationContext);
        // POST /users/@me/billing/stripe/setup-intents
        MissingClientRoutes.Handle("/api/users/@me/billing/stripe/setup-intents", StripeSetupIntent);
        // POST /users/@me/billing/paypal/billing-agreement-tokens
        MissingClientRoutes.Handle("/api/users/@me/billing/paypal/billing-agreement-tokens", PaypalBillingAgreementToken);
        // POST /billing/popup-bridge/{payment_source.type}
        MissingClientRoutes.Handle("/api/billing/popup-bridge/{id}", PopupBridge);
        // POST /billing/popup-bridge/{payment_source.type}/callback
        MissingClientRoutes.Handle("/api/billing/popup-bridge/{id}/callback", PopupBridgeCallback);
        // GET /users/@me/billing/localized-pricing-promo
        MissingClientRoutes.Handle("/api/users/@me/billing/localized-pricing-promo", LocalizedPricingPromo);
        // POST /users/@me/billing/user-offer
        MissingClientRoutes.Handle("/api/users/@me/billing/user-offer", UserOffer);
        // POST /users/@me/billing/user-offer/ack
        MissingClientRoutes.Handle("/api/users/@me/billing/user-offer/ack", AcknowledgeUserOffer);
        // POST /users/@me/billing/user-offer/redeem
        MissingClientRoutes.Handle("/api/users/@me/billing/user-offer/redeem", RedeemUserOffer);
        // GET and POST /users/@me/billing/churn-user-offer
        MissingClientRoutes.Handle("/api/users/@me/billing/churn-user-offer", ChurnUserOffer);
        // GET /users/@me/billing/user-trial-offer (deprecated)
        MissingClientRoutes.Handle("/api/users/@me/billing/user-trial-offer", UserTrialOffer);
        // POST /users/@me/billing/user-trial-offer/{user_trial_offer.id}/ack (deprecated)
        MissingClientRoutes.Handle("/api/users/@me/billing/user-trial-offer/{id}/ack", AcknowledgeUserTrialOffer);
        // GET /users/@me/billing/checkout-recovery
        MissingClientRoutes.Handle("/api/users/@me/billing/checkout-recovery", CheckoutRecovery);
        // GET /users/@me/billing/nitro-affinity
        MissingClientRoutes.Handle("/api/users/@me/billing/nitro-affinity", NitroAffinity);

        // POST /users/@me/billing/payment-sources/validate-billing-address. This literal route is
        // absent from the hub's pattern list (the native payment-sources controller only maps
        // GET/PATCH/DELETE on /{paymentSourceId}), so map it here.
        var users = app.MapGroup("/api/users/@me").AddEndpointFilter(InstanceEndpoints.RequireSession);
        users.MapPost("/billing/payment-sources/validate-billing-address", (Func<HttpContext, Task<IResult>>)ValidateBillingAddress);
    }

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
    private static async Task<IResult> ValidateBillingAddress(HttpContext http)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        if (body.Value.TryGetProperty("billing_address", out var address) && address.ValueKind != JsonValueKind.Object)
            return Invalid("billing_address must be an object");
        return Results.Json(new { token = "ba_" + Guid.NewGuid().ToString("N") });
    }

    // ---- provider-backed checkout fixtures ----------------------------------------------------

    // docs: POST {regional_payment_element_source_types?} -> {client_secret}. No Stripe account is
    // configured; the secret is a local fixture the client can hold without a network round trip.
    private static async Task<IResult> StripeSetupIntent(HttpContext http)
    {
        var body = await Body(http);
        if (body is null) return Invalid("Expected a JSON object");
        if (body.Value.TryGetProperty("regional_payment_element_source_types", out var types) && types.ValueKind != JsonValueKind.Array)
            return Invalid("regional_payment_element_source_types must be an array");
        return Results.Json(new { client_secret = "seti_free_nitro_" + Guid.NewGuid().ToString("N") + "_secret_" + Guid.NewGuid().ToString("N") });
    }

    // docs: POST {return_url?, cancel_url?} -> {token}; the client then opens
    // https://www.paypal.com/agreements/approve?nolegacy=1&ba_token={token}. No PayPal account is
    // configured, so the token is a local fixture and the approval page is never contacted.
    private static async Task<IResult> PaypalBillingAgreementToken(HttpContext http)
    {
        var body = await Body(http);
        if (body is null) return Invalid("Expected a JSON object");
        foreach (var name in new[] { "return_url", "cancel_url" })
            if (Text(body, name) is { Length: > 2048 })
                return Invalid($"{name} must be 2048 characters or fewer");
        return Results.Json(new { token = "BA-" + Guid.NewGuid().ToString("N") });
    }

    // ---- popup bridge -------------------------------------------------------------------------

    // docs: POST /billing/popup-bridge/{payment_source.type} -> {state}. The state is the unique
    // identifier the client passes back to the callback below.
    private static Task<IResult> PopupBridge(HttpContext http) =>
        Task.FromResult(HttpMethods.IsPost(http.Request.Method)
            ? Results.Json(new { state = Guid.NewGuid().ToString("N") })
            : MissingClientRoutes.MissingShape(http, "/api/billing/popup-bridge/{id}"));

    // docs: POST /billing/popup-bridge/{payment_source.type}/callback
    // {state, path, query?, insecure?} -> 204 and a Billing Popup Bridge Callback gateway event.
    private static async Task<IResult> PopupBridgeCallback(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        var state = Text(body, "state");
        if (state is null) return Invalid("state is required");
        var path = Text(body, "path");
        if (path is null) return Invalid("path is required");
        var query = QueryMap(body, "query");
        _ = Bool(body, "insecure");
        var data = new Dictionary<string, object?>
        {
            ["payment_source_type"] = int.TryParse(RouteValue(http, "id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var type) ? type : null,
            ["state"] = state,
            ["path"] = path,
            ["query"] = query,
        };
        http.RequestServices.GetRequiredService<SpacebarEvents>()
            .PublishToUser(user.Value, "BILLING_POPUP_BRIDGE_CALLBACK", data);
        return Results.NoContent();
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
        var body = await Body(http);
        if (body is null) return Invalid("Expected a JSON object");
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
        var body = await Body(http);
        if (body is null) return Invalid("Expected a JSON object");
        if (Long(body, "user_trial_offer_id") is { } trialId) AcknowledgeTrial(user, trialId);
        return Results.Json(new
        {
            user_trial_offer = CurrentTrialOffer(user),
            user_discount_offer = (object?)null,
            user_discount = (object?)null,
        });
    }

    // docs: POST {user_discount_offer_id} -> array[applied user discount offer]
    private static async Task<IResult> RedeemUserOffer(HttpContext http)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        if (Long(body, "user_discount_offer_id") is null) return Invalid("user_discount_offer_id is required");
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
        if (!long.TryParse(RouteValue(http, "id"), NumberStyles.None, CultureInfo.InvariantCulture, out var trialId))
            return Invalid("Invalid user trial offer id");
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

    private static string? Text(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static long? Long(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static bool Bool(JsonElement? body, string key, bool fallback = false)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback,
        };
    }

    private static Dictionary<string, string>? QueryMap(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (property.Value.ValueKind == JsonValueKind.String && property.Value.GetString() is { } text)
                map[property.Name] = text;
        return map;
    }
}