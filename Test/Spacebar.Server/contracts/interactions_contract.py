"""Interaction callback contract: autocomplete (4/8), modal (9/5 submit), with_response,
and the /oauth2/userinfo default-avatar index.

Upstream discord-oss e9d908f3:
  - src/api/routes/interactions/index.ts (autocomplete + modal-submit input, payload shapes)
  - src/api/util/handlers/Interaction.ts:446-520 (callback allowed map, autocomplete
    result, modal create)
  - src/api/routes/oauth2/userinfo.ts (embed avatar index is (id >> 22) % 6)

Uses a disposable SpacebarCheck<random> LocalDB and a real gateway socket (reusing the
helpers from gateway_behavior_contract) to observe INTERACTION_CREATE tokens.

    python Test/Spacebar.Server/contracts/interactions_contract.py --dll <Spacebar.Server.dll>
"""
import argparse
import hashlib
import json
import struct
import subprocess
import threading
import time
import zlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from datetime import datetime, timezone
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from websockets.sync.client import connect

from gateway_behavior_contract import call, disposable_host, http, register


class BotSocket:
    """Minimal gateway client: identify, drain to READY, keep heartbeating.

    The shared Socket helper in gateway_behavior_contract waits for READY_SUPPLEMENTAL,
    which a bot session does not receive, so this contract uses its own tolerant client.
    """

    def __init__(self, origin, token):
        self.ws = connect(origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json", max_size=2 ** 22)
        hello = json.loads(self.ws.recv(timeout=20))
        assert hello["op"] == 10, hello
        self.interval = hello["d"]["heartbeat_interval"] / 1000
        self.ws.send(json.dumps({"op": 2, "d": {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}}}))
        self.stopping = False
        while True:
            frame = json.loads(self.ws.recv(timeout=30))
            if frame.get("t") == "READY":
                break
            if frame.get("op") == 9:
                raise AssertionError(frame)
        self.thread = threading.Thread(target=self._beat, daemon=True)
        self.thread.start()

    def _beat(self):
        while not self.stopping:
            time.sleep(self.interval)
            if self.stopping:
                return
            try:
                self.ws.send(json.dumps({"op": 1, "d": {}}))
            except Exception:
                return

    def recv(self, timeout=20):
        return json.loads(self.ws.recv(timeout=timeout))

    def close(self):
        self.stopping = True
        self.ws.close()


def next_of(sock, name, timeout=20):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        frame = sock.recv(timeout=max(0.5, deadline - time.monotonic()))
        if frame.get("t") == name:
            return frame["d"]
    raise AssertionError("no " + name)


def png(width, height, rgb):
    """A valid flat-colour RGB PNG (no third-party image dependency)."""
    raw = b"".join(b"\x00" + bytes(rgb) * width for _ in range(height))
    def chunk(kind, payload):
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload) & 0xffffffff)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def multipart(origin, path, payload, files, token=None, method="POST"):
    """payload_json plus files[n] as multipart/form-data (the callback/follow-up upload shape)."""
    boundary = "----spacebar" + uuid4().hex
    chunks = [f'--{boundary}\r\nContent-Disposition: form-data; name="payload_json"\r\nContent-Type: application/json\r\n\r\n{json.dumps(payload)}\r\n'.encode()]
    for index, (filename, content, content_type) in enumerate(files):
        chunks.append(f'--{boundary}\r\nContent-Disposition: form-data; name="files[{index}]"; filename="{filename}"\r\nContent-Type: {content_type}\r\n\r\n'.encode())
        chunks.append(content)
        chunks.append(b"\r\n")
    chunks.append(f"--{boundary}--\r\n".encode())
    headers = {"Content-Type": f"multipart/form-data; boundary={boundary}"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=b"".join(chunks), method=method, headers=headers)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, (json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None)


