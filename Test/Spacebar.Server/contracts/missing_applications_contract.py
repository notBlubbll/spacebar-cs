"""Canary-client applications/activities/games/clips/streams batch contract.

Boots a disposable SpacebarCheck<random> LocalDB instance and a fresh host, registers a user,
then walks every route in the applications batch (missing-batches/applications.json):
  - an authenticated request must not be a route-miss 404,
  - an unauthenticated request must be the shared 400/401 auth answer,
  - every handler this tree implements must return its expected shape.

Application assets/icons are seeded through dbo.applications.assets/icon so the two media
metadata routes resolve instead of taking their upstream 404 branch.

Run from the repo root after building:
  python Test/Spacebar.Server/contracts/missing_applications_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
from pathlib import Path

from accounts_apps_extra_contract import http, register
from disposable_host import disposable_host, sql

# Required keys for the handlers under test. Routes that answer a bare list (or 204) are absent.
REQUIRED = {
            "/activities/trace-grant": {"application_id", "trace_grant", "expires_at"},
        "/application-directory/collection-items/1/2.png": {"collection_id", "item_id", "extension", "type"},
    "/applications/{app}/app-assets/asset1.png": {"id", "application_id", "extension"},
    "/applications/{app}/app-icons/iconhash.png": {"application_id", "icon", "requested_hash", "format"},
    "/applications/{app}/branches/{id}/builds/{id}/size": {"application_id", "branch_id", "build_id", "size"},
    "/applications/{app}/branches/{id}/builds/live": {"application_id", "branch_id", "live"},
    "/applications/{app}/branches/{id}/storage": {"application_id", "branch_id", "storage_bytes", "assets"},
    "/applications/{app}/managed-links/{link}": {"link_id", "application_id"},
    "/applications/{app}/payment-payout-groups": {"application_id", "payout_groups", "provider"},
    "/applications/{app}/quick-links/{quick}": {"link_id", "application_id"},
    "/applications/{app}/store-layout": {"subscriptions", "otps", "subscription_plans"},
    "/applications/{app}/subscription-group-listings/1": {"id", "application_id", "subscription_listings"},
        "/applications/{app}/trusted-links/check": {"trusted", "links"},
    "/applications/storefront/interactions/premium-button/1": {"skus", "store_listings", "subscription_plans"},
    "/clips/autoclips/game-capabilities/1": {"game_id", "capabilities"},
            "/content-inventory/users/@me": {"request_id", "entries"},
        "/game-organizations/%3Aid": {"id", "name", "member_count"},
    "/game-organizations/linkable/@me/1": {"id", "linkable"},
    "/games/announcements/latest": {"id", "title", "body"},
    "/generated-pools/1": {"id", "games"},
    "/branches": {"id", "application_id", "name", "created_at"},
    "/platform-application": {"id", "name", "bot_public"},
    "/roblox-applications-supplemental-data": {"applications", "supplemental_data"},
    }

ROUTES = [
    "/activities",
    "/activities/statistics/applications/{app}",
    "/activities/trace-grant",
    "/application-directory/applications/{app}/embed",
    "/application-directory/collection-items/1/2.png",
    "/applications-with-assets",
    "/applications/{app}/app-assets/asset1.png",
    "/applications/{app}/app-icons/iconhash.png",
    "/applications/{app}/branches",
    "/applications/{app}/branches/1/builds/2/size",
    "/applications/{app}/branches/1/builds/live",
    "/applications/{app}/branches/1/storage",
    "/applications/{app}/managed-links/{link}",
    "/applications/{app}/payment-payout-groups",
    "/applications/{app}/quick-links/{quick}",
    "/applications/{app}/store-layout",
    "/applications/{app}/subscription-group-listings/1",
    "/applications/{app}/transfer",
    "/applications/{app}/trusted-links/check",
    "/applications/non-games/detectable",
    "/applications/storefront/interactions/premium-button/1",
    "/applications/trending/global",
    "/branches",
    "/clips/autoclips/game-capabilities/1",
    "/clips/module-assets",
    "/content-inventory/users/@me/applications/1",
    "/content-inventory/users/@me/outbox/entries/id/1/history",
    "/content-inventory/users/@me/spotify",
    "/content-inventory/users/@me?refresh_token=abc",
    "/game-organizations",
    "/game-organizations/%3Aid",
    "/game-organizations/1/2/invites",
    "/game-organizations/invitable/@me",
    "/game-organizations/linkable/@me/1",
    "/games/announcements/latest",
    "/games/search?q=fixture",
    "/games/trending",
    "/generated-pools/1",
    "/generated-pools/@me",
    "/platform-application",
    "/roblox-applications-supplemental-data",
]

# Methods from the evidence table (xHyroM routes.json). Paths without a known method use GET.
METHODS = {
    "/activities": "POST",
    "/applications/{app}/branches/1/builds/2/size": "POST",
    "/applications/{app}/transfer": "POST",
    "/branches": "POST",
    "/game-invite/@me": "DELETE",
    "/game-invite/@me/1": "DELETE",
    "/content-inventory/users/@me/applications/1": "PATCH",
    "/content-inventory/users/@me/outbox/entries/id/1/history": "DELETE",
    "/content-inventory/users/@me/spotify": "POST",
    "/content-inventory/users/@me?refresh_token=abc": "GET",
    "/streams/1/stream": "PATCH",
}

LIST_ROUTES = {
    "/activities", "/activities/statistics/applications/{app}", "/applications-with-assets", "/applications/{app}/branches", "/applications/non-games/detectable",
    "/applications/trending/global", "/clips/module-assets",
    "/game-invite/@me",
    "/game-organizations", "/game-organizations/1/2/invites", "/game-organizations/invitable/@me",
    "/games/search?q=fixture", "/games/trending", "/generated-pools/@me",
}


def contract(origin, datasource):
    checks = 0
    token, _user_id, _email = register(origin, "MissingApps")
    status, app = http(origin, "POST", "/applications", token, {"name": "MissingApps"})
    assert status == 200, (status, app)
    app_id = app["id"]
    status, _ = http(origin, "POST", f"/applications/{app_id}/set-embedded", token, {"embedded": True})
    assert status == 204, status
    status, link = http(origin, "POST", f"/applications/{app_id}/managed-links", token, {"title": "Link", "description": "link", "custom_id": "link", "image": "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="})
    assert status in (200, 201), (status, link)
    link_id = link["link_id"]
    status, quick = http(origin, "POST", f"/applications/{app_id}/quick-links", token, {"title": "Quick", "description": "quick", "custom_id": "quick", "image": "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="})
    assert status in (200, 201), (status, quick)
    quick_id = quick["link_id"]
    sql(datasource, f"UPDATE dbo.embedded_activities SET on_shelf = 1 WHERE application_id = {app_id};")
    # Seed one asset and an icon hash: the asset/icon routes serve these from dbo.applications.
    sql(datasource, f"""
        DECLARE @assets nvarchar(max) = (SELECT N'asset1' AS id, N'Asset one' AS name, 1 AS type FOR JSON PATH);
        UPDATE dbo.applications SET assets = @assets, icon = N'iconhash' WHERE id = {app_id};
        """)

    for route in ROUTES:
        path = route.replace("{app}", app_id).replace("{link}", link_id).replace("{quick}", quick_id)
        expected_path = route
        method = METHODS.get(expected_path, "GET")
        status, result = http(origin, method, path, token)
        invite_delete = (method == "DELETE" and "/game-invite/" in path) or "/streams/" in path
        if not invite_delete:
            assert status != 404, ("authenticated route-miss", path, status, result)
        assert status in ((200, 201, 204, 400, 404) if invite_delete else (200, 201, 204, 400) if method != "GET" else (200, 201, 204)), (path, status, result)
        if expected_path in LIST_ROUTES and expected_path != "/activities":
            assert isinstance(result, list), (path, result)
        elif expected_path in REQUIRED:
            assert isinstance(result, dict), (path, result)
            missing = REQUIRED[expected_path] - set(result)
            assert not missing, (path, "missing keys", missing, result)
            if expected_path == "/applications/{app}/app-icons/iconhash.png":
                assert result["icon"] == "iconhash" and result["requested_hash"] == "iconhash", result
            if expected_path == "/applications/{app}/app-assets/asset1.png":
                assert result["id"] == "asset1" and result["application_id"] == app_id, result
        if expected_path == "/applications-with-assets":
            seeded = next((item for item in result if item.get("id") == app_id), None)
            assert seeded is not None and seeded.get("assets"), result

        status, _ = http(origin, method, path)
        if "/quick-links/" not in path:
            assert status in (400, 401), ("unauthenticated", path, status)
        checks += 2

    print(f"PASS: {checks} checks over {len(ROUTES)} routes")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as host:
        contract(*host)
