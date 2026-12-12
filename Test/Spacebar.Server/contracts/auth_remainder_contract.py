"""Auth-hardening / username-availability / RemoteAuth parity contract, run end-to-end against a
new, disposable SQL Server LocalDB instance and a freshly-started native host, the same way
smoke.py/gateway_resume_contract.py/web_push_contract.py drive their own instance.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance named
SpacebarCheck<random> is created, migrated and torn down by this script alone. No sa password or
connection string is ever written to a source file; the one used here lives only in this process's
env. SMS "delivery" uses this port's explicit opt-in Spacebar__Sms__DevMode flag (the code comes
back in the HTTP response instead of being sent anywhere) rather than standing up a webhook
listener - simpler, and it is the one extra knob this slice's own code defines for exactly this.

Covers: POST /auth/password/validate (strength + common-password guard), GET
/unique-username/username-suggestions-unauthed + POST .../username-attempt-unauthed, POST
/users/@me/pomelo + pomelo-attempt, the self-hosted @cap.js-equivalent proof-of-work captcha (GET
/auth/captcha, GET /auth/cap/{asset} 404, POST /auth/cap/challenge + /redeem), GET
/auth/instance-invite, POST /auth/conditional/start + /auth/passwordless/start + /auth/conditional/
finish (ticket single-use, negative path), POST /auth/handoff + /auth/handoff/exchange (round trip
+ single-use), SMS MFA (/users/@me/mfa/sms/enable two-step, /auth/mfa/sms/send + /auth/mfa/sms
login completion, /users/@me/mfa/sms/disable), PATCH /users/@me/mfa/webauthn/credentials/{id}
(auth-gated 404 on an unknown key), POST /auth/appeal (restricted/appeal_submitted/already-sent),
and a REAL WebSocket connection to /remote-auth driving the full QR-pairing handoff: RSA keypair
init/nonce_proof, POST /users/@me/remote-auth -> WS pending_ticket (RSA-OAEP decrypted and checked
against the real account), POST .../finish -> WS pending_login -> POST .../login -> RSA-OAEP
encrypted session token that is verified to actually work, plus the cancel path on a second socket.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/auth_remainder_contract.py
"""

import argparse
import base64
import email
import hashlib
import json
import os
import re
import socket
import socketserver
import subprocess
import tempfile
import threading
import time
from email import policy as email_policy
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec, padding, rsa
import hmac
import struct
from websockets.sync.client import connect


def totp(secret, step=30):
    """Same six-digit step as AccountEndpoints.ValidTotp, so enable can be called without a clock fixture."""
    # Stay away from a step boundary: the code is generated here but checked after an HTTP round trip.
    remaining = step - (time.time() % step)
    if remaining < 5:
        time.sleep(remaining + 1)
    alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"
    cleaned = secret.rstrip("=").upper()
    buffer = 0
    bits = 0
    key = bytearray()
    for char in cleaned:
        buffer = (buffer << 5) | alphabet.index(char)
        bits += 5
        if bits >= 8:
            bits -= 8
            key.append((buffer >> bits) & 0xFF)
    counter = int(time.time()) // step
    digest = hmac.new(bytes(key), struct.pack(">Q", counter), hashlib.sha1).digest()
    offset = digest[-1] & 15
    number = struct.unpack(">I", digest[offset:offset + 4])[0] & 0x7FFFFFFF
    return f"{number % 1_000_000:06d}"

PROJECT = Path(__file__).resolve().parents[3] / "Server" / "Spacebar.Server"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def sql(datasource, query):
    # stdin avoids Windows argv quoting stripping the double quotes inside JSON literals.
    run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-I", input=query, text=True)


def sql_out(datasource, query):
    done = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-I", "-h", "-1", "-W"],
                          input="SET NOCOUNT ON; " + query, check=True, capture_output=True, text=True)
    return done.stdout.replace("\ufeff", "").strip()


def setting(datasource, key, value):
    sql(datasource, f"UPDATE dbo.config SET [value]=N'{value}' WHERE [key]=N'{key}'; IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(N'{key}',N'{value}');")


def http(origin, method, path, token=None, body=None, headers=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json", **(headers or {})}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        ctype = response.headers.get("Content-Type", "")
        return response.status, (json.loads(raw) if raw and "application/json" in ctype else None)


def b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def b64url_decode(text: str) -> bytes:
    return base64.urlsafe_b64decode(text + "=" * (-len(text) % 4))


def cbor(value) -> bytes:
    """Minimal CTAP2 CBOR encoder for the software authenticator's attestation and COSE key."""
    def head(major, n):
        if n < 24: return bytes([(major << 5) | n])
        if n < 256: return bytes([(major << 5) | 24, n])
        if n < 65536: return bytes([(major << 5) | 25]) + n.to_bytes(2, "big")
        return bytes([(major << 5) | 26]) + n.to_bytes(4, "big")
    if isinstance(value, bool): return b"\xf5" if value else b"\xf4"
    if isinstance(value, int): return head(0, value) if value >= 0 else head(1, -1 - value)
    if isinstance(value, bytes): return head(2, len(value)) + value
    if isinstance(value, str):
        raw = value.encode(); return head(3, len(raw)) + raw
    if isinstance(value, dict):
        out = head(5, len(value))
        for k, v in value.items(): out += cbor(k) + cbor(v)
        return out
    raise TypeError(type(value))


def software_attestation(challenge_b64: str, origin: str, key, credential_id: bytes) -> str:
    challenge = b64url_decode(challenge_b64)
    client = json.dumps({"type": "webauthn.create", "challenge": b64url(challenge), "origin": origin, "crossOrigin": False}, separators=(",", ":")).encode()
    rp = origin.split("//", 1)[1].split(":", 1)[0]
    numbers = key.public_key().public_numbers()
    cose = cbor({1: 2, 3: -7, -1: 1,
                 -2: numbers.x.to_bytes(32, "big"), -3: numbers.y.to_bytes(32, "big")})
    auth = hashlib.sha256(rp.encode()).digest() + bytes([0x45]) + (0).to_bytes(4, "big") + bytes(16) + len(credential_id).to_bytes(2, "big") + credential_id + cose
    attestation = cbor({"fmt": "none", "attStmt": {}, "authData": auth})
    return json.dumps({"id": b64url(credential_id), "rawId": b64url(credential_id), "type": "public-key",
                       "response": {"clientDataJSON": b64url(client), "attestationObject": b64url(attestation)},
                       "clientExtensionResults": {}})


def seed_webauthn_key(datasource, user_id, key, credential_id):
    pem = key.public_key().public_bytes(serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo).decode()
    key_id = base64.b64encode(credential_id).decode()
    sql(datasource, f"INSERT dbo.security_keys (id,user_id,key_id,public_key,counter,name) VALUES ({int(uuid4().hex[:15], 16)},{user_id},N'{key_id}',N'{pem}',0,N'Software ES256'); "
                    f"UPDATE dbo.users SET webauthn_enabled=1, mfa_enabled=1 WHERE id={user_id};")


def software_assertion(challenge_b64: str, origin: str, key, credential_id: bytes, counter: int = 1, valid: bool = True) -> str:
    """A software ES256 authenticator's assertion: the same bytes a hardware key signs, no browser."""
    challenge = b64url_decode(challenge_b64)  # SpacebarOptions hands the client ordinary base64
    client = json.dumps({"type": "webauthn.get", "challenge": b64url(challenge), "origin": origin, "crossOrigin": False}, separators=(",", ":")).encode()
    rp = origin.split("//", 1)[1].split(":", 1)[0]
    auth = hashlib.sha256(rp.encode()).digest() + bytes([0x05]) + counter.to_bytes(4, "big")  # UP|UV
    signed = auth + hashlib.sha256(client).digest()
    signature = key.sign(signed if valid else auth + hashlib.sha256(b"not the client data").digest(), ec.ECDSA(hashes.SHA256()))
    return json.dumps({"id": b64url(credential_id), "rawId": b64url(credential_id), "type": "public-key",
                       "response": {"clientDataJSON": b64url(client), "authenticatorData": b64url(auth), "signature": b64url(signature)},
                       "clientExtensionResults": {}})


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                    stdout=log, stderr=subprocess.STDOUT)
        try:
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


class SmtpStub(socketserver.StreamRequestHandler):
    """Minimal plaintext SMTP server: enough of the conversation SmtpClient speaks."""
    messages = []

    def handle(self):
        def reply(line):
            self.wfile.write(line.encode() + b"\r\n")
            self.wfile.flush()
        reply("220 stub ESMTP")
        collecting, lines = False, []
        while True:
            raw = self.rfile.readline()
            if not raw:
                break
            text = raw.decode(errors="replace").rstrip("\r\n")
            if collecting:
                if text == ".":
                    SmtpStub.messages.append("\n".join(lines))
                    lines, collecting = [], False
                    reply("250 queued")
                else:
                    lines.append(text[1:] if text.startswith("..") else text)
                continue
            command = text.upper()
            if command.startswith(("EHLO", "HELO")):
                self.wfile.write(b"250-stub\r\n250 HELP\r\n")
                self.wfile.flush()
            elif command.startswith("DATA"):
                collecting = True
                reply("354 end with .")
            elif command.startswith("QUIT"):
                reply("221 bye")
                break
            else:
                reply("250 ok")


