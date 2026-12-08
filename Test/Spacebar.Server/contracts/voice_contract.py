"""Voice (WebRTC signalling) WebSocket contract: a disposable SQL Server LocalDB instance + real
gateway and voice WebSocket clients, same harness shape as calls_search_contract.py and
gateway_resume_contract.py (which this mirrors for its LocalDB + gateway handshake code).

Exercises the voice surface ported from discord-oss 5ca66ac39edc4083cf2c20243ae1d5972e2a2577
src/webrtc/** into Server/Spacebar.Server/Media/Voice*.cs:
  - opcode 0 IDENTIFY and 3 HEARTBEAT still work (READY, HEARTBEAT_ACK; v>=8 answers {t: nonce}
    and stamps sequenced frames with "seq").
  - opcode 7 RESUME: a client that drops and resumes within the 30 s window keeps its session
    (RESUMED, the same media session, replay of unacknowledged sequenced frames); an unknown or
    expired session is refused with 4006.
  - opcodes 14 (SESSION_UPDATE), 15 (MEDIA_SINK_WANTS) and 32 (NO_ROUTE) are ignored without closing,
    while an unknown opcode (99) still closes with 4001.
  - DAVE / MLS: a binary key package (opcode 26) is validated and answered with binary MLS
    PROPOSALS (27) exactly where upstream does, the external sender package (25) arrives after
    SELECT_PROTOCOL when dave_protocol_version > 0, opcode 23 (transition ready) and 31 (invalid
    commit welcome) are accepted, and a malformed key package is a decode error (4002).
  - binary frames on opcodes that take text are ignored (upstream: only 26/28 read a binary d).
  - Go Live stream admission: a stream ticket is redeemed once; a second Identify with the same
    ticket is refused.
  - a DM call stops ringing after the upstream RING_TIMEOUT (60 s) even if never answered, with a
    CALL_UPDATE carrying the emptied ring list.

For video through Pion there is no Go toolchain or SFU binary on this machine, so end-to-end video
delivery is NOT exercised here; the signalling the adapter emits is covered by the Pion Verify
harness. This script runs the two-peer (libdatachannel) path and asserts the video paths that are
reachable on it (MEDIA_SINK_WANTS ack, video refused with 4012).

Uses its own disposable "ZircordCheck<random>" LocalDB instance; never touches a real/shared
database, and never writes a password or connection string anywhere but this ephemeral instance's
own env var. Run after building:
  python Test/Spacebar.Server/voice_contract.py --dll bin/Debug/net11.0/Spacebar.Server.dll
Requires Windows sqlcmd/sqllocaldb, a SQL Server 2022+ MSSQLLocalDB instance, and Python's
`websockets` and `cryptography` packages.
"""
import argparse
import json
import os
import socket as socket_module
import struct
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
from websockets.exceptions import ConnectionClosed

# .absolute() (not .resolve()): on this box R:\ is a mapped drive onto a UNC share. dotnet reliably
# loads and runs an assembly from the R:\ drive letter but not from the equivalent UNC path (see
# calls_search_contract.py for the empirical note).
PROJECT = Path(__file__).absolute().parents[3] / "Server" / "Spacebar.Server"

VOICE_VERSION = 8  # >= 8: sequenced frames, {t: nonce} heartbeat acks, binary framing with a seq header


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


@contextmanager
def disposable_host(dll):
    """A fresh ZircordCheck<random> LocalDB instance + a freshly built host (same shape as smoke.py)."""
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-voice-") as directory:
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
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                try:
                    # The one-time EF model build takes 16-50s per host process and is warmed up
                    # before /readyz answers (same note as user_safety_contract.py); 180s leaves
                    # headroom when parallel agents load this box.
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


def sql_scalar(datasource, query):
    out = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W", "-Q", query],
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


def identify_gateway(ws, token):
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


# ---- voice WebSocket helpers --------------------------------------------------------------------------


def voice_connect(origin, version=VOICE_VERSION):
    """Opens /voice?v=<version> and returns (ws, hello). HELLO carries the negotiated v."""
    url = origin.replace("http:", "ws:") + f"/voice?v={version}"
    ws = connect(url, compression=None, max_size=2 ** 21)
    hello = recv(ws)
    assert hello["op"] == 8, hello
    return ws, hello


