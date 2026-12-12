"""Billing, store, quests, entitlements and storefront contract.

Boots a disposable SpacebarCheck<random> LocalDB instance through disposable_host, registers a
user, seeds one local SKU and exercises every route in the billing batch. Every route must:

  * reject an unauthenticated request with 400/401,
  * answer an authenticated request (never 404), and
  * return the shape its specific handler promises.

Provider-backed routes (Apple, past-due payment, popup bridge, payment email) return local
fixtures only. They are listed in UNVERIFIED because no provider is contacted.

Usage (from the repo root, after a build):
  python Test/Spacebar.Server/contracts/missing_billing_contract.py \
      --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
"""
import argparse
import json
import subprocess
import sys
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

sys.path.insert(0, str(Path(__file__).absolute().parent))
from disposable_host import disposable_host

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"
SKU = "910000000000000001"
PACK = "910000000000000000"

BATCH = (
    "/api/billing/apple/acom-subscriptions/migrate",
    "/api/billing/apple/apply-receipt",
    "/api/billing/apple/jwt-token",
    "/api/billing/apple/subscriptions/:id",
    "/api/billing/gift-card/redeem",
    "/api/billing/gift-card/view",
    "/api/billing/orders",
    "/api/billing/orders/:id",
    "/api/billing/orders/:id/cancel-signing",
    "/api/billing/orders/:id/discard",
    "/api/billing/orders/:id/entitlements",
    "/api/billing/orders/:id/line-items/:id",
    "/api/billing/orders/:id/sign",
    "/api/billing/past-due-payment/invoice",
    "/api/billing/past-due-payment/pay",
    "/api/billing/past-due-payment/payment-intent",
    "/api/billing/past-due-payment/payment-source",
    "/api/billing/past-due-payment/setup-intent",
    "/api/billing/past-due-payment/validate-billing-address",
    "/api/billing/popup-bridge/:id",
    "/api/billing/popup-bridge/:id/callback",
    "/api/billing/popup-bridge/:id/callback/:id/:id",
    "/api/billing/store-country",
    "/api/billing/verify-purchase-request",
    "/api/entitlements/gift-codes/:id",
    "/api/entitlements/gift-codes/:id/redeem",
    "/api/entitlements/partner-promotions/:id",
    "/api/outbound-promotions/:id/claim",
    "/api/quests/:id/claim-reward",
    "/api/quests/:id/console/start",
    "/api/quests/:id/console/stop",
    "/api/quests/:id/dismissible-content/:id/dismiss",
    "/api/quests/:id/enroll",
    "/api/quests/:id/heartbeat",
    "/api/quests/:id/preview",
    "/api/quests/:id/preview/complete",
    "/api/quests/:id/preview/dismissibility",
    "/api/quests/:id/preview/status",
    "/api/quests/:id/reward-code",
    "/api/quests/:id/video-progress",
    "/api/quests/appstore-metadata",
    "/api/quests/creatives/:id/claim-reward",
    "/api/quests/creatives/:id/dismiss",
    "/api/quests/earned-decision?quest_ids=:id&content=:id&client_heartbeat_session_id=:id",
    "/api/quests/preview",
    "/api/quests/reset-recent-quest-completions",
    "/api/store/applications/:id/assets/:id.:id",
    "/api/store/directory-layouts/:id",
    "/api/store/directory/:id",
    "/api/store/email/resend-payment-verification",
    "/api/store/eulas/:id",
    "/api/store/listings/:id",
    "/api/store/price-tiers",
    "/api/store/published-listings/skus/:id/guild/join",
    "/api/store/skus/:id",
    "/api/store/skus/:id/listings",
    "/api/store/skus/:id/public",
    "/api/store/skus/:id/purchase",
    "/api/storefront/pricing",
    "/api/storefront/products",
    "/api/storefront/products/sku/:id",
    "/api/storefront/promotions/:id/claim",
    "/api/subscription-plans/:id/guild-role-subscription-group-listing",
    "/api/subscription-plans/:id/subscription-group-listing",
    "/api/user-offers",
    "/api/user-offers/:id/:id",
    "/api/user-offers/create/:id/:id",
    "/api/user-offers/reverse-trial",
)

# Routes whose real implementation needs Apple/Google/Stripe/PayPal (or an email gateway).
UNVERIFIED = {
    "/api/billing/apple/acom-subscriptions/migrate",
    "/api/billing/apple/apply-receipt",
    "/api/billing/apple/jwt-token",
    "/api/billing/apple/subscriptions/:id",
    "/api/billing/past-due-payment/invoice",
    "/api/billing/past-due-payment/pay",
    "/api/billing/past-due-payment/payment-intent",
    "/api/billing/past-due-payment/payment-source",
    "/api/billing/past-due-payment/setup-intent",
    "/api/billing/past-due-payment/validate-billing-address",
    "/api/billing/popup-bridge/:id",
    "/api/billing/popup-bridge/:id/callback",
    "/api/billing/popup-bridge/:id/callback/:id/:id",
    "/api/store/email/resend-payment-verification",
}


