"""Gateway delivery contract: guild-scoped events, per-receiver audience rules, session-control
closes and the opcode-8 member-request rate limit, against a disposable SQL Server LocalDB
instance plus real WebSocket clients and the real unix event transport.

    python Test/Spacebar.Server/gateway_delivery_contract.py --dll bin/Debug/net11.0/Spacebar.Server.dll

Uses its own disposable "SpacebarCheck<random>" LocalDB instance (same shape as
Test/Spacebar.Server/smoke.py); never touches the user's real database. Requires Windows
sqlcmd/sqllocaldb, a SQL Server 2022+ MSSQLLocalDB instance, and Python's `websockets`
and `cryptography` packages. Unix frames are published with pwsh when it is on PATH;
otherwise `dotnet run` writes the same length-prefixed frames (this Python build has no AF_UNIX).
"""
import argparse
import base64
import contextlib
import json
import os
import shutil
import socket as socket_module
import struct
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec
from websockets.exceptions import ConnectionClosed
from websockets.sync.client import connect

PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
# Register-time rights that make every registered account a guild moderator (all bits), the same
# literal value Gateway/tests/gateway_smoke.py uses.
MODERATOR_RIGHTS = "875069521787905"
# A fixed non-moderator @everyone grant (VIEW_CHANNEL | EMBED_LINKS) so the gated-event assertions
# do not depend on the guild-creation default.
EVERYONE_BITS = "1049600"


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, (json.loads(raw) if raw else None)


def call(origin, method, path, token=None, body=None, expected=200):
    status, result = http(origin, method, path, token, body)
    assert status == expected, (method, path, status, result)
    return result


def device_of(token):
    payload = token.split(".")[1]
    padded = payload + "=" * (-len(payload) % 4)
    return json.loads(base64.urlsafe_b64decode(padded))["did"]


def free_port():
    with socket_module.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


@contextlib.contextmanager
def disposable_database():
    """A fresh SpacebarCheck<random> LocalDB instance with an empty SpacebarTest database (no host)."""
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-delivery-") as directory:
        run("icacls", directory, "/inheritance:e")
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            yield instance, datasource, Path(directory)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


def host_env(datasource, directory, socket_dir, origin, node, key_path):
    env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
    env.update({
        "ASPNETCORE_URLS": origin,
        "Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
        "Spacebar__Auth__PrivateKeyPath": str(key_path),
        # All rights: every registered account is a guild moderator unless narrowed in SQL.
        "Spacebar__register__defaultRights": MODERATOR_RIGHTS,
        "EVENT_TRANSMISSION": "unix",
        "EVENT_SOCKET_PATH": str(socket_dir),
        "Spacebar__SnowflakeNode": node,
        "Spacebar__Limits__Rate__Enabled": "false",
    })
    return env


@contextlib.contextmanager
def serve(dll, env, directory, origin):
    with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
        try:
            deadline = time.monotonic() + 90
            while True:
                try:
                    with urlopen(origin + "/readyz", timeout=1) as resp:
                        if resp.status == 200:
                            break
                except OSError:
                    pass
                if server.poll() is not None or time.monotonic() > deadline:
                    log.seek(0)
                    raise RuntimeError("Native host did not become ready:\n" + log.read())
                time.sleep(0.15)
            yield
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


