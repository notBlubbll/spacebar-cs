"""Activities shelf + application directory + disclosures + entitlements contract.

Depth-audit contract for the discord-oss e9d908f3 handlers behind routes that already exist
natively (no route is registered twice). It runs against a disposable SpacebarCheck<random>
LocalDB instance and a freshly started host, and never touches a shared database.

Covers:
  - GET /activities/shelf: public application projection, activity config, and the
    application+activity asset concatenation (withAssets).
  - GET /application-directory-static/{categories,collections,search,applications/:id,similar}.
  - GET/POST /applications/:id/disclosures: unknown id is 404 UNKNOWN_APPLICATION, POST is 204.
  - GET entitlements for an application, a guild and the current user.
  - GET quests/promotions/outbound-promotion codes: upstream's empty fixtures (STORE-S02).

Run from the repo root after building:
  python Test/Spacebar.Server/contracts/activities_extras_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
import json
from pathlib import Path

from accounts_apps_extra_contract import http, register
from disposable_host import disposable_host, sql

EMBEDDED = 1 << 17


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    owner, owner_id, _ = register(origin, "ActOwner")
    outsider, outsider_id, _ = register(origin, "ActGuest")

    # A directory application: public bot, discoverable, with a shelved-but-not-on-shelf
    # activity so only its owner sees it in the shelf but everybody sees it in the directory.
    name = "ActDir" + owner_id[-8:]
    app = call("POST", "/applications", owner, {"name": name})
    app_id = app["id"]
    call("POST", f"/applications/{app_id}/bot", owner, {})
    # FOR JSON PATH builds the two asset arrays without literal double quotes in the -Q text.
    sql(datasource, f"""
        DECLARE @app_assets nvarchar(max) = (SELECT N'app-asset' AS id, N'App asset' AS name, 1 AS type FOR JSON PATH);
        DECLARE @activity_assets nvarchar(max) = (SELECT N'activity-asset' AS id, N'Activity asset' AS name, 2 AS type FOR JSON PATH);
        UPDATE dbo.applications SET flags = flags | {EMBEDDED}, discoverability_state = 3,
            assets = @app_assets WHERE id = {app_id};
        INSERT INTO dbo.embedded_activities (application_id, on_shelf, shelf_rank, assets)
            VALUES ({app_id}, 0, 7, @activity_assets);
        """)

    # ---- activities shelf -------------------------------------------------------------------
    shelf = call("GET", "/activities/shelf", owner)
    assert set(shelf) == {"activities", "applications", "assets"}, shelf
    activity = next(item for item in shelf["activities"] if item["application_id"] == app_id)
    assert activity["shelf_rank"] == 7 and activity["supported_platforms"] == ["web"], activity
    assert activity["client_platform_config"]["web"]["release_phase"] == "global_launch", activity
    projected = next(item for item in shelf["applications"] if item["id"] == app_id)
    assert projected["embedded_activity_config"]["application_id"] == app_id, projected
    assert projected["embedded_surfaces"] == [0] and projected["is_discoverable"] is True, projected
    assert [asset["id"] for asset in shelf["assets"][app_id]] == ["app-asset", "activity-asset"], shelf["assets"]
    empty_shelf = call("GET", "/activities/shelf", outsider)
    assert empty_shelf == {"activities": [], "applications": [], "assets": {}}, empty_shelf

    # ---- application directory --------------------------------------------------------------
    categories = call("GET", "/application-directory-static/categories", owner)
    assert [category["id"] for category in categories] == list(range(1, 9)) and categories[0]["name"] == "Social", categories
    collections = call("GET", "/application-directory-static/collections", owner)
    assert len(collections) == 1 and collections[0]["title"] == "Apps on this instance", collections
    items = collections[0]["application_directory_collection_items"]
    assert items and items[0]["id"] == app_id and items[0]["application"]["id"] == app_id, items
    search = call("GET", "/application-directory-static/search?query=" + name, owner)
    assert search["type"] == 1 and search["result_count"] == 1 and search["num_pages"] == 1, search
    assert search["results"][0]["type"] == 1 and search["results"][0]["data"]["id"] == app_id, search
    assert isinstance(search["load_id"], str) and search["counts_by_category"] == {}, search
    # A huge page is an empty page upstream, not an int overflow reaching SQL as a negative OFFSET.
    huge = call("GET", "/application-directory-static/search?query=" + name + "&page=2147483647", owner)
    assert huge["result_count"] == 1 and huge["results"] == [], huge
    too_long = call("GET", "/application-directory-static/search?query=" + "x" * 101, owner, expected=400)
    assert too_long["code"] == 50035, too_long
    detail = call("GET", f"/application-directory-static/applications/{app_id}", owner)
    assert detail["id"] == app_id and detail["directory_entry"]["type"] == 1, detail
    similar = call("GET", f"/application-directory-static/applications/{app_id}/similar", owner)
    assert similar["applications"] == [] and similar["num_pages"] == 0 and isinstance(similar["load_id"], str), similar

    # ---- disclosures ------------------------------------------------------------------------
    disclosures = call("GET", f"/applications/{app_id}/disclosures", owner)
    assert disclosures == {"disclosures": [], "acked_disclosures": [], "all_acked": True}, disclosures
    missing = call("GET", "/applications/999999999999999999/disclosures", owner, expected=404)
    assert missing["code"] == 10002, missing
    assert call("POST", f"/applications/{app_id}/disclosures", owner, {"disclosures": []}, expected=204) == b""

    # ---- quests / promotions (STORE-S02) -------------------------------------------------------
    # Upstream's own fixtures (discord-oss quests.ts/promotions.ts/outbound-promotions.ts at
    # e9d908f3): there is no ad or promotion provider, so the deterministic local decision is the
    # null decision for every caller - no quest or creative is issued, no outbound code is minted,
    # and nothing is charged. The 86400 response_ttl_seconds is only the client's cache hint.
    quests = call("GET", "/quests/@me", owner)
    assert quests == {"quests": [], "excluded_quests": [], "quest_enrollment_blocked_until": None, "quest_access_suspended_until": None}, quests
    assert call("GET", "/quests/@me/claimed", owner) == {"quests": []}
    decision = call("GET", "/quests/decision", owner)
    assert decision == {"request_id": None, "quest": None, "creative": None, "ad_identifiers": None, "ad_context": None, "response_ttl_seconds": 86400}, decision
    assert call("GET", "/quests/decision", outsider) == decision
    assert call("GET", "/quests/get-decisions", owner) == {"request_id": None, "decisions": []}
    assert call("GET", "/promotions", owner) == []
    assert call("GET", "/users/@me/outbound-promotions/codes", owner) == []
    assert call("GET", "/users/@me/outbound-promotions/codes", owner) == []
    denied_decision = call("GET", "/quests/decision", expected=400)
    assert denied_decision["code"] == 40001, denied_decision

    # ---- entitlements -----------------------------------------------------------------------
    assert call("GET", f"/applications/{app_id}/entitlements", owner) == []
    assert call("GET", f"/applications/{app_id}/entitlements?exclude_consumed=true", owner) == []
    guild = call("POST", "/guilds", owner, {"name": "ActEntitlements"}, expected=201)
    guild_id = guild["id"]
    assert call("GET", f"/guilds/{guild_id}/entitlements", owner) == []
    assert call("GET", f"/guilds/{guild_id}/entitlements", outsider) == []
    assert call("GET", "/users/@me/entitlements", owner) == []
    assert call("GET", f"/users/@me/applications/{app_id}/entitlements", owner) == []

    print(f"PASS: {checks} activities/directory/disclosures/entitlements checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as host:
        contract(*host)
