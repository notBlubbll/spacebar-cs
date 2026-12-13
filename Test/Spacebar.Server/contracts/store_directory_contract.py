"""Store, application directory, GIF autocomplete and profile-badge contract.

Proves the e9d908f3 catalog routes against a disposable sqllocaldb instance named
SpacebarCheck<random> only. The catalog name SpacebarTest is created on that instance
and dropped with it. It is not the shared Spacebar or SpacebarTest database.

Usage (from repo root, after a build):
  python Test/Spacebar.Server/store_directory_contract.py
"""

import argparse
import base64
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).absolute().parents[3] / "Server" / "Spacebar.Server"
POWERUPS = "1340102344645283891"
COLLECTIBLES = "1096190356233670716"
PACK = "910000000000000001"
STICKER = "910000000000000002"
BADGE_PNG = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==")
SURFACES = {
    "widget_top": {"layout": "widget_top_hero", "components": {}},
    "widget_bottom": {"layout": "widget_bottom_stats", "components": {}},
    "add_widget_preview": {"layout": "add_widget_preview_hero", "components": {}},
}


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        kind = response.headers.get("Content-Type", "")
        parsed = json.loads(raw) if raw and "application/json" in kind else None
        return response.status, dict(response.headers), parsed


def sql(datasource, query):
    # Feed the batch through stdin: Windows command-line quoting mangles JSON double quotes in -Q.
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-y", "8000"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr + "\n" + query)
    return result.stdout.strip()


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, headers, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return headers, result

    def register(label):
        name = "Store" + label + uuid4().hex[:8]
        _, result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True,
        })
        return result["token"]

    owner = register("Own")
    other = register("Oth")
    _, who = call("GET", "/users/@me", owner)
    user_id = who["id"]

    denied, body = call("GET", "/shop/search", expected=400)
    assert body["code"] == 40001, body
    checks += 1
    ORBS = "8100000000000000000"  # synthetic category sku, only synthesized when no mirrored product is the badge
    BADGE = "1342211853484429445"
    # STORE-S01: the shop serves the embedded discord-oss assets/collectibles.json mirror (e9d908f3)
    # through Collectibles.parse/withCustom: 102 categories in descending-sku order, prices zeroed,
    # premium_type 2, hide_badge = not orbs-exclusive, position = parse index until overridden.
    def _currencies(product):
        return [price["currency"] for price in product.get("prices", {}).get("0", {}).get("country_prices", {}).get("prices", [])]

    def _orbs_exclusive(product):
        currencies = _currencies(product)
        return "discord_orb" in currencies and all(currency == "discord_orb" for currency in currencies)

    def _sells_orbs(product):
        return "discord_orb" in _currencies(product)

    def _amounts(product):
        return [price["amount"] for group in product.get("prices", {}).values() for price in group.get("country_prices", {}).get("prices", [])]

    def _searchable_skus(cats):
        seen, found = set(), []
        for category in cats:
            for product in category["products"]:
                if product["sku_id"] in seen:
                    continue
                seen.add(product["sku_id"])
                ptype = product.get("type")
                if ptype == 2000:
                    variants = product.get("variants") or []
                    ptype = variants[0].get("type") if variants else None
                if ptype in (0, 1, 2, 3, 1000):
                    found.append(product["sku_id"])
        return found

    def _snow_iso(sku):
        from datetime import datetime, timedelta, timezone
        moment = datetime(1970, 1, 1, tzinfo=timezone.utc) + timedelta(milliseconds=(int(sku) >> 22) + 1420070400000)
        return moment.strftime("%Y-%m-%dT%H:%M:%S.") + f"{moment.microsecond // 1000:03d}Z"

    _, categories = call("GET", "/collectibles-categories/v2", owner)
    mirrored = categories["categories"]
    assert categories["collections"] == [] and len(mirrored) == 102, len(mirrored)
    assert [category["position"] for category in mirrored] == list(range(102)), mirrored[:1]
    assert all(category["customized"] is False for category in mirrored)
    assert mirrored[0]["sku_id"] == "1561844530079076372" and mirrored[0]["name"] == "Deadpool/Wolverine", mirrored[0]
    assert ORBS not in {category["sku_id"] for category in mirrored}  # badge is mirrored, so no synthetic Orbs category
    assert mirrored[0]["products"][0]["prices"] and all(amount == 0 for amount in _amounts(mirrored[0]["products"][0])), mirrored[0]["products"][0]
    orbs = next(category for category in mirrored if any(product["sku_id"] == BADGE for product in category["products"]))
    ORBS_CAT = orbs["sku_id"]
    badge = next(product for product in orbs["products"] if product["sku_id"] == BADGE)
    assert badge["name"] == "Orbs Apprentice Badge" and badge["type"] == 3000, badge
    assert badge["hide_badge"] is False and badge["premium_type"] == 2, badge
    assert badge["prices"] and _currencies(badge) == ["discord_orb"] and all(amount == 0 for amount in _amounts(badge)), badge
    checks += 1
    _, categories_v1 = call("GET", "/collectibles-categories", owner)
    assert categories_v1 == mirrored, categories_v1[:1]
    checks += 1
    # collectibles-shop.ts over the mirrored catalog: hero is the first non-orbs-exclusive category,
    # ranked is every non-orbs-exclusive listed product in category order.
    _, shop = call("GET", "/collectibles-shop", owner)
    listed = [category for category in mirrored if category["products"]]
    assert [category["sku_id"] for category in shop["categories"]] == [category["sku_id"] for category in listed], shop["categories"][:1]
    hero_cat = next(category for category in listed if not all(_orbs_exclusive(product) for product in category["products"]))
    hero = shop["shop_blocks"][0]
    assert hero["type"] == 0 and hero["category_sku_id"] == hero_cat["sku_id"] and hero["name"] == hero_cat["name"], hero
    assert hero["ranked_sku_ids"] == (hero_cat["hero_ranking"] if hero_cat.get("hero_ranking") is not None else [product["sku_id"] for product in hero_cat["products"]]), hero
    ranked_expected = []
    for category in listed:
        for product in category["products"]:
            if not _orbs_exclusive(product) and product["sku_id"] not in ranked_expected:
                ranked_expected.append(product["sku_id"])
    assert shop["shop_blocks"][-1]["type"] == 2 and shop["shop_blocks"][-1]["ranked_sku_ids"] == ranked_expected, shop["shop_blocks"][-1]["ranked_sku_ids"][:3]
    # orbs tab: one type-4 block per category holding an orbs-exclusive product (the Orbs category),
    # then the non-exclusive orb-priced products.
    _, orb_shop = call("GET", "/collectibles-shop?tab=orbs", owner)
    excl_cats = [category for category in listed if any(_orbs_exclusive(product) for product in category["products"])]
    assert [block["category_sku_id"] for block in orb_shop["shop_blocks"] if block["type"] == 4] == [category["sku_id"] for category in excl_cats], orb_shop["shop_blocks"]
    assert orb_shop["shop_blocks"][0]["ranked_sku_ids"] == [product["sku_id"] for product in excl_cats[0]["products"] if _orbs_exclusive(product)], orb_shop["shop_blocks"][0]
    either_expected = []
    for category in listed:
        for product in category["products"]:
            if _sells_orbs(product) and not _orbs_exclusive(product) and product["sku_id"] not in either_expected:
                either_expected.append(product["sku_id"])
    assert orb_shop["shop_blocks"][-1]["type"] == 2 and orb_shop["shop_blocks"][-1]["ranked_sku_ids"] == either_expected, orb_shop["shop_blocks"][-1]
    assert [category["sku_id"] for category in orb_shop["categories"]] == [category["sku_id"] for category in listed if any(_sells_orbs(product) for product in category["products"])], orb_shop["categories"][:1]
    checks += 1
    _, product = call("GET", f"/collectibles-products/{BADGE}", owner)
    assert product["name"] == "Orbs Apprentice Badge" and product["sku_id"] == BADGE, product
    checks += 1
    # Products nested inside bundles are indexed by sku directly (Collectibles.product over the full map).
    bundle = next(product for category in mirrored for product in category["products"] if product["type"] == 1000 and product.get("bundled_products"))
    _, nested = call("GET", f"/collectibles-products/{bundle['bundled_products'][0]['sku_id']}", owner)
    assert nested["sku_id"] == bundle["bundled_products"][0]["sku_id"], nested
    checks += 1
    _, missing = call("GET", "/collectibles-products/123", owner, expected=404)
    assert missing["code"] == 10027 and missing["message"] == "Unknown SKU", missing
    checks += 1
    # The one non-badge external SKU in the mirror (3-Day Nitro Credit) is unusable and unindexed.
    _, external = call("GET", "/collectibles-products/1333912750274904064", owner, expected=404)
    assert external["code"] == 10027, external
    checks += 1

    # virtual-currency redeem and the premium claim. The Orbs badge is the only orb-priced SKU.
    _, empty_purchases = call("GET", "/users/@me/collectibles-purchases", owner)
    assert empty_purchases == [], empty_purchases
    checks += 1
    _, unknown_redeem = call("POST", "/virtual-currency/skus/123/redeem", owner, expected=404)
    assert unknown_redeem["code"] == 10027 and unknown_redeem["message"] == "Unknown SKU", unknown_redeem
    checks += 1
    _, numeric_claim = call("PUT", "/users/@me/claim-premium-collectibles-product", owner, {"sku_id": 1}, expected=404)
    assert numeric_claim["code"] == 10027, numeric_claim
    checks += 1
    _, missing_claim = call("PUT", "/users/@me/claim-premium-collectibles-product", owner, {}, expected=404)
    assert missing_claim["code"] == 10027, missing_claim
    checks += 1
    # A mirrored (non-custom) product resolves through the same grant index: redeem and claim both
    # grant it, and the purchase list returns the mirrored shape. A second owner keeps the
    # single-owner counts below intact.
    orb_product = next(product for category in mirrored for product in category["products"]
                       if product["sku_id"] != BADGE and product.get("type") in (0, 1, 2, 3) and _sells_orbs(product))
    flat_product = next(product for category in mirrored for product in category["products"]
                        if product.get("type") in (0, 1, 2, 3) and not _sells_orbs(product))
    _, orb_read = call("GET", f"/collectibles-products/{orb_product['sku_id']}", other)
    assert orb_read["sku_id"] == orb_product["sku_id"], orb_read
    checks += 1
    _, flat_redeem = call("POST", f"/virtual-currency/skus/{flat_product['sku_id']}/redeem", other, expected=404)
    assert flat_redeem["code"] == 10027 and flat_redeem["message"] == "Unknown SKU", flat_redeem
    checks += 1
    _, mirrored_redeem = call("POST", f"/virtual-currency/skus/{orb_product['sku_id']}/redeem", other)
    assert len(mirrored_redeem) == 1 and mirrored_redeem[0]["sku_id"] == orb_product["sku_id"], mirrored_redeem
    assert mirrored_redeem[0]["type"] == 12 and mirrored_redeem[0]["user_id"] != user_id, mirrored_redeem
    checks += 1
    _, mirrored_claim = call("PUT", "/users/@me/claim-premium-collectibles-product", other, {"sku_id": orb_product["sku_id"]})
    assert [row["sku_id"] for row in mirrored_claim] == [orb_product["sku_id"]], mirrored_claim
    assert mirrored_claim[0]["purchase_type"] == 0 and mirrored_claim[0]["expires_at"] is None, mirrored_claim
    checks += 1
    _, mirrored_purchases = call("GET", "/users/@me/collectibles-purchases", other)
    assert [row["sku_id"] for row in mirrored_purchases] == [orb_product["sku_id"]], mirrored_purchases
    assert mirrored_purchases[0]["name"] == orb_product["name"] and mirrored_purchases[0]["type"] == orb_product["type"], mirrored_purchases
    checks += 1
    _, redeemed = call("POST", f"/virtual-currency/skus/{BADGE}/redeem", owner)
    assert len(redeemed) == 1, redeemed
    entitlement = redeemed[0]
    assert entitlement["sku_id"] == BADGE and entitlement["application_id"] == "521842831262875670"
    assert entitlement["user_id"] == user_id and entitlement["type"] == 12 and entitlement["deleted"] is False
    assert entitlement["consumed"] is False and entitlement["gift_code_flags"] == 0
    assert entitlement["starts_at"] is None and entitlement["ends_at"] is None and len(entitlement["id"]) >= 17
    checks += 1
    _, again = call("POST", f"/virtual-currency/skus/{BADGE}/redeem", owner)
    assert again[0]["id"] != entitlement["id"] and again[0]["sku_id"] == BADGE, again
    checks += 1
    _, purchases = call("GET", "/users/@me/collectibles-purchases", owner)
    assert len(purchases) == 1 and purchases[0]["sku_id"] == BADGE and purchases[0]["purchase_type"] == 0
    assert purchases[0]["expires_at"] is None and purchases[0]["name"] == "Orbs Apprentice Badge"
    assert purchases[0]["purchased_at"].endswith("Z") and purchases[0]["type"] == 3000
    checks += 1
    _, claimed = call("PUT", "/users/@me/claim-premium-collectibles-product", owner, {"sku_id": BADGE})
    assert len(claimed) == 1 and claimed[0]["sku_id"] == BADGE and claimed[0]["purchase_type"] == 0
    assert claimed[0]["expires_at"] is None and "id" not in claimed[0], claimed
    checks += 1
    # Native SKU/entitlement entities (0073). The two redemptions and the claim persisted rows;
    # the pinned upstream listing fixtures are [] only because they never grant anything.
    ENTITLEMENTS_APP = "521842831262875670"
    _, skus = call("GET", f"/applications/{ENTITLEMENTS_APP}/skus", owner)
    assert {row["id"] for row in skus} == {BADGE, orb_product["sku_id"]}, skus
    assert all(row["application_id"] == ENTITLEMENTS_APP for row in skus), skus
    badge_sku = next(row for row in skus if row["id"] == BADGE)
    assert badge_sku["name"] == "Orbs Apprentice Badge" and badge_sku["type"] == 3000, badge_sku
    _, no_skus = call("GET", "/applications/1/skus", owner)
    assert no_skus == [], no_skus
    checks += 1
    _, mine = call("GET", "/users/@me/entitlements", owner)
    assert len(mine) == 3, mine
    assert {item["type"] for item in mine} == {12, 13} and all(item["sku_id"] == BADGE for item in mine)
    assert all(item["user_id"] == user_id and item["guild_id"] is None and item["deleted"] is False for item in mine)
    assert all(item["consumed"] is False and item["starts_at"] is None and item["ends_at"] is None for item in mine)
    checks += 1
    _, app_entitlements = call("GET", f"/applications/{ENTITLEMENTS_APP}/entitlements", owner)
    # The listing is application-wide (no user filter): three owner grants plus the other owner's
    # mirrored redemption and claim.
    assert len(app_entitlements) == 5, app_entitlements
    _, no_app_entitlements = call("GET", "/applications/1/entitlements", owner)
    assert no_app_entitlements == [], no_app_entitlements
    checks += 1
    _, gifts = call("GET", "/users/@me/entitlements/gifts", owner)
    assert gifts == [], gifts
    checks += 1
    _, user_app = call("GET", f"/users/@me/applications/{ENTITLEMENTS_APP}/entitlements", owner)
    assert len(user_app) == 3, user_app
    checks += 1
    sql(datasource, f"INSERT dbo.entitlements(id,sku_id,application_id,user_id,guild_id,type) VALUES (987654321012345678,N'{BADGE}',999,NULL,555,1);")
    _, guild_entitlements = call("GET", "/guilds/555/entitlements", owner)
    assert len(guild_entitlements) == 1 and guild_entitlements[0]["guild_id"] == "555" and guild_entitlements[0]["user_id"] is None, guild_entitlements
    _, other_guild = call("GET", "/guilds/556/entitlements", owner)
    assert other_guild == [], other_guild
    checks += 1
    sql(datasource, f"UPDATE dbo.entitlements SET consumed=1 WHERE id={mine[0]['id']};")
    _, unexcluded = call("GET", f"/applications/{ENTITLEMENTS_APP}/entitlements", owner)
    _, excluded = call("GET", f"/applications/{ENTITLEMENTS_APP}/entitlements?exclude_consumed=true", owner)
    assert len(unexcluded) == 5 and len(excluded) == 4, (unexcluded, excluded)
    checks += 1
    call("DELETE", f"/users/@me/entitlements/{mine[1]['id']}", owner, expected=204)
    _, after_revoke = call("GET", "/users/@me/entitlements", owner)
    assert len(after_revoke) == 2, after_revoke
    _, gone = call("DELETE", f"/users/@me/entitlements/{mine[1]['id']}", owner, expected=404)
    assert gone["code"] == 10004 and gone["message"] == "Unknown Entitlement", gone
    # The pinned collection handlers ignore the id, so a malformed one is 200 []; the native
    # revoke route keeps its own 404 shape for a malformed entitlement id.
    for path in ("/applications/not-a-number/entitlements", "/applications/not-a-number/skus",
                 "/users/@me/applications/not-a-number/entitlements", "/guilds/not-a-number/entitlements"):
        _, ignored = call("GET", path, owner)
        assert ignored == [], (path, ignored)
    _, bad_revoke = call("DELETE", "/users/@me/entitlements/not-a-number", owner, expected=404)
    assert bad_revoke["code"] == 10004 and bad_revoke["message"] == "Unknown Entitlement", bad_revoke
    checks += 1
    badge_row = sql(datasource, f"SELECT description + N'|' + icon FROM dbo.badges WHERE icon=N'83d8a1eb09a8d64e59233eec5d4d5c2d';")
    assert badge_row == "Orbs Apprentice|83d8a1eb09a8d64e59233eec5d4d5c2d", badge_row
    owned_badges = sql(datasource, f"SELECT badge_ids FROM dbo.users WHERE id={user_id};")
    assert "83d8a1eb09a8d64e59233eec5d4d5c2d" not in owned_badges and owned_badges.startswith("["), owned_badges
    rows = sql(datasource, f"SELECT COUNT(*) FROM dbo.user_collectibles WHERE user_id={user_id} AND sku_id=N'{BADGE}';")
    assert rows.splitlines()[0].strip() == "1", rows
    checks += 1
    _, search = call("GET", "/shop/search?limit=0&offset=5&search=" + ("a" * 120), owner)
    assert search["skus"] == [] and search["pagination"] == {"offset": 5, "limit": 1, "total": 0, "has_more": False}, search
    checks += 1
    _, capped = call("GET", "/shop/search?limit=9999&offset=nope&item_types=0,1&item_types=2", owner)
    assert capped["pagination"] == {"offset": 0, "limit": 200, "total": len(_searchable_skus(mirrored)), "has_more": True}, capped["pagination"]
    assert len(capped["skus"]) == 200, capped["skus"][:3]
    checks += 1
    _, front = call("GET", "/storefront/collections?collection_ids=1,2", owner)
    assert front == {"collections": []}, front
    checks += 1
    # The synthetic Orbs category sku is not a mirrored collection (the badge lives in the Orbs category).
    _, synthetic = call("GET", f"/storefront/collections?collection_ids={ORBS}", owner)
    assert synthetic == {"collections": []}, synthetic
    checks += 1
    _, asked = call("GET", f"/storefront/collections?collection_ids={ORBS_CAT}", owner)
    collection = asked["collections"][0]
    assert collection["id"] == ORBS_CAT and collection["application_id"] == COLLECTIBLES, collection
    assert collection["is_orbs_exclusive"] == all(_orbs_exclusive(product) for product in orbs["products"]), collection
    assert collection["product_ids"] == [product["sku_id"] for product in orbs["products"]], collection
    assert collection["created_at"] == _snow_iso(ORBS_CAT) and collection["products"][0]["sku_ids"] == [BADGE], collection
    # storefrontCollection copies every category field outside CATEGORY_FIELDS into tenant metadata.
    meta = collection["tenant_metadata"]["collectibles"]
    assert meta["hero_ranking"] == orbs["hero_ranking"], meta
    assert collection["products"][0]["tenant_metadata"]["collectibles"]["hide_badge"] is False
    assert collection["products"][0]["skus"][0]["tenant_metadata"]["collectibles"]["option_selector_display_value"] is None
    checks += 1
    _, foreign = call("GET", "/storefront/collections/applications?application_id=1", owner)
    assert foreign == {"collections": [], "total": 0}, foreign
    checks += 1
    _, home = call("GET", f"/storefront/collections/applications?application_id={COLLECTIBLES}&include_products=false&limit=5", owner)
    assert home["total"] == len(listed) and home["collections"][0]["id"] == listed[0]["sku_id"], home["total"]
    assert home["collections"][0]["products"] == [] and home["collections"][0]["product_ids"] == [product["sku_id"] for product in listed[0]["products"]], home["collections"][0]
    checks += 1
    _, empty_listings = call("GET", "/store/published-listings/skus", owner)
    assert empty_listings == []
    # skus/#sku_id/subscription-plans.ts uses res.sendStatus(404): Express's text/plain body.
    request = Request(origin + "/api/v9/store/published-listings/skus/123/subscription-plans", headers={"Authorization": owner})
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        assert response.status == 404 and response.headers.get("Content-Type", "").startswith("text/plain")
        assert response.read().decode() == "Not Found"
    _, plans = call("GET", "/store/published-listings/skus/521842865731534868/subscription-plans", owner)
    assert [row["id"] for row in plans["subscription_plans"]] == ["511651856145973248", "511651860671627264"], plans
    _, app_plans = call("GET", "/store/published-listings/applications/not-a-number/subscription-plans", owner)
    assert app_plans[0]["fallback_price"] == 499 and app_plans[0]["currency"] == "eur", app_plans
    checks += 1
    _, listings = call("GET", f"/store/published-listings/skus?application_id={POWERUPS}", owner)
    assert len(listings) == 12, len(listings)
    level = listings[0]
    assert level["id"] == "1341586379779604621" and level["summary"] == "Level 1" and level["sku"]["slug"] == "level-1"
    assert level["sku"]["powerup_metadata"]["guild_features"]["features"] == ["ANIMATED_ICON", "INVITE_SPLASH", "AUDIO_BITRATE_128_KBPS"]
    assert level["powerup_metadata"]["animated_image_url"] is None and level["sku"]["dependent_sku_id"] is None
    perk = next(item for item in listings if item["id"] == "1493634428604252161")
    assert perk["description"].startswith("Give your server") and perk["sku"]["slug"] == "server-theme"
    assert perk["powerup_metadata"]["static_image_url"] == "/assets/powerups/theme.svg"
    assert listings[2]["sku"]["dependent_sku_id"] == "1341586379779604622"
    checks += 1

    _, unknown_pack = call("GET", "/sticker-packs/nope", owner, expected=404)
    assert unknown_pack["code"] == 0 and unknown_pack["message"] == "Unknown sticker pack", unknown_pack
    checks += 1
    sql(datasource, f"""
        INSERT dbo.sticker_packs(id,name,description,banner_asset_id) VALUES ({PACK}, N'Wave', N'A pack', N'banner');
        INSERT dbo.stickers(id,name,description,available,tags,pack_id,type,format_type)
            VALUES ({STICKER}, N'wave', N'hi', 1, N'wave', {PACK}, 1, 1);
        UPDATE dbo.sticker_packs SET cover_sticker_id=N'{STICKER}', cover_sticker_fk_id={STICKER} WHERE id={PACK};
    """)
    _, pack = call("GET", f"/sticker-packs/{PACK}", owner)
    assert pack["name"] == "Wave" and pack["sku_id"] is None and pack["position"] == 0 and pack["hidden"] is False
    assert pack["cover_sticker_id"] == STICKER
    sticker = pack["stickers"][0]
    assert sticker["id"] == STICKER and sticker["version"] == 0 and sticker["sort_value"] is None and "user" not in sticker
    checks += 1

    _, app = call("POST", "/applications", owner, {"name": "DirApp" + uuid4().hex[:6]})
    app_id = app["id"]
    call("POST", f"/applications/{app_id}/bot", owner)
    # discoverability 1 (not discoverable) is hidden from the directory; 3 with a bot is listed.
    sql(datasource, f"UPDATE dbo.applications SET discoverability_state=1, description=N'Long text', summary=N'Short text' WHERE id={app_id};")
    _, hidden_app = call("GET", f"/application-directory-static/applications/{app_id}", other, expected=404)
    assert hidden_app["code"] == 10002, hidden_app
    checks += 1
    sql(datasource, f"UPDATE dbo.applications SET discoverability_state=3 WHERE id={app_id};")
    _, listed_app = call("GET", f"/application-directory-static/applications/{app_id}", owner)
    assert listed_app["id"] == app_id and listed_app["is_discoverable"] is True
    assert listed_app["directory_entry"]["short_description"] == "Short text"
    assert listed_app["directory_entry"]["detailed_description"] == "Long text"
    assert listed_app["directory_entry"]["type"] == 1 and listed_app["categories"] == []
    assert "bot" in listed_app and listed_app["bot"]["id"] == app_id
    checks += 1
    _, command = call("POST", f"/applications/{app_id}/commands", owner, {"name": "ping", "description": "Ping", "type": 1})
    _, with_command = call("GET", f"/application-directory-static/applications/{app_id}", owner)
    assert with_command["directory_entry"]["popular_application_command_ids"] == [command["id"]]
    assert with_command["directory_entry"]["popular_application_commands"][0]["name"] == "ping"
    checks += 1
    _, similar = call("GET", f"/application-directory-static/applications/{app_id}/similar", owner)
    assert similar["applications"] == [] and similar["num_pages"] == 0 and len(similar["load_id"]) == 36
    checks += 1
    _, found = call("GET", "/application-directory-static/search?query=" + app["name"].lower() + "&page_size=1", owner)
    assert found["result_count"] == 1 and found["num_pages"] == 1 and found["type"] == 1
    assert found["results"][0]["type"] == 1 and found["results"][0]["data"]["id"] == app_id
    assert found["counts_by_category"] == {}
    checks += 1
    too_long, error = call("GET", "/application-directory-static/search?query=" + ("q" * 101), owner, expected=400)
    assert error["code"] == 50035 and error["errors"]["query"]["_errors"][0]["code"] == "BASE_TYPE_BAD_LENGTH", error
    checks += 1
    _, repeated = call("GET", "/application-directory-static/search?query=a&query=b", owner, expected=400)
    assert repeated["errors"]["query"]["_errors"][0]["message"] == "Must have 1 or fewer values.", repeated
    checks += 1
    _, collections = call("GET", "/application-directory-static/collections", owner)
    assert collections[0]["title"] == "Apps on this instance"
    assert collections[0]["application_directory_collection_items"][0]["application"]["id"] == app_id
    checks += 1

    shelf = call("POST", "/applications", owner, {"name": "Shelf" + uuid4().hex[:6]})[1]["id"]
    sql(datasource, f"INSERT dbo.embedded_activities(application_id,on_shelf,shelf_rank,config) VALUES ({shelf},1,4,N'{{\"supported_platforms\":[\"web\"]}}');")
    _, activity = call("GET", f"/application-directory-static/applications/{shelf}", owner)
    assert activity["is_discoverable"] is False
    assert activity["embedded_activity_config"]["shelf_rank"] == 4
    assert activity["embedded_activity_config"]["supported_platforms"] == ["web"]
    checks += 1

    call("PUT", f"/applications/{app_id}/widget-config", owner, {"surfaces": SURFACES, "public": False})
    _, mine = call("GET", "/widget-configs/developer", owner)
    assert [item["id"] for item in mine["applications"]] == [app_id]
    assert mine["configs"][app_id][0]["owned"] is True and mine["configs"][app_id][0]["config_id"]
    checks += 1
    _, not_public = call("GET", "/widget-configs/featured", other)
    assert app_id not in [item["id"] for item in not_public["applications"]]
    checks += 1
    call("PUT", f"/applications/{app_id}/widget-config", owner, {"surfaces": SURFACES, "public": True})
    _, featured = call("GET", "/widget-configs/featured", other)
    assert app_id in [item["id"] for item in featured["applications"]]
    assert featured["configs"][app_id][0]["owned"] is False
    checks += 1
    _, other_dev = call("GET", "/widget-configs/developer", other)
    assert app_id not in [item["id"] for item in other_dev["applications"]]
    checks += 1

    _, providers = call("GET", "/gifs/providers", owner)
    assert providers["defaultProvider"] == "klipy" and providers["providers"] == {}
    checks += 1
    _, suggest = call("GET", "/gifs/suggest?q=cat", owner)
    assert suggest != []
    checks += 1
    _, trending = call("GET", "/gifs/trending-search", owner)
    assert trending != []
    checks += 1
    _, gif_error = call("GET", "/gifs/suggest?q=" + ("x" * 201), owner, expected=400)
    assert gif_error["errors"]["q"]["_errors"][0]["code"] == "BASE_TYPE_BAD_LENGTH", gif_error
    checks += 1
    _, gif_auth = call("GET", "/gifs/providers", expected=400)
    assert gif_auth["code"] == 40001
    checks += 1

    # STORE-S03: similar-games scores the merged detectable catalog by shared themes upstream
    # (games.ts similar()); with discordGames off the catalog is the themeless fixture plus custom
    # games, so every id here deterministically answers []. Themed scoring needs the live
    # https://discord.com/api/v10/games/detectable list behind Spacebar:externalRequests:discordGames.
    _, games = call("GET", "/content-inventory/users/@me/similar-games/900000000000000001", owner)
    assert games == {"game_id": "900000000000000001", "similar_games": []}
    checks += 1
    _, games_mobile = call("GET", "/content-inventory/users/@me/similar-games/900000000000000002", owner)
    assert games_mobile == {"game_id": "900000000000000002", "similar_games": []}
    _, games_unknown = call("GET", "/content-inventory/users/@me/similar-games/999999999999999999", owner)
    assert games_unknown == {"game_id": "999999999999999999", "similar_games": []}
    _, games_again = call("GET", "/content-inventory/users/@me/similar-games/900000000000000001", owner)
    assert games_again == games
    checks += 1
    _, games_auth = call("GET", "/content-inventory/users/@me/similar-games/1", expected=400)
    assert games_auth["code"] == 40001
    checks += 1

    _, fresh = call("GET", "/users/@me/badges/18", owner)
    assert fresh["badge_id"] == 18 and fresh["owned"] is False and fresh["current_tier"] is None
    assert fresh["next_tier"] == "one_year" and fresh["info_label"] == "Less than a month"
    assert fresh["is_earnable"] is True and fresh["hidden"] is False and len(fresh["tiers"]) == 10
    assert isinstance(fresh["progress"], list) and fresh["progress"][0]["unit"] == "days"
    checks += 1
    _, hidden_age = call("GET", f"/users/{user_id}/badges/18", other, expected=404)
    assert hidden_age["code"] == 0 and hidden_age["message"] == "Unknown badge", hidden_age
    checks += 1
    sql(datasource, f"UPDATE dbo.users SET created_at=DATEADD(year,-2,SYSUTCDATETIME()) WHERE id={user_id};")
    _, aged = call("GET", f"/users/{user_id}/badges/account_age", other)
    assert aged["badge_id"] == 18 and aged["owned"] is True and aged["current_tier"] == "two_years"
    assert aged["next_tier"] == "three_years" and aged["progress"] is None and aged["hidden"] is False
    checks += 1
    call("PATCH", "/users/@me/badges/settings", owner, {"hidden_badges": ["18"]})
    _, still = call("GET", "/users/@me/badges/18", owner)
    assert still["hidden"] is True and still["owned"] is True
    checks += 1
    _, concealed = call("GET", f"/users/{user_id}/badges/18", other, expected=404)
    assert concealed["message"] == "Unknown badge"
    checks += 1
    sql(datasource, f"""
        INSERT dbo.badges(id,description,icon) VALUES (N'custom-one', N'Custom One', N'iconhash');
        UPDATE dbo.users SET badge_ids=N'[\"custom-one\"]' WHERE id={user_id};
    """)
    _, custom = call("GET", f"/users/{user_id}/badges/custom-one", other)
    assert custom["badge_id"] == "custom-one" and custom["owned"] is True and custom["is_earnable"] is False
    assert custom["name"] == "Custom One" and custom["simple_icon_raster_url"].endswith("/badge-icons/iconhash.png")
    # The icon URL resolves to bundled static art when the instance ships assets/badge-icons/<icon>.png.
    with urlopen(custom["simple_icon_raster_url"], timeout=20) as response:
        assert response.status == 200 and response.headers.get("Content-Type", "").startswith("image/png") and response.read() == BADGE_PNG
    checks += 1
    _, missing_badge = call("GET", f"/users/{user_id}/badges/missing", owner, expected=404)
    assert missing_badge["code"] == 0
    checks += 1
    _, missing_user = call("GET", "/users/1/badges/18", owner, expected=404)
    assert missing_user["code"] == 10013 and missing_user["message"] == "Unknown user", missing_user
    checks += 1

    _, page = call("GET", "/oembed?url=https://example.com/invite/abc", expected=404)
    assert page["message"] == "Unknown URL" and "code" not in page
    checks += 1
    _, guild = call("POST", "/guilds", owner, {"name": "Shop"}, expected=201)
    channel = next(item["id"] for item in call("GET", f"/guilds/{guild['id']}/channels", owner)[1] if item["type"] == 0)
    invite = call("POST", f"/channels/{channel}/invites", owner, {}, expected=201)[1]
    headers, embed = call("GET", "/oembed?url=" + origin + "/invite/" + invite["code"])
    assert headers.get("Cache-Control") == "public, max-age=300"
    assert embed["version"] == "1.0" and embed["type"] == "link" and embed["title"].startswith("Join the Shop")
    assert embed["provider_url"] == origin + "/" and embed["thumbnail_width"] == embed["thumbnail_height"]
    checks += 1

    # Admin store and sticker writes (discord-oss 5ca66ac3). Games POST/PATCH already live on /admin/games.
    sql(datasource, f"UPDATE dbo.users SET rights = 1 WHERE id = {user_id};")
    plain = other
    png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="
    _, denied = call("POST", "/admin/store/packs", plain, {"name": "Nope"}, expected=403)
    assert denied["code"] == 50013, denied
    checks += 1
    _, missing_name = call("POST", "/admin/store/packs", owner, {}, expected=400)
    assert missing_name["code"] == 50035 and missing_name["errors"]["name"]["_errors"][0]["code"] == "required", missing_name
    checks += 1
    _, blank_pack = call("POST", "/admin/store/packs", owner, {"name": "   "}, expected=400)
    assert blank_pack["code"] == 400 and blank_pack["message"] == "A pack needs a name", blank_pack
    checks += 1
    _, long_pack = call("POST", "/admin/store/packs", owner, {"name": "n" * 101}, expected=400)
    assert long_pack["errors"]["name"]["_errors"][0]["code"] == "BASE_TYPE_MAX_LENGTH", long_pack
    checks += 1
    _, created = call("POST", "/admin/store/packs", owner, {"name": "  Aurora  ", "summary": "Night", "position": 3}, expected=201)
    assert created["name"] == "Aurora" and created["summary"] == "Night" and created["position"] == 3, created
    assert created["banner"] is None and created["logo"] is None and created["items"] == []
    pack_id = created["id"]
    checks += 1
    _, listing = call("GET", "/admin/store", owner)
    found = next(row for row in listing["packs"] if row["id"] == pack_id)
    assert found["summary"] == "Night" and "crimson" in listing["palettes"], found
    checks += 1
    _, patched = call("PATCH", f"/admin/store/packs/{pack_id}", owner, {"summary": "Day", "position": 1})
    assert patched["name"] == "Aurora" and patched["summary"] == "Day" and patched["position"] == 1, patched
    checks += 1
    _, bare_item = call("POST", f"/admin/store/packs/{pack_id}/items", owner, {"type": 2, "name": "Plate"}, expected=400)
    assert bare_item["message"] == "This item is missing its main art, see the art field for what each type needs", bare_item
    checks += 1
    _, bad_type = call("POST", f"/admin/store/packs/{pack_id}/items", owner, {"type": 9, "name": "Plate"}, expected=400)
    assert bad_type["code"] == 50035 and bad_type["errors"]["type"]["_errors"][0]["code"] == "enum", bad_type
    checks += 1
    _, bad_palette = call("POST", f"/admin/store/packs/{pack_id}/items", owner, {
        "type": 2, "name": "Plate", "palette": "nope", "art": {"static": png},
    }, expected=400)
    assert bad_palette["message"].startswith("palette must be one of "), bad_palette
    checks += 1
    _, item = call("POST", f"/admin/store/packs/{pack_id}/items", owner, {
        "type": 2, "name": "  Nameplate  ", "summary": "Glow", "label": "A plate", "palette": "violet", "position": 2,
        "art": {"static": png},
    }, expected=201)
    assert item["name"] == "Nameplate" and item["type"] == 2 and item["complete"] is True and item["palette"] == "violet", item
    assert item["pack_id"] == pack_id and item["art"]["static"].startswith(f"/media/v1/collectibles-shop/{item['id']}/static?v=")
    item_id = item["id"]
    checks += 1
    _, other_pack = call("POST", "/admin/store/packs", owner, {"name": "Second"}, expected=201)
    _, updated = call("PATCH", f"/admin/store/items/{item_id}", owner, {"summary": "Brighter", "pack_id": other_pack["id"], "position": 0})
    assert updated["summary"] == "Brighter" and updated["pack_id"] == other_pack["id"] and updated["complete"] is True, updated
    checks += 1
    _, reread = call("GET", "/admin/store", owner)
    second = next(row for row in reread["packs"] if row["id"] == other_pack["id"])
    assert second["items"][0]["id"] == item_id and second["items"][0]["summary"] == "Brighter", second
    checks += 1
    _, catalog = call("GET", "/admin/store/catalog", owner)
    listed = next(row for row in catalog["items"] if row["sku_id"] == item_id)
    assert listed == {"sku_id": item_id, "name": "Nameplate", "type": 2, "asset": f"nameplates/custom/{item_id}/", "pack": "Second"}, listed
    checks += 1
    _, unknown_builtin = call("PATCH", "/admin/store/builtin/1", owner, {"hidden": True}, expected=404)
    assert unknown_builtin["message"] == "Unknown pack", unknown_builtin
    checks += 1
    # STORE-S01: builtin packs are the mirrored categories; exercise hide/override on the first one.
    BUILTIN = mirrored[0]["sku_id"]
    BUILTIN_NAME = mirrored[0]["name"]
    _, builtin = call("PATCH", f"/admin/store/builtin/{BUILTIN}", owner, {"hidden": True, "name": "Local Pack"})
    assert builtin["sku_id"] == BUILTIN and builtin["hidden"] is True and builtin["name"] == "Local Pack" and builtin["customized"] is True, builtin
    checks += 1
    _, with_builtin = call("GET", "/admin/store", owner)
    builtin_rows = with_builtin["builtin"]
    assert len(builtin_rows) == len(mirrored), len(builtin_rows)
    builtin_row = next(row for row in builtin_rows if row["sku_id"] == BUILTIN)
    assert builtin_row["hidden"] is True and builtin_row["name"] == "Local Pack" and builtin_row["customized"] is True and builtin_row["items"] > 0, builtin_row
    checks += 1
    # A hidden builtin pack leaves the public shop. Custom packs stay in front of it.
    _, hidden_public = call("GET", "/collectibles-categories/v2", owner)
    hidden_ids = [row["sku_id"] for row in hidden_public["categories"]]
    assert BUILTIN not in hidden_ids and hidden_ids[0] == other_pack["id"] and pack_id in hidden_ids, hidden_ids[:3]
    assert len(hidden_ids) == len(mirrored) + 1, len(hidden_ids)  # both custom packs, one hidden builtin
    checks += 1
    _, restored = call("PATCH", f"/admin/store/builtin/{BUILTIN}", owner, {"reset": True, "hidden": False})
    assert restored["name"] == BUILTIN_NAME and restored["hidden"] is False and restored["customized"] is False, restored
    checks += 1
    _, still_public = call("GET", "/collectibles-categories/v2", owner)
    public_ids = [row["sku_id"] for row in still_public["categories"]]
    assert public_ids[:2] == [other_pack["id"], pack_id] and len(public_ids) == len(mirrored) + 2, public_ids[:3]
    custom = still_public["categories"][0]
    assert custom["name"] == "Second" and custom["products"][0]["sku_id"] == item_id, custom
    assert custom["products"][0]["name"] == "Nameplate" and custom["products"][0]["type"] == 2 and custom["products"][0]["hide_badge"] is True
    assert custom["products"][0]["prices"]["0"]["country_prices"]["prices"][0] == {"amount": 0, "currency": "usd", "exponent": 2}
    assert still_public["categories"][1]["products"] == [] and still_public["categories"][-1]["name"] == mirrored[-1]["name"]
    checks += 1
    _, custom_v1 = call("GET", "/collectibles-categories", owner)
    assert custom_v1 == still_public["categories"], custom_v1
    _, custom_shop = call("GET", "/collectibles-shop", owner)
    hero = custom_shop["shop_blocks"][0]
    assert hero["type"] == 0 and hero["category_sku_id"] == other_pack["id"] and hero["ranked_sku_ids"] == [item_id], hero
    assert hero["title"] == "Second" and hero["category_store_listing_id"] == other_pack["id"], hero
    assert custom_shop["shop_blocks"][-1]["type"] == 2 and item_id in custom_shop["shop_blocks"][-1]["ranked_sku_ids"] and len(custom_shop["shop_blocks"][-1]["ranked_sku_ids"]) > 1000, custom_shop["shop_blocks"][-1]["ranked_sku_ids"][:3]
    shop_ids = [category["sku_id"] for category in custom_shop["categories"]]
    assert shop_ids[0] == other_pack["id"] and ORBS not in shop_ids and BUILTIN in shop_ids and len(shop_ids) == len(mirrored) + 1, shop_ids[:3]
    checks += 1
    _, custom_product = call("GET", f"/collectibles-products/{item_id}", owner)
    assert custom_product["category_sku_id"] == other_pack["id"] and custom_product["items"][0]["asset"] == f"nameplates/custom/{item_id}/", custom_product
    checks += 1
    # The storefront nests a custom pack's products and SKUs: tenant metadata carries the whole
    # category, the SKU's item, and the upstream normalized slug.
    _, custom_front = call("GET", f"/storefront/collections?collection_ids={other_pack['id']}", owner)
    custom_collection = custom_front["collections"][0]
    custom_meta = custom_collection["tenant_metadata"]["collectibles"]
    assert custom_collection["is_orbs_exclusive"] is False and custom_meta["hero_ranking"] == [item_id], custom_collection
    assert custom_meta["styles"]["background_colors"] == [5793266, 2303786], custom_meta
    custom_sku = custom_collection["products"][0]["skus"][0]
    sku_meta = custom_sku["tenant_metadata"]["collectibles"]
    assert custom_sku["slug"] == "nameplate" and custom_sku["type"] == 2 and custom_sku["product_line"] == 7, custom_sku
    assert sku_meta["item"]["type"] == 2 and sku_meta["option_selector_display_value"] is None, sku_meta
    assert sku_meta["is_first_party"] is True and sku_meta["source_type"] == 1, sku_meta
    assert custom_collection["products"][0]["tenant_metadata"]["collectibles"]["hide_badge"] is True
    checks += 1
    # A builtin override fans its name, position and uploaded art into the public catalogue.
    _, styled = call("PATCH", f"/admin/store/builtin/{BUILTIN}", owner, {
        "name": "Styled Pack", "summary": "Styled", "position": 7, "banner_data": png, "logo_data": png,
    })
    assert styled["customized"] is True and styled["position"] == 7, styled
    _, styled_public = call("GET", "/collectibles-categories/v2", owner)
    styled_pack = next(row for row in styled_public["categories"] if row["sku_id"] == BUILTIN)
    assert styled_pack["name"] == "Styled Pack" and styled_pack["hero_block_title"] == "Styled Pack"
    assert styled_pack["summary"] == "Styled"
    assert styled_pack["position"] == 7 and styled_pack["customized"] is True
    assert styled_pack["hero_banner_url"] == styled_pack["catalog_banner_url"] == styled_pack["featured_block_url"] == styled["banner"]
    assert styled_pack["hero_logo_url"] == styled_pack["logo_url"] == styled["logo"]
    _, styled_front = call("GET", f"/storefront/collections?collection_ids={BUILTIN}", owner)
    assert styled_front["collections"][0]["name"] == "Styled Pack"
    call("PATCH", f"/admin/store/builtin/{BUILTIN}", owner, {"reset": True, "hidden": False})
    checks += 1
    # shop/search.ts over the full catalog plus custom packs: only searchable item types, filters,
    # ordering and paging. The custom item's patched summary ("Brighter") occurs in no mirrored text.
    _, searched = call("GET", "/shop/search?item_types=NAMEPLATE&search=brighter&sort_type=alphabetical&sort_direction=asc", owner)
    assert searched["skus"] == [item_id] and searched["pagination"] == {"offset": 0, "limit": 50, "total": 1, "has_more": False}, searched
    checks += 1
    _, excluded_type = call("GET", "/shop/search?item_types=AVATAR_DECORATION&search=brighter", owner)
    assert excluded_type["skus"] == [] and excluded_type["pagination"]["total"] == 0, excluded_type
    checks += 1
    _, paged = call("GET", "/shop/search?offset=1&limit=1", owner)
    assert paged["skus"] and paged["pagination"] == {"offset": 1, "limit": 1, "total": len(_searchable_skus(mirrored)) + 1, "has_more": True}, paged
    checks += 1
    _, missing_term = call("GET", "/shop/search?search=not-a-real-name", owner)
    assert missing_term["skus"] == [] and missing_term["pagination"]["total"] == 0, missing_term
    checks += 1
    sql(datasource, f"""
        UPDATE dbo.users SET
            avatar_decoration_data = N'{{"sku_id":"{item_id}"}}',
            collectibles = N'{{"nameplate":{{"sku_id":"{item_id}"}}}}',
            profile_collectibles = N'[{{"sku_id":"{item_id}","asset":"gone"}},{{"sku_id":"999","asset":"kept"}}]'
        WHERE id = {user_id};
        UPDATE dbo.members SET profile_collectibles = N'[{{"sku_id":"{item_id}"}}]' WHERE id = {user_id};
    """)
    call("DELETE", f"/admin/store/items/{item_id}", owner, expected=204)
    kept = sql(datasource, f"SELECT profile_collectibles FROM dbo.users WHERE id = {user_id};")
    assert "999" in kept and item_id not in kept, kept
    assert sql(datasource, f"SELECT ISNULL(avatar_decoration_data, N'cleared') FROM dbo.users WHERE id = {user_id};") == "cleared"
    assert item_id not in sql(datasource, f"SELECT ISNULL(collectibles, N'') FROM dbo.users WHERE id = {user_id};")
    assert sql(datasource, f"SELECT profile_collectibles FROM dbo.members WHERE id = {user_id};") == "[]"
    checks += 1
    _, gone_item = call("DELETE", f"/admin/store/items/{item_id}", owner, expected=404)
    assert gone_item["message"] == "Unknown store item", gone_item
    call("DELETE", f"/admin/store/packs/{pack_id}", owner, expected=204)
    _, gone_pack = call("DELETE", f"/admin/store/packs/{pack_id}", owner, expected=404)
    assert gone_pack["message"] == "Unknown store pack", gone_pack
    call("DELETE", f"/admin/store/packs/{other_pack['id']}", owner, expected=204)
    checks += 1

    _, sticker_denied = call("POST", "/admin/sticker-packs", plain, {"name": "Nope"}, expected=403)
    assert sticker_denied["code"] == 50013, sticker_denied
    checks += 1
    _, blank_stickers = call("POST", "/admin/sticker-packs", owner, {"name": " "}, expected=400)
    assert blank_stickers["message"] == "A pack needs a name", blank_stickers
    checks += 1
    _, sticker_pack = call("POST", "/admin/sticker-packs", owner, {"name": "  Waves  ", "description": "Hi", "position": 4, "hidden": True}, expected=201)
    assert sticker_pack["name"] == "Waves" and sticker_pack["description"] == "Hi" and sticker_pack["position"] == 4, sticker_pack
    assert sticker_pack["hidden"] is True and sticker_pack["stickers"] == [] and sticker_pack["cover_sticker_id"] is None
    sticker_pack_id = sticker_pack["id"]
    checks += 1
    _, bad_file = call("POST", f"/admin/sticker-packs/{sticker_pack_id}/stickers", owner, {"name": "wave", "file_data": "nope"}, expected=400)
    assert bad_file["message"] == "file_data must be a base64 data: URI", bad_file
    checks += 1
    _, short_name = call("POST", f"/admin/sticker-packs/{sticker_pack_id}/stickers", owner, {"name": "  x", "file_data": png}, expected=400)
    assert short_name["message"] == "A sticker name needs at least 2 characters", short_name
    checks += 1
    _, sticker = call("POST", f"/admin/sticker-packs/{sticker_pack_id}/stickers", owner, {
        "name": "wave", "description": "hello", "tags": "ocean", "file_data": png,
    }, expected=201)
    assert sticker["name"] == "wave" and sticker["format_type"] == 1 and sticker["uploaded"] is True and sticker["sort_value"] == 0, sticker
    assert sticker["pack_id"] == sticker_pack_id and sticker["url"].endswith(f"/stickers/{sticker['id']}?v=0")
    sticker_id = sticker["id"]
    checks += 1
    _, bad_cover = call("PATCH", f"/admin/sticker-packs/{sticker_pack_id}", owner, {"cover_sticker_id": "1"}, expected=400)
    assert bad_cover["message"] == "The cover has to be a sticker in this pack", bad_cover
    checks += 1
    _, covered = call("PATCH", f"/admin/sticker-packs/{sticker_pack_id}", owner, {
        "hidden": False, "position": 2, "cover_sticker_id": sticker_id, "description": "",
    })
    assert covered["hidden"] is False and covered["position"] == 2 and covered["cover_sticker_id"] == sticker_id, covered
    assert covered["description"] == "" and covered["stickers"][0]["id"] == sticker_id
    checks += 1
    _, edited = call("PATCH", f"/admin/sticker-packs/{sticker_pack_id}/stickers/{sticker_id}", owner, {"tags": "sea", "description": "yo"})
    assert edited["tags"] == "sea" and edited["description"] == "yo" and edited["name"] == "wave", edited
    checks += 1
    _, admin_packs = call("GET", "/admin/sticker-packs", owner)
    admin_pack = next(row for row in admin_packs["packs"] if row["id"] == sticker_pack_id)
    assert admin_pack["position"] == 2 and admin_pack["hidden"] is False and admin_pack["stickers"][0]["tags"] == "sea", admin_pack
    assert admin_pack["stickers"][0]["uploaded"] is True
    checks += 1
    _, public_pack = call("GET", f"/sticker-packs/{sticker_pack_id}", owner)
    assert public_pack["position"] == 2 and public_pack["hidden"] is False and public_pack["sku_id"] is None, public_pack
    assert public_pack["stickers"][0]["id"] == sticker_id and public_pack["stickers"][0]["version"] == 0
    assert "pack_upload" not in public_pack["stickers"][0]
    checks += 1
    _, later = call("POST", "/admin/sticker-packs", owner, {"name": "Later", "position": 9}, expected=201)
    _, later_sticker = call("POST", f"/admin/sticker-packs/{later['id']}/stickers", owner, {"name": "later", "file_data": png}, expected=201)
    _, hidden_pack = call("POST", "/admin/sticker-packs", owner, {"name": "Secret", "position": 0, "hidden": True}, expected=201)
    call("POST", f"/admin/sticker-packs/{hidden_pack['id']}/stickers", owner, {"name": "secret", "file_data": png}, expected=201)
    _, picker = call("GET", "/sticker-packs", owner)
    picker_ids = [row["id"] for row in picker["sticker_packs"]]
    assert picker_ids.index(sticker_pack_id) < picker_ids.index(later["id"]), picker_ids
    assert hidden_pack["id"] not in picker_ids and all(row["hidden"] is False for row in picker["sticker_packs"])
    listed = next(row for row in picker["sticker_packs"] if row["id"] == sticker_pack_id)
    assert listed["position"] == 2 and listed["stickers"][0]["id"] == sticker_id and listed["stickers"][0]["sort_value"] == 0
    checks += 1
    call("DELETE", f"/admin/sticker-packs/{later['id']}/stickers/{later_sticker['id']}", owner, expected=204)
    call("DELETE", f"/admin/sticker-packs/{later['id']}", owner, expected=204)
    call("DELETE", f"/admin/sticker-packs/{hidden_pack['id']}", owner, expected=204)
    call("DELETE", f"/admin/sticker-packs/{sticker_pack_id}/stickers/{sticker_id}", owner, expected=204)
    call("DELETE", f"/admin/sticker-packs/{sticker_pack_id}", owner, expected=204)
    checks += 1

    # Teams are owner-listed (teams.ts); an invited developer keeps access to the native
    # per-team route but does not appear in GET /teams.
    sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={user_id};")
    _, other_who = call("GET", "/users/@me", other)
    other_id = other_who["id"]
    call("POST", "/teams", other, {"name": "No MFA"}, expected=400)
    call("POST", "/teams", owner, {"name": ""}, expected=400)
    call("POST", "/teams", owner, {"name": "n" * 101}, expected=400)
    _, team = call("POST", "/teams", owner, {"name": "Shop Team"})
    assert set(team) == {"id", "name", "owner_user_id"} and team["owner_user_id"] == user_id, team
    _, owner_teams = call("GET", "/teams", owner)
    assert [row["id"] for row in owner_teams] == [team["id"]], owner_teams
    assert owner_teams[0]["members"][0]["user_id"] == user_id and owner_teams[0]["members"][0]["role"] == "admin"
    _, other_teams = call("GET", "/teams", other)
    assert other_teams == [], other_teams
    _, invited = call("POST", f"/teams/{team['id']}/members", owner, {"user_id": other_id})
    assert invited["membership_state"] == 1 and invited["role"] == "developer", invited
    _, other_teams_after_invite = call("GET", "/teams", other)
    assert other_teams_after_invite == [], other_teams_after_invite
    call("GET", f"/teams/{team['id']}", other, expected=404)
    _, accepted = call("PATCH", f"/teams/{team['id']}/members/{other_id}", other, {"membership_state": 2})
    assert accepted["membership_state"] == 2, accepted
    _, visible = call("GET", f"/teams/{team['id']}", other)
    assert visible["id"] == team["id"] and visible["owner_user_id"] == user_id, visible
    _, members = call("GET", f"/teams/{team['id']}/members", other)
    assert [row["user_id"] for row in members] == [user_id, other_id], members
    call("DELETE", f"/teams/{team['id']}", owner, expected=204)
    checks += 1

    print(f"PASS: {checks} store, directory, gif and badge checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-store-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        try:
            # Python's temp directory only carries OWNER RIGHTS. LocalDB's token does not match
            # that ACE, so the database files are denied until the interactive user is granted.
            account = os.environ.get("USERDOMAIN", "") + "\\" + os.environ.get("USERNAME", "")
            run("icacls", directory, "/grant", account + ":(OI)(CI)F")
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            badge_assets = Path(directory) / "assets" / "badge-icons"
            badge_assets.mkdir(parents=True, exist_ok=True)
            (badge_assets / "iconhash.png").write_bytes(BADGE_PNG)
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "Spacebar__InstanceName": "Contract",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__guild__autoJoin__enabled": "false",
                "Spacebar__externalRequests__discordGames": "false",
                "Spacebar__externalRequests__discordStickerPacks": "false",
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with tempfile.TemporaryFile() as log:
                process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory, stdout=log, stderr=subprocess.STDOUT)
                try:
                    deadline = time.monotonic() + 180
                    ready = False
                    while process.poll() is None and time.monotonic() < deadline:
                        try:
                            with urlopen(origin + "/readyz", timeout=2) as response:
                                if response.status == 200:
                                    ready = True
                                    break
                        except (URLError, TimeoutError, OSError):
                            pass
                        time.sleep(0.15)
                    if not ready:
                        log.seek(0)
                        raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
                    try:
                        run_contract(origin, datasource)
                    except AssertionError:
                        log.seek(0)
                        print(log.read().decode(errors="replace")[-4000:])
                        raise
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try:
                            process.wait(timeout=8)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    main(parser.parse_args().dll.absolute())
