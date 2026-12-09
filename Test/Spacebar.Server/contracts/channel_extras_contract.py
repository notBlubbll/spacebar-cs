"""Channel-extras contract on a disposable LocalDB host.

Covers the meowcord/discord-oss channel-extra family that is registered by the
existing native modules:

  blocked-user-warning-dismissal, explicit-media, followers, follower-stats,
  greet, permissions/{overwrite_id}, purge, tags, post-data, preload-messages,
  recipients/@me/batch-reject, and e2ee/{channel,embeds,keys/query,soundmoji}.

Every method/path here also exists in discord-oss e9d908f3; nothing is
meowcord-only. Spins up its own ZircordCheck<random> instance and never
touches a shared database. Run from the repo root after building:

  python Test/Spacebar.Server/contracts/channel_extras_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
import sys
from pathlib import Path

from accounts_apps_extra_contract import register
from calls_search_contract import http, sql, sql_scalar
from disposable_host import disposable_host

VIEW_DENY = "1024"


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def expect(method, path, token, body, status):
        return call(method, path, token, body, expected=status)

    owner, owner_id, _ = register(origin, "ChExOwn")
    member, member_id, _ = register(origin, "ChExMem")
    outsider, outsider_id, _ = register(origin, "ChExOut")
    stranger, _, _ = register(origin, "ChExNo")

    guild = call("POST", "/guilds", owner, {"name": "ChannelExtras"}, expected=201)
    gid = guild["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["NEWS"]})
    text = call("POST", f"/guilds/{gid}/channels", owner, {"name": "text", "type": 0}, expected=201)
    text_id = text["id"]
    forum = call("POST", f"/guilds/{gid}/channels", owner, {"name": "forum", "type": 15}, expected=201)
    forum_id = forum["id"]
    news = call("POST", f"/guilds/{gid}/channels", owner, {"name": "news", "type": 5}, expected=201)
    news_id = news["id"]
    invite = call("POST", f"/channels/{text_id}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
    call("POST", "/invites/" + invite["code"], member)

    # explicit-media: both meowcord and discord-oss answer an unconditional 204.
    call("PATCH", f"/channels/{text_id}/explicit-media", owner, expected=204)
    call("PATCH", "/messages/explicit-media", owner, expected=204)

    # blocked-user-warning-dismissal: per-recipient flag on a group DM only.
    group = call("POST", "/users/@me/channels", owner, {"recipients": [member_id, outsider_id]})
    group_id = group["id"]
    assert group["type"] == 3, group
    call("POST", f"/channels/{group_id}/blocked-user-warning-dismissal", owner, expected=204)
    call("POST", f"/channels/{group_id}/blocked-user-warning-dismissal", outsider, expected=204)
    assert sql_scalar(datasource, "SET NOCOUNT ON; SELECT blocked_user_warning_dismissed "
        f"FROM dbo.recipients WHERE channel_id={group_id} AND user_id={owner_id}") == "1"
    expect("POST", f"/channels/{group_id}/blocked-user-warning-dismissal", stranger, None, 404)
    expect("POST", f"/channels/{text_id}/blocked-user-warning-dismissal", owner, None, 404)
    expect("POST", "/channels/999999999999999999/blocked-user-warning-dismissal", owner, None, 404)

    # followers / follower-stats: a NEWS source follows into a guild text channel.
    followed = call("POST", f"/channels/{news_id}/followers", owner, {"webhook_channel_id": text_id})
    assert followed["channel_id"] == news_id and followed["webhook_id"].isdigit(), followed
    again = call("POST", f"/channels/{news_id}/followers", owner, {"webhook_channel_id": text_id})
    assert again["webhook_id"] == followed["webhook_id"], again
    expect("POST", f"/channels/{news_id}/followers", owner, {}, 400)
    wrong_type = expect("POST", f"/channels/{text_id}/followers", owner, {"webhook_channel_id": text_id}, 400)
    assert wrong_type["code"] == 50024, wrong_type
    member_count = int(sql_scalar(datasource, f"SET NOCOUNT ON; SELECT member_count FROM dbo.guilds WHERE id={gid}"))
    stats = call("GET", f"/channels/{news_id}/follower-stats", owner)
    assert stats == {"channels_following": 1, "guilds_following": 1, "guild_members": member_count,
                     "users_seen_ever": member_count, "subscribers_gained_since_last_post": 0,
                     "subscribers_lost_since_last_post": 0}, stats
    expect("GET", f"/channels/{text_id}/follower-stats", outsider, None, 403)

    # greet: exactly one sticker is required before anything else is validated.
    bad = call("POST", f"/channels/{text_id}/greet", owner, {"sticker_ids": []}, expected=400)
    assert bad["code"] == 50035 and "sticker" in bad["message"], bad
    bad = call("POST", f"/channels/{text_id}/greet", owner, {"sticker_ids": ["1", "2"]}, expected=400)
    assert bad["code"] == 50035, bad
    # One sticker but no message_reference is only valid in a DM; a guild channel refuses it
    # (greet.ts:56 CANNOT_EXECUTE_ON_THIS_CHANNEL_TYPE) before the sticker is looked up.
    bad = call("POST", f"/channels/{text_id}/greet", owner, {"sticker_ids": ["1"]}, expected=400)
    assert bad["code"] == 50024, bad

    # permissions/{overwrite_id}: member overwrite create, update, delete.
    overwrite = f"/channels/{text_id}/permissions/{member_id}"
    call("PUT", overwrite, owner, {"type": 1, "allow": "1024", "deny": "0"}, expected=204)
    def audit(action):
        entries = call("GET", f"/guilds/{gid}/audit-logs?action_type={action}", owner)["audit_log_entries"]
        matching = [e for e in entries if e["action_type"] == action and e["target_id"] == text_id]
        assert len(matching) == 1, matching
        entry = matching[0]
        return entry["options"]["id"], entry["options"]["type"], {c["key"] for c in entry["changes"]}
    assert audit(13) == (member_id, "1", {"id", "type", "allow", "deny"}), audit(13)
    stored = [o for o in call("GET", f"/channels/{text_id}", owner)["permission_overwrites"] if o["id"] == member_id]
    assert stored and stored[0]["allow"] == "1024" and stored[0]["deny"] == "0", stored
    call("PUT", overwrite, owner, {"type": 1, "allow": "0", "deny": "1024"}, expected=204)
    assert audit(14) == (member_id, "1", {"allow", "deny"}), audit(14)
    stored = [o for o in call("GET", f"/channels/{text_id}", owner)["permission_overwrites"] if o["id"] == member_id]
    assert stored and stored[0]["allow"] == "0" and stored[0]["deny"] == "1024", stored
    expect("PUT", overwrite, member, {"type": 1, "allow": "0", "deny": "0"}, 403)
    expect("PUT", f"/channels/{text_id}/permissions/999999999999999999", owner,
           {"type": 0, "allow": "0", "deny": "0"}, 404)
    call("DELETE", overwrite, owner, expected=204)
    assert audit(15) == (member_id, "1", {"id", "type", "allow", "deny"}), audit(15)
    assert not [o for o in call("GET", f"/channels/{text_id}", owner)["permission_overwrites"] if o["id"] == member_id]

    # purge: deletes the [after,before] window, then answers 304 when it is empty.
    ids = [call("POST", f"/channels/{text_id}/messages", owner, {"content": f"purge {n}"})["id"] for n in range(3)]
    expect("POST", f"/channels/{text_id}/purge", member, {"before": str(int(ids[-1]) + 1), "after": "0"}, 403)
    expect("POST", f"/channels/{text_id}/purge", owner, {}, 400)
    call("POST", f"/channels/{text_id}/purge", owner, {"before": str(int(ids[-1]) + 1), "after": "0"}, expected=204)
    for message_id in ids:
        expect("GET", f"/channels/{text_id}/messages/{message_id}", owner, None, 404)
    call("POST", f"/channels/{text_id}/purge", owner, {"before": str(int(ids[-1]) + 1), "after": "0"}, expected=304)

    # tags CRUD on a forum channel.
    created = call("POST", f"/channels/{forum_id}/tags", owner, {"name": "bug", "moderated": False})
    tags = created["available_tags"]
    assert len(tags) == 1 and tags[0]["name"] == "bug" and tags[0]["moderated"] is False, tags
    tag_id = tags[0]["id"]
    assert [t["id"] for t in call("GET", f"/channels/{forum_id}/tags", owner)] == [tag_id]
    updated = call("PUT", f"/channels/{forum_id}/tags/{tag_id}", owner, {"name": "fixed"})
    assert updated["available_tags"][0]["name"] == "fixed", updated["available_tags"]
    expect("PUT", f"/channels/{forum_id}/tags/999999999999999999", owner, {"name": "x"}, 404)
    expect("POST", f"/channels/{forum_id}/tags", member, {"name": "nope"}, 403)
    not_forum = expect("POST", f"/channels/{text_id}/tags", owner, {"name": "nope"}, 400)
    assert not_forum["code"] == 50024, not_forum
    deleted = call("DELETE", f"/channels/{forum_id}/tags/{tag_id}", owner)
    assert deleted["available_tags"] == [], deleted["available_tags"]

    # post-data: forum thread first message / owner projection.
    thread = call("POST", f"/channels/{forum_id}/threads", owner,
                  {"name": "post", "message": {"content": "starter"}})
    thread_id = thread["id"]
    reply = call("POST", f"/channels/{thread_id}/messages", owner, {"content": "reply"})
    # Deterministic fixture for the projection: post-data reads channels.last_message_id.
    sql(datasource, f"UPDATE dbo.channels SET last_message_id={reply['id']} WHERE id={thread_id}")
    data = call("POST", f"/channels/{forum_id}/post-data", owner, {"thread_ids": [thread_id]})
    assert set(data["threads"]) == {thread_id}, data
    entry = data["threads"][thread_id]
    assert entry["first_message"]["content"] == "starter", entry
    assert entry["most_recent_message"]["content"] == "reply", entry
    assert entry["owner"] is not None and entry["owner"]["user"]["id"] == owner_id, entry
    assert gid not in entry["owner"]["roles"], entry["owner"]["roles"]
    assert call("POST", f"/channels/{forum_id}/post-data", owner, {"thread_ids": []}) == {"threads": {}}
    expect("POST", f"/channels/{forum_id}/post-data", owner, {"thread_ids": "x"}, 400)
    expect("POST", f"/channels/{forum_id}/post-data", outsider, {"thread_ids": [thread_id]}, 403)

    # preload-messages: newest visible message per readable channel, reactions stripped.
    latest = call("POST", f"/channels/{text_id}/messages", owner, {"content": "preload latest"})
    preload = call("POST", "/channels/preload-messages", owner, {"channels": [text_id]})
    assert [m["id"] for m in preload] == [latest["id"]], preload
    assert "reactions" not in preload[0], preload[0]
    assert call("POST", "/channels/preload-messages", outsider, {"channels": [text_id]}) == []
    too_many = call("POST", "/channels/preload-messages", owner, {"channels": [text_id] * 101}, expected=400)
    assert too_many["code"] == 400 and "Cannot preload" in too_many["message"], too_many
    expect("POST", "/channels/preload-messages", owner, {"channels": ["not-a-snowflake"]}, 400)

    # recipients/@me/batch-reject: closes only the caller's side of 1:1 DMs.
    dm = call("POST", "/users/@me/channels", owner, {"recipients": [member_id]})
    dm_id = dm["id"]
    call("PUT", "/channels/recipients/@me/batch-reject", owner, {"channel_ids": [dm_id]}, expected=204)
    assert sql_scalar(datasource, "SET NOCOUNT ON; SELECT closed FROM dbo.recipients "
        f"WHERE channel_id={dm_id} AND user_id={owner_id}") == "1"
    # A 1:1 DM starts as a message request for the non-creator (closed=1); rejecting it on the
    # creator's side must not touch that row.
    other_closed = sql_scalar(datasource, "SET NOCOUNT ON; SELECT closed FROM dbo.recipients "
        f"WHERE channel_id={dm_id} AND user_id={member_id}")
    assert other_closed == "1", other_closed
    call("PUT", "/channels/recipients/@me/batch-reject", owner, {"channel_ids": [dm_id]}, expected=204)
    call("PUT", "/channels/recipients/@me/batch-reject", owner, {"channel_ids": []}, expected=204)

    # e2ee: channel state (private-by-default), embeds, keys/query, soundmoji.
    state = call("GET", f"/channels/{dm_id}/e2ee", owner)
    assert state["channel_id"] == dm_id and state["enabled"] is True and isinstance(state["enabled_at"], str), state
    disabled = call("PUT", f"/channels/{dm_id}/e2ee", owner, {"enabled": False}, expected=400)
    assert disabled["code"] == 90011, disabled
    assert call("PUT", f"/channels/{dm_id}/e2ee", owner, {"enabled": True})["enabled"] is True
    guild_state = call("GET", f"/channels/{text_id}/e2ee", owner)
    assert guild_state == {"channel_id": text_id, "enabled": False, "enabled_at": None}, guild_state
    unsupported = call("PUT", f"/channels/{text_id}/e2ee", owner, {"enabled": True}, expected=400)
    assert unsupported["code"] == 90004, unsupported

    # An unresolvable URL is the explicit no-op case: no key is invented, never url: [].
    url = "https://example.invalid/preview"
    embeds = call("POST", "/e2ee/embeds", owner, {"urls": [url, url, "ftp://nope", "x"]})
    assert embeds == {"embeds": {}}, embeds
    assert call("POST", "/e2ee/embeds", owner, {}) == {"embeds": {}}

    keys = call("POST", "/e2ee/keys/query", owner, {"channel_id": dm_id})
    assert set(keys["channel_members"]) == {owner_id, member_id}, keys
    assert set(keys["users"]) == {owner_id, member_id}, keys
    assert keys["users"][member_id]["devices"] == [], keys["users"][member_id]
    assert call("POST", "/e2ee/keys/query", owner, {}) == {"users": {}}
    expect("POST", "/e2ee/keys/query", owner, {"channel_id": "999999999999999999"}, 404)
    too_many_ids = call("POST", "/e2ee/keys/query", owner, {"user_ids": [str(n) for n in range(1, 102)]}, expected=400)
    assert too_many_ids["code"] == 50035, too_many_ids

    sounds = call("POST", "/e2ee/soundmoji", owner, {"refs": ["0:1", "0:1", "0:999", "bad", "1:1"]})["sounds"]
    assert [s["name"] for s in sounds] == ["quack"], sounds
    assert call("POST", "/e2ee/soundmoji", owner, {}) == {"sounds": []}

    print(f"PASS: {checks} channel-extras HTTP checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path,
                        default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as host:
        contract(*host)
