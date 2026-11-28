"""HTTP integration cases for a disposable, running native Spacebar instance (three new accounts).

    python verify_chat.py http://127.0.0.1:5309/api/v9 [ws://127.0.0.1:5309/gateway]

The optional WebSocket cases use the Python websockets package; HTTP-only uses the standard library.
"""
import concurrent.futures
import json
import sys
import uuid
from urllib.error import HTTPError
from urllib.request import Request, urlopen


def client(api):
    nonce = uuid.uuid4().hex[:12]

    def call(method, path, token=None, body=None, expect=200):
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = token
        req = Request(api.rstrip("/") + path, data=json.dumps(body).encode() if body is not None else None,
                      headers=headers, method=method)
        try:
            with urlopen(req, timeout=30) as response:
                status, raw = response.status, response.read()
        except HTTPError as e:
            status, raw = e.code, e.read()
        assert status == expect, (method, path, status, raw.decode()[:500])
        return json.loads(raw) if raw else None

    def account(letter):
        name = "chat" + letter + nonce
        token = call("POST", "/auth/register", body={"username": name, "email": name + "@example.com",
                     "password": "Verify-" + uuid.uuid4().hex, "consent": True, "date_of_birth": "1990-01-01"})["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    return call, account


def main(api, gateway=None):
    call, account = client(api)
    nonce = uuid.uuid4().hex[:12]
    a, aid = account("a")
    b, bid = account("b")
    outsider, other = account("c")
    dms = "/users/@me/channels"
    unauth = call("GET", dms, expect=400)
    assert unauth["code"] == 40001  # fb69198a: common route middleware, not an individual auth handler
    private = call("POST", dms, a, {"recipients": [aid]})["id"]
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        ids = list(pool.map(lambda _: call("POST", dms, a, {"recipients": [bid, bid, aid]})["id"], range(4)))
    assert len(set(ids)) == 1
    channel = ids[0]
    assert channel not in [x["id"] for x in call("GET", dms, b)]
    root = "/channels/" + channel
    msgs = root + "/messages"
    call("GET", msgs, outsider, expect=403)
    call("POST", msgs, a, {"content": ""}, 400)
    call("POST", msgs, outsider, {"content": "not a recipient"}, 403)
    # Unknown sticker is discovered after the message insert: entire transaction must roll back.
    call("POST", msgs, a, {"content": "never persisted", "sticker_ids": ["999"]}, 400)
    assert call("GET", msgs, a) == []
    assert channel not in [x["id"] for x in call("GET", dms, b)]
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        retries = list(pool.map(lambda _: call("POST", msgs, a, {"content": " hello " + nonce, "nonce": nonce}), range(4)))
    first = retries[0]["id"]
    assert all(m["id"] == first for m in retries)
    assert retries[0]["content"] == "hello " + nonce and isinstance(first, str)
    assert retries[0]["timestamp"].endswith("Z")
    assert channel in [x["id"] for x in call("GET", dms, b)]
    assert call("POST", dms, b, {"recipient_id": aid})["id"] == channel
    assert channel not in [x["id"] for x in call("GET", dms, outsider)]
    assert call("POST", "/channels/preload-messages", outsider, {"channel_ids": [channel]}) == []
    pre = call("POST", "/channels/preload-messages", b, {"channels": [channel, private]})
    assert [m["id"] for m in pre] == [first] and "reactions" not in pre[0]
    assert call("GET", "/users/" + aid + "/messages", b)[0]["id"] == first
    assert call("GET", "/users/" + aid + "/messages", outsider) == []
    m1 = msgs + "/" + first
    call("PATCH", m1, b, {"content": "forged"}, 403)
    call("DELETE", m1, b, expect=403)
    call("POST", msgs + "/bulk-delete", a, {"messages": [first]}, 400)
    call("GET", "/channels/" + private + "/messages/" + first, a, expect=404)
    call("DELETE", "/channels/" + private + "/pins/" + first, a, expect=404)
    call("PATCH", m1, a, {"content": "edited " + nonce})
    assert call("GET", m1, b)["edited_timestamp"]
    second = call("POST", msgs, b, {"content": "reply", "message_reference": {"message_id": first}})
    assert second["type"] == 19 and second["referenced_message"]["id"] == first
    assert aid in [u["id"] for u in second["mentions"]]
    assert [m["id"] for m in call("GET", msgs + "?before=" + second["id"], a)] == [first]
    assert [m["id"] for m in call("GET", msgs + "?after=0", a)] == [first, second["id"]]
    assert [m["id"] for m in call("GET", msgs + "?around=" + first + "&limit=1", b)] == [first]
    call("GET", msgs + "?limit=101", a, expect=422)
    call("GET", msgs + "?before=9223372036854775807", a, expect=422)
    call("GET", msgs + "/search?content=" + nonce, outsider, expect=403)
    results = call("GET", msgs + "/search?author_id=" + aid + "&content=" + nonce, b)
    assert results["total_results"] == 1 and results["messages"][0][0]["hit"] is True
    path = m1 + "/reactions/%F0%9F%91%8D"
    with concurrent.futures.ThreadPoolExecutor(4) as pool:
        list(pool.map(lambda t: call("PUT", path + "/@me", t, expect=204), [a, b, a, b]))
    rx = call("GET", m1, b)["reactions"][0]
    assert rx["count"] == 2 and rx["me"] and "user_ids" not in rx
    assert {u["id"] for u in call("GET", path, a)} == {aid, bid}
    call("DELETE", path + "/" + aid, b, expect=403)
    call("DELETE", path + "/@me", a, expect=204)
    assert not call("GET", m1, a)["reactions"][0]["me"]
    call("PUT", root + "/pins/" + first, a, expect=204)
    assert call("GET", root + "/pins", b)[0]["id"] == first
    assert call("GET", msgs + "/pins", b)["items"][0]["message"]["id"] == first
    assert call("GET", msgs, b)[0]["type"] == 6
    call("DELETE", msgs + "/pins/" + first, b, expect=204)
    assert call("GET", root + "/pins", a) == []
    assert call("POST", m1 + "/ack", b, {}) == {"token": None}
    call("POST", "/read-states/ack-bulk", b, {"read_states": [
        {"channel_id": channel, "message_id": second["id"], "read_state_type": 0}]}, 204)
    call("DELETE", msgs + "/ack", b, {"version": 2, "read_state_type": 0}, 204)
    call("POST", root + "/typing", a, expect=204)
    call("DELETE", m1, a, expect=204)
    call("GET", m1, b, expect=404)
    assert call("GET", msgs + "/" + second["id"], b)["referenced_message"] is None
    group = call("POST", dms, a, {"recipients": [bid, other], "name": "verification"})
    assert group["type"] == 3 and group["owner_id"] == aid and group["id"] in [x["id"] for x in call("GET", dms, outsider)]
    members = "/channels/" + group["id"] + "/recipients/"
    call("DELETE", members + other, b, expect=403)
    call("DELETE", members + other, a, expect=204)
    call("GET", "/channels/" + group["id"] + "/messages", outsider, expect=403)
    call("PUT", members + other, b, expect=204)
    data = b"message attachment bytes"
    upload = call("POST", root + "/attachments", a, {"files": [{"id": "0", "filename": "chat.txt", "file_size": len(data)}]})["attachments"][0]
    with urlopen(Request(upload["upload_url"], data=data, method="PUT")) as response:
        assert response.status == 200
    attachment = {"id": "0", "filename": "chat.txt", "uploaded_filename": upload["upload_filename"]}
    call("POST", msgs, b, {"attachments": [attachment]}, 400)
    call("POST", "/channels/" + private + "/messages", a, {"attachments": [attachment]}, 400)
    sent = call("POST", msgs, a, {"attachments": [attachment]})
    file = sent["attachments"][0]
    with urlopen(file["url"]) as response:
        assert response.read() == data
    file_msg = msgs + "/" + sent["id"]
    call("PATCH", file_msg, a, {"attachments": []}, 400)
    assert call("GET", file_msg, a)["attachments"][0]["id"] == file["id"]
    call("PATCH", file_msg, a, {"attachments": [], "content": "removed file"})
    try:
        urlopen(file["url"]).close()
        raise AssertionError("Removed attachment still served")
    except HTTPError as e:
        assert e.code == 404

    guild = call("POST", "/guilds", a, {"name": "chat verification " + nonce}, 201)["id"]
    g = "/guilds/" + guild
    call("PATCH", g, a, {"features": ["DISCOVERABLE"]})
    call("PUT", g + "/members/@me", b, {})
    public = call("GET", g + "/channels", a)[0]["id"]
    # View+send but no history → [] for history/search, and own messages only for single GET.
    hidden = call("POST", g + "/channels", a, {"name": "history-denied", "type": 0,
                  "permission_overwrites": [{"id": bid, "type": 1, "allow": "3072", "deny": "65536"}]}, 201)["id"]
    p = "/channels/" + public + "/messages"
    h = "/channels/" + hidden + "/messages"
    gm = call("POST", p, a, {"content": "visible " + nonce})
    call("POST", h, a, {"content": "restricted " + nonce})
    my_own = call("POST", h, b, {"content": "own " + nonce})
    assert call("GET", h, b) == [] and call("GET", h + "/" + my_own["id"], b)["content"] == "own " + nonce
    assert call("GET", g + "/messages/search?content=" + nonce, b)["total_results"] == 1
    assert call("GET", g + "/messages/search?content=" + nonce, a)["total_results"] == 3
    call("GET", g + "/messages/search?content=" + nonce, outsider, expect=403)
    call("POST", p + "/bulk-delete", b, {"messages": [gm["id"]]}, 403)
    call("POST", p + "/bulk-delete", a, {"messages": [gm["id"], my_own["id"]]}, 204)
    assert call("GET", p, a) == [] and len(call("GET", h, a)) == 2
    ping = call("POST", p, a, {"content": "<@" + bid + ">"})
    assert call("GET", "/users/@me/mentions?guild_id=" + guild, b)[0]["id"] == ping["id"]
    call("POST", "/channels/" + public + "/purge", a, {"after": ping["id"], "before": ping["id"]}, 204)
    if gateway:
        from websockets.sync.client import connect
        from time import monotonic

        def until(socket, predicate):
            deadline = monotonic() + 8
            while monotonic() < deadline:
                frame = json.loads(socket.recv(timeout=deadline - monotonic()))
                if predicate(frame):
                    return frame
            raise AssertionError("Gateway event deadline expired")

        with connect(gateway + "?v=9&encoding=json") as recipient, connect(gateway + "?v=9&encoding=json") as unrelated:
            for socket, token in [(recipient, b), (unrelated, outsider)]:
                assert json.loads(socket.recv(timeout=5))["op"] == 10
                socket.send(json.dumps({"op": 2, "d": {"token": token, "properties": {}, "intents": 0}}))
                until(socket, lambda f: f.get("t") == "READY_SUPPLEMENTAL")
            sent = call("POST", msgs, a, {"content": "scoped dispatch"})
            delivered = until(recipient, lambda f: f.get("t") == "MESSAGE_CREATE")
            assert delivered["d"]["id"] == sent["id"]
            call("POST", msgs + "/" + sent["id"] + "/ack", b, {})
            assert until(recipient, lambda f: f.get("t") == "MESSAGE_ACK")["d"]["message_id"] == sent["id"]
            unrelated.send(json.dumps({"op": 1, "d": None}))
            def heartbeat(frame):
                assert frame.get("t") not in ["MESSAGE_CREATE", "MESSAGE_ACK"]
                return frame.get("op") == 11
            until(unrelated, heartbeat)
            try:
                frame = json.loads(unrelated.recv(timeout=1))
                assert frame.get("t") not in ["MESSAGE_CREATE", "MESSAGE_ACK"]
            except TimeoutError:
                pass
        print("WebSocket recipient and private acknowledgement checks passed.")
    print("Chat HTTP integration cases passed (DM and guild permissions, read history, scoped search, bulk delete, rollback, concurrent writes, CDN attachment lifecycle).")


if __name__ == "__main__":
    main(*sys.argv[1:])
