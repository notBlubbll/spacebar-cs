"""Application command permissions, bot provisioning, and join-request admission contract.

Runs against a disposable SQL Server LocalDB instance named ZircordCheck<random> and a
freshly started native host. Never points at a real Spacebar or SpacebarTest database:
the catalog name SpacebarTest exists only inside that throwaway instance. No connection
string, password, or secret is written to a source file.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/applications_admission_contract.py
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


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, code=None):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result if isinstance(result, dict) else result)
        if code is not None:
            assert isinstance(result, dict) and result.get("code") == code, (method, path, result)
        checks += 1
        return result

    def register(label):
        name = "AppAdm" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, owner_id = register("Owner")
    member, member_id = register("Member")
    outsider, outsider_id = register("Outsider")
    applicant, applicant_id = register("Applicant")

    app = call("POST", "/applications", owner, {"name": "PermApp-" + uuid4().hex[:8]})
    app_id = app["id"]
    assert app["flags"] == 0 and app["bot"] is None and app["bot_public"] is True, app
    checks += 1
    assert call("GET", f"/applications/{app_id}/entitlements", owner) == []
    assert call("GET", f"/applications/{app_id}/skus", owner) == []
    call("GET", f"/applications/{app_id}/proxy-config", owner, expected=404, code=10002)
    listed_public = call("GET", f"/applications/public?application_ids={app_id},999,nope", owner)
    assert listed_public == [] or listed_public[0]["id"] == app_id, listed_public
    assert len(listed_public) == 1, listed_public
    checks += 1
    rpc = call("GET", f"/oauth2/applications/{app_id}/rpc", outsider)
    assert rpc["id"] == app_id and rpc["rpc_origins"] == [], rpc
    checks += 1
    call("GET", "/oauth2/applications/999/rpc", outsider, expected=404, code=10002)

    edited = call("PATCH", f"/applications/{app_id}", owner, {"flags": 8192})
    assert edited["flags"] == 8192, edited
    checks += 1
    call("PATCH", f"/applications/{app_id}", owner, {"flags": 1}, expected=403, code=50013)

    bot_token = call("POST", f"/applications/{app_id}/bot", owner, {})["token"]
    with_bot = call("GET", f"/applications/{app_id}", owner)
    assert with_bot["bot"]["id"] == app_id and with_bot["bot"]["bot"] is True, with_bot
    checks += 1
    call("POST", f"/applications/{app_id}/bot", owner, {}, expected=400)

    created = call("POST", f"/applications/{app_id}/commands", owner, {"name": "ping", "description": "Ping", "type": 1})
    assert created["name"] == "ping" and created["application_id"] == app_id and created.get("guild_id") is None, created
    checks += 1
    command_id = created["id"]
    call("POST", f"/applications/{app_id}/commands", outsider, {"name": "nope", "description": "Nope", "type": 1}, expected=400, code=20012)
    listed = call("GET", f"/applications/{app_id}/commands", "Bot " + bot_token)
    assert [row["id"] for row in listed] == [command_id], listed
    checks += 1
    patched = call("PATCH", f"/applications/{app_id}/commands/{command_id}", owner, {"name": "ping", "description": "Pong", "type": 1})
    assert patched["description"] == "Pong", patched
    checks += 1
    bulk = call("PUT", f"/applications/{app_id}/commands", owner, [
        {"name": "ping", "description": "Kept", "type": 1},
        {"name": "echo", "description": "Echo", "type": 1},
    ])
    assert sorted(row["name"] for row in bulk) == ["echo", "ping"], bulk
    checks += 1
    echo_id = next(row["id"] for row in bulk if row["name"] == "echo")
    call("DELETE", f"/applications/{app_id}/commands/{echo_id}", owner, expected=204)
    after_delete = call("GET", f"/applications/{app_id}/commands", owner)
    assert [row["name"] for row in after_delete] == ["ping"], after_delete
    checks += 1
    command_id = after_delete[0]["id"]
    index = call("GET", f"/applications/{app_id}/application-command-index", outsider)
    assert index["applications"][0]["id"] == app_id and [row["name"] for row in index["application_commands"]] == ["ping"], index
    checks += 1

    guild = call("POST", "/guilds", owner, {"name": "PermGuild-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    bare = call("POST", "/guilds", owner, {"name": "BareGuild-" + uuid4().hex[:8]}, expected=201)
    bare_id = bare["id"]
    channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "general-2", "type": 0}, expected=201)
    channel_id = channel["id"]
    invite = call("POST", f"/channels/{channel_id}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
    call("POST", "/invites/" + invite["code"], member)

    call("POST", f"/applications/{app_id}/guilds/{gid}/commands", owner,
         {"name": "guildcmd", "description": "Guild", "type": 1}, expected=403, code=50001)
    call("PUT", f"/applications/{app_id}/guilds/{bare_id}/commands/{command_id}/permissions", owner,
         {"permissions": []}, expected=404, code=10002)
    call("GET", f"/applications/{app_id}/guilds/{bare_id}/commands/{command_id}/permissions", owner, expected=404, code=10002)

    call("POST", f"/oauth2/authorize?client_id={app_id}&scope=bot", owner,
         {"authorize": True, "guild_id": gid, "permissions": "0"})
    guild_command = call("POST", f"/applications/{app_id}/guilds/{gid}/commands", "Bot " + bot_token,
                          {"name": "guildcmd", "description": "Guild", "type": 1})
    guild_command_id = guild_command["id"]
    assert guild_command["guild_id"] == gid, guild_command
    checks += 1
    upserted = call("POST", f"/applications/{app_id}/guilds/{gid}/commands", "Bot " + bot_token,
                    {"name": "guildcmd", "description": "Again", "type": 1})
    assert upserted["id"] == guild_command_id and upserted["description"] == "Again", upserted
    checks += 1

    perms = f"/applications/{app_id}/guilds/{gid}/commands/{guild_command_id}/permissions"
    call("GET", perms, owner, expected=404, code=10066)
    call("GET", f"/applications/{app_id}/guilds/{gid}/commands/999999999999999999/permissions", owner, expected=404, code=10063)
    call("PUT", f"/applications/{app_id}/guilds/{gid}/commands/999999999999999999/permissions", owner,
         {"permissions": []}, expected=404, code=10063)
    call("GET", perms, outsider, expected=404, code=10007)
    call("GET", perms, member, expected=403, code=50013)
    call("PUT", perms, member, {"permissions": []}, expected=403, code=50013)

    role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "Screeners"})
    role_id = role["id"]
    sql(datasource,
        f"UPDATE dbo.roles SET permissions=N'32' WHERE id={role_id}; "
        f"INSERT INTO dbo.member_roles ([index], role_id) "
        f"SELECT [index], {role_id} FROM dbo.members WHERE guild_id={gid} AND id={member_id};")
    # MANAGE_GUILD without MANAGE_ROLES: the list is readable, the write is still denied.
    call("PUT", perms, member, {"permissions": []}, expected=403, code=50013)
    call("PUT", perms, "Bot " + bot_token, {"permissions": [{"id": gid, "type": 1, "permission": True}]}, expected=400, code=20001)
    call("PUT", perms, owner, {"permissions": [{"id": gid, "type": 1, "permission": True}] * 101}, expected=400, code=50035)
    call("PUT", perms, owner, {"permissions": [{"id": "42", "type": 1, "permission": True}]}, expected=400, code=50035)
    call("PUT", perms, owner, {"permissions": [{"id": outsider_id, "type": 2, "permission": True}]}, expected=400, code=50035)
    call("PUT", perms, owner, {"permissions": [{"id": "42", "type": 3, "permission": False}]}, expected=400, code=50035)
    call("PUT", perms, owner, {"permissions": [{"id": gid, "type": 4, "permission": True}]}, expected=400, code=50035)
    call("PUT", perms, owner, {"permissions": [{"id": gid, "type": 1, "permission": True}, {"id": gid, "type": 1, "permission": False}]}, expected=400, code=50035)

    # The screener role is MANAGE_GUILD only, so GET is allowed and PUT still requires MANAGE_ROLES.
    call("GET", f"/applications/{app_id}/guilds/{gid}/commands/permissions", member)
    saved = call("PUT", perms, owner, {"permissions": [
        {"id": gid, "type": 1, "permission": False},
        {"id": role_id, "type": 1, "permission": True},
        {"id": owner_id, "type": 2, "permission": True},
        {"id": channel_id, "type": 3, "permission": False},
        {"id": str(int(gid) - 1), "type": 3, "permission": True},
    ]})
    assert saved["id"] == guild_command_id and saved["application_id"] == app_id and saved["guild_id"] == gid, saved
    assert [(row["id"], row["type"], row["permission"]) for row in saved["permissions"]] == [
        (gid, 1, False), (role_id, 1, True), (owner_id, 2, True), (channel_id, 3, False), (str(int(gid) - 1), 3, True),
    ], saved
    checks += 1
    fetched = call("GET", perms, "Bot " + bot_token)
    assert fetched["permissions"] == saved["permissions"], fetched
    checks += 1
    listing = call("GET", f"/applications/{app_id}/guilds/{gid}/commands/permissions", owner)
    assert {row["id"] for row in listing} == {guild_command_id}, listing
    checks += 1

    app_level = call("PUT", f"/applications/{app_id}/guilds/{gid}/commands/{app_id}/permissions", owner,
                     {"permissions": [{"id": gid, "type": 1, "permission": True}]})
    assert app_level["id"] == app_id, app_level
    checks += 1
    both = call("GET", f"/applications/{app_id}/guilds/{gid}/commands/permissions", member)
    assert {row["id"] for row in both} == {guild_command_id, app_id}, both
    checks += 1

    single = call("GET", f"/guilds/{gid}/application-commands/{app_id}", owner)
    overlaid = next(row for row in single["application_commands"] if row["id"] == guild_command_id)
    assert overlaid["permissions"]["roles"][gid] is False and overlaid["permissions"]["user"] is True, overlaid
    assert overlaid["permissions"]["channels"][channel_id] is False, overlaid
    assert {row["id"] for row in single["permissions"]} == {guild_command_id, app_id}, single
    checks += 1

    cleared = call("PUT", perms, owner, {"permissions": []})
    assert cleared["permissions"] == [], cleared
    checks += 1
    call("GET", perms, owner, expected=404, code=10066)

    sql(datasource,
        f"UPDATE dbo.applications SET flags = flags | 131072 WHERE id={app_id}; "
        f"IF NOT EXISTS (SELECT 1 FROM dbo.embedded_activities WHERE application_id={app_id}) "
        f"INSERT dbo.embedded_activities (application_id, on_shelf) VALUES ({app_id}, 1);")
    hidden = call("GET", f"/guilds/{gid}/embedded-applications", owner)
    assert hidden["items"] == [], hidden
    checks += 1
    surfaced = call("GET", f"/guilds/{gid}/embedded-applications?surface=1", owner)
    assert len(surfaced["items"]) == 1 and surfaced["items"][0]["status"]["supported"] is True, surfaced
    assert surfaced["items"][0]["application"]["id"] == app_id and surfaced["items"][0]["application"]["embedded_surfaces"] == [0, 1], surfaced
    checks += 1
    call("GET", f"/guilds/{gid}/embedded-applications?surface=1", member, expected=403, code=50013)
    empty_map = call("GET", f"/applications/{app_id}/proxy-config", owner)
    assert empty_map["url_map"] == [], empty_map
    checks += 1
    mapped = call("PUT", f"/applications/{app_id}/proxy-config", owner, {"url_map": [{"prefix": "/play/", "target": "https://example.com/app/"}]})
    assert mapped["url_map"] == [{"prefix": "/play", "target": "example.com/app"}], mapped
    checks += 1
    call("PATCH", f"/applications/{app_id}/proxy-config", owner, {"url_map": [{"prefix": "play", "target": "example.com"}]}, expected=400, code=50035)
    call("PATCH", f"/applications/{app_id}/proxy-config", owner, {"url_map": [{"prefix": "/loop", "target": "127.0.0.1"}]}, expected=400, code=50035)
    call("GET", f"/applications/{app_id}/proxy-config", outsider, expected=400, code=20012)

    png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="
    asset = call("POST", f"/oauth2/applications/{app_id}/assets", owner,
                 {"name": "Logo", "type": 1, "image": "data:image/png;base64," + png}, expected=201)
    assert asset["name"] == "logo" and asset["type"] == 1 and asset["id"], asset
    checks += 1
    assets = call("GET", f"/oauth2/applications/{app_id}/assets", outsider)
    assert any(row["id"] == asset["id"] and row["name"] == "logo" for row in assets), assets
    checks += 1
    call("POST", f"/oauth2/applications/{app_id}/assets", owner,
         {"name": "logo", "type": 1, "image": "data:image/png;base64," + png}, expected=400, code=50035)
    call("POST", f"/oauth2/applications/{app_id}/assets", outsider,
         {"name": "other", "type": 1, "image": "data:image/png;base64," + png}, expected=400, code=20012)
    call("DELETE", f"/oauth2/applications/{app_id}/assets/{asset['id']}", owner, expected=204)
    call("DELETE", f"/oauth2/applications/{app_id}/assets/{asset['id']}", owner, expected=404, code=10002)

    call("PUT", f"/applications/{app_id}/users/@me/widget-data", owner, {"username": "Ada", "data": {"rank": "gold", "level": 3}})
    identities = call("GET", "/users/@me/application-identities", owner)
    identity = next(row for row in identities["identities"] if row["application_id"] == app_id)
    assert identity["username"] == "Ada" and identity["profile"]["data"]["dynamic"][0]["name"] == "rank", identity
    checks += 1
    assert call("GET", f"/users/{owner_id}/application-identities", outsider) == {"identities": []}

    apply_guild = call("POST", "/guilds", owner, {"name": "Apply-" + uuid4().hex[:8]}, expected=201)
    apply_id = apply_guild["id"]
    sql(datasource, "UPDATE dbo.guilds SET features = N'[' + CHAR(34) + N'MEMBER_VERIFICATION_GATE_ENABLED' + CHAR(34) "
                    f"+ N',' + CHAR(34) + N'MEMBER_VERIFICATION_MANUAL_APPROVAL' + CHAR(34) + N']' WHERE id={apply_id};")
    apply_channel = call("POST", f"/guilds/{apply_id}/channels", owner, {"name": "welcome", "type": 0}, expected=201)
    apply_invite = call("POST", f"/channels/{apply_channel['id']}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
    started = call("POST", "/invites/" + apply_invite["code"], applicant)
    request = started["join_request"]
    request_id = request["id"]
    assert started.get("show_verification_form") is True and request["application_status"] == "STARTED", started
    checks += 1
    call("GET", f"/guilds/{apply_id}/members/{applicant_id}", owner, expected=404)
    submitted = call("PUT", f"/guilds/{apply_id}/requests/@me", applicant, {"form_fields": [{"response": "hello"}]})
    assert submitted["application_status"] == "SUBMITTED", submitted
    checks += 1
    rejected = call("PATCH", f"/guilds/{apply_id}/requests/{request_id}", owner, {"action": "REJECTED", "rejection_reason": "later"})
    assert rejected["application_status"] == "REJECTED" and rejected["rejection_reason"] == "later", rejected
    checks += 1
    call("GET", f"/guilds/{apply_id}/members/{applicant_id}", owner, expected=404)
    reset = call("POST", f"/guilds/{apply_id}/requests/@me", applicant)
    assert reset["application_status"] == "STARTED" and reset["id"] == request_id, reset
    checks += 1
    call("PUT", f"/guilds/{apply_id}/requests/@me", applicant, {"form_fields": [{"response": "again"}]})
    approved = call("PATCH", f"/guilds/{apply_id}/requests/id/{request_id}", owner, {"action": "APPROVED"})
    assert approved["application_status"] == "APPROVED" and approved["actioned_by_user"]["id"] == owner_id, approved
    checks += 1
    call("GET", f"/guilds/{apply_id}/members/{applicant_id}", owner)
    call("GET", f"/join-requests/{request_id}", outsider, expected=404)
    visible = call("GET", f"/join-requests/{request_id}", applicant)
    assert visible["application_status"] == "APPROVED", visible
    checks += 1

    call("DELETE", f"/guilds/{gid}", owner, expected=204)
    call("DELETE", f"/guilds/{bare_id}", owner, expected=204)
    call("DELETE", f"/guilds/{apply_id}", owner, expected=204)
    print(f"PASS: {checks} application-command, permission-overwrite, bot-provisioning, and admission checks")


def main(dll):
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-app-adm-") as directory:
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
