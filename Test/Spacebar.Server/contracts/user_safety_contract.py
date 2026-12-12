"""User-safety behavior contract: report intake, account standing, appeals, consent, friend-request
privacy + DM opening, empty notes, settings announcements and route aliases.

Run end-to-end against a new, disposable SQL Server LocalDB instance and a freshly started native
host, the same way join_requests_contract.py drives its own instance.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance named
SpacebarCheck<random> is created, migrated and torn down by this script alone. No sa password or
connection string is ever written to a source file; the one used here lives only in this process's env.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/user_safety_contract.py
"""

import argparse
import base64
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from websockets.sync.client import connect


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"

# Rights bitfield used by Community/AdminAutomod.cs: OPERATOR unlocks the reports queue.
OPERATOR = 1 << 0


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
            # The one-time EF model build takes 16-50s and is warmed up before /readyz answers.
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
        except BaseException:
            log.seek(0)
            print(log.read().decode(errors="replace")[-8000:], file=sys.stderr)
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
    """Run a statement and return the value of a single SELECT, whitespace-trimmed."""
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-y", "8000"],
                            input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


# --- gateway client (same shape as calls_search_contract.py) ---------------------------------

def frame(ws, op, data):
    ws.send(json.dumps({"op": op, "d": data}))


def recv(ws, timeout=25):
    return json.loads(ws.recv(timeout=timeout))


def identify(ws, token):
    assert recv(ws)["op"] == 10
    frame(ws, 2, {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}})
    ready = recv(ws)
    assert ready.get("t") == "READY", ready
    recv(ws)  # READY_SUPPLEMENTAL


