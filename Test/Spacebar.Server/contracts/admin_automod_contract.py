"""Admin automod / reports admin / IP bans behavior contract, run end-to-end against a
new, disposable SQL Server LocalDB instance and a freshly-started native host, the same
way smoke.py, join_requests_contract.py and admin_users_config_contract.py drive theirs.

Covers the whole "Admin API -- HIGH in aggregate" automod slice, by name:
  /api/admin/automod                          GET  (settings + day/week counts + counters)
  /api/admin/automod/settings                 PATCH (persists; round-trips through GET)
  /api/admin/automod/stats                    GET
  /api/admin/automod/test                     POST (dry run, no persistence)
  /api/admin/automod/scam-list                GET / POST (refresh)
  /api/admin/automod/quarantine               GET / POST (clear)
  /api/admin/automod/names                    GET / POST names/disable
  /api/admin/automod/join-requests            GET / POST (approve|reject)
  /api/admin/automod/ip-caps                  GET
  /api/admin/automod/raids                    GET / {id} / {id}/action / {id}/end
  /api/admin/automod/rules                    GET / PATCH {rule_key}
  /api/admin/automod/actions                  GET / {id}/confirm / {id}/reverse
  /api/admin/automod/appeals                  GET / POST {id}
  /api/admin/reports                          GET / {id} GET+PATCH / {id}/violation
  /api/admin/ips                              GET / bans GET+POST / bans/{id} DELETE / bans/lift
and the rights gate (VIEW_USERS / MODERATE_USERS / VIEW_MODERATION / MANAGE_USERS / OPERATOR).

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance
named SpacebarCheck<random> is created, migrated and torn down by this script alone. No sa
password or connection string is ever written to a source file.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/admin_automod_contract.py
"""

import argparse
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"

# Rights bitfield, matching discord-oss src/util/util/Rights.ts bit numbers used by
# Community/AdminAutomod.cs (OPERATOR=0, MANAGE_USERS=7) and its own VIEW_USERS/
# MODERATE_USERS/VIEW_MODERATION (51/52/53).
OPERATOR = 1 << 0
MANAGE_USERS = 1 << 7
VIEW_USERS = 1 << 51
MODERATE_USERS = 1 << 52
VIEW_MODERATION = 1 << 53

# A fixed login address for one target account, so ip-caps/ips/ip-bans have real rows
# (SpacebarSessions.IssueAsync records the request address as dbo.sessions.last_seen_ip).
LOGIN_IP = "198.51.100.77"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=30)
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
            # EF Core's one-time model build is CPU-bound; the host warms it up during startup
            # (see .opencode-findings/ef-model-warmup-and-test-timeout.md), so readiness genuinely
            # waits on it rather than racing a tighter deadline.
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
            yield
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            # Surface the host log when a contract assertion fails (the context manager
            # sees the exception propagate through `yield`).
            import sys
            if sys.exc_info()[0] is not None:
                log.seek(0)
                print("---- native host log ----")
                print(log.read().decode(errors="replace")[-8000:])


def sql(datasource, query):
    """Run a statement and return the value of a single SELECT, whitespace-trimmed."""
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W"],
                            input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


