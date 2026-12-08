"""Email/phone verification, notification prefs, GDPR data-package (harvest) and applications/
developers "extra" surface (public/rpc, external-assets, proxy-tickets, embedded-activity-config,
activity-instances, widget-config family, per-user widget-data, application-command-index)
behavior contract, run end-to-end against a new, disposable SQL Server LocalDB instance and a
freshly-started native host, the same way smoke.py/web_push_contract.py drive their own instance.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance named
ZircordCheck<random> is created, migrated and torn down by this script alone. No sa password or
connection string is ever written to a source file; the one used here lives only in this
process's env.

A tiny single-session raw-socket SMTP stub stands in for a real mail relay (same idea as
web_push_contract.py's loopback HTTP catch-all for push delivery) so the PUT /users/@me/email ->
POST /users/@me/email/verify-code round trip can be exercised for real, including the mailed
6-digit code. Loopback HTTP stubs (stdlib http.server) capture the Mailgun, Mailjet, SendGrid and
SMS-webhook deliveries, with the provider selected per phase via dbo.config and each endpoint
pointed at its stub through the Spacebar__email__*__url / Spacebar__Sms__WebhookUrl overrides, so
each provider's method, path, auth, content type and body shape are asserted without any external
network or live credentials. The phone-verification success path additionally seeds a known code's
SHA-256 hash directly into dbo.phone_verifications via sqlcmd -- the same hash scheme
(SignedTicket/HashCode in EmailPhoneVerification.cs) computed here in Python -- which drives the
real verify/consume/token-issue code path independently of the webhook.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/accounts_apps_extra_contract.py
"""

import argparse
import base64
import hashlib
import io
import json
import os
import re
import socket
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import subprocess
import tempfile
import threading
import time
import zipfile
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.parse import parse_qs
from urllib.request import Request, urlopen
from uuid import uuid4

PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"

# A well-known minimal valid 1x1 transparent PNG, used only to exercise the widget-config asset
# upload's image-decoding path (MediaContent.Detect) with a real, tiny image.
PNG_1X1_B64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGBgAAAABQABpfZFQAAAAABJRU5ErkJggg=="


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
        content_type = response.headers.get("Content-Type", "")
        if raw and "application/json" in content_type:
            return response.status, json.loads(raw)
        return response.status, raw


class FakeSmtp:
    """A minimal single-command-at-a-time SMTP stub: replies 250 OK to everything except DATA
    (354, then captures until a lone '.' line) and QUIT. Good enough for System.Net.Mail.SmtpClient
    with no auth/TLS, which is exactly what AccountMailer is configured for in this test."""

    def __init__(self):
        self.sock = socket.socket()
        self.sock.bind(("127.0.0.1", 0))
        self.sock.listen(8)
        self.port = self.sock.getsockname()[1]
        self.messages = []
        self.lock = threading.Lock()
        self.accept_thread = threading.Thread(target=self._accept_loop, daemon=True)
        self.accept_thread.start()

    def _accept_loop(self):
        while True:
            try:
                conn, _ = self.sock.accept()
            except OSError:
                return
            threading.Thread(target=self._handle, args=(conn,), daemon=True).start()

    def _handle(self, conn):
        with conn:
            f = conn.makefile("rwb")
            conn.sendall(b"220 fake.smtp ready\r\n")
            data_lines, in_data = [], False
            while True:
                line = f.readline()
                if not line:
                    return
                text = line.decode(errors="replace").rstrip("\r\n")
                if in_data:
                    if text == ".":
                        in_data = False
                        with self.lock:
                            self.messages.append("\n".join(data_lines))
                        data_lines = []
                        conn.sendall(b"250 OK\r\n")
                        continue
                    data_lines.append(text)
                    continue
                upper = text.upper()
                if upper.startswith("DATA"):
                    in_data = True
                    conn.sendall(b"354 send\r\n")
                elif upper.startswith("QUIT"):
                    conn.sendall(b"221 bye\r\n")
                    return
                else:
                    conn.sendall(b"250 OK\r\n")

    def stop(self):
        try:
            self.sock.close()
        except OSError:
            pass

    def latest_code(self):
        with self.lock:
            for message in reversed(self.messages):
                match = re.search(r"verification code is (\d{6})", message)
                if match:
                    return match.group(1)
        return None


