"""Voice WebSocket opcode-matrix contract (audit).

Boots a disposable SpacebarCheck<random> LocalDB host, authenticates users over the real
gateway, opens the real /voice WebSocket and walks the full discord-oss opcode surface:
pre-auth gating, decode errors, IDENTIFY/READY payloads, HEARTBEAT, SELECT_PROTOCOL,
SPEAKING, VIDEO, VERSION, RESUME/replay, ignored opcodes, unknown opcodes, DAVE 21-31
framing/validation and the session-lifecycle close codes.

Assertions encode upstream discord-oss e9d908f3 behaviour (src/webrtc/opcodes/*,
util/{Constants,VoiceSessions,Send}.ts, events/{Connection,Message}.ts, dave/*). A check that
deviates is recorded as FAIL and the run continues, so the whole matrix is measured in one
pass. The companion report is .opencode-findings/verify-voice-opcodes.md.

Run after building:
  python Test/Spacebar.Server/contracts/voice_opcodes_contract.py \
      --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
Requires Windows sqlcmd/sqllocaldb, a SQL Server MSSQLLocalDB instance, and the Python
"websockets" / "cryptography" packages.
"""
import argparse
import json
import struct
import sys
import time
from pathlib import Path
from uuid import uuid4

from websockets.exceptions import ConnectionClosed
from websockets.sync.client import connect

from disposable_host import disposable_host, sql

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"
OFFER = chr(10).join([
    "a=fingerprint:sha-256 " + ":".join(["AB"] * 32),
    "a=ice-ufrag:abcd",
    "a=ice-pwd:" + ("a" * 22),
    "a=mid:0",
])
_MISSING = object()


# ---- generic helpers ---------------------------------------------------------------------------------

def recv(ws, timeout=25):
    return json.loads(ws.recv(timeout=timeout))


def frame(ws, op, data=_MISSING):
    message = {"op": op}
    if data is not _MISSING:
        message["d"] = data
    ws.send(json.dumps(message))


def close_quiet(ws):
    try:
        ws.close()
    except Exception as error:  # noqa: BLE001 - debug aid while auditing the harness
        print(f"  [close_quiet] {type(error).__name__}: {error}")


def vrecv(ws, op=None, timeout=20):
    """Next text voice frame (optionally with the given opcode), skipping binary frames."""
    deadline = time.monotonic() + timeout
    while True:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise AssertionError(f"timed out waiting for voice opcode {op}")
        message = ws.recv(timeout=remaining)
        if isinstance(message, bytes):
            continue
        parsed = json.loads(message)
        if op is None or parsed.get("op") == op:
            return parsed


def vrecv_binary(ws, op, version, timeout=15):
    """Next binary voice frame with the given opcode; returns (seq or None, payload)."""
    deadline = time.monotonic() + timeout
    while True:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise AssertionError(f"timed out waiting for binary voice opcode {op}")
        message = ws.recv(timeout=remaining)
        if not isinstance(message, bytes):
            continue
        if version >= 8:
            seq, got = struct.unpack("!HB", message[:3])
            payload = message[3:]
        else:
            seq, got, payload = None, message[0], message[1:]
        if got == op:
            return seq, payload


def vexpect_close(ws, code, timeout=20):
    """Reads until the socket closes and asserts the close code (None = terminated, no frame)."""
    deadline = time.monotonic() + timeout
    seen = None
    while time.monotonic() < deadline:
        try:
            ws.recv(timeout=max(0.2, deadline - time.monotonic()))
        except ConnectionClosed as closed:
            seen = closed.rcvd.code if closed.rcvd else None
            break
        except TimeoutError:
            break
    assert seen == code, f"expected close {code}, saw {seen}"


def expect_close_or_fail(ws, code, why, timeout=12):
    try:
        vexpect_close(ws, code, timeout=timeout)
    except AssertionError:
        raise AssertionError(why) from None


def expect_no_op(ws, op, duration=0.6):
    deadline = time.monotonic() + duration
    while time.monotonic() < deadline:
        try:
            message = ws.recv(timeout=max(0.05, deadline - time.monotonic()))
        except TimeoutError:
            return
        if isinstance(message, bytes):
            continue
        parsed = json.loads(message)
        assert parsed.get("op") != op, f"unexpected opcode {op}: {parsed}"


def voice_connect(origin, version=8):
    ws = connect(origin.replace("http:", "ws:") + f"/voice?v={version}", compression=None, max_size=2 ** 22,
                 ping_interval=None)
    hello = recv(ws)
    assert hello["op"] == 8, hello
    return ws, hello


