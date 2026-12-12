"""Rigel guild-management routes: discovery application, expression bulk/clone and metadata,
self member record, role hoist positions and ownership transfer.

Ports the rigel server routes that had no native counterpart (docs/parity/rigel-server-gaps.md):
  * GET/POST/PATCH/DELETE /guilds/{id}/discovery   -> discovery application in the existing
    guild_misc_profiles.discovery_metadata document; approval publishes DISCOVERABLE
  * POST /guilds/{id}/emojis|stickers/bulk|clone    -> same quotas/audit as the single create
  * GET /emojis/{id}/metadata, /stickers/{id}/metadata|source
  * GET /guilds/{id}/members/@me
  * PATCH/DELETE /guilds/{id}/roles/hoist-positions -> roles.hoist_position
  * POST /guilds/{id}/transfer-ownership

Runs on a disposable SpacebarCheck<random> LocalDB host, never a shared database:
  python Test/Spacebar.Server/contracts/rigel_guild_routes_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
from pathlib import Path
from uuid import uuid4

from calls_search_contract import PROJECT, http, sql_scalar
from disposable_host import disposable_host

PNG = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def register(label):
        name = "Rigel" + label + uuid4().hex[:8]
        password = "SeCuRe99!" + name
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": password, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], call("GET", "/auth/whoami", result["token"])["id"], password

    owner, owner_id, owner_password = register("Owner")
    member, member_id, _ = register("Member")
    outsider, _, _ = register("Outsider")

    gid = call("POST", "/guilds", owner, {"name": "Rigel Guild " + uuid4().hex[:6]}, expected=201)["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
    call("PUT", f"/guilds/{gid}/members/@me", member, {})

    # ---- discovery application lifecycle ------------------------------------------------
    status = call("GET", f"/guilds/{gid}/discovery", owner)
    assert status["application"] is None and status["eligible"] is True, status
    assert call("GET", f"/guilds/{gid}/discovery", member, expected=403)["code"] == 50013
    app = call("POST", f"/guilds/{gid}/discovery", owner, {
        "description": "A guild for rigel route verification.", "category_type": 4,
        "primary_language": "pt-br", "custom_tags": ["Open Source", "rust"]})
    assert app["status"] == "approved" and app["primary_language"] == "pt-BR", app
    assert app["custom_tags"] == ["open source", "rust"], app
    assert call("GET", f"/guilds/{gid}/discovery", owner)["application"]["status"] == "approved"
    already = call("POST", f"/guilds/{gid}/discovery", owner, {
        "description": "A guild for rigel route verification.", "category_type": 4}, expected=400)
    assert already["code"] == 50035, already
    edited = call("PATCH", f"/guilds/{gid}/discovery", owner, {"description": "Edited discovery description."})
    assert edited["description"] == "Edited discovery description.", edited
    assert call("PATCH", f"/guilds/{gid}/discovery", owner, {"category_type": 9}, expected=400)["code"] == 50035
    call("DELETE", f"/guilds/{gid}/discovery", owner, expected=204)
    assert call("GET", f"/guilds/{gid}/discovery", owner)["application"] is None
    assert call("DELETE", f"/guilds/{gid}/discovery", owner, expected=404)["code"] == 0
    # Re-apply so the expression metadata routes have a discoverable source guild.
    call("POST", f"/guilds/{gid}/discovery", owner, {"description": "A guild for rigel route verification.", "category_type": 0})

    # ---- emoji bulk / clone / metadata --------------------------------------------------
    emoji = call("POST", f"/guilds/{gid}/emojis/bulk", owner, {"emojis": [
        {"name": "bulk_one", "image": PNG},
        {"name": "bad name!", "image": PNG},
        {"name": "bulk_two", "image": "not-an-image"}]})
    # "bad name!" is normalized to "badname" exactly like the single create.
    assert [item["name"] for item in emoji["success"]] == ["bulk_one", "badname"] and len(emoji["failed"]) == 1, emoji
    source = emoji["success"][0]
    cloned = call("POST", f"/guilds/{gid}/emojis/clone", owner, {"source_emoji_id": source["id"]})
    assert cloned["id"] != source["id"] and cloned["name"] == "bulk_one", cloned
    assert call("GET", f"/emojis/{source['id']}/metadata", outsider) == {
        "id": source["id"], "guild_id": gid, "name": "bulk_one", "animated": False, "allow_cloning": True}

    # ---- sticker bulk / clone / metadata / source ---------------------------------------
    stickers = call("POST", f"/guilds/{gid}/stickers/bulk", owner, {"stickers": [
        {"name": "Bulk Sticker", "description": "one", "tags": ["cat", "happy"], "image": PNG},
        {"name": "x", "image": PNG}]})
    assert len(stickers["success"]) == 1 and len(stickers["failed"]) == 1, stickers
    sticker = stickers["success"][0]
    assert sticker["tags"] == "cat, happy", sticker
    sticker_clone = call("POST", f"/guilds/{gid}/stickers/clone", owner, {"source_sticker_id": sticker["id"]})
    assert sticker_clone["id"] != sticker["id"] and sticker_clone["name"] == "Bulk Sticker", sticker_clone
    metadata = call("GET", f"/stickers/{sticker['id']}/metadata", outsider)
    assert metadata["id"] == sticker["id"] and metadata["guild_id"] == gid and metadata["tags"] == "cat, happy" and metadata["allow_cloning"] is True, metadata
    source = call("GET", f"/stickers/{sticker['id']}/source", outsider)
    assert source["id"] == gid and "DISCOVERABLE" in source["features"], source

    # ---- self member record -------------------------------------------------------------
    self_row = call("GET", f"/guilds/{gid}/members/@me", member)
    assert self_row["user"]["id"] == member_id and str(gid) not in self_row["roles"], self_row
    assert call("PATCH", f"/guilds/{gid}/members/@me", member, {"nick": "SelfNick"})["nick"] == "SelfNick"
    call("GET", f"/guilds/{gid}/members/@me", outsider, expected=404)

    # ---- hoist positions ---------------------------------------------------------------
    role_a = call("POST", f"/guilds/{gid}/roles", owner, {"name": "Hoist A"})
    role_b = call("POST", f"/guilds/{gid}/roles", owner, {"name": "Hoist B"})
    call("PATCH", f"/guilds/{gid}/roles/hoist-positions", owner, [
        {"id": role_a["id"], "hoist_position": 2}, {"id": role_b["id"], "hoist_position": 1}], expected=204)
    stored = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT hoist_position FROM dbo.roles WHERE id={role_a['id']};")
    assert stored == "2", stored
    call("PATCH", f"/guilds/{gid}/roles/hoist-positions", member, [{"id": role_a["id"], "hoist_position": 3}], expected=403)
    call("PATCH", f"/guilds/{gid}/roles/hoist-positions", owner, [{"id": gid, "hoist_position": 1}], expected=400)
    call("DELETE", f"/guilds/{gid}/roles/hoist-positions", owner, expected=204)
    cleared = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.roles WHERE guild_id={gid} AND hoist_position IS NOT NULL;")
    assert cleared == "0", cleared

    # ---- ownership transfer ------------------------------------------------------------
    call("POST", f"/guilds/{gid}/transfer-ownership", member, {"new_owner_id": member_id}, expected=403)
    call("POST", f"/guilds/{gid}/transfer-ownership", owner, {"new_owner_id": member_id}, expected=400)  # password required
    transferred = call("POST", f"/guilds/{gid}/transfer-ownership", owner, {"new_owner_id": member_id, "password": owner_password})
    assert transferred["owner_id"] == member_id, transferred["owner_id"]
    call("POST", f"/guilds/{gid}/transfer-ownership", owner, {"new_owner_id": owner_id, "password": owner_password}, expected=403)

    print(f"PASS: {checks} rigel guild-management checks "
          "(discovery lifecycle, emoji/sticker bulk+clone+metadata, self member, hoist positions, ownership transfer)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as (origin, datasource):
        contract(origin, datasource)
