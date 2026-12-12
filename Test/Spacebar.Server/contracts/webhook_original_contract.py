"""Webhook @original message contract.

The official discord/discord-api-spec models the interaction response routes under the
generic webhook token family:

    GET    /webhooks/{webhook_id}/{webhook_token}/messages/@original
    PATCH  /webhooks/{webhook_id}/{webhook_token}/messages/@original
    DELETE /webhooks/{webhook_id}/{webhook_token}/messages/@original

The interaction-token path is already covered by interactions_contract.py. This contract
exercises the real-webhook path: execute a webhook, address the message through @original,
edit it, delete it, and check the error for a token that does not belong to the webhook.

A webhook token is stable across executions, so @original resolves to the latest message
the webhook produced in the target channel.

It also pins the spec-edge behaviour of the same route:
  - multipart execute (files[n] + payload_json) and a multipart PATCH that replaces the file;
  - ?thread_id targeting on execute and on the @original read/edit;
  - with_components=true (non-interactive components accepted, interactive refused) and
    the default drop for a non-application webhook;
  - poll edits through PATCH.

    python Test/Spacebar.Server/contracts/webhook_original_contract.py --dll <Spacebar.Server.dll>

Uses a disposable SpacebarCheck<random> LocalDB and never touches a real Spacebar database.
"""
import argparse
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from gateway_behavior_contract import call, disposable_host, http, register


def multipart_request(origin, method, path, payload, files):
    """payload_json + files[n] multipart request; returns (status, parsed, raw, headers)."""
    boundary = "----webhookorig" + uuid4().hex
    body = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"payload_json\"\r\n"
            f"Content-Type: application/json\r\n\r\n").encode() + json.dumps(payload).encode()
    for field, filename, content, content_type in files:
        body += (f"\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"{field}\"; filename=\"{filename}\"\r\n"
                 f"Content-Type: {content_type}\r\n\r\n").encode() + content
    body += f"\r\n--{boundary}--\r\n".encode()
    request = Request(origin + "/api/v9" + path, data=body, method=method,
                      headers={"Content-Type": f"multipart/form-data; boundary={boundary}"})
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        headers = {k.lower(): v for k, v in response.headers.items()}
        return response.status, (json.loads(raw) if raw else None), raw, headers


def raw_get(url):
    try:
        with urlopen(Request(url), timeout=30) as response:
            return response.status, response.read(), {k.lower(): v for k, v in response.headers.items()}
    except HTTPError as error:
        with error:
            return error.code, error.read(), {k.lower(): v for k, v in error.headers.items()}