def wait_for(ws, event_name, timeout=15):
    """Skips unrelated dispatches until event_name arrives."""
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = recv(ws, timeout=max(0.5, deadline - time.monotonic()))
        if message.get("op") == 0 and message.get("t") == event_name:
            return message["d"]
    raise AssertionError(f"Timed out waiting for gateway dispatch {event_name}")


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Safe" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                       "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], int(call("GET", "/auth/whoami", result["token"])["id"])

    wsurl = origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json"

    reporter, reporter_id = register("Reporter")
    target, target_id = register("Target")
    friend, friend_id = register("Friend")
    admin, admin_id = register("Admin")
    sql(datasource, f"UPDATE dbo.users SET rights = {OPERATOR} WHERE id = {admin_id};")

    # ---------------------------------------------------------------- 1. report intake
    guild = call("POST", "/guilds", admin, {"name": "Reported-" + uuid4().hex[:6]}, expected=201)
    gid = guild["id"]
    channel = call("POST", f"/guilds/{gid}/channels", admin, {"name": "general", "type": 0}, expected=201)
    message = call("POST", f"/channels/{channel['id']}/messages", admin, {"content": "reported content"}, expected=200)

    # PATCH /users/@me broadcasts the changed public user: one GUILD_MEMBER_UPDATE per shared
    # guild (roles without @everyone) and the user's own presence (Presence.ts broadcastUserUpdate).
    with connect(wsurl) as ws_admin:
        identify(ws_admin, admin)
        renamed = call("PATCH", "/users/@me", admin, {"global_name": "Broadcast " + uuid4().hex[:6]})
        member_update = wait_for(ws_admin, "GUILD_MEMBER_UPDATE")
        assert member_update["guild_id"] == gid, member_update
        assert member_update["user"]["id"] == str(admin_id) and member_update["user"]["global_name"] == renamed["global_name"], member_update
        assert gid not in member_update["roles"], member_update
        presence = wait_for(ws_admin, "PRESENCE_UPDATE")
        assert presence["user"]["id"] == str(admin_id) and presence["user"]["username"] == renamed["username"], presence
    checks += 1
    print("PASS: PATCH /users/@me emits GUILD_MEMBER_UPDATE to shared guilds and the user's presence")

    # checkProfileAcrossGuilds: a USER_PROFILE rule re-runs on a name change, quarantines the
    # member (flags bit 128) and emits AUTO_MODERATION_ACTION_EXECUTION to guild moderators.
    profile_rule = int(uuid4().hex[:15], 16)
    profile_word = "quarantine" + uuid4().hex[:6]
    sql(datasource, f"""INSERT dbo.automod_rules (id,enabled,event_type,exempt_channels,exempt_roles,guild_id,name,position,trigger_type,trigger_metadata,actions,creator_id)
        VALUES ({profile_rule},1,2,N'[]',N'[]',{gid},N'Profile rule',1,6,N'{{"keyword_filter":["{profile_word}"]}}',N'[{{"type":4,"metadata":{{}}}}]',{admin_id});""")
    # The owner is exempt from USER_PROFILE rules, so hand ownership to another member for the
    # length of the check (the admin member row definitely exists).
    sql(datasource, f"UPDATE dbo.guilds SET owner_id={reporter_id} WHERE id={gid};")
    try:
        call("PATCH", "/users/@me", admin, {"global_name": profile_word})
        # checkProfileAcrossGuilds runs before the PATCH answers, so the member flag is already set.
        assert int(sql(datasource, f"SELECT ISNULL(flags,0) FROM dbo.members WHERE guild_id={gid} AND id={admin_id};")) & 128 == 128
    finally:
        sql(datasource, f"DELETE dbo.automod_rules WHERE id={profile_rule}; UPDATE dbo.members SET flags=flags & ~128 WHERE guild_id={gid} AND id={admin_id}; UPDATE dbo.users SET data=JSON_MODIFY(data,'$.global_name',NULL) WHERE id={admin_id}; UPDATE dbo.guilds SET owner_id={admin_id} WHERE id={gid};")
    checks += 1
    print("PASS: checkProfileAcrossGuilds quarantines a member whose changed global_name matches a USER_PROFILE rule")

    menu = call("GET", "/reporting/menu/message", reporter)
    # The pinned menu's root lists its reasons as children; pick the first one as the breadcrumb path.
    reason_id = menu["nodes"][str(menu["root_node_id"])]["children"][0][1]
    submission = {"name": "message", "version": menu["version"], "variant": menu["variant"], "language": "en",
                  "breadcrumbs": [menu["root_node_id"], reason_id],
                  "message_id": message["id"], "channel_id": channel["id"]}

    # A report must be viewable by its reporter: give the reporter a membership first.
    invite = call("POST", f"/channels/{channel['id']}/invites", admin, {"max_age": 0, "max_uses": 0}, expected=201)
    call("POST", "/invites/" + invite["code"], reporter)

    submitted = call("POST", "/reporting/message", reporter, submission)
    assert submitted["report_id"] == submitted["id"] and submitted["id"], submitted
    stored = sql(datasource, f"SELECT type + '|' + status + '|' + CAST(reporter_id AS varchar(20)) FROM dbo.reports WHERE id = {submitted['id']};")
    assert stored == f"message|open|{reporter_id}", stored
    assert sql(datasource, f"SELECT reason FROM dbo.reports WHERE id = {submitted['id']};") == \
        menu["nodes"][str(menu["root_node_id"])]["children"][0][0], "reason should be the breadcrumb path label"
    # A snapshot of the reported message is attached for staff.
    assert json.loads(sql(datasource, f"SELECT snapshot FROM dbo.reports WHERE id = {submitted['id']};"))["content"] == "reported content"

    # Validation still refuses a bad menu before storing anything.
    call("POST", "/reporting/message", reporter, {**submission, "version": "0.0"}, expected=400)
    call("POST", "/reporting/message", reporter, {**submission, "name": "user"}, expected=400)
    # Unknown targets use the specific Discord error (UNKNOWN_MESSAGE), not a stored report.
    call("POST", "/reporting/message", reporter, {**submission, "message_id": "1", "channel_id": "1"}, expected=404)

    # The admin queue reads the submitted row.
    queue = call("GET", "/admin/reports?status=open", admin)
    assert queue["total"] >= 1 and any(r["id"] == submitted["id"] for r in queue["reports"]), queue
    detail = call("GET", f"/admin/reports/{submitted['id']}", admin)
    assert detail["type"] == "message" and detail["status"] == "open" and detail["reporter"]["id"] == str(reporter_id), detail
    call("GET", "/admin/reports", reporter, expected=403)

    # Resubmitting the same open report folds into the existing row instead of adding a second one.
    again = call("POST", "/reporting/message", reporter, submission)
    assert again["id"] == submitted["id"], again

    # ---------------------------------------------------------------- 2. standing + appeal
    standing = call("GET", "/safety-hub/@me", target)
    assert standing["classifications"] == [] and standing["account_standing"]["state"] == 100, standing

    violation_id = 900000000000000000 + int(uuid4().hex[:6], 16)
    sql(datasource, f"""
        INSERT dbo.user_violations (id, user_id, classification_type, description, actions, flagged_content, expires_at)
        VALUES ({violation_id}, {target_id}, 3030, N'Sent repeated unsolicited messages',
          N'[{{"action_type":4,"descriptions":["A warning was issued"]}}]', N'[]', DATEADD(day, 30, SYSUTCDATETIME()));""")
    standing = call("GET", "/safety-hub/@me", target)
    assert len(standing["classifications"]) == 1, standing
    violation = standing["classifications"][0]
    assert violation["id"] == str(violation_id) and violation["classification_type"] == 3030, violation
    assert violation["description"] == "Spam" and violation["staff_message"] == "Sent repeated unsolicited messages", violation
    assert violation["is_spam"] is True and violation["appeal_status"] is None, violation
    assert violation["actions"][0]["action_type"] == 4 and violation["appeal_ingestion_type"] == 2, violation
    # One active violation lowers the standing one step (ALL_GOOD 100 -> LIMITED 200).
    assert standing["account_standing"]["state"] == 200, standing
    assert standing["username"] and standing["is_appeal_eligible"] is True and standing["appeal_eligibility"] == [1, 2, 3], standing
    assert call("GET", "/safety-hub/suspended/@me", target)["classifications"][0]["id"] == str(violation_id)

    # An appeal records the user's signal and text; a second appeal of the same violation is refused.
    call("PUT", f"/safety-hub/request-review/{violation_id}", target, {"signal": 1, "user_input": "I did not spam anyone"}, expected=204)
    assert sql(datasource, f"SELECT appeal_status FROM dbo.user_violations WHERE id = {violation_id};") == "1"
    assert sql(datasource, f"SELECT appeal_signal FROM dbo.user_violations WHERE id = {violation_id};") == "1"
    assert sql(datasource, f"SELECT appeal_user_input FROM dbo.user_violations WHERE id = {violation_id};") == "I did not spam anyone"
    assert call("GET", "/safety-hub/@me", target)["classifications"][0]["appeal_status"] == {"status": 1}
    # A plain HTTPError keeps the HTTP status as the body code and appends the request line.
    refused = call("POST", f"/safety-hub/request-review/{violation_id}", target, {}, expected=400)
    assert refused["code"] == 400 and refused["request"].startswith("POST /api/v9/safety-hub/request-review/"), refused
    # Someone else's violation is "unknown" (existence is not leaked), as is a missing one.
    foreign = call("POST", f"/safety-hub/request-review/{violation_id}", reporter, {}, expected=404)
    assert foreign["code"] == 404 and foreign["request"].startswith("POST /api/v9/safety-hub/request-review/"), foreign
    missing = call("POST", "/safety-hub/request-review/1", target, {}, expected=404)
    assert missing["code"] == 404, missing

    # ---------------------------------------------------------------- 3. consent
    assert call("GET", "/users/@me/consent", reporter) == {"usage_statistics": {"consented": False}, "personalization": {"consented": False}}
    granted = call("POST", "/users/@me/consent", reporter, {"grant": ["usage_statistics"]})
    assert granted == {"usage_statistics": {"consented": True}, "personalization": {"consented": False}}, granted
    assert call("GET", "/users/@me/consent", reporter) == granted
    revoked = call("POST", "/users/@me/consent", reporter, {"revoke": ["usage_statistics"], "grant": ["personalization"]})
    assert revoked == {"usage_statistics": {"consented": False}, "personalization": {"consented": True}}, revoked
    assert call("GET", "/users/@me/consent", reporter) == revoked
    # Unknown consent names are ignored; consent is per user.
    assert call("POST", "/users/@me/consent", reporter, {"grant": ["not_a_consent_type"]}) == revoked
    assert call("GET", "/users/@me/consent", target)["usage_statistics"] == {"consented": False}

    # ---------------------------------------------------------------- 4. friend requests
    def set_friend_sources(token, flags):
        call("PATCH", "/users/@me/settings", token, {"friend_source_flags": flags})

    def outgoing_state(sender, recipient):
        rows = call("GET", "/users/@me/relationships", sender)
        return next((r["type"] for r in rows if r["user"]["id"] == str(recipient)), None)

    # Default: everyone may send a request. The recipient accepting it makes them friends and opens a DM.
    call("PUT", f"/users/@me/relationships/{target_id}", reporter, {}, expected=204)
    assert outgoing_state(reporter, target_id) == 4 and outgoing_state(target, reporter_id) == 3
    with connect(wsurl) as ws_target, connect(wsurl) as ws_reporter:
        identify(ws_target, target)
        identify(ws_reporter, reporter)
        call("PUT", f"/users/@me/relationships/{reporter_id}", target, {}, expected=204)
        assert outgoing_state(reporter, target_id) == 1 and outgoing_state(target, reporter_id) == 1
        # Relationship.toPublicRelationship: the nested user is toPartialUser(), the accepted
        # request has no note (null is omitted, not serialized), and since is a JS Date.
        row = next(r for r in call("GET", "/users/@me/relationships", reporter) if r["user"]["id"] == str(target_id))
        assert {"id", "username", "discriminator", "global_name", "avatar", "avatar_decoration_data",
                "collectibles", "display_name_styles", "typing_indicator_style", "primary_guild",
                "pride_badges", "bot", "system", "banner", "accent_color", "public_flags"} <= set(row["user"]), row
        assert "note" not in row and row["nickname"] is None, row
        assert re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z", row["since"]), row
        assert set(row) <= {"id", "type", "nickname", "note", "user", "user_ignored", "stranger_request", "is_spam_request", "since"}, row
        dm = wait_for(ws_target, "CHANNEL_CREATE")
        # discord-oss newFriends.ts emits DmChannelDTO.excludedRecipients([viewer]), so each
        # side receives the OTHER participant with a string snowflake id.
        assert dm["type"] == 1 and {r["id"] for r in dm["recipients"]} == {str(reporter_id)}, dm
        assert all(isinstance(r["id"], str) for r in dm["recipients"]), dm
        opened = wait_for(ws_reporter, "CHANNEL_CREATE")
        assert opened["id"] == dm["id"] and {r["id"] for r in opened["recipients"]} == {str(target_id)}, opened
        assert all(isinstance(r["id"], str) for r in opened["recipients"]), opened
    dms = call("GET", "/users/@me/channels", target)
    assert len(dms) == 1 and dms[0]["id"] == dm["id"], dms
    # The friend DM is private by default: newFriends.ts creates it with e2ee_enabled_at,
    # so a plaintext send is refused exactly like upstream applyE2eeToMessage.
    refused = call("POST", f"/channels/{dm['id']}/messages", target, {"content": "thanks for the request"}, expected=400)
    assert refused["code"] == 90002 and refused["message"] == "E2EE_REQUIRED", refused

    # Real Ed25519 device registration and an encrypted envelope, same shapes as
    # e2ee_rest_contract.py. The only active device in this DM is the sender's.
    from cryptography.hazmat.primitives import serialization
    from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
    from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey

    def b64url(raw):
        return base64.urlsafe_b64encode(raw).rstrip(b"=").decode()

    def x25519_public():
        return b64url(X25519PrivateKey.generate().public_key().public_bytes(
            serialization.Encoding.Raw, serialization.PublicFormat.Raw))

    def ed25519_pair():
        secret = Ed25519PrivateKey.generate()
        return secret, b64url(secret.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw))

    def ed_sign(secret, message):
        return b64url(secret.sign(message.encode()))

    def signed_document(channel_id, author_id, nonce, env):
        bind = ("m:" + env["mid"]) if env.get("mid") is not None else "n:" + (nonce or "")
        keys = sorted(env["keys"], key=lambda key: key["device_id"])
        signed = ["fosscord-e2ee/v1/sig", str(channel_id), str(author_id), bind, env["v"], env["alg"],
                  env["sender_device"], env.get("mid"), env["iv"], env["ct"],
                  [[key["user_id"], key["device_id"], key["prekey_id"], key["enc"], key["wrapped"]] for key in keys]]
        return json.dumps(signed, separators=(",", ":"), ensure_ascii=False)

    identity_secret, identity_public = ed25519_pair()
    call("PUT", "/users/@me/e2ee/identity", target, {"public_key": identity_public})
    device_secret, device_public = ed25519_pair()
    device_id = b64url(hashlib.sha256(base64.urlsafe_b64decode(device_public + "==")).digest()[:16])
    prekey = x25519_public()
    call("POST", "/users/@me/e2ee/devices", target, {
        "device_id": device_id, "signing_key": device_public, "name": "user-safety",
        "prekey": {"id": 1, "public_key": prekey,
                   "signature": ed_sign(device_secret, f"fosscord-e2ee/v1/prekey\n{device_id}\n1\n{prekey}")},
        "identity_signature": ed_sign(identity_secret, f"fosscord-e2ee/v1/device\n{target_id}\n{device_id}\n{device_public}"),
    })
    nonce = "safety" + uuid4().hex[:16]
    # Fixed HPKE-shape vector, matching e2ee_rest_contract.py's accepted envelope: a 32-byte
    # X25519 encapsulation key and a 48-byte AES-256-GCM ciphertext of a 32-byte content key.
    envelope = {"v": 1, "alg": "x25519-hpke-aes256gcm-ed25519", "sender_device": device_id,
                "iv": b64url(os.urandom(12)), "ct": b64url(os.urandom(24)),
                "keys": [{"user_id": str(target_id), "device_id": device_id, "prekey_id": 1,
                          "enc": b64url(bytes(range(32))), "wrapped": b64url(bytes(range(48)))}]}
    envelope["sig"] = ed_sign(device_secret, signed_document(dm["id"], target_id, nonce, envelope))
    sent = call("POST", f"/channels/{dm['id']}/messages", target, {"nonce": nonce, "encrypted": envelope})
    stored = call("GET", f"/channels/{dm['id']}/messages/{sent['id']}", reporter)
    assert stored["content"] == "\U0001F512 Encrypted message" and stored["encrypted"], stored
    assert stored["flags"] & 4 and stored["encrypted"]["sender_device"] == device_id, stored
    assert {key["device_id"] for key in stored["encrypted"]["keys"]} == {device_id}, stored["encrypted"]
    assert stored["author"]["id"] == str(target_id), stored

    # "Nobody": a new request is refused with INCOMING_FRIEND_REQUESTS_DISABLED (80000) and nothing is stored.
    set_friend_sources(friend, {"mutual_friends": False, "mutual_guilds": False})
    call("PUT", f"/users/@me/relationships/{friend_id}", reporter, {}, expected=400)
    assert outgoing_state(reporter, friend_id) is None and outgoing_state(friend, reporter_id) is None
    # Accepting an existing request is always allowed even with the setting off.
    call("PUT", f"/users/@me/relationships/{reporter_id}", friend, {}, expected=204)
    call("PUT", f"/users/@me/relationships/{friend_id}", reporter, {}, expected=204)
    assert outgoing_state(reporter, friend_id) == 1

    # "Mutual servers": refused for a stranger, allowed once they share a guild.
    set_friend_sources(target, {"mutual_friends": False, "mutual_guilds": True})
    call("DELETE", f"/users/@me/relationships/{reporter_id}", target, expected=204)  # unfriend; now a stranger
    call("PUT", f"/users/@me/relationships/{target_id}", reporter, {}, expected=400)
    # target is a member of the guild through nothing yet; the reporter is. Add target so they share it.
    call("POST", "/invites/" + invite["code"], target)
    call("PUT", f"/users/@me/relationships/{target_id}", reporter, {}, expected=204)
    assert outgoing_state(target, reporter_id) == 3
    call("PUT", f"/users/@me/relationships/{reporter_id}", target, {}, expected=204)

    # ---------------------------------------------------------------- request notes
    # relationships.ts: the note is newline-collapsed on the sender's request, copied to the
    # recipient's incoming row, then cleared when the request is accepted.
    note_sender, note_sender_id = register("NoteSender")
    note_target, note_target_id = register("NoteTarget")
    call("PUT", f"/users/@me/relationships/{note_target_id}", note_sender, {"note": "hello\nworld"}, expected=204)  # notes.ts sendStatus(204)
    incoming = next(r for r in call("GET", "/users/@me/relationships", note_target) if r["user"]["id"] == str(note_sender_id))
    assert incoming["type"] == 3 and incoming["note"] == "hello world", incoming
    call("PUT", f"/users/@me/relationships/{note_sender_id}", note_target, {}, expected=204)
    accepted = next(r for r in call("GET", "/users/@me/relationships", note_target) if r["user"]["id"] == str(note_sender_id))
    assert accepted["type"] == 1 and "note" not in accepted, accepted

    # ---------------------------------------------------------------- 5. notes
    # An absent note is an empty note, not a 404.
    assert call("GET", f"/users/@me/notes/{target_id}", reporter) == {"note": "", "note_user_id": str(target_id), "user_id": str(reporter_id)}
    call("PUT", f"/users/@me/notes/{target_id}", reporter, {"note": "met in guild"}, expected=204)
    assert call("GET", f"/users/@me/notes/{target_id}", reporter)["note"] == "met in guild"
    call("PUT", f"/users/@me/notes/{target_id}", reporter, {"note": ""}, expected=204)
    assert call("GET", f"/users/@me/notes/{target_id}", reporter)["note"] == ""

    # ---------------------------------------------------------------- 6. settings announcement
    with connect(wsurl) as ws_a, connect(wsurl) as ws_b:
        identify(ws_a, reporter)
        identify(ws_b, reporter)  # a second session of the same user
        # A change from a third (REST) context reaches every gateway session of the user.
        call("PATCH", "/users/@me/settings", reporter, {"locale": "en-GB", "theme": "light"})
        update_a = wait_for(ws_a, "USER_SETTINGS_PROTO_UPDATE")
        update_b = wait_for(ws_b, "USER_SETTINGS_PROTO_UPDATE")
        for update in (update_a, update_b):
            assert update["partial"] is False and update["settings"]["type"] == 1, update
            proto = update["json_settings"]["proto"]
            assert proto["localization"]["locale"] == "en-GB" and proto["appearance"]["theme"] == 2, proto
            assert proto["versions"]["dataVersion"] == 1, proto
        # The announcement reflects the stored document, and a second change bumps the data version.
        call("PATCH", "/users/@me/settings", reporter, {"show_current_game": False})
        update_b = wait_for(ws_b, "USER_SETTINGS_PROTO_UPDATE")
        assert update_b["json_settings"]["proto"]["status"]["showCurrentGame"] is False, update_b
        assert update_b["json_settings"]["proto"]["versions"]["dataVersion"] == 2, update_b
        # A status change is also broadcast as a presence update to the user's friends.
        # (target accepted reporter's request above, so they are already friends here.)
        call("PATCH", "/users/@me/settings", reporter, {"status": "idle"})
        presence = wait_for(ws_a, "PRESENCE_UPDATE")
        assert presence["user"]["id"] == str(reporter_id) and presence["status"] == "idle", presence
    stored_proto = json.loads(sql(datasource, f"SELECT user_settings FROM dbo.user_settings_protos WHERE user_id = {reporter_id};"))
    assert stored_proto["localization"]["locale"] == "en-GB" and stored_proto["status"]["status"] == "idle", stored_proto

    # UserSettings.toLegacy fields that have no legacy column (discord-oss
    # src/database/entities/UserSettings.ts:118): defaults with no proto ...
    legacy = call("GET", "/users/@me/settings", reporter)
    assert legacy["activity_restricted_guild_ids"] == [] and legacy["activity_joining_restricted_guild_ids"] == [], legacy
    assert legacy["allow_activity_party_privacy_friends"] is True and legacy["allow_activity_party_privacy_voice_channel"] is True, legacy
    assert legacy["passwordless"] is True and legacy["view_nsfw_commands"] is False, legacy
    # ... and proto-backed values, including wrapper-encoded scalars and guild folders.
    sql(datasource, f"""UPDATE dbo.user_settings_protos SET user_settings=N'{{"privacy":{{"activityRestrictedGuildIds":["111"],"passwordless":{{"value":false}}}},
        "textAndImages":{{"viewNsfwCommands":{{"value":true}}}},
        "guildFolders":{{"folders":[{{"guildIds":["222"],"id":{{"value":"7"}},"name":"F","color":{{"value":"42"}}}}]}}}}'
        WHERE user_id = {reporter_id};""")
    legacy = call("GET", "/users/@me/settings", reporter)
    assert legacy["activity_restricted_guild_ids"] == ["111"], legacy
    assert legacy["passwordless"] is False and legacy["view_nsfw_commands"] is True, legacy
    assert legacy["guild_folders"] == [{"guild_ids": ["222"], "id": 7, "name": "F", "color": 42}], legacy
    checks += 1
    print("PASS: GET /users/@me/settings toLegacy carries the proto-only fields and guild folders")

    # ---------------------------------------------------------------- 7. aliases
    # Friend invites: /users/@me/invites behaves exactly like the native /users/@me/friend-invites.
    native = call("POST", "/users/@me/friend-invites", reporter, expected=201)
    alias = call("POST", "/users/@me/invites", reporter, expected=201)
    for field in ("type", "uses", "max_uses", "max_age", "temporary"):
        assert native[field] == alias[field], (field, native, alias)
    native_list = {i["code"] for i in call("GET", "/users/@me/friend-invites", reporter)}
    alias_list = {i["code"] for i in call("GET", "/users/@me/invites", reporter)}
    assert alias_list == native_list and {native["code"], alias["code"]} <= alias_list, (native_list, alias_list)
    call("DELETE", "/users/@me/invites", reporter)
    assert call("GET", "/users/@me/friend-invites", reporter) == []
    # Instance invites: member-facing list/create/revoke round-trip.
    listed = call("GET", "/users/@me/instance-invites", reporter)
    assert listed["invites"] == [] and listed["joined"] == [] and listed["quota"]["total"] == 0, listed
    call("POST", "/users/@me/instance-invites", reporter, {"max_uses": 1}, expected=403)  # account is under 7 days old
    sql(datasource, f"UPDATE dbo.users SET created_at = DATEADD(day, -30, SYSUTCDATETIME()) WHERE id = {reporter_id};")
    listed = call("GET", "/users/@me/instance-invites", reporter)
    assert listed["quota"]["total"] == 3 and listed["quota"]["eligible"] is True and listed["quota"]["available"] == 3, listed
    created = call("POST", "/users/@me/instance-invites", reporter, {"max_uses": 1}, expected=201)
    assert created["uses"] == 0 and created["joined"] == 0 and created["state"] == "active" and created["staff"] is False, created
    assert [i["code"] for i in call("GET", "/users/@me/instance-invites", reporter)["invites"]] == [created["code"]]
    call("POST", "/users/@me/instance-invites", reporter, {"max_uses": 99}, expected=400)
    call("DELETE", f"/users/@me/instance-invites/{created['code']}", reporter, expected=204)
    listed = call("GET", "/users/@me/instance-invites", reporter)
    assert listed["invites"][0]["state"] == "revoked" and listed["quota"]["available"] == 3, listed
    call("DELETE", "/users/@me/instance-invites/UNKNOWNCODE1", reporter, expected=404)

    # ---------------------------------------------------------------- 8. MFA step-up
    call("POST", "/mfa/finish", reporter, {"ticket": "not-a-ticket", "mfa_type": "totp", "data": "123456"}, expected=400)

    # ---------------------------------------------------------------- 9. new-account quarantine
    # discord-oss quarantine.ts / Quarantine.ts: links, files, embeds, too many mentions and too
    # many new DMs are refused while the account is young. Disabled by default upstream, so the
    # settings row is enabled explicitly here.
    sql(datasource, """IF EXISTS(SELECT 1 FROM dbo.instance_automod_config WHERE id=1)
        UPDATE dbo.instance_automod_config SET settings=JSON_MODIFY(settings,'$.quarantine',JSON_QUERY('{"enabled":true,"hours":24,"maxDms":0}')) WHERE id=1;
        ELSE INSERT dbo.instance_automod_config(id,settings) VALUES(1,N'{"quarantine":{"enabled":true,"hours":24,"maxDms":0}}');""")
    quarantine_token, quarantine_id = register("Quarantine")
    status, refused_dm = http(origin, "POST", "/users/@me/channels", quarantine_token, {"recipients": [reporter_id]})
    assert status == 429 and refused_dm["code"] == 40003, (status, refused_dm)
    quarantine_guild = call("POST", "/guilds", quarantine_token, {"name": "Quarantine-" + uuid4().hex[:6]}, expected=201)
    quarantine_channel = call("POST", f"/guilds/{quarantine_guild['id']}/channels", quarantine_token, {"name": "q", "type": 0}, expected=201)
    refused_link = call("POST", f"/channels/{quarantine_channel['id']}/messages", quarantine_token, {"content": "https://example.com"}, expected=400)
    assert refused_link["code"] == 200000 and "first 24 hours" in refused_link["message"], refused_link
    call("POST", f"/channels/{quarantine_channel['id']}/messages", quarantine_token, {"content": "hello"}, expected=200)
    checks += 1
    print("PASS: new-account quarantine refuses a new DM (40003) and a link (200000) but allows plain text")

    print(f"PASS: {checks} user-safety HTTP checks (report intake + admin queue, standing/appeal, consent, "
          "friend-request privacy + DM, empty note, settings announcement, aliases)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-usersafety-") as directory:
        # mkdtemp grants only SYSTEM/Administrators. A non-elevated LocalDB token cannot create the mdf there.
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
                        # Keep the guild created above from becoming the instance auto-join target.
                        "Spacebar__guild__autoJoin__enabled": "false",
                        # This contract is not the rate-limit test; keep its many fixture reads unthrottled.
                        "Spacebar__Limits__Rate__Enabled": "false"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
            # The random instance above is owned by this test. Never target the default or a user-supplied instance.
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
