"""Contract for the seven discord-oss background sweeps.

Covers the workers ported from workers/api/src/jobs.ts at e9d908f3:
  message-purge, rate-limit-prune, attachment-files, image-files,
  temporary-sessions, cloud-uploads and discovery-index.

Uses a disposable SpacebarCheck<random> LocalDB instance only. Rows and MediaStore files are seeded
after --migrate and before the host starts, so the workers' first tick sees them without racing the
five-to-fifteen-second initial delay. Run after a successful build:
    python Test/Spacebar.Server/background_sweeps_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll
"""
import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
import socket
import subprocess
import sys
import tempfile
import threading
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.error import URLError
from urllib.request import urlopen
from uuid import uuid4

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"

USER_ID = 900000000000000001
CHANNEL_ID = 900000000000000002
GUILD_ID = 900000000000000003
ATTACHMENT_ID = 900000000000000004
HELD_ATTACHMENT_ID = 900000000000000005
CLOUD_ID = 1
IMAGE_HASH = "sweepimagehash"
KEPT_HASH = "keepimagehash"
ATTACHMENT_NAME = "sweep.txt"
HELD_NAME = "held.txt"
PRODUCER_ATTACHMENT_ID = 900000000000000006
PRODUCER_ATTACHMENT_NAME = "producer.txt"
PRODUCER_AVATAR_HASH = "produceravatarhash"
NEW_AVATAR_HASH = "producernewavatarhash"
ANNOUNCEMENT_ID = 900000000000000007
SCAM_DOMAIN = "sweep-scam.example"
OFFICIAL_DOMAIN = "discord.com"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def sql(datasource, query):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query],
        capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"sqlcmd failed ({result.returncode}):\n{result.stdout}\n{result.stderr}\nQuery: {query}")
    return result.stdout


def scalar(datasource, query):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W",
         "-Q", "SET NOCOUNT ON; " + query], capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"sqlcmd failed ({result.returncode}):\n{result.stdout}\n{result.stderr}\nQuery: {query}")
    lines = [line.strip() for line in result.stdout.splitlines() if line.strip()]
    return lines[-1] if lines else ""


