"""Apex experiment assignment contract.

Proves GET /api/apex/experiments returns the e9d908f3 user and guild default keys
at the upstream murmurhash3_gc positions, including rollout/global/user overrides.
Runs against a disposable sqllocaldb instance named SpacebarCheck<random> only.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/apex_plugins_contract.py
"""

import argparse
from contextlib import contextmanager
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

# ApexExperiments.ts defaults at e9d908f3, in object order. Config is JSON.stringify.
USER_DEFAULTS = [
    ("2026-08-scheduled-messages", 1, '{"limit":25}'),
    ("2026-03-message-bookmarks", 1, None),
    ("2026-07-message-bookmarks-v2", 1, '{"b":500,"r":100}'),
    ("2026-08-mark-channel-unread", 1, None),
    ("2026-03-soundmoji-rendering", 1, None),
    ("2026-03-soundmoji-sending", 2, None),
    ("2026-09-soundboard-favorites", 2, None),
    ("2026-03-friend-request-message", 1, None),
    ("2026-09-connected-thread-sidebar", 1, None),
    ("2026-03-arborium-highlight", 1, None),
    ("2026-05-badge-discovery-milestone-2", 1, None),
    ("2026-08-badge-management", 1, None),
    ("2026-03-wysiwyg-user-profile-editing", 1, None),
    ("2026-06-gummy-bears", 1, None),
    ("2026-10-add-server-join-first", 1, None),
    ("2026-10-stage-unified-call-user", 1, None),
    ("2026-09-game-search-row", 1, None),
    ("2026-09-friends-sidebar", 2, None),
    # Phoenix client access gate (AdminUsersAndConfig UserExperimentDefaults).
    ("2026-11-phoenix-app-access", 1, None),
    ("2026-11-phoenix-rollout", 1, None),
    ("2026-12-phoenix-app-access-desktop", 1, None),
    ("2026-12-phoenix-rollout-desktop", 1, None),
]
GUILD_DEFAULTS = [
    "2026-04_server_theme",
    "2026-09-guild-spaces",
    "2026-10-guild-bulk-role-actions",
    "2026-07-app-channels",
    "2026-09-automod-application-rules",
]
NEW_USER = {
    "2026-10-add-server-join-first": 1,
    "2026-10-stage-unified-call-user": 1,
    "2026-09-game-search-row": 1,
    "2026-09-friends-sidebar": 2,
}
NEW_GUILD = [
    "2026-10-guild-bulk-role-actions",
    "2026-07-app-channels",
    "2026-09-automod-application-rules",
]


def murmur3(text):
    data = text.encode("ascii")
    mask = 0xffffffff

    def rot(value, count):
        return ((value << count) | (value >> (32 - count))) & mask

    def mix(word):
        return (rot((word * 0xcc9e2d51) & mask, 15) * 0x1b873593) & mask

    digest = 0
    end = len(data) // 4 * 4
    for offset in range(0, end, 4):
        digest ^= mix(int.from_bytes(data[offset:offset + 4], "little"))
        digest = (rot(digest, 13) * 5 + 0xe6546b64) & mask
    digest ^= mix(int.from_bytes(data[end:], "little")) ^ len(data)
    digest = ((digest ^ (digest >> 16)) * 0x85ebca6b) & mask
    digest = ((digest ^ (digest >> 13)) * 0xc2b2ae35) & mask
    return (digest ^ (digest >> 16)) & mask


def row(name, variant, flags, config):
    return [murmur3(name), variant, flags, 1, variant, config]


def expected(overrides=None, extras=None, guild_extra=None):
    overrides = overrides or {}
    seen = set()
    rows = []
    for name, variant, config in USER_DEFAULTS:
        seen.add(name)
        chosen = overrides[name] if name in overrides else variant
        if chosen > 0:
            rows.append(row(name, chosen, 0, config))
    for name, variant in extras or []:
        if name not in seen and variant > 0:
            rows.append(row(name, variant, 0, None))
    present = {item[0] for item in rows}
    for name in [*GUILD_DEFAULTS, *(guild_extra or [])]:
        digest = murmur3(name)
        if digest in present:
            for item in rows:
                if item[0] == digest:
                    item[2] |= 8
        else:
            rows.append(row(name, 1, 8, None))
            present.add(digest)
    return rows


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=20)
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
            try:
                yield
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


