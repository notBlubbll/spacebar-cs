"""Partner SDK contract: token issue/validation, provisional unmerge and DM moderation metadata.

Runs against a disposable SQL Server LocalDB instance named SpacebarCheck<random> and a freshly
started native host. Never points at a real Spacebar or SpacebarTest database: the catalog name
SpacebarTest exists only inside that throwaway instance. No connection string, password, or
secret is written to a source file.

unverified: external identity-provider token validation (OIDC/Steam/Epic/Unity/Apple/PlayStation)
needs the provider's network endpoint; this host only verifies its own DISCORD_BOT_ISSUED_ACCESS_TOKEN.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/partner_sdk_contract.py
"""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import ProxyHandler, Request, build_opener
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
OPENER = build_opener(ProxyHandler({}))


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    for _ in range(8):
        request = Request(origin + "/api/v9" + path, data=data, method=method,
                          headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
        try:
            response = OPENER.open(request, timeout=20)
        except HTTPError as error:
            response = error
        with response:
            raw = response.read()
            parsed = json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None
            if response.status != 429:
                return response.status, parsed
            time.sleep(min(30, float(parsed.get("retry_after", 1)) if isinstance(parsed, dict) else 1))
    raise AssertionError((method, path, "still rate limited"))


def http_form(origin, method, path, token, fields):
    request = Request(origin + "/api/v9" + path, data=urlencode(fields).encode(), method=method,
                      headers={"Content-Type": "application/x-www-form-urlencoded",
                               **({"Authorization": token} if token else {})})
    try:
        response = OPENER.open(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        return response.status, response.read()


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 120
            ready = False
            while process.poll() is None and time.monotonic() < deadline:
                try:
                    with OPENER.open(origin + "/readyz", timeout=10) as response:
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
                yield
            except BaseException:
                log.seek(0)
                print("---- native host log (phase failed) ----")
                print(log.read().decode(errors="replace"))
                raise
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def sql(datasource, query):
    subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query], check=True)


