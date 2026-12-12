"""Raid-protection contract: join-rate scaling, DM and mention raids, the dbo.raid_events log,
injectable thresholds, the invitation pause state and contact-spam limits.

Run end-to-end against a new, disposable SQL Server LocalDB instance and a freshly started native
host. Never points at a real database: a brand-new sqllocaldb instance named SpacebarCheck<random>
is created, migrated and torn down by this script alone.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/raid_contract.py --dll <path to Spacebar.Server.dll>
"""

import argparse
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


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
MANAGE_USERS = 1 << 7
VIEW_MODERATION = 1 << 53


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


def sql(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-y", "8000"],
                            input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Rid" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                       "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        return result["token"], int(call("GET", "/auth/whoami", result["token"])["id"])

    owner, owner_id = register("Owner")
    alice, alice_id = register("Alice")
    bob, bob_id = register("Bob")
    dave, dave_id = register("Dave")
    erin, erin_id = register("Erin")
    # No HTTP path grants rights; seed the bitfield directly (other contracts do the same).
    sql(datasource, f"UPDATE dbo.users SET rights = rights | CAST({MANAGE_USERS} AS bigint) | CAST({VIEW_MODERATION} AS bigint) WHERE id = {owner_id};")

    guild = call("POST", "/guilds", owner, {"name": "Raid-" + uuid4().hex[:6]}, expected=201)
    guild_id = int(guild["id"])
    channels = call("GET", f"/guilds/{guild_id}/channels", owner)
    text = next(int(c["id"]) for c in channels if int(c["type"]) == 0)
    invite = call("POST", f"/channels/{text}/invites", owner, {}, expected=201)

    # Injectable thresholds: a PATCH applies to the engines immediately.
    patched = call("PATCH", "/admin/automod/settings", owner,
                   {"raids": {"joinThreshold": 2, "newAccountJoinThreshold": 0, "inviteJoinThreshold": 0,
                              "pauseInvitesMinutes": 60, "dmRaidThreshold": 2, "dmWindowSeconds": 300,
                              "pauseDmsMinutes": 60, "mentionRaidThreshold": 2, "mentionWindowSeconds": 300},
                    "dmSpam": {"enabled": True, "openLimit": 999, "friendRequestLimit": 999,
                               "sameContentLimit": 999, "action": "timeout"}})
    assert patched["raids"]["JoinThreshold"] == 2 and patched["raids"]["DmRaidThreshold"] == 2, patched

    # --- SpamDetector triggers through the admin dry-run script -------------------------
    def spam(events, config=None):
        request = {"text": "spam script", "spam": events}
        if config is not None:
            request["spam_config"] = config
        return call("POST", "/admin/automod/test", owner, request)["spam"]

    def event(index, **fields):
        at = 1_700_000_000_000 + index * 1000
        item = {"id": f"m{index}", "user_id": "1", "channel_id": "1", "guild_id": "1",
                "content": "", "at": at, "account_created_at": at - 3_600_000}
        item.update(fields)
        return item

    runs = spam([event(0, content="@everyone one"), event(1, content="@everyone two")],
                {"everyone": {"unpermittedLimit": 2}})
    assert runs[0]["rule"] is None and runs[1]["rule"] == "everyone_spam", runs
    runs = spam([event(0, content="<@1> <@2> <@3> hi")], {"mentions": {"messageLimit": 3}})
    assert runs[0]["rule"] == "mention_spam" and runs[0]["hits"][0]["detail"]["mentions"] == 3, runs
    runs = spam([event(i, content=f"flood {i}") for i in range(3)],
                {"flood": {"messageLimit": 3, "windowSeconds": 10, "channelLimit": 99}})
    assert runs[2]["rule"] == "flood" and runs[2]["hits"][0]["detail"]["messages"] == 3, runs
    runs = spam([event(0, channel_id="1", content="same body across channels"),
                 event(1, channel_id="2", content="same body across channels")],
                {"duplicates": {"channelLimit": 2, "minLength": 5}, "burst": {"enabled": False}})
    assert runs[1]["rule"] == "duplicate", runs
    runs = spam([event(i, content="see https://example.com/page") for i in range(2)],
                {"links": {"linkLimit": 2, "exemptAccountAgeDays": 0}, "burst": {"enabled": False}})
    assert runs[1]["rule"] == "link_spam", runs
    runs = spam([event(0, user_id="1", channel_id="1", content="coordinated burst body"),
                 event(1, user_id="2", channel_id="2", content="coordinated burst body")],
                {"burst": {"accountLimit": 2, "minLength": 5, "exemptAccountAgeDays": 1},
                 "duplicates": {"enabled": False}})
    assert runs[1]["rule"] == "new_account_burst" and runs[1]["hits"][0]["detail"]["accounts"] == 2, runs
    runs = spam([event(0, channel_id="1", content="file", attachments=["hash1"]),
                 event(1, channel_id="2", content="file", attachments=["hash1"])],
                {"attachments": {"channelLimit": 2, "accountLimit": 99, "exemptAccountAgeDays": 0},
                 "burst": {"enabled": False}, "duplicates": {"enabled": False}})
    assert runs[1]["rule"] == "duplicate_attachment", runs
    runs = spam([event(0, channel_id="10", dm=True, content="hello there friend"),
                 event(1, channel_id="11", dm=True, content="hello there friend")],
                {"dms": {"sameContentLimit": 2, "minLength": 5, "openLimit": 999, "exemptAccountAgeDays": 0},
                 "burst": {"enabled": False}, "duplicates": {"enabled": False}})
    assert runs[1]["rule"] == "dm_spam", runs
    assert all(run["rule"] is None for run in spam([event(0, content="hello everyone"), event(1, content="second line")])), "benign"
    exempt_runs = spam([event(0, content="@everyone", account_created_at=1_600_000_000_000)], {"everyone": {"exemptAccountAgeDays": 7}})
    assert exempt_runs[0]["rule"] is None, exempt_runs

    # --- join-rate scaling: seeded histories, exactly joinThresholdScale ----------------
    def join_scale(**fields):
        base = {"previous_score": 0, "previous_at": 1_700_000_000_000, "now": 1_700_000_000_000,
                "window_ms": 120_000, "member_count": 0, "join_threshold": 10}
        base.update(fields)
        return call("POST", "/admin/automod/test", owner, {"text": "scale", "join_scale": base})["join_scale"]["scale"]

    # No history and no members: never below 1.
    first_scale = join_scale()
    assert first_scale == 1, first_scale
    # Member share: 10000 members * 0.005 / 10 = 5.
    member_scale = join_scale(member_count=10000)
    assert abs(member_scale - 5) < 1e-9, member_scale
    # Usual rate: a score of 1000 one hour ago decays by exp(-1/6) over a six-hour memory,
    # so usualPerWindow = 1000*exp(-1/6)*3600000/21600000 and the scale is 3x that / 10.
    expected = max(1, 3 * (1000 * 2.718281828459045 ** (-1 / 6)) * 3_600_000 / 21_600_000 / 10)
    rate_scale = join_scale(previous_score=1000, previous_at=1_700_000_000_000 - 3_600_000, now=1_700_000_000_000,
                            window_ms=3_600_000)
    assert abs(rate_scale - expected) < 1e-6, (rate_scale, expected)

    # --- join raid detection through the deterministic admin script ---------------------
    # 1000 members -> scale max(1, 1000 * 0.005 / 2) = 2.5, so the effective threshold is 5.
    sql(datasource, f"UPDATE dbo.guilds SET member_count = 1000 WHERE id = {guild_id};")
    script = call("POST", "/admin/automod/test", owner, {"text": "raid", "raid": {
        "guild_id": guild_id,
        "config": {"joinThreshold": 2, "newAccountJoinThreshold": 0, "inviteJoinThreshold": 0, "pauseInvitesMinutes": 60,
                   "dmRaidThreshold": 2, "dmWindowSeconds": 300, "pauseDmsMinutes": 60,
                   "mentionRaidThreshold": 2, "mentionWindowSeconds": 300},
        "joins": [{"user_id": 900000 + i, "invite": "code"} for i in range(5)],
        "dms": [{"sender": 800001, "recipient": 800000}, {"sender": 800002, "recipient": 800000}],
        "mentions": [810001, 810002]}})
    outcomes = script["raid"]["outcomes"]
    assert [o["is_raid"] for o in outcomes] == [False, False, False, False, True], outcomes
    assert script["raid"]["invites_paused"] is True, script["raid"]
    assert [o["is_raid"] for o in script["raid"]["dms"]] == [False, True], script["raid"]["dms"]
    assert script["raid"]["mentions"] == [False, True], script["raid"]["mentions"]
    join_incident = int(sql(datasource, "SELECT TOP(1) id FROM dbo.raid_incidents WHERE type = N'join_raid' ORDER BY started_at DESC;"))
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.raid_events WHERE incident_id = {join_incident} AND event_type = N'join_raid';") == "5"
    # ADM-12: writes fill the upstream kind/user_ids columns alongside legacy type/affected_users.
    assert sql(datasource, f"SELECT kind FROM dbo.raid_incidents WHERE id = {join_incident};") == "join_raid"
    assert json.loads(sql(datasource, f"SELECT user_ids FROM dbo.raid_incidents WHERE id = {join_incident};")) == \
        json.loads(sql(datasource, f"SELECT affected_users FROM dbo.raid_incidents WHERE id = {join_incident};"))
    # Pause state semantics: the guild row carries the pause the join hook must consult.
    assert int(sql(datasource, f"SELECT DATEDIFF(second, SYSUTCDATETIME(), invites_paused_until) FROM dbo.guild_raid_state WHERE guild_id = {guild_id};")) > 0
    # DM and mention raids write their incident and one raid_events row per affected account.
    dm_incident = int(sql(datasource, "SELECT TOP(1) id FROM dbo.raid_incidents WHERE type = N'dm_raid' ORDER BY started_at DESC;"))
    assert sql(datasource, f"SELECT kind FROM dbo.raid_incidents WHERE id = {dm_incident};") == "dm_raid"
    assert sql(datasource, "SELECT COUNT(*) FROM dbo.raid_incidents WHERE type = N'dm_raid';") == "1"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.raid_events WHERE incident_id = {dm_incident} AND event_type = N'dm_raid';") == "2"
    assert int(sql(datasource, f"SELECT DATEDIFF(second, SYSUTCDATETIME(), dms_paused_until) FROM dbo.guild_raid_state WHERE guild_id = {guild_id};")) > 0
    mention_incident = int(sql(datasource, "SELECT TOP(1) id FROM dbo.raid_incidents WHERE type = N'mention_raid' ORDER BY started_at DESC;"))
    assert sql(datasource, f"SELECT kind FROM dbo.raid_incidents WHERE id = {mention_incident};") == "mention_raid"
    assert sql(datasource, "SELECT COUNT(*) FROM dbo.raid_incidents WHERE type = N'mention_raid';") == "1"
    assert sql(datasource, f"SELECT COUNT(*) FROM dbo.raid_events WHERE incident_id = {mention_incident} AND event_type = N'mention_raid';") == "2"

    # --- members for the DM/mention paths (seeded directly; the join route is not ours) --
    def add_member(user_id):
        sql(datasource, f"""
            INSERT dbo.members (id, guild_id, joined_at, deaf, mute, pending, bio, flags, settings)
            VALUES ({user_id}, {guild_id}, SYSUTCDATETIME(), 0, 0, 0, N'', 0,
                    N'{{"guild_id":null,"mute_config":null,"mute_scheduled_events":false,"flags":0,"hide_muted_channels":false,"notify_highlights":0,"channel_overrides":{{}},"message_notifications":1,"mobile_push":true,"muted":false,"suppress_everyone":false,"suppress_roles":false,"version":0}}');
            INSERT dbo.member_roles ([index], role_id) SELECT [index], {guild_id} FROM dbo.members WHERE guild_id = {guild_id} AND id = {user_id};
            UPDATE dbo.guilds SET member_count = COALESCE(member_count, 0) + 1 WHERE id = {guild_id};""")

    for member_id in (alice_id, bob_id, dave_id):
        add_member(member_id)

    # --- contact spam (ACC-09): open limit, action switch and account-age exemption ------
    # Targets outside the guild avoid the paused-DM refusal, so only the spam window decides.
    frank, frank_id = register("Frank")
    grace, grace_id = register("Grace")
    heidi, heidi_id = register("Heidi")
    call("PATCH", "/admin/automod/settings", owner,
         {"dmSpam": {"enabled": True, "openLimit": 2, "action": "timeout", "exemptAccountAgeDays": 0}})
    first = call("POST", "/users/@me/channels", dave, {"recipient_id": str(erin_id)})
    assert first["type"] == 1
    limited = call("POST", "/users/@me/channels", dave, {"recipient_id": str(frank_id)}, expected=429)
    assert limited["code"] == 40003, limited
    # action log: a different, unmuted sender hits the same window without a refusal.
    logged = call("PATCH", "/admin/automod/settings", owner, {"dmSpam": {"action": "log"}})
    assert logged["DmSpam"]["Action"] == "log", logged["DmSpam"]
    call("POST", "/users/@me/channels", frank, {"recipient_id": str(erin_id)})
    call("POST", "/users/@me/channels", frank, {"recipient_id": str(grace_id)})
    # exempt account age: an old account is skipped even while over the limit.
    call("PATCH", "/admin/automod/settings", owner, {"dmSpam": {"action": "timeout", "exemptAccountAgeDays": 7}})
    sql(datasource, f"UPDATE dbo.users SET created_at = DATEADD(day, -30, SYSUTCDATETIME()) WHERE id = {frank_id};")
    call("POST", "/users/@me/channels", frank, {"recipient_id": str(heidi_id)})

    print(f"PASS: {checks} raid protection checks (join scaling, DM/mention raids, raid_events, pause state, contact spam)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-raid-") as directory:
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
            with tempfile.TemporaryFile() as log, subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                                                   stdout=log, stderr=subprocess.STDOUT) as server:
                try:
                    deadline = time.monotonic() + 120
                    while True:
                        try:
                            with urlopen(origin + "/readyz", timeout=2) as response:
                                if response.status == 200:
                                    break
                        except (URLError, TimeoutError, OSError):
                            pass
                        if server.poll() is not None or time.monotonic() > deadline:
                            log.seek(0)
                            raise RuntimeError("Native host did not become ready:\n" + log.read().decode(errors="replace"))
                        time.sleep(0.15)
                    run_contract(origin, datasource)
                except BaseException:
                    log.seek(0)
                    print(log.read().decode(errors="replace")[-8000:], file=sys.stderr)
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


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