def make_stub():
    """A tiny ThreadingHTTPServer that records every request and replies 200. Used for the
    Mailgun/Mailjet/SendGrid/SMS-webhook local stubs."""
    received = []
    lock = threading.Lock()

    class Handler(BaseHTTPRequestHandler):
        def _read_body(self):
            # HttpClient's PostAsJsonAsync streams a chunked body; drain it fully before replying,
            # otherwise the client can see the connection close mid-write as a failed request.
            if "chunked" in (self.headers.get("Transfer-Encoding") or "").lower():
                chunks = []
                while True:
                    size = int(self.rfile.readline().split(b";")[0].strip() or b"0", 16)
                    if size == 0:
                        self.rfile.readline()
                        return b"".join(chunks)
                    chunks.append(self.rfile.read(size))
                    self.rfile.read(2)
            length = int(self.headers.get("Content-Length") or 0)
            return self.rfile.read(length) if length else b""

        def _handle(self, method):
            body = self._read_body()
            with lock:
                received.append({"method": method, "path": self.path,
                                 "headers": {k: v for k, v in self.headers.items()}, "body": body})
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", "2")
            self.end_headers()
            self.wfile.write(b"{}")

        def do_GET(self):
            self._handle("GET")

        def do_POST(self):
            self._handle("POST")

        def do_PUT(self):
            self._handle("PUT")

        def log_message(self, *args):
            pass

    listener = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=listener.serve_forever, daemon=True)
    thread.start()

    def stop():
        listener.shutdown()
        thread.join(timeout=5)
        try:
            listener.server_close()
        except OSError:
            pass

    return listener.server_address[1], received, lock, stop


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                    stdout=log, stderr=subprocess.STDOUT)
        try:
            # Generous deadline: EF Core's one-time model build plus heavy concurrent build/test
            # load from sibling subagents sharing this machine (see web_push_contract.py's own note).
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


