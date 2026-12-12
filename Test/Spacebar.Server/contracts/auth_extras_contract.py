"""Auth-extras depth contract for the routes discord-oss e9d908f3 registers under
src/api/routes/auth/**. Every route here is already mounted natively; this asserts the response
shape, status codes and gating of the native handler against the upstream semantics.

Covers: POST /auth/fingerprint, GET /auth/location-metadata, GET /auth/instance-invite (plus
redeeming an invite at registration), POST /auth/passwordless/start, POST /auth/conditional/start
+ /auth/conditional/finish (single-use ticket), POST /auth/mfa/:authenticator_type (the fallback
for types without a literal route: "password" and unknown types), POST /auth/mfa/sms/send gating,
POST /auth/verify/view-backup-codes-challenge, and POST /auth/appeal intake.

/auth/cap and /auth/captcha are the instance's own captcha provider and are intentionally not
deepened here (see .opencode-findings/verify-auth-extras.md).

A brand-new sqllocaldb instance named SpacebarCheck<random> is created, migrated and torn down by
this script alone. Email delivery for the backup-codes challenge is pointed at a loopback HTTP
sink through the documented email_sendgrid_url override; SMS uses the explicit
Spacebar__Sms__DevMode echo.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/auth_extras_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
import base64
import hashlib
import hmac
import json
import os
import re
import socket
import struct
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


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def sql(datasource, query):
    # stdin avoids Windows argv quoting stripping the double quotes inside JSON literals.
    run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-I", input=query, text=True)


def sql_out(datasource, query):
    done = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-I", "-h", "-1", "-W"],
                          input="SET NOCOUNT ON; " + query, check=True, capture_output=True, text=True)
    return done.stdout.replace("\ufeff", "").strip()


def setting(datasource, key, value_json):
    safe = value_json.replace("'", "''")
    sql(datasource, f"UPDATE dbo.config SET [value]=N'{safe}' WHERE [key]=N'{key}'; "
                    f"IF @@ROWCOUNT=0 INSERT dbo.config([key],[value]) VALUES(N'{key}',N'{safe}');")


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        ctype = response.headers.get("Content-Type", "")
        return response.status, (json.loads(raw) if raw and "application/json" in ctype else None)


def totp(secret, step=30):
    """Six-digit TOTP, the same step AccountEndpoints.ValidTotp checks."""
    remaining = step - (time.time() % step)
    if remaining < 5:
        time.sleep(remaining + 1)
    alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567"
    cleaned = secret.rstrip("=").upper()
    buffer = bits = 0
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


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                    stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 180
            ready = False
            while process.poll() is None and time.monotonic() < deadline:
                try:
                    with urlopen(origin + "/readyz", timeout=2) as response:
                        if response.status == 200:
                            ready = True
                            break
                except (URLError, TimeoutError, OSError):
                    pass
                time.sleep(0.15)
            if not ready:
                log.seek(0)
                raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
            yield
        except BaseException:
            log.seek(0)
            print("---- native host log (phase failed) ----\n" + log.read().decode(errors="replace")[-8000:], file=__import__("sys").stderr)
            raise
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


class MailSink(BaseHTTPRequestHandler):
    received = []

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        MailSink.received.append((self.path, self.rfile.read(length)))
        self.send_response(202)
        self.end_headers()

    def log_message(self, *args):
        pass


@contextmanager
def mail_sink():
    MailSink.received = []
    listener = ThreadingHTTPServer(("127.0.0.1", 0), MailSink)
    thread = threading.Thread(target=listener.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{listener.server_address[1]}/send"
    finally:
        listener.shutdown()
        listener.server_close()


def run_contract(origin, datasource):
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

    def register(label, extra=None):
        name = "Ax" + label + uuid4().hex[:8]
        password = "Check!9" + uuid4().hex
        body = {"username": name, "email": name.lower() + "@example.org", "password": password,
                "date_of_birth": "1990-01-01", "consent": True, **(extra or {})}
        result = call("POST", "/auth/register", body=body)
        return result["token"], int(call("GET", "/auth/whoami", result["token"])["id"]), name, password

    # ---- fingerprint + location metadata shapes -----------------------------------------------
    fingerprint = call("POST", "/auth/fingerprint")["fingerprint"]
    match = re.fullmatch(r"(\d+)\.([A-Za-z0-9+/]+=*)", fingerprint)
    assert match, fingerprint
    assert base64.b64decode(match.group(2)) == hashlib.sha512(match.group(1).encode()).digest(), fingerprint
    location = call("GET", "/auth/location-metadata")
    assert location["consent_required"] is False, location
    assert isinstance(location["country_code"], str) and len(location["country_code"]) == 2, location
    assert location["promotional_email_opt_in"] == {"required": False, "pre_checked": False}, location
    print("PASS: POST /auth/fingerprint (snowflake + sha512 base64) and GET /auth/location-metadata full shape")

    # ---- instance invite: resolve, then redeem at registration --------------------------------
    code = "Inv" + uuid4().hex[:10]
    sql(datasource, f"INSERT dbo.instance_invites(code,max_uses,uses) VALUES(N'{code}',1,0);")
    resolved = call("GET", f"/auth/instance-invite?code={code}")
    assert resolved["code"] == code and resolved["valid"] is True and resolved["inviter"] is None, resolved
    assert isinstance(resolved["invite_only"], bool), resolved
    assert call("GET", "/auth/instance-invite?code=bad-shape") == {"invite_only": resolved["invite_only"], "code": None, "valid": False, "inviter": None}
    _, invited_id, _, _ = register("Invite", {"instance_invite": code})
    state = sql_out(datasource, f"SELECT CONCAT(uses,'|',(SELECT COUNT(*) FROM dbo.instance_invite_users WHERE user_id={invited_id})) FROM dbo.instance_invites WHERE code=N'{code}';")
    assert state == "1|1", state
    assert call("GET", f"/auth/instance-invite?code={code}")["valid"] is False
    print("PASS: GET /auth/instance-invite resolves a real invite and registration redeems it exactly once")

    # ---- passwordless / conditional start + conditional finish --------------------------------
    for path, mediation in (("/auth/passwordless/start", None), ("/auth/conditional/start", "conditional")):
        started = call("POST", path)
        options = json.loads(started["challenge"])
        assert started["ticket"] and options["publicKey"]["challenge"], started
        assert options["publicKey"]["userVerification"] == "required", options
        assert options.get("mediation") == mediation, options
        if mediation:
            conditional_ticket = started["ticket"]
    invalid = expect_error("POST", "/auth/conditional/finish", body={"ticket": conditional_ticket, "credential": "{}"})
    assert invalid["code"] == 60008, invalid
    replay = expect_error("POST", "/auth/conditional/finish", body={"ticket": conditional_ticket, "credential": "{}"})
    assert replay["code"] == 60008, replay
    print("PASS: passwordless/conditional start issue real options; conditional finish rejects and spends a bad assertion")

    # ---- MFA type lookup: fallback route for password / unknown types -------------------------
    token, user_id, name, password = register("Mfa")
    secret = "JBSWY3DPEHPK3PXP"
    enabled = call("POST", "/users/@me/mfa/totp/enable", token, {"password": password, "secret": secret, "code": totp(secret)})
    token = enabled["token"]
    backup_code = enabled["backup_codes"][0]["code"]
    status, login = http(origin, "POST", "/auth/login", body={"login": name.lower() + "@example.org", "password": password})
    assert status == 200 and login.get("mfa") is True and login.get("ticket"), (status, login)
    ticket = login["ticket"]
    password_type = expect_error("POST", "/auth/mfa/password", body={"ticket": ticket, "code": "anything"})
    assert password_type["code"] == 60008, password_type
    unknown_type = expect_error("POST", "/auth/mfa/mystery", body={"ticket": ticket, "code": "000000"})
    assert unknown_type["code"] == 60008, unknown_type
    bad_ticket = expect_error("POST", "/auth/mfa/mystery", body={"ticket": "not-a-ticket", "code": "000000"})
    assert bad_ticket["code"] == 60006, bad_ticket
    print("PASS: POST /auth/mfa/:authenticator_type rejects password and unknown types (60008) and a bad ticket (60006)")

    # ---- SMS send gating ----------------------------------------------------------------------
    no_sms = expect_error("POST", "/auth/mfa/sms/send", body={"ticket": ticket})
    assert no_sms["code"] == 60002, no_sms
    sql(datasource, f"UPDATE dbo.users SET phone=N'+15551234567', data=JSON_MODIFY(data,'$.sms_mfa_enabled',CAST(1 AS bit)) WHERE id={user_id};")
    sent = call("POST", "/auth/mfa/sms/send", body={"ticket": ticket})
    assert sent["phone"] == "+*******4567", sent
    assert isinstance(sent["dev_code"], str) and len(sent["dev_code"]) == 6, sent
    invalid_ticket = expect_error("POST", "/auth/mfa/sms/send", body={"ticket": "not-a-ticket"})
    assert invalid_ticket["code"] == 60006, invalid_ticket
    print("PASS: POST /auth/mfa/sms/send gates on SMS enrolment (60002), sends in dev mode, and rejects a bad ticket (60006)")

    # ---- backup-codes challenge ---------------------------------------------------------------
    with mail_sink() as sink_url:
        setting(datasource, "email_provider", json.dumps("sendgrid"))
        setting(datasource, "email_sendgrid_apiKey", json.dumps("contract-key"))
        setting(datasource, "email_senderAddress", json.dumps("noreply@example.org"))
        setting(datasource, "email_sendgrid_url", json.dumps(sink_url))
        challenge = call("POST", "/auth/verify/view-backup-codes-challenge", token, {"password": password})
        assert challenge["nonce"] and challenge["regenerate_nonce"] and challenge["nonce"] != challenge["regenerate_nonce"], challenge
        assert MailSink.received, "backup-codes challenge did not deliver email"
        mailed = MailSink.received[-1][1].decode()
        key = re.search(r"verification code is: (\d{8})", mailed).group(1)
        verified = call("POST", "/users/@me/mfa/codes-verification", token, {"nonce": challenge["nonce"], "key": key, "regenerate": False})
        assert isinstance(verified["backup_codes"], list) and verified["backup_codes"], verified
        assert all(set(row) == {"user_id", "code", "consumed"} for row in verified["backup_codes"]), verified
    # Upstream returns the nonces for any authenticated user and only logs when mail is unavailable.
    plain_token, _, _, plain_password = register("Plain")
    setting(datasource, "email_provider", json.dumps("none"))
    plain_challenge = call("POST", "/auth/verify/view-backup-codes-challenge", plain_token, {"password": plain_password})
    assert plain_challenge["nonce"] and plain_challenge["regenerate_nonce"], plain_challenge
    wrong = expect_error("POST", "/auth/verify/view-backup-codes-challenge", token, {"password": "wrong-password"})
    assert wrong["errors"]["password"]["_errors"][0]["code"] == "INVALID_PASSWORD", wrong
    unauthenticated = expect_error("POST", "/auth/verify/view-backup-codes-challenge", None, {"password": password})
    assert unauthenticated["code"] == 40001, unauthenticated
    print("PASS: POST /auth/verify/view-backup-codes-challenge issues nonce/regenerate_nonce, mails a key, and gates password + auth")

    # ---- appeal intake, MFA ticket dance and moderator queue ----------------------------------
    token_a, id_a, name_a, password_a = register("Appeal")
    age_login = name_a.lower() + "@example.org"
    # appeal.ts: an active minimum-age restriction is its own suspended state while the account is
    # not disabled; the response also carries a signed appeal ticket for the age queue.
    sql(datasource, f"UPDATE dbo.users SET age_restricted_until=DATEADD(day,30,SYSUTCDATETIME()) WHERE email=N'{age_login}';")
    age = call("POST", "/auth/appeal", body={"login": age_login, "password": password_a})
    assert age["restricted"] is True and age["restriction"] == "suspended" \
        and age["reason"] == "This account has an active minimum age violation." and age["appeal_ticket"], age
    sql(datasource, f"UPDATE dbo.users SET age_restricted_until=NULL WHERE email=N'{age_login}';")

    # The MFA-enabled account from the TOTP section must present a factor before the appeal is
    # accepted (appeal.ts loginMfaResponse -> verifyMfaMethod -> appeal_ticket).
    mfa_login = name.lower() + "@example.org"
    challenge = call("POST", "/auth/appeal", body={"login": mfa_login, "password": password})
    assert set(challenge) == {"mfa", "ticket", "totp", "backup", "webauthn"}, challenge
    assert challenge["mfa"] is True and challenge["totp"] is True and challenge["backup"] is True and challenge["webauthn"] is None, challenge
    malformed = expect_error("POST", "/auth/appeal", body={"login": mfa_login, "password": password, "ticket": "not-a-ticket", "method": "totp", "code": "000000"})
    assert malformed["code"] == 60006, malformed
    wrong_code = expect_error("POST", "/auth/appeal", body={"login": mfa_login, "password": password, "ticket": challenge["ticket"], "method": "totp", "code": "000000"})
    assert wrong_code["code"] == 60008, wrong_code
    spent = expect_error("POST", "/auth/appeal", body={"login": mfa_login, "password": password, "ticket": challenge["ticket"], "method": "totp", "code": totp(secret)})
    assert spent["code"] == 60006, spent
    # TOTP enrolment already consumed the current 30 s step; upstream's last_totp_step replay
    # guard is correct, so reset the marker for the next successful TOTP step in this test.
    sql(datasource, f"UPDATE dbo.users SET data=JSON_MODIFY(data,'$.last_totp_step',NULL) WHERE id={user_id};")
    fresh = call("POST", "/auth/appeal", body={"login": mfa_login, "password": password})
    verified = call("POST", "/auth/appeal", body={"login": mfa_login, "password": password, "ticket": fresh["ticket"], "method": "totp", "code": totp(secret)})
    assert verified["restricted"] is False and verified["appeal_ticket"], verified
    skipped = call("POST", "/auth/appeal", body={"login": mfa_login, "password": password, "appeal_ticket": verified["appeal_ticket"]})
    assert skipped["restricted"] is False and skipped["appeal_ticket"] == verified["appeal_ticket"], skipped
    # The same MFA gate precedes the age-appeal branch.
    sql(datasource, f"UPDATE dbo.users SET age_restricted_until=DATEADD(day,30,SYSUTCDATETIME()) WHERE email=N'{mfa_login}';")
    age_challenge = call("POST", "/auth/appeal", body={"login": mfa_login, "password": password})
    assert age_challenge["mfa"] is True and age_challenge["ticket"], age_challenge
    age_after_mfa = call("POST", "/auth/appeal", body={"login": mfa_login, "password": password, "ticket": age_challenge["ticket"], "method": "backup", "code": backup_code})
    assert age_after_mfa["restricted"] is True and age_after_mfa["restriction"] == "suspended" and age_after_mfa["appeal_ticket"], age_after_mfa
    sql(datasource, f"UPDATE dbo.users SET age_restricted_until=NULL WHERE email=N'{mfa_login}';")

    call("POST", "/users/@me/disable", token_a, {"password": password_a}, expected=204)
    pending = call("POST", "/auth/appeal", body={"login": name_a.lower() + "@example.org", "password": password_a})
    assert pending["restricted"] is True and pending["appeal_submitted"] is False and pending["appeal_ticket"], pending
    submitted = call("POST", "/auth/appeal", body={"login": name_a.lower() + "@example.org", "password": password_a, "message": "Please review my case."})
    assert submitted["restricted"] is True and submitted["appeal_submitted"] is True and submitted["appeal_ticket"], submitted
    queued = sql_out(datasource, f"SELECT CONCAT(COUNT(*),'|',MAX(message)) FROM dbo.automod_appeals WHERE user_id={id_a};")
    assert queued == "1|Please review my case.", queued  # the moderator decision queue persists one appeal
    already = expect_error("POST", "/auth/appeal", body={"login": name_a.lower() + "@example.org", "password": password_a, "message": "Please review my case."})
    assert already["errors"]["message"]["_errors"][0]["code"] == "APPEAL_ALREADY_SENT", already
    wrong_login = expect_error("POST", "/auth/appeal", body={"login": name_a.lower() + "@example.org", "password": "wrong-password"})
    assert wrong_login["errors"]["password"]["_errors"][0]["code"] == "INVALID_LOGIN", wrong_login

    # The decision queue GET exposes the row and POST {decision} resolves it.
    staff_token, staff_id, _, _ = register("AppealStaff")
    sql(datasource, f"UPDATE dbo.users SET rights = {(1 << 51) | (1 << 52) | (1 << 53)} WHERE id={staff_id};")
    queue = call("GET", "/admin/automod/appeals?status=pending", staff_token)
    queued_appeal = next(a for a in queue["appeals"] if a["user_id"] == str(id_a))
    assert queued_appeal["restriction"] == "disabled" and queued_appeal["message"] == "Please review my case." and queued_appeal["status"] == "pending", queued_appeal
    call("POST", f"/admin/automod/appeals/{queued_appeal['id']}", staff_token, {"decision": "deny"}, expected=204)
    assert sql_out(datasource, f"SELECT status FROM dbo.automod_appeals WHERE user_id={id_a};") == "denied"
    print("PASS: POST /auth/appeal MFA ticket dance (challenge, 60006 malformed, 60008 wrong code, spent ticket, TOTP success, appeal_ticket reuse, age branch) and admin queue decision")

    print(f"PASS: auth_extras_contract completed {checks} checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-authextras-") as directory:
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
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__Sms__DevMode": "true",
                "Spacebar__guild__autoJoin__enabled": "false",
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
