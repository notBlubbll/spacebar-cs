"""Disposable SpacebarCheck LocalDB plus a loopback host for contract scripts.

Creates a fresh instance named SpacebarCheck<random>, migrates an empty SpacebarTest database,
starts the already-built server DLL on a free loopback port, and deletes the instance on the
way out. Never accepts a caller-supplied database name and never touches a real database.

    with disposable_host(dll) as (origin, datasource):
        run_contract(origin, datasource)
"""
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

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec

# .absolute() (not .resolve()): a mapped drive must stay a drive letter. dotnet loads an assembly
# from the drive letter but not from the equivalent UNC path.
PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"


def sql(datasource, query):
    """Run one batch against the disposable SpacebarTest database, retrying a LocalDB name-resolution miss."""
    _sqlcmd(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-l", "60", "-Q", query])


def _sqlcmd(args, attempts=4):
    """LocalDB name resolution occasionally fails for a second right after the instance starts."""
    last = None
    for attempt in range(attempts):
        last = subprocess.run(args, capture_output=True, text=True)
        if last.returncode == 0:
            return last
        blob = ((last.stdout or "") + "\n" + (last.stderr or "")).lower()
        transient = any(phrase in blob for phrase in (
            "server is not found", "not found or not accessible", "error locating server",
            "network-related or instance-specific", "login timeout expired", "wait operation timed out"))
        if not transient or attempt + 1 == attempts:
            raise RuntimeError(f"sqlcmd failed ({last.returncode}):\n{last.stdout}\n{last.stderr}")
        time.sleep(1.5 * (attempt + 1))
    raise RuntimeError(f"sqlcmd failed:\n{last.stdout if last else ''}\n{last.stderr if last else ''}")


@contextmanager
def disposable_host(dll, *, prefix="spacebar-contract-", extra_env=None):
    """Yield (origin, datasource) for a migrated SpacebarCheck<random> instance and a live host.

    extra_env adds or overrides environment entries for this host only, e.g. a rate-limit
    configuration a contract needs without changing the shared defaults."""
    dll = Path(dll).absolute()
    if not dll.is_file():
        raise FileNotFoundError(dll)
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix=prefix) as directory:
        # Python's private DACL hides TemporaryDirectory from LocalDB's service account.
        subprocess.run(["icacls", directory, "/inheritance:e"], check=False, capture_output=True)
        account = os.environ.get("USERDOMAIN", "") + "\\" + os.environ.get("USERNAME", "")
        subprocess.run(["icacls", directory, "/grant", account + ":(OI)(CI)F", "*S-1-5-32-544:(OI)(CI)F"],
                       check=False, capture_output=True)
        subprocess.run(["sqllocaldb", "create", instance, "-s"], check=True)
        # Wait until the instance actually accepts a connection before creating the database.
        for _ in range(60):
            probe = subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-l", "5", "-Q", "SELECT 1;"],
                                   capture_output=True, text=True)
            if probe.returncode == 0:
                break
            time.sleep(0.5)
        try:
            path = str(Path(directory)).replace("'", "''")
            _sqlcmd(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-l", "60", "-Q",
                     f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                     f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');"])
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
                # Otherwise the first guild this process creates becomes the instance auto-join target.
                "Spacebar__guild__autoJoin__enabled": "false",
                # Register is otherwise capped at two successes per twelve hours.
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            env.update(extra_env or {})
            subprocess.run(["dotnet", str(dll), "--migrate"], check=True, env=env, cwd=directory)
            with open(Path(directory) / "server.log", mode="w+") as log, subprocess.Popen(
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
                            raise RuntimeError("Native host did not become ready:\n" + log.read())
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
            deleted = subprocess.run(["sqllocaldb", "delete", instance], capture_output=True, text=True)
            if deleted.returncode != 0:
                time.sleep(1)
                subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
                subprocess.run(["sqllocaldb", "delete", instance], check=False)
