"""Canary-client missing routes for age-verification, family-center, consoles, google-play
and phone, exercised end to end against a disposable SpacebarCheck LocalDB instance and a
freshly started native host.

Every route in the age batch is probed twice: unauthenticated (must be 400/401, never 404)
and authenticated (must not be 404). Routes with a local implementation additionally assert
the shape they return. Provider-backed handlers persist a pending row and answer with an
"unverified" marker instead of calling Google, Incode, Xbox, Google Play or an SMS gateway.

The catalog SpacebarTest lives on a brand-new sqllocaldb instance SpacebarCheck<random> that
this script creates and deletes itself; it is never the shared Spacebar database.

Usage (from the repo root, after a normal build):
  python Test/Spacebar.Server/contracts/missing_age_contract.py
"""

import argparse
import json
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen

from accounts_apps_extra_contract import hash_code
from disposable_host import disposable_host, sql


PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"

# The age batch (missing-batches/age.json), in the hub's registered shape.
BATCH = [
    "/age-verification/google-wallet/request",
    "/age-verification/google-wallet/suspended/request",
    "/age-verification/google-wallet/suspended/verify",
    "/age-verification/google-wallet/verify",
    "/age-verification/incode/interview",
    "/age-verification/incode/session",
    "/age-verification/manual-review",
    "/age-verification/methods",
    "/age-verification/methods/v2",
    "/age-verification/suspended/manual-review",
    "/age-verification/suspended/methods",
    "/age-verification/suspended/methods/v2",
    "/age-verification/verify",
    "/age-verification/verify/v2",
    "/consoles/:id/devices",
    "/consoles/:id/devices/:id/commands",
    "/consoles/:id/devices/:id/commands/:id",
    "/consoles/connect-request",
    "/consoles/connect-request/:id",
    "/consoles/xbox-handoff",
    "/family-center/:id/activity",
    "/family-center/:id/consents",
    "/family-center/:id/restricted-schedule/rule",
    "/family-center/:id/restricted-schedule/rules/:id",
    "/family-center/:id/settings-and-consents",
    "/family-center/:id/settings-proto",
    "/family-center/@me/link-code",
    "/family-center/connection-prerequisites",
    "/family-center/more-activity/:id/:id/:id/:id",
    "/family-center/share-iar-with-parents",
    "/family-center/teen-user/:id",
    "/google-play/downgrade-subscription",
    "/google-play/validate-purchase",
    "/google-play/verify-purchase-token",
]

# Phone routes are registered by the users batch but share EmailPhoneVerification.cs.
PHONE = ["/users/@me/phone/verify", "/users/@me/phone/reverify"]


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        if raw and "application/json" in response.headers.get("Content-Type", ""):
            return response.status, json.loads(raw)
        return response.status, raw


