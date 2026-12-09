"""E2EE REST remainder behavior contract: the 12 gap routes from
.opencode-findings/missed-routes.md's "E2EE remainder" section —
POST /e2ee/embeds, POST /e2ee/keys/query, POST /e2ee/soundmoji,
GET/PUT /channels/:id/e2ee, GET /users/@me/e2ee, POST /e2ee/password,
POST /e2ee/reset, POST /e2ee/link, POST/POST .../backup/keys(+/query),
PATCH /users/@me/e2ee/backup — implemented in Security/E2eeEndpoints.cs.

Device registration (POST /users/@me/e2ee/devices) verifies a raw Ed25519 signature
with NSec, the same bytes Node's crypto.verify accepts. The envelope section below
signs a device and a message that way. The other routes still don't verify Ed25519
themselves, so their prerequisite rows are seeded via sqlcmd while every route under
test is driven over real HTTP.

Run against an explicitly disposable, already-running host:
  python Test/Spacebar.Server/e2ee_rest_contract.py --origin http://127.0.0.1:PORT \
      --disposable-host --datasource "(localdb)\\ZircordCheckXXXXXXXXXXXX"
Or end-to-end, standalone (builds nothing; spins its own disposable LocalDB instance,
runs migrations, starts/stops a host from an already-built --dll):
  python Test/Spacebar.Server/e2ee_rest_contract.py --dll path\\to\\Spacebar.Server.dll
"""

import argparse
import hashlib
import base64
import json
import os
import re
import socket
import subprocess
import tempfile
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

import websocket
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec

PROJECT = Path(__file__).resolve().parents[3] / "Server" / "Spacebar.Server"


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None


def sql(datasource, query):
    subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query], check=True)


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def gateway_connect(origin, token):
    url = origin.replace("https://", "wss://", 1).replace("http://", "ws://", 1) + "/gateway"
    ws = websocket.create_connection(url, timeout=40)
    hello = json.loads(ws.recv())
    assert hello.get("op") == 10, hello
    ws.send(json.dumps({"op": 2, "d": {"token": token, "properties": {"os": "test", "browser": "test", "device": "test"}, "capabilities": 0}}))
    while True:
        message = json.loads(ws.recv())
        if message.get("t") == "READY":
            return ws
        assert message.get("op") == 0, message


