"""Native broker contract: cross-host gateway fan-out without RabbitMQ.

Starts the in-repo Spacebar.Broker on a random loopback port, two API hosts on one disposable
SpacebarCheck LocalDB catalog with EventTransmission__Mode=native, and asserts:

  - a message created through host A reaches a gateway socket on host B (MESSAGE_CREATE)
  - broker auth: bad/missing token rejected when a token is configured; loopback works without one
  - legacy topic isolation and TTL expiry at the broker protocol level
  - broker restart: the API links reconnect and delivery resumes

    python Test/Spacebar.Server/contracts/native_broker_contract.py --dll <Spacebar.Server.dll> --broker-dll <Spacebar.Broker.dll>

Uses its own disposable "SpacebarCheck<random>" LocalDB instance. Never touches a real database.
"""
import argparse
import json
import os
import socket as socket_module
import struct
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
from websockets.exceptions import ConnectionClosed, InvalidStatus
from websockets.sync.client import connect

PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
BROKER = Path(__file__).resolve().parents[3] / "Spacebar.Broker"
MODERATOR_RIGHTS = "875069521787905"

OP_SUBSCRIBE, OP_SUBSCRIBED, OP_PUBLISH, OP_EVENT, OP_PING, OP_PONG, OP_ERROR = range(1, 8)


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def free_port():
    with socket_module.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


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
        return response.status, (json.loads(raw) if raw else None)


def call(origin, method, path, token=None, body=None, expected=200):
    status, result = http(origin, method, path, token, body)
    assert status == expected, (method, path, status, result)
    return result


@contextmanager
def disposable_database():
    """A fresh SpacebarCheck<random> LocalDB instance with an empty SpacebarTest database."""
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-broker-") as directory:
        # Python's private DACL hides TemporaryDirectory from LocalDB's service account.
        subprocess.run(["icacls", directory, "/inheritance:e"], check=False, capture_output=True)
        run("sqllocaldb", "create", instance, "-s")
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            yield instance, datasource, Path(directory)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            subprocess.run(["sqllocaldb", "delete", instance], check=False)


class BrokerProcess:
    """One Spacebar.Broker process on a fixed loopback port."""

    def __init__(self, dll, port, token=None, directory=None):
        self.dll = Path(dll)
        self.port = port
        self.token = token
        self.directory = Path(directory or tempfile.gettempdir())
        self.proc = None
        self.log = None

    @property
    def origin(self):
        return f"http://127.0.0.1:{self.port}"

    @property
    def events(self):
        return f"ws://127.0.0.1:{self.port}/events"

    def start(self):
        env = {k: v for k, v in os.environ.items() if k.lower() != "spacebar_broker_token"}
        if self.token:
            env["SPACEBAR_BROKER_TOKEN"] = self.token
        self.log = tempfile.TemporaryFile(mode="w+")
        self.proc = subprocess.Popen(["dotnet", str(self.dll), "--urls", self.origin], env=env,
                                    cwd=self.directory, stdout=self.log, stderr=self.log)
        deadline = time.monotonic() + 60
        while True:
            try:
                with urlopen(self.origin + "/healthz", timeout=1) as response:
                    if response.status == 200:
                        return self
            except (URLError, OSError):
                pass
            if self.proc.poll() is not None or time.monotonic() > deadline:
                self.log.seek(0)
                raise RuntimeError("Broker did not become ready:\n" + self.log.read())
            time.sleep(0.1)

    def stop(self):
        if self.proc is None:
            return
        self.proc.terminate()
        try:
            self.proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait()
        self.proc = None

    def restart(self):
        self.stop()
        time.sleep(0.2)
        return self.start()

    def stats(self, token=None):
        request = Request(self.origin + "/stats")
        if token:
            request.add_header("Authorization", "Bearer " + token)
        with urlopen(request, timeout=10) as response:
            return json.loads(response.read())


