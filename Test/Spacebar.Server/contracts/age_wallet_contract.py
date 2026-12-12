"""Google Wallet age-verification contract.

The host never calls Google. A local issuer key and self-signed certificate, created in this
process's temp directory and never written to the repo, back the mDL verifier. With
Spacebar__GoogleWallet__LocalStub the verify route mints a credential and then runs the same
issuer-signature, device-signature, digest, and age-claim checks a presented mdoc would.

The catalog SpacebarTest is created on a disposable sqllocaldb instance SpacebarCheck<random>
and dropped with that instance. It is not the shared Spacebar or SpacebarTest database.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/age_wallet_contract.py
"""

import argparse
import base64
import datetime
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec, padding, rsa
from cryptography.x509.oid import NameOID
from websockets.sync.client import connect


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
        return response.status, parsed, response.headers


def sql(datasource, query):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W", "-w", "65535"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def b64url(raw):
    return base64.urlsafe_b64encode(raw).decode().rstrip("=")


def jwt_payload(token):
    part = token.split(".")[1]
    pad = "=" * (-len(part) % 4)
    return json.loads(base64.urlsafe_b64decode(part + pad))


def write_p256(key_path, cert_path, common_name):
    key = ec.generate_private_key(ec.SECP256R1())
    name = x509.Name([
        x509.NameAttribute(NameOID.COUNTRY_NAME, "US"),
        x509.NameAttribute(NameOID.COMMON_NAME, common_name),
    ])
    now = datetime.datetime.now(datetime.timezone.utc)
    cert = (
        x509.CertificateBuilder()
        .subject_name(name)
        .issuer_name(name)
        .public_key(key.public_key())
        .serial_number(x509.random_serial_number())
        .not_valid_before(now - datetime.timedelta(days=2))
        .not_valid_after(now + datetime.timedelta(days=30))
        .add_extension(x509.BasicConstraints(ca=True, path_length=0), critical=True)
        .sign(key, hashes.SHA256())
    )
    key_path.write_bytes(key.private_bytes(serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
    cert_path.write_bytes(cert.public_bytes(serialization.Encoding.PEM))


def restrict(datasource, user_id, violation):
    sql(datasource, f"""
        IF NOT EXISTS (SELECT 1 FROM dbo.user_violations WHERE id = {violation})
            INSERT dbo.user_violations (id, user_id, classification_type, description, expires_at)
            VALUES ({violation}, {user_id}, {UNDERAGE}, N'Underage', DATEADD(day, 30, SYSUTCDATETIME()));
        ELSE
            UPDATE dbo.user_violations
            SET appeal_status = NULL, wallet_age_underage = 0, expires_at = DATEADD(day, 30, SYSUTCDATETIME())
            WHERE id = {violation};
        UPDATE dbo.users SET age_restricted_until = DATEADD(day, 30, SYSUTCDATETIME()), account_standing = NULL, disabled = 0
        WHERE id = {user_id};
        """)


def clear_age(datasource, user_id):
    sql(datasource, f"UPDATE dbo.users SET age_restricted_until = NULL, account_standing = NULL WHERE id = {user_id};")


def violation_row(datasource, violation):
    return sql(datasource, f"""
        SELECT CONCAT(ISNULL(CAST(appeal_status AS varchar(10)), 'none'), '|', CAST(wallet_age_underage AS varchar(1)))
        FROM dbo.user_violations WHERE id = {violation};
        """)


def age_column(datasource, user_id):
    return sql(datasource, f"SELECT CASE WHEN age_restricted_until IS NULL THEN 'null' ELSE 'set' END FROM dbo.users WHERE id = {user_id};")


def run_contract(origin, datasource):
    checks = 0
    wallet_posts = 0

    def call(method, path, token=None, body=None, expected=200, headers=None):
        nonlocal checks, wallet_posts
        if method == "POST" and "/safety-hub/suspended/google-wallet/" in path:
            wallet_posts += 1
            assert wallet_posts <= 12, wallet_posts
        status, result, response_headers = http(origin, method, path, token, body, headers)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result, response_headers

    def register(label):
        name = "Wal" + label + uuid4().hex[:8]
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

    def wallet(path, ticket, expected, challenge=None, stub=None, origin_header=WALLET_ORIGIN):
        body = {"token": ticket}
        if challenge is not None:
            body["challenge"] = challenge
        if stub is not None:
            body["stub"] = stub
        headers = {"Origin": origin_header} if origin_header is not None else None
        return call("POST", path, body=body, expected=expected, headers=headers)

    token_a, user_a, email_a, password_a = register("A")
    token_b, user_b, email_b, password_b = register("B")

    plain, _ = call("POST", "/auth/appeal", body={"login": email_b, "password": password_b})
    # appeal.ts always spreads `verified` ({appeal_ticket}) into the response, even when no
    # restriction is active; the native state fields are restricted/appeal_submitted.
    assert plain["restricted"] is False and plain["appeal_submitted"] is False and plain["appeal_ticket"], plain

    base = 910000000000000000 + int(uuid4().hex[:6], 16)
    restrict(datasource, user_a, base)
    restrict(datasource, user_b, base + 1)

    status, body, _ = http(origin, "POST", "/auth/login", body={"login": email_a, "password": password_a})
    assert status == 400 and field_code(body, "login")["code"] == "ACCOUNT_SUSPENDED", body
    assert "minimum age" in field_code(body, "login")["message"], body
    checks += 1
    status, who, _ = http(origin, "GET", "/auth/whoami", token_a)
    assert status == 400 and who["code"] == 40001, who
    checks += 1
    status, safety, _ = http(origin, "GET", "/safety-hub/@me", token_a)
    assert status == 400 and safety["code"] == 40001, safety
    checks += 1

    appeal, _ = call("POST", "/auth/appeal", body={"login": email_a, "password": password_a})
    assert appeal["restricted"] is True and appeal["restriction"] == "suspended", appeal
    assert appeal["reason"] == "This account has an active minimum age violation.", appeal
    assert appeal["age_appeal_status"] == 5 and appeal["age_wallet_available"] is True and appeal["age_manual_available"] is True, appeal
    ticket = appeal["appeal_ticket"]
    opened, headers = call("POST", "/safety-hub/suspended/check-verification/v2", body={"token": ticket})
    assert opened == {"status": 5} and headers.get("Cache-Control") == "no-store", (opened, headers.get("Cache-Control"))
    assert headers.get("X-RateLimit-Bucket") == "age-appeal-status" and headers.get("X-RateLimit-Limit") == "12", dict(headers)

    missing, _ = wallet("/safety-hub/suspended/google-wallet/start", ticket, 404, origin_header=None)
    assert missing["message"] == "Wallet age verification unavailable", missing
    wrong, _ = wallet("/safety-hub/suspended/google-wallet/start", ticket, 404, origin_header="https://evil.test")
    assert wrong["message"] == "Wallet age verification unavailable", wrong
    forged, _ = wallet("/safety-hub/suspended/google-wallet/verify", ticket, 400, challenge="none")
    assert forged["message"].startswith("Could not verify"), forged
    assert violation_row(datasource, base) == "none|0"

    session, headers = wallet("/safety-hub/suspended/google-wallet/start", ticket, 200)
    assert session["protocol"] == "openid4vp-v1-signed" and session["data"]["request"].count(".") == 2, session
    assert headers.get("Cache-Control") == "no-store", headers.get("Cache-Control")
    assert headers.get("X-RateLimit-Bucket") == "age-wallet" and headers.get("X-RateLimit-Limit") == "12", dict(headers)
    payload = jwt_payload(session["data"]["request"])
    assert payload["nonce"] == session["challenge"] and payload["response_type"] == "vp_token", payload
    assert payload["response_mode"] == "dc_api.jwt" and payload["expected_origins"] == [WALLET_ORIGIN], payload
    assert payload["client_metadata"]["vp_formats_supported"]["mso_mdoc"]["issuerauth_alg_values"] == [-7], payload
    assert any(claim["path"][1] == "age_over_18" for claim in payload["dcql_query"]["credentials"][0]["claims"]), payload
    challenge_a = session["challenge"]
    tampered, _ = wallet("/safety-hub/suspended/google-wallet/verify", ticket, 400, challenge=challenge_a,
                         stub={"doc": "mdl", "age_over": True, "tamper": "issuer"})
    assert tampered["message"].startswith("Could not verify"), tampered
    assert violation_row(datasource, base) == "none|0" and age_column(datasource, user_a) == "set"

    session, _ = wallet("/safety-hub/suspended/google-wallet/start", ticket, 200)
    upheld, headers = wallet("/safety-hub/suspended/google-wallet/verify", ticket, 200, challenge=session["challenge"],
                             stub={"doc": "mdl", "age_over": False})
    assert upheld == {"status": 4} and headers.get("Cache-Control") == "no-store", upheld
    assert violation_row(datasource, base) == "none|1"
    status, who, _ = http(origin, "GET", "/auth/whoami", token_a)
    assert status == 400 and who["code"] == 40001, who
    checks += 1
    manual, review_headers = call("POST", "/safety-hub/suspended/request-verification/v2",
                                  body={"token": ticket, "user_input": "please review the wallet result"})
    assert manual == {"status": 1}, manual
    assert review_headers.get("X-RateLimit-Bucket") not in ("age-wallet", "age-appeal-status"), dict(review_headers)

    session, _ = wallet("/safety-hub/suspended/google-wallet/start", ticket, 200)
    digested, _ = wallet("/safety-hub/suspended/google-wallet/verify", ticket, 400, challenge=session["challenge"],
                         stub={"doc": "mdl", "age_over": True, "tamper": "digest"})
    assert digested["message"].startswith("Could not verify"), digested
    assert violation_row(datasource, base) == "1|1"

    appeal_b, _ = call("POST", "/auth/appeal", body={"login": email_b, "password": password_b})
    assert appeal_b["age_appeal_status"] == 5, appeal_b
    ticket_b = appeal_b["appeal_ticket"]
    session, _ = wallet("/safety-hub/suspended/google-wallet/start", ticket_b, 200)
    resolved, _ = wallet("/safety-hub/suspended/google-wallet/verify", ticket_b, 200, challenge=session["challenge"],
                         stub={"doc": "mdl", "birth_date": "1990-01-01"})
    assert resolved == {"status": 2}, resolved
    assert violation_row(datasource, base + 1) == "3|0" and age_column(datasource, user_b) == "null"
    assert call("GET", "/auth/whoami", token_b)[0]["id"] == str(user_b)
    standing, _ = call("GET", "/safety-hub/@me", token_b)
    assert standing["account_standing"]["state"] == 100, standing
    status, body, _ = http(origin, "POST", "/auth/login", body={"login": email_b, "password": password_b})
    assert status == 200 and body.get("token"), (status, body)
    checks += 1
    closed, _ = wallet("/safety-hub/suspended/google-wallet/verify", ticket_b, 404, challenge=session["challenge"],
                       stub={"doc": "mdl", "age_over": False})
    assert closed["message"] == "Wallet age verification unavailable", closed
    assert violation_row(datasource, base + 1) == "3|0"

    # The twelfth wallet post was the replay above. One more is the anonymous age-wallet ceiling.
    status, limited, limit_headers = http(origin, "POST", "/safety-hub/suspended/google-wallet/start",
                                          body={"token": ticket}, headers={"Origin": WALLET_ORIGIN})
    assert status == 429 and limited["message"] == "You are being rate limited." and limited["global"] is False, (status, limited, dict(limit_headers))
    assert limit_headers.get("X-RateLimit-Bucket") == "age-wallet", dict(limit_headers)
    checks += 1

    # check-verification/v2 is 12/60 on its own bucket. One call already succeeded above.
    for _ in range(11):
        missed, _ = call("POST", "/safety-hub/suspended/check-verification/v2", body={"token": "not-a-ticket"}, expected=404)
        assert missed["message"] == "Age review unavailable", missed
    status, limited, limit_headers = http(origin, "POST", "/safety-hub/suspended/check-verification/v2", body={"token": ticket})
    assert status == 429 and limited["message"] == "You are being rate limited." and limited["global"] is False, (status, limited)
    assert limit_headers.get("X-RateLimit-Bucket") == "age-appeal-status", dict(limit_headers)
    checks += 1

    # Compact remote credentials: a ticket minted before the restriction is refused at issuance,
    # and a credential minted while the account was open stops working once the restriction starts.
    wsurl = origin.replace("http:", "ws:") + "/remote-auth"

    def rsa_init(ws):
        key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
        der = key.public_key().public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)
        hello = json.loads(ws.recv(timeout=15))
        assert hello["op"] == "hello", hello
        ws.send(json.dumps({"op": "init", "encoded_public_key": base64.b64encode(der).decode()}))
        nonce_proof = json.loads(ws.recv(timeout=15))
        nonce = key.decrypt(base64.b64decode(nonce_proof["encrypted_nonce"]),
                             padding.OAEP(mgf=padding.MGF1(algorithm=hashes.SHA256()), algorithm=hashes.SHA256(), label=None))
        ws.send(json.dumps({"op": "nonce_proof", "nonce": b64url(nonce)}))
        ready = json.loads(ws.recv(timeout=15))
        assert ready["op"] == "pending_remote_init" and ready["fingerprint"], ready
        return key, ready["fingerprint"]

    def rsa_decrypt(key, ciphertext):
        return key.decrypt(base64.b64decode(ciphertext),
                            padding.OAEP(mgf=padding.MGF1(algorithm=hashes.SHA256()), algorithm=hashes.SHA256(), label=None))

    with connect(wsurl, compression=None) as ws:
        key, fingerprint = rsa_init(ws)
        started, _ = call("POST", "/users/@me/remote-auth", token_b, {"fingerprint": fingerprint})
        assert json.loads(ws.recv(timeout=15))["op"] == "pending_ticket"
        call("POST", "/users/@me/remote-auth/finish", token_b, {"handshake_token": started["handshake_token"]}, expected=204)
        login_frame = json.loads(ws.recv(timeout=15))
        assert login_frame["op"] == "pending_login" and login_frame["ticket"], login_frame
    sql(datasource, f"UPDATE dbo.users SET age_restricted_until = DATEADD(day, 30, SYSUTCDATETIME()) WHERE id = {user_b};")
    denied, _ = call("POST", "/users/@me/remote-auth/login", body={"ticket": login_frame["ticket"]}, expected=403)
    assert denied["message"] == "Account suspended" and denied["code"] == 403, denied
    status, who, _ = http(origin, "GET", "/auth/whoami", token_b)
    assert status == 400 and who["code"] == 40001, who
    checks += 1
    clear_age(datasource, user_b)
    assert call("GET", "/auth/whoami", token_b)[0]["id"] == str(user_b)

    with connect(wsurl, compression=None) as ws:
        key, fingerprint = rsa_init(ws)
        started, _ = call("POST", "/users/@me/remote-auth", token_b, {"fingerprint": fingerprint})
        assert json.loads(ws.recv(timeout=15))["op"] == "pending_ticket"
        call("POST", "/users/@me/remote-auth/finish", token_b, {"handshake_token": started["handshake_token"]}, expected=204)
        login_frame = json.loads(ws.recv(timeout=15))
    exchanged, _ = call("POST", "/users/@me/remote-auth/login", body={"ticket": login_frame["ticket"]})
    remote = rsa_decrypt(key, exchanged["encrypted_token"]).decode()
    assert call("GET", "/auth/whoami", remote)[0]["id"] == str(user_b)
    sql(datasource, f"UPDATE dbo.users SET age_restricted_until = DATEADD(day, 30, SYSUTCDATETIME()) WHERE id = {user_b};")
    status, who, _ = http(origin, "GET", "/auth/whoami", remote)
    assert status == 400 and who["code"] == 40001, who
    checks += 1

    print(f"PASS: {checks} age-wallet checks "
          f"(local mDL verify, underage flag, cleared restriction, rate buckets, compact token)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    directory = Path(r"D:\Users\Administrator\AppData\Local\SpacebarCheck") / ("age-" + instance)
    directory.mkdir(parents=True, exist_ok=True)
    try:
        run("sqllocaldb", "create", instance, "-s")
        try:
            folder = str(directory).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                "CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'" + folder + "\\data.mdf') "
                "LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'" + folder + "\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            write_p256(Path(directory) / "verifier.key", Path(directory) / "verifier.pem", "wallet-verifier")
            write_p256(Path(directory) / "issuer.key", Path(directory) / "issuer.pem", "wallet-issuer")
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__guild__autoJoin__enabled": "false",
                # Present so the origin gate can match, but the files are never read: verification is unimplemented.
                "Spacebar__register__dateOfBirth__minimum": "18",
                "Spacebar__GoogleWallet__Origin": WALLET_ORIGIN,
                "Spacebar__GoogleWallet__SigningKeyPath": str(Path(directory) / "verifier.key"),
                "Spacebar__GoogleWallet__CertificatesPath": str(Path(directory) / "verifier.pem"),
                "Spacebar__GoogleWallet__IssuerRootsPath": str(Path(directory) / "issuer.pem"),
                "Spacebar__GoogleWallet__LocalIssuerKeyPath": str(Path(directory) / "issuer.key"),
                "Spacebar__GoogleWallet__RpMetadata": "age",
                "Spacebar__GoogleWallet__LocalStub": "true",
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
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q", "ALTER DATABASE [SpacebarTest] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [SpacebarTest];"], check=False)
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)
    finally:
        import shutil
        shutil.rmtree(directory, ignore_errors=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))

