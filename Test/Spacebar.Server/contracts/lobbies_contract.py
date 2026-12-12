"""Discord Social SDK lobby contract: create/get/patch/delete, channel linking, member
add/remove/bulk, guild invites, messages (full SDKMessageRequest echo), moderation metadata,
idle-timeout expiry, BotToken vs OAuth2 gating, and rate-limit headers/429.

Runs against disposable SpacebarCheck<random> LocalDB instances and freshly started hosts,
so it never touches a shared database.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/lobbies_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
import json
import queue
import re
import subprocess
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from accounts_apps_extra_contract import http, register
from disposable_host import disposable_host
from gateway_behavior_contract import Socket


class EventSink:
    """Loopback endpoint for override_event_webhooks_url deliveries."""

    def __init__(self):
        self.events = queue.Queue()
        sink = self

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
                sink.events.put((self.path, dict(self.headers), body))
                self.send_response(204)
                self.end_headers()

            def log_message(self, *args):
                pass

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()

    @property
    def url(self):
        return f"http://127.0.0.1:{self.server.server_address[1]}"

    def next(self, timeout=8):
        return self.events.get(timeout=timeout)

    def close(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=5)


def query(datasource, statement):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-l", "60", "-h", "-1", "-W", "-Q", statement],
        capture_output=True, text=True)
    assert result.returncode == 0, (statement, result.stdout, result.stderr)
    return result.stdout.strip()


def raw_http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        parsed = json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else raw
        return response.status, dict(response.headers), parsed


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    sink = EventSink()

    # ---- auth gating ---------------------------------------------------------------------
    for method, path in (("GET", "/lobbies/123456789012345678"), ("POST", "/lobbies"),
                         ("PUT", "/lobbies"), ("DELETE", "/lobbies/123456789012345678")):
        body = {} if method in ("POST", "PUT") else None
        unauthenticated = call(method, path, None, body, expected=400)
        assert unauthenticated["code"] == 40001, unauthenticated
        invalid = call(method, path, "not-a-real-token", body, expected=400)
        assert invalid["code"] == 40001, invalid

    owner, owner_id, _ = register(origin, "LobbyOwner")
    mate, mate_id, _ = register(origin, "LobbyMate")
    outsider, outsider_id, _ = register(origin, "LobbyOut")
    stranger, stranger_id, _ = register(origin, "LobbyStranger")

    tables = query(datasource, "SET NOCOUNT ON; SELECT COUNT(*) FROM sys.tables WHERE name IN "
                   "('lobbies','lobby_members','lobby_invites','lobby_messages','lobby_message_moderation')")
    assert tables == "5", tables

    # A bot token (the spec's BotToken security) and its application.
    application = call("POST", "/applications", owner, {"name": "LobbyApp-" + uuid4().hex[:8]})
    app_id = application["id"]
    bot_token = call("POST", f"/applications/{app_id}/bot", owner, {})["token"]
    bot_id = call("GET", "/auth/whoami", bot_token)["id"]
    assert bot_id == app_id, (bot_id, app_id)

    guild = call("POST", "/guilds", owner, {"name": "LobbyGuild-" + uuid4().hex[:8]}, expected=201)
    guild_id = guild["id"]
    channel = call("POST", f"/guilds/{guild_id}/channels", owner, {"name": "lobby-voice", "type": 2}, expected=201)
    channel_id = channel["id"]

    # BotToken-only routes reject a plain user token before any lobby lookup.
    assert call("POST", "/lobbies", owner, {"name": "nope"}, expected=403)["code"] == 50001
    assert call("GET", "/lobbies/123456789012345678", owner, expected=403)["code"] == 50001

    # ---- create / get --------------------------------------------------------------------
    created = call("POST", "/lobbies", bot_token, {
        "name": "Lobby One",
        "metadata": {"mode": "duel", "region": "eu"},
        "members": [{"id": owner_id, "metadata": {"team": "blue"}, "additional_name": "Blue"},
                    {"id": mate_id, "metadata": {"team": "red"}}],
        "flags": 1,
        "idle_timeout_seconds": 3600,
        "override_event_webhooks_url": sink.url + "/lobby-events",
    }, expected=201)
    lobby_id = created["id"]
    assert lobby_id.isdigit() and created["application_id"] == app_id, created
    assert created["metadata"] == {"mode": "duel", "region": "eu"} and created["flags"] == 1, created
    assert created["override_event_webhooks_url"] == sink.url + "/lobby-events", created
    # The override URL receives the same event in Discord's webhook-event envelope.
    _path, _headers, raw = sink.next()
    webhook_event = json.loads(raw)
    assert webhook_event["version"] == 1 and webhook_event["application_id"] == app_id and webhook_event["type"] == 1, webhook_event
    assert webhook_event["event"]["type"] == "LOBBY_CREATE" and webhook_event["event"]["data"]["id"] == lobby_id, webhook_event
    assert webhook_event["event"]["timestamp"].endswith("Z"), webhook_event
    assert "secret" not in created and "linked_channel" not in created, created
    members = {member["id"]: member for member in created["members"]}
    assert set(members) == {owner_id, mate_id, bot_id}, members
    assert members[owner_id]["metadata"] == {"team": "blue"} and members[owner_id]["additional_name"] == "Blue", members
    assert members[mate_id]["metadata"] == {"team": "red"} and "additional_name" not in members[mate_id], members

    fetched = call("GET", f"/lobbies/{lobby_id}", bot_token)
    assert fetched["id"] == lobby_id and {m["id"] for m in fetched["members"]} == {owner_id, mate_id, bot_id}, fetched
    assert call("GET", f"/lobbies/{lobby_id}", owner, expected=403)["code"] == 50001  # member, but not a bot
    missing = call("GET", "/lobbies/999999999999999999", bot_token, expected=404)
    assert missing["code"] == 10057, missing

    # ---- patch ---------------------------------------------------------------------------
    edited = call("PATCH", f"/lobbies/{lobby_id}", bot_token, {
        "name": "Lobby Renamed", "metadata": {"mode": "coop", "round": "2"}, "flags": 1,
        "idle_timeout_seconds": 3600, "override_event_webhooks_url": None})
    assert edited["metadata"] == {"mode": "coop", "round": "2"} and edited["flags"] == 1, edited
    assert edited["override_event_webhooks_url"] is None, edited
    for bad in ({"flags": 2}, {"idle_timeout_seconds": 4}, {"name": "x" * 101},
                {"metadata": {"key": "v" * 1025}}, {"metadata": []}):
        assert call("PATCH", f"/lobbies/{lobby_id}", bot_token, bad, expected=400)["code"] == 50035, bad
    assert call("PATCH", f"/lobbies/{lobby_id}", owner, {"name": "nope"}, expected=403)["code"] == 50001

    # ---- channel linking (full GuildChannelResponse) -------------------------------------
    linked = call("PATCH", f"/lobbies/{lobby_id}/channel-linking", bot_token, {"channel_id": channel_id})
    projected = linked["linked_channel"]
    assert projected["id"] == channel_id and projected["guild_id"] == guild_id, projected
    assert projected["type"] == 2 and projected["name"] == "lobby-voice", projected
    assert {"id", "type", "flags", "guild_id", "name", "position", "permission_overwrites"} <= set(projected), projected
    assert projected["permission_overwrites"] == [], projected
    unknown = call("PATCH", f"/lobbies/{lobby_id}/channel-linking", bot_token, {"channel_id": "999999999999999999"}, expected=404)
    assert unknown["code"] == 10003, unknown
    unlinked = call("PATCH", f"/lobbies/{lobby_id}/channel-linking", bot_token, {"channel_id": None})
    assert "linked_channel" not in unlinked, unlinked

    # ---- members -------------------------------------------------------------------------
    added = call("PUT", f"/lobbies/{lobby_id}/members/{outsider_id}", bot_token,
                 {"metadata": {"role": "guest"}, "flags": 1, "additional_name": "Guest"})
    assert added == {"id": outsider_id, "metadata": {"role": "guest"}, "flags": 1, "additional_name": "Guest"}, added
    assert call("PUT", f"/lobbies/{lobby_id}/members/999999999999999999", bot_token, {}, expected=404)["code"] == 10013
    assert call("PUT", f"/lobbies/{lobby_id}/members/{outsider_id}", owner, {}, expected=403)["code"] == 50001
    assert call("DELETE", f"/lobbies/{lobby_id}/members/{outsider_id}", bot_token, expected=204) == b""

    bulk = call("POST", f"/lobbies/{lobby_id}/members/bulk", bot_token,
                [{"id": outsider_id, "metadata": {"role": "bulk"}}, {"id": mate_id, "metadata": {"team": "red"}}])
    bulk_members = {member["id"]: member for member in bulk}
    assert bulk_members[outsider_id]["metadata"] == {"role": "bulk"} and bulk_members[mate_id]["metadata"] == {"team": "red"}, bulk
    removed = call("POST", f"/lobbies/{lobby_id}/members/bulk", bot_token, [{"id": outsider_id, "remove_member": True}])
    assert outsider_id not in {member["id"] for member in removed}, removed
    assert call("POST", f"/lobbies/{lobby_id}/members/bulk", bot_token, [], expected=400)["code"] == 50035

    # ---- guild invites -------------------------------------------------------------------
    call("PATCH", f"/lobbies/{lobby_id}/channel-linking", bot_token, {"channel_id": channel_id})
    self_invite = call("POST", f"/lobbies/{lobby_id}/members/@me/invites", owner)  # OAuth2 route, owner is a member
    assert re.fullmatch(r"[0-9A-Za-z]{8}", self_invite["code"]), self_invite
    user_invite = call("POST", f"/lobbies/{lobby_id}/members/{mate_id}/invites", bot_token)
    assert re.fullmatch(r"[0-9A-Za-z]{8}", user_invite["code"]), user_invite
    assert call("POST", f"/lobbies/{lobby_id}/members/{mate_id}/invites", owner, expected=403)["code"] == 50001
    assert query(datasource, f"SET NOCOUNT ON; SELECT CONCAT(guild_id,'|',channel_id,'|',inviter_id,'|',ISNULL(target_user_id,0)) "
                             f"FROM dbo.invites WHERE code='{self_invite['code']}'") == f"{guild_id}|{channel_id}|{owner_id}|0"
    assert query(datasource, f"SET NOCOUNT ON; SELECT CONCAT(guild_id,'|',channel_id,'|',inviter_id,'|',target_user_id) "
                             f"FROM dbo.invites WHERE code='{user_invite['code']}'") == f"{guild_id}|{channel_id}|{bot_id}|{mate_id}"
    call("PATCH", f"/lobbies/{lobby_id}/channel-linking", bot_token, {"channel_id": None})
    assert call("POST", f"/lobbies/{lobby_id}/members/@me/invites", owner, expected=400)["code"] == 0

    # ---- messages ------------------------------------------------------------------------
    first = call("POST", f"/lobbies/{lobby_id}/messages", owner, {"content": "hello lobby", "flags": 0}, expected=201)
    assert (first["type"], first["content"], first["flags"]) == (0, "hello lobby", 0), first
    assert first["lobby_id"] == lobby_id and first["channel_id"] == lobby_id, first  # unlinked: lobby id stands in
    assert first["author"]["id"] == owner_id and first["metadata"] == {} and first["moderation_metadata"] == {}, first
    assert {"id", "username", "discriminator", "avatar", "public_flags", "flags", "bot", "system",
            "global_name", "primary_guild"} <= set(first["author"]), first["author"]
    assert call("POST", f"/lobbies/{lobby_id}/messages", owner, {"content": ""}, expected=400)["code"] == 50035
    assert call("POST", f"/lobbies/{lobby_id}/messages", stranger, {"content": "hi"}, expected=403)["code"] == 50001

    # The whole SDKMessageRequest round-trips.
    sdk = {
        "content": "full payload",
        "embeds": [{"title": "t"}],
        "allowed_mentions": {"parse": [], "replied_user": False},
        "sticker_ids": ["123456789012345678"],
        "components": [{"type": 10, "content": "hi"}],
        "attachments": [{"id": "0", "filename": "a.txt"}],
        "poll": {"question": {"text": "q"}, "answers": [{"poll_media": {"text": "a"}}]},
        "message_reference": {"message_id": first["id"]},
        "nonce": "abc123",
        "tts": False,
        "flags": 0,
        "shared_client_theme": {"colors": ["#000000"]},
        "enforce_nonce": True,
    }
    full = call("POST", f"/lobbies/{lobby_id}/messages", owner, sdk, expected=201)
    assert full["content"] == sdk["content"] and full["flags"] == 0, full
    for field in ("embeds", "allowed_mentions", "sticker_ids", "components", "attachments", "poll",
                  "message_reference", "nonce", "tts", "shared_client_theme", "enforce_nonce"):
        assert full[field] == sdk[field], (field, full.get(field), sdk[field])
    for bad in ({"content": "x" * 4001}, {"content": "x", "sticker_ids": ["not-a-snowflake"]},
                {"content": "x", "components": [{}] * 41}, {"content": "x", "tts": "yes"}):
        assert call("POST", f"/lobbies/{lobby_id}/messages", owner, bad, expected=400)["code"] == 50035, bad

    call("PATCH", f"/lobbies/{lobby_id}/channel-linking", bot_token, {"channel_id": channel_id})
    second = call("POST", f"/lobbies/{lobby_id}/messages", mate, {"content": "reply"}, expected=201)
    assert second["channel_id"] == channel_id and second["author"]["id"] == mate_id, second
    listed = call("GET", f"/lobbies/{lobby_id}/messages", owner)
    assert [message["id"] for message in listed] == [second["id"], full["id"], first["id"]], listed
    assert call("GET", f"/lobbies/{lobby_id}/messages?limit=1", owner)[0]["id"] == second["id"]
    assert call("GET", f"/lobbies/{lobby_id}/messages?limit=0", owner, expected=400)["code"] == 50035
    assert call("GET", f"/lobbies/{lobby_id}/messages?limit=201", owner, expected=400)["code"] == 50035

    # ---- moderation metadata -------------------------------------------------------------
    assert call("PUT", f"/lobbies/{lobby_id}/messages/{full['id']}/moderation-metadata", owner,
                {"reason": "spam"}, expected=403)["code"] == 50001  # author, but not a bot
    assert call("PUT", f"/lobbies/{lobby_id}/messages/{full['id']}/moderation-metadata", bot_token,
                {"reason": "spam", "source": "contract"}, expected=204) == b""
    moderated = next(message for message in call("GET", f"/lobbies/{lobby_id}/messages", owner) if message["id"] == full["id"])
    assert moderated["moderation_metadata"] == {"reason": "spam", "source": "contract"}, moderated
    assert call("PUT", f"/lobbies/{lobby_id}/messages/{full['id']}/moderation-metadata", stranger,
                {"x": "y"}, expected=403)["code"] == 50001
    too_many = {f"k{i}": "v" for i in range(6)}
    assert call("PUT", f"/lobbies/{lobby_id}/messages/{full['id']}/moderation-metadata", bot_token,
                too_many, expected=400)["code"] == 50035
    assert call("PUT", f"/lobbies/{lobby_id}/messages/999999999999999999/moderation-metadata", bot_token,
                {"a": "b"}, expected=404)["code"] == 10008

    # ---- leave / ownership ---------------------------------------------------------------
    assert call("DELETE", f"/lobbies/{lobby_id}/members/@me", owner, expected=204) == b""
    assert call("GET", f"/lobbies/{lobby_id}/messages", owner, expected=403)["code"] == 50001

    # ---- create_or_join by secret (OAuth2) -----------------------------------------------
    secret = "s3cret-" + uuid4().hex
    joined = call("PUT", "/lobbies", owner, {"secret": secret, "name": "Secret Lobby",
                  "lobby_metadata": {"k": "v"}, "member_metadata": {"seat": "1"}, "flags": 1})
    secret_lobby = joined["id"]
    assert joined["metadata"] == {"k": "v"} and joined["flags"] == 1, joined
    assert joined["application_id"] == "0", joined  # a user token derives no application
    rejoined = call("PUT", "/lobbies", stranger, {"secret": secret, "member_metadata": {"seat": "2"}})
    assert rejoined["id"] == secret_lobby, rejoined
    seat = next(member for member in rejoined["members"] if member["id"] == stranger_id)
    assert seat["metadata"] == {"seat": "2"}, seat
    other = call("PUT", "/lobbies", stranger, {"secret": "other-" + uuid4().hex})
    assert other["id"] != secret_lobby, other
    assert call("PUT", "/lobbies", owner, {}, expected=400)["code"] == 50035
    assert call("PUT", "/lobbies", owner, {"secret": "x" * 251}, expected=400)["code"] == 50035

    # OAuth2 channel linking on a user-owned lobby; the bot has no access to it.
    user_link = call("PATCH", f"/lobbies/{secret_lobby}/channel-linking", owner, {"channel_id": channel_id})
    assert user_link["linked_channel"]["id"] == channel_id, user_link
    assert call("GET", f"/lobbies/{secret_lobby}", owner, expected=403)["code"] == 50001  # bot-only route
    assert call("GET", f"/lobbies/{secret_lobby}", bot_token, expected=403)["code"] == 50001  # no access

    # ---- idle timeout (background sweep + lazy read) -------------------------------------
    idle = call("PUT", "/lobbies", owner, {"secret": "idle-" + uuid4().hex, "idle_timeout_seconds": 5})
    idle_id = idle["id"]
    call("POST", f"/lobbies/{idle_id}/messages", owner, {"content": "dies with the lobby"}, expected=201)
    assert query(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.lobbies WHERE id={idle_id}") == "1"
    time.sleep(8)
    assert query(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.lobbies WHERE id={idle_id}") == "0"
    assert query(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.lobby_members WHERE lobby_id={idle_id}") == "0"
    assert query(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.lobby_messages WHERE lobby_id={idle_id}") == "0"
    assert call("GET", f"/lobbies/{idle_id}", bot_token, expected=404)["code"] == 10057

    # ---- delete --------------------------------------------------------------------------
    assert call("DELETE", f"/lobbies/{lobby_id}", owner, expected=403)["code"] == 50001
    assert call("DELETE", f"/lobbies/{lobby_id}", bot_token, expected=204) == b""
    assert call("GET", f"/lobbies/{lobby_id}", bot_token, expected=404)["code"] == 10057
    assert call("DELETE", f"/lobbies/{lobby_id}", bot_token, expected=204) == b""  # safe when already deleted
    assert query(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.lobby_messages WHERE lobby_id={lobby_id}") == "0"

    # ---- gateway events + override webhook delivery ---------------------------------------
    def wait_lobby(sock, name, lobby, timeout=10):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            frame = sock.recv(timeout=max(0.5, deadline - time.monotonic()))
            if frame.get("t") != name:
                continue
            data = frame.get("d") or {}
            if data.get("id") == lobby or data.get("lobby_id") == lobby:
                return data
        raise AssertionError(f"no {name} for lobby {lobby}")

    def next_webhook(name):
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            _path, _headers, raw = sink.next(timeout=max(0.5, deadline - time.monotonic()))
            event = json.loads(raw)
            if event["event"]["type"] == name:
                return event
        raise AssertionError(f"no webhook {name}")

    event_socket = Socket(origin, owner)
    try:
        event_lobby = call("POST", "/lobbies", bot_token, {
            "name": "Event Lobby", "members": [{"id": owner_id}],
            "override_event_webhooks_url": sink.url + "/events"}, expected=201)
        event_id = event_lobby["id"]
        created_event = wait_lobby(event_socket, "LOBBY_CREATE", event_id)
        assert created_event["id"] == event_id and created_event["voice_states"] == [], created_event
        assert isinstance(created_event["region"], str) and created_event["members"], created_event
        assert next_webhook("LOBBY_CREATE")["event"]["data"]["id"] == event_id

        call("PUT", f"/lobbies/{event_id}/members/{outsider_id}", bot_token, {})
        added_event = wait_lobby(event_socket, "LOBBY_MEMBER_ADD", event_id)
        assert added_event["member"]["id"] == outsider_id and added_event["application_id"] == app_id, added_event
        assert next_webhook("LOBBY_MEMBER_ADD")["event"]["data"]["member"]["id"] == outsider_id

        call("PUT", f"/lobbies/{event_id}/members/{outsider_id}", bot_token, {"metadata": {"role": "vip"}})
        updated_event = wait_lobby(event_socket, "LOBBY_MEMBER_UPDATE", event_id)
        assert updated_event["member"]["metadata"] == {"role": "vip"}, updated_event

        call("DELETE", f"/lobbies/{event_id}/members/{outsider_id}", bot_token, expected=204)
        removed_event = wait_lobby(event_socket, "LOBBY_MEMBER_REMOVE", event_id)
        assert removed_event["member"]["id"] == outsider_id, removed_event

        call("PATCH", f"/lobbies/{event_id}", bot_token, {"name": "Event Lobby Renamed"})
        assert wait_lobby(event_socket, "LOBBY_UPDATE", event_id)["id"] == event_id

        call("DELETE", f"/lobbies/{event_id}", bot_token, expected=204)
        assert wait_lobby(event_socket, "LOBBY_DELETE", event_id) == {"id": event_id, "reason": "deleted"}
    finally:
        event_socket.close()
    sink.close()

    print(f"PASS: {checks} lobby checks (lifecycle, channel linking, members, invites, messages, moderation, idle, gating, gateway events, override webhook)")


def rate_limit_contract(origin, datasource):
    checks = 0
    user, user_id, _ = register(origin, "LobbyRate")

    status, headers, body = raw_http(origin, "PUT", "/lobbies", user, {"secret": "rate-" + uuid4().hex})
    assert status == 200, (status, body)
    checks += 1
    for name in ("X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset",
                 "X-RateLimit-Reset-After", "X-RateLimit-Bucket"):
        assert name in headers, (name, headers)
    # Admitted requests carry the last limiter visited (the error limiter); the 429 below is global.
    assert headers["X-RateLimit-Limit"].isdigit() and headers["X-RateLimit-Bucket"], headers

    lobby_id = body["id"]
    blocked = None
    for _ in range(30):
        status, headers, body = raw_http(origin, "GET", f"/lobbies/{lobby_id}", user)
        if status == 429:
            blocked = (headers, body)
            break
        assert status == 403, (status, body)  # a member, but GET /lobbies/:id is bot-only
    assert blocked is not None, "the global limiter never rejected a lobby request"
    headers, body = blocked
    checks += 1
    assert headers.get("Retry-After") is not None, headers
    assert headers.get("X-RateLimit-Scope") == "global" and headers.get("X-RateLimit-Global") == "true", headers
    assert body["message"] == "You are being rate limited." and body["global"] is True, body
    assert isinstance(body["retry_after"], int), body
    print(f"PASS: {checks} lobby rate-limit checks (headers on the route, 429 from the global limiter)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    dll = parser.parse_args().dll.absolute()
    with disposable_host(dll, extra_env={"Spacebar__Operations__LobbyIdleSweepSeconds": "1",
                                        "Spacebar__Operations__LobbyIdleSweepInitialSeconds": "0"}) as host:
        contract(*host)
    with disposable_host(dll, extra_env={"Spacebar__Limits__Rate__Enabled": "true",
                                        "Spacebar__Limits__Rate__Global__Count": "12",
                                        "Spacebar__Limits__Rate__Global__Window": "60"}) as host:
        rate_limit_contract(*host)
