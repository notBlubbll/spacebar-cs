"""A private two-user workflow shared by the upstream and native disposable test hosts."""

from uuid import uuid4


def capture_chat(http, origin):
    observations = {}

    def call(label, method, path, token=None, body=None):
        status, response = http(origin, "/api/v9" + path, method, body, {"Authorization": token} if token else {})
        observations[label] = {"status": status}
        if not 200 <= status < 300:
            # Never serialize account records, credentials or raw request bodies into fixtures.
            code = response.get("code") if isinstance(response, dict) else None
            raise RuntimeError(f"{label}: HTTP {status}, API code {code}")
        return response

    def register(label):
        name = "Flow" + label + uuid4().hex[:7]
        result = call(label + ".register", "POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "SeCuRe99!" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True,
        })
        token = result["token"]
        if not isinstance(token, str) or not token:
            raise ValueError("Registration returned no usable session")
        who = call(label + ".whoami", "GET", "/auth/whoami", token)
        observations[label + ".whoami"].update(id_is_string=isinstance(who["id"], str), has_device=bool(who.get("device_id")))
        return token, who["id"]

    alice, a = register("alice")
    bob, b = register("bob")
    dm = call("create_dm", "POST", "/users/@me/channels", alice, {"recipients": [b]})
    channel = dm["id"]
    observations["create_dm"].update(type=dm["type"], has_peer=any(p.get("id") == b for p in dm.get("recipients", [])))
    history = "/channels/" + channel + "/messages"
    sent = call("send", "POST", history, alice, {"content": "Spacebar contract message", "tts": False})
    message = sent["id"]
    path = history + "/" + message

    def message_projection(payload):
        return {"channel_ok": payload.get("channel_id") == channel, "author_ok": payload.get("author", {}).get("id") == a,
                "message_ok": payload.get("id") == message, "content": payload.get("content"), "type": payload.get("type"),
                "attachment_count": len(payload.get("attachments", [])), "embed_count": len(payload.get("embeds", []))}

    observations["send"].update(message_projection(sent))
    read = call("recipient_read", "GET", path, bob)
    observations["recipient_read"].update(message_projection(read))
    edited = call("author_edit", "PATCH", path, alice, {"content": "Edited contract message"})
    observations["author_edit"].update(message_projection(edited))
    listed = call("recipient_history", "GET", history + "?limit=10", bob)
    observations["recipient_history"].update(count=len(listed), newest=message_projection(listed[0]))
    return observations
