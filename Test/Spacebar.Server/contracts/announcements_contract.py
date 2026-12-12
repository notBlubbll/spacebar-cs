"""Announcement attachment/spool contract for a disposable SQL Server LocalDB instance.

Covers the admin announcement multipart surface (discord-oss e9d908f3
src/api/routes/admin/announcements/index.ts multer upload, src/api/util/utility/announcementDelivery.ts
spool/deliver) on this port:

  POST   /api/admin/announcements                 multipart files[n]/file + JSON fields, and JSON
  PATCH  /api/admin/announcements/{id}            replace, keep or remove spooled files
  DELETE /api/admin/announcements/{id}            removes the spool and takes the delivered DMs back

It asserts the announcement row, the on-disk spool manifest and bytes, the delivered DM's
dbo.attachments rows, the CDN URL bytes, and the normal channel message endpoint.

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance named
SpacebarCheck<random> is created, migrated and torn down by this script alone.

Usage (from repo root, after a build):
  python Test/Spacebar.Server/contracts/announcements_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
from contextlib import contextmanager
import json
import os
from pathlib import Path
import socket
import struct
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4
import zlib


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
OPERATOR = 1 << 0


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def sql(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W"],
                            input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def png(width=2, height=2, colour=(255, 88, 101, 242)):
    """A minimal valid RGBA PNG, built locally so the upload is a real image."""
    def chunk(kind, data):
        body = kind + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)
    raw = b"".join(b"\x00" + bytes(colour) * width for _ in range(height))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def http(origin, method, path, token=None, body=None, raw=False):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        payload = response.read()
        if raw:
            return response.status, payload, response.headers
        parsed = json.loads(payload) if payload and "application/json" in response.headers.get("Content-Type", "") else None
        return response.status, parsed, response.headers


def multipart(origin, method, path, token, fields, files):
    """One multipart/form-data request. fields is a dict; files is [(field, filename, bytes, content_type)]."""
    boundary = "----announcement" + uuid4().hex
    parts = []
    for name, value in fields.items():
        if not isinstance(value, str):
            value = json.dumps(value)
        parts.append(f"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}\r\n".encode())
    for field, filename, content, content_type in files:
        parts.append(f"--{boundary}\r\nContent-Disposition: form-data; name=\"{field}\"; filename=\"{filename}\"\r\n"
                     f"Content-Type: {content_type}\r\n\r\n".encode() + content + b"\r\n")
    parts.append(f"--{boundary}--\r\n".encode())
    request = Request(origin + path, data=b"".join(parts), method=method,
                      headers={"Content-Type": f"multipart/form-data; boundary={boundary}", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=60)
    except HTTPError as error:
        response = error
    with response:
        payload = response.read()
        parsed = json.loads(payload) if payload and "application/json" in response.headers.get("Content-Type", "") else None
        return response.status, parsed, response.headers


def wait_for(predicate, timeout=90.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        value = predicate()
        if value:
            return value
        time.sleep(0.25)
    return predicate()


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
            yield
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()
            import sys
            if sys.exc_info()[0] is not None:
                log.seek(0)
                print("---- native host log ----")
                print(log.read().decode(errors="replace")[-8000:])


def run_contract(origin, datasource, directory):
    checks = 0

    def check(condition, label, detail=None):
        nonlocal checks
        checks += 1
        assert condition, (label, detail)

    def call(method, path, token=None, body=None, expected=200):
        status, result, _ = http(origin, method, "/api/v9" + path, token, body)
        assert status == expected, (method, path, status, result)
        return result

    def register(label):
        name = "Aan" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "password": "Test!9" + uuid4().hex,
                                                       "date_of_birth": "1990-01-01", "consent": True,
                                                       "email": name.lower() + "@example.org"})
        return result["token"]

    def whoami(token):
        return int(call("GET", "/auth/whoami", token)["id"])

    admin_token = register("Admin")
    admin_id = whoami(admin_token)
    reader_token = register("Reader")
    reader_id = whoami(reader_token)

    storage = Path(directory) / "files"

    def spool_files(announcement_id):
        folder = storage / "announcements" / str(announcement_id)
        return sorted(p for p in folder.rglob("*") if p.is_file()) if folder.exists() else []

    def manifest(announcement_id):
        path = storage / "announcements" / str(announcement_id) / "manifest.json"
        return json.loads(path.read_bytes()) if path.exists() else None

    def dm_row(announcement_id):
        row = sql(datasource, f"SELECT CONCAT(message_id, '|', channel_id) FROM dbo.announcement_messages WHERE announcement_id = {announcement_id};")
        message_id, channel_id = row.split("|")
        return int(message_id), int(channel_id)

    def attachment_rows(message_id):
        rows = sql(datasource, f"SELECT CONCAT(id, '|', filename, '|', ISNULL(content_type, ''), '|', size) FROM dbo.attachments WHERE message_id = {message_id} ORDER BY id;")
        return [line.split("|") for line in rows.splitlines()] if rows else []

    def fetch(url):
        with urlopen(url, timeout=30) as response:
            return response.read(), response.headers.get("Content-Type", "")

    # The rights gate refuses a plain user, then the first admin read creates the official system account.
    call("GET", "/admin/announcements", admin_token, expected=403)
    sql(datasource, f"UPDATE dbo.users SET rights = {OPERATOR} WHERE id = {admin_id};")
    listed = call("GET", "/admin/announcements", admin_token)
    official_id = int(listed["official"]["id"])
    check(listed["announcements"] == [], "empty announcement list", listed)

    picture_a = png(4, 3)
    picture_b = png(3, 5, (12, 34, 56, 255))
    picture_c = png(7, 2, (200, 10, 90, 255))

    # ---- create with files[n] through payload_json (the upstream admin panel shape) -------------
    status, created, _ = multipart(origin, "POST", "/api/v9/admin/announcements", admin_token,
                                  {"payload_json": {"body": "Attached hello", "audience": "selected", "recipient_ids": [str(reader_id)]}},
                                  [("files[0]", "first.png", picture_a, "image/png"),
                                   ("files[1]", "second.png", picture_b, "image/png")])
    check(status == 201, "multipart create is 201", (status, created))
    announcement_id = int(created["id"])
    check(created["attachment_count"] == 2 and created["recipient_count"] == 1, "attachment and recipient counts", created)
    check(sql(datasource, f"SELECT attachment_count FROM dbo.announcements WHERE id = {announcement_id};") == "2", "announcement row stores attachment_count")

    entries = manifest(announcement_id)
    check(entries is not None and len(entries) == 2, "spool manifest written", entries)
    check(all(len(entry["Hash"]) == 64 and entry["Path"].startswith(f"announcements/{announcement_id}/") for entry in entries), "spool paths are stable content hashes", entries)
    check(all((storage / entry["Path"]).exists() for entry in entries), "spool bytes exist", entries)
    check({(storage / entry["Path"]).read_bytes() for entry in entries} == {picture_a, picture_b}, "spool holds the uploaded bytes")

    check(wait_for(lambda: sql(datasource, f"SELECT COUNT(*) FROM dbo.announcement_deliveries WHERE announcement_id = {announcement_id} AND user_id = {reader_id} AND status = 'delivered';") == "1"),
          "announcement delivered")
    message_id, channel_id = dm_row(announcement_id)
    rows = attachment_rows(message_id)
    check(len(rows) == 2 and {row[1] for row in rows} == {"first.png", "second.png"} and all(row[2] == "image/png" for row in rows),
          "delivered DM has real dbo.attachments rows", rows)
    check([int(row[3]) for row in rows] == [len(picture_a), len(picture_b)], "attachment sizes", rows)

    messages = call("GET", f"/channels/{channel_id}/messages", reader_token)
    delivered = next(m for m in messages if m["id"] == str(message_id))
    check(delivered["content"] == "Attached hello" and len(delivered["attachments"]) == 2, "normal message endpoint projects the DM", delivered)
    by_name = {attachment["filename"]: attachment for attachment in delivered["attachments"]}
    for name, expected in (("first.png", picture_a), ("second.png", picture_b)):
        attachment = by_name[name]
        check(attachment["content_type"] == "image/png" and attachment["size"] == len(expected) and attachment["url"].startswith(origin + "/cdn/attachments/"),
              "attachment descriptor", attachment)
        body, content_type = fetch(attachment["url"])
        check(body == expected and content_type.startswith("image/png"), "CDN URL serves the attachment bytes", (name, len(body), content_type))
        blob = storage / "attachments" / str(channel_id) / str(attachment["id"]) / name
        check(blob.exists() and blob.read_bytes() == expected, "attachment blob on disk", blob)

    # ---- PATCH replaces the spool and the already-delivered DM ---------------------------------
    old_entries = entries
    old_rows = rows
    status, edited, _ = multipart(origin, "PATCH", f"/api/v9/admin/announcements/{announcement_id}", admin_token,
                                  {"body": "Edited text"}, [("file", "replacement.png", picture_c, "image/png")])
    check(status == 200, "PATCH with a file is 200", (status, edited))
    check(edited["body"] == "Edited text" and edited["attachment_count"] == 1, "PATCH response", edited)
    entries = manifest(announcement_id)
    check(entries is not None and len(entries) == 1 and entries[0]["Filename"] == "replacement.png", "spool replaced", entries)
    check(all(not (storage / entry["Path"]).exists() for entry in old_entries), "old spool files removed")
    check((storage / entries[0]["Path"]).read_bytes() == picture_c, "new spool bytes")
    check(all(not (storage / "attachments" / str(channel_id) / row[0] / row[1]).exists() for row in old_rows), "old DM blobs removed")
    rows = attachment_rows(message_id)
    check(len(rows) == 1 and rows[0][1] == "replacement.png", "delivered DM attachment replaced", rows)
    edited_message = next(m for m in call("GET", f"/channels/{channel_id}/messages", reader_token) if m["id"] == str(message_id))
    check(edited_message["content"] == "Edited text" and [a["filename"] for a in edited_message["attachments"]] == ["replacement.png"],
          "edited DM visible through the channel endpoint", edited_message)
    check(fetch(edited_message["attachments"][0]["url"])[0] == picture_c, "edited CDN bytes")

    # ---- PATCH attachments: [] removes the spool and the DM attachment --------------------------
    replacement_row = rows[0]
    status, removed, _ = multipart(origin, "PATCH", f"/api/v9/admin/announcements/{announcement_id}", admin_token,
                                  {"attachments": "[]"}, [])
    check(status == 200 and removed["attachment_count"] == 0, "PATCH removes attachments", (status, removed))
    check(manifest(announcement_id) is None and spool_files(announcement_id) == [], "spool removed", spool_files(announcement_id))
    check(not (storage / "attachments" / str(channel_id) / replacement_row[0] / replacement_row[1]).exists(), "removed DM blob deleted")
    check(attachment_rows(message_id) == [], "delivered DM attachments removed")
    check(next(m for m in call("GET", f"/channels/{channel_id}/messages", reader_token) if m["id"] == str(message_id))["attachments"] == [],
          "channel endpoint shows no attachments")

    # ---- JSON create still works, and the "file" field is accepted ------------------------------
    plain = call("POST", "/admin/announcements", admin_token, {"body": "Plain JSON", "audience": "selected", "recipient_ids": [str(reader_id)]}, expected=201)
    check(plain["attachment_count"] == 0 and plain["body"] == "Plain JSON", "JSON create still works", plain)
    call("DELETE", f"/admin/announcements/{plain['id']}", admin_token, expected=204)

    status, single, _ = multipart(origin, "POST", "/api/v9/admin/announcements", admin_token,
                                 {"body": "Single file field", "audience": "selected", "recipient_ids": [str(reader_id)]},
                                 [("file", "single.png", picture_a, "image/png")])
    check(status == 201 and single["attachment_count"] == 1, "file field accepted", (status, single))
    single_id = int(single["id"])
    check(wait_for(lambda: sql(datasource, f"SELECT COUNT(*) FROM dbo.announcement_deliveries WHERE announcement_id = {single_id} AND status = 'delivered';") == "1"),
          "single-file announcement delivered")
    single_message, _ = dm_row(single_id)
    check(len(attachment_rows(single_message)) == 1, "single-file DM attachment")

    # ---- limits: 11 files are refused and leave no spool ---------------------------------------
    status, _, _ = multipart(origin, "POST", "/api/v9/admin/announcements", admin_token, {"body": "too many", "audience": "everyone"},
                             [(f"files[{index}]", f"{index}.png", picture_a, "image/png") for index in range(11)])
    check(status == 400, "more than ten files is 400", status)

    # ---- DELETE removes the spool, the DM and its attachments ----------------------------------
    status, _, _ = http(origin, "DELETE", f"/api/v9/admin/announcements/{announcement_id}", admin_token)
    check(status == 204, "DELETE is 204", status)
    check(spool_files(announcement_id) == [], "DELETE removes the spool", spool_files(announcement_id))
    check(sql(datasource, f"SELECT COUNT(*) FROM dbo.announcements WHERE id = {announcement_id};") == "0", "announcement row deleted")
    check(sql(datasource, f"SELECT COUNT(*) FROM dbo.announcement_messages WHERE announcement_id = {announcement_id};") == "0", "announcement messages deleted")
    check(sql(datasource, f"SELECT COUNT(*) FROM dbo.messages WHERE id = {message_id};") == "0", "the DM is deleted")
    check(sql(datasource, f"SELECT COUNT(*) FROM dbo.attachments WHERE message_id = {message_id};") == "0", "the DM attachments are deleted")

    # The second announcement still exists and can be deleted cleanly too.
    status, _, _ = http(origin, "DELETE", f"/api/v9/admin/announcements/{single_id}", admin_token)
    check(status == 204 and spool_files(single_id) == [], "second announcement deleted", status)

    print(f"PASS: {checks} announcement attachment/spool checks (multipart files[n] and file, payload_json and direct fields, "
          "spool manifest and bytes, delivered DM attachments + CDN bytes, PATCH replace/remove, DELETE spool and DM)")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-announcements-") as directory:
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
                        "Spacebar__General__InstanceName": "Spacebar Check",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                        "Spacebar__guild__autoJoin__enabled": "false",
                        "Spacebar__Limits__Rate__Enabled": "false"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource, directory)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