def sql_scalar(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-h", "-1", "-W", "-Q", query],
                            check=True, capture_output=True, text=True)
    return next((line.strip() for line in result.stdout.splitlines() if line.strip()), "")


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, code=None):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        if code is not None:
            assert isinstance(result, dict) and result.get("code") == code, (method, path, result)
        checks += 1
        return result

    def register(label):
        name = "Partner" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    developer, developer_id = register("Dev")
    alice, alice_id = register("Alice")
    bob, bob_id = register("Bob")

    app = call("POST", "/applications", developer, {"name": "PartnerApp-" + uuid4().hex[:8]})
    app_id = app["id"]
    secret = call("POST", f"/applications/{app_id}/reset", developer, {})["secret"]
    bot_token = call("POST", f"/applications/{app_id}/bot", developer, {})["token"]
    bot = "Bot " + bot_token

    # --- token/bot issuance and reuse -------------------------------------------------------
    issued = call("POST", "/partner-sdk/token/bot", bot, {"external_user_id": "ext-user-1"})
    assert issued["token_type"] == "Bearer" and issued["access_token"] and issued["id_token"], issued
    assert isinstance(issued["expires_in"], int) and issued["expires_in"] > 0 and issued["scope"], issued
    assert isinstance(issued["scopes"], list) and issued["scopes"], issued
    checks += 1
    first_id = sql_scalar(datasource, f"SELECT id FROM dbo.partner_provisional_accounts WHERE application_id={app_id} AND external_user_id=N'ext-user-1'")
    again = call("POST", "/partner-sdk/token/bot", bot, {"external_user_id": "ext-user-1"})
    second_id = sql_scalar(datasource, f"SELECT id FROM dbo.partner_provisional_accounts WHERE application_id={app_id} AND external_user_id=N'ext-user-1'")
    assert first_id and first_id == second_id, (first_id, second_id)
    assert again["access_token"] != issued["access_token"], "each issue must mint a fresh access token"
    checks += 1

    linked = call("POST", "/partner-sdk/token/bot", bot, {"external_user_id": "ext-user-2",
                                                          "provisional_user_id": alice_id, "preferred_global_name": "AliceP"})
    assert linked["access_token"], linked
    assert sql_scalar(datasource, f"SELECT ISNULL(CONVERT(varchar(20),user_id),'') FROM dbo.partner_provisional_accounts WHERE application_id={app_id} AND external_user_id=N'ext-user-2'") == alice_id
    assert sql_scalar(datasource, f"SELECT preferred_global_name FROM dbo.partner_provisional_accounts WHERE application_id={app_id} AND external_user_id=N'ext-user-2'") == "AliceP"
    checks += 1

    # --- token (client credentials + external identity) -----------------------------------
    client_issued = call("POST", "/partner-sdk/token", None, {"client_id": app_id, "client_secret": secret,
                          "external_auth_token": bot_token, "external_auth_type": "DISCORD_BOT_ISSUED_ACCESS_TOKEN"})
    assert client_issued["token_type"] == "Bearer" and client_issued["access_token"] and client_issued["id_token"], client_issued
    checks += 1
    call("POST", "/partner-sdk/token", None, {"client_id": app_id, "client_secret": "wrong-secret",
         "external_auth_token": bot_token, "external_auth_type": "DISCORD_BOT_ISSUED_ACCESS_TOKEN"}, expected=401, code=40001)
    call("POST", "/partner-sdk/token", None, {"client_id": app_id, "client_secret": secret,
         "external_auth_type": "OIDC"}, expected=400, code=50035)
    call("POST", "/partner-sdk/token", None, {"client_id": app_id, "client_secret": secret,
         "external_auth_token": "opaque", "external_auth_type": "NOT_A_TYPE"}, expected=400, code=50035)
    status, result = http(origin, "POST", "/partner-sdk/token", None, {"client_id": app_id, "client_secret": secret,
                          "external_auth_token": "opaque", "external_auth_type": "OIDC"})
    assert status == 401 and result.get("code") == 40001 and "cannot be verified" in result.get("message", ""), (status, result)
    checks += 1

    # --- token/bot error cases --------------------------------------------------------------
    call("POST", "/partner-sdk/token/bot", None, {"external_user_id": "x"}, expected=400, code=40001)
    call("POST", "/partner-sdk/token/bot", alice, {"external_user_id": "x"}, expected=403, code=50013)
    call("POST", "/partner-sdk/token/bot", bot, {}, expected=400, code=50035)
    call("POST", "/partner-sdk/token/bot", bot, {"external_user_id": "x" * 1025}, expected=400, code=50035)
    call("POST", "/partner-sdk/token/bot", bot, {"external_user_id": "x", "provisional_user_id": "nope"}, expected=400, code=50035)
    call("POST", "/partner-sdk/token/bot", bot, {"external_user_id": "x", "provisional_user_id": "999999999999999999"}, expected=400, code=50035)
    call("POST", "/partner-sdk/token/bot", bot, {"external_user_id": "x", "preferred_global_name": "y" * 33}, expected=400, code=50035)

    # --- provisional unmerge ----------------------------------------------------------------
    unmerge_body = {"client_id": app_id, "client_secret": secret, "external_auth_token": bot_token,
                    "external_auth_type": "DISCORD_BOT_ISSUED_ACCESS_TOKEN"}
    call("POST", "/partner-sdk/provisional-accounts/unmerge", None, unmerge_body, expected=204)
    assert sql_scalar(datasource, "SELECT COUNT(*) FROM dbo.partner_provisional_accounts WHERE unmerged_at IS NOT NULL") != "0"
    checks += 1
    call("POST", "/partner-sdk/provisional-accounts/unmerge", None, unmerge_body, expected=204)  # idempotent
    call("POST", "/partner-sdk/provisional-accounts/unmerge/bot", bot, {"external_user_id": "ext-user-1"}, expected=204)
    assert sql_scalar(datasource, f"SELECT CASE WHEN unmerged_at IS NULL THEN 0 ELSE 1 END FROM dbo.partner_provisional_accounts WHERE application_id={app_id} AND external_user_id=N'ext-user-1'") == "1"
    checks += 1
    call("POST", "/partner-sdk/provisional-accounts/unmerge/bot", None, {"external_user_id": "x"}, expected=400, code=40001)
    call("POST", "/partner-sdk/provisional-accounts/unmerge", None, {"client_id": app_id, "client_secret": "bad",
         "external_auth_token": bot_token, "external_auth_type": "DISCORD_BOT_ISSUED_ACCESS_TOKEN"}, expected=401, code=40001)

    # Re-link the provisional account used by the DM metadata checks.
    call("POST", "/partner-sdk/token/bot", bot, {"external_user_id": "ext-user-2", "provisional_user_id": alice_id})

    # --- DM moderation metadata round-trip --------------------------------------------------
    dm = call("POST", "/users/@me/channels", alice, {"recipient_id": bob_id})
    dm_id = dm["id"]
    message = call("POST", f"/channels/{dm_id}/messages", alice, {"content": "partner metadata"})
    message_id = message["id"]
    metadata_path = f"/partner-sdk/dms/{alice_id}/{bob_id}/messages/{message_id}/moderation-metadata"

    first = {"source": "game", "action": "warn"}
    call("PUT", metadata_path, bot, first, expected=204)
    assert json.loads(sql_scalar(datasource, f"SELECT metadata FROM dbo.partner_moderation_metadata WHERE message_id={message_id}")) == first
    checks += 1
    updated = {"source": "game", "action": "mute", "note": "second"}
    call("PUT", metadata_path, bot, updated, expected=204)
    assert json.loads(sql_scalar(datasource, f"SELECT metadata FROM dbo.partner_moderation_metadata WHERE message_id={message_id}")) == updated
    checks += 1
    call("PUT", f"/partner-sdk/dms/{bob_id}/{alice_id}/messages/{message_id}/moderation-metadata", bot, first, expected=204)
    checks += 1
    # The spec also allows x-www-form-urlencoded and multipart/form-data bodies.
    status, _ = http_form(origin, "PUT", metadata_path, bot, {"source": "form", "action": "hold"})
    assert status == 204, status
    assert json.loads(sql_scalar(datasource, f"SELECT metadata FROM dbo.partner_moderation_metadata WHERE message_id={message_id}")) == {"source": "form", "action": "hold"}
    checks += 1

    call("PUT", metadata_path, bot, {"a": "1", "b": "2", "c": "3", "d": "4", "e": "5", "f": "6"}, expected=400, code=50035)
    call("PUT", metadata_path, bot, {"a": 1}, expected=400, code=50035)
    call("PUT", metadata_path, bot, {"a": "x" * 2001}, expected=400, code=50035)
    call("PUT", f"/partner-sdk/dms/{alice_id}/{bob_id}/messages/999999999999999999/moderation-metadata", bot, first, expected=404, code=10008)
    call("PUT", f"/partner-sdk/dms/{alice_id}/{developer_id}/messages/{message_id}/moderation-metadata", bot, first, expected=404, code=10003)
    call("PUT", metadata_path, None, first, expected=400, code=40001)
    call("PUT", metadata_path, alice, first, expected=403, code=50013)

    print(f"PASS: {checks} partner-sdk token, provisional-account and DM moderation-metadata checks")
    print("unverified: external identity-provider token validation (OIDC/Steam/Epic/Unity/Apple/PlayStation) - "
          "no provider endpoint on this host; spec paths /partner-sdk/token and /partner-sdk/provisional-accounts/unmerge")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-partner-") as directory:
        # Python's private DACL hides TemporaryDirectory from LocalDB's service token.
        run("icacls", directory, "/inheritance:e")
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                        "Spacebar__guild__autoJoin__enabled": "false",
                        "Spacebar__Limits__Rate__Enabled": "false"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
