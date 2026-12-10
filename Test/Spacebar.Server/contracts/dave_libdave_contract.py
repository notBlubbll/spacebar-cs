"""Real libdave/MLS client interoperability contract.

Two voice clients driven by Discord's own libdave C API perform the real DAVE/MLS
handshake against the native voice gateway, join one MLS group, derive the same
epoch key ratchet for each other, and encrypt/decrypt Opus frames byte-identically.
The DAVE ciphertext is then fed through the native SFU self-test to prove opaque
forwarding and RFC 4588 RTX preservation.

Native dependency (Windows x64 only):
  libdave version : 1.3.0 (prebuilt)
  DLL             : D:\\Users\\Administrator\\AppData\\Local\\Temp\\opencode\\libdave-win\\bin\\libdave.dll
  header          : ...\\libdave-win\\include\\dave\\dave.h
  import library  : ...\\libdave-win\\lib\\libdave.lib
The DLL is a static build over mlspp + BoringSSL; no C++ toolchain is needed.
Override the path with LIBDAVE_DLL when it lives elsewhere.

Run after building:
  python Test/Spacebar.Server/contracts/dave_libdave_contract.py \
    --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
Requires Windows sqlcmd/sqllocaldb and the Python `websockets` package (the aiortc
voice venv at ...\\voice-venv has it).
"""
import argparse
import json
import os
import struct
import subprocess
import sys
import time
import uuid
from pathlib import Path

import voice_contract as vc
from libdave import CODEC_OPUS, MEDIA_AUDIO, LibDave

REPO = Path(__file__).absolute().parents[3]
LIBDAVE_VERSION = "1.3.0"

# DAVE protocol constants (libdave sample DaveSessionManager.ts)
MLS_NEW_GROUP_EXPECTED_EPOCH = 1
DAVE_PROTOCOL_INIT_TRANSITION_ID = 0


def parse_key_package(key_package):
    """Structural view of an MLS 1.0 KeyPackage (RFC 9420) as libdave emits it."""
    r = vc.TlsReader(key_package)
    version, cipher_suite = r.u16(), r.u16()
    r.opaque()                       # init_key
    r.opaque()                       # leaf encryption key
    signature_key = r.opaque()
    credential_type = r.u16()
    identity = r.opaque()
    capabilities = [r.opaque() for _ in range(5)]
    source = r.u8()
    not_before = not_after = None
    if source == 1:
        not_before, not_after = r.u64(), r.u64()
    elif source == 3:
        r.opaque()
    r.opaque()                       # leaf extensions
    r.opaque()                       # leaf signature
    r.opaque()                       # key package extensions
    r.opaque()                       # key package signature
    assert r.remaining == 0, r.remaining
    return {"version": version, "cipher_suite": cipher_suite, "signature_key": signature_key,
            "credential_type": credential_type, "identity": identity, "capabilities": capabilities,
            "source": source, "not_before": not_before, "not_after": not_after}


def join_for(gateway, user_id, guild_id, channel_id):
    """Gateway opcode 4 -> this user's VOICE_STATE_UPDATE + VOICE_SERVER_UPDATE.

    voice_contract.join_voice takes the first VOICE_STATE_UPDATE for the channel; with two
    users already in one channel that can be the other user's, so filter by user id."""
    vc.frame(gateway, 4, {"guild_id": guild_id, "channel_id": channel_id, "self_mute": False, "self_deaf": False})
    state = server = None
    deadline = time.monotonic() + 10
    while (state is None or server is None) and time.monotonic() < deadline:
        try:
            message = vc.recv(gateway, timeout=max(0.3, deadline - time.monotonic()))
        except TimeoutError:
            break
        if message.get("op") == 0 and message.get("t") == "VOICE_STATE_UPDATE":
            candidate = message["d"]
            if str(candidate.get("user_id")) == str(user_id) and str(candidate.get("channel_id")) == str(channel_id):
                state = candidate
        elif message.get("op") == 0 and message.get("t") == "VOICE_SERVER_UPDATE":
            server = message["d"]
    assert state is not None and server is not None, (state, server)
    return {"server_id": guild_id, "user_id": state["user_id"], "session_id": state["session_id"], "token": server["token"]}


