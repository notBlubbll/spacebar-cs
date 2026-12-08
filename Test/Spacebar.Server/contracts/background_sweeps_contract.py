"""Contract for the seven discord-oss background sweeps.

Covers the workers ported from workers/api/src/jobs.ts at e9d908f3:
  message-purge, rate-limit-prune, attachment-files, image-files,
  temporary-sessions, cloud-uploads and discovery-index.

Uses a disposable ZircordCheck<random> LocalDB instance only. Rows and MediaStore files are seeded
after --migrate and before the host starts, so the workers' first tick sees them without racing the
five-to-fifteen-second initial delay. Run after a successful build:
    python Test/Spacebar.Server/background_sweeps_contract.py --dll Server/Spacebar.Server/bin/Debug/net11.0/Spacebar.Server.dll
"""
import argparse
import os
import socket
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.error import URLError
from urllib.request import urlopen
from uuid import uuid4

PROJECT = Path(__file__).absolute().parents[3] / "Server" / "Spacebar.Server"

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


def seed(datasource, directory):
    query = f"""
        SET NOCOUNT ON;
        INSERT dbo.users (id, username, discriminator, desktop, mobile, premium, premium_type, bot, bio,
            [system], nsfw_allowed, mfa_enabled, created_at, verified, disabled, deleted, flags,
            public_flags, purchased_flags, premium_usage_flags, rights, data, fingerprints)
        VALUES ({USER_ID}, N'SweepUser', N'0001', 0, 0, 0, 0, 0, N'', 0, 1, 0, SYSUTCDATETIME(), 1, 0, 0,
            0, 0, 0, 0, 0, N'{{}}', N'[]');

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
    ]
    for file in files:
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(b"sweep")


@contextmanager
def disposable_host(dll):
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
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
                "Logging__LogLevel__Microsoft.EntityFrameworkCore": "Warning",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            seed(datasource, Path(directory))
            with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(
                    ["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                try:
                    deadline = time.monotonic() + 120
                    while True:
                        try:
                            with urlopen(origin + "/readyz", timeout=1) as response:
                                if response.status == 200:
                                    break
                        except (OSError, URLError):
                            pass
                        if server.poll() is not None or time.monotonic() > deadline:
                            log.seek(0)
                            raise RuntimeError("Native host did not become ready:\n" + log.read())
                        time.sleep(0.15)
                    yield datasource, Path(directory)
                except BaseException:
                    log.seek(0)
                    print(log.read()[-5000:], file=sys.stderr)
                    raise
                finally:
                    server.terminate()
                    try:
                        server.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        server.kill()
                        server.wait()
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


def run_contract(datasource, directory):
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
    check(True, "discovery-index wrote keyword and exact terms")
    check(True, "attachment-files removed the unreferenced file and kept the held one")
    check(True, "image-files removed the unreferenced image and kept the referenced one")
    check(True, "cloud-uploads removed the expired file but kept its metadata row")
    print(f"PASS: {checks} background sweep observations")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", required=True)
    args = parser.parse_args()
    with disposable_host(str(Path(args.dll).absolute())) as (datasource, directory):
        run_contract(datasource, directory)


if __name__ == "__main__":
    main()