def wait_for_dispatch(ws, event_name, timeout=10):
    ws.settimeout(timeout)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            message = json.loads(ws.recv())
        except websocket.WebSocketTimeoutException:
            break
        if message.get("op") == 0 and message.get("t") == event_name:
            return message["d"]
    raise AssertionError(f"Timed out waiting for gateway dispatch {event_name}")


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result.get("code") if isinstance(result, dict) else result)
        checks += 1
        return result

    def register(label):
        name = "E2ee" + label + uuid4().hex[:8]
        password = "Test!9" + uuid4().hex
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": password, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"], password

    def befriend(a_token, a_id, b_token, b_id):
        call("PUT", f"/users/@me/relationships/{b_id}", a_token, {}, expected=204)
        call("PUT", f"/users/@me/relationships/{a_id}", b_token, {}, expected=204)

    def seed_identity(user_id, public_key):
        sql(datasource, "SET NOCOUNT ON; DELETE dbo.e2ee_identities WHERE user_id=" + user_id + "; "
            f"INSERT dbo.e2ee_identities (user_id, public_key, created_at) VALUES ({user_id}, N'{public_key}', SYSUTCDATETIME());")

    def seed_device(device_id, user_id, status="active"):
        signing_key = b64url(os.urandom(32))
        prekey_public = b64url(os.urandom(32))
        prekey_sig = b64url(os.urandom(64))
        sql(datasource, "SET NOCOUNT ON; "
            f"INSERT dbo.e2ee_devices (id,user_id,name,signing_key,identity_signature,status,prekey_id,prekey_public,prekey_signature,prekey_updated_at,created_at) "
            f"VALUES (N'{device_id}',{user_id},NULL,N'{signing_key}',NULL,N'{status}',1,N'{prekey_public}',N'{prekey_sig}',SYSUTCDATETIME(),SYSUTCDATETIME());")
        return signing_key

    def seed_backup(user_id, identity_key):
        sql(datasource, "SET NOCOUNT ON; DELETE dbo.e2ee_backups WHERE user_id=" + user_id + "; "
            f"INSERT dbo.e2ee_backups (user_id,mode,kdf,salt,identity_key,wrapped_identity,backup_public_key,backup_key_signature,wrapped_backup_key,version) "
            f"VALUES ({user_id},N'password',N'{{}}',N'{b64url(os.urandom(16))}',N'{identity_key}',N'{b64url(os.urandom(48))}',"
            f"N'{b64url(os.urandom(32))}',N'{b64url(os.urandom(64))}',N'{b64url(os.urandom(48))}',1);")

    def seed_former_recipient(channel_id, user_id):
        # Simulates "left the group DM": no HTTP path populates dbo.former_recipients (nothing in the
        # codebase inserts into it outside this file's own SharesE2eeContext reader), so this mirrors
        # soundboard_contract.py's direct-seed technique for state with no HTTP path.
        row_id = uuid4().int % (1 << 61)
        sql(datasource, "SET NOCOUNT ON; "
            f"DELETE dbo.recipients WHERE channel_id={channel_id} AND user_id={user_id}; "
            f"INSERT dbo.former_recipients (id,channel_id,user_id) VALUES ({row_id},{channel_id},{user_id});")

    alice, alice_id, alice_pw = register("Alice")
    bob, bob_id, _ = register("Bob")
    charlie, charlie_id, _ = register("Charlie")
    dana, dana_id, _ = register("Dana")
    eve, eve_id, _ = register("Eve")
    channels = {}  # label -> (token, channel_id), filled in as each is created; cleaned up below

    try:
        befriend(alice, alice_id, bob, bob_id)

        # Real identity creation (no Ed25519 math: new-identity path only length-checks the key).
        alice_identity = b64url(os.urandom(32))
        call("PUT", "/users/@me/e2ee/identity", alice, {"public_key": alice_identity})
        for uid, key in ((bob_id, b64url(os.urandom(32))), (charlie_id, b64url(os.urandom(32))),
                         (dana_id, b64url(os.urandom(32))), (eve_id, b64url(os.urandom(32)))):
            seed_identity(uid, key)
        bob_device = "dev-bob-" + uuid4().hex[:12]
        charlie_device = "dev-charlie-" + uuid4().hex[:12]
        dana_device = "dev-dana-" + uuid4().hex[:12]
        eve_device = "dev-eve-" + uuid4().hex[:12]
        seed_device(bob_device, bob_id)
        seed_device(charlie_device, charlie_id)
        seed_device(dana_device, dana_id)
        seed_device(eve_device, eve_id)
        alice_device_a = "dev-alice-a-" + uuid4().hex[:12]
        alice_device_b = "dev-alice-b-" + uuid4().hex[:12]
        seed_device(alice_device_a, alice_id, status="active")
        seed_device(alice_device_b, alice_id, status="pending")

        # ------------------------------------------------------------------
        # GET /users/@me/e2ee — self device/identity summary
        # ------------------------------------------------------------------
        dm_ad = call("POST", "/users/@me/channels", alice, {"recipients": [dana_id]})["id"]
        channels["dm_ad"] = (alice, dm_ad)
        # Captured before the first GET /channels/:id/e2ee, which turns the DM private by default.
        # A plaintext send after that point is E2EE_REQUIRED (90002).
        backup_message = call("POST", f"/channels/{dm_ad}/messages", alice, {"content": "e2ee backup key contract"})
        state = call("GET", "/users/@me/e2ee", alice)
        assert state["identity_key"] == alice_identity, state
        assert state["private_by_default"] is True
        assert {d["device_id"] for d in state["devices"]} == {alice_device_a, alice_device_b}
        assert dm_ad in state["channels"], state["channels"]

        # ------------------------------------------------------------------
        # POST /e2ee/keys/query — batch device key fetch, with the
        # sharesE2eeContext authorization filter (friends / DM co-members,
        # including former ones; a bare user_id is NOT a free pass).
        # ------------------------------------------------------------------
        friend_only = call("POST", "/e2ee/keys/query", alice, {"user_ids": [bob_id]})
        assert friend_only["users"][bob_id]["identity_key"] is not None
        assert friend_only["users"][bob_id]["devices"][0]["device_id"] == bob_device
        assert "channel_members" not in friend_only

        stranger_excluded = call("POST", "/e2ee/keys/query", alice, {"user_ids": [charlie_id]})
        assert charlie_id not in stranger_excluded["users"], stranger_excluded

        mixed = call("POST", "/e2ee/keys/query", alice, {"user_ids": [bob_id, charlie_id]})
        assert set(mixed["users"]) == {bob_id}, mixed

        # channel_id membership is its own, separate allowance — Dana is reachable
        # through the DM even though Alice and Dana never became friends.
        via_channel = call("POST", "/e2ee/keys/query", alice, {"channel_id": dm_ad})
        assert set(via_channel["channel_members"]) == {alice_id, dana_id}, via_channel
        assert via_channel["users"][dana_id]["devices"][0]["device_id"] == dana_device
        assert charlie_id not in via_channel["users"]

        foreign_channel = call("POST", "/users/@me/channels", bob, {"recipients": [charlie_id]})["id"]
        channels["foreign"] = (bob, foreign_channel)
        foreign_message = call("POST", f"/channels/{foreign_channel}/messages", bob, {"content": "not alice's channel"})
        bob_own_message = call("POST", f"/channels/{foreign_channel}/messages", bob, {"content": "bob's own backup key"})
        call("POST", "/e2ee/keys/query", alice, {"channel_id": foreign_channel}, expected=404)

        too_many = call("POST", "/e2ee/keys/query", alice, {"user_ids": [str(1000000000000000000 + i) for i in range(101)]}, expected=400)
        assert too_many["code"] == 50035, too_many

        # Former group-DM co-membership still counts (left, not a stranger).
        group_dm = call("POST", "/users/@me/channels", alice, {"recipients": [eve_id, bob_id]})["id"]
        channels["group_dm"] = (alice, group_dm)
        before_leave = call("POST", "/e2ee/keys/query", alice, {"user_ids": [eve_id]})
        assert eve_id in before_leave["users"]
        seed_former_recipient(group_dm, eve_id)
        after_leave = call("POST", "/e2ee/keys/query", alice, {"user_ids": [eve_id]})
        assert eve_id in after_leave["users"], "sharesE2eeContext must still allow a former DM co-member"

        # ------------------------------------------------------------------
        # POST /e2ee/embeds — cache-first embed resolution: a seeded cache row
        # yields a rehydrated key (even an empty card array), a miss stays
        # keyless, duplicates and invalid/oversized URLs drop, and only the
        # first five distinct URLs are considered.
        # ------------------------------------------------------------------
        for cache_id, cache_url, cache_title in ((910000000000000001, "https://example.org/a", "A"), (910000000000000002, "https://example.org/b", "B")):
            sql(datasource, f"INSERT dbo.embed_cache(id,url,embeds,created_at) VALUES ({cache_id},'{cache_url}',"
                f"(SELECT '{cache_url}' AS url,'link' AS type,'{cache_title}' AS title FOR JSON PATH),SYSUTCDATETIME())")
        oversized = "https://example.org/" + "x" * 2050
        embeds = call("POST", "/e2ee/embeds", alice, {"urls": [
            "https://example.org/a", "not-a-url", "https://example.org/a", oversized,
            "https://example.org/b", "https://example.invalid/c", "https://example.invalid/d",
            "https://example.invalid/e", "https://example.invalid/f",
        ]})["embeds"]
        assert set(embeds) == {"https://example.org/a", "https://example.org/b"}, embeds
        # With previews off, PreviewPolicy.Target refuses the stored card and Rehydrate drops it,
        # but the cache-first key is still emitted with an array (never a miss).
        assert isinstance(embeds["https://example.org/a"], list), embeds
        assert isinstance(embeds["https://example.org/b"], list), embeds
        assert "not-a-url" not in embeds and oversized not in embeds

        for n in range(1, 7):
            cache_url = f"https://example.org/cap{n}"
            sql(datasource, f"INSERT dbo.embed_cache(id,url,embeds,created_at) VALUES ({910000000000000010 + n},'{cache_url}',"
                f"(SELECT '{cache_url}' AS url,'link' AS type,'{n}' AS title FOR JSON PATH),SYSUTCDATETIME())")
        capped = call("POST", "/e2ee/embeds", alice, {"urls": [f"https://example.org/cap{n}" for n in range(1, 7)]})["embeds"]
        assert list(capped) == [f"https://example.org/cap{n}" for n in range(1, 6)], capped
        assert call("POST", "/e2ee/embeds", alice, {"urls": ["https://nocache.invalid/x"]})["embeds"] == {}
        assert call("POST", "/e2ee/embeds", alice, {})["embeds"] == {}

        # ------------------------------------------------------------------
        # POST /e2ee/soundmoji — soundmoji id resolution
        # ------------------------------------------------------------------
        default_only = call("POST", "/e2ee/soundmoji", alice, {"refs": ["0:1", "0:999", "not-a-ref", "0:1"]})["sounds"]
        assert len(default_only) == 1 and default_only[0] == {
            "sound_id": "1", "guild_id": "0", "name": "quack", "emoji_name": "🦆",
            "emoji_id": None, "volume": 1.0, "available": True, "user_id": None,
        }, default_only

        guild = call("POST", "/guilds", alice, {"name": "E2eeSoundmoji-" + uuid4().hex[:8]}, expected=201)
        gid = guild["id"]
        try:
            sound = call("POST", f"/guilds/{gid}/soundboard-sounds", alice,
                        {"name": "custom", "sound": "data:audio/mpeg;base64,AA==", "emoji_name": "woof"}, expected=201)
            broken = call("POST", f"/guilds/{gid}/soundboard-sounds", alice,
                         {"name": "broken", "sound": "data:audio/mpeg;base64,AA=="}, expected=201)
            sql(datasource, f"UPDATE dbo.soundboard_sounds SET available=0 WHERE id={broken['id']}")
            resolved = call("POST", "/e2ee/soundmoji", alice, {"refs": [f"{gid}:{sound['id']}", f"{gid}:{broken['id']}"]})["sounds"]
            assert len(resolved) == 1 and resolved[0]["sound_id"] == sound["id"] and resolved[0]["guild_id"] == gid
            assert resolved[0]["name"] == "custom" and resolved[0]["emoji_name"] == "woof" and resolved[0]["available"] is True

            # ------------------------------------------------------------------
            # GET/PUT /channels/:id/e2ee — per-channel encryption state
            # ------------------------------------------------------------------
            dana_ws = gateway_connect(origin, dana)
            try:
                first_get = call("GET", f"/channels/{dm_ad}/e2ee", alice)
                assert first_get == {"channel_id": dm_ad, "enabled": True, "enabled_at": first_get["enabled_at"]}
                assert first_get["enabled_at"] is not None
                # The fix under test: the FIRST auto-enable must notify every other
                # recipient via the gateway, exactly like the explicit PUT path does.
                dispatch = wait_for_dispatch(dana_ws, "CHANNEL_E2EE_UPDATE")
                assert dispatch["channel_id"] == dm_ad and dispatch["enabled"] is True
                assert dispatch["enabled_at"] == first_get["enabled_at"] and dispatch["user_id"] == alice_id
            finally:
                dana_ws.close()

            second_get = call("GET", f"/channels/{dm_ad}/e2ee", alice)
            assert second_get["enabled_at"] == first_get["enabled_at"], "re-GET must be idempotent, not re-flip the timestamp"

            idempotent_put = call("PUT", f"/channels/{dm_ad}/e2ee", alice, {"enabled": True})
            assert idempotent_put["enabled_at"] == first_get["enabled_at"]

            cannot_disable = call("PUT", f"/channels/{dm_ad}/e2ee", alice, {"enabled": False}, expected=400)
            assert cannot_disable["code"] == 90011, cannot_disable

            call("GET", f"/channels/{foreign_channel}/e2ee", alice, expected=404)

            guild_channel = call("POST", f"/guilds/{gid}/channels", alice, {"name": "general", "type": 0}, expected=201)
            unsupported = call("PUT", f"/channels/{guild_channel['id']}/e2ee", alice, {"enabled": True}, expected=400)
            assert unsupported["code"] == 90004, unsupported

            # Upstream quirk, faithfully ported: ensureDefaultPrivateEncryption flips
            # e2ee_enabled_at unconditionally for any DM/group-DM channel before the
            # RECIPIENT_NO_DEVICES gate ever runs, so that gate is unreachable dead
            # code on BOTH sides — PUT succeeds on a fresh channel even when a member
            # (charlie, here) never registered any device.
            dm_ac = call("POST", "/users/@me/channels", alice, {"recipients": [charlie_id]})["id"]
            channels["dm_ac"] = (alice, dm_ac)
            dead_gate = call("PUT", f"/channels/{dm_ac}/e2ee", alice, {"enabled": True})
            assert dead_gate["enabled"] is True

            # ------------------------------------------------------------------
            # POST /users/@me/e2ee/backup/keys (+/query) — per-message
            # encrypted key backup pool
            # ------------------------------------------------------------------
            seed_backup(alice_id, alice_identity)
            backed = call("GET", "/users/@me/e2ee", alice)
            assert backed["backup_key"]["public_key"] and backed["backup_key"]["signature"], backed["backup_key"]
            message = backup_message
            mid = message["id"]
            fmid = foreign_message["id"]

            enc, wrapped = b64url(os.urandom(32)), b64url(os.urandom(24))
            call("POST", "/users/@me/e2ee/backup/keys", alice, {"keys": [
                {"message_id": mid, "enc": enc, "wrapped": wrapped},
                {"message_id": fmid, "enc": b64url(os.urandom(32)), "wrapped": b64url(os.urandom(24))},
            ]}, expected=204)
            queried = call("POST", "/users/@me/e2ee/backup/keys/query", alice, {"message_ids": [mid, fmid, "999999999999999999"]})["keys"]
            by_id = {k["message_id"]: k for k in queried}
            assert by_id[mid]["enc"] == enc and by_id[mid]["wrapped"] == wrapped
            assert fmid not in by_id, "a message outside the user's own channels must not be persisted"

            duplicate = call("POST", "/users/@me/e2ee/backup/keys", alice,
                             {"keys": [{"message_id": mid, "enc": enc, "wrapped": wrapped}, {"message_id": mid, "enc": enc, "wrapped": wrapped}]},
                             expected=400)
            assert duplicate["code"] == 90014, duplicate

            bad_wrapped = call("POST", "/users/@me/e2ee/backup/keys", alice,
                              {"keys": [{"message_id": mid, "enc": enc, "wrapped": "not base64url!"}]}, expected=400)
            assert bad_wrapped["code"] == 90014

            no_backup = call("POST", "/users/@me/e2ee/backup/keys", charlie, {"keys": [{"message_id": mid, "enc": enc, "wrapped": wrapped}]}, expected=404)
            assert no_backup["code"] == 90013, no_backup

            # Round trip + isolation: a second user's identical message-key upload
            # (own backup, own message) must not collide with or leak Alice's rows.
            seed_backup(bob_id, b64url(os.urandom(32)))
            bob_mid = bob_own_message["id"]
            bob_enc, bob_wrapped = b64url(os.urandom(32)), b64url(os.urandom(24))
            call("POST", "/users/@me/e2ee/backup/keys", bob, {"keys": [{"message_id": bob_mid, "enc": bob_enc, "wrapped": bob_wrapped}]}, expected=204)
            alice_view_of_bob_message = call("POST", "/users/@me/e2ee/backup/keys/query", alice, {"message_ids": [bob_mid]})["keys"]
            assert alice_view_of_bob_message == [], "per-user backup key storage must stay isolated per user_id, not per message_id"
            bob_view = call("POST", "/users/@me/e2ee/backup/keys/query", bob, {"message_ids": [bob_mid]})["keys"]
            assert bob_view[0]["enc"] == bob_enc and bob_view[0]["wrapped"] == bob_wrapped

            too_many_keys = call("POST", "/users/@me/e2ee/backup/keys", alice,
                                 {"keys": [{"message_id": str(1000000000000000000 + i), "enc": enc, "wrapped": wrapped} for i in range(101)]},
                                 expected=400)
            assert too_many_keys["code"] == 90014
        finally:
            call("DELETE", f"/guilds/{gid}", alice, expected=204)

        # ------------------------------------------------------------------
        # POST /e2ee/link — device link protocol messages
        # ------------------------------------------------------------------
        alice_ws = gateway_connect(origin, alice)
        try:
            call("POST", "/users/@me/e2ee/link", alice,
                 {"stage": "request", "request_id": "contractlinkrequest01", "device_id": alice_device_a, "name": "New laptop"}, expected=204)
            request_dispatch = wait_for_dispatch(alice_ws, "E2EE_LINK_REQUEST")
            assert request_dispatch["request_id"] == "contractlinkrequest01" and request_dispatch["stage"] == "request"
            assert request_dispatch["name"] == "New laptop"

            call("POST", "/users/@me/e2ee/link", alice,
                 {"stage": "deny", "request_id": "contractlinkdeny000001", "to_device": alice_device_b}, expected=204)
            deny_dispatch = wait_for_dispatch(alice_ws, "E2EE_LINK_RESPONSE")
            assert deny_dispatch["stage"] == "deny" and deny_dispatch["to_device"] == alice_device_b
            devices_dispatch = wait_for_dispatch(alice_ws, "E2EE_DEVICES_UPDATE")
            assert devices_dispatch["user_id"] == alice_id
        finally:
            alice_ws.close()
        after_deny = call("GET", "/users/@me/e2ee", alice)
        denied = next(d for d in after_deny["devices"] if d["device_id"] == alice_device_b)
        assert denied["status"] == "revoked", denied

        bad_request_id = call("POST", "/users/@me/e2ee/link", alice, {"stage": "request", "request_id": "short"}, expected=400)
        assert bad_request_id["code"] == 90015, bad_request_id
        unknown_device = call("POST", "/users/@me/e2ee/link", alice,
                              {"stage": "request", "request_id": "contractlinkunknown001", "device_id": "no-such-device-at-all"}, expected=403)
        assert unknown_device["code"] == 90006, unknown_device


        # ------------------------------------------------------------------
        # Real Ed25519 device registration (the same raw signature Node's
        # crypto.verify accepts) and an encrypted message envelope.
        # applyE2eeToMessage: every active member device needs a key slot bound
        # to its current prekey, and keys[]/backup[] must be HPKE content-key
        # wraps (32-byte X25519 enc, 48-byte ciphertext).
        # ------------------------------------------------------------------
        from cryptography.hazmat.primitives import serialization
        from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
        from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey

        def x25519_public():
            return b64url(X25519PrivateKey.generate().public_key().public_bytes(
                serialization.Encoding.Raw, serialization.PublicFormat.Raw))

        def ed25519_pair():
            secret = Ed25519PrivateKey.generate()
            public = secret.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
            return secret, b64url(public)

        def ed_sign(secret, message):
            return b64url(secret.sign(message.encode()))

        def device_id_for(public_key):
            return b64url(hashlib.sha256(base64.urlsafe_b64decode(public_key + "==")).digest()[:16])

        def signed_document(channel_id, author_id, nonce, env):
            bind = ("m:" + env["mid"]) if env.get("mid") is not None else "n:" + (nonce or "")
            keys = sorted(env["keys"], key=lambda k: k["device_id"])
            signed = ["fosscord-e2ee/v1/sig", str(channel_id), str(author_id), bind, env["v"], env["alg"],
                      env["sender_device"], env.get("mid"), env["iv"], env["ct"],
                      [[k["user_id"], k["device_id"], k["prekey_id"], k["enc"], k["wrapped"]] for k in keys]]
            if "backup" in env:
                backup = sorted(env["backup"], key=lambda b: b["user_id"])
                signed.append([[b["user_id"], b["enc"], b["wrapped"]] for b in backup])
            if "mentions" in env:
                signed.append({"mentions": sorted(env["mentions"])})
            return json.dumps(signed, separators=(",", ":"), ensure_ascii=False)

        def seal_slot(user_id, device_id, prekey_id=1):
            return {"user_id": str(user_id), "device_id": device_id, "prekey_id": prekey_id,
                    "enc": x25519_public(), "wrapped": b64url(os.urandom(48))}

        def signed_envelope(sender, keys, nonce, secret, channel_id, author_id, backup=None, mentions=None, mid=None):
            env = {"v": 1, "alg": "x25519-hpke-aes256gcm-ed25519", "sender_device": sender,
                   "iv": b64url(os.urandom(12)), "ct": b64url(os.urandom(24)), "keys": keys}
            if mid is not None:
                env["mid"] = str(mid)
            if backup is not None:
                env["backup"] = backup
            if mentions is not None:
                env["mentions"] = mentions
            env["sig"] = ed_sign(secret, signed_document(channel_id, author_id, nonce, env))
            return env

        def register_signed_device(token, user_id, identity_secret):
            secret, public = ed25519_pair()
            device_id = device_id_for(public)
            prekey = x25519_public()
            prekey_sig = ed_sign(secret, f"fosscord-e2ee/v1/prekey\n{device_id}\n1\n{prekey}")
            body = {"device_id": device_id, "signing_key": public, "name": "contract",
                    "prekey": {"id": 1, "public_key": prekey, "signature": prekey_sig}}
            rejected = call("POST", "/users/@me/e2ee/devices", token,
                            {**body, "identity_signature": b64url(os.urandom(64))}, expected=400)
            assert rejected["code"] == 90009, rejected
            created = call("POST", "/users/@me/e2ee/devices", token, {
                **body, "identity_signature": ed_sign(identity_secret, f"fosscord-e2ee/v1/device\n{user_id}\n{device_id}\n{public}"),
            })
            assert created["status"] == "active" and created["device_id"] == device_id, created
            assert created["prekey"]["public_key"] == prekey
            return secret, device_id

        frank, frank_id, _ = register("Frank")
        grace, grace_id, _ = register("Grace")
        frank_identity, frank_identity_pub = ed25519_pair()
        grace_identity, grace_identity_pub = ed25519_pair()
        call("PUT", "/users/@me/e2ee/identity", frank, {"public_key": frank_identity_pub})
        call("PUT", "/users/@me/e2ee/identity", grace, {"public_key": grace_identity_pub})
        frank_device_key, frank_device = register_signed_device(frank, frank_id, frank_identity)
        _, grace_device = register_signed_device(grace, grace_id, grace_identity)
        frank_grace = call("POST", "/users/@me/channels", frank, {"recipients": [grace_id]})["id"]
        channels["frank_grace"] = (frank, frank_grace)
        assert call("GET", f"/channels/{frank_grace}/e2ee", frank)["enabled"] is True

        nonce = "envelope" + uuid4().hex[:16]
        missing_slot = call("POST", f"/channels/{frank_grace}/messages", frank, {
            "nonce": nonce, "encrypted": signed_envelope(frank_device, [seal_slot(frank_id, frank_device)], nonce, frank_device_key, frank_grace, frank_id),
        }, expected=409)
        assert missing_slot["code"] == 90001, missing_slot

        stale_prekey = call("POST", f"/channels/{frank_grace}/messages", frank, {
            "nonce": nonce, "encrypted": signed_envelope(
                frank_device, [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device, prekey_id=9)],
                nonce, frank_device_key, frank_grace, frank_id),
        }, expected=409)
        assert stale_prekey["code"] == 90001, stale_prekey

        short_wrap = signed_envelope(
            frank_device, [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device)],
            nonce, frank_device_key, frank_grace, frank_id)
        short_wrap["keys"][0]["wrapped"] = b64url(os.urandom(24))
        short_wrap["sig"] = ed_sign(frank_device_key, signed_document(frank_grace, frank_id, nonce, short_wrap))
        short = call("POST", f"/channels/{frank_grace}/messages", frank, {"nonce": nonce, "encrypted": short_wrap}, expected=400)
        assert short["code"] == 90003, short

        outsider = call("POST", f"/channels/{frank_grace}/messages", frank, {
            "nonce": nonce, "encrypted": signed_envelope(
                frank_device, [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device)],
                nonce, frank_device_key, frank_grace, frank_id,
                backup=[{"user_id": "1", "enc": x25519_public(), "wrapped": b64url(os.urandom(48))}]),
        }, expected=409)
        assert outsider["code"] == 90001, outsider

        self_mention = call("POST", f"/channels/{frank_grace}/messages", frank, {
            "nonce": nonce, "encrypted": signed_envelope(
                frank_device, [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device)],
                nonce, frank_device_key, frank_grace, frank_id, mentions=[frank_id]),
        }, expected=400)
        assert self_mention["code"] == 90003, self_mention

        plaintext = call("POST", f"/channels/{frank_grace}/messages", frank, {"content": "not encrypted"}, expected=400)
        assert plaintext["code"] == 90002, plaintext

        slots = [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device)]
        backup = [{"user_id": grace_id, "enc": x25519_public(), "wrapped": b64url(os.urandom(48))}]
        sealed = signed_envelope(frank_device, slots, nonce, frank_device_key, frank_grace, frank_id,
                                 backup=backup, mentions=[grace_id])
        stored = call("POST", f"/channels/{frank_grace}/messages", frank, {"nonce": nonce, "content": "", "encrypted": sealed})
        assert stored["content"] == "\U0001f512 Encrypted message", stored["content"]
        assert stored["flags"] & 4, stored["flags"]
        assert {k["device_id"] for k in stored["encrypted"]["keys"]} == {frank_device, grace_device}
        assert stored["encrypted"]["backup"][0]["user_id"] == grace_id
        assert stored["encrypted"]["mentions"] == [grace_id]
        fetched = call("GET", f"/channels/{frank_grace}/messages/{stored['id']}", grace)
        assert fetched["encrypted"]["ct"] == sealed["ct"] and fetched["encrypted"]["sig"] == sealed["sig"]
        assert fetched["content"] == stored["content"]

        dropped = call("PATCH", f"/channels/{frank_grace}/messages/{stored['id']}", frank, {"encrypted": signed_envelope(
            frank_device, [seal_slot(frank_id, frank_device)], nonce, frank_device_key, frank_grace, frank_id, mid=stored["id"])}, expected=409)
        assert dropped["code"] == 90001, dropped
        revised = signed_envelope(frank_device, [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device)],
                                  nonce, frank_device_key, frank_grace, frank_id, mid=stored["id"])
        edited = call("PATCH", f"/channels/{frank_grace}/messages/{stored['id']}", frank, {"encrypted": revised})
        assert edited["encrypted"]["mid"] == stored["id"] and edited["encrypted"]["ct"] == revised["ct"]

        # ------------------------------------------------------------------
        # POST /e2ee/password, POST /e2ee/reset — already-shipped routes,
        # exercised here only as a cheap regression check alongside the file's
        # other new routes (neither one touches Ed25519).
        # ------------------------------------------------------------------
        call("POST", "/users/@me/e2ee/password", alice, {"password": "definitely wrong"}, expected=400)
        call("POST", "/users/@me/e2ee/password", alice, {"password": alice_pw}, expected=204)

        new_identity_key = b64url(os.urandom(32))
        call("POST", "/users/@me/e2ee/reset", alice, {"password": "definitely wrong", "public_key": new_identity_key}, expected=400)
        reset_state = call("POST", "/users/@me/e2ee/reset", alice, {"password": alice_pw, "public_key": new_identity_key})
        assert reset_state["identity_key"] == new_identity_key and reset_state["identity_key"] != alice_identity
        assert all(d["status"] == "revoked" for d in reset_state["devices"])
        assert call("GET", "/users/@me/e2ee/backup", alice) is None, "reset must clear the backup row this contract seeded"

        # ------------------------------------------------------------------
        # POST /auth/logout revokes E2EE devices whose session row is gone
        # (revokeStaleE2eeDevices): a seeded device with no session must flip
        # to revoked when the account's last session is logged out.
        # ------------------------------------------------------------------
        ivan, ivan_id, _ = register("Ivan")
        ivan_device = "dev-ivan-" + uuid4().hex[:12]
        seed_device(ivan_device, ivan_id)
        call("POST", "/auth/logout", ivan, expected=204)
        sql(datasource, f"IF NOT EXISTS (SELECT 1 FROM dbo.e2ee_devices WHERE id=N'{ivan_device}' AND status=N'revoked') "
            "THROW 51000, 'E2EE device was not revoked on logout', 1;")
        checks += 1
        # ------------------------------------------------------------------
        # The same revokeStaleE2eeDevices call after the other self-service
        # security events: password change, account disable and deletion.
        # Each device is linked to a live session first, so it only becomes
        # stale when the event deletes that session.
        # ------------------------------------------------------------------
        def linked_device(label, token, user_id):
            device = "dev-" + label.lower() + "-" + uuid4().hex[:12]
            seed_device(device, user_id)
            sql(datasource, f"UPDATE dbo.e2ee_devices SET session_id=(SELECT TOP 1 session_id FROM dbo.sessions WHERE user_id={user_id}) WHERE id=N'{device}';")
            return device

        def assert_revoked(device, message):
            sql(datasource, f"IF NOT EXISTS (SELECT 1 FROM dbo.e2ee_devices WHERE id=N'{device}' AND status=N'revoked') THROW 51000, '{message}', 1;")

        password_token, password_id, password_value = register("PasswordRotate")
        password_device = linked_device("PasswordRotate", password_token, password_id)
        call("PATCH", "/users/@me", password_token, {"password": password_value, "new_password": "Test!9" + uuid4().hex})
        assert_revoked(password_device, "E2EE device was not revoked on password change")
        checks += 1

        disable_token, disable_id, disable_value = register("Disable")
        disable_device = linked_device("Disable", disable_token, disable_id)
        call("POST", "/users/@me/disable", disable_token, {"password": disable_value}, expected=204)
        assert_revoked(disable_device, "E2EE device was not revoked on disable")
        checks += 1

        delete_token, delete_id, delete_value = register("Delete")
        linked_device("Delete", delete_token, delete_id)
        call("POST", "/users/@me/delete", delete_token, {"password": delete_value}, expected=204)
        sql(datasource, f"IF EXISTS (SELECT 1 FROM dbo.e2ee_devices WHERE user_id={delete_id}) THROW 51000, 'E2EE device survived account deletion', 1;")
        checks += 1

        sms_token, sms_id, sms_value = register("Sms")
        sms_phone = "+1555" + "".join(str((int(c, 16) + i) % 10) for i, c in enumerate(uuid4().hex[:7]))
        sent = call("POST", "/users/@me/mfa/sms/enable", sms_token, {"phone": sms_phone, "password": sms_value})
        assert sent.get("dev_code") and len(sent["dev_code"]) == 6, sent
        sms_device = linked_device("Sms", sms_token, sms_id)
        enabled = call("POST", "/users/@me/mfa/sms/enable", sms_token, {"phone": sms_phone, "password": sms_value, "code": sent["dev_code"]})
        assert enabled["token"], enabled
        assert_revoked(sms_device, "E2EE device was not revoked on SMS enable")
        checks += 1
        sms_device2 = linked_device("Sms2", enabled["token"], sms_id)
        disabled = call("POST", "/users/@me/mfa/sms/disable", enabled["token"], {"password": sms_value})
        assert disabled["token"], disabled
        assert_revoked(sms_device2, "E2EE device was not revoked on SMS disable")
        checks += 1
    finally:
        for token, cid in channels.values():
            http(origin, "DELETE", "/api/v9" + f"/channels/{cid}", token)
    print(f"PASS: {checks} E2EE REST remainder HTTP checks, plus 3 gateway dispatch deliveries "
          f"(CHANNEL_E2EE_UPDATE on first GET, E2EE_LINK_REQUEST, E2EE_LINK_RESPONSE+E2EE_DEVICES_UPDATE)")


