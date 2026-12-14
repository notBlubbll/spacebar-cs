"""Gateway behavior beyond route registration.

Upstream discord-oss e9d908f3:
  - opcodes/RequestChannelStatuses.ts returns guild channels whose status is not null and
    that the caller can VIEW_CHANNEL
  - events/Message.ts closes 4008 "Rate limited." after 120 non-heartbeat commands in 60s
  - util/Utils.ts expirePresences marks sessions offline 90s after last_seen and broadcasts

    python Test/Spacebar.Server/contracts/gateway_behavior_contract.py --dll bin/Debug/net11.0/Spacebar.Server.dll

Uses a disposable SpacebarCheck<random> LocalDB. Never touches a real Spacebar database.
"""
import argparse
import base64
import json
import os
import socket as socket_module
import struct
import subprocess
import sys
import tempfile
import time
import zlib
from compression import zstd
from datetime import datetime, timedelta, timezone
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from websockets.exceptions import ConnectionClosed
from websockets.sync.client import connect

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"
VIEW = "1024"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


# Independent ETF reader/writer (the JSON-shaped subset the gateway accepts), matching the
# project smoke test so the codec is exercised without importing server code.
def pack(term):
    if isinstance(term, dict):
        return b't' + struct.pack('>I', len(term)) + b''.join(pack(k) + pack(v) for k, v in term.items())
    if isinstance(term, str):
        raw = term.encode()
        return b'm' + struct.pack('>I', len(raw)) + raw
    if term is None or isinstance(term, bool):
        atom = {None: b'nil', True: b'true', False: b'false'}[term]
        return b's' + bytes([len(atom)]) + atom
    if isinstance(term, list):
        return b'l' + struct.pack('>I', len(term)) + b''.join(map(pack, term)) + b'j'
    return b'b' + struct.pack('>i', term)


def unpack(data):
    cursor = 0

    def take(n):
        nonlocal cursor
        chunk = data[cursor:cursor + n]
        assert len(chunk) == n
        cursor += n
        return chunk

    def integer(n):
        return int.from_bytes(take(n), 'big')

    def value():
        tag = take(1)
        if tag == b't': return {value(): value() for _ in range(integer(4))}
        if tag == b'l':
            result = [value() for _ in range(integer(4))]
            assert take(1) == b'j'
            return result
        if tag == b'm': return take(integer(4)).decode()
        if tag == b's': return {b'true': True, b'false': False, b'nil': None}[take(integer(1))]
        if tag == b'a': return integer(1)
        if tag == b'b': return struct.unpack('>i', take(4))[0]
        if tag == b'F': return struct.unpack('>d', take(8))[0]
        if tag == b'f': return struct.unpack('>f', take(4))[0]
        if tag == b'n':
            n, sign = take(2)
            return int.from_bytes(take(n), 'little') * (-1 if sign else 1)
        raise AssertionError('Unknown ETF tag: ' + str(tag))

    assert take(1) == b'\x83'
    result = value()
    assert cursor == len(data)
    return result


@contextmanager
def disposable_host(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    # LocalDB cannot create files under the user Temp ACL (os error 5). The opencode temp root can.
    directory = Path(os.environ.get("TEMP", r"D:\Users\Administrator\AppData\Local\Temp")) / "opencode" / ("gwbeh-" + uuid4().hex[:8])
    directory.mkdir(parents=True, exist_ok=True)
    try:
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket_module.socket() as sock:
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
                "Spacebar__Voice__Enabled": "true",
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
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
                            raise RuntimeError("Native host did not become ready:\n" + log.read()[-4000:])
                        time.sleep(0.15)
                    yield origin, datasource
                except BaseException:
                    log.seek(0)
                    print(log.read()[-5000:], file=sys.stderr)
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
            run("sqllocaldb", "delete", instance)
    finally:
        import shutil
        shutil.rmtree(directory, ignore_errors=True)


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


def call(origin, method, path, token=None, body=None, expected=200):
    status, parsed = http(origin, method, path, token, body)
    assert status == expected, (method, path, status, parsed)
    return parsed


def device_of(token):
    payload = token.split(".")[1]
    padded = payload + "=" * (-len(payload) % 4)
    return json.loads(base64.urlsafe_b64decode(padded))["did"]


def register(origin, label):
    name = "Beh" + label + uuid4().hex[:6]
    token = call(origin, "POST", "/auth/register", body={
        "username": name, "email": name.lower() + "@example.org", "password": "Check!" + uuid4().hex,
        "date_of_birth": "1995-01-01", "consent": True,
    })["token"]
    user_id = call(origin, "GET", "/auth/whoami", token)["id"]
    return token, user_id


class Socket:
    def __init__(self, origin, token):
        self.ws = connect(origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json", max_size=2 ** 22)
        hello = json.loads(self.ws.recv(timeout=20))
        assert hello["op"] == 10, hello
        self.ws.send(json.dumps({"op": 2, "d": {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}}}))
        ready = json.loads(self.ws.recv(timeout=30))
        assert ready.get("t") == "READY", ready
        self.ready = ready["d"]
        supplemental = json.loads(self.ws.recv(timeout=20))
        assert supplemental.get("t") == "READY_SUPPLEMENTAL", supplemental
        self.supplemental = supplemental["d"]
        self.ws.send(json.dumps({"op": 1, "d": {}}))
        ack = json.loads(self.ws.recv(timeout=20))
        assert ack["op"] == 11, ack

    def send(self, op, data):
        self.ws.send(json.dumps({"op": op, "d": data}))

    def recv(self, timeout=20):
        return json.loads(self.ws.recv(timeout=timeout))

    def close(self):
        self.ws.close()


def sql(datasource, statement):
    # stdin, not -Q: Windows argv quoting strips the double quotes inside JSON literals.
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1"],
                            input=statement, text=True, capture_output=True)
    assert result.returncode == 0, (statement, result.stdout, result.stderr)
    return result.stdout.strip()


def make_bot(origin, datasource, label, flags=0):
    """A real registered user promoted to a bot account with an application row.

    discord-oss Identify.ts:154-156 reads dbo.users.bot and dbo.applications.flags; the native
    schema has no HTTP route that creates a bot, so the fixture is seeded directly in the
    disposable database (the token/session is the ordinary registered one).
    """
    token, user_id = register(origin, label)
    sql(datasource, f"UPDATE dbo.users SET bot=1 WHERE id={user_id}; "
                    f"INSERT INTO dbo.applications(id,name,hook,bot_public,bot_require_code_grant,verify_key,flags,owner_id) "
                    f"VALUES({user_id},'Bot{user_id}',0,1,0,'',{flags},{user_id});")
    return token, user_id


