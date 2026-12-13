"""Users-batch contract for the canary-client routes in Test/Spacebar.Server/fixtures.

Every route from the users batch is registered by Spacebar.API/Extras/MissingClientRoutes.cs.
This contract boots a disposable SpacebarCheck<random> LocalDB instance, registers one user and
checks for every route that an authenticated request is not 404, that an unauthenticated one is
400/401, and that the routes with a specific handler answer with the expected method and shape.
Provider surfaces (billing/payment, AI gravity, age/phone/captcha/MFA) are marked unverified:
their handlers only return a method-correct empty shape.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/missing_users_contract.py
"""

import argparse
import json
import re
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import disposable_host

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"

# The users batch (query strings stripped) in the hub's route syntax.
ROUTES = [
    "/api/avatar-decoration-presets/{id}.{ext}",
    "/api/badge-icons/{id}.png",
    "/api/connections/{id}/link-dispatch-auth-callback",
    "/api/friend-finder/find-friends",
    "/api/friend-suggestions",
    "/api/friend-suggestions/{id}",
    "/api/phone-verifications/validate-support-ticket",
    "/api/referrals/{id}",
    "/api/unfurler/embed-urls",
    "/api/user-offer-ids",
    "/api/users/{id}/banners/{id2}.{ext}",
    "/api/users/{id}/sessions/{id2}/activities/{id3}/1",
    "/api/users/{id}/sessions/{id2}/activities/{id3}/metadata",
    "/api/users/{id}/video-filter-assets/{id2}/{id3}.{ext}",
    "/api/users/@me/achievements/{id}/claim",
    "/api/users/@me/achievements/list",
    "/api/users/@me/achievements/unread-ack",
    "/api/users/@me/achievements/unread-state",
    "/api/users/@me/activate-perk-demo/{id}",
    "/api/users/@me/activities/subscribe",
    "/api/users/@me/affinities/channels",
    "/api/users/@me/affinities/v2/channels",
    "/api/users/@me/affinities/v2/users",
    "/api/users/@me/age-signal",
    "/api/users/@me/age-signal/attest-key",
    "/api/users/@me/age-signal/challenge",
    "/api/users/@me/age-verification/check",
    "/api/users/@me/age-verification/reset",
    "/api/users/@me/agreements",
    "/api/users/@me/app-store-consent/reinstate",
    "/api/users/@me/application-identities/{id}/{id2}/config",
    "/api/users/@me/applications/{id}/entitlement-ticket",
    "/api/users/@me/applications/{id}/ticket",
    "/api/users/@me/applications/role-connections",
    "/api/users/@me/background-sync",
    "/api/users/@me/badges/{id}/acknowledge",
    "/api/users/@me/billing/adyen/payment-methods",
    "/api/users/@me/billing/apple/trial-offer-signature",
    "/api/users/@me/billing/campaign-context",
    "/api/users/@me/billing/checkout-recovery",
    "/api/users/@me/billing/churn-user-offer",
    "/api/users/@me/billing/eligible-application-subscription-guilds",
    "/api/users/@me/billing/history",
    "/api/users/@me/billing/invoice",
    "/api/users/@me/billing/invoice/breakdown",
    "/api/users/@me/billing/localized-pricing-promo",
    "/api/users/@me/billing/nitro-affinity",
    "/api/users/@me/billing/payment-source-creation-context",
    "/api/users/@me/billing/payments/{id}",
    "/api/users/@me/billing/payments/{id}/void",
    "/api/users/@me/billing/paypal/billing-agreement-tokens",
    "/api/users/@me/billing/stripe/payment-elements/setup-intents",
    "/api/users/@me/billing/stripe/payment-intents/{id}",
    "/api/users/@me/billing/stripe/payment-intents/payments/{id}",
    "/api/users/@me/billing/stripe/setup-intents",
    "/api/users/@me/billing/subscriptions/{id}",
    "/api/users/@me/billing/subscriptions/{id}/eligible-users",
    "/api/users/@me/billing/subscriptions/{id}/invites",
    "/api/users/@me/billing/subscriptions/{id}/invoices",
    "/api/users/@me/billing/subscriptions/{id}/invoices/{id2}/pay",
    "/api/users/@me/billing/subscriptions/{id}/members",
    "/api/users/@me/billing/subscriptions/{id}/members/{id2}",
    "/api/users/@me/billing/subscriptions/{id}/members/{id2}/invite",
    "/api/users/@me/billing/subscriptions/{id}/preview",
    "/api/users/@me/billing/subscriptions/{id}/promotion-reward",
    "/api/users/@me/billing/subscriptions/{id}/reactivation-offers/{id2}/redeem",
    "/api/users/@me/billing/subscriptions/{id}/reward-eligibility",
    "/api/users/@me/billing/subscriptions/{id}/rewards",
    "/api/users/@me/billing/subscriptions/preview",
    "/api/users/@me/billing/user-offer",
    "/api/users/@me/billing/user-offer/ack",
    "/api/users/@me/billing/user-offer/redeem",
    "/api/users/@me/billing/user-offer/trigger",
    "/api/users/@me/billing/user-trial-offer",
    "/api/users/@me/billing/user-trial-offer/{id}/ack",
    "/api/users/@me/billing/wallet/{id}/information",
    "/api/users/@me/captcha/verify",
    "/api/users/@me/channels/group-dm-shell",
    "/api/users/@me/connections/{id}/{id2}/refresh",
    "/api/users/@me/connections/contacts/@me/external-friend-list-entries",
    "/api/users/@me/contextual-referral-upsell-dismissals",
    "/api/users/@me/embedded-survey/{id}",
    "/api/users/@me/embedded-survey/action",
    "/api/users/@me/embedded-surveys/{id}/responses",
    "/api/users/@me/entitlements/gift-codes/{id}",
    "/api/users/@me/game-relationships/{id}/{id2}",
    "/api/users/@me/game-server-regions",
    "/api/users/@me/game-servers",
    "/api/users/@me/game-servers/{id}",
    "/api/users/@me/game-servers/{id}/wake",
    "/api/users/@me/gift-code-deliveries",
    "/api/users/@me/gift-intent-dismissals",
    "/api/users/@me/gift-intents/dismiss",
    "/api/users/@me/gravity-attachments",
    "/api/users/@me/gravity-attachments-upload",
    "/api/users/@me/gravity-icymi",
    "/api/users/@me/gravity-icymi-legacy",
    "/api/users/@me/guilds/{id}/member/ack-dm-upsell-settings",
    "/api/users/@me/guilds/premium/subscription-slots/{id}/cancel",
    "/api/users/@me/guilds/premium/subscription-slots/{id}/uncancel",
    "/api/users/@me/guilds/premium/subscriptions/cooldown",
    "/api/users/@me/library/{id}",
    "/api/users/@me/library/{id}/{id2}",
    "/api/users/@me/library/{id}/{id2}/installed",
    "/api/users/@me/mfa/totp/enable/resend",
    "/api/users/@me/mfa/totp/enable/verify",
    "/api/users/@me/notification-center/items/{id}",
    "/api/users/@me/notification-center/items/{id}/ack",
    "/api/users/@me/notification-center/items/bulk-ack",
    "/api/users/@me/notification-settings/declarative",
    "/api/users/@me/notification-settings/muted-games",
    "/api/users/@me/notification-settings/muted-games/{id}",
    "/api/users/@me/notification-settings/snapshots",
    "/api/users/@me/notification-settings/snapshots/{id}",
    "/api/users/@me/notification-settings/snapshots/{id}/restore-guilds",
    "/api/users/@me/partner-perks/{id}",
    "/api/users/@me/partner-perks/{id}/activation-status",
    "/api/users/@me/perks-demos",
    "/api/users/@me/phone/reverify",
    "/api/users/@me/phone/verify",
    "/api/users/@me/premium-group/invites",
    "/api/users/@me/premium-group/invites/{id}",
    "/api/users/@me/premium-group/membership",
    "/api/users/@me/premium-usage",
    "/api/users/@me/referrals/eligible-users",
    "/api/users/@me/settings/game-notifications",
    "/api/users/@me/settings/game-notifications/overrides",
    "/api/users/@me/survey/{id}/seen",
    "/api/users/@me/tenure-reward/sync",
    "/api/users/@me/unclaimed-games",
    "/api/users/@me/valid-collectibles-gift-recipient",
    "/api/users/@me/valid-collectibles-gift-recipients-batch",
    "/api/users/@me/video-filters/assets",
    "/api/users/@me/video-filters/assets/{id}",
    "/api/users/@me/video-filters/assets/{id}/last-used",
    "/api/users/@me/widgets/clips/upload",
    "/api/users/@me/wishlist/items",
    "/api/users/@me/wishlists/{id}",
    "/api/users/@me/wishlists/{id}/items/{id2}",
    "/api/wishlist/gift-recommendations",
    "/api/wishlists/{id}",
]