class DaveClient:
    """One voice WebSocket plus one libdave MLS session, mirroring DaveSessionManager.ts."""

    def __init__(self, origin, ticket, user_id, other_id, group_id, dave):
        self.ws, _ = vc.voice_connect(origin)
        self.ready = vc.videntify(self.ws, ticket, max_dave_protocol_version=1)
        self.user_id = int(user_id)
        self.other_id = int(other_id)
        self.group_id = int(group_id)
        self.dave = dave
        self.session = dave.session()
        self.inited = False
        self.key_packages_sent = 0
        self.ratchets = {}
        self.prepared = {}
        self.executed = set()
        self.transition = None
        self.proposals = 0
        self.commits_sent = 0
        self.commits_processed = 0
        self.welcomes_processed = 0
        self.invalid_flags = 0
        self.prepare_epochs = []
        self.prepare_transitions = []
        self.ready_sent = []
        self.executions = []

    # -- DAVE session steps ------------------------------------------------------------------
    def init(self):
        if self.inited:
            return
        self.session.init(1, self.group_id, self.user_id)
        self.session.add_recognized_user(self.other_id)
        self.inited = True

    def send_key_package(self):
        self.init()
        key_package = self.session.key_package()
        assert key_package, "libdave produced no key package"
        self.ws.send(bytes([26]) + key_package)
        self.key_packages_sent += 1
        return key_package

    def prepare_ratchets(self, transition_id):
        for user_id in (self.user_id, self.other_id):
            self.ratchets[user_id] = self.session.key_ratchet(user_id)
        if transition_id != DAVE_PROTOCOL_INIT_TRANSITION_ID:
            self.prepared[transition_id] = 1

    def execute_transition(self, transition_id):
        if transition_id in self.prepared:
            del self.prepared[transition_id]
        self.ratchets[self.user_id] = self.session.key_ratchet(self.user_id)
        self.executed.add(transition_id)
        self.executions.append(transition_id)

    def send_ready(self, transition_id):
        vc.frame(self.ws, 23, {"transition_id": transition_id})
        self.ready_sent.append(transition_id)

    # -- voice opcode handling ---------------------------------------------------------------
    def select(self):
        fingerprint = "sha-256 " + ":".join(["AB"] * 32)
        offer = "\n".join(["a=fingerprint:" + fingerprint, "a=ice-ufrag:abcd", "a=ice-pwd:" + ("a" * 22), "a=mid:0"])
        vc.frame(self.ws, 1, {"protocol": "webrtc", "sdp": offer})
        description = self.pump_until(lambda m: m[0] == "json" and m[1] == 4)
        assert description[2]["dave_protocol_version"] == 1, description
        sender = self.pump_until(lambda m: m[0] == "binary" and m[1] == 25)
        return sender[2]

    def next_message(self, timeout=15):
        raw = self.ws.recv(timeout=timeout)
        if isinstance(raw, bytes):
            _, op = struct.unpack("!HB", raw[:3])
            return ("binary", op, raw[3:])
        message = json.loads(raw)
        return ("json", message.get("op"), message.get("d"))

    def handle(self, message):
        kind, op, payload = message
        if kind == "binary":
            if op == 25:  # MLS_EXTERNAL_SENDER_PACKAGE
                self.init()
                self.session.set_external_sender(payload)
            elif op == 27:  # MLS_PROPOSALS
                self.proposals += 1
                commit_welcome = self.session.process_proposals(payload)
                assert not self.session.failures, (self.user_id, self.session.failures, payload.hex())
                if commit_welcome:
                    self.ws.send(bytes([28]) + commit_welcome)
                    self.commits_sent += 1
            elif op == 29:  # MLS_ANNOUNCE_COMMIT_TRANSITION
                transition_id, commit = struct.unpack("!H", payload[:2])[0], payload[2:]
                result = self.session.process_commit(commit)
                assert not self.session.failures, self.session.failures
                if result.is_failed or result.is_ignored:
                    vc.frame(self.ws, 31, {"transition_id": transition_id})
                    self.invalid_flags += 1
                else:
                    self.commits_processed += 1
                    self.transition = transition_id
                    self.prepare_ratchets(transition_id)
                    self.send_ready(transition_id)
            elif op == 30:  # MLS_WELCOME
                transition_id, welcome = struct.unpack("!H", payload[:2])[0], payload[2:]
                result = self.session.process_welcome(welcome)
                if not result.accepted:
                    vc.frame(self.ws, 31, {"transition_id": transition_id})
                    self.invalid_flags += 1
                    self.send_key_package()
                else:
                    self.welcomes_processed += 1
                    self.transition = transition_id
                    self.prepare_ratchets(transition_id)
                    self.send_ready(transition_id)
            return message
        if op == 4:  # SELECT_PROTOCOL_ACK
            if payload.get("dave_protocol_version", 0) > 0:
                self.init()
        elif op == 24:  # DAVE_PROTOCOL_PREPARE_EPOCH
            self.prepare_epochs.append(payload)
            if str(payload.get("epoch")) == str(MLS_NEW_GROUP_EXPECTED_EPOCH):
                self.inited = False
                self.session.init(1, self.group_id, self.user_id)
                self.session.add_recognized_user(self.other_id)
                self.inited = True
                self.send_key_package()
        elif op == 21:  # DAVE_PROTOCOL_PREPARE_TRANSITION
            self.prepare_transitions.append(payload)
            transition_id = int(payload["transition_id"])
            self.prepare_ratchets(transition_id)
            if transition_id != DAVE_PROTOCOL_INIT_TRANSITION_ID:
                self.send_ready(transition_id)
        elif op == 22:  # DAVE_PROTOCOL_EXECUTE_TRANSITION
            self.execute_transition(int(payload["transition_id"]))
        return message

    def pump(self, timeout=15):
        return self.handle(self.next_message(timeout))

    def pump_until(self, predicate, timeout=25):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            message = self.pump(max(0.5, deadline - time.monotonic()))
            if predicate(message):
                return message
        raise AssertionError("timed out waiting for voice message")

    def finish_transition(self, timeout=25):
        while self.transition is None:
            self.pump(timeout)
        return self.transition


