// SPDX-License-Identifier: AGPL-3.0-or-later
// Specific handlers for the canary-client "users" route batch. The generic hub in
// Extras/MissingClientRoutes.cs already registers every pattern for all methods behind auth;
// this partial gives the high-value routes the method and shape the client expects, using the
// Gravecord call sites and the xHyroM route table in Test/Spacebar.Server/fixtures. Routes
// that need a payment, AI, ads, phone, captcha or age-verification provider return a
// deliberately empty shape and are recorded as unverified in
// Test/Spacebar.Server/contracts/missing_users_contract.py.
using System.Globalization;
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

    private static async Task<IResult> RemoveMemberRoleConnection(HttpContext http)
    {
        if (!long.TryParse(http.Request.RouteValues["id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long guildId) ||
            !long.TryParse(http.Request.RouteValues["id2"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long roleId))
            return Results.BadRequest(new { code = 50035, message = "Invalid Form Body" });
        long userId = (await User(http))!.Value;
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        await using var db = await database.OpenAsync(http.RequestAborted);
        await using var cmd = AccountSql.Command(db,
            "DELETE mr FROM dbo.member_roles mr JOIN dbo.members m ON m.[index]=mr.[index] WHERE m.guild_id=@g AND m.id=@u AND mr.role_id=@r AND EXISTS(SELECT 1 FROM dbo.roles ro WHERE ro.id=@r AND ro.guild_id=@g);",
            null, ("g", guildId), ("u", userId), ("r", roleId));
        await cmd.ExecuteNonQueryAsync(http.RequestAborted);
        return Results.NoContent();
    }

    static partial void RegisterUsersMissing()
    {
        RegisterUserBillingDocs();
        RegisterSubscriptionDocs();
        RegisterReferralDocs();
        RegisterPr577Docs();
        RegisterPr595Docs();
        RegisterWishlistDocs();
        // ---- achievements --------------------------------------------------------------------
        // Gravecord orb_wallet.rs: GET list, POST claim, POST unread-ack; shop.rs reads
        // has_unread_new_achievement / has_unclaimed_achievements from unread-state.
        Handle("/api/users/@me/achievements/list", AchievementList);
        Handle("/api/users/@me/achievements/{id}/claim", http => AchievementClaim(http, (string)http.Request.RouteValues["id"]!));
        Handle("/api/users/@me/achievements/unread-ack", AchievementUnreadAck);
        Handle("/api/users/@me/achievements/unread-state", AchievementUnreadState);

        // ---- library --------------------------------------------------------------------------
        // Gravecord library.rs: PATCH /library/{app}/{branch} writes {flags}; LIBRARY_APPLICATION_DELETE
        // is the DELETE on the application, installed is a POST.
        Handle("/api/users/@me/library/{id}", http => LibraryEntry(http, (string)http.Request.RouteValues["id"]!, null));
        Handle("/api/users/@me/library/{id}/{id2}", http => LibraryEntry(http, (string)http.Request.RouteValues["id"]!, (string)http.Request.RouteValues["id2"]!));
        Handle("/api/users/@me/library/{id}/{id2}/installed", http => LibraryInstalled(http, (string)http.Request.RouteValues["id"]!, (string)http.Request.RouteValues["id2"]!));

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

        // ---- notification settings ------------------------------------------------------------
        Handle("/api/users/@me/notification-settings/declarative", NotificationDeclarative);
        Handle("/api/users/@me/notification-settings/muted-games", MutedGames);
        Handle("/api/users/@me/notification-settings/muted-games/{id}", http => MutedGameById(http, (string)http.Request.RouteValues["id"]!));
        Handle("/api/users/@me/notification-settings/snapshots", NotificationSnapshots);
        Handle("/api/users/@me/notification-settings/snapshots/{id}", http => NotificationSnapshotById(http, (string)http.Request.RouteValues["id"]!));
        Handle("/api/users/@me/notification-settings/snapshots/{id}/restore-guilds", http => NotificationSnapshotRestore(http, (string)http.Request.RouteValues["id"]!));

        // ---- game notification settings -------------------------------------------------------
        Handle("/api/users/@me/settings/game-notifications", GameNotifications);
        Handle("/api/users/@me/settings/game-notifications/overrides", GameNotificationOverrides);

        // ---- guild member DM upsell -----------------------------------------------------------
        // Gravecord chat_notices.rs sends POST with no body.
        UsersJson("/api/users/@me/guilds/{id}/member/ack-dm-upsell-settings", new { });
        // Gravecord popout_roles.rs: DELETE unassigns a linked role from the member.
        Handle("/api/users/@me/guilds/{id}/member/role-connections/{id2}", UsersAuth(RemoveMemberRoleConnection));

        // ---- premium --------------------------------------------------------------------------
        // Gravecord boost_cancel.rs / boost_uncancel.rs: POST with no body.
        UsersJson("/api/users/@me/premium-usage", new { });

        // ---- gifts ----------------------------------------------------------------------------
        // USER_GIFT_CODE_REVOKE: Gravecord gift_inventory_page.rs revokes with DELETE; the table also
        // has POST. A GET stays an empty object.
        UsersByMethod("/api/users/@me/entitlements/gift-codes/{id}", method =>
            HttpMethods.IsGet(method) ? Results.Json(new { }) : Results.NoContent());
        Handle("/api/users/@me/gift-code-deliveries", GiftCodeDeliveries);
        UsersJson("/api/users/@me/gift-intent-dismissals", System.Array.Empty<object>());
        UsersNoContent("/api/users/@me/gift-intents/dismiss");
        UsersJson("/api/users/@me/valid-collectibles-gift-recipient", new { });
        UsersJson("/api/users/@me/valid-collectibles-gift-recipients-batch", new { users = System.Array.Empty<object>() });

        // ---- application tickets and identities -----------------------------------------------
        Handle("/api/users/@me/applications/{id}/entitlement-ticket", http => ApplicationTicket(http, "entitlement"));
        Handle("/api/users/@me/applications/{id}/ticket", http => ApplicationTicket(http, "ticket"));
        UsersJson("/api/users/@me/applications/role-connections", System.Array.Empty<object>());

        // ---- agreements and consent -----------------------------------------------------------
        // USER_AGREEMENTS is a PATCH; the empty agreement list is the same for a read.
        UsersJson("/api/users/@me/agreements", System.Array.Empty<object>());
        UsersNoContent("/api/users/@me/app-store-consent/reinstate");

        // ---- background sync ------------------------------------------------------------------
        UsersByMethod("/api/users/@me/background-sync", method =>
            HttpMethods.IsPost(method) ? Results.NoContent() : null);

        // ---- perks, activities and badges -----------------------------------------------------
        UsersNoContent("/api/users/@me/activate-perk-demo/{id}");
        Handle("/api/users/@me/badges/{id}/acknowledge", http => BadgeAcknowledge(http, (string)http.Request.RouteValues["id"]!));
        Handle("/api/users/@me/perks-demos", PerksDemos);

        // ---- surveys --------------------------------------------------------------------------
        // Gravecord research_survey.rs: GET the embedded survey, POST responses/action.
        Handle("/api/users/@me/embedded-survey/{id}", EmbeddedSurvey);
        UsersNoContent("/api/users/@me/embedded-survey/action");
        UsersNoContent("/api/users/@me/embedded-surveys/{id}/responses");
        UsersNoContent("/api/users/@me/survey/{id}/seen");

        // ---- rewards, games and wishlists -----------------------------------------------------
        UsersNoContent("/api/users/@me/tenure-reward/sync");
        Handle("/api/users/@me/unclaimed-games", UnclaimedGames);
        // Wishlist routes are owned by UsersMissing.Wishlists (real rows); the hub stubs below
        // used to shadow them with empty shapes.

        // ---- referrals, offers and partner perks ----------------------------------------------
        // Gravecord nitro_trials_picker.rs: POST {index,limit,search_query} for eligible users.
        UsersJson("/api/referrals/{id}", new { });
        UsersJson("/api/users/@me/referrals/eligible-users", System.Array.Empty<object>());
        Handle("/api/users/@me/partner-perks/{id}", PartnerPerk);
        Handle("/api/users/@me/partner-perks/{id}/activation-status", PartnerPerkStatus);
        UsersJson("/api/users/@me/contextual-referral-upsell-dismissals", System.Array.Empty<object>());
        UsersJson("/api/user-offer-ids", System.Array.Empty<object>());

        // ---- friend discovery ----------------------------------------------------------------
        UsersJson("/api/friend-finder/find-friends", System.Array.Empty<object>());
        UsersJson("/api/users/@me/connections/contacts/@me/external-friend-list-entries", System.Array.Empty<object>());

        // ---- unfurler and game servers --------------------------------------------------------
        // /unfurler/embed-urls is served by Previews/PreviewEndpoints.UnfurlDocs.cs.
        // Gravecord shop/game_servers.rs: GET the server and region lists, POST wake.
        Handle("/api/users/@me/game-server-regions", GameServerRegionsList);
        Handle("/api/users/@me/game-servers", GameServers);
        Handle("/api/users/@me/game-servers/{id}", http => GameServerById(http, (string)http.Request.RouteValues["id"]!));
        Handle("/api/users/@me/game-servers/{id}/wake", http => GameServerById(http, (string)http.Request.RouteValues["id"]!));

        // ---- age verification -----------------------------------------------------------------
        // Gravecord age_verification_modal.rs resets with POST; the check stays provider-shaped.
        UsersOn("/api/users/@me/age-verification/reset", "POST", () => Results.NoContent());

        // ---- billing --------------------------------------------------------------------------
        // Method-correct empty shapes for the Gravecord call sites and the xHyroM method table.
        // These do not charge, refund or mutate a subscription; the contract records them as
        // unverified provider surfaces.
        UsersOn("/api/users/@me/billing/stripe/payment-intents/payments/{id}", "GET", () => Results.Json(new { }));
        UsersOn("/api/users/@me/billing/eligible-application-subscription-guilds", "GET", () => Results.Json(System.Array.Empty<object>()));

    }
}