def register(origin, label, password=None):
    name = "Extra" + label + uuid4().hex[:8]
    status, result = http(origin, "POST", "/auth/register",
                           body={"username": name, "email": name.lower() + "@example.org",
                                 "password": password or "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
    assert status == 200, (status, result)
    token = result["token"]
    status, who = http(origin, "GET", "/auth/whoami", token)
    assert status == 200, (status, who)
    return token, who["id"], name.lower() + "@example.org"


def hash_code(purpose, subject, code):
    """Must match EmailPhoneVerification.cs's HashCode(purpose, subject, code)."""
    return hashlib.sha256(f"{purpose}\x01{subject}\x01{code}".encode("utf-8")).digest()


def phase_email(origin, smtp):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    password = "Test!9" + uuid4().hex
    token, user_id, _email = register(origin, "Mail", password)
    call("PUT", "/users/@me/email", token, expected=204)

    deadline = time.monotonic() + 20
    code = None
    while time.monotonic() < deadline:
        code = smtp.latest_code()
        if code:
            break
        time.sleep(0.25)
    assert code, "PUT /users/@me/email did not deliver a 6-digit code through the fake SMTP relay"

    # Wrong code first: rejected, and does not consume/invalidate the real one.
    bad = call("POST", "/users/@me/email/verify-code", token, {"code": "000001" if code == "000000" else "000000"}, expected=400)
    assert bad["errors"]["code"]["_errors"][0]["code"] == "INVALID_EMAIL_VERIFICATION_CODE", bad

    good = call("POST", "/users/@me/email/verify-code", token, {"code": code})
    assert isinstance(good.get("token"), str) and good["token"], good

    # The code is single-use: replaying it now fails (row was deleted on success).
    replay = call("POST", "/users/@me/email/verify-code", token, {"code": code}, expected=400)
    assert replay["errors"]["code"]["_errors"][0]["code"] == "INVALID_EMAIL_VERIFICATION_CODE", replay
    change = {"password": password, "email": "new-" + _email, "email_token": good["token"]}
    call("PATCH", "/users/@me", token, {**change, "password": "wrong"}, expected=400)
    call("PATCH", "/users/@me", token, change)
    call("PATCH", "/users/@me", token, {**change, "email": _email}, expected=400)

    # PATCH /users/@me/email-settings: per-category prefs persist and round-trip.
    settings = call("PATCH", "/users/@me/email-settings", token, {"settings": {"categories": {"tips": True, "unknown_category": True}}})
    assert settings["initialized"] is True, settings
    assert settings["categories"]["tips"] is True, settings
    assert settings["categories"]["social"] is True and settings["categories"]["communication"] is True, settings
    assert "unknown_category" not in settings["categories"], settings
    again = call("PATCH", "/users/@me/email-settings", token, {"settings": {"categories": {"social": False}}})
    assert again["categories"]["social"] is False and again["categories"]["tips"] is True, again
    assert call("GET", "/users/@me/email-settings", token) == again

    print(f"PASS: {checks} email verification + email-settings HTTP checks (real SMTP-delivered code round trip)")
    return token, user_id


def phase_phone(origin, datasource, sms_received, sms_lock):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    password = "Test!9" + uuid4().hex
    token, user_id, _email = register(origin, "Phone", password)
    phone = "+15555" + uuid4().hex[:6].translate(str.maketrans("abcdef", "012345"))

    # POST /users/@me/phone with {phone}: queues a code (no SMS gateway wired in -- see file header
    # -- so this only exercises enqueue/storage, not delivery).
    call("POST", "/users/@me/phone", token, {"phone": phone}, expected=204)
    # POST /phone-verifications/resend: same send path, independently reachable.
    call("POST", "/phone-verifications/resend", token, {"phone": phone}, expected=204)

    deadline = time.monotonic() + 20
    while time.monotonic() < deadline:
        with sms_lock:
            if sms_received:
                break
        time.sleep(0.25)
    with sms_lock:
        assert sms_received, "SMS webhook: no request captured"
        sms_req = sms_received[-1]
    sms_headers = {k.lower(): v for k, v in sms_req["headers"].items()}
    assert sms_req["method"] == "POST", sms_req
    assert sms_req["path"] == "/", sms_req["path"]
    assert "application/json" in sms_headers.get("content-type", ""), sms_headers.get("content-type")
    assert "authorization" not in sms_headers, sms_headers.get("authorization")
    sms_body = json.loads(sms_req["body"])
    assert sms_body.get("phone") == phone, sms_body
    assert isinstance(sms_body.get("code"), str) and len(sms_body["code"]) == 6, sms_body
    checks += 1

    # Seed a KNOWN code's hash directly (same scheme as HashCode in EmailPhoneVerification.cs) so
    # the real verify/consume/token-issue path can be driven without a live SMS gateway.
    known_code = "246813"
    digest = hash_code("phone", phone, known_code).hex()
    run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-Q",
        f"UPDATE dbo.phone_verifications SET code_hash=0x{digest}, expires_at=DATEADD(MINUTE,10,SYSUTCDATETIME()), attempts=0 WHERE phone=N'{phone}';")

    # POST /phone-verifications/verify is reachable with NO Authorization header at all (optional
    # auth, matching upstream): wrong code first, then the real one.
    bad = call("POST", "/phone-verifications/verify", None, {"phone": phone, "code": "000000"}, expected=400)
    assert bad["errors"]["code"]["_errors"][0]["code"] == "INVALID_PHONE_VERIFICATION_CODE", bad
    good = call("POST", "/phone-verifications/verify", None, {"phone": phone, "code": known_code})
    assert isinstance(good.get("token"), str) and good["token"], good

    call("POST", "/phone-verifications/verify", None, {"phone": phone, "code": known_code}, expected=400)

    # DELETE /users/@me/phone requires the account password (no password hash on this test account
    # creation path doesn't apply here -- registration always sets one), using an obviously-wrong
    # password is rejected.
    call("DELETE", "/users/@me/phone", token, {"password": "definitely-wrong"}, expected=400)
    other, _, _ = register(origin, "PhoneOther", password)
    link = {"phone_token": good["token"], "password": password}
    call("POST", "/users/@me/phone", other, link, expected=400)
    call("POST", "/users/@me/phone", token, link, expected=204)
    call("DELETE", "/users/@me/phone", token, {"password": password}, expected=204)

    print(f"PASS: {checks} phone verification HTTP checks (seeded-hash verify path + optional-auth reachability)")
    return token, user_id


def phase_notifications(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    token, user_id, _email = register(origin, "Notif")

    base = call("GET", "/users/@me/notification-settings", token)
    assert base == {"flags": 0}, base
    call("PATCH", "/users/@me/notification-settings", token, {"flags": -1}, expected=400)
    masked = call("PATCH", "/users/@me/notification-settings", token, {"flags": 255})
    assert masked == {"flags": 48}, masked  # 255 & (16|32) == 48
    persisted = call("GET", "/users/@me/notification-settings", token)
    assert persisted == {"flags": 48}, persisted

    empty = call("GET", "/users/@me/notification-center/items", token)
    assert empty == {"limit": 20, "items": [], "cursor": None, "has_more": False}, empty

    ids = []
    for i in range(3):
        row_id = 900000000000000000 + uuid4().int % 1000000
        ids.append(row_id)
        run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-Q",
            "INSERT INTO dbo.notification_center_items (id,user_id,type,body) VALUES "
            f"({row_id},{user_id},N'test',JSON_OBJECT('n':{i}));")
        time.sleep(0.01)

    page1 = call("GET", "/users/@me/notification-center/items?limit=2", token)
    assert len(page1["items"]) == 2 and page1["has_more"] is True and page1["cursor"], page1
    page2 = call("GET", f"/users/@me/notification-center/items?limit=2&cursor={page1['cursor']}", token)
    assert len(page2["items"]) == 1 and page2["has_more"] is False, page2
    all_ids = {item["id"] for item in page1["items"] + page2["items"]}
    assert all_ids == {str(i) for i in ids}, (all_ids, ids)

    print(f"PASS: {checks} notification-settings + notification-center HTTP checks (real persisted flags + real keyset pagination)")


def phase_harvest(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    token, user_id, _email = register(origin, "Harvest")
    assert http(origin, "GET", "/users/@me/harvest", token)[0] == 204
    checks += 1

    created = call("POST", "/users/@me/harvest", token, {"backends": ["Account"]})
    assert created["status"] == "pending" and created["backends"] == ["Account"] and created["download_url"] is None, created

    deadline = time.monotonic() + 20
    polled = None
    while time.monotonic() < deadline:
        polled = call("GET", "/users/@me/harvest", token)
        if polled["status"] == "completed":
            break
        time.sleep(0.5)
    assert polled and polled["status"] == "completed" and polled["download_url"], polled

    # A second enqueue while one is pending is rejected (real "already pending" gate, not a stub).
    # The small export can complete before a second HTTP round trip, so seed the pending row directly
    # after the first job finished and remove it again once the gate has been observed.
    run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-Q",
        f"SET QUOTED_IDENTIFIER ON; INSERT INTO dbo.harvest_jobs (id,user_id,status,backends) SELECT MAX(id)+1,{user_id},'pending',N'[]' FROM dbo.harvest_jobs;")
    try:
        status, _ = http(origin, "POST", "/users/@me/harvest", token, {})
        assert status == 400, status
        checks += 1
    finally:
        run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-Q",
            f"SET QUOTED_IDENTIFIER ON; DELETE FROM dbo.harvest_jobs WHERE user_id={user_id} AND status='pending';")

    # After completion, a new request is accepted again (no longer "pending").
    second = call("POST", "/users/@me/harvest", token, {"backends": ["Account"]})
    assert second["status"] == "pending", second

    download_path = polled["download_url"].split("/data-packages/", 1)[1]
    status, raw = http(origin, "GET", "/data-packages/" + download_path)
    assert status == 200, status
    checks += 1
    archive = zipfile.ZipFile(io.BytesIO(raw))
    names = archive.namelist()
    assert "README.txt" in names and "Account/user.json" in names, names
    account = json.loads(archive.read("Account/user.json"))
    assert account["email"] == _email, account

    status, _ = http(origin, "GET", "/data-packages/not-a-real-token")
    assert status == 404, status
    checks += 1

    print(f"PASS: {checks} GDPR data-package HTTP checks (real pending->completed lifecycle + real downloaded zip contents)")


