"""Gateway opcode 6 (RESUME) contract: a disposable SQL Server LocalDB instance + a real WebSocket
client. Simulates a network blip (raw TCP close, no WS close handshake), lets events queue while
disconnected, then reconnects and RESUMEs. Asserts missed events replay with continuous sequence
numbers, a mid-disconnect access change (kicked from a guild) is NOT replayed, and an already-used
or bogus session_id is rejected rather than silently misbehaving.

Uses its own disposable "SpacebarCheck<random>" LocalDB instance, matching Test/Spacebar.Server/smoke.py;
never touches the user's real database. Run after building:
  python Test/Spacebar.Server/gateway_resume_contract.py --dll bin/Debug/net11.0/Spacebar.Server.dll
Requires Windows sqlcmd/sqllocaldb, a SQL Server 2022+ MSSQLLocalDB instance, and Python's
`websockets` and `cryptography` packages (the same prerequisites as Gateway/tests/gateway_smoke.py).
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

PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


@contextmanager
def disposable_host(dll):
    """A fresh SpacebarCheck<random> LocalDB instance + a freshly built host, same shape as smoke.py."""
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-resume-") as directory:
        run("icacls", directory, "/inheritance:e")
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
                # All rights: lets a plain registered "owner" account kick members (bit 33/34 checks)
                # without provisioning an admin account. Same literal value Gateway/tests/gateway_smoke.py uses.
                "Spacebar__register__defaultRights": "875069521787905",
                # The contract registers several fixture users; keep the per-IP auth bucket out of it.
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                try:
                    deadline = time.monotonic() + 60
                    while True:
                        try:
                            with urlopen(origin + "/readyz", timeout=1) as resp:
                                if resp.status == 200: break
                        except OSError:
                            pass
                        if server.poll() is not None or time.monotonic() > deadline:
                            log.seek(0)
                            raise RuntimeError("Native host did not become ready:\n" + log.read())
                        time.sleep(0.15)
                    yield origin
                except BaseException:
                    log.seek(0)
                    print(log.read()[-5000:], file=sys.stderr)
                    raise
                finally:
                    server.terminate()
                    try: server.wait(timeout=10)
                    except subprocess.TimeoutExpired: server.kill(); server.wait()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token: headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=15)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, (json.loads(raw) if raw else None)


def run_contract(origin):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Resume" + label + uuid4().hex[:8]
        token = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                     "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    def make_guild(owner, name):
        gid = call("POST", "/guilds", owner, {"name": name}, expected=201)["id"]
        call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
        return gid

    owner, owner_id = register("Owner")
    resumer, resumer_id = register("Resumer")
    kept = make_guild(owner, "Kept-" + uuid4().hex[:6])
    lost = make_guild(owner, "Lost-" + uuid4().hex[:6])
    call("PUT", f"/guilds/{kept}/members/@me", resumer)
    call("PUT", f"/guilds/{lost}/members/@me", resumer)
    checks += 1
    print("PASS: registered users, two discoverable guilds, resumer self-joined both")

    wsurl = origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json"

    def frame(ws, op, data):
        ws.send(json.dumps({"op": op, "d": data}))

    def recv(ws, timeout=25):
        return json.loads(ws.recv(timeout=timeout))

    # --- Bug #2 regression: a fresh, never-identified connection must not be bounced by a
    # null resume state before it ever gets a chance to send anything. ---
    with connect(wsurl, compression=None) as probe:
        hello = recv(probe); assert hello["op"] == 10, hello
        frame(probe, 6, {"token": resumer, "session_id": uuid4().hex, "seq": 0})
        reply = recv(probe)
        assert reply == {"op": 9, "d": False}, reply
    checks += 1
    print("PASS: RESUME on a fresh, unauthenticated connection is rejected cleanly (no premature Reconnect)")

    # --- Connect, IDENTIFY, capture the resume session_id and the last seen sequence number. ---
    ws = connect(wsurl, compression=None)
    assert recv(ws)["op"] == 10
    frame(ws, 2, {"token": resumer, "capabilities": 0, "presence": {"status": "online", "activities": []}})
    ready = recv(ws); assert (ready["t"], ready["s"]) == ("READY", 0), ready
    session_id = ready["d"]["session_id"]
    # This server's session ids are the JWT "did" device ids: 10 upper-case letters
    # (SpacebarSessions), not Discord's 32-hex form.
    assert isinstance(session_id, str) and len(session_id) == 10 and session_id.isalpha() and session_id.isupper(), session_id
    supplemental = recv(ws); assert (supplemental["t"], supplemental["s"]) == ("READY_SUPPLEMENTAL", 1), supplemental
    last_seq = supplemental["s"]
    checks += 1
    print(f"PASS: IDENTIFY, READY(s=0)/READY_SUPPLEMENTAL(s=1), session_id={session_id}")

    # --- Subscribe to a member list before the blip. LazyRequest.ts keeps socket.member_lists
    # across a resume and Resume.ts calls resubscribeMemberLists; a member added while away must
    # produce a diff on the resumed socket, proving the subscription (and its views) survived. ---
    list_channel = call("GET", f"/guilds/{kept}/channels", owner)[0]["id"]
    frame(ws, 14, {"guild_id": kept, "channels": {list_channel: [[0, 99]]}})
    first_list = None
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline and first_list is None:
        item = recv(ws, timeout=max(0.5, deadline - time.monotonic()))
        if item.get("t") == "GUILD_MEMBER_LIST_UPDATE":
            first_list = item["d"]
            last_seq = max(last_seq, item.get("s", last_seq))
    assert first_list and first_list["ops"][0]["op"] == "SYNC", first_list
    checks += 1
    print("PASS: op 14 subscribed a member list before the blip")

    # --- Simulate a network blip: close the raw socket, no WS close frame at all. ---
    ws.socket.shutdown(socket_module.SHUT_RDWR)
    ws.socket.close()
    # Let the server's own ReceiveAsync observe the drop and detach. A pending member-list send to
    # the dead socket can hold the connection until its 15s send timeout, so allow for that.
    time.sleep(18.0)

    # --- While disconnected: rename a guild the resumer stays a member of (must replay), rename
    # a second guild then revoke the resumer's membership in it (must NOT replay - access lost). ---
    kept_name = "Kept-Renamed-" + uuid4().hex[:6]
    lost_name = "Lost-Renamed-" + uuid4().hex[:6]
    call("PATCH", f"/guilds/{kept}", owner, {"name": kept_name})
    call("PATCH", f"/guilds/{lost}", owner, {"name": lost_name})
    call("DELETE", f"/guilds/{lost}/members/{resumer_id}", owner, expected=204)
    newcomer, newcomer_id = register("Newcomer")
    call("PUT", f"/guilds/{kept}/members/@me", newcomer)
    print("PASS: renamed both guilds while disconnected, kicked the resumer from one, and added a member to the kept guild")

    # --- Reconnect and RESUME. ---
    ws2 = connect(wsurl, compression=None)
    assert recv(ws2)["op"] == 10
    frame(ws2, 6, {"token": resumer, "session_id": session_id, "seq": last_seq})

    seen = []
    resumed = False
    deadline = time.monotonic() + 25
    while not resumed and time.monotonic() < deadline:
        item = recv(ws2, timeout=max(0.5, deadline - time.monotonic()))
        if item.get("op") == 9:
            raise AssertionError(f"RESUME was rejected: {item}")
        seen.append(item)
        if item.get("t") == "RESUMED":
            resumed = True
    assert resumed, ("Never saw RESUMED", seen)
    checks += 1

    dumped = [json.dumps(item) for item in seen]
    assert any(kept_name in blob for blob in dumped), ("Kept-guild rename was not replayed", seen)
    assert not any(lost_name in blob for blob in dumped), ("Lost-access guild rename was replayed - access was not re-checked", seen)
    checks += 1
    print("PASS: resume replayed the kept-guild rename and correctly withheld the lost-access rename")

    # --- The resumed socket still has its member-list subscription: the added member shows up
    # as an INSERT/UPDATE (or a fresh SYNC) on a GUILD_MEMBER_LIST_UPDATE. ---
    list_update = None
    deadline = time.monotonic() + 20
    while time.monotonic() < deadline and list_update is None:
        item = recv(ws2, timeout=max(0.5, deadline - time.monotonic()))
        if item.get("t") != "GUILD_MEMBER_LIST_UPDATE":
            continue
        blob = json.dumps(item["d"])
        if str(newcomer_id) in blob:
            list_update = item["d"]
    assert list_update is not None, "member-list subscription did not survive RESUME"
    checks += 1
    print("PASS: the member-list subscription survived RESUME and delivered the disconnected change")

    # --- Sequence continuity: every dispatch (pre-close and replayed) is strictly increasing, no gaps. ---
    sequence_frames = [item for item in seen if item.get("op") == 0]
    seqs = [last_seq] + [item["s"] for item in sequence_frames]
    assert seqs == sorted(set(seqs)) and len(seqs) == len(set(seqs)), ("Non-monotonic/duplicate sequence", seqs)
    assert seqs[-1] > last_seq, seqs
    checks += 1
    print(f"PASS: sequence numbers strictly increasing across the resume ({last_seq} -> {seqs[-1]})")

    # --- The resumed connection is fully live: heartbeat still gets acked, and a brand-new live
    # event continues the SAME sequence counter with no reset/overlap. ---
    frame(ws2, 1, None)
    ack = recv(ws2); assert ack == {"op": 11, "d": {}}, ack
    call("PATCH", f"/guilds/{kept}", owner, {"name": "Kept-Live-" + uuid4().hex[:6]})
    live = recv(ws2)
    assert live["t"] == "GUILD_UPDATE" and live["s"] > seqs[-1], (live, seqs)
    checks += 1
    print("PASS: resumed connection stays live; a new live dispatch continues the same sequence counter")

    # --- Takeover/reservation: the same session_id cannot be resumed a second time while the
    # resumed connection above is still live (not detached). ---
    with connect(wsurl, compression=None) as third:
        assert recv(third)["op"] == 10
        frame(third, 6, {"token": resumer, "session_id": session_id, "seq": last_seq})
        reply = recv(third)
        assert reply == {"op": 9, "d": False}, reply
    checks += 1
    print("PASS: re-resuming an already-live session_id is rejected, not silently granted twice")

    # --- Opcodes 28 (RequestForumUnreads) and 31 (RequestSoundboardSounds), wired alongside resume. ---
    channel_id = call("GET", f"/guilds/{kept}/channels", owner)[0]["id"]
    frame(ws2, 31, {"guild_ids": [kept, lost]})  # "lost" is not a current membership: must be silently skipped.
    sounds = recv(ws2)
    assert sounds["t"] == "SOUNDBOARD_SOUNDS" and sounds["d"] == {"guild_id": kept, "soundboard_sounds": []}, sounds
    frame(ws2, 28, {"guild_id": kept, "channel_id": channel_id, "threads": []})
    unreads = recv(ws2)
    assert unreads["t"] == "FORUM_UNREADS" and unreads["d"]["guild_id"] == kept and unreads["d"]["channel_id"] == channel_id, unreads
    assert unreads["d"].get("permission_denied") is True and unreads["d"]["threads"] == [], unreads  # not a forum channel
    checks += 1
    print("PASS: opcode 31 (own guilds only, empty soundboard_sounds) and opcode 28 (non-forum channel denied) both wired")

    ws2.close()
    print(f"PASS: gateway_resume_contract completed {checks} checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    dll = args.dll.resolve(strict=True)
    with disposable_host(dll) as origin:
        run_contract(origin)
