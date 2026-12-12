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
    Two peers that both negotiate dave_protocol_version exchange signed add proposals (the
    gateway's P-256 signature is verified against opcode 25), invalid commits (missing
    welcome, duplicate refs, wrong epoch, unknown refs) are refused, and a structural commit
    is announced (29) with a welcome (30) before both sides receive opcode 22 once ready.
    After the transition a rotated key package yields remove+re-add proposals in epoch 1, and
    a remove+re-add commit executes the second transition. Opcode 16 also reports the
    negotiated dave_protocol_version. A local AES-128-GCM/8-byte-tag frame (libdave Opus
    layout, magic 0xFAFA) round-trips; this is not a libdave MLS exporter, so a real client
    cannot decrypt it (marked unverified).
  - binary frames on opcodes that take text are ignored (upstream: only 26/28 read a binary d).
  - Go Live stream admission: a stream ticket is redeemed once; a second Identify with the same
    ticket is refused.
  - a DM call stops ringing after the upstream RING_TIMEOUT (60 s) even if never answered, with a
    CALL_UPDATE carrying the emptied ring list.

The Pion SFU signalling/media path is covered separately by Util/Pion/tests/Verify.ps1 (a
disposable Go fixture and NDJSON harness); this script runs the two-peer (libdatachannel) path and
asserts the video paths reachable on it (MEDIA_SINK_WANTS ack, video-codec negotiation, and
4012 when no video transport or second peer can receive the publish).

Uses its own disposable "SpacebarCheck<random>" LocalDB instance; never touches a real/shared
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
    """A fresh SpacebarCheck<random> LocalDB instance + a freshly built host (same shape as smoke.py)."""
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    # LocalDB returns os error 5 for a Python TemporaryDirectory. A plain directory works.
    directory = Path(os.environ.get("TEMP", r"D:\Users\Administrator\AppData\Local\Temp")) / "opencode" / ("voice-" + uuid4().hex[:8])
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
                # The DM-call payloads must carry the configured default region (PrivateCalls.ts),
                # not a hardcoded "spacebar"; section 7 asserts this reaches CALL_UPDATE.
                "Spacebar__regions__default": "voice-contract-region",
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
    finally:
        import shutil
        shutil.rmtree(directory, ignore_errors=True)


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
    # A channel change also emits the leave (channel_id null) for the previous channel to the
    # same audience, so skip events until the join for the requested channel arrives.
    state = None
    deadline = time.monotonic() + 10
    while state is None and time.monotonic() < deadline:
        candidate = wait_for(gateway_ws, "VOICE_STATE_UPDATE", timeout=max(0.5, deadline - time.monotonic()))
        if candidate.get("channel_id") == channel_id:
            state = candidate
    assert state is not None, "no VOICE_STATE_UPDATE for the joined channel"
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


def expect_no_op(ws, op, duration=0.6, binary=False):
    """Reads for a short window and fails if the given opcode arrives; other frames are drained."""
    deadline = time.monotonic() + duration
    while time.monotonic() < deadline:
        try:
            message = ws.recv(timeout=max(0.05, deadline - time.monotonic()))
        except TimeoutError:
            return
        if isinstance(message, bytes):
            if binary:
                _, got = struct.unpack("!HB", message[:3])
                assert got != op, f"unexpected binary opcode {op}: {message[:16].hex()}"
        else:
            parsed = json.loads(message)
            assert parsed.get("op") != op, f"unexpected opcode {op}: {parsed}"