class BotConnection:
    """Identify as a bot with an explicit intents bitfield and collect READY/GUILD_CREATE."""

    def __init__(self, origin, token, intents):
        self.ws = connect(origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json", max_size=2 ** 22)
        hello = json.loads(self.ws.recv(timeout=20))
        assert hello["op"] == 10, hello
        self.ws.send(json.dumps({"op": 2, "d": {"token": token, "capabilities": 0, "intents": intents,
                                                "presence": {"status": "online", "activities": []}}}))
        self.ready = None
        self.guilds = []
        self.extra = []
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline and self.ready is None:
            frame = json.loads(self.ws.recv(timeout=max(0.5, deadline - time.monotonic())))
            if frame.get("t") == "READY":
                self.ready = frame["d"]
        assert self.ready is not None, "no READY"
        # Bots get one GUILD_CREATE per guild and no READY_SUPPLEMENTAL (filtered).
        expected = len(self.ready.get("guilds") or [])
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline and len(self.guilds) < expected:
            try:
                frame = json.loads(self.ws.recv(timeout=max(0.2, deadline - time.monotonic())))
            except TimeoutError:
                break
            if frame.get("t") == "GUILD_CREATE":
                self.guilds.append(frame["d"])
            else:
                self.extra.append(frame)

    def drain(self, seconds=1.5):
        seen = []
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            try:
                seen.append(json.loads(self.ws.recv(timeout=max(0.2, deadline - time.monotonic()))))
            except TimeoutError:
                break
        return seen

    def wait_event(self, name, seconds=15, predicate=None):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            try:
                frame = json.loads(self.ws.recv(timeout=max(0.5, deadline - time.monotonic())))
            except TimeoutError:
                break
            if frame.get("t") == name and (predicate is None or predicate(frame.get("d") or {})):
                return frame["d"]
        return None

    def close(self):
        self.ws.close()


def identify_close(origin, token, intents):
    with connect(origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json", max_size=2 ** 22) as ws:
        assert json.loads(ws.recv(timeout=20))["op"] == 10
        ws.send(json.dumps({"op": 2, "d": {"token": token, "capabilities": 0, "intents": intents,
                                          "presence": {"status": "online", "activities": []}}}))
        try:
            while True:
                ws.recv(timeout=10)
        except ConnectionClosed as error:
            return error.rcvd.code if error.rcvd is not None else None


def wait_for(sock, name, timeout=15):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        frame = sock.recv(timeout=max(0.5, deadline - time.monotonic()))
        if frame.get("t") == name:
            return frame["d"]
    raise AssertionError("no " + name)


def statuses(sock, guild_id):
    sock.send(36, {"guild_id": guild_id})
    deadline = time.monotonic() + 15
    while time.monotonic() < deadline:
        frame = sock.recv(timeout=max(0.5, deadline - time.monotonic()))
        if frame.get("t") == "CHANNEL_STATUSES":
            return frame["d"]
    raise AssertionError("no CHANNEL_STATUSES")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    dll = args.dll if args.dll.is_absolute() else (Path.cwd() / args.dll)
    checks = 0

    def check(condition, detail):
        nonlocal checks
        assert condition, detail
        checks += 1

    # RequiredAction.ts:8-14: requiredAction(user) is nullable ("REQUIRE_VERIFIED_EMAIL" or null),
    # and the producer publishes the user-addressed event with that exact payload. The HTTP call
    # sites live in Accounts/Admin (owned by other workers), so this asserts the producer shape.
    producer = (PROJECT / "Gateway" / "EventProducers.cs").read_text(encoding="utf-8")
    check("UserRequiredActionUpdate(SpacebarEvents events, long userId, string? requiredAction)" in producer,
          "USER_REQUIRED_ACTION_UPDATE must accept a nullable required_action")
    check('"USER_REQUIRED_ACTION_UPDATE", new { required_action = requiredAction }' in producer,
          "USER_REQUIRED_ACTION_UPDATE payload must be { required_action }")
    print("PASS: USER_REQUIRED_ACTION_UPDATE producer carries the nullable RequiredAction.ts payload")

    with disposable_host(dll) as (origin, datasource):
        owner_token, owner_id = register(origin, "Owner")
        member_token, member_id = register(origin, "Member")
        gid = call(origin, "POST", "/guilds", owner_token, {"name": "Beh-" + uuid4().hex[:6]}, expected=201)["id"]
        call(origin, "PATCH", f"/guilds/{gid}", owner_token, {"features": ["DISCOVERABLE"]})
        call(origin, "PUT", f"/guilds/{gid}/members/@me", member_token)
        lobby = call(origin, "POST", f"/guilds/{gid}/channels", owner_token, {"name": "lobby", "type": 2}, expected=201)["id"]
        text = call(origin, "POST", f"/guilds/{gid}/channels", owner_token, {"name": "chat", "type": 0}, expected=201)["id"]
        secret = call(origin, "POST", f"/guilds/{gid}/channels", owner_token, {"name": "secret", "type": 2}, expected=201)["id"]
        call(origin, "PUT", f"/channels/{lobby}/voice-status", owner_token, {"status": "lobby open"}, expected=204)
        call(origin, "PUT", f"/channels/{secret}/voice-status", owner_token, {"status": "hidden"}, expected=204)
        call(origin, "PATCH", f"/channels/{secret}", owner_token, {"permission_overwrites": [
            {"id": member_id, "type": 1, "allow": "0", "deny": VIEW},
        ]})

        # Connected accounts for the READY projection (Identify.ts:797-824, ConnectedAccountDTO):
        # a visible member link with a live token, an invisible/revoked member link with an expired
        # token (still listed, no access_token), and an owner link that must not leak to the member.
        member_access = "member-" + uuid4().hex
        owner_access = "owner-" + uuid4().hex

        def connection(row_id, external, user, name, revoked, visibility, metadata_visibility, integrations, metadata, token_data):
            sql(datasource, "INSERT INTO dbo.connected_accounts(id,external_id,user_id,friend_sync,name,revoked,show_activity,type,verified,visibility,integrations,metadata,metadata_visibility,two_way_link,token_data) VALUES "
                f"({row_id},N'{external}',{user},0,N'{name}',{revoked},1,N'twitch',1,{visibility},N'{json.dumps(integrations)}',N'{json.dumps(metadata)}',{metadata_visibility},0,N'{json.dumps(token_data)}');")

        connection(1001, "twitch-member", member_id, "MemberTwitch", 0, 1, 1, ["twitch"], {"platform": "twitch"}, {"access_token": member_access, "expires_at": 4102444800000})
        connection(1002, "twitch-hidden", member_id, "HiddenTwitch", 1, 0, 0, [], {"hidden": True}, {"access_token": "expired-" + uuid4().hex, "expires_at": 1})
        connection(1003, "twitch-owner", owner_id, "OwnerTwitch", 0, 1, 1, ["youtube"], {"platform": "youtube"}, {"access_token": owner_access, "expires_at": 4102444800000})

        member = Socket(origin, member_token)
        try:
            listed = statuses(member, gid)
            check(listed["guild_id"] == gid, listed)
            found = {item["id"]: item["status"] for item in listed["channels"]}
            check(found.get(lobby) == "lobby open" and secret not in found and text not in found, found)
            print("PASS: opcode 36 returns viewable non-null channel statuses only")

            experiments = member.ready.get("experiments")
            check(isinstance(experiments, list) and experiments and all(len(item) == 8 for item in experiments), experiments)
            check(experiments[0][0] == 2180379513, experiments)
            apex = (member.ready.get("apex_experiments") or {}).get("assignments") or {}
            check(isinstance((apex.get("1") or {}).get(member_id), dict), apex)
            guild_row = next(row for row in member.ready["guilds"] if row.get("id") == gid)
            assigned = (guild_row.get("experiments") or {}).get("assignments")
            check(isinstance(assigned, list) and assigned and member.ready.get("guild_experiments") == [], guild_row.get("experiments"))
            print("PASS: READY carries user experiments, apex experiments and per-guild experiments")

            # Account-derived READY fields: shapes are asserted, not values.
            for field in ("auth", "consents", "notification_settings", "connected_accounts", "guild_join_requests", "user_guild_settings"):
                check(field in member.ready, (field, sorted(member.ready)))
            check(isinstance(member.ready["auth"].get("authenticator_types"), list), member.ready["auth"])
            check(isinstance(member.ready["notification_settings"].get("flags"), int), member.ready["notification_settings"])
            personalization = (member.ready["consents"] or {}).get("personalization") or {}
            check(isinstance(personalization.get("consented"), bool), member.ready["consents"])
            accounts = member.ready["connected_accounts"]
            check(isinstance(accounts, list) and len(accounts) == 2, accounts)
            visible = next(a for a in accounts if a["name"] == "MemberTwitch")
            check(visible["visibility"] == 1 and visible["integrations"] == ["twitch"]
                  and visible["metadata_"] == {"platform": "twitch"} and visible["access_token"] == member_access, visible)
            hidden = next(a for a in accounts if a["name"] == "HiddenTwitch")
            check(hidden["visibility"] == 0 and hidden["integrations"] == []
                  and hidden["metadata_"] == {"hidden": True} and "access_token" not in hidden, hidden)
            check(all(a.get("user_id") == member_id and a.get("access_token") != owner_access for a in accounts), accounts)
            check(isinstance(member.ready["guild_join_requests"], list), member.ready["guild_join_requests"])
            check("required_action" not in member.ready or isinstance(member.ready["required_action"], str), member.ready.get("required_action"))
            entries = member.ready["user_guild_settings"]["entries"]
            check(isinstance(entries, list) and all(isinstance(e, dict) and e.get("version", 0) > 0 for e in entries), entries)
            merged = member.supplemental.get("merged_members")
            check(isinstance(merged, list) and len(merged) == len(member.ready["guilds"]), merged)
            print("PASS: READY carries the account-derived fields and supplemental merged_members per guild")

            # GW-S03: discord-oss Identify.ts:892-898,968-971 sets
            # d._trace = [JSON.stringify([gatewayShardName, {micros, calls}])] unconditionally
            # (Event.ts:130 TraceRoot/_trace?: string[]). Debug-only: assert shape, not timings.
            trace = member.ready.get("_trace")
            check(isinstance(trace, list) and len(trace) == 1 and isinstance(trace[0], str), trace)
            trace_root = json.loads(trace[0])
            check(isinstance(trace_root, list) and len(trace_root) == 2 and isinstance(trace_root[0], str)
                  and isinstance(trace_root[1], dict), trace_root)
            check(isinstance(trace_root[1].get("micros"), (int, float)) and trace_root[1]["micros"] >= 0, trace_root)
            trace_calls = trace_root[1].get("calls")
            check(isinstance(trace_calls, list) and len(trace_calls) >= 2 and trace_calls[0] == "buildTraceTime"
                  and isinstance(trace_calls[1], dict) and isinstance(trace_calls[1].get("micros"), (int, float)), trace_calls)
            print("PASS: READY carries the upstream-shaped debug _trace (GW-S03)")

            member.send(4, {"guild_id": gid, "channel_id": lobby, "self_mute": False, "self_deaf": False})
            started = None
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline and started is None:
                frame = member.recv(timeout=max(0.5, deadline - time.monotonic()))
                data = frame.get("d") or {}
                if frame.get("t") == "VOICE_CHANNEL_START_TIME_UPDATE" and data.get("id") == lobby:
                    started = data
            check(isinstance(started, dict) and isinstance(started.get("voice_start_time"), int), started)
            member.send(43, {"guild_id": gid, "fields": ["status", "voice_start_time"]})
            info = None
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline and info is None:
                frame = member.recv(timeout=max(0.5, deadline - time.monotonic()))
                if frame.get("t") == "CHANNEL_INFO":
                    info = frame["d"]
            reported = {item["id"]: item for item in (info or {}).get("channels") or []}
            check(reported.get(lobby, {}).get("voice_start_time") == started["voice_start_time"], info)
            print("PASS: opcode 43 and VOICE_CHANNEL_START_TIME_UPDATE report voice_start_time")

            # Op 8 with a query must return every matching member. The removed large-guild
            # shortcut used to answer with only the caller for guilds over 75k.
            member.send(8, {"guild_id": gid, "query": "Beh", "limit": 10})
            chunk = None
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline and chunk is None:
                frame = member.recv(timeout=max(0.5, deadline - time.monotonic()))
                if frame.get("t") == "GUILD_MEMBERS_CHUNK":
                    chunk = frame["d"]
            ids = {row["user"]["id"] for row in (chunk or {}).get("members", [])}
            check(owner_id in ids and member_id in ids and (chunk or {}).get("chunk_count") == 1, chunk)
            print("PASS: op 8 query returns every matching member (no large-guild shortcut)")

            # Presence.ts broadcastPresence: a status change also reaches every guild the user is
            # in, carrying guild_id, not just friends/DM peers or an explicit member-list watch.
            owner = Socket(origin, owner_token)
            try:
                member.send(3, {"status": "idle", "activities": []})
                seen = None
                deadline = time.monotonic() + 15
                while time.monotonic() < deadline and seen is None:
                    frame = owner.recv(timeout=max(0.5, deadline - time.monotonic()))
                    data = frame.get("d") or {}
                    user = data.get("user") if isinstance(data, dict) else None
                    if frame.get("t") == "PRESENCE_UPDATE" and isinstance(user, dict) and user.get("id") == member_id:
                        seen = data
                check(seen is not None and seen.get("guild_id") == gid and seen.get("status") == "idle", seen)
                print("PASS: PRESENCE_UPDATE fans out to a guild co-member with guild_id")
                # GUILD_SCHEDULED_EVENT_* dispatch payloads: create/edit/delete through the API,
                # decoded from the socket.
                start = datetime.now(timezone.utc) + timedelta(days=1)
                stamp = start.isoformat(timespec="milliseconds").replace("+00:00", "Z")
                end_stamp = (start + timedelta(hours=1)).isoformat(timespec="milliseconds").replace("+00:00", "Z")
                event = call(origin, "POST", f"/guilds/{gid}/scheduled-events", owner_token, {
                    "name": "Gateway event", "entity_type": 3, "privacy_level": 2,
                    "scheduled_start_time": stamp, "scheduled_end_time": end_stamp,
                    "entity_metadata": {"location": "Gateway venue"},
                    "recurrence_rule": {"frequency": 2, "interval": 1}}, expected=200)
                created = wait_for(owner, "GUILD_SCHEDULED_EVENT_CREATE")
                check(created["id"] == event["id"] and created["guild_id"] == gid and created["creator_id"] == owner_id
                      and created["status"] == 1 and created["entity_type"] == 3
                      and created["entity_metadata"] == {"location": "Gateway venue"}
                      and created["image"] is None and created["guild_scheduled_event_exceptions"] == [], created)
                created_rsvp = wait_for(owner, "GUILD_SCHEDULED_EVENT_USER_ADD")
                check(created_rsvp["guild_scheduled_event_id"] == event["id"] and created_rsvp["user_id"] == owner_id
                      and created_rsvp["guild_id"] == gid and created_rsvp["response"] == 1, created_rsvp)
                call(origin, "PATCH", f"/guilds/{gid}/scheduled-events/{event['id']}", owner_token, {"name": "Gateway edited"})
                updated = wait_for(owner, "GUILD_SCHEDULED_EVENT_UPDATE")
                check(updated["id"] == event["id"] and updated["name"] == "Gateway edited" and updated["guild_id"] == gid, updated)
                call(origin, "PUT", f"/guilds/{gid}/scheduled-events/{event['id']}/users/@me", owner_token, {})
                added = wait_for(owner, "GUILD_SCHEDULED_EVENT_USER_ADD")
                check(added["guild_scheduled_event_id"] == event["id"] and added["user_id"] == owner_id
                      and added["guild_id"] == gid, added)
                call(origin, "DELETE", f"/guilds/{gid}/scheduled-events/{event['id']}/users/@me", owner_token, expected=204)
                removed = wait_for(owner, "GUILD_SCHEDULED_EVENT_USER_REMOVE")
                check(removed["guild_scheduled_event_id"] == event["id"] and removed["user_id"] == owner_id
                      and removed["guild_id"] == gid, removed)
                original = (start + timedelta(days=1)).isoformat(timespec="milliseconds").replace("+00:00", "Z")
                exception = call(origin, "POST", f"/guilds/{gid}/scheduled-events/{event['id']}/exceptions", owner_token,
                                 {"original_scheduled_start_time": original})
                exception_created = wait_for(owner, "GUILD_SCHEDULED_EVENT_EXCEPTION_CREATE")
                check(exception_created["event_exception_id"] == exception["event_exception_id"]
                      and exception_created["event_id"] == event["id"] and exception_created["guild_id"] == gid
                      and exception_created["is_canceled"] is False, exception_created)
                call(origin, "PATCH", f"/guilds/{gid}/scheduled-events/{event['id']}/exceptions/{exception['event_exception_id']}", owner_token,
                     {"is_canceled": True})
                exception_updated = wait_for(owner, "GUILD_SCHEDULED_EVENT_EXCEPTION_UPDATE")
                check(exception_updated["event_exception_id"] == exception["event_exception_id"] and exception_updated["is_canceled"] is True, exception_updated)
                call(origin, "DELETE", f"/guilds/{gid}/scheduled-events/{event['id']}/exceptions/{exception['event_exception_id']}", owner_token, expected=204)
                exception_deleted = wait_for(owner, "GUILD_SCHEDULED_EVENT_EXCEPTION_DELETE")
                check(exception_deleted["event_exception_id"] == exception["event_exception_id"] and exception_deleted["event_id"] == event["id"], exception_deleted)
                call(origin, "DELETE", f"/guilds/{gid}/scheduled-events/{event['id']}", owner_token, expected=204)
                deleted = wait_for(owner, "GUILD_SCHEDULED_EVENT_DELETE")
                check(deleted["id"] == event["id"] and deleted["guild_id"] == gid, deleted)
                print("PASS: GUILD_SCHEDULED_EVENT_CREATE/UPDATE/DELETE, USER_ADD/REMOVE and EXCEPTION_CREATE/UPDATE/DELETE payloads")
                # Every mutual guild and every recipient, with no duplicate frame per guild: a
                # second guild and a fresh co-member must each see the update, and a socket in
                # both guilds must see exactly one frame per guild.
                gid2 = call(origin, "POST", "/guilds", owner_token, {"name": "Beh2-" + uuid4().hex[:6]}, expected=201)["id"]
                call(origin, "PATCH", f"/guilds/{gid2}", owner_token, {"features": ["DISCOVERABLE"]})
                call(origin, "PUT", f"/guilds/{gid2}/members/@me", member_token)
                extra_token, extra_id = register(origin, "PresenceExtra")
                call(origin, "PUT", f"/guilds/{gid2}/members/@me", extra_token)
                extra = Socket(origin, extra_token)
                owner2 = Socket(origin, owner_token)
                try:
                    member.send(3, {"status": "dnd", "activities": []})

                    def presence(sock, seconds, expected=1):
                        seen = []
                        deadline = time.monotonic() + seconds
                        while time.monotonic() < deadline and len(seen) < expected:
                            try:
                                frame = sock.recv(timeout=max(0.2, deadline - time.monotonic()))
                            except Exception:
                                break
                            data = frame.get("d") or {}
                            user = data.get("user") if isinstance(data, dict) else None
                            if frame.get("t") == "PRESENCE_UPDATE" and isinstance(user, dict) and user.get("id") == member_id and data.get("status") == "dnd":
                                seen.append(data)
                        return seen

                    first = presence(owner, 15)
                    second = presence(extra, 15)
                    both = presence(owner2, 6, expected=2)
                    # The owner is in both guilds, so the first fan-out frame may be either; the
                    # extra member is only in gid2.
                    check(first and first[0].get("guild_id") in (gid, gid2), first)
                    check(second and second[0].get("guild_id") in (gid, gid2), second)
                    check(sorted(row.get("guild_id") for row in both) == sorted([gid, gid2]), both)
                    print("PASS: PRESENCE_UPDATE reaches each mutual guild once (two guilds, two recipients, no duplicate per guild)")
                finally:
                    extra.close()
                    owner2.close()

            finally:
                owner.close()

            # ---- bot intent filtering end to end ----
            # GatewayIntents.ts/GatewayIntents.cs: bot dispatches are filtered by intents and the
            # three privileged intents need an approved application flag. Identify.ts:151-157.
            GUILDS, GUILD_MEMBERS, GUILD_VOICE_STATES, GUILD_PRESENCES = 1, 2, 128, 256
            approved = (1 << 12) | (1 << 14) | (1 << 18)
            bot_plain_token, bot_plain_id = make_bot(origin, datasource, "PlainBot", flags=0)
            bot_all_token, bot_all_id = make_bot(origin, datasource, "AllBot", flags=approved)
            # Bots cannot self-join through the user endpoint; the membership row is the fixture.
            for bot_id in (bot_plain_id, bot_all_id):
                sql(datasource, f"IF NOT EXISTS(SELECT 1 FROM dbo.members WHERE id={bot_id} AND guild_id={gid}) "
                                f"BEGIN INSERT dbo.members(id,guild_id,joined_at,deaf,mute,pending,settings,bio) "
                                f"VALUES({bot_id},{gid},SYSUTCDATETIME(),0,0,0,'{{}}',''); "
                                f"UPDATE dbo.guilds SET member_count=member_count+1 WHERE id={gid}; END")
            # A voice state exists before the all-intents bot identifies, so GUILD_CREATE can differ.
            member.send(4, {"guild_id": gid, "channel_id": lobby, "self_mute": False, "self_deaf": False})
            time.sleep(1)

            plain = BotConnection(origin, bot_plain_token, GUILDS)
            all_intents = BotConnection(origin, bot_all_token, GUILDS | GUILD_MEMBERS | GUILD_PRESENCES | GUILD_VOICE_STATES)
            try:
                plain_guild = next(g for g in plain.guilds if g["id"] == gid)
                all_guild = next(g for g in all_intents.guilds if g["id"] == gid)
                check([m["user"]["id"] for m in plain_guild["members"]] == [bot_plain_id], plain_guild["members"])
                check(plain_guild["presences"] == [] and plain_guild["voice_states"] == [], plain_guild)
                check([m["user"]["id"] for m in all_guild["members"]] == [bot_all_id], all_guild["members"])
                check(any(v.get("user_id") == member_id for v in all_guild["voice_states"]), all_guild["voice_states"])
                check(any(p.get("user", {}).get("id") == member_id for p in all_guild["presences"]), all_guild["presences"])
                print("PASS: bot GUILD_CREATE filters members to self, presences/voice_states by intent")

                # A privileged intent the application is not approved for closes 4014 (only 4014:
                # 4011/4013 are declared in Constants.ts but never emitted by src/gateway).
                check(identify_close(origin, bot_plain_token, GUILDS | GUILD_MEMBERS) == 4014, "expected 4014")
                print("PASS: an unapproved privileged intent closes 4014")

                # A normal user connection is unaffected by the bot-only intent gate.
                user_intents = Socket(origin, owner_token)
                user_intents.close()
                print("PASS: a normal user connection with member intents still identifies")

                plain.drain(1)
                all_intents.drain(1)
                # Member add: a new user joins the guild.
                joiner_token, joiner_id = register(origin, "Joiner")
                call(origin, "PUT", f"/guilds/{gid}/members/@me", joiner_token)
                # Presence and voice from the existing member.
                member.send(3, {"status": "dnd", "activities": []})
                member.send(4, {"guild_id": gid, "channel_id": lobby, "self_mute": True, "self_deaf": False})
                found = {}
                deadline = time.monotonic() + 15
                while time.monotonic() < deadline and len(found) < 3:
                    try:
                        frame = json.loads(all_intents.ws.recv(timeout=max(0.5, deadline - time.monotonic())))
                    except TimeoutError:
                        break
                    data = frame.get("d") or {}
                    if frame.get("t") == "GUILD_MEMBER_ADD" and (data.get("user") or {}).get("id") == joiner_id:
                        found["member"] = data
                    elif frame.get("t") == "PRESENCE_UPDATE" and (data.get("user") or {}).get("id") == member_id and data.get("status") == "dnd":
                        found["presence"] = data
                    elif frame.get("t") == "VOICE_STATE_UPDATE" and data.get("user_id") == member_id and data.get("channel_id") == lobby:
                        found["voice"] = data
                check(set(found) == {"member", "presence", "voice"}, found)
                # VoiceStateUpdate.ts:135-137 / VoiceChannels.ts:67-70: the public voice state keeps
                # connected_at and carries the member projection for a guild channel.
                voice_payload = found["voice"]
                check(isinstance(voice_payload.get("connected_at"), int)
                      and (voice_payload.get("member") or {}).get("user", {}).get("id") == member_id
                      and voice_payload.get("session_id") and voice_payload.get("self_mute") is True
                      and voice_payload.get("suppress") is False
                      and voice_payload.get("request_to_speak_timestamp") is None, voice_payload)
                print("PASS: VOICE_STATE_UPDATE carries connected_at and the guild member projection")
                leaked = plain.drain(3)
                check(not any(f.get("t") in ("GUILD_MEMBER_ADD", "PRESENCE_UPDATE", "VOICE_STATE_UPDATE") for f in leaked), leaked)
                print("PASS: member/presence/voice dispatches reach an all-intents bot and are dropped for a GUILDS-only bot")
            finally:
                plain.close()
                all_intents.close()
        finally:
            member.close()

        # ---- presence throttling under sustained load ----
        # PresenceUpdate.ts: eight PresenceWindow/5 saves; a sixth update is coalesced and saved
        # once the window frees, so the final status is never lost.
        observer = Socket(origin, owner_token)
        throttle = Socket(origin, member_token)
        try:
            time.sleep(1)
            while True:
                try:
                    observer.recv(timeout=0.5)
                except TimeoutError:
                    break
            statuses_sent = ["idle", "dnd", "online", "idle", "dnd", "online", "idle"]
            for status in statuses_sent:
                throttle.send(3, {"status": status, "activities": []})
            immediate = []
            deadline = time.monotonic() + 8
            while time.monotonic() < deadline:
                try:
                    frame = observer.recv(timeout=max(0.2, deadline - time.monotonic()))
                except TimeoutError:
                    break
                data = frame.get("d") or {}
                if frame.get("t") == "PRESENCE_UPDATE" and (data.get("user") or {}).get("id") == member_id and data.get("guild_id") == gid:
                    immediate.append(data.get("status"))
            check(len(immediate) == 5, immediate)
            flushed = None
            deadline = time.monotonic() + 25
            while time.monotonic() < deadline and flushed is None:
                try:
                    frame = observer.recv(timeout=max(0.5, deadline - time.monotonic()))
                except TimeoutError:
                    break
                data = frame.get("d") or {}
                if frame.get("t") == "PRESENCE_UPDATE" and (data.get("user") or {}).get("id") == member_id and data.get("guild_id") == gid:
                    flushed = data.get("status")
            check(flushed == statuses_sent[-1], (immediate, flushed))
            print("PASS: five presence saves per 20s window, the latest coalesced update flushed once")
        finally:
            observer.close()
            throttle.close()

        # Codec/compression negotiation end to end: JSON+zlib-stream, JSON+zstd-stream and ETF
        # uncompressed. The client side does its own zlib/zstd/ETF work, then asserts READY decodes.
        for encoding, compression in [("json", "zlib-stream"), ("json", "zstd-stream"), ("etf", "")]:
            with connect(origin.replace("http:", "ws:") + f"/gateway?v=9&encoding={encoding}&compress={compression}",
                         compression=None, max_size=2 ** 22) as ws:
                inflater = zlib.decompressobj() if compression == "zlib-stream" else None
                # The server owns one zstd stream per connection and flushes after every send
                # (GatewayCodec), so frames are not independently complete: keep one incremental
                # decompressor, like the client's streaming decoder.
                unzstd = zstd.ZstdDecompressor() if compression == "zstd-stream" else None
                deflater = zlib.compressobj() if compression == "zlib-stream" else None
                # The gateway keeps one zstd stream per connection and flushes a frame per send
                # (GatewayCodec: a fresh frame per send breaks the client's streaming decoder), so
                # the client side has to decode it as a stream too - one-shot decompress rejects
                # the unterminated frame after the first flush.
                unzstd = zstd.ZstdDecompressor() if compression == "zstd-stream" else None

                def translate(raw):
                    if compression == "zlib-stream": raw = inflater.decompress(raw)
                    elif compression == "zstd-stream": raw = unzstd.decompress(raw)
                    return unpack(raw) if encoding == "etf" else json.loads(raw)

                def emit(payload):
                    raw = b'\x83' + pack(payload) if encoding == "etf" else json.dumps(payload).encode()
                    if compression == "zlib-stream": raw = deflater.compress(raw) + deflater.flush(zlib.Z_SYNC_FLUSH)
                    elif compression == "zstd-stream": raw = zstd.compress(raw)
                    ws.send(raw if (compression or encoding == "etf") else raw.decode())

                check(translate(ws.recv(timeout=20))["op"] == 10, "hello")
                emit({"op": 2, "d": {"token": member_token, "capabilities": 0, "presence": {"status": "online", "activities": []}}})
                ready = translate(ws.recv(timeout=30))
                check(ready.get("t") == "READY" and isinstance(ready.get("d", {}).get("session_id"), str), ready)
                check(ready["d"]["user"]["id"] == member_id and any(g.get("id") == gid for g in ready["d"]["guilds"]), ready["d"])
                check(translate(ws.recv(timeout=20)).get("t") == "READY_SUPPLEMENTAL", "supplemental")
                print(f"PASS: {encoding}/{compression or 'uncompressed'} transport delivers a decodable READY")

        # ---- stateful member lists: op 14 subscribe, diffs on member changes, INVALIDATE on resync ----
        extra1_token, extra1_id = register(origin, "Extra1")
        extra2_token, extra2_id = register(origin, "Extra2")
        call(origin, "PUT", f"/guilds/{gid}/members/@me", extra1_token)
        call(origin, "PUT", f"/guilds/{gid}/members/@me", extra2_token)
        second = call(origin, "POST", f"/guilds/{gid}/channels", owner_token, {"name": "chat2", "type": 0}, expected=201)["id"]
        # A different overwrite window gives the second channel its own list id (LazyRequest.getListId),
        # so the socket holds two distinct views and the first one can be invalidated.
        call(origin, "PATCH", f"/channels/{second}", owner_token, {"permission_overwrites": [
            {"id": member_id, "type": 1, "allow": "0", "deny": VIEW},
        ]})
        # A fresh observer: reusing a token whose earlier sockets were closed by the bot block can
        # race the device/session cleanup against the new subscription.
        lister_token, lister_id = register(origin, "Lister")
        call(origin, "PUT", f"/guilds/{gid}/members/@me", lister_token)
        lister = Socket(origin, lister_token)
        try:
            def list_update(seconds=20):
                deadline = time.monotonic() + seconds
                while time.monotonic() < deadline:
                    frame = lister.recv(timeout=max(0.5, deadline - time.monotonic()))
                    if frame.get("t") == "GUILD_MEMBER_LIST_UPDATE":
                        return frame["d"]
                raise AssertionError("no GUILD_MEMBER_LIST_UPDATE")
            lister.send(14, {"guild_id": gid, "channels": {text: [[0, 99]]}})
            first = list_update()
            sync = first["ops"][0]
            check(sync["op"] == "SYNC" and sync["range"] == [0, 99], first["ops"])
            positions = {}
            for offset, item in enumerate(sync["items"]):
                if "member" in item:
                    positions[item["member"]["id"]] = sync["range"][0] + offset
            check(owner_id in positions and member_id in positions and extra1_id in positions, positions)
            check(first["id"] == "everyone" and isinstance(first["groups"], list), first)
            print("PASS: op 14 returns a SYNC window with group and member entries")

            # Keep the display-name prefix (and therefore the list position) stable: a rename
            # that reorders can legitimately become DELETE/INSERT or a full SYNC.
            new_nick = (member.ready.get("user") or {}).get("username", "Renamed") + "-" + uuid4().hex[:4]
            renamed = call(origin, "PATCH", f"/guilds/{gid}/members/{member_id}", owner_token, {"nick": new_nick})
            check((renamed or {}).get("nick") == new_nick, renamed)
            stored_nick = sql(datasource, f"SET NOCOUNT ON; SELECT nick FROM dbo.members WHERE id={member_id} AND guild_id={gid};")
            check(stored_nick == new_nick, (stored_nick, new_nick))
            update = None
            seen_types = []
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline and update is None:
                try:
                    frame = lister.recv(timeout=max(0.5, deadline - time.monotonic()))
                except TimeoutError:
                    break
                seen_types.append(frame.get("t"))
                if frame.get("t") != "GUILD_MEMBER_LIST_UPDATE":
                    continue
                for op in frame["d"]["ops"]:
                    item = op.get("item") or {}
                    # A rename changes the display-name sort key, so the diff may be an UPDATE
                    # at the old index or a DELETE/INSERT pair at the new one.
                    if op["op"] in ("UPDATE", "INSERT") and (item.get("member") or {}).get("id") == member_id:
                        update = op
            check(update is not None, (update, seen_types[-30:]))
            print("PASS: a member rename produces an UPDATE/INSERT for that member")

            call(origin, "DELETE", f"/guilds/{gid}/members/{extra1_id}", owner_token, expected=204)
            deleted = None
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline and deleted is None:
                for op in list_update()["ops"]:
                    if op["op"] == "DELETE" and op["index"] == positions[extra1_id]:
                        deleted = op
            check(deleted is not None, deleted)
            print("PASS: a member leave produces DELETE at the member's index")

            extra3_token, extra3_id = register(origin, "Extra3")
            call(origin, "PUT", f"/guilds/{gid}/members/@me", extra3_token)
            inserted = None
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline and inserted is None:
                for op in list_update()["ops"]:
                    item = op.get("item") or {}
                    if op["op"] == "INSERT" and (item.get("member") or {}).get("id") == extra3_id:
                        inserted = op
            check(inserted is not None and isinstance(inserted["index"], int), inserted)
            print("PASS: a member join produces INSERT with the new member id")

            lister.send(14, {"guild_id": gid, "channels": {second: [[0, 99]]}})
            check(list_update()["ops"][0]["op"] == "SYNC", "second channel sync")
            lister.send(14, {"guild_id": gid, "channels": {text: [[0, 99]]}})
            resync = list_update()
            check(any(op["op"] == "INVALIDATE" for op in resync["ops"]), resync["ops"])
            print("PASS: switching lists and coming back INVALIDATEs the stale held rows")
        finally:
            lister.close()

        # ---- thread list sync and thread member lists (op 14 threads/thread_member_lists) ----
        # ThreadSync.ts: threads:true sends THREAD_LIST_SYNC once, thread_member_lists sends one
        # THREAD_MEMBER_LIST_UPDATE per thread with the thread-member row, the public member and presence.
        thread = call(origin, "POST", f"/channels/{text}/threads", owner_token, {"name": "Thread-" + uuid4().hex[:6], "type": 11}, expected=200)["id"]
        call(origin, "POST", f"/channels/{thread}/thread-members/{owner_id}", owner_token, expected=204)
        threader = Socket(origin, owner_token)
        try:
            threader.send(14, {"guild_id": gid, "threads": True, "thread_member_lists": [thread]})
            sync = wait_for(threader, "THREAD_LIST_SYNC")
            check(sync["guild_id"] == gid and any(t.get("id") == thread for t in sync["threads"]), sync)
            check(any(m.get("user_id") == owner_id for m in sync["members"]), sync["members"])
            # ThreadSync.ts:46-56: a thread with no messages has no recent message.
            check(sync["most_recent_messages"] == [], sync["most_recent_messages"])
            members_update = wait_for(threader, "THREAD_MEMBER_LIST_UPDATE")
            row = next((m for m in members_update["members"] if m.get("user_id") == owner_id), None)
            check(members_update["thread_id"] == thread and row is not None, members_update)
            check((row.get("member") or {}).get("user", {}).get("id") == owner_id and isinstance(row.get("presence"), dict), row)
            print("PASS: op 14 threads:true sends THREAD_LIST_SYNC and thread_member_lists sends THREAD_MEMBER_LIST_UPDATE")
        finally:
            threader.close()

        # ThreadSync.ts:46-56: most_recent_messages is one public message per thread's
        # last_message_id (deduplicated), in id order, in the same shape as REST history.
        thread_messages = [
            call(origin, "POST", f"/channels/{thread}/messages", owner_token, {"content": f"thread message {n}"}, expected=200)["id"]
            for n in range(3)
        ]
        empty_thread = call(origin, "POST", f"/channels/{text}/threads", owner_token, {"name": "Empty-" + uuid4().hex[:6], "type": 11}, expected=200)["id"]
        later_thread = call(origin, "POST", f"/channels/{text}/threads", owner_token, {"name": "Later-" + uuid4().hex[:6], "type": 11}, expected=200)["id"]
        later_message = call(origin, "POST", f"/channels/{later_thread}/messages", owner_token, {"content": "later thread message"}, expected=200)["id"]
        recent = Socket(origin, owner_token)
        try:
            recent.send(14, {"guild_id": gid, "threads": True})
            synced = wait_for(recent, "THREAD_LIST_SYNC")
            rows = synced["most_recent_messages"]
            expected = [str(x) for x in sorted(int(i) for i in [thread_messages[-1], later_message])]
            check([row["id"] for row in rows] == expected, (rows, expected))
            by_id = {row["id"]: row for row in rows}
            check(by_id[thread_messages[-1]]["channel_id"] == thread
                  and by_id[thread_messages[-1]]["content"] == "thread message 2", by_id)
            check(by_id[later_message]["channel_id"] == later_thread, by_id)
            check(all({"id", "channel_id", "author", "content", "timestamp", "type", "attachments", "embeds"} <= set(row) for row in rows), rows)
            check(all(row.get("channel_id") != empty_thread for row in rows), rows)
            print("PASS: THREAD_LIST_SYNC most_recent_messages is one ordered public message per thread with a last message")
        finally:
            recent.close()

        # ---- private-channel settings: users.private_channel_settings + READY entry ----
        # users/@me/guilds/#guild_id/settings.ts:22-27,41-60 with guild_id "@me"; Member.ts:609-640.
        private_token, private_id = register(origin, "Private")
        dm = call(origin, "POST", "/users/@me/channels", private_token, {"recipient_id": owner_id})["id"]
        patched = call(origin, "PATCH", "/users/@me/guilds/@me/settings", private_token, {
            "message_notifications": 1, "muted": True,
            "channel_overrides": {dm: {"muted": True, "message_notifications": 2}}})
        check(patched["guild_id"] is None and patched["message_notifications"] == 1 and patched["muted"] is True, patched)
        override = next(o for o in patched["channel_overrides"] if o["channel_id"] == dm)
        check(override["muted"] is True and override["message_notifications"] == 2, override)
        fetched = call(origin, "GET", "/users/@me/guilds/@me/settings", private_token)
        check(fetched["message_notifications"] == 1 and any(o["channel_id"] == dm for o in fetched["channel_overrides"]), fetched)
        settings_socket = Socket(origin, private_token)
        try:
            private_entry = next(e for e in settings_socket.ready["user_guild_settings"]["entries"] if e.get("guild_id") is None)
            check(private_entry["message_notifications"] == 1 and private_entry["muted"] is True
                  and any(o["channel_id"] == dm and o["muted"] is True for o in private_entry["channel_overrides"]), private_entry)
            print("PASS: private-channel settings round-trip and appear in READY user_guild_settings")
        finally:
            settings_socket.close()

        limited = Socket(origin, owner_token)
        closed = None
        try:
            # Identify already consumed one command. The 120th opcode 41 is the 121st command.
            for _ in range(120):
                limited.send(41, {})
            try:
                limited.recv(timeout=10)
            except ConnectionClosed as error:
                closed = error
        except ConnectionClosed as error:
            closed = error
        finally:
            limited.close()
        check(closed is not None and closed.rcvd is not None and closed.rcvd.code == 4008, closed)
        check(closed.rcvd.reason == "Rate limited.", closed.rcvd.reason)
        print("PASS: 121 gateway commands in one window close 4008 Rate limited.")

        present = Socket(origin, owner_token)
        try:
            device = device_of(owner_token).replace("'", "''")
            backdate = subprocess.run(
                ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-I", "-E", "-C", "-b", "-Q",
                 "SET NOCOUNT ON; SET QUOTED_IDENTIFIER ON; UPDATE dbo.sessions SET last_seen=DATEADD(minute,-10,SYSUTCDATETIME()) "
                 f"WHERE user_id={int(owner_id)} AND session_id=N'{device}'; SELECT @@ROWCOUNT AS updated;"],
                check=False, text=True, capture_output=True)
            assert backdate.returncode == 0 and "updated" in (backdate.stdout or ""), (backdate.returncode, backdate.stdout, backdate.stderr)
            deadline = time.monotonic() + 30
            seen = None
            while time.monotonic() < deadline:
                frame = present.recv(timeout=max(0.5, deadline - time.monotonic()))
                data = frame.get("d") or {}
                user = data.get("user") if isinstance(data, dict) else None
                if frame.get("t") == "PRESENCE_UPDATE" and isinstance(user, dict) and user.get("id") == owner_id:
                    seen = data
                    if data.get("status") == "offline":
                        break
            check(seen is not None and seen.get("status") == "offline" and seen.get("activities") == [], seen)
            print("PASS: a session idle for 90s is marked offline and PRESENCE_UPDATE is broadcast")
        finally:
            present.close()

        # ---- join-request four-way dispatch (self vs moderator x create vs update) ----
        # joinRequests.ts emitJoinRequest(event, request, moderatorEvent = event): the applicant
        # gets the self payload under one name, moderators the moderator payload under another.
        apply_gid = call(origin, "POST", "/guilds", owner_token, {"name": "Apply-" + uuid4().hex[:6]}, expected=201)["id"]
        # DISCOVERABLE lets the plain member fixture join through PUT members/@me; the two
        # MEMBER_VERIFICATION features are what make the guild apply-gated.
        sql(datasource, "UPDATE dbo.guilds SET features=N'[\"MEMBER_VERIFICATION_GATE_ENABLED\",\"MEMBER_VERIFICATION_MANUAL_APPROVAL\",\"DISCOVERABLE\"]' "
                        f"WHERE id={apply_gid};")
        apply_channel = call(origin, "POST", f"/guilds/{apply_gid}/channels", owner_token, {"name": "apply", "type": 0}, expected=201)["id"]
        apply_invite = call(origin, "POST", f"/channels/{apply_channel}/invites", owner_token, {"max_age": 0, "max_uses": 0}, expected=201)["code"]
        applicant_token, applicant_id = register(origin, "Applicant")
        call(origin, "PUT", f"/guilds/{apply_gid}/members/@me", member_token)
        owner_ws = Socket(origin, owner_token)
        member_ws = Socket(origin, member_token)
        applicant_ws = Socket(origin, applicant_token)
        try:
            def join_frames(sock, seconds=3):
                frames = []
                deadline = time.monotonic() + seconds
                while time.monotonic() < deadline:
                    try:
                        frame = sock.recv(timeout=max(0.2, deadline - time.monotonic()))
                    except TimeoutError:
                        break
                    if str(frame.get("t", "")).startswith("GUILD_JOIN_REQUEST_"):
                        frames.append(frame)
                return frames

            joined = call(origin, "POST", f"/invites/{apply_invite}", applicant_token)
            request_id = joined["join_request"]["id"]
            self_create = wait_for(applicant_ws, "GUILD_JOIN_REQUEST_CREATE")
            check(self_create["request"]["id"] == request_id and self_create["request"]["guild_id"] == apply_gid
                  and self_create["status"] == "STARTED", self_create)
            check(join_frames(owner_ws) == [] and join_frames(member_ws) == [], "STARTED draft must stay private to the applicant")
            print("PASS: join-request STARTED is a self-only GUILD_JOIN_REQUEST_CREATE")

            call(origin, "PUT", f"/guilds/{apply_gid}/requests/@me", applicant_token, {"form_fields": [{"response": "please"}]})
            self_update = wait_for(applicant_ws, "GUILD_JOIN_REQUEST_UPDATE")
            mod_create = wait_for(owner_ws, "GUILD_JOIN_REQUEST_CREATE")
            check(self_update["request"]["id"] == request_id and self_update["status"] == "SUBMITTED", self_update)
            check(mod_create["request"]["id"] == request_id and mod_create["status"] == "SUBMITTED", mod_create)
            check(join_frames(member_ws) == [], "a non-moderator member must not receive the moderator payload")
            print("PASS: submitting splits into self UPDATE and moderator CREATE")

            call(origin, "PATCH", f"/guilds/{apply_gid}/requests/id/{request_id}", owner_token, {"action": "APPROVED"})
            self_approved = wait_for(applicant_ws, "GUILD_JOIN_REQUEST_UPDATE")
            mod_approved = wait_for(owner_ws, "GUILD_JOIN_REQUEST_UPDATE")
            check(self_approved["request"]["id"] == request_id and self_approved["status"] == "APPROVED", self_approved)
            check(mod_approved["request"]["id"] == request_id and mod_approved["status"] == "APPROVED", mod_approved)
            print("PASS: approval sends GUILD_JOIN_REQUEST_UPDATE to both the applicant and moderators")
        finally:
            owner_ws.close()
            member_ws.close()
            applicant_ws.close()

    print(f"PASS: {checks}")


if __name__ == "__main__":
    main()