def phase_applications(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result.get("code") if isinstance(result, dict) else result)
        checks += 1
        return result

    owner, owner_id, _ = register(origin, "AppOwner")
    other, other_id, _ = register(origin, "AppOther")

    app = call("POST", "/applications", owner, {"name": "Extra-App-" + uuid4().hex[:8]})
    app_id = app["id"]

    public = call("GET", f"/applications/{app_id}/public", other)
    assert public["id"] == app_id and "owner_id" not in public and "bot_user_id" not in public, public
    rpc = call("GET", f"/applications/{app_id}/rpc", other)
    assert rpc["rpc_origins"] == [], rpc

    assets = call("POST", f"/applications/{app_id}/external-assets", owner, {"urls": ["https://example.com/a.png"]})
    assert assets[0]["url"] == "https://example.com/a.png" and assets[0]["external_asset_path"].startswith("external/"), assets
    call("POST", f"/applications/{app_id}/external-assets", owner, {"urls": ["ftp://bad.example"]}, expected=400)

    call("POST", f"/applications/{app_id}/proxy-tickets", other, {}, expected=404)
    run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-Q",
        f"INSERT dbo.embedded_activities (application_id) VALUES ({app_id});")
    ticket = call("POST", f"/applications/{app_id}/proxy-tickets", other, {})
    assert isinstance(ticket.get("ticket"), str) and "." in ticket["ticket"], ticket

    defaults = call("GET", f"/applications/{app_id}/embedded-activity-config", owner)
    assert {k: defaults[k] for k in ("supported_platforms", "default_orientation_lock_state", "tablet_default_orientation_lock_state", "requires_age_gate", "activity_preview_video_asset_id")} == {"supported_platforms": ["web"], "default_orientation_lock_state": 1,
                         "tablet_default_orientation_lock_state": 1, "requires_age_gate": False,
                         "activity_preview_video_asset_id": None}, defaults
    updated = call("PATCH", f"/applications/{app_id}/embedded-activity-config", owner,
                   {"supported_platforms": ["web", "ios", "web"], "requires_age_gate": True})
    assert sorted(updated["supported_platforms"]) == ["ios", "web"] and updated["requires_age_gate"] is True, updated
    persisted = call("GET", f"/applications/{app_id}/embedded-activity-config", owner)
    assert persisted["requires_age_gate"] is True, persisted
    call("PATCH", f"/applications/{app_id}/embedded-activity-config", owner, {"supported_platforms": ["not-a-platform"]}, expected=400)
    call("GET", f"/applications/{app_id}/embedded-activity-config", other, expected=400)  # AppDenied (owner-only)

    bot = call("POST", f"/applications/{app_id}/bot", owner, {})["token"]
    call("GET", f"/applications/{app_id}/activity-instances/does-not-exist", "Bot " + bot, expected=404)
    call("GET", f"/applications/{app_id}/activity-instances/does-not-exist", other, expected=403)

    empty_widget = call("GET", f"/applications/{app_id}/widget-config", owner)
    assert empty_widget == {"config": None, "public": False}, empty_widget
    put_result = call("PUT", f"/applications/{app_id}/widget-config", owner, {"surfaces": {"profile": {}}, "public": True})
    assert put_result["public"] is True and put_result["config"]["surfaces"] == {"profile": {}}, put_result

    asset = call("POST", f"/applications/{app_id}/widget-config/assets", owner, {"image": "data:image/png;base64," + PNG_1X1_B64}, expected=201)
    assert asset["width"] == 1 and asset["height"] == 1 and asset["asset_id"], asset

    configs_plural = call("GET", f"/applications/{app_id}/widget-configs", other)
    assert len(configs_plural) == 1 and configs_plural[0]["application_id"] == app_id, configs_plural
    call("POST", f"/applications/{app_id}/widget/refresh", other, expected=204)

    call("DELETE", f"/applications/{app_id}/widget-config", owner, expected=204)
    after_delete = call("GET", f"/applications/{app_id}/widget-config", owner)
    assert after_delete["config"] is None, after_delete
    empty_plural = call("GET", f"/applications/{app_id}/widget-configs", other)
    assert empty_plural == [], empty_plural

    wd = call("PUT", f"/applications/{app_id}/users/@me/widget-data", owner, {"username": "Alice", "data": {"level": "5"}})
    assert wd["username"] == "Alice" and wd["data"] == {"level": "5"}, wd
    merged = call("PATCH", f"/applications/{app_id}/users/@me/widget-data", owner, {"data": {"rank": "gold", "level": None}})
    assert merged["data"] == {"rank": "gold"}, merged
    call("GET", f"/applications/{app_id}/users/@me/widget-data", other, expected=400)  # AppDenied (owner-or-bot)
    call("DELETE", f"/applications/{app_id}/users/@me/widget-data", owner, expected=204)
    cleared = call("GET", f"/applications/{app_id}/users/@me/widget-data", owner)
    assert cleared["data"] == {} and cleared["username"] is None, cleared

    own_index = call("GET", "/users/@me/application-command-index", owner)
    assert own_index["applications"] == [] and own_index["application_commands"] == [], own_index

    dm = call("POST", "/users/@me/channels", owner, {"recipients": [other_id]})["id"]
    run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-Q",
        f"INSERT dbo.activity_instances (id,application_id,channel_id) VALUES (123,{app_id},{dm}); "
        f"INSERT dbo.activity_instance_participants(id,instance_id,user_id,session_id,joined_at) VALUES (124,123,{owner_id},'test',SYSUTCDATETIME());")
    instance = call("GET", f"/applications/{app_id}/activity-instances/i-123-pc-{dm}", "Bot " + bot)
    assert instance["users"] == [owner_id] and instance["instance_id"] == f"i-123-pc-{dm}", instance
    channel_index = call("GET", f"/channels/{dm}/application-command-index", owner)
    assert channel_index["application_commands"] == [], channel_index
    third, third_id, _ = register(origin, "AppThird")
    call("GET", f"/channels/{dm}/application-command-index", third, expected=404)

    guild = call("POST", "/guilds", owner, {"name": "Extra-Guild-" + uuid4().hex[:8]}, expected=201)
    call("GET", f"/guilds/{guild['id']}/application-commands/{app_id}", owner, expected=404)
    call("GET", f"/guilds/{guild['id']}/application-commands/{app_id}", other, expected=403)

    print(f"PASS: {checks} applications/developers extra-surface HTTP checks (public/rpc/external-assets/proxy-tickets/"
          "embedded-activity-config/activity-instances/widget-config family/widget-data/command-index)")


