"""Admin users-admin / instance-invites / experiments / settings behavior contract, run
end-to-end against a new, disposable SQL Server LocalDB instance and a freshly-started
native host, the same way smoke.py and join_requests_contract.py drive their own instance.

Covers: /api/admin/users/{id}/sessions(+logout), password-reset, violations CRUD, mfa
delete, badge-overrides, pride-badges, staff-roles PUT, widgets, invites(+disable-branch),
customization-audit; /api/admin/instance-invites CRUD + revoke; /api/admin/experiments
(GET/PUT catalog + rollout + rollout/:name/users); /api/admin/settings GET/PATCH.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance
named SpacebarCheck<random> is created, migrated and torn down by this script alone. No sa
password or connection string is ever written to a source file.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/admin_users_config_contract.py
"""

import argparse
from contextlib import contextmanager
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

from accounts_apps_extra_contract import FakeSmtp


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
            try:
                yield
            except AssertionError:
                log.seek(0)
                for line in log.read().decode(errors="replace").splitlines():
                    if "Exception:" in line or "Exception (" in line or "at Spacebar.Server.AdminUsersAndConfig" in line:
                        print(line)
                raise
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def sql(datasource, query):
    subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query], check=True)


def scalar(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W",
                             "-Q", "SET NOCOUNT ON;\n" + query], capture_output=True, text=True, check=True)
    return result.stdout.strip()


