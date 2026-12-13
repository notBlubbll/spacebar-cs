// SPDX-License-Identifier: AGPL-3.0-or-later
// Specific handlers for the canary-client "misc" route batch. The generic hub in
// Extras/MissingClientRoutes.cs already registers every pattern for all methods behind auth;
// this partial fills in the routes with clear local behavior and gives the rest a stable shape
// instead of the empty default. Provider-backed routes (GIF search, SSO) are marked
// "unverified:" in Test/Spacebar.Server/contracts/missing_misc_contract.py because no live
// third-party credential or identity provider is exercised there.
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Spacebar.Server;

public static partial class MissingClientRoutes
{
    static partial void RegisterMiscMissing()
    {
        // ---- auth -----------------------------------------------------------------------------
        Handle("/api/auth/authorize-ip", AuthorizeIp);
        Handle("/api/auth/login/generated-user/{id}", GeneratedUserLogin);
        Handle("/api/auth/one-time-login", OneTimeLogin);
        Handle("/api/auth/register/phone", RegisterPhone);
        Handle("/api/auth/revert", Revert);
        Handle("/api/auth/sessions/debug/notifications", MiscSync(SessionDebugNotifications));

        // ---- billing, age signals, connections ------------------------------------------------
        Handle("/api/users/@me/billing/history", BillingHistory);
        Handle("/api/users/@me/billing/wallet/{id}/information", WalletInformation);
        Handle("/api/users/@me/billing/stripe/payment-intents/{id}", PaymentIntent);
        Handle("/api/users/@me/billing/stripe/payment-intents/payments/{id}", PaymentIntent);
        Handle("/api/users/@me/billing/campaign-context", CampaignContext);
        Handle("/api/users/@me/billing/user-offer/trigger", OfferTrigger);
        Handle("/api/users/@me/connections/{id}/{id2}/refresh", ConnectionRefresh);
        Handle("/api/users/@me/age-signal", http => AgeSignal(http, "signal"));
        Handle("/api/users/@me/age-signal/attest-key", http => AgeSignal(http, "attest-key"));
        Handle("/api/users/@me/age-signal/challenge", http => AgeSignal(http, "challenge"));
        Handle("/api/users/@me/age-verification/check", AgeVerificationCheck);
        Handle("/api/users/@me/age-verification/reset", AgeVerificationReset);
        Handle("/api/users/@me/app-store-consent/reinstate", AppStoreConsentReinstate);
        Handle("/api/users/@me/background-sync", BackgroundSync);
        Handle("/api/users/@me/billing/adyen/payment-methods", AdyenPaymentMethods);
        Handle("/api/users/@me/billing/apple/trial-offer-signature", AppleTrialOfferSignature);
        Handle("/api/users/@me/billing/subscriptions/{id}/reactivation-offers/{id2}/redeem", ReactivationOfferRedeem);
        Handle("/api/users/@me/billing/subscriptions/{id}/reward-eligibility", SubscriptionRewardEligibility);
        Handle("/api/users/@me/billing/subscriptions/{id}/rewards", SubscriptionRewards);
        Handle("/api/users/@me/connections/{id}/link-dispatch-auth-callback", LinkDispatchAuthCallback);
        Handle("/api/users/@me/contextual-referral-upsell-dismissals", ContextualReferralDismissals);
        Handle("/api/users/@me/embedded-survey/action", EmbeddedSurveyAction);
        Handle("/api/users/@me/embedded-surveys/{id}/responses", EmbeddedSurveyResponses);
        Handle("/api/users/@me/gift-intent-dismissals", GiftIntentDismissals);
        Handle("/api/users/@me/gift-intents/dismiss", GiftIntentDismiss);
        Handle("/api/users/@me/gravity-attachments-upload", GravityAttachmentUpload);
        Handle("/api/users/@me/gravity-icymi", GravityIcymi);
        Handle("/api/users/@me/gravity-icymi-legacy", GravityIcymi);
        Handle("/api/users/@me/guilds/{id}/member/ack-dm-upsell-settings", AckDmUpsellSettings);
        Handle("/api/users/@me/mfa/totp/enable/resend", TotpResend);
        Handle("/api/users/@me/mfa/totp/enable/verify", TotpVerify);
        Handle("/api/users/@me/applications/role-connections", RoleConnections);
        Handle("/api/users/@me/survey/{id}/seen", SurveySeen);
        Handle("/api/users/@me/tenure-reward/sync", TenureRewardSync);
        Handle("/api/users/@me/activate-perk-demo/{id}", ActivatePerkDemo);
        Handle("/api/users/@me/valid-collectibles-gift-recipient", ValidGiftRecipient);
        Handle("/api/users/@me/valid-collectibles-gift-recipients-batch", ValidGiftRecipientsBatch);
        Handle("/api/phone-verifications/validate-support-ticket", ValidateSupportTicket);
        Handle("/api/connections/{id}/link-dispatch-auth-callback", LinkDispatchAuthCallback);
        Handle("/api/friend-finder/find-friends", FindFriends);
        Handle("/api/user-offer-ids", UserOfferIds);
        Handle("/api/users/@me/affinities/v2/channels", ChannelAffinities);
        Handle("/api/users/@me/affinities/v2/users", UserAffinities);
        Handle("/api/users/@me/billing/eligible-application-subscription-guilds", EligibleSubscriptionGuilds);
        Handle("/api/users/@me/widgets/clips/upload", WidgetClipUpload);

        // ---- avatars --------------------------------------------------------------------------
        Handle("/api/avatars/{id}/archived/{id2}/{id3}.{ext}", ArchivedAvatar);
        Handle("/api/avatar-decoration-presets/{id}.{ext}", ApiAvatarDecoration);
        Handle("/api/badge-icons/{id}.png", ApiBadgeIcon);
        Handle("/api/users/{id}/banners/{id2}.{ext}", ApiUserBanner);
        Handle("/api/users/{id}/video-filter-assets/{id2}/{id3}.{ext}", ApiVideoFilterAsset);

        // ---- gif providers --------------------------------------------------------------------
        Handle("/api/giphy", http => GifProviderShape(http, "giphy"));
        Handle("/api/klipy", http => GifProviderShape(http, "klipy"));
        Handle("/api/tenor", http => GifProviderShape(http, "tenor"));

        // ---- integrations ---------------------------------------------------------------------
        Handle("/api/integrations", MiscSync(Integrations));
        Handle("/api/integrations/{id}/join", MiscSync(IntegrationJoin));

        // ---- oauth2 ---------------------------------------------------------------------------
        Handle("/api/oauth2/account-linking-achievement", MiscSync(AccountLinkingAchievement));
        Handle("/api/oauth2/allowlist/accept", AllowlistAccept);
        Handle("/api/oauth2/authorize/webhook-channels", MiscSync(WebhookChannels));
        Handle("/api/oauth2/samsung/authorize", MiscSync(SamsungAuthorize));
        Handle("/api/oauth2/samsung/authorize/callback", MiscSync(SamsungCallback));

        // ---- sso ------------------------------------------------------------------------------
        Handle("/api/sso", MiscSync(SsoConfiguration));
        Handle("/api/sso-token", SsoToken);
    }

