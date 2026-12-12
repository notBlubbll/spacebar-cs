"""Scheduled-event behavior contract.

By default this creates a disposable SpacebarCheck<random> LocalDB, migrates it and starts the
already-built server DLL on a free loopback port. Pass --origin only to reuse a loopback host
you already started and own.

    python Test/Spacebar.Server/contracts/scheduled_events_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll

The host must permit registration, guild creation and public-guild joins. Rows are unique to
this test. An optional --capacity pass also checks the 100-open-event cap.
"""

import argparse
import base64
import hashlib
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlencode, urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host, sql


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
        return response.status, json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None


def fetch(url):
    try:
        response = urlopen(url, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        return response.status, response.read(), dict(response.headers)


def raw_get(origin, path):
    with urlopen(origin + path, timeout=20) as response:
        return response.status, response.headers.get("Content-Type", "").split(";")[0], response.read()


def upload(origin, path, token, data, content_type="image/png", filename="event.png"):
    boundary = "----Zircord" + uuid4().hex
    body = (f"--{boundary}\r\n"
            f'Content-Disposition: form-data; name="file"; filename="{filename}"\r\n'
            f"Content-Type: {content_type}\r\n\r\n").encode() + data + f"\r\n--{boundary}--\r\n".encode()
    request = Request(origin + "/api/v9" + path, data=body, method="POST",
                      headers={"Content-Type": f"multipart/form-data; boundary={boundary}",
                               **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None


def run_contract(origin, capacity=False, sweep=False, datasource=None):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result.get("code") if isinstance(result, dict) else None)
        checks += 1
        return result

    def register(label):
        name = "Event" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, owner_id = register("Owner")
    creator, creator_id = register("Creator")
    viewer, viewer_id = register("Viewer")
    outsider, _ = register("Outsider")
    guild = call("POST", "/guilds", owner, {"name": "ScheduledEvents-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
    # Upstream's default @everyone role includes CREATE_EVENTS (discord-oss
    # src/database/entities/Guild.ts:553). Clear the event bits so the "viewer" below is
    # genuinely a non-manager and the 403 asserts the scheduled-events gate itself.
    everyone = next(role for role in call("GET", f"/guilds/{gid}/roles", owner) if role["id"] == gid)
    event_bits = (1 << 33) | (1 << 44)
    if int(everyone["permissions"]) & event_bits:
        call("PATCH", f"/guilds/{gid}/roles/{gid}", owner, {"permissions": str(int(everyone["permissions"]) & ~event_bits)})
    call("PUT", f"/guilds/{gid}/members/@me", creator)
    call("PUT", f"/guilds/{gid}/members/@me", viewer)
    base = f"/guilds/{gid}/scheduled-events"
    start = datetime.now(timezone.utc) + timedelta(days=2)

    def stamp(value):
        return value.isoformat(timespec="milliseconds").replace("+00:00", "Z")

    def external(**extra):
        return {"name": "Behavior contract", "entity_type": 3, "privacy_level": 2,
                "scheduled_start_time": stamp(start), "scheduled_end_time": stamp(start + timedelta(hours=1)),
                "entity_metadata": {"location": "Test venue"}, **extra}

    def audit_entry(action_type, target_id):
        query = urlencode({"action_type": action_type, "target_id": target_id})
        entries = call("GET", f"/guilds/{gid}/audit-logs?" + query, owner)["audit_log_entries"]
        assert len(entries) == 1, (action_type, target_id, entries)
        return entries[0]

    def audit_changes(entry):
        # "changes" may already be a native JSON array in the response, or a JSON-encoded string.
        raw = entry["changes"]
        return raw if isinstance(raw, list) else json.loads(raw)

    try:
        # Membership and creator-vs-moderator authorization are not based on resource IDs alone.
        # discord-oss Member.IsInGuildOrFail rejects a non-member as UNKNOWN_MEMBER (404 10007).
        denied = call("GET", base, outsider, expected=404)
        assert denied["code"] == 10007, denied
        call("POST", base, viewer, external(), expected=403)
        role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "Event creators", "permissions": str(1 << 44)})
        call("PUT", f"/guilds/{gid}/members/{creator_id}/roles/{role['id']}", owner, expected=204)
        item = call("POST", base, creator, external(recurrence_rule={"frequency": 3, "interval": 1}))
        event_id = item["id"]
        path = base + "/" + event_id
        assert item["creator_id"] == creator_id and item["status"] == 1 and item["user_count"] == 1
        assert "user_count" not in call("GET", path, viewer)
        assert call("GET", path + "?with_user_count=true", viewer)["user_count"] == 1
        call("PATCH", path, viewer, {"name": "Not allowed"}, 403)
        call("PATCH", path, creator, {"name": "Creator can edit"})

        # Audit log entries carry real before/after field diffs, not just an action marker.
        created = audit_entry(100, event_id)
        created_changes = {c["key"]: c for c in audit_changes(created)}
        assert created_changes["name"]["old_value"] is None and created_changes["name"]["new_value"] == "Behavior contract"
        first_edit = audit_entry(101, event_id)
        edit_changes = {c["key"]: c for c in audit_changes(first_edit)}
        assert edit_changes["name"]["old_value"] == "Behavior contract" and edit_changes["name"]["new_value"] == "Creator can edit"
        # A PATCH touching only "name" must not smuggle in phantom diffs (e.g. a timestamp
        # round-trip precision mismatch would silently show scheduled_start_time as "changed").
        assert set(edit_changes) == {"name"}, edit_changes

        # Event image upload goes through the media pipeline: the response carries the content
        # hash, and that hash is what GET/list expose in "image".
        png = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=")
        upload_status, uploaded = upload(origin, path + "/images", creator, png)
        checks += 1
        assert upload_status == 200 and isinstance(uploaded["id"], str) and uploaded["content_type"] == "image/png", (upload_status, uploaded)
        # The URL is the CDN key the read route serves: content-addressed hash, same event id, byte size.
        assert uploaded["id"] == hashlib.md5(png).hexdigest() and uploaded["size"] == len(png), uploaded
        assert uploaded["url"].endswith(f"/guild-events/{event_id}/{uploaded['id']}"), uploaded["url"]
        assert upload(origin, path + "/images", viewer, png)[0] == 403
        assert upload(origin, path + "/images", creator, b"not an image", "text/plain", "x.txt")[0] == 400
        checks += 2
        # The upload's URL must resolve through the CDN mount with the stored bytes and an image type.
        cdn_status, cdn_body, cdn_headers = fetch(uploaded["url"])
        assert cdn_status == 200 and cdn_body == png and cdn_headers.get("Content-Type", "").startswith("image/"), (uploaded["url"], cdn_status, cdn_headers, len(cdn_body))
        checks += 1
        assert call("GET", path, viewer)["image"] == uploaded["id"]
        assert next(e for e in call("GET", base, viewer) if e["id"] == event_id)["image"] == uploaded["id"]
        status, content_type, served = raw_get(origin, f"/cdn/guild-events/{event_id}/{uploaded['id']}")
        assert status == 200 and content_type == "image/png" and served.startswith(b"\x89PNG"), (status, content_type, len(served))
        checks += 1

        # The JSON data-URI form of the same upload (upstream handleFile) stores the hash and
        # replaces/deletes the previous file through the media store.
        data_uri = "data:image/png;base64," + base64.b64encode(png).decode()
        patched = call("PATCH", path, creator, {"image": data_uri})
        assert isinstance(patched["image"], str) and patched["image"], patched
        assert call("GET", path, viewer)["image"] == patched["image"]
        status, content_type, served = raw_get(origin, f"/cdn/guild-events/{event_id}/{patched['image']}")
        assert status == 200 and content_type == "image/png" and served.startswith(b"\x89PNG"), (status, content_type, len(served))
        checks += 1
        cleared = call("PATCH", path, creator, {"image": None})
        assert cleared["image"] is None, cleared
        call("PATCH", path, creator, {"image": "data:text/plain;base64,bm90IGFuIGltYWdl"}, 400)
        # The data-URI length is checked against cdn_maxAttachmentSize before any decoding, so a
        # lowered cap rejects an otherwise valid PNG with the same 400 as an oversized upload.
        if datasource:
            sql(datasource, "MERGE dbo.config AS t USING (SELECT N'cdn_maxAttachmentSize' AS [key]) AS s ON t.[key]=s.[key] WHEN MATCHED THEN UPDATE SET [value]=N'1024' WHEN NOT MATCHED THEN INSERT([key],[value]) VALUES(N'cdn_maxAttachmentSize',N'1024');")
            try:
                oversized = "data:image/png;base64," + base64.b64encode(png).decode() + "A" * 2048
                call("PATCH", path, creator, {"image": oversized}, 400)
            finally:
                sql(datasource, "DELETE dbo.config WHERE [key]=N'cdn_maxAttachmentSize';")

        owner_event = call("POST", base, owner, external(name="Owner event"))
        call("PATCH", base + "/" + owner_event["id"], creator, {"name": "Cannot manage another creator"}, 403)
        call("DELETE", base + "/" + owner_event["id"], creator, expected=403)
        call("DELETE", base + "/" + owner_event["id"], owner, expected=204)
        call("PATCH", path, owner, {"name": "Owner can moderate"})

        # Invalid time/type/channel references are rejected, not converted into empty success.
        call("POST", base, owner, external(scheduled_end_time=stamp(start - timedelta(seconds=1))), 400)
        call("POST", base, owner, external(scheduled_start_time=stamp(datetime.now(timezone.utc) - timedelta(days=1))), 400)
        call("POST", base, owner, external(entity_type=9), 400)
        call("POST", base, owner, external(entity_metadata=None), 400)
        call("POST", base, owner, external(privacy_level=1), 400)
        call("POST", base, owner, external(recurrence_rule={"frequency": 3, "interval": 0}), 400)

        # RSVP retries and concurrent upserts remain a single interested record.
        with ThreadPoolExecutor(max_workers=6) as pool:
            results = list(pool.map(lambda _: http(origin, "PUT", path + "/users/@me", viewer, {}), range(12)))
        assert all(status in (200, 409) for status, _ in results)
        call("PUT", path + "/users/@me", viewer, {})
        counts = call("GET", path + "/users/counts", viewer)
        assert counts["guild_scheduled_event_count"] == 2
        users = call("GET", path + "/users?with_member=true", viewer)
        assert len(users) == 2 and all(isinstance(u["user_id"], str) for u in users)
        assert all("email" not in u.get("user", {}) and "token" not in u.get("user", {}) for u in users)
        call("DELETE", path + "/users/@me", viewer, expected=204)
        call("DELETE", path + "/users/@me", viewer, expected=204)
        assert call("GET", path + "/users/counts", viewer)["guild_scheduled_event_count"] == 1

        # Exception upsert, override opt-out count, isolation and cleanup.
        exception = call("POST", path + "/exceptions", creator, {"original_scheduled_start_time": stamp(start + timedelta(days=1))})
        exception_id = exception["event_exception_id"]
        same = call("POST", path + "/exceptions", creator, {"original_scheduled_start_time": stamp(start + timedelta(days=1)), "is_canceled": True})
        assert same["event_exception_id"] == exception_id
        call("PATCH", path + "/exceptions/" + exception_id, creator, {"is_canceled": False})
        occurrence = path + "/" + exception_id + "/users"
        call("PUT", occurrence + "/@me", creator, {"response": 0})
        query = urlencode({"guild_scheduled_event_exception_ids": exception_id})
        assert call("GET", path + "/users/counts?" + query, creator)["guild_scheduled_event_exception_counts"][exception_id] == 0
        call("PUT", occurrence + "/@me", viewer, {})
        assert len(call("GET", occurrence, viewer)) == 1
        call("PUT", path + "/999/users/@me", viewer, {}, 404)
        mine = call("GET", "/users/@me/scheduled-events?" + urlencode({"guild_ids": gid}), creator)
        assert any(row["guild_scheduled_event_id"] == event_id for row in mine)
        call("DELETE", path + "/exceptions/" + exception_id, creator, expected=204)
        call("GET", occurrence, viewer, expected=404)

        other_guild = call("POST", "/guilds", owner, {"name": "OtherEventGuild-" + uuid4().hex[:8]}, expected=201)
        other_id = other_guild["id"]
        try:
            foreign = call("POST", f"/guilds/{other_id}/channels", owner, {"name": "foreign-voice", "type": 2}, expected=201)
            call("POST", base, owner, {"name": "Cross guild", "entity_type": 2, "channel_id": foreign["id"], "scheduled_start_time": stamp(start)}, 400)
            call("GET", f"/guilds/{other_id}/scheduled-events/{event_id}", owner, expected=404)
        finally:
            call("DELETE", f"/guilds/{other_id}", owner, expected=204)

        private = call("POST", f"/guilds/{gid}/channels", owner, {"name": "private-event-voice", "type": 2,
                       "permission_overwrites": [{"id": gid, "type": 0, "allow": "0", "deny": "1024"}]}, expected=201)
        private_event = call("POST", base, owner, {"name": "Hidden", "entity_type": 2, "channel_id": private["id"], "scheduled_start_time": stamp(start)})
        call("GET", base + "/" + private_event["id"], viewer, expected=404)
        assert all(e["id"] != private_event["id"] for e in call("GET", base, viewer))
        assert all(e["guild_scheduled_event_id"] != private_event["id"] for e in call("GET", "/users/@me/scheduled-events?guild_ids=" + gid, viewer))
        call("DELETE", base + "/" + private_event["id"], owner, expected=204)

        # Stage create/end drives the corresponding scheduled event through the parent's hooks.
        # GUILD_STAGE_VOICE requires the guild COMMUNITY feature (discord-oss guilds/#guild_id/channels.ts).
        call("PATCH", f"/guilds/{gid}", owner, {"features": ["COMMUNITY"]})
        stage_channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "event-stage", "type": 13}, expected=201)
        stage_event = call("POST", base, owner, {"name": "Stage contract", "entity_type": 1, "channel_id": stage_channel["id"], "scheduled_start_time": stamp(start)})
        stage = call("POST", "/stage-instances", owner, {"channel_id": stage_channel["id"], "topic": "Contract stage", "guild_scheduled_event_id": stage_event["id"]})
        active = call("GET", base + "/" + stage_event["id"], owner)
        assert active["status"] == 2 and active["entity_id"] == stage["id"]
        call("DELETE", "/stage-instances/" + stage_channel["id"], owner, expected=204)
        assert call("GET", base + "/" + stage_event["id"], owner)["status"] == 3

        # State machine and recurring completion preserve duration and advance into the future.
        call("PATCH", path, creator, {"status": 3}, 400)
        call("PATCH", path, creator, {"status": 2})
        call("PATCH", path, creator, {"status": 4}, 400)
        next_item = call("PATCH", path, creator, {"status": 3})
        assert next_item["status"] == 1 and next_item["scheduled_start_time"] > item["scheduled_start_time"]
        # step() covers every upstream frequency. The Discord client's labels map to the
        # API's 0-based enum: daily=3, weekly=2, biweekly=2/interval 2, monthly=1, yearly=0.
        def parse_stamp(value):
            return datetime.fromisoformat(value.replace("Z", "+00:00"))
        assert parse_stamp(next_item["scheduled_start_time"]) - parse_stamp(item["scheduled_start_time"]) == timedelta(days=1), next_item
        recurrence_base = (datetime.now(timezone.utc) + timedelta(days=40)).replace(day=15, hour=12, minute=0, second=0, microsecond=0)
        for label, rule, delta in [
            ("daily", {"frequency": 3, "interval": 1}, timedelta(days=1)),
            ("weekly", {"frequency": 2, "interval": 1}, timedelta(days=7)),
            ("biweekly", {"frequency": 2, "interval": 2}, timedelta(days=14)),
            ("monthly", {"frequency": 1, "interval": 1}, None),
            ("yearly", {"frequency": 0, "interval": 1}, None),
        ]:
            recurring = call("POST", base, creator, external(name=f"Recurring {label}", recurrence_rule=rule,
                scheduled_start_time=stamp(recurrence_base), scheduled_end_time=stamp(recurrence_base + timedelta(hours=1))))
            call("PATCH", base + "/" + recurring["id"], creator, {"status": 2})
            rolled = call("PATCH", base + "/" + recurring["id"], creator, {"status": 3})
            before, after = parse_stamp(recurring["scheduled_start_time"]), parse_stamp(rolled["scheduled_start_time"])
            assert rolled["status"] == 1 and after > before and after > datetime.now(timezone.utc), (label, rolled)
            assert parse_stamp(rolled["scheduled_end_time"]) - after == timedelta(hours=1), (label, rolled)
            if label == "monthly":
                assert (after.year, after.month, after.day) == (before.year + (before.month == 12), before.month % 12 + 1, before.day), (label, before, after)
            elif label == "yearly":
                assert (after.year, after.month, after.day) == (before.year + 1, before.month, before.day), (label, before, after)
            else:
                assert after - before == delta, (label, before, after)
            call("DELETE", base + "/" + recurring["id"], creator, expected=204)

        call("PATCH", path, creator, {"recurrence_rule": None, "status": 4})
        call("PATCH", path, creator, {"name": "Immutable"}, 400)
        call("PUT", path + "/users/@me", viewer, {}, 404)
        assert all(e["id"] != event_id for e in call("GET", base, owner))

        if sweep:
            import time
            now = datetime.now(timezone.utc)
            due = call("POST", base, owner, external(scheduled_start_time=stamp(now - timedelta(seconds=20)), scheduled_end_time=stamp(now - timedelta(seconds=5))))
            deadline = time.monotonic() + 75
            while time.monotonic() < deadline:
                if call("GET", base + "/" + due["id"], owner)["status"] == 3:
                    break
                time.sleep(1)
            else:
                raise AssertionError("Scheduled-event sweeper did not complete the due external event")
            call("DELETE", base + "/" + due["id"], owner, expected=204)

        if capacity:
            # The canceled/completed fixtures do not consume open slots.
            for index in range(99):
                call("POST", base, owner, external(name=f"Capacity {index}"))
            with ThreadPoolExecutor(max_workers=4) as pool:
                attempts = list(pool.map(lambda i: http(origin, "POST", base, owner, external(name=f"Race {i}")), range(4)))
            # Existing canceled fixtures leave zero open events, so exactly one new slot remains.
            assert sum(status == 200 for status, _ in attempts) == 1
            assert all(status in (200, 400, 409) for status, _ in attempts)
            assert len(call("GET", base, owner)) == 100
        call("DELETE", path, creator, expected=204)
        call("GET", path, owner, expected=404)
        # Delete's diff is against an empty "after": every live field the row still carried
        # (status is CANCELED here, from the state-machine section above) reads as removed.
        deleted_changes = {c["key"]: c for c in audit_changes(audit_entry(102, event_id))}
        assert deleted_changes["status"]["old_value"] == 4 and deleted_changes["status"]["new_value"] is None
    finally:
        # New guild only. The server owns cascading event/user cleanup.
        call("DELETE", f"/guilds/{gid}", owner, expected=204)
    print(f"PASS: {checks} scheduled-event HTTP checks, plus concurrent RSVP/limit checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll",
                        help="Already-built server DLL used when this script starts its own host")
    parser.add_argument("--origin", help="Loopback origin of an already-running disposable host")
    parser.add_argument("--disposable-host", action="store_true", help="Confirm a supplied --origin host/database is new and disposable")
    parser.add_argument("--capacity", action="store_true", help="Also create 100 events to check transactional capacity")
    parser.add_argument("--sweep", action="store_true", help="Also wait for the real 30-second background sweeper")
    args = parser.parse_args()
    if args.origin:
        if not args.disposable_host or urlparse(args.origin).hostname not in ("127.0.0.1", "localhost", "::1"):
            parser.error("Use a loopback fresh test host and explicitly pass --disposable-host")
        run_contract(args.origin.rstrip("/"), args.capacity, args.sweep)
    else:
        with disposable_host(args.dll) as (origin, datasource):
            run_contract(origin, args.capacity, args.sweep, datasource)