def seed(datasource, directory, scam_url):
    query = f"""
        SET NOCOUNT ON;
        INSERT dbo.users (id, username, discriminator, desktop, mobile, premium, premium_type, bot, bio,
            [system], nsfw_allowed, mfa_enabled, created_at, verified, disabled, deleted, flags,
            public_flags, purchased_flags, premium_usage_flags, rights, data, fingerprints, avatar)
        VALUES ({USER_ID}, N'SweepUser', N'0001', 0, 0, 0, 0, 0, N'', 0, 1, 0, SYSUTCDATETIME(), 1, 0, 0,
            0, 0, 0, 0, 0, N'{{}}', N'[]', N'{PRODUCER_AVATAR_HASH}');

        INSERT dbo.channels (id, created_at, name, type, nsfw, flags)
        VALUES ({CHANNEL_ID}, SYSUTCDATETIME(), N'sweep-channel', 0, 0, 0);

        INSERT dbo.messages (id, channel_id, type, embeds, reactions) VALUES
            ({CHANNEL_ID + 10}, {CHANNEL_ID}, 0, N'[]', N'[]'),
            ({CHANNEL_ID + 11}, {CHANNEL_ID}, 0, N'[]', N'[]'),
            ({CHANNEL_ID + 12}, {CHANNEL_ID}, 0, N'[]', N'[]');
        INSERT dbo.message_purges (channel_id) VALUES ({CHANNEL_ID});

        INSERT dbo.sessions (user_id, session_id, client_info, status, client_status, created_at, last_seen)
        VALUES ({USER_ID}, N'sweep-temporary-session', N'{{}}', N'offline', N'{{}}',
            DATEADD(hour, -2, SYSUTCDATETIME()), CONVERT(datetime2(6), '1970-01-01', 126));

        INSERT dbo.rate_limits (id, executor_id, hits, blocked, expires_at)
        VALUES (1, N'sweep', 0, 0, DATEADD(minute, -5, SYSUTCDATETIME()));

        INSERT dbo.rate_windows ([key], executor_id, hits, blocked, expires_at)
        VALUES (N'sweep:rate-window', N'sweep', 0, 0, DATEADD(minute, -5, SYSUTCDATETIME()));

        INSERT dbo.guilds (id, name, features, large, premium_tier, unavailable, welcome_screen,
            widget_enabled, nsfw, channel_ordering, icon)
        VALUES ({GUILD_ID}, N'Sweep Discovery Guild', N'["DISCOVERABLE"]', 0, 0, 0, N'{{}}', 0, 0, N'[]', N'{KEPT_HASH}');
        INSERT dbo.guild_misc_profiles (guild_id, discovery_metadata)
        VALUES ({GUILD_ID}, N'{{"keywords":["sweepkeyword"]}}');

        INSERT dbo.attachment_file_deletes (attachment_id, channel_id, message_id, filename, created_at)
        VALUES ({ATTACHMENT_ID}, {CHANNEL_ID}, NULL, N'{ATTACHMENT_NAME}', DATEADD(minute, -5, SYSUTCDATETIME())),
               ({HELD_ATTACHMENT_ID}, {CHANNEL_ID}, NULL, N'{HELD_NAME}', DATEADD(minute, -5, SYSUTCDATETIME()));
        INSERT dbo.attachment_holds (attachment_id, channel_id, message_id, filename, holder_message_id, holder_report_id)
        VALUES ({HELD_ATTACHMENT_ID}, {CHANNEL_ID}, NULL, N'{HELD_NAME}', NULL, NULL);

        INSERT dbo.image_file_deletes ([path], created_at) VALUES
            (N'avatars/{USER_ID}/{IMAGE_HASH}', DATEADD(minute, -5, SYSUTCDATETIME())),
            (N'icons/{GUILD_ID}/{KEPT_HASH}', DATEADD(minute, -5, SYSUTCDATETIME()));

        INSERT dbo.cloud_attachments (id, upload_filename, user_filename)
        VALUES ({CLOUD_ID}, N'{CHANNEL_ID}/1/1/sweep.bin', N'sweep.bin');

        INSERT dbo.guild_insights_activity (guild_id, day, channel_id, user_id, kinds)
        VALUES ({GUILD_ID}, CAST(DATEADD(day, -200, SYSUTCDATETIME()) as date), {CHANNEL_ID}, {USER_ID}, 1);

        -- Producer sources: a live attachment row and the scam-list address. Deleting/updating
        -- them after the host starts must feed the queues through the upstream-equivalent triggers.
        INSERT dbo.attachments (id, filename, size, content_type, message_id, channel_id)
        VALUES ({PRODUCER_ATTACHMENT_ID}, N'{PRODUCER_ATTACHMENT_NAME}', 5, N'text/plain', NULL, {CHANNEL_ID});

        MERGE dbo.instance_automod_config AS target USING (SELECT 1 AS id) AS source ON target.id = source.id
        WHEN MATCHED THEN UPDATE SET settings = N'{{"ScamList":{{"RemoteListUrl":"{scam_url}","RemoteListRefreshMinutes":15}}}}', updated_at = SYSUTCDATETIME()
        WHEN NOT MATCHED THEN INSERT (id, settings) VALUES (1, N'{{"ScamList":{{"RemoteListUrl":"{scam_url}","RemoteListRefreshMinutes":15}}}}');

        -- A durable announcement whose delivery is held back until the contract takes a table lock.
        INSERT dbo.announcements (id, title, body, audience, sent_by, recipient_count, attachment_count, durable)
        VALUES ({ANNOUNCEMENT_ID}, NULL, N'sweep announcement', 'selected', NULL, 1, 0, 1);
        INSERT dbo.announcement_deliveries (announcement_id, user_id, status, attempts, next_retry_at)
        VALUES ({ANNOUNCEMENT_ID}, {USER_ID}, 'queued', 0, DATEADD(minute, 5, SYSUTCDATETIME()));
    """
    # Pass the batch through -i: Windows command-line quoting mangles the JSON double quotes in -Q.
    seed_path = directory / "seed.sql"
    seed_path.write_text(query, encoding="utf-8")
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-i", str(seed_path)],
        capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"seed failed ({result.returncode}):\n{result.stdout}\n{result.stderr}")

    media = directory / "files"
    files = [
        media / "attachments" / str(CHANNEL_ID) / str(ATTACHMENT_ID) / ATTACHMENT_NAME,
        media / "attachments" / str(CHANNEL_ID) / str(HELD_ATTACHMENT_ID) / HELD_NAME,
        media / "avatars" / str(USER_ID) / IMAGE_HASH,
        media / "icons" / str(GUILD_ID) / KEPT_HASH,
        media / "attachments" / str(CHANNEL_ID) / "1" / "1" / "sweep.bin",
        media / "attachments" / str(CHANNEL_ID) / str(PRODUCER_ATTACHMENT_ID) / PRODUCER_ATTACHMENT_NAME,
        media / "avatars" / str(USER_ID) / PRODUCER_AVATAR_HASH,
        media / "avatars" / str(USER_ID) / NEW_AVATAR_HASH,
    ]
    for file in files:
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(b"sweep")