def host_env(datasource, directory, origin, node, key_path, broker_url, token):
    env = {k: v for k, v in os.environ.items()
           if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission", "spacebar_broker_token"))}
    env.update({
        "ASPNETCORE_URLS": origin,
        "Spacebar__PublicOrigin": origin,
        "Spacebar__General__ServerName": "localhost",
        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
        "Spacebar__Auth__PrivateKeyPath": str(key_path),
        "Spacebar__register__defaultRights": MODERATOR_RIGHTS,
        "Spacebar__SnowflakeNode": node,
        "Spacebar__Limits__Rate__Enabled": "false",
        "EventTransmission__Mode": "native",
        "EventTransmission__BrokerUrl": broker_url,
        "EventTransmission__Token": token,
    })
    return env


@contextmanager
def serve(dll, env, directory, origin):
    with tempfile.TemporaryFile(mode="w+") as log, subprocess.Popen(
            ["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
        try:
            deadline = time.monotonic() + 90
            while True:
                try:
                    with urlopen(origin + "/readyz", timeout=1) as response:
                        if response.status == 200:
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
            print(log.read()[-8000:], file=sys.stderr)
            raise
        finally:
            server.terminate()
            try:
                server.wait(timeout=15)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()


# --- broker wire helpers -------------------------------------------------------------------

def encode_topics(op, topics):
    body = bytearray([op]) + struct.pack(">H", len(topics))
    for topic in topics:
        raw = topic.encode()
        body += struct.pack(">H", len(raw)) + raw
    return bytes(body)


def encode_publish(topic, payload, ttl=0):
    raw = topic.encode()
    return b"".join([bytes([OP_PUBLISH]), struct.pack(">H", len(raw)), raw,
                     struct.pack(">I", ttl), struct.pack(">I", len(payload)), payload])


def decode(frame):
    op = frame[0]
    cursor = 1
    if op in (OP_SUBSCRIBE, OP_SUBSCRIBED):
        (count,) = struct.unpack_from(">H", frame, cursor); cursor += 2
        topics = []
        for _ in range(count):
            (length,) = struct.unpack_from(">H", frame, cursor); cursor += 2
            topics.append(frame[cursor:cursor + length].decode()); cursor += length
        return op, topics
    if op in (OP_PUBLISH, OP_EVENT):
        (length,) = struct.unpack_from(">H", frame, cursor); cursor += 2
        topic = frame[cursor:cursor + length].decode(); cursor += length
        ttl = None
        if op == OP_PUBLISH:
            (ttl,) = struct.unpack_from(">I", frame, cursor); cursor += 4
        (length,) = struct.unpack_from(">I", frame, cursor); cursor += 4
        return op, topic, ttl, frame[cursor:cursor + length]
    if op == OP_ERROR:
        (length,) = struct.unpack_from(">H", frame, cursor); cursor += 2
        return op, frame[cursor:cursor + length].decode()
    return (op,)


def broker_socket(url, token=None):
    headers = {"Authorization": "Bearer " + token} if token else None
    return connect(url, additional_headers=headers, max_size=None, compression=None)


def subscribe(ws, topics):
    ws.send(encode_topics(OP_SUBSCRIBE, topics))
    op, effective = decode(ws.recv())
    assert op == OP_SUBSCRIBED, (op, effective)
    return effective


def expect_rejected(url, token=None):
    try:
        ws = broker_socket(url, token)
    except InvalidStatus as error:
        assert error.response.status_code == 401, error.response.status_code
        return
    ws.close()
    raise AssertionError("broker accepted an unauthorized connection")


# --- gateway helpers -----------------------------------------------------------------------

class Socket:
    def __init__(self, ws):
        self.ws = ws

    def send(self, op, data):
        self.ws.send(json.dumps({"op": op, "d": data}))

    def recv(self, timeout=30):
        return json.loads(self.ws.recv(timeout=timeout))

    def identify(self, token):
        assert self.recv()["op"] == 10
        self.send(2, {"token": token, "capabilities": 0, "presence": {"status": "online", "activities": []}})
        ready = self.recv()
        assert (ready["t"], ready["s"]) == ("READY", 0), ready
        self.recv()  # READY_SUPPLEMENTAL
        return ready["d"]["session_id"]


def register(origin, label):
    name = "Broker" + label + uuid4().hex[:8]
    token = call(origin, "POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                 "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})["token"]
    return token, call(origin, "GET", "/auth/whoami", token)["id"]


def wait_for(predicate, seconds, label):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.2)
    raise AssertionError("timed out waiting for " + label)


def run_contract(dll, broker_dll):
    checks = 0
    broker_dll = Path(broker_dll).absolute()
    if not broker_dll.is_file():
        raise FileNotFoundError(broker_dll)

    with disposable_database() as (instance, datasource, directory):
        key_path = directory / "instance.pem"
        key_path.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
        origin_a = f"http://127.0.0.1:{free_port()}"
        origin_b = f"http://127.0.0.1:{free_port()}"
        token = "broker-" + uuid4().hex
        broker = BrokerProcess(broker_dll, free_port(), token, directory).start()
        env_a = host_env(datasource, directory, origin_a, "1", key_path, broker.events, token)
        env_b = host_env(datasource, directory, origin_b, "2", key_path, broker.events, token)
        try:
            run("dotnet", str(dll), "--migrate", env=env_a, cwd=directory)
            with serve(dll, env_a, directory, origin_a), serve(dll, env_b, directory, origin_b):
                owner, owner_id = register(origin_a, "Owner")
                member, member_id = register(origin_a, "Member")
                gid = call(origin_a, "POST", "/guilds", owner, {"name": "broker-" + uuid4().hex[:6]}, expected=201)["id"]
                call(origin_a, "PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
                call(origin_a, "PUT", f"/guilds/{gid}/members/@me", member, expected=200)
                channel = call(origin_a, "POST", f"/guilds/{gid}/channels", owner, {"name": "fanout", "type": 0}, expected=201)["id"]
                checks += 1
                print("PASS: registered users and one guild/channel across two hosts sharing the broker")

                ws_a = connect(origin_a.replace("http:", "ws:") + "/gateway?v=9&encoding=json", compression=None)
                ws_b = connect(origin_b.replace("http:", "ws:") + "/gateway?v=9&encoding=json", compression=None)
                try:
                    sa, sb = Socket(ws_a), Socket(ws_b)
                    sa.identify(owner)
                    sb.identify(member)

                    # Cross-host fan-out: the message is committed on host A, the socket lives on host B.
                    message = call(origin_a, "POST", f"/channels/{channel}/messages", owner, {"content": "native broker"}, expected=200)
                    deadline = time.monotonic() + 30
                    created = None
                    while time.monotonic() < deadline:
                        frame = sb.recv(timeout=max(0.5, deadline - time.monotonic()))
                        if frame.get("t") == "MESSAGE_CREATE" and str((frame.get("d") or {}).get("id")) == str(message["id"]):
                            created = frame
                            break
                    assert created is not None, "host B never received MESSAGE_CREATE"
                    checks += 1
                    print("PASS: MESSAGE_CREATE created on host A reached the gateway socket on host B")

                    # Auth: token required on /events, but /stats still accepts loopback.
                    expect_rejected(broker.events)
                    expect_rejected(broker.events, "wrong-" + token)
                    good = broker_socket(broker.events, token)
                    subscribe(good, ["-"])
                    good.close()
                    stats = broker.stats()
                    assert stats["status"] == "ok" and stats["clients"] >= 2, stats
                    checks += 1
                    print("PASS: /events rejects missing and wrong tokens; loopback /stats works and reports both hosts")

                    # No token configured: loopback is accepted.
                    open_broker = BrokerProcess(broker_dll, free_port(), None, directory).start()
                    try:
                        anonymous = broker_socket(open_broker.events)
                        subscribe(anonymous, ["-"])
                        anonymous.close()
                        checks += 1
                        print("PASS: a tokenless broker accepts loopback clients")
                    finally:
                        open_broker.stop()

                    # Legacy topic isolation + TTL expiry at the wire protocol.
                    first = broker_socket(broker.events, token)
                    second = broker_socket(broker.events, token)
                    try:
                        subscribe(first, ["guild-1"])
                        subscribe(second, ["guild-2"])
                        first.send(encode_publish("guild-1", b"only-first"))
                        op, topic, ttl, payload = decode(first.recv(timeout=10))
                        assert (op, topic, payload) == (OP_EVENT, "guild-1", b"only-first"), (op, topic, payload)
                        try:
                            second.recv(timeout=1)
                            raise AssertionError("a guild-2 subscriber received a guild-1 event")
                        except TimeoutError:
                            pass
                        checks += 1
                        print("PASS: a guild-id topic is delivered only to the host subscribed to it")

                        # Park the send loop behind a 48 MiB backlog that the client does not read,
                        # then publish a 1 ms TTL event and a durable marker. The send loop drops the
                        # stale event before the marker.
                        big = b"x" * (512 * 1024)
                        for _ in range(96):
                            first.send(encode_publish("guild-1", big))
                        time.sleep(0.4)
                        first.send(encode_publish("guild-1", b"expire-me", ttl=1))
                        time.sleep(0.2)
                        first.send(encode_publish("guild-1", b"marker"))
                        saw_marker = False
                        while not saw_marker:
                            op, topic, ttl, payload = decode(first.recv(timeout=30))
                            if op != OP_EVENT:
                                continue
                            assert payload != b"expire-me", "an expired event was delivered"
                            saw_marker = payload == b"marker"
                        checks += 1
                        print("PASS: a TTL-expired event is dropped while a later durable event is delivered")
                    finally:
                        first.close()
                        second.close()

                    # Broker restart: the API links reconnect and a new socket receives again.
                    broker.restart()
                    wait_for(lambda: broker.stats(token)["clients"] >= 2, 60, "both API hosts to reconnect")
                    checks += 1
                    print("PASS: both API hosts reconnected to the restarted broker")

                    ws_b2 = connect(origin_b.replace("http:", "ws:") + "/gateway?v=9&encoding=json", compression=None)
                    try:
                        sb2 = Socket(ws_b2)
                        sb2.identify(member)
                        message2 = call(origin_a, "POST", f"/channels/{channel}/messages", owner, {"content": "after restart"}, expected=200)
                        deadline = time.monotonic() + 30
                        while time.monotonic() < deadline:
                            frame = sb2.recv(timeout=max(0.5, deadline - time.monotonic()))
                            if frame.get("t") == "MESSAGE_CREATE" and str((frame.get("d") or {}).get("id")) == str(message2["id"]):
                                break
                        else:
                            raise AssertionError("delivery did not resume after the broker restart")
                        checks += 1
                        print("PASS: delivery resumed after the broker restart")
                    finally:
                        ws_b2.close()
                finally:
                    ws_a.close()
                    ws_b.close()
        finally:
            broker.stop()

    print(f"PASS: native_broker_contract completed {checks} checks")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    parser.add_argument("--broker-dll", type=Path, default=BROKER / "bin/Debug/net11.0/Spacebar.Broker.dll")
    args = parser.parse_args()
    run_contract(args.dll.resolve(strict=True), args.broker_dll.resolve(strict=True))