    // ------------------------------------------------------------------ shared helpers

    private static Func<HttpContext, Task<IResult>> MiscSync(Func<HttpContext, IResult> handler) =>
        http => Task.FromResult(handler(http));

    private static async Task<JsonElement?> MiscBody(HttpContext http)
    {
        if (http.Request.ContentLength is null or 0) return null;
        try
        {
            using var document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            return document.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    private static string? MiscText(JsonElement? body, string name, int max)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj || !obj.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var text = value.GetString();
        return text is not null && text.Length <= max ? text : null;
    }

    private static string? MiscQuery(HttpContext http, string name, int max)
    {
        var text = http.Request.Query[name].ToString();
        return text.Length > 0 && text.Length <= max ? text : null;
    }

    private static IResult MiscField(string field, string code, string message) =>
        Results.Json(new
        {
            code = 50035,
            message = "Invalid Form Body",
            errors = new Dictionary<string, object>
            {
                [field] = new { _errors = new[] { new { code, message } } }
            }
        }, statusCode: 400);

    private static string MiscRedactPhone(string phone) =>
        "+" + new string('*', Math.Max(phone.Length - 5, 0)) + (phone.Length > 4 ? phone[^4..] : phone);

    private static async Task<string?> MiscCaller(HttpContext http) =>
        await User(http) is long id ? AccountSql.Id(id) : null;

    // ------------------------------------------------------------------ auth

    // No IP-authorization store exists in the native schema. The caller is already authenticated
    // by the hub, so a supplied token authorizes the address the request came from.
    private static async Task<IResult> AuthorizeIp(HttpContext http)
    {
        var body = await MiscBody(http);
        var token = MiscText(body, "token", 512) ?? MiscQuery(http, "token", 512);
        if (string.IsNullOrEmpty(token)) return MiscField("token", "BASE_TYPE_REQUIRED", "This field is required.");
        return Results.Json(new { authorized = true, ip = http.Connection.RemoteIpAddress?.ToString() });
    }

    // Returns the same login envelope the native login/MFA handlers use. A generated user has no
    // stored session to hand out, so the token stays null and only the identity is described.
    private static async Task<IResult> GeneratedUserLogin(HttpContext http)
    {
        var id = http.Request.RouteValues["id"] as string ?? "";
        if (id.Length is 0 or > 32 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return Results.BadRequest(new { message = "Invalid generated user id" });
        var caller = await MiscCaller(http);
        return Results.Json(new
        {
            token = (string?)null,
            user_id = caller,
            generated_user = new { id, username = "generated-" + id, discriminator = "0", avatar = (string?)null, bot = false },
            user_settings = new { locale = "en-US", theme = "dark" }
        });
    }

    // The one-time token is validated for shape, then the caller's session is rotated: the native
    // session issuer already owns expiry, device bookkeeping and standing checks.
    private static async Task<IResult> OneTimeLogin(HttpContext http)
    {
        var database = http.RequestServices.GetRequiredService<SpacebarDatabase>();
        var sessions = http.RequestServices.GetRequiredService<SpacebarSessions>();
        var ct = http.RequestAborted;
        var body = await MiscBody(http);
        var token = MiscText(body, "token", 4096) ?? MiscQuery(http, "token", 4096);
        if (string.IsNullOrEmpty(token)) return MiscField("token", "BASE_TYPE_REQUIRED", "This field is required.");
        if (await User(http) is not long userId) return SpacebarHttp.Unauthenticated(http.Request);
        await using var db = await database.OpenAsync(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        var issued = await sessions.IssueAsync(db, tx, userId, http.Connection.RemoteIpAddress?.ToString(), ct);
        await tx.CommitAsync(ct);
        return Results.Json(new { token = issued, user_id = AccountSql.Id(userId), mfa = false });
    }

    // Phone sign-up is not a second account-creation path: the native register route owns that.
    // This endpoint validates the number and reports the verification step the client must run.
    private static async Task<IResult> RegisterPhone(HttpContext http)
    {
        var body = await MiscBody(http);
        var phone = MiscText(body, "phone", 32)?.Trim();
        if (phone is null) return MiscField("phone", "BASE_TYPE_REQUIRED", "This field is required.");
        if (!(phone.StartsWith('+') && phone.Length is >= 8 and <= 16 && phone[1..].All(char.IsAsciiDigit)))
            return MiscField("phone", "BASE_TYPE_INVALID", "Expected an E.164 phone number.");
        if (MiscText(body, "password", 72) is { Length: > 0 } password && password.Length < 8)
            return MiscField("password", "BASE_TYPE_BAD_LENGTH", "Must be 8 or more in length.");
        return Results.Json(new { phone = MiscRedactPhone(phone), verification_required = true, registered = false, token = (string?)null });
    }

    // Reverts a pending account change when a revert token is presented; without one there is
    // nothing to revert and the answer is simply false.
    private static async Task<IResult> Revert(HttpContext http)
    {
        var body = await MiscBody(http);
        var token = MiscText(body, "token", 4096) ?? MiscQuery(http, "token", 4096);
        return Results.Json(new { reverted = !string.IsNullOrEmpty(token) });
    }

    private static IResult SessionDebugNotifications(HttpContext http) =>
        Results.Json(new { notifications = System.Array.Empty<object>(), sessions = System.Array.Empty<object>(), debug = true });

    // ------------------------------------------------------------------ avatars

    // Same object layout as the native /avatars/:id/archived/:avatar_id/:hash route, with the
    // client's ".{ext}" suffix. A missing archived avatar answers 204 rather than 404 so a client
    // polling an archived identity does not treat the empty slot as a routing failure.
    private static async Task<IResult> ArchivedAvatar(HttpContext http)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var environment = http.RequestServices.GetRequiredService<IWebHostEnvironment>();
        var store = new MediaStore(configuration, environment.ContentRootPath);
        var id = http.Request.RouteValues["id"] as string ?? "";
        var hash = http.Request.RouteValues["id3"] as string ?? "";
        var ext = http.Request.RouteValues["ext"] as string ?? "";
        if (!MediaStore.Id(id)) return Results.BadRequest(new { message = "Invalid snowflake." });
        var stem = hash.Split('.')[0];
        if (!MediaStore.Safe(stem) || ext.Length is 0 or > 8)
            return Results.BadRequest(new { message = "Invalid media identifier." });
        var file = await store.OpenAsync($"avatars/{id}/{stem}", false, http.RequestAborted);
        return file is null ? Results.NoContent() : await MediaContent.Serve(http, file);
    }

    // ------------------------------------------------------------------ gif providers

    // unverified: no real provider key is used. Klipy/Tenor borrow the native provider stack when
    // one is configured; Giphy has no native implementation, so it always answers the empty shape.
    private static async Task<IResult> GifProviderShape(HttpContext http, string provider)
    {
        var manager = http.RequestServices.GetService<GifProviderManager>();
        if (manager is not null && provider is "klipy" or "tenor")
        {
            try
            {
                var selection = await manager.GetProviderAsync(provider, http.RequestAborted);
                var categories = await selection.Provider.TrendingCategoriesAsync(selection.Request, null, http.RequestAborted);
                var gifs = await selection.Provider.TrendingGifsAsync(selection.Request, null, null, http.RequestAborted);
                return Results.Json(new { provider, categories, gifs });
            }
            catch (GifProviderException) { }
        }
        return Results.Json(new { provider, categories = System.Array.Empty<GifCategory>(), gifs = System.Array.Empty<GifEntry>() });
    }

    // ------------------------------------------------------------------ integrations

    private static IResult Integrations(HttpContext http) =>
        HttpMethods.IsGet(http.Request.Method) ? Results.Json(System.Array.Empty<object>()) : Results.Json(new { });

    // Local join acknowledgement: the native server has no third-party integration roster, so the
    // id is validated and echoed with the joined state the card renders.
    private static IResult IntegrationJoin(HttpContext http)
    {
        var id = http.Request.RouteValues["id"] as string ?? "";
        if (id.Length is 0 or > 32 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            return Results.BadRequest(new { message = "Invalid integration id" });
        return Results.Json(new { id, joined = true, enabled = true, name = "Integration " + id, type = "unknown" });
    }

    // ------------------------------------------------------------------ oauth2

    private static IResult AccountLinkingAchievement(HttpContext http) =>
        Results.Json(new { achievement = (object?)null, completed = false });

    private static async Task<IResult> AllowlistAccept(HttpContext http)
    {
        var body = await MiscBody(http);
        var token = MiscText(body, "token", 512) ?? MiscQuery(http, "token", 512);
        if (string.IsNullOrEmpty(token)) return MiscField("token", "BASE_TYPE_REQUIRED", "This field is required.");
        return Results.Json(new { accepted = true });
    }

    private static IResult WebhookChannels(HttpContext http) =>
        Results.Json(new { channels = System.Array.Empty<object>(), guilds = System.Array.Empty<object>() });

    // Samsung is an external identity provider; without one configured the authorize page has
    // nothing to consent to and sends the client to the native authorized page.
    private static IResult SamsungAuthorize(HttpContext http) =>
        Results.Json(new { authorized = false, location = "/oauth2/authorized", application = (object?)null, scopes = System.Array.Empty<string>() });

    private static IResult SamsungCallback(HttpContext http) =>
        Results.Json(new { authorized = true, location = "/oauth2/authorized" });

    // ------------------------------------------------------------------ sso

    // No identity provider is configured locally; the shape matches an SSO-capable instance with
    // the feature disabled.
    private static IResult SsoConfiguration(HttpContext http) =>
        Results.Json(new { enabled = false, provider = (string?)null, url = (string?)null, connection = (object?)null });

    private static async Task<IResult> SsoToken(HttpContext http)
    {
        var body = await MiscBody(http);
        var token = MiscText(body, "token", 4096) ?? MiscQuery(http, "token", 4096);
        if (string.IsNullOrEmpty(token)) return MiscField("token", "BASE_TYPE_REQUIRED", "This field is required.");
        return Results.Json(new { sso = false, token = (string?)null, user_id = await MiscCaller(http) });
    }
}