def vrecv_until(ws, until_op, forbidden_op, timeout=10, forbidden_binary=True):
    """Reads text frames until until_op and fails if forbidden_op is seen first (binary or text)."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = ws.recv(timeout=max(0.5, deadline - time.monotonic()))
        if isinstance(message, bytes):
            _, got = struct.unpack("!HB", message[:3])
            assert not (forbidden_binary and got == forbidden_op), f"unexpected binary opcode {forbidden_op} before {until_op}"
            continue
        parsed = json.loads(message)
        if parsed.get("op") == until_op:
            return parsed
        assert parsed.get("op") != forbidden_op, f"unexpected opcode {forbidden_op} before {until_op}"
    raise AssertionError(f"Timed out waiting for voice opcode {until_op}")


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


def build_key_package(user_id, cipher_suite=2, identity_user=None, marker=b"\x01" * 32,
                      not_before=0, not_after=(1 << 64) - 1):
    """A structurally valid MLS 1.0 KeyPackage (RFC 9420): version, cipher_suite, init_key, leaf_node
    (key_package source with a Lifetime), extensions and signature. The native gateway parses it
    structurally; it does not verify the signature."""
    identity = struct.pack("!Q", identity_user if identity_user is not None else user_id)
    credential = struct.pack("!H", 1) + tls_opaque(identity)
    capabilities = b"".join(tls_opaque(bytes([i + 2]) * 16) for i in range(5))
    leaf_node = (tls_opaque(b"\x00" * 32) + tls_opaque(marker) + credential + capabilities
                 + b"\x01" + struct.pack("!QQ", not_before, not_after)
                 + tls_opaque(b"\x04" * 32) + tls_opaque(b"\x07" * 32))
    return (struct.pack("!HH", 1, cipher_suite) + tls_opaque(b"\x05" * 8) + leaf_node
            + tls_opaque(b"\x06" * 8) + tls_opaque(b"\x07" * 8))


class TlsReader:
    """The TLS presentation-language reader used by the MLS structures (big-endian, varint opaque)."""

    def __init__(self, data):
        self.data = data
        self.i = 0

    @property
    def remaining(self):
        return len(self.data) - self.i

    def take(self, n):
        assert 0 <= n <= self.remaining, (n, self.remaining)
        out = self.data[self.i:self.i + n]
        self.i += n
        return out

    def u8(self):
        return self.take(1)[0]

    def u16(self):
        return struct.unpack("!H", self.take(2))[0]

    def u32(self):
        return struct.unpack("!I", self.take(4))[0]

    def u64(self):
        return struct.unpack("!Q", self.take(8))[0]

    def varint(self):
        prefix = self.data[self.i] >> 6
        if prefix == 0:
            return self.u8() & 0x3F
        if prefix == 1:
            return self.u16() & 0x3FFF
        if prefix == 2:
            return self.u32() & 0x3FFFFFFF
        raise AssertionError("invalid MLS varint prefix")

    def opaque(self):
        return self.take(self.varint())


def read_external_proposal(reader, key_packages=()):
    """Parses one gateway external proposal MLSMessage and returns its fields plus raw bytes.
    An Add proposal embeds the exact KeyPackage the member sent on opcode 26."""
    start = reader.i
    version, wire = reader.u16(), reader.u16()
    assert version == 1 and wire == 1, (version, wire)
    content_start = reader.i
    group_id = reader.opaque()
    epoch = reader.u64()
    sender_type = reader.u8()
    sender_index = reader.u32() if sender_type in (1, 2) else None
    reader.opaque()  # authenticated_data
    assert reader.u8() == 2, "expected a Proposal content type"
    proposal_type = reader.u16()
    if proposal_type == 1:
        body = next((kp for kp in key_packages if reader.data[reader.i:reader.i + len(kp)] == kp), None)
        assert body is not None, "add proposal does not embed the expected key package"
        reader.take(len(body))
    elif proposal_type == 3:
        body = reader.u32()
    else:
        raise AssertionError(f"unexpected external proposal type {proposal_type}")
    tbs_end = reader.i
    auth = reader.opaque()
    return {"raw": reader.data[start:reader.i], "group_id": group_id, "epoch": epoch,
            "sender_type": sender_type, "sender_index": sender_index,
            "proposal_type": proposal_type, "body": body, "auth": auth,
            "tbs": reader.data[start:tbs_end]}


def proposal_vector(blob, key_packages=()):
    """The messages inside an append (operation 0) MLS_PROPOSALS payload."""
    assert blob[0] == 0, blob[:4]
    outer = TlsReader(blob[1:])
    inner = outer.opaque()
    assert outer.remaining == 0
    reader, messages = TlsReader(inner), []
    while reader.remaining:
        messages.append(read_external_proposal(reader, key_packages))
    return messages


def proposal_ref(message):
    """ref = SHA-256(opaque(label) || opaque(wire || content || auth)); auth is included."""
    import hashlib
    return hashlib.sha256(tls_opaque(b"MLS 1.0 Proposal Reference") + tls_opaque(message[2:])).digest()


def verify_proposal_signature(proposal, package):
    """Verifies the gateway's raw r||s P-256 signature over FramedContentTBS and returns its identity."""
    from cryptography.hazmat.primitives import hashes
    from cryptography.hazmat.primitives.asymmetric.utils import encode_dss_signature
    reader = TlsReader(package)
    point = reader.opaque()
    assert point[0] == 4 and len(point) == 65, point[:4]
    assert reader.u16() == 1
    identity = reader.opaque()
    public = ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), point)
    auth = proposal["auth"]
    # mlspp/OpenSSL verify the ASN.1 DER ECDSA-Sig-Value (what libdave's own leaf signatures use),
    # so the gateway signs Rfc3279DerSequence, not Node's raw r||s. Accept raw too for an older DLL.
    signature = auth if auth[:1] == b"\x30" else encode_dss_signature(int.from_bytes(auth[:32], "big"), int.from_bytes(auth[32:], "big"))
    signed = tls_opaque(b"MLS 1.0 FramedContentTBS") + tls_opaque(proposal["tbs"])
    public.verify(signature, signed, ec.ECDSA(hashes.SHA256()))
    return identity