def _bootstrap_and_run():
    """Standalone end-to-end runner: spins its own disposable LocalDB instance, runs
    migrations, starts an already-built host, runs the contract, tears everything down."""
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--origin")
    parser.add_argument("--disposable-host", action="store_true")
    parser.add_argument("--datasource", help=r"SQL Server LocalDB datasource, e.g. (localdb)\ZircordCheckXXXXXXXXXXXX")
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll",
                        help="Only used in standalone mode (no --origin given)")
    args = parser.parse_args()

    if args.origin:
        if not args.disposable_host or urlparse(args.origin).hostname not in ("127.0.0.1", "localhost", "::1"):
            parser.error("Use a loopback fresh test host and explicitly pass --disposable-host")
        if not args.datasource:
            parser.error("--datasource is required to seed prerequisite e2ee_devices/e2ee_backups rows")
        run_contract(args.origin.rstrip("/"), args.datasource)
        return

    dll = args.dll.resolve(strict=True)
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-e2ee-") as directory:
        subprocess.run(["sqllocaldb", "create", instance, "-s"], check=True)
        try:
            path = str(Path(directory)).replace("'", "''")
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');"], check=True)
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                       "Spacebar__Limits__Rate__Enabled": "false", "Spacebar__Sms__DevMode": "true"})
            key = Path(directory) / "test-jwt.key"
            key.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
                serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
            env["Spacebar__Auth__PrivateKeyPath"] = str(key)
            subprocess.run(["dotnet", str(dll), "--migrate"], env=env, cwd=directory, check=True)
            with tempfile.TemporaryFile() as log:
                process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                           stdout=log, stderr=subprocess.STDOUT)
                try:
                    deadline = time.monotonic() + 90
                    ready = False
                    while process.poll() is None and time.monotonic() < deadline:
                        try:
                            resp = urlopen(origin + "/readyz", timeout=2)
                            if resp.status == 200:
                                ready = True
                                break
                        except Exception:
                            pass
                        time.sleep(0.15)
                    if not ready:
                        log.seek(0)
                        raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
                    run_contract(origin, datasource)
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try:
                            process.wait(timeout=8)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            subprocess.run(["sqllocaldb", "delete", instance], check=False)


if __name__ == "__main__":
    _bootstrap_and_run()