def sql(datasource, query):
    subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query], check=True)


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected_status=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected_status, (method, path, status, result)
        checks += 1
        return result

    def assignments(token):
        nonlocal checks
        payload = call("GET", "/apex/experiments", token)
        user_id = call("GET", "/auth/whoami", token)["id"]
        bucket = payload["assignments"]["1"][user_id]
        assert bucket["evaluation_id"] is None
        checks += 1
        return bucket["assignments"]

    def register(label):
        name = "Apex" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True,
        })
        return result["token"], call("GET", "/auth/whoami", result["token"])["id"]

    anon = call("GET", "/apex/experiments")
    assert anon == {"assignments": {}}, anon
    status, _ = http(origin, "GET", "/apex/experiments", token="not-a-token")
    assert status == 200
    checks += 1

    admin_token, admin_id = register("Admin")
    other_token, _ = register("Other")
    sql(datasource, f"UPDATE dbo.users SET rights = 1 WHERE id = {admin_id};")

    baseline = expected()
    first = assignments(admin_token)
    assert first == baseline, (first, baseline)
    assert assignments(admin_token) == first
    assert assignments(other_token) == baseline
    by_hash = {item[0]: item for item in first}
    for name, variant in NEW_USER.items():
        assert by_hash[murmur3(name)] == row(name, variant, 0, None)
        checks += 1
    for name in NEW_GUILD:
        assert by_hash[murmur3(name)] == row(name, 1, 8, None)
        checks += 1
    # Positions: the four new user keys sit after the 14 pre-existing defaults, the Phoenix gate
    # keys follow them, and guild keys come last (guild-bulk is the third guild entry).
    assert [item[0] for item in first].index(murmur3("2026-10-add-server-join-first")) == 14
    assert [item[0] for item in first].index(murmur3("2026-09-friends-sidebar")) == 17
    assert [item[0] for item in first].index(murmur3("2026-10-guild-bulk-role-actions")) == 24
    checks += 3

    call("PUT", "/admin/experiments", admin_token, {"target": "global", "name": "2026-09-friends-sidebar", "variant": 4})
    assert assignments(other_token) == expected({"2026-09-friends-sidebar": 4})
    call("PUT", "/admin/experiments", admin_token, {"target": "user", "id": admin_id, "name": "2026-09-friends-sidebar", "variant": 7})
    assert assignments(admin_token) == expected({"2026-09-friends-sidebar": 7})
    assert assignments(other_token) == expected({"2026-09-friends-sidebar": 4})
    # variant 0 deletes the grant (admin experiments route), so the global override remains.
    call("PUT", "/admin/experiments", admin_token, {"target": "user", "id": admin_id, "name": "2026-09-friends-sidebar", "variant": 0})
    assert assignments(admin_token) == expected({"2026-09-friends-sidebar": 4})
    call("PUT", "/admin/experiments", admin_token, {"target": "global", "name": "2026-09-friends-sidebar", "variant": 0})
    assert assignments(admin_token) == baseline
    # A stored 0 is not a grant deletion: getApexExperiments skips non-positive variants.
    sql(datasource, "MERGE dbo.config AS t USING (SELECT N'experiments_global' AS [key], "
        "(SELECT 0 AS [2026-09-friends-sidebar] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) AS [value]) AS s ON t.[key]=s.[key] "
        "WHEN MATCHED THEN UPDATE SET [value]=s.[value] "
        "WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (s.[key], s.[value]);")
    hidden = assignments(admin_token)
    assert murmur3("2026-09-friends-sidebar") not in {item[0] for item in hidden}
    checks += 1
    assert hidden == expected({"2026-09-friends-sidebar": 0})
    sql(datasource, "DELETE FROM dbo.config WHERE [key]=N'experiments_global';")
    assert assignments(admin_token) == baseline

    probe = "2099-apex-probe"
    call("PUT", "/admin/experiments/rollout", admin_token, {"name": probe, "percent": 100, "variant": 3})
    rolled = expected(extras=[(probe, 3)])
    assert assignments(admin_token) == rolled
    assert rolled[-6][0] == murmur3(probe) and rolled[-6][1] == 3
    checks += 1

    call("PUT", "/admin/experiments", admin_token, {"target": "guild", "id": "1", "name": "2099-guild-only", "variant": 1})
    granted = expected(extras=[(probe, 3)], guild_extra=["2099-guild-only"])
    assert assignments(admin_token) == granted
    assert granted[-1] == row("2099-guild-only", 1, 8, None)

    # The apex keys are not part of GET /experiments: experiments.ts answers
    # getUserExperiments(user_id), which is the one fixed user-reporting tuple
    # [murmur(name), 0, bucket, 0, 0, -1, 0, 0], plus an empty guild list. An authenticated
    # caller also omits the anonymous fingerprint.
    classic = call("GET", "/experiments", admin_token)
    assert [murmur3("2023-09_iar_user_reporting"), 0, 1, 0, 0, -1, 0, 0] in classic["assignments"], classic
    assert classic["guild_experiments"] == [], classic

    print(f"PASS: {checks} apex experiment assignment checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-apex-") as directory:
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
            })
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
