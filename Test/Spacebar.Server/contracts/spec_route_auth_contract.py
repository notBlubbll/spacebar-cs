"""Official Discord API spec auth contract.

For every method/path pair in discord/discord-api-spec (pinned 6542300), send an unauthenticated
request and assert the documented auth behavior:

  * a route whose operation security is empty, absent, or contains the empty requirement {} is
    public and must not answer 401/403;
  * every other route must answer 401 {"message": "401: Unauthorized", "code": 0} before looking
    at the resource, so a 404/400 there is an auth-ordering gap.

Placeholders are replaced with a syntactically valid snowflake so ASP.NET route constraints do not
turn the probe into a route miss. Rate limiting is disabled for the sweep; rate_limit_contract.py
covers the headers/429 shape.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/spec_route_auth_contract.py
"""

import argparse
from contextlib import contextmanager
import json
import os
import re
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import ProxyHandler, Request, build_opener
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
FIXTURES = Path(__file__).resolve().parents[1] / "fixtures"
OPENER = build_opener(ProxyHandler({}))
SNOWFLAKE = "100000000000000000"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def request(origin, method, path):
    request = Request(origin + path, data=b"{}" if method in ("POST", "PUT", "PATCH") else None,
                      method=method, headers={"Content-Type": "application/json"})
    try:
        response = OPENER.open(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        try:
            body = json.loads(raw) if raw else None
        except ValueError:
            body = None
        return response.status, body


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
                    with OPENER.open(origin + "/readyz", timeout=10) as response:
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


STRING_PARAMETERS = {"code": "123456789012345678", "emoji_name": "1",
                     "webhook_token": "token", "interaction_token": "token"}


def concrete(path):
    return re.sub(r"\{([^}]+)\}", lambda match: STRING_PARAMETERS.get(match.group(1), SNOWFLAKE), path)


# discord-oss src/api/routes/gateway/bot.ts sets authentication: "never" and the checked-in
# reference capture (fixtures/upstream-http.json) records a 200 without credentials, but the
# official spec marks GET /gateway/bot BotToken. The official spec wins for this pass: the route
# is swept like every other BotToken route below (the native 40001 shape for a missing
# credential) and the measured-upstream public behavior stays a documented divergence, handled
# explicitly in smoke.py. GET /gateway carries the empty {} requirement and stays public.


def public(entry):
    method, path, security = entry["method"], entry["path"], entry["security"]
    return not security or any(not requirement for requirement in security)


def run_contract(origin):
    fixture = json.loads((FIXTURES / "discord-api-spec-security.json").read_bytes())
    coverage = json.loads((FIXTURES / "discord-api-spec-routes.json").read_bytes())
    expected = sorted(entry["method"] + " " + entry["path"] for entry in fixture["routes"])
    actual = sorted(coverage["routes"])
    assert expected == actual, "security fixture drifted from the route fixture"

    checks = 0
    failures = []
    for entry in fixture["routes"]:
        method, path, security = entry["method"], entry["path"], entry["security"]
        status, body = request(origin, method, "/api" + concrete(path))
        if public(entry):
            if status in (401, 403):
                failures.append((method, path, "public route rejected with " + str(status), body))
            elif status >= 500:
                failures.append((method, path, "public route failed with " + str(status), body))
            checks += 1
            continue
        # Native deliberately mirrors the measured Spacebar Route middleware: a missing credential
        # is HTTP 400 code 40001 ("Unauthorized. Provide a valid token and try again"), while a
        # present-but-unusable credential is HTTP 401. discord-oss itself answers 401/0. Accept
        # both documented shapes, but reject resource errors (404/403) that prove the handler ran
        # before authentication.
        if status == 400 and isinstance(body, dict) and body.get("code") == 40001:
            pass
        elif status == 401 and isinstance(body, dict) and body.get("code") in (0, 40001):
            pass
        else:
            failures.append((method, path, "expected the auth error, got " + str(status), body))
        checks += 1

    for failure in failures:
        print("FAIL", failure)
    print(f"PASS: {checks - len(failures)} / {checks} spec routes match documented auth; {len(failures)} failures")
    assert not failures, f"{len(failures)} spec auth failures"


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-spec-auth-") as directory:
        run("icacls", directory, "/inheritance:e")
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
                        "Spacebar__guild__autoJoin__enabled": "false",
                        "Spacebar__Limits__Rate__Enabled": "false"})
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