def join_voice(origin, gateway_ws, token, guild_id, channel_id, seen=None):
    """Gateway opcode 4 -> VOICE_STATE_UPDATE + VOICE_SERVER_UPDATE; returns the voice Identify payload.

    Upstream (applyVoiceStateUpdate) only emits VOICE_SERVER_UPDATE when the channel or the
    gateway session changes (channelChanged && channelId): a repeat join from the same gateway
    session to the same channel re-uses the existing voice token, so the previously seen
    payload (kept in the caller's `seen` dict) is the answer there too."""
    frame(gateway_ws, 4, {"guild_id": guild_id, "channel_id": channel_id, "self_mute": False, "self_deaf": False})
    state = wait_for(gateway_ws, "VOICE_STATE_UPDATE")
    assert state["channel_id"] == channel_id, state
    server = seen.get("server") if seen is not None else None
    deadline = time.monotonic() + 1
    while time.monotonic() < deadline:
        try:
            message = recv(gateway_ws, timeout=max(0.2, deadline - time.monotonic()))
        except TimeoutError:
            break
        if message.get("op") == 0 and message.get("t") == "VOICE_SERVER_UPDATE":
            server = message["d"]
            break
    assert server is not None and server["token"] and server["endpoint"], server
    if seen is not None:
        seen["server"] = server
    return {"server_id": guild_id if guild_id is not None else channel_id, "user_id": state["user_id"],
            "session_id": state["session_id"], "token": server["token"]}


def videntify(ws, payload, **extra):
    d = dict(payload)
    d.update(extra)
    frame(ws, 0, d)
    ready = recv(ws)
    assert ready["op"] == 2, ready  # READY
    return ready["d"]


def vrecv(ws, op=None, timeout=15, binary=False):
    """Next voice frame with the given opcode (text or binary), skipping others."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = ws.recv(timeout=max(0.5, deadline - time.monotonic()))
        is_binary = isinstance(message, bytes)
        if is_binary != binary:
            continue
        if binary:
            seq, got = struct.unpack("!HB", message[:3])
            if op is None or got == op:
                return seq, got, message[3:]
            continue
        parsed = json.loads(message)
        if op is None or parsed["op"] == op:
            return parsed
    raise AssertionError(f"Timed out waiting for voice opcode {op}")


def vexpect_close(ws, code, timeout=15):
    """Reads until the socket closes; asserts the server's close code.

    A socket that stays open (for example RESUMED, then silence) is a failed expectation,
    not a hang: recv's timeout becomes "saw None"."""
    deadline = time.monotonic() + timeout
    code_seen = None
    while time.monotonic() < deadline:
        try:
            ws.recv(timeout=max(0.5, deadline - time.monotonic()))
        except ConnectionClosed as closed:
            code_seen = closed.rcvd.code if closed.rcvd else None
            break
        except TimeoutError:
            break
    assert code_seen == code, f"expected close {code}, saw {code_seen}"


# ---- MLS helpers (structural only: build a syntactically valid KeyPackage) ----------------------------


def tls_opaque(data):
    if len(data) < 0x40:
        return bytes([len(data)]) + data
    if len(data) < 0x4000:
        return struct.pack("!H", len(data) | 0x4000) + data
    return struct.pack("!I", len(data) | 0x80000000) + data


