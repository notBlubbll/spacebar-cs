"""Real-HTTP EF/ambient-transaction regression on an owned disposable LocalDB.

Never accepts a connection string or an existing database. Host logs and SQL DMV
snapshots are retained on failure as well as success; only this test's randomly
named LocalDB instance is stopped/deleted. Uses the normal smoke HTTP helpers.
"""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import URLError
from urllib.request import urlopen
from uuid import uuid4

import smoke
from smoke import PROJECT, http, run


DMV = """
SET NOCOUNT ON;
SELECT SYSDATETIMEOFFSET() captured_at, @@VERSION sql_version;
SELECT s.session_id,s.status,s.program_name,s.host_process_id,s.open_transaction_count,
       s.transaction_isolation_level,r.status request_status,r.command,r.wait_type,
       r.wait_time,r.blocking_session_id,r.wait_resource,r.total_elapsed_time,
       DB_NAME(COALESCE(r.database_id,s.database_id)) database_name,t.text sql_text
FROM sys.dm_exec_sessions s
LEFT JOIN sys.dm_exec_requests r ON r.session_id=s.session_id
OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) t
WHERE s.is_user_process=1 AND s.session_id<>@@SPID ORDER BY s.session_id;
SELECT st.session_id,st.transaction_id,st.is_user_transaction,st.is_local,
       st.is_enlisted,at.transaction_type,at.transaction_state,
       at.transaction_begin_time
FROM sys.dm_tran_session_transactions st
JOIN sys.dm_tran_active_transactions at ON at.transaction_id=st.transaction_id;
SELECT l.request_session_id,l.resource_type,l.resource_description,
       l.request_mode,l.request_status,l.request_owner_type,
       OBJECT_NAME(p.object_id,DB_ID()) object_name
FROM sys.dm_tran_locks l
LEFT JOIN sys.partitions p ON p.hobt_id=l.resource_associated_entity_id
WHERE l.resource_database_id=DB_ID() ORDER BY l.request_session_id,l.resource_type;
"""


def snapshot(datasource, artifacts, label):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C",
                             "-I", "-b", "-w", "65535", "-Q", DMV],
                            text=True, capture_output=True, timeout=15)
    (artifacts / (label + ".sql.txt")).write_text(result.stdout + result.stderr, encoding="utf-8")
    assert result.returncode == 0, result.stderr or result.stdout


