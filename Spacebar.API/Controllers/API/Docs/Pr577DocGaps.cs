// SPDX-License-Identifier: AGPL-3.0-or-later
// Documentation gaps from discord-userdoccers PR #577 ("Update Billing Docs"), covering the
// RouteHeader blocks it adds that nothing else in this tree serves:
//   POST /users/@me/billing/stripe/payment-elements/setup-intents  (billing.mdx)
//   POST /users/@me/billing/invoice                                (payment.mdx)
//
// The PR's other route additions - GET .../billing/subscriptions/{subscription.id}/eligible-users,
// POST .../subscriptions/{subscription.id}/invites, GET .../subscriptions/{subscription.id}/members,
// PATCH/DELETE .../members/{user.id}/invite and DELETE .../members/{user.id} - are already
// implemented by Docs/Pr595DocGaps.cs (docs PR 595 landed first), so they are not duplicated here.
//
// The remaining PR changes are optional shape additions, so the existing fixtures stay valid
// without editing another controller: billing address email?, payment source type 20 (PIX), the
// FAILED_ADDRESS payment source flag, the location?/default? params on Create Payment Source
// (served by UserClientEndpoints), and the subscription object's pause_ends_at?, pause_reason?,
// eligible_payment_gateways? and price_change? (owned by SubscriptionDocGaps.cs). The enums and
// structures with no local producer (subscription pause reason, price change mode) are
// documentation-only.
//
// The canary hub (Extras/MissingClientRoutes.cs) already registers both patterns for every
// method behind auth, so Handle() replaces its empty stubs with the documented shape without
// duplicating a route or editing the hub. There is no Stripe account and no payment provider on
// this instance: the client secret is a local fixture and the invoice PDF is generated locally.
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Spacebar.Server;

internal static class Pr577DocGapsEndpoints
{
    internal static void Map(WebApplication app)
    {
        // POST /users/@me/billing/stripe/payment-elements/setup-intents
        MissingClientRoutes.Handle("/api/users/@me/billing/stripe/payment-elements/setup-intents", PaymentElementsSetupIntent);
        // POST /users/@me/billing/invoice
        MissingClientRoutes.Handle("/api/users/@me/billing/invoice", InvoicePdf);
    }

    // ---- stripe payment elements ---------------------------------------------------------------

    // docs: POST -> {client_secret, custom_payment_methods: array[stripe custom payment method
    // {custom_payment_method_id, payment_source_type}]}. No Stripe account is configured, so the
    // secret is a local fixture and no custom payment method can be materialised.
    private static async Task<IResult> PaymentElementsSetupIntent(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/stripe/payment-elements/setup-intents";
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        if (await Body(http) is null) return Invalid("Expected a JSON object");
        return Results.Json(new
        {
            client_secret = "seti_" + Guid.NewGuid().ToString("N") + "_secret_" + Guid.NewGuid().ToString("N"),
            custom_payment_methods = Array.Empty<object>(),
        });
    }

    // ---- invoice PDF ---------------------------------------------------------------------------

    // docs: POST {payment_id: snowflake, billing_address_override?: billing address object} ->
    // "a base64-encoded PDF string". The body is the JSON string so a client can read it with
    // response.json() and feed the value to a data: URL. Every snowflake names a synthetic payment
    // (payment.mdx has no payment table either), so the PDF only echoes the id and the override.
    private static async Task<IResult> InvoicePdf(HttpContext http)
    {
        const string pattern = "/api/users/@me/billing/invoice";
        if (!HttpMethods.IsPost(http.Request.Method)) return MissingClientRoutes.MissingShape(http, pattern);
        var body = await Body(http, required: true);
        if (body is null) return Invalid("Expected a JSON object");
        if (SnowflakeField(body, "payment_id") is not { } paymentId)
            return Invalid("payment_id: Value must be a snowflake");
        if (!AddressLines(body.Value, out var address, out var error)) return Invalid(error!);
        return Results.Json(Convert.ToBase64String(InvoicePdfBytes(paymentId, address)));
    }

    // A billing address (billing.mdx Billing Address Structure) only needs to be renderable:
    // line_1, name, city and country are required, line_2/postal_code/state/email are optional.
    private static bool AddressLines(JsonElement body, out List<string> lines, out string? error)
    {
        lines = [];
        error = null;
        if (!body.TryGetProperty("billing_address_override", out var address) || address.ValueKind == JsonValueKind.Null)
            return true;
        if (address.ValueKind != JsonValueKind.Object)
        {
            error = "billing_address_override: Expected an object";
            return false;
        }
        foreach (var required in new[] { "line_1", "name", "city", "country" })
            if (!address.TryGetProperty(required, out var value) || value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString()))
            {
                error = $"billing_address_override.{required}: This field is required";
                return false;
            }
        foreach (var optional in new[] { "line_2", "postal_code", "state", "email" })
            if (address.TryGetProperty(optional, out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                error = $"billing_address_override.{optional}: Expected a string";
                return false;
            }
        foreach (var field in new[] { "name", "line_1", "line_2", "city", "state", "postal_code", "country", "email" })
            if (address.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
                value.GetString() is { Length: > 0 } text)
                lines.Add(text);
        return true;
    }

    private static byte[] InvoicePdfBytes(long paymentId, IReadOnlyList<string> address)
    {
        var lines = new List<string> { "Discord Invoice", "Payment: " + AccountSql.Id(paymentId) };
        lines.AddRange(address);
        var content = new StringBuilder("BT /F1 12 Tf 72 720 Td 16 TL\n");
        foreach (var line in lines) content.Append('(').Append(PdfText(line)).Append(") Tj T*\n");
        content.Append("ET");
        string stream = content.ToString();

        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            $"<< /Length {Encoding.ASCII.GetByteCount(stream)} >>\nstream\n{stream}\nendstream",
        };

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Length; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(pdf.ToString()));
            pdf.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        int xref = Encoding.ASCII.GetByteCount(pdf.ToString());
        pdf.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (int offset in offsets) pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(objects.Length + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    // PDF literal strings escape backslash and parentheses; the content is ASCII text.
    private static string PdfText(string text)
    {
        var ascii = new string(text.Select(c => c is >= ' ' and <= '~' ? c : '?').ToArray());
        return ascii.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static long? Snowflake(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0 ? id : null;

    private static long? SnowflakeField(JsonElement? body, string key)
    {
        if (body is not JsonElement obj || !obj.TryGetProperty(key, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => Snowflake(value.GetString()),
            JsonValueKind.Number when value.TryGetInt64(out long id) && id > 0 => id,
            _ => null,
        };
    }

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
}