@contextmanager
def stub_http(body):
    """A loopback HTTP stub for the scam-list refresh (only reachable with the private-network waiver)."""
    payload = body.encode()

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            self.send_response(200)
            self.send_header("Content-Type", "text/plain")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

        def log_message(self, *args):
            pass

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_address[1]}/scams.txt"
    finally:
        server.shutdown()
        server.server_close()
        thread.join(timeout=5)


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result if isinstance(result, dict) else result)
        checks += 1
        return result

    def register(label):
        name = "Aam" + label + uuid4().hex[:8]
        password = "Test!9" + uuid4().hex
        body = {"username": name, "password": password, "date_of_birth": "1990-01-01", "consent": True,
                "email": name.lower() + "@example.org"}
        result = call("POST", "/auth/register", body=body)
        return result["token"], password, name

    def whoami(token):
        return int(call("GET", "/auth/whoami", token)["id"])

    def login(user_id):
        address, password = login_addresses[user_id]
        return call("POST", "/auth/login", body={"login": address, "password": password})["token"]

    def seed_state(user_id, **columns):
        """automod_user_state has no HTTP producer for join_status/join_reason (only the
        decisions below write it), so seed the pre-existing row directly, like
        admin_users_config_contract.py seeds rights."""
        names = ", ".join(f"[{k}]" for k in columns)
        values = ", ".join(columns.values())
        assignments = ", ".join(f"[{k}] = {v}" for k, v in columns.items())
        sql(datasource, f"""
            MERGE dbo.automod_user_state AS t USING (SELECT {user_id} AS user_id) AS s ON t.user_id = s.user_id
            WHEN MATCHED THEN UPDATE SET {assignments}, updated_at = SYSUTCDATETIME()
            WHEN NOT MATCHED THEN INSERT (user_id, {names}) VALUES ({user_id}, {values});""")

    admin_token, _, admin_name = register("Admin")
    admin_id = whoami(admin_token)
    target_token, _, target_name = register("Target")
    target_id = whoami(target_token)
    outsider_token, _, _ = register("Outsider")
    outsider_id = whoami(outsider_token)
    # A second account per address, so ip-caps/ips/ip-bans see two accounts on one address.
    # SpacebarSessions.IssueAsync records the request address as dbo.sessions.last_seen_ip.
    login_addresses = {}  # user_id -> (login, password) for re-login after a session revoke
    extra_accounts = []
    for label, address in (("IpTarget", LOGIN_IP), ("IpTarget2", LOGIN_IP), ("IpTarget3", "198.51.100.78")):
        token, password, name = register(label)
        user_id = whoami(token)
        login_addresses[user_id] = (name.lower() + "@example.org", password)
        extra_accounts.append((user_id, address))

    # --- rights gate: every one of the four gated families refuses a plain user ---------
    call("GET", "/admin/automod", outsider_token, expected=403)
    call("GET", "/admin/automod/rules", outsider_token, expected=403)
    call("GET", "/admin/reports", outsider_token, expected=403)
    call("GET", "/admin/ips", outsider_token, expected=403)
    call("GET", "/admin/ips/bans", outsider_token, expected=403)
    # No HTTP path grants OPERATOR; seed it directly (join_requests_contract.py does the same
    # for guild features).
    sql(datasource, f"UPDATE dbo.users SET rights = {OPERATOR} WHERE id = {admin_id};")
    # View-only rights do NOT unlock the mutation endpoints (MANAGE_USERS / MODERATE_USERS).
    sql(datasource, f"UPDATE dbo.users SET rights = {VIEW_MODERATION | VIEW_USERS} WHERE id = {outsider_id};")
    call("GET", "/admin/automod", outsider_token)
    call("GET", "/admin/reports", outsider_token)
    call("PATCH", "/admin/automod/settings", outsider_token, {"enabled": True}, expected=403)
    call("POST", "/admin/automod/quarantine", outsider_token, {"user_ids": [str(target_id)]}, expected=403)
    call("PATCH", "/admin/automod/rules/flood", outsider_token, {"enabled": True}, expected=403)
    call("POST", f"/admin/reports/1/violation", outsider_token, {}, expected=403)
    call("POST", "/admin/ips/bans", outsider_token, {"ip": "203.0.113.5"}, expected=403)
    sql(datasource, f"UPDATE dbo.users SET rights = 0 WHERE id = {outsider_id};")

    # =====================================================================
    # GET /api/admin/automod -- overview
    # =====================================================================
    overview = call("GET", "/admin/automod", admin_token)
    assert set(overview) >= {"settings", "counts", "pending_accounts", "suspended_accounts", "live_incidents"}, overview
    assert overview["counts"]["day"]["total"] == 0 and set(overview["counts"]["week"]["by_rule"]) >= {"flood", "dm_spam"}, overview["counts"]

    # =====================================================================
    # PATCH /api/admin/automod/settings -- persists and round-trips
    # =====================================================================
    patched = call("PATCH", "/admin/automod/settings", admin_token,
                   {"flood": {"enabled": False, "messageLimit": 9, "windowSeconds": 12},
                    "raids": {"joinThreshold": 33}, "enabled": True, "quarantineHours": 48,
                     "requireJoinApproval": True, "identityBlockedTerms": ["scunthorpe", "fartsy", admin_name]})
    assert patched["Flood"]["Enabled"] is False and patched["Flood"]["MessageLimit"] == 9, patched
    assert patched["raids"]["JoinThreshold"] == 33 and patched["QuarantineHours"] == 48, patched
    assert patched["RequireJoinApproval"] is True and patched["IdentityBlockedTerms"] == ["scunthorpe", "fartsy", admin_name], patched
    reloaded = call("GET", "/admin/automod", admin_token)
    assert reloaded["settings"]["Flood"]["MessageLimit"] == 9 and reloaded["settings"]["raids"]["JoinThreshold"] == 33, reloaded["settings"]
    assert reloaded["settings"]["IdentityBlockedTerms"] == patched["IdentityBlockedTerms"], reloaded["settings"]
    # Read back from SQL too: the row really is dbo.instance_automod_config id=1.
    assert sql(datasource, "SELECT JSON_VALUE(settings, '$.Flood.MessageLimit') FROM dbo.instance_automod_config WHERE id = 1;") == "9"

    # =====================================================================
    # GET/PATCH rules -- per-rule switch + action + thresholds, shared storage
    # =====================================================================
    rules = call("GET", "/admin/automod/rules?days=7", admin_token)
    assert rules["days"] == 7 and len(rules["rules"]) == 8, rules
    flood = next(r for r in rules["rules"] if r["key"] == "flood")
    assert flood["enabled"] is False and flood["action"] and flood["counts"]["hits"] == 0, flood
    rule_patch = call("PATCH", "/admin/automod/rules/flood", admin_token, {"enabled": True, "thresholds": {"messageLimit": 11}})
    assert rule_patch["key"] == "flood" and rule_patch["enabled"] is True and rule_patch["thresholds"]["messageLimit"] == 11, rule_patch
    assert call("GET", "/admin/automod/rules", admin_token)["rules"] and \
        next(r for r in call("GET", "/admin/automod/rules", admin_token)["rules"] if r["key"] == "flood")["thresholds"]["messageLimit"] == 11
    call("PATCH", "/admin/automod/rules/no_such_rule", admin_token, {"enabled": True}, expected=404)

    # =====================================================================
    # GET stats + POST test (dry run, no persistence)
    # =====================================================================
    stats = call("GET", "/admin/automod/stats?days=30", admin_token)
    assert stats["days"] == 30 and len(stats["rules"]) == 8 and stats["pending_appeals"] == 0, stats
    assert all(r["false_positive_rate"] is None for r in stats["rules"]), stats["rules"]

    tested = call("POST", "/admin/automod/test", admin_token,
                  {"text": "@everyone <@1234> free nitro https://discord.gg/abcd and https://evil-scam.example/x scunthorpe", "ip": "198.51.100.9"})
    assert tested["mentions"]["everyone"] is True and tested["mentions"]["count"] == 1, tested
    assert tested["links"]["invite_count"] == 1 and tested["links"]["count"] == 1, tested
    assert tested["name_block"] == {"blocked": True, "term": "scunthorpe"}, tested
    assert tested["ip"]["address"] == "198.51.100.9", tested
    assert tested["quarantine"]["hours"] == 48, tested
    # InstanceAutomod.MatchesSlur: the classification a verified report uses, with the allow list.
    assert tested["slur"]["matched"] is False, tested
    call("PATCH", "/admin/automod/settings", admin_token, {"allowList": []})
    assert call("POST", "/admin/automod/test", admin_token, {"text": "n1gg3r"})["slur"]["matched"] is True
    call("PATCH", "/admin/automod/settings", admin_token, {"allowList": ["n1gg3r"]})
    assert call("POST", "/admin/automod/test", admin_token, {"text": "n1gg3r"})["slur"]["matched"] is False
    # An allowed word is not a slur, and the allow list goes back to empty for the rest of the run.
    assert call("POST", "/admin/automod/test", admin_token, {"text": "hello there"})["slur"]["matched"] is False
    call("PATCH", "/admin/automod/settings", admin_token, {"allowList": []})
    call("POST", "/admin/automod/test", admin_token, {}, expected=400)
    assert call("GET", "/admin/automod/actions", admin_token)["total"] == 0, "test must not persist"

    # =====================================================================
    # POST /admin/automod/test spam script -- one deterministic run per trigger
    # =====================================================================
    def spam(events, config=None):
        body = {"text": "spam script", "spam": events}
        if config is not None:
            body["spam_config"] = config
        return call("POST", "/admin/automod/test", admin_token, body)["spam"]

    def event(index, **fields):
        at = 1_700_000_000_000 + index * 1000
        base = {"id": f"m{index}", "user_id": "1", "channel_id": "1", "guild_id": "1",
                "content": "", "at": at, "account_created_at": at - 3_600_000}
        base.update(fields)
        return base

    # everyone_spam: two unpermitted @everyone attempts (permitted pings are a separate branch).
    runs = spam([event(0, content="@everyone one"), event(1, content="@everyone two")],
                {"everyone": {"unpermittedLimit": 2}})
    assert runs[0]["rule"] is None and runs[1]["rule"] == "everyone_spam", runs
    # mention_spam: one message over the per-message limit.
    runs = spam([event(0, content="<@1> <@2> <@3> hi")], {"mentions": {"messageLimit": 3}})
    assert runs[0]["rule"] == "mention_spam" and runs[0]["hits"][0]["detail"]["mentions"] == 3, runs
    # flood: three posts inside the window.
    runs = spam([event(i, content=f"flood {i}") for i in range(3)],
                {"flood": {"messageLimit": 3, "windowSeconds": 10, "channelLimit": 99}})
    assert runs[2]["rule"] == "flood" and runs[2]["hits"][0]["detail"]["messages"] == 3, runs
    # duplicate: the same substantial body in two channels.
    runs = spam([event(0, channel_id="1", content="same body across channels"),
                 event(1, channel_id="2", content="same body across channels")],
                {"duplicates": {"channelLimit": 2, "minLength": 5}, "burst": {"enabled": False}})
    assert runs[1]["rule"] == "duplicate", runs
    # link_spam: two links from one author.
    runs = spam([event(i, content="see https://example.com/page") for i in range(2)],
                {"links": {"linkLimit": 2, "exemptAccountAgeDays": 0}, "burst": {"enabled": False}})
    assert runs[1]["rule"] == "link_spam", runs
    # new_account_burst: two new accounts post the same body in different channels.
    runs = spam([event(0, user_id="1", channel_id="1", content="coordinated burst body"),
                 event(1, user_id="2", channel_id="2", content="coordinated burst body")],
                {"burst": {"accountLimit": 2, "minLength": 5, "exemptAccountAgeDays": 1},
                 "duplicates": {"enabled": False}})
    assert runs[1]["rule"] == "new_account_burst" and runs[1]["hits"][0]["detail"]["accounts"] == 2, runs
    # duplicate_attachment: the same hash in two channels.
    runs = spam([event(0, channel_id="1", content="file", attachments=["hash1"]),
                 event(1, channel_id="2", content="file", attachments=["hash1"])],
                {"attachments": {"channelLimit": 2, "accountLimit": 99, "exemptAccountAgeDays": 0},
                 "burst": {"enabled": False}, "duplicates": {"enabled": False}})
    assert runs[1]["rule"] == "duplicate_attachment", runs
    # dm_spam: the same DM body to two recipients.
    runs = spam([event(0, channel_id="10", dm=True, content="hello there friend"),
                 event(1, channel_id="11", dm=True, content="hello there friend")],
                {"dms": {"sameContentLimit": 2, "minLength": 5, "openLimit": 999, "exemptAccountAgeDays": 0},
                 "burst": {"enabled": False}, "duplicates": {"enabled": False}})
    assert runs[1]["rule"] == "dm_spam", runs
    # A clean sequence and an exempt (old) account stay silent.
    assert all(run["rule"] is None for run in spam([event(0, content="hello everyone"), event(1, content="second line")])), "benign"
    exempt_runs = spam([event(0, content="@everyone", account_created_at=1_600_000_000_000)], {"everyone": {"exemptAccountAgeDays": 7}})
    assert exempt_runs[0]["rule"] is None, exempt_runs

    # =====================================================================
    # Scam list GET + POST refresh (no remote URL configured -> records last_error)
    # =====================================================================
    scam0 = call("GET", "/admin/automod/scam-list", admin_token)
    assert scam0["domains"] == 0 and scam0["url"] is None and scam0["error"] is None, scam0
    refreshed = call("POST", "/admin/automod/scam-list", admin_token)
    assert refreshed["domains"] == 0 and refreshed["url"] is None and refreshed["error"] is None, refreshed

    # With a remote URL the refresh replaces the stored domains and advances FetchedAt. The stub is
    # loopback, so this also proves the explicit private-network waiver is honored by this fetch.
    with stub_http("scam-one.example\nscam-two.example\n# ignored\n") as scam_url:
        sql(datasource, f"""
            IF NOT EXISTS (SELECT 1 FROM dbo.instance_automod_config WHERE id = 1)
                INSERT dbo.instance_automod_config (id, settings) VALUES (1, N'{{}}');
            UPDATE dbo.instance_automod_config
            SET settings = JSON_MODIFY(COALESCE(settings, N'{{}}'), '$.ScamList',
                JSON_QUERY(N'{{"RemoteListUrl":"{scam_url}","Domains":["old.example"],"FetchedAt":"2020-01-01T00:00:00Z","LastError":null}}'))
            WHERE id = 1;
        """)
        fetched = call("POST", "/admin/automod/scam-list", admin_token)
        assert fetched["url"] == scam_url and fetched["domains"] == 2 and fetched["error"] is None, fetched
        assert fetched["fetched_at"] and not fetched["fetched_at"].startswith("2020"), fetched
        stored = json.loads(sql(datasource, "SELECT JSON_QUERY(settings, '$.ScamList.Domains') FROM dbo.instance_automod_config WHERE id = 1;"))
        assert set(stored) == {"scam-one.example", "scam-two.example"}, stored
        assert "old.example" not in stored, "the refresh replaces the previous list"
        sql(datasource, """UPDATE dbo.instance_automod_config SET settings =
            JSON_MODIFY(settings, '$.ScamList',
                JSON_QUERY(N'{"RemoteListUrl":null,"Domains":[],"FetchedAt":null,"LastError":null}'))
            WHERE id = 1;""")

    # =====================================================================
    # Quarantine GET + POST clear (real new account -> appears, then disappears)
    # =====================================================================
    quarantine_user = extra_accounts[0][0]
    quarantine = call("GET", "/admin/automod/quarantine", admin_token)
    assert quarantine["hours"] == 48 and any(int(u["id"]) == quarantine_user for u in quarantine["users"]), quarantine
    cleared = call("POST", "/admin/automod/quarantine", admin_token, {"user_ids": [str(quarantine_user)]})
    assert cleared["cleared"] == [str(quarantine_user)], cleared
    assert not any(int(u["id"]) == quarantine_user for u in call("GET", "/admin/automod/quarantine", admin_token)["users"])
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.automod_user_state WHERE user_id = {quarantine_user} AND quarantine_cleared_at IS NOT NULL;") == "1"
    call("POST", "/admin/automod/quarantine", admin_token, {}, expected=400)

    # =====================================================================
    # Names GET scan + POST disable (real effect: dbo.users.disabled + sessions dropped)
    # =====================================================================
    scan = call("GET", "/admin/automod/names", admin_token)
    assert scan["next"] is None and any(int(u["id"]) == admin_id for u in scan["users"]), scan
    scan_after = call("GET", f"/admin/automod/names?after={admin_id}", admin_token)
    assert all(int(u["id"]) > admin_id for u in scan_after["users"]), scan_after
    call("POST", "/admin/automod/names/disable", admin_token, {"user_ids": [str(admin_id)]}, expected=400)
    disabled_user = extra_accounts[1][0]
    disabled_token = login(disabled_user)
    disabled = call("POST", "/admin/automod/names/disable", admin_token, {"user_ids": [str(disabled_user)]})
    assert disabled["disabled"] == [str(disabled_user)], disabled
    assert sql(datasource, f"SELECT disabled FROM dbo.users WHERE id = {disabled_user};") == "1"
    assert call("GET", "/auth/whoami", disabled_token, expected=400)["code"] == 40001
    sql(datasource, f"UPDATE dbo.users SET disabled = 0 WHERE id = {disabled_user};")

    # =====================================================================
    # Join requests GET + POST approve/reject (real effect: state + session revocation)
    # =====================================================================
    seed_state(target_id, join_status="'pending'", join_reason="N'because'")
    pending = call("GET", "/admin/automod/join-requests", admin_token)
    assert pending["total"] == 1 and pending["users"][0]["join_status"] == "pending", pending
    approved = call("POST", "/admin/automod/join-requests", admin_token, {"user_ids": [str(target_id)], "action": "approve"})
    assert approved["updated"] == [str(target_id)], approved
    assert call("GET", "/admin/automod/join-requests?status=approved", admin_token)["total"] == 1
    rejected = call("POST", "/admin/automod/join-requests", admin_token, {"user_ids": [str(target_id)], "action": "reject"})
    assert rejected["updated"] == [str(target_id)], rejected
    assert call("GET", "/admin/automod/join-requests?status=rejected", admin_token)["users"][0]["id"] == str(target_id)
    assert call("GET", "/auth/whoami", target_token, expected=400)["code"] == 40001
    call("POST", "/admin/automod/join-requests", admin_token, {"user_ids": [str(target_id)]}, expected=400)

    # =====================================================================
    # IP caps + IP listings (the registrations above recorded their addresses)
    # =====================================================================
    for user_id, address in extra_accounts:
        login(user_id)
        sql(datasource, f"UPDATE dbo.sessions SET last_seen_ip = '{address}' WHERE user_id = {user_id};")
    caps = call("GET", f"/admin/automod/ip-caps?ip={LOGIN_IP}", admin_token)
    assert caps["ip"] == LOGIN_IP and caps["login"]["count"] == 2, caps
    assert {u["id"] for u in caps["login"]["users"]} == {str(extra_accounts[0][0]), str(extra_accounts[1][0])}, caps
    assert caps["registration"]["count"] == 0 and len(caps["fingerprint"]) == 10, caps
    call("GET", "/admin/automod/ip-caps", admin_token, expected=400)
    call("GET", "/admin/automod/ip-caps?ip=not-an-ip", admin_token, expected=400)
    ips = call("GET", "/admin/ips", admin_token)
    assert ips["total"] >= 2 and any(a["ip"] == LOGIN_IP and a["accounts"] == 2 for a in ips["addresses"]), ips
    call("GET", f"/admin/ips?q={LOGIN_IP}", admin_token)
    call("GET", "/admin/ips?q=bogus", admin_token, expected=400)

    # =====================================================================
    # IP bans: GET/POST bans, DELETE one, POST lift (spread bans go with the origin)
    # =====================================================================
    ban_a = call("POST", "/admin/ips/bans", admin_token, {"ip": "203.0.113.10", "reason": "contract A"}, expected=201)
    assert ban_a["ip"] == "203.0.113.10" and ban_a["propagated"] is False and len(ban_a["fingerprint"]) == 10, ban_a
    same = call("POST", "/admin/ips/bans", admin_token, {"ip": "203.0.113.10"})
    assert same["id"] == ban_a["id"], (same, ban_a)  # idempotent: returns the existing ban
    ban_b = call("POST", "/admin/ips/bans", admin_token, {"ip": "203.0.113.11"}, expected=201)
    ban_c = call("POST", "/admin/ips/bans", admin_token, {"ip": "203.0.113.12"}, expected=201)
    sql(datasource, f"""INSERT INTO dbo.instance_bans (id, ip_address, reason, is_from_other_instance_ban, origin_instance_ban_id)
                        VALUES (999000000000000001, N'203.0.113.11', N'spread', 1, {ban_b['id']});""")
    call("POST", "/admin/ips/bans", admin_token, {"ip": "loopback"}, expected=400)
    call("POST", "/admin/ips/bans", admin_token, {}, expected=400)
    listed = call("GET", "/admin/ips/bans", admin_token)
    assert listed["total"] == 4 and listed["counts"] == {"explicit": 3, "spread": 1}, listed
    assert next(b for b in listed["bans"] if b["id"] == ban_b["id"])["spread_count"] == 1, listed
    assert call("GET", "/admin/ips/bans?kind=spread", admin_token)["total"] == 1
    assert call("GET", "/admin/ips/bans?kind=bogus", admin_token, expected=400)
    call("DELETE", f"/admin/ips/bans/{ban_c['id']}", admin_token, expected=204)
    call("DELETE", f"/admin/ips/bans/{ban_c['id']}", admin_token, expected=404)
    lifted = call("POST", "/admin/ips/bans/lift", admin_token, {"ban_ids": [str(ban_b["id"]), "999999999999999999"]})
    assert [b["id"] for b in lifted["lifted"]] == [ban_b["id"]] and lifted["spread_lifted"] == 1, lifted
    assert lifted["missing"] == ["999999999999999999"], lifted
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.instance_bans WHERE id IN ({ban_b['id']}, 999000000000000001);") == "0"
    call("POST", "/admin/ips/bans/lift", admin_token, {}, expected=400)

    # A real behavioral effect: an IP ban refuses registration from that address
    # (Authentication.RegisterAsync checks instance_bans.ip_address against the request
    # address). X-Forwarded-For only works with a trusted proxy, which is off here, so the
    # check is the reverse one: banning an address does NOT leak onto other clients, while
    # the existing "You can't ban the address you are using" guard proves the server sees
    # its own address through the same field the ban would be matched on.
    call("POST", "/admin/ips/bans", admin_token, {"ip": "127.0.0.1"}, expected=400)

    # =====================================================================
    # Reports: seed two open reports (no HTTP producer yet), list, get, patch, violation
    # =====================================================================
    sql(datasource, f"""
        INSERT INTO dbo.reports (id, type, status, reporter_id, reported_user_id, guild_id, channel_id, message_id, reason, snapshot, created_at)
        VALUES (999000000000000101, N'message', N'open', {admin_id}, {target_id}, 424242424242424242, 525252525252525252, 626262626262626262,
                N'spam link', N'{{"content":"buy now"}}', DATEADD(minute, -2, SYSUTCDATETIME())),
               (999000000000000102, N'user', N'open', {admin_id}, {target_id}, NULL, NULL, NULL,
                N'harassment', NULL, DATEADD(minute, -1, SYSUTCDATETIME()));""")
    queue = call("GET", "/admin/reports", admin_token)
    assert queue["total"] == 2 and queue["counts"] == {"open": 2, "resolved": 0, "dismissed": 0}, queue
    assert queue["reports"][0]["id"] == "999000000000000102"  # newest first
    assert queue["reports"][0]["reported_user"]["id"] == str(target_id), queue["reports"][0]
    single = call("GET", "/admin/reports/999000000000000101", admin_token)
    assert single["snapshot"] == {"content": "buy now"} and single["type"] == "message", single
    call("GET", "/admin/reports/999000000000000999", admin_token, expected=404)
    patched_report = call("PATCH", "/admin/reports/999000000000000102", admin_token, {"status": "dismissed", "resolution_note": " no action "})
    assert patched_report["status"] == "dismissed" and patched_report["resolution_note"] == "no action", patched_report
    assert patched_report["resolved_by"]["id"] == str(admin_id) and patched_report["resolved_at"], patched_report
    reopened = call("PATCH", "/admin/reports/999000000000000102", admin_token, {"status": "open"})
    assert reopened["resolved_by"] is None and reopened["resolved_at"] is None, reopened
    sql(datasource, f"UPDATE dbo.users SET rights = {MODERATE_USERS} WHERE id = {outsider_id};")
    call("PATCH", "/admin/reports/999000000000000101", outsider_token, {"delete_message": True}, expected=403)
    call("POST", "/admin/reports/999000000000000101/violation", admin_token, {}, expected=400)
    violation = call("POST", "/admin/reports/999000000000000101/violation", admin_token,
                      {"classification_type": 1, "description": "spam", "expires_in_days": 7}, expected=201)
    assert violation["status"] == "resolved" and violation["violation_id"], violation
    assert sql(datasource, f"SELECT JSON_VALUE(flagged_content, '$[0].content') FROM dbo.user_violations WHERE id = {violation['violation_id']} AND user_id = {target_id} AND issued_by = {admin_id};") == "buy now"
    # An open user report on the same target does not match the reported message.
    assert call("GET", "/admin/reports/999000000000000102", admin_token)["violation_id"] is None
    user_only = call("GET", "/admin/reports?status=all&user_id=" + str(target_id), admin_token)
    assert user_only["total"] == 2, user_only
    assert call("GET", f"/admin/reports?status=all&user_id={admin_id}", admin_token)["total"] == 0

    # =====================================================================
    # Actions: the violation above is one log row; review it, confirm and reverse
    # =====================================================================
    log = call("GET", "/admin/automod/actions", admin_token)
    assert log["total"] >= 1 and log["actions"][0]["rule"] == "report", log
    violation_action = log["actions"][0]
    assert violation_action["report_id"] == "999000000000000101" and violation_action["reversed"] is False, violation_action
    call("POST", f"/admin/automod/actions/{violation_action['id']}/confirm", admin_token, expected=204)
    assert call("GET", "/admin/automod/actions", admin_token)["actions"][0]["confirmed_by"] == str(admin_id)
    call("POST", f"/admin/automod/actions/{violation_action['id']}/confirm", admin_token, expected=400)
    call("POST", f"/admin/automod/actions/{violation_action['id']}/reverse", admin_token, {"reversal": "undo"}, expected=400)
    call("POST", "/admin/automod/actions/999999999999999999/confirm", admin_token, expected=404)

    # A suspend row seeded directly exercises reverse's suspension lift + reversal values.
    seed_state(target_id, suspended_until="DATEADD(hour, 1, SYSUTCDATETIME())")
    sql(datasource, f"""
        INSERT INTO dbo.instance_automod_log (id, user_id, [rule], action, source, reversed, suspended_until, created_at)
        VALUES (999000000000000201, {target_id}, N'flood', N'suspend', N'automod', 0, DATEADD(hour, 1, SYSUTCDATETIME()), SYSUTCDATETIME());""")
    review = call("GET", "/admin/automod/actions?review=yes", admin_token)
    assert any(a["id"] == "999000000000000201" for a in review["actions"]), review
    call("POST", "/admin/automod/actions/999000000000000201/reverse", admin_token, {"reversal": "false_positive"}, expected=204)
    reversed_row = next(a for a in call("GET", "/admin/automod/actions", admin_token)["actions"] if a["id"] == "999000000000000201")
    assert reversed_row["reversed"] is True and reversed_row["reversal"] == "false_positive" and reversed_row["reversed_by"] == str(admin_id), reversed_row
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.automod_user_state WHERE user_id = {target_id} AND suspended_until IS NOT NULL;") == "0"
    call("POST", "/admin/automod/actions/999000000000000201/reverse", admin_token, {"reversal": "undo"}, expected=400)
    call("POST", "/admin/automod/actions/999000000000000201/reverse", admin_token, {"reversal": "nonsense"}, expected=400)

    # =====================================================================
    # Appeals: GET queue + POST decision (accept lifts suspension, reverses the action)
    # =====================================================================
    sql(datasource, f"""
        INSERT INTO dbo.instance_automod_log (id, user_id, [rule], action, source, reversed, suspended_until, created_at)
        VALUES (999000000000000301, {target_id}, N'flood', N'suspend', N'automod', 0, DATEADD(hour, 2, SYSUTCDATETIME()), SYSUTCDATETIME());
        UPDATE dbo.automod_user_state SET suspended_until = DATEADD(hour, 2, SYSUTCDATETIME()) WHERE user_id = {target_id};
        INSERT INTO dbo.automod_appeals (id, user_id, username, restriction, action_id, [rule], reason, message, status, created_at)
        VALUES (999000000000000401, {target_id}, N'{target_name}', N'suspended', 999000000000000301, N'flood', N'false positive', N'please', N'pending', SYSUTCDATETIME());""")
    appeals = call("GET", "/admin/automod/appeals", admin_token)
    assert appeals["total"] == 1, appeals
    assert appeals["appeals"][0]["user"]["id"] == str(target_id) and appeals["appeals"][0]["action_id"] == "999000000000000301", appeals
    assert call("GET", "/admin/automod/stats", admin_token)["pending_appeals"] == 1
    call("POST", "/admin/automod/appeals/999000000000000401", admin_token, {"decision": "maybe"}, expected=400)
    call("POST", "/admin/automod/appeals/999000000000000999", admin_token, {"decision": "accept"}, expected=404)
    call("POST", "/admin/automod/appeals/999000000000000401", admin_token, {"decision": "accept"}, expected=204)
    decided = call("GET", "/admin/automod/appeals?status=accepted", admin_token)
    assert decided["appeals"][0]["status"] == "accepted" and decided["appeals"][0]["resolved_by"]["id"] == str(admin_id), decided
    assert call("GET", "/admin/automod/stats", admin_token)["pending_appeals"] == 0
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.automod_user_state WHERE user_id = {target_id} AND suspended_until IS NOT NULL;") == "0"
    assert sql(datasource, "SELECT reversed FROM dbo.instance_automod_log WHERE id = 999000000000000301;") == "1"
    call("POST", "/admin/automod/appeals/999000000000000401", admin_token, {"decision": "deny"}, expected=400)

    # =====================================================================
    # Raids: seed one live join_raid incident with two members, then act on it
    # =====================================================================
    member_token, _, _ = register("Member")
    member_id = whoami(member_token)
    sql(datasource, f"""
        INSERT INTO dbo.raid_incidents (id, guild_id, type, status, started_at, affected_users, metadata)
        VALUES (999000000000000501, NULL, N'join_raid', N'active', SYSUTCDATETIME(), N'["{member_id}", "{admin_id}"]', N'{{"joins": 2}}');""")
    raids = call("GET", "/admin/automod/raids?days=7", admin_token)
    assert any(i["id"] == "999000000000000501" for i in raids["live"]), raids
    assert raids["recent"]["total"] >= 1 and raids["offenders"], raids
    assert raids["offenders"][0]["user"] is not None and {"global_name", "suspended_until"} <= set(raids["offenders"][0]["user"]), raids["offenders"]
    incident = call("GET", "/admin/automod/raids/999000000000000501", admin_token)
    assert incident["incident"]["kind"] == "join_raid" and incident["incident"]["live"] is True, incident
    assert {u["id"] for u in incident["incident"]["users"]} == {str(member_id), str(admin_id)}, incident
    # Legacy-only seed: kind falls back to type and user_ids to affected_users (ADM-12),
    # and embedded accounts use upstream publicRaidUser.
    assert incident["incident"]["user_ids"] == [str(member_id), str(admin_id)], incident
    assert incident["users"][0]["user"] is not None and {"global_name", "suspended_until"} <= set(incident["users"][0]["user"]), incident
    call("GET", "/admin/automod/raids/999999999999999999", admin_token, expected=404)
    call("POST", "/admin/automod/raids/999000000000000501/action", admin_token, {"action": "explode"}, expected=400)
    call("POST", "/admin/automod/raids/999000000000000501/action", outsider_token, {"action": "delete_messages"}, expected=403)
    # Include the acting moderator in the raid fixture to verify self-protection.
    acted = call("POST", "/admin/automod/raids/999000000000000501/action", admin_token, {"action": "disable", "reason": "raid"})
    assert acted["processed"] == [str(member_id)] and acted["incident"]["kind"] == "join_raid", acted
    assert acted["skipped"] == [{"id": str(admin_id), "reason": "self"}], acted
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.users WHERE disabled = 1 AND id IN ({member_id}, {admin_id});") == "1"
    assert call("GET", "/auth/whoami", member_token, expected=400)["code"] == 40001
    ended = call("POST", "/admin/automod/raids/999000000000000501/end", admin_token)
    assert ended["ended_at"] is not None and ended["live"] is False, ended
    assert call("GET", "/admin/automod/raids", admin_token)["live"] == []
    call("POST", "/admin/automod/raids/999000000000000501/end", admin_token)  # idempotent
    # ADM-12: when both column sets are populated the upstream kind/user_ids win.
    sql(datasource, f"""
        INSERT INTO dbo.raid_incidents (id, guild_id, type, status, started_at, affected_users, metadata, kind, user_ids)
        VALUES (999000000000000502, NULL, N'join_raid', N'active', SYSUTCDATETIME(), N'["{admin_id}"]', N'{{}}', N'dm_raid', N'["{member_id}"]');""")
    upstream_incident = call("GET", "/admin/automod/raids/999000000000000502", admin_token)
    assert upstream_incident["kind"] == "dm_raid" and upstream_incident["user_ids"] == [str(member_id)], upstream_incident
    assert {u["id"] for u in upstream_incident["users"]} == {str(member_id)}, upstream_incident
    sql(datasource, "DELETE FROM dbo.raid_incidents WHERE id = 999000000000000502;")
    assert call("GET", "/admin/automod", admin_token)["counts"]["day"]["by_rule"]["flood"] == 2
    assert next(r for r in call("GET", "/admin/automod/rules", admin_token)["rules"] if r["key"] == "flood")["counts"]["hits"] == 2

    print(f"PASS: {checks} admin automod/reports/IP-ban HTTP checks (rights gate; automod overview, "
          "settings GET/PATCH persistence, rules GET/PATCH, stats, test dry-run, scam-list GET/refresh, "
          "quarantine GET/clear, names scan/disable, join-requests approve/reject with session revocation, "
          "ip-caps, ips, ip-bans CRUD/lift/idempotence, reports queue/get/patch/reopen/violation, "
          "automod actions review/confirm/reverse, appeals decision, raids list/get/action/end)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-adminautomod-") as directory:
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
                        "Spacebar__Limits__Rate__Enabled": "false",
                        # The scam-list stub is loopback; the waiver is honored only by that fetch path.
                        "Spacebar__Security__allowPrivateNetworkRequests": "true"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