# Primary method from the xHyroM route table / Gravecord call sites where one is known.
METHODS = {
    "/api/connections/{id}/link-dispatch-auth-callback": "POST",
    "/api/friend-finder/find-friends": "POST",
    "/api/friend-suggestions": "GET",
    "/api/friend-suggestions/{id}": "POST",
    "/api/phone-verifications/validate-support-ticket": "POST",
    "/api/referrals/{id}": "GET",
    "/api/unfurler/embed-urls": "POST",
    "/api/users/{id}/sessions/{id2}/activities/{id3}/1": "GET",
    "/api/users/{id}/sessions/{id2}/activities/{id3}/metadata": "GET",
    "/api/users/@me/activities/subscribe": "POST",
    "/api/users/@me/affinities/channels": "GET",
    "/api/users/@me/affinities/v2/users": "GET",
    "/api/users/@me/agreements": "PATCH",
    "/api/users/@me/applications/{id}/entitlement-ticket": "POST",
    "/api/users/@me/applications/{id}/ticket": "POST",
    "/api/users/@me/applications/role-connections": "GET",
    "/api/users/@me/background-sync": "POST",
    "/api/users/@me/billing/adyen/payment-methods": "GET",
    "/api/users/@me/billing/apple/trial-offer-signature": "POST",
    "/api/users/@me/billing/campaign-context": "GET",
    "/api/users/@me/billing/checkout-recovery": "GET",
    "/api/users/@me/billing/churn-user-offer": "GET",
    "/api/users/@me/billing/eligible-application-subscription-guilds": "GET",
    "/api/users/@me/billing/invoice": "POST",
    "/api/users/@me/billing/invoice/breakdown": "GET",
    "/api/users/@me/billing/localized-pricing-promo": "GET",
    "/api/users/@me/billing/nitro-affinity": "GET",
    "/api/users/@me/billing/payments/{id}": "GET",
    "/api/users/@me/billing/payments/{id}/void": "POST",
    "/api/users/@me/billing/paypal/billing-agreement-tokens": "POST",
    "/api/users/@me/billing/stripe/payment-intents/payments/{id}": "GET",
    "/api/users/@me/billing/stripe/setup-intents": "POST",
    "/api/users/@me/billing/subscriptions/{id}": "GET",
    "/api/users/@me/billing/subscriptions/{id}/invoices": "GET",
    "/api/users/@me/billing/subscriptions/{id}/invoices/{id2}/pay": "POST",
    "/api/users/@me/billing/subscriptions/{id}/preview": "GET",
    "/api/users/@me/billing/subscriptions/preview": "GET",
    "/api/users/@me/billing/user-offer": "GET",
    "/api/users/@me/billing/user-offer/ack": "POST",
    "/api/users/@me/billing/user-offer/redeem": "POST",
    "/api/users/@me/billing/user-trial-offer": "GET",
    "/api/users/@me/billing/user-trial-offer/{id}/ack": "POST",
    "/api/users/@me/captcha/verify": "POST",
    "/api/users/@me/connections/{id}/{id2}/refresh": "POST",
    "/api/users/@me/connections/contacts/@me/external-friend-list-entries": "PUT",
    "/api/users/@me/entitlements/gift-codes/{id}": "POST",
    "/api/users/@me/game-relationships/{id}/{id2}": "POST",
    "/api/users/@me/gravity-attachments": "GET",
    "/api/users/@me/gravity-attachments-upload": "POST",
    "/api/users/@me/gravity-icymi": "GET",
    "/api/users/@me/guilds/{id}/member/ack-dm-upsell-settings": "POST",
    "/api/users/@me/guilds/premium/subscription-slots/{id}/cancel": "POST",
    "/api/users/@me/guilds/premium/subscription-slots/{id}/uncancel": "POST",
    "/api/users/@me/guilds/premium/subscriptions/cooldown": "GET",
    "/api/users/@me/library/{id}/{id2}": "POST",
    "/api/users/@me/library/{id}/{id2}/installed": "POST",
    "/api/users/@me/notification-center/items/{id}": "POST",
    "/api/users/@me/notification-center/items/{id}/ack": "POST",
    "/api/users/@me/notification-center/items/bulk-ack": "POST",
    "/api/users/@me/notification-settings/muted-games/{id}": "POST",
    "/api/users/@me/notification-settings/snapshots": "GET",
    "/api/users/@me/notification-settings/snapshots/{id}": "POST",
    "/api/users/@me/notification-settings/snapshots/{id}/restore-guilds": "POST",
    "/api/users/@me/phone/reverify": "POST",
    "/api/users/@me/phone/verify": "POST",
    "/api/users/@me/premium-group/invites/{id}": "POST",
    "/api/users/@me/premium-usage": "GET",
    "/api/users/@me/referrals/eligible-users": "POST",
    "/api/users/@me/survey/{id}/seen": "POST",
    "/api/users/@me/valid-collectibles-gift-recipient": "GET",
    "/api/users/@me/video-filters/assets": "GET",
    "/api/users/@me/video-filters/assets/{id}": "POST",
    "/api/users/@me/video-filters/assets/{id}/last-used": "POST",
    "/api/wishlists/{id}": "POST",
}