def sql(datasource, query):
    # Feed the batch through stdin: Windows command-line quoting mangles JSON double quotes in -Q.
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-y", "8000"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr + "\n" + query)
    return result.stdout.strip()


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
        parsed = json.loads(raw) if raw and "application/json" in kind else raw
        return response.status, dict(response.headers), parsed


def run_contract(origin, datasource):
    checks = 0
    seen = set()

    def register(label):
        name = "Billing" + label + uuid4().hex[:8]
        status, _, result = http(origin, "POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True,
        })
        assert status == 200, (status, result)
        return result["token"]

    owner = register("Own")
    status, _, who = http(origin, "GET", "/users/@me", owner)
    assert status == 200, (status, who)
    user_id = who["id"]

    sql(datasource, f"""
        INSERT dbo.store_packs(id,name,summary,position) VALUES ({PACK},N'Contract Pack',N'',0);
        INSERT dbo.store_items(id,pack_id,type,name,summary,label,data,position)
            VALUES ({SKU},{PACK},0,N'Contract SKU',N'Contract summary',N'Contract label',N'{{}}',0);
        INSERT dbo.store_skus(id,application_id,type,product_line,name,slug,premium,exclusive,flags,access_type)
            VALUES (N'{SKU}',1,0,0,N'Contract SKU',N'contract-sku',0,0,0,1);
    """)

    def probe(method, path, route, body=None, check=None, statuses=(200, 201, 204)):
        nonlocal checks
        assert route in BATCH, route
        assert route not in seen, ("duplicate probe", route)
        status, _, _ = http(origin, method, path, None, body)
        assert status in (400, 401), ("unauthenticated", method, path, status)
        checks += 1
        status, _, result = http(origin, method, path, owner, body)
        assert status != 404, ("authenticated 404", method, path, status, result)
        assert status in statuses, (method, path, status, result)
        checks += 1
        if check is not None:
            assert check(result), (method, path, result)
            checks += 1
        seen.add(route)
        return result

    # ---- Apple (provider-backed fixtures) ----------------------------------------------------
    probe("POST", "/billing/apple/acom-subscriptions/migrate", BATCH[0], {},
          lambda b: b["migrated"] is False and b["subscriptions"] == [])
    probe("POST", "/billing/apple/apply-receipt", BATCH[1], {"receipt_data": "contract"},
          lambda b: b["status"] == 0 and b["entitlements"] == [])
    probe("POST", "/billing/apple/jwt-token", BATCH[2], None, lambda b: b["token"] == "" and b["expires_at"] is None)
    probe("GET", "/billing/apple/subscriptions/123", BATCH[3], None, lambda b: b["id"] == "123" and b["subscription"] is None)

    # ---- gift cards --------------------------------------------------------------------------
    probe("GET", "/billing/gift-card/view?code=ZIRCORD-GIFT-10", BATCH[5],
          None, lambda b: b["code"] == "ZIRCORD-GIFT-10" and b["redeemed"] is False and b["amount"] == 1000)
    gift = probe("POST", "/billing/gift-card/redeem", BATCH[4], {"code": "ZIRCORD-GIFT-10"},
                 lambda b: b["redeemed"] is True and b["entitlement"]["sku_id"] == "gift-card:ZIRCORD-GIFT-10")
    gift_entitlement = gift["entitlement"]["id"]
    status, _, again = http(origin, "POST", "/billing/gift-card/redeem", owner, {"code": "ZIRCORD-GIFT-10"})
    assert status == 400 and again["code"] == 10038, (status, again)
    checks += 1

    # ---- orders ------------------------------------------------------------------------------
    order = probe("POST", "/billing/orders", BATCH[6], {"sku_id": SKU, "amount": 500, "currency": "usd"},
                  lambda b: b["status"] == "open" and b["amount"] == 500 and len(b["line_items"]) == 1)
    order_id = order["id"]
    item_id = order["line_items"][0]["id"]
    probe("GET", f"/billing/orders/{order_id}", BATCH[7], None, lambda b: b["id"] == order_id)
    probe("GET", f"/billing/orders/{order_id}/line-items/{item_id}", BATCH[11],
          None, lambda b: b["id"] == item_id and b["sku_id"] == SKU)
    signed = probe("POST", f"/billing/orders/{order_id}/sign", BATCH[12],
                   None, lambda b: b["signature"] and len(b["entitlement_ids"]) == 1)
    probe("GET", f"/billing/orders/{order_id}/entitlements", BATCH[10],
          None, lambda b: len(b) == 1 and b[0]["id"] == signed["entitlement_ids"][0])
    probe("POST", f"/billing/orders/{order_id}/cancel-signing", BATCH[8],
          None, lambda b: b["signature"] is None and b["status"] == "open" and b["entitlement_ids"] == [])
    probe("POST", f"/billing/orders/{order_id}/discard", BATCH[9], None, lambda b: b["status"] == "discarded")
    status, _, listed = http(origin, "GET", "/billing/orders", owner)
    assert status == 200 and any(row["id"] == order_id for row in listed["orders"]), listed
    checks += 1

    # ---- past due payment (provider-backed fixtures) ----------------------------------------
    probe("GET", "/billing/past-due-payment/invoice", BATCH[13], None, lambda b: b["invoice"] is None and b["amount_due"] == 0)
    probe("POST", "/billing/past-due-payment/pay", BATCH[14], {"payment_source_id": "ps-1"},
          lambda b: b["paid"] is False and b["status"] == "requires_payment_method")
    probe("POST", "/billing/past-due-payment/payment-intent", BATCH[15], {},
          lambda b: b["client_secret"] is None and b["status"] == "requires_payment_method")
    probe("GET", "/billing/past-due-payment/payment-source", BATCH[16], None, lambda b: b["payment_sources"] == [])
    probe("POST", "/billing/past-due-payment/setup-intent", BATCH[17], {}, lambda b: b["client_secret"] is None)
    probe("POST", "/billing/past-due-payment/validate-billing-address", BATCH[18],
          {"line1": "1 Main", "city": "Springfield", "postal_code": "12345", "country": "US"},
          lambda b: b["valid"] is True and b["normalized_address"]["country"] == "US")

    # ---- popup bridge ------------------------------------------------------------------------
    probe("POST", "/billing/popup-bridge/123", BATCH[19], None, lambda b: b["id"] == "123" and b["state"] == "complete")
    probe("POST", "/billing/popup-bridge/123/callback", BATCH[20], {}, lambda b: b["ok"] is True)
    probe("GET", "/billing/popup-bridge/123/callback/456/789", BATCH[21], {},
          lambda b: b["ok"] is True and b["callback_id"] == "456" and b["result"] == "789")

    # ---- country and purchase verification ---------------------------------------------------
    probe("GET", "/billing/store-country", BATCH[22], None, lambda b: b["country_code"] == "US")
    probe("POST", "/billing/verify-purchase-request", BATCH[23], {"sku_id": SKU},
          lambda b: b["verified"] is True and b["sku_id"] == SKU and b["purchase_request_id"])

    # ---- entitlement gift codes and promotions ----------------------------------------------
    probe("GET", f"/entitlements/gift-codes/{gift_entitlement}", BATCH[24],
          None, lambda b: b["id"] == gift_entitlement and b["type"] == 6)
    probe("POST", f"/entitlements/gift-codes/{gift_entitlement}/redeem", BATCH[25],
          None, lambda b: b["id"] == gift_entitlement and b["consumed"] is True and b["redeemed"] is True)
    probe("POST", "/entitlements/partner-promotions/123", BATCH[26], None, lambda b: b["id"] == "123" and b["sku_ids"] == [])
    probe("POST", "/outbound-promotions/123/claim", BATCH[27], None, lambda b: b["claimed"] is True)

    # ---- quests ------------------------------------------------------------------------------
    quest = "930000000000000001"
    probe("POST", f"/quests/{quest}/claim-reward", BATCH[28], None, lambda b: b["claimed"] is True and b["reward_code"])
    probe("POST", f"/quests/{quest}/console/start", BATCH[29], None, lambda b: b["active"] is True and b["session_id"])
    probe("POST", f"/quests/{quest}/console/stop", BATCH[30], None, lambda b: b["active"] is False)
    probe("POST", f"/quests/{quest}/dismissible-content/77/dismiss", BATCH[31],
          None, lambda b: b["content_id"] == "77" and b["dismissed"] is True)
    probe("POST", f"/quests/{quest}/enroll", BATCH[32], None, lambda b: b["enrolled"] is True and b["enrolled_at"])
    probe("POST", f"/quests/{quest}/heartbeat", BATCH[33], {"session_id": "hb-1"},
          lambda b: b["heartbeat_count"] == 1 and b["active"] is True)
    probe("GET", f"/quests/{quest}/preview", BATCH[34], None, lambda b: b["id"] == quest and b["preview"] is True)
    probe("POST", f"/quests/{quest}/preview/complete", BATCH[35], None, lambda b: b["completed"] is True)
    probe("DELETE", f"/quests/{quest}/preview/dismissibility", BATCH[36], None, lambda b: b["dismissible"] is True)
    probe("DELETE", f"/quests/{quest}/preview/status", BATCH[37],
          None, lambda b: b["status"] == "completed" and b["heartbeat_count"] == 1)
    probe("GET", f"/quests/{quest}/reward-code", BATCH[38],
          None, lambda b: b["claimed"] is True and b["code"].startswith("QUEST-"))
    probe("POST", f"/quests/{quest}/video-progress", BATCH[39], {"progress": 40},
          lambda b: b["progress"] == 40 and b["completed"] is False)
    probe("GET", "/quests/appstore-metadata", BATCH[40], None, lambda b: b["apps"] == [])
    probe("POST", "/quests/creatives/555/claim-reward", BATCH[41], None, lambda b: b["claimed"] is True)
    probe("POST", "/quests/creatives/555/dismiss", BATCH[42], None, lambda b: b["dismissed"] is True)
    probe("GET", "/quests/earned-decision?quest_ids=1,2&content=3&client_heartbeat_session_id=4", BATCH[43],
          None, lambda b: b["decision"] == "none" and b["quest_ids"] == ["1", "2"] and b["earned"] is False)
    probe("GET", "/quests/preview", BATCH[44], None, lambda b: b["quests"] == [])
    probe("GET", "/quests/reset-recent-quest-completions", BATCH[45], None, lambda b: b["ok"] is True and b["reset"] == 1)

    # ---- store -------------------------------------------------------------------------------
    asset = probe("DELETE", "/store/applications/1/assets/2.png", BATCH[46], statuses=(204,))
    probe("GET", "/store/directory-layouts/123", BATCH[47], None, lambda b: b["id"] == "123" and b["layout"] == "default")
    probe("GET", "/store/directory/123", BATCH[48], None, lambda b: b["id"] == "123" and b["listings"] == [])
    probe("POST", "/store/email/resend-payment-verification", BATCH[49], {"email": "a@example.org"},
          lambda b: b["ok"] is True and b["sent"] is False)
    probe("GET", "/store/eulas/123", BATCH[50], None, lambda b: b["id"] == "123" and b["version"] == 1)
    probe("GET", f"/store/listings/{SKU}", BATCH[51], None, lambda b: b["sku_id"] == SKU and b["published"] is True)
    probe("GET", "/store/price-tiers", BATCH[52], None, lambda b: b == [])
    probe("POST", f"/store/published-listings/skus/{SKU}/guild/join", BATCH[53], {"guild_id": "123"},
          lambda b: b["joined"] is True and b["guild_id"] == "123")
    probe("GET", f"/store/skus/{SKU}", BATCH[54], None, lambda b: b["id"] == SKU and b["name"] == "Contract SKU")
    probe("GET", f"/store/skus/{SKU}/listings", BATCH[55], None, lambda b: len(b) == 1 and b[0]["sku_id"] == SKU)
    probe("GET", f"/store/skus/{SKU}/public", BATCH[56], None, lambda b: b["id"] == SKU and b["published"] is True)
    probe("POST", f"/store/skus/{SKU}/purchase", BATCH[57],
          None, lambda b: b["sku_id"] == SKU and b["entitlement"]["user_id"] == user_id and b["subscription"] is None)

    # ---- storefront, subscription plans and user offers --------------------------------------
    probe("GET", "/storefront/pricing", BATCH[58], None, lambda b: b["country_code"] == "US" and b["price_tiers"] == [])
    probe("GET", "/storefront/products", BATCH[59], None, lambda b: any(row["id"] == SKU for row in b))
    probe("GET", f"/storefront/products/sku/{SKU}", BATCH[60], None, lambda b: b["id"] == SKU)
    probe("POST", "/storefront/promotions/123/claim", BATCH[61], None, lambda b: b["claimed"] is True)
    probe("GET", "/subscription-plans/123/guild-role-subscription-group-listing", BATCH[62],
          None, lambda b: b["id"] == "123" and b["subscription_plans"] == [])
    probe("GET", "/subscription-plans/123/subscription-group-listing", BATCH[63],
          None, lambda b: b["id"] == "123" and b["subscription_groups"] == [])
    probe("GET", "/user-offers", BATCH[64], None, lambda b: b == [])
    probe("GET", "/user-offers/123/456", BATCH[65], None, lambda b: b["id"] == "123" and b["offer_id"] == "456")
    probe("POST", "/user-offers/create/123/456", BATCH[66], None, lambda b: b["created"] is True)
    probe("POST", "/user-offers/reverse-trial", BATCH[67], None, lambda b: b["reversed"] is True)

    missing = set(BATCH) - seen
    assert not missing, ("unprobed routes", sorted(missing))
    assert len(seen) == 68, len(seen)
    print(f"billing contract: {len(seen)} routes, {checks} checks PASS")
    print(f"provider-dependent (unverified, fixture only): {len(UNVERIFIED)}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", default=str(PROJECT / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll"))
    args = parser.parse_args()
    with disposable_host(args.dll) as (origin, datasource):
        run_contract(origin, datasource)


if __name__ == "__main__":
    main()
