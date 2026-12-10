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

    python Test/Spacebar.Server/contracts/webhook_original_contract.py --dll <Spacebar.Server.dll>

Uses a disposable ZircordCheck<random> LocalDB and never touches a real Spacebar database.
"""
import argparse
from pathlib import Path
from uuid import uuid4

from gateway_behavior_contract import call, disposable_host, http, register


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

        print(f"PASS: {checks} webhook @original message checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    main(parser.parse_args().dll.resolve(strict=True))