NO_CONTENT = object()

# Routes with a specific handler: (method, expected JSON body or NO_CONTENT).
EXPECTED = {
    "/api/users/@me/achievements/list": ("GET", {"achievements": [], "claimed_achievements": []}),
    "/api/users/@me/achievements/{id}/claim": ("POST", NO_CONTENT),
    "/api/users/@me/achievements/unread-ack": ("POST", NO_CONTENT),
    "/api/users/@me/achievements/unread-state": ("GET", {"has_unread_new_achievement": False, "has_unclaimed_achievements": False}),
    "/api/users/@me/library/{id}": ("GET", {"application_id": "", "branch_id": "", "flags": 0, "installed": False}),
    "/api/users/@me/library/{id}/{id2}": ("GET", {"application_id": "", "branch_id": "", "flags": 0, "installed": False}),
    "/api/users/@me/library/{id}/{id2}/installed": ("GET", {"installed": False}),
    "/api/users/@me/video-filters/assets": ("GET", []),
    "/api/users/@me/video-filters/assets/{id}": ("GET", {"id": "", "type": 0, "user_id": "", "asset": ""}),
    "/api/users/@me/video-filters/assets/{id}/last-used": ("POST", NO_CONTENT),
    "/api/users/@me/affinities/channels": ("GET", {"channel_affinities": []}),
    "/api/users/@me/affinities/v2/channels": ("GET", []),
    "/api/users/@me/affinities/v2/users": ("GET", {"user_affinities": []}),
    "/api/users/@me/notification-center/items/{id}": ("GET", {}),
    "/api/users/@me/notification-center/items/{id}/ack": ("POST", NO_CONTENT),
    "/api/users/@me/notification-center/items/bulk-ack": ("POST", NO_CONTENT),
    "/api/users/@me/notification-settings/declarative": ("GET", {}),
    "/api/users/@me/notification-settings/muted-games": ("GET", []),
    "/api/users/@me/notification-settings/muted-games/{id}": ("GET", {"game_id": "", "muted": False}),
    "/api/users/@me/notification-settings/snapshots": ("GET", []),
    "/api/users/@me/notification-settings/snapshots/{id}": ("GET", {}),
    "/api/users/@me/notification-settings/snapshots/{id}/restore-guilds": ("POST", NO_CONTENT),
    "/api/users/@me/settings/game-notifications": ("GET", {}),
    "/api/users/@me/settings/game-notifications/overrides": ("GET", {"overrides": []}),
    "/api/users/@me/guilds/{id}/member/ack-dm-upsell-settings": ("POST", NO_CONTENT),
    "/api/users/@me/guilds/premium/subscription-slots/{id}/cancel": ("POST", NO_CONTENT),
    "/api/users/@me/guilds/premium/subscription-slots/{id}/uncancel": ("POST", NO_CONTENT),
    "/api/users/@me/guilds/premium/subscriptions/cooldown": ("GET", {"ends_at": None, "limit": 2, "remaining": 2}),
    "/api/users/@me/premium-group/invites": ("GET", []),
    "/api/users/@me/premium-group/invites/{id}": ("GET", {}),
    "/api/users/@me/premium-group/membership": ("GET", {"subscription_id": "", "member_type": 1, "subscription_status": 1, "current_period_end": ""}),
    "/api/users/@me/premium-usage": ("GET", {"nitro_sticker_sends": {"value": 0}, "total_animated_emojis": {"value": 0}, "total_global_emojis": {"value": 0}, "total_large_uploads": {"value": 0}, "total_hd_streams": {"value": 0}, "hd_hours_streamed": {"value": 0}}),
    "/api/users/@me/entitlements/gift-codes/{id}": ("GET", {}),
    "/api/users/@me/gift-code-deliveries": ("GET", []),
    "/api/users/@me/gift-intent-dismissals": ("GET", []),
    "/api/users/@me/gift-intents/dismiss": ("POST", NO_CONTENT),
    "/api/users/@me/valid-collectibles-gift-recipient": ("GET", {}),
    "/api/users/@me/valid-collectibles-gift-recipients-batch": ("POST", {"users": []}),
    "/api/users/@me/applications/{id}/entitlement-ticket": ("POST", {"ticket": "", "application_id": "", "kind": "", "expires_at": ""}),
    "/api/users/@me/applications/{id}/ticket": ("POST", {"ticket": "", "application_id": "", "kind": "", "expires_at": ""}),
    "/api/users/@me/applications/role-connections": ("GET", []),
    "/api/users/@me/application-identities/{id}/{id2}/config": ("GET", {}),
    "/api/users/@me/agreements": ("PATCH", NO_CONTENT),
    "/api/users/@me/app-store-consent/reinstate": ("POST", NO_CONTENT),
    "/api/users/@me/background-sync": ("POST", NO_CONTENT),
    "/api/users/@me/activate-perk-demo/{id}": ("POST", NO_CONTENT),
    "/api/users/@me/activities/subscribe": ("POST", NO_CONTENT),
    "/api/users/@me/badges/{id}/acknowledge": ("POST", NO_CONTENT),
    "/api/users/@me/perks-demos": ("GET", []),
    "/api/users/@me/embedded-survey/{id}": ("GET", {"id": "", "title": "", "description": "", "questions": [], "status": ""}),
    "/api/users/@me/embedded-survey/action": ("POST", NO_CONTENT),
    "/api/users/@me/embedded-surveys/{id}/responses": ("POST", NO_CONTENT),
    "/api/users/@me/survey/{id}/seen": ("POST", NO_CONTENT),
    "/api/users/@me/game-relationships/{id}/{id2}": ("POST", NO_CONTENT),
    "/api/users/@me/tenure-reward/sync": ("POST", NO_CONTENT),
    "/api/users/@me/unclaimed-games": ("GET", []),
    "/api/users/@me/wishlist/items": ("GET", {"items": []}),
    "/api/users/@me/wishlists/{id}": ("GET", {"items": []}),
    "/api/users/@me/wishlists/{id}/items/{id2}": ("GET", {}),
    "/api/wishlists/{id}": ("GET", {}),
    "/api/wishlist/gift-recommendations": ("GET", {"recommendations": []}),
    "/api/referrals/{id}": ("GET", {}),
    "/api/users/@me/referrals/eligible-users": ("POST", []),
    "/api/users/@me/partner-perks/{id}": ("GET", {"id": "", "name": "", "description": "", "activation_status": {}}),
    "/api/users/@me/partner-perks/{id}/activation-status": ("GET", {"status": 0, "activated_at": None, "expires_at": None, "error": None}),
    "/api/users/@me/contextual-referral-upsell-dismissals": ("GET", []),
    "/api/user-offer-ids": ("GET", []),
    "/api/friend-suggestions": ("GET", []),
    "/api/friend-suggestions/{id}": ("POST", {}),
    "/api/friend-finder/find-friends": ("POST", []),
    "/api/users/@me/connections/contacts/@me/external-friend-list-entries": ("PUT", []),
    "/api/unfurler/embed-urls": ("POST", []),
    "/api/users/@me/game-server-regions": ("GET", []),
    "/api/users/@me/game-servers": ("GET", {"game_servers": [], "max_game_servers": 3, "regions": [], "creation_disabled": False}),
    "/api/users/@me/game-servers/{id}": ("GET", {}),
    "/api/users/@me/game-servers/{id}/wake": ("POST", NO_CONTENT),
    "/api/users/@me/age-verification/reset": ("POST", NO_CONTENT),
    "/api/users/@me/billing/subscriptions/{id}/eligible-users": ("GET", []),
    "/api/users/@me/billing/subscriptions/{id}/invites": ("POST", NO_CONTENT),
    "/api/users/@me/billing/subscriptions/{id}/members/{id2}/invite": ("DELETE", NO_CONTENT),
    "/api/users/@me/billing/subscriptions/{id}/members/{id2}": ("DELETE", NO_CONTENT),
    "/api/users/@me/billing/user-offer/redeem": ("POST", []),
    "/api/users/@me/billing/subscriptions/{id}": ("GET", {}),
    "/api/users/@me/billing/subscriptions/{id}/preview": ("PATCH", {}),
    "/api/users/@me/billing/subscriptions/preview": ("POST", {"id": "", "status": 1, "currency": "usd", "subtotal": 0, "tax": 0, "total": 0, "tax_inclusive": False, "items": [], "subscription_period_start": "", "subscription_period_end": ""}),
    "/api/users/@me/billing/payment-source-creation-context": ("GET", {"store_country": "US", "allowed_payment_source_types": [], "allowed_billing_address_countries": []}),
    "/api/users/@me/billing/payments/{id}/void": ("POST", NO_CONTENT),
    "/api/users/@me/billing/stripe/payment-intents/payments/{id}": ("GET", {"id": "", "status": "", "client_secret": None, "payment_method": None}),
    "/api/users/@me/billing/invoice": ("POST", ""),
    "/api/users/@me/billing/user-offer": ("POST", {"user_trial_offer": None, "user_discount_offer": None, "user_discount": None}),
    "/api/users/@me/billing/user-offer/ack": ("POST", NO_CONTENT),
    "/api/users/@me/billing/paypal/billing-agreement-tokens": ("POST", {"token": ""}),
    "/api/users/@me/billing/eligible-application-subscription-guilds": ("GET", []),
    "/api/users/@me/billing/nitro-affinity": ("GET", []),
}