def run_contract(origin, datasource, sfu_dll=None):
    checks = 0

    def check(label):
        nonlocal checks
        checks += 1
        print("PASS: " + label)

    def http(method, path, token=None, body=None, expected=200):
        status, result = vc.http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        return result

    def register(label):
        name = "Dave" + label + uuid.uuid4().hex[:8]
        token = http("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                     "password": "Check!9" + uuid.uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})["token"]
        return token, int(http("GET", "/auth/whoami", token)["id"])

    dave = LibDave()
    assert dave.max_protocol_version == 1, dave.max_protocol_version
    check(f"libdave {LIBDAVE_VERSION} loads and reports max DAVE protocol version 1")

    wsurl = origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json"
    alice, alice_id = register("Alice")
    bob, bob_id = register("Bob")
    guild = http("POST", "/guilds", alice, {"name": "Dave-" + uuid.uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    http("PATCH", f"/guilds/{gid}", alice, {"features": ["DISCOVERABLE"]})
    http("PUT", f"/guilds/{gid}/members/@me", bob)
    channel = http("POST", f"/guilds/{gid}/channels", alice, {"name": "voice", "type": 2}, expected=201)["id"]
    print(f"PASS: registered 2 users and a guild voice channel ({checks} checks)")

    with vc.connect(wsurl, compression=None) as alice_gw, vc.connect(wsurl, compression=None) as bob_gw:
        vc.identify_gateway(alice_gw, alice)
        vc.identify_gateway(bob_gw, bob)
        alice_ticket = join_for(alice_gw, alice_id, gid, channel)
        bob_ticket = join_for(bob_gw, bob_id, gid, channel)

        alice_client = DaveClient(origin, alice_ticket, alice_id, bob_id, channel, dave)
        bob_client = DaveClient(origin, bob_ticket, bob_id, alice_id, channel, dave)

        alice_sender = alice_client.select()
        bob_sender = bob_client.select()
        assert alice_sender == bob_sender, "the external sender is per gateway process"
        assert alice_sender[0] == 0x40 and alice_sender[1] == 0x41 and alice_sender[2] == 0x04, alice_sender[:6].hex()
        check("SELECT_PROTOCOL negotiates dave_protocol_version 1 and opcode 25 carries the gateway P-256 external sender")

        # op 24 epoch=1 -> Init + key package (the reset path also uses it). The initial join is
        # driven by SELECT_PROTOCOL_ACK, exactly like DaveSessionManager.onSelectProtocolAck.
        alice_key_package = alice_client.send_key_package()
        bob_key_package = bob_client.send_key_package()
        parsed = parse_key_package(alice_key_package)
        assert parsed["version"] == 1 and parsed["cipher_suite"] == 2, parsed
        assert parsed["credential_type"] == 1 and parsed["identity"] == int(alice_id).to_bytes(8, "big"), parsed
        assert parsed["signature_key"][0] == 4 and len(parsed["signature_key"]) == 65, len(parsed["signature_key"])
        assert parsed["source"] == 1 and parsed["not_before"] == 0 and parsed["not_after"] == (1 << 64) - 1, parsed
        check("libdave key package is MLS 1.0 ciphersuite 2, basic 8-byte BE identity, max lifetime and a P-256 leaf key")

        # Both key packages are queued: each client is sent the add proposal for the other one.
        alice_client.pump_until(lambda m: m[0] == "binary" and m[1] == 27)
        bob_client.pump_until(lambda m: m[0] == "binary" and m[1] == 27)
        assert alice_client.commits_sent == 1 and bob_client.commits_sent == 1
        check("ProcessProposals accepts the gateway's signed external add proposals and each client produces commit+welcome")

        # Both commits race; the gateway accepts exactly one and ignores the other (epoch mismatch).
        alice_transition = alice_client.finish_transition()
        bob_transition = bob_client.finish_transition()
        assert alice_transition == bob_transition, (alice_transition, bob_transition)
        assert (alice_client.commits_processed + alice_client.welcomes_processed) == 1
        assert (bob_client.commits_processed + bob_client.welcomes_processed) == 1
        assert (alice_client.commits_processed == 1) != (bob_client.commits_processed == 1), "exactly one committer"
        check(f"one commit is accepted and announced (29) while the other member joins by welcome (30), transition {alice_transition}")

        alice_client.pump_until(lambda m: m[0] == "json" and m[1] == 22)
        bob_client.pump_until(lambda m: m[0] == "json" and m[1] == 22)
        assert alice_transition in alice_client.executed and bob_transition in bob_client.executed
        check("both members report opcode 23 and the gateway executes the transition (opcode 22)")

        # Same MLS epoch: the epoch authenticator is a group-wide value.
        alice_auth = alice_client.session.last_epoch_authenticator()
        bob_auth = bob_client.session.last_epoch_authenticator()
        assert len(alice_auth) == 32 and alice_auth == bob_auth, (len(alice_auth), alice_auth.hex(), bob_auth.hex())
        check("both libdave clients are in the same MLS group/epoch (identical epoch authenticator)")

        # Same per-user key ratchet: A's ratchet for A encrypts, B's ratchet for A decrypts.
        assert alice_client.ratchets.get(alice_id) is not None and bob_client.ratchets.get(alice_id) is not None
        assert alice_client.ratchets.get(bob_id) is not None and bob_client.ratchets.get(bob_id) is not None
        opus_frame = bytes([0xF8, 0x03]) + bytes((i * 7 + 1) & 0xFF for i in range(40))
        sealed = dave_encrypt(dave, alice_client.ratchets[alice_id], 1111, opus_frame)
        opened = dave_decrypt(dave, bob_client.ratchets[alice_id], sealed)
        assert opened == opus_frame, (opened.hex(), opus_frame.hex())
        assert sealed != opus_frame and sealed[-2:] == b"\xfa\xfa", sealed[-6:].hex()
        check(f"libdave encrypts an Opus frame on client A and client B decrypts it byte-identically ({len(sealed)} bytes)")

        # And the other direction, using B's ratchet as derived by both clients.
        sealed_b = dave_encrypt(dave, bob_client.ratchets[bob_id], 2222, opus_frame[::-1])
        opened_b = dave_decrypt(dave, alice_client.ratchets[bob_id], sealed_b)
        assert opened_b == opus_frame[::-1]
        check("the reverse direction (B encrypts with B's ratchet, A decrypts) also round-trips")

        # Feed the real DAVE ciphertext through the native SFU self-test: opaque forwarding plus
        # RFC 4588 RTX must preserve it byte for byte.
        if sfu_dll is not None and Path(sfu_dll).exists():
            env = dict(os.environ, SFU_DAVE_SAMPLE_FRAME=sealed.hex())
            completed = subprocess.run(["dotnet", str(sfu_dll), "--self-test"], env=env,
                                       capture_output=True, text=True, timeout=180)
            output = completed.stdout + completed.stderr
            assert completed.returncode == 0 and "SELF-TEST PASSED" in output, output[-3000:]
            assert "encrypted RTX payload is byte-identical, DAVE trailer included" in output, output[-3000:]
            assert "encrypted RID switch forwards only the new layer" in output
            check("the native SFU forwards the real DAVE frame opaquely and RTX preserves it byte-identically")
        else:
            print(f"unverified: native SFU opaque forwarding of the DAVE frame (SFU dll not found at {sfu_dll})")

        # B leaves the channel through the gateway (not a bare socket close: a client close keeps
        # the session resumable for 30 s), so A's group drops to a sole member and is reset:
        # opcode 24 prepare epoch 1 then opcode 21 transition 0.
        vc.frame(bob_gw, 4, {"guild_id": gid, "channel_id": None, "self_mute": False, "self_deaf": False})
        epoch = alice_client.pump_until(lambda m: m[0] == "json" and m[1] == 24)
        assert epoch[2] == {"protocol_version": 1, "epoch": 1}, epoch
        transition = alice_client.pump_until(lambda m: m[0] == "json" and m[1] == 21)
        assert transition[2] == {"protocol_version": 1, "transition_id": 0}, transition
        assert alice_client.key_packages_sent >= 2, alice_client.key_packages_sent
        check("the last member leaving resets the group: opcode 24 epoch=1 re-inits libdave and sends a key package, opcode 21 transition 0")

    print(f"\ndave_libdave_contract: {checks} checks passed")
    return checks


def dave_encrypt(dave, ratchet, ssrc, frame):
    from libdave import Encryptor
    encryptor = Encryptor(dave)
    encryptor.set_key_ratchet(ratchet)
    encryptor.assign_ssrc(ssrc, CODEC_OPUS)
    return encryptor.encrypt(MEDIA_AUDIO, ssrc, frame)


def dave_decrypt(dave, ratchet, frame):
    from libdave import Decryptor
    decryptor = Decryptor(dave)
    decryptor.transition_to_key_ratchet(ratchet)
    return decryptor.decrypt(MEDIA_AUDIO, frame)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("--dll", default=str(REPO / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll"))
    parser.add_argument("--sfu-dll", default=str(REPO / "Spacebar.Sfu" / "bin" / "Debug" / "net11.0" / "Spacebar.Sfu.dll"))
    args = parser.parse_args()
    dll = Path(args.dll).absolute()
    if not dll.exists():
        sys.exit(f"Host assembly not found: {dll}. Build the project first.")
    with vc.disposable_host(dll) as (origin, datasource):
        run_contract(origin, datasource, args.sfu_dll)


if __name__ == "__main__":
    main()
