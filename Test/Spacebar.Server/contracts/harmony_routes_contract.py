"""Harmony harvested route contract.

Covers the four routes harvested from MelodyChat/Harmony at
c5f02e7c2001dd8579ace5377bf7bba7cd1f6a0d plus the deprecated Discord voice-region list:

  GET /users/{user_id}                 public user projection (Harmony users/#user_id/index.ts)
  GET /users/{user_id}/profile         UserProfileResponse (Harmony users/#user_id/profile.ts:27)
  GET /webhooks/{webhook_id}           auth, guild MANAGE_WEBHOOKS or webhook owner
  GET /webhooks/{webhook_id}/{token}   token auth, no session
  GET /users/@me/settings-proto/{1,2}  stored proto as base64, /json as JSON
  GET /voice/regions                  deprecated Discord voice-region list, auth required

    python Test/Spacebar.Server/contracts/harmony_routes_contract.py --dll <Spacebar.Server.dll>

Uses a disposable SpacebarCheck<random> LocalDB and never touches a real Spacebar database.
"""
import argparse
import base64
from pathlib import Path
from uuid import uuid4

from gateway_behavior_contract import call, disposable_host, http, register, sql


def field_code(body, name):
    return body["errors"][name]["_errors"][0]


def main(dll):
    with disposable_host(dll) as (origin, datasource):
        checks = 0

        def check(condition, detail):
            nonlocal checks
            assert condition, detail
            checks += 1

        alice, alice_id = register(origin, "HmxA")
        bob, bob_id = register(origin, "HmxB")
        carol, carol_id = register(origin, "HmxC")

        # --- shared guild and friendships ------------------------------------------------
        guild = call(origin, "POST", "/guilds", alice, {"name": "Harmony-" + uuid4().hex[:6]}, expected=201)["id"]
        channel = call(origin, "POST", f"/guilds/{guild}/channels", alice, {"name": "general", "type": 0}, expected=201)["id"]
        invite = call(origin, "POST", f"/channels/{channel}/invites", alice, {"max_age": 0, "max_uses": 0}, expected=201)["code"]
        call(origin, "POST", f"/invites/{invite}", bob)
        # Carol must accept each request; a one-way PUT leaves Outgoing/Incoming rows, not friends.
        for token, other_id in ((alice, alice_id), (bob, bob_id)):
            call(origin, "PUT", f"/users/@me/relationships/{carol_id}", token, {}, expected=204)
            call(origin, "PUT", f"/users/@me/relationships/{other_id}", carol, {}, expected=204)

        sql(datasource, f"""
            INSERT dbo.connected_accounts
              (id,external_id,user_id,friend_sync,name,revoked,show_activity,type,verified,visibility,
               integrations,metadata,metadata_visibility,two_way_link,token_data)
            VALUES
              (951000000000000001,N'ext-visible',{alice_id},0,N'Visible',0,0,N'steam',1,1,
               N'[]',N'{{"k":"v"}}',1,0,NULL),
              (951000000000000002,N'ext-hidden',{alice_id},0,N'Hidden',0,0,N'github',1,0,
               N'[]',NULL,0,0,NULL);
            UPDATE dbo.members SET premium_since=1700000000000 WHERE id={alice_id} AND guild_id={guild};
            """)

        # --- GET /users/{user_id}: public user, no private columns -----------------------
        public = call(origin, "GET", f"/users/{alice_id}", bob)
        check(public["id"] == alice_id and public["bot"] is False, public)
        check("email" not in public and "phone" not in public and "mfa_enabled" not in public, public)
        status, unauth = http(origin, "GET", f"/users/{alice_id}")
        check(status == 400 and unauth["code"] == 40001, (status, unauth))

        # --- GET /users/{user_id}/profile: UserProfileResponse ---------------------------
        profile = call(origin, "GET",
                       f"/users/{alice_id}/profile?with_mutual_guilds=true&with_mutual_friends=true&with_mutual_friends_count=true",
                       bob)
        for key in ("user", "connected_accounts", "premium_since", "premium_type", "premium_guild_since",
                    "profile_themes_experiment_bucket", "user_profile", "badges", "guild_badges", "widgets",
                    "legacy_username", "mutual_guilds", "mutual_friends", "mutual_friends_count"):
            check(key in profile, (key, sorted(profile)))
        check(profile["user"]["id"] == alice_id and "email" not in profile["user"], profile["user"])
        check(profile["premium_guild_since"] is None, profile["premium_guild_since"])
        check([g["id"] for g in profile["mutual_guilds"]] == [guild] and profile["mutual_guilds"][0]["nick"] is None,
              profile["mutual_guilds"])
        check([u["id"] for u in profile["mutual_friends"]] == [carol_id] and profile["mutual_friends_count"] == 1,
              (profile["mutual_friends"], profile["mutual_friends_count"]))
        check(profile["connected_accounts"] == [
            {"id": "ext-visible", "type": "steam", "name": "Visible", "verified": True, "metadata": {"k": "v"}}
        ], profile["connected_accounts"])

        # Viewing yourself has no mutuals (#user_id/profile.ts guards both branches).
        mine = call(origin, "GET",
                    "/users/@me/profile?with_mutual_guilds=true&with_mutual_friends=true&with_mutual_friends_count=true",
                    alice)
        check(mine["mutual_guilds"] == [] and mine["mutual_friends"] == [] and mine["mutual_friends_count"] == 0, mine)

        # guild_id adds the member view and its profile.
        member = call(origin, "GET", f"/users/{alice_id}/profile?guild_id={guild}", bob)
        check(member["guild_member"]["guild_id"] == guild and member["guild_member"]["user"]["id"] == alice_id,
              member["guild_member"])
        check(guild not in member["guild_member"]["roles"], member["guild_member"]["roles"])
        check(member["guild_member_profile"]["guild_id"] == guild, member["guild_member_profile"])
        bad = call(origin, "GET", f"/users/{alice_id}/profile?guild_id=nope", bob, expected=400)
        check(field_code(bad, "guild_id")["code"] == "BASE_TYPE_BAD_FORMAT", bad)
        status, unknown = http(origin, "GET", "/users/999999999999999999/profile", bob)
        check(status == 404 and unknown["code"] == 10013, (status, unknown))

        # --- GET /webhooks/{webhook_id} and /{token} -------------------------------------
        hook = call(origin, "POST", f"/channels/{channel}/webhooks", alice, {"name": "harmony-hook"})
        status, unauth = http(origin, "GET", f"/webhooks/{hook['id']}")
        check(status == 400 and unauth["code"] == 40001, (status, unauth))
        fetched = call(origin, "GET", f"/webhooks/{hook['id']}", alice)
        check(fetched["id"] == hook["id"] and fetched["token"] == hook["token"], fetched)
        check(fetched["channel_id"] == channel and fetched["guild_id"] == guild and fetched["type"] == 1, fetched)
        expected_url = origin + "/api/v9/webhooks/" + hook["id"] + "/" + hook["token"]
        check(fetched["url"] == expected_url, (fetched["url"], expected_url))
        status, denied = http(origin, "GET", f"/webhooks/{hook['id']}", carol)
        check(status == 404 and denied["code"] == 10015, (status, denied))
        # A guild member without MANAGE_WEBHOOKS is refused the same way (AccessHook guild branch).
        status, member_denied = http(origin, "GET", f"/webhooks/{hook['id']}", bob)
        check(status == 404 and member_denied["code"] == 10015, (status, member_denied))
        by_token = call(origin, "GET", f"/webhooks/{hook['id']}/{hook['token']}")
        check(by_token["id"] == hook["id"] and by_token["url"] == expected_url, by_token)
        status, wrong = http(origin, "GET", f"/webhooks/{hook['id']}/not-{hook['token']}")
        check(status == 400 and wrong["code"] == 50027, (status, wrong))
        status, missing = http(origin, "GET", "/webhooks/999999999999999999/token")
        check(status == 404 and missing["code"] == 10015, (status, missing))

        # --- GET /users/@me/settings-proto/{1,2}[/json] ---------------------------------
        status, unauth = http(origin, "GET", "/users/@me/settings-proto/1")
        check(status == 400 and unauth["code"] == 40001, (status, unauth))
        patched = call(origin, "PATCH", "/users/@me/settings-proto/1/json", alice,
                       {"settings": {"appearance": {"theme": 2}, "localization": {"locale": "en-GB"}}})
        check(patched["settings"]["appearance"]["theme"] == 2, patched)
        check(patched["settings"]["localization"]["locale"] == "en-GB" and patched["out_of_date"] is False, patched)
        got_json = call(origin, "GET", "/users/@me/settings-proto/1/json", alice)
        check(got_json["settings"] == patched["settings"], got_json)
        got_b64 = call(origin, "GET", "/users/@me/settings-proto/1?atomic=true", alice)
        check(isinstance(got_b64["settings"], str) and base64.b64decode(got_b64["settings"]), got_b64)
        roundtrip = call(origin, "PATCH", "/users/@me/settings-proto/1", alice, {"settings": got_b64["settings"]})
        check(isinstance(roundtrip["settings"], str) and roundtrip["out_of_date"] is False, roundtrip)
        after = call(origin, "GET", "/users/@me/settings-proto/1/json", alice)
        check(after["settings"]["appearance"]["theme"] == 2, after)
        check(after["settings"]["localization"]["locale"] == "en-GB", after)

        patched2 = call(origin, "PATCH", "/users/@me/settings-proto/2/json", alice,
                        {"settings": {"favoriteGifs": {"hideTooltip": True}}})
        check(patched2["settings"]["favoriteGifs"]["hideTooltip"] is True, patched2)
        got2 = call(origin, "GET", "/users/@me/settings-proto/2/json", alice)
        check(got2["settings"] == patched2["settings"], got2)
        got2_b64 = call(origin, "GET", "/users/@me/settings-proto/2", alice)
        check(isinstance(got2_b64["settings"], str) and base64.b64decode(got2_b64["settings"]), got2_b64)
        # The two documents are stored separately.
        check("favoriteGifs" not in call(origin, "GET", "/users/@me/settings-proto/1/json", alice)["settings"],
              "frecency leaked into preloaded settings")

        # --- GET /voice/regions (deprecated but real) -----------------------------------
        regions = call(origin, "GET", "/voice/regions", alice)
        check(isinstance(regions, list) and regions, regions)
        check(set(regions[0]) == {"id", "name", "custom", "deprecated", "optimal"}, regions[0])
        status, unauth = http(origin, "GET", "/voice/regions")
        check(status == 400 and unauth["code"] == 40001, (status, unauth))

        print(f"PASS: {checks} harmony route checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
