"""Focused polling, crosspost and gateway integration cases against a disposable instance.

    python verify_polls.py http://127.0.0.1:5309/api/v9 [ws://127.0.0.1:5309/gateway]
    The last line identifies an active poll for the offline-expiry/restart fixture.
"""
import concurrent.futures
import json
import sys
from contextlib import ExitStack
from time import monotonic
from urllib.request import Request, urlopen

from verify_chat import client


def main(api, gateway=None):
    call, account = client(api)
    a, aid = account("publisher")
    b, bid = account("subscriber")
    spec = {"question": {"text": "Choose"}, "answers": [{"poll_media": {"text": t}} for t in ["First", "Second"]]}
    dm = call("POST", "/users/@me/channels", a, {"recipient_id": bid})["id"]
    messages = "/channels/" + dm + "/messages"

    def prepare_restart():
        pending = call("POST", messages, a, {"poll": dict(spec, allow_multiselect=True)})
        call("PUT", "/channels/" + dm + "/polls/" + pending["id"] + "/answers/@me", b, {"answer_ids": ["1", "2"]})
        print(pending["id"])

    if gateway == "--prepare-restart":
        prepare_restart()
        return
    outsider, _ = account("unrelated")

    def message_path(ch):
        return "/channels/" + ch + "/messages"

    source_guild = call("POST", "/guilds", a, {"name": "Publisher"}, 201)["id"]
    call("PATCH", "/guilds/" + source_guild, a, {"features": ["DISCOVERABLE"]})
    call("PUT", "/guilds/" + source_guild + "/members/@me", b, {})
    news = call("POST", "/guilds/" + source_guild + "/channels", a, {"type": 5, "name": "announce"}, 201)["id"]
    dest_guild = call("POST", "/guilds", b, {"name": "Subscriber"}, 201)["id"]
    dest = call("GET", "/guilds/" + dest_guild + "/channels", b)[0]["id"]
    call("POST", messages, a, {"poll": dict(spec, answers=[])}, 400)
    call("POST", messages, a, {"poll": dict(spec, duration=0)}, 400)
    poll = call("POST", messages, a, {"poll": spec})
    mid = poll["id"]
    root = "/channels/" + dm + "/polls/" + mid
    assert [x["answer_id"] for x in poll["poll"]["answers"]] == [1, 2] and poll["poll"]["expiry"].endswith("Z")
    assert call("PATCH", messages + "/" + mid, a, {"content": "edit"}, 400)["code"] == 520003
    answers = root + "/answers/@me"
    call("PUT", answers, b, {"answer_ids": ["1", "2"]}, 400)
    call("PUT", answers, b, {"answer_ids": ["3"]}, 400)
    call("PUT", answers, outsider, {"answer_ids": ["1"]}, 403)
    call("GET", "/channels/" + news + "/polls/" + mid + "/answers/1", a, expect=404)
    call("POST", root + "/expire", b, expect=403)

    def event(ws, predicate):
        end = monotonic() + 6
        while monotonic() < end:
            data = json.loads(ws.recv(timeout=end-monotonic()))
            if predicate(data):
                return data
        raise AssertionError("Missing gateway event")

    with ExitStack() as stack:
        if gateway:
            from websockets.sync.client import connect
            recipient = stack.enter_context(connect(gateway + "?v=9&encoding=json"))
            stranger = stack.enter_context(connect(gateway + "?v=9&encoding=json"))
            for ws, token in [(recipient, b), (stranger, outsider)]:
                assert json.loads(ws.recv(timeout=4))["op"] == 10
                ws.send(json.dumps({"op": 2, "d": {"token": token, "properties": {}}}))
                event(ws, lambda d: d.get("t") == "READY_SUPPLEMENTAL")
        with concurrent.futures.ThreadPoolExecutor(3) as pool:
            list(pool.map(lambda token: call("PUT", answers, token, {"answer_ids": ["1"]}), [a, b, b]))
        if gateway:
            assert event(recipient, lambda d: d.get("t") == "MESSAGE_POLL_VOTE_ADD")["d"]["message_id"] == mid
        assert [u["id"] for u in call("GET", root + "/answers/1?limit=1&after=" + aid, a)["users"]] == [bid]
        call("PUT", answers, b, {"answer_ids": ["2"]})
        call("PUT", answers, b, {"answer_ids": []})
        assert call("GET", root + "/answers/2", b) == {"users": []}
        for user, me in [(a, True), (b, False)]:
            counts = call("GET", messages + "/" + mid, user)["poll"]["results"]["answer_counts"]
            pick = next(c for c in counts if int(c["id"]) == 1)
            assert pick["count"] == 1 and pick["me_voted"] is me and "voters" not in pick
        assert call("POST", root + "/expire", a)["poll"]["results"]["is_finalized"]
        assert call("POST", root + "/expire", a, expect=400)["code"] == 520001
        assert call("PUT", answers, a, {"answer_ids": []}, 400)["code"] == 520001
        result = [m for m in call("GET", messages, a) if m["type"] == 46]
        assert len(result) == 1 and result[0]["message_reference"]["message_id"] == mid
        fields = {f["name"]: f["value"] for f in result[0]["embeds"][0]["fields"]}
        assert fields["total_votes"] == "1" and fields["victor_answer_text"] == "First"

        follow = "/channels/" + news + "/followers"
        call("POST", follow, a, {"webhook_channel_id": dest}, 403)
        hook = call("POST", follow, b, {"webhook_channel_id": dest})
        assert hook["webhook_id"] == call("POST", follow, b, {"webhook_channel_id": dest})["webhook_id"]
        src = message_path(news)
        attachment = b"independent attachment"
        reservation = call("POST", "/channels/" + news + "/attachments", a, {"files": [{"id": "0", "filename": "bulletin.txt", "file_size": len(attachment)}]})["attachments"][0]
        with urlopen(Request(reservation["upload_url"], data=attachment, method="PUT")) as response:
            assert response.status == 200
        source = call("POST", src, a, {"content": "bulletin", "attachments": [{"uploaded_filename": reservation["upload_filename"], "filename": "bulletin.txt"}]})
        s = src + "/" + source["id"]
        call("POST", s + "/crosspost", b, expect=403)
        call("POST", messages + "/" + mid + "/crosspost", a, expect=400)
        assert call("POST", s + "/crosspost", a)["flags"] & 1
        assert call("POST", s + "/crosspost", a, expect=400)["code"] == 40033
        copies = [m for m in call("GET", message_path(dest), b) if m["flags"] & 2]
        assert len(copies) == 1 and copies[0]["content"] == "bulletin" and copies[0]["message_reference"]["message_id"] == source["id"]
        assert copies[0]["attachments"][0]["id"] != source["attachments"][0]["id"]
        if gateway:
            incoming = event(recipient, lambda d: d.get("t") == "MESSAGE_CREATE" and d["d"]["channel_id"] == dest and d["d"]["flags"] & 2)
            assert incoming["d"]["id"] == copies[0]["id"]
            stranger.send(json.dumps({"op": 1, "d": None}))
            def unrelated(d):
                assert d.get("t") not in ["MESSAGE_POLL_VOTE_ADD", "MESSAGE_POLL_VOTE_REMOVE", "MESSAGE_CREATE", "MESSAGE_UPDATE"]
                return d["op"] == 11
            event(stranger, unrelated)
        copied = message_path(dest) + "/" + copies[0]["id"]
        call("PATCH", s, a, {"content": "new edition"})
        assert call("GET", copied, b)["content"] == "new edition"
        call("DELETE", s, a, expect=204)
        saved = call("GET", copied, b)
        assert saved["flags"] & 8
        with urlopen(saved["attachments"][0]["url"]) as response:
            assert response.read() == attachment
    print("Poll/crosspost fixtures passed. Pending poll for restart test:")
    prepare_restart()


if __name__ == "__main__":
    main(*sys.argv[1:])