def main(dll):
    with disposable_host(dll) as (origin, datasource):
        checks = 0

        def check(condition, detail):
            nonlocal checks
            assert condition, detail
            checks += 1

        owner_token, owner_id = register(origin, "IntOwner")
        gid = call(origin, "POST", "/guilds", owner_token, {"name": "Int-" + uuid4().hex[:6]}, expected=201)["id"]
        call(origin, "PATCH", f"/guilds/{gid}", owner_token, {"features": ["DISCOVERABLE"]})
        channel = call(origin, "POST", f"/guilds/{gid}/channels", owner_token, {"name": "chat", "type": 0}, expected=201)["id"]
        app_id = call(origin, "POST", "/applications", owner_token, {"name": "IntApp" + uuid4().hex[:6]})["id"]
        bot_token = call(origin, "POST", f"/applications/{app_id}/bot", owner_token, {})["token"]
        granted = call(origin, "POST", f"/oauth2/authorize?client_id={app_id}&scope=bot", owner_token, {"authorize": True, "guild_id": gid})
        assert granted["location"] == "/oauth2/authorized", granted
        command = call(origin, "POST", f"/applications/{app_id}/commands", owner_token, {
            "name": "ping", "description": "Ping", "type": 1,
            "options": [{"name": "q", "description": "Query", "type": 3, "autocomplete": True},
                        {"name": "u", "description": "User", "type": 6}],
        })

        bot = BotSocket(origin, bot_token)
        owner = BotSocket(origin, owner_token)

        def invoke(body):
            call(origin, "POST", "/interactions", owner_token, {
                "application_id": app_id, "guild_id": gid, "channel_id": channel, **body}, expected=204)

        # --- normal command callback, with_response=true --------------------------------
        invoke({"type": 2, "data": {"id": command["id"], "name": "ping", "type": 1,
                                     "options": [{"name": "u", "type": 6, "value": owner_id}]}})
        first = next_of(bot, "INTERACTION_CREATE")
        # resolved entities are projected with the same access checks as upstream buildResolved
        check(first["data"]["resolved"]["users"][owner_id]["id"] == owner_id, first["data"].get("resolved"))
        check(owner_id in first["data"]["resolved"]["members"], first["data"].get("resolved"))
        response = call(origin, "POST", f"/interactions/{first['id']}/{first['token']}/callback?with_response=true", None,
                        {"type": 4, "data": {"content": "hello"}})
        check(response["interaction"]["response_message_id"] is not None and response["resource"]["type"] == 4, response)
        check(response["resource"]["message"]["content"] == "hello", response)
        plain = call(origin, "POST", f"/interactions/{first['id']}/{first['token']}/callback", None,
                     {"type": 4, "data": {"content": "again"}}, expected=404)
        check(plain["code"] == 10062, plain)

        # --- autocomplete input (4) and result (8) ---------------------------------------
        invoke({"type": 4, "data": {"id": command["id"], "name": "ping", "type": 1,
                                    "options": [{"name": "u", "type": 6, "value": owner_id},
                                                {"name": "q", "type": 3, "value": "he", "focused": True}]}})
        auto = next_of(bot, "INTERACTION_CREATE")
        check(auto["type"] == 4, auto)
        check(auto["data"]["resolved"]["users"][owner_id]["id"] == owner_id, auto["data"].get("resolved"))
        result = call(origin, "POST", f"/interactions/{auto['id']}/{auto['token']}/callback?with_response=true", None,
                      {"type": 8, "data": {"choices": [{"name": "hello", "value": "hello"}, {"name": "help", "value": "help"}]}})
        check(result["resource"]["type"] == 8, result)
        check([row["name"] for row in result["resource"]["choices"]] == ["hello", "help"], result)
        event = next_of(owner, "APPLICATION_COMMAND_AUTOCOMPLETE_RESPONSE")
        check([row["name"] for row in event["choices"]] == ["hello", "help"], event)

        # --- uploaded attachment (multipart) and poll -----------------------------------
        invoke({"type": 2, "data": {"id": command["id"], "name": "ping", "type": 1, "options": []}})
        up = next_of(bot, "INTERACTION_CREATE")
        status, uploaded = multipart(origin, f"/interactions/{up['id']}/{up['token']}/callback?with_response=true",
                                     {"type": 4, "data": {"content": "", "attachments": [{"id": "0", "filename": "note.txt", "description": "hi"}]}},
                                     [("note.txt", b"hello", "text/plain")])
        file = uploaded["resource"]["message"]["attachments"][0] if status == 200 else None
        check(file is not None and file["filename"] == "note.txt" and file["size"] == 5 and file["description"] == "hi", (status, uploaded))
        check(bool(file["content_type"]), file)

        invoke({"type": 2, "data": {"id": command["id"], "name": "ping", "type": 1, "options": []}})
        polled = next_of(bot, "INTERACTION_CREATE")
        poll_response = call(origin, "POST", f"/interactions/{polled['id']}/{polled['token']}/callback?with_response=true", None,
                             {"type": 4, "data": {"poll": {"question": {"text": "Favorite?"}, "answers": [{"poll_media": {"text": "A"}}, {"poll_media": {"text": "B"}}], "duration": 24, "allow_multiselect": False}}})
        poll = poll_response["resource"]["message"]["poll"]
        check(poll["question"]["text"] == "Favorite?" and len(poll["answers"]) == 2, poll)
        check(poll["results"]["is_finalized"] is False and poll["expiry"], poll)

        # --- follow-up attachments, @original edits and polls ---------------------------
        # A deferred (type 5) response is filled in by the first multipart follow-up, which edits
        # @original instead of creating another message.
        invoke({"type": 2, "data": {"id": command["id"], "name": "ping", "type": 1, "options": []}})
        deferred = next_of(bot, "INTERACTION_CREATE")
        call(origin, "POST", f"/interactions/{deferred['id']}/{deferred['token']}/callback?with_response=true", None, {"type": 5})
        hook = f"/webhooks/{app_id}/{deferred['token']}"
        image = png(64, 48, (10, 120, 200))
        status, filled = multipart(origin, hook,
                                   {"attachments": [{"id": "0", "filename": "shot.png", "description": "a png"}]},
                                   [("shot.png", image, "image/png")])
        check(status == 200, (status, filled))
        original, uploaded = filled["id"], filled["attachments"][0]
        check(uploaded["filename"] == "shot.png" and uploaded["size"] == len(image), uploaded)
        check(uploaded["content_type"] == "image/png" and uploaded["id"] and uploaded["url"].endswith("/shot.png"), uploaded)
        check(uploaded.get("description") == "a png", uploaded)
        status, fetched = http(origin, "GET", hook + "/messages/@original")
        check(status == 200 and fetched["id"] == original and fetched["attachments"][0]["id"] == uploaded["id"], (status, fetched))
        status, by_id = http(origin, "GET", hook + "/messages/" + original)
        check(status == 200 and by_id["attachments"][0]["id"] == uploaded["id"], (status, by_id))

        # A later follow-up is a new message: replace its attachment, then clear with [].
        status, second = multipart(origin, hook, {"content": "second", "attachments": [{"id": "0"}]},
                                   [("first.png", png(8, 8, (1, 2, 3)), "image/png")])
        check(status == 200 and len(second["attachments"]) == 1, (status, second))
        second_id = second["id"]
        status, replaced = multipart(origin, hook + f"/messages/{second_id}",
                                     {"attachments": [{"id": "0", "filename": "second.png"}]},
                                     [("replacement.png", png(9, 9, (4, 5, 6)), "image/png")], method="PATCH")
        check(status == 200 and len(replaced["attachments"]) == 1, (status, replaced))
        check(replaced["attachments"][0]["filename"] == "second.png" and replaced["attachments"][0]["id"] != second["attachments"][0]["id"], replaced)
        status, cleared = http(origin, "PATCH", hook + f"/messages/{second_id}", body={"attachments": []})
        check(status == 200 and cleared["attachments"] == [], (status, cleared))

        # A reference to a file that was neither uploaded nor already attached is a 50035 field error.
        status, bad = http(origin, "PATCH", hook + f"/messages/{second_id}", body={"attachments": [{"id": "999"}]})
        check(status == 400 and bad["code"] == 50035, (status, bad))

        # Poll follow-up: stored in dbo.messages.poll, projected, and votable.
        status, polled = http(origin, "POST", hook, body={"poll": {
            "question": {"text": "Pick one"}, "answers": [{"poll_media": {"text": "A"}}, {"poll_media": {"text": "B"}}],
            "duration": 48, "allow_multiselect": False}})
        check(status == 200, (status, polled))
        poll = polled["poll"]
        check([a["answer_id"] for a in poll["answers"]] == [1, 2], poll)
        check(poll["question"]["text"] == "Pick one" and poll["allow_multiselect"] is False, poll)
        expiry = datetime.fromisoformat(poll["expiry"].replace("Z", "+00:00"))
        check(abs((expiry - datetime.now(timezone.utc)).total_seconds() - 48 * 3600) < 120, poll["expiry"])
        call(origin, "PUT", f"/channels/{channel}/polls/{polled['id']}/answers/@me", owner_token, {"answer_ids": [1]})
        # answers/#answer_id.ts clamps ?limit (Math.min(Math.max(Number(x) || 25, 1), 100)) instead of a 422.
        voters = call(origin, "GET", f"/channels/{channel}/polls/{polled['id']}/answers/1", owner_token)
        check([u["id"] for u in voters["users"]] == [owner_id], voters)
        check(len(call(origin, "GET", f"/channels/{channel}/polls/{polled['id']}/answers/1?limit=0", owner_token)["users"]) == 1, "poll voters limit clamp")
        status, after_vote = http(origin, "GET", hook + f"/messages/{polled['id']}")
        counts = after_vote["poll"]["results"]["answer_counts"]
        check(status == 200 and any(int(c["id"]) == 1 and c["count"] == 1 for c in counts), (status, after_vote.get("poll")))

        # --- poll scheduling: the DB sweep finalises at expiry (observable parity with the heap) --
        def sql(statement):
            done = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-I", "-E", "-C", "-b", "-h", "-1", "-Q", "SET NOCOUNT ON; " + statement],
                                  capture_output=True, text=True)
            assert done.returncode == 0, done.stderr
            return done.stdout.strip()

        sql(f"UPDATE dbo.messages SET poll=JSON_MODIFY(poll,'$.expiry','2020-01-01T00:00:00.0000000Z') WHERE id={polled['id']}")
        finalised = None
        for _ in range(40):
            time.sleep(0.5)
            finalised = call(origin, "GET", f"/channels/{channel}/messages/{polled['id']}", owner_token)
            if finalised.get("poll", {}).get("results", {}).get("is_finalized"):
                break
        check(finalised["poll"]["results"]["is_finalized"] is True, finalised.get("poll"))
        check(int(sql(f"SELECT COUNT(*) FROM dbo.messages WHERE channel_id={channel} AND type=46 AND message_reference_id={polled['id']}")) >= 1, "poll result message")

        # --- modal create (9) and submit (5) --------------------------------------------
        def open_modal(label, inputs=None):
            invoke({"type": 2, "data": {"id": command["id"], "name": "ping", "type": 1, "options": []}})
            base = next_of(bot, "INTERACTION_CREATE")
            call(origin, "POST", f"/interactions/{base['id']}/{base['token']}/callback", None, {
                "type": 9, "data": {"custom_id": label, "title": "Test modal", "components": [
                    {"type": 1, "components": inputs or [
                        {"type": 4, "custom_id": "field", "label": "Field", "style": 1, "required": True, "min_length": 2, "max_length": 10}]}]}}, expected=204)
            shown = next_of(owner, "INTERACTION_MODAL_CREATE")
            check(shown["custom_id"] == label and isinstance(shown["components"][0]["components"][0].get("id"), int), shown)
            return base["id"]

        modal_id = open_modal("m1")
        invoke({"type": 5, "data": {"id": modal_id, "custom_id": "m1", "components": [
            {"type": 1, "components": [{"type": 4, "custom_id": "field", "value": "hi"}]}]}})
        submit = next_of(bot, "INTERACTION_CREATE")
        check(submit["type"] == 5 and submit["data"]["custom_id"] == "m1" and submit["data"]["components"][0]["value"] == "hi", submit)
        done = call(origin, "POST", f"/interactions/{submit['id']}/{submit['token']}/callback?with_response=true", None,
                    {"type": 4, "data": {"content": "done"}})
        check(done["resource"]["message"]["content"] == "done", done)

        # Entity select values in a modal submission resolve like command options (buildResolved).
        modal_id = open_modal("m3", [
            {"type": 4, "custom_id": "field", "label": "Field", "style": 1, "required": False},
            {"type": 5, "custom_id": "person", "label": "Person"}])
        invoke({"type": 5, "data": {"id": modal_id, "custom_id": "m3", "components": [
            {"type": 1, "components": [{"type": 4, "custom_id": "field", "value": ""},
                                      {"type": 5, "custom_id": "person", "values": [owner_id]}]}]}})
        submit = next_of(bot, "INTERACTION_CREATE")
        resolved = submit["data"].get("resolved") or {}
        check(resolved.get("users", {}).get(owner_id, {}).get("id") == owner_id, resolved)
        check(owner_id in resolved.get("members", {}), resolved)

        # A value shorter than min_length is a 50035 field error before an interaction is created.
        modal_id = open_modal("m2")
        status, body = http(origin, "POST", "/interactions", owner_token, {
            "application_id": app_id, "guild_id": gid, "channel_id": channel, "type": 5,
            "data": {"id": modal_id, "custom_id": "m2", "components": [
                {"type": 1, "components": [{"type": 4, "custom_id": "field", "value": "x"}]}]}})
        check(status == 400 and body["code"] == 50035, (status, body))

        # FieldCaps.ts interactionRequestErrors: request-wide length caps.
        status, body = http(origin, "POST", "/interactions", owner_token, {
            "application_id": app_id, "guild_id": gid, "channel_id": channel, "type": 2, "nonce": "x" * 26,
            "data": {"id": command["id"], "name": "ping", "type": 1, "options": []}})
        check(status == 400 and body["code"] == 50035, (status, body))

        # --- callback edit (type 7) keeps/removes attachments by reference ----------------
        invoke({"type": 2, "data": {"id": command["id"], "name": "ping", "type": 1, "options": []}})
        editable = next_of(bot, "INTERACTION_CREATE")
        status, made = multipart(origin, f"/interactions/{editable['id']}/{editable['token']}/callback?with_response=true",
                                 {"type": 4, "data": {"content": "edit me", "components": [{"type": 1, "components": [
                                     {"type": 2, "style": 1, "label": "Press", "custom_id": "press"}]}],
                                     "attachments": [{"id": "0", "filename": "one.png"}]}},
                                 [("one.png", png(6, 6, (7, 8, 9)), "image/png")])
        check(status == 200 and len(made["resource"]["message"]["attachments"]) == 1, (status, made))
        edited_id = made["resource"]["message"]["id"]; kept_id = made["resource"]["message"]["attachments"][0]["id"]

        def press():
            invoke({"type": 3, "message_id": edited_id, "data": {"custom_id": "press", "component_type": 2}})
            return next_of(bot, "INTERACTION_CREATE")

        component = press()
        kept = call(origin, "POST", f"/interactions/{component['id']}/{component['token']}/callback?with_response=true", None,
                    {"type": 7, "data": {"attachments": [{"id": kept_id, "filename": "one.png", "description": "kept"}]}})
        rows = kept["resource"]["message"]["attachments"]
        check(len(rows) == 1 and rows[0]["id"] == kept_id and rows[0]["description"] == "kept", kept)
        component = press()
        cleared = call(origin, "POST", f"/interactions/{component['id']}/{component['token']}/callback?with_response=true", None,
                       {"type": 7, "data": {"attachments": []}})
        check(cleared["resource"]["message"]["attachments"] == [], cleared)

        # --- remote webhook avatar import ------------------------------------------------
        avatar_png = png(7, 5, (20, 30, 40))
        class AvatarStub(BaseHTTPRequestHandler):
            def do_GET(self):
                body, kind = {"/good.png": (avatar_png, "image/png"), "/bad.txt": (b"not an image", "text/plain")}.get(self.path, (None, None))
                if body is None:
                    self.send_response(404); self.end_headers(); return
                self.send_response(200); self.send_header("Content-Type", kind)
                self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
            def log_message(self, *args): pass

        stub = ThreadingHTTPServer(("127.0.0.1", 0), AvatarStub)
        threading.Thread(target=stub.serve_forever, daemon=True).start()
        try:
            hook = call(origin, "POST", f"/channels/{channel}/webhooks", owner_token, {"name": "avatarhook"})
            status, with_avatar = http(origin, "POST", f"/webhooks/{hook['id']}/{hook['token']}?wait=true",
                                       body={"content": "avatar", "avatar_url": f"http://127.0.0.1:{stub.server_port}/good.png"})
            digest = hashlib.md5(avatar_png).hexdigest()
            check(status == 200 and with_avatar["author"]["avatar"] == digest, (status, with_avatar.get("author")))
            with urlopen(origin + f"/avatars/{hook['id']}/{digest}") as served:
                check(served.status == 200 and served.headers.get("Content-Type", "").startswith("image/png") and served.read() == avatar_png, served.status)
            status, ignored = http(origin, "POST", f"/webhooks/{hook['id']}/{hook['token']}?wait=true",
                                   body={"content": "plain", "avatar_url": f"http://127.0.0.1:{stub.server_port}/bad.txt"})
            check(status == 200 and ignored["author"]["avatar"] is None, (status, ignored.get("author")))
        finally:
            stub.shutdown(); stub.server_close()

        # --- avatar index ----------------------------------------------------------------
        info = call(origin, "GET", "/oauth2/userinfo", owner_token)
        expected = (int(owner_id) >> 22) % 6
        check(info["picture"].endswith(f"/embed/avatars/{expected}.png"), (info["picture"], expected))

        bot.close()
        owner.close()
        print(f"PASS: {checks} interaction autocomplete/modal/with_response/avatar checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    main(parser.parse_args().dll.resolve(strict=True))