"""Web-push device family (sync-token/sync/web-push/unregister) and PushDispatcher delivery
behavior contract, run end-to-end against a new, disposable SQL Server LocalDB instance and a
freshly-started native host, the same way smoke.py/join_requests_contract.py drive their own
instance.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance named
SpacebarCheck<random> is created, migrated and torn down by this script alone. No sa password or
connection string is ever written to a source file; the one used here lives only in this
process's env. A throwaway VAPID keypair is generated per run with the `cryptography` package and
never printed; only pass/fail summaries are emitted.

The host is started TWICE against the same database: once with no VAPID configuration at all (to
exercise the required no-op path -- GET /web-push reports disabled, and registering a "webpush"
device is rejected), and once with a generated VAPID keypair configured (to exercise real
registration, delivery, and unregistration). A local loopback HTTP listener stands in for the
browser's push service and captures every POST PushDispatcher sends it, including headers, so the
VAPID JWT (ES256, draft-ietf-webpush RFC 8292) can be verified against the configured public key.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/web_push_contract.py
"""

import argparse
import base64
import json
import os
import socket
import subprocess
import tempfile
import threading
import time
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF
from cryptography.hazmat.primitives.asymmetric.utils import encode_dss_signature
from cryptography.hazmat.primitives.serialization import Encoding, PublicFormat

PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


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
        return response.status, (json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None)


def b64url_encode(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def b64url_decode(text: str) -> bytes:
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def generate_vapid_keypair():
    """Returns (public_point_bytes, public_b64url, private_b64url) for a fresh P-256 keypair."""
    private_key = ec.generate_private_key(ec.SECP256R1())
    public_point = private_key.public_key().public_bytes(Encoding.X962, PublicFormat.UncompressedPoint)
    private_value = private_key.private_numbers().private_value
    private_bytes = private_value.to_bytes(32, "big")
    return public_point, b64url_encode(public_point), b64url_encode(private_bytes)


def webpush_subscription(origin_with_path):
    """A real ECDH-usable subscription. The P-256 private key and auth secret stay in the test so
    the RFC 8188 aes128gcm body can be decrypted and asserted after delivery."""
    private_key = ec.generate_private_key(ec.SECP256R1())
    point = private_key.public_key().public_bytes(Encoding.X962, PublicFormat.UncompressedPoint)
    auth = os.urandom(16)
    keys = {"p256dh": b64url_encode(point), "auth": b64url_encode(auth)}
    return json.dumps({"endpoint": origin_with_path, "keys": keys}), private_key, auth


def verify_vapid_push(request_record, expected_public_point, expected_public_b64, client_private, auth_secret):
    """Confirms a captured PushDispatcher delivery carries a real, verifiable VAPID JWT (RFC 8292)
    and an RFC 8188 aes128gcm body that decrypts to the notification payload."""
    auth = request_record["headers"].get("Authorization")
    assert auth and auth.startswith("vapid "), auth
    fields = dict(part.strip().split("=", 1) for part in auth[len("vapid "):].split(","))
    assert fields["k"] == expected_public_b64, (fields["k"], expected_public_b64)
    header_b64, payload_b64, signature_b64 = fields["t"].split(".")
    header = json.loads(b64url_decode(header_b64))
    payload = json.loads(b64url_decode(payload_b64))
    assert header == {"typ": "JWT", "alg": "ES256"}, header
    assert payload["aud"].startswith("http://127.0.0.1:"), payload
    assert payload["exp"] > time.time(), payload
    signature = b64url_decode(signature_b64)
    assert len(signature) == 64, len(signature)
    r = int.from_bytes(signature[:32], "big")
    s = int.from_bytes(signature[32:], "big")
    der_signature = encode_dss_signature(r, s)
    public_key = ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), expected_public_point)
    public_key.verify(der_signature, f"{header_b64}.{payload_b64}".encode(), ec.ECDSA(hashes.SHA256()))
    assert request_record["headers"].get("TTL") == "86400"
    assert request_record["headers"].get("Urgency") == "high"
    assert request_record["headers"].get("Content-Encoding") == "aes128gcm"
    body = request_record["body"]
    assert body, "expected an encrypted push payload"
    salt, record_size, idlen = body[:16], int.from_bytes(body[16:20], "big"), body[20]
    assert record_size == 4096 and idlen == 65, (record_size, idlen)
    server_public = body[21:21 + idlen]
    assert server_public[0] == 4, server_public[:1]
    ciphertext = body[21 + idlen:]
    client_public = client_private.public_key().public_bytes(Encoding.X962, PublicFormat.UncompressedPoint)
    shared = client_private.exchange(ec.ECDH(), ec.EllipticCurvePublicKey.from_encoded_point(ec.SECP256R1(), server_public))
    ikm = HKDF(algorithm=hashes.SHA256(), length=32, salt=auth_secret,
               info=b"WebPush: info\x00" + client_public + server_public).derive(shared)
    cek = HKDF(algorithm=hashes.SHA256(), length=16, salt=salt, info=b"Content-Encoding: aes128gcm\x00").derive(ikm)
    nonce = HKDF(algorithm=hashes.SHA256(), length=12, salt=salt, info=b"Content-Encoding: nonce\x00").derive(ikm)
    plaintext = AESGCM(cek).decrypt(nonce, ciphertext, None)
    assert plaintext.endswith(b"\x02"), plaintext[-4:]
    payload = json.loads(plaintext[:-1])
    assert payload["channel_id"] and payload["message_id"] and payload["user_id"], payload