@contextmanager
def smtp_stub():
    SmtpStub.messages = []
    listener = socketserver.ThreadingTCPServer(("127.0.0.1", 0), SmtpStub)
    listener.daemon_threads = True
    thread = threading.Thread(target=listener.serve_forever, daemon=True)
    thread.start()
    try:
        yield listener.server_address[1], SmtpStub.messages
    finally:
        listener.shutdown()
        listener.server_close()


def gateway_socket(origin, token):
    ws = connect(origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json", max_size=2 ** 22)
    hello = json.loads(ws.recv(timeout=20))
    assert hello["op"] == 10, hello
    ws.send(json.dumps({"op": 2, "d": {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}}}))
    deadline = time.monotonic() + 30
    while time.monotonic() < deadline:
        frame = json.loads(ws.recv(timeout=max(0.5, deadline - time.monotonic())))
        if frame.get("t") == "READY":
            return ws
    raise AssertionError("gateway did not send READY")


def wait_gateway(ws, name, timeout=15):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        frame = json.loads(ws.recv(timeout=max(0.5, deadline - time.monotonic())))
        if frame.get("t") == name:
            return frame["d"]
    raise AssertionError("gateway did not send " + name)


def register(origin, label):
    name = "Auth" + label + uuid4().hex[:8]
    status, result = http(origin, "POST", "/auth/register", body={
        "username": name, "email": name.lower() + "@example.org",
        "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
    })
    assert status == 200, (status, result)
    token = result["token"]
    status, who = http(origin, "GET", "/auth/whoami", token)
    assert status == 200, (status, who)
    return token, who["id"], name


def solve_pow(salt: str, difficulty: int) -> str:
    prefix = "0" * difficulty
    nonce = 0
    while True:
        guess = str(nonce)
        if hashlib.sha256((salt + guess).encode()).hexdigest().startswith(prefix):
            return guess
        nonce += 1


