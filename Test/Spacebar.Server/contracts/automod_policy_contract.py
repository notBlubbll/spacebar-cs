"""Guild automod rule catalogue and admin policy/report contract.

Drives a disposable LocalDB instance (SpacebarCheck<random> only) and the native host.
Covers rule CRUD and the limits the live validate route already enforces, the admin
20-key policy catalogue, keyword preset lists, and report queue transitions.

Usage (from repo root, after a build):
  python Test/Spacebar.Server/automod_policy_contract.py
"""

import argparse
import base64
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


PROJECT = Path(__file__).resolve().parents[3] / "Server" / "Spacebar.Server"
OPERATOR = 1 << 0
MANAGE_MESSAGES = 1 << 3
MANAGE_USERS = 1 << 7
VIEW_MODERATION = 1 << 53
MODERATE_USERS = 1 << 52

PROFANITY = [
    "fuck*", "*fucker*", "*fucking*", "shit*", "bullshit", "bitch*", "cunt*", "asshole*", "bastard*",
    "dickhead*", "motherfuck*", "wanker*", "twat*", "piss off", "prick", "douche*", "jackass", "dumbass",
]
SEXUAL = [
    "porn*", "nudes", "send nudes", "hentai", "blowjob*", "handjob*", "cumshot*", "dildo*", "onlyfans",
    "xxx", "milf*", "orgasm*", "masturbat*", "jerk off", "nsfw pics", "sex chat", "sexting", "camgirl*",
]
SLURS = [
    "nigger*", "nigga*", "faggot*", "fag", "fags", "retard", "retards", "tranny*", "kike*", "spic",
    "spics", "chink*", "gook*", "wetback*", "raghead*", "towelhead*", "coon", "coons", "dyke*",
]
POLICY_KEYS = [
    "everyoneSpam", "mentionSpam", "flood", "duplicate", "linkSpam", "newAccountBurst", "duplicateAttachment",
    "dmSpam", "scamLink", "slurs", "wordLists", "quarantine", "verificationLevel", "ipAccountLimit", "ipLimit",
    "signupBot", "explicitContent", "joinRaid", "mentionRaid", "dmRaid",
]


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None, content_type="application/json"):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": content_type, **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=60)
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
            import sys
            if sys.exc_info()[0] is not None:
                log.seek(0)
                print("---- native host log ----")
                print(log.read().decode(errors="replace")[-8000:])


