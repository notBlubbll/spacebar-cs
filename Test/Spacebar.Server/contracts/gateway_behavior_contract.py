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
from websockets.exceptions import ConnectionClosed
from websockets.sync.client import connect

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"
VIEW = "1024"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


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
        self.ws.send(json.dumps({"op": 1, "d": {}}))
        ack = json.loads(self.ws.recv(timeout=20))
        assert ack["op"] == 11, ack

    def send(self, op, data):
        self.ws.send(json.dumps({"op": op, "d": data}))

    def recv(self, timeout=20):
        return json.loads(self.ws.recv(timeout=timeout))

    def close(self):
        self.ws.close()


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
        finally:
            member.close()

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