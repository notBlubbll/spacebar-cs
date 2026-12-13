"""Guild-space / home-tab ("Server Guide") behavior contract.

By default this creates a disposable SpacebarCheck<random> LocalDB, migrates it and starts the
already-built server DLL on a free loopback port. Pass --origin only to reuse a loopback host
you already started and own.

    python Test/Spacebar.Server/contracts/space_home_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll

The host must permit registration, guild creation, discoverable self-join and channel creation.
Rows are unique to this test.
"""

import argparse
from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None


def run_contract(origin):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result.get("code") if isinstance(result, dict) else result)
        checks += 1
        return result

    def register(label):
        name = "Space" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, owner_id = register("Owner")
    member, member_id = register("Member")
    outsider, _ = register("Outsider")
    guild = call("POST", "/guilds", owner, {"name": "SpaceHome-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
    call("PUT", f"/guilds/{gid}/members/@me", member)
    channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "resources", "type": 0}, expected=201)
    cid = channel["id"]
    other_channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "resources-2", "type": 0}, expected=201)
    cid2 = other_channel["id"]

    try:
        # Authorization: membership and MANAGE_GUILD gating.
        call("GET", f"/guilds/{gid}/space", outsider, expected=404)
        call("PUT", f"/guilds/{gid}/space", member, {"widgets": []}, expected=403)
        call("GET", f"/guilds/{gid}/space/settings", member, expected=403)
        call("GET", f"/guilds/{gid}/space/widgets/catalog", member, expected=403)

        # Default (never configured) guild_space is unpublished (draft): non-managers get 404
        # ("Unknown Server Hub"), managers can still see it to configure it.
        call("GET", f"/guilds/{gid}/space", member, expected=404)
        default_space = call("GET", f"/guilds/{gid}/space", owner)
        assert default_space["guild_id"] == gid
        default_widgets = {w["type"] for w in default_space["widgets"]}
        assert default_widgets == {"leaderboard", "whiteboard", "popular_games"}

        # Catalog lists the known widget types with per-type instance caps.
        catalog = call("GET", f"/guilds/{gid}/space/widgets/catalog", owner)["widgets"]
        catalog_types = {w["type"]: w["max_instances"] for w in catalog}
        assert catalog_types == {"leaderboard": 1, "popular_games": 1, "whiteboard": 1, "image_text": 3}

        # Settings default: enabled, draft (publish_status 0).
        assert call("GET", f"/guilds/{gid}/space/settings", owner) == {"enabled": True, "publish_status": 0}

        # Publishing flips visibility for non-managers; disabling hides it again and forces
        # publish_status back to draft (0), matching the upstream guild_space state machine.
        published = call("PATCH", f"/guilds/{gid}/space/settings", owner, {"publish_status": 1})
        assert published["publish_status"] == 1
        visible = call("GET", f"/guilds/{gid}/space", member)
        assert visible["guild_id"] == gid
        disabled = call("PATCH", f"/guilds/{gid}/space/settings", owner, {"enabled": False})
        assert disabled == {"enabled": False, "publish_status": 0}
        call("GET", f"/guilds/{gid}/space", member, expected=404)
        call("PATCH", f"/guilds/{gid}/space/settings", owner, {"enabled": True, "publish_status": 1})

        # PUT /space: per-type cap enforcement, image_text requires text or image, unknown types
        # rejected, and re-submitting the same id/type/position is a no-op rename (no id churn).
        call("PUT", f"/guilds/{gid}/space", owner, {"widgets": [
            {"type": "leaderboard", "position": {"column": 0, "order": 0}},
            {"type": "leaderboard", "position": {"column": 0, "order": 1}},
        ]}, expected=400)
        call("PUT", f"/guilds/{gid}/space", owner, {"widgets": [
            {"type": "image_text", "position": {"column": 0, "order": 0}, "config": {}},
        ]}, expected=400)
        call("PUT", f"/guilds/{gid}/space", owner, {"widgets": [
            {"type": "not_a_widget", "position": {"column": 0, "order": 0}},
        ]}, expected=400)
        updated = call("PUT", f"/guilds/{gid}/space", owner, {
            "header": {"custom_banner": "banner-asset"},
            "widgets": [
                {"type": "leaderboard", "position": {"column": 0, "order": 0}},
                {"type": "image_text", "position": {"column": 1, "order": 0}, "config": {"title": "Hi", "text": "Welcome"}},
            ],
        })
        assert updated["header"]["custom_banner_hash"] == "banner-asset"
        widget_ids = [w["id"] for w in updated["widgets"]]
        assert len(widget_ids) == 2
        again = call("PUT", f"/guilds/{gid}/space", owner, {"widgets": [
            {"id": widget_ids[0], "type": "leaderboard", "position": {"column": 0, "order": 0}},
            {"id": widget_ids[1], "type": "image_text", "position": {"column": 1, "order": 0}, "config": {"text": "Still here"}},
        ]})
        assert [w["id"] for w in again["widgets"]] == widget_ids

        # Hydrate: shape-correct data for recognized/requested ids only; an overlong or
        # non-numeric id in the query string is silently dropped, not a 400.
        hydrated = call("GET", f"/guilds/{gid}/space/widgets/hydrate?widget_ids={widget_ids[0]},{'9' * 21},abc", member)
        assert [w["id"] for w in hydrated["widgets"]] == [widget_ids[0]]
        assert "entries" in hydrated["widgets"][0]["data"]

        # new-member-welcome: default shape, then PUT validates welcome-message caps and binds
        # new_member_actions/resource_channels to real channels in this guild (unknown -> 404).
        default_home = call("GET", f"/guilds/{gid}/new-member-welcome", member)
        assert default_home == {"guild_id": gid, "enabled": False, "welcome_message": {"author_ids": [], "message": ""},
                                 "new_member_actions": [], "resource_channels": []}
        call("PUT", f"/guilds/{gid}/new-member-welcome", member, {"enabled": True}, expected=403)
        call("PUT", f"/guilds/{gid}/new-member-welcome", owner, {
            "new_member_actions": [{"channel_id": "999999999999999999"}],
        }, expected=404)
        home = call("PUT", f"/guilds/{gid}/new-member-welcome", owner, {
            "enabled": True,
            "welcome_message": {"author_ids": [owner_id], "message": "Welcome!"},
            "new_member_actions": [{"channel_id": cid, "title": "Say hi"}],
            "resource_channels": [{"channel_id": cid, "title": "Resources"}, {"channel_id": cid2}],
        })
        assert home["enabled"] is True
        assert home["welcome_message"] == {"author_ids": [owner_id], "message": "Welcome!"}
        assert [a["channel_id"] for a in home["new_member_actions"]] == [cid]
        assert {r["channel_id"] for r in home["resource_channels"]} == {cid, cid2}

        # new-member-actions: GET (member + completion tracking), PATCH icon/emoji (manager only,
        # mutually exclusive), unknown/non-action channel 404s.
        assert call("GET", f"/guilds/{gid}/new-member-actions", member) == {"channel_actions": {}}
        call("PATCH", f"/guilds/{gid}/new-member-actions/{cid}", member, {"icon": "\U0001F44B"}, expected=403)
        patched_action = call("PATCH", f"/guilds/{gid}/new-member-actions/{cid}", owner, {"icon": "\U0001F44B"})
        assert patched_action["icon"] == "\U0001F44B" and patched_action["emoji"] is None
        call("PATCH", f"/guilds/{gid}/new-member-actions/{cid2}", owner, {"icon": "x"}, expected=404)

        # new-member-action (singular): per-member completion tracking. Unknown channel 404s,
        # a real action channel 204s idempotently, and shows up afterwards in the plural GET.
        call("POST", f"/guilds/{gid}/new-member-action/{cid2}", member, expected=404)
        call("POST", f"/guilds/{gid}/new-member-action/{cid}", member, expected=204)
        call("POST", f"/guilds/{gid}/new-member-action/{cid}", member, expected=204)
        completed = call("GET", f"/guilds/{gid}/new-member-actions", member)
        assert completed == {"channel_actions": {cid: {"completed": True}}}

        # A non-member (even a DISCOVERABLE lurker) is UNKNOWN_MEMBER (404 10007), not
        # MISSING_ACCESS: discord-oss getPermission throws EntityNotFound(Member) before the
        # MANAGE_GUILD check on all three new-member routes.
        for method, path, body in (
            ("GET", f"/guilds/{gid}/new-member-welcome", None),
            ("GET", f"/guilds/{gid}/new-member-actions", None),
            ("POST", f"/guilds/{gid}/new-member-action/{cid}", None),
        ):
            denied = call(method, path, outsider, body, expected=404)
            assert denied["code"] == 10007, (method, path, denied)

        # resource-channels: PUT icon (manager only); clearing the emoji when an icon is set;
        # unregistered channel 404s.
        call("PUT", f"/guilds/{gid}/resource-channels/{cid}", member, {"icon": "\U0001F4CE"}, expected=403)
        resource = call("PUT", f"/guilds/{gid}/resource-channels/{cid}", owner, {"icon": "\U0001F4CE"})
        assert resource["icon"] == "\U0001F4CE" and resource["emoji"] is None
        call("PUT", f"/guilds/{gid}/resource-channels/{cid2}", owner, {"icon": "x"})
        call("PUT", f"/guilds/{gid}/resource-channels/999999999999999999", owner, {"icon": "x"}, expected=404)

        # incident-actions: pause invites/dms up to 24h, reject longer pauses, and clearing a
        # manual pause also resumes any matching Security/RaidProtection automatic pause (best
        # effort here: no automatic pause was triggered, so this just exercises the no-op path).
        call("PUT", f"/guilds/{gid}/incident-actions", member, {}, expected=403)
        soon = (datetime.now(timezone.utc) + timedelta(hours=1)).isoformat()
        too_far = (datetime.now(timezone.utc) + timedelta(hours=25)).isoformat()
        call("PUT", f"/guilds/{gid}/incident-actions", owner, {"invites_disabled_until": too_far}, expected=400)
        incidents = call("PUT", f"/guilds/{gid}/incident-actions", owner, {
            "invites_disabled_until": soon, "dms_disabled_until": soon, "lockdown_duration_hours": 2,
        })
        assert incidents["invites_disabled_until"] is not None and incidents["dms_disabled_until"] is not None
        assert incidents["lockdown_duration_hours"] == 2
        cleared = call("PUT", f"/guilds/{gid}/incident-actions", owner, {})
        assert cleared["invites_disabled_until"] is None and cleared["dms_disabled_until"] is None
        assert cleared["lockdown_duration_hours"] is None
    finally:
        call("DELETE", f"/guilds/{gid}", owner, expected=204)
    print(f"PASS: {checks} guild-space/home-tab HTTP checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll",
                        help="Already-built server DLL used when this script starts its own host")
    parser.add_argument("--origin", help="Loopback origin of an already-running disposable host")
    parser.add_argument("--disposable-host", action="store_true", help="Confirm a supplied --origin host/database is new and disposable")
    args = parser.parse_args()
    if args.origin:
        if not args.disposable_host or urlparse(args.origin).hostname not in ("127.0.0.1", "localhost", "::1"):
            parser.error("Use a loopback fresh test host and explicitly pass --disposable-host")
        run_contract(args.origin.rstrip("/"))
    else:
        with disposable_host(args.dll) as (origin, _datasource):
            run_contract(origin)
