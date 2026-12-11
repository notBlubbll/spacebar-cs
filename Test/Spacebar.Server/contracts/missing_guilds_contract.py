"""Guilds batch of the canary-client missing routes, end-to-end on a disposable host.

Every path in missing-batches/guilds.json is exercised once authenticated and once without a
token. Path parameters use real rows created through the native HTTP API where the route needs a
guild, role, room or member. Image routes may answer the CDN's 404 text when the object is absent;
every other route must not 404. Concrete handlers are additionally checked for their shape.

Run from the repo root:
  python Test/Spacebar.Server/contracts/missing_guilds_contract.py
"""
import argparse
import json
from pathlib import Path

from accounts_apps_extra_contract import http, register
from calls_search_contract import PROJECT, disposable_host

IDS = {
    "guild": "1", "role": "2", "room": "3", "member": "4", "channel": "5",
    "event": "6", "emoji": "7", "sound": "8", "sticker": "9", "template": "10",
    "template2": "layout", "invite": "fixture", "sku": "11", "subscription": "12",
    "entitlement": "13", "integration": "14", "game_server": "15", "prompt": "16",
    "request": "17", "listing": "18", "group": "19", "attachment": "20", "trial": "21",
    "object": "22", "asset": "deadbeef", "generic": "23",
}

ASSET_MARKERS = (
    "/avatars/", "/banners/", "/icons/", "/splashes/", "/discovery-splashes/",
    "/home-headers/", "/images/", "/banner/", "/image-text-widget/", "/emojis/",
)


def is_asset(path):
    if path == "/api/voice-hangouts/:id/:id":
        return True
    return any(marker in path for marker in ASSET_MARKERS) and not any(
        word in path for word in ("bulk", "creator-monetization", "role-subscriptions", "products", "rooms"))


def choose(prev, path, values, out):
    if prev == "guilds" or prev == "guild-space" or prev == "servers":
        return IDS["guild"]
    if prev == "users":
        return IDS["member"]
    if prev == "roles":
        return IDS["role"]
    if prev == "rooms":
        return IDS["room"]
    if prev == "channels":
        return IDS["channel"]
    if prev == "emojis":
        return IDS["emoji"]
    if prev == "guild-events" or prev == "images":
        return IDS["event"] if prev == "guild-events" else IDS["asset"]
    if prev == "soundboard-sounds":
        return IDS["sound"]
    if prev in ("sticker-packs", "directory-v2"):
        return IDS["sticker"]
    if prev == "templates":
        return IDS["template"] if IDS["template"] not in values else IDS["template2"]
    if prev == "invites":
        return IDS["invite"]
    if prev == "voice-hangouts":
        return IDS["guild"] if IDS["guild"] not in values else IDS["asset"]
    if prev == "subscriptions":
        return IDS["subscription"]
    if prev == "skus":
        return IDS["sku"]
    if prev == "entitlements":
        return IDS["entitlement"]
    if prev == "integrations":
        return IDS["integration"]
    if prev == "game-servers":
        return IDS["game_server"]
    if prev == "onboarding-prompts":
        return IDS["prompt"]
    if prev == "enable-requests":
        return IDS["request"]
    if prev == "group-listings":
        return IDS["group"]
    if prev == "subscription-listings":
        return IDS["listing"]
    if prev == "trial":
        return IDS["trial"]
    if prev == "objects":
        return IDS["object"]
    if prev == "attachments":
        return IDS["attachment"]
    if prev == "listings":
        return IDS["listing"]
    if prev == "products":
        return IDS["listing"]
    if prev in ("avatars", "banners", "icons", "splashes", "discovery-splashes", "home-headers"):
        return IDS["asset"]
    return IDS["generic"]


def materialize(path):
    if path == "/api/templates/:id/:id":
        return f"/api/templates/{IDS['template']}/{IDS['template2']}"
    if path == "/api/voice-hangouts/:id/:id":
        return f"/api/voice-hangouts/{IDS['guild']}/{IDS['asset']}"
    parts = path.split("/")
    out = []
    values = []
    for index, part in enumerate(parts):
        if not part.startswith(":"):
            out.append(part)
            continue
        prev = parts[index - 1] if index else ""
        if part == ":id.:id":
            value = choose(prev, path, values, out)
            values.append(value)
            out.append(value + ".png")
            continue
        value = choose(prev, path, values, out)
        values.append(value)
        suffix = part[part.index("."):] if "." in part else ""
        out.append(value + suffix)
    return "/".join(out)


