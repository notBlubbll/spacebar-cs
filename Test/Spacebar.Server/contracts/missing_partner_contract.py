"""Canary-client partner batch contract: partner SDK storefront, conference mode,
game-organization invites, networking tokens and layouts.

Boots a disposable SpacebarCheck<random> LocalDB instance and a freshly started native host,
registers a user, creates an application and a guild, then walks every route in the batch:
an authenticated request must not 404, an unauthenticated one must be 400/401, and each
implemented handler must return its documented shape.

unverified: the storefront/conference/networking payloads are client-internal canary shapes.
Discord's partner back end is not reachable from this host, so only the local projection is
asserted (empty skus/entitlements, no pricing or eligibility decisions).

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/missing_partner_contract.py
"""

import argparse
from pathlib import Path
from uuid import uuid4

from accounts_apps_extra_contract import http, register
from disposable_host import disposable_host

PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"


def run_contract(origin, datasource):
    checks = 0

    token, user_id, _ = register(origin, "MissingPartner")

    status, application = http(origin, "POST", "/applications", token,
                               {"name": "MissingPartnerApp-" + uuid4().hex[:8]})
    assert status == 200, (status, application)
    application_id = application["id"]

    status, guild = http(origin, "POST", "/guilds", token,
                         {"name": "MissingPartnerGuild-" + uuid4().hex[:8]})
    assert status == 201, (status, guild)
    guild_id = guild["id"]

    conference_id = "123456789012345678"
    invite_id = "223456789012345678"
    organization_id = "523456789012345678"
    sku_id = "323456789012345678"
    storefront_id = "423456789012345678"

    # Seed the conference channel and game invite that the per-id routes read back.
    status, channel = http(origin, "POST", f"/conference-mode/{conference_id}/channels", token,
                           {"name": "stage", "type": 2})
    assert status == 200 and channel["id"], (status, channel)
    channel_id = channel["id"]
    status, invite = http(origin, "POST", f"/game-organization-invites/{invite_id}", token,
                          {"organization_id": organization_id, "organization_name": "Test Org"})
    assert status == 200 and invite["organization_id"] == organization_id, (status, invite)

    routes = [
        ("GET", f"/conference-mode/{conference_id}/channels", list),
        ("GET", f"/conference-mode/channels/{channel_id}", dict),
        ("GET", f"/conference-mode/channels/{channel_id}/users", list),
        ("POST", "/conference-mode/conference", dict),
        ("POST", "/conference-mode/events", dict),
        ("GET", "/conference-mode/guilds", list),
        ("GET", f"/game-organization-invites/{invite_id}", dict),
        ("GET", f"/game-organization-invites/{invite_id}/characters", list),
        ("POST", f"/game-organization-invites/{invite_id}/join", dict),
        ("GET", f"/layouts/{guild_id}/{user_id}", dict),
        ("POST", "/networking/token", dict),
        ("GET", f"/partner-sdk/applications/{application_id}/application-storefront", dict),
        ("GET", f"/partner-sdk/applications/{application_id}/storefront/{storefront_id}/preview", dict),
        ("GET", f"/partner-sdk/applications/{application_id}/storefront/skus/{sku_id}", dict),
        ("GET", f"/partner-sdk/applications/{application_id}/storefront/skus/{sku_id}/eligibility", dict),
        ("GET", f"/partner-sdk/applications/{application_id}/storefronts/preview", dict),
        ("GET", f"/partner-sdk/guilds/{guild_id}/application-storefront", dict),
        ("GET", f"/partner-sdk/guilds/{guild_id}/application-storefront/announcement", dict),
        ("GET", f"/partner-sdk/guilds/{guild_id}/application-storefront/skus/{sku_id}", dict),
        ("GET", "/partner-sdk/storefront-launch-announcement", dict),
        ("POST", "/partners/apply", dict),
        ("GET", "/partners/connections", list),
    ]

    for method, path, expected in routes:
        body = {} if method in ("POST", "PUT", "PATCH") else None
        status, result = http(origin, method, path, token, body)
        assert status != 404, ("authenticated must not 404", method, path, status, result)
        assert isinstance(result, expected), ("shape", method, path, expected.__name__, result)
        checks += 1
        status, result = http(origin, method, path, None, body)
        assert status in (400, 401), ("unauthenticated must be 400/401", method, path, status, result)
        checks += 1

    # The shapes are scoped to the ids in the request, not just empty dictionaries.
    _, storefront = http(origin, "GET", f"/partner-sdk/applications/{application_id}/application-storefront", token)
    assert storefront["application_id"] == application_id and isinstance(storefront["storefront"], dict), storefront
    assert storefront["skus"] == [] and storefront["storefront"]["published"] is False, storefront
    _, eligibility = http(origin, "GET",
                          f"/partner-sdk/applications/{application_id}/storefront/skus/{sku_id}/eligibility", token)
    assert eligibility["sku_id"] == sku_id and eligibility["eligible"] is False, eligibility
    assert eligibility["reasons"] == [], eligibility
    _, announcement = http(origin, "GET",
                           f"/partner-sdk/guilds/{guild_id}/application-storefront/announcement", token)
    assert announcement["guild_id"] == guild_id and announcement["announcement"] is None, announcement
    _, applied = http(origin, "POST", "/partners/apply", token, {"application_type": "game"})
    assert applied["status"] == "pending" and applied["user_id"] == user_id, applied
    _, joined = http(origin, "POST", f"/game-organization-invites/{invite_id}/join", token, {})
    assert joined["invite_id"] == invite_id and joined["organization_id"] == organization_id, joined
    checks += 5

    print(f"PASS: {checks} missing partner-batch checks across {len(routes)} routes")
    print("unverified: partner storefront/conference/networking payloads are local empty "
          "projections; provider pricing, eligibility and entitlements are not available on this host")


def main(dll):
    with disposable_host(dll) as (origin, datasource):
        run_contract(origin, datasource)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