def videntify(ws, payload, **extra):
    data = dict(payload)
    data.update(extra)
    frame(ws, 0, data)
    ready = vrecv(ws, 2)
    return ready["d"]


def identify_gateway(ws, token):
    hello = recv(ws)
    assert hello["op"] == 10, hello
    frame(ws, 2, {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}})
    while True:
        message = recv(ws)
        if message.get("op") == 0 and message.get("t") == "READY":
            recv(ws)  # READY_SUPPLEMENTAL
            return
        assert message.get("op") == 0, message


def wait_for(ws, event_name, timeout=15):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = recv(ws, timeout=max(0.5, deadline - time.monotonic()))
        if message.get("op") == 0 and message.get("t") == event_name:
            return message["d"]
    raise AssertionError(f"timed out waiting for gateway dispatch {event_name}")


def join_voice(origin, gateway_ws, token, guild_id, channel_id, seen, expected_user=None):
    frame(gateway_ws, 4, {"guild_id": guild_id, "channel_id": channel_id, "self_mute": False, "self_deaf": False})
    state = None
    deadline = time.monotonic() + 10
    while state is None and time.monotonic() < deadline:
        candidate = wait_for(gateway_ws, "VOICE_STATE_UPDATE", timeout=max(0.5, deadline - time.monotonic()))
        # Other members' updates share this channel; only the joining user's state is ours.
        if candidate.get("channel_id") == channel_id and (expected_user is None or candidate.get("user_id") == str(expected_user)):
            state = candidate
    assert state is not None, "no VOICE_STATE_UPDATE for the joined channel"
    server = seen.get("server")
    # Drain for a short window and keep the LAST update: queued updates from earlier joins may
    # still be in the socket buffer, and this join's own update is emitted after the state event.
    deadline = time.monotonic() + 2
    while time.monotonic() < deadline:
        try:
            message = recv(gateway_ws, timeout=max(0.2, deadline - time.monotonic()))
        except TimeoutError:
            break
        if message.get("op") == 0 and message.get("t") == "VOICE_SERVER_UPDATE":
            server = message["d"]
    assert server is not None and server["token"] and server["endpoint"], server
    seen["server"] = server
    return {"server_id": guild_id if guild_id is not None else channel_id, "user_id": state["user_id"],
            "session_id": state["session_id"], "token": server["token"]}


# ---- MLS structural helpers (no libdave: only the gateway's own parsing/validation) -------------------

def tls_opaque(data):
    if len(data) < 0x40:
        return bytes([len(data)]) + data
    if len(data) < 0x4000:
        return struct.pack("!H", len(data) | 0x4000) + data
    return struct.pack("!I", len(data) | 0x80000000) + data


def build_key_package(user_id, cipher_suite=2, identity_user=None, marker=b"\\x01" * 32,
                      not_before=0, not_after=(1 << 64) - 1):
    identity = struct.pack("!Q", identity_user if identity_user is not None else user_id)
    credential = struct.pack("!H", 1) + tls_opaque(identity)
    capabilities = b"".join(tls_opaque(bytes([i + 2]) * 16) for i in range(5))
    leaf_node = (tls_opaque(b"\\x00" * 32) + tls_opaque(marker) + credential + capabilities
                 + b"\x01" + struct.pack("!QQ", not_before, not_after)
                 + tls_opaque(b"\\x04" * 32) + tls_opaque(b"\\x07" * 32))
    return (struct.pack("!HH", 1, cipher_suite) + tls_opaque(b"\\x05" * 8) + leaf_node
            + tls_opaque(b"\\x06" * 8) + tls_opaque(b"\\x07" * 8))


# ---- audit harness -----------------------------------------------------------------------------------

class Audit:
    def __init__(self):
        self.passed = 0
        self.failed = []
        self.settle = None
        self.last_settle = time.monotonic()

    def check(self, label, fn):
        # A voice session whose socket close was not processed yet stays "open" until its 45 s
        # deadline and then sends 4009 to whatever connection is next. Periodically invalidating
        # the voice states ends such sessions (4014) so later checks start clean.
        if self.settle is not None and time.monotonic() - self.last_settle > 30:
            self.settle()
            self.last_settle = time.monotonic()
        started = time.monotonic()
        try:
            fn()
        except Exception as error:  # noqa: BLE001 - the audit records every failure
            self.failed.append((label, str(error) or error.__class__.__name__))
            print(f"FAIL: {label} -> {error}  [{time.monotonic() - started:.1f}s]")
        else:
            self.passed += 1
            print(f"PASS: {label}  [{time.monotonic() - started:.1f}s]")


