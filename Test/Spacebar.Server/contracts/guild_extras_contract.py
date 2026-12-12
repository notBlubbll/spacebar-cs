"""Guild-extras depth contract for the meowcord harvest family.

Covers new-member actions/welcome, powerups, prune preview, regions, request list
variants, resource channels, role subscriptions, role member-ids/members/member-counts,
top-games, theme, config-gates, discovery-requirements, incident-actions,
admin-server-eligibility, entitlements and shield.svg.

By default this creates a disposable SpacebarCheck<random> LocalDB, migrates it and starts
the already-built server DLL on a free loopback port. Pass --origin only to reuse a
loopback host you already started and own.

    python Test/Spacebar.Server/contracts/guild_extras_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
import json
from datetime import datetime, timedelta, timezone
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host, sql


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
        content_type = response.headers.get("Content-Type", "")
        if "application/json" in content_type and raw:
            return response.status, json.loads(raw)
        if "image/svg+xml" in content_type:
            return response.status, raw.decode("utf-8", "replace")
        return response.status, raw


def run_contract(origin, datasource=None):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result if not isinstance(result, bytes) else result[:200])
        checks += 1
        return result

    def register(label):
        name = "Extras" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
        })
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, owner_id = register("Owner")
    member, member_id = register("Member")
    outsider, _ = register("Outsider")
    guild = call("POST", "/guilds", owner, {"name": "GuildExtras-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
    call("PUT", f"/guilds/{gid}/members/@me", member)
    cid = call("POST", f"/guilds/{gid}/channels", owner, {"name": "extras-1", "type": 0}, expected=201)["id"]
    cid2 = call("POST", f"/guilds/{gid}/channels", owner, {"name": "extras-2", "type": 0}, expected=201)["id"]
    role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "Extras Role"})
    role_id = role["id"]

    try:
        # LoadGuild(related: true) spreads roles/emojis/stickers: the same relation payload
        # GUILD_UPDATE now carries from the vanity path.
        hydrated = call("GET", f"/guilds/{gid}", member)
        assert isinstance(hydrated.get("roles"), list) and any(str(entry["id"]) == gid for entry in hydrated["roles"]), hydrated.keys()
        assert isinstance(hydrated.get("emojis"), list) and isinstance(hydrated.get("stickers"), list), hydrated.keys()

        # ---- new-member-welcome: default document, MANAGE_GUILD gate, channel binding, caps ----
        default_home = call("GET", f"/guilds/{gid}/new-member-welcome", member)
        assert default_home == {"guild_id": gid, "enabled": False, "welcome_message": {"author_ids": [], "message": ""},
                                 "new_member_actions": [], "resource_channels": []}, default_home
        call("PUT", f"/guilds/{gid}/new-member-welcome", member, {"enabled": True}, expected=403)
        call("PUT", f"/guilds/{gid}/new-member-welcome", owner,
             {"new_member_actions": [{"channel_id": "999999999999999999"}]}, expected=404)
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

        # ---- new-member-actions (plural GET/PATCH) and new-member-action (singular POST) ----
        assert call("GET", f"/guilds/{gid}/new-member-actions", member) == {"channel_actions": {}}
        call("PATCH", f"/guilds/{gid}/new-member-actions/{cid}", member, {"icon": "wave"}, expected=403)
        patched = call("PATCH", f"/guilds/{gid}/new-member-actions/{cid}", owner, {"icon": "wave"})
        assert patched["icon"] == "wave" and patched["emoji"] is None, patched
        call("PATCH", f"/guilds/{gid}/new-member-actions/{cid2}", owner, {"icon": "x"}, expected=404)
        call("POST", f"/guilds/{gid}/new-member-action/{cid2}", member, expected=404)
        call("POST", f"/guilds/{gid}/new-member-action/{cid}", member, expected=204)
        call("POST", f"/guilds/{gid}/new-member-action/{cid}", member, expected=204)
        assert call("GET", f"/guilds/{gid}/new-member-actions", member) == {"channel_actions": {cid: {"completed": True}}}
        # STARTED_HOME_ACTIONS (1<<5) and, with the only action complete, COMPLETED_HOME_ACTIONS (1<<6).
        member_flags = call("GET", f"/guilds/{gid}/members/{member_id}", owner)["flags"]
        assert member_flags & (1 << 5) and member_flags & (1 << 6), member_flags

        # ---- powerups: fixture list stamped with the path guild and caller ----
        powerups = call("GET", f"/guilds/{gid}/powerups", member)
        assert isinstance(powerups, list) and powerups, powerups
        assert powerups[0]["guild_id"] == gid and powerups[0]["user_id"] == member_id
        assert powerups[0]["sku"]["features"] == [] and powerups[0]["sku"]["powerup_metadata"]["boost_price"] > 0

        # ---- prune preview: KICK_MEMBERS gate, GET count shape, v2 event 204 ----
        call("GET", f"/guilds/{gid}/prune?days=7", member, expected=403)
        preview = call("GET", f"/guilds/{gid}/prune?days=7&include_roles={role_id}", owner)
        # The freshly joined member has no messages but joined_at is newer than the cutoff, so
        # discord-oss inactiveMembers() must not count them (the old query ignored joined_at).
        assert preview == {"pruned": 0}, preview
        call("GET", f"/guilds/{gid}/prune/v2?days=7&include_roles={role_id}", owner, expected=204)
        if datasource:
            # POST /prune also needs the KICK_BAN_MEMBERS right (bit 33); seed it on the actor.
            sql(datasource, f"UPDATE dbo.users SET rights = ISNULL(rights,0) | CAST(8589934592 AS bigint) WHERE id={owner_id};")
            applied = call("POST", f"/guilds/{gid}/prune", owner, {"days": 7, "compute_prune_count": False})
            assert applied == {"pruned": None}, applied

        # ---- regions: guild list and global list share the voice-region shape ----
        regions = call("GET", f"/guilds/{gid}/regions", member)
        assert isinstance(regions, list) and regions, regions
        assert all({"id", "name", "custom", "deprecated", "optimal"} <= set(region) for region in regions)
        global_regions = call("GET", "/voice/regions", member)
        assert isinstance(global_regions, list) and global_regions
        # discord-oss only requires the guild to exist (no membership probe).
        assert isinstance(call("GET", f"/guilds/{gid}/regions", outsider), list)

        # ---- request list variants: default status, status filter, before/after, limit, moderator/self ----
        listed = call("GET", f"/guilds/{gid}/requests", owner)
        assert listed == {"guild_join_requests": [], "total": 0, "limit": 100}, listed
        limited = call("GET", f"/guilds/{gid}/requests?status=SUBMITTED&limit=5", owner)
        assert limited == {"guild_join_requests": [], "total": 0, "limit": 5}, limited
        assert call("GET", f"/guilds/{gid}/requests?status=REJECTED&before=999999999999999999", owner)["guild_join_requests"] == []
        assert call("GET", f"/guilds/{gid}/requests?after=1", owner)["guild_join_requests"] == []
        # discord-oss parses limit with JS parseInt || 100 then clamps 1..100; malformed cursors are ignored.
        assert call("GET", f"/guilds/{gid}/requests?limit=abc", owner)["limit"] == 100
        assert call("GET", f"/guilds/{gid}/requests?limit=0", owner)["limit"] == 100
        assert call("GET", f"/guilds/{gid}/requests?limit=999", owner)["limit"] == 100
        assert call("GET", f"/guilds/{gid}/requests?limit=5abc", owner)["limit"] == 5
        assert call("GET", f"/guilds/{gid}/requests?limit=-3", owner)["limit"] == 1
        ignored = call("GET", f"/guilds/{gid}/requests?before=not-a-snowflake&after=also-bad", owner)
        assert ignored["guild_join_requests"] == [] and ignored["limit"] == 100, ignored
        call("GET", f"/guilds/{gid}/requests?status=BOGUS", owner, expected=400)
        call("GET", f"/guilds/{gid}/requests", member, expected=403)
        assert call("GET", f"/guilds/{gid}/requests/users/@me", owner) == []
        assert call("GET", f"/guilds/{gid}/requests/users/{member_id}", owner) == []
        call("GET", f"/guilds/{gid}/requests/users/{owner_id}", member, expected=403)
        assert call("GET", f"/guilds/{gid}/requests/@me/cooldown", owner) == {"cooldown": 0}
        call("GET", f"/guilds/{gid}/requests/@me", owner, expected=404)

        # ---- resource-channels: MANAGE_GUILD, registered channel only, icon clears emoji ----
        call("PUT", f"/guilds/{gid}/resource-channels/{cid}", member, {"icon": "clip"}, expected=403)
        resource = call("PUT", f"/guilds/{gid}/resource-channels/{cid}", owner, {"icon": "clip"})
        assert resource["icon"] == "clip" and resource["emoji"] is None, resource
        call("PUT", f"/guilds/{gid}/resource-channels/999999999999999999", owner, {"icon": "x"}, expected=404)

        # ---- role member-ids / members / member-counts ----
        call("PATCH", f"/guilds/{gid}/roles/{role_id}/members", member, {"member_ids": [member_id]}, expected=403)
        updated = call("PATCH", f"/guilds/{gid}/roles/{role_id}/members", owner, {"member_ids": [member_id]})
        assert member_id in updated, updated
        assert updated[member_id]["user"]["id"] == member_id
        assert role_id in updated[member_id]["roles"], updated[member_id]
        assert call("GET", f"/guilds/{gid}/roles/{role_id}/member-ids", member) == [member_id]
        assert call("GET", f"/guilds/{gid}/roles/{gid}/member-ids", member) == []
        # discord-oss never loads the role: an unknown role id matches no member_roles and is [].
        assert call("GET", f"/guilds/{gid}/roles/999999999999999999/member-ids", member) == []
        counts = call("GET", f"/guilds/{gid}/roles/member-counts", member)
        assert counts[role_id] == 1, counts
        call("PATCH", f"/guilds/{gid}/roles/{role_id}/members", owner, {"member_ids": ["not-a-snowflake"]}, expected=400)

        # ---- fixed-shape guild reads ----
        assert call("GET", f"/guilds/{gid}/top-games", member) == {"top_games": []}
        assert call("GET", f"/guilds/{gid}/config-gates", member) == {
            "guild_verification_role_enabled": False, "application_identity_linked_roles_enabled": False}
        assert call("GET", f"/guilds/{gid}/admin-server-eligibility", member) == {"eligible_for_admin_server": False}
        assert call("GET", f"/guilds/{gid}/entitlements", member) == []

        # ---- role subscriptions: member-readable fixed documents ----
        subscriptions = call("GET", f"/guilds/{gid}/role-subscriptions/settings", member)
        assert subscriptions == {"guild_id": gid, "description": "", "benefits": [], "cover_image_asset": None,
                                  "is_monetization_enabled": False, "full_server_gate": False}, subscriptions
        assert call("GET", f"/guilds/{gid}/role-subscriptions/group-listings", member) == []
        assert call("GET", f"/guilds/{gid}/role-subscriptions/trials", member) == []

        # ---- theme: member read, MANAGE_GUILD write, stored preset/custom settings ----
        theme = call("GET", f"/guilds/{gid}/theme", member)
        assert set(theme) == {"theme", "preset_id", "custom_user_theme_settings", "enabled"}, theme
        assert theme["preset_id"] is None and theme["enabled"] is False and theme["theme"] is None, theme
        call("GET", "/guilds/999999999999999999/theme", owner, expected=404)
        call("PATCH", f"/guilds/{gid}/theme", member, {"preset_id": 3}, expected=403)
        saved = call("PATCH", f"/guilds/{gid}/theme", owner, {
            "preset_id": 3, "enabled": True,
            "custom_user_theme_settings": {"colors": ["#112233"], "gradient_color_stops": [25], "gradient_angle": 45, "base_mix": 10},
        })
        assert saved["preset_id"] == 3 and saved["enabled"] is True
        assert saved["custom_user_theme_settings"]["gradient_angle"] == 45
        assert saved["theme"]["preset_id"] == 3
        assert set(saved) == {"theme", "preset_id", "custom_user_theme_settings", "enabled"}, saved
        call("GET", f"/guilds/{gid}/theme", outsider, expected=403)

        # ---- discovery-requirements: membership-gated document ----
        discovery = call("GET", f"/guilds/{gid}/discovery-requirements", member)
        assert discovery["guild_id"] == gid and discovery["sufficient"] is True and discovery["minimum_size"] == 0
        # route({}) upstream: authentication only, so a non-member still reads the document.
        assert call("GET", f"/guilds/{gid}/discovery-requirements", outsider)["guild_id"] == gid
        assert discovery["health_score"] == {"avg_nonnew_participators": 0, "avg_nonnew_communicators": 0,
                                             "num_intentful_joiners": 0, "perc_ret_w1_intentful": 0}

        # ---- onboarding GET: no membership required (discord-oss onboarding.ts route({})) ----
        onboarding = call("GET", f"/guilds/{gid}/onboarding", outsider)
        assert onboarding["guild_id"] == gid and onboarding["prompts"] == [] and onboarding["responses"] == [], onboarding

        # ---- incident-actions: MANAGE_GUILD, 24h cap, stored pauses, alert-mode messages, clear ----
        if datasource:
            sql(datasource, f"UPDATE dbo.guilds SET safety_alerts_channel_id={cid} WHERE id={gid};")
        call("PUT", f"/guilds/{gid}/incident-actions", member, {}, expected=403)
        soon = (datetime.now(timezone.utc) + timedelta(hours=1)).isoformat()
        too_far = (datetime.now(timezone.utc) + timedelta(hours=25)).isoformat()
        call("PUT", f"/guilds/{gid}/incident-actions", owner, {"invites_disabled_until": too_far}, expected=400)
        incidents = call("PUT", f"/guilds/{gid}/incident-actions", owner,
                         {"invites_disabled_until": soon, "dms_disabled_until": soon, "lockdown_duration_hours": 2})
        assert incidents["invites_disabled_until"] and incidents["dms_disabled_until"]
        assert incidents["lockdown_duration_hours"] == 2
        if datasource:
            # GUILD_INCIDENT_ALERT_MODE_ENABLED (type 36) with the pause expiry as content.
            messages = call("GET", f"/channels/{cid}/messages?limit=50", owner)
            assert any(m["type"] == 36 and m["content"] for m in messages), messages[:3]
        cleared = call("PUT", f"/guilds/{gid}/incident-actions", owner, {})
        assert cleared["invites_disabled_until"] is None and cleared["dms_disabled_until"] is None
        assert cleared["lockdown_duration_hours"] is None
        if datasource:
            # Clearing an active pause posts the DISABLED (type 37) counterpart with empty content.
            messages = call("GET", f"/channels/{cid}/messages?limit=50", owner)
            assert any(m["type"] == 37 and m["content"] == "" for m in messages), messages[:3]

        # ---- kick on an MFA-level guild needs a second factor (members/#member_id/index.ts:520) ----
        if datasource:
            sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={gid};")
            kick = call("DELETE", f"/guilds/{gid}/members/{member_id}", owner, expected=403)
            assert kick["code"] == 60003, kick
            sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={gid};")

        # ---- shield.svg: anonymous SVG once the widget is enabled ----
        call("PATCH", f"/guilds/{gid}/widget", owner, {"enabled": True})
        svg = call("GET", f"/guilds/{gid}/shield.svg", expected=200)
        assert isinstance(svg, str) and "<svg" in svg and "online" in svg

        # ---- MFA gate: elevated guild operations need a second factor when mfa_level != 0 ----
        if datasource:
            sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={gid};")
            for method, path, body in (
                ("PATCH", f"/channels/{cid}", {"name": "mfa-denied"}),
                ("PATCH", f"/guilds/{gid}/roles/{role_id}", {"name": "MFA denied"}),
                ("PATCH", f"/guilds/{gid}", {"name": "MFA denied"}),
            ):
                refused = call(method, path, owner, body, expected=403)
                assert refused["code"] == 60003, (method, path, refused)
            sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={owner_id};")
            call("PATCH", f"/channels/{cid}", owner, {"name": "mfa-allowed"})
            sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={gid};")
            sql(datasource, f"UPDATE dbo.users SET mfa_enabled=0 WHERE id={owner_id};")
    finally:
        call("DELETE", f"/guilds/{gid}", owner, expected=204)

    print(f"PASS: {checks} guild-extras HTTP checks")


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
        with disposable_host(args.dll) as (origin, datasource):
            run_contract(origin, datasource)
