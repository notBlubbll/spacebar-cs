"""E2EE REST remainder behavior contract: the 12 gap routes from
.opencode-findings/missed-routes.md's "E2EE remainder" section —
POST /e2ee/embeds, POST /e2ee/keys/query, POST /e2ee/soundmoji,
GET/PUT /channels/:id/e2ee, GET /users/@me/e2ee, POST /e2ee/password,
POST /e2ee/reset, POST /e2ee/link, POST/POST .../backup/keys(+/query),
PATCH /users/@me/e2ee/backup — implemented in Security/E2eeEndpoints.cs.

Device registration (POST /users/@me/e2ee/devices) verifies a raw Ed25519 signature
with NSec, the same bytes Node's crypto.verify accepts. The envelope section below
signs a device and a message that way. The backup escrow/recovery section uses
deterministic identity/backup keys and a fixed 32-byte backup secret, sealed exactly
like e2eeRecovery.ts; it needs E2EE_RECOVERY_MASTER_KEY (standalone mode sets a fixed
one, --origin mode skips the section unless the host was started with it). The other routes still don't verify Ed25519
themselves, so their prerequisite rows are seeded via sqlcmd while every route under
test is driven over real HTTP.

Run against an explicitly disposable, already-running host:
  python Test/Spacebar.Server/e2ee_rest_contract.py --origin http://127.0.0.1:PORT \
      --disposable-host --datasource "(localdb)\\SpacebarCheckXXXXXXXXXXXX"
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
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF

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
    seen = []
    while time.monotonic() < deadline:
        try:
            message = json.loads(ws.recv())
        except websocket.WebSocketTimeoutException:
            break
        if message.get("op") == 0:
            seen.append(message.get("t"))
            if message.get("t") == event_name:
                return message["d"]
    raise AssertionError(f"Timed out waiting for gateway dispatch {event_name}; saw {seen[-20:]}")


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

    def hkdf32(secret, info):
        return HKDF(algorithm=hashes.SHA256(), length=32, salt=bytes(32), info=info).derive(secret)

    def seal_box(key, plaintext, aad):
        iv = os.urandom(12)
        return b64url(iv + AESGCM(key).encrypt(iv, plaintext, aad))

    def jwk_box(secret, user_id, label, jwk):
        # e2eeRecovery.ts: HKDF-SHA256(secret, 32 zero bytes, "fosscord-e2ee/v1/backup/<label>"),
        # AES-256-GCM with "<label>\n<user id>" as AAD.
        return seal_box(hkdf32(secret, f"fosscord-e2ee/v1/backup/{label}".encode()),
                        json.dumps(jwk, separators=(",", ":")).encode(), f"{label}\n{user_id}".encode())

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
        # A plaintext send after that point is stored as-is here (upstream refuses with 90002; the
        # native server accepts it so clients/builds without E2EE keys can still send).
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
        # Gateway delivery, on a real socket (not just HTTP state):
        # CHANNEL_E2EE_UPDATE when a channel is enabled, and MESSAGE_DELETE_BULK.
        # ------------------------------------------------------------------
        # Fresh pair: a friend accept already creates and enables a DM between friends
        # (RelationshipEndpoints calls EnsureDefaultPrivateEncryption), so only strangers
        # give the PUT path a channel that is still disabled.
        judy, judy_id, _ = register("Judy")
        mallory, mallory_id, _ = register("Mallory")
        dm_jm = call("POST", "/users/@me/channels", judy, {"recipients": [mallory_id]})["id"]
        channels["dm_jm"] = (judy, dm_jm)
        sql(datasource, f"IF (SELECT e2ee_enabled_at FROM dbo.channels WHERE id={dm_jm}) IS NOT NULL THROW 51000, 'fresh DM was already E2EE-enabled', 1;")
        mallory_ws = gateway_connect(origin, mallory)
        try:
            enabled = call("PUT", f"/channels/{dm_jm}/e2ee", judy, {"enabled": True})
            assert enabled["enabled"] is True and enabled["enabled_at"] is not None, enabled
            update = wait_for_dispatch(mallory_ws, "CHANNEL_E2EE_UPDATE")
            assert update["channel_id"] == dm_jm and update["enabled"] is True, update
            assert update["enabled_at"] == enabled["enabled_at"] and update["user_id"] == judy_id, update
            # A channel that is already encrypted cannot be disabled (90011), so no disable event exists.
            assert call("PUT", f"/channels/{dm_jm}/e2ee", judy, {"enabled": False}, expected=400)["code"] == 90011
        finally:
            mallory_ws.close()

        bulk_guild = call("POST", "/guilds", alice, {"name": "E2eeBulk-" + uuid4().hex[:8]}, expected=201)
        try:
            bulk_channel = call("POST", f"/guilds/{bulk_guild['id']}/channels", alice, {"name": "bulk", "type": 0}, expected=201)
            bulk_ids = [call("POST", f"/channels/{bulk_channel['id']}/messages", alice, {"content": f"bulk {n}"})["id"] for n in range(3)]
            alice_ws = gateway_connect(origin, alice)
            try:
                call("POST", f"/channels/{bulk_channel['id']}/messages/bulk-delete", alice, {"messages": bulk_ids}, expected=204)
                deleted = wait_for_dispatch(alice_ws, "MESSAGE_DELETE_BULK")
                assert deleted["channel_id"] == bulk_channel["id"], deleted
                assert {str(i) for i in deleted["ids"]} == set(bulk_ids), deleted
            finally:
                alice_ws.close()
        finally:
            call("DELETE", f"/guilds/{bulk_guild['id']}", alice, expected=204)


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

        def seal_slot(user_id, device_id, prekey_id=1, enc=None, wrapped=None):
            # Fixed enc/wrapped make the accepted envelope a deterministic HPKE-shape vector:
            # 32-byte X25519 encapsulation key and 48-byte AES-256-GCM ciphertext of a 32-byte key.
            return {"user_id": str(user_id), "device_id": device_id, "prekey_id": prekey_id,
                    "enc": enc or x25519_public(), "wrapped": wrapped or b64url(os.urandom(48))}

        deterministic_enc = b64url(bytes(range(32)))
        deterministic_wrapped = b64url(bytes(range(48)))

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

        # Malformed envelopes are never a 500. Two layers reject them, exactly as upstream:
        # the MessageCreateSchema request validation (E2eeEnvelope required/typed fields ->
        # 50035) and applyE2eeToMessage/isEnvelope (90003). Cases the schema lets through are
        # asserted at the handler boundary.
        def assert_malformed(label, mutate, codes):
            env = signed_envelope(frank_device, [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device)],
                                  nonce, frank_device_key, frank_grace, frank_id)
            mutate(env)
            result = call("POST", f"/channels/{frank_grace}/messages", frank,
                          {"nonce": nonce, "encrypted": env}, expected=400)
            assert result["code"] in codes, (label, result)

        # E2eeEnvelope / E2eeEnvelopeKey required properties: request-schema 50035. A
        # wrong-typed scalar may be coerced by the schema layer and then rejected by
        # isEnvelope, so those accept either 50035 or 90003 - but never a 500.
        assert_malformed("missing sender_device", lambda env: env.pop("sender_device"), (50035,))
        assert_malformed("missing keys", lambda env: env.pop("keys"), (50035,))
        assert_malformed("wrong-typed sig", lambda env: env.__setitem__("sig", 123), (50035, 90003))
        assert_malformed("missing enc", lambda env: env["keys"][0].pop("enc"), (50035,))
        assert_malformed("missing wrapped", lambda env: env["keys"][0].pop("wrapped"), (50035,))
        assert_malformed("wrong-typed prekey_id", lambda env: env["keys"][0].__setitem__("prekey_id", "not-a-number"), (50035,))
        assert_malformed("backup missing enc", lambda env: env.__setitem__("backup", [{"user_id": grace_id, "wrapped": b64url(os.urandom(48))}]), (50035,))

        # Shape-valid JSON that isEnvelope still rejects: 90003 from the handler.
        assert_malformed("empty keys", lambda env: env.__setitem__("keys", []), (90003,))
        assert_malformed("short sig", lambda env: env.__setitem__("sig", b64url(os.urandom(10))), (90003,))
        assert_malformed("short enc", lambda env: env["keys"][0].__setitem__("enc", b64url(os.urandom(31))), (90003,))
        assert_malformed("short wrapped", lambda env: env["keys"][0].__setitem__("wrapped", b64url(os.urandom(47))), (90003,))
        assert_malformed("duplicate device", lambda env: env["keys"].__setitem__(1, dict(env["keys"][0])), (90003,))
        assert_malformed("non-numeric mid", lambda env: env.__setitem__("mid", "not-a-snowflake"), (90003,))
        assert_malformed("empty mentions", lambda env: env.__setitem__("mentions", []), (90003,))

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
        assert plaintext["code"] == 90002 and plaintext["message"] == "E2EE_REQUIRED", plaintext

        # Envelope version and key sizes are checked before any device lookup; a bad v, enc or
        # wrapped is always 90003 (e2ee.ts isEnvelope).
        wrong_version = signed_envelope(frank_device, [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device)],
                                        nonce, frank_device_key, frank_grace, frank_id)
        wrong_version["v"] = 2
        wrong_version["sig"] = ed_sign(frank_device_key, signed_document(frank_grace, frank_id, nonce, wrong_version))
        assert call("POST", f"/channels/{frank_grace}/messages", frank,
                    {"nonce": nonce, "encrypted": wrong_version}, expected=400)["code"] == 90003
        long_enc = signed_envelope(frank_device, [seal_slot(frank_id, frank_device, enc=b64url(os.urandom(33))),
                                                  seal_slot(grace_id, grace_device)], nonce, frank_device_key, frank_grace, frank_id)
        assert call("POST", f"/channels/{frank_grace}/messages", frank,
                    {"nonce": nonce, "encrypted": long_enc}, expected=400)["code"] == 90003
        long_wrapped = signed_envelope(frank_device, [seal_slot(frank_id, frank_device, wrapped=b64url(os.urandom(49))),
                                                      seal_slot(grace_id, grace_device)], nonce, frank_device_key, frank_grace, frank_id)
        assert call("POST", f"/channels/{frank_grace}/messages", frank,
                    {"nonce": nonce, "encrypted": long_wrapped}, expected=400)["code"] == 90003

        slots = [seal_slot(frank_id, frank_device, enc=deterministic_enc, wrapped=deterministic_wrapped),
                 seal_slot(grace_id, grace_device, enc=deterministic_enc, wrapped=deterministic_wrapped)]
        backup = [{"user_id": grace_id, "enc": deterministic_enc, "wrapped": deterministic_wrapped}]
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
        # The deterministic HPKE-shaped wraps round-trip byte for byte.
        assert {k["wrapped"] for k in fetched["encrypted"]["keys"]} == {deterministic_wrapped}
        assert fetched["encrypted"]["backup"][0]["wrapped"] == deterministic_wrapped
        assert fetched["content"] == stored["content"]

        # E2EE-02 (shape-only, documented non-gap): flipping the last byte of a 48-byte wrapped
        # value (the AES-GCM tag byte) still stores. The server holds only recipient public
        # prekeys/backup keys, so it cannot HPKE-open keys[]/backup[]; upstream isEnvelope
        # (e2ee.ts:261-295) likewise checks only shape (32-byte enc, b64url wrapped) and never
        # opens the wrap. Tag rejection exists only where the private key is known:
        # HpkeBase.Open's static Node @hpke/core vector (HpkeBase.cs:42-53) rejects a flipped
        # tag bit and a truncated ciphertext at startup. Native is stricter than upstream
        # isEnvelope on length alone (48 bytes, asserted above for 24/47/49-byte wraps).
        tampered_bytes = bytearray(base64.urlsafe_b64decode(deterministic_wrapped + "=="))
        tampered_bytes[-1] ^= 0x01
        tampered_wrapped = b64url(bytes(tampered_bytes))
        assert tampered_wrapped != deterministic_wrapped and len(tampered_bytes) == 48
        tamper_nonce = "envelope" + uuid4().hex[:16]
        tamper_slots = [seal_slot(frank_id, frank_device, enc=deterministic_enc, wrapped=tampered_wrapped),
                        seal_slot(grace_id, grace_device, enc=deterministic_enc, wrapped=tampered_wrapped)]
        tamper_env = signed_envelope(frank_device, tamper_slots, tamper_nonce, frank_device_key, frank_grace, frank_id,
                                     backup=[{"user_id": grace_id, "enc": deterministic_enc, "wrapped": tampered_wrapped}])
        tamper_stored = call("POST", f"/channels/{frank_grace}/messages", frank, {"nonce": tamper_nonce, "content": "", "encrypted": tamper_env})
        assert {k["wrapped"] for k in tamper_stored["encrypted"]["keys"]} == {tampered_wrapped}, tamper_stored
        assert tamper_stored["encrypted"]["backup"][0]["wrapped"] == tampered_wrapped
        checks += 1

        dropped = call("PATCH", f"/channels/{frank_grace}/messages/{stored['id']}", frank, {"encrypted": signed_envelope(
            frank_device, [seal_slot(frank_id, frank_device)], nonce, frank_device_key, frank_grace, frank_id, mid=stored["id"])}, expected=409)
        assert dropped["code"] == 90001, dropped
        revised = signed_envelope(frank_device, [seal_slot(frank_id, frank_device), seal_slot(grace_id, grace_device)],
                                  nonce, frank_device_key, frank_grace, frank_id, mid=stored["id"])
        edited = call("PATCH", f"/channels/{frank_grace}/messages/{stored['id']}", frank, {"encrypted": revised})
        assert edited["encrypted"]["mid"] == stored["id"] and edited["encrypted"]["ct"] == revised["ct"]

        # Device prekey rotation: only a higher id signed by the device key is accepted.
        next_prekey = x25519_public()
        next_sig = ed_sign(frank_device_key, f"fosscord-e2ee/v1/prekey\n{frank_device}\n2\n{next_prekey}")
        rotated = call("PUT", f"/users/@me/e2ee/devices/{frank_device}/prekey", frank,
                       {"id": 2, "public_key": next_prekey, "signature": next_sig})
        assert rotated["prekey"] == {"id": 2, "public_key": next_prekey, "signature": next_sig}, rotated
        stale_update = call("PUT", f"/users/@me/e2ee/devices/{frank_device}/prekey", frank,
                            {"id": 1, "public_key": next_prekey,
                             "signature": ed_sign(frank_device_key, f"fosscord-e2ee/v1/prekey\n{frank_device}\n1\n{next_prekey}")}, expected=400)
        assert stale_update["code"] == 90009, stale_update
        bad_update_sig = call("PUT", f"/users/@me/e2ee/devices/{frank_device}/prekey", frank,
                              {"id": 3, "public_key": next_prekey, "signature": b64url(os.urandom(64))}, expected=400)
        assert bad_update_sig["code"] == 90009, bad_update_sig

        # ------------------------------------------------------------------
        # HPKE backup escrow/recovery (e2eeRecovery.ts, backup/escrow.ts):
        # deterministic identity/backup keys and backup secret, sealed boxes,
        # upload, status, password recovery, and wrong-tag/version/device rejects.
        # ------------------------------------------------------------------
        if os.environ.get("E2EE_RECOVERY_MASTER_KEY"):
            from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
            from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey

            def raw_public(key):
                return b64url(key.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw))

            henry, henry_id, henry_pw = register("Henry")
            identity_seed = bytes(range(32))
            identity_secret = Ed25519PrivateKey.from_private_bytes(identity_seed)
            identity_pub = raw_public(identity_secret)
            call("PUT", "/users/@me/e2ee/identity", henry, {"public_key": identity_pub})
            _, henry_device = register_signed_device(henry, henry_id, identity_secret)

            backup_secret = bytes(range(100, 132))
            backup_secret_b64 = b64url(backup_secret)
            backup_seed = bytes(range(32, 64))
            backup_secret_key = X25519PrivateKey.from_private_bytes(backup_seed)
            backup_pub = raw_public(backup_secret_key)
            identity_jwk = {"kty": "OKP", "crv": "Ed25519", "x": identity_pub, "d": b64url(identity_seed)}
            backup_jwk = {"kty": "OKP", "crv": "X25519", "x": backup_pub, "d": b64url(backup_seed)}
            wrapped_identity = jwk_box(backup_secret, henry_id, "identity", identity_jwk)
            wrapped_backup = jwk_box(backup_secret, henry_id, "backup-key", backup_jwk)
            backup_sig = ed_sign(identity_secret, f"fosscord-e2ee/v1/backup-key\n{henry_id}\n{backup_pub}")

            created = call("PUT", "/users/@me/e2ee/backup", henry, {
                "version": 0, "mode": "password",
                "kdf": {"name": "argon2id", "memory": 19456, "iterations": 2, "parallelism": 1},
                "salt": b64url(bytes(range(16))), "wrapped_secret": b64url(bytes(range(16, 48))),
                "identity_key": identity_pub, "wrapped_identity": wrapped_identity,
                "backup_public_key": backup_pub, "backup_key_signature": backup_sig,
                "wrapped_backup_key": wrapped_backup,
            })
            assert created["version"] == 1 and created["wrapped_identity"] == wrapped_identity, created
            trust_data = b64url(b"trusted device list")
            trust = call("PUT", "/users/@me/e2ee/backup/trust", henry, {"version": 0, "data": trust_data})
            assert trust == {"version": 1, "data": trust_data}, trust
            assert call("GET", "/users/@me/e2ee/backup", henry)["trust"] == trust
            assert call("PUT", "/users/@me/e2ee/backup/trust", henry,
                        {"version": 0, "data": trust_data}, expected=409)["code"] == 90012
            assert call("GET", "/users/@me/e2ee/backup/escrow", henry) == {"ready": False}

            proof = ed_sign(identity_secret,
                            f"fosscord-e2ee/v1/server-recovery\n{henry_id}\n{identity_pub}\n1\n{henry_device}\n"
                            f"{b64url(hashlib.sha256(backup_secret).digest())}")
            escrow = {"identity_key": identity_pub, "backup_version": 1, "device_id": henry_device,
                      "backup_secret": backup_secret_b64, "signature": proof}
            call("PUT", "/users/@me/e2ee/backup/escrow", henry, escrow, expected=204)
            status = call("GET", "/users/@me/e2ee/backup/escrow", henry)
            assert status == {"ready": True, "identity_key": identity_pub,
                              "backup_public_key": backup_pub, "backup_version": 1}, status
            recovered = call("POST", "/users/@me/e2ee/backup/escrow/recover", henry, {"password": henry_pw})
            assert recovered == {"backup_secret": backup_secret_b64}, recovered
            assert call("POST", "/users/@me/e2ee/backup/escrow/recover", henry,
                        {"password": "not henry's password"}, expected=400)["code"] == 50018

            conflict = call("PUT", "/users/@me/e2ee/backup/escrow", henry,
                            {**escrow, "backup_version": 2}, expected=409)
            assert conflict["code"] == 90012, conflict
            stranger_device = call("PUT", "/users/@me/e2ee/backup/escrow", henry,
                                   {**escrow, "device_id": "no-such-device"}, expected=403)
            assert stranger_device["code"] == 90006, stranger_device

            # Wrong AEAD tag: the stored identity box no longer opens, so status is not ready
            # and password recovery reports an invalid backup instead of returning a secret.
            tampered = wrapped_identity[:-1] + ("A" if wrapped_identity[-1] != "A" else "B")
            sql(datasource, f"UPDATE dbo.e2ee_backups SET wrapped_identity=N'{tampered}' WHERE user_id={henry_id}")
            assert call("GET", "/users/@me/e2ee/backup/escrow", henry) == {"ready": False}
            assert call("POST", "/users/@me/e2ee/backup/escrow/recover", henry,
                        {"password": henry_pw}, expected=400)["code"] == 90014
        else:
            print("SKIP: E2EE_RECOVERY_MASTER_KEY not set; escrow/recovery vectors not exercised")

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
    print(f"PASS: {checks} E2EE REST remainder HTTP checks, plus 5 gateway assertions "
          f"(CHANNEL_E2EE_UPDATE on first GET and on PUT, E2EE_LINK_REQUEST, "
          f"E2EE_LINK_RESPONSE+E2EE_DEVICES_UPDATE, MESSAGE_DELETE_BULK)")


def _bootstrap_and_run():
    """Standalone end-to-end runner: spins its own disposable LocalDB instance, runs
    migrations, starts an already-built host, runs the contract, tears everything down."""
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--origin")
    parser.add_argument("--disposable-host", action="store_true")
    parser.add_argument("--datasource", help=r"SQL Server LocalDB datasource, e.g. (localdb)\SpacebarCheckXXXXXXXXXXXX")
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
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-e2ee-") as directory:
        # Python's private DACL hides TemporaryDirectory from LocalDB's service account.
        subprocess.run(["icacls", directory, "/inheritance:e"], check=False, capture_output=True)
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
            recovery_master = "5a" * 32
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                       "Spacebar__Limits__Rate__Enabled": "false", "Spacebar__Sms__DevMode": "true",
                       "E2EE_RECOVERY_MASTER_KEY": recovery_master})
            os.environ.setdefault("E2EE_RECOVERY_MASTER_KEY", recovery_master)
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
                    try:
                        run_contract(origin, datasource)
                    except BaseException:
                        log.seek(0)
                        print(log.read().decode(errors="replace")[-8000:])
                        raise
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
