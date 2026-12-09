"""Gateway behavior beyond route registration.

Upstream discord-oss e9d908f3:
  - opcodes/RequestChannelStatuses.ts returns guild channels whose status is not null and
    that the caller can VIEW_CHANNEL
  - events/Message.ts closes 4008 "Rate limited." after 120 non-heartbeat commands in 60s
  - util/Utils.ts expirePresences marks sessions offline 90s after last_seen and broadcasts

    python Test/Spacebar.Server/contracts/gateway_behavior_contract.py --dll bin/Debug/net11.0/Spacebar.Server.dll

Uses a disposable ZircordCheck<random> LocalDB. Never touches a real Spacebar database.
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
    instance = "ZircordCheck" + uuid4().hex[:12]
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

        member = Socket(origin, member_token)
        try:
            listed = statuses(member, gid)
            check(listed["guild_id"] == gid, listed)
            found = {item["id"]: item["status"] for item in listed["channels"]}
            check(found.get(lobby) == "lobby open" and secret not in found and text not in found, found)
            print("PASS: opcode 36 returns viewable non-null channel statuses only")

            experiments = member.ready.get("experiments")
            check(isinstance(experiments, list) and len(experiments) == 1 and len(experiments[0]) == 8, experiments)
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
            check(isinstance(member.ready["connected_accounts"], list), member.ready["connected_accounts"])
            check(isinstance(member.ready["guild_join_requests"], list), member.ready["guild_join_requests"])
            check("required_action" not in member.ready or isinstance(member.ready["required_action"], str), member.ready.get("required_action"))
            entries = member.ready["user_guild_settings"]["entries"]
            check(isinstance(entries, list) and all(isinstance(e, dict) and e.get("version", 0) > 0 for e in entries), entries)
            merged = member.supplemental.get("merged_members")
            check(isinstance(merged, list) and len(merged) == len(member.ready["guilds"]), merged)
            print("PASS: READY carries the account-derived fields and supplemental merged_members per guild")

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
                    "entity_metadata": {"location": "Gateway venue"}}, expected=200)
                created = wait_for(owner, "GUILD_SCHEDULED_EVENT_CREATE")
                check(created["id"] == event["id"] and created["guild_id"] == gid and created["creator_id"] == owner_id
                      and created["status"] == 1 and created["entity_type"] == 3
                      and created["entity_metadata"] == {"location": "Gateway venue"}
                      and created["image"] is None and created["guild_scheduled_event_exceptions"] == [], created)
                call(origin, "PATCH", f"/guilds/{gid}/scheduled-events/{event['id']}", owner_token, {"name": "Gateway edited"})
                updated = wait_for(owner, "GUILD_SCHEDULED_EVENT_UPDATE")
                check(updated["id"] == event["id"] and updated["name"] == "Gateway edited" and updated["guild_id"] == gid, updated)
                call(origin, "DELETE", f"/guilds/{gid}/scheduled-events/{event['id']}", owner_token, expected=204)
                deleted = wait_for(owner, "GUILD_SCHEDULED_EVENT_DELETE")
                check(deleted["id"] == event["id"] and deleted["guild_id"] == gid, deleted)
                print("PASS: GUILD_SCHEDULED_EVENT_CREATE/UPDATE/DELETE payloads")
            finally:
                owner.close()
        finally:
            member.close()

        # Codec/compression negotiation end to end: JSON+zlib-stream, JSON+zstd-stream and ETF
        # uncompressed. The client side does its own zlib/zstd/ETF work, then asserts READY decodes.
        for encoding, compression in [("json", "zlib-stream"), ("json", "zstd-stream"), ("etf", "")]:
            with connect(origin.replace("http:", "ws:") + f"/gateway?v=9&encoding={encoding}&compress={compression}",
                         compression=None, max_size=2 ** 22) as ws:
                inflater = zlib.decompressobj() if compression == "zlib-stream" else None
                deflater = zlib.compressobj() if compression == "zlib-stream" else None

                def translate(raw):
                    if compression == "zlib-stream": raw = inflater.decompress(raw)
                    elif compression == "zstd-stream": raw = zstd.decompress(raw)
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
        lister = Socket(origin, owner_token)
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

            call(origin, "PATCH", f"/guilds/{gid}/members/{member_id}", owner_token, {"nick": "Renamed-" + uuid4().hex[:5]})
            update = None
            deadline = time.monotonic() + 20
            while time.monotonic() < deadline and update is None:
                for op in list_update()["ops"]:
                    item = op.get("item") or {}
                    if op["op"] == "UPDATE" and (item.get("member") or {}).get("id") == member_id:
                        update = op
            check(update is not None and update["index"] == positions[member_id], update)
            print("PASS: a member rename produces UPDATE at the member's index")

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

    print(f"PASS: {checks}")


if __name__ == "__main__":
    main()