def run_phase(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, headers=None):
        nonlocal checks
        status, result = http(origin, method, path, token, body, headers)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def expect_error(method, path, token=None, body=None, expected=400, headers=None):
        status, result = http(origin, method, path, token, body, headers)
        assert status == expected, (method, path, status, result)
        return result

    # This contract registers more accounts than the 25/hour absolute default; the cap itself is
    # covered elsewhere, so raise it for this run.
    setting(datasource, "limits_absoluteRate_register_limit", "1000")

    # ---- password/validate -------------------------------------------------------------------
    weak = call("POST", "/auth/password/validate", body={"password": "short"})
    assert weak == {"valid": False, "password_strength": 0, "breached": False}, weak
    common = call("POST", "/auth/password/validate", body={"password": "password1"})
    assert common["breached"] is True and common["valid"] is False and common["password_strength"] == 0, common
    strong = call("POST", "/auth/password/validate", body={"password": "Tr0ub4dor&Zebra!Fox" + uuid4().hex[:6]})
    assert strong["valid"] is True and strong["password_strength"] >= 3, strong
    print("PASS: POST /auth/password/validate (too-short / common-password guard / strong password)")

    # ---- whoami + session list shapes ---------------------------------------------------------
    who_token, who_id, _ = register(origin, "Who")
    who = call("GET", "/auth/whoami", who_token)
    assert set(who) == {"id", "device_id", "flags", "rights", "logged_in_since"}, who
    assert who["id"] == who_id and isinstance(who["device_id"], str), who
    assert isinstance(who["flags"], int) and isinstance(who["rights"], int), who
    # whoami.ts: new Date(token.iat * 1000).toISOString() - millisecond precision, UTC Z.
    assert re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z", who["logged_in_since"]), who
    sessions = call("GET", "/auth/sessions", who_token)
    assert set(sessions) == {"user_sessions"} and len(sessions["user_sessions"]) == 1, sessions
    compact = sessions["user_sessions"][0]
    # Session.getDiscordDeviceInfo: {id_hash, approx_last_used_time, client_info}.
    assert set(compact) == {"id_hash", "approx_last_used_time", "client_info"}, compact
    assert re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z", compact["approx_last_used_time"]), compact
    # client_info members that are undefined upstream are dropped, never serialized as null.
    assert set(compact["client_info"]) <= {"os", "platform", "location"}, compact
    assert all(value is not None for value in compact["client_info"].values()), compact
    extended = call("GET", "/auth/sessions?extended=true", who_token)["user_sessions"][0]
    # Session.getExtendedDeviceInfo never exposes the hashed IP or the session nickname.
    assert {"id", "id_hash", "status", "activities", "client_status", "approx_last_used_time", "client_info"} <= set(extended), extended
    assert "last_seen_ip" not in extended and "session_nickname" not in extended, extended
    assert extended["id_hash"] == compact["id_hash"], (extended, compact)
    assert all(extended[name] is not None for name in ("last_seen", "last_seen_location", "last_seen_location_info") if name in extended), extended
    checks += 1
    print("PASS: /auth/whoami logged_in_since and both /auth/sessions shapes (no undefined-as-null members)")

    # ---- unique-username (unauthed) + pomelo (authed) -----------------------------------------
    token_a, id_a, name_a = register(origin, "A")
    token_b, id_b, _ = register(origin, "B")

    suggestion = call("GET", f"/unique-username/username-suggestions-unauthed?global_name={name_a}")["username"]
    assert 2 <= len(suggestion) <= 32 and suggestion.replace("_", "").replace(".", "").isalnum(), suggestion
    attempt = call("POST", "/unique-username/username-attempt-unauthed", body={"username": name_a})
    assert attempt == {"taken": True}, attempt  # name_a's own (non-bot) account already holds this username
    attempt_free = call("POST", "/unique-username/username-attempt-unauthed", body={"username": suggestion})
    assert attempt_free == {"taken": False}, attempt_free
    checks += 1
    print("PASS: GET suggestions-unauthed + POST attempt-unauthed reflect real dbo.users state")

    pomelo_name = "pomelo" + uuid4().hex[:10]
    assert call("GET", "/users/@me/pomelo-suggestions", token_a) == {"username": name_a.lower()}
    claimed = call("POST", "/users/@me/pomelo", token_a, {"username": pomelo_name})
    assert claimed["username"] == pomelo_name and claimed["discriminator"] == "0", claimed
    taken_by_b = call("POST", "/users/@me/pomelo-attempt", token_b, {"username": pomelo_name})
    assert taken_by_b == {"taken": True}, taken_by_b
    already_taken = expect_error("POST", "/users/@me/pomelo", token_b, {"username": pomelo_name})
    assert already_taken["errors"]["username"]["_errors"][0]["code"] == "USERNAME_ALREADY_TAKEN", already_taken
    checks += 1
    print("PASS: POST /users/@me/pomelo claims a discriminator-less username; pomelo-attempt/claim both see the collision")

    # login_allowUsername is a local mod switch (default on). Username login works; with the row
    # set to false only email/phone resolve, and the phone column is untouched.
    login_name = "AuthLogin" + uuid4().hex[:8]
    login_password = "Check!9" + uuid4().hex
    status, login_reg = http(origin, "POST", "/auth/register", body={
        "username": login_name, "email": login_name.lower() + "@example.org",
        "password": login_password, "date_of_birth": "1990-01-01", "consent": True,
    })
    assert status == 200, (status, login_reg)
    status, by_name = http(origin, "POST", "/auth/login", body={"login": login_name, "password": login_password})
    assert status == 200 and by_name["token"], (status, by_name)
    sql(datasource, "INSERT INTO dbo.config ([key],[value]) VALUES (N'login_allowUsername', N'false');")
    status, by_name_off = http(origin, "POST", "/auth/login", body={"login": login_name, "password": login_password})
    assert status == 400 and by_name_off["errors"]["login"], (status, by_name_off)
    status, by_email = http(origin, "POST", "/auth/login", body={"login": login_name.lower() + "@example.org", "password": login_password})
    assert status == 200 and by_email["token"], (status, by_email)
    assert sql_out(datasource, "SELECT COL_LENGTH('dbo.users','phone');").strip() != ''
    sql(datasource, "DELETE FROM dbo.config WHERE [key]=N'login_allowUsername';")
    checks += 1
    print("PASS: login_allowUsername gates username login while email stays usable")

    # ---- register identity-name moderation (IdentityModeration.ts) --------------------------
    for blocked, field in (("nigger1", "username"), ("f4gg0t", "username")):
        status, blocked_body = http(origin, "POST", "/auth/register", body={
            "username": blocked, "email": uuid4().hex[:10] + "@example.org",
            "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        assert status == 400 and blocked_body["errors"][field]["_errors"][0]["code"] == "NAME_NOT_ALLOWED", blocked_body
    print("PASS: POST /auth/register rejects blocked identity names with NAME_NOT_ALLOWED")

    # ---- pomelo registration: humans get discriminator 0 and usernames are unique -----------
    p_name = "AuthPomelo" + uuid4().hex[:8]
    p_pw = "Check!9" + uuid4().hex
    status, p_reg = http(origin, "POST", "/auth/register", body={
        "username": p_name, "email": p_name.lower() + "@example.org", "password": p_pw,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, p_reg
    p_id = int(call("GET", "/auth/whoami", p_reg["token"])["id"])
    assert sql_out(datasource, f"SELECT discriminator FROM dbo.users WHERE id={p_id};") == "0"
    status, p_dup = http(origin, "POST", "/auth/register", body={
        "username": p_name.upper(), "email": "other" + uuid4().hex[:8] + "@example.org", "password": p_pw,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 400 and p_dup["errors"]["username"]["_errors"][0]["code"] == "USERNAME_ALREADY_TAKEN", p_dup
    # Legacy tag accounts still sign in with username#discriminator after the pomelo model.
    sql(datasource, f"UPDATE dbo.users SET discriminator=N'1234' WHERE id={p_id};")
    status, p_legacy = http(origin, "POST", "/auth/login", body={"login": p_name + "#1234", "password": p_pw})
    assert status == 200 and p_legacy.get("token"), p_legacy
    checks += 1
    print("PASS: new accounts are pomelo (discriminator 0), duplicate usernames are rejected case-insensitively, and legacy tag login still works")

    # ---- WebAuthn login response shape (a real ES256 key row, no browser) --------------------
    w_name = "AuthWeb" + uuid4().hex[:8]
    w_pw = "Check!9" + uuid4().hex
    status, w_reg = http(origin, "POST", "/auth/register", body={
        "username": w_name, "email": w_name.lower() + "@example.org", "password": w_pw,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, w_reg
    w_token = w_reg["token"]
    w_id = int(call("GET", "/auth/whoami", w_token)["id"])
    w_key = ec.generate_private_key(ec.SECP256R1())
    w_pem = w_key.public_key().public_bytes(serialization.Encoding.PEM, serialization.PublicFormat.SubjectPublicKeyInfo).decode()
    w_cred = base64.b64encode(os.urandom(16)).decode()
    sql(datasource, f"INSERT dbo.security_keys (id,user_id,key_id,public_key,counter,name) VALUES ({int(uuid4().hex[:15], 16)},{w_id},N'{w_cred}',N'{w_pem}',0,N'Contract key'); "
                    f"UPDATE dbo.users SET webauthn_enabled=1 WHERE id={w_id};")
    status, w_login = http(origin, "POST", "/auth/login", body={"login": w_name.lower() + "@example.org", "password": w_pw})
    assert status == 200, w_login
    assert set(w_login) == {"user_id", "token", "mfa", "sms", "totp", "backup", "webauthn", "ticket", "login_instance_id"}, w_login
    assert w_login["user_id"] == str(w_id) and w_login["token"] is None and w_login["mfa"] is True and w_login["backup"] is True, w_login
    assert isinstance(w_login["ticket"], str) and w_login["ticket"] and isinstance(w_login["login_instance_id"], str) and w_login["login_instance_id"], w_login
    w_options = json.loads(w_login["webauthn"])["publicKey"]
    assert w_options["challenge"] and w_options["rpId"] == "localhost", w_options
    assert len(w_options["allowCredentials"]) == 1 and w_options["allowCredentials"][0]["type"] == "public-key" \
        and w_options["allowCredentials"][0]["id"] == w_cred, w_options
    checks += 1
    print("PASS: WebAuthn login challenge carries the mfa.ts response shape and a real allowCredentials entry")

    # ---- software ES256 authenticator: attestation then assertion (no browser, no hardware) ---
    s_name = "AuthSoftware" + uuid4().hex[:8]
    s_pw = "Check!9" + uuid4().hex
    status, s_reg = http(origin, "POST", "/auth/register", body={
        "username": s_name, "email": s_name.lower() + "@example.org", "password": s_pw,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, s_reg
    s_token = s_reg["token"]
    s_id = int(call("GET", "/auth/whoami", s_token)["id"])
    s_key = ec.generate_private_key(ec.SECP256R1())
    s_cred = os.urandom(16)
    s_origin = "http://localhost:" + origin.rsplit(":", 1)[1]
    gateway_create = gateway_socket(origin, s_token)
    status, s_start = http(origin, "POST", "/users/@me/mfa/webauthn/credentials", s_token, {"password": s_pw})
    assert status == 200 and s_start.get("ticket") and s_start.get("challenge"), s_start
    s_options = json.loads(s_start["challenge"])["publicKey"]
    status, s_created = http(origin, "POST", "/users/@me/mfa/webauthn/credentials", s_token, {
        "ticket": s_start["ticket"], "name": "Software key",
        "credential": software_attestation(s_options["challenge"], s_origin, s_key, s_cred)})
    assert status == 200 and s_created.get("name") == "Software key", s_created
    created_event = wait_gateway(gateway_create, "AUTHENTICATOR_CREATE")
    assert created_event == {"id": s_created["id"], "type": 1, "name": "Software key", "last_used": None, "cred_id": b64url(s_cred)}, created_event
    gateway_create.close()
    status, s_login = http(origin, "POST", "/auth/login", body={"login": s_name.lower() + "@example.org", "password": s_pw})
    assert status == 200 and s_login.get("mfa") is True and s_login.get("token") is None, s_login
    s_assert_options = json.loads(s_login["webauthn"])["publicKey"]
    status, s_done = http(origin, "POST", "/auth/mfa/webauthn", body={"ticket": s_login["ticket"],
        "code": software_assertion(s_assert_options["challenge"], s_origin, s_key, s_cred, counter=1)})
    assert status == 200 and s_done.get("token"), s_done
    assert call("GET", "/auth/whoami", s_done["token"])["id"] == str(s_id)
    gateway_delete = gateway_socket(origin, s_done["token"])
    call("DELETE", f"/users/@me/mfa/webauthn/credentials/{s_created['id']}", s_done["token"], expected=204)
    deleted_event = wait_gateway(gateway_delete, "AUTHENTICATOR_DELETE")
    assert deleted_event == {"id": s_created["id"], "type": 1, "name": "Software key", "last_used": None, "cred_id": b64url(s_cred)}, deleted_event
    gateway_delete.close()
    checks += 1
    print("PASS: software ES256 authenticator registration (none attestation) and login assertion both verify end-to-end, "
          "and AUTHENTICATOR_CREATE/DELETE reach the user gateway")

    # ---- logout deletes the caller's push device from the body -------------------------------
    pd_token, pd_id, _ = register(origin, "Push")
    _, other_id, _ = register(origin, "PushOther")
    endpoint = "https://push.example/" + uuid4().hex
    sql(datasource, f"INSERT dbo.push_devices (id,user_id,session_id,provider,token) VALUES ({int(uuid4().hex[:15], 16)},{pd_id},NULL,N'web_push',N'{endpoint}'); "
                    f"INSERT dbo.push_devices (id,user_id,session_id,provider,token) VALUES ({int(uuid4().hex[:15], 16)},{other_id},NULL,N'web_push',N'{endpoint}');")
    call("POST", "/auth/logout", pd_token, {"provider": "web_push", "token": json.dumps({"endpoint": endpoint})}, expected=204)
    assert sql_out(datasource, f"SELECT COUNT(*) FROM dbo.push_devices WHERE user_id={pd_id};") == "0"
    assert sql_out(datasource, f"SELECT COUNT(*) FROM dbo.push_devices WHERE user_id={other_id};") == "1"
    checks += 1
    print("PASS: POST /auth/logout deletes the caller's push device (endpoint extracted from the subscription) and nobody else's")

    # ---- /auth/verify response shape ----------------------------------------------------------
    setting(datasource, "register_requireCaptcha", "false")
    try:
        v_name = "AuthVerify" + uuid4().hex[:8]
        v_pw = "Check!9" + uuid4().hex
        status, v_reg = http(origin, "POST", "/auth/register", body={
            "username": v_name, "email": v_name.lower() + "@example.org", "password": v_pw,
            "date_of_birth": "1990-01-01", "consent": True})
        assert status == 200, v_reg
        v_id = int(call("GET", "/auth/whoami", v_reg["token"])["id"])
        sql(datasource, f"UPDATE dbo.users SET verified=0 WHERE id={v_id};")
        v_link = f"{v_id}." + uuid4().hex + uuid4().hex
        v_expires = int(time.time()) + 3600
        sql(datasource, f"""UPDATE dbo.users SET data=JSON_MODIFY(data,'$.verify_mail',JSON_QUERY((
            SELECT N'{hashlib.sha256(v_link.encode()).hexdigest()}' AS hash, N'{v_name.lower()}@example.org' AS email, {v_expires} AS expires
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER))) WHERE id={v_id};""")
        status, first_use = http(origin, "POST", "/auth/verify", body={"token": v_link})
        assert status == 200 and first_use["user_id"] == str(v_id) and first_use.get("token"), first_use
        assert call("GET", "/auth/whoami", first_use["token"])["id"] == str(v_id)
        v_link2 = f"{v_id}." + uuid4().hex + uuid4().hex
        sql(datasource, f"""UPDATE dbo.users SET data=JSON_MODIFY(data,'$.verify_mail',JSON_QUERY((
            SELECT N'{hashlib.sha256(v_link2.encode()).hexdigest()}' AS hash, N'{v_name.lower()}@example.org' AS email, {v_expires} AS expires
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER))) WHERE id={v_id};""")
        status, already = http(origin, "POST", "/auth/verify", body={"token": v_link2})
        assert status == 200 and already == {"user_id": str(v_id)}, already
        checks += 1
        print("PASS: POST /auth/verify issues a session only on first verification and only {user_id} afterwards")
    finally:
        setting(datasource, "register_requireCaptcha", "false")

    # ---- SMTP template delivery: the password-reset mail renders and its token works --------
    with smtp_stub() as (smtp_port, messages):
        setting(datasource, "email_provider", json.dumps("smtp"))
        setting(datasource, "email_smtp_host", json.dumps("127.0.0.1"))
        setting(datasource, "email_smtp_port", json.dumps(smtp_port))
        setting(datasource, "email_smtp_secure", json.dumps(False))
        setting(datasource, "email_smtp_starttls", json.dumps(False))
        setting(datasource, "email_senderAddress", json.dumps("noreply@example.org"))
        setting(datasource, "general_instanceName", json.dumps("localhost"))
        m_name = "AuthMail" + uuid4().hex[:8]
        m_pw = "Check!9" + uuid4().hex
        status, m_reg = http(origin, "POST", "/auth/register", body={
            "username": m_name, "email": m_name.lower() + "@example.org", "password": m_pw,
            "date_of_birth": "1990-01-01", "consent": True})
        assert status == 200, m_reg
        status, m_forgot = http(origin, "POST", "/auth/forgot", body={"login": m_name.lower() + "@example.org"})
        assert status == 200 and m_forgot == {"method": "password_reset"}, m_forgot
        deadline = time.monotonic() + 15
        while not messages and time.monotonic() < deadline:
            time.sleep(0.1)
        assert messages, "SMTP template was not delivered"
        message = email.message_from_string(messages[0], policy=email_policy.default)
        assert "Password Reset Request" in str(message["Subject"]), message["Subject"]
        text = message.get_body(preferencelist=("plain",)).get_content()
        assert m_name in text and "Reset Password:" in text, text
        mailed_token = re.search(r"#token=([0-9]+\.[0-9a-f]{64})", text).group(1)
        m_new = "Reset!9" + uuid4().hex
        status, m_reset = http(origin, "POST", "/auth/reset", body={"token": mailed_token, "password": m_new})
        assert status == 200 and m_reset.get("token"), m_reset
        status, m_login = http(origin, "POST", "/auth/login", body={"login": m_name.lower() + "@example.org", "password": m_new})
        assert status == 200 and m_login.get("token"), m_login

        # PATCH /users/@me email change -> RequiredAction.ts USER_REQUIRED_ACTION_UPDATE, on the
        # user's own gateway socket (users/@me/index.ts:329).
        ra_name = "AuthReq" + uuid4().hex[:8]
        ra_pw = "Check!9" + uuid4().hex
        status, ra_reg = http(origin, "POST", "/auth/register", body={
            "username": ra_name, "email": ra_name.lower() + "@example.org", "password": ra_pw,
            "date_of_birth": "1990-01-01", "consent": True})
        assert status == 200, ra_reg
        ra_id = int(call("GET", "/auth/whoami", ra_reg["token"])["id"])
        sql(datasource, f"UPDATE dbo.users SET verified=0 WHERE id={ra_id};")
        setting(datasource, "login_requireVerification", "true")
        ws_ra = gateway_socket(origin, ra_reg["token"])
        try:
            status, ra_patch = http(origin, "PATCH", "/users/@me", ra_reg["token"],
                                    {"email": "changed" + uuid4().hex[:8] + "@example.org", "password": ra_pw})
            assert status == 200, ra_patch
            assert ra_patch["verified"] is False, ra_patch
            required = wait_gateway(ws_ra, "USER_REQUIRED_ACTION_UPDATE")
            assert required == {"required_action": "REQUIRE_VERIFIED_EMAIL"}, required
            checks += 1
            print("PASS: PATCH /users/@me email change emits USER_REQUIRED_ACTION_UPDATE REQUIRE_VERIFIED_EMAIL")
        finally:
            ws_ra.close()
            setting(datasource, "login_requireVerification", "false")
    checks += 1
    print("PASS: SMTP template delivery renders the password-reset mail and its token completes the reset")

    # ---- login lockout: per-address cap, account-wide unknown-address branch, expiry ----------
    setting(datasource, "automod_login_maxFailedAttemptsPerAccount", "3")
    setting(datasource, "automod_login_lockoutMinutes", "1")
    try:
        l_name = "AuthLock" + uuid4().hex[:8]
        l_pw = "Check!9" + uuid4().hex
        status, l_reg = http(origin, "POST", "/auth/register", body={
            "username": l_name, "email": l_name.lower() + "@example.org", "password": l_pw,
            "date_of_birth": "1990-01-01", "consent": True})
        assert status == 200, l_reg
        l_id = int(call("GET", "/auth/whoami", l_reg["token"])["id"])
        for _ in range(3):
            status, _failed = http(origin, "POST", "/auth/login", body={"login": l_name.lower() + "@example.org", "password": "wrong-password"})
            assert status == 400, _failed
        status, locked = http(origin, "POST", "/auth/login", body={"login": l_name.lower() + "@example.org", "password": l_pw})
        assert status == 400 and locked["errors"]["login"]["_errors"][0]["code"] == "ACCOUNT_LOGIN_LOCKED", locked
        # The window is real time; only its expiry is moved into the past so no test sleeps a minute.
        sql(datasource, f"UPDATE dbo.rate_windows SET expires_at=DATEADD(second,-1,SYSUTCDATETIME()) WHERE [key] LIKE N'automod-login:{l_id}%';")
        status, unlocked = http(origin, "POST", "/auth/login", body={"login": l_name.lower() + "@example.org", "password": l_pw})
        assert status == 200 and unlocked.get("token"), unlocked
        # Account-wide cap (limit x10) only locks an address that is not already known to the account.
        sql(datasource, f"DELETE FROM dbo.rate_windows WHERE [key] LIKE N'automod-login:{l_id}%'; DELETE FROM dbo.sessions WHERE user_id={l_id};")
        registered_ip = sql_out(datasource, f"SELECT registration_ip FROM dbo.users WHERE id={l_id};")
        sql(datasource, f"INSERT dbo.rate_windows ([key],executor_id,hits,blocked,expires_at) VALUES (N'automod-login:{l_id}',N'{l_id}',30,1,DATEADD(minute,10,SYSUTCDATETIME()));")
        sql(datasource, f"UPDATE dbo.users SET registration_ip=N'deadbeef' WHERE id={l_id};")
        status, unknown = http(origin, "POST", "/auth/login", body={"login": l_name.lower() + "@example.org", "password": l_pw})
        assert status == 400 and unknown["errors"]["login"]["_errors"][0]["code"] == "ACCOUNT_LOGIN_LOCKED", unknown
        sql(datasource, f"UPDATE dbo.users SET registration_ip=N'{registered_ip}' WHERE id={l_id};")
        status, known = http(origin, "POST", "/auth/login", body={"login": l_name.lower() + "@example.org", "password": l_pw})
        assert status == 200 and known.get("token"), known
        checks += 1
        print("PASS: login lockout trips on the per-address cap, expires with its window, and the account-wide cap only locks unknown addresses")
    finally:
        sql(datasource, "DELETE FROM dbo.rate_windows WHERE [key] LIKE N'automod-login:%';")
        setting(datasource, "automod_login_maxFailedAttemptsPerAccount", "10")
        setting(datasource, "automod_login_lockoutMinutes", "15")

    # ---- self-hosted @cap.js-equivalent PoW captcha -------------------------------------------
    captcha_config = call("GET", "/auth/captcha")
    assert set(["service", "sitekey", "endpoint", "register", "login", "password_reset"]) <= captcha_config.keys(), captcha_config
    expect_error("GET", "/auth/cap/not-a-real-asset", expected=404)
    with urlopen(origin + "/api/v9/auth/cap/widget.js", timeout=20) as asset:
        assert asset.read() == b"/* contract asset */" and asset.headers["Cache-Control"] == "public, max-age=3600"
    assert expect_error("POST", "/auth/cap/unknown/challenge", expected=404)["reason"] == "unknown_context"
    issued = call("POST", "/auth/cap/challenge")
    assert issued["challenge"]["d"] >= 1 and len(issued["challenge"]["s"]) == 32 and issued["token"], issued
    solution = solve_pow(issued["challenge"]["s"], issued["challenge"]["d"])
    redeemed = call("POST", "/auth/cap/redeem", body={"token": issued["token"], "solutions": [solution]})
    assert redeemed["success"] is True and redeemed["token"], redeemed
    replay = expect_error("POST", "/auth/cap/redeem", body={"token": issued["token"], "solutions": [solution]})
    assert replay == {"success": False}, replay
    checks += 1
    print("PASS: self-hosted PoW captcha: unknown asset 404s, a real solved challenge redeems once and only once")

    # ---- instance-invite --------------------------------------------------------------------
    no_code = call("GET", "/auth/instance-invite")
    assert no_code["valid"] is False and no_code["code"] is None, no_code
    bogus_code = call("GET", "/auth/instance-invite?code=Unknown123")
    assert bogus_code["valid"] is False and bogus_code["code"] == "Unknown123", bogus_code
    assert call("GET", "/auth/instance-invite?code=bad-shape")["code"] is None
    checks += 1
    print("PASS: GET /auth/instance-invite (no code / unknown code both resolve to valid:false, real policy flag surfaced)")

    # ---- conditional/passwordless start+finish (ticket is real, assertion is a negative path) --
    for path in ("/auth/conditional/start", "/auth/passwordless/start"):
        started = call("POST", path)
        options = json.loads(started["challenge"])
        assert started["ticket"] and options["publicKey"]["challenge"] and options["publicKey"]["userVerification"] == "required", started
        assert options.get("mediation") == ("conditional" if path == "/auth/conditional/start" else None), options
        ticket = started["ticket"]
        invalid = expect_error("POST", "/auth/conditional/finish", body={"ticket": ticket, "credential": "{}"})
        assert invalid["code"] == 60008, invalid
        replayed = expect_error("POST", "/auth/conditional/finish", body={"ticket": ticket, "credential": "{}"})
        assert replayed["code"] == 60008, replayed  # a failed/garbage assertion still spends the ticket
    checks += 1
    print("PASS: conditional/passwordless start issue a real single-use ticket; finish rejects (and spends) a bad assertion")

    # ---- desktop handoff round trip ------------------------------------------------------------
    handoff_key = "k" + uuid4().hex
    handoff_token = call("POST", "/auth/handoff", token_a, {"key": handoff_key})["handoff_token"]
    wrong_key = expect_error("POST", "/auth/handoff/exchange", body={"key": "k" + uuid4().hex, "handoff_token": handoff_token})
    assert wrong_key["code"] == 50035, wrong_key
    exchanged = call("POST", "/auth/handoff/exchange", body={"key": handoff_key, "handoff_token": handoff_token})
    handoff_session = exchanged["token"]
    who = call("GET", "/auth/whoami", handoff_session)
    assert who["id"] == id_a, who
    replay_exchange = expect_error("POST", "/auth/handoff/exchange", body={"key": handoff_key, "handoff_token": handoff_token})
    assert replay_exchange["code"] == 50035, replay_exchange
    checks += 1
    print("PASS: desktop handoff issues a working session token exactly once (wrong key rejected, replay rejected)")

    # ---- SMS MFA: enable (two-step), login-time send+verify, disable --------------------------
    phone = "+1555" + "".join(str((int(c, 16) + i) % 10) for i, c in enumerate(uuid4().hex[:7]))
    name_c = "AuthSmsC" + uuid4().hex[:8]
    pw_c = "Check!9" + uuid4().hex
    status, reg = http(origin, "POST", "/auth/register", body={
        "username": name_c, "email": name_c.lower() + "@example.org", "password": pw_c,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, reg
    token_c = reg["token"]
    who_c = call("GET", "/auth/whoami", token_c)
    id_c = who_c["id"]

    send_step = call("POST", "/users/@me/mfa/sms/enable", token_c, {"phone": phone, "password": pw_c})
    assert send_step["sent"] is True and send_step["dev_code"] and len(send_step["dev_code"]) == 6, send_step
    enable_result = call("POST", "/users/@me/mfa/sms/enable", token_c, {"phone": phone, "password": pw_c, "code": send_step["dev_code"]})
    new_token_c = enable_result["token"]
    assert new_token_c, enable_result
    # The enable sets the MFA_SMS user flag (bit 16). authenticator_types still lists SMS (3)
    # only when TOTP is also enabled (SecurityKey.authenticatorTypes requires totp_secret).
    sms_self = call("GET", "/users/@me", new_token_c)
    assert (int(sms_self["flags"]) & 16) == 16 and 3 not in sms_self["authenticator_types"], sms_self
    checks += 1
    print("PASS: /users/@me/mfa/sms/enable two-step (dev-mode code echoed, then verified) flips mfa_enabled on")

    status, login_result = http(origin, "POST", "/auth/login", body={"login": name_c.lower() + "@example.org", "password": pw_c})
    assert status == 200 and login_result.get("mfa") is True and login_result.get("ticket"), (status, login_result)
    mfa_ticket = login_result["ticket"]
    send_login = call("POST", "/auth/mfa/sms/send", body={"ticket": mfa_ticket})
    assert send_login["dev_code"] and len(send_login["dev_code"]) == 6, send_login
    completed = call("POST", "/auth/mfa/sms", body={"ticket": mfa_ticket, "code": send_login["dev_code"]})
    assert completed["token"], completed
    who_after_mfa = call("GET", "/auth/whoami", completed["token"])
    assert who_after_mfa["id"] == id_c, who_after_mfa
    replay_mfa = expect_error("POST", "/auth/mfa/sms", body={"ticket": mfa_ticket, "code": send_login["dev_code"]})
    assert replay_mfa["code"] == 60008, replay_mfa
    checks += 1
    print("PASS: SMS MFA login round trip (login -> ticket -> send code -> verify code -> real session; replay rejected)")

    # ---- POST /auth/mfa/backup consumes one backup code (upstream authenticator type "backup") --
    name_b = "AuthBak" + uuid4().hex[:8]
    pw_b = "Check!9" + uuid4().hex
    status, reg_b = http(origin, "POST", "/auth/register", body={
        "username": name_b, "email": name_b.lower() + "@example.org", "password": pw_b,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, reg_b
    token_b = reg_b["token"]
    id_b = call("GET", "/auth/whoami", token_b)["id"]
    secret = "JBSWY3DPEHPK3PXP"
    enabled = call("POST", "/users/@me/mfa/totp/enable", token_b, {"password": pw_b, "secret": secret, "code": totp(secret)})
    codes = [row["code"] for row in enabled["backup_codes"]]
    assert len(codes) == 10 and all(len(code) == 8 for code in codes), enabled
    status, challenged = http(origin, "POST", "/auth/login", body={"login": name_b.lower() + "@example.org", "password": pw_b})
    assert status == 200 and challenged.get("ticket") and challenged.get("mfa") is True, challenged
    backup_ticket = challenged["ticket"]
    wrong = expect_error("POST", "/auth/mfa/backup", body={"ticket": backup_ticket, "code": "password"})
    assert wrong["code"] == 60008, wrong
    status, fresh = http(origin, "POST", "/auth/login", body={"login": name_b.lower() + "@example.org", "password": pw_b})
    assert status == 200 and fresh.get("ticket"), fresh
    backup_ticket = fresh["ticket"]
    completed_backup = call("POST", "/auth/mfa/backup", body={"ticket": backup_ticket, "code": codes[0]})
    assert completed_backup["user_id"] == id_b and completed_backup["token"]
    assert set(completed_backup["user_settings"]) == {"locale", "theme"}, completed_backup
    who_backup = call("GET", "/auth/whoami", completed_backup["token"])
    assert who_backup["id"] == id_b, who_backup
    replay_backup = expect_error("POST", "/auth/mfa/backup", body={"ticket": backup_ticket, "code": codes[1]})
    assert replay_backup["code"] == 60008, replay_backup
    status, once_more = http(origin, "POST", "/auth/login", body={"login": name_b.lower() + "@example.org", "password": pw_b})
    spent = expect_error("POST", "/auth/mfa/backup", body={"ticket": once_more["ticket"], "code": codes[0]})
    assert spent["code"] == 60008, spent
    checks += 1
    print("PASS: POST /auth/mfa/backup consumes one backup code and rejects a replay, a spent code, and a password")

    # ---- generic POST /auth/mfa/:authenticator_type catch-all --------------------------------
    # The concrete types keep their own routes; any other type (including "password") must
    # validate the ticket first, then always fail with MFA_INVALID_CODE.
    status, generic_challenge = http(origin, "POST", "/auth/login", body={"login": name_b.lower() + "@example.org", "password": pw_b})
    assert status == 200 and generic_challenge.get("ticket"), generic_challenge
    generic_ticket = generic_challenge["ticket"]
    bad_ticket = expect_error("POST", "/auth/mfa/not-a-method", body={"ticket": "garbage", "code": "123456"})
    assert bad_ticket["code"] == 60006, bad_ticket
    unknown_type = expect_error("POST", "/auth/mfa/not-a-method", body={"ticket": generic_ticket, "code": "123456"})
    assert unknown_type["code"] == 60008, unknown_type
    password_type = expect_error("POST", "/auth/mfa/password", body={"ticket": generic_ticket, "code": "x"})
    assert password_type["code"] == 60008, password_type
    checks += 1
    print("PASS: POST /auth/mfa/{type} catch-all (bad ticket 60006; unknown and password types 60008)")

    # ---- login ordering: suspension before deleted, undelete only restores after MFA ---------
    u_name = "AuthUnd" + uuid4().hex[:8]
    u_pw = "Check!9" + uuid4().hex
    status, u_reg = http(origin, "POST", "/auth/register", body={
        "username": u_name, "email": u_name.lower() + "@example.org", "password": u_pw,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, u_reg
    u_id = int(call("GET", "/auth/whoami", u_reg["token"])["id"])
    u_secret = "JBSWY3DPEHPK3PXP"
    call("POST", "/users/@me/mfa/totp/enable", u_reg["token"], {"password": u_pw, "secret": u_secret, "code": totp(u_secret)})
    sql(datasource, f"""
        UPDATE dbo.users SET deleted=1 WHERE id={u_id};
        MERGE dbo.automod_user_state AS t USING (SELECT {u_id} AS user_id) AS s ON t.user_id=s.user_id
          WHEN MATCHED THEN UPDATE SET suspended_until=DATEADD(day,1,SYSUTCDATETIME())
          WHEN NOT MATCHED THEN INSERT(user_id,suspended_until) VALUES({u_id},DATEADD(day,1,SYSUTCDATETIME()));
        """)
    status, suspended = http(origin, "POST", "/auth/login", body={"login": u_name.lower() + "@example.org", "password": u_pw})
    assert status == 400 and suspended["errors"]["login"]["_errors"][0]["code"] == "ACCOUNT_SUSPENDED", suspended
    sql(datasource, f"UPDATE dbo.automod_user_state SET suspended_until=NULL WHERE user_id={u_id};")
    status, scheduled = http(origin, "POST", "/auth/login", body={"login": u_name.lower() + "@example.org", "password": u_pw})
    assert status == 400 and scheduled["code"] == 20011, scheduled
    status, undelete = http(origin, "POST", "/auth/login", body={"login": u_name.lower() + "@example.org", "password": u_pw, "undelete": True})
    assert status == 200 and undelete.get("mfa") is True and undelete.get("ticket"), undelete
    # The account stays deleted until the factor verifies (mfa/#authenticator_type.ts).
    assert sql_out(datasource, f"SELECT deleted FROM dbo.users WHERE id={u_id};") == "1"
    good_code = totp(u_secret)
    wrong_code = "000000" if good_code != "000000" else "000001"
    wrong = expect_error("POST", "/auth/mfa/totp", body={"ticket": undelete["ticket"], "code": wrong_code})
    assert wrong["code"] == 60008, wrong
    assert sql_out(datasource, f"SELECT deleted FROM dbo.users WHERE id={u_id};") == "1"
    status, undelete2 = http(origin, "POST", "/auth/login", body={"login": u_name.lower() + "@example.org", "password": u_pw, "undelete": True})
    assert status == 200 and undelete2.get("ticket"), undelete2
    # The enable above already spent this 30-second step (last_totp_step replay guard).
    sql(datasource, f"UPDATE dbo.users SET data=JSON_MODIFY(data,'$.last_totp_step',NULL) WHERE id={u_id};")
    completed_undelete = call("POST", "/auth/mfa/totp", body={"ticket": undelete2["ticket"], "code": totp(u_secret)})
    assert completed_undelete["token"], completed_undelete
    assert sql_out(datasource, f"SELECT deleted FROM dbo.users WHERE id={u_id};") == "0"
    checks += 1
    print("PASS: login orders suspension before deletion, and undelete+MFA restores only after the factor verifies")

    # ---- password reset requires the account's MFA step, without burning the link ------------
    reset_token = id_b + "." + (uuid4().hex + uuid4().hex)
    reset_hash = hashlib.sha256(reset_token.encode()).hexdigest()
    reset_expires = int(time.time()) + 1800
    sql(datasource, f"""
        UPDATE dbo.users SET data=JSON_MODIFY(data,'$.reset_mail',JSON_QUERY((
          SELECT N'{reset_hash}' AS hash, N'{name_b.lower()}@example.org' AS email, {reset_expires} AS expires
          FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)))
        WHERE id={id_b};""")
    new_password = "Reset!9" + uuid4().hex
    status, reset_challenge = http(origin, "POST", "/auth/reset", body={"token": reset_token, "password": new_password})
    assert status == 200 and reset_challenge.get("mfa") is True and reset_challenge.get("ticket") and reset_challenge.get("token") is None, reset_challenge
    status, reset_bad = http(origin, "POST", "/auth/reset", body={"token": reset_token, "password": new_password, "ticket": reset_challenge["ticket"], "code": "000000"})
    assert status == 400 and reset_bad["code"] == 60008, reset_bad
    status, reset_retry = http(origin, "POST", "/auth/reset", body={"token": reset_token, "password": new_password})
    assert status == 200 and reset_retry.get("ticket"), reset_retry  # the link survived the failed MFA
    status, reset_done = http(origin, "POST", "/auth/reset", body={"token": reset_token, "password": new_password, "ticket": reset_retry["ticket"], "code": codes[2]})
    assert status == 200 and reset_done.get("token"), reset_done
    status, reset_again = http(origin, "POST", "/auth/reset", body={"token": reset_token, "password": new_password})
    assert status == 400 and reset_again["errors"]["password"]["_errors"][0]["code"] == "INVALID_TOKEN", reset_again
    checks += 1
    print("PASS: POST /auth/reset with MFA returns a ticket, rejects a wrong code (60008) without burning the link, then succeeds")

    # ---- password reset completes with a WebAuthn assertion (software ES256 authenticator) --
    r_name = "AuthResetWeb" + uuid4().hex[:8]
    r_pw = "Check!9" + uuid4().hex
    status, r_reg = http(origin, "POST", "/auth/register", body={
        "username": r_name, "email": r_name.lower() + "@example.org", "password": r_pw,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, r_reg
    r_id = int(call("GET", "/auth/whoami", r_reg["token"])["id"])
    r_key = ec.generate_private_key(ec.SECP256R1())
    r_cred = os.urandom(16)
    seed_webauthn_key(datasource, r_id, r_key, r_cred)
    r_link = f"{r_id}." + uuid4().hex + uuid4().hex
    r_expires = int(time.time()) + 1800
    sql(datasource, f"""UPDATE dbo.users SET data=JSON_MODIFY(data,'$.reset_mail',JSON_QUERY((
        SELECT N'{hashlib.sha256(r_link.encode()).hexdigest()}' AS hash, N'{r_name.lower()}@example.org' AS email, {r_expires} AS expires
        FOR JSON PATH, WITHOUT_ARRAY_WRAPPER))) WHERE id={r_id};""")
    r_new = "Reset!9" + uuid4().hex
    status, r_challenge = http(origin, "POST", "/auth/reset", body={"token": r_link, "password": r_new})
    assert status == 200 and r_challenge.get("mfa") is True and r_challenge.get("ticket") and r_challenge.get("webauthn"), r_challenge
    r_options = json.loads(r_challenge["webauthn"])["publicKey"]
    assert len(r_options["allowCredentials"]) == 1 and r_options["allowCredentials"][0]["type"] == "public-key" \
        and r_options["allowCredentials"][0]["id"] == base64.b64encode(r_cred).decode(), r_options
    status, r_bad = http(origin, "POST", "/auth/reset", body={"token": r_link, "password": r_new, "ticket": r_challenge["ticket"],
                                                             "method": "webauthn", "code": software_assertion(r_options["challenge"], "http://localhost:" + origin.rsplit(":", 1)[1], r_key, r_cred, valid=False)})
    assert status == 400 and r_bad["code"] == 60008, r_bad
    status, r_retry = http(origin, "POST", "/auth/reset", body={"token": r_link, "password": r_new})
    assert status == 200 and r_retry.get("ticket"), r_retry  # the emailed link survived the failed assertion
    r_options = json.loads(r_retry["webauthn"])["publicKey"]
    status, r_done = http(origin, "POST", "/auth/reset", body={"token": r_link, "password": r_new, "ticket": r_retry["ticket"],
                                                             "method": "webauthn", "code": software_assertion(r_options["challenge"], "http://localhost:" + origin.rsplit(":", 1)[1], r_key, r_cred, counter=2)})
    assert status == 200 and r_done.get("token"), r_done
    status, r_login = http(origin, "POST", "/auth/login", body={"login": r_name.lower() + "@example.org", "password": r_new})
    assert status == 200 and r_login.get("mfa") is True and r_login.get("token") is None, r_login  # new password is live; the seeded key now challenges login
    checks += 1
    print("PASS: POST /auth/reset with a WebAuthn-only factor issues a real assertion challenge, rejects a bad signature, and completes after a good one")

    # ---- instance invite claim/record + manual approval persistence ---------------------------
    _, creator_id, _ = register(origin, "InviteCreator")
    setting(datasource, "register_requireInvite", "true")
    try:
        name_i = "AuthInvite" + uuid4().hex[:8]
        invite_body = {"username": name_i, "email": name_i.lower() + "@example.org",
                       "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True}
        status, needed = http(origin, "POST", "/auth/register", body=invite_body)
        assert status == 400 and needed["errors"]["username"]["_errors"][0]["code"] == "INVITE_ONLY" \
            and needed["errors"]["instance_invite"]["_errors"][0]["code"] == "INVITE_ONLY", needed
        status, bad_invite = http(origin, "POST", "/auth/register", body={**invite_body, "instance_invite": "NoSuchCode123"})
        assert status == 400 and bad_invite["errors"]["instance_invite"]["_errors"][0]["code"] == "INVALID_INVITE", bad_invite
        invite_code = "Inv" + uuid4().hex[:10]
        sql(datasource, f"INSERT dbo.instance_invites(code,max_uses,uses) VALUES(N'{invite_code}',1,0);")
        status, invited = http(origin, "POST", "/auth/register", body={**invite_body, "instance_invite": invite_code})
        assert status == 200 and invited.get("token"), invited
        invite_state = sql_out(datasource, f"SELECT CONCAT(uses,'|',(SELECT COUNT(*) FROM dbo.instance_invite_users WHERE invite_code=N'{invite_code}')) FROM dbo.instance_invites WHERE code=N'{invite_code}';")
        assert invite_state == "1|1", invite_state
        # A disabled or deleted creator makes findUsableInvite/claimInvite refuse the invite, so
        # registration fails with INVALID_INVITE and the use is not consumed.
        for flag in ("disabled", "deleted"):
            blocked_code = "Inv" + uuid4().hex[:10]
            sql(datasource, f"INSERT dbo.instance_invites(code,max_uses,uses,creator_id) VALUES(N'{blocked_code}',1,0,{creator_id});")
            sql(datasource, f"UPDATE dbo.users SET {flag}=1 WHERE id={creator_id};")
            blocked_name = "AuthBlocked" + uuid4().hex[:8]
            status, blocked = http(origin, "POST", "/auth/register", body={
                "username": blocked_name, "email": blocked_name.lower() + "@example.org", "password": "Check!9" + uuid4().hex,
                "date_of_birth": "1990-01-01", "consent": True, "instance_invite": blocked_code})
            assert status == 400 and blocked["errors"]["instance_invite"]["_errors"][0]["code"] == "INVALID_INVITE", (flag, blocked)
            blocked_state = sql_out(datasource, f"SELECT CONCAT(uses,'|',(SELECT COUNT(*) FROM dbo.instance_invite_users WHERE invite_code=N'{blocked_code}')) FROM dbo.instance_invites WHERE code=N'{blocked_code}';")
            assert blocked_state == "0|0", (flag, blocked_state)
            sql(datasource, f"UPDATE dbo.users SET {flag}=0 WHERE id={creator_id};")
        # With the creator active again, an invite created by that user registers normally.
        enabled_code = "Inv" + uuid4().hex[:10]
        sql(datasource, f"INSERT dbo.instance_invites(code,max_uses,uses,creator_id) VALUES(N'{enabled_code}',1,0,{creator_id});")
        enabled_name = "AuthEnabled" + uuid4().hex[:8]
        status, enabled = http(origin, "POST", "/auth/register", body={
            "username": enabled_name, "email": enabled_name.lower() + "@example.org", "password": "Check!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True, "instance_invite": enabled_code})
        assert status == 200 and enabled.get("token"), enabled
        enabled_state = sql_out(datasource, f"SELECT CONCAT(uses,'|',(SELECT COUNT(*) FROM dbo.instance_invite_users WHERE invite_code=N'{enabled_code}')) FROM dbo.instance_invites WHERE code=N'{enabled_code}';")
        assert enabled_state == "1|1", enabled_state
        # Exhausted invite: claim refuses it and neither uses nor the record changes.
        exhausted_code = "Inv" + uuid4().hex[:10]
        sql(datasource, f"INSERT dbo.instance_invites(code,max_uses,uses) VALUES(N'{exhausted_code}',1,1);")
        exhausted_name = "AuthExhausted" + uuid4().hex[:8]
        status, exhausted = http(origin, "POST", "/auth/register", body={
            "username": exhausted_name, "email": exhausted_name.lower() + "@example.org", "password": "Check!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True, "instance_invite": exhausted_code})
        assert status == 400 and exhausted["errors"]["instance_invite"]["_errors"][0]["code"] == "INVALID_INVITE", exhausted
        exhausted_state = sql_out(datasource, f"SELECT CONCAT(uses,'|',(SELECT COUNT(*) FROM dbo.instance_invite_users WHERE invite_code=N'{exhausted_code}')) FROM dbo.instance_invites WHERE code=N'{exhausted_code}';")
        assert exhausted_state == "1|0", exhausted_state
        # A failure after the claim releases the use (register.ts try/catch around user creation).
        release_code = "Inv" + uuid4().hex[:10]
        sql(datasource, f"INSERT dbo.instance_invites(code,max_uses,uses) VALUES(N'{release_code}',1,0);")
        sql(datasource, "CREATE OR ALTER TRIGGER dbo.SpacebarCheckFailUserInsert ON dbo.users AFTER INSERT AS BEGIN IF EXISTS(SELECT 1 FROM inserted WHERE username LIKE N'AuthRelease%') THROW 51000, N'forced insert failure', 1; END;")
        try:
            rel_name = "AuthRelease" + uuid4().hex[:8]
            status, _failed = http(origin, "POST", "/auth/register", body={
                "username": rel_name, "email": rel_name.lower() + "@example.org", "password": "Check!9" + uuid4().hex,
                "date_of_birth": "1990-01-01", "consent": True, "instance_invite": release_code})
            assert status >= 500, (status, _failed)
        finally:
            sql(datasource, "DROP TRIGGER IF EXISTS dbo.SpacebarCheckFailUserInsert;")
        released_state = sql_out(datasource, f"SELECT CONCAT(uses,'|',(SELECT COUNT(*) FROM dbo.instance_invite_users WHERE invite_code=N'{release_code}')) FROM dbo.instance_invites WHERE code=N'{release_code}';")
        assert released_state == "0|0", released_state
    finally:
        setting(datasource, "register_requireInvite", "false")

    setting(datasource, "register_requireApproval", "true")
    setting(datasource, "register_joinReason_required", "true")
    try:
        name_p = "AuthPending" + uuid4().hex[:8]
        pending_body = {"username": name_p, "email": name_p.lower() + "@example.org",
                        "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True}
        status, no_reason = http(origin, "POST", "/auth/register", body=pending_body)
        assert status == 400 and no_reason["errors"]["username"]["_errors"][0]["code"] == "JOIN_REASON_REQUIRED", no_reason
        status, pending = http(origin, "POST", "/auth/register", body={**pending_body, "join_reason": "I would like to join this instance please."})
        assert status == 400 and pending["errors"]["join_reason"]["_errors"][0]["code"] == "ACCOUNT_PENDING_APPROVAL", pending
        stored = sql_out(datasource, f"SELECT CONCAT(s.join_status,'|',s.join_reason) FROM dbo.automod_user_state s JOIN dbo.users u ON u.id=s.user_id WHERE u.username=N'{name_p}';")
        assert stored == "pending|I would like to join this instance please.", stored
    finally:
        setting(datasource, "register_requireApproval", "false")
        setting(datasource, "register_joinReason_required", "false")

    checks += 1
    print("PASS: instance invite is claimed and recorded, and manual approval persists join_status/join_reason")

    # ---- register with a guild invite: valid, invalid, exhausted ------------------------------
    owner_token, _, _ = register(origin, "InviteOwner")
    inv_guild = call("POST", "/guilds", owner_token, {"name": "RegInvite-" + uuid4().hex[:8]}, expected=201)
    inv_gid = inv_guild["id"]
    inv_channel = call("POST", f"/guilds/{inv_gid}/channels", owner_token, {"name": "general", "type": 0}, expected=201)
    inv_code = call("POST", f"/channels/{inv_channel['id']}/invites", owner_token, {"max_age": 0, "max_uses": 0}, expected=201)["code"]

    def register_invited(invite):
        invited_name = "AuthGInv" + uuid4().hex[:8]
        return http(origin, "POST", "/auth/register", body={
            "username": invited_name, "email": invited_name.lower() + "@example.org", "password": "Check!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True, "invite": invite})

    status, valid = register_invited(inv_code)
    assert status == 200 and valid.get("token"), valid
    valid_id = call("GET", "/auth/whoami", valid["token"])["id"]
    call("GET", f"/guilds/{inv_gid}/members/{valid_id}", owner_token)
    status, invalid = register_invited("NoSuchInviteCode")
    assert status == 404 and invalid["code"] == 10006, invalid
    exhausted_code = call("POST", f"/channels/{inv_channel['id']}/invites", owner_token, {"max_age": 0, "max_uses": 1}, expected=201)["code"]
    status, first_use = register_invited(exhausted_code)
    assert status == 200 and first_use.get("token"), first_use
    status, exhausted = register_invited(exhausted_code)
    assert status == 404 and exhausted["code"] == 10006, exhausted
    checks += 1
    print("PASS: register accepts a valid guild invite, joins the guild, and rejects an unknown or exhausted code with UNKNOWN_INVITE")

    # ---- register pride badges: catalog membership, not just shape ---------------------------
    catalog = call("GET", "/auth/pride-badges")
    slug = catalog["badges"][0]["slug"]
    name_pr = "AuthPride" + uuid4().hex[:8]
    status, pride_ok = http(origin, "POST", "/auth/register", body={
        "username": name_pr, "email": name_pr.lower() + "@example.org", "password": "Check!9" + uuid4().hex,
        "date_of_birth": "1990-01-01", "consent": True, "pride_badges": [slug]})
    assert status == 200 and pride_ok.get("token"), pride_ok
    stored_flags = call("GET", "/users/@me/pride-badges", pride_ok["token"])["flags"]
    assert stored_flags == [slug], stored_flags
    name_bad = "AuthPrideBad" + uuid4().hex[:8]
    status, pride_bad = http(origin, "POST", "/auth/register", body={
        "username": name_bad, "email": name_bad.lower() + "@example.org", "password": "Check!9" + uuid4().hex,
        "date_of_birth": "1990-01-01", "consent": True, "pride_badges": ["not-a-real-pride-flag"]})
    assert status == 400 and pride_bad["errors"]["pride_badges"]["_errors"][0]["code"] == "BASE_TYPE_INVALID", pride_bad
    checks += 1
    print("PASS: register stores a catalog pride badge and rejects an unknown slug with BASE_TYPE_INVALID")

    # ---- register join reason: automod classification with the configured allow list --------
    def automod_allow(entries):
        payload = json.dumps(entries)
        sql(datasource, f"""
            IF EXISTS(SELECT 1 FROM dbo.instance_automod_config WHERE id=1)
                UPDATE dbo.instance_automod_config SET settings=JSON_MODIFY(COALESCE(settings,'{{}}'),'$.allowList',JSON_QUERY(N'{payload}')) WHERE id=1;
            ELSE INSERT dbo.instance_automod_config(id,settings) VALUES(1,N'{{"allowList":{payload}}}');""")

    def register_reason(reason):
        label = "AuthReason" + uuid4().hex[:8]
        return http(origin, "POST", "/auth/register", body={
            "username": label, "email": label.lower() + "@example.org", "password": "Check!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True, "join_reason": reason})

    automod_allow([])
    status, slurred = register_reason("n1gg3r")
    assert status == 400 and slurred["errors"]["join_reason"]["_errors"][0]["code"] == "JOIN_REASON_NOT_ALLOWED", slurred
    status, benign = register_reason("I would like to join this lovely community.")
    assert status == 200 and benign.get("token"), benign
    automod_allow(["n1gg3r"])
    status, allow_listed = register_reason("n1gg3r")
    assert status == 200 and allow_listed.get("token"), allow_listed
    automod_allow([])
    checks += 1
    print("PASS: register blocks a slurred join reason, accepts a benign one, and honours automod.allowList")

    disable_result = call("POST", "/users/@me/mfa/sms/disable", new_token_c, {"password": pw_c})
    assert disable_result["token"], disable_result
    sms_off = call("GET", "/users/@me", disable_result["token"])
    assert (int(sms_off["flags"]) & 16) == 0, sms_off
    status, relogin = http(origin, "POST", "/auth/login", body={"login": name_c.lower() + "@example.org", "password": pw_c})
    assert status == 200 and relogin.get("token") and not relogin.get("mfa"), (status, relogin)
    checks += 1
    print("PASS: /users/@me/mfa/sms/disable turns MFA back off (next login no longer challenges)")

    # ---- webauthn credential rename: auth-gated, 404 on an unknown key id ---------------------
    unknown_rename = expect_error("PATCH", "/users/@me/mfa/webauthn/credentials/999999999999999", token_a, {"name": "New name"}, expected=404)
    assert unknown_rename["code"] == 10066, unknown_rename
    assert expect_error("PATCH", "/users/@me/mfa/webauthn/credentials/999999999999999", None, {"name": "x"})["code"] == 40001
    checks += 1
    print("PASS: PATCH webauthn credential rename is auth-gated and 404s a real-but-unowned key id")

    # ---- requireAccountPassword: MFA step for disable/delete, owned-guild refusal --------------
    name_e = "AuthMfaE" + uuid4().hex[:6]
    pw_e = "Check!9" + uuid4().hex
    status, reg_e = http(origin, "POST", "/auth/register", body={
        "username": name_e, "email": name_e.lower() + "@example.org", "password": pw_e,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, reg_e
    token_e = reg_e["token"]
    enabled_e = call("POST", "/users/@me/mfa/totp/enable", token_e, {"password": pw_e, "secret": "JBSWY3DPEHPK3PXP", "code": totp("JBSWY3DPEHPK3PXP")})
    e_session = enabled_e["token"]
    challenge_e = call("POST", "/auth/login", body={"login": name_e.lower() + "@example.org", "password": pw_e})
    assert challenge_e.get("mfa") is True and challenge_e.get("ticket"), challenge_e
    # The enable above spent this 30-second TOTP step; /mfa/finish is replay-protected, so wait
    # for the next step before presenting the code.
    time.sleep(30 - (time.time() % 30) + 0.5)
    recent_e = call("POST", "/mfa/finish", e_session, {"ticket": challenge_e["ticket"], "mfa_type": "totp", "data": totp("JBSWY3DPEHPK3PXP")})
    mfa_headers = {"X-Discord-MFA-Authorization": recent_e["token"]}
    refused = expect_error("POST", "/users/@me/disable", e_session, {"password": pw_e}, expected=401)
    assert refused["code"] == 60003, refused
    refused_delete = expect_error("POST", "/users/@me/delete", e_session, {"password": pw_e}, expected=401)
    assert refused_delete["code"] == 60003, refused_delete
    # delete.ts refuses while the account owns a guild (40011), then succeeds once it is gone.
    owned_guild = call("POST", "/guilds", e_session, {"name": "Mfa Owner"}, expected=201)
    owned = expect_error("POST", "/users/@me/delete", e_session, {"password": pw_e}, headers=mfa_headers, expected=400)
    assert owned["code"] == 40011, owned
    call("DELETE", f"/guilds/{owned_guild['id']}", e_session, expected=204)
    call("POST", "/users/@me/delete", e_session, {"password": pw_e}, headers=mfa_headers, expected=204)
    checks += 1
    print("PASS: disable/delete require a recent MFA step, and delete refuses an owned guild with 40011")

    # ---- appeal -------------------------------------------------------------------------------
    name_d = "AuthApealD" + uuid4().hex[:6]
    pw_d = "Check!9" + uuid4().hex
    status, reg_d = http(origin, "POST", "/auth/register", body={
        "username": name_d, "email": name_d.lower() + "@example.org", "password": pw_d,
        "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, reg_d
    token_d = reg_d["token"]
    login_d = name_d.lower() + "@example.org"

    not_restricted = call("POST", "/auth/appeal", body={"login": login_d, "password": pw_d})
    assert not_restricted["restricted"] is False and not_restricted["appeal_ticket"], not_restricted
    call("POST", "/users/@me/disable", token_d, {"password": pw_d}, expected=204)
    pending = call("POST", "/auth/appeal", body={"login": login_d, "password": pw_d})
    assert pending["restricted"] is True and pending["appeal_submitted"] is False and pending["appeal_ticket"], pending
    submitted = call("POST", "/auth/appeal", body={"login": login_d, "password": pw_d, "message": "Please review my case."})
    assert submitted["restricted"] is True and submitted["appeal_submitted"] is True and submitted["appeal_ticket"], submitted
    already = expect_error("POST", "/auth/appeal", body={"login": login_d, "password": pw_d, "message": "Please review my case."})
    assert already["errors"]["message"]["_errors"][0]["code"] == "APPEAL_ALREADY_SENT", already
    checks += 1
    print("PASS: POST /auth/appeal (not-restricted / pending-without-message / submitted / duplicate-rejected)")

    # ---- RemoteAuth: real WebSocket + REST round trip (login ticket path + cancel path) --------
    wsurl = origin.replace("http:", "ws:") + "/remote-auth"

    def rsa_init(ws):
        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        der = key.public_key().public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)
        hello = json.loads(ws.recv(timeout=15))
        assert hello["op"] == "hello", hello
        ws.send(json.dumps({"op": "init", "encoded_public_key": base64.b64encode(der).decode()}))
        nonce_proof = json.loads(ws.recv(timeout=15))
        assert nonce_proof["op"] == "nonce_proof", nonce_proof
        nonce = key.decrypt(base64.b64decode(nonce_proof["encrypted_nonce"]),
                             padding.OAEP(mgf=padding.MGF1(algorithm=hashes.SHA256()), algorithm=hashes.SHA256(), label=None))
        ws.send(json.dumps({"op": "nonce_proof", "nonce": b64url(nonce)}))
        ready = json.loads(ws.recv(timeout=15))
        assert ready["op"] == "pending_remote_init" and ready["fingerprint"], ready
        return key, ready["fingerprint"]

    def rsa_decrypt(key, b64_ciphertext):
        return key.decrypt(base64.b64decode(b64_ciphertext),
                            padding.OAEP(mgf=padding.MGF1(algorithm=hashes.SHA256()), algorithm=hashes.SHA256(), label=None))

    with connect(wsurl, compression=None) as ws_login:
        key_login, fingerprint_login = rsa_init(ws_login)
        handshake = call("POST", "/users/@me/remote-auth", token_a, {"fingerprint": fingerprint_login})["handshake_token"]
        ticket_frame = json.loads(ws_login.recv(timeout=15))
        assert ticket_frame["op"] == "pending_ticket", ticket_frame
        user_payload = rsa_decrypt(key_login, ticket_frame["encrypted_user_payload"]).decode()
        assert user_payload.split(":")[0] == str(id_a) and user_payload.endswith(f":{pomelo_name}"), (user_payload, id_a, pomelo_name)

        call("POST", "/users/@me/remote-auth/finish", token_a, {"handshake_token": handshake}, expected=204)
        login_frame = json.loads(ws_login.recv(timeout=15))
        assert login_frame["op"] == "pending_login" and login_frame["ticket"], login_frame

        exchanged = call("POST", "/users/@me/remote-auth/login", body={"ticket": login_frame["ticket"]})
        remote_token = rsa_decrypt(key_login, exchanged["encrypted_token"]).decode()
        who_remote = call("GET", "/auth/whoami", remote_token)
        assert who_remote["id"] == id_a, who_remote
        assert len(remote_token.encode()) <= 190
        denied = expect_error("GET", "/auth/whoami", remote_token[:-1] + ("A" if remote_token[-1] != "A" else "B"))
        assert denied["code"] == 40001, denied
        replay_login = expect_error("POST", "/users/@me/remote-auth/login", body={"ticket": login_frame["ticket"]})
        assert replay_login["code"] == 10061, replay_login
    checks += 1
    print("PASS: RemoteAuth WS+REST login round trip (real RSA keypair, decrypted user payload matches the real account, "
          "decrypted session token actually authenticates, login ticket is single-use)")

    with connect(wsurl, compression=None) as ws_cancel:
        key_cancel, fingerprint_cancel = rsa_init(ws_cancel)
        handshake_cancel = call("POST", "/users/@me/remote-auth", token_a, {"fingerprint": fingerprint_cancel})["handshake_token"]
        _ = json.loads(ws_cancel.recv(timeout=15))  # pending_ticket, not relevant to this check
        call("POST", "/users/@me/remote-auth/cancel", token_a, {"handshake_token": handshake_cancel}, expected=204)
        cancel_frame = json.loads(ws_cancel.recv(timeout=15))
        assert cancel_frame == {"op": "cancel"}, cancel_frame
    checks += 1
    print("PASS: RemoteAuth cancel path delivers {op:cancel} over the real socket")

    print(f"PASS: auth_remainder_contract completed {checks} checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-authremainder-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        try:
            # Python's temp directory only carries OWNER RIGHTS. LocalDB's token does not match
            # that ACE, so the database files are denied until the interactive user is granted.
            account = chr(92).join((os.environ.get("USERDOMAIN", ""), os.environ.get("USERNAME", "")))
            run("icacls", directory, "/grant", account + ":(OI)(CI)F")
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            (Path(directory) / "widget.js").write_bytes(b"/* contract asset */")
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                "Spacebar__WebAuthn__Origin": origin.replace("127.0.0.1", "localhost"),
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__Sms__DevMode": "true",
                "Spacebar__Captcha__AssetsPath": directory,
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_phase(origin, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
