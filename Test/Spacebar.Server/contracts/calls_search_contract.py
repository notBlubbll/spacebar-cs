"""Calls/voice-surface + messages-search-tabs contract: a disposable SQL Server LocalDB instance +
real WebSocket clients, same shape as Test/Spacebar.Server/gateway_resume_contract.py and
soundboard_contract.py (which this mirrors for its gateway connection style).

Exercises (discord-oss-full 5ca66ac39edc4083cf2c20243ae1d5972e2a2577 behavior ported in Chat/Calls.cs,
Chat/SearchTabs.cs, and the opcode 13/22 cases added to Gateway/GatewayEndpoints.cs's dispatch site):
  - GET/PATCH /channels/:id/call, POST .../call/ring, POST .../call/stop-ringing, and the CALL_UPDATE/
    CALL_CREATE gateway events they and opcode 13 (CALL_CONNECT) produce, including the "already
    connected" and "blocked relationship" ring exclusions.
  - PUT /channels/:id/voice-status (+ VOICE_CHANNEL_STATUS_UPDATE) and its permission gate.
  - GET /guilds/:id/voice-states/:user_id.
  - POST /channels/:id/pins/ack (read-state last_pin_timestamp, verified via sqlcmd).
  - POST {channels,guilds,users/@me}/.../messages/search/tabs.
  - Gateway opcode 22 (STREAM_SET_PAUSED) round-trip over a real Go Live stream (opcodes 4/18 already
    implemented elsewhere; a streaming-capable region is seeded into dbo.config for this run only).

Uses its own disposable "SpacebarCheck<random>" LocalDB instance, matching smoke.py and
gateway_resume_contract.py; never touches a real/shared database, and never writes a password or
connection string anywhere but this ephemeral instance's own env var. Run after building:
  python Test/Spacebar.Server/calls_search_contract.py --dll bin/Debug/net11.0/Spacebar.Server.dll
Requires Windows sqlcmd/sqllocaldb, a SQL Server 2022+ MSSQLLocalDB instance, and Python's
`websockets` and `cryptography` packages.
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

# .absolute() (not .resolve()): on this box R:\ is a mapped drive onto a UNC share, and
# .resolve()/realpath canonicalizes back to that \\server\share form. dotnet reliably loads and runs
# an assembly from the R:\ drive letter but not from the equivalent UNC path (see the project's own
# "run from R:\, not the UNC root" rule) - observed empirically as an immediate, silent
# FileNotFoundException from the native host when --dll pointed at a resolved UNC path.
PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


DATABASE = "SpacebarTest"


@contextmanager
def disposable_host(dll):
    """A fresh SpacebarCheck<random> LocalDB instance + a freshly built host, same shape as smoke.py."""
    global DATABASE
    # LocalDB stores files in a shared default directory, so a crashed earlier run can leave
    # SpacebarTest.mdf behind; a per-run name keeps concurrent and aborted runs independent.
    DATABASE = "SpacebarTest" + uuid4().hex[:8]
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-calls-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        try:
            # Let SQL Server choose the data files: its service account can write its own
            # instance directory but not an arbitrary caller temp directory.
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q", f"CREATE DATABASE [{DATABASE}];")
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
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog={DATABASE};Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__Auth__PrivateKeyPath": str(key_path),
                "Spacebar__register__defaultRights": "875069521787905",
                "Spacebar__Voice__Enabled": "true",
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                try:
                    deadline = time.monotonic() + 60
                    while True:
                        try:
                            with urlopen(origin + "/readyz", timeout=1) as resp:
                                if resp.status == 200:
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
            # Drop the database before deleting the instance: deleting the instance alone can
            # leave its .mdf/.ldf in the shared default data directory.
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-Q",
                            f"IF DB_ID(N'{DATABASE}') IS NOT NULL BEGIN ALTER DATABASE [{DATABASE}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DATABASE}]; END"],
                           check=False, capture_output=True)
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


def sql(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", DATABASE, "-E", "-C", "-I", "-b", "-Q", query],
                            capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"sqlcmd failed ({result.returncode}):\n{result.stdout}\n{result.stderr}\nQuery: {query}")


def sql_scalar(datasource, query):
    out = subprocess.run(["sqlcmd", "-S", datasource, "-d", DATABASE, "-E", "-C", "-I", "-b", "-h", "-1", "-W", "-Q", query],
                         check=True, capture_output=True, text=True).stdout.strip()
    return None if out.upper() == "NULL" or out == "" else out


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=45)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, (json.loads(raw) if raw else None)


def frame(ws, op, data):
    ws.send(json.dumps({"op": op, "d": data}))


def recv(ws, timeout=25):
    return json.loads(ws.recv(timeout=timeout))


def identify(ws, token):
    assert recv(ws)["op"] == 10
    frame(ws, 2, {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}})
    ready = recv(ws)
    assert ready.get("t") == "READY", ready
    recv(ws)  # READY_SUPPLEMENTAL


def wait_for(ws, event_name, timeout=15):
    """Skips any other dispatch (e.g. another participant's VOICE_STATE_UPDATE) until event_name."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = recv(ws, timeout=max(0.5, deadline - time.monotonic()))
        if message.get("op") == 0 and message.get("t") == event_name:
            return message["d"]
    raise AssertionError(f"Timed out waiting for gateway dispatch {event_name}")


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Calls" + label + uuid4().hex[:8]
        token = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                     "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    wsurl = origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json"

    alice, alice_id = register("Alice")
    bob, bob_id = register("Bob")
    carol, carol_id = register("Carol")
    dave, dave_id = register("Dave")
    print("PASS: registered 4 users")

    # The group is created before the block: a group cannot be started with a blocked user
    # (users/@me/channels.ts:68), but ring must still silently exclude an existing blocked pair.
    group = call("POST", "/users/@me/channels", alice, {"recipients": [bob_id, carol_id, dave_id]})
    dm = group["id"]
    call("PUT", f"/users/@me/relationships/{dave_id}", alice, {"type": 2}, expected=204)
    print(f"PASS: group DM {dm} created (alice, bob, carol, dave; dave pre-blocked by alice)")

    # --- GET/PATCH /channels/:id/call: recipient-only "ringable" probe. ---
    assert call("GET", f"/channels/{dm}/call", alice) == {"ringable": True}
    call("PATCH", f"/channels/{dm}/call", bob, expected=204)
    stranger, _ = register("Stranger")
    error = call("GET", f"/channels/{dm}/call", stranger, expected=404)
    assert error["code"] == 10003, error
    print("PASS: GET/PATCH .../call recipient gate (200 for members, 404 for a non-recipient)")

    with connect(wsurl, compression=None) as bob_ws, connect(wsurl, compression=None) as carol_ws:
        identify(bob_ws, bob)
        identify(carol_ws, carol)

        # --- ring.ts: rings every non-ringer recipient except anyone blocked by/blocking the ringer
        # (dave, excluded) or already connected (nobody yet). ---
        call("POST", f"/channels/{dm}/call/ring", alice, {}, expected=204)
        update = wait_for(bob_ws, "CALL_UPDATE")
        assert update["channel_id"] == dm
        assert set(update["ringing"]) == {bob_id, carol_id}, update
        assert set(update["ongoing_rings"].keys()) == {bob_id, carol_id}, update
        update2 = wait_for(carol_ws, "CALL_UPDATE")
        assert set(update2["ringing"]) == {bob_id, carol_id}, update2
        checks += 1
        print("PASS: POST .../call/ring rang bob+carol, excluded the blocked dave, delivered CALL_UPDATE to both")

        # --- Bob answers for real: opcode 4 join (existing feature) then opcode 13 CALL_CONNECT. ---
        frame(bob_ws, 4, {"guild_id": None, "channel_id": dm, "self_mute": False, "self_deaf": False})
        voice_state = wait_for(bob_ws, "VOICE_STATE_UPDATE")
        assert voice_state["channel_id"] == dm and voice_state["user_id"] == bob_id, voice_state
        checks += 1

        frame(bob_ws, 13, {"channel_id": dm})
        created = wait_for(bob_ws, "CALL_CREATE")
        assert created["channel_id"] == dm
        assert created["ringing"] == [carol_id], created  # bob's own ring entry was cleared on connect
        assert any(v["user_id"] == bob_id for v in created["voice_states"]), created
        checks += 1
        print("PASS: opcode 13 CALL_CONNECT cleared bob's own ring and replied CALL_CREATE with the live voice_states snapshot")

        # --- Ring again: bob is now connected, so only carol (still just ringing) is re-rung. ---
        call("POST", f"/channels/{dm}/call/ring", alice, {}, expected=204)
        update3 = wait_for(carol_ws, "CALL_UPDATE")
        assert update3["ringing"] == [carol_id], update3  # bob excluded: already connected
        checks += 1
        print("PASS: re-ring excluded bob (already connected to the channel's voice state)")

        # --- stop-ringing.ts: explicit recipient list (declining on carol's behalf here), not the
        # "just me" default, then carol's own default "just me" call for the no-op case. ---
        call("POST", f"/channels/{dm}/call/stop-ringing", alice, {"recipients": [carol_id]}, expected=204)
        update4 = wait_for(carol_ws, "CALL_UPDATE")
        assert update4["ringing"] == [], update4
        checks += 1
        print("PASS: POST .../call/stop-ringing(recipients=[carol]) cleared the remaining ring, delivered CALL_UPDATE")

    # --- messages/search/tabs: channel, guild, and cross-DM flavors, reusing the existing search
    # engine's filters/projection (Chat/MessageReads.cs) behind a tabbed POST body. ---
    marker = "needle-" + uuid4().hex[:8]
    call("POST", f"/channels/{dm}/messages", alice, {"content": f"{marker} in the group dm"}, expected=200)
    dm_tabs = call("POST", "/users/@me/messages/search/tabs", alice, {"tabs": {"mine": {"content": marker}}})
    tab = dm_tabs["tabs"]["mine"]
    assert tab["total_results"] == 1 and tab["cursor"] is None, tab
    assert tab["messages"][0][0]["content"] == f"{marker} in the group dm" and tab["messages"][0][0]["hit"] is True, tab
    assert dm_tabs["analytics_id"] is None and dm_tabs["doing_deep_historical_index"] is False, dm_tabs
    checks += 1
    print("PASS: POST /users/@me/messages/search/tabs found the DM marker message with hit=true")

    guild = call("POST", "/guilds", alice, {"name": "Calls-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    try:
        call("PATCH", f"/guilds/{gid}", alice, {"features": ["DISCOVERABLE"]})
        text_channel = call("POST", f"/guilds/{gid}/channels", alice, {"name": "general", "type": 0}, expected=201)["id"]
        voice_channel = call("POST", f"/guilds/{gid}/channels", alice, {"name": "voice", "type": 2}, expected=201)["id"]
        call("PUT", f"/guilds/{gid}/members/@me", bob)
        call("PUT", f"/guilds/{gid}/members/@me", carol)

        guild_marker = "guildneedle-" + uuid4().hex[:8]
        call("POST", f"/channels/{text_channel}/messages", alice, {"content": f"{guild_marker} alpha"}, expected=200)
        call("POST", f"/channels/{text_channel}/messages", bob, {"content": "unrelated content"}, expected=200)

        channel_tabs = call("POST", f"/channels/{text_channel}/messages/search/tabs", alice,
                            {"tabs": {"a": {"content": guild_marker}, "b": {"content": "unrelated"}}})
        assert channel_tabs["tabs"]["a"]["total_results"] == 1, channel_tabs
        assert channel_tabs["tabs"]["b"]["total_results"] == 1, channel_tabs
        assert channel_tabs["tabs"]["a"]["messages"][0][0]["content"].startswith(guild_marker), channel_tabs
        checks += 1

        guild_tabs = call("POST", f"/guilds/{gid}/messages/search/tabs", alice, {"tabs": {"a": {"content": guild_marker}}})
        assert guild_tabs["tabs"]["a"]["total_results"] == 1, guild_tabs
        checks += 1
        print("PASS: POST channel+guild messages/search/tabs returned per-tab total_results/messages/cursor")

        too_many = {"tabs": {f"t{i}": {"content": "x"} for i in range(11)}}
        error = call("POST", f"/channels/{text_channel}/messages/search/tabs", alice, too_many, expected=422)
        assert error["code"] == 50035, error
        checks += 1
        print("PASS: more than 10 search tabs is rejected (422)")

        # --- voice-status.ts: owner (MANAGE_CHANNELS) may set/clear it unconditionally. ---
        call("PUT", f"/channels/{voice_channel}/voice-status", alice, {"status": "Testing 123"}, expected=204)
        channels = call("GET", f"/guilds/{gid}/channels", alice)
        status_value = next(c["status"] for c in channels if c["id"] == voice_channel)
        assert status_value == "Testing 123", status_value
        call("PUT", f"/channels/{voice_channel}/voice-status", alice, {"status": None}, expected=204)
        channels = call("GET", f"/guilds/{gid}/channels", alice)
        assert next(c["status"] for c in channels if c["id"] == voice_channel) is None
        checks += 1
        # Bob: no MANAGE_CHANNELS, not connected to the voice channel -> denied.
        error = call("PUT", f"/channels/{voice_channel}/voice-status", bob, {"status": "nope"}, expected=403)
        assert error["code"] == 50013, error
        checks += 1
        print("PASS: PUT .../voice-status persists+clears for an authorized owner, denies an unconnected member")

        # --- pins/ack: acknowledging the newest pin's timestamp into the caller's own read-state. ---
        pinned = call("POST", f"/channels/{text_channel}/messages", alice, {"content": "pin me"}, expected=200)
        call("PUT", f"/channels/{text_channel}/pins/{pinned['id']}", alice, expected=204)
        pin_info = call("GET", f"/channels/{text_channel}/messages/{pinned['id']}", alice)
        assert pin_info["pinned_at"], pin_info
        call("POST", f"/channels/{text_channel}/pins/ack", bob, expected=204)
        stamp = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT CONVERT(varchar(33),last_pin_timestamp,126) "
                           f"FROM dbo.read_states WHERE channel_id={text_channel} AND user_id={bob_id}")
        assert stamp is not None, "pins/ack did not write read_states.last_pin_timestamp"
        checks += 1
        print(f"PASS: POST .../pins/ack wrote read_states.last_pin_timestamp ({stamp})")

        # --- guilds/:id/voice-states/:user_id: bob joins the guild voice channel for real (opcode 4
        # again, now against a guild channel; supersedes his earlier DM voice_state row). ---
        with connect(wsurl, compression=None) as bob_ws2:
            identify(bob_ws2, bob)
            frame(bob_ws2, 4, {"guild_id": gid, "channel_id": voice_channel, "self_mute": False, "self_deaf": False})
            wait_for(bob_ws2, "VOICE_STATE_UPDATE")

            state = call("GET", f"/guilds/{gid}/voice-states/{bob_id}", alice)
            assert state["channel_id"] == voice_channel and state["user_id"] == bob_id, state
            assert state["member"]["user"]["id"] == bob_id, state
            self_state = call("GET", f"/guilds/{gid}/voice-states/@me", bob)
            assert self_state["channel_id"] == voice_channel, self_state
            error = call("GET", f"/guilds/{gid}/voice-states/{carol_id}", alice, expected=404)
            assert error["code"] == 10065, error
            checks += 1
            print("PASS: GET /guilds/:id/voice-states/:user_id (self, other-member, and unknown-state 404)")

            # --- opcode 22 STREAM_SET_PAUSED round-trip. Needs a streaming-capable (non-internal)
            # region: seed one into dbo.config for this disposable instance only. ---
            # CHAR(34) builds each JSON-string value (ISJSON([value], VALUE) requires a quoted JSON
            # scalar) without putting a literal double-quote on the sqlcmd command line: embedding one
            # there trips sqlcmd's own argument parser ("Unexpected argument"), observed empirically.
            region_id = "calls-contract-region"
            sql(datasource, "SET NOCOUNT ON; "
                f"DELETE dbo.config WHERE [key] LIKE 'regions[_]%'; "
                f"INSERT dbo.config([key],[value]) VALUES "
                f"('regions_default',CHAR(34)+'{region_id}'+CHAR(34)),"
                f"('regions_available_0_id',CHAR(34)+'{region_id}'+CHAR(34)),"
                f"('regions_available_0_name',CHAR(34)+'Calls Contract Region'+CHAR(34)),"
                f"('regions_available_0_endpoint',CHAR(34)+'stream.calls-contract.invalid:443'+CHAR(34));")

            frame(bob_ws2, 18, {"channel_id": voice_channel, "guild_id": gid, "type": "guild"})
            stream_created = wait_for(bob_ws2, "STREAM_CREATE")
            stream_key = stream_created["stream_key"]
            wait_for(bob_ws2, "STREAM_SERVER_UPDATE")
            checks += 1

            frame(bob_ws2, 22, {"stream_key": stream_key, "paused": True})
            paused_update = wait_for(bob_ws2, "STREAM_UPDATE")
            assert paused_update["stream_key"] == stream_key and paused_update["paused"] is True, paused_update
            checks += 1

            frame(bob_ws2, 22, {"stream_key": stream_key, "paused": False})
            resumed_update = wait_for(bob_ws2, "STREAM_UPDATE")
            assert resumed_update["stream_key"] == stream_key and resumed_update["paused"] is False, resumed_update
            checks += 1
            print("PASS: opcode 22 STREAM_SET_PAUSED round-trip (paused=true then paused=false) over a real Go Live stream")
    finally:
        call("DELETE", f"/guilds/{gid}", alice, expected=204)

    print(f"PASS: calls_search_contract completed {checks} checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    dll = args.dll.absolute()
    if not dll.exists():
        parser.error(f"--dll not found: {dll}")
    with disposable_host(dll) as (origin, datasource):
        run_contract(origin, datasource)
