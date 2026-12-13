// SPDX-License-Identifier: AGPL-3.0-or-later
// Billing documentation gaps for https://docs.discord.food/resources/billing
// (pages/resources/billing.mdx), consolidated from Docs/BillingDocGaps.cs. The literal
// POST /billing/payment-sources/validate-billing-address is absent from the canary hub's
// pattern list (the native payment-sources controller only maps GET/PATCH/DELETE on
// /{paymentSourceId}), so it is owned here next to the other payment-source routes.
using System.Text.Json;

namespace Spacebar.Server;

internal static partial class UserClientEndpoints
{
    private static void MapBillingDocRoutes(RouteGroupBuilder users)
    {
        // docs: POST {billing_address} -> {token}. The token is what Create Payment Source echoes
        // back as billing_address_token; nothing is sent to a validator.
        // Explicit delegate cast: a bare method group binds to RequestDelegate, which discards
        // the Task<IResult> and answers 200 with an empty body (ASP0016).
        users.MapPost("/billing/payment-sources/validate-billing-address", (Func<HttpContext, Task<IResult>>)ValidateBillingAddress);
    }

    private static async Task<IResult> ValidateBillingAddress(HttpContext http)
    {
        JsonElement body;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return InvalidBillingAddress("Expected a JSON object");
            body = document.RootElement.Clone();
        }
        catch (JsonException) { return InvalidBillingAddress("Expected a JSON object"); }
        if (body.TryGetProperty("billing_address", out var address) && address.ValueKind != JsonValueKind.Object)
            return InvalidBillingAddress("billing_address must be an object");
        return Results.Json(new { token = "ba_" + Guid.NewGuid().ToString("N") });
    }

    private static IResult InvalidBillingAddress(string message) =>
        Results.Json(new { code = 50035, message }, statusCode: 400);
}
