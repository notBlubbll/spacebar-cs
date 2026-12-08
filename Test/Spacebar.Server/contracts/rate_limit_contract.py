"""Rate-limit bucket contract.

Observes the login, register, message-send (channel) and guild-create (admin-action) buckets.
"""

import argparse
import json
import os
import socket
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"


def sqlcmd(datasource, query):
    subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-l", "60", "-Q", query], check=True)


@contextmanager
def disposable_host(dll, *, prefix="spacebar-contract-"):
    dll = Path(dll).absolute()
    if not dll.is_file():
        raise FileNotFoundError(dll)
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix=prefix) as directory:
        subprocess.run(["icacls", directory, "/inheritance:e"], check=False, capture_output=True)
        subprocess.run(["sqllocaldb", "create", instance, "-s"], check=True)
        try:
            path = str(Path(directory)).replace("'", "''")
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-l", "60", "-Q",
                           f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');"], check=True)
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            key_path = Path(directory) / "instance.pem"
            key_path.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
                serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
            env = {k: v for k, v in os.environ.items()
                   if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "ASPNETCORE_URLS": origin,
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": (
                    f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true"),
                "Spacebar__Auth__PrivateKeyPath": str(key_path),
                "Spacebar__guild__autoJoin__enabled": "false",
                "Spacebar__Limits__Rate__Enabled": "true",
                # Deterministic buckets: keep each window far longer than this LocalDB needs to
                # answer the probe requests, so the window never rolls over mid-assertion. The
                # counts and the 429/retry_after/global shape stay upstream's.
                "Spacebar__Limits__Rate__Routes__Channel__Window": "300",
                "Spacebar__Limits__Rate__Routes__Ping__Window": "300",
                "Spacebar__Limits__Rate__Routes__Cap__Window": "300",
                "Spacebar__Limits__Rate__Routes__Auth__Login__Window": "600",
            })
            subprocess.run(["dotnet", str(dll), "--migrate"], check=True, env=env, cwd=directory)
            with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(
                    ["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                try:
                    deadline = time.monotonic() + 90
                    while True:
                        try:
                            with urlopen(origin + "/readyz", timeout=2) as resp:
                                if resp.status == 200:
                                    break
                        except (URLError, TimeoutError, OSError):
                            pass
                        if server.poll() is not None or time.monotonic() > deadline:
                            log.seek(0)
                            raise RuntimeError("Native host did not become ready: " + log.read())
                        time.sleep(0.15)
                    yield origin, datasource
                except BaseException:
                    log.seek(0)
                    print(log.read()[-8000:], file=sys.stderr)
                    raise
                finally:
                    server.terminate()
                    try:
                        server.wait(timeout=15)
                    except subprocess.TimeoutExpired:
                        server.kill()
                        server.wait()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            subprocess.run(["sqllocaldb", "delete", instance], check=False)


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        parsed = json.loads(raw) if raw else None
        return response.status, parsed


def run_contract(origin, datasource):
    checks = 0

    def limited(result):
        # Every bucket rejection keeps the upstream body: retry_after present, global false.
        status, body = result
        assert status == 429, result
        assert isinstance(body, dict) and body.get("retry_after") is not None, result
        assert body.get("global") is False, result
        return body

    # Login bucket: 5 per 60s.
    for _ in range(5):
        status, _ = http(origin, "POST", "/auth/login", body={"login": "nobody", "password": "wrong"})
        assert status in (400, 401, 403, 404), status
    limited(http(origin, "POST", "/auth/login", body={"login": "nobody", "password": "wrong"}))
    checks += 1

    # Register bucket: 2 per 12h (success-charged). Capture tokens for later buckets.
    tokens = []
    for i in range(2):
        name = "RateUser" + str(i) + uuid4().hex[:6]
        status, body = http(origin, "POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org",
            "password": "SeCuRe99!" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
        })
        assert status in (200, 201), (status, body)
        tokens.append(body["token"])
    name = "RateUserX" + uuid4().hex[:6]
    limited(http(origin, "POST", "/auth/register", body={
        "username": name, "email": name.lower() + "@example.org",
        "password": "SeCuRe99!" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
    }))
    checks += 1

    token = tokens[0]

    # Message-send bucket: create guild+channel, send 11 messages.
    status, guild = http(origin, "POST", "/guilds", token, {"name": "RateGuild" + uuid4().hex[:6]})
    assert status in (200, 201), (status, guild)
    channel_status, channel = http(origin, "POST", "/guilds/" + guild["id"] + "/channels", token, {"name": "rate", "type": 0})
    assert channel_status in (200, 201), (channel_status, channel)
    cid = channel["id"]
    for _ in range(10):
        s, _ = http(origin, "POST", "/channels/" + cid + "/messages", token, {"content": "hi", "tts": False})
        assert s in (200, 201), s
    limited(http(origin, "POST", "/channels/" + cid + "/messages", token, {"content": "hi", "tts": False}))
    checks += 1

    # Admin-action (guild-create) bucket: 10 per hour. Already created 1 guild above.
    for _ in range(9):
        s, _ = http(origin, "POST", "/guilds", token, {"name": "G" + uuid4().hex[:6]})
        assert s in (200, 201), s
    limited(http(origin, "POST", "/guilds", token, {"name": "G" + uuid4().hex[:6]}))
    checks += 1

    # Ping bucket: 60 per 30s (anonymous IP).
    for _ in range(60):
        status, _ = http(origin, "GET", "/ping")
        assert status in (200, 204, 404), status
    limited(http(origin, "GET", "/ping"))
    checks += 1

    # Cap bucket: 60 per 30s (anonymous IP).
    for _ in range(60):
        status, _ = http(origin, "POST", "/auth/cap/challenge")
        assert status in (200, 201, 204, 400, 404), status
    limited(http(origin, "POST", "/auth/cap/challenge"))
    checks += 1

    print("rate_limit_contract: OK", checks, "checks")


def main(dll):
    with disposable_host(dll) as (origin, datasource):
        run_contract(origin, datasource)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
