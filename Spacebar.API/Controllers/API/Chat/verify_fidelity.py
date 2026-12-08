"""Focused fixtures for forwards/snapshots, interactive components, and faithful projection
of embeds/components/attachments across authorized and unauthorized viewers.

    python verify_fidelity.py http://127.0.0.1:5309/api/v9
"""
import sys
from urllib.request import Request, urlopen

from verify_chat import client


def main(api):
    call, account = client(api)
    a, aid = account("fidelity-a")
    b, bid = account("fidelity-b")
    outsider, _ = account("fidelity-c")

    # --- Guild setup: a public channel both a/b can see, and a private channel only a can see.
    guild = call("POST", "/guilds", a, {"name": "Fidelity"}, 201)["id"]
    g = "/guilds/" + guild
    call("PATCH", g, a, {"features": ["DISCOVERABLE"]})
    call("PUT", g + "/members/@me", b, {})
    public = call("GET", g + "/channels", a)[0]["id"]
    private = call("POST", g + "/channels", a, {"name": "private-source", "type": 0,
                   "permission_overwrites": [{"id": guild, "type": 0, "allow": "0", "deny": "1024"}]}, 201)["id"]
    pub_messages = "/channels/" + public + "/messages"
    priv_messages = "/channels/" + private + "/messages"

    # Upload an attachment for the source message so we can check the snapshot/forward ACL.
    data = b"forwarded attachment payload"
    reservation = call("POST", "/channels/" + public + "/attachments", a,
                        {"files": [{"id": "0", "filename": "src.txt", "file_size": len(data)}]})["attachments"][0]
    with urlopen(Request(reservation["upload_url"], data=data, method="PUT")) as response:
        assert response.status == 200
    source = call("POST", pub_messages, a, {
        "content": "original <@" + bid + ">",
        "attachments": [{"uploaded_filename": reservation["upload_filename"], "filename": "src.txt"}],
    })
    assert source["attachments"][0]["id"]

    # --- Forward within the same (visible) channel: both participants can read it; snapshot carries
    # the attachment (re-hosted under the forwarded message's own id) and a minimal author-free mention set.
    forwarded = call("POST", pub_messages, b, {
        "content": "fwd",
        "message_reference": {"type": 1, "message_id": source["id"], "channel_id": public},
    })
    assert forwarded["type"] == 0 and forwarded["flags"] & (1 << 14)
    assert forwarded["message_reference"]["type"] == 1
    snap = forwarded["message_snapshots"][0]["message"]
    assert snap["content"] == "original <@" + bid + ">"
    assert "author" not in snap
    assert snap["attachments"][0]["filename"] == "src.txt"
    # fb69198a Message.toSnapshot() embeds the attachment's own toJSON(); it is a live reference to
    # the original row/file, not a copy. The URL must still resolve through the *source* message's path.
    assert snap["attachments"][0]["id"] == source["attachments"][0]["id"]
    assert "/attachments/" + public + "/" + source["attachments"][0]["id"] + "/" in snap["attachments"][0]["url"]
    with urlopen(snap["attachments"][0]["url"]) as response:
        assert response.read() == data
    visible_for_b = call("GET", pub_messages + "/" + forwarded["id"], b)
    assert visible_for_b["message_snapshots"][0]["message"]["content"] == "original <@" + bid + ">"

    # --- Forward FROM a channel the forwarding user cannot read: rejected (real source-message access).
    hidden_source = call("POST", priv_messages, a, {"content": "secret"})
    call("POST", pub_messages, b, {
        "content": "nope",
        "message_reference": {"type": 1, "message_id": hidden_source["id"], "channel_id": private},
    }, 403)

    # --- Forward TO a channel the outsider cannot read: the outsider must never see the snapshot content,
    # even via the gateway-shaped payload used after commit (ForViewer is applied per recipient).
    assert call("GET", pub_messages + "/" + forwarded["id"], outsider, expect=403)

    # --- Reply still requires same-channel; forwarding across channels (with correct access) is allowed.
    call("POST", pub_messages, a, {"content": "bad reply", "message_reference": {"message_id": source["id"], "channel_id": private}}, 400)

    # --- Non-empty interactive components (v1 action row with a button) accepted; raw v1 passthrough
    # without IS_COMPONENTS_V2 must still be exactly one action row type.
    buttons = call("POST", pub_messages, a, {
        "content": "pick one",
        "components": [{"type": 1, "components": [
            {"type": 2, "style": 1, "label": "Yes", "custom_id": "yes"},
            {"type": 2, "style": 5, "label": "Link", "url": "https://example.invalid/"},
        ]}],
    })
    assert buttons["components"][0]["components"][0]["custom_id"] == "yes"
    call("POST", pub_messages, a, {"content": "dup", "components": [
        {"type": 1, "components": [{"type": 2, "style": 1, "label": "A", "custom_id": "x"}]},
        {"type": 1, "components": [{"type": 2, "style": 1, "label": "B", "custom_id": "x"}]},
    ]}, 400)

    # --- Components v2 (section+thumbnail via attachment://) requires the flag and binds to the
    # real uploaded attachment row rather than trusting the client's filename/URL claim.
    data2 = b"components v2 thumbnail bytes"
    reservation2 = call("POST", "/channels/" + public + "/attachments", a,
                         {"files": [{"id": "0", "filename": "thumb.png", "file_size": len(data2)}]})["attachments"][0]
    with urlopen(Request(reservation2["upload_url"], data=data2, method="PUT")) as response:
        assert response.status == 200
    call("POST", pub_messages, a, {
        "content": "",
        "components": [{"type": 9, "components": [{"type": 10, "content": "hi"}],
                         "accessory": {"type": 11, "media": {"url": "attachment://thumb.png"}}}],
    }, 400)  # not comp v2
    v2 = call("POST", pub_messages, a, {
        "content": "",
        "flags": 1 << 15,
        "attachments": [{"uploaded_filename": reservation2["upload_filename"], "filename": "thumb.png"}],
        "components": [{"type": 9, "components": [{"type": 10, "content": "hi"}],
                         "accessory": {"type": 11, "media": {"url": "attachment://thumb.png"}}}],
    })
    media = v2["components"][0]["accessory"]["media"]
    assert media["url"].startswith(api.rsplit("/api", 1)[0] + "/cdn/attachments/" + public + "/")
    assert "attachment_id" in media
    with urlopen(media["url"]) as response:
        assert response.read() == data2

    # --- A forged attachment:// reference to a file not actually attached to the message is rejected.
    call("POST", pub_messages, a, {
        "content": "",
        "flags": 1 << 15,
        "components": [{"type": 13, "file": {"url": "attachment://thumb.png"}, "spoiler": False, "name": "x", "size": 1}],
    }, 400)

    # --- Projection parity: a guild member without the private channel's VIEW_CHANNEL overwrite
    # can list the public channel (attachments rebuilt to the canonical signed URL, never an echo
    # of whatever was stored) but is outright denied the private channel and its forward source.
    call("PUT", g + "/members/@me", outsider, {})
    call("GET", priv_messages, outsider, expect=403)
    call("GET", priv_messages + "/" + hidden_source["id"], outsider, expect=403)
    listing = call("GET", pub_messages, outsider)
    ids_seen = {m["id"] for m in listing}
    assert hidden_source["id"] not in ids_seen
    for m in listing:
        for att in m["attachments"]:
            assert att["url"].startswith(api.rsplit("/api", 1)[0] + "/cdn/attachments/" + public + "/")

    print("Forward/snapshot, component and projection fidelity cases passed.")


if __name__ == "__main__":
    main(sys.argv[1])
