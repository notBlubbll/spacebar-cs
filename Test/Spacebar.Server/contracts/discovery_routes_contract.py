"""Discovery browse, channel preview and join routes (rigel discovery.rs parity).

Ports the three rigel server routes that had no native counterpart:
  * GET  /discovery/guilds                                  -> the /discoverable-guilds document
  * GET  /discovery/guilds/{guild_id}/channels/{channel_id} -> the previewed channel object
  * POST /discovery/guilds/{guild_id}/join                  -> idempotent join, 204

The browse route shares /discoverable-guilds' filters: discovery_excluded = 0, the
DISCOVERABLE feature, primary_category_id (category/categories), hideJoined and the
clamped limit/offset paging. Join reuses the invite join helper, so it inserts the member
row and emits GUILD_MEMBER_ADD to the guild plus GUILD_CREATE to the joiner.

Runs on a disposable SpacebarCheck<random> LocalDB host, never a shared database:
  python Test/Spacebar.Server/contracts/discovery_routes_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
from pathlib import Path
from uuid import uuid4

from calls_search_contract import PROJECT, http, sql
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
        name = "Discovery" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "SeCuRe99!" + name, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], call("GET", "/auth/whoami", result["token"])["id"]

    def listed(token, **params):
        suffix = "&".join(f"{key}={value}" for key, value in params.items())
        document = call("GET", "/discovery/guilds" + ("?" + suffix if suffix else ""), token)
        assert set(document) == {"total", "guilds", "offset", "limit"}, document.keys()
        return document

    owner, oid = register("Owner")
    browser, bid = register("Browser")
    outsider, xid = register("Outsider")

    sql(datasource, "IF NOT EXISTS(SELECT 1 FROM dbo.categories WHERE id=5) INSERT dbo.categories(id,name,localizations,is_primary) VALUES(5,N'Gaming',N'{}',1);"
                    "IF NOT EXISTS(SELECT 1 FROM dbo.categories WHERE id=6) INSERT dbo.categories(id,name,localizations,is_primary) VALUES(6,N'Music',N'{}',0);")

    first = call("POST", "/guilds", owner, {"name": "Discovery One " + uuid4().hex[:6]}, expected=201)["id"]
    second = call("POST", "/guilds", owner, {"name": "Discovery Two " + uuid4().hex[:6]}, expected=201)["id"]
    plain = call("POST", "/guilds", owner, {"name": "Not Listed " + uuid4().hex[:6]}, expected=201)["id"]
    first_channel = call("POST", f"/guilds/{first}/channels", owner, {"name": "preview-me", "type": 0}, expected=201)["id"]
    second_channel = call("POST", f"/guilds/{second}/channels", owner, {"name": "other-guild", "type": 0}, expected=201)["id"]

    def publish(gid, category):
        # features is a JSON column; build the array with CHAR(34) so the sqlcmd argv stays quote-free.
        sql(datasource, f"UPDATE dbo.guilds SET features=N'[' + CHAR(34) + N'DISCOVERABLE' + CHAR(34) + N']', "
                        f"discovery_excluded=0, primary_category_id={category}, member_count=3, presence_count=1 WHERE id={gid};")

    publish(first, 5)
    publish(second, 6)

    # ---- GET /discovery/guilds: the /discoverable-guilds document and filters ----------------
    document = listed(browser)
    ids = {guild["id"] for guild in document["guilds"]}
    assert {str(first), str(second)} <= ids and str(plain) not in ids, ids
    assert document["total"] >= 2, document["total"]
    row = next(guild for guild in document["guilds"] if guild["id"] == str(first))
    assert row["name"].startswith("Discovery One") and row["primary_category_id"] == 5, row
    assert row["primary_category"]["id"] == 5 and row["primary_category"]["name"] == "Gaming", row["primary_category"]
    checks += 1

    assert {guild["id"] for guild in listed(browser, category=5)["guilds"]} == {str(first)}
    assert {guild["id"] for guild in listed(browser, category=6)["guilds"]} == {str(second)}
    assert {guild["id"] for guild in listed(browser, categories="5,6")["guilds"]} >= {str(first), str(second)}
    page = listed(browser, limit=1, offset=1)
    assert page["limit"] == 1 and page["offset"] == 1 and len(page["guilds"]) <= 1, page
    checks += 1

    sql(datasource, f"UPDATE dbo.guilds SET discovery_excluded=1 WHERE id={first};")
    assert str(first) not in {guild["id"] for guild in listed(browser)["guilds"]}
    sql(datasource, f"UPDATE dbo.guilds SET discovery_excluded=0, features=N'[]' WHERE id={first};")
    assert str(first) not in {guild["id"] for guild in listed(browser)["guilds"]}
    publish(first, 5)
    checks += 1

    # ---- GET /discovery/guilds/{guild}/channels/{channel}: preview ----------------------------
    channel = call("GET", f"/discovery/guilds/{first}/channels/{first_channel}", browser)
    assert channel["id"] == str(first_channel) and channel["guild_id"] == str(first), channel
    assert channel["name"] == "preview-me" and channel["type"] == 0 and "permission_overwrites" in channel, channel
    checks += 1
    status, error = http(origin, "GET", f"/discovery/guilds/{first}/channels/{second_channel}", browser)
    assert status == 404 and error["code"] == 10003, (status, error)
    status, error = http(origin, "GET", f"/discovery/guilds/{plain}/channels/{first_channel}", browser)
    assert status == 404 and error["code"] == 10004, (status, error)
    checks += 1

    # ---- POST /discovery/guilds/{guild}/join: idempotent -------------------------------------
    before = call("GET", f"/guilds/{first}", owner)["member_count"]
    assert call("POST", f"/discovery/guilds/{first}/join", browser, expected=204) is None
    joined = {guild["id"] for guild in call("GET", "/users/@me/guilds", browser)}
    assert str(first) in joined, joined
    after = call("GET", f"/guilds/{first}", owner)["member_count"]
    assert after == before + 1, (before, after)
    # A second join is a no-op: still 204 and the member count does not move.
    assert call("POST", f"/discovery/guilds/{first}/join", browser, expected=204) is None
    assert call("GET", f"/guilds/{first}", owner)["member_count"] == after
    # hideJoined (the /discoverable-guilds setting) now hides it for the member only.
    assert str(first) not in {guild["id"] for guild in listed(browser)["guilds"]}
    assert str(first) in {guild["id"] for guild in listed(outsider)["guilds"]}
    checks += 1

    # Banned users are refused with the invite path's code; non-listed guilds are unknown.
    call("PUT", f"/guilds/{first}/bans/{xid}", owner, {"delete_message_seconds": 0}, expected=204)
    status, error = http(origin, "POST", f"/discovery/guilds/{first}/join", outsider)
    assert status == 403 and error["code"] == 40007, (status, error)
    status, error = http(origin, "POST", f"/discovery/guilds/{plain}/join", outsider)
    assert status == 404 and error["code"] == 10004, (status, error)
    checks += 1

    print(f"PASS: {checks} discovery browse/preview/join checks "
          "(document shape, category/limit/offset, discovery_excluded, DISCOVERABLE, preview codes, idempotent join)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as (origin, datasource):
        contract(origin, datasource)