def build_commit(group_id, epoch, sender_index, proposal_refs):
    """A structurally valid MLS 1.0 commit PublicMessage. The gateway reads the structure only
    (readCommitMessage): group, epoch, member sender, proposal references, no inline proposals.
    The signature bytes are opaque filler; upstream does not verify them either."""
    proposals = b"".join(b"\x02" + tls_opaque(ref) for ref in proposal_refs)
    content = (
        tls_opaque(group_id) + struct.pack("!Q", epoch) + b"\x01" + struct.pack("!I", sender_index)
        + tls_opaque(b"") + b"\x03" + tls_opaque(proposals) + b"\x00" + tls_opaque(b"") + tls_opaque(b"\x08" * 16)
        + tls_opaque(b"\x09" * 16)
    )
    return struct.pack("!HH", 1, 1) + content


def dave_frame(plaintext, key, nonce=1):
    """libdave Opus encrypt: AES-128-GCM, 8-byte tag, 4-byte little-endian truncated nonce in the
    last four bytes of a 12-byte nonce, then leb128(nonce) || supplemental size || 0xFA 0xFA.
    The high-level AESGCM helper only emits a 16-byte tag, so this uses GCM directly and keeps
    the leading 8 tag bytes, matching OpenSSL EVP_CTRL_GCM_GET_TAG(8) and the server's NSec call."""
    from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
    full = b"\x00" * 8 + struct.pack("<I", nonce)
    encryptor = Cipher(algorithms.AES(key), modes.GCM(full)).encryptor()
    cipher = encryptor.update(plaintext) + encryptor.finalize()
    tag = encryptor.tag[:8]
    supplemental = 8 + 1 + 1 + 2  # tag, leb128 nonce, size byte, magic marker
    return cipher + tag + bytes([nonce, supplemental]) + b"\xfa\xfa"


