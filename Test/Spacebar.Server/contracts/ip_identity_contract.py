"""IP-identity cutover and profile-widget contract.

Login and registration persist upstream iph1_ HMAC-SHA256 address hashes (not the plaintext
address) on dbo.users.registration_ip / registration_ip_group and dbo.sessions.last_seen_ip /
last_seen_ip_group. A ban stored as either the plaintext address or that hash still blocks
register, login and an existing session. GET/PUT /users/@me/widgets and suggested-games follow
the upstream widget routes.

The catalog name SpacebarTest is created on a brand-new sqllocaldb instance ZircordCheck<random>
and dropped with that instance. It is not the shared Spacebar or SpacebarTest database.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/ip_identity_contract.py
"""

import argparse
import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
MIGRATION = PROJECT.parent / "Spacebar.DbModel" / "Sql" / "0032_ip_identity.sql"
SURFACES = json.dumps({
    "widget_top": {"layout": "widget_top_hero", "components": {}},
    "widget_bottom": {"layout": "widget_bottom_stats", "components": {}},
    "add_widget_preview": {"layout": "add_widget_preview_hero", "components": {}},
})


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
        parsed = json.loads(raw) if raw else None
        return response.status, parsed


def sql(datasource, query):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W", "-w", "65535"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def ip_hash(secret, key):
    digest = hmac.new(secret.encode(), key.encode(), hashlib.sha256).digest()
    return "iph1_" + base64.urlsafe_b64encode(digest).decode().rstrip("=")


def field_code(body, name):
    return body["errors"][name]["_errors"][0]


