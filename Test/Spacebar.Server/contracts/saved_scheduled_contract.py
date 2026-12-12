"""Saved messages (bookmarks/reminders) and scheduled messages end to end.

Ports discord-oss e9d908f3:
  src/api/routes/users/@me/saved-messages/index.ts (+ /bookmarks.ts, /#channel_id/#message_id.ts)
  src/api/routes/users/@me/scheduled-messages/index.ts (+ /#scheduled_message_id/index.ts, /send.ts)

Covers save/list/un-save, bookmark vs reminder split, bookmarks paging, due_at validation,
per-user isolation, scheduled create/list/edit/delete/send-now, DM cross-user privacy and
the fact that another user cannot read, edit or delete a job. A reminder has no server-side
delivery worker upstream either: its due_at is returned to the client, which fires it.

Runs on a disposable SpacebarCheck<random> LocalDB host, never a shared database:
  python Test/Spacebar.Server/contracts/saved_scheduled_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
import time
from pathlib import Path
from uuid import uuid4

from calls_search_contract import PROJECT, http
from disposable_host import disposable_host


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def register(label):
        name = "Saved" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "SeCuRe99!" + name, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], call("GET", "/auth/whoami", result["token"])["id"]

    def iso(seconds):
        return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + seconds))

    alice, alice_id = register("Alice")
    bob, bob_id = register("Bob")
    carol, carol_id = register("Carol")
    gid = call("POST", "/guilds", alice, {"name": "Saved " + uuid4().hex[:6]}, expected=201)["id"]
    channel = call("POST", f"/guilds/{gid}/channels", alice, {"name": "text", "type": 0}, expected=201)["id"]
    invite = call("POST", f"/channels/{channel}/invites", alice, {}, expected=201)
    call("POST", "/invites/" + invite["code"], bob)

    saved = "/users/@me/saved-messages"
    message = call("POST", f"/channels/{channel}/messages", alice, {"content": "save me"})
    second = call("POST", f"/channels/{channel}/messages", alice, {"content": "second"})
    third = call("POST", f"/channels/{channel}/messages", alice, {"content": "third"})

    # ---------------------------------------------------------------- bookmarks
    entry = call("PUT", f"{saved}/channels/{channel}/messages/{message['id']}", alice, {})
    assert entry["message"]["id"] == message["id"], entry
    data = entry["save_data"]
    assert (data["channel_id"], data["message_id"], data["author_id"], data["due_at"], data["notes"]) == (
        channel, message["id"], alice_id, None, ""), data
    listed = call("GET", saved, alice)
    assert [row["save_data"]["message_id"] for row in listed["results"]] == [message["id"]], listed
    summary = call("GET", saved + "?bookmark_ids=true", alice)
    # Upstream returns bookmark_ids as string snowflakes; the native list projects the raw
    # bigint, so compare values regardless of JSON number vs string.
    assert summary["reminders"] == [] and [str(x) for x in summary["bookmark_ids"]] == [message["id"]], summary

    # Per-user isolation: Bob can read the guild message and saves his OWN row.
    call("PUT", f"{saved}/{channel}/{message['id']}", bob, {})
    assert [r["save_data"]["message_id"] for r in call("GET", saved, bob)["results"]] == [message["id"]]
    assert [r["save_data"]["message_id"] for r in call("GET", saved, alice)["results"]] == [message["id"]]
    checks += 1

    # ---------------------------------------------------------------- reminders
    reminder = call("PUT", f"{saved}/{channel}/{message['id']}", alice, {"due_at": iso(3600)})
    assert reminder["save_data"]["due_at"] is not None, reminder
    summary = call("GET", saved + "?bookmark_ids=true", alice)
    assert [r["save_data"]["message_id"] for r in summary["reminders"]] == [message["id"]]
    assert summary["bookmark_ids"] == []
    checks += 1
    for bad in (iso(-60), "not-a-date"):
        status, error = http(origin, "PUT", f"{saved}/{channel}/{message['id']}", alice, {"due_at": bad})
        assert status == 400 and error["code"] == 50035 and "future" in error["message"].lower(), (bad, status, error)
        checks += 1
    # A second save with no due_at turns the reminder back into a bookmark (one row, no duplicate).
    cleared = call("PUT", f"{saved}/{channel}/{message['id']}", alice, {})
    assert cleared["save_data"]["due_at"] is None
    assert [str(x) for x in call("GET", saved + "?bookmark_ids=true", alice)["bookmark_ids"]] == [message["id"]]

    # Bookmarks page only ever holds bookmark rows, ordered newest first, with has_more.
    call("PUT", f"{saved}/{channel}/{second['id']}", alice, {"due_at": iso(7200)})
    call("PUT", f"{saved}/{channel}/{third['id']}", alice, {})
    page = call("GET", saved + "/bookmarks?limit=1", alice)
    assert [r["save_data"]["message_id"] for r in page["results"]] == [third["id"]] and page["has_more"], page
    rest = call("GET", saved + f"/bookmarks?before={page['results'][0]['save_data']['saved_at']}", alice)
    assert [r["save_data"]["message_id"] for r in rest["results"]] == [message["id"]] and not rest["has_more"], rest
    # bookmarks.ts clamps ?limit: limit=0 becomes 1, a non-integer falls back to 25, 101 becomes 100.
    assert len(call("GET", saved + "/bookmarks?limit=0", alice)["results"]) == 1
    assert call("GET", saved + "/bookmarks?limit=abc", alice)["results"] == call("GET", saved + "/bookmarks", alice)["results"]
    status, error = http(origin, "GET", "" + saved + "/bookmarks?before=nope", alice)
    assert status == 400 and error["code"] == 50035, (status, error)
    checks += 1

    call("DELETE", f"{saved}/channels/{channel}/messages/{third['id']}", alice, expected=204)
    remaining = {str(x) for x in call("GET", saved + "?bookmark_ids=true", alice)["bookmark_ids"]}
    assert third["id"] not in remaining and message["id"] in remaining, remaining
    call("DELETE", f"{saved}/{third['id']}", alice, expected=204)  # single-segment delete stays a 204 no-op
    assert call("PUT", f"{saved}/channels/{channel}/messages/999999999999999999", alice, {}, expected=404)["code"] == 10008
    checks += 1

    # Another user's DM message cannot be saved by someone outside it.
    dm = call("POST", "/users/@me/channels", alice, {"recipients": [carol_id]})["id"]
    dm_message = call("POST", f"/channels/{dm}/messages", alice, {"content": "private"})
    # Upstream canReadMessage swallows the permission failure and answers 404 UNKNOWN_MESSAGE; the
    # native channel gate can answer 403 MISSING_ACCESS first. Either way nothing is saved.
    status, error = http(origin, "PUT", f"{saved}/channels/{dm}/messages/{dm_message['id']}", bob, {})
    assert status in (403, 404) and error["code"] in (50001, 50013, 10008), (status, error)
    assert dm_message["id"] not in {r["save_data"]["message_id"] for r in call("GET", saved, bob)["results"]}
    checks += 1

    # ---------------------------------------------------------------- scheduled messages
    jobs = "/users/@me/scheduled-messages"
    due = iso(3600)
    job = call("POST", jobs, alice, {"channel_id": channel, "content": "later", "send_at": due}, expected=201)
    assert job["channel_id"] == channel and job["content"] == "later" and job["scheduled_message_id"] == job["id"], job
    assert [row["id"] for row in call("GET", jobs, alice)] == [job["id"]]
    assert call("GET", jobs, bob) == []
    checks += 1
    edited = call("PATCH", f"{jobs}/{job['id']}", alice, {"content": "sooner", "scheduled_timestamp": iso(7200)})
    assert edited["content"] == "sooner" and edited["send_at"] != job["send_at"], edited
    assert call("PATCH", f"{jobs}/{job['id']}", bob, {"content": "stolen"}, expected=404)["code"] == 0
    # Upstream answers 404 for another user's job; the native delete is an unscoped 204. Either way
    # the row must survive.
    status, _ = http(origin, "DELETE", f"{jobs}/{job['id']}", bob)
    assert status in (204, 404), status
    assert [row["id"] for row in call("GET", jobs, alice)] == [job["id"]]
    checks += 1
    for bad in (iso(60), iso(9 * 24 * 3600), "not-a-date"):
        status, error = http(origin, "POST", "" + jobs, alice, {"channel_id": channel, "content": "x", "send_at": bad})
        assert status == 400 and error["code"] == 50035, (bad, status, error)
        checks += 1
    status, error = http(origin, "POST", "" + jobs, alice, {"channel_id": channel, "content": "   ", "send_at": iso(3600)})
    assert status == 400 and error["code"] == 50006, (status, error)

    sent = call("POST", f"{jobs}/{job['id']}/send", alice, expected=200)
    assert sent["content"] == "sooner", sent
    assert call("GET", jobs, alice) == []
    delivered = [m for m in call("GET", f"/channels/{channel}/messages", alice) if m["content"] == "sooner"]
    assert len(delivered) == 1, delivered
    checks += 1

    cancelled = call("POST", jobs, alice, {"channel_id": channel, "content": "cancel", "send_at": iso(3600)}, expected=201)
    call("DELETE", f"{jobs}/{cancelled['id']}", alice, expected=204)
    assert call("GET", jobs, alice) == []
    assert call("POST", f"{jobs}/{cancelled['id']}/send", alice, expected=404)["code"] == 0
    checks += 1

    print(f"PASS: {checks} saved-message and scheduled-message checks "
          "(save/unsave, reminder split, bookmark paging, DM privacy, schedule/edit/delete/send-now)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as (origin, datasource):
        contract(origin, datasource)