class _CatchAllHandler(BaseHTTPRequestHandler):
    received = []
    lock = threading.Lock()

    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(length) if length else b""
        with _CatchAllHandler.lock:
            _CatchAllHandler.received.append({"path": self.path, "headers": dict(self.headers.items()), "body": body})
        self.send_response(201)
        self.end_headers()

    def log_message(self, fmt, *args):
        pass


@contextmanager
def catch_all_listener():
    _CatchAllHandler.received = []
    listener = ThreadingHTTPServer(("127.0.0.1", 0), _CatchAllHandler)
    thread = threading.Thread(target=listener.serve_forever, daemon=True)
    thread.start()
    try:
        yield listener.server_address[1], _CatchAllHandler.received
    finally:
        listener.shutdown()
        thread.join(timeout=5)


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                    stdout=log, stderr=subprocess.STDOUT)
        try:
            # A generous deadline: this port's EF Core model cold-build (~16s, see Program.cs's own
            # comment) plus heavy concurrent build/test load from sibling subagents sharing this
            # machine has been observed to push first readiness past 45s (the deadline other
            # contract scripts here use on an otherwise-idle machine).
            deadline = time.monotonic() + 150
            ready = False
            while process.poll() is None and time.monotonic() < deadline:
                try:
                    with urlopen(origin + "/readyz", timeout=2) as response:
                        if response.status == 200 and response.read() == b"OK":
                            ready = True
                            break
                except (URLError, TimeoutError, OSError):
                    pass
                time.sleep(0.15)
            if not ready:
                log.seek(0)
                raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
            try:
                yield
            except Exception:
                log.seek(0)
                print("---- native host log (phase failed) ----\n" + log.read().decode(errors="replace"))
                raise
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def register(origin, label):
    name = "Push" + label + uuid4().hex[:8]
    result = http(origin, "POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                  "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})[1]
    token = result["token"]
    user_id = http(origin, "GET", "/auth/whoami", token)[1]["id"]
    return token, user_id


def phase_disabled(origin):
    """No VAPID configured: GET /web-push must report disabled with no public key, and attempting
    to register a "webpush" device must be rejected rather than silently accepted."""
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    token, user_id = register(origin, "Disabled")
    web_push = call("GET", "/users/@me/devices/web-push", token)
    assert web_push == {"enabled": False, "public_key": None}, web_push

    subscription, _, _ = webpush_subscription("http://127.0.0.1:1/unused")
    sync_token = call("GET", "/users/@me/devices/sync-token", token)["token"]
    error = call("PUT", "/users/@me/devices/sync", token,
                 {"provider": "webpush", "token": subscription, "push_sync_tokens": [sync_token]}, expected=400)
    assert error["code"] == 50035 and "token" in error.get("errors", {}), error

    print(f"PASS: {checks} web-push HTTP checks with VAPID unconfigured (capability probe + registration no-op)")
    return token, user_id