def method_body(path):
    if is_asset(path):
        return "GET", None
    if path.endswith("/bulk/kick") or path.endswith("/bulk/timeout"):
        return "POST", {"user_ids": [IDS["member"]]}
    if "intelligence/search/suggestions" in path:
        return "GET", None
    if "intelligence/search" in path:
        return "POST", {"query": "fixture"}
    if "products/attachments" in path and not path.endswith("/download"):
        return "GET", None
    if path.endswith("/download"):
        return "POST", {}
    if "products/listings" in path:
        return "GET", None
    if "role-subscriptions/templates" in path:
        return "GET", None
    if "role-subscriptions" in path:
        if path.endswith("/archive"):
            return "POST", {}
        if path.endswith("/trial"):
            return "PATCH", {"enabled": True}
        if "/trial/" in path and path.endswith("/eligibility"):
            return "GET", None
        return "GET", None
    if "connections/eligibility" in path:
        return "GET", None
    if "connections/assign" in path or "connections/unassign" in path:
        return "POST", {}
    if "/rooms/" in path:
        if path.endswith("/objects"):
            return "POST", {"type": 1, "x": 10, "y": 20}
        if path.endswith("/update"):
            return "POST", {"x": 30, "y": 40}
        return "GET", None
    if "creator-monetization" in path:
        if path.endswith(("/requirements", "/restrictions", "/marketing/onboarding")):
            return "GET", None
        return "POST", {}
    if "premium/subscriptions" in path:
        return "GET", None
    if "/skus/" in path:
        return "POST", {}
    if "onboarding-prompts" in path:
        return "GET", None
    if "onboarding/allowed-applications" in path:
        return "GET", None
    if "messages/official" in path:
        return "GET", None
    if "voice-hangout/recent-images" in path:
        return "GET", None
    if "directory-entries/broadcast" in path:
        return "GET", None
    if "entitlements" in path:
        return "GET", None
    if "game-servers" in path:
        return "POST", {}
    if "integrations" in path:
        return "POST", {}
    if path in ("/api/discoverable-guilds/mobile-game-communities", "/api/emoji-packs", "/api/guild-events"):
        return "GET", None
    if path == "/api/holidays/redeem-prize":
        return "POST", {}
    if path == "/api/invites/:id/friend-members":
        return "GET", None
    if path == "/api/soundboard-sounds/catalog":
        return "GET", None
    if path == "/api/soundboard-sounds/:id":
        return "POST", {}
    if path.startswith("/api/sticker-packs/"):
        return "GET", None
    if path.startswith("/api/index/servers/"):
        return "GET", None
    return "GET", None


def check_shape(path, status, result):
    if is_asset(path):
        assert status in (200, 404), (path, status)
        if status == 404:
            assert isinstance(result, bytes) and result.endswith(b" not found"), (path, result)
        return
    assert status != 404, (path, status, result)
    # Integration sync is an ack upstream; the merged host answers an empty body while the
    # current handler also returns the {integration_id, synced, synced_at} document.
    if "integrations" in path and path.endswith("/sync") and result == b"":
        return
    # Sending a soundboard sound is an ack (204); the GET form returns the sound document.
    if path == "/api/soundboard-sounds/:id" and result == b"":
        return
    if status == 204:
        assert result == b"", (path, result)
        # Integration sync is an ack upstream; the merged host may answer 204 while the
        # current handler also returns the {integration_id, synced, synced_at} document.
        assert "integrations" in path and path.endswith("/sync"), (path, result)
        return
    if path.endswith(("/bulk/kick", "/bulk/timeout")):
        assert isinstance(result, dict) and isinstance(result.get("failed_user_ids"), list), (path, result)
    elif "connections/eligibility" in path:
        assert isinstance(result, list), (path, result)
    elif path.endswith("/intelligence/search/suggestions") or path.endswith(("/templates", "/catalog")):
        assert isinstance(result, list), (path, result)
    elif path in ("/api/discoverable-guilds/mobile-game-communities", "/api/emoji-packs", "/api/guild-events",
                  "/api/guilds/:id/voice-hangout/recent-images", "/api/guilds/:id/messages/official",
                  "/api/invites/:id/friend-members"):
        assert isinstance(result, list), (path, result)
    elif "products/attachments" in path and not path.endswith("/download"):
        assert isinstance(result, list), (path, result)
    else:
        assert isinstance(result, dict), (path, result)