def run_contract(origin, datasource, secret):
    checks = 0
    loopback = ip_hash(secret, "127.0.0.1")

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Ip" + label + uuid4().hex[:8]
        password = "Test!9" + uuid4().hex
        email = name.lower() + "@example.org"
        result = call("POST", "/auth/register", body={
            "username": name, "email": email, "password": password,
            "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        user_id = int(call("GET", "/auth/whoami", token)["id"])
        return token, user_id, email, password

    # The runner already applied 0032. Applying the script again must not add a second column or index.
    for _ in range(2):
        run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-i", str(MIGRATION))
        checks += 1
    assert sql(datasource, """
        SELECT CONCAT(
          CASE WHEN COL_LENGTH('dbo.users','registration_ip')=128 THEN 1 ELSE 0 END,
          CASE WHEN COL_LENGTH('dbo.users','registration_ip_group')=128 THEN 1 ELSE 0 END,
          CASE WHEN COL_LENGTH('dbo.sessions','last_seen_ip_group')=128 THEN 1 ELSE 0 END,
          (SELECT COUNT(*) FROM sys.indexes WHERE name IN
            (N'ix_users_registration_ip', N'ix_users_registration_ip_group', N'ix_sessions_last_seen_ip_group')),
          CASE WHEN EXISTS(SELECT 1 FROM dbo.spacebar_schema_migrations WHERE name=N'0032_ip_identity.sql') THEN 1 ELSE 0 END);
        """) == "11131"
    checks += 1

    token, user_id, email, password = register("A")
    stored = sql(datasource, f"""
        SELECT CONCAT(u.registration_ip, '|', u.registration_ip_group, '|', s.last_seen_ip, '|', s.last_seen_ip_group, '|',
          CASE WHEN u.registration_ip LIKE N'%127.0.0.1%' OR s.last_seen_ip LIKE N'%127.0.0.1%' THEN 1 ELSE 0 END)
        FROM dbo.users u JOIN dbo.sessions s ON s.user_id=u.id WHERE u.id={user_id};
        """)
    assert stored == f"{loopback}|{loopback}|{loopback}|{loopback}|0", stored
    checks += 1
    bad, body = http(origin, "POST", "/auth/login", body={"login": email, "password": "not-the-password"})
    assert bad == 400 and body["code"] == 50035 and field_code(body, "login")["code"] == "INVALID_LOGIN", body
    assert field_code(body, "password")["code"] == "INVALID_LOGIN", body
    checks += 1
    assert call("GET", "/auth/whoami", token)["id"] == str(user_id)
    logged = call("POST", "/auth/login", body={"login": email, "password": password})
    assert "token" in logged and logged["user_id"] == str(user_id), logged
    assert sql(datasource, f"""
        SELECT CONCAT(COUNT(*), '|', COUNT(DISTINCT last_seen_ip), '|', MIN(last_seen_ip_group))
        FROM dbo.sessions WHERE user_id={user_id};
        """) == f"2|1|{loopback}"
    checks += 1

    def ban(address, ban_id, allow=0):
        sql(datasource, f"""
            INSERT dbo.instance_bans (id, ip_address, reason, is_allowlisted)
            VALUES ({ban_id}, N'{address}', N'contract', {allow});""")

    def unban(ban_id):
        sql(datasource, f"DELETE dbo.instance_bans WHERE id={ban_id};")

    def blocked_session():
        status, body = http(origin, "GET", "/auth/whoami", token)
        assert status == 400 and body["code"] == 40001, (status, body)

    ban("127.0.0.1", 910000000000000001)
    blocked_session()
    checks += 1
    status, body = http(origin, "POST", "/auth/login", body={"login": email, "password": password})
    assert status == 400 and field_code(body, "login")["code"] == "INVALID_LOGIN", body
    checks += 1
    status, body = http(origin, "POST", "/auth/register", body={
        "username": "IpBan" + uuid4().hex[:8], "email": uuid4().hex[:8] + "@example.org",
        "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
    assert status == 403 and body["message"] == "Registration is unavailable.", body
    checks += 1
    unban(910000000000000001)
    assert call("GET", "/auth/whoami", token)["id"] == str(user_id)

    ban(loopback, 910000000000000002)
    blocked_session()
    checks += 1
    status, body = http(origin, "POST", "/auth/login", body={"login": email, "password": password})
    assert status == 400 and field_code(body, "login")["code"] == "INVALID_LOGIN", body
    checks += 1
    unban(910000000000000002)
    assert call("GET", "/auth/whoami", token)["id"] == str(user_id)
    ban(loopback, 910000000000000003, allow=1)
    assert call("GET", "/auth/whoami", token)["id"] == str(user_id)
    unban(910000000000000003)

    status, body = http(origin, "GET", "/users/@me/widgets")
    assert status == 400 and body["code"] == 40001, (status, body)
    checks += 1
    assert call("GET", "/users/@me/widgets", token) == {"widgets": []}
    created = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "note", "text": "hello"}}]})
    assert len(created["widgets"]) == 1 and created["widgets"][0]["data"] == {"type": "note", "text": "hello"}, created
    widget_id = created["widgets"][0]["id"]
    assert widget_id.isdigit() and len(widget_id) > 4, created
    checks += 1
    kept = call("PUT", "/users/@me/widgets", token, {"widgets": [{"id": widget_id, "data": {"type": "note", "text": "again"}}]})
    assert kept["widgets"][0]["id"] == widget_id and kept["widgets"][0]["data"]["text"] == "again", kept
    assert call("GET", "/users/@me/widgets", token) == kept
    empty = call("PUT", "/users/@me/widgets", token, {"widgets": []})
    assert empty == {"widgets": []} and call("GET", "/users/@me/widgets", token) == {"widgets": []}
    too_many = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "note"}}] * 13}, expected=400)
    assert field_code(too_many, "widgets")["code"] == "BASE_TYPE_BAD_LENGTH", too_many
    long_text = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "note", "text": "x" * 257}}]}, expected=400)
    assert field_code(long_text, "widgets.0.data.text")["code"] == "BASE_TYPE_MAX_LENGTH", long_text

    other_token, other_id, _, _ = register("B")
    app_id = 920000000000000001
    other_app = 920000000000000002
    surfaces = SURFACES.replace("'", "''")
    sql(datasource, f"""
        INSERT dbo.applications (id, name, hook, bot_public, bot_require_code_grant, verify_key, flags, owner_id)
        VALUES ({app_id}, N'Own widget', 0, 1, 0, N'k', 0, {user_id}),
               ({other_app}, N'Their widget', 0, 1, 0, N'k', 0, {other_id});
        INSERT dbo.application_widget_configs (application_id, config_id, surfaces, is_public)
        VALUES ({app_id}, 1, N'{surfaces}', 0), ({other_app}, 2, N'{surfaces}', 0);
        """)
    owned = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "application", "application_id": str(app_id), "extra": "drop"}}]})
    assert owned["widgets"][0]["data"] == {"type": "application", "application_id": str(app_id)}, owned
    checks += 1
    missing = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "application", "application_id": "930000000000000009"}}]}, expected=400)
    assert field_code(missing, "widgets.0.data")["message"] == "This application has no profile widget.", missing
    foreign = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "application", "application_id": str(other_app)}}]}, expected=400)
    assert field_code(foreign, "widgets.0.data")["message"] == "Only the application's owner can add this widget.", foreign
    duplicate = call("PUT", "/users/@me/widgets", token, {"widgets": [
        {"data": {"type": "application", "application_id": str(app_id)}},
        {"data": {"type": "application", "application_id": str(app_id)}},
    ]}, expected=400)
    assert field_code(duplicate, "widgets")["message"] == "Each application widget can only be added once.", duplicate
    sql(datasource, f"UPDATE dbo.application_widget_configs SET is_public=1 WHERE application_id={other_app};")
    published = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "application", "application_id": str(other_app)}}]})
    assert published["widgets"][0]["data"]["application_id"] == str(other_app), published
    checks += 1

    game_id = 930000000000000011
    sql(datasource, f"""
        INSERT dbo.custom_games (id, name) VALUES ({game_id}, N'Minecraft'), ({game_id + 1}, N'Not A Suggested Game');
        """)
    suggested = call("GET", "/users/@me/widgets/suggested-games", token)
    assert suggested["suggested_wishlist_games"] == [] and suggested["suggested_games"] == [str(game_id)], suggested
    checks += 1
    # The other account's session still authenticates after the caller's widget writes.
    assert call("GET", "/auth/whoami", other_token)["id"] == str(other_id)

    print(f"PASS: {checks} ip-identity and profile-widget checks")


def main(dll):
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    secret = secrets.token_urlsafe(32)
    with tempfile.TemporaryDirectory(prefix="spacebar-ip-") as directory:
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
            env.update({
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__guild__autoJoin__enabled": "false",
                "Spacebar__Security__IpHashSecret": secret,
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with tempfile.TemporaryFile() as log:
                process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                           stdout=log, stderr=subprocess.STDOUT)
                try:
                    deadline = time.monotonic() + 120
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
                    run_contract(origin, datasource, secret)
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
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