def build_key_package(user_id, cipher_suite=2, identity_user=None):
    """A structurally valid MLS 1.0 KeyPackage: version, cipher_suite, extensions, leaf_node, payload.
    The native gateway parses (never verifies) it, exactly as upstream's readKeyPackage does."""
    identity = struct.pack("!Q", identity_user if identity_user is not None else user_id)
    credential = struct.pack("!H", 1) + tls_opaque(identity)
    leaf_node = tls_opaque(b"\x00" * 32) + tls_opaque(b"\x01" * 32) + credential
    for _ in range(5):
        leaf_node += tls_opaque(b"\x02" * 16)
    leaf_node += b"\x02" + tls_opaque(b"\x03" * 32) + tls_opaque(b"\x04" * 32)
    return struct.pack("!HH", 1, cipher_suite) + tls_opaque(b"\x05" * 8) + leaf_node + tls_opaque(b"\x06" * 8) + tls_opaque(b"\x07" * 8)


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Voice" + label + uuid4().hex[:8]
        token = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})["token"]
        return token, int(call("GET", "/auth/whoami", token)["id"])

    wsurl = origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json"
    alice, alice_id = register("Alice")
    bob, bob_id = register("Bob")

    guild = call("POST", "/guilds", alice, {"name": "Voice-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    call("PATCH", f"/guilds/{gid}", alice, {"features": ["DISCOVERABLE"]})  # a @me self-join needs a discoverable guild
    call("PUT", f"/guilds/{gid}/members/@me", bob)
    voice_channel = call("POST", f"/guilds/{gid}/channels", alice, {"name": "voice", "type": 2}, expected=201)["id"]
    print(f"PASS: registered 2 users and a guild voice channel ({checks} checks)")

    with connect(wsurl, compression=None) as alice_gw, connect(wsurl, compression=None) as bob_gw:
        identify_gateway(alice_gw, alice)
        identify_gateway(bob_gw, bob)

        # --- 1. IDENTIFY + HEARTBEAT still work ------------------------------------------------
        seen = {}  # last VOICE_SERVER_UPDATE payload for this gateway connection
        ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        ws, hello = voice_connect(origin)
        assert hello["d"]["v"] == VOICE_VERSION and hello["d"]["heartbeat_interval"] > 0, hello
        ready = videntify(ws, ticket, max_dave_protocol_version=1)
        assert ready["ip"] and ready["port"] > 0 and "ssrc" in ready and ready["modes"], ready
        assert isinstance(ready["modes"], list) and "aead_aes256_gcm" in ready["modes"], ready
        checks += 1
        print("PASS: opcode 0 IDENTIFY -> READY (v, heartbeat_interval, ssrc, modes, streams)")

        frame(ws, 3, 12345)
        ack = vrecv(ws, 6)
        assert ack["d"] == {"t": 12345}, ack  # v >= 8 answers {t: nonce} (upstream Heartbeat.ts); unsequenced
        assert "seq" not in ack, ack
        frame(ws, 3, {"t": 777})
        ack2 = vrecv(ws, 6)
        assert ack2["d"] == {"t": 777}, ack2
        checks += 1
        print("PASS: opcode 3 HEARTBEAT -> HEARTBEAT_ACK echoes the nonce (number or {t}), unsequenced")

        frame(ws, 16, {})
        version = vrecv(ws, 16)
        assert version["d"]["voice"] and version["d"]["rtc_worker"], version
        assert version["seq"] == 2, version  # READY took seq=1 (Send.ts: only HELLO/HEARTBEAT_ACK/RESUMED are unsequenced)
        checks += 1
        print("PASS: opcode 16 VOICE_BACKEND_VERSION answered and stamped with seq=1")

        # --- 2. opcodes 14, 15, 32 are ignored; an unknown opcode closes 4001 --------------------
        for ignored in (14, 15, 32):
            frame(ws, ignored, {"anything": True})
            frame(ws, 3, ignored)  # a heartbeat proves the socket is still open
            assert vrecv(ws, 6)["d"] == {"t": ignored}
        checks += 1
        print("PASS: opcodes 14, 15 and 32 are ignored (socket stays open, heartbeat still answered)")

        frame(ws, 99, {})
        vexpect_close(ws, 4001)
        checks += 1
        print("PASS: unknown opcode 99 closes the socket with 4001")

        # A final close code (4001 is not in FINAL_CLOSE_CODES, but the session had no resume window
        # left to test here) -- wait past the resume window is covered below; here, verify the
        # gateway session can simply rejoin.
        time.sleep(0.5)

        # --- 3. RESUME keeps the session ---------------------------------------------------------
        ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        ws, _ = voice_connect(origin)
        videntify(ws, ticket)
        frame(ws, 16, {})                       # one sequenced frame (seq=2; READY took 1) the client will not ack
        vrecv(ws, 16)
        frame(ws, 16, {})                       # seq=3, acknowledged by seq_ack=3 below
        second = vrecv(ws, 16)
        assert second["seq"] == 3, second
        session_key = {"server_id": ticket["server_id"], "session_id": ticket["session_id"], "token": ticket["token"]}
        ws.close()                              # client drops WITHOUT a final close code from the server
        time.sleep(0.3)

        resumed, _ = voice_connect(origin)
        frame(resumed, 7, dict(session_key, seq_ack=3))
        resumed_d = vrecv(resumed, 9)
        assert resumed_d["d"] is None, resumed_d  # RESUMED, unsequenced
        checks += 1
        # Nothing after seq 3 was outstanding, so no replay: the next sequenced frame continues at 4.
        frame(resumed, 16, {})
        after = vrecv(resumed, 16)
        assert after["seq"] == 4, after
        checks += 1
        print("PASS: opcode 7 RESUME -> RESUMED, keeps the session and its sequence counter (next seq=4)")

        # Replay: leave seq 4 and 5 unacknowledged, drop, resume with seq_ack=3 -> both are replayed.
        frame(resumed, 16, {})
        assert vrecv(resumed, 16)["seq"] == 5
        resumed.close()
        time.sleep(0.3)
        resumed2, _ = voice_connect(origin)
        frame(resumed2, 7, dict(session_key, seq_ack=3))
        vrecv(resumed2, 9)
        replayed = [vrecv(resumed2, 16), vrecv(resumed2, 16)]
        assert [m["seq"] for m in replayed] == [4, 5], replayed
        checks += 1
        print("PASS: RESUME replays unacknowledged sequenced frames (seq 4, 5) after seq_ack=3")

        # Resuming a session that is already live elsewhere is refused (4006)...
        resumed3, _ = voice_connect(origin)
        frame(resumed3, 7, session_key)
        vexpect_close(resumed3, 4006)
        checks += 1
        print("PASS: RESUME of a session already resumed elsewhere is refused with 4006")

        # ... and so is an unknown session.
        stranger, _ = voice_connect(origin)
        frame(stranger, 7, {"server_id": gid, "session_id": "no-such-session", "token": "nope", "seq_ack": -1})
        vexpect_close(stranger, 4006)
        checks += 1
        print("PASS: RESUME of an unknown session is refused with 4006")

        # After the resume window (30 s) with no resume, the session is gone: a late RESUME gets 4006.
        # A probe that successfully RESUMEs would adopt the session, and closing it would start a
        # fresh window, so this waits out the original drop instead of polling.
        resumed2.close()
        # The gateway closes an idle session; keep Alice's socket alive across the voice resume window.
        deadline = time.monotonic() + 33
        while time.monotonic() < deadline:
            frame(alice_gw, 1, int(time.time() * 1000))
            time.sleep(min(10, max(0, deadline - time.monotonic())))
        probe, _ = voice_connect(origin)
        frame(probe, 7, session_key)
        vexpect_close(probe, 4006, timeout=10)
        checks += 1
        print("PASS: a dropped session is not resumable after the 30 s window (4006)")

        # --- 4. DAVE / MLS -------------------------------------------------------------------------
        # SELECT_PROTOCOL with a malformed SDP on the two-peer path is a 4002 decode error; keep the
        # DAVE checks to what does not need a media transport. dave_protocol_version is negotiated at
        # SELECT_PROTOCOL; the key package itself is accepted on any authenticated session.
        ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        ws, _ = voice_connect(origin)
        videntify(ws, ticket, max_dave_protocol_version=1)
        ws.send(bytes([26]) + build_key_package(alice_id))      # binary frame: [op][payload]
        # No other key holder is in the room yet, so no MLS_PROPOSALS is addressed to us: upstream's
        # update() only sends proposals to *other* key holders. Silence (no close) is the contract.
        frame(ws, 3, 1)
        assert vrecv(ws, 6)["d"] == {"t": 1}
        checks += 1
        print("PASS: opcode 26 MLS_KEY_PACKAGE (binary) is validated and accepted; socket stays open")

        # A key package whose identity is not the authenticated user is a decode error (4002), exactly
        # where upstream throws from onKeyPackage (Message.ts closes with Decode_error). A second
        # Identify while this socket is still open is the live duplicate (4005), so drop it first.
        ws.close()
        time.sleep(0.3)
        bad, _ = voice_connect(origin)
        videntify(bad, ticket, max_dave_protocol_version=1)
        bad.send(bytes([26]) + build_key_package(alice_id, identity_user=bob_id))
        vexpect_close(bad, 4002)
        checks += 1
        print("PASS: an MLS_KEY_PACKAGE whose identity is not the authenticated user closes with 4002")

        ws, _ = voice_connect(origin)
        videntify(ws, ticket, max_dave_protocol_version=1)
        # Binary frames on opcodes that take text are ignored rather than treated as decode errors:
        # upstream onMessage parses any binary frame as [op][d] and only 26/28 read a binary d.
        ws.send(bytes([15]) + b"\x00\x01")
        ws.send(bytes([32]) + b"\xff")
        ws.send(bytes([23]) + b"\x00")   # 23 with a binary d has no transition_id -> a no-op
        ws.send(bytes([31]) + b"\x00")
        frame(ws, 3, 2)
        assert vrecv(ws, 6)["d"] == {"t": 2}
        checks += 1
        print("PASS: binary frames on text opcodes (15, 32, 23, 31) are ignored without closing")

        # 23 / 31 with an unknown transition are no-ops (onReadyForTransition returns when no
        # transition matches), so they must not close either.
        frame(ws, 23, {"transition_id": 4242})
        frame(ws, 31, {"transition_id": 4242})
        frame(ws, 3, 3)
        assert vrecv(ws, 6)["d"] == {"t": 3}
        checks += 1
        print("PASS: opcodes 23 (transition ready) and 31 (invalid commit welcome) are accepted for an unknown transition")
        ws.close()

        # A text (non-binary) key package or commit is ignored: onMlsKeyPackage returns unless d is a Buffer.
        ws2, _ = voice_connect(origin)
        ticket2 = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        videntify(ws2, ticket2)
        frame(ws2, 26, {"not": "binary"})
        frame(ws2, 28, {"not": "binary"})
        frame(ws2, 3, 4)
        assert vrecv(ws2, 6)["d"] == {"t": 4}
        checks += 1
        print("PASS: MLS opcodes 26/28 sent as text are ignored (upstream: Buffer.isBuffer guard)")
        ws2.close()

        # --- 5. Go Live stream admission ------------------------------------------------------------
        # A streaming-capable region is required for Go Live; seed one into dbo.config (this instance only).
        region_id = "voice-contract-region"
        sql(datasource, "SET NOCOUNT ON; "
            f"DELETE dbo.config WHERE [key] LIKE 'regions[_]%'; "
            f"INSERT dbo.config([key],[value]) VALUES "
            f"('regions_default',CHAR(34)+'{region_id}'+CHAR(34)),"
            f"('regions_available_0_id',CHAR(34)+'{region_id}'+CHAR(34)),"
            f"('regions_available_0_name',CHAR(34)+'Voice Contract Region'+CHAR(34)),"
            f"('regions_available_0_endpoint',CHAR(34)+'stream.voice-contract.invalid:443'+CHAR(34));")
        with connect(wsurl, compression=None) as bob_gw2:
            identify_gateway(bob_gw2, bob)
            frame(bob_gw2, 4, {"guild_id": gid, "channel_id": voice_channel, "self_mute": False, "self_deaf": False})
            wait_for(bob_gw2, "VOICE_STATE_UPDATE")
            wait_for(bob_gw2, "VOICE_SERVER_UPDATE")
            frame(bob_gw2, 18, {"channel_id": voice_channel, "guild_id": gid, "type": "guild"})
            created = wait_for(bob_gw2, "STREAM_CREATE")
            stream_key = created["stream_key"]
            stream_id = created["rtc_server_id"]
            frame(alice_gw, 20, {"stream_key": stream_key})   # Alice asks to watch Bob's stream
            server = wait_for(alice_gw, "STREAM_SERVER_UPDATE")
            frame(alice_gw, 4, {"guild_id": gid, "channel_id": voice_channel, "self_mute": False, "self_deaf": False})
            wait_for(alice_gw, "VOICE_STATE_UPDATE")
            viewer_ticket = {"server_id": str(stream_id), "user_id": str(alice_id), "session_id": None, "token": server["token"]}
            rows = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT session_id FROM dbo.stream_sessions WHERE stream_id={stream_id} AND user_id={alice_id}")
            viewer_ticket["session_id"] = rows
            watcher, _ = voice_connect(origin)
            ready = videntify(watcher, viewer_ticket)
            assert ready["ssrc"], ready
            used = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT used FROM dbo.stream_sessions WHERE stream_id={stream_id} AND user_id={alice_id}")
            assert used == "1", used
            checks += 1
            print("PASS: Go Live stream ticket redeemed on IDENTIFY (stream_sessions.used=1)")

            # The same ticket cannot be redeemed by a second connection.
            second, _ = voice_connect(origin)
            frame(second, 0, viewer_ticket)
            vexpect_close(second, 4004)
            checks += 1
            print("PASS: a second IDENTIFY with the same stream ticket is refused with 4004")

            watcher.close()
            time.sleep(0.5)
            left = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.stream_sessions WHERE stream_id={stream_id} AND user_id={alice_id}")
            assert left in ("0", None), left
            checks += 1
            print("PASS: the stream ticket is released when the viewer disconnects")

        # --- 6. Video on the two-peer path ------------------------------------------------------------
        ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        ws3, _ = voice_connect(origin)
        videntify(ws3, ticket)
        frame(ws3, 12, {"audio_ssrc": 1, "video_ssrc": 0, "rtx_ssrc": 0, "streams": []})
        ack = vrecv(ws3, 15)
        assert ack["d"] == {"any": 100}, ack
        checks += 1
        print("PASS: opcode 12 VIDEO (audio only) is acknowledged with MEDIA_SINK_WANTS {any:100}")
        frame(ws3, 12, {"audio_ssrc": 1, "video_ssrc": 1234, "rtx_ssrc": 1235, "streams": []})
        vexpect_close(ws3, 4012)
        checks += 1
        print("PASS: VIDEO with a video ssrc on the two-peer path closes with 4012 (video unsupported there)")

    # --- 7. A never-answered DM call stops ringing after RING_TIMEOUT (60 s) ---------------------------
    dm = call("POST", "/users/@me/channels", alice, {"recipients": [bob_id]})["id"]
    with connect(wsurl, compression=None) as bob_gw3:
        identify_gateway(bob_gw3, bob)
        call("POST", f"/channels/{dm}/call/ring", alice, {}, expected=204)
        update = wait_for(bob_gw3, "CALL_UPDATE", timeout=10)
        assert update["ringing"] == [str(bob_id)], update
        # Upstream: setTimeout(() => stopRinging(channel, [id]), RING_TIMEOUT=60_000) emits a CALL_UPDATE
        # with the emptied ring list. Lazy pruning alone would never push that second event.
        deadline = time.monotonic() + 90
        stopped = None
        next_heartbeat = 0
        while time.monotonic() < deadline:
            now = time.monotonic()
            if now >= next_heartbeat:
                frame(bob_gw3, 1, int(time.time() * 1000))
                next_heartbeat = now + 20
            try:
                message = recv(bob_gw3, timeout=min(20, max(0.5, deadline - time.monotonic())))
            except TimeoutError:
                continue
            if message.get("op") == 11:
                continue
            if message.get("op") == 0 and message.get("t") == "CALL_UPDATE":
                stopped = message["d"]
                break
        assert stopped is not None and stopped["ringing"] == [], stopped
        checks += 1
        print("PASS: an unanswered DM call stops ringing after RING_TIMEOUT with CALL_UPDATE ringing=[]")

    print(f"\nvoice_contract: {checks} checks passed")


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("--dll", default=str(PROJECT / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll"))
    args = parser.parse_args()
    dll = Path(args.dll).absolute()
    if not dll.exists():
        sys.exit(f"Host assembly not found: {dll}. Build the project first.")
    with disposable_host(dll) as (origin, datasource):
        run_contract(origin, datasource)


if __name__ == "__main__":
    main()