def phase_enabled(origin, public_point, public_b64, token, user_id, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    web_push = call("GET", "/users/@me/devices/web-push", token)
    assert web_push == {"enabled": True, "public_key": public_b64}, web_push

    other_token, other_id = register(origin, "Author")

    with catch_all_listener() as (port, received):
        endpoint = f"http://127.0.0.1:{port}/push/{uuid4().hex}"
        subscription, client_private, auth_secret = webpush_subscription(endpoint)

        # Register through the real device family: GET a sync-token for self, then PUT /sync with
        # that same token -- the production path for a client to attach a push subscription to its
        # own already-authenticated account, exercised instead of the (separately owned, currently
        # stubbed) POST /users/@me/devices route.
        sync_token = call("GET", "/users/@me/devices/sync-token", token)["token"]
        result = call("PUT", "/users/@me/devices/sync", token,
                      {"provider": "webpush", "token": subscription, "push_sync_tokens": [sync_token]})
        assert result == {"invalid_push_sync_tokens": []}, result

        # An invalid/garbage sync token is reported back, not silently dropped or treated as fatal.
        second_subscription, _, _ = webpush_subscription(f"http://127.0.0.1:{port}/unused2")
        result = call("PUT", "/users/@me/devices/sync", token,
                      {"provider": "webpush", "token": second_subscription, "push_sync_tokens": ["garbage.not-a-token.value"]})
        assert result == {"invalid_push_sync_tokens": ["garbage.not-a-token.value"]}, result
        # That second registration is not meant for this contract's delivery assertions below:
        # unregister it immediately so only the first subscription can receive the mention push.
        call("DELETE", "/users/@me/devices", token, {"provider": "webpush", "token": second_subscription}, expected=204)

        # Real mention delivery: a DM message from another user mentioning the subscriber populates
        # dbo.message_user_mentions, which PushDispatcher's own periodic sweep (every 10s) must pick
        # up and deliver to exactly the registered device.
        dm = call("POST", "/users/@me/channels", other_token, {"recipients": [user_id]})["id"]
        call("POST", f"/channels/{dm}/messages", other_token, {"content": f"hello <@{user_id}>"}, expected=200)

        deadline = time.monotonic() + 40
        while time.monotonic() < deadline and not received:
            time.sleep(0.5)
        assert received, "PushDispatcher did not deliver a web push for the mention within 40s"
        delivery = received[-1]
        payload = verify_vapid_push(delivery, public_point, public_b64, client_private, auth_secret)
        checks += 1
        print(f"PASS: VAPID-signed web push delivered for a real mention (ES256 JWT verified against the configured public key)")

        # notifications.ts pushRecipients: online/dnd users, mobile_push=false and users who
        # blocked the author are not pushed. Each mutation is undone before the next case.
        def sql(query):
            run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-I", "-Q", query)

        def mention_again():
            call("POST", f"/channels/{dm}/messages", other_token, {"content": f"again <@{user_id}>"}, expected=200)

        def expect_silence(label):
            received.clear()
            mention_again()
            time.sleep(13)
            assert not received, (label, received)

        sql(f"UPDATE dbo.sessions SET status=N'online', last_seen=SYSUTCDATETIME() WHERE user_id={user_id};")
        expect_silence("online recipient")
        sql(f"UPDATE dbo.sessions SET status=N'offline' WHERE user_id={user_id};")
        sql(f"UPDATE dbo.users SET private_channel_settings=CONCAT(N'{{',CHAR(34),N'mobile_push',CHAR(34),N':false}}') WHERE id={user_id};")
        expect_silence("mobile_push disabled")
        sql(f"UPDATE dbo.users SET private_channel_settings=NULL WHERE id={user_id};")
        # An "ignore" relationship: usersBlocking treats it like a block, but it does not stop
        # the author from sending the DM the way a real block does.
        sql(f"INSERT dbo.relationships (id, from_id, to_id, type, user_ignored) VALUES ({int(uuid4().hex[:15], 16)}, {user_id}, {other_id}, 0, 1);")
        expect_silence("author ignored")
        sql(f"DELETE dbo.relationships WHERE from_id={user_id} AND to_id={other_id} AND user_ignored=1;")
        checks += 1
        print("PASS: web push audience skips online recipients, mobile_push=false and users blocking the author")

        # Unregister, then mention again: no further push should arrive (bounded negative wait).
        received.clear()
        call("DELETE", "/users/@me/devices", token, {"provider": "webpush", "token": subscription}, expected=204)
        call("POST", f"/channels/{dm}/messages", other_token, {"content": f"hello again <@{user_id}>"}, expected=200)
        time.sleep(15)
        assert not received, f"Push arrived after DELETE /users/@me/devices unregistered the device: {received}"
        checks += 1
        print("PASS: DELETE /users/@me/devices unregisters the device (no further delivery observed)")

    print(f"PASS: {checks} web-push HTTP checks with VAPID configured (registration, sync dedupe, delivery, unregister)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-webpush-") as directory:
        # The SQL Server service account needs write access to the data/log files.
        grant = os.environ.get("USERDOMAIN", "") + chr(92) + os.environ.get("USERNAME", "") + ":(OI)(CI)F"
        subprocess.run(["icacls", directory, "/grant", grant], check=False, capture_output=True)
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            base_env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            base_env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                             "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true"})
            run("dotnet", str(dll), "--migrate", env=base_env, cwd=directory)

            # Phase 1: no VAPID configuration at all.
            with server(dll, base_env, directory, origin):
                token, user_id = phase_disabled(origin)

            # Phase 2: same database, a fresh process with a generated VAPID keypair configured.
            # Per-process config only -- never written to a source file, never logged.
            public_point, public_b64, private_b64 = generate_vapid_keypair()
            enabled_env = dict(base_env)
            enabled_env.update({
                "Spacebar__externalRequests__thirdParty": "true",
                "Spacebar__Security__WebPush__Enabled": "true",
                "Spacebar__Security__WebPush__VapidPublicKey": public_b64,
                "Spacebar__Security__WebPush__VapidPrivateKey": private_b64,
                "Spacebar__Security__WebPush__Subject": "mailto:push-contract@example.org",
            })
            # Phase 2: VAPID keys present but externalRequests.thirdParty off. Upstream gates both
            # the capability probe and delivery on thirdParty, so this must still be a no-op.
            gated_env = dict(enabled_env)
            gated_env["Spacebar__externalRequests__thirdParty"] = "false"
            with server(dll, gated_env, directory, origin):
                phase_disabled(origin)

            # Phase 3: thirdParty on, so the same keys become usable.
            with server(dll, enabled_env, directory, origin):
                phase_enabled(origin, public_point, public_b64, token, user_id, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
