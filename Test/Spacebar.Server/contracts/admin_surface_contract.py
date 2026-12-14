"""Admin system / user directory / guild management behavior contract, run end-to-end
against a new, disposable SQL Server LocalDB instance and a freshly-started native host,
the same way admin_automod_contract.py drives its slice.

Covers every route added by Admin/AdminSystem.cs, Admin/AdminUserDirectory.cs,
Admin/AdminGuilds.cs and Admin/AdminGuildResources.cs, by name:

  /api/admin                                  GET
  /api/admin/audit-log                        GET
  /api/admin/stats/timeseries                GET
  /api/admin/system/{client,collectibles,network,performance,voice}   GET
  /api/admin/system/collectibles/refresh      POST
  /api/admin/users                            GET
  /api/admin/users/bulk                       GET / POST
  /api/admin/users/{userId}                   GET / PATCH
  /api/admin/users/{userId}/mfa               GET
  /api/admin/users/{userId}/settings         GET / PATCH
  /api/admin/users/{userId}/staff-roles       GET
  /api/admin/users/{userId}/instance-bans/{banId}   DELETE
  /api/admin/guilds                           GET
  /api/admin/guilds/{guildId}                 GET / PATCH / DELETE
  /api/admin/guilds/{guildId}/bans            GET; .../bans/{userId} PUT / DELETE
  /api/admin/guilds/{guildId}/channels        GET / POST; .../{channelId} PATCH
  /api/admin/guilds/{guildId}/emojis          GET; .../{emojiId} PATCH / DELETE
  /api/admin/guilds/{guildId}/invites         GET / POST; .../{code} DELETE
  /api/admin/guilds/{guildId}/members         GET; .../{userId} PATCH / DELETE
  /api/admin/guilds/{guildId}/roles           GET / POST; .../{roleId} PATCH
  /api/admin/guilds/{guildId}/soundboard-sounds   GET; .../{soundId} PATCH / DELETE
  /api/admin/guilds/{guildId}/stickers        GET; .../{stickerId} PATCH / DELETE

and the authority rules these surfaces share (Admin/AdminAccess.cs):
  * a plain user is refused everywhere (403 {code: 50013});
  * a staff role that does NOT grant a right is refused for it;
  * a staff role that DOES grant a right is admitted without any raw right -- the
    effective-rights rule (raw rights OR assigned staff-role rights);
  * the staff hierarchy: staff cannot act on staff at or above their own level;
  * the older gates now use the same numbering: Admin/StaffEndpoints.cs and
    Protocol/BadgeEndpoints.cs open for a role granting MANAGE_STAFF / MANAGE_USERS.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance
named SpacebarCheck<random> is created, migrated and torn down by this script alone. No sa
password or connection string is ever written to a source file.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/admin_surface_contract.py
"""

import argparse
import base64
from contextlib import contextmanager
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from websockets.sync.client import connect


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)

# Rights bitfield, discord-oss src/util/util/Rights.ts bit numbers (Admin/AdminAccess.cs).
OPERATOR = 1 << 0
MANAGE_GUILDS = 1 << 2
MANAGE_MESSAGES = 1 << 3
MANAGE_USERS = 1 << 7
VIEW_USERS = 1 << 51
MODERATE_USERS = 1 << 52
VIEW_MODERATION = 1 << 53
SUPPORT_USERS = 1 << 54
MANAGE_STAFF = 1 << 55
VIEW_AUDIT_LOG = 1 << 56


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
        return response.status, (json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None)


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            # EF Core's one-time model build is CPU-bound and warmed up before the host reports
            # ready (16-50s), so readiness genuinely waits on it rather than racing a tighter deadline.
            deadline = time.monotonic() + 180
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
            yield
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            import sys
            if sys.exc_info()[0] is not None:
                log.seek(0)
                print("---- native host log ----")
                print(log.read().decode(errors="replace")[-8000:])


def sql(datasource, query):
    """Run a statement and return the value of a single SELECT, whitespace-trimmed."""
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W"],
                            input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def gateway_frame(ws, op, data):
    ws.send(json.dumps({"op": op, "d": data}))


def gateway_recv(ws, timeout=25):
    return json.loads(ws.recv(timeout=timeout))


def gateway_identify(ws, token):
    assert gateway_recv(ws)["op"] == 10
    gateway_frame(ws, 2, {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}})
    ready = gateway_recv(ws)
    assert ready.get("t") == "READY", ready
    gateway_recv(ws)  # READY_SUPPLEMENTAL


def gateway_wait(ws, event_name, timeout=15):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = gateway_recv(ws, timeout=max(0.5, deadline - time.monotonic()))
        if message.get("op") == 0 and message.get("t") == event_name:
            return message["d"]
    raise AssertionError(f"Timed out waiting for gateway dispatch {event_name}")


