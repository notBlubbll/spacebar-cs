"""Chat depth + thread auto-archive contract on a disposable SpacebarCheck LocalDB host.

Covers the discord-oss thread archiver (src/api/util/handlers/Thread.ts) and the chat
limits this slice closes: bulk-ack size and MESSAGE_ACK, pinned-list paging and the pin
cap, reaction clearing, hard delete, and bulk-delete length. Also the MessageSearch mentions
filter (user/@everyone only, CHAT-S01) and the native-only PUT backfill route (CHAT-S03). The archiver's first pass
is 10s after the host is ready and then every 60s, so the archive checks poll for up
to 90s. Run from R:\\ after building:

  python Test/Spacebar.Server/chat_depth_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
"""
import argparse
import json
import os
import socket as socket_module
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path

from calls_search_contract import PROJECT, http, identify, sql, sql_scalar, wait_for
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from websockets.sync.client import connect


@contextmanager
def disposable_host(dll):
    """Same disposable LocalDB host as calls_search_contract, with a 90s ready wait.

    The shared helper's 60s budget is tight while stdout is block-buffered, so this
    copy forces unbuffered logs and waits long enough for the first migration.
    """
    instance = "SpacebarCheck" + __import__("uuid").uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-depth-") as directory:
        # Python's private DACL hides TemporaryDirectory from LocalDB's service token.
        subprocess.run(["icacls", directory, "/inheritance:e"], check=False, capture_output=True)
        subprocess.run(["sqllocaldb", "create", instance, "-s"], check=True)
        try:
            path = str(Path(directory)).replace("'", "''")
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');"], check=True)
            with socket_module.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            key_path = Path(directory) / "instance.pem"
            key_path.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
                serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "ASPNETCORE_URLS": origin,
                "Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__Auth__PrivateKeyPath": str(key_path),
                "Spacebar__register__defaultRights": "875069521787905",
                "PYTHONUNBUFFERED": "1",
            })
            subprocess.run(["dotnet", str(dll), "--migrate"], env=env, cwd=directory, check=True)
            log_path = Path(directory) / "host.log"
            with log_path.open("w") as log, subprocess.Popen(
                    ["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=subprocess.STDOUT) as server:
                try:
                    deadline = time.monotonic() + 180
                    while True:
                        try:
                            from urllib.request import urlopen
                            with urlopen(origin + "/readyz", timeout=2) as resp:
                                if resp.status == 200:
                                    break
                        except OSError:
                            pass
                        if server.poll() is not None or time.monotonic() > deadline:
                            log.flush()
                            raise RuntimeError("Native host did not become ready:\n" + log_path.read_text(errors="replace")[-4000:])
                        time.sleep(0.3)
                    yield origin, datasource
                except BaseException:
                    log.flush()
                    print(log_path.read_text(errors="replace")[-4000:], file=sys.stderr)
                    raise
                finally:
                    server.terminate()
                    try:
                        server.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        server.kill()
                        server.wait()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            subprocess.run(["sqllocaldb", "delete", instance], check=True)


def contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def register(label):
        name = "Depth" + label + __import__("uuid").uuid4().hex[:8]
        token = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "SeCuRe99!" + name, "date_of_birth": "1990-01-01", "consent": True,
        }, expected=200)["token"]
        who = call("GET", "/auth/whoami", token)
        return token, who["id"]

    owner, oid = register("Owner")
    peer, pid = register("Peer")
    guild = call("POST", "/guilds", owner, {"name": "Depth"}, expected=201)["id"]
    channel = call("POST", f"/guilds/{guild}/channels", owner, {"name": "room", "type": 0}, expected=201)["id"]
    # GUILD_NEWS requires the guild NEWS feature (discord-oss guilds/#guild_id/channels.ts).
    call("PATCH", f"/guilds/{guild}", owner, {"features": ["NEWS"]})
    news = call("POST", f"/guilds/{guild}/channels", owner, {"name": "news", "type": 5}, expected=201)["id"]
    # Instance bit 0 bypasses the bulk-delete cap. Drop it but keep SELF_DELETE_MESSAGES (1<<22).
    # Drop instance bit 0 (it bypasses the bulk cap) but keep send/edit/react/delete.
    sql(datasource, f"UPDATE dbo.users SET rights=CAST(48234496 AS bigint) WHERE id={oid}")

    sent = call("POST", f"/channels/{channel}/messages", owner, {"content": "depth", "nonce": "n-1"})
    mid = sent["id"]
    assert "nonce" in sent
    edited = call("PATCH", f"/channels/{channel}/messages/{mid}", owner, {"content": "depth-edited"})
    assert edited["content"] == "depth-edited" and edited["id"] == mid
    checks += 1

    # CHAT-S02: attachment URLs are signed by the media layer on every read; the signed CDN
    # read keeps its public immutable cache and an older URL stays valid until it expires.
    sql(datasource, "DELETE FROM dbo.config WHERE [key] IN (N'security_cdnSignUrls', N'security_cdnSignatureKey', N'security_cdnSignatureIncludeIp', N'security_cdnSignatureIncludeUserAgent');"
                    "INSERT dbo.config([key],[value]) VALUES (N'security_cdnSignUrls', N'true'), (N'security_cdnSignatureKey', NCHAR(34)+N'depth-contract-key'+NCHAR(34)),"
                    " (N'security_cdnSignatureIncludeIp', N'false'), (N'security_cdnSignatureIncludeUserAgent', N'false');")
    try:
        import urllib.parse
        import urllib.request
        boundary = "----depth" + __import__("uuid").uuid4().hex
        payload = {"content": "signed-depth", "attachments": [{"id": 0, "filename": "depth.txt"}]}
        raw = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"payload_json\"\r\nContent-Type: application/json\r\n\r\n").encode() + json.dumps(payload).encode()
        raw += (f"\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"files[0]\"; filename=\"depth.txt\"\r\nContent-Type: text/plain\r\n\r\n").encode() + b"depth-bytes"
        raw += f"\r\n--{boundary}--\r\n".encode()
        upload = urllib.request.Request(origin + "/api/v9/channels/" + channel + "/messages", data=raw, method="POST",
            headers={"Content-Type": f"multipart/form-data; boundary={boundary}", "Authorization": owner})
        with urllib.request.urlopen(upload, timeout=30) as response:
            signed = json.loads(response.read())
        attachment = signed["attachments"][0]
        first_url = attachment["url"]
        parsed = urllib.parse.urlparse(first_url)
        query = urllib.parse.parse_qs(parsed.query)
        assert set(query) >= {"ex", "is", "hm"} and attachment["proxy_url"] == first_url and len(query["hm"][0]) == 64, attachment
        with urllib.request.urlopen(origin + parsed.path + "?" + parsed.query, timeout=30) as response:
            assert response.read() == b"depth-bytes" and "immutable" in response.headers.get("Cache-Control", "")
        # The URL is exactly the media policy's HMAC-SHA256 over path+issued+expires (IP/UA disabled).
        import hashlib
        import hmac
        assert query["hm"][0] == hmac.new(b"depth-contract-key", (parsed.path + query["is"][0] + query["ex"][0]).encode(), hashlib.sha256).hexdigest()
        checks += 3
        reread = call("GET", f"/channels/{channel}/messages/{signed['id']}", owner)
        assert reread["attachments"][0]["url"] != first_url
        with urllib.request.urlopen(origin + parsed.path + "?" + parsed.query, timeout=30) as response:
            assert response.read() == b"depth-bytes"
        checks += 2
    finally:
        sql(datasource, "DELETE FROM dbo.config WHERE [key] IN (N'security_cdnSignUrls', N'security_cdnSignatureKey', N'security_cdnSignatureIncludeIp', N'security_cdnSignatureIncludeUserAgent');")

    wsurl = origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json"
    with connect(wsurl, compression=None) as ws:
        identify(ws, owner)
        call("PUT", f"/channels/{channel}/messages/{mid}/reactions/%F0%9F%91%8D/@me", owner, expected=204)
        added = wait_for(ws, "MESSAGE_REACTION_ADD")
        assert added["message_id"] == mid and added["emoji"]["name"] == "\U0001f44d"
        checks += 1
        call("DELETE", f"/channels/{channel}/messages/{mid}/reactions", owner, expected=204)
        cleared = wait_for(ws, "MESSAGE_REACTION_REMOVE_ALL")
        assert cleared["message_id"] == mid and cleared["channel_id"] == channel
        checks += 1
        again = call("GET", f"/channels/{channel}/messages/{mid}", owner)
        assert again.get("reactions") in ([], None)
        checks += 1
        # Burst/super reactions keep a separate burst_user_ids list, a type marker and burst
        # colors (discord-oss reactions.ts getType/usersOf/recount).
        super_msg = call("POST", f"/channels/{channel}/messages", owner, {"content": "super"})["id"]
        call("PUT", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D/@me?type=1", owner, expected=204)
        super_add = wait_for(ws, "MESSAGE_REACTION_ADD")
        assert super_add["message_id"] == super_msg and super_add["type"] == 1 and super_add["burst"] is True
        assert super_add["user_id"] == oid and super_add["message_author_id"] == oid
        assert len(super_add["burst_colors"]) == 2 and all(c.startswith("#") for c in super_add["burst_colors"]), super_add
        checks += 1
        shown = call("GET", f"/channels/{channel}/messages/{super_msg}", owner)["reactions"][0]
        assert shown["me_burst"] is True and shown["me"] is False and shown["count"] == 1
        assert shown["count_details"] == {"burst": 1, "normal": 0} and shown["burst_colors"] == super_add["burst_colors"]
        checks += 1
        # A normal reaction from the same user is a separate list and adds to the total.
        call("PUT", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D/@me", owner, expected=204)
        normal_add = wait_for(ws, "MESSAGE_REACTION_ADD")
        assert normal_add["type"] == 0 and normal_add["burst"] is False and normal_add["burst_colors"] == []
        checks += 1
        burst_users = call("GET", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D?type=1", owner)
        # reactions.ts clamps ?limit (Math.min(Math.max(Number(x) || 25, 1), 100)) instead of a 422.
        assert len(call("GET", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D?limit=0", owner)) == 1
        assert len(call("GET", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D?limit=101", owner)) <= 100
        assert len(call("GET", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D?limit=abc", owner)) == len(burst_users)
        assert [u["id"] for u in burst_users] == [oid], burst_users
        checks += 1
        # DELETE /:emoji/:type/:user_id removes only the burst entry.
        call("DELETE", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D/1/{oid}", owner, expected=204)
        super_remove = wait_for(ws, "MESSAGE_REACTION_REMOVE")
        assert super_remove["type"] == 1 and super_remove["burst"] is True and super_remove["user_id"] == oid
        assert "burst_colors" not in super_remove
        checks += 1
        left = call("GET", f"/channels/{channel}/messages/{super_msg}", owner)["reactions"][0]
        assert left["count_details"] == {"burst": 0, "normal": 1} and left["me_burst"] is False and left["me"] is True
        checks += 1
        # ?burst=true is the other spelling of the burst type.
        call("PUT", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D/@me?burst=true", owner, expected=204)
        assert wait_for(ws, "MESSAGE_REACTION_ADD")["burst"] is True
        call("DELETE", f"/channels/{channel}/messages/{super_msg}/reactions/%F0%9F%91%8D/@me?burst=true", owner, expected=204)
        assert wait_for(ws, "MESSAGE_REACTION_REMOVE")["burst"] is True
        checks += 1

        # Official discord-api-spec literals: PUT/DELETE .../reactions/{emoji}/@me.
        thumb = "%F0%9F%91%8D"
        call("PUT", f"/channels/{channel}/messages/{mid}/reactions/{thumb}/@me", owner, expected=204)
        added = wait_for(ws, "MESSAGE_REACTION_ADD")
        assert added["message_id"] == mid and added["user_id"] == oid and added["emoji"]["name"] == "\U0001f44d", added
        checks += 1
        call("DELETE", f"/channels/{channel}/messages/{mid}/reactions/{thumb}/@me", owner, expected=204)
        removed = wait_for(ws, "MESSAGE_REACTION_REMOVE")
        assert removed["message_id"] == mid and removed["user_id"] == oid, removed
        checks += 1
        # Removing a reaction that is not there is Unknown Reaction; a bad message id is Unknown Message.
        assert call("DELETE", f"/channels/{channel}/messages/{mid}/reactions/{thumb}/@me", owner, expected=404)["code"] == 10014
        checks += 1
        assert call("PUT", f"/channels/{channel}/messages/999999999999999999/reactions/{thumb}/@me", owner, expected=404)["code"] == 10008
        checks += 1
        # A non-member cannot SEE the channel, so the self-react write is denied before any reaction work.
        assert call("PUT", f"/channels/{channel}/messages/{mid}/reactions/{thumb}/@me", peer, expected=403)["code"] == 50013
        checks += 1

        # Two real pins, then a config cap of 1 must reject the next one (code 30003).
        first = call("POST", f"/channels/{channel}/messages", owner, {"content": "pin-a"})["id"]
        second = call("POST", f"/channels/{channel}/messages", owner, {"content": "pin-b"})["id"]
        call("PUT", f"/channels/{channel}/messages/pins/{first}", owner, expected=204)
        call("PUT", f"/channels/{channel}/messages/pins/{second}", owner, expected=204)
        sql(datasource, "INSERT dbo.config([key],[value]) VALUES(N'limits_channel_maxPins', N'1')")
        blocked = call("PUT", f"/channels/{channel}/messages/pins/{mid}", owner, expected=400)
        assert blocked["code"] == 30003
        checks += 1
        page = call("GET", f"/channels/{channel}/messages/pins?limit=1", owner)
        assert page["has_more"] is True and len(page["items"]) == 1
        checks += 1
        from urllib.parse import quote
        older = quote(page["items"][0]["pinned_at"], safe="")
        rest = call("GET", f"/channels/{channel}/messages/pins?limit=50&before={older}", owner)
        assert rest["has_more"] is False and len(rest["items"]) == 1 and rest["items"][0]["message"]["id"] != page["items"][0]["message"]["id"]
        checks += 1

        states = [{"channel_id": channel, "message_id": mid, "read_state_type": 0}]
        states += [{"channel_id": str(i), "message_id": mid, "read_state_type": 0} for i in range(1, 101)]
        assert call("POST", "/read-states/ack-bulk", owner, {"read_states": states}, expected=400)["code"] == 50035
        checks += 1
        call("POST", "/read-states/ack-bulk", owner, {"read_states": [
            {"channel_id": channel, "message_id": mid, "read_state_type": 0}]}, expected=204)
        acked = wait_for(ws, "MESSAGE_ACK")
        assert acked["channel_id"] == channel and acked["message_id"] == mid and isinstance(acked["version"], int)
        checks += 1

        # POST /read-states/ack: the single-entry twin of ack-bulk (Rigel). The bare entry and
        # the ack-bulk envelope are both accepted, and both fire MESSAGE_ACK.
        call("POST", "/read-states/ack", owner, {"channel_id": channel, "message_id": mid, "read_state_type": 0}, expected=204)
        acked = wait_for(ws, "MESSAGE_ACK")
        assert acked["channel_id"] == channel and acked["message_id"] == mid and isinstance(acked["version"], int)
        checks += 1
        call("POST", "/read-states/ack", owner, {"read_states": [{"channel_id": channel, "message_id": mid}]}, expected=204)
        acked = wait_for(ws, "MESSAGE_ACK")
        assert acked["channel_id"] == channel and acked["message_id"] == mid
        checks += 1

        # DELETE .../threads/ack clears the caller's unread state for every thread under the parent.
        thread = call("POST", f"/channels/{channel}/threads", owner, {"name": "ack-thread", "type": 11})["id"]
        call("POST", f"/channels/{thread}/messages", owner, {"content": "thread-unread"})
        read_state = "SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.read_states WHERE channel_id=" + thread + " AND user_id=" + oid
        assert int(sql_scalar(datasource, read_state)) >= 1, "thread read state was not created"
        call("DELETE", f"/channels/{channel}/threads/ack", owner, {"version": 2, "read_state_type": 0}, expected=204)
        assert sql_scalar(datasource, read_state) == "0", "threads/ack did not clear the thread read state"
        checks += 1

        # Official discord-api-spec literals: PUT/DELETE .../thread-members/@me. The creator is
        # already a member, so leave first, then join (twice: idempotent), then leave again.
        def thread_members():
            return int(sql_scalar(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.thread_members WHERE id={thread} AND member_idx=(SELECT [index] FROM dbo.members WHERE guild_id={guild} AND id={oid})"))
        assert thread_members() == 1, "thread creator should start as a member"
        call("DELETE", f"/channels/{thread}/thread-members/@me", owner, expected=204)
        assert thread_members() == 0
        checks += 1
        call("PUT", f"/channels/{thread}/thread-members/@me", owner, expected=204)
        assert thread_members() == 1
        checks += 1
        call("PUT", f"/channels/{thread}/thread-members/@me", owner, expected=204)
        assert thread_members() == 1
        checks += 1
        call("DELETE", f"/channels/{thread}/thread-members/@me", owner, expected=204)
        assert thread_members() == 0
        checks += 1
        assert call("DELETE", f"/channels/{thread}/thread-members/@me", owner, expected=404)["code"] == 10007
        checks += 1
        # peer is not in the guild, so the thread itself is not visible.
        assert call("PUT", f"/channels/{thread}/thread-members/@me", peer, expected=403)["code"] == 50013
        checks += 1

        doomed = call("POST", f"/channels/{channel}/messages", owner, {"content": "gone"})["id"]
        call("DELETE", f"/channels/{channel}/messages/{doomed}", owner, expected=204)
        assert call("GET", f"/channels/{channel}/messages/{doomed}", owner, expected=404)["code"] == 10008
        checks += 1
        kept = call("POST", f"/channels/{channel}/messages", owner, {"content": "kept"})["id"]
        bulk = [str(i) for i in range(1, 1002)]
        assert call("POST", f"/channels/{channel}/messages/bulk-delete", owner, {"messages": bulk}, expected=400)["code"] == 50035
        checks += 1
        also = call("POST", f"/channels/{channel}/messages", owner, {"content": "also"})["id"]
        call("POST", f"/channels/{channel}/messages/bulk-delete", owner, {"messages": [kept, also]}, expected=204)
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.messages WHERE id IN ({kept},{also})") == "0"
        checks += 1
        ws.send(json.dumps({"op": 1, "d": None}))
        dm = call("POST", "/users/@me/channels", owner, {"recipients": [pid]})["id"]
        # A DM created around a system message carries HAS_ONLY_SYSTEM_MESSAGES (1<<23); the first
        # user message clears it (discord-oss markDirectMessageStarted).
        sql(datasource, f"UPDATE dbo.channels SET flags=(flags|8388608) WHERE id={dm}")
        dm_msg = call("POST", f"/channels/{dm}/messages", owner, {"content": "dm"})["id"]
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT CASE WHEN flags & 8388608 = 0 THEN 1 ELSE 0 END FROM dbo.channels WHERE id={dm}") == "1"
        checks += 1
        assert call("POST", f"/channels/{dm}/messages/bulk-delete", owner, {"messages": [dm_msg, dm_msg]}, expected=400)["code"] == 50035
        checks += 1
        call("PUT", f"/channels/{dm}/recipients/@me", peer, {"consent_status": 1}, expected=204)
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT CASE WHEN message_request_timestamp IS NULL THEN 0 ELSE 1 END FROM dbo.recipients WHERE channel_id={dm} AND user_id={pid}") == "1"
        checks += 1
        mention_dm = call("POST", f"/channels/{dm}/messages", owner, {"content": f"hi <@{pid}>"})["id"]
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT mention_count FROM dbo.read_states WHERE channel_id={dm} AND user_id={pid}") == "1"
        # Upstream notifications.ts only increments mention_count; ReadState.badge_count is a
        # deprecated column that no handler writes in e9d908f3.
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT badge_count FROM dbo.read_states WHERE channel_id={dm} AND user_id={pid}") == "0"
        checks += 2
        call("POST", f"/channels/{dm}/messages/{mention_dm}/ack", peer, expected=200)
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT mention_count FROM dbo.read_states WHERE channel_id={dm} AND user_id={pid}") == "0"
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT badge_count FROM dbo.read_states WHERE channel_id={dm} AND user_id={pid}") == "0"
        checks += 2
        call("PUT", f"/channels/{dm}/recipients/@me", peer, {"consent_status": 2}, expected=204)
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT CASE WHEN message_request_timestamp IS NULL THEN 1 ELSE 0 END FROM dbo.recipients WHERE channel_id={dm} AND user_id={pid}") == "1"
        checks += 1
        call("DELETE", f"/channels/{dm}/recipients/@me", peer, expected=204)
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT closed FROM dbo.recipients WHERE channel_id={dm} AND user_id={pid}") == "1"
        checks += 1

        ws.send(json.dumps({"op": 1, "d": None}))
        # preload-messages keeps an ephemeral row only for the requester (discord-oss
        # preload-messages.ts flags&64 OR interaction_metadata.user_id = requester).
        sql(datasource, f"""INSERT dbo.messages(id,channel_id,guild_id,author_id,content,[timestamp],flags,interaction_metadata,reactions,embeds,tts,mention_everyone,type)
          VALUES (990000000000000001,{channel},{guild},{pid},'eph-other',DATEADD(second,5,SYSUTCDATETIME()),64,JSON_MODIFY(N'{{}}','$.user_id',N'{pid}'),N'[]',N'[]',0,0,0),
                 (990000000000000002,{channel},{guild},{pid},'eph-mine',DATEADD(second,4,SYSUTCDATETIME()),64,JSON_MODIFY(N'{{}}','$.user_id',N'{oid}'),N'[]',N'[]',0,0,0);""")
        preloaded = call("POST", "/channels/preload-messages", owner, {"channels": [channel]})
        assert [m["id"] for m in preloaded] == ["990000000000000002"], preloaded
        checks += 1

        ws.send(json.dumps({"op": 1, "d": None}))
        # Crosspost delete blanks the copy and sets SOURCE_MESSAGE_DELETED (bit 3).
        followed = call("POST", f"/guilds/{guild}/channels", owner, {"name": "follow", "type": 0}, expected=201)["id"]
        call("POST", f"/channels/{news}/followers", owner, {"webhook_channel_id": followed}, expected=200)
        source = call("POST", f"/channels/{news}/messages", owner, {"content": "announce"})["id"]
        call("POST", f"/channels/{news}/messages/{source}/crosspost", owner, expected=200)
        call("DELETE", f"/channels/{news}/messages/{source}", owner, expected=204)
        copies = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.messages WHERE channel_id={followed} AND (flags & 2)<>0")
        content = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT TOP(1) content FROM dbo.messages WHERE channel_id={followed} AND (flags & 2)<>0")
        flags = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT TOP(1) flags FROM dbo.messages WHERE channel_id={followed} AND (flags & 2)<>0")
        # sql_scalar treats a blank cell as None; a cleared body is blank, the original text would not be.
        assert copies == "1" and content is None and flags is not None and (int(flags) & 8) == 8, (copies, content, flags)
        checks += 1
        stats = call("GET", f"/channels/{news}/follower-stats", owner)
        assert stats["channels_following"] >= 1 and stats["guilds_following"] >= 1 and stats["subscribers_gained_since_last_post"] == 0
        checks += 1
        ws.send(json.dumps({"op": 1, "d": None}))
        when = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + 3600))
        later = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + 7200))
        job = call("POST", "/users/@me/scheduled-messages", owner, {"channel_id": channel, "content": "later", "send_at": when}, expected=201)
        patched = call("PATCH", f"/users/@me/scheduled-messages/{job['id']}", owner, {"content": "sooner", "scheduled_timestamp": later})
        assert patched["content"] == "sooner" and patched["channel_id"] == channel
        checks += 1
        sent = call("POST", f"/users/@me/scheduled-messages/{job['id']}/send", owner, expected=200)
        assert sent["content"] == "sooner" and sent["channel_id"] == channel
        checks += 1
        assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.scheduled_messages WHERE id={job['id']}") == "0"
        checks += 1

        ws.send(json.dumps({"op": 1, "d": None}))
    # The archiver test needs its own connection: the long HTTP stretch above can outlive
    # the gateway keepalive of the original socket.
    with connect(wsurl, compression=None) as archiver_ws:
        identify(archiver_ws, owner)
        # Inactive public thread archives; a fresh last_message_id does not; PINNED (flags bit 1) does not.
        stale = call("POST", f"/channels/{channel}/threads", owner, {"name": "stale", "type": 11, "auto_archive_duration": 60})["id"]
        fresh = call("POST", f"/channels/{channel}/threads", owner, {"name": "fresh", "type": 11, "auto_archive_duration": 60})["id"]
        pinned = call("POST", f"/channels/{channel}/threads", owner, {"name": "pinned", "type": 11, "auto_archive_duration": 60})["id"]
        old = "2000-01-01T00:00:00.000Z"
        old_snowflake = 1 << 22  # timestamp 0, far older than any auto_archive_duration
        def backdate(tid, extra=""):
            sql(datasource, f"""UPDATE dbo.channels SET last_message_id={old_snowflake},
                thread_metadata=JSON_MODIFY(JSON_MODIFY(thread_metadata,'$.archive_timestamp','{old}'),
                '$.create_timestamp','{old}') {extra} WHERE id={tid}""")
        backdate(stale)
        backdate(fresh)
        recent = call("POST", f"/channels/{fresh}/messages", owner, {"content": "still talking"})["id"]
        sql(datasource, f"UPDATE dbo.channels SET last_message_id={recent} WHERE id={fresh}")
        backdate(pinned, extra=", flags=(flags | 2)")
        deadline = time.monotonic() + 100
        archived_ids = set()
        event = None
        while time.monotonic() < deadline and (stale not in archived_ids or event is None or event.get("id") != stale):
            archiver_ws.send(json.dumps({"op": 1, "d": None}))
            status, listing = http(origin, "GET", f"/channels/{channel}/threads/archived/public", owner)
            assert status == 200, (status, listing)
            archived_ids = {t["id"] for t in listing["threads"]}
            try:
                seen = wait_for(archiver_ws, "THREAD_UPDATE", timeout=2)
                if seen.get("id") == stale and (seen.get("thread_metadata") or {}).get("archived") is True:
                    event = seen
            except Exception:
                pass
            if stale in archived_ids and event is not None:
                break
            time.sleep(1)
        listing = call("GET", f"/channels/{channel}/threads/archived/public", owner)
        archived_ids = {t["id"] for t in listing["threads"]}
        assert stale in archived_ids, archived_ids
        assert fresh not in archived_ids and pinned not in archived_ids
        checks += 1
        meta = json.loads(sql_scalar(datasource,
            f"SET NOCOUNT ON; SELECT thread_metadata FROM dbo.channels WHERE id={stale}"))
        assert meta["archived"] is True and meta["auto_archive_duration"] == 60
        checks += 1
        if event is None or event.get("id") != stale:
            event = wait_for(archiver_ws, "THREAD_UPDATE", timeout=5)
        assert event["id"] == stale and event["thread_metadata"]["archived"] is True
        checks += 1

    # --- Search filters (discord-oss src/api/util/utility/MessageSearch.ts) ---
    from urllib.parse import quote
    def search_ids(path):
        result = call("GET", path, owner)
        return [entry[0]["id"] for entry in result["messages"]]

    alpha = call("POST", f"/channels/{channel}/messages", owner, {"content": "alpha beta gamma"})["id"]
    alpha_only = call("POST", f"/channels/{channel}/messages", owner, {"content": "alpha"})["id"]
    beta_only = call("POST", f"/channels/{channel}/messages", owner, {"content": "beta"})["id"]
    link = call("POST", f"/channels/{channel}/messages", owner, {"content": "see https://example.org/x"})["id"]
    embedded = call("POST", f"/channels/{channel}/messages", owner, {"content": "embedded", "embeds": [{"title": "t"}]})["id"]
    polled = call("POST", f"/channels/{channel}/messages", owner, {"content": "poll-mark"})["id"]
    sql(datasource, f"UPDATE dbo.messages SET poll=N'{{}}' WHERE id={polled}")
    everyone = call("POST", f"/channels/{channel}/messages", owner, {"content": "@everyone ping"})["id"]

    # Every content word must match (split on whitespace, one LIKE per word).
    assert search_ids(f"/channels/{channel}/messages/search?content={quote('alpha beta')}") == [alpha]
    checks += 1
    # has: positives are one OR group, a "-" prefix is a NOT group.
    assert link in search_ids(f"/channels/{channel}/messages/search?has=link")
    assert link not in search_ids(f"/channels/{channel}/messages/search?has=-link")
    assert embedded in search_ids(f"/channels/{channel}/messages/search?has=embed")
    assert polled in search_ids(f"/channels/{channel}/messages/search?has=poll")
    checks += 1
    # author_type (bot/user/webhook), including negation.
    assert alpha in search_ids(f"/channels/{channel}/messages/search?author_type=user")
    assert search_ids(f"/channels/{channel}/messages/search?author_type=-user") == []
    checks += 1
    # mention_everyone true/false.
    assert everyone in search_ids(f"/channels/{channel}/messages/search?mention_everyone=true")
    assert everyone not in search_ids(f"/channels/{channel}/messages/search?mention_everyone=false")
    checks += 1
    # pinned.
    pinned_ids = search_ids(f"/channels/{channel}/messages/search?pinned=true")
    assert first in pinned_ids and second in pinned_ids and alpha not in pinned_ids
    checks += 1
    # nsfw gate: guild search defaults to excluding nsfw channels, include_nsfw restores them,
    # and the channel route defaults to including.
    sql(datasource, f"UPDATE dbo.channels SET nsfw=1 WHERE id={channel}")
    assert search_ids(f"/guilds/{guild}/messages/search?content=alpha") == []
    assert alpha in search_ids(f"/guilds/{guild}/messages/search?content=alpha&include_nsfw=true")
    assert alpha in search_ids(f"/channels/{channel}/messages/search?content=alpha")
    sql(datasource, f"UPDATE dbo.channels SET nsfw=0 WHERE id={channel}")
    checks += 1
    # Only types 0/19/20/23 are searchable and ephemeral rows are never returned.
    sql(datasource, f"""INSERT dbo.messages(id,channel_id,guild_id,author_id,content,[timestamp],flags,reactions,embeds,tts,mention_everyone,type)
      VALUES (990000000000000020,{channel},{guild},{oid},'search-type7',SYSUTCDATETIME(),0,N'[]',N'[]',0,0,7),
             (990000000000000021,{channel},{guild},{oid},'search-ephemeral',SYSUTCDATETIME(),64,N'[]',N'[]',0,0,0);""")
    assert search_ids(f"/channels/{channel}/messages/search?content=search-type7") == []
    assert search_ids(f"/channels/{channel}/messages/search?content=search-ephemeral") == []
    checks += 1
    # Default order is m.id descending.
    ordered = search_ids(f"/channels/{channel}/messages/search?content=alpha")
    assert ordered == sorted(ordered, key=int, reverse=True)
    checks += 1
    # The tabs route applies the same filters.
    tabs = call("POST", f"/channels/{channel}/messages/search/tabs", owner,
                {"tabs": {"links": {"has": ["link"]}, "alpha": {"content": "alpha beta"}, "nousers": {"author_type": ["-user"]}}})
    assert link in [entry[0]["id"] for entry in tabs["tabs"]["links"]["messages"]]
    assert [entry[0]["id"] for entry in tabs["tabs"]["alpha"]["messages"]] == [alpha]
    assert tabs["tabs"]["nousers"]["messages"] == []
    checks += 1
    # The author may save their own message without READ_MESSAGE_HISTORY
    # (SavedMessages.canReadMessage).
    # The reduced rights above dropped CREATE_INVITES; restore it for the invite only.
    sql(datasource, f"UPDATE dbo.users SET rights=rights|32768 WHERE id={oid}")
    invite = call("POST", f"/channels/{channel}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)["code"]
    call("POST", f"/invites/{invite}", peer)
    sql(datasource, f"UPDATE dbo.users SET rights=rights&~32768 WHERE id={oid}")
    # From here the peer is a guild member, so the CHAT-S01 role assignment and the
    # CHAT-S03 bit-42 gate below exercise their real preconditions.
    # mentions filter (CHAT-S01, MessageSearch.ts:124-131): explicit user mentions and
    # @everyone only; a role mention is NOT expanded to members holding the role. The
    # stored role-mention row assertion keeps the negative check non-vacuous, and the
    # tabs route applies the same predicate.
    ping_role = call("POST", f"/guilds/{guild}/roles", owner, {"name": "MentionRole", "mentionable": True})["id"]
    call("PUT", f"/guilds/{guild}/members/{pid}/roles/{ping_role}", owner, expected=204)
    roleping = call("POST", f"/channels/{channel}/messages", owner, {"content": f"roleping <@&{ping_role}>"})["id"]
    userping = call("POST", f"/channels/{channel}/messages", owner, {"content": f"userping <@{pid}>"})["id"]
    assert sql_scalar(datasource, f"SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.message_role_mentions WHERE message_id={roleping} AND role_id={ping_role}") == "1"
    mentioned = search_ids(f"/channels/{channel}/messages/search?mentions={pid}")
    assert userping in mentioned and everyone in mentioned and roleping not in mentioned, mentioned
    tab_mentioned = call("POST", f"/channels/{channel}/messages/search/tabs", owner,
                         {"tabs": {"m": {"mentions": [pid]}}})["tabs"]["m"]["messages"]
    tab_ids = [entry[0]["id"] for entry in tab_mentioned]
    assert userping in tab_ids and roleping not in tab_ids, tab_ids
    checks += 2
    # PUT backfill (CHAT-S03): intentional native extra with no discord-oss e9d908f3 handler.
    # The documented OpenAPI and both route inventories list the PUT pair and ContractRoutes
    # validates it, so it stays, gated on the SEND_BACKDATED_EVENTS right (bit 42). Default
    # registration rights carry the operator bit 0, which bypasses every Right check, so the
    # peer's bits 0+42 are cleared (and restored) to isolate the gate; the owner has neither
    # bit here, so granting 42 alone must suffice. Reusing the id is rejected.
    backfill_id = "980000000000000001"
    peer_rights = sql_scalar(datasource, f"SET NOCOUNT ON; SELECT rights FROM dbo.users WHERE id={pid}")
    sql(datasource, f"UPDATE dbo.users SET rights=rights&~CAST(4398046511105 AS bigint) WHERE id={pid}")
    try:
        denied_put = call("PUT", f"/channels/{channel}/messages/{backfill_id}", peer, {"content": "backfilled native extra"}, expected=403)
        assert denied_put["code"] == 50013, denied_put
    finally:
        sql(datasource, f"UPDATE dbo.users SET rights={peer_rights} WHERE id={pid}")
    sql(datasource, f"UPDATE dbo.users SET rights=rights|CAST(4398046511104 AS bigint) WHERE id={oid}")
    try:
        created_put = call("PUT", f"/channels/{channel}/messages/{backfill_id}", owner, {"content": "backfilled native extra"})
        assert created_put["id"] == backfill_id and created_put["content"] == "backfilled native extra", created_put
        fetched_put = call("GET", f"/channels/{channel}/messages/{backfill_id}", owner)
        assert fetched_put["id"] == backfill_id and fetched_put["timestamp"].startswith("2022-05-28"), fetched_put
        replaced_put = call("PUT", f"/channels/{channel}/messages/{backfill_id}", owner, {"content": "again"}, expected=400)
        assert replaced_put["code"] == 50035 and "backfill" in replaced_put["message"], replaced_put
    finally:
        sql(datasource, f"UPDATE dbo.users SET rights=rights&~CAST(4398046511104 AS bigint) WHERE id={oid}")
    checks += 1
    nohist = call("POST", f"/guilds/{guild}/channels", owner, {"name": "no-history", "type": 0,
        "permission_overwrites": [{"id": guild, "type": 0, "allow": str((1 << 10) | (1 << 11)), "deny": str(1 << 16)}]}, expected=201)["id"]
    peer_msg = call("POST", f"/channels/{nohist}/messages", peer, {"content": "own but unreadable"})["id"]
    call("PUT", f"/users/@me/saved-messages/{nohist}/{peer_msg}", peer, expected=200)
    checks += 1

    # Group-DM name/icon changes post CHANNEL_NAME_CHANGE (4) / CHANNEL_ICON_CHANGE (5) system
    # messages (discord-oss #channel_id/index.ts:423-430, Channel.sendSystemMessage).
    # Registration is rate limited per address (only two accounts exist), so the existing
    # two-person DM is promoted to a group DM instead of registering a third user.
    group = dm
    sql(datasource, f"UPDATE dbo.channels SET type=3, owner_id={oid} WHERE id={group};")
    call("PATCH", f"/channels/{group}", owner, {"name": "Group Renamed"})
    group_messages = call("GET", f"/channels/{group}/messages", owner)
    assert any(m["type"] == 4 and m["content"] == "Group Renamed" for m in group_messages), [m["type"] for m in group_messages]
    # Clearing the custom name keeps the message empty so clients render "removed the custom group name".
    call("PATCH", f"/channels/{group}", owner, {"name": None})
    group_messages = call("GET", f"/channels/{group}/messages", owner)
    assert any(m["type"] == 4 and m["content"] == "" for m in group_messages), [(m["type"], m["content"]) for m in group_messages]
    png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="
    call("PATCH", f"/channels/{group}", owner, {"icon": "data:image/png;base64," + png})
    group_messages = call("GET", f"/channels/{group}/messages", owner)
    assert any(m["type"] == 5 for m in group_messages), [m["type"] for m in group_messages]

    print(f"PASS: {checks} chat-depth checks")
    return checks


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    with disposable_host(parser.parse_args().dll.absolute()) as args:
        contract(*args)
