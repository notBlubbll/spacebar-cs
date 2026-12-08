"""Contract for the newly ported latest discord-oss surfaces:
- POST /api/guilds/{guild_id}/bulk/role
- the six /api/guilds/{guild_id}/rooms/{room_id} living-room endpoints

Uses a disposable ZircordCheck<random> LocalDB instance only. Run after a successful build:
    python Test/Spacebar.Server/latest_parity_routes_contract.py --dll Server/Spacebar.Server/bin/Debug/net11.0/Spacebar.Server.dll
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

PROJECT = Path(__file__).absolute().parents[3] / "Server" / "Spacebar.Server"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


@contextmanager
def disposable_host(dll):
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-latest-parity-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket_module.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                origin = f"http://127.0.0.1:{sock.getsockname()[1]}"
            key_path = Path(directory) / "instance.pem"
            key_path.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
                serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "ASPNETCORE_URLS": origin,
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__Auth__PrivateKeyPath": str(key_path),
                "Spacebar__register__defaultRights": "875069521787905",
                "Spacebar__Voice__Enabled": "true",
                # Isolate this contract from unrelated route budgets; the dedicated rate/mail contract owns rate testing.
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                try:
                    deadline = time.monotonic() + 120
                    while True:
                        try:
                            with urlopen(origin + "/readyz", timeout=1) as response:
                                if response.status == 200:
                                    break
                        except OSError:
                            pass
                        if server.poll() is not None or time.monotonic() > deadline:
                            log.seek(0)
                            raise RuntimeError("Native host did not become ready:\n" + log.read())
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


def sql(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query],
                            capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"sqlcmd failed ({result.returncode}):\n{result.stdout}\n{result.stderr}\nQuery: {query}")


def request(origin, method, path, token=None, body=None, expected=200):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = token
    req = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(req, timeout=15)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        parsed = json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else raw
    assert response.status == expected, (method, path, response.status, parsed)
    return parsed


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        result = request(origin, method, path, token, body, expected)
        checks += 1
        return result

    def register(label):
        name = "Latest" + label + uuid4().hex[:6]
        token = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "Check!" + uuid4().hex,
            "date_of_birth": "1995-01-01", "consent": True,
        })["token"]
        user_id = call("GET", "/auth/whoami", token)["id"]
        return token, user_id

    owner, owner_id = register("Owner")
    member, member_id = register("Member")
    outsider, outsider_id = register("Outsider")
    gid = call("POST", "/guilds", owner, {"name": "Latest-" + uuid4().hex[:6]}, expected=201)["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
    call("PUT", f"/guilds/{gid}/members/@me", member)
    call("PUT", f"/guilds/{gid}/members/@me", outsider)
    role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "LatestRole"})
    role_id = role["id"]
    print("PASS: users, guild memberships and role fixture")

    # --- POST /guilds/{guild_id}/bulk/role -------------------------------------------------------
    first = call("POST", f"/guilds/{gid}/bulk/role", owner,
                 {"user_ids": [member_id], "role_ids": [role_id], "action": "add"}, expected=200)
    assert first == {"applied_user_ids": [member_id], "unchanged_user_ids": [], "failed": []}, first
    assert role_id in call("GET", f"/guilds/{gid}/members/{member_id}", owner)["roles"]
    unchanged = call("POST", f"/guilds/{gid}/bulk/role", owner,
                     {"user_ids": [member_id], "role_ids": [role_id], "action": "add"}, expected=200)
    assert unchanged == {"applied_user_ids": [], "unchanged_user_ids": [member_id], "failed": []}, unchanged
    removed = call("POST", f"/guilds/{gid}/bulk/role", owner,
                   {"user_ids": [member_id], "role_ids": [role_id], "action": "remove"}, expected=200)
    assert removed == {"applied_user_ids": [member_id], "unchanged_user_ids": [], "failed": []}, removed
    missing = call("POST", f"/guilds/{gid}/bulk/role", owner,
                   {"user_ids": ["999999"], "role_ids": [role_id], "action": "add"}, expected=200)
    assert missing["failed"][0]["reason"] == "UNKNOWN_MEMBER", missing
    call("POST", f"/guilds/{gid}/bulk/role", owner,
         {"user_ids": [member_id], "role_ids": [role_id], "action": "maybe"}, expected=400)
    print("PASS: bulk role add/remove, unchanged targets, unknown-member failures and action validation")

    # --- living rooms -------------------------------------------------------------------------------
    room = call("POST", f"/guilds/{gid}/channels", owner, {"name": "Living", "type": 2}, expected=201)["id"]
    base_call_id = max(int(uuid4().hex[:12], 16), 1)
    for index, user_id in enumerate((owner_id, member_id)):
        sql(datasource, f"""
            IF NOT EXISTS(SELECT 1 FROM dbo.voice_states WHERE user_id={user_id})
            INSERT dbo.voice_states(id,user_id,channel_id,guild_id,session_id,deaf,mute,self_deaf,self_mute,self_video,suppress)
            VALUES({base_call_id + index},{user_id},{room},{gid},N'latestparity{index}',0,0,0,0,0,0);
            ELSE UPDATE dbo.voice_states SET channel_id={room},guild_id={gid} WHERE user_id={user_id};
        """)
    snapshot = call("GET", f"/guilds/{gid}/rooms/{room}", owner)
    assert snapshot["room_id"] == room and snapshot["background"] == 1
    assert {user["user_id"] for user in snapshot["users"]} == {owner_id, member_id}
    assert all(user["position"] == {"x": 50, "y": 50} and user["seat"] == 0 for user in snapshot["users"])

    updated = call("POST", f"/guilds/{gid}/rooms/{room}/connect", owner,
                   {"position": {"x": 25.5, "y": 75}, "seat": 4})
    mine = next(user for user in updated["users"] if user["user_id"] == owner_id)
    assert mine["position"] == {"x": 25.5, "y": 75} and mine["seat"] == 4
    updated = call("POST", f"/guilds/{gid}/rooms/{room}/update", member,
                   {"user_position": {"x": 10, "y": 20}, "user_seat": 9})
    theirs = next(user for user in updated["users"] if user["user_id"] == member_id)
    assert theirs["position"] == {"x": 10, "y": 20} and theirs["seat"] == 9
    call("POST", f"/guilds/{gid}/rooms/{room}/update", owner, {"background": 0}, expected=200)
    layout = call("POST", f"/guilds/{gid}/rooms/{room}/update", owner, {"background": 1}, expected=200)
    assert layout["background"] == 1

    interactions = call("GET", f"/guilds/{gid}/rooms/{room}/interactions", owner)
    assert interactions["recipients"] == [member_id]
    assert interactions["props"]["duck"] == {"count": 0, "at": 0}
    call("POST", f"/guilds/{gid}/rooms/{room}/interactions", owner, {"action": "duck"}, expected=204)
    call("POST", f"/guilds/{gid}/rooms/{room}/interactions", owner, {"action": "duck"}, expected=429)
    cooldown = call("GET", f"/guilds/{gid}/rooms/{room}/interactions", owner)
    assert cooldown["props"]["duck"]["count"] == 1

    call("POST", f"/guilds/{gid}/rooms/{room}/letters", owner,
         {"recipient_id": member_id, "text": "hello room"}, expected=204)
    received = call("GET", f"/guilds/{gid}/rooms/{room}/interactions", member)
    assert len(received["letters"]) == 1 and received["letters"][0]["text"] == "hello room"
    assert received["letters"][0]["sender_id"] == owner_id
    print("PASS: room snapshot, seats/positions, object cooldowns and letter delivery")

    call("PATCH", f"/channels/{room}", owner, {"flags": 1 << 30}, expected=200)
    call("GET", f"/guilds/{gid}/rooms/{room}", owner, expected=404)
    print("PASS: LIVING_ROOM_DISABLED hides the room")
    print(f"PASS: {checks} latest-parity route observations")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    dll = args.dll if args.dll.is_absolute() else PROJECT / args.dll
    with disposable_host(dll.resolve(strict=True) if hasattr(dll, "resolve") else dll.absolute()) as (origin, datasource):
        run_contract(origin, datasource)