def main(dll):
    with disposable_host(dll) as (origin, datasource):
        checks = 0

        def check(condition, detail):
            nonlocal checks
            assert condition, detail
            checks += 1

        owner_token, _ = register(origin, "OrigOwner")
        gid = call(origin, "POST", "/guilds", owner_token, {"name": "Orig-" + uuid4().hex[:6]}, expected=201)["id"]
        channel = call(origin, "POST", f"/guilds/{gid}/channels", owner_token, {"name": "chat", "type": 0}, expected=201)["id"]
        hook = call(origin, "POST", f"/channels/{channel}/webhooks", owner_token, {"name": "originalhook"})
        base = f"/webhooks/{hook['id']}/{hook['token']}"

        # --- create (execute with wait) then address it through @original ----------------
        poll = {"question": {"text": "Q"}, "answers": [{"poll_media": {"text": "A"}}, {"poll_media": {"text": "B"}}],
                "duration": 24, "allow_multiselect": False}
        status, created = http(origin, "POST", base + "?wait=true", body={"content": "first", "poll": poll})
        check(status == 200 and created["content"] == "first", (status, created))
        message_id = created["id"]
        status, fetched = http(origin, "GET", base + "/messages/@original")
        check(status == 200 and fetched["id"] == message_id, (status, fetched))
        check(fetched["channel_id"] == channel and fetched["webhook_id"] == hook["id"], fetched)
        check(fetched["author"]["id"] == hook["id"] and fetched["author"]["bot"] is True, fetched.get("author"))
        check(fetched["poll"]["question"]["text"] == "Q" and len(fetched["poll"]["answers"]) == 2, fetched.get("poll"))

        # --- PATCH edits the same message and returns the updated resource ---------------
        status, edited = http(origin, "PATCH", base + "/messages/@original",
                              body={"content": "edited", "embeds": [{"title": "t"}]})
        check(status == 200 and edited["id"] == message_id, (status, edited))
        check(edited["content"] == "edited" and edited["embeds"][0]["title"] == "t", edited)
        check(edited["edited_timestamp"] is not None, edited)
        status, persisted = http(origin, "GET", base + "/messages/@original")
        check(status == 200 and persisted["content"] == "edited", (status, persisted))
        check(persisted["poll"]["question"]["text"] == "Q", persisted.get("poll"))

        # --- DELETE removes it, and @original is then unknown ----------------------------
        status, body = http(origin, "DELETE", base + "/messages/@original")
        check(status == 204 and body is None, (status, body))
        status, gone = http(origin, "GET", base + "/messages/@original")
        check(status == 404 and gone["code"] == 10008, (status, gone))

        # --- a token that does not belong to the webhook is a 404 ------------------------
        status, wrong = http(origin, "GET", f"/webhooks/{hook['id']}/not-{hook['token']}/messages/@original")
        check(status == 404 and wrong["code"] == 10015, (status, wrong))
        status, wrong = http(origin, "PATCH", f"/webhooks/{hook['id']}/not-{hook['token']}/messages/@original", body={"content": "x"})
        check(status == 404 and wrong["code"] == 10015, (status, wrong))

        # --- multipart execute, then a multipart PATCH that replaces the file -----------
        file_base = base
        status, made, raw, response_headers = multipart_request(origin, "POST", file_base + "?wait=true",
            {"content": "with a file", "attachments": [{"id": 0, "filename": "one.txt"}]},
            [("files[0]", "one.txt", b"one-bytes", "text/plain")])
        check(status == 200 and len(made.get("attachments", [])) == 1 and made["attachments"][0]["filename"] == "one.txt", (status, made, raw[:300], response_headers))
        old_url = made["attachments"][0]["url"]
        status, payload, _ = raw_get(old_url)
        check(status == 200 and payload == b"one-bytes", (status, payload))

        status, replaced, _, _ = multipart_request(origin, "PATCH", file_base + "/messages/@original",
            {"content": "replaced file", "attachments": [{"id": 0, "filename": "two.txt"}]},
            [("files[0]", "two.txt", b"two-bytes", "text/plain")])
        check(status == 200 and replaced["content"] == "replaced file", (status, replaced))
        check([a["filename"] for a in replaced.get("attachments", [])] == ["two.txt"], replaced.get("attachments"))
        status, payload, _ = raw_get(replaced["attachments"][0]["url"])
        check(status == 200 and payload == b"two-bytes", (status, payload))
        status, _, _ = raw_get(old_url)
        check(status == 404, status)

        # attachments: [] clears the stored file on PATCH.
        status, cleared = http(origin, "PATCH", file_base + "/messages/@original", body={"attachments": []})
        check(status == 200 and cleared.get("attachments") == [], (status, cleared))

        # --- thread_id targeting --------------------------------------------------------
        source = call(origin, "POST", f"/channels/{channel}/messages", owner_token, {"content": "thread source"})
        thread = call(origin, "POST", f"/channels/{channel}/messages/{source['id']}/threads", owner_token, {"name": "webhook thread"})
        thread_id = thread["id"]
        status, in_thread = http(origin, "POST", base + f"?thread_id={thread_id}&wait=true", body={"content": "in thread"})
        check(status == 200 and in_thread["channel_id"] == thread_id, (status, in_thread))
        status, original = http(origin, "GET", base + f"/messages/@original?thread_id={thread_id}")
        check(status == 200 and original["id"] == in_thread["id"], (status, original))
        status, thread_edited = http(origin, "PATCH", base + f"/messages/@original?thread_id={thread_id}", body={"content": "thread edited"})
        check(status == 200 and thread_edited["id"] == in_thread["id"] and thread_edited["content"] == "thread edited", (status, thread_edited))
        other_channel = call(origin, "POST", f"/guilds/{gid}/channels", owner_token, {"name": "other", "type": 0}, expected=201)["id"]
        other_source = call(origin, "POST", f"/channels/{other_channel}/messages", owner_token, {"content": "other source"})
        other_thread = call(origin, "POST", f"/channels/{other_channel}/messages/{other_source['id']}/threads", owner_token, {"name": "foreign thread"})
        status, wrong_thread = http(origin, "POST", base + f"?thread_id={other_thread['id']}&wait=true", body={"content": "nope"})
        check(status == 404 and wrong_thread["code"] == 10003, (status, wrong_thread))

        # --- with_components -------------------------------------------------------------
        hook_comp = call(origin, "POST", f"/channels/{channel}/webhooks", owner_token, {"name": "comphook"})
        comp_base = f"/webhooks/{hook_comp['id']}/{hook_comp['token']}"
        # Multipart payload_json reaches the handler without the JSON request-schema layer.
        link_row = [{"type": 1, "components": [{"type": 2, "style": 5, "label": "link", "url": "https://example.com"}]}]
        status, dropped, _, _ = multipart_request(origin, "POST", comp_base + "?wait=true", {"content": "c1", "components": link_row}, [])
        check(status == 200 and dropped.get("components") == [], (status, dropped))
        status, kept, _, _ = multipart_request(origin, "POST", comp_base + "?with_components=true&wait=true", {"content": "c2", "components": link_row}, [])
        check(status == 200 and [c["type"] for c in kept.get("components", [])] == [1], (status, kept))
        status, refused, _, _ = multipart_request(origin, "POST", comp_base + "?with_components=true&wait=true",
            {"content": "c3", "components": [{"type": 2, "style": 1, "label": "x", "custom_id": "b"}]}, [])
        check(status == 400 and refused["code"] == 50035 and "COMPONENT_INTERACTIVE_NOT_ALLOWED" in refused["message"], (status, refused))
        patched_row = [{"type": 1, "components": [{"type": 2, "style": 5, "label": "patched", "url": "https://example.com"}]}]
        status, patched, _, _ = multipart_request(origin, "PATCH", comp_base + "/messages/@original?with_components=true", {"components": patched_row}, [])
        check(status == 200 and [c["components"][0]["label"] for c in patched.get("components", [])] == ["patched"], (status, patched))

        # --- poll edits on PATCH ---------------------------------------------------------
        hook_poll = call(origin, "POST", f"/channels/{channel}/webhooks", owner_token, {"name": "pollhook"})
        poll_base = f"/webhooks/{hook_poll['id']}/{hook_poll['token']}"
        first_poll = {"question": {"text": "first"}, "answers": [{"poll_media": {"text": "one"}}, {"poll_media": {"text": "two"}}],
                      "duration": 24, "allow_multiselect": False}
        status, poll_message = http(origin, "POST", poll_base + "?wait=true", body={"content": "poll", "poll": first_poll})
        check(status == 200 and poll_message["poll"]["question"]["text"] == "first", (status, poll_message))
        second_poll = {"question": {"text": "second"}, "answers": [{"poll_media": {"text": "three"}}, {"poll_media": {"text": "four"}}, {"poll_media": {"text": "five"}}],
                       "duration": 48, "allow_multiselect": True}
        status, poll_edited = http(origin, "PATCH", poll_base + "/messages/@original", body={"poll": second_poll})
        check(status == 200 and poll_edited["poll"]["question"]["text"] == "second", (status, poll_edited.get("poll")))
        check(len(poll_edited["poll"]["answers"]) == 3 and poll_edited["poll"]["allow_multiselect"] is True, poll_edited.get("poll"))
        status, poll_persisted = http(origin, "GET", poll_base + "/messages/@original")
        check(status == 200 and poll_persisted["poll"]["question"]["text"] == "second", (status, poll_persisted.get("poll")))

        print(f"PASS: {checks} webhook @original message checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    main(parser.parse_args().dll.resolve(strict=True))