def run_contract(origin, datasource, audit):
    gateway_url = origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json"

    def http(method, path, token=None, body=None, expected=200):
        from urllib.error import HTTPError
        from urllib.request import Request, urlopen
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
            result = json.loads(raw) if raw else None
        assert response.status == expected, (method, path, response.status, result)
        return result

    def register(label):
        name = "Op" + label + uuid4().hex[:8]
        token = http("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                     "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})["token"]
        return token, int(http("GET", "/auth/whoami", token)["id"])

    alice, alice_id = register("Alice")
    bob, bob_id = register("Bob")
    carol, carol_id = register("Carol")
    guild = http("POST", "/guilds", alice, {"name": "Opcodes-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    http("PATCH", f"/guilds/{gid}", alice, {"features": ["DISCOVERABLE"]})
    for token in (bob, carol):
        http("PUT", f"/guilds/{gid}/members/@me", token)
    channel = http("POST", f"/guilds/{gid}/channels", alice, {"name": "voice", "type": 2}, expected=201)
    cid = channel["id"]
    print(f"fixture: 3 users, guild {gid}, voice channel {cid}")
    # Checks that are expected to expose an upstream/native difference run last: a failed
    # expectation can leave a voice session half-closed, which would poison every later check.
    deferred = []

    with connect(gateway_url, compression=None, ping_interval=None) as alice_gw, connect(gateway_url, compression=None, ping_interval=None) as bob_gw, connect(gateway_url, compression=None, ping_interval=None) as carol_gw:
        identify_gateway(alice_gw, alice)
        identify_gateway(bob_gw, bob)
        identify_gateway(carol_gw, carol)
        gateways = (alice_gw, bob_gw, carol_gw)
        seen = {"alice": {}, "bob": {}, "carol": {}}

        def ping_gateways():
            for gateway in gateways:
                try:
                    frame(gateway, 1, int(time.time() * 1000))
                except Exception:
                    pass  # a socket already past its idle window must not abort the audit

        def ticket(who="alice", token=None, channel=cid):
            gateway, key = {"alice": (alice_gw, "alice"), "bob": (bob_gw, "bob"), "carol": (carol_gw, "carol")}[who]
            expected = {"alice": alice_id, "bob": bob_id, "carol": carol_id}[who]
            return join_voice(origin, gateway, token or {"alice": alice, "bob": bob, "carol": carol}[who], gid, channel, seen[key], expected_user=expected)

        def fresh_channel():
            # A channel nothing older is connected to, so Announce sees only this check's peers.
            return http("POST", f"/guilds/{gid}/channels", alice, {"name": "v" + uuid4().hex[:6], "type": 2}, expected=201)["id"]

        def settle():
            ping_gateways()
            for uid in (alice_id, bob_id, carol_id):
                sql(datasource, f"SET NOCOUNT ON; DELETE dbo.voice_states WHERE user_id={uid};")
            time.sleep(8)
        audit.settle = settle

        # ---- A. version / HELLO ------------------------------------------------------------------
        def hello_versions():
            for query, expected in (("3", 3), ("9", 9), ("99", 9)):
                ws, hello = voice_connect(origin, query)
                try:
                    assert hello["d"]["v"] == expected, (query, hello)
                    assert hello["d"]["heartbeat_interval"] == 13750, hello
                    assert "seq" not in hello, hello  # HELLO is unsequenced (Send.ts)
                finally:
                    close_quiet(ws)
        audit.check("?v=3/9/99 -> HELLO v=3/9/9, heartbeat_interval=13750, unsequenced", hello_versions)

        def hello_negative():
            ws = connect(origin.replace("http:", "ws:") + "/voice?v=-1", compression=None)
            try:
                vexpect_close(ws, 4000)
            finally:
                close_quiet(ws)
        audit.check("?v=-1 (below 3) closes 4000", hello_negative)

        # ---- B. pre-authentication gating --------------------------------------------------------
        def preauth_gate(op, binary=False):
            def test():
                ws, _ = voice_connect(origin)
                try:
                    if binary:
                        ws.send(bytes([op]) + b"\\x00")
                    else:
                        frame(ws, op, {})
                    vexpect_close(ws, 4003)
                finally:
                    close_quiet(ws)
            return test
        for name, op, binary in (("IDENTIFY-first: op 1", 1, False), ("op 5", 5, False), ("op 12", 12, False),
                                 ("op 16", 16, False), ("op 14", 14, False), ("op 15", 15, False),
                                 ("op 32", 32, False), ("op 2 (server op)", 2, False), ("unknown op 99", 99, False),
                                 ("binary op 26", 26, True)):
            audit.check(f"pre-auth {name} closes 4003 (not 4001)", preauth_gate(op, binary))

        def preauth_heartbeat_v3():
            ws, _ = voice_connect(origin, 3)
            try:
                frame(ws, 3, 55)
                ack = vrecv(ws, 6)
                assert ack["d"] == 55, ack  # v < 8 answers the bare nonce
                assert "seq" not in ack, ack
            finally:
                close_quiet(ws)
        audit.check("pre-auth HEARTBEAT at v3 answers numeric HEARTBEAT_ACK", preauth_heartbeat_v3)

        # ---- C. decode errors (4002) -------------------------------------------------------------
        def decode_error(raw=None, binary=None, why=None):
            def test():
                ws, _ = voice_connect(origin)
                try:
                    if binary is not None:
                        ws.send(binary)
                    else:
                        ws.send(raw)
                    expect_close_or_fail(ws, 4002, why or f"expected 4002 for {raw or binary!r}")
                finally:
                    close_quiet(ws)
            return test
        audit.check("non-JSON text closes 4002", decode_error(raw="not json"))
        audit.check("JSON array (no integer op) closes 4002", decode_error(raw="[]"))
        audit.check("payload without op closes 4002", decode_error(raw='{"d": {}}'))
        audit.check("string op closes 4002", decode_error(raw='{"op": "0"}'))
        audit.check("empty binary frame closes 4002", decode_error(binary=b""))

        def heartbeat_payloads():
            ws, _ = voice_connect(origin)
            try:
                for bad in ("x", {"t": "x"}, [], None):
                    frame(ws, 3, bad)
                    vexpect_close(ws, 4002)
                    ws, _ = voice_connect(origin)
            finally:
                close_quiet(ws)
        audit.check("HEARTBEAT with a non-finite/non-number nonce closes 4002", heartbeat_payloads)

        # upstream validateSchema runs before any handler: a malformed IDENTIFY payload is a
        # Decode_error (4002), not Authentication_failed (4004).
        def identify_shape():
            ws, _ = voice_connect(origin)
            try:
                frame(ws, 0, 5)
                expect_close_or_fail(ws, 4002,
                    "upstream Identify.ts validateSchema rejects a non-object d (Message.ts -> 4002); "
                    "native VoiceEndpoint.cs:249 throws 4004")
            finally:
                close_quiet(ws)
        deferred.append(("IDENTIFY with non-object d closes 4002", identify_shape))

        def identify_limits(field, value, why):
            def test():
                ws, _ = voice_connect(origin)
                try:
                    payload = ticket()
                    payload[field] = value
                    frame(ws, 0, payload)
                    expect_close_or_fail(ws, 4002, why)
                finally:
                    close_quiet(ws)
            return test
        deferred.append(("IDENTIFY session_id > 64 chars closes 4002 (schema maxLength)",
                    identify_limits("session_id", "x" * 65,
                        "upstream VoiceIdentifySchema caps session_id at 64 (4002); native VoiceEndpoint.cs:251 accepts <=256 then closes 4004")))
        deferred.append(("IDENTIFY token > 256 chars closes 4002 (schema maxLength)",
                    identify_limits("token", "x" * 257,
                        "upstream VoiceIdentifySchema caps token at 256 (4002); native VoiceEndpoint.cs:251 accepts <=1024 then closes 4004")))

        def identify_streams_shape():
            ws, _ = voice_connect(origin)
            try:
                frame(ws, 0, dict(ticket(), streams=[{}]))
                expect_close_or_fail(ws, 4002,
                    "VoiceIdentifySchema requires streams[].type/rid/quality (4002)")
            finally:
                close_quiet(ws)
        deferred.append(("IDENTIFY streams[{}] closes 4002", identify_streams_shape))

        # ---- D. IDENTIFY / READY payload ----------------------------------------------------------
        def ready_shape():
            ws, _ = voice_connect(origin)
            try:
                ready = videntify(ws, ticket())
                assert ready["ssrc"] > 0 and ready["ip"] and ready["port"] > 0, ready
                assert set(["aead_aes256_gcm_rtpsize", "aead_aes256_gcm", "xsalsa20_poly1305_lite_rtpsize",
                            "xsalsa20_poly1305_lite", "xsalsa20_poly1305"]) <= set(ready["modes"]), ready
                assert ready["experiments"] == [], ready
            finally:
                close_quiet(ws)
        audit.check("IDENTIFY -> READY carries ssrc/ip/port/modes/experiments", ready_shape)

        def ready_streams_echo():
            ws, _ = voice_connect(origin)
            try:
                ready = videntify(ws, ticket(), streams=[{"type": "video", "rid": "100", "quality": 100}])
                assert len(ready["streams"]) == 1, ready
                stream = ready["streams"][0]
                assert stream["type"] == "video" and stream["ssrc"] > 0 and stream["rtx_ssrc"] > 0, stream
                assert stream.get("rid") == "100" and stream.get("quality") == 100, (
                    f"upstream Identify.ts spreads the requested stream ({{...x}}) and overrides only the ssrcs/type; "
                    f"native VoiceEndpoint.cs:455-456 rebuilds {{ssrc,rtx_ssrc,type}} and drops rid/quality: {stream}")
            finally:
                close_quiet(ws)
        deferred.append(("READY echoes the requested stream descriptor (rid/quality)", ready_streams_echo))

        def ready_no_streams_field():
            ws, _ = voice_connect(origin)
            try:
                ready = videntify(ws, ticket())
                assert "streams" not in ready, (
                    f"upstream JSON.stringify drops streams when the client sent none (streams?.map); "
                    f"native always serializes an empty list: {ready.get('streams')!r}")
            finally:
                close_quiet(ws)
        deferred.append(("READY omits streams when none were requested", ready_no_streams_field))

        def duplicate_identify():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 0, ticket())
                vexpect_close(ws, 4005)
            finally:
                close_quiet(ws)
        audit.check("second IDENTIFY on an authenticated socket closes 4005", duplicate_identify)

        def resume_after_auth():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 7, {})
                vexpect_close(ws, 4005)
            finally:
                close_quiet(ws)
        audit.check("RESUME on an authenticated socket closes 4005", resume_after_auth)

        def duplicate_live_identify():
            ws_a, _ = voice_connect(origin)
            try:
                payload = ticket()
                videntify(ws_a, payload)
                ws_b, _ = voice_connect(origin)
                try:
                    frame(ws_b, 0, payload)
                    vexpect_close(ws_b, 4005)
                finally:
                    close_quiet(ws_b)
            finally:
                close_quiet(ws_a)
        audit.check("IDENTIFY for a user with a live voice socket closes 4005", duplicate_live_identify)

        def identify_bad_token():
            ws, _ = voice_connect(origin)
            try:
                payload = ticket()
                payload["token"] = "not-the-token"
                frame(ws, 0, payload)
                vexpect_close(ws, 4004)
            finally:
                close_quiet(ws)
        audit.check("IDENTIFY with a wrong token closes 4004", identify_bad_token)

        # ---- E. HEARTBEAT / sequencing ------------------------------------------------------------
        def heartbeat_shapes():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 3, 12345)
                ack = vrecv(ws, 6)
                assert ack["d"] == {"t": 12345} and "seq" not in ack, ack
                frame(ws, 3, {"t": 777})
                ack = vrecv(ws, 6)
                assert ack["d"] == {"t": 777}, ack
            finally:
                close_quiet(ws)
        audit.check("post-auth HEARTBEAT at v8 echoes {t: nonce}, unsequenced", heartbeat_shapes)

        def sequencing_v3():
            ws, _ = voice_connect(origin, 3)
            try:
                ready = videntify(ws, ticket(), max_dave_protocol_version=1)
                assert "seq" not in ready, ready
                frame(ws, 16, {})
                version = vrecv(ws, 16)
                assert "seq" not in version, version
                assert version["d"]["voice"] and version["d"]["rtc_worker"], version
                frame(ws, 3, 9)
                assert vrecv(ws, 6)["d"] == 9
            finally:
                close_quiet(ws)
        audit.check("v3 frames carry no seq; VERSION answered; HEARTBEAT_ACK numeric", sequencing_v3)

        # ---- F. RESUME ---------------------------------------------------------------------------
        def resume_while_open():
            ws_a, _ = voice_connect(origin)
            ws_b = None
            try:
                payload = ticket()
                videntify(ws_a, payload)
                ws_b, _ = voice_connect(origin)
                frame(ws_b, 7, dict(payload, seq_ack=-1))
                try:
                    vrecv(ws_b, 9, timeout=8)
                except (AssertionError, ConnectionClosed):
                    raise AssertionError(
                        "upstream Resume.ts has no readyState guard: it resumes a still-open session and closes the old "
                        "socket with 4000 (VoiceSessions.ts resume); native VoiceEndpoint.cs:271 refuses with 4006") from None
            finally:
                close_quiet(ws_a)
                if ws_b is not None:
                    close_quiet(ws_b)
        deferred.append(("RESUME of a still-open session takes it over (RESUMED)", resume_while_open))

        def resume_negative_seq_ack():
            ws_a, _ = voice_connect(origin)
            seqs = []
            try:
                payload = ticket()
                videntify(ws_a, payload)
                for _ in range(2):
                    frame(ws_a, 16, {})
                    seqs.append(vrecv(ws_a, 16)["seq"])
            finally:
                ws_a.close()
            time.sleep(0.4)
            ws_b, _ = voice_connect(origin)
            try:
                frame(ws_b, 7, dict(payload, seq_ack=-1))
                assert vrecv(ws_b, 9)["d"] is None
                replayed = [vrecv(ws_b)["seq"] for _ in range(3)]
                assert replayed == [1] + seqs, (replayed, seqs)
            finally:
                close_quiet(ws_b)
        audit.check("RESUME seq_ack=-1 replays every buffered frame (including READY)", resume_negative_seq_ack)

        def resume_v3_no_replay():
            ws_a, _ = voice_connect(origin, 3)
            try:
                payload = ticket()
                videntify(ws_a, payload)
                frame(ws_a, 16, {})
                vrecv(ws_a, 16)
            finally:
                ws_a.close()
            time.sleep(0.4)
            ws_b, _ = voice_connect(origin, 3)
            try:
                frame(ws_b, 7, dict(payload, seq_ack=-1))
                assert vrecv(ws_b, 9)["d"] is None
                expect_no_op(ws_b, 16, 1.0)  # v < 8 has no replay (VoiceSessions.resume returns 0)
            finally:
                close_quiet(ws_b)
        audit.check("RESUME at v3 answers RESUMED and replays nothing", resume_v3_no_replay)

        def resume_missing_server():
            ws, _ = voice_connect(origin)
            try:
                payload = ticket()
                frame(ws, 7, {"session_id": payload["session_id"], "token": payload["token"], "seq_ack": -1})
                vexpect_close(ws, 4006)
            finally:
                close_quiet(ws)
        audit.check("RESUME without server_id closes 4006", resume_missing_server)

        # ---- G. SELECT_PROTOCOL / SPEAKING / VIDEO ------------------------------------------------
        def select_payloads():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 1, 5)
                vexpect_close(ws, 4002)
                ws, _ = voice_connect(origin)
                videntify(ws, ticket())
                frame(ws, 1, {"sdp": OFFER})
                vexpect_close(ws, 4002)
                ws, _ = voice_connect(origin)
                videntify(ws, ticket())
                frame(ws, 1, {"protocol": "webrtc", "sdp": OFFER, "codecs": [{"payload_type": 111}]})
                vexpect_close(ws, 4002)
            finally:
                close_quiet(ws)
        audit.check("SELECT_PROTOCOL non-object/missing protocol/codec without name close 4002", select_payloads)

        def select_data_string():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 1, {"protocol": "webrtc", "data": OFFER})
                description = vrecv(ws, 4, timeout=20)
                assert description["d"]["audio_codec"] == "opus" and description["d"]["sdp"], description
            finally:
                close_quiet(ws)
        audit.check("SELECT_PROTOCOL accepts the SDP in d.data (string)", select_data_string)

        def select_unknown_protocol():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 1, {"protocol": "foo", "sdp": OFFER})
                expect_close_or_fail(ws, 4002,
                    "upstream SelectProtocolSchema restricts protocol to webrtc|udp (4002); native "
                    "VoiceEndpoint.cs:511 treats any non-udp value as webrtc and answers SESSION_DESCRIPTION")
            finally:
                close_quiet(ws)
        deferred.append(("SELECT_PROTOCOL protocol 'foo' closes 4002", select_unknown_protocol))

        def select_udp_without_sfu():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 1, {"protocol": "udp", "data": {"address": "127.0.0.1", "port": 5000, "mode": "aead_aes256_gcm_rtpsize"}})
                vexpect_close(ws, 4000)
            finally:
                close_quiet(ws)
        audit.check("SELECT_PROTOCOL udp without an SFU closes 4000", select_udp_without_sfu)

        def video_payloads():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 12, 5)
                vexpect_close(ws, 4002)
                ws, _ = voice_connect(origin)
                videntify(ws, ticket())
                frame(ws, 12, {})
                expect_close_or_fail(ws, 4002,
                    "upstream VoiceVideoSchema requires audio_ssrc and video_ssrc (4002); native "
                    "VoiceEndpoint.cs:692-697 defaults both to 0 and acknowledges MEDIA_SINK_WANTS")
            finally:
                close_quiet(ws)
        deferred.append(("VIDEO non-object closes 4002; VIDEO {} closes 4002", video_payloads))

        def media_sink_ignored():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                frame(ws, 15, {"any": 50})
                frame(ws, 3, 3)
                assert vrecv(ws, 6)["d"] == {"t": 3}
            finally:
                close_quiet(ws)
        audit.check("inbound MEDIA_SINK_WANTS (15) is ignored", media_sink_ignored)

        # ---- H. inbound opcode matrix ------------------------------------------------------------
        def inbound_4001(op):
            def test():
                ws, _ = voice_connect(origin)
                try:
                    videntify(ws, ticket())
                    frame(ws, op, {})
                    vexpect_close(ws, 4001)
                finally:
                    close_quiet(ws)
            return test
        for op in (2, 4, 6, 8, 9, 10, 11, 13, 17, 18, 19, 20, 21, 22, 24, 25, 27, 29, 30):
            audit.check(f"inbound server-only op {op} closes 4001", inbound_4001(op))

        def ignored_opcodes():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                for op in (14, 15, 32):
                    frame(ws, op, {"anything": True})
                    frame(ws, 3, op)
                    assert vrecv(ws, 6)["d"] == {"t": op}
            finally:
                close_quiet(ws)
        audit.check("opcodes 14/15/32 are ignored after auth", ignored_opcodes)

        def clients_connect():
            settle()
            channel = fresh_channel()
            ws_a, _ = voice_connect(origin)
            ws_b = None
            try:
                payload_a = ticket("alice", channel=channel)
                videntify(ws_a, payload_a)
                ws_b = voice_connect(origin)[0]
                payload_b = ticket("bob", channel=channel)
                videntify(ws_b, payload_b)
                # Announce only runs on SELECT_PROTOCOL (SelectProtocol.ts), so both peers select first.
                for ws in (ws_a, ws_b):
                    frame(ws, 1, {"protocol": "webrtc", "sdp": OFFER})
                    vrecv(ws, 4, timeout=20)
                # Announce: both sides exchange CLIENTS_CONNECT, CLIENT_FLAGS, CLIENT_PLATFORM.
                for ws, other_id in ((ws_a, bob_id), (ws_b, alice_id)):
                    clients = vrecv(ws, 11)
                    assert other_id in [int(v) for v in clients["d"]["user_ids"]], clients
                    flags = vrecv(ws, 18)
                    assert flags["d"]["user_id"] == str(other_id) and flags["d"]["flags"] == 0, flags
                    platform = vrecv(ws, 20)
                    assert platform["d"]["user_id"] == str(other_id) and platform["d"]["platform"] == 0, platform
            finally:
                close_quiet(ws_a)
                if ws_b is not None:
                    close_quiet(ws_b)
        audit.check("second peer -> CLIENTS_CONNECT (11), CLIENT_FLAGS (18), CLIENT_PLATFORM (20) both ways", clients_connect)

        # ---- I. DAVE shape / framing (no libdave) -------------------------------------------------
        def dave_commit_before_group():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket())
                ws.send(bytes([28]) + b"\\x00\\x01garbage")  # daveVersion 0: upstream session(this) is undefined -> no-op
                frame(ws, 3, 2)
                assert vrecv(ws, 6)["d"] == {"t": 2}
            finally:
                close_quiet(ws)
        audit.check("binary MLS_COMMIT_WELCOME (28) before DAVE negotiation is ignored", dave_commit_before_group)

        def dave_v3_framing():
            settle()
            channel = fresh_channel()
            ws, _ = voice_connect(origin, 3)
            try:
                videntify(ws, ticket(channel=channel), max_dave_protocol_version=1)
                frame(ws, 1, {"protocol": "webrtc", "sdp": OFFER})
                description = vrecv(ws, 4, timeout=20)
                assert description["d"]["dave_protocol_version"] == 1, description
                seq, payload = vrecv_binary(ws, 25, 3)
                assert seq is None and payload, payload  # v<8 binary framing is [op][payload]
                ws.send(bytes([26]) + build_key_package(alice_id))
                frame(ws, 3, 4)
                assert vrecv(ws, 6)["d"] == 4
            finally:
                close_quiet(ws)
        audit.check("v3 DAVE binary framing: op 25 is [op][payload] (no seq), op 26 accepted", dave_v3_framing)

        def dave_malformed_after_group():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket(), max_dave_protocol_version=1)
                frame(ws, 1, {"protocol": "webrtc", "sdp": OFFER})
                vrecv(ws, 4, timeout=20)
                vrecv_binary(ws, 25, 8)
                ws.send(bytes([28]) + b"\\x01\\x02")  # truncated MLS message
                vexpect_close(ws, 4002)
            finally:
                close_quiet(ws)
        audit.check("truncated MLS_COMMIT_WELCOME after DAVE negotiation closes 4002", dave_malformed_after_group)

        def dave_transition_non_object():
            ws, _ = voice_connect(origin)
            try:
                videntify(ws, ticket(), max_dave_protocol_version=1)
                for op in (23, 31):
                    frame(ws, op, 5)
                frame(ws, 3, 5)
                assert vrecv(ws, 6)["d"] == {"t": 5}
            finally:
                close_quiet(ws)
        audit.check("op 23/31 with a non-object d are no-ops", dave_transition_non_object)

        # ---- J. session lifecycle close codes ----------------------------------------------------
        ping_gateways()

        def room_full_4011():
            settle()
            channel = fresh_channel()
            ws_a, ws_b, ws_c = voice_connect(origin)[0], voice_connect(origin)[0], voice_connect(origin)[0]
            try:
                videntify(ws_a, ticket("alice", channel=channel))
                videntify(ws_b, ticket("bob", channel=channel))
                frame(ws_c, 0, ticket("carol", channel=channel))
                vexpect_close(ws_c, 4011)
            finally:
                for ws in (ws_a, ws_b, ws_c):
                    close_quiet(ws)
        audit.check("third two-peer occupant closes 4011", room_full_4011)

        def session_ended_4014_and_disconnect_13():
            settle()
            channel = fresh_channel()
            ws_a, _ = voice_connect(origin)
            ws_b, _ = voice_connect(origin)
            try:
                videntify(ws_a, ticket("alice", channel=channel))
                videntify(ws_b, ticket("bob", channel=channel))
                sql(datasource, f"SET NOCOUNT ON; DELETE dbo.voice_states WHERE user_id={alice_id};")
                vexpect_close(ws_a, 4014, timeout=20)
                disconnect = vrecv(ws_b, 13, timeout=20)
                assert disconnect["d"]["user_id"] == str(alice_id), disconnect
            finally:
                close_quiet(ws_a)
                close_quiet(ws_b)
        audit.check("deleted voice state -> 4014, partner receives CLIENT_DISCONNECT (13)", session_ended_4014_and_disconnect_13)

        # ---- J2. deferred upstream-difference checks ----------------------------------------------
        for label, fn in deferred:
            ping_gateways()
            audit.check(label, fn)
            settle()

        # ---- K. idle timeout (4009) --------------------------------------------------------------
        ping_gateways()

        def idle_timeout():
            ws, _ = voice_connect(origin)
            try:
                started = time.monotonic()
                vexpect_close(ws, 4009, timeout=40)
                assert time.monotonic() - started < 40
            finally:
                close_quiet(ws)
        audit.check("pre-auth idle socket closes 4009 after the 30 s deadline", idle_timeout)

    return audit


def main():
    parser = argparse.ArgumentParser(description=__doc__.split(chr(10), 1)[0])
    parser.add_argument("--dll", default=str(PROJECT / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll"))
    args = parser.parse_args()
    dll = Path(args.dll).absolute()
    if not dll.exists():
        sys.exit(f"Host assembly not found: {dll}. Build the project first.")
    audit = Audit()
    with disposable_host(dll, extra_env={"Spacebar__Voice__Enabled": "true"}) as (origin, datasource):
        run_contract(origin, datasource, audit)
    total = audit.passed + len(audit.failed)
    print(f"{chr(10)}voice_opcodes_contract: {audit.passed}/{total} checks passed, {len(audit.failed)} failed")
    for label, reason in audit.failed:
        print(f"  FAIL {label}: {reason}")
    if audit.failed:
        sys.exit(1)


if __name__ == "__main__":
    main()
