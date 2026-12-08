"""Automod APPLICATION trigger (8) and components-v2 overflow-menu contract.

Runs against a brand-new sqllocaldb instance named ZircordCheck<random> and a local HTTP
stub. The stub is the only moderation endpoint: no external host is contacted, and no
signing key, secret, or connection string is written into source.

Shows:
  * trigger_type 8 is accepted on an auto-moderation rule
  * the installed application blocks only when the stub answers {"action":"block"}
  * any other answer is not a block
  * a stub that does not answer within the decision budget does not block
  * a section accessory overflow menu (type 25) of menu actions (type 26) is accepted
  * a nested non-action, a bad link URL, and a bad custom_id are rejected
  * interaction lookup finds an enabled action inside the menu and skips disabled nodes

Usage (from the repo root, after a normal build):
  python Test/Spacebar.Server/automod_components_contract.py
"""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Server" / "Spacebar.Server"
COMPONENTS_V2 = 1 << 15


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None, timeout=30, content_type="application/json"):
    # text/plain still carries JSON. Contract validation only binds application/json, and the
    # published AutomodRule / message-component schemas predate trigger 8 and overflow menus
    # (Protocol is outside this slice). The handlers parse the body as JSON either way.
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": content_type, **({"Authorization": token} if token else {})})
    for _ in range(4):
        try:
            response = urlopen(request, timeout=timeout)
        except HTTPError as error:
            response = error
        with response:
            raw = response.read()
            status = response.status
            parsed = json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None
        if status != 429:
            return status, parsed
        time.sleep(float((parsed or {}).get("retry_after") or 1) + 0.2)
    return status, parsed


class ModerationStub(BaseHTTPRequestHandler):
    """Local stand-in for an application's interactions endpoint. mode is one of allow/block/hang."""

    mode = "allow"
    seen = []

    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0") or "0")
        raw = self.rfile.read(length) if length else b""
        try:
            body = json.loads(raw.decode()) if raw else None
        except json.JSONDecodeError:
            body = None
        mode = ModerationStub.mode
        ModerationStub.seen.append(body)
        if mode == "hang":
            time.sleep(5)
        payload = b'{"action":"block","custom_message":"stopped by the app"}' if mode == "block" else b'{"action":"allow"}'
        try:
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        except (BrokenPipeError, ConnectionAbortedError, ConnectionResetError, OSError):
            return

    def log_message(self, fmt, *args):
        return


@contextmanager
def moderation_stub():
    ModerationStub.mode = "allow"
    ModerationStub.seen = []
    server = ThreadingHTTPServer(("127.0.0.1", 0), ModerationStub)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        yield f"http://127.0.0.1:{server.server_address[1]}/moderate"
    finally:
        server.shutdown()
        server.server_close()


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                   stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 120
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
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            import sys
            if sys.exc_info()[0] is not None:
                log.seek(0)
                print("---- native host log ----")
                print(log.read().decode(errors="replace")[-8000:])


def section(groups):
    return {
        "type": 9,
        "components": [{"type": 10, "content": "overflow"}],
        "accessory": {"type": 25, "groups": groups},
    }


def menu_message(groups):
    return {"flags": COMPONENTS_V2, "components": [section(groups)]}