def sqlcmd(instance, statement):
    # Callers pass the bare SpacebarCheck* instance name. sqlcmd only resolves LocalDB with the
    # (localdb)\ prefix; a bare name waits out the login timeout and reports "Server is not found".
    server = instance if instance.lower().startswith("(localdb)") else "(localdb)\\" + instance
    run("sqlcmd", "-S", server, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-l", "30", "-Q", statement)


def scalar(instance, query):
    server = instance if instance.lower().startswith("(localdb)") else "(localdb)\\" + instance
    result = subprocess.run(["sqlcmd", "-S", server, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W", "-Q", "SET NOCOUNT ON; " + query],
                            capture_output=True, text=True, check=True)
    return result.stdout.strip()


def unix_publish(folder, frames):
    """Send length-prefixed JSON frames to every unix socket in the transport directory."""
    wire = bytearray()
    for obj in frames:
        raw = json.dumps(obj).encode()
        wire.extend(struct.pack(">I", len(raw)) + raw)
    env = dict(os.environ, TEST_EVENT_FRAME=base64.b64encode(wire).decode("ascii"), TEST_EVENT_DIR=str(folder))
    pwsh = shutil.which("pwsh")
    if pwsh:
        script = """$ErrorActionPreference='Stop'; $bytes=[Convert]::FromBase64String($env:TEST_EVENT_FRAME)
foreach ($file in [IO.Directory]::EnumerateFileSystemEntries($env:TEST_EVENT_DIR,'*.sock')) {
  $s=[Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::Unix,[Net.Sockets.SocketType]::Stream,[Net.Sockets.ProtocolType]::Unspecified)
  try { $s.Connect([Net.Sockets.UnixDomainSocketEndPoint]::new($file)); $stream=[Net.Sockets.NetworkStream]::new($s); $stream.Write($bytes); $stream.Dispose() } finally { $s.Dispose() }
}"""
        subprocess.run([pwsh, "-NoProfile", "-NonInteractive", "-Command", script], check=True, env=env)
        return
    publisher = Path(tempfile.gettempdir()) / "spacebar-unix-publish" / "publish.cs"
    publisher.parent.mkdir(exist_ok=True)
    source = """
using System.Net.Sockets;
var dir = Environment.GetEnvironmentVariable("TEST_EVENT_DIR") ?? "";
var frame = Environment.GetEnvironmentVariable("TEST_EVENT_FRAME") ?? "";
var bytes = Convert.FromBase64String(frame);
var files = Directory.EnumerateFileSystemEntries(dir, "*.sock").ToArray();
if (files.Length == 0)
{
    Console.Error.WriteLine("no unix listeners in " + dir);
    Environment.Exit(2);
}
foreach (var file in files)
{
    using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    socket.Connect(new UnixDomainSocketEndPoint(file));
    using var stream = new NetworkStream(socket, ownsSocket: false);
    stream.Write(bytes);
    stream.Flush();
    socket.Shutdown(SocketShutdown.Send);
}
"""
    if not publisher.exists() or publisher.read_text(encoding="utf-8") != source:
        publisher.write_text(source, encoding="utf-8")
    subprocess.run(["dotnet", "run", "--file", str(publisher)], check=True, env=env)


def envelope(name, data, scope, target, guild_id=None, transaction_id=None):
    """One native envelope exactly as ReplicationEnvelope.Read expects it."""
    evt = {"event": name, "data": data}
    if guild_id is not None:
        evt["guild_id"] = guild_id
    elif scope == "recipient":
        # Read accepts a recipient frame only when event.user_id equals spacebar_native.recipient.
        evt["user_id"] = target
    if transaction_id is not None:
        evt["transaction_id"] = transaction_id
    # ReplicationEnvelope.Write emits the JSON key "event". C# "@event" is only the identifier;
    # Read looks up "event" and drops a frame whose payload sits under "@event".
    return {"id": target, "event": evt,
            "spacebar_native": {"v": 1, "source": uuid4().hex, "scope": scope, "recipient": target}}


def guild_frame(name, data, guild_id, transaction_id=None):
    return envelope(name, data, "guild", guild_id, guild_id=guild_id, transaction_id=transaction_id)


def barrier(target_user, tag):
    return envelope("USER_NOTE_UPDATE", {"test_tag": tag}, "recipient", target_user)


class Socket:
    def __init__(self, ws):
        self.ws = ws
        # A real client heartbeats every 30s; this contract can hold a socket open for
        # longer than the gateway's 45s heartbeat timeout, so keep it alive transparently.
        self.last_beat = time.monotonic()
        self.pending_ack = False
        self.beating = True

    def send(self, op, data):
        self.ws.send(json.dumps({"op": op, "d": data}))

    def _beat(self):
        if not self.beating or time.monotonic() - self.last_beat <= 20:
            return
        try:
            self.ws.send(json.dumps({"op": 1, "d": {}}))
        except Exception:
            self.beating = False
            return
        self.last_beat = time.monotonic()
        self.pending_ack = True

    def recv(self, timeout=25):
        self._beat()
        while True:
            frame = json.loads(self.ws.recv(timeout=timeout))
            if self.pending_ack and frame.get("op") == 11:
                self.pending_ack = False
                self._beat()
                continue
            return frame

    def identify(self, token):
        assert self.recv()["op"] == 10
        self.send(2, {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}})
        ready = self.recv()
        assert (ready["t"], ready["s"]) == ("READY", 0), ready
        self.recv()  # READY_SUPPLEMENTAL
        return ready["d"]["session_id"]

    def collect_until(self, tag, seconds=25):
        """Every frame up to and including the socket's own barrier frame."""
        seen = []
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            try:
                item = self.recv(timeout=max(0.5, deadline - time.monotonic()))
            except TimeoutError:
                break
            seen.append(item)
            if isinstance(item.get("d"), dict) and item["d"].get("test_tag") == tag:
                return seen
        raise AssertionError(f"barrier {tag!r} not received; saw {seen}")

    def expect_close(self, code, seconds=20):
        """Read frames until the session-control frame (op 9), then require the close code."""
        self.beating = False
        deadline = time.monotonic() + seconds
        control = False
        while time.monotonic() < deadline:
            try:
                frame = self.recv(timeout=max(0.5, deadline - time.monotonic()))
            except TimeoutError:
                break
            except ConnectionClosed:
                raise AssertionError("socket closed before any session-control frame") from None
            if frame.get("op") == 9:
                control = True
                break
        assert control, "no session-control (op 9) frame arrived"
        try:
            self.recv(timeout=10)
            raise AssertionError("expected a close after the session-control frame")
        except ConnectionClosed as closed:
            assert closed.rcvd is not None and closed.rcvd.code == code, closed.rcvd


def register(origin, label):
    name = "Delivery" + label + uuid4().hex[:8]
    token = call(origin, "POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                 "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})["token"]
    return token, call(origin, "GET", "/auth/whoami", token)["id"]


