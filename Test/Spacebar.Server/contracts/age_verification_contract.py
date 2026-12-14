"""Age verification + appeal contract.

Anonymous v2 check/request routes trust a signed appeal ticket (SignedTicket purpose "appeal"),
never a bearer session. Google Wallet start/verify follows the origin and appeal-state gates and
refuses to attest age: mDL/CBOR verification is not implemented, so start is 503 and verify is 400
without writing the violation. Login and existing session tokens follow isSignInBlocked.

The catalog name SpacebarTest is created on a brand-new sqllocaldb instance SpacebarCheck<random>
and dropped with that instance. It is not the shared Spacebar or SpacebarTest database.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/age_verification_contract.py
"""

import argparse
import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.parse import quote
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
WALLET_ORIGIN = "https://wallet.test"
UNDERAGE = 5411


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None, headers=None):
    data = None if body is None else json.dumps(body).encode()
    extra = {"Content-Type": "application/json", **(headers or {})}
    if token:
        extra["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=extra)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        parsed = None
        if raw:
            try:
                parsed = json.loads(raw)
            except json.JSONDecodeError:
                parsed = raw.decode(errors="replace")[:2000]
        return response.status, parsed, response.headers.get("Cache-Control")


def sql(datasource, query):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W", "-w", "65535"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def b64url(raw):
    return base64.urlsafe_b64encode(raw).decode().rstrip("=")


def issue_ticket(secret, uid, purpose="appeal", ttl=1800):
    """Same framing as SignedTicket.Issue: purpose|unix|k=v, HMAC-SHA256, base64url, no padding."""
    expires = int(time.time()) + ttl
    payload = "uid=" + quote(str(uid), safe="")
    message = f"{purpose}|{expires}|{payload}".encode()
    signature = hmac.new(secret, message, hashlib.sha256).digest()
    return b64url(message) + "." + b64url(signature)


def ticket_secret(datasource):
    stored = sql(datasource, "SELECT [value] FROM dbo.config WHERE [key]=N'security_accountTicketKey';")
    return base64.b64decode(json.loads(stored))


def run_contract(origin, datasource):
    checks = 0
    # check-verification/v2 is 12 POSTs / 60s per IP. Do not add another call on that path.
    check_posts = 0

    def call(method, path, token=None, body=None, expected=200, headers=None):
        nonlocal checks
        status, result, cache = http(origin, method, path, token, body, headers)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result, cache

    def check(body, expected, token=None, headers=None):
        nonlocal check_posts
        check_posts += 1
        assert check_posts <= 12, check_posts
        return call("POST", "/safety-hub/suspended/check-verification/v2", token, body, expected, headers)

    def register(label):
        name = "Age" + label + uuid4().hex[:8]
        password = "Test!9" + uuid4().hex
        email = name.lower() + "@example.org"
        result, _ = call("POST", "/auth/register", body={
            "username": name, "email": email, "password": password,
            "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        user_id = int(call("GET", "/auth/whoami", token)[0]["id"])
        return token, user_id, email, password

    def field_code(body, name):
        return body["errors"][name]["_errors"][0]

    def login(email, password):
        status, body, _ = http(origin, "POST", "/auth/login", body={"login": email, "password": password})
        return status, body

    def blocked(token):
        nonlocal checks
        status, body, _ = http(origin, "GET", "/auth/whoami", token)
        assert status == 400 and body["code"] == 40001, (status, body)
        checks += 1

    token_a, user_a, email_a, password_a = register("A")
    token_b, user_b, email_b, password_b = register("B")
    violation = 900000000000000000 + int(uuid4().hex[:6], 16)

    # A bad ticket still has to be parsed, which creates the instance signing key.
    check({"token": "not-a-ticket"}, 404)
    secret = ticket_secret(datasource)
    ticket = issue_ticket(secret, user_a)
    check({"token": ticket}, 404)  # signed, but this account has no underage violation

    sql(datasource, f"""
        INSERT dbo.user_violations (id, user_id, classification_type, description, expires_at)
        VALUES ({violation}, {user_a}, {UNDERAGE}, N'Underage', DATEADD(day, 30, SYSUTCDATETIME()));
        UPDATE dbo.users SET age_restricted_until = DATEADD(day, 30, SYSUTCDATETIME()) WHERE id = {user_a};
        """)
    blocked(token_a)
    safety, _ = call("GET", "/safety-hub/@me", token_a, expected=400)
    assert safety["code"] == 40001, safety
    status, body = login(email_a, password_a)
    assert status == 400 and body["code"] == 50035, (status, body)
    assert field_code(body, "login")["code"] == "ACCOUNT_SUSPENDED", body
    assert field_code(body, "password")["code"] == "ACCOUNT_SUSPENDED", body
    assert "minimum age" in field_code(body, "login")["message"] and "/appeal" in field_code(body, "login")["message"], body
    checks += 1

    opened, cache = check({"token": ticket}, 200)
    assert opened == {"status": 5} and cache == "no-store", (opened, cache)
    # A live session token is not an appeal ticket, even while the review would otherwise be open.
    check({}, 404, token=token_a)
    # Flip the first signature character. The final base64url character can be padding bits of a 32-byte HMAC.
    dot = ticket.rindex(".")
    flipped = "A" if ticket[dot + 1] != "A" else "B"
    check({"token": ticket[:dot + 1] + flipped + ticket[dot + 2:]}, 404)
    check({"token": issue_ticket(secret, user_a, ttl=-30)}, 404)
    check({"token": issue_ticket(secret, 999999999999999999)}, 404)

    # An expired violation is not an open review, even while sign-in is still blocked.
    sql(datasource, f"UPDATE dbo.user_violations SET expires_at = DATEADD(day, -1, SYSUTCDATETIME()) WHERE id = {violation};")
    check({"token": ticket}, 404)
    sql(datasource, f"UPDATE dbo.user_violations SET expires_at = DATEADD(day, 30, SYSUTCDATETIME()) WHERE id = {violation};")
    restored, _ = check({"token": ticket}, 200)
    assert restored == {"status": 5}, restored

    wallet = {"Origin": WALLET_ORIGIN}
    wrong = {"Origin": "https://evil.test"}
    call("POST", "/safety-hub/suspended/google-wallet/start", body={"token": ticket}, expected=404)
    call("POST", "/safety-hub/suspended/google-wallet/start", body={"token": ticket}, expected=404, headers=wrong)
    call("POST", "/safety-hub/suspended/google-wallet/start", body={"token": ticket}, expected=503, headers=wallet)
    call("POST", "/safety-hub/suspended/google-wallet/verify",
         body={"token": ticket, "challenge": "none", "credential": {"response": "not-a-credential"}},
         expected=400, headers=wallet)
    # Verify must not uphold or clear the violation: crypto was not checked.
    assert sql(datasource, f"""
        SELECT CONCAT(ISNULL(CAST(appeal_status AS varchar(10)), 'none'), '|', CAST(wallet_age_underage AS varchar(1)))
        FROM dbo.user_violations WHERE id = {violation};""") == "none|0"

    empty, _ = call("POST", "/safety-hub/suspended/request-verification/v2", body={"token": ticket, "user_input": "   "}, expected=400)
    assert empty["code"] == 50035 and field_code(empty, "user_input")["code"] == "BASE_TYPE_BAD_LENGTH", empty
    long, _ = call("POST", "/safety-hub/suspended/request-verification/v2",
                   body={"token": ticket, "user_input": "x" * 1001}, expected=400)
    assert field_code(long, "user_input")["code"] == "BASE_TYPE_BAD_LENGTH", long
    pending, cache = call("POST", "/safety-hub/suspended/request-verification/v2",
                          body={"token": ticket, "user_input": "please review"}, expected=200)
    assert pending == {"status": 1} and cache == "no-store", (pending, cache)
    assert sql(datasource, f"""
        SELECT CONCAT(CAST(appeal_status AS varchar(10)), '|', appeal_user_input)
        FROM dbo.user_violations WHERE id = {violation};""") == "1|please review"
    again, _ = call("POST", "/safety-hub/suspended/request-verification/v2", body={"token": ticket}, expected=200)
    assert again == {"status": 1}, again

    # Wallet-flagged and not yet appealed: UPHELD, and a manual appeal is still accepted.
    sql(datasource, f"UPDATE dbo.user_violations SET appeal_status = NULL, wallet_age_underage = 1, appeal_user_input = NULL WHERE id = {violation};")
    upheld, _ = check({"token": ticket}, 200)
    assert upheld == {"status": 4}, upheld
    after_wallet, _ = call("POST", "/safety-hub/suspended/request-verification/v2",
                           body={"token": ticket, "user_input": "manual after wallet"}, expected=200)
    assert after_wallet == {"status": 1}, after_wallet
    assert sql(datasource, f"SELECT appeal_user_input FROM dbo.user_violations WHERE id = {violation};") == "manual after wallet"

    # Staff upheld the classification: the status is echoed and the row is not appealed again.
    sql(datasource, f"UPDATE dbo.user_violations SET appeal_status = 2, wallet_age_underage = 0 WHERE id = {violation};")
    echoed, _ = call("POST", "/safety-hub/suspended/request-verification/v2", body={"token": ticket}, expected=200)
    assert echoed == {"status": 4}, echoed
    assert sql(datasource, f"SELECT appeal_status FROM dbo.user_violations WHERE id = {violation};") == "2"

    sql(datasource, f"UPDATE dbo.user_violations SET appeal_status = 3 WHERE id = {violation};")
    restricted, _ = check({"token": ticket}, 200)
    assert restricted == {"status": 3}, restricted  # invalidated, but sign-in is still age-blocked

    sql(datasource, f"UPDATE dbo.users SET age_restricted_until = NULL, account_standing = NULL, disabled = 0 WHERE id = {user_a};")
    resolved, _ = check({"token": ticket}, 200)
    assert resolved == {"status": 2} and check_posts == 12, (resolved, check_posts)
    # Bearer still does nothing once the review is closed. This is request-verification, not another check POST.
    ignored, _ = call("POST", "/safety-hub/suspended/request-verification/v2", token_a, {}, expected=404)
    assert ignored["message"] == "Age review unavailable", ignored
    call("POST", "/safety-hub/suspended/google-wallet/start", body={"token": ticket}, expected=404, headers=wallet)
    call("POST", "/safety-hub/suspended/google-wallet/verify", body={"token": ticket}, expected=404, headers=wallet)

    status, body = login(email_a, password_a)
    assert status == 200 and body.get("token"), (status, body)
    checks += 1
    assert call("GET", "/auth/whoami", token_a)[0]["id"] == str(user_a)
    standing, _ = call("GET", "/safety-hub/@me", token_a)
    # The invalidated underage violation no longer counts, and the age restriction is gone.
    assert standing["account_standing"]["state"] == 100, standing

    # Join approval is a different field code. The register token is refused while it is set.
    sql(datasource, f"""
        MERGE dbo.automod_user_state AS t
        USING (SELECT CAST({user_b} AS bigint) AS user_id) AS s ON t.user_id = s.user_id
        WHEN MATCHED THEN UPDATE SET join_status = N'pending', suspended_until = NULL, updated_at = SYSUTCDATETIME()
        WHEN NOT MATCHED THEN INSERT (user_id, join_status) VALUES (s.user_id, N'pending');
        """)
    blocked(token_b)
    status, body = login(email_b, password_b)
    assert status == 400 and field_code(body, "login")["code"] == "ACCOUNT_PENDING_APPROVAL", body
    checks += 1
    sql(datasource, f"UPDATE dbo.automod_user_state SET join_status = N'rejected' WHERE user_id = {user_b};")
    status, body = login(email_b, password_b)
    assert status == 400 and field_code(body, "login")["code"] == "ACCOUNT_NOT_APPROVED", body
    assert field_code(body, "login")["message"] == "A moderator didn't approve this account.", body
    checks += 1
    sql(datasource, f"UPDATE dbo.automod_user_state SET join_status = NULL, suspended_until = NULL WHERE user_id = {user_b};")
    assert call("GET", "/auth/whoami", token_b)[0]["id"] == str(user_b)

    sql(datasource, f"UPDATE dbo.users SET account_standing = 500 WHERE id = {user_b};")
    blocked(token_b)
    status, body = login(email_b, password_b)
    assert status == 400 and body["code"] == 20013, (status, body)
    assert "/appeal" in body["message"], body
    checks += 1
    sql(datasource, f"UPDATE dbo.users SET account_standing = NULL WHERE id = {user_b};")
    assert call("GET", "/auth/whoami", token_b)[0]["id"] == str(user_b)

    sql(datasource, f"UPDATE dbo.automod_user_state SET suspended_until = DATEADD(hour, 2, SYSUTCDATETIME()) WHERE user_id = {user_b};")
    blocked(token_b)
    sql(datasource, f"UPDATE dbo.automod_user_state SET suspended_until = NULL WHERE user_id = {user_b};")
    assert call("GET", "/auth/whoami", token_b)[0]["id"] == str(user_b)

    print(f"PASS: {checks} age-verification checks "
          f"(signed ticket accept/reject, appeal transitions, wallet refusals, login and token gating)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-age-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        # The instance is not always accepting connections the moment create returns.
        for _ in range(40):
            probe = subprocess.run(("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q", "SELECT 1;"),
                                   capture_output=True)
            if probe.returncode == 0: break
            time.sleep(0.5)
        try:
            # Directories created by Python lack the inherited account ACEs the LocalDB
            # service needs; grant the current account and Administrators explicitly.
            account = os.environ.get("USERDOMAIN", "") + "\\" + os.environ.get("USERNAME", "")
            subprocess.run(("icacls", str(Path(directory)), "/grant", account + ":(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F"),
                           capture_output=True)
            path = str(Path(directory)).replace("'", "''")
            created = subprocess.run(("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');"), capture_output=True, text=True)
            if created.returncode != 0:
                raise SystemExit("CREATE failed: " + created.stdout + created.stderr)
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__guild__autoJoin__enabled": "false",
                # Present so the origin gate can match, but the files are never read: verification is unimplemented.
                "Spacebar__GoogleWallet__Origin": WALLET_ORIGIN,
                "Spacebar__GoogleWallet__SigningKeyPath": "unverified-signing-key.pem",
                "Spacebar__GoogleWallet__CertificatesPath": "unverified-certificates.pem",
                "Spacebar__GoogleWallet__IssuerRootsPath": "unverified-issuer-roots.pem",
                "Spacebar__GoogleWallet__RpMetadata": "age",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with tempfile.TemporaryFile() as log:
                process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                           stdout=log, stderr=subprocess.STDOUT)
                try:
                    deadline = time.monotonic() + 120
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
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