def seed_provider(datasource, provider):
    # dbo.config values hold JSON, so the provider must be stored quoted ('"mailgun"'). Build the
    # quotes with CHAR(34): a literal double quote in the sqlcmd -Q argument is mangled by the
    # Windows command-line parser before sqlcmd ever sees it.
    quoted = "CHAR(34)+N'" + provider + "'+CHAR(34)"
    run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-b", "-Q",
        "MERGE dbo.config AS t USING (SELECT N'email_provider' AS [key]) AS s ON t.[key]=s.[key] "
        "WHEN MATCHED THEN UPDATE SET [value]=" + quoted + " "
        "WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (N'email_provider', " + quoted + ");")


def phase_http_email(origin, datasource, provider, received, lock):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    seed_provider(datasource, provider)

    token, user_id, email = register(origin, provider.capitalize()[:6])
    # Registration may itself mail a welcome message; only the explicit verification request
    # below is under test. Clear after registering so the captured request is unambiguous.
    with lock:
        received.clear()
    call("PUT", "/users/@me/email", token, expected=204)

    deadline = time.monotonic() + 20
    req = None
    while time.monotonic() < deadline:
        with lock:
            if received:
                req = received[-1]
                break
        time.sleep(0.25)
    assert req is not None, provider + ": no HTTP request captured"
    headers = {k.lower(): v for k, v in req["headers"].items()}
    assert req["method"] == "POST", req

    if provider == "mailgun":
        assert req["path"] == "/v3/mg.example/messages", req["path"]
        assert headers.get("authorization") == "Basic " + base64.b64encode(b"api:mg-key").decode(), headers.get("authorization")
        assert headers.get("content-type", "").startswith("application/x-www-form-urlencoded"), headers.get("content-type")
        form = parse_qs(req["body"].decode("utf-8"))
        assert form["from"] == ["test@example.org"] and form["to"] == [email], form
        assert form["subject"] and form["text"], form
        text = form["text"][0]
    elif provider == "mailjet":
        assert req["path"] == "/v3.1/send", req["path"]
        assert headers.get("authorization") == "Basic " + base64.b64encode(b"mj-key:mj-secret").decode(), headers.get("authorization")
        assert "application/json" in headers.get("content-type", ""), headers.get("content-type")
        message = json.loads(req["body"])["Messages"][0]
        assert message["From"]["Email"] == "test@example.org" and message["To"][0]["Email"] == email, message
        assert message["Subject"] and message["TextPart"], message
        text = message["TextPart"]
    elif provider == "sendgrid":
        assert req["path"] == "/v3/mail/send", req["path"]
        assert headers.get("authorization") == "Bearer sg-key", headers.get("authorization")
        assert "application/json" in headers.get("content-type", ""), headers.get("content-type")
        data = json.loads(req["body"])
        assert data["personalizations"][0]["to"][0]["email"] == email, data
        assert data["from"]["email"] == "test@example.org" and data["subject"], data
        text = next(part["value"] for part in data["content"] if part["type"] == "text/plain")
    else:
        raise AssertionError("unknown provider " + provider)

    match = re.search(r"verification code is ([0-9]{6})", text)
    assert match, (provider, text)
    good = call("POST", "/users/@me/email/verify-code", token, {"code": match.group(1)})
    assert isinstance(good.get("token"), str) and good["token"], good

    print(f"PASS: {checks} {provider} HTTP email checks (local stub)")
    return token, user_id


