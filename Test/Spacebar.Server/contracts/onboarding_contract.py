"""Guild onboarding + member-verification behavior contract.

By default this creates a disposable SpacebarCheck<random> LocalDB, migrates it and starts the
already-built server DLL on a free loopback port. Pass --origin only to reuse a loopback host
you already started and own.

    python Test/Spacebar.Server/contracts/onboarding_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll

The host must permit registration, guild creation, role creation and channel listing. Rows are
unique to this test.
"""

import argparse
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
        name = "Onboard" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, owner_id = register("Owner")
    member, member_id = register("Member")
    outsider, _ = register("Outsider")
    guild = call("POST", "/guilds", owner, {"name": "Onboarding-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
    call("PUT", f"/guilds/{gid}/members/@me", member)
    general = next(c for c in call("GET", f"/guilds/{gid}/channels", owner) if c["type"] == 0)
    role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "Welcome team"})
    base = f"/guilds/{gid}/onboarding"
    resp_base = f"/guilds/{gid}/onboarding-responses"
    mv_base = f"/guilds/{gid}/member-verification"

    def config(options_role_ids=None, options_channel_ids=None, prompt_title="Pick a role"):
        return {
            "prompts": [{
                "type": 0, "title": prompt_title, "single_select": True, "required": True, "in_onboarding": True,
                "options": [{"title": "Welcome team", "description": "Get the role",
                             "channel_ids": options_channel_ids if options_channel_ids is not None else [general["id"]],
                             "role_ids": options_role_ids if options_role_ids is not None else [role["id"]]}],
            }],
            "default_channel_ids": [general["id"]], "enabled": True, "mode": 1,
        }

    try:
        # Upstream onboarding.ts uses route({}) (authentication only), so non-members can read it.
        outsider_view = call("GET", base, outsider)
        assert outsider_view["guild_id"] == gid and outsider_view["enabled"] is False, outsider_view
        empty = call("GET", base, member)
        assert empty["enabled"] is False and empty["prompts"] == [] and empty["responses"] == [], empty
        assert empty["guild_id"] == gid and empty["below_requirements"] is False

        # Only MANAGE_GUILD (the owner here) may configure onboarding.
        call("PUT", base, member, config(), expected=403)
        configured = call("PUT", base, owner, config())
        assert configured["enabled"] is True and configured["mode"] == 1 and len(configured["prompts"]) == 1, configured
        prompt = configured["prompts"][0]
        option = prompt["options"][0]
        assert option["channel_ids"] == [general["id"]] and option["role_ids"] == [role["id"]], option
        option_id = option["id"]

        features = call("GET", f"/guilds/{gid}", owner)["features"]
        assert "GUILD_ONBOARDING" in features and "GUILD_ONBOARDING_EVER_ENABLED" in features and "GUILD_ONBOARDING_HAS_PROMPTS" in features, features

        # Unknown channel/role references are rejected outright, not silently dropped.
        call("PUT", base, owner, config(options_channel_ids=["1"]), expected=404)
        call("PUT", base, owner, config(options_role_ids=["1"]), expected=404)
        # @everyone itself can never be made an onboarding-grantable role, even for the owner.
        call("PUT", base, owner, config(options_role_ids=[gid]), expected=403)
        # A config above the 15-prompt cap is a 400, not a silent truncation.
        call("PUT", base, owner, {**config(), "prompts": [config()["prompts"][0] for _ in range(16)]}, expected=400)
        # The three rejections above must not have persisted anything: config is unchanged.
        unchanged = call("GET", base, member)
        assert unchanged["prompts"][0]["id"] == prompt["id"] and unchanged["prompts"][0]["options"][0]["role_ids"] == [role["id"]]

        # GET reflects what was configured for any guild member.
        reread = call("GET", base, member)
        assert reread["prompts"][0]["id"] == prompt["id"] and reread["responses"] == []

        # onboarding-responses: selecting the option grants its role and flips onboarding flags.
        outsider_resp = call("POST", resp_base, outsider, {"onboarding_responses": [option_id]}, expected=404)
        assert outsider_resp["code"] == 10007, outsider_resp
        answered = call("POST", resp_base, member, {"onboarding_responses": [option_id],
                         "onboarding_prompts_seen": {prompt["id"]: 1}, "onboarding_responses_seen": {option_id: 1}})
        assert answered["guild_id"] == gid and answered["user_id"] == member_id
        assert answered["onboarding_responses"] == [option_id] and answered["onboarding_prompts_seen"] == {prompt["id"]: 1}
        member_row = call("GET", f"/guilds/{gid}/members/{member_id}", owner)
        assert role["id"] in member_row["roles"], member_row["roles"]

        # The member's own GET now reflects their saved responses.
        with_responses = call("GET", base, member)
        assert with_responses["responses"] == [option_id] and with_responses["onboarding_prompts_seen"] == {prompt["id"]: 1}

        # Deselecting removes exactly the onboarding-granted role via PUT (same handler as POST).
        call("PUT", resp_base, member, {"onboarding_responses": []})
        member_row_after = call("GET", f"/guilds/{gid}/members/{member_id}", owner)
        assert role["id"] not in member_row_after["roles"], member_row_after["roles"]
        cleared = call("GET", base, member)
        assert cleared["responses"] == [] and cleared["onboarding_prompts_seen"] == {}

        # member-verification: an unconfigured guild answers 200 with the default document
        # (discord-oss member-verification.ts spreads `member_verification ?? {version:null,...}`).
        unset = call("GET", mv_base, owner)
        assert unset == {"version": None, "form_fields": [], "description": None}, unset
        call("PATCH", mv_base, member, {"enabled": True}, expected=403)
        created = call("PATCH", mv_base, owner, {"enabled": True, "description": "Read the rules",
                       "form_fields": [{"field_type": "TERMS", "label": "I agree", "required": True}]})
        assert created["description"] == "Read the rules" and created["form_fields"][0]["field_type"] == "TERMS", created
        version_one = created["version"]
        now_visible = call("GET", mv_base, member)
        assert now_visible["form_fields"][0]["label"] == "I agree"
        updated = call("PATCH", mv_base, owner, {"description": "Updated rules"})
        assert updated["description"] == "Updated rules" and updated["form_fields"][0]["field_type"] == "TERMS"
        assert updated["version"] != version_one, "PATCH must bump the stored form version"
        guild_features = call("GET", f"/guilds/{gid}", owner)["features"]
        assert "MEMBER_VERIFICATION_GATE_ENABLED" in guild_features, guild_features

        # Disabling via PATCH removes the gate feature again (idempotent feature toggling).
        call("PATCH", mv_base, owner, {"enabled": False})
        disabled_features = call("GET", f"/guilds/{gid}", owner)["features"]
        assert "MEMBER_VERIFICATION_GATE_ENABLED" not in disabled_features, disabled_features
    finally:
        call("DELETE", f"/guilds/{gid}", owner, expected=204)
    print(f"PASS: {checks} onboarding/onboarding-responses/member-verification HTTP checks")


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