def register(origin, label):
    name = "MissAge" + label
    from uuid import uuid4
    name += uuid4().hex[:8]
    status, result = http(origin, "POST", "/auth/register", body={
        "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, (status, result)
    token = result["token"]
    status, who = http(origin, "GET", "/auth/whoami", token)
    assert status == 200, (status, who)
    return token, who["id"]


def run_contract(origin, datasource):
    checks = 0
    covered = set()

    def probe(method, path, body=None, token=None, shape=None, batch=None):
        nonlocal checks
        # Unauthenticated: the hub's auth gate answers 400/401, never 404.
        status, _ = http(origin, method, path, None, body)
        assert status in (400, 401), ("unauthenticated", method, path, status)
        checks += 1
        status, result = http(origin, method, path, token, body)
        assert status != 404, ("authenticated 404", method, path, result)
        checks += 1
        if shape is not None:
            assert shape(result), (method, path, result)
            checks += 1
        if batch is not None:
            covered.add(batch)
        return status, result

    def obj(*keys):
        return lambda result: isinstance(result, dict) and all(key in result for key in keys)

    def field(key, value):
        return lambda result: isinstance(result, dict) and result.get(key) == value

    def array():
        return lambda result: isinstance(result, list)

    owner, owner_id = register(origin, "Owner")
    teen, teen_id = register(origin, "Teen")

    # ---- age-verification ---------------------------------------------------------------
    probe("GET", "/age-verification/methods", token=owner, shape=array(), batch=BATCH[7])
    probe("POST", "/age-verification/suspended/methods", {"token": "ticket"}, token=owner, shape=array(), batch=BATCH[10])
    probe("GET", "/age-verification/methods/v2", token=owner, shape=array(), batch=BATCH[8])
    probe("POST", "/age-verification/suspended/methods/v2", {"token": "ticket"}, token=owner, shape=array(), batch=BATCH[11])
    probe("POST", "/age-verification/manual-review", {"reason": "please review"}, token=owner, shape=obj("status", "verification_id"), batch=BATCH[6])
    probe("POST", "/age-verification/suspended/manual-review", {"reason": "please review"}, token=owner, shape=obj("status", "verification_id"), batch=BATCH[9])
    probe("POST", "/age-verification/verify", {"method": 1, "vendor": "INCODE"}, token=owner, shape=field("unverified", "age_verification"), batch=BATCH[12])
    probe("POST", "/age-verification/verify/v2", {"credential": {}}, token=owner, shape=field("unverified", "age_verification"), batch=BATCH[13])
    probe("POST", "/age-verification/google-wallet/request", {"age": 18}, token=owner, shape=field("unverified", "google_wallet"), batch=BATCH[0])
    probe("POST", "/age-verification/google-wallet/suspended/request", {"age": 18}, token=owner, shape=field("unverified", "google_wallet"), batch=BATCH[1])
    probe("POST", "/age-verification/google-wallet/verify", {"challenge": "c", "credential": {"response": "r"}}, token=owner, shape=field("unverified", "google_wallet"), batch=BATCH[3])
    probe("POST", "/age-verification/google-wallet/suspended/verify", {"challenge": "c", "credential": {"response": "r"}}, token=owner, shape=field("unverified", "google_wallet"), batch=BATCH[2])
    probe("POST", "/age-verification/incode/interview", {"interview_id": "interview-1"}, token=owner, shape=field("unverified", "incode"), batch=BATCH[4])
    probe("POST", "/age-verification/incode/session", {"previous_interview_id": "interview-1"}, token=owner, shape=field("unverified", "incode"), batch=BATCH[5])

    # A wallet request with a non-object body is rejected by the local validator.
    status, _ = http(origin, "POST", "/age-verification/google-wallet/request", owner, [])
    assert status == 400, status
    checks += 1

    # ---- family-center ------------------------------------------------------------------
    _, link = probe("GET", "/family-center/@me/link-code", token=owner, shape=obj("code"), batch=BATCH[26])
    code = link["code"]
    probe("POST", f"/family-center/{owner_id}/consents", {"link_code": code, "consents": {"data_sharing": True}},
          token=teen, shape=lambda result: isinstance(result, dict) and result.get("linked") is True, batch=BATCH[21])
    probe("GET", f"/family-center/{owner_id}/activity", token=teen, shape=obj("activities"), batch=BATCH[20])
    probe("GET", f"/family-center/{owner_id}/settings-and-consents", token=teen, shape=obj("consents"), batch=BATCH[24])
    probe("PATCH", f"/family-center/{teen_id}/settings-proto", {"settings": "AQID"}, token=owner,
          shape=field("settings", "AQID"), batch=BATCH[25])
    _, rule = probe("POST", f"/family-center/{teen_id}/restricted-schedule/rule",
                    {"label": "", "start_time": {"hours": 22, "minutes": 0, "seconds": 0, "nanos": 0},
                     "end_time": {"hours": 7, "minutes": 0, "seconds": 0, "nanos": 0}, "days": [1, 2], "enabled": True},
                    token=owner, shape=obj("id"), batch=BATCH[22])
    probe("PATCH", f"/family-center/{teen_id}/restricted-schedule/rules/{rule['id']}",
          {"label": "bedtime", "enabled": False}, token=owner, shape=obj("id"), batch=BATCH[23])
    probe("GET", "/family-center/connection-prerequisites?teen_id=" + teen_id + "&link_code=" + code,
          token=owner, shape=obj("eligible"), batch=BATCH[27])
    probe("GET", f"/family-center/more-activity/{teen_id}/{owner_id}/0/20", token=owner, shape=obj("activities"), batch=BATCH[28])
    probe("POST", "/family-center/share-iar-with-parents", {"share_iar_with_parents": True}, token=owner,
          shape=field("share_iar_with_parents", True), batch=BATCH[29])
    probe("GET", f"/family-center/teen-user/{teen_id}", token=owner,
          shape=lambda result: isinstance(result, dict) and result.get("linked") is True, batch=BATCH[30])
    # Invalid link code is a field error, not a 404.
    status, invalid = http(origin, "POST", f"/family-center/{owner_id}/consents", teen, {"link_code": "NOPE1234"})
    assert status == 400 and invalid["code"] == 50035, (status, invalid)
    checks += 1

    # ---- consoles -----------------------------------------------------------------------
    probe("GET", f"/consoles/{owner_id}/devices", token=owner, shape=obj("devices"), batch=BATCH[14])
    device_id = "900000000000000101"
    _, command = probe("POST", f"/consoles/{owner_id}/devices/{device_id}/commands", {"command": "power"},
                       token=owner, shape=obj("id", "status"), batch=BATCH[15])
    probe("GET", f"/consoles/{owner_id}/devices/{device_id}/commands/{command['id']}", token=owner,
          shape=obj("status"), batch=None)
    probe("DELETE", f"/consoles/{owner_id}/devices/{device_id}/commands/{command['id']}", token=owner,
          shape=lambda result: result in (b"", "", None), batch=BATCH[16])
    _, request = probe("POST", "/consoles/connect-request", {}, token=owner, shape=obj("id", "code"), batch=BATCH[17])
    probe("GET", f"/consoles/connect-request/{request['id']}", token=owner, shape=obj("status"), batch=None)
    probe("DELETE", f"/consoles/connect-request/{request['id']}", token=owner,
          shape=lambda result: result in (b"", "", None), batch=BATCH[18])
    probe("GET", "/consoles/xbox-handoff", token=owner, shape=field("unverified", "xbox"), batch=BATCH[19])

    # ---- google-play --------------------------------------------------------------------
    probe("POST", "/google-play/validate-purchase", {"purchase_token": "token", "product_id": "sku"},
          token=owner, shape=field("unverified", "google_play"), batch=BATCH[32])
    probe("POST", "/google-play/verify-purchase-token", {"purchase_token": "token"},
          token=owner, shape=field("unverified", "google_play"), batch=BATCH[33])
    probe("POST", "/google-play/downgrade-subscription", {"subscription_id": "sub"},
          token=owner, shape=field("unverified", "google_play"), batch=BATCH[31])

    # ---- phone (reuses EmailPhoneVerification) ------------------------------------------
    phone, phone_code = "+15555550100", "123456"
    digest = hash_code("phone", phone, phone_code).hex()
    sql(datasource, f"""
        MERGE dbo.phone_verifications AS target
        USING (SELECT N'{phone}' AS phone) AS source ON target.phone = source.phone
        WHEN MATCHED THEN UPDATE SET code_hash = 0x{digest}, created_at = SYSUTCDATETIME(),
            expires_at = DATEADD(minute, 10, SYSUTCDATETIME()), attempts = 0, user_id = {int(owner_id)}
        WHEN NOT MATCHED THEN INSERT (phone, user_id, code_hash, expires_at)
            VALUES (N'{phone}', {int(owner_id)}, 0x{digest}, DATEADD(minute, 10, SYSUTCDATETIME()));
        """)
    status, verified = probe("POST", "/users/@me/phone/verify", {"phone": phone, "code": phone_code},
                             token=owner, batch=None)
    assert status in (200, 204) and (not isinstance(verified, dict) or "token" in verified or "code" in verified), (status, verified)
    checks += 1
    status, reverified = probe("POST", "/users/@me/phone/reverify", {"phone": phone}, token=owner, batch=None)
    assert status in (200, 204), (status, reverified)

    assert covered == set(BATCH), sorted(set(BATCH) - covered)
    print(f"PASS: {checks} missing-age checks across {len(BATCH)} batch routes (+{len(PHONE)} phone routes): "
          f"all authenticated probes non-404, all unauthenticated probes 400/401, local shapes and unverified markers asserted")


def main(dll):
    with disposable_host(dll) as host:
        run_contract(*host)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    main(parser.parse_args().dll.resolve(strict=True))
