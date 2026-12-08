"""Exercises the real /api/oauth2 endpoints (authorization_code+PKCE, refresh rotation/replay,
client_credentials, revoke, listing/deletion and account-deletion cascade) against the native host
and a disposable SQL Server LocalDB database.

Hash and secret material are generated per run and never printed; only pass/fail summaries with
non-sensitive identifiers are emitted.
"""

import base64
import hashlib
import os
import secrets
import subprocess
import tempfile
import time
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlencode, urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

PUBLIC_CLIENT_FLAG = 1 << 8


def _b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def _hash(value: str) -> str:
    """Mirrors OAuth2Routes.Hash: SHA-256 over the UTF-8 bytes, base64url, no padding."""
    return _b64url(hashlib.sha256(value.encode("utf-8")).digest())


def _pkce_challenge(verifier: str) -> str:
    return _b64url(hashlib.sha256(verifier.encode("ascii")).digest())


def _safe(token_response):
    """Strips bearer/refresh token values before a response can land in an assertion message."""
    if not isinstance(token_response, dict):
        return token_response
    redacted = {k: v for k, v in token_response.items() if k not in ("access_token", "refresh_token")}
    redacted["has_access_token"] = bool(token_response.get("access_token"))
    redacted["has_refresh_token"] = bool(token_response.get("refresh_token"))
    return redacted


def _form_post(origin, path, data):
    request = Request(origin + path, data=urlencode(data).encode(), method="POST",
                       headers={"Content-Type": "application/x-www-form-urlencoded"})
    try:
        response = urlopen(request, timeout=8)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        if raw and "application/json" in response.headers.get("Content-Type", ""):
            import json
            raw = json.loads(raw)
        return response.status, raw


