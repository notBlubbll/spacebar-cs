"""Games routes and invite activity contract.

Proves, against a disposable sqllocaldb instance named SpacebarCheck<random> only:
  GET /api/games, /api/games/autocomplete, /api/games/detectable/executables
  match the e9d908f3 shapes (fixture-backed catalog, platform_availability filled),
  and GET /api/invites/:code includes activity only when with_activity=true.

Usage (from repo root, after a build):
  python Test/Spacebar.Server/games_invite_contract.py
"""

import argparse
from datetime import datetime, timezone
import gzip
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
EPOCH = 1420070400000
DESKTOP = "900000000000000001"
MOBILE = "900000000000000002"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None, headers=None):
    data = None if body is None else json.dumps(body).encode()
    extra = {"Content-Type": "application/json"}
    if token:
        extra["Authorization"] = token
    if headers:
        extra.update(headers)
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=extra)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        kind = response.headers.get("Content-Type", "")
        if "gzip" in response.headers.get("Content-Encoding", ""):
            raw = gzip.decompress(raw)
        parsed = json.loads(raw) if raw and "application/json" in kind else None
        return response.status, dict(response.headers), parsed


def sql(datasource, query):
    subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query], check=True)


def created_at(guild_id):
    millis = (int(guild_id) >> 22) + EPOCH
    stamp = datetime.fromtimestamp(millis / 1000, timezone.utc)
    return stamp.strftime("%Y-%m-%dT%H:%M:%S.") + f"{millis % 1000:03d}Z"


def default_view(code):
    return "chart" if hashlib.sha256(code.encode()).digest()[0] < 128 else "summary"