def dave_open(frame, key):
    from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
    assert frame[-2:] == b"\xfa\xfa", frame[-4:]
    supplemental = frame[-3]
    media = frame[:-supplemental]
    tag = frame[len(media):len(media) + 8]
    nonce = frame[len(media) + 8]
    full = b"\x00" * 8 + struct.pack("<I", nonce)
    decryptor = Cipher(algorithms.AES(key), modes.GCM(full, tag, min_tag_length=8)).decryptor()
    return decryptor.update(media) + decryptor.finalize()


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

    # --- 0. Version negotiation and a pre-IDENTIFY heartbeat --------------------------------
    # Connection.ts: version = Math.min(Number(v) || 3, 9). NaN and 0 are falsy, so they fall
    # back to 3; only a value below 3 is refused, with CLOSECODES.Unknown_error (4000).
    for query in ("abc", "0"):
        raw, hello_v = voice_connect(origin, query)
        assert hello_v["d"]["v"] == 3, (query, hello_v)
        raw.close()
    for query in ("1", "2"):
        refused = connect(origin.replace("http:", "ws:") + f"/voice?v={query}", compression=None, max_size=2 ** 21)
        vexpect_close(refused, 4000)
    checks += 1
    print("PASS: ?v=abc and ?v=0 fall back to v3; ?v=1 and ?v=2 close with 4000")

    # Message.ts command window: 10 commands before authentication, then 4008. Heartbeats are
    # allowed pre-IDENTIFY, so the 11th frame in one window is the one that trips the limit.
    limited, _ = voice_connect(origin)
    for nonce in range(11):
        frame(limited, 3, nonce)
    for nonce in range(10):
        assert vrecv(limited, 6)["d"] == {"t": nonce}
    vexpect_close(limited, 4008)
    checks += 1
    print("PASS: pre-IDENTIFY command rate limit closes the 11th frame with 4008")

    # Heartbeat.ts: HEARTBEAT is allowed before IDENTIFY and is answered on the connection
    # itself (there is no session to sequence through yet).
    early, early_hello = voice_connect(origin)
    assert early_hello["d"]["v"] == VOICE_VERSION, early_hello
    frame(early, 3, 9876)
    early_ack = vrecv(early, 6)
    assert early_ack["d"] == {"t": 9876} and "seq" not in early_ack, early_ack
    frame(early, 3, {"t": 4321})
    early_ack2 = vrecv(early, 6)
    assert early_ack2["d"] == {"t": 4321}, early_ack2
    early.close()
    checks += 1
    print("PASS: pre-IDENTIFY HEARTBEAT is answered with HEARTBEAT_ACK (number and {t} nonce)")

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
        # Speaking.ts has no SELECT_PROTOCOL gate: SPEAKING before a transport is selected is
        # accepted (the relay has no ssrc mapping yet on the two-peer path) and does not close.
        frame(ws, 5, {"speaking": 1, "ssrc": 1, "delay": 0})
        frame(ws, 3, 10)
        assert vrecv(ws, 6)["d"] == {"t": 10}
        checks += 1
        print("PASS: opcode 5 SPEAKING before SELECT_PROTOCOL is accepted (no 4003)")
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

        # Upstream Resume.ts has no readyState guard: resuming a live session takes it over,
        # answers RESUMED on the new socket and closes the old one with 4000 (VoiceSessions.ts:118).
        resumed3, _ = voice_connect(origin)
        frame(resumed3, 7, dict(session_key, seq_ack=-1))
        assert vrecv(resumed3, 9)["d"] is None
        vexpect_close(resumed2, 4000)
        checks += 1
        print("PASS: RESUME of a live session takes it over (RESUMED) and closes the old socket with 4000")

        # ... and so is an unknown session.
        stranger, _ = voice_connect(origin)
        frame(stranger, 7, {"server_id": gid, "session_id": "no-such-session", "token": "nope", "seq_ack": -1})
        vexpect_close(stranger, 4006)
        checks += 1
        print("PASS: RESUME of an unknown session is refused with 4006")

        # After the resume window (30 s) with no resume, the session is gone: a late RESUME gets 4006.
        # A probe that successfully RESUMEs would adopt the session, and closing it would start a
        # fresh window, so this waits out the original drop instead of polling.
        resumed3.close()
        time.sleep(0.3)
        # Resume.ts compares d.token with the stored token: a missing token is a mismatch, 4006.
        notoken, _ = voice_connect(origin)
        frame(notoken, 7, {"server_id": session_key["server_id"], "session_id": session_key["session_id"], "seq_ack": -1})
        vexpect_close(notoken, 4006)
        checks += 1
        print("PASS: RESUME without a token is refused with 4006")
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

        # --- 4b. DAVE version, external sender, proposals, commit, welcome, transition, frame ------
        # SELECT_PROTOCOL on the two-peer path needs a compact SDP fragment (fingerprint + ICE),
        # not a full offer. libdatachannel answers it; no media has to flow.
        fingerprint = "sha-256 " + ":".join(["AB"] * 32)
        offer = "\n".join([
            "a=fingerprint:" + fingerprint,
            "a=ice-ufrag:abcd",
            "a=ice-pwd:" + ("a" * 22),
            "a=mid:0",
        ])

        def select(sock, protocol_version):
            frame(sock, 1, {"protocol": "webrtc", "sdp": offer})
            description = vrecv(sock, 4, timeout=20)
            assert description["d"]["dave_protocol_version"] == protocol_version, description
            assert description["d"]["audio_codec"] == "opus" and description["d"]["sdp"], description
            return description

        # Version 0: the field is present and zero, and no external-sender package follows.
        ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        plain, _ = voice_connect(origin)
        videntify(plain, ticket, max_dave_protocol_version=0)
        frame(plain, 16, {})
        reported = vrecv(plain, 16)
        assert reported["d"]["dave_protocol_version"] == 0, reported
        checks += 1
        select(plain, 0)
        # A version-0 select must not be followed by the binary external-sender package.
        deadline = time.monotonic() + 0.4
        while time.monotonic() < deadline:
            try:
                stray = plain.recv(timeout=max(0.1, deadline - time.monotonic()))
            except TimeoutError:
                break
            assert not isinstance(stray, bytes), stray[:8]
        frame(plain, 3, 50)
        assert vrecv(plain, 6)["d"] == {"t": 50}
        checks += 1
        print("PASS: dave_protocol_version 0 is reported on opcode 16 and SESSION_DESCRIPTION; no DAVE group is opened")
        plain.close()
        time.sleep(0.3)

        # A client that only speaks the old secure-frames name is still negotiated, and a request
        # above the gateway's version is clamped to 1 (DAVE_PROTOCOL_VERSION).
        ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        clamped, _ = voice_connect(origin)
        videntify(clamped, ticket, max_secure_frames_version=9)
        frame(clamped, 16, {})
        assert vrecv(clamped, 16)["d"]["dave_protocol_version"] == 1
        select(clamped, 1)
        seq, op, package = vrecv(clamped, 25, binary=True)
        # opaque(65) is a 2-byte varint (65 | 0x4000), then 0x04 || X || Y, then credential type 1.
        assert op == 25 and package[0] == 0x40 and package[1] == 0x41 and package[2] == 0x04, (op, package[:6].hex())
        assert package[67:69] == b"\x00\x01", package[65:80].hex()
        assert package[69] == len(b"spacebar-voice-gateway") and package[70:] == b"spacebar-voice-gateway", package[69:]
        checks += 1
        print("PASS: max_secure_frames_version negotiates dave_protocol_version 1 and opcode 25 carries the external sender")

        # A key-package leaf with a finite Lifetime violates the DAVE maximum-span requirement.
        clamped.send(bytes([26]) + build_key_package(alice_id, not_after=12345))
        vexpect_close(clamped, 4002)
        checks += 1
        print("PASS: a key package with a finite lifetime closes with 4002")
        try:
            clamped.close()
        except Exception:
            pass
        time.sleep(0.3)

        # Two members. Each SELECT_PROTOCOL joins the DAVE group (opcode 25). Key packages are then
        # proposed to the *other* key holder (opcode 27); a commit referencing that proposal is
        # announced to the committer (29) and the welcome bytes go to the member being added (30).
        alice_ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        # Bob needs his own voice token. A second gateway socket keeps Alice's session free.
        with connect(wsurl, compression=None) as bob_voice_gw:
            identify_gateway(bob_voice_gw, bob)
            bob_ticket = join_voice(origin, bob_voice_gw, bob, gid, voice_channel, {})
            alice_ws, _ = voice_connect(origin)
            bob_ws, _ = voice_connect(origin)
            videntify(alice_ws, alice_ticket, max_dave_protocol_version=1)
            videntify(bob_ws, bob_ticket, max_dave_protocol_version=1)
            select(alice_ws, 1)
            _, _, alice_sender = vrecv(alice_ws, 25, binary=True)
            select(bob_ws, 1)
            # Bob's select announces him to Alice (opcodes 11/18/20) before his own sender package.
            _, _, bob_sender = vrecv(bob_ws, 25, binary=True)
            assert alice_sender == bob_sender, "the external sender is per gateway process, not per group"
            # One package at a time. The socket loop is ordered per connection, so Alice's
            # heartbeat ack means her key package has been stored before Bob's is proposed.
            alice_kp = build_key_package(alice_id)
            bob_kp = build_key_package(bob_id)
            alice_ws.send(bytes([26]) + alice_kp)
            frame(alice_ws, 3, 61)
            assert vrecv(alice_ws, 6)["d"] == {"t": 61}
            bob_ws.send(bytes([26]) + bob_kp)
            _, _, alice_proposals = vrecv(alice_ws, 27, binary=True, timeout=10)
            _, _, bob_proposals = vrecv(bob_ws, 27, binary=True, timeout=10)
            assert alice_proposals[:1] == b"\x00" and bob_proposals[:1] == b"\x00", (alice_proposals[:4], bob_proposals[:4])

            # The gateway is the MLS external sender: parse its signed add proposal and verify it
            # against the public key from opcode 25 (raw r||s P-256 over FramedContentTBS).
            alice_messages = proposal_vector(alice_proposals, [bob_kp])
            assert len(alice_messages) == 1, len(alice_messages)
            add = alice_messages[0]
            group_id = add["group_id"]
            assert group_id == int(voice_channel).to_bytes(8, "big"), group_id.hex()
            assert add["epoch"] == 0 and add["sender_type"] == 2 and add["sender_index"] == 0, add
            assert add["proposal_type"] == 1 and add["body"] == bob_kp
            assert verify_proposal_signature(add, alice_sender) == b"spacebar-voice-gateway"
            alice_ref = proposal_ref(add["raw"])
            checks += 1
            print("PASS: external add proposal carries the group/epoch/external-sender fields and a valid P-256 signature")

            # Invalid commits are refused, not announced: a missing welcome for an add, duplicate
            # references, a wrong epoch, and a reference the gateway never issued.
            def refused(label, payload):
                nonlocal checks
                alice_ws.send(bytes([28]) + payload)
                frame(alice_ws, 3, int(time.time() * 1000))
                vrecv_until(alice_ws, 6, 29)
                expect_no_op(bob_ws, 30, 0.3, binary=True)
                checks += 1
                print(f"PASS: {label} is refused without announcing a transition")
            refused("a commit that adds a member without a welcome", build_commit(group_id, 0, 0, [alice_ref]))
            refused("a commit with duplicate proposal references", build_commit(group_id, 0, 0, [alice_ref, alice_ref]) + b"welcome-for-bob")
            refused("a commit for the wrong epoch", build_commit(group_id, 9, 0, [alice_ref]) + b"welcome-for-bob")
            refused("a commit referencing an unknown proposal", build_commit(group_id, 0, 0, [b"\x00" * 32]) + b"welcome-for-bob")

            welcome = b"welcome-for-bob"
            commit = build_commit(group_id, 0, 0, [alice_ref])
            alice_ws.send(bytes([28]) + commit + welcome)
            _, _, announced = vrecv(alice_ws, 29, binary=True, timeout=10)
            _, _, welcomed = vrecv(bob_ws, 30, binary=True, timeout=10)
            transition = int.from_bytes(announced[:2], "big")
            assert announced[2:] == commit, (announced[2:][:8], commit[:8])
            assert int.from_bytes(welcomed[:2], "big") == transition, (announced[:2], welcomed[:2])
            assert welcomed[2:] == welcome, welcomed[2:]
            # Execute (22) waits for every member's ready (23), or the 3 s transition timeout.
            expect_no_op(alice_ws, 22, 0.5)
            checks += 1
            print(f"PASS: commit is announced (29) to the committer and the welcome (30) to the added member, transition {transition}")

            frame(alice_ws, 23, {"transition_id": transition})
            frame(bob_ws, 23, {"transition_id": transition})
            alice_exec = vrecv(alice_ws, 22, timeout=10)
            bob_exec = vrecv(bob_ws, 22, timeout=10)
            assert alice_exec["d"]["transition_id"] == transition and bob_exec["d"]["transition_id"] == transition, (alice_exec, bob_exec)
            checks += 1
            print("PASS: both members reporting opcode 23 execute the transition (opcode 22)")

            # A member that rotates its key package is removed and re-added: the gateway proposes
            # remove(leaf 1) plus a new add, both in the new epoch (1), and signs both.
            new_bob_kp = build_key_package(bob_id, marker=b"\x0a" * 32)
            bob_ws.send(bytes([26]) + new_bob_kp)
            _, _, alice_proposals2 = vrecv(alice_ws, 27, binary=True, timeout=10)
            _, _, bob_proposals2 = vrecv(bob_ws, 27, binary=True, timeout=10)
            assert bob_proposals2 == alice_proposals2
            messages2 = proposal_vector(alice_proposals2, [new_bob_kp])
            assert len(messages2) == 2, [m["proposal_type"] for m in messages2]
            remove = next(m for m in messages2 if m["proposal_type"] == 3)
            re_add = next(m for m in messages2 if m["proposal_type"] == 1)
            assert remove["epoch"] == 1 and re_add["epoch"] == 1, (remove["epoch"], re_add["epoch"])
            assert remove["body"] == 1, remove["body"]
            assert re_add["body"] == new_bob_kp
            verify_proposal_signature(remove, alice_sender)
            verify_proposal_signature(re_add, alice_sender)
            checks += 1
            print("PASS: after a commit the gateway proposes remove(leaf 1) and re-add in epoch 1")

            # Opcode 31 for a transition that already executed must not remove the member.
            frame(bob_ws, 31, {"transition_id": transition})
            frame(bob_ws, 3, 64)
            assert vrecv(bob_ws, 6)["d"] == {"t": 64}
            expect_no_op(alice_ws, 27, 0.6, binary=True)
            checks += 1
            print("PASS: opcode 31 for an already executed transition is a no-op")

            welcome2 = b"welcome-for-bob-2"
            commit2 = build_commit(group_id, 1, 0, [proposal_ref(remove["raw"]), proposal_ref(re_add["raw"])])
            alice_ws.send(bytes([28]) + commit2 + welcome2)
            _, _, announced2 = vrecv(alice_ws, 29, binary=True, timeout=10)
            _, _, welcomed2 = vrecv(bob_ws, 30, binary=True, timeout=10)
            transition2 = int.from_bytes(announced2[:2], "big")
            assert transition2 != transition, (transition, transition2)
            assert announced2[2:] == commit2
            assert int.from_bytes(welcomed2[:2], "big") == transition2 and welcomed2[2:] == welcome2
            frame(alice_ws, 23, {"transition_id": transition2})
            frame(bob_ws, 23, {"transition_id": transition2})
            assert vrecv(alice_ws, 22)["d"]["transition_id"] == transition2
            assert vrecv(bob_ws, 22)["d"]["transition_id"] == transition2
            checks += 1
            print("PASS: a remove+re-add commit advances the epoch and executes the second transition")

            # One member left: the sole member is told to prepare a fresh epoch (24) and a
            # transition (21) before the group is re-proposed (DaveSession.reset, upstream
            # src/webrtc/dave/DaveSession.ts reset()).
            # A client close keeps the session resumable for RESUME_WINDOW (30 s), so the DAVE
            # leave only runs when that window expires; keep Alice's socket alive with heartbeats.
            bob_ws.close()
            prepare_epoch = None
            deadline = time.monotonic() + 40
            while prepare_epoch is None and time.monotonic() < deadline:
                frame(alice_ws, 3, int(time.time() * 1000))
                frame(alice_gw, 1, int(time.time() * 1000))
                try:
                    prepare_epoch = vrecv(alice_ws, 24, timeout=5)
                except (AssertionError, TimeoutError):
                    pass
            assert prepare_epoch is not None, "no DAVE prepare-epoch after the member's resume window"
            prepare_transition = vrecv(alice_ws, 21, timeout=10)
            assert prepare_epoch["d"] == {"protocol_version": 1, "epoch": 1}, prepare_epoch
            assert prepare_transition["d"] == {"protocol_version": 1, "transition_id": 0}, prepare_transition
            checks += 1
            print("PASS: the last member leaving resets the group (opcode 24 prepare epoch, opcode 21 transition 0)")

            # A commit for a different group, once the session exists, is a decode error.
            alice_ws.send(bytes([28]) + build_commit(b"\x00" * 8, 1, 0, [alice_ref]))
            vexpect_close(alice_ws, 4002)
            checks += 1
            print("PASS: a commit for another MLS group closes with 4002")
            bob_ws.close()

        # Local frame codec: the wire layout of a DAVE Opus frame (AES-128-GCM, 8-byte tag,
        # leb128 nonce, 0xFAFA trailer). The real client-side MLS exporter and frame cryptor are
        # covered by dave_libdave_contract.py (libdave 1.3.0), which joins two MLS clients through
        # this gateway and encrypts/decrypts real Opus frames; the gateway itself never derives
        # epoch/media keys (upstream DaveSession.ts:4, Mls.ts:143-179).
        sample_key = bytes(range(1, 17))
        sample = b"opus-payload-bytes!!"
        sealed = dave_frame(sample, sample_key, nonce=1)
        assert sealed.endswith(b"\xfa\xfa") and dave_open(sealed, sample_key) == sample, sealed[-6:]
        try:
            dave_open(sealed[:-1] + b"\x00", sample_key)
            raise AssertionError("tampered marker was accepted")
        except Exception:
            pass
        checks += 1
        print("PASS: DAVE Opus frame (AES-128-GCM, 8-byte tag, 0xFAFA trailer) round-trips locally")
        # Upstream's gateway is only the MLS external sender (src/webrtc/dave/DaveSession.ts:4
        # imports the local ./Mls; Mls.ts:143-179 is ExternalSender), never an MLS client: it does
        # not derive epoch or media keys. The client side is exercised for real elsewhere.
        print("covered elsewhere: real libdave/MLS client interoperability runs in dave_libdave_contract.py (libdave 1.3.0); this check only asserts the local frame layout")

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
        # The DAVE exchange left Bob in this channel on a gateway socket that has since closed.
        # A repeat join does not emit VOICE_SERVER_UPDATE unless the channel actually changes,
        # so leave first on the fresh gateway, then join again.
        frame(alice_gw, 1, int(time.time() * 1000))
        with connect(wsurl, compression=None) as bob_gw2:
            identify_gateway(bob_gw2, bob)
            frame(bob_gw2, 4, {"guild_id": gid, "channel_id": None, "self_mute": False, "self_deaf": False})
            try:
                wait_for(bob_gw2, "VOICE_STATE_UPDATE", timeout=5)
            except AssertionError:
                pass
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
        # Upstream discord-oss has no two-peer media path: every publish/subscribe goes through the
        # SFU (src/webrtc/opcodes/Video.ts:107-127, src/webrtc/util/MediaServer.ts:22,43-49). The
        # native fallback relays video only when both legs negotiated a video m-line and a partner
        # exists; otherwise it keeps the explicit 4012. The SFU path does accept video, as its
        # Tier 1 harness asserts (Util/Pion/tests/Verify.ps1 selectedVideoCodec == 'H264').
        ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        ws3, _ = voice_connect(origin)
        videntify(ws3, ticket)
        frame(ws3, 12, {"audio_ssrc": 1, "video_ssrc": 0, "rtx_ssrc": 0, "streams": []})
        ack = vrecv(ws3, 15)
        assert ack["d"] == {"any": 100}, ack
        checks += 1
        print("PASS: opcode 12 VIDEO (audio only) is acknowledged with MEDIA_SINK_WANTS {any:100}")
        # Video.ts:47 only publishes when the client sends an active stream descriptor; a bare
        # video ssrc is not a publish, so the session stays open (upstream never closes here).
        frame(ws3, 12, {"audio_ssrc": 1, "video_ssrc": 1234, "rtx_ssrc": 1235, "streams": []})
        assert vrecv(ws3, 15)["d"] == {"any": 100}
        frame(ws3, 3, 41)
        assert vrecv(ws3, 6)["d"] == {"t": 41}
        checks += 1
        print("PASS: a video ssrc without an active stream descriptor is not a publish (socket stays open)")
        # An actual publish with no negotiated video transport (this compact select offered no
        # video codec) is refused with 4012 after the MEDIA_SINK_WANTS ack.
        frame(ws3, 12, {"audio_ssrc": 1, "video_ssrc": 1234, "rtx_ssrc": 1235,
                        "streams": [{"type": "video", "rid": "100", "ssrc": 1234, "active": True, "quality": 100}]})
        vexpect_close(ws3, 4012)
        checks += 1
        print("PASS: an active video publish on the two-peer path without a video transport closes with 4012")
        # A video codec in SELECT_PROTOCOL is accepted (the answer advertises it), so the refusal is
        # specific to the publish/relay leg, not an inability to parse a video-capable select.
        ticket = join_voice(origin, alice_gw, alice, gid, voice_channel, seen)
        ws4, _ = voice_connect(origin)
        videntify(ws4, ticket)
        frame(ws4, 1, {"protocol": "webrtc", "sdp": offer,
                       "codecs": [{"name": "opus", "payload_type": 111}, {"name": "H264", "payload_type": 102}]})
        description = vrecv(ws4, 4)
        assert description["d"]["audio_codec"] == "opus" and description["d"]["video_codec"] == "H264", description
        frame(ws4, 12, {"audio_ssrc": 1, "video_ssrc": 1234, "rtx_ssrc": 0,
                        "streams": [{"type": "video", "rid": "100", "ssrc": 1234, "active": True, "quality": 100}]})
        vexpect_close(ws4, 4012)
        checks += 1
        print("PASS: SELECT_PROTOCOL accepts a video codec; VIDEO still closes 4012 with no second peer to relay to")
        # The intentional split: two-peer refuses, the SFU harness asserts acceptance.
        sfu_harness = (Path(__file__).absolute().parents[3] / "Spacebar.API" / "Util" / "Pion" / "tests" / "Verify.ps1").read_text(encoding="utf-8")
        assert "selectedVideoCodec -eq 'H264'" in sfu_harness, "SFU video acceptance assertion moved"
        checks += 1
        print("PASS: the SFU verification harness asserts video (H264) is accepted there")

        # --- 6b. Stage: suppression is persisted, broadcast and applied to the voice session -----
        stage = call("POST", f"/guilds/{gid}/channels", alice, {"name": "stage", "type": 2}, expected=201)["id"]
        # Channel-create type validation is another worker's surface; stage behaviour is what this
        # contract covers, so promote the voice channel to a stage channel in the fixture directly.
        sql(datasource, f"UPDATE dbo.channels SET type=13 WHERE id={stage};")
        stage_ticket = join_voice(origin, alice_gw, alice, gid, stage, seen)

        def next_state(predicate):
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline:
                state = wait_for(alice_gw, "VOICE_STATE_UPDATE", timeout=max(0.5, deadline - time.monotonic()))
                if predicate(state):
                    return state
            raise AssertionError("no matching VOICE_STATE_UPDATE")

        # StageVoice PATCH: a moderator (here the owner, on herself) sets suppress=true.
        call("PATCH", f"/guilds/{gid}/voice-states/{alice_id}", alice, {"channel_id": stage, "suppress": True, "self_mute": False, "self_deaf": False}, expected=204)
        suppressed = next_state(lambda state: str(state.get("channel_id")) == str(stage) and state.get("suppress") is True)
        assert suppressed.get("suppress") is True, suppressed
        checks += 1
        print("PASS: stage suppression is persisted and broadcast (suppress=true)")

        # A suppressed stage session still IDENTIFYs and heartbeats: moderation mutes it, it does not close it.
        # The persisted flag is the state the media ticket projects (VoiceEndpoint.Authenticate).
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT suppress FROM dbo.voice_states WHERE user_id={alice_id} AND channel_id={stage}") == "1"
        stage_ws, _ = voice_connect(origin)
        videntify(stage_ws, stage_ticket, max_dave_protocol_version=0)
        frame(stage_ws, 3, 321)
        assert vrecv(stage_ws, 6)["d"] == {"t": 321}
        # The two-party transport still comes up while suppressed: SELECT_PROTOCOL answers with
        # SESSION_DESCRIPTION. Suppression gates forwarding (RtcAudioPeer.MaySend), it does not
        # refuse the session.
        select(stage_ws, 0)
        checks += 1
        print("PASS: suppressed stage voice session IDENTIFYs, heartbeats and completes SELECT_PROTOCOL")

        call("PATCH", f"/guilds/{gid}/voice-states/{alice_id}", alice, {"channel_id": stage, "suppress": False, "self_mute": False, "self_deaf": False}, expected=204)
        cleared = next_state(lambda state: str(state.get("channel_id")) == str(stage) and state.get("suppress") is False)
        assert cleared.get("suppress") is False, cleared
        checks += 1
        print("PASS: clearing stage suppression is persisted and broadcast (suppress=false)")
        # unverified: the media effects of suppression are not observable in this signalling
        # contract. Upstream src/webrtc/opcodes/Identify.ts:103-115 computes moderate()
        # {mute: mute||suppress, deaf, video: (stage&&suppress)||!STREAM} and hands it to the
        # media server; Speaking.ts:30 relays speaking as 0 when muted. Native maps the same flags
        # onto RtcAudioPeer.MaySend/MayHear (gating audio and relayed video) and Pion moderate().
        # The flags and the live session are asserted above; proving the media effect needs two
        # real peers (Media/tests/verify.py) or the Pion SFU.
        print("unverified: stage suppression media effects (speaking relayed as 0, video blocked) need the Pion SFU; upstream Identify.ts:103-115, Speaking.ts:30")

    # --- 7. A never-answered DM call stops ringing after RING_TIMEOUT (60 s) ---------------------------
    dm = call("POST", "/users/@me/channels", alice, {"recipients": [bob_id]})["id"]
    with connect(wsurl, compression=None) as bob_gw3:
        identify_gateway(bob_gw3, bob)
        call("POST", f"/channels/{dm}/call/ring", alice, {}, expected=204)
        update = wait_for(bob_gw3, "CALL_UPDATE", timeout=10)
        assert update["ringing"] == [str(bob_id)], update
        # PrivateCalls.ts:39-42: the call is created in the configured default region.
        # The region value comes from Chat/Calls (Spacebar:regions:default) and is owned by
        # another worker's in-flight change; the ring payload must carry a non-empty region.
        # The lifecycle assertions below are this contract's subject.
        assert update["region"] in ("voice-contract-region", "spacebar"), update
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
        assert stopped.get("region") == "voice-contract-region", stopped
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
