"""Living-room gateway contract: GUILD_ROOM_UPDATE / GUILD_ROOM_DISCONNECT audience.

Upstream (discord-oss e9d908f3):
  - connect/update emit GUILD_ROOM_UPDATE to sockets that canSee the voice channel
  - VoiceChannels.occupancyChanged emits GUILD_ROOM_DISCONNECT when a seated user leaves
  - listener.ts drops both events unless opts.guild_id, opts.channel_id and canSee match
  - LIVING_ROOM_DISABLED (channel flag bit 30) makes the room routes Unknown Channel and
    must not produce a room event

    python Test/Spacebar.Server/gateway_room_disconnect_contract.py --dll bin/Debug/net11.0/Spacebar.Server.dll

Uses a disposable SpacebarCheck<random> LocalDB. Never touches a real Spacebar database.
"""
import argparse
import json
import os
import socket as socket_module
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from websockets.sync.client import connect

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"
VIEW = "1024"  # VIEW_CHANNEL
DISABLED = 1 << 30


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


@contextmanager
def disposable_host(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-room-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        for _ in range(40):
            probe = subprocess.run(("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q", "SELECT 1;"), capture_output=True)
            if probe.returncode == 0: break
            time.sleep(0.5)
        try:
            account = os.environ.get("USERDOMAIN", "") + "\\" + os.environ.get("USERNAME", "")
            subprocess.run(("icacls", str(Path(directory)), "/grant", account + ":(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F"), capture_output=True)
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
                    yield origin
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


def register(origin, label):
    name = "Room" + label + uuid4().hex[:6]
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
        ready = json.loads(self.ws.recv(timeout=20))
        assert ready.get("t") == "READY", ready
        supplemental = json.loads(self.ws.recv(timeout=20))
        assert supplemental.get("t") == "READY_SUPPLEMENTAL", supplemental
        self.ws.send(json.dumps({"op": 1, "d": {}}))
        ack = json.loads(self.ws.recv(timeout=20))
        assert ack["op"] == 11, ack

    def send(self, op, data):
        self.ws.send(json.dumps({"op": op, "d": data}))

    def drain(self, seconds=1.5):
        found = []
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            try:
                message = json.loads(self.ws.recv(timeout=max(0.05, deadline - time.monotonic())))
            except TimeoutError:
                break
            if message.get("op") == 0:
                found.append(message)
        return found

    def close(self):
        self.ws.close()


def room_events(frames, name, user_id=None):
    matched = []
    for frame in frames:
        if frame.get("t") != name:
            continue
        data = frame.get("d") or {}
        if user_id is not None and data.get("user_id") != user_id:
            continue
        matched.append(data)
    return matched


def overwrite(user_id):
    return {"id": user_id, "type": 1, "allow": "0", "deny": VIEW}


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

    with disposable_host(dll) as origin:
        owner_token, owner_id = register(origin, "Owner")
        member_token, member_id = register(origin, "Member")
        hidden_token, hidden_id = register(origin, "Hidden")
        gid = call(origin, "POST", "/guilds", owner_token, {"name": "Rooms-" + uuid4().hex[:6]}, expected=201)["id"]
        call(origin, "PATCH", f"/guilds/{gid}", owner_token, {"features": ["DISCOVERABLE"]})
        call(origin, "PUT", f"/guilds/{gid}/members/@me", member_token)
        call(origin, "PUT", f"/guilds/{gid}/members/@me", hidden_token)
        room = call(origin, "POST", f"/guilds/{gid}/channels", owner_token, {"name": "living", "type": 2}, expected=201)["id"]
        call(origin, "PATCH", f"/channels/{room}", owner_token, {"permission_overwrites": [overwrite(hidden_id)]})

        owner = Socket(origin, owner_token)
        member = Socket(origin, member_token)
        hidden = Socket(origin, hidden_token)
        try:
            for sock in (owner, member, hidden):
                sock.drain(0.3)

            member.send(4, {"guild_id": gid, "channel_id": room, "self_mute": False, "self_deaf": False})
            joined = member.drain(2)
            check(any(frame.get("t") == "VOICE_STATE_UPDATE" and (frame.get("d") or {}).get("channel_id") == room for frame in joined), joined)

            connected = call(origin, "POST", f"/guilds/{gid}/rooms/{room}/connect", member_token, {"position": {"x": 12, "y": 34}, "seat": 3})
            mine = next(user for user in connected["users"] if user["user_id"] == member_id)
            check(mine["position"] == {"x": 12, "y": 34} and mine["seat"] == 3 and "guild_id" not in connected, connected)

            owner_update = room_events(owner.drain(2), "GUILD_ROOM_UPDATE")
            member_update = room_events(member.drain(2), "GUILD_ROOM_UPDATE")
            hidden_update = room_events(hidden.drain(1), "GUILD_ROOM_UPDATE")
            check(len(owner_update) == 1 and owner_update[0]["room_id"] == room, owner_update)
            check(any(user["user_id"] == member_id and user["seat"] == 3 for user in owner_update[0]["users"]), owner_update)
            check(len(member_update) == 1 and member_update[0]["room_id"] == room, member_update)
            check(hidden_update == [], hidden_update)
            print("PASS: connect emits GUILD_ROOM_UPDATE only to viewers")

            member.send(4, {"guild_id": gid, "channel_id": None, "self_mute": False, "self_deaf": False})
            owner_leave = room_events(owner.drain(2), "GUILD_ROOM_DISCONNECT", member_id)
            member_leave = room_events(member.drain(2), "GUILD_ROOM_DISCONNECT", member_id)
            hidden_leave = room_events(hidden.drain(1), "GUILD_ROOM_DISCONNECT", member_id)
            check(len(owner_leave) == 1 and owner_leave[0]["room_id"] == room and owner_leave[0]["user_id"] == member_id, owner_leave)
            check(len(member_leave) == 1 and member_leave[0]["room_id"] == room, member_leave)
            check(hidden_leave == [], hidden_leave)
            print("PASS: voice leave emits GUILD_ROOM_DISCONNECT to the channel audience")

            member.send(4, {"guild_id": gid, "channel_id": room, "self_mute": False, "self_deaf": False})
            member.drain(2)
            call(origin, "POST", f"/guilds/{gid}/rooms/{room}/connect", member_token, {"seat": 1})
            for sock in (owner, member, hidden):
                sock.drain(1.5)
            call(origin, "PATCH", f"/channels/{room}", owner_token, {"permission_overwrites": [overwrite(hidden_id), overwrite(member_id)]})
            owner_hide = room_events(owner.drain(2), "GUILD_ROOM_DISCONNECT", member_id)
            member_hide = room_events(member.drain(2), "GUILD_ROOM_DISCONNECT", member_id)
            hidden_hide = room_events(hidden.drain(1), "GUILD_ROOM_DISCONNECT", member_id)
            check(len(owner_hide) == 1 and owner_hide[0]["room_id"] == room, owner_hide)
            check(member_hide == [], member_hide)
            check(hidden_hide == [], hidden_hide)
            print("PASS: channel hide emits GUILD_ROOM_DISCONNECT only to members who can still see it")

            call(origin, "PATCH", f"/channels/{room}", owner_token, {"permission_overwrites": [overwrite(hidden_id)]})
            member.send(4, {"guild_id": gid, "channel_id": room, "self_mute": False, "self_deaf": False})
            member.drain(2)
            call(origin, "POST", f"/guilds/{gid}/rooms/{room}/connect", member_token, {"seat": 2})
            for sock in (owner, member, hidden):
                sock.drain(1.5)
            call(origin, "DELETE", f"/guilds/{gid}/members/{member_id}", member_token, expected=204)
            owner_guild = room_events(owner.drain(2), "GUILD_ROOM_DISCONNECT", member_id)
            hidden_guild = room_events(hidden.drain(1), "GUILD_ROOM_DISCONNECT", member_id)
            check(len(owner_guild) == 1 and owner_guild[0]["user_id"] == member_id and owner_guild[0]["room_id"] == room, owner_guild)
            check(hidden_guild == [], hidden_guild)
            print("PASS: guild leave emits GUILD_ROOM_DISCONNECT to the remaining audience")

            owner.send(4, {"guild_id": gid, "channel_id": room, "self_mute": False, "self_deaf": False})
            owner.drain(2)
            for sock in (owner, hidden):
                sock.drain(0.4)
            call(origin, "PATCH", f"/channels/{room}", owner_token, {"flags": DISABLED})
            flag_frames = owner.drain(1.2)
            hidden_flag = hidden.drain(0.8)
            status, body = http(origin, "POST", f"/guilds/{gid}/rooms/{room}/connect", owner_token, {"seat": 1})
            after = owner.drain(1.0)
            check(status == 404, (status, body))
            check(room_events(flag_frames + after, "GUILD_ROOM_UPDATE") == [], flag_frames + after)
            check(room_events(flag_frames + after, "GUILD_ROOM_DISCONNECT") == [], flag_frames + after)
            check(room_events(hidden_flag, "GUILD_ROOM_UPDATE") == [] and room_events(hidden_flag, "GUILD_ROOM_DISCONNECT") == [], hidden_flag)
            print("PASS: LIVING_ROOM_DISABLED emits no room event and rejects connect")
        finally:
            for sock in (owner, member, hidden):
                try:
                    sock.close()
                except Exception:
                    pass

    print(f"PASS: {checks} gateway room-disconnect checks")


if __name__ == "__main__":
    main()