def main(dll):
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    smtp = FakeSmtp()
    mg_port, mg_received, mg_lock, mg_stop = make_stub()
    mj_port, mj_received, mj_lock, mj_stop = make_stub()
    sg_port, sg_received, sg_lock, sg_stop = make_stub()
    sms_port, sms_received, sms_lock, sms_stop = make_stub()
    try:
        with tempfile.TemporaryDirectory(prefix="spacebar-accounts-apps-extra-", dir=r"D:\Users\Administrator\AppData\Local\Temp\opencode") as directory:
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
                base_env.update({
                    "Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                    "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                    "Spacebar__email__smtp__host": "127.0.0.1",
                    "Spacebar__email__smtp__port": str(smtp.port),
                    "Spacebar__email__smtp__starttls": "false",
                    "Spacebar__email__senderAddress": "test@example.org",
                    "Spacebar__email__mailgun__apiKey": "mg-key",
                    "Spacebar__email__mailgun__domain": "mg.example",
                    "Spacebar__email__mailgun__url": "http://127.0.0.1:" + str(mg_port),
                    "Spacebar__email__mailjet__apiKey": "mj-key",
                    "Spacebar__email__mailjet__apiSecret": "mj-secret",
                    "Spacebar__email__mailjet__url": "http://127.0.0.1:" + str(mj_port) + "/v3.1/send",
                    "Spacebar__email__sendgrid__apiKey": "sg-key",
                    "Spacebar__email__sendgrid__url": "http://127.0.0.1:" + str(sg_port) + "/v3/mail/send",
                    "Spacebar__Sms__WebhookUrl": "http://127.0.0.1:" + str(sms_port) + "/",

                    # Not the rate-limit contract; keep the fixture's many writes unthrottled.
                    "Spacebar__Limits__Rate__Enabled": "false",
                })
                run("dotnet", str(dll), "--migrate", env=base_env, cwd=directory)
                seed_provider(datasource, "smtp")

                with server(dll, base_env, directory, origin):
                    phase_email(origin, smtp)
                    phase_phone(origin, datasource, sms_received, sms_lock)
                    phase_http_email(origin, datasource, "mailgun", mg_received, mg_lock)
                    phase_http_email(origin, datasource, "mailjet", mj_received, mj_lock)
                    phase_http_email(origin, datasource, "sendgrid", sg_received, sg_lock)
                    phase_notifications(origin, datasource)
                    phase_harvest(origin, datasource)
                    phase_applications(origin, datasource)
            finally:
                subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
                run("sqllocaldb", "delete", instance)
    finally:
        smtp.stop()
        for _stop in (mg_stop, mj_stop, sg_stop, sms_stop):
            _stop()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
