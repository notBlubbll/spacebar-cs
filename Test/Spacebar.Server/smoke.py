"""Exercise the built native host and migrations on a new, disposable SQL Server LocalDB instance."""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import time
import sys
sys.path.insert(0, str(Path(__file__).resolve().parent / "contracts"))
from chat_contract import capture_chat
from oauth2_contract import run_oauth2_workflows
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[2] / "Spacebar.API"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, path, method="GET", body=None, headers=None):
    payload = None if body is None else json.dumps(body).encode()
    request = Request(origin + path, data=payload, method=method,
                      headers={"Content-Type": "application/json", **(headers or {})})
    try:
        response = urlopen(request, timeout=8)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        if "application/json" in response.headers.get("Content-Type", "") and raw:
            raw = json.loads(raw)
        return response.status, raw


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            # EF Core's one-time model build (~85+ mapped entities) is CPU-bound and single-threaded;
            # observed 16-50s depending on concurrent build/test load on the machine. The host now
            # forces this during startup (see Program.cs) instead of on whichever request is first,
            # so readiness genuinely waits on it rather than racing it under a tighter deadline.
            deadline = time.monotonic() + 120
            while process.poll() is None and time.monotonic() < deadline:
                try:
                    if http(origin, "/readyz") == (200, b"OK"):
                        break
                except (URLError, TimeoutError, OSError):
                    pass
                time.sleep(0.15)
            else:
                log.seek(0)
                raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
            yield
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def compare_reference(origin, identity, reference):
    expected = json.loads(reference.read_bytes())
    upstream_origin = expected["/.well-known/spacebar/client"]["body"]["api"]["baseUrl"]
    upstream_id = expected["/api/ping"]["body"]["instance"]["id"]
    # Documented divergence (SPEC-11): upstream answered GET /api/gateway/bot publicly, but the
    # official discord-api-spec marks it BotToken and the spec wins here. The capture entry is
    # kept as upstream evidence and excluded from the body comparison; the native BotToken gate
    # (40001 with no credential) is asserted explicitly below. The authenticated bot success
    # path is covered by contracts/client_extras_contract.py.
    expected.pop("/api/gateway/bot", None)
    differences = []
    for path, response in expected.items():
        target = json.dumps(response["body"], sort_keys=True)
        target = target.replace(upstream_origin, origin).replace(upstream_origin.replace("http", "ws", 1), origin.replace("http", "ws", 1))
        target = target.replace('"' + upstream_id + '"', '"' + identity + '"')
        status, body = http(origin, path)
        if status != response["status"] or body != json.loads(target):
            differences.append((path, status, body))
    if differences:
        raise AssertionError(f"{len(expected) - len(differences)}/{len(expected)} reference matches; differences: {differences}")
    status, body = http(origin, "/api/gateway/bot")
    assert status == 400 and isinstance(body, dict) and body.get("code") == 40001, (status, body)
    print(f"PASS: {len(expected)} upstream HTTP statuses and response bodies (normalized host/instance ID)")


def authenticated_workflows(origin, datasource):
    def call(method, path, token=None, body=None, expected=200):
        status, result = http(origin, path, method, body, {"Authorization": token} if token else {})
        assert status == expected, (method, path, status, result if status >= 400 else "unexpected success")
        return result

    def register(name):
        token = call("POST", "/api/v9/auth/register", body={"username": name, "email": name + "@example.org",
                     "password": "Check!" + uuid4().hex, "date_of_birth": "1995-01-01", "consent": True})["token"]
        user = call("GET", "/api/v9/auth/whoami", token)["id"]
        assert re.fullmatch(r"[1-9][0-9]+", user)
        return token, user

    alice, aid = register("AliceCheck")
    bob, bid = register("BobCheck")
    call("POST", "/api/v9/teams", alice, {"name": "Example"}, 400)
    # Seed only the otherwise-admin-created decoration and a synthetic MFA-capable owner.
    run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q",
        f"SET NOCOUNT ON; UPDATE dbo.users SET mfa_enabled=1 WHERE id={aid}; "
        f"INSERT dbo.avatar_decorations (id,asset,approved,uploader_id,[public],allowed_user_ids,allowed_guild_ids,allowed_role_ids) "
        f"VALUES (42,N'fixture',1,{aid},0,N'[]',N'[]',N'[]');")
    team = call("POST", "/api/v9/teams", alice, {"name": "Test team"})
    teams = call("GET", "/api/v9/teams", alice)
    assert len(teams) == 1 and teams[0]["id"] == team["id"] and teams[0]["members"][0]["role"] == "admin", teams
    other_teams = call("GET", "/api/v9/teams", bob)
    assert other_teams == [], other_teams
    catalog = "/_spacebar/api/v1/avatar_decorations"
    assert call("GET", catalog, bob) == []
    assert call("GET", catalog, alice)[0]["uploader"]["id"] == aid
    call("PATCH", catalog + "/42", bob, {"public": True}, 403)
    call("PATCH", catalog + "/42", alice, {"allowed_user_ids": {"add": [bid]}})
    assert call("GET", catalog, bob)[0]["id"] == "42"
    call("PATCH", catalog + "/42", alice, {"allowed_user_ids": {"remove": [bid]}})
    assert call("GET", catalog, bob) == []
    assert call("GET", "/api/users/@me/billing/subscriptions", alice) == []
    payment = call("GET", "/api/v9/users/@me/billing/payment-sources", alice)
    assert [x["last_4"] for x in payment] == ["4242"]
    assert call("GET", "/api/v9/users/@me/billing/country-code", alice) == {}
    assert call("GET", "/api/v9/users/@me/affinities/guilds", bob) == {"guild_affinities": []}
    report = call("GET", "/api/v9/reporting/menu/message", alice)
    # A report is now stored (not answered with 418). Message 1 in channel 1 does not exist, so
    # intake refuses it with the upstream UNKNOWN_MESSAGE error and stores nothing.
    call("POST", "/api/v9/reporting/message", alice, {"name": "message", "version": report["version"], "variant": report["variant"],
         "language": "en", "breadcrumbs": [report["root_node_id"]], "message_id": "1", "channel_id": "1"}, 404)
    # One vertical slice crosses the real account, permission, SQL and chat modules.
    dm = call("POST", "/api/v9/users/@me/channels", alice, {"recipients": [bid]})["id"]
    messages = f"/api/v9/channels/{dm}/messages"
    sent = call("POST", messages, alice, {"content": "SQL Server round trip"})
    assert call("GET", messages + "/" + sent["id"], bob)["content"] == "SQL Server round trip"
    print("PASS: native sessions, team membership, private decoration ACLs, client fixtures, reporting and persisted DMs")
    return bob, messages + "/" + sent["id"]


