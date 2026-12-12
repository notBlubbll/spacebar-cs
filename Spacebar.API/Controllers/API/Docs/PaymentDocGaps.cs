// SPDX-License-Identifier: AGPL-3.0-or-later
// Payment documentation gaps for https://docs.discord.food/resources/payment
// (discord-userdoccers pages/resources/payment.mdx, RouteHeader blocks).
//
// RouteHeader blocks on that page and where they are served:
//   POST /billing/verify-purchase-request              this file (documented 204)
//   POST /store/email/resend-payment-verification       this file (documented {})
//   GET  /users/@me/billing/payments                    UserClientEndpoints.cs (fake payment list)
//   GET  /users/@me/billing/payments/{payment.id}       this file (documented payment object)
//   POST /users/@me/billing/payments/{payment.id}/void  this file (204 + Payment Update)
//   GET  /users/@me/billing/invoice/breakdown           this file (documented invoice links shape)
//
// The canary billing hub (Extras/MissingClientRoutes.cs) already registers these patterns for
// every method behind auth, and its dispatcher resolves the handler per request, so
// MissingClientRoutes.Handle(...) replaces the hub fixture without duplicating a route or editing
// another controller. The local payment source stays the fake payment-source.json fixture from
// UserClientEndpoints: no payment provider is contacted, nothing is charged, and payments are
// synthetic objects derived from their snowflake id. Void state lives in memory for the process
// lifetime, like the other billing fixtures.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

public static class PaymentDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // POST /billing/verify-purchase-request -- payment.mdx Verify Purchase Request.
        MissingClientRoutes.Handle("/api/billing/verify-purchase-request", VerifyPurchaseRequest);

        // POST /store/email/resend-payment-verification -- payment.mdx Resend Payment Verification Email.
        MissingClientRoutes.Handle("/api/store/email/resend-payment-verification", ResendPaymentVerification);

        // GET /users/@me/billing/payments/{payment.id} -- payment.mdx Get Payment.
        MissingClientRoutes.Handle("/api/users/@me/billing/payments/{id}", GetPayment);

        // POST /users/@me/billing/payments/{payment.id}/void -- payment.mdx Void Payment.
        MissingClientRoutes.Handle("/api/users/@me/billing/payments/{id}/void", VoidPayment);

        // GET /users/@me/billing/invoice/breakdown -- payment.mdx Get Payment Invoice Breakdown.
        // The page marks this route mfa; sessions in this tree carry no per-request MFA challenge,
        // so the hub's session requirement is the only gate (as with the other mfa-marked gaps).
        MissingClientRoutes.Handle("/api/users/@me/billing/invoice/breakdown", InvoiceBreakdown);
    }

    // ---- purchase verification ----------------------------------------------------------------

    // docs: POST {token} -> 204, then a User Payment Client Add gateway event. There is no
    // verification-token store and no purchase client registry, so any non-empty token is
    // accepted: the event's purchase_token_hash is the SHA-256 of the submitted token (the
    // fixture treats it as the client token) and the client expires 60 days out, matching the
    // documented purchase-token lifetime.
    private static async Task<IResult> VerifyPurchaseRequest(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        var token = Text(body, "token");
        if (token is null) return Invalid("token is required");

        var expires = DateTimeOffset.UtcNow.AddDays(60);
        http.RequestServices.GetRequiredService<SpacebarEvents>().PublishToUser(user.Value, "USER_PAYMENT_CLIENT_ADD",
            new Dictionary<string, object?>
            {
                ["purchase_token_hash"] = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
                ["expires_at"] = Stamp(expires),
            });
        return Results.NoContent();
    }

    // docs: POST {purchase_token} (max 1024 characters) -> {}. No mail transport exists for
    // payment verification, so nothing is sent; the fixture only validates the documented body.
    private static async Task<IResult> ResendPaymentVerification(HttpContext http)
    {
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        var token = Text(body, "purchase_token");
        if (token is null) return Invalid("purchase_token is required");
        if (token.Length > 1024) return Invalid("purchase_token must be 1024 characters or fewer");
        return Results.Json(new { });
    }

    // ---- payments ------------------------------------------------------------------------------

    // Voided payment ids and when they were voided. No payment table exists in this tree, so the
    // state is process-local.
    private static readonly ConcurrentDictionary<long, DateTimeOffset> Voided = new();

    // docs: GET -> payment object. Every snowflake names a synthetic payment; the id's embedded
    // timestamp is its created_at and nothing was charged, so the money fields are zero and the
    // sku/gateway/source optionals are absent. A payment reads as completed (status 1) until it
    // is voided, after which it reads as canceled (status 5).
    private static Task<IResult> GetPayment(HttpContext http) =>
        Task.FromResult(Snowflake(RouteValue(http, "id")) is { } id
            ? Results.Json(PaymentObject(id, Voided.TryGetValue(id, out var at) ? at : null))
            : UnknownPayment());

    // docs: POST -> 204 and a Payment Update gateway event whose payload is the payment object.
    // The synthetic payment has no pending state to check, so void is idempotent and records
    // status 5 (CANCELED) the first time.
    private static async Task<IResult> VoidPayment(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        if (Snowflake(RouteValue(http, "id")) is not { } id) return UnknownPayment();
        var voidedAt = Voided.GetOrAdd(id, _ => DateTimeOffset.UtcNow);
        http.RequestServices.GetRequiredService<SpacebarEvents>()
            .PublishToUser(user.Value, "PAYMENT_UPDATE", PaymentObject(id, voidedAt));
        return Results.NoContent();
    }

    // Payment object (payment.mdx Payment Structure). id, amount, tax, tax_inclusive, currency,
    // amount_refunded, description, status, created_at, flags and metadata are the required
    // fields; optional sku/gateway/source/subscription fields are omitted because the fake local
    // payment source has none.
    private static Dictionary<string, object?> PaymentObject(long id, DateTimeOffset? voidedAt) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["amount"] = 0,
        ["tax"] = 0,
        ["tax_inclusive"] = false,
        ["currency"] = "usd",
        ["amount_refunded"] = 0,
        ["description"] = "Nitro",
        ["status"] = voidedAt is null ? 1 : 5,
        ["created_at"] = Stamp(CreatedAt(id)),
        ["flags"] = 0,
        ["metadata"] = new Dictionary<string, object?> { ["billing_error_code"] = null },
    };

    // ---- invoices ------------------------------------------------------------------------------

    // docs: GET ?payment_id=snowflake (mfa) -> {invoiceLink?, refundInvoiceLinks?}. No VAT
    // invoice is generated for a synthetic payment, so both optional links are absent.
    private static Task<IResult> InvoiceBreakdown(HttpContext http)
    {
        var paymentId = http.Request.Query.TryGetValue("payment_id", out var value) ? value.ToString() : null;
        if (string.IsNullOrEmpty(paymentId)) return Task.FromResult(Invalid("payment_id is required"));
        if (Snowflake(paymentId) is null) return Task.FromResult(Invalid("payment_id must be a snowflake"));
        return Task.FromResult(Results.Json(new { }));
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static IResult UnknownPayment() =>
        Results.Json(new { code = 10004, message = "Unknown Payment" }, statusCode: 404);

    private static long? Snowflake(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    // Discord epoch plus the 42-bit millisecond timestamp a snowflake carries.
    private static DateTimeOffset CreatedAt(long id)
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1420070400000 + (id >> 22));
        var now = DateTimeOffset.UtcNow;
        return at > now || at.Year < 2015 ? now.AddDays(-7) : at;
    }

    private static string Stamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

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
}