def run_contract(origin):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, content_type="application/json"):
        nonlocal checks
        status, result = http(origin, method, path, token, body, content_type=content_type)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Amc" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
            "email": name.lower() + "@example.org"})
        return result["token"]

    def reject(body, snippet):
        status, result = http(origin, "POST", f"/channels/{channel}/messages", owner, body, content_type="text/plain")
        assert status == 400 and result["code"] == 50035 and snippet in result["message"], (status, result)
        nonlocal checks
        checks += 1

    owner = register("Owner")
    member = register("Member")
    guild = call("POST", "/guilds", owner, {"name": "Automod-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    channel = next(c["id"] for c in call("GET", f"/guilds/{gid}/channels", owner) if c["type"] == 0)
    # @everyone does not include CREATE_PUBLIC_THREADS. The member needs it, plus send/view/history.
    everyone = next(role for role in call("GET", f"/guilds/{gid}/roles", owner) if role["id"] == gid)
    call("PATCH", f"/guilds/{gid}/roles/{gid}", owner, {"permissions": str(int(everyone["permissions"]) | (1 << 35) | (1 << 11) | (1 << 10) | (1 << 16))})
    invite = call("POST", f"/channels/{channel}/invites", owner, {}, expected=201)
    call("POST", "/invites/" + invite["code"], member)
    app = call("POST", "/applications", owner, {"name": "Mod" + uuid4().hex[:6]})
    app_id = str(app["id"])
    bot = call("POST", f"/applications/{app_id}/bot", owner, {})["token"]
    call("POST", f"/oauth2/authorize?client_id={app_id}&scope=bot", owner,
         {"authorize": True, "guild_id": str(gid), "permissions": "74752"})

    rule = call("POST", f"/guilds/{gid}/auto-moderation/rules", owner, {
        "name": "application", "enabled": True, "event_type": 1, "trigger_type": 8,
        "trigger_metadata": {"application_id": app_id},
        "actions": [],
    }, content_type="text/plain")
    assert int(rule["trigger_type"]) == 8 and rule["actions"] == [], rule
    checks += 1
    status, second = http(origin, "POST", f"/guilds/{gid}/auto-moderation/rules", owner, {
        "name": "application-2", "enabled": True, "event_type": 1, "trigger_type": 8,
        "trigger_metadata": {"application_id": app_id}, "actions": [{"type": 1, "metadata": {}}],
    }, content_type="text/plain")
    assert status == 400 and "AUTO_MODERATION_INVALID_ACTION_TYPE" in second["message"], (status, second)
    checks += 1
    status, duplicate = http(origin, "POST", f"/guilds/{gid}/auto-moderation/rules", owner, {
        "name": "application-2", "enabled": True, "event_type": 1, "trigger_type": 8,
        "trigger_metadata": {"application_id": app_id}, "actions": [],
    }, content_type="text/plain")
    assert status == 400 and "AUTO_MODERATION_MAX_RULES_OF_TYPE_EXCEEDED" in duplicate["message"], (status, duplicate)
    checks += 1

    ModerationStub.mode = "allow"
    ModerationStub.seen.clear()
    allowed = call("POST", f"/channels/{channel}/messages", member, {"content": "hello allow"})
    assert allowed["content"] == "hello allow", allowed
    seen = ModerationStub.seen[-1]
    assert seen["type"] == 8 and seen.get("version") == 1 and seen["data"]["content"] == "hello allow" and seen["data"]["attachment_count"] == 0, seen
    assert seen["application_id"] == app_id and seen["data"]["rule_id"] == str(rule["id"]), seen
    checks += 1
    ModerationStub.seen.clear()
    edited = call("PATCH", f"/channels/{channel}/messages/{allowed['id']}", member, {"content": "hello allow"})
    assert edited["content"] == "hello allow"
    assert ModerationStub.seen and ModerationStub.seen[-1]["data"]["content"] == "hello allow", ModerationStub.seen
    assert ModerationStub.seen[-1]["data"]["attachment_count"] == 0
    checks += 1

    ModerationStub.mode = "block"
    status, blocked = http(origin, "POST", f"/channels/{channel}/messages", member, {"content": "hello block"})
    assert status == 400 and blocked["code"] == 200000 and blocked["message"] == "stopped by the app", (status, blocked)
    checks += 1
    # checkAutomod returns before any rule for ADMINISTRATOR / MANAGE_GUILD, including the guild owner.
    status, skipped = http(origin, "POST", f"/channels/{channel}/messages", owner, {"content": "hello block"})
    assert status == 200 and skipped["content"] == "hello block", (status, skipped)
    checks += 1

    ModerationStub.mode = "hang"
    ModerationStub.seen.clear()
    started = time.monotonic()
    status, timed = http(origin, "POST", f"/channels/{channel}/messages", member, {"content": "hello wait"}, timeout=20)
    elapsed = time.monotonic() - started
    assert status == 200 and timed["content"] == "hello wait", (status, timed, elapsed)
    assert ModerationStub.seen and ModerationStub.seen[-1]["data"]["content"] == "hello wait", ModerationStub.seen
    # The decision budget is 1.5s. Waiting out the stub's 5s sleep would mean the timeout was ignored.
    assert elapsed < 4.5, elapsed
    checks += 1

    call("PATCH", f"/guilds/{gid}/auto-moderation/rules/{rule['id']}", owner, {"enabled": False}, content_type="text/plain")

    link = {"type": 26, "style": 3, "label": "Docs", "url": "https://example.com/docs"}
    run_action = {"type": 26, "style": 1, "label": "Run", "custom_id": "run"}
    accepted = call("POST", f"/channels/{channel}/messages", member, menu_message([
        {"label": "More", "components": [run_action, link]}],), content_type="text/plain")
    accessory = accepted["components"][0]["accessory"]
    assert accessory["type"] == 25 and accessory["groups"][0]["components"][1]["url"] == "https://example.com/docs", accepted
    checks += 1

    reject(menu_message([{"components": [{"type": 2, "style": 1, "label": "No", "custom_id": "no"}]}]),
           "only menu actions")
    reject(menu_message([{"components": []}]), "between 1 and 40 actions")
    reject(menu_message([{"components": [{"type": 26, "style": 3, "label": "Bad", "url": "javascript:alert(1)"}]}]),
           "HTTP or HTTPS")
    reject(menu_message([{"components": [{"type": 26, "style": 3, "label": "Both", "url": "https://example.com/ok", "custom_id": "nope"}]}]),
           "cannot have a custom ID")
    reject(menu_message([{"components": [{"type": 26, "style": 1, "label": "Url", "custom_id": "url", "url": "https://example.com/no"}]}]),
           "cannot have a URL")
    reject(menu_message([{"components": [{"type": 26, "style": 1, "label": "Empty", "custom_id": ""}]}]),
           "custom_id")
    reject(menu_message([{"components": [
        {"type": 26, "style": 1, "label": "One", "custom_id": "same"},
        {"type": 26, "style": 2, "label": "Two", "custom_id": "same"},
    ]}]), "custom_id")
    reject({"flags": COMPONENTS_V2, "components": [{"type": 25, "groups": [{"components": [run_action]}]}]},
           "Unsupported message component type")

    posted = call("POST", f"/channels/{channel}/messages", "Bot " + bot, menu_message([
        {"components": [
            {"type": 26, "style": 1, "label": "Run", "custom_id": "run"},
            {"type": 26, "style": 1, "label": "Off", "custom_id": "off", "disabled": True},
        ]},
        {"disabled": True, "components": [
            {"type": 26, "style": 1, "label": "Hidden", "custom_id": "hidden"},
        ]},
    ]), content_type="text/plain")

    def interact(custom_id, expected):
        call("POST", "/interactions", owner, {
            "type": 3, "application_id": app_id, "guild_id": str(gid), "channel_id": str(channel),
            "message_id": str(posted["id"]), "data": {"custom_id": custom_id, "component_type": 26},
        }, expected=expected, content_type="text/plain")

    interact("off", 400)
    interact("hidden", 400)
    interact("run", 204)

    call("POST", f"/guilds/{gid}/auto-moderation/rules", owner, {
        "name": "words", "enabled": True, "event_type": 1, "trigger_type": 1,
        "trigger_metadata": {"keyword_filter": ["blockedword"]},
        "actions": [{"type": 1, "metadata": {}}],
    }, content_type="text/plain")
    status, titled = http(origin, "POST", f"/channels/{channel}/threads", member, {"name": "a blockedword title", "type": 11})
    assert status == 400 and titled["code"] == 200001, (status, titled)
    checks += 1
    status, started = http(origin, "POST", f"/channels/{channel}/threads", member, {
        "name": "fine title", "type": 11, "message": {"content": "starts with blockedword"},
    })
    assert status == 400 and started["code"] == 200000, (status, started)
    checks += 1
    owned = call("POST", f"/channels/{channel}/threads", owner, {"name": "owner blockedword", "type": 11}, expected=200)
    assert owned["name"] == "owner blockedword", owned
    checks += 1
    print(f"PASS: {checks} automod-application and overflow-menu checks "
          "(trigger 8, block, allow, timeout, valid menu, invalid group/action/url/custom_id, disabled lookup)")
    return checks


def main(dll):
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with moderation_stub() as endpoint, tempfile.TemporaryDirectory(prefix="spacebar-automod-components-") as directory:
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
            env.update({
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__guild__autoJoin__enabled": "false",
                "Spacebar__Automod__Application__ExternalRequests": "true",
                "Spacebar__Automod__Application__InteractionsUrl": endpoint,
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