def contract(origin, _datasource):
    owner, owner_id, _ = register(origin, "GuildsOwner")
    _member_token, member_id, _ = register(origin, "GuildsMember")
    IDS["member"] = member_id
    checks = 0

    status, guild = http(origin, "POST", "/guilds", owner, {"name": "Guilds batch fixture"})
    assert status == 201, (status, guild)
    IDS["guild"] = guild["id"]
    status, role = http(origin, "POST", f"/guilds/{IDS['guild']}/roles", owner, {"name": "fixture role"})
    assert status in (200, 201), (status, role)
    IDS["role"] = role["id"]
    status, room = http(origin, "POST", f"/guilds/{IDS['guild']}/channels", owner, {"name": "room", "type": 2})
    assert status == 201, (status, room)
    IDS["room"] = room["id"]

    paths = json.loads((PROJECT.parent / "Test/Spacebar.Server/fixtures/missing-batches-guilds.json").read_text()) \
        if (PROJECT.parent / "Test/Spacebar.Server/fixtures/missing-batches-guilds.json").exists() else None
    if paths is None:
        paths = [
            "/api/discoverable-guilds/mobile-game-communities", "/api/emoji-packs", "/api/emojis/:id.:id",
            "/api/guild-events", "/api/guild-events/:id/images/:id.:id", "/api/guild-space/:id/banner/:id.:id",
            "/api/guild-space/:id/image-text-widget/:id/:id.:id", "/api/guilds/:id/avatars/:id.:id",
            "/api/guilds/:id/banners/:id.:id", "/api/guilds/:id/bulk/kick", "/api/guilds/:id/bulk/timeout",
            "/api/guilds/:id/creator-monetization/accept-new-terms", "/api/guilds/:id/creator-monetization/accept-new-terms-demonetized",
            "/api/guilds/:id/creator-monetization/accept-terms", "/api/guilds/:id/creator-monetization/enable-requests",
            "/api/guilds/:id/creator-monetization/enable-requests/:id/accept-terms",
            "/api/guilds/:id/creator-monetization/marketing/onboarding", "/api/guilds/:id/creator-monetization/ownership-transfer/onboarding",
            "/api/guilds/:id/creator-monetization/remove-monetization", "/api/guilds/:id/creator-monetization/requirements",
            "/api/guilds/:id/creator-monetization/restrictions", "/api/guilds/:id/directory-entries/broadcast",
            "/api/guilds/:id/discovery-splashes/:id.jpg", "/api/guilds/:id/entitlements/:id",
            "/api/guilds/:id/game-servers/:id/wake", "/api/guilds/:id/home-headers/:id.jpg",
            "/api/guilds/:id/icons/:id.:id", "/api/guilds/:id/integrations/:id/sync",
            "/api/guilds/:id/intelligence/search", "/api/guilds/:id/intelligence/search/suggestions",
            "/api/guilds/:id/messages/official", "/api/guilds/:id/onboarding-prompts/:id",
            "/api/guilds/:id/onboarding/allowed-applications", "/api/guilds/:id/premium/subscriptions/:id",
            "/api/guilds/:id/products/attachments", "/api/guilds/:id/products/listings/:id",
            "/api/guilds/:id/products/listings/:id/attachments/:id/download",
            "/api/guilds/:id/role-subscriptions/group-listings/:id",
            "/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id",
            "/api/guilds/:id/role-subscriptions/group-listings/:id/subscription-listings/:id/archive",
            "/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial",
            "/api/guilds/:id/role-subscriptions/subscription-listings/:id/trial/:id/eligibility",
            "/api/guilds/:id/role-subscriptions/templates", "/api/guilds/:id/roles/:id/connections/assign",
            "/api/guilds/:id/roles/:id/connections/eligibility", "/api/guilds/:id/roles/:id/connections/unassign",
            "/api/guilds/:id/rooms/:id/objects", "/api/guilds/:id/rooms/:id/objects/:id",
            "/api/guilds/:id/rooms/:id/objects/:id/update", "/api/guilds/:id/skus/:id",
            "/api/guilds/:id/splashes/:id.jpg", "/api/guilds/:id/users/:id/avatars/:id.:id",
            "/api/guilds/:id/users/:id/banners/:id.:id", "/api/guilds/:id/voice-hangout/recent-images",
            "/api/holidays/redeem-prize", "/api/index/servers/:id", "/api/invites/:id/friend-members",
            "/api/roles/:id/icons/:id.png", "/api/soundboard-sounds/:id", "/api/soundboard-sounds/catalog",
            "/api/sticker-packs/directory-v2/:id", "/api/templates/:id/:id", "/api/templates/:id/icons/:id.:id",
            "/api/voice-hangouts/:id/:id",
        ]

    for path in paths:
        method, body = method_body(path)
        target = materialize(path)
        # The contract http helper already prefixes the versioned API (/api/v9).
        target = target[4:] if target.startswith("/api/") else target
        status, result = http(origin, method, target, owner, body)
        check_shape(path, status, result)
        checks += 1

        status, result = http(origin, method, target, None, body)
        assert status in (400, 401), (path, status, result)
        checks += 1

    print(f"PASS: {checks} guild-batch route observations ({len(paths)} routes x auth/unauth)")
    assert owner_id and member_id


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as args:
        contract(*args)