def run_contract(dll):
    checks = 0

    with disposable_database() as (instance, datasource, directory):
        socket_dir = directory / "ipc"
        socket_dir.mkdir()
        key_path = directory / "instance.pem"
        key_path.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
        origin_a = f"http://127.0.0.1:{free_port()}"
        env_a = host_env(datasource, directory, socket_dir, origin_a, "1", key_path)
        run("dotnet", str(dll), "--migrate", env=env_a, cwd=directory)
        with serve(dll, env_a, directory, origin_a):
            wsurl = origin_a.replace("http:", "ws:") + "/gateway?v=9&encoding=json"

            # ---- population: one moderator owner, one plain member, one non-member. ----
            owner, owner_id = register(origin_a, "Owner")
            member, member_id = register(origin_a, "Member")
            outsider, outsider_id = register(origin_a, "Outsider")
            gid = call(origin_a, "POST", "/guilds", owner, {"name": "delivery-" + uuid4().hex[:6]}, expected=201)["id"]
            # JoinGuild only admits non-owners to a DISCOVERABLE guild (Guilds/GuildMembers.cs:124).
            call(origin_a, "PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
            joined = call(origin_a, "PUT", f"/guilds/{gid}/members/@me", member, expected=200)
            assert joined["id"] == gid, joined
            # Narrow the @everyone role to a fixed non-moderator grant (replication_smoke's literal).
            sqlcmd(instance, f"UPDATE dbo.roles SET permissions='{EVERYONE_BITS}' WHERE id={int(gid)};")
            channel = call(origin_a, "POST", f"/guilds/{gid}/channels", owner, {"name": "read-state", "type": 0}, expected=201)["id"]
            checks += 1
            print("PASS: registered users, one guild, member self-joined, @everyone narrowed to non-moderator bits")

            with connect(wsurl, compression=None) as a, connect(wsurl, compression=None) as m, connect(wsurl, compression=None) as o:
                sa, ma, oa = Socket(a), Socket(m), Socket(o)
                sa.identify(owner)
                ma.identify(member)
                oa.identify(outsider)

                # ---- (1) a raw guild-scoped envelope over the unix transport: the member receives
                # it exactly once (same transaction id twice -> deduped), the non-member never. ----
                tagged = {"guild_id": gid, "user": {"id": member_id}, "test_tag": "guild-scope"}
                unix_publish(socket_dir, [
                    guild_frame("GUILD_MEMBER_UPDATE", tagged, gid, transaction_id="tx-guild-once"),
                    guild_frame("GUILD_MEMBER_UPDATE", tagged, gid, transaction_id="tx-guild-once"),
                    barrier(member_id, "barrier-member"), barrier(owner_id, "barrier-owner"), barrier(outsider_id, "barrier-outsider"),
                ])
                member_frames = ma.collect_until("barrier-member")
                owner_frames = sa.collect_until("barrier-owner")
                outsider_frames = oa.collect_until("barrier-outsider")
                member_updates = [f for f in member_frames if f.get("t") == "GUILD_MEMBER_UPDATE"]
                owner_updates = [f for f in owner_frames if f.get("t") == "GUILD_MEMBER_UPDATE"]
                assert len(member_updates) == 1, ("duplicate transaction delivered twice or event lost", member_frames)
                assert len(owner_updates) == 1, owner_frames
                assert all(f.get("t") != "GUILD_MEMBER_UPDATE" for f in outsider_frames), ("non-member received a guild event", outsider_frames)
                checks += 1
                print("PASS: guild-scoped envelope reached both members exactly once (deduped) and never the non-member")

                # ---- (2) a right-gated guild event: skipped for the member, delivered to the
                # moderator owner, and the session stays alive. ----
                unix_publish(socket_dir, [
                    guild_frame("GUILD_INTEGRATIONS_UPDATE", {"guild_id": gid, "test_tag": "mod-only"}, gid),
                    barrier(member_id, "barrier-gated"), barrier(owner_id, "barrier-gated"),
                ])
                member_gated = ma.collect_until("barrier-gated")
                owner_gated = sa.collect_until("barrier-gated")
                assert [f for f in member_gated if f.get("t") == "GUILD_INTEGRATIONS_UPDATE"] == [], ("right-gated event leaked to a plain member", member_gated)
                assert any(f.get("t") == "GUILD_INTEGRATIONS_UPDATE" for f in owner_gated), owner_gated
                ma.send(1, None)
                assert ma.recv() == {"op": 11, "d": {}}
                checks += 1
                print("PASS: MANAGE_GUILD-gated event withheld from the plain member, sent to the owner; session still alive")

                # ---- (2b) read-state arithmetic on ack: discord-oss ack.ts resets mention_count
                # unless the client marks the channel unread manually, only changes flags when the
                # body carries them, and never touches badge_count. MESSAGE_ACK goes to the caller. --
                def ack_frame(channel_id, seconds=15):
                    deadline = time.monotonic() + seconds
                    while time.monotonic() < deadline:
                        frame = ma.recv(timeout=max(0.5, deadline - time.monotonic()))
                        data = frame.get("d") or {}
                        if frame.get("t") == "MESSAGE_ACK" and str(data.get("channel_id")) == str(channel_id):
                            return data
                    raise AssertionError("no MESSAGE_ACK for the acked channel")

                message = call(origin_a, "POST", f"/channels/{channel}/messages", owner, {"content": "read me"}, expected=200)["id"]
                sqlcmd(instance, f"IF EXISTS (SELECT 1 FROM dbo.read_states WHERE channel_id={int(channel)} AND user_id={int(member_id)}) "
                                 f"UPDATE dbo.read_states SET mention_count=3, badge_count=5, flags=0 WHERE channel_id={int(channel)} AND user_id={int(member_id)}; "
                                 f"ELSE INSERT dbo.read_states(id,user_id,channel_id,last_message_id,mention_count,read_state_type,badge_count,flags) "
                                 f"VALUES(900000000000000010,{int(member_id)},{int(channel)},NULL,3,0,5,0);")
                call(origin_a, "POST", f"/channels/{channel}/messages/{message}/ack", member, {}, expected=200)
                plain_ack = ack_frame(channel)
                assert isinstance(plain_ack.get("version"), int) and plain_ack["version"] > 0 and "manual" not in plain_ack, plain_ack
                assert scalar(instance, f"SELECT mention_count FROM dbo.read_states WHERE channel_id={int(channel)} AND user_id={int(member_id)};") == "0"
                assert scalar(instance, f"SELECT badge_count FROM dbo.read_states WHERE channel_id={int(channel)} AND user_id={int(member_id)};") == "5"
                assert scalar(instance, f"SELECT last_message_id FROM dbo.read_states WHERE channel_id={int(channel)} AND user_id={int(member_id)};") == str(message)
                checks += 1
                print("PASS: a normal ack resets mention_count, advances last_message_id and leaves badge_count alone")

                call(origin_a, "POST", f"/channels/{channel}/messages/{message}/ack", member, {"manual": True, "mention_count": 9, "flags": 2}, expected=200)
                manual_ack = ack_frame(channel)
                assert manual_ack.get("manual") is True and manual_ack.get("mention_count") == 9, manual_ack
                assert scalar(instance, f"SELECT mention_count FROM dbo.read_states WHERE channel_id={int(channel)} AND user_id={int(member_id)};") == "9"
                assert scalar(instance, f"SELECT flags FROM dbo.read_states WHERE channel_id={int(channel)} AND user_id={int(member_id)};") == "2"
                assert scalar(instance, f"SELECT badge_count FROM dbo.read_states WHERE channel_id={int(channel)} AND user_id={int(member_id)};") == "5"
                call(origin_a, "POST", f"/channels/{channel}/messages/{message}/ack", member, {"manual": True, "mention_count": -4}, expected=200)
                clamped = ack_frame(channel)
                assert clamped.get("manual") is True and clamped.get("mention_count") == 0, clamped
                assert scalar(instance, f"SELECT mention_count FROM dbo.read_states WHERE channel_id={int(channel)} AND user_id={int(member_id)};") == "0"
                checks += 1
                print("PASS: a manual ack stores and echoes the supplied mention count (clamped at 0) and updates flags")

            # ---- (3) RATE_LIMITED: two full-list op-8 requests on one socket inside 30s. ----
            with connect(wsurl, compression=None) as mod, connect(wsurl, compression=None) as plain:
                sm, sp = Socket(mod), Socket(plain)
                sm.identify(owner)
                sp.identify(member)
                # Identifying broadcasts the new session's presence to guild co-members; drain
                # those dispatches before asserting on the op-8 replies.
                for sock in (sm, sp):
                    settle = time.monotonic() + 1
                    while time.monotonic() < settle:
                        try:
                            sock.recv(timeout=max(0.05, settle - time.monotonic()))
                        except TimeoutError:
                            break
                sm.send(8, {"guild_id": gid, "query": ""})
                first = sm.recv()
                assert first["t"] == "GUILD_MEMBERS_CHUNK", first
                assert first["d"]["chunk_count"] == 1 and {m["user"]["id"] for m in first["d"]["members"]} == {owner_id, member_id}, first["d"]
                sm.send(8, {"guild_id": gid, "query": ""})
                limited = sm.recv()
                assert limited["t"] == "RATE_LIMITED", limited
                assert limited["d"]["opcode"] == 8 and 0 < limited["d"]["retry_after"] <= 30, limited["d"]
                assert limited["d"]["meta"]["guild_id"] == gid and "nonce" not in limited["d"]["meta"], limited["d"]["meta"]
                sm.send(8, {"guild_id": gid, "query": "", "nonce": "nonce-1"})
                limited_nonce = sm.recv()
                assert limited_nonce["t"] == "RATE_LIMITED" and limited_nonce["d"]["meta"].get("nonce") == "nonce-1", limited_nonce
                # A non-moderator full-list request with no limit gets NO chunk and no error frame,
                # and the session survives it.
                sp.send(8, {"guild_id": gid, "query": ""})
                sp.send(1, None)
                assert sp.recv(timeout=10) == {"op": 11, "d": {}}
                try:
                    stray = sp.recv(timeout=2)
                    assert stray.get("t") not in ("GUILD_MEMBERS_CHUNK", "RATE_LIMITED"), stray
                except TimeoutError:
                    pass
                sp.send(1, None)
                assert sp.recv(timeout=10) == {"op": 11, "d": {}}
                checks += 1
                print("PASS: moderator full-list op 8 twice inside 30s -> chunk then RATE_LIMITED (retry_after/meta/nonce); the non-moderator full-list op 8 returned nothing and kept its session")

            # ---- (4) SB_SESSION_REMOVE from an HTTP session deletion closes the socket on THIS
            # process (the local enqueue path). ----
            victim, victim_id = register(origin_a, "Victim")
            with connect(wsurl, compression=None) as v:
                sv = Socket(v)
                sv.identify(victim)
                call(origin_a, "POST", "/auth/sessions/logout", victim, {"session_ids": [device_of(victim)]}, expected=204)
                sv.expect_close(4006)
            checks += 1
            print("PASS: HTTP session deletion sent SB_SESSION_REMOVE locally and closed the socket with 4006")

        # ---- (5) SB_SESSION_REMOVE via HTTP on process 1 closes the socket of process 2 on the
        # same database, over the shared unix transport. ----
        origin_b = f"http://127.0.0.1:{free_port()}"
        env_b = host_env(datasource, directory, socket_dir, origin_b, "2", key_path)
        with serve(dll, env_a, directory, origin_a), serve(dll, env_b, directory, origin_b):
            remote, remote_id = register(origin_a, "Remote")
            with connect(origin_b.replace("http:", "ws:") + "/gateway?v=9&encoding=json", compression=None) as r:
                sr = Socket(r)
                sr.identify(remote)
                call(origin_a, "POST", "/auth/sessions/logout", remote, {"session_ids": [device_of(remote)]}, expected=204)
                sr.expect_close(4006)
            checks += 1
            print("PASS: SB_SESSION_REMOVE deleted on process 1 closed the identified socket on process 2 (shared EVENT_SOCKET_PATH)")

            # ---- (6) cross-host device locks: two live sockets for the same device on two hosts;
            # closing one must not mark the device offline or revoke the other (the SQL application
            # lock is exclusive only once every host released its shared lease).
            locked, locked_id = register(origin_a, "Locked")
            device = device_of(locked)
            with connect(origin_b.replace("http:", "ws:") + "/gateway?v=9&encoding=json", compression=None) as lb, \
                 connect(origin_a.replace("http:", "ws:") + "/gateway?v=9&encoding=json", compression=None) as la:
                sb, sa = Socket(lb), Socket(la)
                sb.identify(locked)
                sa.identify(locked)
                sa.ws.close()
                time.sleep(2)
                sb.send(1, None)
                # Dispatches may be queued ahead of the heartbeat ack; the surviving socket is
                # disturbed only if it closes or never acks.
                deadline = time.monotonic() + 10
                while True:
                    frame = sb.recv(timeout=max(0.5, deadline - time.monotonic()))
                    if frame.get("op") == 11:
                        assert frame == {"op": 11, "d": {}}, frame
                        break
                    assert time.monotonic() < deadline, frame
                query = subprocess.run(
                    ["sqlcmd", "-S", "(localdb)\\" + instance, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-Q",
                     f"SET NOCOUNT ON; SELECT status FROM dbo.sessions WHERE user_id={int(locked_id)} AND session_id=N'{device}';"],
                    capture_output=True, text=True, check=True)
                assert query.stdout.strip() != "offline", query.stdout
            checks += 1
            print("PASS: closing a socket on host 1 did not mark the same device offline while host 2 still held it")

    print(f"PASS: gateway_delivery_contract completed {checks} checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    run_contract(args.dll.resolve(strict=True))