// SPDX-License-Identifier: AGPL-3.0-or-later
// Promotions documentation gaps for https://docs.discord.food/resources/promotion
// (discord-userdoccers pages/resources/promotion.mdx, RouteHeader blocks).
//
// RouteHeader blocks on that page and where they are served:
//   GET    /outbound-promotions                      ClientCompatibility.cs (deprecated; [] fixture)
//   GET    /promotions                               StubCosmetics.cs ([] fixture)
//   GET    /bogo-promotions                          this file
//   GET    /users/@me/outbound-promotions/codes       StubCosmetics.cs ([] fixture)
//   POST   /outbound-promotions/{promotion.id}/claim this file (documented shape)
//
// A self-hosted instance has no promotion catalog, ad service or code-minting backend, so the
// list routes have nothing to return and keep the upstream discord-oss empty fixtures
// (promotions.ts and users/@me/outbound-promotions.ts answer []; outbound-promotions.ts is a
// TODO returning []). /bogo-promotions is the same list filtered to promotion_type 1 (BOGO),
// so it is empty for the same reason.
//
// Claiming is the one route with a documented response body, so it is served here: the
// MissingClientRoutes hub already owns the pattern behind auth (BillingMissing.cs answers
// {id, claimed, already_claimed, claimed_at, entitlement}), and Handle swaps the handler in the
// hub's dispatcher without duplicating the route or editing that file. The response is the
// documented Claimed Promotion object; the legacy keys stay because the missing-billing
// contract asserts claimed on this route. Codes are deterministic per (user, promotion) and
// claims last for the process lifetime, like the other in-memory billing fixtures.
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Spacebar.Server;

public static class PromotionDocGapsEndpoints
{
    public static void Map(WebApplication app)
    {
        // GET /bogo-promotions -- promotions.mdx List BOGO Promotions: the same promotion object
        // list as GET /promotions, filtered to promotion_type 1 (BOGO). Locale only selects the
        // localized text of a promotion, and there are none.
        var api = app.MapGroup("/api").AddEndpointFilter(InstanceEndpoints.RequireSession);
        api.MapGet("/bogo-promotions", () => Results.Json(Array.Empty<object>()));

        // POST /outbound-promotions/{promotion.id}/claim -- promotions.mdx Claim Promotion.
        MissingClientRoutes.Handle("/api/outbound-promotions/{id}/claim", Claim);
    }

    private static readonly ConcurrentDictionary<(long User, string Promotion), ClaimRecord> Claims = new();

    private sealed record ClaimRecord(string Code, DateTimeOffset ClaimedAt);

    private static async Task<IResult> Claim(HttpContext http)
    {
        var user = await MissingClientRoutes.User(http);
        if (user is null) return SpacebarHttp.Unauthenticated(http.Request);
        var id = http.Request.RouteValues.TryGetValue("id", out var value) ? value?.ToString() ?? "" : "";
        // The promotion id is a snowflake; anything else cannot name a promotion.
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return Results.Json(new { code = 10002, message = "Unknown Promotion" }, statusCode: 404);

        (long User, string Promotion) key = (user.Value, id);
        var now = DateTimeOffset.UtcNow;
        var fresh = new ClaimRecord(Code(key.User, key.Promotion), now);
        var added = Claims.TryAdd(key, fresh);
        var claim = added ? fresh : Claims[key];

        return Results.Json(new Dictionary<string, object?>
        {
            // Claimed Promotion Object (promotions.mdx): code, user_id, claimed_at, promotion.
            ["code"] = claim.Code,
            ["user_id"] = user.Value.ToString(CultureInfo.InvariantCulture),
            ["claimed_at"] = Stamp(claim.ClaimedAt),
            ["promotion"] = PromotionObject(id),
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
    private static Dictionary<string, object?> PromotionObject(string id)
    {
        var created = long.Parse(id, CultureInfo.InvariantCulture) >> 22;
        var start = DateTimeOffset.FromUnixTimeMilliseconds(1420070400000 + created);
        return new Dictionary<string, object?>
        {
            ["id"] = id,
            ["start_date"] = Stamp(start),
            ["end_date"] = Stamp(start.AddDays(90)),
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
    private static string Code(long user, string promotion)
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

    private static string Stamp(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
