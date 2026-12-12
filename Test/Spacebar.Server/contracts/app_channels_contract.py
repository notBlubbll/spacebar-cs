"""App-channel (GUILD_APP / embedded-applications) contract on a disposable LocalDB host.

Covers discord-oss e9d908f3 guild channel create/patch and
GET /guilds/:id/embedded-applications:

  - a type-21 channel accepts an installed, published application's id
  - application_id is stored and returned only for type 21; other types drop it
  - flag bit 30 (LIVING_ROOM_DISABLED) is rejected off a voice channel and kept on type 2
  - surface=1 lists installed published activities; every other surface is an empty list
  - the picker and channel create both require MANAGE_CHANNELS

Spins up its own SpacebarCheck<random> instance and never touches a shared database.
Run from the repo root after building:

  python Test/Spacebar.Server/app_channels_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
"""
import argparse
import os
import socket
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.request import urlopen
from uuid import uuid4

from accounts_apps_extra_contract import register
from calls_search_contract import http, sql, sql_scalar
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec

EMBEDDED = 1 << 17
ROOM_DISABLED = 1 << 30


def stored_application(datasource, channel_id):
    assert str(channel_id).isdigit(), channel_id
    value = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT application_id FROM dbo.channels WHERE id={channel_id}")
    if value is None:
        return None
    line = next((item.strip() for item in value.splitlines() if item.strip() and not item.strip().startswith("(")), "")
    return None if line == "" or line.upper() == "NULL" else line


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def expect_code(method, path, token, body, status, code):
        result = call(method, path, token, body, expected=status)
        assert result["code"] == code, (method, path, result)
        return result

    owner, owner_id, _ = register(origin, "AppChOwn")
    member, member_id, _ = register(origin, "AppChMem")
    outsider, outsider_id, _ = register(origin, "AppChOut")
    guild = call("POST", "/guilds", owner, {"name": "AppChannels"}, expected=201)
    gid = guild["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
    call("PUT", f"/guilds/{gid}/members/@me", member)

    def publish(label, install):
        app_id = call("POST", "/applications", owner, {"name": "AppCh" + label})["id"]
        call("POST", f"/applications/{app_id}/bot", owner, {})
        assert str(app_id).isdigit(), app_id
        sql(datasource, f"UPDATE dbo.applications SET flags=flags|{EMBEDDED} WHERE id={app_id};"
            f"INSERT dbo.embedded_activities(application_id,on_shelf) VALUES({app_id},1);")
        if install:
            granted = call("POST", f"/oauth2/authorize?client_id={app_id}&scope=bot", owner,
                           {"authorize": True, "guild_id": gid})
            assert granted["location"] == "/oauth2/authorized", granted
        return app_id

    installed = publish("Yes", True)
    absent = publish("No", False)
    unpublished = call("POST", "/applications", owner, {"name": "AppChDraft"})["id"]
    call("POST", f"/applications/{unpublished}/bot", owner, {})
    assert str(unpublished).isdigit()
    sql(datasource, f"UPDATE dbo.applications SET flags=flags|{EMBEDDED} WHERE id={unpublished};"
        f"INSERT dbo.embedded_activities(application_id,on_shelf) VALUES({unpublished},0);")
    call("POST", f"/oauth2/authorize?client_id={unpublished}&scope=bot", owner,
         {"authorize": True, "guild_id": gid})

    text = call("POST", f"/guilds/{gid}/channels", owner, {"name": "text", "type": 0}, expected=201)
    assert "application_id" not in text, text
    carried = call("POST", f"/guilds/{gid}/channels", owner,
                   {"name": "carry", "type": 0, "application_id": installed}, expected=201)
    assert "application_id" not in carried, carried
    assert stored_application(datasource, carried["id"]) is None, carried["id"]
    patched = call("PATCH", f"/channels/{carried['id']}", owner, {"application_id": installed})
    assert "application_id" not in patched and stored_application(datasource, carried["id"]) is None, patched

    rejected_flags = expect_code("POST", f"/guilds/{gid}/channels", owner, {"name": "badflags", "type": 0, "flags": ROOM_DISABLED}, 400, 50035)
    assert "flags" in rejected_flags["message"], rejected_flags
    voice = call("POST", f"/guilds/{gid}/channels", owner,
                 {"name": "living", "type": 2, "flags": ROOM_DISABLED}, expected=201)
    assert voice["flags"] & ROOM_DISABLED and "application_id" not in voice, voice
    expect_code("PATCH", f"/channels/{text['id']}", owner, {"flags": ROOM_DISABLED}, 400, 50035)

    for body in ({"name": "needs-app", "type": 21},
                 {"name": "stray-app", "type": 21, "application_id": absent},
                 {"name": "draft-app", "type": 21, "application_id": unpublished}):
        rejected_app = expect_code("POST", f"/guilds/{gid}/channels", owner, body, 400, 50035)
        assert "application_id" in rejected_app["message"], rejected_app
    app_channel = call("POST", f"/guilds/{gid}/channels", owner,
                       {"name": "activity", "type": 21, "application_id": installed}, expected=201)
    assert app_channel["type"] == 21 and app_channel["application_id"] == installed, app_channel
    assert stored_application(datasource, app_channel["id"]) == installed
    again = call("GET", f"/channels/{app_channel['id']}", owner)
    assert again["application_id"] == installed, again
    listed = call("GET", f"/guilds/{gid}/channels", owner)
    by_id = {row["id"]: row for row in listed}
    assert by_id[app_channel["id"]]["application_id"] == installed
    assert "application_id" not in by_id[text["id"]] and "application_id" not in by_id[voice["id"]]
    assert "application_id" not in by_id[carried["id"]]

    # Channel-list visibility: a VIEW_CHANNEL deny hides a channel from a member, and from a
    # DISCOVERABLE-guild lurker (@everyone permissions masked to VIEW|HISTORY). A non-member of a
    # guild that is not DISCOVERABLE is rejected.
    hidden_member = call("POST", f"/guilds/{gid}/channels", owner, {"name": "hidden-member", "type": 0}, expected=201)
    call("PATCH", f"/channels/{hidden_member['id']}", owner, {"permission_overwrites": [
        {"id": member_id, "type": 1, "allow": "0", "deny": "1024"}]})
    hidden_everyone = call("POST", f"/guilds/{gid}/channels", owner, {"name": "hidden-everyone", "type": 0}, expected=201)
    call("PATCH", f"/channels/{hidden_everyone['id']}", owner, {"permission_overwrites": [
        {"id": gid, "type": 0, "allow": "0", "deny": "1024"}]})
    # Upstream returns every non-thread channel (no VIEW filter) to a member and to a lurker.
    member_rows = call("GET", f"/guilds/{gid}/channels", member)
    member_ids = {row["id"] for row in member_rows}
    assert {text["id"], hidden_member["id"], hidden_everyone["id"]} <= member_ids, member_ids
    assert all(isinstance(row.get("permission_overwrites"), list) for row in member_rows), member_rows
    lurker_ids = {row["id"] for row in call("GET", f"/guilds/{gid}/channels", outsider)}
    assert {text["id"], hidden_everyone["id"]} <= lurker_ids, lurker_ids

    # --- Official channel permission reads (discord-api-spec) -------------------------------
    def stored_role_permissions(role_id):
        return int(sql_scalar(datasource, f"SET NOCOUNT ON; SELECT permissions FROM dbo.roles WHERE guild_id={gid} AND id={role_id}"))

    def overwrite(bits, allow, deny):
        # discord-oss channelPermission: (bits & ~deny) | (allow & ~ADMINISTRATOR)
        return (bits & ~deny) | (allow & ~8)

    def permission(method_path, token, expected=200):
        return int(call("GET", method_path, token, expected=expected)["permissions"])

    everyone_bits = stored_role_permissions(gid)
    perm_channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "perm", "type": 0}, expected=201)["id"]
    perm_role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "PermRole", "permissions": "68608"})["id"]
    role_bits = stored_role_permissions(perm_role)
    call("PUT", f"/guilds/{gid}/members/{member_id}/roles/{perm_role}", owner, expected=204)

    # Role view: the target role plus @everyone, no other roles and no member overwrite.
    expected_role = everyone_bits | role_bits
    actual_role = permission(f"/channels/{perm_channel}/permissions/role/{perm_role}", owner)
    assert actual_role == expected_role, (actual_role, expected_role, everyone_bits, role_bits)
    actual_explicit = permission(f"/channels/{perm_channel}/permissions/role/{perm_role}?implicit=false", owner)
    assert actual_explicit == expected_role, (actual_explicit, expected_role)
    # @everyone is addressed by the guild id.
    actual_everyone = permission(f"/channels/{perm_channel}/permissions/role/{gid}", owner)
    assert actual_everyone == everyone_bits, (actual_everyone, everyone_bits)

    role_allow, role_deny = 1 << 13, 1 << 11
    call("PUT", f"/channels/{perm_channel}/permissions/{perm_role}", owner,
         {"type": 0, "allow": str(role_allow), "deny": str(role_deny)}, expected=204)
    expected_role = overwrite(expected_role, role_allow, role_deny)
    assert permission(f"/channels/{perm_channel}/permissions/role/{perm_role}", owner) == expected_role

    member_allow, member_deny = 1 << 14, 1 << 16
    call("PUT", f"/channels/{perm_channel}/permissions/{member_id}", owner,
         {"type": 1, "allow": str(member_allow), "deny": str(member_deny)}, expected=204)
    expected_member = overwrite(expected_role, member_allow, member_deny)
    assert permission(f"/channels/{perm_channel}/permissions/member/{member_id}", owner) == expected_member
    # The member overwrite is invisible to the role view.
    assert permission(f"/channels/{perm_channel}/permissions/role/{perm_role}", owner) == expected_role
    # The guild owner is administrator: every defined bit, overwrites bypassed.
    assert permission(f"/channels/{perm_channel}/permissions/member/{owner_id}", owner) == (1 << 53) - 1

    # Threads compute against their parent's overwrites.
    perm_thread = call("POST", f"/channels/{perm_channel}/threads", owner, {"name": "perm-thread", "type": 11})["id"]
    assert permission(f"/channels/{perm_thread}/permissions/role/{perm_role}", owner) == expected_role
    assert permission(f"/channels/{perm_thread}/permissions/member/{member_id}", owner) == expected_member

    # implicit (default) masks other permissions when VIEW_CHANNEL is missing; implicit=false
    # returns the raw computed bitfield.
    masked = call("POST", f"/guilds/{gid}/channels", owner, {"name": "masked", "type": 0}, expected=201)["id"]
    call("PUT", f"/channels/{masked}/permissions/{gid}", owner,
         {"type": 0, "allow": str(1 << 11), "deny": str(1 << 10)}, expected=204)
    raw_masked = overwrite(everyone_bits | role_bits, 1 << 11, 1 << 10)
    assert raw_masked & (1 << 10) == 0 and raw_masked & (1 << 11) != 0
    assert permission(f"/channels/{masked}/permissions/member/{member_id}", owner) == 0
    assert permission(f"/channels/{masked}/permissions/member/{member_id}?implicit=false", owner) == raw_masked
    assert permission(f"/channels/{masked}/permissions/role/{perm_role}", owner) == 0
    assert permission(f"/channels/{masked}/permissions/role/{perm_role}?implicit=false", owner) == raw_masked

    # Bot subjects are exempt from implicit masking on the member route: the same masked
    # channel returns the raw bitfield for a bot member while a human member is masked to 0.
    perm_bot_id = call("POST", "/applications", owner, {"name": "AppChPermBot"})["id"]
    call("POST", f"/applications/{perm_bot_id}/bot", owner, {})
    granted_bot = call("POST", f"/oauth2/authorize?client_id={perm_bot_id}&scope=bot", owner,
                       {"authorize": True, "guild_id": gid})
    assert granted_bot["location"] == "/oauth2/authorized", granted_bot
    call("PUT", f"/guilds/{gid}/members/{perm_bot_id}/roles/{perm_role}", owner, expected=204)
    assert permission(f"/channels/{masked}/permissions/member/{perm_bot_id}?implicit=false", owner) == raw_masked
    assert permission(f"/channels/{masked}/permissions/member/{perm_bot_id}", owner) == raw_masked

    # Caller gating: VIEW_CHANNEL everywhere, CONNECT on voice/stage.
    voice = call("POST", f"/guilds/{gid}/channels", owner, {"name": "perm-voice", "type": 2}, expected=201)["id"]
    call("PUT", f"/channels/{voice}/permissions/{gid}", owner,
         {"type": 0, "allow": str(1 << 10), "deny": str(1 << 20)}, expected=204)
    expect_code("GET", f"/channels/{voice}/permissions/member/{member_id}", member, None, 403, 50013)
    expect_code("GET", f"/channels/{voice}/permissions/role/{perm_role}", member, None, 403, 50013)
    assert permission(f"/channels/{voice}/permissions/member/{member_id}", owner) >= 0
    expect_code("GET", f"/channels/{hidden_everyone['id']}/permissions/member/{member_id}", outsider, None, 403, 50001)
    expect_code("GET", f"/channels/{hidden_member['id']}/permissions/member/{member_id}", member, None, 403, 50001)

    # Error surface: unknown target member/role/channel, bad implicit, non-member target.
    expect_code("GET", f"/channels/{perm_channel}/permissions/member/999999999999999999", owner, None, 404, 10007)
    expect_code("GET", f"/channels/{perm_channel}/permissions/role/999999999999999999", owner, None, 404, 10011)
    expect_code("GET", f"/channels/999999999999999999/permissions/member/{member_id}", owner, None, 404, 10003)
    expect_code("GET", f"/channels/{perm_channel}/permissions/member/{member_id}?implicit=maybe", owner, None, 400, 50035)
    expect_code("GET", f"/channels/{perm_channel}/permissions/member/{outsider_id}", owner, None, 404, 10007)

    # DM/group-DM reads: recipients only, no roles to cascade, so the member route returns the
    # DM mask (group owner: every bit) and the role route has no role to resolve. The official
    # spec documents no visibility gate for these reads; the native viewer requirement (403
    # 50001 for a non-recipient caller) is kept deliberately and asserted here.
    dm_bits = ((1 << 10) | (1 << 16) | (1 << 4) | (1 << 6) | (1 << 9) | (1 << 11) | (1 << 14)
               | (1 << 15) | (1 << 17) | (1 << 18) | (1 << 20) | (1 << 21) | (1 << 51))
    all_bits = (1 << 53) - 1
    stranger, stranger_id, _ = register(origin, "AppChStr")
    dm_channel = call("POST", "/users/@me/channels", owner, {"recipients": [member_id]})["id"]
    assert permission(f"/channels/{dm_channel}/permissions/member/{member_id}", owner) == dm_bits
    assert permission(f"/channels/{dm_channel}/permissions/member/{member_id}?implicit=false", owner) == dm_bits
    assert permission(f"/channels/{dm_channel}/permissions/member/{owner_id}", member) == dm_bits
    expect_code("GET", f"/channels/{dm_channel}/permissions/member/{outsider_id}", owner, None, 404, 10007)
    expect_code("GET", f"/channels/{dm_channel}/permissions/member/{member_id}", stranger, None, 403, 50001)
    expect_code("GET", f"/channels/{dm_channel}/permissions/role/{gid}", owner, None, 404, 10011)
    expect_code("GET", f"/channels/{dm_channel}/permissions/role/{gid}", stranger, None, 403, 50001)

    group_perm = call("POST", "/users/@me/channels", owner, {"recipients": [member_id, outsider_id]})["id"]
    assert permission(f"/channels/{group_perm}/permissions/member/{owner_id}", owner) == all_bits
    assert permission(f"/channels/{group_perm}/permissions/member/{member_id}", owner) == dm_bits
    assert permission(f"/channels/{group_perm}/permissions/member/{member_id}", member) == dm_bits
    expect_code("GET", f"/channels/{group_perm}/permissions/member/{stranger_id}", owner, None, 404, 10007)
    expect_code("GET", f"/channels/{group_perm}/permissions/member/{member_id}", stranger, None, 403, 50001)
    expect_code("GET", f"/channels/{group_perm}/permissions/role/{gid}", owner, None, 404, 10011)

    category = call("POST", f"/guilds/{gid}/channels", owner, {"name": "cat", "type": 4}, expected=201)
    nested = call("POST", f"/guilds/{gid}/channels", owner, {"name": "nested", "type": 0, "parent_id": category["id"]}, expected=201)
    listed = {row["id"]: row for row in call("GET", f"/guilds/{gid}/channels", owner)}
    assert listed[nested["id"]]["parent_id"] == category["id"] and isinstance(listed[nested["id"]]["parent_id"], str), listed[nested["id"]]
    private_guild = call("POST", "/guilds", owner, {"name": "Private"}, expected=201)
    # Upstream EntityNotFound(Member) is surfaced as 404 UNKNOWN_MEMBER for a private-guild non-member.
    expect_code("GET", f"/guilds/{private_guild['id']}/channels", outsider, None, 404, 10007)

    # A known channel the caller cannot VIEW is MISSING_ACCESS (403 50001), not UNKNOWN_CHANNEL.
    expect_code("GET", f"/channels/{hidden_member['id']}", member, None, 403, 50001)
    expect_code("PATCH", f"/channels/{hidden_member['id']}", member, {"name": "nope"}, 403, 50001)
    expect_code("GET", "/channels/999999999999999999", owner, None, 404, 10003)
    private_channel = call("POST", f"/guilds/{private_guild['id']}/channels", owner, {"name": "secret", "type": 0}, expected=201)
    # A non-member of a non-discoverable guild is UNKNOWN_MEMBER, not MISSING_ACCESS.
    expect_code("GET", f"/channels/{private_channel['id']}", outsider, None, 404, 10007)

    # Channel-create type gates: 0/2/4/15/16 always, 5 needs NEWS, 13 needs COMMUNITY.
    gate_guild = call("POST", "/guilds", owner, {"name": "Gates"}, expected=201)["id"]
    def create_type(kind, expected=201):
        return call("POST", f"/guilds/{gate_guild}/channels", owner, {"name": f"t{kind}", "type": kind}, expected=expected)
    for kind in (0, 2, 4, 15, 16):
        create_type(kind)
    convertible = create_type(0)
    news_error = expect_code("POST", f"/guilds/{gate_guild}/channels", owner, {"name": "news", "type": 5}, 400, 50035)
    assert "type" in news_error["message"], news_error
    conversion_error = expect_code("PATCH", f"/channels/{convertible['id']}", owner, {"type": 5}, 400, 50035)
    assert "type" in conversion_error["message"], conversion_error
    stage_error = expect_code("POST", f"/guilds/{gate_guild}/channels", owner, {"name": "stage", "type": 13}, 400, 50035)
    assert "type" in stage_error["message"], stage_error
    call("PATCH", f"/guilds/{gate_guild}", owner, {"features": ["NEWS"]})
    create_type(5)
    assert call("PATCH", f"/channels/{convertible['id']}", owner, {"type": 5})["type"] == 5
    assert call("PATCH", f"/channels/{convertible['id']}", owner, {"type": 0})["type"] == 0
    expect_code("PATCH", f"/channels/{convertible['id']}", owner, {"type": 2}, 400, 50024)
    expect_code("POST", f"/guilds/{gate_guild}/channels", owner, {"name": "stage", "type": 13}, 400, 50035)
    call("PATCH", f"/guilds/{gate_guild}", owner, {"features": ["NEWS", "COMMUNITY"]})
    stage = create_type(13)

    # Stage-channel CONNECT (type 13), mirroring the voice caller gate above: the official spec
    # documents no gate for these reads, so the native visibility requirement is kept. A member
    # caller without CONNECT is refused on both reads; as a subject, implicit masking leaves
    # only VIEW_CHANNEL while implicit=false returns the raw bitfield.
    call("PATCH", f"/guilds/{gate_guild}", owner, {"features": ["NEWS", "COMMUNITY", "DISCOVERABLE"]})
    call("PUT", f"/guilds/{gate_guild}/members/@me", member)
    gate_everyone = int(sql_scalar(datasource, f"SET NOCOUNT ON; SELECT permissions FROM dbo.roles WHERE guild_id={gate_guild} AND id={gate_guild}"))
    call("PUT", f"/channels/{stage['id']}/permissions/{gate_guild}", owner,
         {"type": 0, "allow": str(1 << 10), "deny": str(1 << 20)}, expected=204)
    stage_raw = overwrite(gate_everyone, 1 << 10, 1 << 20)
    expect_code("GET", f"/channels/{stage['id']}/permissions/member/{member_id}", member, None, 403, 50013)
    expect_code("GET", f"/channels/{stage['id']}/permissions/role/{gate_guild}", member, None, 403, 50013)
    assert permission(f"/channels/{stage['id']}/permissions/member/{member_id}?implicit=false", owner) == stage_raw
    assert permission(f"/channels/{stage['id']}/permissions/member/{member_id}", owner) == stage_raw & (1 << 10)
    assert permission(f"/channels/{stage['id']}/permissions/role/{gate_guild}?implicit=false", owner) == stage_raw
    assert permission(f"/channels/{stage['id']}/permissions/role/{gate_guild}", owner) == stage_raw & (1 << 10)

    # Deleting a channel clears every guild pointer column that referenced it (0049 adds
    # safety_alerts_channel_id alongside the system/rules/public-updates/afk/widget columns).
    doomed = call("POST", f"/guilds/{gid}/channels", owner, {"name": "doomed", "type": 0}, expected=201)
    pointers = ["afk_channel_id", "system_channel_id", "rules_channel_id", "public_updates_channel_id",
                "widget_channel_id", "safety_alerts_channel_id"]
    sql(datasource, "UPDATE dbo.guilds SET " + ",".join(f"{column}={doomed['id']}" for column in pointers) + f" WHERE id={gid}")
    call("DELETE", f"/channels/{doomed['id']}", owner)
    assert sql_scalar(datasource, "SET NOCOUNT ON; SELECT CASE WHEN " +
        " AND ".join(f"{column} IS NULL" for column in pointers) +
        f" THEN 'cleared' ELSE 'stale' END FROM dbo.guilds WHERE id={gid}") == "cleared"

    # Group-DM icon upload runs through the shared image pipeline (handleFile) and is projected.
    group = call("POST", "/users/@me/channels", owner, {"recipients": [member_id, outsider_id]})
    icon = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="
    updated = call("PATCH", f"/channels/{group['id']}", owner, {"icon": icon})
    assert isinstance(updated["icon"], str) and len(updated["icon"]) == 32, updated
    assert call("GET", f"/channels/{group['id']}", owner)["icon"] == updated["icon"]
    assert call("PATCH", f"/channels/{group['id']}", owner, {"icon": None})["icon"] is None

    picker = f"/guilds/{gid}/embedded-applications"
    items = call("GET", picker + "?surface=1", owner)["items"]
    assert [item["application"]["id"] for item in items] == [installed], items
    assert items[0]["status"] == {"supported": True} and items[0]["application"]["embedded_surfaces"] == [0, 1], items[0]
    for surface in ("", "?surface=0", "?surface=01", "?surface=2", "?surface=1.0"):
        assert call("GET", picker + surface, owner)["items"] == [], surface
    expect_code("GET", picker + "?surface=1", member, None, 403, 50013)
    expect_code("GET", picker + "?surface=1", outsider, None, 404, 10007)
    expect_code("GET", picker + "?surface=1", None, None, 400, 40001)
    expect_code("POST", f"/guilds/{gid}/channels", member, {"name": "nope", "type": 0}, 403, 50013)
    # Contract validation answers a missing token before the guild handler's 401.
    expect_code("POST", f"/guilds/{gid}/channels", None, {"name": "nope", "type": 0}, 400, 40001)
    # GUILD_APP launches only its own application. A different embedded app is UNKNOWN_APPLICATION,
    # not CANNOT_EXECUTE_ON_THIS_CHANNEL_TYPE. The channel is voiceless, so a client session id is enough.
    expect_code("POST", f"/activities/{app_channel['id']}/{unpublished}", owner, {"session_id": "activity1"}, 404, 10002)
    launched = call("POST", f"/activities/{app_channel['id']}/{installed}", owner, {"session_id": "activity1"})
    assert launched["application_id"] == installed, launched
    print(f"PASS: {checks} app-channel HTTP checks")