def run_oauth2_workflows(http, origin, datasource):
    def call(method, path, token=None, body=None, expected=200):
        status, result = http(origin, path, method, body, {"Authorization": token} if token else {})
        assert status == expected, (method, path, status, result if isinstance(result, (dict, list)) else "<non-json body>")
        return result

    def register(name):
        password = "Check!" + uuid4().hex
        result = call("POST", "/api/v9/auth/register", body={
            "username": name, "email": name + "@example.org", "password": password,
            "date_of_birth": "1995-01-01", "consent": True,
        })
        user_id = call("GET", "/api/v9/auth/whoami", result["token"])["id"]
        return result["token"], user_id, password

    def _run_sql_file(query, extra_args):
        # -Q/-q hand the query to sqlcmd's own command-line parser, which mishandles embedded
        # double quotes (needed here for JSON array literals like redirect_uris). A temp .sql
        # file sidesteps that entirely.
        handle = tempfile.NamedTemporaryFile(mode="w", suffix=".sql", delete=False)
        try:
            handle.write(query)
            handle.close()
            return subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-i", handle.name, *extra_args],
                                   check=True, capture_output=True, text=True)
        finally:
            os.unlink(handle.name)

    def sql(query):
        _run_sql_file(query, ["-I", "-b"])

    def sql_count(query):
        result = _run_sql_file(query, ["-h", "-1", "-W"])
        # -h -1 drops only the column header; sqlcmd still appends a "(N rows affected)" trailer.
        first_line = next((line for line in result.stdout.splitlines() if line.strip()), "")
        return int(first_line.strip())

    def authorize_query(client_id, scope, challenge=None):
        params = {"client_id": client_id, "scope": scope, "redirect_uri": redirect_uri}
        if challenge:
            params.update(code_challenge=challenge, code_challenge_method="S256")
        return "?" + urlencode(params)

    def grant_code(user_token, client_id, scope, verifier=None):
        challenge = _pkce_challenge(verifier) if verifier else None
        preview = call("GET", "/api/oauth2/authorize" + authorize_query(client_id, scope, challenge), user_token)
        assert preview["authorized"] is False and preview["application"]["id"] == client_id, preview
        granted = call("POST", "/api/oauth2/authorize" + authorize_query(client_id, scope, challenge), user_token, {"authorize": True})
        return parse_qs(urlparse(granted["location"]).query)["code"][0]

    def exchange_code(client_id, code, verifier, expected=200):
        data = {"grant_type": "authorization_code", "code": code, "client_id": client_id, "redirect_uri": redirect_uri}
        if verifier is not None:
            data["code_verifier"] = verifier
        status, result = _form_post(origin, "/api/oauth2/token", data)
        assert status == expected, (status, result)
        return result

    def me_status(access_token):
        status, _ = http(origin, "/api/oauth2/@me", "GET", None, {"Authorization": "Bearer " + access_token})
        return status

    # --- fixtures: a developer with a PKCE-only public app and a secret-bearing confidential app
    developer, _, _ = register("OAuthDevCheck" + uuid4().hex[:6])
    public_id = call("POST", "/api/applications", developer, {"name": "PublicCheck" + uuid4().hex[:6]})["id"]
    confidential_id = call("POST", "/api/applications", developer, {"name": "ConfidentialCheck" + uuid4().hex[:6]})["id"]
    confidential_secret = "cs_" + uuid4().hex
    redirect_uri = "https://example.org/callback"
    sql(f"UPDATE dbo.applications SET redirect_uris=N'[\"{redirect_uri}\"]', flags={PUBLIC_CLIENT_FLAG} WHERE id={public_id};")
    sql(f"UPDATE dbo.applications SET redirect_uris=N'[\"{redirect_uri}\"]', client_secret_hash=N'{_hash(confidential_secret)}' WHERE id={confidential_id};")

    alice, alice_id, _ = register("OAuthAliceCheck" + uuid4().hex[:6])

    # --- authorization_code + PKCE (public client), @me and the new scoped userinfo endpoint ---
    verifier1 = secrets.token_urlsafe(32)
    code1 = grant_code(alice, public_id, "identify email", verifier1)
    bad = exchange_code(public_id, code1, "too-short-verifier", expected=400)
    assert bad["error"] == "invalid_grant", bad
    token1 = exchange_code(public_id, code1, verifier1)
    assert token1["token_type"] == "Bearer" and token1["refresh_token"] and set(token1["scope"].split()) == {"identify", "email"}, _safe(token1)
    access1 = token1["access_token"]
    me = call("GET", "/api/oauth2/@me", "Bearer " + access1)
    assert me["application"]["id"] == public_id and set(me["scopes"]) == {"identify", "email"} and me["user"]["id"] == alice_id, me
    assert "email" in me["user"] and me["user"]["email"], me
    info = call("GET", "/api/oauth2/userinfo", "Bearer " + access1)
    assert info["sub"] == alice_id and info["email"] and info["preferred_username"] and info["picture"], info
    print("PASS: authorization_code + PKCE issues a scoped token; a bad verifier is rejected without burning the code;"
          " /oauth2/@me and /oauth2/userinfo honor identify/email scopes")

    # --- authorization code replay must revoke the whole token family it produced (RFC 6749 4.1.2)
    replay = exchange_code(public_id, code1, verifier1, expected=400)
    assert replay["error"] == "invalid_grant", replay
    # SpacebarHttp.Unauthenticated (measured upstream behavior) answers with 400, not 401.
    # The oauth2 limiter is shared by every loopback client; let the 10s window expire before the
    # revocation check so a real 429 cannot be mistaken for a live token.
    time.sleep(11)
    assert me_status(access1) == 400, "a replayed authorization code must revoke the token it originally produced"
    print("PASS: authorization code replay is rejected and revokes the access token it had produced")

    # --- refresh rotation invalidates the old access token; refresh-token reuse revokes the grant
    # The oauth2 limiter is only 5 requests / 10s for all loopback clients, so pace the sub-phases.
    time.sleep(11)
    verifier2 = secrets.token_urlsafe(32)
    code2 = grant_code(alice, public_id, "identify", verifier2)
    token2 = exchange_code(public_id, code2, verifier2)
    access2, refresh2 = token2["access_token"], token2["refresh_token"]
    assert me_status(access2) == 200
    status, rotated = _form_post(origin, "/api/oauth2/token", {"grant_type": "refresh_token", "refresh_token": refresh2, "client_id": public_id})
    assert status == 200 and rotated["access_token"] != access2 and rotated["refresh_token"] != refresh2, _safe(rotated)
    assert me_status(access2) == 400, "refreshing must rotate the access token hash, invalidating the old one immediately"
    assert me_status(rotated["access_token"]) == 200
    # Give the shared oauth2 limiter a fresh window before the reuse request.
    time.sleep(11)
    status, reused = _form_post(origin, "/api/oauth2/token", {"grant_type": "refresh_token", "refresh_token": refresh2, "client_id": public_id})
    assert status == 400 and reused["error"] == "invalid_grant", reused
    assert me_status(rotated["access_token"]) == 400, "refresh-token reuse must revoke the whole grant, including the latest rotation"
    print("PASS: refresh rotates the access token in place and refresh-token reuse revokes the grant")

    # --- refresh must re-check resource-owner eligibility (disabled/deleted/banned) each time ---
    time.sleep(11)
    verifier3 = secrets.token_urlsafe(32)
    code3 = grant_code(alice, public_id, "identify", verifier3)
    token3 = exchange_code(public_id, code3, verifier3)
    refresh3 = token3["refresh_token"]
    sql(f"UPDATE dbo.users SET disabled=1 WHERE id={alice_id};")
    status, blocked = _form_post(origin, "/api/oauth2/token", {"grant_type": "refresh_token", "refresh_token": refresh3, "client_id": public_id})
    assert status == 400 and blocked["error"] == "invalid_grant", blocked
    sql(f"UPDATE dbo.users SET disabled=0 WHERE id={alice_id};")
    status, recovered = _form_post(origin, "/api/oauth2/token", {"grant_type": "refresh_token", "refresh_token": refresh3, "client_id": public_id})
    assert status == 200 and recovered["access_token"], _safe(recovered)
    print("PASS: refresh rejects a disabled resource owner and succeeds again once re-enabled (refresh_token itself was not burned)")

    # --- an active age_restricted_until refuses userinfo and refresh the way compact tokens do ---
    # The refresh above consumed refresh3 and issued a new one. Restrict the account, then prove both
    # the still-valid access token's userinfo and a fresh refresh are refused, and that a normal user is not.
    time.sleep(11)
    sql(f"UPDATE dbo.users SET age_restricted_until=DATEADD(day,30,SYSUTCDATETIME()) WHERE id={alice_id};")
    status, gated = http(origin, "/api/oauth2/userinfo", "GET", None, {"Authorization": "Bearer " + recovered["access_token"]})
    assert status == 400 and isinstance(gated, dict) and gated.get("code") == 40001, (status, gated if isinstance(gated, dict) else type(gated).__name__)
    status, age_refresh = _form_post(origin, "/api/oauth2/token", {
        "grant_type": "refresh_token", "refresh_token": recovered["refresh_token"], "client_id": public_id})
    assert status == 400 and age_refresh["error"] == "invalid_grant", age_refresh
    sql(f"UPDATE dbo.users SET age_restricted_until=NULL WHERE id={alice_id};")
    status, ungated = http(origin, "/api/oauth2/userinfo", "GET", None, {"Authorization": "Bearer " + recovered["access_token"]})
    assert status == 200 and ungated["sub"] == alice_id, (status, ungated if isinstance(ungated, dict) else type(ungated).__name__)
    status, age_recovered = _form_post(origin, "/api/oauth2/token", {
        "grant_type": "refresh_token", "refresh_token": recovered["refresh_token"], "client_id": public_id})
    assert status == 200 and age_recovered["access_token"], _safe(age_recovered)
    print("PASS: an active age_restricted_until refuses /oauth2/userinfo and refresh; clearing it restores both")

    # --- client_credentials: confidential-client grant scoped to the app owner, no refresh token -
    time.sleep(11)
    status, cc_bad_scope = _form_post(origin, "/api/oauth2/token", {
        "grant_type": "client_credentials", "client_id": confidential_id, "client_secret": confidential_secret, "scope": "bot"})
    assert status == 400 and cc_bad_scope["error"] == "invalid_scope", cc_bad_scope
    status, cc = _form_post(origin, "/api/oauth2/token", {
        "grant_type": "client_credentials", "client_id": confidential_id, "client_secret": confidential_secret, "scope": "identify"})
    assert status == 200 and "refresh_token" not in cc and cc["scope"] == "identify", _safe(cc)
    assert me_status(cc["access_token"]) == 200
    print("PASS: client_credentials issues a non-refreshable token for an allowed scope and rejects a disallowed one")

    # --- /oauth2/token/revoke invalidates the access token immediately -------------------------
    time.sleep(11)
    verifier4 = secrets.token_urlsafe(32)
    code4 = grant_code(alice, public_id, "identify", verifier4)
    token4 = exchange_code(public_id, code4, verifier4)
    assert me_status(token4["access_token"]) == 200
    status, revoked = _form_post(origin, "/api/oauth2/token/revoke", {"token": token4["access_token"], "client_id": public_id})
    assert status == 200 and revoked == {}, revoked
    time.sleep(11)
    assert me_status(token4["access_token"]) == 400
    print("PASS: /oauth2/token/revoke invalidates the token immediately")

    # --- listing/filtering and deleting an authorization revokes every token under it ------------
    time.sleep(11)
    # The revoke above already deleted alice's public_id application_authorizations row (consistent
    # with upstream revokeOAuth2Grant: revoking any one token revokes the whole grant); re-authorize
    # for a fresh row to exercise listing/filtering/deletion independently of that side effect.
    verifier5 = secrets.token_urlsafe(32)
    code5 = grant_code(alice, public_id, "identify", verifier5)
    exchange_code(public_id, code5, verifier5)
    listed = call("GET", "/api/oauth2/tokens", alice)
    public_entry = next((x for x in listed if x["application"]["id"] == public_id), None)
    assert public_entry is not None, listed
    filtered_in = call("GET", "/api/oauth2/tokens?application_ids=" + public_id, alice)
    assert any(x["id"] == public_entry["id"] for x in filtered_in), filtered_in
    time.sleep(11)
    filtered_out = call("GET", "/api/oauth2/tokens?application_ids=" + confidential_id, alice)
    assert all(x["id"] != public_entry["id"] for x in filtered_out), filtered_out
    fetched = call("GET", "/api/oauth2/tokens/" + public_entry["id"], alice)
    assert fetched["id"] == public_entry["id"]
    call("DELETE", "/api/oauth2/tokens/" + public_entry["id"], alice, expected=204)
    call("GET", "/api/oauth2/tokens/" + public_entry["id"], alice, expected=404)
    print("PASS: authorization listing supports application_ids filtering; deleting an authorization 404s afterward")

    # --- account deletion must not leave orphaned OAuth rows behind (0007_oauth2.sql FKs) --------
    carl, carl_id, carl_password = register("OAuthCarlCheck" + uuid4().hex[:6])
    verifier6 = secrets.token_urlsafe(32)
    code6 = grant_code(carl, public_id, "identify", verifier6)
    exchange_code(public_id, code6, verifier6)
    assert sql_count(f"SELECT COUNT(*) FROM dbo.application_authorizations WHERE user_id={carl_id}") == 1
    assert sql_count(f"SELECT COUNT(*) FROM dbo.oauth2_tokens WHERE user_id={carl_id}") == 1
    call("POST", "/api/v9/users/@me/delete", carl, {"password": carl_password}, expected=204)
    assert sql_count(f"SELECT COUNT(*) FROM dbo.application_authorizations WHERE user_id={carl_id}") == 0, \
        "deleting a user must cascade-delete their application_authorizations rows"
    assert sql_count(f"SELECT COUNT(*) FROM dbo.oauth2_tokens WHERE user_id={carl_id}") == 0, \
        "deleting a user must cascade-delete their oauth2_tokens rows"
    print("PASS: deleting a resource owner's account cascades through application_authorizations/oauth2_tokens with no orphans")

    # A numeric sku_id on the premium claim is the same 10027 the shop uses for an unknown SKU.
    # The real grant is covered by store_directory_contract; this only proves the route is mounted here.
    numeric = call("PUT", "/api/v9/users/@me/claim-premium-collectibles-product", alice, {"sku_id": 1}, expected=404)
    assert numeric["code"] == 10027 and numeric["message"] == "Unknown SKU", numeric
    print("PASS: PUT /users/@me/claim-premium-collectibles-product rejects a numeric sku_id with 10027")


