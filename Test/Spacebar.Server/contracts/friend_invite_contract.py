"""Friend-invite accept contract: create a link, accept it, and assert the
relationship, the accepted-friend DM system message and the two targeted
PRESENCE_UPDATE events.

A brand-new sqllocaldb instance named SpacebarCheck<random> is created, migrated
and torn down by this script alone.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/friend_invite_contract.py
"""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from websockets.sync.client import connect


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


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
        return response.status, (json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None)


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 180
            ready = False
            while process.poll() is None and time.monotonic() < deadline:
                try:
                    with urlopen(origin + "/readyz", timeout=2) as response:
                        if response.status == 200:
                            ready = True
                            break
                except (URLError, TimeoutError, OSError):
                    pass
                time.sleep(0.15)
            if not ready:
                log.seek(0)
                raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
            yield
        except BaseException:
            log.seek(0)
            print(log.read().decode(errors="replace")[-8000:], file=sys.stderr)
            raise
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def frame(ws, op, data):
    ws.send(json.dumps({"op": op, "d": data}))


def recv(ws, timeout=25):
    return json.loads(ws.recv(timeout=timeout))


def identify(ws, token):
    assert recv(ws)["op"] == 10
    frame(ws, 2, {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}})
    ready = recv(ws)
    assert ready.get("t") == "READY", ready
    recv(ws)  # READY_SUPPLEMENTAL


def wait_matching(ws, event_name, predicate, timeout=20):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        message = recv(ws, timeout=max(0.5, deadline - time.monotonic()))
        if message.get("op") == 0 and message.get("t") == event_name and predicate(message.get("d") or {}):
            return message["d"]
    raise AssertionError(f"Timed out waiting for matching {event_name}")


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Fiv" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                       "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], int(call("GET", "/auth/whoami", result["token"])["id"])

    inviter, inviter_id = register("Inviter")
    accepter, accepter_id = register("Accepter")

    invite = call("POST", "/users/@me/friend-invites", inviter, expected=201)
    code = invite["code"]
    assert invite["type"] == 2 and invite["uses"] == 0 and invite["max_uses"] == 5, invite

    wsurl = origin.replace("http:", "ws:") + "/gateway?v=9&encoding=json"
    with connect(wsurl) as ws_inviter, connect(wsurl) as ws_accepter:
        identify(ws_inviter, inviter)
        identify(ws_accepter, accepter)
        accepted = call("POST", "/friend-invites/" + code, accepter)
        assert accepted["code"] == code and accepted["new_member"] is True, accepted

        # Relationship rows in both directions.
        mine = call("GET", "/users/@me/relationships", accepter)
        theirs = call("GET", "/users/@me/relationships", inviter)
        assert next(r["type"] for r in mine if r["user"]["id"] == str(inviter_id)) == 1, mine
        assert next(r["type"] for r in theirs if r["user"]["id"] == str(accepter_id)) == 1, theirs

        # Targeted presence: each user sees only the other as the subject, with the exact
        # payload AccountEndpoints.BroadcastPresence publishes (no hand-built subset).
        user_keys = {"id", "username", "discriminator", "avatar", "public_flags", "accent_color", "banner",
                     "bio", "bot", "premium_since", "premium_type", "theme_colors", "pronouns", "badge_ids",
                     "avatar_decoration_data", "display_name_styles", "collectibles", "primary_guild"}
        presence_for_inviter = wait_matching(ws_inviter, "PRESENCE_UPDATE", lambda d: d.get("user", {}).get("id") == str(accepter_id))
        presence_for_accepter = wait_matching(ws_accepter, "PRESENCE_UPDATE", lambda d: d.get("user", {}).get("id") == str(inviter_id))
        for presence, subject in ((presence_for_inviter, accepter_id), (presence_for_accepter, inviter_id)):
            assert set(presence) == {"user", "status", "activities", "client_status"}, presence
            assert set(presence["user"]) == user_keys, presence["user"]
            assert presence["user"]["id"] == str(subject), presence
            assert presence["status"] in ("online", "idle", "dnd", "offline"), presence
            assert isinstance(presence["activities"], list) and isinstance(presence["client_status"], dict), presence

        # Both sides get the FRIEND_REQUEST_ACCEPTED (type 67) message first, then the channel.
        message_inviter = wait_matching(ws_inviter, "MESSAGE_CREATE", lambda d: d.get("type") == 67)
        message_accepter = wait_matching(ws_accepter, "MESSAGE_CREATE", lambda d: d.get("type") == 67)
        dm_inviter = wait_matching(ws_inviter, "CHANNEL_CREATE", lambda d: d.get("type") == 1)
        dm_accepter = wait_matching(ws_accepter, "CHANNEL_CREATE", lambda d: d.get("type") == 1)
        assert dm_inviter["id"] == dm_accepter["id"]
        assert {r["id"] for r in dm_inviter["recipients"]} == {str(accepter_id)}, dm_inviter
        assert {r["id"] for r in dm_accepter["recipients"]} == {str(inviter_id)}, dm_accepter
        assert message_inviter["id"] == message_accepter["id"] and message_inviter["channel_id"] == dm_inviter["id"], message_inviter
        assert message_inviter["author"]["id"] == str(accepter_id) and message_inviter["content"] == "", message_inviter

        # The system message is the shared Message projection, not a hand-built subset: the
        # event equals the stored message and carries the full key set.
        stored = call("GET", f"/channels/{dm_inviter['id']}/messages", inviter)
        persisted = next(m for m in stored if m["type"] == 67 and m["id"] == message_inviter["id"])
        assert message_inviter == persisted, (message_inviter, persisted)
        assert {"id", "channel_id", "type", "content", "timestamp", "edited_timestamp", "tts",
                "mention_everyone", "flags", "pinned", "embeds", "components", "reactions", "author",
                "mentions", "mention_roles", "attachments", "sticker_items", "mention_channels"} <= set(persisted), persisted
        assert persisted["author"]["id"] == str(accepter_id), persisted["author"]

        # newFriends.ts creates the DM private by default (e2ee_enabled_at) and only then sends
        # the system message, so the DM row carries the encryption timestamp.
        dm = call("GET", f"/users/@me/dms/{accepter_id}", inviter)
        assert dm["id"] == dm_inviter["id"] and dm.get("e2ee_enabled_at"), dm

    # The inviter replaying their own link is refused (cannot friend self); the row is now FRIEND.
    replay = call("POST", "/friend-invites/" + code, inviter, expected=400)
    assert replay["code"] == 80003, replay
    print(f"PASS: {checks} friend-invite accept checks (relationship, targeted presence, DM system message)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-friendinvite-") as directory:
        grant = os.environ.get("USERDOMAIN", "") + chr(92) + os.environ.get("USERNAME", "") + ":(OI)(CI)F"
        subprocess.run(["icacls", directory, "/grant", grant], check=False, capture_output=True)
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                        "Spacebar__guild__autoJoin__enabled": "false", "Spacebar__Limits__Rate__Enabled": "false"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