def rollout_bucket(name, user_id):
    data = f"{name}:{user_id}".encode("ascii")
    mask = 0xffffffff
    def rot(value, count):
        return ((value << count) | (value >> (32 - count))) & mask
    def mix(word):
        return (rot(word * 0xcc9e2d51 & mask, 15) * 0x1b873593) & mask
    h = 0
    end = len(data) // 4 * 4
    for offset in range(0, end, 4):
        h ^= mix(int.from_bytes(data[offset:offset+4], "little"))
        h = (rot(h, 13) * 5 + 0xe6546b64) & mask
    h ^= mix(int.from_bytes(data[end:], "little")) ^ len(data)
    h = ((h ^ (h >> 16)) * 0x85ebca6b) & mask
    h = ((h ^ (h >> 13)) * 0xc2b2ae35) & mask
    return (h ^ (h >> 16)) % 10000


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result if isinstance(result, dict) else result)
        checks += 1
        return result

    def register(label, email=True):
        name = "Auc" + label + uuid4().hex[:8]
        body = {"username": name, "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True}
        if email:
            body["email"] = name.lower() + "@example.org"
        result = call("POST", "/auth/register", body=body)
        token = result["token"]
        who = call("GET", "/auth/whoami", token)
        return token, who["id"], body.get("email")

    admin_token, admin_id, _ = register("Admin")
    target_token, target_id, target_email = register("Target")
    outsider_token, outsider_id, _ = register("Outsider")

    # No HTTP path grants OPERATOR; seed it directly like join_requests_contract.py seeds guild
    # features for state with no HTTP path.
    sql(datasource, f"UPDATE dbo.users SET rights = 1 WHERE id = {admin_id};")

    # --- rights enforcement: a non-operator, non-staff user is refused ---
    call("GET", f"/admin/users/{target_id}/sessions", outsider_token, expected=403)

    # --- sessions + logout ---
    sessions = call("GET", f"/admin/users/{target_id}/sessions", admin_token)
    assert isinstance(sessions, list) and len(sessions) >= 1, sessions
    # E2EE-04: only a short fingerprint of the persisted IP hash is exposed, never a second copy.
    for session in sessions:
        assert "last_seen_ip_fingerprint" in session, session
        fingerprint = session["last_seen_ip_fingerprint"]
        assert fingerprint is None or (len(fingerprint) == 10 and session["last_seen_ip"] and fingerprint != session["last_seen_ip"]), session
    # A live E2EE device bound to the target's session: ending the session must revoke it
    # (upstream sessions/index.ts calls revokeStaleE2eeDevices after deleting sessions).
    logout_device = "dev-logout-" + uuid4().hex[:12]
    sql(datasource, "SET NOCOUNT ON; "
        f"INSERT dbo.e2ee_devices (id,user_id,session_id,signing_key,status,prekey_id,prekey_public,prekey_signature,prekey_updated_at) "
        f"SELECT TOP (1) N'{logout_device}',{target_id},session_id,N'contract',N'active',1,N'contract',N'contract',SYSUTCDATETIME() "
        f"FROM dbo.sessions WHERE user_id={target_id};")
    call("POST", f"/admin/users/{target_id}/sessions/logout", admin_token, {"session_ids": []}, expected=204)
    call("GET", "/auth/whoami", target_token)
    call("POST", f"/admin/users/{target_id}/sessions/logout", admin_token, {}, expected=204)
    sessions_after = call("GET", f"/admin/users/{target_id}/sessions", admin_token)
    assert sessions_after == [], sessions_after
    sql(datasource, f"IF NOT EXISTS (SELECT 1 FROM dbo.e2ee_devices WHERE id=N'{logout_device}' AND status=N'revoked') "
        "THROW 51000, 'E2EE device was not revoked on admin session logout', 1;")
    # The revoked session's bearer token stops authenticating (valid_tokens_since bumped).
    assert call("GET", "/auth/whoami", target_token, expected=400)["code"] == 40001

    # --- password reset: genuinely redeemable via POST /auth/reset ---
    # password-reset.ts revokeSessions: an admin reset with revoke_sessions revokes stale E2EE devices too.
    admin_reset_device = "dev-admin-reset-" + uuid4().hex[:12]
    sql(datasource, "SET NOCOUNT ON; "
        f"INSERT dbo.e2ee_devices (id,user_id,signing_key,status,prekey_id,prekey_public,prekey_signature,prekey_updated_at) "
        f"VALUES (N'{admin_reset_device}',{target_id},N'contract',N'active',1,N'contract',N'contract',SYSUTCDATETIME());")
    reset = call("POST", f"/admin/users/{target_id}/password-reset", admin_token, {"send_email": True, "revoke_sessions": True})
    assert reset["email_available"] and reset["emailed"] and reset["expires_in"] == 3600 and "#token=" in reset["link"]
    sql(datasource, f"IF NOT EXISTS (SELECT 1 FROM dbo.e2ee_devices WHERE id=N'{admin_reset_device}' AND status=N'revoked') "
        "THROW 51000, 'E2EE device was not revoked on admin password reset', 1;")
    reset_token = reset["link"].split("#token=", 1)[1]
    new_password = "Reset!9" + uuid4().hex
    reset_device = "dev-reset-" + uuid4().hex[:12]
    sql(datasource, "SET NOCOUNT ON; "
        f"INSERT dbo.e2ee_devices (id,user_id,signing_key,status,prekey_id,prekey_public,prekey_signature,prekey_updated_at) "
        f"VALUES (N'{reset_device}',{target_id},N'contract',N'active',1,N'contract',N'contract',SYSUTCDATETIME());")
    redeemed = call("POST", "/auth/reset", body={"token": reset_token, "password": new_password})
    sql(datasource, f"IF NOT EXISTS (SELECT 1 FROM dbo.e2ee_devices WHERE id=N'{reset_device}' AND status=N'revoked') "
        "THROW 51000, 'E2EE device was not revoked on password reset', 1;")
    assert redeemed.get("login_required") or redeemed.get("token"), redeemed
    logged_in = call("POST", "/auth/login", body={"login": target_email, "password": new_password})
    assert logged_in.get("token"), logged_in
    target_token = logged_in["token"]

    # --- admin PATCH SUSPENDED standing ends sessions (users/#user_id/index.ts:277,283) ---
    standing_token, standing_id, _ = register("Suspended")
    assert scalar(datasource, f"SELECT COUNT(*) FROM dbo.sessions WHERE user_id={standing_id};") != "0"
    suspended = call("PATCH", f"/admin/users/{standing_id}", admin_token, {"account_standing": 500})
    assert suspended["account_standing"] == 500, suspended
    assert scalar(datasource, f"SELECT COUNT(*) FROM dbo.sessions WHERE user_id={standing_id};") == "0"

    # --- violations CRUD + account standing ---
    standing0 = call("GET", f"/admin/users/{target_id}/violations", admin_token)
    assert standing0["standing"]["state"] == 100 and standing0["violations"] == [], standing0
    created = call("POST", f"/admin/users/{target_id}/violations", admin_token,
                   {"classification_type": 3030, "description": "Spam contract test", "expires_in_days": 30}, expected=201)
    assert created["standing"]["state"] == 200 and len(created["violations"]) == 1, created
    violation_id = created["violations"][0]["id"]
    assert created["violations"][0]["active"] is True and created["violations"][0]["permanent"] is False
    far_future = "2099-01-01T00:00:00Z"
    patched = call("PATCH", f"/admin/users/{target_id}/violations/{violation_id}", admin_token, {"expires_at": far_future})
    assert patched["violations"][0]["expires_at"].startswith("2099-01-01"), patched
    deleted = call("DELETE", f"/admin/users/{target_id}/violations/{violation_id}", admin_token)
    assert deleted["standing"]["state"] == 100 and deleted["violations"] == [], deleted
    # Acting on your own violations is refused regardless of rights.
    call("POST", f"/admin/users/{admin_id}/violations", admin_token,
         {"classification_type": 1, "description": "self"}, expected=201)
    own_violation_id = call("GET", f"/admin/users/{admin_id}/violations", admin_token)["violations"][0]["id"]
    call("DELETE", f"/admin/users/{admin_id}/violations/{own_violation_id}", admin_token, expected=403)

    # --- mfa delete ---
    call("DELETE", f"/admin/users/{target_id}/mfa", admin_token, expected=204)

    # --- badge overrides ---
    overridden = call("PATCH", f"/admin/users/{target_id}/badge-overrides", admin_token, {"levels": {"1": 5}})
    assert overridden["overrides"]["levels"]["1"] == 5, overridden
    fetched_overrides = call("GET", f"/admin/users/{target_id}/badge-overrides", admin_token)
    assert fetched_overrides["overrides"]["levels"]["1"] == 5, fetched_overrides
    call("PATCH", f"/admin/users/{target_id}/badge-overrides", admin_token, {"levels": {"99": 1}}, expected=400)

    # --- pride badges ---
    pride = call("PATCH", f"/admin/users/{target_id}/pride-badges", admin_token, {"flags": ["rainbow", "bisexual"]})
    assert set(pride["flags"]) == {"rainbow", "bisexual"} and len(pride["catalog"]) > 50, pride
    fetched_pride = call("GET", f"/admin/users/{target_id}/pride-badges", admin_token)
    assert set(fetched_pride["flags"]) == {"rainbow", "bisexual"}, fetched_pride
    call("PATCH", f"/admin/users/{target_id}/pride-badges", admin_token, {"flags": ["not-a-real-flag"]}, expected=400)

    # --- staff roles PUT (role 4 = seeded "Read-only audit", no OPERATOR) ---
    put_roles = call("PUT", f"/admin/users/{target_id}/staff-roles", admin_token, {"role_ids": ["4"]})
    assert [r["id"] for r in put_roles["roles"]] == ["4"], put_roles
    cleared_roles = call("PUT", f"/admin/users/{target_id}/staff-roles", admin_token, {"role_ids": []})
    assert cleared_roles["roles"] == [], cleared_roles
    call("PUT", f"/admin/users/{admin_id}/staff-roles", admin_token, {"role_ids": ["4"]})
    # Role-granted readers can view ordinary accounts, but cannot target higher-ranking staff.
    call("PUT", f"/admin/users/{outsider_id}/staff-roles", admin_token, {"role_ids": ["3"]})
    call("GET", f"/admin/users/{target_id}/sessions", outsider_token)
    call("GET", f"/admin/users/{admin_id}/sessions", outsider_token, expected=403)

    # --- widgets ---
    widgets = call("PUT", f"/admin/users/{target_id}/widgets", admin_token, {"widgets": [{"data": {"type": "bio"}}, {"data": {"type": "connections"}}]})
    assert [w["data"]["type"] for w in widgets["widgets"]] == ["bio", "connections"] and all(w["id"].isdigit() for w in widgets["widgets"])
    fetched_widgets = call("GET", f"/admin/users/{target_id}/widgets", admin_token)
    assert fetched_widgets == widgets

    # --- user invites overview + bonus + disable-branch (brand-new account: not invite-eligible yet) ---
    overview0 = call("GET", f"/admin/users/{target_id}/invites", admin_token)
    assert overview0["quota"]["eligible"] is False and overview0["quota"]["total"] == 0 and overview0["branch_size"] == 0, overview0
    bonused = call("PATCH", f"/admin/users/{target_id}/invites", admin_token, {"bonus_invites": 5})
    assert bonused["quota"]["bonus"] == 5 and bonused["quota"]["total"] == 5, bonused
    branch = call("POST", f"/admin/users/{target_id}/invites/disable-branch", admin_token, {})
    assert branch == {"branch_size": 0, "disabled": 0, "skipped": 0}, branch

    # --- customization audit trail: badge-overrides/pride-badges/widgets writes above logged it ---
    audit = call("GET", f"/admin/users/{target_id}/customization-audit", admin_token)
    actions = {e["action"] for e in audit["entries"]}
    assert {"badge_overrides.update", "pride_badges.update", "profile_widgets.update"} <= actions, audit

    # --- instance invites admin CRUD ---
    invite = call("POST", "/admin/instance-invites", admin_token, {"note": "contract test invite", "max_uses": 5, "max_age_seconds": 3600}, expected=201)
    code = invite["code"]
    assert invite["staff"] is True and invite["uses"] == 0 and invite["state"] == "active" and invite["creator"]["id"] == admin_id, invite
    listed = call("GET", "/admin/instance-invites", admin_token)
    assert any(i["code"] == code for i in listed["invites"]) and listed["total"] >= 1, listed
    detail = call("GET", f"/admin/instance-invites/{code}", admin_token)
    assert detail["code"] == code and detail["joined_users"] == [] and detail["branch_size"] == 0, detail
    revoked = call("POST", f"/admin/instance-invites/{code}/revoke", admin_token, {})
    assert revoked["invite"]["state"] == "revoked" and revoked["invite"]["revoked_by"] == admin_id, revoked
    call("GET", f"/admin/instance-invites/UNKNOWNCODE1", admin_token, expected=404)

    # --- experiments: global grant + rollout, both OPERATOR-gated ---
    call("GET", "/admin/experiments", outsider_token, expected=403)
    experiment_name = "2026-01-admintest"
    grant = call("PUT", "/admin/experiments", admin_token, {"target": "global", "name": experiment_name, "variant": 2})
    assert grant == {"target": "global", "id": None, "name": experiment_name, "variant": 2, "guilds": []}, grant
    globals_after = call("GET", "/admin/experiments", admin_token)
    assert globals_after["global"][experiment_name] == 2, globals_after
    call("PUT", "/admin/experiments", admin_token, {"target": "global", "name": experiment_name, "variant": 0})
    globals_removed = call("GET", "/admin/experiments", admin_token)
    assert experiment_name not in globals_removed["global"], globals_removed
    catalog = call("GET", "/admin/experiments/catalog", admin_token)
    assert catalog == ["2026-02-second", "2026-01-first"], catalog

    rollout_name = "2026-01-adminrollout"
    rollout = call("PUT", "/admin/experiments/rollout", admin_token, {"name": rollout_name, "percent": 50, "variant": 1})
    assert rollout == {"name": rollout_name, "percent": 50.0, "variant": 1}, rollout
    rollout_users = call("GET", f"/admin/experiments/rollout/{rollout_name}/users", admin_token)
    assert rollout_users["name"] == rollout_name and rollout_users["percent"] == 50.0
    expect_admin_in = rollout_bucket(rollout_name, admin_id) < 5000
    ids_in_rollout = {int(u["id"]) for u in rollout_users["users"]}
    assert (int(admin_id) in ids_in_rollout) == expect_admin_in, (admin_id, ids_in_rollout, expect_admin_in)
    for u in rollout_users["users"]:
        assert u["bucket"] == rollout_bucket(rollout_name, int(u["id"]))

    # --- settings: a real behavioral effect (register_requireInvite gates /auth/register
    # immediately, no caching to invalidate), reverted so later registrations keep working ---
    call("GET", "/admin/settings", outsider_token, expected=403)
    settings0 = call("GET", "/admin/settings", admin_token)
    assert settings0["register"]["requireInvite"] is False, settings0
    updated = call("PATCH", "/admin/settings", admin_token, {"register": {"requireInvite": True}})
    assert updated["register"]["requireInvite"] is True, updated
    call("POST", "/auth/register", body={"username": "AucBlocked" + uuid4().hex[:8], "email": "blocked" + uuid4().hex[:8] + "@example.org",
         "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True}, expected=400)
    reverted = call("PATCH", "/admin/settings", admin_token, {"register": {"requireInvite": False}})
    assert reverted["register"]["requireInvite"] is False, reverted
    # Proves the PATCH, not just the assertion, actually re-enabled registration.
    register("Unblocked")
    # A general settings field round-trips too.
    general_patched = call("PATCH", "/admin/settings", admin_token, {"general": {"instanceName": "Contract Test Instance"}})
    assert general_patched["general"]["instanceName"] == "Contract Test Instance", general_patched

    print(f"PASS: {checks} admin users/config HTTP checks (sessions+logout, password-reset redemption, "
          "violations CRUD+standing, mfa delete, badge-overrides, pride-badges, staff-roles PUT, widgets, "
          "invites overview+bonus+disable-branch, customization-audit, instance-invites CRUD+revoke, "
          "experiments grant+rollout+rollout-users, settings GET/PATCH with live effect)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-aucfg-") as directory:
        # mkdtemp grants only SYSTEM/Administrators; the LocalDB service needs the interactive user too.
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
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                        "Spacebar__guild__autoJoin__enabled": "false",
                        "Spacebar__Limits__Rate__Enabled": "false"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            relay = FakeSmtp()
            try:
                cache = Path(directory) / "assets" / "cache"
                cache.mkdir(parents=True)
                (cache / "client.js").write_text('const names = ["2026-01-first", "2026-02-second", "2026-01-first"];')
                env.update({"Spacebar__email__provider": "smtp", "Spacebar__email__smtp__host": "127.0.0.1",
                            "Spacebar__email__smtp__port": str(relay.port), "Spacebar__email__smtp__starttls": "false",
                            "Spacebar__email__senderAddress": "admin@example.org"})
                with server(dll, env, directory, origin):
                    run_contract(origin, datasource)
            finally:
                relay.stop()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
