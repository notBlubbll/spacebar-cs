"""Gravecord client route gaps: Discord API routes Gravecord calls that had no server route.

Harvested statically from the Gravecord client (https://github.com/LoreanXavier/gravecord) by
extracting route literals passed to its request helpers, then probed against the local stack.
The gaps fixed here:
  * PUT    /conjure/projects/{id}/install-scope
  * GET    /guilds/{id}/creator-monetization/eligibility
  * GET    /guilds/{id}/discoverable-content
  * PATCH  /guilds/{id}/discoverable-content
  * POST   /guilds/{id}/discoverable-content/summaries/{id}/remove
  * GET    /guilds/{id}/product-listings
  * POST   /guilds/{id}/roles/{id}/connections
  * POST   /channels/{id}/directory-entries/{id}
  * DELETE /users/@me/guilds/{id}/member/role-connections/{id}
  * GET    /users/@me/game-relationships/{id}/{id}

Runs on a disposable SpacebarCheck<random> LocalDB host, never a shared database:
  python Test/Spacebar.Server/contracts/gravecord_routes_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
from pathlib import Path
from uuid import uuid4

from calls_search_contract import PROJECT, http
from disposable_host import disposable_host


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def register(label):
        name = "Grave" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "SeCuRe99!" + name, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], call("GET", "/auth/whoami", result["token"])["id"]

    owner, oid = register("Owner")
    friend, fid = register("Friend")
    guild = call("POST", "/guilds", owner, {"name": "Grave Routes " + uuid4().hex[:6]}, expected=201)["id"]
    channel = call("POST", f"/guilds/{guild}/channels", owner, {"name": "directory", "type": 0}, expected=201)["id"]
    role = call("POST", f"/guilds/{guild}/roles", owner, {"name": "linked"})["id"]

    # ---- PUT /conjure/projects/{id}/install-scope -------------------------------------------
    project = call("POST", "/conjure/projects", owner, {"name": "Install Scope " + uuid4().hex[:6]})
    pid = project["id"]
    scope = call("PUT", f"/conjure/projects/{pid}/install-scope", owner, {"install_scope": "guild", "guild_id": guild})
    assert scope["project_id"] == pid and scope["install_scope"] == "guild" and scope["guild_id"] == str(guild), scope
    status, error = http(origin, "PUT", "/conjure/projects/123456789012345678/install-scope", owner, {"install_scope": "user"})
    assert status == 404 and error["code"] == 10002, (status, error)
    checks += 1

    # ---- GET /guilds/{id}/creator-monetization/eligibility -----------------------------------
    eligibility = call("GET", f"/guilds/{guild}/creator-monetization/eligibility", owner)
    for key in ("no_recent_violations", "minimum_owner_age_in_years", "meets_owner_age_requirement",
                "minimum_size", "has_sufficient_members", "minimum_age_in_days",
                "meets_server_age_requirement", "weekly_communicators", "has_member_retention",
                "not_nsfw", "has_enabled_2fa"):
        assert key in eligibility, (key, eligibility)
    assert eligibility["not_nsfw"] is True, eligibility
    checks += 1

    # ---- /guilds/{id}/discoverable-content ---------------------------------------------------
    content = call("GET", f"/guilds/{guild}/discoverable-content", owner)
    assert content["channel_summaries"] == {"enabled": False, "channels": []}, content
    patched = call("PATCH", f"/guilds/{guild}/discoverable-content", owner,
                   {"channel_summaries": {"enabled": True, "channels": [str(channel)]}})
    assert patched["channel_summaries"]["enabled"] is True, patched
    stored = call("GET", f"/guilds/{guild}/discoverable-content", owner)
    assert stored["channel_summaries"]["channels"] == [str(channel)], stored
    removed = call("POST", f"/guilds/{guild}/discoverable-content/summaries/{channel}/remove", owner)
    assert removed["removed"] == 1, removed
    assert call("GET", f"/guilds/{guild}/discoverable-content", owner)["channel_summaries"]["channels"] == []
    checks += 1

    # ---- GET /guilds/{id}/product-listings ---------------------------------------------------
    assert call("GET", f"/guilds/{guild}/product-listings", owner) == []
    sku = 123456789012345678
    listing = call("POST", f"/guilds/{guild}/products/listings/{sku}", owner,
                   {"name": "Supporter", "published": True, "description": "tier"})
    assert listing["id"] == str(sku), listing
    listings = call("GET", f"/guilds/{guild}/product-listings?published_only=true", owner)
    assert [item["id"] for item in listings] == [str(sku)], listings
    call("PATCH", f"/guilds/{guild}/products/listings/{sku}", owner, {"published": False})
    assert call("GET", f"/guilds/{guild}/product-listings?published_only=true", owner) == []
    assert [item["id"] for item in call("GET", f"/guilds/{guild}/product-listings", owner)] == [str(sku)]
    checks += 1

    # ---- POST /guilds/{id}/roles/{id}/connections --------------------------------------------
    assigned = call("POST", f"/guilds/{guild}/roles/{role}/connections", owner)
    assert assigned["ok"] is True and assigned["role_id"] == str(role), assigned
    member = call("GET", f"/guilds/{guild}/members/{oid}", owner)
    assert str(role) in [str(item) for item in member["roles"]], member

    # ---- DELETE /users/@me/guilds/{id}/member/role-connections/{id} ---------------------------
    call("DELETE", f"/users/@me/guilds/{guild}/member/role-connections/{role}", owner, expected=204)
    member = call("GET", f"/guilds/{guild}/members/{oid}", owner)
    assert str(role) not in [str(item) for item in member["roles"]], member
    checks += 1

    # ---- POST /channels/{id}/directory-entries/{id} ------------------------------------------
    entry = call("POST", f"/channels/{channel}/directory-entries/{guild}", owner,
                 {"description": "gravecord hub entry", "primary_category_id": 1})
    assert entry["entity_id"] == str(guild) and entry["directory_channel_id"] == str(channel), entry
    entries = call("GET", f"/channels/{channel}/directory-entries/list", owner)
    assert any(item["entity_id"] == str(guild) for item in entries), entries
    checks += 1

    # ---- GET /users/@me/game-relationships/{id}/{id} -----------------------------------------
    app = 123456789012345678
    call("PUT", f"/users/@me/game-relationships/{fid}/{app}", owner, expected=204)
    relationship = call("GET", f"/users/@me/game-relationships/{fid}/{app}", owner)
    assert relationship["id"] == str(fid) and relationship["user_id"] == str(oid), relationship
    assert relationship["application_id"] == str(app) and relationship["type"] in (1, 3, 4), relationship
    assert relationship["user"]["id"] == str(fid), relationship
    status, _ = http(origin, "GET", f"/users/@me/game-relationships/{fid}/987654321098765432", owner)
    assert status == 404, status
    checks += 1

    print(f"PASS: {checks} Gravecord route-gap checks (conjure install scope, monetization eligibility, "
          "discoverable content, product listings, role connections, directory entries, game relationships)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as (origin, datasource):
        contract(origin, datasource)