@contextmanager
def disposable_host(dll):
    """Same SpacebarCheck<random> host as calls_search_contract.disposable_host, with a longer ready
    wait. The shared helper gives up at 60s; EF model warmup from this mapped drive can outlive that
    and the child has not flushed a single log line yet, so the failure looks empty."""
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-app-channels-") as directory:
        # Python's private DACL hides the directory from LocalDB's service account.
        subprocess.run(["icacls", directory, "/inheritance:e"], check=False, capture_output=True)
        subprocess.run(["sqllocaldb", "create", instance, "-s"], check=True)
        try:
            path = str(Path(directory)).replace("'", "''")
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                            f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                            f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');"], check=True)
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            key_path = Path(directory) / "instance.pem"
            key_path.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
                serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "ASPNETCORE_URLS": origin,
                "Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__Auth__PrivateKeyPath": str(key_path),
                "Spacebar__register__defaultRights": "875069521787905",
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            subprocess.run(["dotnet", str(dll), "--migrate"], check=True, env=env, cwd=directory)
            with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(
                    ["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                try:
                    deadline = time.monotonic() + 180
                    while True:
                        try:
                            with urlopen(origin + "/readyz", timeout=1) as resp:
                                if resp.status == 200:
                                    break
                        except OSError:
                            pass
                        if server.poll() is not None or time.monotonic() > deadline:
                            log.seek(0)
                            raise RuntimeError(f"Native host did not become ready (exit={server.poll()}):\n" + log.read()[-4000:])
                        time.sleep(0.25)
                    yield origin, datasource
                except BaseException:
                    log.seek(0)
                    print(log.read()[-4000:], file=sys.stderr)
                    raise
                finally:
                    server.terminate()
                    try:
                        server.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        server.kill()
                        server.wait()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            subprocess.run(["sqllocaldb", "delete", instance], check=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as host:
        contract(*host)