class _ScamList(BaseHTTPRequestHandler):
    """The remote scam list, served on loopback so the refresh path is exercised end to end."""

    def do_GET(self):
        body = (f"# hosts style\n0.0.0.0 {SCAM_DOMAIN}\n{OFFICIAL_DOMAIN}\n").encode()
        self.send_response(200)
        self.send_header("Content-Type", "text/plain")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *args):
        pass


@contextmanager
def disposable_host(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    stub = ThreadingHTTPServer(("127.0.0.1", 0), _ScamList)
    threading.Thread(target=stub.serve_forever, daemon=True).start()
    scam_url = f"http://127.0.0.1:{stub.server_address[1]}/scams.txt"
    with tempfile.TemporaryDirectory(prefix="spacebar-sweeps-", dir=os.path.realpath(tempfile.gettempdir())) as directory:
        # Python's mkdtemp applies a private DACL (SYSTEM/Administrators/OWNER RIGHTS) that the
        # LocalDB service account cannot traverse; restore the parent's inherited ACL.
        subprocess.run(["icacls", directory, "/inheritance:e"], check=False, capture_output=True)
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                origin = f"http://127.0.0.1:{sock.getsockname()[1]}"
            env = {k: v for k, v in os.environ.items()
                   if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "ASPNETCORE_URLS": origin,
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "STORAGE_PROVIDER": "file",
                "STORAGE_LOCATION": "files",
                # Isolate the sweep assertions from request-rate budgets; RateWindows' own lazy
                # prune is covered by the rate-limit-prune worker's legacy table assertion.
                "Spacebar__Limits__Rate__Enabled": "false",
                # GuildInsights.startRollups runs hourly; shorten it so the contract can see two ticks.
                "Spacebar__Insights__RollupIntervalSeconds": "2",
                "Spacebar__Insights__RollupInitialSeconds": "0",
                # StatusMetrics buckets are five minutes; shorten them so an idle rotation flush is observable.
                "Spacebar__Status__MetricsBucketSeconds": "2",
                "Spacebar__Status__MetricsRotationSeconds": "1",
                # Job leases: shorten the prune cadence and its lease so the row is observable, and
                # let the scam-list stub on loopback through the public-address check.
                "Spacebar__Operations__RateLimitPruneSeconds": "2",
                "Spacebar__Operations__RateLimitPruneInitialSeconds": "0",
                "Spacebar__Operations__JobLeaseSeconds": "2",
                # The scam-list stub is on loopback; the refresh otherwise refuses non-public hosts.
                "Spacebar__Security__allowPrivateNetworkRequests": "true",
                # Announcement deliveries: a 3 s claim renewed every second. The contract holds a
                # table lock long enough for a delivery to outlive its initial lease.
                "Spacebar__Announcements__DeliveryLeaseSeconds": "3",
                "Spacebar__Announcements__DeliveryHeartbeatSeconds": "1",
                "Logging__LogLevel__Microsoft.EntityFrameworkCore": "Warning",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            seed(datasource, Path(directory), scam_url)
            with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(
                    ["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                # A second host on the same database: the job-lease assertions need real contention.
                with socket.socket() as sock2:
                    sock2.bind(("127.0.0.1", 0))
                    origin2 = f"http://127.0.0.1:{sock2.getsockname()[1]}"
                env2 = dict(env, ASPNETCORE_URLS=origin2, Spacebar__PublicOrigin=origin2)
                log2 = tempfile.TemporaryFile(mode="w+")
                server2 = subprocess.Popen(["dotnet", str(dll)], env=env2, cwd=directory, stdout=log2, stderr=log2)
                try:
                    for target, process, handle in ((origin, server, log), (origin2, server2, log2)):
                        deadline = time.monotonic() + 120
                        while True:
                            try:
                                with urlopen(target + "/readyz", timeout=1) as response:
                                    if response.status == 200:
                                        break
                            except (OSError, URLError):
                                pass
                            if process.poll() is not None or time.monotonic() > deadline:
                                handle.seek(0)
                                raise RuntimeError("Native host did not become ready:\n" + handle.read())
                            time.sleep(0.15)
                    yield datasource, Path(directory), origin, origin2
                except BaseException:
                    log.seek(0)
                    print(log.read()[-5000:], file=sys.stderr)
                    raise
                finally:
                    for process in (server2, server):
                        process.terminate()
                        try:
                            process.wait(timeout=10)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
                    log2.close()
        finally:
            stub.shutdown()
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


def run_contract(datasource, directory, origin, origin2):
    checks = 0

    def check(condition, message):
        nonlocal checks
        assert condition, message
        checks += 1

    media = directory / "files"
    unheld = media / "attachments" / str(CHANNEL_ID) / str(ATTACHMENT_ID) / ATTACHMENT_NAME
    held = media / "attachments" / str(CHANNEL_ID) / str(HELD_ATTACHMENT_ID) / HELD_NAME
    image = media / "avatars" / str(USER_ID) / IMAGE_HASH
    kept = media / "icons" / str(GUILD_ID) / KEPT_HASH
    cloud = media / "attachments" / str(CHANNEL_ID) / "1" / "1" / "sweep.bin"

    deadline = time.monotonic() + 75
    while True:
        conditions = {
            "messages": scalar(datasource, f"SELECT COUNT(*) FROM dbo.messages WHERE channel_id={CHANNEL_ID}") == "0",
            "purge_queue": scalar(datasource, f"SELECT COUNT(*) FROM dbo.message_purges WHERE channel_id={CHANNEL_ID}") == "0",
            "temporary_session": scalar(datasource, "SELECT COUNT(*) FROM dbo.sessions WHERE session_id=N'sweep-temporary-session'") == "0",
            "rate_limit": scalar(datasource, "SELECT COUNT(*) FROM dbo.rate_limits WHERE id=1") == "0",
            "rate_window": scalar(datasource, "SELECT COUNT(*) FROM dbo.rate_windows WHERE [key]=N'sweep:rate-window'") == "0",
            "discovery_keyword": scalar(datasource, f"SELECT COUNT(*) FROM dbo.discovery_terms WHERE guild_id={GUILD_ID} AND term=N'sweepkeyword'") == "1",
            "discovery_exact": scalar(datasource, f"SELECT COUNT(*) FROM dbo.discovery_terms WHERE guild_id={GUILD_ID} AND term=N'=sweep discovery guild'") == "1",
            "attachment_queue": scalar(datasource, f"SELECT COUNT(*) FROM dbo.attachment_file_deletes WHERE attachment_id IN ({ATTACHMENT_ID},{HELD_ATTACHMENT_ID})") == "0",
            "image_queue": scalar(datasource, f"SELECT COUNT(*) FROM dbo.image_file_deletes WHERE [path] IN (N'avatars/{USER_ID}/{IMAGE_HASH}',N'icons/{GUILD_ID}/{KEPT_HASH}')") == "0",
            "attachment_file_removed": not unheld.exists(),
            "held_file_kept": held.exists(),
            "image_file_removed": not image.exists(),
            "referenced_image_kept": kept.exists(),
            "cloud_file_removed": not cloud.exists(),
            "cloud_row_kept": scalar(datasource, f"SELECT COUNT(*) FROM dbo.cloud_attachments WHERE id={CLOUD_ID}") == "1",
        }
        if all(conditions.values()):
            break
        if time.monotonic() > deadline:
            print("failed conditions:", {name: value for name, value in conditions.items() if not value})
            raise AssertionError("sweeps did not converge within 75s")
        time.sleep(0.5)

    check(True, "message-purge drained a queued channel")
    check(True, "temporary-sessions pruned the expired session")
    check(True, "rate-limit-prune removed the expired legacy row")
    check(True, "rate-limit-prune removed the expired stored window while rate limits were disabled")
    check(True, "discovery-index wrote keyword and exact terms")
    check(True, "attachment-files removed the unreferenced file and kept the held one")
    check(True, "image-files removed the unreferenced image and kept the referenced one")
    check(True, "cloud-uploads removed the expired file but kept its metadata row")

    # GuildInsights.startRollups: hourly catch-up over the 120-day window and activity prune.
    # The interval is overridden to 2 s, so a second stale row proves the job repeats.
    def await_scalar(query, expected, message, timeout=180):
        limit = time.monotonic() + timeout
        while scalar(datasource, query) != expected:
            assert time.monotonic() < limit, message
            time.sleep(0.5)

    def await_path_gone(path, message, timeout=150):
        limit = time.monotonic() + timeout
        while path.exists():
            assert time.monotonic() < limit, message
            time.sleep(0.5)

    await_scalar("SELECT COUNT(*) FROM dbo.guild_insights_rollups WHERE [day]=CAST(DATEADD(day, -1, SYSUTCDATETIME()) AS date);",
                 "1", "insights rollup did not record the previous day")
    check(True, "insight-rollups caught up the previous day into the rollup ledger")
    await_scalar("SELECT COUNT(*) FROM dbo.guild_insights_activity WHERE day<CAST(DATEADD(day, -120, SYSUTCDATETIME()) AS date);",
                 "0", "insights activity older than 120 days was not pruned")
    check(True, "insight-rollups pruned activity older than 120 days")
    sql(datasource, f"INSERT dbo.guild_insights_activity (guild_id, day, channel_id, user_id, kinds) "
                    f"VALUES ({GUILD_ID}, CAST(DATEADD(day, -201, SYSUTCDATETIME()) AS date), {CHANNEL_ID + 100}, {USER_ID}, 1);")
    await_scalar("SELECT COUNT(*) FROM dbo.guild_insights_activity WHERE day<CAST(DATEADD(day, -120, SYSUTCDATETIME()) AS date);",
                 "0", "insights rollup did not run a second tick")
    check(True, "insight-rollups repeated on its interval")
    # The shipped cadence is 60 minutes; the 2 s override above is native test-only, so assert the
    # default at the source (there is no short-lived runtime path that reveals it).
    rollup_source = (PROJECT.parent / "Spacebar.API" / "Controllers" / "API" / "Guilds" / "GuildThemes.cs").read_text(encoding="utf-8")
    check("Spacebar:Insights:RollupIntervalSeconds" in rollup_source and "?? 3600" in rollup_source,
          "the insight-rollups 60-minute default is not source-visible")

    # statusMetrics.ts startStatusMetrics: one timed request opens a bucket, then the rotation
    # timer must persist it with no later traffic (bucket overridden to 2 s, rotation to 1 s).
    # Only /api routes are timed (recordApiResponseTime is mounted on the API router).
    with urlopen(origin + "/api/v9/gateway", timeout=10) as response:
        response.read()
    limit = time.monotonic() + 30
    while int(scalar(datasource, "SELECT COUNT(*) FROM dbo.api_response_metrics;")) == 0:
        assert time.monotonic() < limit, "status metrics did not flush an idle bucket"
        time.sleep(0.5)
    check(True, "status-metrics flushed a closed bucket with no later traffic")

    # Cross-process job lease (0072_job_leases.sql): the prune worker holds one row and each run
    # advances it. A stale owner/expired lease is taken over by the next tick.
    await_scalar("SELECT COUNT(*) FROM dbo.job_leases WHERE [name]=N'rate-limit-prune';", "1", "no job lease row was written")
    runs_before = int(scalar(datasource, "SELECT runs FROM dbo.job_leases WHERE [name]=N'rate-limit-prune';"))
    time.sleep(4)
    runs_after = int(scalar(datasource, "SELECT runs FROM dbo.job_leases WHERE [name]=N'rate-limit-prune';"))
    # Two hosts tick every 2 s with a 2 s lease: about one run per interval, not two.
    check(1 <= runs_after - runs_before <= 3, f"two hosts double-ran or stalled ({runs_before} -> {runs_after})")
    sql(datasource, "UPDATE dbo.job_leases SET [owner]=N'stale-owner', expires_at=DATEADD(second,-5,SYSUTCDATETIME()) WHERE [name]=N'rate-limit-prune';")
    await_scalar(f"SELECT COUNT(*) FROM dbo.job_leases WHERE [name]=N'rate-limit-prune' AND [owner]<>N'stale-owner' AND runs>{runs_after};",
                 "1", "an expired lease was not taken over")
    check(True, "job lease renews per run and an expired owner is taken over")

    # insight-rollups takes the same lease: two hosts must produce one run per cadence.
    await_scalar("SELECT COUNT(*) FROM dbo.job_leases WHERE [name]=N'insight-rollups';", "1", "no rollup lease row was written")
    rollup_before = int(scalar(datasource, "SELECT runs FROM dbo.job_leases WHERE [name]=N'insight-rollups';"))
    time.sleep(4)
    rollup_after = int(scalar(datasource, "SELECT runs FROM dbo.job_leases WHERE [name]=N'insight-rollups';"))
    check(1 <= rollup_after - rollup_before <= 3, f"two hosts double-ran the rollup or stalled ({rollup_before} -> {rollup_after})")

    # ---- media queue producers -------------------------------------------------
    # The attachment/image queues are fed by triggers (Util/Operations/SweepProducers), not only
    # by this contract's seed. Delete/update a real row and follow the queued path to deletion.
    producer_attachment = media / "attachments" / str(CHANNEL_ID) / str(PRODUCER_ATTACHMENT_ID) / PRODUCER_ATTACHMENT_NAME
    sql(datasource, f"DELETE FROM dbo.attachments WHERE id={PRODUCER_ATTACHMENT_ID};")
    await_scalar(f"SELECT COUNT(*) FROM dbo.attachment_file_deletes WHERE attachment_id={PRODUCER_ATTACHMENT_ID};", "1",
                 "deleting an attachment did not queue its file")
    sql(datasource, f"UPDATE dbo.attachment_file_deletes SET created_at=DATEADD(minute,-5,SYSUTCDATETIME()) WHERE attachment_id={PRODUCER_ATTACHMENT_ID};")
    await_path_gone(producer_attachment, "the queued producer attachment file was not removed")
    check(True, "attachment producer queued a deleted attachment and the sweep removed it")

    producer_avatar = media / "avatars" / str(USER_ID) / PRODUCER_AVATAR_HASH
    kept_avatar = media / "avatars" / str(USER_ID) / NEW_AVATAR_HASH
    sql(datasource, f"UPDATE dbo.users SET avatar=N'{NEW_AVATAR_HASH}' WHERE id={USER_ID};")
    await_scalar(f"SELECT COUNT(*) FROM dbo.image_file_deletes WHERE [path]=N'avatars/{USER_ID}/{PRODUCER_AVATAR_HASH}';", "1",
                 "changing an avatar did not queue the old image")
    sql(datasource, f"UPDATE dbo.image_file_deletes SET created_at=DATEADD(minute,-5,SYSUTCDATETIME()) WHERE [path]=N'avatars/{USER_ID}/{PRODUCER_AVATAR_HASH}';")
    await_path_gone(producer_avatar, "the queued old avatar was not removed")
    check(kept_avatar.exists(), "the current avatar file is kept")
    check(True, "image producer queued a replaced avatar and the sweep removed it")

    # ---- scam-list refresh against the loopback stub ---------------------------
    def scam_list():
        raw = scalar(datasource, "SELECT settings FROM dbo.instance_automod_config WHERE id=1;")
        return (json.loads(raw).get("ScamList") or {}) if raw else {}

    limit = time.monotonic() + 60
    while SCAM_DOMAIN not in (scam_list().get("Domains") or []):
        assert time.monotonic() < limit, f"scam list was not refreshed: {scam_list()}"
        time.sleep(0.5)
    scam = scam_list()
    check(OFFICIAL_DOMAIN not in scam["Domains"], "official brand domains are filtered from the scam list")
    check(bool(scam.get("FetchedAt")) and not scam.get("LastError"), "the scam list recorded a successful fetch")

    # ---- announcement lease renewal under a blocked delivery -------------------
    # Hold a table lock so the DM insert blocks. The claim is renewed every second against a
    # three-second lease, so a second host may not take the row over while the first delivers.
    lock_log = tempfile.TemporaryFile(mode="w+")
    lock = subprocess.Popen(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q",
         "BEGIN TRAN; SELECT TOP (1) 1 FROM dbo.messages WITH (TABLOCKX, HOLDLOCK); WAITFOR DELAY '00:00:22'; ROLLBACK;"],
        stdout=lock_log, stderr=lock_log)
    try:
        try:
            await_scalar("SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type='OBJECT' "
                         "AND resource_associated_entity_id=OBJECT_ID(N'dbo.messages') AND resource_database_id=DB_ID() "
                         "AND request_mode='X' AND request_status='GRANT';",
                         "1", "the message-table lock was not taken", timeout=30)
        except AssertionError:
            lock_log.seek(0)
            print("lock process output:", lock_log.read(), "exited:", lock.poll())
            print("locks on messages:", sql(datasource, "SELECT CONCAT(resource_type,'|',request_mode,'|',request_status,'|',resource_associated_entity_id) FROM sys.dm_tran_locks WHERE resource_database_id=DB_ID();"))
            raise
        sql(datasource, f"UPDATE dbo.announcement_deliveries SET next_retry_at=SYSUTCDATETIME() WHERE announcement_id={ANNOUNCEMENT_ID} AND user_id={USER_ID};")
        await_scalar(f"SELECT COUNT(*) FROM dbo.announcement_deliveries WHERE announcement_id={ANNOUNCEMENT_ID} AND user_id={USER_ID} AND status='delivering';", "1",
                     "the announcement was not claimed")
        token = scalar(datasource, f"SELECT lease_token FROM dbo.announcement_deliveries WHERE announcement_id={ANNOUNCEMENT_ID} AND user_id={USER_ID};")
        attempts = scalar(datasource, f"SELECT attempts FROM dbo.announcement_deliveries WHERE announcement_id={ANNOUNCEMENT_ID} AND user_id={USER_ID};")
        time.sleep(5)  # longer than the 3 s initial lease
        token_after = scalar(datasource, f"SELECT lease_token FROM dbo.announcement_deliveries WHERE announcement_id={ANNOUNCEMENT_ID} AND user_id={USER_ID};")
        attempts_after = scalar(datasource, f"SELECT attempts FROM dbo.announcement_deliveries WHERE announcement_id={ANNOUNCEMENT_ID} AND user_id={USER_ID};")
        alive = scalar(datasource, f"SELECT CASE WHEN next_retry_at > SYSUTCDATETIME() THEN 1 ELSE 0 END FROM dbo.announcement_deliveries WHERE announcement_id={ANNOUNCEMENT_ID} AND user_id={USER_ID};")
        check(token_after == token and attempts_after == attempts,
              f"a second host took over an unexpired, renewed lease ({token} {attempts} -> {token_after} {attempts_after})")
        check(alive == "1", "the heartbeat did not renew the lease")
    finally:
        lock.wait(timeout=60)
    await_scalar(f"SELECT COUNT(*) FROM dbo.announcement_deliveries WHERE announcement_id={ANNOUNCEMENT_ID} AND user_id={USER_ID} AND status='delivered';", "1",
                 "the announcement was not delivered after the lock released", timeout=90)
    check(scalar(datasource, f"SELECT COUNT(*) FROM dbo.announcement_messages WHERE announcement_id={ANNOUNCEMENT_ID};") == "1",
          "the announcement was delivered exactly once")

    print(f"PASS: {checks} background sweep observations")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", required=True)
    args = parser.parse_args()
    with disposable_host(str(Path(args.dll).absolute())) as (datasource, directory, origin, origin2):
        run_contract(datasource, directory, origin, origin2)


if __name__ == "__main__":
    main()