def smoke(dll, reference, workflows=False):
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-native-") as directory:
        # Python's private DACL hides the directory from LocalDB's service account (same fix as
        # spec_route_auth_contract.py); without it CREATE DATABASE fails with access denied.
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
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true"})
            if workflows:
                key = Path(directory) / "test-jwt.key"
                run("openssl", "ecparam", "-name", "secp521r1", "-genkey", "-noout", "-out", str(key))
                env["Spacebar__Auth__PrivateKeyPath"] = str(key)
            # Exercise restart/retry, including the host's normal migration path after --migrate.
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                status, ping = http(origin, "/api/ping")
                assert status == 200 and ping["ping"] == "pong!", (status, ping)
                identity = ping["instance"]["id"]
                assert re.fullmatch(r"[1-9][0-9]+", identity), identity
                for version in range(6, 11):
                    assert http(origin, f"/api/v{version}/ping") == (200, ping)
                assert http(origin, "/api/v11/ping")[0] == 404
                info = http(origin, "/.well-known/spacebar/client")[1]
                assert info["api"]["baseUrl"] == origin and "json" in info["gateway"]["encoding"], info
                assert info["gateway"]["baseUrl"] == http(origin, "/api/gateway")[1]["url"]
                assert http(origin, "/healthz") == (200, b"OK")
                assert http(origin, "/api/-/readyz") == (200, b"OK")
                assert b"Spacebar" in http(origin, "/")[1]
                assert http(origin, "/_spacebar/api/openapi.json")[1] == json.loads((PROJECT / "Resources/Assets/openapi.json").read_bytes())
                assert http(origin, "/api/science", "POST")[0] == 204
                status, error = http(origin, "/api/v9/policies/stats")
                assert status == 400 and error["code"] == 40001, (status, error)
                assert http(origin, "/api/download")[0] == 400
                if reference:
                    compare_reference(origin, identity, reference)
                if workflows:
                    token, message_path = authenticated_workflows(origin, datasource)
                    run_oauth2_workflows(http, origin, datasource)
                    expected_chat = json.loads((Path(__file__).with_name("fixtures") / "upstream-chat.json").read_bytes())
                    observed_chat = capture_chat(http, origin)
                    assert observed_chat == expected_chat, {k: v for k, v in observed_chat.items() if expected_chat.get(k) != v}
                    print(f"PASS: {len(expected_chat)} upstream authenticated workflow observations")
            with server(dll, env, directory, origin):
                assert http(origin, "/api/ping")[1]["instance"]["id"] == identity
                if workflows:
                    status, message = http(origin, message_path, headers={"Authorization": token})
                    assert status == 200 and message["content"] == "SQL Server round trip"
            print("PASS: SQL Server migrations/restart, persistent identity, HTTP v6–v10, discovery, assets and access checks")
        finally:
            # The random instance above is owned by this test. Never target the default or a user-supplied instance.
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    parser.add_argument("--reference", type=Path, default=Path(__file__).with_name("fixtures") / "upstream-http.json",
                        help="Override the checked-in reference HTTP responses with a fresh capture")
    parser.add_argument("--workflows", action="store_true", help="Also exercise authenticated multi-user HTTP and SQL workflows (requires OpenSSL)")
    args = parser.parse_args()
    smoke(args.dll.resolve(strict=True), args.reference, args.workflows)
