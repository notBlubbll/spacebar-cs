"""Forum/media (thread-only) thread creation, listing filters and starter message types.

Ports discord-oss e9d908f3 src/api/routes/channels/#channel_id/threads.ts:
  * a forum/media post checks SEND_MESSAGES (not CREATE_PUBLIC_THREADS) and requires a starter,
  * the created thread is always a public thread (type 11) with a 7 day default archive,
  * the starter message reuses the thread id for both message id and channel id and is a
    DEFAULT (type 0) message, unlike the THREAD_STARTER_MESSAGE (type 21) a message-thread gets,
  * the parent channel's last_message_id becomes the new thread,
  * GET .../threads/search returns {threads(owner), members, first_messages,
    most_recent_messages, total_results, has_more} and clamps limit/offset,
  * the active-thread listings (channel + guild) only show non-archived threads.

Runs on a disposable SpacebarCheck<random> LocalDB host, never a shared database:
  python Test/Spacebar.Server/contracts/forum_threads_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
from pathlib import Path
from uuid import uuid4

from calls_search_contract import PROJECT, http, sql
from disposable_host import disposable_host

VIEW, SEND, HISTORY, THREAD_SEND, MANAGE_THREADS, CREATE_PUBLIC = 1 << 10, 1 << 11, 1 << 16, 1 << 38, 1 << 34, 1 << 35
REQUIRE_TAG = 1 << 4
HAS_THREAD = 1 << 5
PNG = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def register(label):
        name = "Forum" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "SeCuRe99!" + name, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], call("GET", "/auth/whoami", result["token"])["id"]

    owner, oid = register("Owner")
    member, mid = register("Member")
    gid = call("POST", "/guilds", owner, {"name": "Forum " + uuid4().hex[:6]}, expected=201)["id"]
    text = call("POST", f"/guilds/{gid}/channels", owner, {"name": "text", "type": 0}, expected=201)["id"]
    invite = call("POST", f"/channels/{text}/invites", owner, {}, expected=201)
    call("POST", "/invites/" + invite["code"], member)
    # Member can view/send/history but explicitly NOT create public threads: a forum post must
    # still work because upstream gates it on SEND_MESSAGES.
    call("PATCH", f"/guilds/{gid}/roles/{gid}", owner, {"permissions": str(VIEW | SEND | HISTORY | THREAD_SEND)})
    forum = call("POST", f"/guilds/{gid}/channels", owner, {"name": "forum", "type": 15}, expected=201)["id"]
    media = call("POST", f"/guilds/{gid}/channels", owner, {"name": "media", "type": 16}, expected=201)["id"]

    def post(parent, label, content, extra=None):
        body = {"name": label, "message": {"content": content}}
        if extra:
            body.update(extra)
        # Native returns 200 where upstream returns 201 (recorded in chat_accounts_contract).
        return call("POST", f"/channels/{parent}/threads", member, body)

    forum_post = post(forum, "first post", "hello forum")
    assert forum_post["type"] == 11 and forum_post["parent_id"] == forum, forum_post
    assert forum_post["owner_id"] == mid, forum_post
    assert forum_post["thread_metadata"]["auto_archive_duration"] == 10080, forum_post["thread_metadata"]
    starter = forum_post["message"]
    assert starter["id"] == forum_post["id"] == starter["channel_id"], (starter, forum_post["id"])
    assert starter["type"] == 0 and starter["content"] == "hello forum", starter
    checks += 1
    history = call("GET", f"/channels/{forum_post['id']}/messages", member)
    assert [m["id"] for m in history] == [forum_post["id"]] and history[0]["type"] == 0, history
    checks += 1
    assert call("GET", f"/channels/{forum}", owner)["last_message_id"] == forum_post["id"]
    checks += 1

    media_post = post(media, "media post", "hello media")
    assert media_post["type"] == 11 and media_post["parent_id"] == media, media_post
    assert media_post["message"]["id"] == media_post["id"] and media_post["message"]["type"] == 0
    # discord-oss messages/index.ts: a thread-only parent answers [] instead of its threads' history.
    assert call("GET", f"/channels/{forum}/messages", owner) == []
    assert call("GET", f"/channels/{media}/messages", owner) == []
    assert call("GET", f"/channels/{media_post['id']}/messages", member)[0]["type"] == 0
    checks += 1

    origin_message = call("POST", f"/channels/{text}/messages", owner, {"content": "origin"})
    message_thread = call("POST", f"/channels/{text}/messages/{origin_message['id']}/threads", owner, {"name": "from message"})
    assert message_thread["type"] == 11, message_thread
    thread_messages = call("GET", f"/channels/{message_thread['id']}/messages", owner)
    system = next(m for m in thread_messages if m["type"] == 21)
    assert system["message_reference"]["message_id"] == origin_message["id"], system
    assert call("GET", f"/channels/{text}/messages/{origin_message['id']}", owner)["flags"] & HAS_THREAD
    checks += 1

    # Search listing: thread objects carry their owner, and the starter is a first message.
    search = call("GET", f"/channels/{forum}/threads/search", member)
    assert "first_messages" in search and "most_recent_messages" in search, search.keys()
    assert forum_post["id"] in {t["id"] for t in search["threads"]}
    assert {m["id"] for m in search["first_messages"]} >= {forum_post["id"]}
    owned = next(t for t in search["threads"] if t["id"] == forum_post["id"])
    assert owned["owner"]["user"]["id"] == mid, owned["owner"]
    assert search["total_results"] >= 1 and search["has_more"] is False
    checks += 1
    # A reply becomes the thread's most recent message (and is not repeated among firsts).
    reply = call("POST", f"/channels/{forum_post['id']}/messages", member, {"content": "reply"})
    search = call("GET", f"/channels/{forum}/threads/search", member)
    assert reply["id"] in {m["id"] for m in search["most_recent_messages"]}, search["most_recent_messages"]
    assert reply["id"] not in {m["id"] for m in search["first_messages"]}
    checks += 1

    # Name, tag and tag_setting filters.
    assert [t["id"] for t in call("GET", f"/channels/{forum}/threads/search?name=first", member)["threads"]] == [forum_post["id"]]
    tags = call("POST", f"/channels/{forum}/tags", owner, {"name": "bug"})
    tag_one = tags["available_tags"][0]["id"]
    tag_two = call("POST", f"/channels/{forum}/tags", owner, {"name": "idea"})["available_tags"][-1]["id"]
    tagged_one = post(forum, "tagged one", "one", {"applied_tags": [tag_one]})
    tagged_both = post(forum, "tagged both", "both", {"applied_tags": [tag_one, tag_two]})
    assert [t["id"] for t in call("GET", f"/channels/{forum}/threads/search?tag={tag_one}", member)["threads"]] == [tagged_both["id"], tagged_one["id"]]
    assert {t["id"] for t in call("GET", f"/channels/{forum}/threads/search?tag={tag_one},{tag_two}&tag_setting=match_all", member)["threads"]} == {tagged_both["id"]}
    checks += 1

    # Paging clamps (upstream Math.min/max), not a 422.
    page_forum = call("POST", f"/guilds/{gid}/channels", owner, {"name": "paging", "type": 15}, expected=201)["id"]
    pages = [post(page_forum, f"page-{i}", f"body {i}")["id"] for i in range(3)]
    first = call("GET", f"/channels/{page_forum}/threads/search?name=page-&sort_by=creation_time&sort_order=asc&limit=1", member)
    assert [t["id"] for t in first["threads"]] == [pages[0]] and first["total_results"] == 3 and first["has_more"]
    second = call("GET", f"/channels/{page_forum}/threads/search?name=page-&sort_by=creation_time&sort_order=asc&limit=1&offset=1", member)
    assert [t["id"] for t in second["threads"]] == [pages[1]]
    assert len(call("GET", f"/channels/{page_forum}/threads/search?limit=0", member)["threads"]) == 3
    assert len(call("GET", f"/channels/{page_forum}/threads/search?limit=100", member)["threads"]) == 3
    for sort_by in ("last_message_time", "archive_time", "relevance"):
        call("GET", f"/channels/{page_forum}/threads/search?sort_by={sort_by}", member)
    checks += 1

    # Active listings include forum/media threads; archiving removes them from both listings
    # and flips the search archived filter.
    active_channel = {t["id"] for t in call("GET", f"/channels/{forum}/threads/active", member)["threads"]}
    active_guild = {t["id"] for t in call("GET", f"/guilds/{gid}/threads/active", member)["threads"]}
    assert {forum_post["id"], tagged_one["id"], tagged_both["id"]} <= active_channel
    assert {forum_post["id"], media_post["id"]} <= active_guild
    sql(datasource, "UPDATE dbo.channels SET thread_metadata=JSON_MODIFY(thread_metadata,'$.archived',CAST(1 AS bit)) WHERE id=" + forum_post["id"])
    assert forum_post["id"] not in {t["id"] for t in call("GET", f"/channels/{forum}/threads/active", member)["threads"]}
    assert forum_post["id"] not in {t["id"] for t in call("GET", f"/guilds/{gid}/threads/active", member)["threads"]}
    assert forum_post["id"] in {t["id"] for t in call("GET", f"/channels/{forum}/threads/search?archived=true", member)["threads"]}
    assert forum_post["id"] not in {t["id"] for t in call("GET", f"/channels/{forum}/threads/search?archived=false", member)["threads"]}
    checks += 1

    # REQUIRE_TAG: a member without MANAGE_THREADS must supply a tag (40067); the guild owner may not.
    call("PATCH", f"/channels/{forum}", owner, {"flags": REQUIRE_TAG})
    status, error = http(origin, "POST", f"/channels/{forum}/threads", member, {"name": "no tag", "message": {"content": "x"}})
    assert status == 400 and error["code"] == 40067, (status, error)
    checks += 1
    owner_post = call("POST", f"/channels/{forum}/threads", owner, {"name": "owner no tag", "message": {"content": "x"}})
    assert owner_post["id"], owner_post
    call("PATCH", f"/channels/{forum}", owner, {"flags": 0})

    # Private threads are gated by CREATE_PRIVATE_THREADS alone (discord-oss threads.ts resolves
    # the type first); CREATE_PUBLIC_THREADS is not an additional requirement.
    call("PATCH", f"/guilds/{gid}/roles/{gid}", owner, {"permissions": str(VIEW | SEND | HISTORY | THREAD_SEND | (1 << 36))})
    private_thread = call("POST", f"/channels/{text}/threads", member, {"name": "private", "type": 12})
    assert private_thread["type"] == 12, private_thread
    call("PATCH", f"/guilds/{gid}/roles/{gid}", owner, {"permissions": str(VIEW | SEND | HISTORY | THREAD_SEND | (1 << 35))})
    status, error = http(origin, "POST", f"/channels/{text}/threads", member, {"name": "private denied", "type": 12})
    assert status == 403, (status, error)
    public_thread = call("POST", f"/channels/{text}/threads", member, {"name": "public", "type": 11})
    assert public_thread["type"] == 11, public_thread
    checks += 1

    # A message thread needs CREATE_PUBLIC_THREADS only, not READ_MESSAGE_HISTORY.
    origin_two = call("POST", f"/channels/{text}/messages", owner, {"content": "origin two"})
    call("PATCH", f"/guilds/{gid}/roles/{gid}", owner, {"permissions": str(VIEW | SEND | THREAD_SEND | (1 << 35))})
    from_message = call("POST", f"/channels/{text}/messages/{origin_two['id']}/threads", member, {"name": "no history"})
    assert from_message["id"], from_message
    checks += 1

    # MANAGE_THREADS bypasses REQUIRE_TAG, but it is elevated: a guild with mfa_level set
    # refuses a caller without MFA until they enroll (discord-oss hasWithMfa).
    call("PATCH", f"/channels/{forum}", owner, {"flags": REQUIRE_TAG})
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={gid}")
    sql(datasource, f"UPDATE dbo.users SET mfa_enabled=0 WHERE id={oid}")
    status, error = http(origin, "POST", f"/channels/{forum}/threads", owner, {"name": "mfa tag", "message": {"content": "x"}})
    assert status == 403 and error["code"] == 60003, (status, error)
    sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={oid}")
    call("POST", f"/channels/{forum}/threads", owner, {"name": "mfa tag", "message": {"content": "x"}})
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={gid}")
    sql(datasource, f"UPDATE dbo.users SET mfa_enabled=0 WHERE id={oid}")
    call("PATCH", f"/channels/{forum}", owner, {"flags": 0})
    checks += 1

    # ---- permission gates: emojis/stickers and invites -----------------------------------------
    # discord-oss emojis.ts / channels/#channel_id/invites.ts declare their bits per route.
    gate_gid = call("POST", "/guilds", owner, {"name": "Gates " + uuid4().hex[:6]}, expected=201)["id"]
    gate_channel = call("POST", f"/guilds/{gate_gid}/channels", owner, {"name": "gates", "type": 0}, expected=201)["id"]
    gate_invite = call("POST", f"/channels/{gate_channel}/invites", owner, {}, expected=201)
    call("POST", "/invites/" + gate_invite["code"], member)
    sql(datasource, f"UPDATE dbo.roles SET permissions=N'1024' WHERE guild_id={gate_gid} AND id={gate_gid};")
    call("POST", f"/channels/{gate_channel}/invites", member, {}, expected=403)
    call("POST", f"/guilds/{gate_gid}/emojis", member, {"name": "denied", "image": "data:image/png;base64," + PNG}, expected=403)
    call("GET", f"/guilds/{gate_gid}/invites", member, expected=403)
    # CREATE_INSTANT_INVITE (bit 0) alone opens invite creation; flags&8 also needs KICK_MEMBERS (bit 1).
    sql(datasource, f"UPDATE dbo.roles SET permissions=N'1025' WHERE guild_id={gate_gid} AND id={gate_gid};")
    call("POST", f"/channels/{gate_channel}/invites", member, {}, expected=201)
    call("POST", f"/channels/{gate_channel}/invites", member, {"flags": 8}, expected=403)
    # MANAGE_EMOJIS_AND_STICKERS (bit 30) opens emoji writes.
    sql(datasource, f"UPDATE dbo.roles SET permissions=N'{1024 | (1 << 30)}' WHERE guild_id={gate_gid} AND id={gate_gid};")
    call("POST", f"/guilds/{gate_gid}/emojis", member, {"name": "allowed", "image": "data:image/png;base64," + PNG}, expected=201)
    # Deleting an invite is MANAGE_GUILD/MANAGE_CHANNELS and asserts MFA (discord-oss invites/index.ts).
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={gate_gid}; UPDATE dbo.users SET mfa_enabled=0 WHERE id={oid};")
    status, error = http(origin, "DELETE", f"/invites/{gate_invite['code']}", owner)
    assert status == 403 and error["code"] == 60003, (status, error)
    sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={oid};")
    call("DELETE", f"/invites/{gate_invite['code']}", owner)
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={gate_gid}; UPDATE dbo.users SET mfa_enabled=0 WHERE id={oid};")
    # Emoji writes are MANAGE_EMOJIS_AND_STICKERS and therefore assert MFA too.
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={gate_gid};")
    refused = call("POST", f"/guilds/{gate_gid}/emojis", member, {"name": "mfa", "image": "data:image/png;base64," + PNG}, expected=403)
    assert refused["code"] == 60003, refused
    sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={mid};")
    call("POST", f"/guilds/{gate_gid}/emojis", member, {"name": "mfa", "image": "data:image/png;base64," + PNG}, expected=201)
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={gate_gid}; UPDATE dbo.users SET mfa_enabled=0 WHERE id={mid};")
    checks += 1

    print(f"PASS: {checks} forum/media thread checks "
          "(starter id/type, parent last message, search filters/paging/owner, active listings, REQUIRE_TAG)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as (origin, datasource):
        contract(origin, datasource)
