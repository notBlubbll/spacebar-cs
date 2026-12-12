"""Contract for the canary-client channel routes registered by Extras/MissingClientRoutes.cs.

The hub registers every path in missing-batches/channels.json for all verbs with auth and a
default shape; Spacebar.API/Controllers/API/Missing/ChannelsMissing.cs narrows the routes whose
behavior is known. This contract boots a disposable SpacebarCheck server, creates a guild and a
channel, seeds the few rows that have no REST path (lobby link, store SKU, voice state, report),
and checks every HTTP route in the batch:

  * an authenticated request is never 404,
  * an unauthenticated request is 400/401,
  * a concrete handler returns its documented shape.

The webapp:/// billing handoff is a client deep link, not an HTTP route, so it is reported as dead.

    python Test/Spacebar.Server/contracts/missing_channels_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
"""

import argparse
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host, sql

# The channels batch (missing-batches/channels.json) is vendored here so the contract does not
# depend on a scratch directory outside the repository.
BATCH_ROUTES = [
    "/api/channels/:id/add-safety-warning",
    "/api/channels/:id/application-commands/search",
    "/api/channels/:id/clips-remote-trigger",
    "/api/channels/:id/conversations",
    "/api/channels/:id/conversations/:id",
    "/api/channels/:id/conversations/:id/messages",
    "/api/channels/:id/convert",
    "/api/channels/:id/custom-call-sounds",
    "/api/channels/:id/directory-entries/counts",
    "/api/channels/:id/directory-entries/list",
    "/api/channels/:id/directory-entries/search",
    "/api/channels/:id/directory-entry/:id",
    "/api/channels/:id/follower-message-stats",
    "/api/channels/:id/icons/:id.jpg",
    "/api/channels/:id/integrations/:id",
    "/api/channels/:id/linked-lobby",
    "/api/channels/:id/media-post-preview",
    "/api/channels/:id/safety-warning/report-false-positive",
    "/api/channels/:id/safety-warnings",
    "/api/channels/:id/safety-warnings/ack",
    "/api/channels/:id/send-soundboard-echo",
    "/api/channels/:id/store-listing",
    "/api/channels/:id/store-listing/entitlement-grant",
    "/api/channels/:id/store-listings/:id",
    "/api/channels/:id/voice-hangout",
    "/api/channels/:id/voice-history",
    "/api/messages-log/guild-channels/get",
    "/api/messages-log/private-channels/get",
    "/api/mod-report/:id/close",
    "/api/mod-report/:id/reopen",
    "/api/threads/bulk",
    "/api/voice/:id/match-public-key",
    "/api/voice/public-keys",
    "webapp:///billing/premium/subscribe/login-handoff?handoff_key=:id&handoff_token=:id&destination=:id",
]
HTTP_ROUTES = [route for route in BATCH_ROUTES if route.startswith("/api/")]
DEAD_ROUTES = [route for route in BATCH_ROUTES if not route.startswith("/api/")]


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
        return response.status, json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, status=200):
        nonlocal checks
        code, result = http(origin, method, path, token, body)
        assert code == status, (method, path, code, result)
        checks += 1
        return result

    def check(method, path, token, body=None, status=200, shape=None):
        """Authenticated request (asserted status/shape), then the same request unauthenticated."""
        result = call(method, path, token, body, status)
        if shape is not None:
            shape(result)
        unauthenticated, _ = http(origin, method, path, None, body)
        assert unauthenticated in (400, 401), (method, path, unauthenticated)
        return result

    def keys(*required):
        def shape(result):
            assert isinstance(result, dict), result
            for key in required:
                assert key in result, (key, result)
        return shape

    def array(result):
        assert isinstance(result, list), result

    def array_of(*required):
        def shape(result):
            array(result)
            for item in result:
                assert isinstance(item, dict), item
                for key in required:
                    assert key in item, (key, item)
        return shape

    def register(label):
        name = "Missing" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], call("GET", "/auth/whoami", result["token"])["id"]

    owner, owner_id = register("Owner")
    guild = call("POST", "/guilds", owner, {"name": "Missing-" + uuid4().hex[:8]}, 201)
    gid = guild["id"]
    channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "contract", "type": 0}, 201)
    cid = channel["id"]
    message = call("POST", f"/channels/{cid}/messages", owner, {"content": "preview me"}, 200)
    base = f"/channels/{cid}"

    # Rows with no REST path in the native surface: a linked lobby, a store SKU, a voice state and
    # a moderator report. The disposable database is thrown away with the host.
    sql(datasource, f"""
        INSERT dbo.lobbies(id,application_id,owner_id,name,linked_channel_id,created_at,updated_at)
        VALUES (910000000000000001,0,{owner_id},N'Contract Lobby',{cid},SYSUTCDATETIME(),SYSUTCDATETIME());
        INSERT dbo.store_skus(id,application_id,type,product_line,name,slug,premium,exclusive,flags,access_type)
        VALUES (N'contract-sku',NULL,0,0,N'Contract SKU',N'contract-sku',0,0,0,1);
        INSERT dbo.voice_states(id,guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_video,suppress,connected_at)
        VALUES (920000000000000001,{gid},{cid},{owner_id},N'contract-session',0,0,0,0,0,0,1700000000);
        INSERT dbo.reports(id,type,status,reporter_id,guild_id,channel_id,reason,created_at)
        VALUES (930000000000000001,N'message',N'open',{owner_id},{gid},{cid},N'contract report',SYSUTCDATETIME());
        """)

    try:
        # 1. add-safety-warning / 19. safety-warnings / 20. ack / 18. report-false-positive
        warning = check("POST", base + "/add-safety-warning", owner, {"warning_type": "raid", "message": "stay alert"}, 200, keys("id", "channel_id", "warning_type"))
        warnings = check("GET", base + "/safety-warnings", owner, shape=array)
        assert any(item.get("id") == warning["id"] for item in warnings), warnings
        ack = check("POST", base + "/safety-warnings/ack", owner, shape=keys("acknowledged", "warnings"))
        assert ack["acknowledged"] >= 1, ack
        false_positive = check("POST", base + "/safety-warning/report-false-positive", owner, None, 200, keys("reported", "report_id"))
        assert false_positive["reported"] is True, false_positive
        check("DELETE", base + "/safety-warnings", owner, None, 204)

        # 4/5/6. conversations list/create, one conversation, its messages
        conversation_list = check("GET", base + "/conversations", owner, shape=array)
        conversation = check("POST", base + "/conversations", owner, {"name": "contract conversation"}, 201, keys("id", "name"))
        conversation_id = conversation["id"]
        check("GET", base + "/conversations/" + conversation_id, owner, shape=keys("id", "channel_id", "name"))
        call("POST", f"/channels/{conversation_id}/messages", owner, {"content": "inside conversation"}, 200)
        conversation_messages = check("GET", base + f"/conversations/{conversation_id}/messages", owner, shape=array)
        assert conversation_messages, conversation_messages

        # 7. convert (idempotent for a text channel)
        converted = check("POST", base + "/convert", owner, {"type": 0}, shape=keys("id", "type"))
        assert converted["type"] == 0, converted

        # 8. custom-call-sounds
        check("POST", base + "/custom-call-sounds", owner, {}, 200, keys("channel_id", "sounds"))

        # 9/10/11/12. directory entries
        counts = check("GET", base + "/directory-entries/counts", owner, shape=keys("count", "guilds", "users"))
        assert counts["guilds"] >= 1, counts
        entries = check("GET", base + "/directory-entries/list", owner, shape=array_of("id", "name"))
        assert any(entry["id"] == gid for entry in entries), entries
        searched = check("GET", base + "/directory-entries/search?query=" + guild["name"], owner, shape=array_of("id", "name"))
        assert any(entry["id"] == gid for entry in searched), searched
        entry = check("GET", base + "/directory-entry/" + gid, owner, shape=keys("id", "name"))
        assert entry["id"] == gid, entry
        check("DELETE", base + "/directory-entry/" + gid, owner, shape=keys("id", "deleted"))

        # 13. follower-message-stats
        check("GET", base + "/follower-message-stats", owner, shape=keys("channels_following", "guilds_following", "messages_sent"))

        # 14. channel icon (stored icon or the placeholder JPEG)
        check("GET", base + "/icons/0.jpg", owner, shape=lambda result: None)

        # 15. channel integration
        check("GET", base + "/integrations/0", owner, shape=keys("id", "type", "enabled"))
        check("DELETE", base + "/integrations/0", owner, None, 204)

        # 16. linked-lobby GET then DELETE (the documented verb)
        linked = check("GET", base + "/linked-lobby", owner, shape=keys("channel_id", "linked", "lobbies"))
        assert linked["linked"] is True, linked
        check("DELETE", base + "/linked-lobby", owner, None, 204)
        unlinked = check("GET", base + "/linked-lobby", owner, shape=keys("linked"))
        assert unlinked["linked"] is False, unlinked

        # 17. media-post-preview
        preview = check("GET", base + "/media-post-preview?message_id=" + message["id"], owner, shape=keys("id", "channel_id", "content"))
        assert preview["id"] == message["id"], preview

        # 21. send-soundboard-echo
        check("POST", base + "/send-soundboard-echo", owner, {"sound_id": "1"}, 200, keys("id", "channel_id", "sound_id"))

        # 22/24/23. store listing, SKU listing, entitlement grant
        check("GET", base + "/store-listing", owner, shape=keys("id", "channel_id", "listings"))
        check("GET", base + "/store-listings/contract-sku", owner, shape=keys("id", "sku_id", "available"))
        granted = check("POST", base + "/store-listing/entitlement-grant", owner, {"sku_id": "contract-sku"}, shape=keys("granted", "entitlement_id"))
        assert granted["granted"] is True, granted

        # 25/26. voice hangout and history (seeded voice state)
        hangout = check("GET", base + "/voice-hangout", owner, shape=keys("channel_id", "active", "participants"))
        assert hangout["active"] is True, hangout
        history = check("GET", base + "/voice-history", owner, shape=array_of("channel_id", "user_id"))
        assert any(item["user_id"] == owner_id for item in history), history

        # 3. clips-remote-trigger
        check("POST", base + "/clips-remote-trigger", owner, {}, 200, keys("clip_id", "channel_id", "status"))

        # 2. application-commands search
        check("GET", base + "/application-commands/search?query=contract", owner, shape=keys("application_commands", "applications"))

        # 27/28. message logs
        guild_log = check("POST", "/messages-log/guild-channels/get", owner, {"guild_id": gid}, shape=keys("channels"))
        assert any(item["channel_id"] == cid for item in guild_log["channels"]), guild_log
        check("POST", "/messages-log/private-channels/get", owner, {}, shape=keys("channels"))

        # 29/30. moderator report close then reopen
        closed = check("POST", f"/mod-report/930000000000000001/close", owner, {}, shape=keys("id", "status", "updated"))
        assert closed["updated"] is True and closed["status"] == "resolved", closed
        reopened = check("POST", f"/mod-report/930000000000000001/reopen", owner, {}, shape=keys("id", "status", "updated"))
        assert reopened["updated"] is True and reopened["status"] == "open", reopened

        # 31. threads/bulk
        bulk = check("POST", "/threads/bulk", owner, {"thread_ids": [conversation_id]}, shape=keys("threads", "members"))
        assert any(item["id"] == conversation_id for item in bulk["threads"]), bulk

        # 32/33. voice public keys
        matched = check("POST", f"/voice/{owner_id}/match-public-key", owner, {"public_key": "contract-key", "key_version": 1},
                        shape=keys("user_id", "matched", "public_key", "key_version"))
        assert matched["user_id"] == owner_id, matched
        check("PUT", "/voice/public-keys", owner, {"public_keys": []}, shape=keys("public_keys", "submitted"))

        # Every HTTP route in the batch is covered above; the webapp handoff is not an HTTP route.
        assert len(HTTP_ROUTES) == 33, HTTP_ROUTES
    finally:
        call("DELETE", f"/guilds/{gid}", owner, status=204)

    print(f"PASS: {checks} missing-channel HTTP checks across {len(HTTP_ROUTES)} routes ({len(DEAD_ROUTES)} webapp deep link reported dead)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll",
                        help="Already-built server DLL used when this script starts its own host")
    parser.add_argument("--origin", help="Loopback origin of an already-running disposable host")
    parser.add_argument("--disposable-host", action="store_true", help="Confirm a supplied --origin host/database is new and disposable")
    parser.add_argument("--datasource", help=r"SQL Server LocalDB datasource, e.g. (localdb)\SpacebarCheckXXXXXXXXXXXX")
    args = parser.parse_args()
    if args.origin:
        if not args.disposable_host or urlparse(args.origin).hostname not in ("127.0.0.1", "localhost", "::1"):
            parser.error("Use a loopback fresh test host and explicitly pass --disposable-host")
        if not args.datasource:
            parser.error("--datasource is required with --origin")
        run_contract(args.origin.rstrip("/"), args.datasource)
    else:
        with disposable_host(args.dll) as (origin, datasource):
            run_contract(origin, datasource)