def rate_headers(headers):
    for name in ("X-RateLimit-Bucket", "X-RateLimit-Limit", "X-RateLimit-Remaining", "X-RateLimit-Reset", "X-RateLimit-Reset-After"):
        assert headers.get(name), (name, headers.get("X-RateLimit-Bucket"))
    limit = int(headers["X-RateLimit-Limit"])
    remaining = int(headers["X-RateLimit-Remaining"])
    assert limit >= 1 and 0 <= remaining <= limit
    return headers["X-RateLimit-Bucket"]


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, headers=None):
        nonlocal checks
        status, response_headers, result = http(origin, method, path, token, body, headers)
        assert status == expected, (method, path, status, result)
        checks += 1
        return response_headers, result

    def register(label):
        name = "Game" + label + uuid4().hex[:8]
        _, result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True,
        })
        return result["token"]

    token = register("A")
    denied, body = call("GET", "/games", expected=400)
    assert body["code"] == 40001, body
    checks += 1
    denied, body = call("GET", "/games/autocomplete?q=fixture", expected=400)
    assert body["code"] == 40001, body
    checks += 1

    headers, games = call("GET", f"/games?game_ids={DESKTOP},{MOBILE},not-a-game", token)
    assert rate_headers(headers)
    checks += 1
    assert [game["id"] for game in games] == [DESKTOP, MOBILE], games
    desktop, mobile = games
    assert desktop["name"] == "Fixture Desktop" and desktop["platform_availability"] == ["desktop"], desktop
    assert desktop["platforms"] == [0] and desktop["aliases"] == ["Fixture"] and desktop["description"] == ""
    assert desktop["third_party_skus"] == [] and desktop["media"] == {} and "content_classification" not in desktop
    assert mobile["platform_availability"] == ["mobile", "console"], mobile
    assert mobile["platforms"] == [] and mobile["executables"][0]["os"] == "ios"
    checks += 1
    _, empty = call("GET", "/games", token)
    assert empty == []
    checks += 1
    _, repeated = call("GET", f"/games?game_ids={MOBILE}&game_ids={DESKTOP}", token)
    assert [game["id"] for game in repeated] == [MOBILE, DESKTOP]
    checks += 1

    headers, found = call("GET", "/games/autocomplete?q=fixture", token)
    assert rate_headers(headers)
    checks += 1
    assert [game["id"] for game in found] == [DESKTOP, MOBILE], found
    assert found[0]["icon"] is None and found[0]["platform_availability"] == ["desktop"]
    assert set(found[0]) == {"id", "name", "icon", "platform_availability"}
    checks += 1
    _, only_mobile = call("GET", "/games/autocomplete?q=MOBILE", token)
    assert [game["id"] for game in only_mobile] == [MOBILE] and only_mobile[0]["platform_availability"] == ["mobile", "console"]
    checks += 1
    _, blank = call("GET", "/games/autocomplete?q=", token)
    assert blank == []
    checks += 1
    _, blank = call("GET", "/games/autocomplete", token)
    assert blank == []
    checks += 1

    headers, bad = call("GET", "/games/detectable/executables", expected=400)
    assert bad["code"] == 50035 and "os must be darwin, win32 or linux" in bad["message"], bad
    assert rate_headers(headers)
    checks += 1
    headers, win = call("GET", "/games/detectable/executables?os=win32")
    bucket = rate_headers(headers)
    assert bucket == "games/detectable/executables", bucket
    assert headers["X-RateLimit-Limit"] == "10", headers["X-RateLimit-Limit"]
    assert "max-age=3600" in headers.get("Cache-Control", "") and headers.get("ETag") and "Accept-Encoding" in headers.get("Vary", "")
    checks += 1
    by_id = {game["id"]: game for game in win}
    assert set(by_id) == {DESKTOP, MOBILE}
    assert by_id[DESKTOP]["executables"] == [{"name": "fixture.exe"}]
    assert "executables" not in by_id[MOBILE] and by_id[DESKTOP]["aliases"] == ["Fixture"]
    checks += 1
    _, linux = call("GET", "/games/detectable/executables?os=linux")
    assert {game["id"]: game.get("executables") for game in linux}[DESKTOP] == [{"name": "fixture.exe"}]
    checks += 1
    _, darwin = call("GET", "/games/detectable/executables?os=darwin")
    assert all("executables" not in game for game in darwin)
    checks += 1
    etag = headers["ETag"]
    status, _, cached = http(origin, "GET", "/games/detectable/executables?os=win32", headers={"If-None-Match": etag})
    assert status == 304 and cached is None, (status, cached)
    checks += 1
    status, gzip_headers, gzip_body = http(origin, "GET", "/games/detectable/executables?os=win32", headers={"Accept-Encoding": "gzip"})
    assert status == 200 and gzip_headers.get("Content-Encoding") == "gzip" and gzip_body == win, (status, gzip_headers.get("Content-Encoding"))
    checks += 1

    _, guild = call("POST", "/guilds", token, {"name": "Games" + uuid4().hex[:6]}, expected=201)
    gid = guild["id"]
    _, channels = call("GET", f"/guilds/{gid}/channels", token)
    channel = next(item["id"] for item in channels if item["type"] == 0)
    _, invite = call("POST", f"/channels/{channel}/invites", token, {}, expected=201)
    code = invite["code"]
    checks += 1

    _, plain = call("GET", f"/invites/{code}")
    assert "activity" not in plain, plain.keys()
    checks += 1
    _, flagged = call("GET", f"/invites/{code}?with_activity=false")
    assert "activity" not in flagged
    checks += 1
    _, quiet = call("GET", f"/invites/{code}?with_activity=true")
    assert "activity" in quiet and quiet["activity"] is None, quiet.get("activity")
    checks += 1

    _, message = call("POST", f"/channels/{channel}/messages", token, {"content": "activity probe"})
    _, active = call("GET", f"/invites/{code}?with_activity=true")
    activity = active["activity"]
    assert isinstance(activity["hours"], list) and len(activity["hours"]) == 24, activity
    assert isinstance(activity["days"], list) and len(activity["days"]) == 7
    assert sum(activity["hours"]) >= 1 and sum(activity["hours"]) == sum(activity["days"])
    assert activity["created_at"] == created_at(gid), (activity["created_at"], created_at(gid))
    assert activity["default_view"] == default_view(code)
    checks += 1

    # The invite bucket is 5/10s. The checks above already spent it; wait out the window.
    time.sleep(11)
    sql(datasource, f"UPDATE dbo.messages SET flags = 64 WHERE guild_id = {gid};")
    _, hidden = call("GET", f"/invites/{code}?with_activity=true")
    assert hidden["activity"] is None, hidden["activity"]
    checks += 1
    sql(datasource, f"UPDATE dbo.messages SET flags = 0, type = 1 WHERE guild_id = {gid};")
    _, ignored = call("GET", f"/invites/{code}?with_activity=true")
    assert ignored["activity"] is None, ignored["activity"]
    checks += 1
    sql(datasource, f"UPDATE dbo.messages SET type = 19 WHERE id = {message['id']};")
    _, replied = call("GET", f"/invites/{code}?with_activity=true")
    assert sum(replied["activity"]["hours"]) >= 1
    checks += 1
    sql(datasource, f"UPDATE dbo.channels SET nsfw = 1 WHERE guild_id = {gid};")
    _, nsfw = call("GET", f"/invites/{code}?with_activity=true")
    assert nsfw["activity"] is None, nsfw["activity"]
    checks += 1

    print(f"PASS: {checks} games and invite-activity checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-games-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        for _ in range(40):
            probe = subprocess.run(("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q", "SELECT 1;"), capture_output=True)
            if probe.returncode == 0: break
            time.sleep(0.5)
        try:
            account = os.environ.get("USERDOMAIN", "") + "\\" + os.environ.get("USERNAME", "")
            subprocess.run(("icacls", str(Path(directory)), "/grant", account + ":(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F"), capture_output=True)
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
                "Spacebar__externalRequests__discordGames": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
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
                    try:
                        run_contract(origin, datasource)
                    except AssertionError:
                        log.seek(0)
                        print(log.read().decode(errors="replace")[-4000:])
                        raise
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try:
                            process.wait(timeout=8)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
