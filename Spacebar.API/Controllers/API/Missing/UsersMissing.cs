// SPDX-License-Identifier: AGPL-3.0-or-later
// Specific handlers for the canary-client "users" route batch. The generic hub in
// Extras/MissingClientRoutes.cs already registers every pattern for all methods behind auth;
// this partial gives the high-value routes the method and shape the client expects, using the
// Gravecord call sites and the xHyroM route table in Test/Spacebar.Server/fixtures. Routes
// that need a payment, AI, ads, phone, captcha or age-verification provider return a
// deliberately empty shape and are recorded as unverified in
// Test/Spacebar.Server/contracts/missing_users_contract.py.
using System.Text.Json;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    private static Func<HttpContext, Task<IResult>> UsersAuth(Func<HttpContext, Task<IResult>> handler) =>
        async http => await User(http) is null
            ? SpacebarHttp.Unauthenticated(http.Request)
            : await handler(http);

    private static void UsersJson(string pattern, object shape) =>
        Handle(pattern, UsersAuth(_ => Task.FromResult(Results.Json(shape))));

    private static void UsersJsonOrNoContent(string pattern, object shape) =>
        Handle(pattern, UsersAuth(http => Task.FromResult(
            HttpMethods.IsDelete(http.Request.Method) ? Results.NoContent() : Results.Json(shape))));

    private static void UsersNoContent(string pattern) =>
        Handle(pattern, UsersAuth(_ => Task.FromResult(Results.NoContent())));

    /// <summary>Answers one method with a shape and every other method with the hub default.</summary>
    private static void UsersOn(string pattern, string method, Func<IResult> action) =>
        Handle(pattern, UsersAuth(http => Task.FromResult(
            string.Equals(http.Request.Method, method, StringComparison.OrdinalIgnoreCase)
                ? action()
                : MissingShape(http, pattern))));

    /// <summary>Method-aware handler; a null answer falls back to the hub default.</summary>
    private static void UsersByMethod(string pattern, Func<string, IResult?> action) =>
        Handle(pattern, UsersAuth(http => Task.FromResult(action(http.Request.Method) ?? MissingShape(http, pattern))));

    static partial void RegisterUsersMissing()
    {
        // ---- achievements --------------------------------------------------------------------
        // Gravecord orb_wallet.rs: GET list, POST claim, POST unread-ack; shop.rs reads
        // has_unread_new_achievement / has_unclaimed_achievements from unread-state.
        UsersJson("/api/users/@me/achievements/list", new
        {
            achievements = System.Array.Empty<object>(),
            claimed_achievements = System.Array.Empty<object>()
        });
        UsersNoContent("/api/users/@me/achievements/{id}/claim");
        UsersNoContent("/api/users/@me/achievements/unread-ack");
        UsersJson("/api/users/@me/achievements/unread-state", new
        {
            has_unread_new_achievement = false,
            has_unclaimed_achievements = false
        });

        // ---- library --------------------------------------------------------------------------
        // Gravecord library.rs: PATCH /library/{app}/{branch} writes {flags}; LIBRARY_APPLICATION_DELETE
        // is the DELETE on the application, installed is a POST.
        UsersByMethod("/api/users/@me/library/{id}", method =>
            HttpMethods.IsDelete(method) ? Results.NoContent() : Results.Json(new { }));
        UsersByMethod("/api/users/@me/library/{id}/{id2}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersByMethod("/api/users/@me/library/{id}/{id2}/installed", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { installed = false }) : Results.NoContent());

        // ---- video-filter assets --------------------------------------------------------------
        // Gravecord voice_camera/background.rs lists type-0 background assets.
        UsersJson("/api/users/@me/video-filters/assets", System.Array.Empty<object>());
        UsersByMethod("/api/users/@me/video-filters/assets/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersNoContent("/api/users/@me/video-filters/assets/{id}/last-used");

        // ---- affinities -----------------------------------------------------------------------
        // Gravecord implicit_relationships.rs reads rows with other_user_id/communication_rank.
        UsersJson("/api/users/@me/affinities/channels", System.Array.Empty<object>());
        UsersJson("/api/users/@me/affinities/v2/channels", System.Array.Empty<object>());
        UsersJson("/api/users/@me/affinities/v2/users", System.Array.Empty<object>());

        // ---- notification center --------------------------------------------------------------
        UsersByMethod("/api/users/@me/notification-center/items/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersNoContent("/api/users/@me/notification-center/items/{id}/ack");
        UsersNoContent("/api/users/@me/notification-center/items/bulk-ack");

        // ---- notification settings ------------------------------------------------------------
        UsersJson("/api/users/@me/notification-settings/declarative", new { });
        UsersJson("/api/users/@me/notification-settings/muted-games", System.Array.Empty<object>());
        UsersByMethod("/api/users/@me/notification-settings/muted-games/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersByMethod("/api/users/@me/notification-settings/snapshots", method =>
            HttpMethods.IsGet(method) ? Results.Json(System.Array.Empty<object>()) : Results.NoContent());
        UsersByMethod("/api/users/@me/notification-settings/snapshots/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersNoContent("/api/users/@me/notification-settings/snapshots/{id}/restore-guilds");

        // ---- game notification settings -------------------------------------------------------
        UsersJson("/api/users/@me/settings/game-notifications", new { });
        UsersJson("/api/users/@me/settings/game-notifications/overrides", new { overrides = System.Array.Empty<object>() });

        // ---- guild member DM upsell -----------------------------------------------------------
        // Gravecord chat_notices.rs sends POST with no body.
        UsersJson("/api/users/@me/guilds/{id}/member/ack-dm-upsell-settings", new { });

        // ---- premium --------------------------------------------------------------------------
        // Gravecord boost_cancel.rs / boost_uncancel.rs: POST with no body.
        Handle("/api/users/@me/guilds/premium/subscription-slots/{id}/cancel", UsersAuth(http => GuildBoosts.SetCanceled(http, true)));
        Handle("/api/users/@me/guilds/premium/subscription-slots/{id}/uncancel", UsersAuth(http => GuildBoosts.SetCanceled(http, false)));
        UsersJson("/api/users/@me/guilds/premium/subscriptions/cooldown", new { });
        UsersJson("/api/users/@me/premium-group/invites", System.Array.Empty<object>());
        UsersByMethod("/api/users/@me/premium-group/invites/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersJson("/api/users/@me/premium-group/membership", new { });
        UsersJson("/api/users/@me/premium-usage", new { });

        // ---- gifts ----------------------------------------------------------------------------
        // USER_GIFT_CODE_REVOKE: Gravecord gift_inventory_page.rs revokes with DELETE; the table also
        // has POST. A GET stays an empty object.
        UsersByMethod("/api/users/@me/entitlements/gift-codes/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersJson("/api/users/@me/gift-code-deliveries", System.Array.Empty<object>());
        UsersJson("/api/users/@me/gift-intent-dismissals", System.Array.Empty<object>());
        UsersNoContent("/api/users/@me/gift-intents/dismiss");
        UsersJson("/api/users/@me/valid-collectibles-gift-recipient", new { });
        UsersJson("/api/users/@me/valid-collectibles-gift-recipients-batch", new { users = System.Array.Empty<object>() });

        // ---- application tickets and identities -----------------------------------------------
        UsersJson("/api/users/@me/applications/{id}/entitlement-ticket", new { });
        UsersJson("/api/users/@me/applications/{id}/ticket", new { });
        UsersJson("/api/users/@me/applications/role-connections", System.Array.Empty<object>());
        UsersJson("/api/users/@me/application-identities/{id}/{id2}/config", new { });

        // ---- agreements and consent -----------------------------------------------------------
        // USER_AGREEMENTS is a PATCH; the empty agreement list is the same for a read.
        UsersJson("/api/users/@me/agreements", System.Array.Empty<object>());
        UsersNoContent("/api/users/@me/app-store-consent/reinstate");

        // ---- background sync ------------------------------------------------------------------
        UsersByMethod("/api/users/@me/background-sync", method =>
            HttpMethods.IsPost(method) ? Results.NoContent() : null);

        // ---- perks, activities and badges -----------------------------------------------------
        UsersNoContent("/api/users/@me/activate-perk-demo/{id}");
        UsersNoContent("/api/users/@me/activities/subscribe");
        UsersNoContent("/api/users/@me/badges/{id}/acknowledge");
        UsersJson("/api/users/@me/perks-demos", System.Array.Empty<object>());

        // ---- surveys --------------------------------------------------------------------------
        // Gravecord research_survey.rs: GET the embedded survey, POST responses/action.
        UsersJson("/api/users/@me/embedded-survey/{id}", new { });
        UsersNoContent("/api/users/@me/embedded-survey/action");
        UsersNoContent("/api/users/@me/embedded-surveys/{id}/responses");
        UsersNoContent("/api/users/@me/survey/{id}/seen");

        // ---- game relationships ---------------------------------------------------------------
        UsersByMethod("/api/users/@me/game-relationships/{id}/{id2}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());

        // ---- rewards, games and wishlists -----------------------------------------------------
        UsersNoContent("/api/users/@me/tenure-reward/sync");
        UsersJson("/api/users/@me/unclaimed-games", System.Array.Empty<object>());
        // Gravecord shop/data.rs: POST {sku_id} to the wishlist, DELETE an item.
        UsersByMethod("/api/users/@me/wishlist/items", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { items = System.Array.Empty<object>() })
            : HttpMethods.IsPost(method) ? Results.Json(new { items = System.Array.Empty<object>() })
            : HttpMethods.IsDelete(method) ? Results.NoContent() : null);
        UsersByMethod("/api/users/@me/wishlists/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { items = System.Array.Empty<object>() }) : Results.NoContent());
        UsersByMethod("/api/users/@me/wishlists/{id}/items/{id2}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersJson("/api/wishlists/{id}", new { });
        UsersJson("/api/wishlist/gift-recommendations", new { recommendations = System.Array.Empty<object>() });

        // ---- referrals, offers and partner perks ----------------------------------------------
        // Gravecord nitro_trials_picker.rs: POST {index,limit,search_query} for eligible users.
        UsersJson("/api/referrals/{id}", new { });
        UsersJson("/api/users/@me/referrals/eligible-users", System.Array.Empty<object>());
        UsersJson("/api/users/@me/partner-perks/{id}", new { });
        UsersJson("/api/users/@me/partner-perks/{id}/activation-status", new { });
        UsersJson("/api/users/@me/contextual-referral-upsell-dismissals", System.Array.Empty<object>());
        UsersJson("/api/user-offer-ids", System.Array.Empty<object>());

        // ---- friend discovery ----------------------------------------------------------------
        UsersJson("/api/friend-suggestions", System.Array.Empty<object>());
        UsersJson("/api/friend-suggestions/{id}", new { });
        UsersJson("/api/friend-finder/find-friends", System.Array.Empty<object>());
        UsersJson("/api/users/@me/connections/contacts/@me/external-friend-list-entries", System.Array.Empty<object>());

        // ---- unfurler and game servers --------------------------------------------------------
        UsersJson("/api/unfurler/embed-urls", System.Array.Empty<object>());
        // Gravecord shop/game_servers.rs: GET the server and region lists, POST wake.
        UsersJson("/api/users/@me/game-server-regions", System.Array.Empty<object>());
        UsersJson("/api/users/@me/game-servers", System.Array.Empty<object>());
        UsersJson("/api/users/@me/game-servers/{id}", new { });
        UsersNoContent("/api/users/@me/game-servers/{id}/wake");

        // ---- age verification -----------------------------------------------------------------
        // Gravecord age_verification_modal.rs resets with POST; the check stays provider-shaped.
        UsersOn("/api/users/@me/age-verification/reset", "POST", () => Results.NoContent());

        // ---- billing --------------------------------------------------------------------------
        // Method-correct empty shapes for the Gravecord call sites and the xHyroM method table.
        // These do not charge, refund or mutate a subscription; the contract records them as
        // unverified provider surfaces.
        UsersOn("/api/users/@me/billing/subscriptions/{id}/eligible-users", "GET", () => Results.Json(System.Array.Empty<object>()));
        UsersOn("/api/users/@me/billing/subscriptions/{id}/invites", "POST", () => Results.NoContent());
        UsersOn("/api/users/@me/billing/subscriptions/{id}/members/{id2}/invite", "DELETE", () => Results.NoContent());
        UsersOn("/api/users/@me/billing/subscriptions/{id}/members/{id2}", "DELETE", () => Results.NoContent());
        UsersOn("/api/users/@me/billing/user-offer/redeem", "POST", () => Results.Json(new { }));
        UsersByMethod("/api/users/@me/billing/subscriptions/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        UsersOn("/api/users/@me/billing/subscriptions/{id}/preview", "PATCH", () => Results.Json(new { }));
        UsersOn("/api/users/@me/billing/subscriptions/preview", "POST", () => Results.Json(new { }));
        UsersOn("/api/users/@me/billing/payment-source-creation-context", "GET", () => Results.Json(new { }));
        UsersOn("/api/users/@me/billing/payments/{id}/void", "POST", () => Results.NoContent());
        UsersOn("/api/users/@me/billing/stripe/payment-intents/payments/{id}", "GET", () => Results.Json(new { }));
        UsersOn("/api/users/@me/billing/invoice", "POST", () => Results.Json(new { }));
        UsersOn("/api/users/@me/billing/user-offer", "POST", () => Results.Json(new { }));
        UsersOn("/api/users/@me/billing/user-offer/ack", "POST", () => Results.NoContent());
        UsersOn("/api/users/@me/billing/paypal/billing-agreement-tokens", "POST", () => Results.Json(new { }));
        UsersOn("/api/users/@me/billing/eligible-application-subscription-guilds", "GET", () => Results.Json(System.Array.Empty<object>()));
        UsersOn("/api/users/@me/billing/nitro-affinity", "GET", () => Results.Json(new { }));

        // ---- literal route shadowed by the native /relationships/{id} route -------------------
        // docs.discord.food: POST {user_ids, token} -> {failed_requests, successful_requests}.
        Extra("/api/users/@me/relationships/bulk", async http =>
        {
            if (await User(http) is null) return SpacebarHttp.Unauthenticated(http.Request);
            var ids = new List<string>();
            try
            {
                var body = await JsonSerializer.DeserializeAsync<JsonElement>(http.Request.Body, cancellationToken: http.RequestAborted);
                if (body.ValueKind == JsonValueKind.Object)
                    foreach (var name in new[] { "user_ids", "add", "remove", "block" })
                        if (body.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array)
                            foreach (var value in values.EnumerateArray())
                                if (value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } id)
                                    ids.Add(id);
            }
            catch (JsonException) { }
            return Results.Json(new { failed_requests = System.Array.Empty<string>(), successful_requests = ids.ToArray() });
        });
    }
}