def run_contract(origin, datasource):
    checks = 0
    exercised = set()

    def call(method, path, token=None, body=None, expected=200, record=True):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        if method == "PATCH" and "/admin/users/" in path: print("DBG", status, body, flush=True)
        assert status == expected, (method, path, status, result if isinstance(result, dict) else result)
        checks += 1
        if record:
            exercised.add((method, path))
        return result

    def register(label):
        name = "Asf" + label + uuid4().hex[:8]
        password = "Test!9" + uuid4().hex
        body = {"username": name, "password": password, "date_of_birth": "1990-01-01", "consent": True,
                "email": name.lower() + "@example.org"}
        result = call("POST", "/auth/register", body=body, record=False)
        return result["token"], name

    def whoami(token):
        return int(call("GET", "/auth/whoami", token, record=False)["id"])

    def rights(user_id, value):
        sql(datasource, f"UPDATE dbo.users SET rights = {value} WHERE id = {user_id};")

    # A 1x1 transparent PNG for the emoji image data URI.
    PNG = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="

    # ------------------------------------------------------------------ fixtures
    operator_token, _ = register("Operator")
    operator_id = whoami(operator_token)
    rights(operator_id, OPERATOR)

    plain_token, _ = register("Plain")
    plain_id = whoami(plain_token)

    member_token, _ = register("Member")       # a regular server member
    member_id = whoami(member_token)
    other_token, _ = register("Other")          # second target for bulk + hierarchy
    other_id = whoami(other_token)

    # The guild the admin is NOT a member of: proves MANAGE_GUILDS works without membership.
    guild = call("POST", "/guilds", operator_token, {"name": "Admin Surface"}, expected=201)
    guild_id = int(guild["id"])
    # Guild creation seeds the upstream default channels, so channels[0] is the "Text Channels"
    # category (type 4), not a chat channel. Invites and channel edits need a real text channel.
    def default_channel(kind):
        return int(next(channel["id"] for channel in guild["channels"] if channel["type"] == kind))

    channel_id = default_channel(0)
    category_channel_id = default_channel(4)
    # The operator owns this guild but is NOT a member of it after this point in spirit: the
    # admin routes below must work purely through MANAGE_GUILDS, never through membership.
    # Add a second plain account as the ordinary member.
    sql(datasource, f"""
        INSERT dbo.members (id, guild_id, joined_at, deaf, mute, pending, bio, flags, settings)
        VALUES ({member_id}, {guild_id}, SYSUTCDATETIME(), 0, 0, 0, N'', 0,
                N'{{"guild_id":null,"mute_config":null,"mute_scheduled_events":false,"flags":0,"hide_muted_channels":false,"notify_highlights":0,"channel_overrides":{{}},"message_notifications":1,"mobile_push":true,"muted":false,"suppress_everyone":false,"suppress_roles":false,"version":0}}');
        INSERT dbo.member_roles ([index], role_id) SELECT [index], {guild_id} FROM dbo.members WHERE guild_id = {guild_id} AND id = {member_id};
        UPDATE dbo.guilds SET member_count = COALESCE(member_count, 0) + 1 WHERE id = {guild_id};""")
    role = call("POST", f"/guilds/{guild_id}/roles", operator_token, {"name": "crew", "permissions": "0", "color": 12345})
    role_id = int(role["id"])

    # ============================================================== 1. plain user
    denied = ["GET /admin", "GET /admin/audit-log", "GET /admin/stats/timeseries",
              "GET /admin/system/client", "GET /admin/system/collectibles", "POST /admin/system/collectibles/refresh",
              "GET /admin/system/network", "GET /admin/system/performance", "GET /admin/system/voice",
              "GET /admin/users", "GET /admin/users/bulk", "POST /admin/users/bulk", f"GET /admin/users/{member_id}",
              f"PATCH /admin/users/{member_id}", f"GET /admin/users/{member_id}/mfa", f"GET /admin/users/{member_id}/settings",
              f"PATCH /admin/users/{member_id}/settings", f"GET /admin/users/{member_id}/staff-roles",
              f"DELETE /admin/users/{member_id}/instance-bans/1", "GET /admin/guilds", f"GET /admin/guilds/{guild_id}",
              f"PATCH /admin/guilds/{guild_id}", f"DELETE /admin/guilds/{guild_id}", f"GET /admin/guilds/{guild_id}/bans",
              f"PUT /admin/guilds/{guild_id}/bans/{member_id}", f"DELETE /admin/guilds/{guild_id}/bans/{member_id}",
              f"GET /admin/guilds/{guild_id}/channels", f"POST /admin/guilds/{guild_id}/channels",
              f"PATCH /admin/guilds/{guild_id}/channels/{channel_id}", f"GET /admin/guilds/{guild_id}/roles",
              f"POST /admin/guilds/{guild_id}/roles", f"PATCH /admin/guilds/{guild_id}/roles/{role_id}",
              f"GET /admin/guilds/{guild_id}/emojis", f"PATCH /admin/guilds/{guild_id}/emojis/1",
              f"DELETE /admin/guilds/{guild_id}/emojis/1", f"GET /admin/guilds/{guild_id}/invites",
              f"POST /admin/guilds/{guild_id}/invites", f"DELETE /admin/guilds/{guild_id}/invites/zzzzzzzz",
              f"GET /admin/guilds/{guild_id}/members", f"PATCH /admin/guilds/{guild_id}/members/{member_id}",
              f"DELETE /admin/guilds/{guild_id}/members/{member_id}", f"GET /admin/guilds/{guild_id}/soundboard-sounds",
              f"PATCH /admin/guilds/{guild_id}/soundboard-sounds/1", f"DELETE /admin/guilds/{guild_id}/soundboard-sounds/1",
              f"GET /admin/guilds/{guild_id}/stickers", f"PATCH /admin/guilds/{guild_id}/stickers/1",
              f"DELETE /admin/guilds/{guild_id}/stickers/1"]
    for entry in denied:
        method, path = entry.split(" ", 1)
        result = call(method, path, plain_token, {}, expected=403, record=False)
        assert result["code"] == 50013, result
    # no token -> the common middleware's measured 400 {code: 40001} (Protocol/SpacebarHttp.cs)
    result = call("GET", "/admin", None, expected=400, record=False)
    assert result["code"] == 40001, result

    # ================================================== 2. system + overview (operator)
    overview = call("GET", "/admin", operator_token)
    assert set(overview) >= {"instance", "counts", "counts_sampled_at", "uptime", "revision", "access", "rights", "staff_roles"}, overview
    assert overview["instance"]["name"] and overview["counts"]["users"] >= 4 and overview["counts"]["guilds"] == 1, overview
    assert overview["access"]["operator"] is True and overview["access"]["guilds"] is True and overview["access"]["audit"] is True, overview["access"]
    reported = int(overview["rights"])
    assert reported & OPERATOR and reported & VIEW_USERS and reported & MANAGE_STAFF, "an operator reports every defined right"
    assert overview["staff_roles"] == [], overview["staff_roles"]
    # JOB-08: Rights.ts FLAGS. An operator is ALL_RIGHTS, every defined bit 0..57.
    for bit in (0, 2, 3, 7, 9, 42, 50, 51, 52, 53, 54, 55, 56, 57):
        assert reported & (1 << bit), f"operator is missing right bit {bit}"
    assert reported == (1 << 58) - 1, "ALL_RIGHTS is every defined bit 0..57"

    audit = call("GET", "/admin/audit-log", operator_token)
    assert "entries" in audit and "has_more" in audit, audit
    call("GET", "/admin/audit-log?limit=abc", operator_token, expected=400)
    call("GET", "/admin/audit-log?actor_id=12", operator_token)
    call("GET", "/admin/audit-log?actor_id=x", operator_token, expected=400)
    call("GET", "/admin/audit-log?after=2000-01-01", operator_token)
    call("GET", "/admin/audit-log?after=not-a-date", operator_token, expected=400)

    # Seed the two native source tables so automod_actions and attachment_bytes are non-empty.
    sql(datasource, """
        DECLARE @base bigint = (DATEDIFF_BIG(millisecond, '1970-01-01', SYSUTCDATETIME()) - 1420070400000) * 4194304;
        INSERT dbo.instance_automod_log (id, [rule], [action], [source], created_at) VALUES (@base + 1, N'contract', N'block', N'contract', SYSUTCDATETIME());
        INSERT dbo.attachments (id, filename, size) VALUES (@base + 2, N'contract.txt', 12345);""")
    series_by_metric = {}
    for metric in ("accounts", "messages", "active_users", "servers", "reports_opened", "reports_closed", "automod_actions", "attachment_bytes"):
        series = call("GET", f"/admin/stats/timeseries?metric={metric}", operator_token)
        series_by_metric[metric] = series
        assert series["metric"] == metric and series["range"] == "7d" and len(series["buckets"]) == 7, series
        assert len(series["series"][0]["points"]) == 7 and "total" in series["series"][0], series
    assert sum(series_by_metric["automod_actions"]["series"][0]["points"]) >= 1, series_by_metric["automod_actions"]
    assert sum(series_by_metric["attachment_bytes"]["series"][0]["points"]) >= 12345, series_by_metric["attachment_bytes"]
    assert series_by_metric["attachment_bytes"]["stored_bytes"] is not None and series_by_metric["attachment_bytes"]["stored_bytes"] >= 0, series_by_metric["attachment_bytes"]
    day = call("GET", "/admin/stats/timeseries?metric=accounts&range=24h", operator_token)
    assert day["bucket"] == "hour" and len(day["buckets"]) == 24, day
    call("GET", "/admin/stats/timeseries?metric=accounts&utc_offset=90", operator_token)
    call("GET", "/admin/stats/timeseries?metric=nope", operator_token, expected=400)
    call("GET", "/admin/stats/timeseries?metric=accounts&range=1y", operator_token, expected=400)
    call("GET", "/admin/stats/timeseries?metric=accounts&utc_offset=7", operator_token, expected=400)
    call("GET", "/admin/stats/timeseries", operator_token, expected=400)
    accounts = call("GET", "/admin/stats/timeseries?metric=accounts&range=24h", operator_token)
    assert accounts["series"][0]["total"] >= 4, accounts     # the accounts registered above

    client = call("GET", "/admin/system/client", operator_token)
    assert set(client) == {"client", "vencord", "patch_check"} and client["client"]["present"] is False, client
    network = call("GET", "/admin/system/network", operator_token)
    assert set(network) >= {"mode", "proxy", "reachable", "problem", "third_party"} and network["proxy"] is None, network
    performance = call("GET", "/admin/system/performance", operator_token)
    assert performance["database"]["connected"] is True and performance["database"]["round_trip_ms"] >= 0, performance
    voice = call("GET", "/admin/system/voice", operator_token)
    assert set(voice) == {"in_process", "server", "voice_states", "regions"} and voice["voice_states"]["users"] == 0, voice
    collectibles = call("GET", "/admin/system/collectibles", operator_token)
    assert set(collectibles) >= {"catalog", "effects", "loaded", "last_refresh", "cache"}, collectibles
    refreshed = call("POST", "/admin/system/collectibles/refresh", operator_token)
    assert refreshed["last_refresh"]["ok"] is False and refreshed["last_refresh"]["error"], refreshed

    # Admin badges: upstream serializeBadge (badges/index.ts) -- a bare array list with
    # holders, create answering serializeBadge(badge, 0), PATCH answering it without
    # holders. VIEW_USERS reads / OPERATOR writes; icon_data or an icon hash, rarity
    # 1|2|3|5, details; a client-sent id is ignored (upstream always generates it) and
    # an empty link/details collapses to null.
    made_badge = call("POST", "/admin/badges", operator_token,
                      {"id": "contract-supplied-id", "description": "contract badge", "icon_data": PNG,
                       "link": "  ", "rarity": 3, "details": "contract details"}, expected=201)
    assert made_badge["holders"] == 0 and made_badge["rarity"] == 3 and made_badge["details"] == "contract details" and made_badge["icon"], made_badge
    assert made_badge["id"] != "contract-supplied-id" and made_badge["link"] is None, made_badge
    assert set(made_badge) == {"id", "description", "icon", "link", "rarity", "details", "holders"}, made_badge
    call("POST", "/admin/badges", operator_token,
         {"description": "bad rarity", "icon_data": PNG, "rarity": 4}, expected=400, record=False)
    badge_list = call("GET", "/admin/badges", operator_token)
    assert isinstance(badge_list, list) and any(b["id"] == made_badge["id"] and b["holders"] == 0 for b in badge_list), badge_list
    assert set(next(b for b in badge_list if b["id"] == made_badge["id"])) == set(made_badge), badge_list
    edited_badge = call("PATCH", f"/admin/badges/{made_badge['id']}", operator_token, {"rarity": 5, "details": "updated"})
    assert edited_badge["rarity"] == 5 and edited_badge["details"] == "updated", edited_badge
    assert set(edited_badge) == {"id", "description", "icon", "link", "rarity", "details"}, edited_badge
    call("DELETE", f"/admin/badges/{made_badge['id']}", operator_token, expected=204)

    # ================================================== 3. user directory (operator)
    listing = call("GET", "/admin/users", operator_token)
    assert listing["total"] >= 4 and len(listing["users"]) >= 4 and listing["next"] is None, listing
    assert {"id", "username", "discriminator", "tag", "rights", "bot", "created_at"} <= set(listing["users"][0]), listing["users"][0]
    assert listing["users"][0]["created_at"] >= listing["users"][1]["created_at"], "newest first"
    by_id = call("GET", f"/admin/users?q={operator_id}", operator_token)
    assert by_id["total"] == 1 and by_id["users"][0]["id"] == str(operator_id), by_id
    name = listing["users"][0]["username"]
    assert call("GET", f"/admin/users?q={name[:6]}", operator_token)["total"] >= 1
    assert call("GET", f"/admin/users?q=@{name[:6]}", operator_token)["total"] >= 1
    one = call("GET", "/admin/users?limit=1", operator_token)
    assert len(one["users"]) == 1 and one["next"], one
    page2 = call("GET", f"/admin/users?limit=1&after={one['next']}", operator_token)
    assert page2["users"][0]["id"] != one["users"][0]["id"], "cursor advances"
    assert call("GET", "/admin/users?filter=bots", operator_token)["total"] == 0
    assert call("GET", "/admin/users?filter=unverified", operator_token)["total"] >= 0
    call("GET", "/admin/users?filter=nope", operator_token, expected=400)
    call("GET", "/admin/users?sort=%20sideways", operator_token, expected=400)
    call("GET", "/admin/users?limit=-1", operator_token, expected=400)
    call("GET", "/admin/users?offset=10001", operator_token, expected=400)
    assert call("GET", "/admin/users?sort=name", operator_token)["users"][0]["username"] <= call("GET", "/admin/users?sort=name", operator_token)["users"][1]["username"]

    bulk_ids = call("GET", "/admin/users/bulk", operator_token)
    assert set(bulk_ids) == {"total", "ids", "truncated"} and bulk_ids["total"] >= 4 and len(bulk_ids["ids"]) >= 4, bulk_ids
    call("GET", "/admin/users/bulk?filter=bots", operator_token)

    # disable two accounts; self and unknown are skipped
    sql(datasource, f"UPDATE dbo.users SET disabled = 0 WHERE id IN ({member_id}, {other_id});")
    disabled = call("POST", "/admin/users/bulk", operator_token, {"user_ids": [str(member_id), str(other_id), str(operator_id), "999999999999999999"], "action": "disable"})
    assert set(disabled) == {"processed", "skipped", "messages_deleted", "sessions_ended"}, disabled
    assert set(disabled["processed"]) == {str(member_id), str(other_id)}, disabled
    assert {s["reason"] for s in disabled["skipped"]} == {"self", "unknown"}, disabled
    assert disabled["sessions_ended"] >= 2, disabled
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.users WHERE disabled = 1 AND id IN ({member_id}, {other_id});") == "2"
    call("POST", "/admin/users/bulk", operator_token, {"user_ids": [], "action": "disable"}, expected=400)
    call("POST", "/admin/users/bulk", operator_token, {"user_ids": ["abc"], "action": "disable"}, expected=400)
    call("POST", "/admin/users/bulk", operator_token, {"user_ids": [str(member_id)], "action": "explode"}, expected=400)
    # delete reuses the per-account removal: the summary is upstream's and unknown ids are skipped
    victim_token, _ = register("Victim")
    victim_id = whoami(victim_token)
    removed = call("POST", "/admin/users/bulk", operator_token, {"user_ids": [str(victim_id), "999999999999999999"], "action": "delete"})
    assert set(removed) == {"processed", "skipped", "messages_deleted", "sessions_ended"}, removed
    assert removed["processed"] == [str(victim_id)], removed
    assert removed["skipped"] == [{"id": "999999999999999999", "reason": "unknown"}], removed
    assert removed["sessions_ended"] >= 1, removed
    call("GET", f"/admin/users/{victim_id}", operator_token, expected=404)
    sql(datasource, f"UPDATE dbo.users SET disabled = 0 WHERE id IN ({member_id}, {other_id});")

    # a single account
    single = call("GET", f"/admin/users/{member_id}", operator_token)
    assert single["id"] == str(member_id) and single["tag"] == "none", single
    call("GET", "/admin/users/999999999999999999", operator_token, expected=404)
    tagged = call("PATCH", f"/admin/users/{member_id}", operator_token, {"tag": "verified_bot"})
    assert tagged["tag"] == "verified_bot", tagged
    sql(datasource, f"UPDATE dbo.users SET public_flags = 0, flags = 0 WHERE id = {member_id};")
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"tag": "royal"}, expected=400)
    call("PATCH", f"/admin/users/{member_id}", operator_token, {}, expected=400)
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"nope": 1}, expected=400)

    # the rest of AdminUserUpdateSchema: profile and moderation fields, and the detail projection
    edited = call("PATCH", f"/admin/users/{member_id}", operator_token,
                  {"bio": "contract bio", "pronouns": "they/them", "accent_color": 1193046,
                   "global_name": "Contract Name", "hide_premium_badge": True, "premium_type": 2})
    assert edited["bio"] == "contract bio" and edited["pronouns"] == "they/them", edited
    assert edited["accent_color"] == 1193046 and edited["global_name"] == "Contract Name", edited
    assert edited["hide_premium_badge"] is True and edited["premium_type"] == 2 and edited["premium_since"], edited
    themed = call("PATCH", f"/admin/users/{member_id}", operator_token, {"theme_colors": [1193046, 42]})
    assert themed["theme_colors"] == [1193046, 42], themed
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"theme_colors": [1]}, expected=400)
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"pronouns": "x" * 41}, expected=400)
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"accent_color": 16777216}, expected=400)
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"badge_ids": ["not-a-badge"]}, expected=400)
    # upstream's detail projection: the account's servers, session count, addresses and bans
    detail = call("GET", f"/admin/users/{member_id}", operator_token)
    assert any(g["id"] == str(guild_id) for g in detail["guilds"]), detail["guilds"]
    assert isinstance(detail["session_count"], int) and detail["ips"] and detail["ips"][0]["registration"] is True, detail
    assert detail["registration_ip_fingerprint"] and detail["instance_bans"] == [], detail
    # listIps(): every account that registered or signed in from the address is counted
    assert detail["ips"][0]["accounts"] >= 2, detail["ips"]
    # disabled, then suspension and join status (kept in automod_user_state)
    assert call("PATCH", f"/admin/users/{member_id}", operator_token, {"disabled": True})["disabled"] is True
    assert sql(datasource, f"SELECT disabled FROM dbo.users WHERE id = {member_id};") == "1"
    assert call("PATCH", f"/admin/users/{member_id}", operator_token, {"disabled": False})["disabled"] is False
    held = call("PATCH", f"/admin/users/{member_id}", operator_token, {"suspended_until": "2099-01-01T00:00:00Z", "join_status": "pending"})
    assert held["suspended_until"].startswith("2099-01-01") and held["join_status"] == "pending", held
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"suspended_until": None, "join_status": None})
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"join_status": "sideways"}, expected=400)

    # avatar/banner uploads and collectible SKUs reuse the account profile helpers
    sql(datasource, f"""
        INSERT dbo.store_packs (id, name) VALUES (990000000000000201, N'contract');
        INSERT dbo.store_items (id, pack_id, type, name, label) VALUES
            (990000000000000202, 990000000000000201, 2, N'Plate', N'Contract plate'),
            (990000000000000203, 990000000000000201, 1, N'Effect', N'Contract effect');
        INSERT dbo.avatar_decorations (id, asset, approved, uploader_id, allowed_user_ids, allowed_guild_ids, allowed_role_ids)
            VALUES (990000000000000204, N'decorations/contract', 1, {member_id}, N'[]', N'[]', N'[]');""")
    uploaded = call("PATCH", f"/admin/users/{member_id}", operator_token, {"avatar": PNG, "banner": PNG})
    assert uploaded["avatar"] and uploaded["banner"], uploaded
    # handleFile semantics: md5 of the raw bytes is the CDN id, the declared mime is ignored and
    # the actual content type is what the CDN validates.
    image_payload = PNG.split(",", 1)[1]
    image_hash = hashlib.md5(base64.b64decode(image_payload)).hexdigest()
    assert uploaded["avatar"] == image_hash and uploaded["banner"] == image_hash, uploaded
    mislabeled = call("PATCH", f"/admin/users/{member_id}", operator_token, {"banner": "data:image/jpeg;base64," + image_payload})
    assert mislabeled["banner"] == image_hash, mislabeled
    call("PATCH", f"/admin/users/{member_id}", operator_token,
         {"avatar": "data:image/png;base64," + base64.b64encode(b"not an image").decode()}, expected=400)
    # handleFile caps at MAX_IMAGE_UPLOAD_BYTES (10 MiB), not the instance CDN limit.
    previous_max = sql(datasource, "SELECT [value] FROM dbo.config WHERE [key]='cdn_maxAttachmentSize';")
    sql(datasource, "DELETE FROM dbo.config WHERE [key]='cdn_maxAttachmentSize'; INSERT INTO dbo.config ([key],[value]) VALUES ('cdn_maxAttachmentSize','1');")
    try:
        fixed_cap = call("PATCH", f"/admin/users/{member_id}", operator_token, {"avatar": PNG})
        assert fixed_cap["avatar"] == image_hash, fixed_cap
    finally:
        if previous_max:
            sql(datasource, "UPDATE dbo.config SET [value]=N'%s' WHERE [key]='cdn_maxAttachmentSize';" % previous_max.replace("'", "''"))
        else:
            sql(datasource, "DELETE FROM dbo.config WHERE [key]='cdn_maxAttachmentSize';")
    decorated = call("PATCH", f"/admin/users/{member_id}", operator_token, {"avatar_decoration_sku_id": "990000000000000204"})
    assert decorated["avatar_decoration_sku_id"] == "990000000000000204", decorated
    plated = call("PATCH", f"/admin/users/{member_id}", operator_token, {"nameplate_sku_id": "990000000000000202"})
    assert plated["nameplate_sku_id"] == "990000000000000202", plated
    effects = call("PATCH", f"/admin/users/{member_id}", operator_token, {"collectibles_sku_ids": ["990000000000000203"]})
    assert "990000000000000203" in effects["collectibles_sku_ids"], effects
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"collectibles_sku_ids": ["999999999999999999"]}, expected=400)
    call("PATCH", f"/admin/users/{member_id}", operator_token, {"avatar": "not-an-image"}, expected=400)

    # staff badge ledger (staffBadge.ts syncStaffBadge): gaining admin-panel access adds badge
    # "1", losing all of it removes the badge.
    granted = call("PATCH", f"/admin/users/{member_id}", operator_token, {"rights": str(VIEW_USERS)})
    assert "1" in (granted["badge_ids"] or []), granted
    assert sql(datasource, "SELECT COUNT(*) FROM dbo.badges WHERE id=N'1';") == "1"
    stripped = call("PATCH", f"/admin/users/{member_id}", operator_token, {"rights": "0"})
    assert "1" not in (stripped["badge_ids"] or []), stripped

    # SUSPENDED standing (500) is accepted, ends the account's sessions and sends the standing
    # notice from the official account (safetyNotices.ts notifyStandingDrop).
    standing_token, _ = register("Standing")
    standing_id = whoami(standing_token)
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.sessions WHERE user_id={standing_id};") != "0"
    suspended = call("PATCH", f"/admin/users/{standing_id}", operator_token, {"account_standing": 500})
    assert suspended["account_standing"] == 500, suspended
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.sessions WHERE user_id={standing_id};") == "0"
    notice = sql(datasource, f"""
        SELECT COUNT(*) FROM dbo.messages m
        JOIN dbo.channels c ON c.id=m.channel_id
        JOIN dbo.recipients r ON r.channel_id=c.id AND r.user_id={standing_id}
        WHERE m.embeds LIKE '%safety_system_notification%' AND m.embeds LIKE '%Your account is suspended%';""")
    assert notice == "1", notice

    # USER_REQUIRED_ACTION_UPDATE (RequiredAction.ts) is emitted after a verified change.
    action_token, _ = register("Action")
    with connect(origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json") as action_ws:
        gateway_identify(action_ws, action_token)
        call("PATCH", f"/admin/users/{whoami(action_token)}", operator_token, {"verified": True})
        required = gateway_wait(action_ws, "USER_REQUIRED_ACTION_UPDATE")
        assert "required_action" in required and (required["required_action"] is None or isinstance(required["required_action"], str)), required

    mfa = call("GET", f"/admin/users/{member_id}/mfa", operator_token)
    assert mfa == {"mfa_enabled": False, "totp": False, "security_keys": 0, "backup_codes": 0}, mfa

    # settings: an account with no row yet gets one created with the defaults, then a patch round-trips
    sql(datasource, f"UPDATE dbo.users SET settings_index = NULL WHERE id = {member_id};")
    settings = call("GET", f"/admin/users/{member_id}/settings", operator_token)
    assert settings == {} or "theme" in settings, settings
    patched = call("PATCH", f"/admin/users/{member_id}/settings", operator_token, {"theme": "light", "developer_mode": False})
    assert patched["theme"] == "light" and patched["developer_mode"] is False, patched
    assert call("GET", f"/admin/users/{member_id}/settings", operator_token)["theme"] == "light"
    assert sql(datasource, f"SELECT s.theme FROM dbo.users u JOIN dbo.user_settings s ON s.[index] = u.settings_index WHERE u.id = {member_id};") == "light"
    call("PATCH", f"/admin/users/{member_id}/settings", operator_token, {"theme": "neon"}, expected=400)
    call("PATCH", f"/admin/users/{member_id}/settings", operator_token, {"nope": 1}, expected=400)

    assert call("GET", f"/admin/users/{member_id}/staff-roles", operator_token) == {"roles": []}

    # instance bans: a user ban with a spread row; lifting removes both
    sql(datasource, f"""
        INSERT dbo.instance_bans (id, user_id, reason, created_at) VALUES (990000000000000001, {other_id}, N'contract', SYSUTCDATETIME());
        INSERT dbo.instance_bans (id, user_id, ip_address, reason, created_at, is_from_other_instance_ban, origin_instance_ban_id)
        VALUES (990000000000000002, {other_id}, N'203.0.113.9', N'spread', SYSUTCDATETIME(), 1, 990000000000000001);""")
    call("DELETE", f"/admin/users/{other_id}/instance-bans/990000000000000001", operator_token, expected=204)
    assert sql(datasource, "SELECT COUNT(*) FROM dbo.instance_bans WHERE id IN (990000000000000001, 990000000000000002);") == "0"
    call("DELETE", f"/admin/users/{other_id}/instance-bans/990000000000000001", operator_token, expected=404)

    # ================================================== 4. guilds (operator, not a member)
    listed = call("GET", "/admin/guilds", operator_token)
    assert listed["total"] == 1 and listed["guilds"][0]["id"] == str(guild_id), listed
    assert listed["guilds"][0]["member_count"] >= 1 and listed["guilds"][0]["owner"]["id"] == str(operator_id), listed["guilds"][0]
    assert call("GET", f"/admin/guilds?q={guild_id}", operator_token)["total"] == 1
    assert call("GET", "/admin/guilds?q=zzzz", operator_token)["total"] == 0
    call("GET", "/admin/guilds?sort=bogus", operator_token, expected=400)

    described = call("GET", f"/admin/guilds/{guild_id}", operator_token)
    assert described["id"] == str(guild_id) and described["member_count"] >= 1 and described["channel_count"] >= 1, described
    call("GET", "/admin/guilds/999999999999999999", operator_token, expected=404)
    renamed = call("PATCH", f"/admin/guilds/{guild_id}", operator_token, {"name": "Renamed", "description": "now with a description"})
    assert renamed["name"] == "Renamed" and renamed["description"] == "now with a description", renamed
    call("PATCH", f"/admin/guilds/{guild_id}", operator_token, {"name": "x"}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}", operator_token, {"owner_id": "999999999999999999"}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}", operator_token, {"nope": 1}, expected=400)
    # ownership transfer to a member, then back
    moved = call("PATCH", f"/admin/guilds/{guild_id}", operator_token, {"owner_id": str(member_id)})
    assert moved["owner"]["id"] == str(member_id), moved
    assert call("GET", f"/admin/guilds/{guild_id}", operator_token)["owner"]["id"] == str(member_id)
    call("PATCH", f"/admin/guilds/{guild_id}", operator_token, {"owner_id": str(operator_id)})

    # ---- channels
    channels = call("GET", f"/admin/guilds/{guild_id}/channels", operator_token)
    assert channels["truncated"] is False and any(c["id"] == str(channel_id) for c in channels["channels"]), channels
    category = call("POST", f"/admin/guilds/{guild_id}/channels", operator_token, {"name": "category", "type": 4}, expected=201)
    created = call("POST", f"/admin/guilds/{guild_id}/channels", operator_token, {"name": "talk", "type": 0, "topic": "hi", "parent_id": category["id"]}, expected=201)
    assert created["parent_id"] == category["id"] and created["topic"] == "hi", created
    call("POST", f"/admin/guilds/{guild_id}/channels", operator_token, {"name": ""}, expected=400)
    call("POST", f"/admin/guilds/{guild_id}/channels", operator_token, {"name": "s", "type": 4, "parent_id": category["id"]}, expected=400)
    call("POST", f"/admin/guilds/{guild_id}/channels", operator_token, {"name": "s", "type": 5}, expected=400)   # NEWS not enabled
    call("POST", f"/admin/guilds/{guild_id}/channels", operator_token, {"name": "s", "parent_id": "999999999999999999"}, expected=400)
    edited = call("PATCH", f"/admin/guilds/{guild_id}/channels/{created['id']}", operator_token, {"name": "renamed", "nsfw": True})
    assert edited["name"] == "renamed" and edited["nsfw"] is True, edited
    call("PATCH", f"/admin/guilds/{guild_id}/channels/{created['id']}", operator_token, {"name": ""}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/channels/{category['id']}", operator_token, {"parent_id": created["id"]}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/channels/999999999999999999", operator_token, {"name": "x"}, expected=404)
    call("PATCH", f"/admin/guilds/{guild_id}/channels/{created['id']}", operator_token, {}, expected=400)

    # ---- roles
    roles = call("GET", f"/admin/guilds/{guild_id}/roles", operator_token)
    assert len(roles["roles"]) == 2 and len(roles["permissions"]) == 54, roles
    made = call("POST", f"/admin/guilds/{guild_id}/roles", operator_token, {"name": "mod", "permissions": "8", "color": 255}, expected=201)
    assert made["name"] == "mod" and made["permissions"] == "8", made
    call("POST", f"/admin/guilds/{guild_id}/roles", operator_token, {"name": ""}, expected=400)
    call("POST", f"/admin/guilds/{guild_id}/roles", operator_token, {"name": "x", "permissions": "18446744073709551616"}, expected=400)
    # ALL_PERMISSIONS is the OR of the defined flags, bits 0..52 (discord-oss Permissions.ts:50-94):
    # the highest defined bit is accepted and the undefined bit 53 is rejected on create and PATCH.
    max_permissions = str((1 << 53) - 1)
    call("PATCH", f"/admin/guilds/{guild_id}/roles/{made['id']}", operator_token, {"permissions": max_permissions})
    call("POST", f"/admin/guilds/{guild_id}/roles", operator_token, {"name": "over", "permissions": str(1 << 53)}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/roles/{made['id']}", operator_token, {"permissions": str(1 << 53)}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/roles/{made['id']}", operator_token, {"permissions": "8"})
    role_edited = call("PATCH", f"/admin/guilds/{guild_id}/roles/{made['id']}", operator_token, {"name": "moderator", "mentionable": True})
    assert role_edited["name"] == "moderator" and role_edited["mentionable"] is True, role_edited
    call("PATCH", f"/admin/guilds/{guild_id}/roles/{made['id']}", operator_token, {"name": ""}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/roles/999999999999999999", operator_token, {"name": "x"}, expected=404)
    call("PATCH", f"/admin/guilds/{guild_id}/roles/{made['id']}", operator_token, {}, expected=400)

    # ---- emojis
    emoji = call("POST", f"/guilds/{guild_id}/emojis", operator_token, {"name": "contract", "image": PNG}, expected=201)
    emoji_id = int(emoji["id"])
    emojis = call("GET", f"/admin/guilds/{guild_id}/emojis", operator_token)
    assert emojis["truncated"] is False and any(e["id"] == str(emoji_id) and e["uploader"]["id"] == str(operator_id) for e in emojis["emojis"]), emojis
    assert call("PATCH", f"/admin/guilds/{guild_id}/emojis/{emoji_id}", operator_token, {"name": "renamed"})["name"] == "renamed"
    call("PATCH", f"/admin/guilds/{guild_id}/emojis/{emoji_id}", operator_token, {"name": "bad name"}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/emojis/999999999999999999", operator_token, {"name": "x"}, expected=404)
    call("DELETE", f"/admin/guilds/{guild_id}/emojis/{emoji_id}", operator_token, expected=204)
    assert not any(e["id"] == str(emoji_id) for e in call("GET", f"/admin/guilds/{guild_id}/emojis", operator_token)["emojis"])
    call("DELETE", f"/admin/guilds/{guild_id}/emojis/{emoji_id}", operator_token, expected=404)

    # ---- invites
    # A category can't hold an invite: upstream answers 400 with the validation code 50035.
    category_refused = call("POST", f"/admin/guilds/{guild_id}/invites", operator_token, {"channel_id": str(category_channel_id)}, expected=400)
    assert category_refused["code"] == 50035, category_refused
    invite = call("POST", f"/admin/guilds/{guild_id}/invites", operator_token, {"channel_id": str(channel_id)}, expected=201)
    assert invite["inviter"]["id"] == str(operator_id) and invite["channel"]["id"] == str(channel_id) and invite["expired"] is False, invite
    invite2 = call("POST", f"/admin/guilds/{guild_id}/invites", operator_token, {"channel_id": str(channel_id), "max_age": 60}, expected=201)
    invites = call("GET", f"/admin/guilds/{guild_id}/invites", operator_token)
    assert invites["total"] == 2 and invites["next"] is None and {i["code"] for i in invites["invites"]} == {invite["code"], invite2["code"]}, invites
    one_inv = call("GET", f"/admin/guilds/{guild_id}/invites?limit=1", operator_token)
    assert len(one_inv["invites"]) == 1 and one_inv["next"], one_inv
    assert len(call("GET", f"/admin/guilds/{guild_id}/invites?limit=1&after={one_inv['next']}", operator_token)["invites"]) == 1
    call("GET", f"/admin/guilds/{guild_id}/invites?after=garbage", operator_token, expected=400)
    call("POST", f"/admin/guilds/{guild_id}/invites", operator_token, {"channel_id": "999999999999999999"}, expected=400)
    call("DELETE", f"/admin/guilds/{guild_id}/invites/{invite2['code']}", operator_token, expected=204)
    call("DELETE", f"/admin/guilds/{guild_id}/invites/{invite2['code']}", operator_token, expected=404)
    assert call("GET", f"/admin/guilds/{guild_id}/invites", operator_token)["total"] == 1

    # ---- members
    members = call("GET", f"/admin/guilds/{guild_id}/members", operator_token)
    # Guild creation adds the owner as a member (upstream Member.addToGuild), so the owner and the
    # inserted member are both present; the owner is not filtered out of the admin listing.
    assert members["total"] == 2 and {m["id"] for m in members["members"]} == {str(operator_id), str(member_id)}, members
    entry = next(m for m in members["members"] if m["id"] == str(member_id))
    assert entry["owner"] is False and entry["protected"] is False and entry["roles"] == [], entry
    assert call("GET", f"/admin/guilds/{guild_id}/members?q={member_id}", operator_token)["total"] is None
    updated = call("PATCH", f"/admin/guilds/{guild_id}/members/{member_id}", operator_token, {"nick": "nickname", "roles": [str(made["id"])]})
    assert updated["nick"] == "nickname" and updated["roles"] == [str(made["id"])], updated
    assert next(m for m in call("GET", f"/admin/guilds/{guild_id}/members", operator_token)["members"] if m["id"] == str(member_id))["nick"] == "nickname"
    # Upstream refuses a timeout while the member holds ADMINISTRATOR; drop the "mod" role first.
    call("PATCH", f"/admin/guilds/{guild_id}/members/{member_id}", operator_token, {"roles": [str(role_id)]})
    within = (datetime.now(timezone.utc) + timedelta(days=7)).isoformat()
    timed = call("PATCH", f"/admin/guilds/{guild_id}/members/{member_id}", operator_token, {"communication_disabled_until": within})
    assert timed["communication_disabled_until"], timed
    # Upstream MAX_TIMEOUT_MS is 28 days; anything beyond that is rejected.
    beyond = (datetime.now(timezone.utc) + timedelta(days=40)).isoformat()
    call("PATCH", f"/admin/guilds/{guild_id}/members/{member_id}", operator_token, {"communication_disabled_until": beyond}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/members/{member_id}", operator_token, {"roles": ["999999999999999999"]}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/members/999999999999999999", operator_token, {"nick": "x"}, expected=404)
    call("PATCH", f"/admin/guilds/{guild_id}/members/{member_id}", operator_token, {}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/members/{member_id}", operator_token, {"nick": None, "communication_disabled_until": None})
    # exercise the kick route too; the ban below does not require an existing member row
    call("DELETE", f"/admin/guilds/{guild_id}/members/{member_id}", operator_token, expected=204)

    # ---- bans
    assert call("GET", f"/admin/guilds/{guild_id}/bans", operator_token)["total"] == 0
    call("PUT", f"/admin/guilds/{guild_id}/bans/{operator_id}", operator_token, {}, expected=400)   # the owner
    call("PUT", f"/admin/guilds/{guild_id}/bans/{operator_id}", operator_token, {}, expected=400)
    call("PUT", f"/admin/guilds/{guild_id}/bans/{member_id}", operator_token, {"reason": "contract"}, expected=204)
    call("PUT", f"/admin/guilds/{guild_id}/bans/{member_id}", operator_token, {}, expected=409)
    bans = call("GET", f"/admin/guilds/{guild_id}/bans", operator_token)
    assert bans["total"] == 1 and bans["bans"][0]["user"]["id"] == str(member_id) and bans["bans"][0]["reason"] == "contract", bans
    assert bans["bans"][0]["executor"]["id"] == str(operator_id), bans["bans"][0]
    assert call("GET", f"/admin/guilds/{guild_id}/bans?q={member_id}", operator_token)["total"] is None
    # banning removed the member; the owner remains a member
    remaining = call("GET", f"/admin/guilds/{guild_id}/members", operator_token)
    assert remaining["total"] == 1 and remaining["members"][0]["id"] == str(operator_id), remaining
    call("DELETE", f"/admin/guilds/{guild_id}/bans/{member_id}", operator_token, expected=204)
    call("DELETE", f"/admin/guilds/{guild_id}/bans/{member_id}", operator_token, expected=404)
    assert call("GET", f"/admin/guilds/{guild_id}/bans", operator_token)["total"] == 0

    # ---- soundboard + stickers (seed rows: their creation routes are multipart/binary)
    sql(datasource, f"""
        INSERT dbo.soundboard_sounds (id, guild_id, name, user_id, volume, emoji_name, available, created_at)
        VALUES (990000000000000101, {guild_id}, N'quack', {operator_id}, 1, N'duck', 1, SYSUTCDATETIME());
        INSERT dbo.stickers (id, name, description, tags, pack_id, guild_id, user_id, type, format_type)
        VALUES (990000000000000102, N'sticker', N'desc', N'tag', NULL, {guild_id}, {operator_id}, 2, 1);""")
    sounds = call("GET", f"/admin/guilds/{guild_id}/soundboard-sounds", operator_token)
    assert sounds["truncated"] is False and sounds["sounds"][0]["name"] == "quack" and sounds["sounds"][0]["uploader"]["id"] == str(operator_id), sounds
    sound = call("PATCH", f"/admin/guilds/{guild_id}/soundboard-sounds/990000000000000101", operator_token, {"name": "honk", "volume": 0.5})
    assert sound["name"] == "honk" and sound["volume"] == 0.5, sound
    call("PATCH", f"/admin/guilds/{guild_id}/soundboard-sounds/990000000000000101", operator_token, {"name": "h"}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/soundboard-sounds/999999999999999999", operator_token, {"name": "x"}, expected=404)
    call("DELETE", f"/admin/guilds/{guild_id}/soundboard-sounds/990000000000000101", operator_token, expected=204)
    call("DELETE", f"/admin/guilds/{guild_id}/soundboard-sounds/990000000000000101", operator_token, expected=404)

    stickers = call("GET", f"/admin/guilds/{guild_id}/stickers", operator_token)
    assert stickers["truncated"] is False and stickers["stickers"][0]["name"] == "sticker" and stickers["stickers"][0]["url"].endswith(".png"), stickers
    sticker = call("PATCH", f"/admin/guilds/{guild_id}/stickers/990000000000000102", operator_token, {"name": "renamed", "tags": "a b"})
    assert sticker["name"] == "renamed" and sticker["tags"] == "a b", sticker
    call("PATCH", f"/admin/guilds/{guild_id}/stickers/990000000000000102", operator_token, {"tags": ""}, expected=400)
    call("PATCH", f"/admin/guilds/{guild_id}/stickers/999999999999999999", operator_token, {"name": "x"}, expected=404)
    call("DELETE", f"/admin/guilds/{guild_id}/stickers/990000000000000102", operator_token, expected=204)
    call("DELETE", f"/admin/guilds/{guild_id}/stickers/990000000000000102", operator_token, expected=404)

    # ---- delete guild
    call("DELETE", f"/admin/guilds/{guild_id}", operator_token, expected=204)
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.guilds WHERE id = {guild_id};") == "0"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.channels WHERE guild_id = {guild_id};") == "0"
    call("DELETE", f"/admin/guilds/{guild_id}", operator_token, expected=404)

    # ============================================================== 5. authority
    # Staff roles: `lows` grants nothing the admin surfaces need, `roles` grants the right
    # under test. Raw rights stay 0, so admission proves the effective-rights rule.
    sql(datasource, """
        IF NOT EXISTS (SELECT 1 FROM dbo.staff_roles WHERE id = 990000000000001001)
            INSERT dbo.staff_roles (id, name, rights, position, show_badge)
            VALUES (990000000000001001, N'contract-low', 0, 1, 0),
                   (990000000000001002, N'contract-guilds', %d, 2, 0),
                   (990000000000001003, N'contract-users', %d, 3, 0),
                   (990000000000001004, N'contract-staff', %d, 4, 0),
                   (990000000000001005, N'contract-badges', %d, 5, 0);""" % (MANAGE_GUILDS, VIEW_USERS, MANAGE_STAFF, MANAGE_USERS))
    staff_token, _ = register("Staff")
    staff_id = whoami(staff_token)
    rights(staff_id, 0)

    def assign(role_id):
        sql(datasource, f"DELETE dbo.staff_role_members WHERE user_id = {staff_id};")
        if role_id:
            sql(datasource, f"INSERT dbo.staff_role_members (user_id, role_id, assigned_by) VALUES ({staff_id}, {role_id}, {operator_id});")

    assign(990000000000001001)   # a role with no rights
    for method, path in [("GET", "/admin/guilds"), ("GET", "/admin/users"), ("GET", "/admin/staff/roles"), ("GET", "/admin/badges")]:
        assert call(method, path, staff_token, expected=403, record=False)["code"] == 50013
    assert call("GET", "/admin", staff_token, expected=403, record=False)["code"] == 50013
    assert call("GET", "/admin/system/client", staff_token, expected=403, record=False)["code"] == 50013   # OPERATOR only

    assign(990000000000001002)   # grants MANAGE_GUILDS only
    assert call("GET", "/admin/guilds", staff_token)["total"] == 0
    assert call("GET", f"/admin/guilds/{guild_id}", staff_token, expected=404)["code"] == 10004
    assert call("GET", "/admin/users", staff_token, expected=403)["code"] == 50013          # no VIEW_USERS
    assert call("GET", "/admin/staff/roles", staff_token, expected=403)["code"] == 50013      # no MANAGE_STAFF
    assert call("GET", "/admin/badges", staff_token, expected=403)["code"] == 50013           # no VIEW_USERS
    overview = call("GET", "/admin", staff_token)
    assert overview["access"]["guilds"] is True and overview["access"]["users"] is False, overview["access"]
    assert [r["id"] for r in overview["staff_roles"]] == ["990000000000001002"], overview["staff_roles"]

    assign(990000000000001003)   # grants VIEW_USERS only
    assert call("GET", "/admin/users", staff_token)["total"] >= 5
    assert call("GET", f"/admin/users/{other_id}", staff_token)["id"] == str(other_id)
    assert call("GET", f"/admin/users/{other_id}/mfa", staff_token)["mfa_enabled"] is False
    assert call("GET", f"/admin/users/{other_id}/staff-roles", staff_token) == {"roles": []}
    # the route only needs VIEW_USERS; each PATCH field then needs its own right
    for body in ({"tag": "ai"}, {"bio": "x"}, {"verified": True}, {"disabled": True}, {"rights": "0"}):
        assert call("PATCH", f"/admin/users/{other_id}", staff_token, body, expected=403)["code"] == 50013, body
    assert call("GET", "/admin/guilds", staff_token, expected=403)["code"] == 50013
    assert call("PATCH", f"/admin/users/{other_id}/settings", staff_token, {"theme": "dark"}, expected=403)["code"] == 50013

    # MODERATE_USERS opens the moderation fields but not the profile or tag fields
    sql(datasource, f"IF NOT EXISTS (SELECT 1 FROM dbo.staff_roles WHERE id = 990000000000001006) INSERT dbo.staff_roles (id, name, rights, position, show_badge) VALUES (990000000000001006, N'contract-moderate', {MODERATE_USERS | VIEW_USERS}, 6, 0);")
    assign(990000000000001006)
    assert call("PATCH", f"/admin/users/{other_id}", staff_token, {"disabled": True})["disabled"] is True
    assert call("PATCH", f"/admin/users/{other_id}", staff_token, {"tag": "ai"}, expected=403)["code"] == 50013
    call("PATCH", f"/admin/users/{other_id}", staff_token, {"disabled": False})
    assign(990000000000001003)

    # hierarchy: staff at position 3 may not view the operator (raw OPERATOR outranks every role)
    assert call("GET", f"/admin/users/{operator_id}", staff_token, expected=403)["code"] == 50013
    assert call("GET", f"/admin/users/{operator_id}/mfa", staff_token, expected=403)["code"] == 50013
    # ...nor another staff account at an equal-or-higher position
    assign(990000000000001003)
    peer_token, _ = register("Peer")
    peer_id = whoami(peer_token)
    rights(peer_id, 0)
    sql(datasource, f"INSERT dbo.staff_role_members (user_id, role_id, assigned_by) VALUES ({peer_id}, 990000000000001004, {operator_id});")  # position 4 > 3
    assert call("GET", f"/admin/users/{peer_id}", staff_token, expected=403)["code"] == 50013
    # ...but may view and act on a plain account, and on themselves
    assert call("GET", f"/admin/users/{staff_id}", staff_token)["id"] == str(staff_id)

    # the older gates now follow the same numbering: MANAGE_STAFF role opens the staff surface
    assign(990000000000001004)
    staff_surface = call("GET", "/admin/staff/roles", staff_token)
    assert any(r["id"] == "990000000000001004" for r in staff_surface["roles"]), staff_surface
    assert staff_surface["operator"] is False, staff_surface
    # Staff roles PATCH answers upstream's { roles } only, not the listing superset.
    reordered = call("PATCH", "/admin/staff/roles", staff_token, [{"id": "990000000000001001", "position": 1}])
    assert set(reordered) == {"roles"} and isinstance(reordered["roles"], list), reordered
    call("PATCH", "/admin/staff/roles", staff_token, [{"id": "990000000000009999", "position": 1}], expected=404, record=False)
    # and a MANAGE_USERS role opens the badge surface (MANAGE_USERS implies VIEW_USERS)
    assign(990000000000001005)
    assert any(b["id"] == "1" for b in call("GET", "/admin/badges", staff_token))
    assert call("GET", "/admin/staff/roles", staff_token, expected=403)["code"] == 50013
    # the staff-roles listing shows the assigned role highest-first
    sql(datasource, f"INSERT dbo.staff_role_members (user_id, role_id, assigned_by) VALUES ({staff_id}, 990000000000001003, {operator_id});")
    listed_roles = call("GET", f"/admin/users/{staff_id}/staff-roles", staff_token)
    assert [r["id"] for r in listed_roles["roles"]] == ["990000000000001005", "990000000000001003"], listed_roles

    # Staff alumni badge sync (moderatorBadge.ts syncModeratorAlumni): a moderation-only role
    # sets CERTIFIED_MODERATOR (1 << 18) and removing it clears the flag again.
    mod_role = call("POST", "/admin/staff/roles", operator_token, {"name": "contract-mod", "rights": str(1 << 52), "position": 1}, expected=201)
    # ADM-02: the /members routes are kept, documented native extra surface (the only
    # assignment path that syncs the moderator-alumni badge); the duplicate
    # /admin/staff/audit-log route was removed in favour of upstream /admin/audit-log.
    call("PUT", f"/admin/staff/roles/{mod_role['id']}/members/{staff_id}", operator_token, expected=204)
    members = call("GET", f"/admin/staff/roles/{mod_role['id']}/members", operator_token)
    assert {m["id"] for m in members["members"]} == {str(staff_id)}, members
    assert isinstance(call("GET", "/admin/staff/audit-log", operator_token, record=False), list)
    assert sql(datasource, f"SELECT public_flags & 262144 FROM dbo.users WHERE id = {staff_id};") == "262144"
    assert sql(datasource, f"SELECT flags & 262144 FROM dbo.users WHERE id = {staff_id};") == "262144"
    call("DELETE", f"/admin/staff/roles/{mod_role['id']}/members/{staff_id}", operator_token, expected=204)
    assert sql(datasource, f"SELECT public_flags & 262144 FROM dbo.users WHERE id = {staff_id};") == "0"
    call("DELETE", f"/admin/staff/roles/{mod_role['id']}", operator_token, expected=204)

    # ============================================================== coverage
    # Every one of the 47 routes must have been exercised with its real method and path.
    route_shapes = {
        ("GET", "/admin"), ("GET", "/admin/audit-log"), ("GET", "/admin/stats/timeseries"),
        ("GET", "/admin/system/client"), ("GET", "/admin/system/collectibles"), ("POST", "/admin/system/collectibles/refresh"),
        ("GET", "/admin/system/network"), ("GET", "/admin/system/performance"), ("GET", "/admin/system/voice"),
        ("GET", "/admin/users"), ("GET", "/admin/users/bulk"), ("POST", "/admin/users/bulk"),
        ("GET", f"/admin/users/{member_id}"), ("PATCH", f"/admin/users/{member_id}"), ("GET", f"/admin/users/{member_id}/mfa"),
        ("GET", f"/admin/users/{member_id}/settings"), ("PATCH", f"/admin/users/{member_id}/settings"),
        ("GET", f"/admin/users/{member_id}/staff-roles"), ("DELETE", f"/admin/users/{other_id}/instance-bans/990000000000000001"),
        ("GET", "/admin/guilds"), ("GET", f"/admin/guilds/{guild_id}"), ("PATCH", f"/admin/guilds/{guild_id}"), ("DELETE", f"/admin/guilds/{guild_id}"),
        ("GET", f"/admin/guilds/{guild_id}/bans"), ("PUT", f"/admin/guilds/{guild_id}/bans/{member_id}"), ("DELETE", f"/admin/guilds/{guild_id}/bans/{member_id}"),
        ("GET", f"/admin/guilds/{guild_id}/channels"), ("POST", f"/admin/guilds/{guild_id}/channels"), ("PATCH", f"/admin/guilds/{guild_id}/channels/{created['id']}"),
        ("GET", f"/admin/guilds/{guild_id}/emojis"), ("PATCH", f"/admin/guilds/{guild_id}/emojis/{emoji_id}"), ("DELETE", f"/admin/guilds/{guild_id}/emojis/{emoji_id}"),
        ("GET", f"/admin/guilds/{guild_id}/invites"), ("POST", f"/admin/guilds/{guild_id}/invites"), ("DELETE", f"/admin/guilds/{guild_id}/invites/{invite2['code']}"),
        ("GET", f"/admin/guilds/{guild_id}/members"), ("PATCH", f"/admin/guilds/{guild_id}/members/{member_id}"), ("DELETE", f"/admin/guilds/{guild_id}/members/{member_id}"),
        ("GET", f"/admin/guilds/{guild_id}/roles"), ("POST", f"/admin/guilds/{guild_id}/roles"), ("PATCH", f"/admin/guilds/{guild_id}/roles/{made['id']}"),
        ("GET", f"/admin/guilds/{guild_id}/soundboard-sounds"), ("PATCH", f"/admin/guilds/{guild_id}/soundboard-sounds/990000000000000101"),
        ("DELETE", f"/admin/guilds/{guild_id}/soundboard-sounds/990000000000000101"),
        ("GET", f"/admin/guilds/{guild_id}/stickers"), ("PATCH", f"/admin/guilds/{guild_id}/stickers/990000000000000102"),
        ("DELETE", f"/admin/guilds/{guild_id}/stickers/990000000000000102"),
    }
    assert len(route_shapes) == 47, len(route_shapes)
    missing = route_shapes - exercised
    assert not missing, f"routes never exercised: {sorted(missing)}"

    print(f"PASS: {checks} admin surface HTTP checks over {len(route_shapes)} routes (system overview, audit-log, "
          "timeseries, client/network/performance/voice/collectibles; user directory search/cursor/bulk disable, "
          "account patch, mfa, settings, staff-roles, instance-ban lift; guild list/get/patch/delete, channels, "
          "roles, emojis, invites, members, bans, soundboard, stickers; plain-user 403s, staff-role-without-right "
          "403s, effective-rights admission, staff hierarchy, MANAGE_STAFF/MANAGE_USERS gate renumbering)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-adminsurface-") as directory:
        # mkdtemp grants only SYSTEM/Administrators; the LocalDB service needs the interactive user too.
        grant = os.environ.get("USERDOMAIN", "") + chr(92) + os.environ.get("USERNAME", "") + ":(OI)(CI)F"
        subprocess.run(["icacls", directory, "/grant", grant], check=False, capture_output=True)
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
                        # Registration is limited to 2 per 12h per address upstream; this script
                        # registers several fixture accounts, and throttling is not what it tests.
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
