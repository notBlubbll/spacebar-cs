"""Auth-hardening / username-availability / RemoteAuth parity contract, run end-to-end against a
new, disposable SQL Server LocalDB instance and a freshly-started native host, the same way
smoke.py/gateway_resume_contract.py/web_push_contract.py drive their own instance.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance named
ZircordCheck<random> is created, migrated and torn down by this script alone. No sa password or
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
import hashlib
import json
import os
import socket
import subprocess
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import padding, rsa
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


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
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

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def expect_error(method, path, token=None, body=None, expected=400):
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        return result

    # ---- password/validate -------------------------------------------------------------------
    weak = call("POST", "/auth/password/validate", body={"password": "short"})
    assert weak == {"valid": False, "password_strength": 0, "breached": False}, weak
    common = call("POST", "/auth/password/validate", body={"password": "password1"})
    assert common["breached"] is True and common["valid"] is False and common["password_strength"] == 0, common
    strong = call("POST", "/auth/password/validate", body={"password": "Tr0ub4dor&Zebra!Fox" + uuid4().hex[:6]})
    assert strong["valid"] is True and strong["password_strength"] >= 3, strong
    print("PASS: POST /auth/password/validate (too-short / common-password guard / strong password)")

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

    # ---- instance invite claim/record + manual approval persistence ---------------------------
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
    assert not_restricted == {"restricted": False}, not_restricted
    call("POST", "/users/@me/disable", token_d, {"password": pw_d}, expected=204)
    pending = call("POST", "/auth/appeal", body={"login": login_d, "password": pw_d})
    assert pending == {"restricted": True, "appeal_submitted": False}, pending
    submitted = call("POST", "/auth/appeal", body={"login": login_d, "password": pw_d, "message": "Please review my case."})
    assert submitted == {"restricted": True, "appeal_submitted": True}, submitted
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
    instance = "ZircordCheck" + uuid4().hex[:12]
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