@contextmanager
def logged_server(dll, env, directory, origin, logfile):
    with logfile.open("wb") as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env,
                                   cwd=directory, stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 60
            while process.poll() is None and time.monotonic() < deadline:
                try:
                    if http(origin, "/readyz") == (200, b"OK"):
                        break
                except (URLError, TimeoutError, OSError):
                    pass
                time.sleep(0.15)
            else:
                raise RuntimeError("Native host failed startup; see " + str(logfile))
            yield process
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def regression(dll, artifacts, request_timeout=8, stack_tool=None):
    artifacts.mkdir(parents=True, exist_ok=False)
    (artifacts / "host-build.json").write_text(json.dumps({
        "dll": str(dll), "sha256": hashlib.sha256(dll.read_bytes()).hexdigest(),
        "mtime": dll.stat().st_mtime, "request_timeout_seconds": request_timeout,
    }, indent=2), encoding="utf-8")
    instance = "ZircordEfRegression" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    results = []
    with tempfile.TemporaryDirectory(prefix="spacebar-ef-regression-") as directory:
        run("sqllocaldb", "create", instance, "-s")
        try:
            escaped = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{escaped}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{escaped}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                origin = f"http://127.0.0.1:{sock.getsockname()[1]}"
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(
                ("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                        "Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command": "Information"})
            key = Path(directory) / "test-jwt.key"
            run("openssl", "ecparam", "-name", "secp521r1", "-genkey", "-noout", "-out", str(key))
            env["Spacebar__Auth__PrivateKeyPath"] = str(key)
            with (artifacts / "migrate.log").open("wb") as log:
                run("dotnet", str(dll), "--migrate", env=env, cwd=directory,
                    stdout=log, stderr=subprocess.STDOUT)

            def call(method, path, token=None, body=None, expected=200, observe=False):
                started = time.monotonic()
                try:
                    if observe:
                        with ThreadPoolExecutor(max_workers=1) as pool:
                            pending = pool.submit(http, origin, path, method, body,
                                                  {"Authorization": token} if token else {})
                            for delay in (1, 2, 3):
                                if pending.done():
                                    break
                                time.sleep(delay)
                                snapshot(datasource, artifacts, f"{len(results):02d}-{method}-{delay}s")
                                if stack_tool and not pending.done():
                                    stack = subprocess.run([str(stack_tool), "report", "-p", str(process.pid)],
                                                           text=True, capture_output=True, timeout=30)
                                    (artifacts / f"{len(results):02d}-{delay}s.stack.txt").write_text(
                                        stack.stdout + stack.stderr, encoding="utf-8")
                            status, result = pending.result()
                    else:
                        status, result = http(origin, path, method, body,
                                              {"Authorization": token} if token else {})
                    results.append({"method": method, "path": path, "status": status,
                                    "elapsed": round(time.monotonic() - started, 3)})
                    assert status == expected, (method, path, status, result)
                    return result
                except Exception as error:
                    results.append({"method": method, "path": path, "error": str(error),
                                    "elapsed": round(time.monotonic() - started, 3)})
                    snapshot(datasource, artifacts, "failure")
                    raise
                finally:
                    (artifacts / "requests.json").write_text(json.dumps(results, indent=2), encoding="utf-8")

            def register(name):
                token = call("POST", "/api/v9/auth/register", body={"username": name,
                             "email": name + "@example.org", "password": "Check!" + uuid4().hex,
                             "date_of_birth": "1995-01-01", "consent": True})["token"]
                return token, call("GET", "/api/v9/auth/whoami", token)["id"]

            with http_timeout(request_timeout), logged_server(dll, env, directory, origin, artifacts / "host.log") as process:
                alice, aid = register("AliceEfRegression")
                bob, bid = register("BobEfRegression")
                dm = call("POST", "/api/v9/users/@me/channels", alice,
                          {"recipients": [bid]}, observe=True)["id"]
                assert call("POST", "/api/v9/users/@me/channels", bob,
                            {"recipients": [aid]}, observe=True)["id"] == dm
                messages = f"/api/v9/channels/{dm}/messages"
                sent = call("POST", messages, alice, {"content": "EF transaction round trip"}, observe=True)
                assert call("GET", messages + "/" + sent["id"], bob)["content"] == "EF transaction round trip"
                assert call("GET", messages, bob)[0]["id"] == sent["id"]
                snapshot(datasource, artifacts, "success")
                counts = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C",
                                         "-I", "-b", "-Q", "SET NOCOUNT ON; "
                                         "IF (SELECT COUNT_BIG(*) FROM dbo.channels WHERE type=1 AND guild_id IS NULL)<>1 "
                                         "THROW 51000,'DM set lock/deduplication regression',1; "
                                         "IF (SELECT COUNT_BIG(*) FROM dbo.recipients)<>2 "
                                         "THROW 51000,'EF recipients failed to commit atomically',1; "
                                         "IF (SELECT COUNT_BIG(*) FROM dbo.messages)<>1 "
                                         "THROW 51000,'Message failed to commit',1;"],
                                        text=True, capture_output=True, timeout=15)
                (artifacts / "committed-counts.sql.txt").write_text(counts.stdout + counts.stderr, encoding="utf-8")
                assert counts.returncode == 0, counts.stdout + counts.stderr
            with http_timeout(request_timeout), logged_server(dll, env, directory, origin, artifacts / "restart.log"):
                assert call("GET", messages + "/" + sent["id"], bob)["content"] == "EF transaction round trip"
            print(f"PASS: DM create/reopen, raw+EF write transaction, persisted messages/restart; artifacts: {artifacts}")
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


@contextmanager
def http_timeout(seconds):
    # Keep smoke.http's exact serialization/status logic. An extended timeout is
    # diagnostic-only; normal regression runs retain its eight-second bound.
    original = smoke.urlopen
    smoke.urlopen = lambda request, timeout=8: urlopen(request, timeout=seconds)
    try:
        yield
    finally:
        smoke.urlopen = original


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    parser.add_argument("--artifacts", type=Path, default=PROJECT.parents[1] / ".opencode-findings" /
                        ("ef-runtime-" + time.strftime("%Y%m%d-%H%M%S") + "-" + uuid4().hex[:6]))
    parser.add_argument("--request-timeout", type=float, default=8)
    parser.add_argument("--stack-tool", type=Path)
    args = parser.parse_args()
    regression(args.dll.resolve(strict=True), args.artifacts.resolve(), args.request_timeout, args.stack_tool)
