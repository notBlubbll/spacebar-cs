"""Application command permissions, bot provisioning, and join-request admission contract.

Runs against a disposable SQL Server LocalDB instance named SpacebarCheck<random> and a
freshly started native host. Never points at a real Spacebar or SpacebarTest database:
the catalog name SpacebarTest exists only inside that throwaway instance. No connection
string, password, or secret is written to a source file.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/applications_admission_contract.py
"""

import argparse
import base64
from contextlib import contextmanager
import hashlib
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


def token_hash(value):
    return base64.urlsafe_b64encode(hashlib.sha256(value.encode()).digest()).rstrip(b"=").decode()


def multipart(origin, path, token, filename, data):
    boundary = "----SpacebarCheck" + uuid4().hex
    head = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{filename}\"\r\n"
            "Content-Type: application/octet-stream\r\n\r\n").encode()
    tail = f"\r\n--{boundary}--\r\n".encode()
    headers = {"Content-Type": f"multipart/form-data; boundary={boundary}"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=head + data + tail, method="POST", headers=headers)
    try:
        response = OPENER.open(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        parsed = json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None
        return response.status, parsed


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
    done = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W", "-Q", "SET NOCOUNT ON; " + query],
                          check=True, capture_output=True, text=True)
    return next(line.strip() for line in done.stdout.splitlines() if line.strip())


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
    # Malformed path ids keep the handler's own answer: the pinned collection handlers
    # ignore the id (200 []), and the per-entitlement/subscription routes answer 404.
    assert call("GET", "/applications/not-a-number/entitlements", owner) == []
    assert call("GET", "/applications/not-a-number/skus", owner) == []
    for method, suffix in (("GET", ""), ("DELETE", ""), ("POST", "/consume")):
        call(method, f"/applications/{app_id}/entitlements/not-a-number{suffix}", owner, expected=404, code=10004)
    probe_sku = "990000000000000123"
    sql(datasource, f"INSERT dbo.store_skus(id, application_id) VALUES (N'{probe_sku}', {app_id});")
    call("GET", f"/skus/{probe_sku}/subscriptions/not-a-number", owner, expected=404, code=10004)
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
    masked_non_editable = call("PATCH", f"/applications/{app_id}", owner, {"flags": 1})
    assert masked_non_editable["flags"] == 0, masked_non_editable
    checks += 1
    # ApplicationModifySchema: tags are trimmed/deduped (<=5, each <=20), redirect_uris are
    # validated and deduped, and discoverability_state only accepts the documented 2|3.
    tagged = call("PATCH", f"/applications/{app_id}", owner, {"tags": ["  alpha ", "alpha", "beta"]})
    assert tagged["tags"] == ["alpha", "beta"], tagged
    checks += 1
    call("PATCH", f"/applications/{app_id}", owner, {"tags": ["x" * 21]}, expected=400, code=50035)
    call("PATCH", f"/applications/{app_id}", owner, {"tags": ["ok"] * 6}, expected=400, code=50035)
    discovered = call("PATCH", f"/applications/{app_id}", owner, {"discoverability_state": 2})
    assert discovered["discoverability_state"] == 2, discovered
    checks += 1
    call("PATCH", f"/applications/{app_id}", owner, {"discoverability_state": 1}, expected=400, code=50035)
    configured = call("PATCH", f"/applications/{app_id}", owner,
                      {"redirect_uris": ["https://example.org/a", "https://example.org/a", "http://localhost:8080/cb"]})
    assert configured["redirect_uris"] == ["https://example.org/a", "http://localhost:8080/cb"], configured
    checks += 1
    call("PATCH", f"/applications/{app_id}", owner, {"redirect_uris": ["javascript:alert(1)"]}, expected=400, code=50035)
    # Non-editable flag bits are masked out (upstream does not reject them).
    # RELEASED is dropped unless EMBEDDED is set; PUBLIC_CLIENT (1<<8) is editable.
    released_only = call("PATCH", f"/applications/{app_id}", owner, {"flags": (1 << 8) | (1 << 1)})
    assert released_only["flags"] == (1 << 8), released_only
    checks += 1

    # integration_types_config: at least one context, per-context scopes, numeric permissions,
    # permissions forced to 0 without the bot scope, and projected as stored.
    configured_types = call("PATCH", f"/applications/{app_id}", owner, {"integration_types_config": {
        "0": {"oauth2_install_params": {"scopes": ["bot", "applications.commands"], "permissions": "8"}},
        "1": {"oauth2_install_params": {"scopes": ["applications.commands"], "permissions": "16"}}}})
    config = configured_types["integration_types_config"]
    assert config["0"]["oauth2_install_params"] == {"scopes": ["bot", "applications.commands"], "permissions": "8"}, config
    assert config["1"]["oauth2_install_params"] == {"scopes": ["applications.commands"], "permissions": "0"}, config
    assert configured_types["install_params"] == config["0"]["oauth2_install_params"], configured_types
    checks += 1
    call("PATCH", f"/applications/{app_id}", owner, {"integration_types_config": {}}, expected=400, code=50035)
    call("PATCH", f"/applications/{app_id}", owner, {"integration_types_config": {"1": {"oauth2_install_params": {"scopes": ["bot"], "permissions": "0"}}}}, expected=400, code=50035)
    call("PATCH", f"/applications/{app_id}", owner, {"integration_types_config": {"2": {"oauth2_install_params": {"scopes": ["bot"], "permissions": "0"}}}}, expected=400, code=50035)
    call("PATCH", f"/applications/{app_id}", owner, {"integration_types_config": {"0": {"oauth2_install_params": {"scopes": [], "permissions": "0"}}}}, expected=400, code=50035)
    call("PATCH", f"/applications/{app_id}", owner, {"integration_types_config": {"0": {"oauth2_install_params": {"scopes": ["bot"], "permissions": "x"}}}}, expected=400, code=50035)

    # Official spec fields backed by 0081_application_spec_fields.sql.
    spec_fields = call("PATCH", f"/applications/{app_id}", owner, {"max_participants": 12, "role_connections_verification_url": "https://example.org/verify"})
    assert spec_fields["max_participants"] == 12 and spec_fields["role_connections_verification_url"] == "https://example.org/verify", spec_fields
    checks += 1
    call("PATCH", f"/applications/{app_id}", owner, {"role_connections_verification_url": "not a url"}, expected=400, code=50035)
    cleared_participants = call("PATCH", f"/applications/{app_id}", owner, {"max_participants": None})
    assert cleared_participants["max_participants"] is None, cleared_participants
    checks += 1

    # Enabling EMBEDDED provisions the embedded-activity row and the PRIMARY_ENTRY_POINT command.
    activity_app = call("POST", "/applications", owner, {"name": "ActivityApp-" + uuid4().hex[:8]})
    activity_flags = call("PATCH", f"/applications/{activity_app['id']}", owner, {"flags": (1 << 17) | (1 << 1)})
    assert activity_flags["flags"] & ((1 << 17) | (1 << 1)) == ((1 << 17) | (1 << 1)), activity_flags
    assert sql_scalar(datasource, f"SELECT COUNT(*) FROM dbo.embedded_activities WHERE application_id={activity_app['id']}") == "1"
    entry = sql_scalar(datasource, f"SELECT CONCAT(name,N'|',handler,N'|',type) FROM dbo.application_commands WHERE application_id={activity_app['id']} AND type=4")
    assert entry == "launch|2|4", entry
    checks += 1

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

    # --- official application store, attachment, role-connection metadata and SKU subscription routes ---
    png = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==")
    status, uploaded = multipart(origin, f"/applications/{app_id}/attachment", owner, "pixel.png", png)
    assert status == 200, (status, uploaded)
    attachment = uploaded["attachment"]
    assert attachment["filename"] == "pixel.png" and attachment["size"] == len(png), attachment
    assert attachment["content_type"] == "image/png" and attachment["width"] == 1 and attachment["height"] == 1, attachment
    assert attachment["url"] == attachment["proxy_url"] and f"/cdn/attachments/{app_id}/" in attachment["url"], attachment
    status, denied_upload = multipart(origin, f"/applications/{app_id}/attachment", outsider, "pixel.png", png)
    assert status == 400 and denied_upload["code"] == 20012, (status, denied_upload)
    checks += 1

    sku = "920000000000000001"
    sql(datasource, f"INSERT dbo.store_skus(id,application_id,type,name,slug) VALUES (N'{sku}',{app_id},8,N'Admission SKU',N'admission-sku');")
    granted = call("POST", f"/applications/{app_id}/entitlements", owner,
                   {"sku_id": sku, "owner_id": owner_id, "owner_type": 2})
    assert granted["sku_id"] == sku and granted["application_id"] == app_id and granted["user_id"] == owner_id, granted
    assert granted["guild_id"] is None and granted["type"] == 8 and granted["deleted"] is False and granted["consumed"] is False, granted
    entitlement_id = granted["id"]
    call("POST", f"/applications/{app_id}/entitlements", outsider,
         {"sku_id": sku, "owner_id": owner_id, "owner_type": 2}, expected=400, code=20012)
    call("POST", f"/applications/{app_id}/entitlements", owner,
         {"sku_id": "1", "owner_id": owner_id, "owner_type": 2}, expected=404, code=10027)
    call("POST", f"/applications/{app_id}/entitlements", owner,
         {"sku_id": sku, "owner_id": "999999999999999999", "owner_type": 2}, expected=404, code=10013)
    call("POST", f"/applications/{app_id}/entitlements", owner,
         {"sku_id": sku, "owner_id": owner_id, "owner_type": 3}, expected=400, code=50035)
    single = call("GET", f"/applications/{app_id}/entitlements/{entitlement_id}", owner)
    assert single == granted, (single, granted)
    call("GET", f"/applications/{app_id}/entitlements/999999999999999999", owner, expected=404, code=10004)
    call("POST", f"/applications/{app_id}/entitlements/{entitlement_id}/consume", owner, expected=204)
    consumed = call("GET", f"/applications/{app_id}/entitlements/{entitlement_id}", owner)
    assert consumed["consumed"] is True, consumed
    call("DELETE", f"/applications/{app_id}/entitlements/{entitlement_id}", owner, expected=204)
    call("GET", f"/applications/{app_id}/entitlements/{entitlement_id}", owner, expected=404, code=10004)
    call("DELETE", f"/applications/{app_id}/entitlements/{entitlement_id}", owner, expected=404, code=10004)

    assert call("GET", f"/applications/{app_id}/role-connections/metadata", owner) is None
    metadata = [
        {"type": 1, "key": "rank", "name": "Rank", "description": "Player rank",
         "name_localizations": {"fr": "Rang"}, "description_localizations": None},
        {"type": 7, "key": "verified", "name": "Verified", "description": "Is verified"},
    ]
    saved_metadata = call("PUT", f"/applications/{app_id}/role-connections/metadata", owner, metadata)
    assert saved_metadata[0]["key"] == "rank" and saved_metadata[0]["name_localizations"] == {"fr": "Rang"}, saved_metadata
    assert saved_metadata[0]["description_localizations"] is None and saved_metadata[1]["name_localizations"] is None, saved_metadata
    assert call("GET", f"/applications/{app_id}/role-connections/metadata", owner) == saved_metadata
    call("PUT", f"/applications/{app_id}/role-connections/metadata", outsider, metadata, expected=400, code=20012)
    call("PUT", f"/applications/{app_id}/role-connections/metadata", owner,
         [{"type": 1, "key": f"k{i}", "name": "N", "description": "D"} for i in range(6)], expected=400, code=50035)
    call("PUT", f"/applications/{app_id}/role-connections/metadata", owner,
         [{"type": 9, "key": "bad", "name": "N", "description": "D"}], expected=400, code=50035)
    call("PUT", f"/applications/{app_id}/role-connections/metadata", owner,
         [{"type": 1, "key": "", "name": "N", "description": "D"}], expected=400, code=50035)
    call("PUT", f"/applications/{app_id}/role-connections/metadata", owner,
         [{"type": 1, "key": "dup", "name": "N", "description": "D"},
          {"type": 1, "key": "dup", "name": "N", "description": "D"}], expected=400, code=50035)

    keys = call("GET", "/oauth2/keys")
    jwk = keys["keys"][0]
    assert jwk["kty"] == "EC" and jwk["crv"] == "P-521" and jwk["alg"] == "ES512" and jwk["use"] == "sig", jwk
    assert jwk["kid"] and jwk["x"] and jwk["y"] and "d" not in jwk, jwk
    role_token = "rc_" + uuid4().hex
    sql(datasource, f"""INSERT dbo.oauth2_tokens
        (id,user_id,application_id,authorization_id,scopes,access_token_hash,refresh_token_hash,code_hash,expires_at)
        VALUES (940000000000000003,{owner_id},{app_id},NULL,N'[' + CHAR(34) + N'role_connections.write' + CHAR(34) + N']',
        N'{token_hash(role_token)}',NULL,NULL,DATEADD(day,1,SYSUTCDATETIME()));""")
    role_path = f"/users/@me/applications/{app_id}/role-connection"
    assert call("GET", role_path, "Bearer " + role_token).get("metadata") == {}
    updated_connection = call("PUT", role_path, "Bearer " + role_token,
                              {"platform_name": "Admission", "platform_username": "owner", "metadata": {"rank": "gold"}})
    assert updated_connection["platform_name"] == "Admission" and updated_connection["metadata"] == {"rank": "gold"}, updated_connection
    assert call("GET", role_path, "Bearer " + role_token) == updated_connection
    call("PUT", role_path, "Bearer " + role_token, {"metadata": {str(i): "x" for i in range(6)}}, expected=400, code=50035)
    read_token = "rd_" + uuid4().hex
    sql(datasource, f"""INSERT dbo.oauth2_tokens
        (id,user_id,application_id,authorization_id,scopes,access_token_hash,refresh_token_hash,code_hash,expires_at)
        VALUES (940000000000000004,{owner_id},{app_id},NULL,N'[' + CHAR(34) + N'identify' + CHAR(34) + N']',
        N'{token_hash(read_token)}',NULL,NULL,DATEADD(day,1,SYSUTCDATETIME()));""")
    call("GET", role_path, "Bearer " + read_token, expected=403, code=50001)
    call("GET", role_path, expected=400, code=40001)
    call("DELETE", role_path, "Bearer " + role_token, expected=204)
    assert call("GET", role_path, "Bearer " + role_token).get("metadata") == {}

    # The spec marks attachment/entitlement reads, consume and delete as BotToken or OAuth2.
    oauth_entitlement = call("POST", f"/applications/{app_id}/entitlements", owner,
                             {"sku_id": sku, "owner_id": owner_id, "owner_type": 2})
    entitlement_token = "oe_" + uuid4().hex
    sql(datasource, f"""INSERT dbo.oauth2_tokens
        (id,user_id,application_id,authorization_id,scopes,access_token_hash,refresh_token_hash,code_hash,expires_at)
        VALUES (940000000000000005,{owner_id},{app_id},NULL,N'[' + CHAR(34) + N'applications.entitlements' + CHAR(34) + N']',
        N'{token_hash(entitlement_token)}',NULL,NULL,DATEADD(day,1,SYSUTCDATETIME()));""")
    entitlement_path = f"/applications/{app_id}/entitlements/{oauth_entitlement['id']}"
    assert call("GET", entitlement_path, "Bearer " + entitlement_token) == oauth_entitlement
    status, oauth_upload = multipart(origin, f"/applications/{app_id}/attachment", "Bearer " + entitlement_token, "oauth.png", png)
    assert status == 200 and oauth_upload["attachment"]["filename"] == "oauth.png", (status, oauth_upload)
    call("GET", entitlement_path, "Bearer " + read_token, expected=403, code=50001)
    other_app = call("POST", "/applications", owner, {"name": "OAuthOther" + uuid4().hex[:6]})["id"]
    mismatch_token = "om_" + uuid4().hex
    sql(datasource, f"""INSERT dbo.oauth2_tokens
        (id,user_id,application_id,authorization_id,scopes,access_token_hash,refresh_token_hash,code_hash,expires_at)
        VALUES (940000000000000006,{owner_id},{other_app},NULL,N'[' + CHAR(34) + N'applications.entitlements' + CHAR(34) + N']',
        N'{token_hash(mismatch_token)}',NULL,NULL,DATEADD(day,1,SYSUTCDATETIME()));""")
    call("GET", entitlement_path, "Bearer " + mismatch_token, expected=403, code=50001)
    call("POST", entitlement_path + "/consume", "Bearer " + entitlement_token, expected=204)
    call("DELETE", entitlement_path, "Bearer " + entitlement_token, expected=204)
    call("GET", entitlement_path, "Bearer " + entitlement_token, expected=404, code=10004)

    subscription_id = "930000000000000001"
    sql(datasource, f"""INSERT dbo.store_subscriptions
        (id,user_id,sku_ids,renewal_sku_ids,entitlement_ids,current_period_start,current_period_end,status,canceled_at,country)
        VALUES ({subscription_id},{owner_id},N'[' + CHAR(34) + N'{sku}' + CHAR(34) + N']',NULL,N'[]',SYSUTCDATETIME(),DATEADD(day,30,SYSUTCDATETIME()),0,NULL,N'US');""")
    subscriptions = call("GET", f"/skus/{sku}/subscriptions?user_id={owner_id}", owner)
    assert len(subscriptions) == 1 and subscriptions[0]["id"] == subscription_id, subscriptions
    assert subscriptions[0]["user_id"] == owner_id and subscriptions[0]["sku_ids"] == [sku], subscriptions[0]
    assert subscriptions[0]["renewal_sku_ids"] is None and subscriptions[0]["entitlement_ids"] == [], subscriptions[0]
    assert subscriptions[0]["status"] == 0 and subscriptions[0]["canceled_at"] is None and subscriptions[0]["country"] == "US", subscriptions[0]
    assert subscriptions[0]["current_period_start"].endswith("Z") and subscriptions[0]["current_period_end"].endswith("Z"), subscriptions[0]
    one_subscription = call("GET", f"/skus/{sku}/subscriptions/{subscription_id}?user_id={owner_id}", owner)
    assert one_subscription == subscriptions[0], (one_subscription, subscriptions[0])
    call("GET", f"/skus/1/subscriptions", owner, expected=404, code=10027)
    call("GET", f"/skus/{sku}/subscriptions/999999999999999999", owner, expected=404, code=10004)
    call("GET", f"/skus/{sku}/subscriptions?user_id=nope", owner, expected=400, code=50035)
    call("GET", f"/skus/{sku}/subscriptions?user_id={owner_id}", outsider, expected=400, code=20012)
    subscription_token = "os_" + uuid4().hex
    sql(datasource, f"""INSERT dbo.oauth2_tokens
        (id,user_id,application_id,authorization_id,scopes,access_token_hash,refresh_token_hash,code_hash,expires_at)
        VALUES (940000000000000007,{owner_id},{app_id},NULL,N'[' + CHAR(34) + N'applications.store.update' + CHAR(34) + N']',
        N'{token_hash(subscription_token)}',NULL,NULL,DATEADD(day,1,SYSUTCDATETIME()));""")
    assert call("GET", f"/skus/{sku}/subscriptions", "Bearer " + subscription_token) == subscriptions
    assert call("GET", f"/skus/{sku}/subscriptions/{subscription_id}", "Bearer " + subscription_token) == subscriptions[0]
    call("GET", f"/skus/{sku}/subscriptions?user_id=999999999999999999", "Bearer " + subscription_token, expected=403, code=50001)
    call("GET", f"/skus/{sku}/subscriptions", "Bearer " + read_token, expected=403, code=50001)

    call("DELETE", f"/guilds/{gid}", owner, expected=204)
    call("DELETE", f"/guilds/{bare_id}", owner, expected=204)
    call("DELETE", f"/guilds/{apply_id}", owner, expected=204)
    print(f"PASS: {checks} application-command, permission-overwrite, bot-provisioning, admission, store and role-connection checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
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
