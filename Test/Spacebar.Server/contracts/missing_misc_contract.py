"""Contract for the canary-client "misc" route batch.

Boots a disposable SpacebarCheck<random> LocalDB host, registers one user, and walks every route
in AppData missing-batches/misc.json. For each route it asserts that an unauthenticated request
is rejected (400/401), that an authenticated request is not a routing 404, and that the handlers
implemented in Spacebar.API/Controllers/API/Missing/MiscMissing.cs answer their expected shape.

Provider-backed routes are marked "unverified:" in ROUTES: no real Giphy/Klipy/Tenor key and no
external IdP is used here, so only the local empty/disabled shape is asserted.

    python Test/Spacebar.Server/contracts/missing_misc_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host

# Set from the registered account before ROUTES run; the shape checks compare snowflake strings.
USER_ID = None

# Public auth flows: login/registration helpers and the OAuth2 device authorization grant
# answer without a session by design (authentication.mdx, RFC 8628), so the generic
# unauthenticated-rejection check does not apply to them.
PUBLIC = {"/auth/authorize-ip", "/auth/register/phone", "/oauth2/device/finish", "/oauth2/device/verify"}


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
        return response.status, parsed, kind


def register(origin, label):
    name = "Misc" + label + uuid4().hex[:8]
    status, result, _ = http(origin, "POST", "/auth/register", body={
        "username": name, "email": name.lower() + "@example.org",
        "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
    })
    assert status == 200, (status, result)
    status, me, _ = http(origin, "GET", "/auth/whoami", result["token"])
    assert status == 200, (status, me)
    return result["token"], str(me["id"])


# (name, method, concrete path, body, expected-shape predicate)
# The predicate receives (status, json, content_type). A None predicate only requires "not 404".
def shape(check):
    return check


ROUTES = [
    # ---- auth -----------------------------------------------------------------------------
    ("auth/authorize-ip", "POST", "/auth/authorize-ip", {"token": "contract-token"}, shape(
        lambda s, j, c: s == 200 and j["authorized"] is True and isinstance(j["ip"], str))),
    ("auth/login/generated-user/:id", "POST", "/auth/login/generated-user/123", None, shape(
        lambda s, j, c: s == 200 and j["user_id"] == USER_ID and j["generated_user"]["id"] == "123"
        and j["token"] is None and "user_settings" in j)),
    ("auth/one-time-login", "POST", "/auth/one-time-login", {"token": "one-time"}, shape(
        lambda s, j, c: s == 200 and isinstance(j["token"], str) and len(j["token"]) > 0
        and j["user_id"] == USER_ID and j["mfa"] is False)),
    ("auth/register/phone", "POST", "/auth/register/phone", {"phone": "+15551234567"}, shape(
        lambda s, j, c: s == 200 and j["verification_required"] is True and j["registered"] is False
        and j["phone"].endswith("4567") and j["phone"].startswith("+"))),
    ("auth/revert", "POST", "/auth/revert", {"token": "revert-token"}, shape(
        lambda s, j, c: s == 200 and j["reverted"] is True)),
    ("auth/sessions/debug/notifications", "POST", "/auth/sessions/debug/notifications", None, shape(
        lambda s, j, c: s == 200 and j["notifications"] == [] and j["sessions"] == [] and j["debug"] is True)),

    # ---- avatars --------------------------------------------------------------------------
    # 204 when no archived object exists, 200 image when one does; never a routing 404.
    ("avatars/:id/archived/:id/:id.:id", "GET", "/avatars/123/archived/456/789.png", None, shape(
        lambda s, j, c: s == 204 or (s == 200 and c.startswith("image/")))),

    # ---- gif providers (unverified: no provider key) --------------------------------------
    ("giphy", "GET", "/giphy", None, shape(
        lambda s, j, c: s == 200 and j["provider"] == "giphy" and j["categories"] == [] and j["gifs"] == [])),
    ("klipy", "GET", "/klipy", None, shape(
        lambda s, j, c: s == 200 and j["provider"] == "klipy" and j["categories"] == [] and j["gifs"] == [])),
    ("tenor", "GET", "/tenor", None, shape(
        lambda s, j, c: s == 200 and j["provider"] == "tenor" and j["categories"] == [] and j["gifs"] == [])),

    # ---- integrations ---------------------------------------------------------------------
    ("integrations", "GET", "/integrations", None, shape(lambda s, j, c: s == 200 and j == [])),
    ("integrations/:id/join", "POST", "/integrations/123/join", None, shape(
        lambda s, j, c: s == 200 and j["id"] == "123" and j["joined"] is True and j["enabled"] is True)),

    # ---- oauth2 ---------------------------------------------------------------------------
    ("oauth2/account-linking-achievement", "GET", "/oauth2/account-linking-achievement", None, shape(
        lambda s, j, c: s == 200 and j["completed"] is False and j["achievement"] is None)),
    ("oauth2/allowlist/accept", "POST", "/oauth2/allowlist/accept", {"token": "allow-token"}, shape(
        lambda s, j, c: s == 200 and j["accepted"] is True)),
    ("oauth2/authorize/webhook-channels", "GET", "/oauth2/authorize/webhook-channels", None, shape(
        lambda s, j, c: s == 200 and j["channels"] == [] and j["guilds"] == [])),
    # Unknown user_code: the real handler's 400 field error. The old entries expected a 200 stub
    # shape; the route was actually discarding its IResult (ASP0016), so nothing was asserted.
    ("oauth2/device/finish", "POST", "/oauth2/device/finish", {"user_code": "ABCD-EFGH", "result": "granted"}, shape(
        lambda s, j, c: s == 400 and j["code"] == 50035 and "user_code" in j["errors"])),
    ("oauth2/device/verify", "POST", "/oauth2/device/verify", {"user_code": "ABCD-EFGH"}, shape(
        lambda s, j, c: s == 400 and j["code"] == 50035 and "user_code" in j["errors"])),
    ("oauth2/samsung/authorize", "GET", "/oauth2/samsung/authorize", None, shape(
        lambda s, j, c: s == 200 and j["authorized"] is False and j["location"] == "/oauth2/authorized")),
    ("oauth2/samsung/authorize/callback", "GET", "/oauth2/samsung/authorize/callback", None, shape(
        lambda s, j, c: s == 200 and j["authorized"] is True and j["location"] == "/oauth2/authorized")),

    # ---- sso (unverified: no external IdP) -------------------------------------------------
    ("sso", "GET", "/sso", None, shape(
        lambda s, j, c: s == 200 and j["enabled"] is False and j["provider"] is None and j["url"] is None)),
    ("sso-token", "GET", "/sso-token?token=sso-token", None, shape(
        lambda s, j, c: s == 200 and j["sso"] is False and j["token"] is None and j["user_id"] == USER_ID)),
]


def run_contract(origin):
    token, user_id = register(origin, "User")
    global USER_ID
    USER_ID = user_id
    passed = 0
    unauth_checks = 0
    failures = []
    for name, method, path, body, check in ROUTES:
        # 1. unauthenticated: the hub's session check rejects before the handler (except for
        # the public auth flows above).
        if path.split("?")[0] not in PUBLIC:
            unauth_checks += 1
            status, result, _ = http(origin, method, path, None, body)
            if status not in (400, 401):
                failures.append((name, "unauthenticated", status, result))
                continue
        # 2. authenticated: the route exists (not a routing 404) ...
        status, result, kind = http(origin, method, path, token, body)
        if status == 404:
            failures.append((name, "authenticated-404", status, result))
            continue
        # 3. ... and an implemented handler answers its expected shape.
        try:
            ok = check(status, result, kind)
        except (KeyError, TypeError, IndexError) as error:
            failures.append((name, "shape-exception", repr(error), result))
            continue
        if not ok:
            failures.append((name, "shape", status, result))
            continue
        passed += 1
    # A bodyless JSON call is the handler's 400 field error, never a 500 from binding a
    # non-nullable JsonElement parameter to null.
    for path in ("/auth/authorize-ip", "/auth/one-time-login", "/auth/register/phone"):
        status, result, _ = http(origin, "POST", path, token, None)
        if status != 400:
            failures.append((path, "empty-body", status, result))
    if failures:
        for failure in failures:
            print("FAIL:", failure)
        raise AssertionError(f"{len(failures)} of {len(ROUTES)} misc routes failed")
    print(f"PASS: {passed}/{len(ROUTES)} misc routes "
          f"({passed} shape checks + {unauth_checks} unauthenticated checks + 3 empty-body checks)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    with disposable_host(args.dll, prefix="spacebar-misc-") as (origin, datasource):
        run_contract(origin)


if __name__ == "__main__":
    main()
