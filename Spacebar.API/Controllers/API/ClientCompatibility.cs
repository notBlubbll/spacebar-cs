using System.Data;
using System.Globalization;
using System.Text.Json;

namespace Spacebar.Server;

internal static class ClientCompatibility
{
    public static void MapClientCompatibility(this WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);
        api.MapGet("/outbound-promotions", () => Array.Empty<object>());
        api.MapPost("/warp/license", () => Results.NoContent());
        api.MapGet("/partners/{guildId}/requirements", (string guildId) => new
        {
            guild_id = guildId, safe_environment = true, healthy = true, health_score_pending = false,
            size = true, nsfw_properties = new { }, @protected = true, sufficient = true,
            sufficient_without_grace_period = true, valid_rules_channel = true, retention_healthy = true,
            engagement_healthy = true, age = true, minimum_age = 0, minimum_size = 0,
            health_score = new { avg_nonnew_participators = 0, avg_nonnew_communicators = 0,
                num_intentful_joiners = 0, perc_ret_w1_intentful = 0 }
        });
        api.MapPost("/hub-waitlist/signup", (JsonElement body, HttpContext http) =>
        {
            if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("email", out var email) || email.ValueKind != JsonValueKind.String ||
                !body.TryGetProperty("school", out var school) || school.ValueKind != JsonValueKind.String)
                return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });
            var address = email.GetString()!;
            var result = new Dictionary<string, object?> { ["email"] = address, ["school"] = school.GetString(), ["user_id"] = UserId(http).ToString(CultureInfo.InvariantCulture) };
            var parts = address.Split('@');
            if (parts.Length > 1) result["email_domain"] = parts[1];
            return Results.Ok(result);
        });
        // Account standing (/safety-hub/@me, /safety-hub/suspended/@me) moved to Protocol/StandingAndAppeals.cs,
        // which returns the user's real violations and appeals instead of an empty list.

        // These particular upstream routes intentionally return fixed fixtures, including the legacy nested plan arrays.
        using var stream = typeof(ClientCompatibility).Assembly.GetManifestResourceStream("Spacebar.Server.API.Resources.Assets.store.json")
            ?? throw new InvalidDataException("Missing upstream store fixtures.");
        var store = JsonSerializer.Deserialize<JsonElement>(stream);
        api.MapGet("/store/published-listings/skus/{skuId}", () => store.GetProperty("skuListing"));
        api.MapGet("/store/published-listings/applications/{applicationId}", () => store.GetProperty("applicationListing"));
        api.MapGet("/store/published-listings/applications/{applicationId}/subscription-plans", () => store.GetProperty("applicationPlans"));
        // skus/#sku_id/subscription-plans.ts: res.sendStatus(404) for an unknown SKU, which is
        // Express's text/plain "Not Found" body, not an empty response.
        api.MapGet("/store/published-listings/skus/{skuId}/subscription-plans", (string skuId) =>
            store.GetProperty("skuPlans").TryGetProperty(skuId, out var plans) ? Results.Ok(plans) : Results.Text("Not Found", statusCode: 404));
    }

    internal static readonly object AuthenticatedUser = new();
    internal static long UserId(HttpContext http) => (long)http.Items[AuthenticatedUser]!;
}