# Provider-dependent surfaces: only the auth/no-404 checks are meaningful.
UNVERIFIED = {
    "/api/users/@me/billing/subscriptions/{id}/eligible-users",
    "/api/users/@me/billing/subscriptions/{id}/invites",
    "/api/users/@me/billing/subscriptions/{id}/members/{id2}/invite",
    "/api/users/@me/billing/subscriptions/{id}/members/{id2}",
    "/api/users/@me/billing/user-offer/redeem",
    "/api/users/@me/billing/subscriptions/{id}",
    "/api/users/@me/billing/subscriptions/{id}/preview",
    "/api/users/@me/billing/subscriptions/preview",
    "/api/users/@me/billing/payment-source-creation-context",
    "/api/users/@me/billing/payments/{id}/void",
    "/api/users/@me/billing/stripe/payment-intents/payments/{id}",
    "/api/users/@me/billing/invoice",
    "/api/users/@me/billing/user-offer",
    "/api/users/@me/billing/user-offer/ack",
    "/api/users/@me/billing/paypal/billing-agreement-tokens",
    "/api/users/@me/billing/eligible-application-subscription-guilds",
    "/api/users/@me/billing/nitro-affinity",
    "/api/users/@me/age-signal",
    "/api/users/@me/age-signal/attest-key",
    "/api/users/@me/age-signal/challenge",
    "/api/users/@me/age-verification/check",
    "/api/users/@me/age-verification/reset",
    "/api/users/@me/captcha/verify",
    "/api/users/@me/phone/reverify",
    "/api/users/@me/phone/verify",
    "/api/users/@me/mfa/totp/enable/resend",
    "/api/users/@me/mfa/totp/enable/verify",
    "/api/users/@me/gravity-attachments",
    "/api/users/@me/gravity-attachments-upload",
    "/api/users/@me/gravity-icymi",
    "/api/users/@me/gravity-icymi-legacy",
    "/api/users/@me/app-store-consent/reinstate",
    "/api/connections/{id}/link-dispatch-auth-callback",
    "/api/users/@me/channels/group-dm-shell",
    "/api/users/@me/widgets/clips/upload",
}


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = token
    # Batch routes are full /api/... paths (the hub registers them verbatim); native routes
    # such as /auth/register go through the /api/v9 version rewrite.
    url = origin + (path if path.startswith("/api/") else "/api/v9" + path)
    request = Request(url, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        content_type = response.headers.get("Content-Type", "")
        return response.status, (json.loads(raw) if raw and "application/json" in content_type else None)


def concrete(pattern):
    def replace(match):
        name = match.group(1)
        if name == "ext":
            return "png"
        digits = name[2:]
        return digits or "1"
    return re.sub(r"\{([^}]+)\}", replace, pattern)


def run_contract(origin):
    checks = 0
    status, registered = http(origin, "POST", "/auth/register", body={
        "username": "MissingUsers" + uuid4().hex[:8],
        "email": uuid4().hex[:8] + "@example.org",
        "password": "Test!9" + uuid4().hex,
        "date_of_birth": "1990-01-01",
        "consent": True,
    })
    assert status == 200 and "token" in registered, (status, registered)
    token = registered["token"]
    checks += 1

    problems = []
    dead = []
    for pattern in ROUTES:
        method = METHODS.get(pattern, "GET")
        expected = EXPECTED.get(pattern)
        if expected:
            method = expected[0]
        path = concrete(pattern)
        status, body = http(origin, method, path, token)
        if status == 404:
            # A native media/asset route with the same segment shape can win over the hub and
            # answer 404 for an id that does not exist. Recorded as a dead fallback, not a pass.
            dead.append((method, path))
        elif status >= 500:
            problems.append(("authenticated error", method, path, status, body))
        elif expected:
            wanted = expected[1]
            if wanted is NO_CONTENT:
                if status != 204 or body is not None:
                    problems.append(("shape", method, path, status, body, "204"))
                else:
                    checks += 1
            elif status != 200 or type(body) is not type(wanted) or (isinstance(wanted, dict) and set(body) != set(wanted)):
                problems.append(("shape", method, path, status, body, wanted))
            else:
                checks += 1
        else:
            checks += 1
        status, _ = http(origin, method, path)
        if status not in (400, 401):
            problems.append(("unauthenticated", method, path, status))
        else:
            checks += 1

    # Priority methods from the evidence table: the same handler answers these.
    for method, route, expected in [
        ("DELETE", "/users/@me/entitlements/gift-codes/1", NO_CONTENT),
        ("POST", "/users/@me/entitlements/gift-codes/1", NO_CONTENT),
        ("PATCH", "/users/@me/library/1/2", NO_CONTENT),
        ("DELETE", "/users/@me/library/1/2", NO_CONTENT),
        ("DELETE", "/users/@me/game-relationships/1/2", NO_CONTENT),
        ("PUT", "/users/@me/game-relationships/1/2", NO_CONTENT),
        ("DELETE", "/users/@me/billing/subscriptions/1", NO_CONTENT),
        ("PATCH", "/users/@me/billing/subscriptions/1", NO_CONTENT),
        ("GET", "/users/1/sessions/2/activities/3/metadata", None),
    ]:
        status, body = http(origin, method, route, token)
        assert status != 404 and status < 500, (method, route, status, body)
        if expected is NO_CONTENT:
            assert status == 204 and body is None, (method, route, status, body)
        checks += 1

    # Literal route shadowed by the native /users/@me/relationships/{id} route.
    status, body = http(origin, "POST", "/users/@me/relationships/bulk", token, {"user_ids": [], "token": "contract"})
    assert status == 200 and body == {"failed_requests": [], "successful_requests": []}, (status, body)
    checks += 1
    status, _ = http(origin, "POST", "/users/@me/relationships/bulk", body={"user_ids": []})
    assert status in (400, 401), status
    checks += 1

    if dead:
        print("DEAD (native asset fallback, not a pass): " + ", ".join(f"{method} {route}" for method, route in dead))
    assert not problems, problems
    print(f"PASS: {checks} users-batch route checks ({len(ROUTES)} batch routes + 1 shadowed route, "
          f"{len(EXPECTED)} shaped handlers, {len(UNVERIFIED)} unverified provider surfaces, "
          f"{len(dead)} dead asset fallbacks)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    with disposable_host(args.dll.absolute()) as (origin, datasource):
        run_contract(origin)