def sql(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W"],
                            input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        # AutomodRuleSchema describes the stored row (guild_id, creator_id, position required) and
        # omits actions. Rule writes send text/plain so that schema does not replace the handler.
        content_type = "text/plain" if method in ("POST", "PATCH") and "/auto-moderation/rules" in path else "application/json"
        status, result = http(origin, method, path, token, body, content_type)
        assert status == expected, (method, path, status, result if isinstance(result, dict) else result)
        checks += 1
        return result

    def register(label):
        name = "Apc" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
            "email": name.lower() + "@example.org"})
        return result["token"], int(call("GET", "/auth/whoami", result["token"])["id"])

    def reject(path, body, snippet, token, method="POST"):
        content_type = "text/plain" if "/auto-moderation/rules" in path else "application/json"
        status, result = http(origin, method, path, token, body, content_type)
        assert status == 400 and result["code"] == 50035 and snippet in result["message"], (status, result)
        nonlocal checks
        checks += 1
        return result

    owner, owner_id = register("Owner")
    outsider, outsider_id = register("Staff")
    admin, admin_id = register("Admin")
    sql(datasource, f"UPDATE dbo.users SET rights = {OPERATOR} WHERE id = {admin_id};")
    guild = call("POST", "/guilds", owner, {"name": "Policy-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    text = call("POST", f"/guilds/{gid}/channels", owner, {"name": "alerts", "type": 0}, expected=201)["id"]
    voice = call("POST", f"/guilds/{gid}/channels", owner, {"name": "voice", "type": 2}, expected=201)["id"]
    role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "exempt"}, expected=200)["id"]
    rules = f"/guilds/{gid}/auto-moderation/rules"
    validate = rules + "/validate"

    def keyword(name, **extra):
        body = {"name": name, "enabled": True, "event_type": 1, "trigger_type": 1,
                "trigger_metadata": {"keyword_filter": ["alpha"]}, "actions": [{"type": 1, "metadata": {}}]}
        body.update(extra)
        return body

    assert call("GET", rules, owner) == []
    created = call("POST", rules, owner, keyword("first"))
    assert created["name"] == "first" and created["position"] == 0 and int(created["trigger_type"]) == 1, created
    second = call("POST", rules, owner, keyword("second"))
    assert second["position"] == 1, second
    listed = call("GET", rules, owner)
    assert [row["name"] for row in listed] == ["first", "second"], listed
    assert [row["position"] for row in listed] == [0, 1], listed
    assert call("GET", rules + "/" + created["id"], owner)["id"] == created["id"]
    renamed = call("PATCH", rules + "/" + created["id"], owner, {"name": "renamed"})
    assert renamed["name"] == "renamed" and renamed["position"] == 0, renamed
    # Upstream rules.ts writes an integer body.position on create and patch.
    moved = call("PATCH", rules + "/" + created["id"], owner, {"position": 4})
    assert moved["position"] == 4 and moved["name"] == "renamed", moved
    reject(rules + "/" + created["id"], {"position": "nope"}, "position", owner, method="PATCH")
    placed = call("POST", rules, owner, keyword("placed", position=9))
    assert placed["position"] == 9, placed
    call("DELETE", rules + "/" + placed["id"], owner, expected=204)
    checked = call("POST", validate, owner, {**keyword("renamed"), "id": created["id"], "position": 9})
    # The validate route still echoes the stored position; it does not apply body.position.
    assert checked["position"] == 4 and checked["name"] == "renamed", checked
    audits = call("GET", f"/guilds/{gid}/audit-logs?action_type=140", owner)
    assert any(entry["action_type"] == 140 and entry["target_id"] == created["id"] for entry in audits["audit_log_entries"]), audits
    call("DELETE", rules + "/" + created["id"], owner, expected=204)
    missing = call("GET", rules + "/" + created["id"], owner, expected=404)
    assert missing["code"] == 10069, missing
    call("GET", rules, outsider, expected=403)
    # The whole guild automod surface is MANAGE_GUILD, including validate and writes.
    call("POST", rules, outsider, keyword("denied"), expected=403)
    call("POST", validate, outsider, keyword("denied"), expected=403)
    call("DELETE", rules + "/" + second["id"], outsider, expected=403)
    # MANAGE_GUILD is elevated: when the guild enforces MFA a caller without a second factor is refused.
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={gid}; UPDATE dbo.users SET mfa_enabled=0 WHERE id={owner_id};")
    refused = call("GET", rules, owner, expected=403)
    assert refused["code"] == 60003, refused
    sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={owner_id};")
    call("GET", rules, owner)
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={gid}; UPDATE dbo.users SET mfa_enabled=0 WHERE id={owner_id};")

    reject(validate, keyword("x", trigger_metadata={"keyword_filter": ["a" * 61]}), "keyword_filter", owner)
    assert call("POST", validate, owner, keyword("edge", trigger_metadata={"keyword_filter": ["b" * 60]}))["name"] == "edge"
    reject(validate, keyword("x", trigger_metadata={"keyword_filter": ["ok"], "allow_list": ["z"] * 101}), "allow_list", owner)
    assert call("POST", validate, owner, keyword("allow", trigger_metadata={"keyword_filter": ["ok"], "allow_list": ["z"] * 100}))["trigger_metadata"]["allow_list"] == ["z"] * 100
    reject(validate, keyword("x", trigger_metadata={"keyword_filter": ["ok"] * 1001}), "keyword_filter", owner)
    reject(validate, keyword("x", trigger_metadata={"regex_patterns": ["["]}), "regex", owner)
    reject(validate, keyword("x", trigger_metadata={"regex_patterns": ["a" * 261]}), "regex_patterns", owner)
    assert call("POST", validate, owner, keyword("re", trigger_metadata={"regex_patterns": ["a" * 260]}))["trigger_metadata"]["regex_patterns"] == ["a" * 260]
    reject(validate, keyword("x", event_type=2), "event_type", owner)
    reject(validate, keyword("x", trigger_type=2, trigger_metadata={}), "trigger_type", owner)
    reject(validate, keyword(""), "name", owner)
    reject(validate, keyword("x" * 101), "name", owner)
    reject(validate, keyword("x", actions=[]), "actions", owner)
    reject(validate, keyword("x", actions=[{"type": 1, "metadata": {"custom_message": "m" * 151}}]), "custom_message", owner)
    kept = call("POST", validate, owner, keyword("msg", actions=[{"type": 1, "metadata": {"custom_message": "m" * 150}}]))
    assert kept["actions"][0]["metadata"]["custom_message"] == "m" * 150, kept
    reject(validate, keyword("x", actions=[{"type": 3, "metadata": {"duration_seconds": 2419201}}]), "duration_seconds", owner)
    timed = call("POST", validate, owner, keyword("dur", actions=[{"type": 3, "metadata": {"duration_seconds": 2419200}}]))
    assert timed["actions"][0]["metadata"]["duration_seconds"] == 2419200, timed
    reject(validate, keyword("x", exempt_roles=[str(i) for i in range(1, 22)]), "exempt_roles", owner)
    reject(validate, keyword("x", actions=[{"type": 2, "metadata": {"channel_id": voice}}]), "alert", owner)
    alert = call("POST", validate, owner, keyword("ping", actions=[{"type": 2, "metadata": {"channel_id": text}}]))
    assert alert["actions"][0]["metadata"]["channel_id"] == text, alert
    reject(rules, keyword("wide", trigger_metadata={"keyword_filter": ["ok"], "allow_list": ["z"] * 101}), "BASE_TYPE_MAX_LENGTH", owner)
    narrow = call("POST", rules, owner, keyword("narrow", trigger_metadata={"keyword_filter": ["ok"], "allow_list": ["z"] * 100}))
    assert len(narrow["trigger_metadata"]["allow_list"]) == 100, narrow
    reject(rules, keyword("harm", trigger_type=2, trigger_metadata={}), "AUTO_MODERATION_INVALID_TRIGGER_TYPE", owner)
    reject(rules + "/" + narrow["id"], {"trigger_type": 3}, "AUTO_MODERATION_INVALID_TRIGGER_TYPE", owner, method="PATCH")
    reject(rules, keyword("ghost", exempt_roles=["424242424242424242"]), "roles", owner)
    stored_role = call("POST", rules, owner, keyword("roled", exempt_roles=[role]))
    assert stored_role["exempt_roles"] == [role], stored_role

    mention = call("POST", validate, owner, {"name": "mentions", "event_type": 1, "trigger_type": 5, "actions": [{"type": 1}]})
    assert mention["trigger_metadata"]["mention_total_limit"] == 20, mention
    reject(validate, {"name": "mentions", "event_type": 1, "trigger_type": 5, "trigger_metadata": {"mention_total_limit": 51}, "actions": [{"type": 1}]}, "mention_total_limit", owner)
    reject(validate, {"name": "mentions", "event_type": 1, "trigger_type": 5, "trigger_metadata": {"mention_total_limit": 0}, "actions": [{"type": 1}]}, "mention_total_limit", owner)
    preset = call("POST", validate, owner, {"name": "preset", "event_type": 1, "trigger_type": 4,
                                            "trigger_metadata": {"presets": [4, 1], "allow_list": ["keep"] * 1000}, "actions": [{"type": 1}]})
    assert preset["trigger_metadata"]["presets"] == [1] and len(preset["trigger_metadata"]["allow_list"]) == 1000, preset
    reject(validate, {"name": "preset", "event_type": 1, "trigger_type": 4, "trigger_metadata": {"presets": [1], "allow_list": ["z"] * 1001}, "actions": [{"type": 1}]}, "allow_list", owner)
    reject(validate, {"name": "preset", "event_type": 1, "trigger_type": 4, "trigger_metadata": {"presets": [1]}, "actions": [{"type": 3, "metadata": {"duration_seconds": 60}}]}, "action", owner)
    profile = call("POST", validate, owner, {"name": "profile", "event_type": 2, "trigger_type": 6,
                                             "trigger_metadata": {"keyword_filter": ["bad"]}, "actions": [{"type": 4}]})
    assert profile["event_type"] == 2 and profile["actions"][0]["type"] == 4, profile
    reject(validate, {"name": "profile", "event_type": 1, "trigger_type": 6, "trigger_metadata": {"keyword_filter": ["bad"]}, "actions": [{"type": 4}]}, "event_type", owner)
    reject(validate, {"name": "profile", "event_type": 2, "trigger_type": 6, "trigger_metadata": {"keyword_filter": ["bad"]}, "actions": [{"type": 1}]}, "action", owner)

    fresh = call("POST", "/guilds", owner, {"name": "Max-" + uuid4().hex[:6]}, expected=201)["id"]
    fresh_rules = f"/guilds/{fresh}/auto-moderation/rules"
    for index in range(6):
        call("POST", fresh_rules, owner, keyword(f"k{index}"))
    reject(fresh_rules + "/validate", keyword("k6"), "Maximum", owner)
    call("POST", fresh_rules, owner, {"name": "spam", "enabled": True, "event_type": 1, "trigger_type": 3, "actions": [{"type": 1, "metadata": {}}]})
    reject(fresh_rules + "/validate", {"name": "spam2", "event_type": 1, "trigger_type": 3, "actions": [{"type": 1}]}, "Maximum", owner)

    # Trigger 3 (automod.ts looksLikeSpam). The guild owner is exempt (ADMINISTRATOR); a member is not.
    # Two identical substantial posts are kept. The third within 60s, and a scam phrase, are blocked.
    poster, _poster_id = register("Poster")
    invite = call("POST", f"/channels/{text}/invites", owner, {}, expected=201)
    call("POST", "/invites/" + invite["code"], poster)
    call("POST", rules, owner, {"name": "copies", "enabled": True, "event_type": 1, "trigger_type": 3, "actions": [{"type": 1, "metadata": {}}]})
    phrase = "buy these coins now please"
    assert call("POST", f"/channels/{text}/messages", poster, {"content": phrase})["content"] == phrase
    assert call("POST", f"/channels/{text}/messages", poster, {"content": phrase})["content"] == phrase
    blocked = call("POST", f"/channels/{text}/messages", poster, {"content": phrase}, expected=400)
    assert blocked["code"] == 200000, blocked
    scam = call("POST", f"/channels/{text}/messages", poster, {"content": "free nitro for you"}, expected=400)
    assert scam["code"] == 200000, scam

    # Admin catalogue. `rules` stays the 8 engine keys; `catalog` is the upstream 20.
    call("GET", "/admin/automod/rules", outsider, expected=403)
    catalog = call("GET", "/admin/automod/rules?days=7", admin)
    assert catalog["days"] == 7 and len(catalog["rules"]) == 8, catalog
    assert [row["key"] for row in catalog["catalog"]] == POLICY_KEYS, [row["key"] for row in catalog["catalog"]]
    assert catalog["keyword_presets"] == {"1": PROFANITY, "2": SEXUAL, "3": SLURS}, catalog["keyword_presets"]
    by_type = {row["type"]: row for row in catalog["triggers"]}
    assert by_type[1]["max"] == 6 and by_type[1]["event_type"] == 1 and by_type[1]["actions"] == [1, 2, 3], by_type[1]
    assert by_type[1]["allow_list_count"] == 100 and by_type[1]["keyword_filter_count"] == 1000, by_type[1]
    assert by_type[4]["allow_list_count"] == 1000 and by_type[4]["presets"] == [1, 2, 3], by_type[4]
    assert by_type[5]["mention_default"] == 20 and by_type[5]["mention_max"] == 50, by_type[5]
    assert by_type[6]["event_type"] == 2 and 4 in by_type[6]["actions"], by_type[6]
    assert by_type[2]["defined"] is False and by_type[7]["defined"] is False, (by_type[2], by_type[7])
    assert by_type[8]["actions_optional"] is True and by_type[8]["actions"] == [], by_type[8]
    assert by_type[1]["timeout_max"] == 2419200 and by_type[1]["custom_message_max"] == 150, by_type[1]
    assert catalog["error_codes"]["invalid_trigger"] == "AUTO_MODERATION_INVALID_TRIGGER_TYPE", catalog["error_codes"]
    assert catalog["error_codes"]["max_rules"] == "AUTO_MODERATION_MAX_RULES_OF_TYPE_EXCEEDED"
    assert catalog["error_codes"]["form"] == 50035 and catalog["error_codes"]["exempt_roles"] == 20
    flood = next(row for row in catalog["rules"] if row["key"] == "flood")
    assert flood["log_rules"] == ["flood"] and flood["thresholds"]["messageLimit"] == 15, flood
    assert "age" not in flood["exemptions"] and "staff" in flood["exemptions"], flood
    patched = call("PATCH", "/admin/automod/rules/flood", admin, {"enabled": True, "thresholds": {"messageLimit": 11}})
    assert patched["enabled"] is True and patched["thresholds"]["messageLimit"] == 11 and patched["policy"]["enabled"] is True, patched
    by_key = {row["key"]: row for row in catalog["catalog"]}
    assert by_key["quarantine"]["enabled"] is False and by_key["quarantine"]["policy"]["enabled"] is True, by_key["quarantine"]
    assert by_key["wordLists"]["actions"] is None and by_key["wordLists"]["log_rules"] == ["word"], by_key["wordLists"]
    assert by_key["slurs"]["log_rules"] == ["hard_r", "soft_a"] and by_key["slurs"]["action"] == "suspend", by_key["slurs"]
    assert by_key["ipLimit"]["exemptions"] == [] and by_key["mentionRaid"]["exemptions"] == ["users", "servers"], by_key["mentionRaid"]
    assert by_key["scamLink"]["action"] == "delete" and by_key["scamLink"]["enabled"] is True, by_key["scamLink"]
    call("PATCH", "/admin/automod/rules/wordLists", admin, {"action": "delete"}, expected=400)
    lists = call("PATCH", "/admin/automod/rules/wordLists", admin, {"enabled": False, "dryRun": True, "exemptUserIds": ["12", "12", "99"]})
    assert lists["enabled"] is False and lists["policy"]["dryRun"] is True and lists["policy"]["exemptUserIds"] == ["12", "99"], lists
    call("PATCH", "/admin/automod/rules/flood", admin, {"action": "explode"}, expected=400)
    held = call("PATCH", "/admin/automod/rules/flood", admin, {"action": "hold"})
    assert held["action"] == "hold", held
    call("PATCH", "/admin/automod/rules/scamLink", admin, {"exemptGuildIds": ["nope"]}, expected=400)
    call("PATCH", "/admin/automod/rules/scamLink", admin, {"exemptAccountAgeDays": 3651}, expected=400)
    aged = call("PATCH", "/admin/automod/rules/scamLink", admin, {"enabled": False, "exemptAccountAgeDays": 7.4, "exemptStaff": True})
    assert aged["enabled"] is False and aged["policy"]["enabled"] is True and aged["policy"]["exemptAccountAgeDays"] == 7, aged
    assert aged["policy"]["exemptStaff"] is True, aged
    call("PATCH", "/admin/automod/rules/no_such_rule", admin, {"enabled": True}, expected=404)
    scam = call("GET", "/admin/automod/scam-list", admin)
    assert scam["domains"] == 0 and scam["url"] is None and scam["error"] is None and scam["fetched_at"] is None, scam
    refreshed = call("POST", "/admin/automod/scam-list", admin)
    assert refreshed == {"url": None, "domains": 0, "fetched_at": None, "error": None}, refreshed

    role_id = 881000000000000001
    sql(datasource, f"""
        INSERT dbo.staff_roles (id, name, rights, position) VALUES ({role_id}, N'view', {VIEW_MODERATION}, 3);
        INSERT dbo.staff_role_members (user_id, role_id) VALUES ({outsider_id}, {role_id});""")
    assert len(call("GET", "/admin/automod/rules", outsider)["catalog"]) == 20
    call("PATCH", "/admin/automod/rules/wordLists", outsider, {"dryRun": False}, expected=403)
    sql(datasource, f"UPDATE dbo.staff_roles SET rights = {VIEW_MODERATION | MODERATE_USERS | MANAGE_USERS | MANAGE_MESSAGES} WHERE id = {role_id};")
    assert call("PATCH", "/admin/automod/rules/wordLists", outsider, {"dryRun": False})["policy"]["dryRun"] is False
    message_a, message_b, user_c, user_d = 991000000000000101, 991000000000000102, 991000000000000103, 991000000000000104
    sql(datasource, f"""
        INSERT INTO dbo.reports (id, type, status, reporter_id, reported_user_id, guild_id, channel_id, message_id, reason, created_at)
        VALUES ({message_a}, N'message', N'open', {owner_id}, {admin_id}, NULL, 1, 77, N'a', SYSUTCDATETIME()),
               ({message_b}, N'message', N'open', {owner_id}, {admin_id}, NULL, 1, 77, N'b', SYSUTCDATETIME()),
               ({user_c}, N'user', N'open', {owner_id}, {owner_id}, NULL, NULL, NULL, N'c', SYSUTCDATETIME()),
               ({user_d}, N'user', N'open', {owner_id}, {owner_id}, NULL, NULL, NULL, N'd', SYSUTCDATETIME());""")
    blocked = call("PATCH", f"/admin/reports/{message_a}", outsider, {"delete_message": True}, expected=403)
    assert "can't act" in blocked["message"], blocked
    dismissed = call("PATCH", f"/admin/reports/{message_a}", admin, {"status": "dismissed", "resolution_note": " same ", "include_related": True})
    assert dismissed["status"] == "dismissed" and dismissed["resolution_note"] == "same", dismissed
    sibling = call("GET", f"/admin/reports/{message_b}", admin)
    assert sibling["status"] == "dismissed" and sibling["resolution_note"] == "same", sibling
    assert call("GET", f"/admin/reports/{user_c}", admin)["status"] == "open"
    resolved = call("PATCH", f"/admin/reports/{user_c}", admin, {"status": "resolved", "include_related": True})
    assert resolved["status"] == "resolved", resolved
    assert call("GET", f"/admin/reports/{user_d}", admin)["status"] == "resolved"
    reopened = call("PATCH", f"/admin/reports/{user_c}", admin, {"status": "open", "include_related": True})
    assert reopened["status"] == "open" and reopened["resolved_by"] is None, reopened
    assert call("GET", f"/admin/reports/{user_d}", admin)["status"] == "resolved"

    # New sessions store iph1_ hashes. Listings must not present that hash as an address.
    stored = sql(datasource, f"SELECT TOP 1 last_seen_ip FROM dbo.sessions WHERE user_id = {owner_id} AND last_seen_ip IS NOT NULL;")
    assert stored.startswith("iph1_") and len(stored) == 48, stored
    addresses = call("GET", "/admin/ips?q=127.0.0.1", admin)["addresses"]
    hashed = next(row for row in addresses if row["fingerprint"] == stored[5:15])
    assert hashed["ip"] is None and hashed["accounts"] >= 1, hashed
    by_ip = call("GET", "/admin/users?ip=127.0.0.1", admin)
    assert any(row["id"] == str(owner_id) for row in by_ip["users"]), by_ip
    by_hash = call("GET", "/admin/users?ip=" + stored, admin)
    assert any(row["id"] == str(owner_id) for row in by_hash["users"]), by_hash
    caps = call("GET", "/admin/automod/ip-caps?ip=127.0.0.1", admin)
    assert caps["ip"] == "127.0.0.1" and caps["fingerprint"] == stored[5:15] and caps["login"]["count"] >= 1, caps
    sql(datasource, f"UPDATE dbo.sessions SET last_seen_ip = N'198.51.100.20' WHERE user_id = {outsider_id};")
    legacy = call("GET", "/admin/ips?q=198.51.100.20", admin)["addresses"]
    assert legacy[0]["ip"] == "198.51.100.20" and len(legacy[0]["fingerprint"]) == 10, legacy

    # automodVerifiedReport: a verified encrypted snapshot that matches the slur matcher deletes the
    # message and logs source "report". actOnVerifiedReports defaults on; turning it off stores the report only.
    from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
    from cryptography.hazmat.primitives.ciphers.aead import AESGCM

    def b64url(data):
        return base64.urlsafe_b64encode(data).rstrip(b"=").decode()

    def ed_pair():
        secret = Ed25519PrivateKey.generate()
        return secret, b64url(secret.public_key().public_bytes_raw())

    def sign(secret, message):
        return b64url(secret.sign(message.encode()))

    author_identity, author_pub = ed_pair()
    import hashlib
    device_secret, device_pub = ed_pair()
    device_id = b64url(hashlib.sha256(base64.urlsafe_b64decode(device_pub + "==")).digest()[:16])
    prekey = b64url(os.urandom(32))
    call("PUT", "/users/@me/e2ee/identity", owner, {"public_key": author_pub})
    call("POST", "/users/@me/e2ee/devices", owner, {
        "device_id": device_id, "signing_key": device_pub, "name": "report",
        "identity_signature": sign(author_identity, f"fosscord-e2ee/v1/device\n{owner_id}\n{device_id}\n{device_pub}"),
        "prekey": {"id": 1, "public_key": prekey, "signature": sign(device_secret, f"fosscord-e2ee/v1/prekey\n{device_id}\n1\n{prekey}")},
    })
    slur = "the hard r: n1gg3r"
    key, iv, nonce = os.urandom(32), os.urandom(12), "report-slur"
    aad = f"fosscord-e2ee/v1/msg\n{text}\n{owner_id}\n{device_id}\nn:{nonce}".encode()
    sealed = AESGCM(key).encrypt(iv, json.dumps({"content": slur}).encode(), aad)
    signed = ["fosscord-e2ee/v1/sig", text, str(owner_id), "n:" + nonce, 1, "x25519-hpke-aes256gcm-ed25519",
              device_id, None, b64url(iv), b64url(sealed), []]
    envelope = {"v": 1, "alg": "x25519-hpke-aes256gcm-ed25519", "sender_device": device_id,
                "iv": b64url(iv), "ct": b64url(sealed), "keys": [], "sig": sign(device_secret, json.dumps(signed, separators=(",", ":"), ensure_ascii=False))}
    message_id = 992000000000000201
    sql(datasource, f"""
        INSERT dbo.messages (id, channel_id, guild_id, author_id, content, type, embeds, reactions, nonce, encrypted)
        VALUES ({message_id}, {text}, {gid}, {owner_id}, N'locked', 0, N'[]', N'[]', N'report-slur', N'{json.dumps(envelope)}');
    """)
    invite = call("POST", f"/channels/{text}/invites", owner, {}, expected=201)
    call("POST", "/invites/" + invite["code"], outsider)
    menu = call("GET", "/reporting/menu/message", outsider)
    reason = menu["nodes"][str(menu["root_node_id"])]["children"][0][1]
    reported = call("POST", "/reporting/message", outsider, {
        "name": "message", "version": menu["version"], "variant": menu["variant"], "language": "en",
        "breadcrumbs": [menu["root_node_id"], reason], "message_id": str(message_id), "channel_id": text,
        "e2ee_content_key": b64url(key),
    })
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.messages WHERE id = {message_id};") == "0"
    logged = sql(datasource, f"SELECT [rule] + '|' + action + '|' + source FROM dbo.instance_automod_log WHERE report_id = {reported['id']};")
    assert logged == "hard_r|suspend|report", logged
    checks += 1
    call("PATCH", "/admin/automod/settings", admin, {"slurs": {"actOnVerifiedReports": False}})
    spared_id = 992000000000000202
    sql(datasource, f"""
        INSERT dbo.messages (id, channel_id, guild_id, author_id, content, type, embeds, reactions, nonce, encrypted)
        VALUES ({spared_id}, {text}, {gid}, {owner_id}, N'locked', 0, N'[]', N'[]', N'report-slur', N'{json.dumps(envelope)}');
    """)
    call("POST", "/reporting/message", outsider, {
        "name": "message", "version": menu["version"], "variant": menu["variant"], "language": "en",
        "breadcrumbs": [menu["root_node_id"], reason], "message_id": str(spared_id), "channel_id": text,
        "e2ee_content_key": b64url(key),
    })
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.messages WHERE id = {spared_id};") == "1"
    checks += 1

    print(f"PASS: {checks} automod policy catalog checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    # LocalDB returns os error 5 for a Python TemporaryDirectory. A plain directory works.
    directory = Path(os.environ.get("TEMP", r"D:\Users\Administrator\AppData\Local\Temp")) / "opencode" / ("automod-" + uuid4().hex[:8])
    directory.mkdir(parents=True, exist_ok=True)
    try:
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
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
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