def _http(origin, path, method="GET", body=None, headers=None):
    import json
    payload = None if body is None else json.dumps(body).encode()
    request = Request(origin + path, data=payload, method=method,
                      headers={"Content-Type": "application/json", **(headers or {})})
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        if raw and "application/json" in response.headers.get("Content-Type", ""):
            import json
            raw = json.loads(raw)
        return response.status, raw


def main(dll):
    import socket
    from pathlib import Path
    from urllib.error import URLError
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    root = Path(r"D:\Users\Administrator\AppData\Local\ZircordCheck")
    root.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="spacebar-oauth2-", dir=root) as directory:
        subprocess.run(["sqllocaldb", "create", instance, "-s"], check=True)
        try:
            # A bare CREATE DATABASE puts SpacebarTest.mdf in the shared LocalDB default data
            # directory, which collides with a parallel contract run. Keep the files in this
            # run's temp directory.
            path = str(Path(directory)).replace("'", "''")
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');"], check=True)
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = "http://127.0.0.1:" + str(port)
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": "Server=" + datasource + ";Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__guild__autoJoin__enabled": "false",
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            subprocess.run(["dotnet", str(dll), "--migrate"], check=True, env=env, cwd=directory)
            with tempfile.TemporaryFile() as log:
                process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory, stdout=log, stderr=subprocess.STDOUT)
                try:
                    deadline = time.monotonic() + 180
                    ready = False
                    while process.poll() is None and time.monotonic() < deadline:
                        try:
                            if _http(origin, "/readyz")[0] == 200:
                                ready = True
                                break
                        except (URLError, TimeoutError, OSError):
                            pass
                        time.sleep(0.15)
                    if not ready:
                        log.seek(0)
                        raise RuntimeError(log.read().decode(errors="replace")[-4000:])
                    run_oauth2_workflows(_http, origin, datasource)
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try:
                            process.wait(timeout=8)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
        finally:
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q", "ALTER DATABASE [SpacebarTest] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [SpacebarTest];"], check=False)
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            subprocess.run(["sqllocaldb", "delete", instance], check=True)


if __name__ == "__main__":
    import argparse
    from pathlib import Path
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).resolve().parents[3] / "Server" / "Spacebar.Server" / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
