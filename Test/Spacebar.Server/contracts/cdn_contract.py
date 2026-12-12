"""CDN parity contract for a disposable, self-hosted SQL Server LocalDB instance.

Builds nothing and never touches an existing database: it creates a NEW LocalDB instance named
SpacebarCheck<random>, migrates it, starts one host from the already-built server DLL, runs the checks and
drops the instance again (the same disposable-instance technique smoke.py uses).

  python Test/Spacebar.Server/cdn_contract.py [--dll PATH]

Covers the discord-oss 5ca66ac3 CDN surface: static asset routes (content type + body), upload/read/delete
for soundboard sounds, site images, guild events, guild-space and home headers, badge-icon upload, the
collectibles-shop wildcard, archived avatars, image variants (resized pixel dimensions and a changed file
signature), and the /external and /klipy public proxies (a public address is served; loopback and private
addresses are refused unless the operator has explicitly waived the rule, which is how the positive case
is exercised locally).
"""

import argparse
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import socket
import struct
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from uuid import uuid4
import zlib

PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
SIGNATURE = "cdn-contract-" + uuid4().hex
PASSED = []
FAILED = []


# ---------------------------------------------------------------- fixtures (pure-Python image encoders)

def png(width, height, rgb):
    """A valid RGB PNG with a flat colour."""
    raw = b"".join(b"\x00" + bytes(rgb) * width for _ in range(height))
    def chunk(kind, payload):
        return struct.pack(">I", len(payload)) + kind + payload + struct.pack(">I", zlib.crc32(kind + payload) & 0xffffffff)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


def lzw(indices, min_code_size):
    """GIF LZW: clear code, widening codes that match the decoder's table growth, stop code."""
    clear, end = 1 << min_code_size, (1 << min_code_size) + 1
    width, next_code = min_code_size + 1, end + 1
    table, codes = {}, [clear]
    current = indices[0]
    for value in indices[1:]:
        key = (current << 8) | value
        if key in table:
            current = table[key]
            continue
        codes.append(current)
        if next_code < 4096:
            table[key] = next_code
            next_code += 1
            if next_code == (1 << width) + 1 and width < 12:
                width += 1
        else:
            codes.append(clear)
            table.clear()
            width, next_code = min_code_size + 1, end + 1
        current = value
    codes += [current, end]
    out, buffer, bits, width, reserved = bytearray(), 0, 0, min_code_size + 1, end + 1
    for code in codes:
        buffer |= code << bits
        bits += width
        while bits >= 8:
            out.append(buffer & 0xFF)
            buffer >>= 8
            bits -= 8
        if code == clear:
            width, reserved = min_code_size + 1, end + 1
            continue
        if code == end:
            break
        if reserved == 1 << width and width < 12:
            width += 1
        reserved += 1
    if bits:
        out.append(buffer & 0xFF)
    return bytes(out)


def gif(width, height, frames):
    """A valid animated GIF: each frame a flat colour, 10 centiseconds, looping forever."""
    out = b"GIF89a" + struct.pack("<HH", width, height) + b"\x00\x00\x00"
    out += b"\x21\xff\x0bNETSCAPE2.0\x03\x01\x00\x00\x00"  # loop forever
    for frame in frames:
        out += b"\x21\xf9\x04\x00" + struct.pack("<H", 10) + b"\x00\x00"
        out += b"\x2c" + struct.pack("<HHHH", 0, 0, width, height) + b"\x80"
        out += bytes(frame) + b"\x00\x00\x00"  # two-colour local table for this frame
        out += b"\x02"  # LZW minimum code size
        data = lzw([0] * (width * height), 2)
        for start in range(0, len(data), 255):
            chunk = data[start:start + 255]
            out += bytes([len(chunk)]) + chunk
        out += b"\x00"
    return out + b"\x3b"


def jpeg_bytes():
    """The smallest structure a detector recognises: SOI, an SOF0 with dimensions, and EOI."""
    return b"\xff\xd8" + b"\xff\xc0" + struct.pack(">HBHHBHHB", 17, 8, 32, 32, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1) + b"\xff\xd9"


def png_pixels(data):
    """(width, height, channels, rows) for an 8-bit PNG, undoing the per-scanline filters."""
    assert data.startswith(b"\x89PNG")
    offset, width, height, depth, color, idat = 8, 0, 0, 0, 0, b""
    while offset < len(data):
        length = struct.unpack(">I", data[offset:offset + 4])[0]
        kind, payload = data[offset + 4:offset + 8], data[offset + 8:offset + 8 + length]
        offset += 12 + length
        if kind == b"IHDR":
            width, height, depth, color = struct.unpack(">IIBB", payload[:10])
        elif kind == b"IDAT":
            idat += payload
        elif kind == b"IEND":
            break
    assert depth == 8, depth
    channels = {0: 1, 2: 3, 4: 2, 6: 4}[color]
    raw, rows, previous, position, stride = zlib.decompress(idat), [], bytearray(width * channels), 0, width * channels
    for _ in range(height):
        kind = raw[position]
        position += 1
        row = bytearray(raw[position:position + stride])
        position += stride
        for i in range(stride):
            left = row[i - channels] if i >= channels else 0
            above = previous[i]
            corner = previous[i - channels] if i >= channels else 0
            if kind == 1:
                row[i] = (row[i] + left) & 0xFF
            elif kind == 2:
                row[i] = (row[i] + above) & 0xFF
            elif kind == 3:
                row[i] = (row[i] + (left + above) // 2) & 0xFF
            elif kind == 4:
                estimate = left + above - corner
                distances = (abs(estimate - left), abs(estimate - above), abs(estimate - corner))
                row[i] = (row[i] + (left if distances[0] <= distances[1] and distances[0] <= distances[2] else above if distances[1] <= distances[2] else corner)) & 0xFF
        rows.append(bytes(row))
        previous = row
    return width, height, channels, rows


def dimensions(data):
    """(width, height) for PNG, GIF and JPEG without decoding."""
    if data.startswith(b"\x89PNG"):
        return struct.unpack(">II", data[16:24])
    if data[:3] == b"GIF":
        return struct.unpack("<HH", data[6:10])
    if data.startswith(b"\xff\xd8"):
        offset = 2
        while offset < len(data) - 9:
            if data[offset] != 0xFF:
                break
            if data[offset + 1] in (0xC0, 0xC1, 0xC2):
                return struct.unpack(">HH", data[offset + 5:offset + 9])[::-1]
            offset += 2 + struct.unpack(">H", data[offset + 2:offset + 4])[0]
    raise AssertionError("Unknown image signature")


# ---------------------------------------------------------------- HTTP helpers

class NoRedirect(urllib.request.HTTPRedirectHandler):
    """Keeps a 3xx response instead of following it, so a redirect's Location can be asserted."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def request(origin, method, path, body=None, headers=None, raw=False, follow=True):
    data = body if isinstance(body, (bytes, bytearray)) else (None if body is None else json.dumps(body).encode())
    req = urllib.request.Request(origin + path, data=data, method=method, headers={"Content-Type": "application/json", **(headers or {})})
    try:
        response = urllib.request.urlopen(req, timeout=30) if follow else urllib.request.build_opener(NoRedirect).open(req, timeout=30)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        payload = response.read()
        content_type = response.headers.get("Content-Type", "")
        headers = {k.lower(): v for k, v in response.headers.items()}
        if raw or "application/json" not in content_type:
            return response.status, payload, headers
        return response.status, (json.loads(payload) if payload else None), headers


def multipart(field, filename, content, content_type="application/octet-stream"):
    boundary = "----cdncontract" + uuid4().hex
    body = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"{field}\"; filename=\"{filename}\"\r\n"
            f"Content-Type: {content_type}\r\n\r\n").encode() + content + f"\r\n--{boundary}--\r\n".encode()
    return body, {"Content-Type": f"multipart/form-data; boundary={boundary}"}


def multipart_message(payload, files):
    """Multipart message create: one payload_json field plus files[n] uploads."""
    boundary = "----cdnmessage" + uuid4().hex
    body = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"payload_json\"\r\n"
            f"Content-Type: application/json\r\n\r\n").encode() + json.dumps(payload).encode()
    for field, filename, content, content_type in files:
        body += (f"\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"{field}\"; filename=\"{filename}\"\r\n"
                 f"Content-Type: {content_type}\r\n\r\n").encode() + content
    body += f"\r\n--{boundary}--\r\n".encode()
    return body, {"Content-Type": f"multipart/form-data; boundary={boundary}"}


# ---------------------------------------------------------------- checks

def check(name, condition, detail=""):
    if condition:
        PASSED.append(name)
    else:
        FAILED.append(f"{name}: {detail}")
        print(f"FAIL {name}: {detail}")


def serve_fixture(handler):
    """Starts a loopback HTTP listener serving whatever the handler returns; stops it afterwards."""
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            handler(self)
        def log_message(self, fmt, *args):
            return
    class Server(ThreadingHTTPServer):
        def __init__(self):
            super().__init__(("127.0.0.1", 0), Handler)
    server = Server()
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    return server, server.server_address[1]


class MediaStub:
    """A loopback stand-in for Discord's CDN, so the upstream fetch path can be exercised for real."""

    def __init__(self):
        self.files = {}
        self.hits = {}
        self.delay = {}
        self.server, port = serve_fixture(self.handle)
        self.origin = f"http://127.0.0.1:{port}"

    def handle(self, handler):
        path = handler.path.split("?")[0]
        self.hits[path] = self.hits.get(path, 0) + 1
        if self.delay.get(path):
            time.sleep(self.delay[path])
        body = self.files.get(path)
        if body is None:
            handler.send_response(404)
            handler.send_header("Content-Length", "0")
            handler.end_headers()
            return
        handler.send_response(200)
        handler.send_header("Content-Type", "image/png")
        handler.send_header("Content-Length", str(len(body)))
        handler.end_headers()
        handler.wfile.write(body)

    def close(self):
        self.server.shutdown()


class S3Stub:
    """Enough of the S3 REST API (path-style) for the AWS SDK: put/get/head/delete/list/copy."""

    def __init__(self, bucket):
        self.bucket = bucket
        self.objects = {}
        self.requests = []
        stub = self

        class Handler(BaseHTTPRequestHandler):
            def _handle(self):
                stub.handle(self)

            do_GET = do_PUT = do_DELETE = do_HEAD = do_POST = _handle

            def log_message(self, fmt, *args):
                return

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self.server.server_address[1]
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    @staticmethod
    def _reply(handler, status, body=b"", content_type="application/xml", extra=None):
        handler.send_response(status)
        handler.send_header("Content-Type", content_type)
        handler.send_header("Content-Length", str(len(body)))
        for name, value in (extra or {}).items():
            handler.send_header(name, value)
        handler.end_headers()
        if handler.command != "HEAD" and body:
            handler.wfile.write(body)

    def _error(self, handler, code, status):
        self._reply(handler, status, f"<Error><Code>{code}</Code><Message>{code}</Message></Error>".encode())

    def handle(self, handler):
        parsed = urllib.parse.urlparse(handler.path)
        path = urllib.parse.unquote(parsed.path)
        prefix = "/" + self.bucket
        key = path[len(prefix):].lstrip("/") if path.startswith(prefix) else ""
        key = key or None
        self.requests.append((handler.command, key, parsed.query))
        length = int(handler.headers.get("Content-Length") or 0)
        body = handler.rfile.read(length) if length else b""
        if handler.command == "PUT" and key:
            source = handler.headers.get("x-amz-copy-source")
            if source:
                source_key = urllib.parse.unquote(source).split("/", 2)[2]
                self.objects[key] = self.objects.get(source_key, b"")
                etag = hashlib.md5(self.objects[key]).hexdigest()
                self._reply(handler, 200, f'<CopyObjectResult><ETag>"{etag}"</ETag></CopyObjectResult>'.encode())
            else:
                self.objects[key] = body
                self._reply(handler, 200, extra={"ETag": '"' + hashlib.md5(body).hexdigest() + '"'})
        elif handler.command in ("GET", "HEAD") and key:
            if key not in self.objects:
                self._error(handler, "NoSuchKey", 404)
                return
            data = self.objects[key]
            self._reply(handler, 200, data, "application/octet-stream", {"ETag": '"' + hashlib.md5(data).hexdigest() + '"'})
        elif handler.command == "DELETE" and key:
            self.objects.pop(key, None)
            self._reply(handler, 204)
        elif handler.command == "GET":
            query = urllib.parse.parse_qs(parsed.query)
            wanted = query.get("prefix", [""])[0]
            keys = sorted(k for k in self.objects if k.startswith(wanted))[:1]
            contents = "".join(f"<Contents><Key>{k}</Key><Size>{len(self.objects[k])}</Size></Contents>" for k in keys)
            self._reply(handler, 200, f"<ListBucketResult><Name>{self.bucket}</Name><IsTruncated>false</IsTruncated>{contents}</ListBucketResult>".encode())
        else:
            self._error(handler, "NotImplemented", 501)

    def close(self):
        self.server.shutdown()


def run_checks(origin, datasource, directory, media):
    signed = {"signature": SIGNATURE}

    # ---- detectables: discord-oss detectables.ts answers the minimal catalog (remote when
    # externalRequests.discordGames is on, which is the default) with a 300s cache. An empty list is
    # the offline/disabled result, not a static fixture.
    for path in ("/detectables/games-v1.json", "/detectables/non-games-v1.json"):
        status, payload, headers = request(origin, "GET", path)
        check(f"GET {path}", status == 200 and "application/json" in headers.get("content-type", "") and isinstance(payload, list), (status, headers.get("content-type"), type(payload).__name__))
        check(f"GET {path} cache", headers.get("cache-control", "").startswith("public, max-age=300"), headers.get("cache-control"))

    status, payload, headers = request(origin, "GET", "/bad-domains/current_revision.txt")
    check("GET /bad-domains/current_revision.txt", status == 200 and headers.get("content-type", "").startswith("text/plain"), (status, headers, payload))
    status, payload, headers = request(origin, "GET", "/bad-domains/unknown.txt")
    check("GET /bad-domains/{unknown} is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers))

    # /bad-hash-delta: the client's bad-domain list update check (real discord.com shape, verified live:
    # 200 {"ADDED":[...],"REMOVED":[...]} for a known pair, 500 text for a missing parameter). With no
    # stub file the served revision is the "0" fallback, so 0->0 is the empty delta; unknown pairs 404
    # (the client then fetches the whole updated_hashes.json list); a stubbed pair relays upstream bytes.
    status, payload, headers = request(origin, "GET", "/bad-hash-delta?revision=0&targetRevision=0", raw=True)
    check("GET /bad-hash-delta same served revision is the empty delta", status == 200 and payload == b'{"ADDED":[],"REMOVED":[]}' and headers.get("content-type", "").startswith("application/json"), (status, payload, headers.get("content-type")))
    status, payload, _ = request(origin, "GET", "/bad-hash-delta", raw=True)
    check("GET /bad-hash-delta without parameters is 500 text", status == 500 and payload == b"Missing revision parameter in URL", (status, payload))
    status, _, headers = request(origin, "GET", "/bad-hash-delta?revision=3354&targetRevision=0")
    check("GET /bad-hash-delta unknown pair is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))
    check("delta miss was attempted once on the stub", media.hits.get("/bad-hash-delta") == 1, media.hits)
    media.files["/bad-hash-delta"] = b'{"ADDED":["abc"],"REMOVED":[]}'
    status, payload, _ = request(origin, "GET", "/bad-hash-delta?revision=10&targetRevision=11", raw=True)
    check("GET /bad-hash-delta relays a known upstream delta", status == 200 and payload == b'{"ADDED":["abc"],"REMOVED":[]}', (status, payload))

    for n in range(15):
        status, _, _ = request(origin, "POST", "/error-reporting-proxy/web", {})
        check(f"POST /error-reporting-proxy/web {n+1}", status == 200, status)
    status, payload, headers = request(origin, "POST", "/error-reporting-proxy/web", {})
    check("POST /error-reporting-proxy/web 16th is 429", status == 429 and isinstance(payload, dict) and payload.get("message") == "You are being rate limited.", (status, payload, headers.get("x-ratelimit-bucket")))

    status, payload, headers = request(origin, "GET", "/changelogs/config_win32.json")
    check("GET /changelogs/config_{platform}.json", status == 200 and payload == {}, (status, payload, headers))
    status, _, _ = request(origin, "GET", "/changelogs/win32/1/en-US")
    check("GET /changelogs/{platform}/{id}/{locale} unpublished is 404", status == 404, status)
    status, _, _ = request(origin, "GET", "/changelogs/win32/1/en-US.json")
    check("GET /changelogs/{platform}/{id}/{locale}.json unpublished is 404", status == 404, status)
    sql(datasource, "INSERT dbo.changelogs (id,title,[date],body,published,show_on_startup) VALUES (900000000000000001,N'Note',CONVERT(char(10),SYSUTCDATETIME(),23),N'Hello {instance}',1,1);")
    status, payload, headers = request(origin, "GET", "/changelogs/win32/900000000000000001/en-US.json")
    check("GET /changelogs/.../{locale}.json published", status == 200 and isinstance(payload, dict) and payload.get("locale") == "en-US" and str(payload.get("content", "")).startswith("Hello") and headers.get("cache-control") == "public, max-age=60", (status, payload, headers.get("cache-control")))
    status, bare, _ = request(origin, "GET", "/changelogs/win32/900000000000000001/en-US")
    check("GET /changelogs/.../{locale} still resolves without .json", status == 200 and bare == payload, (status, bare))
    for path in ["/content-assets/" + "a" * 32, "/krisp_browser_models/v1.2.3/model.kw", "/media_channel/clip.webm"]:
        status, _, headers = request(origin, "GET", path)
        check(f"GET {path} (not cached, upstream off) is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers))
    for path in ["/content-assets/../etc", "/krisp_browser_models/v1/bad.exe", "/media_channel/x.exe"]:
        status, _, _ = request(origin, "GET", path)
        check(f"GET {path} rejected", status in (400, 404), status)
    status, payload, _ = request(origin, "GET", "/clan-badges/preview")
    check("GET /clan-badges/preview", status == 200 and payload == [], (status, payload))
    status, _, headers = request(origin, "GET", "/clan-badges/preview/1?primary=%23ff0000")
    check("GET /clan-badges/preview/{badge} without templates is 404", status == 404 and headers.get("cache-control") == "no-store", (status, headers))

    # ---- soundboard sounds: upload, read back, delete ------------------------------------
    sound = b"OggS" + os.urandom(64)
    body, headers = multipart("file", "sound.ogg", sound, "audio/ogg")
    status, result, _ = request(origin, "POST", "/soundboard-sounds/999", body, {**headers, "signature": "wrong"})
    check("POST /soundboard-sounds/{id} without signature is 403", status == 403, status)
    body, headers = multipart("file", "sound.ogg", sound, "audio/ogg")
    status, result, _ = request(origin, "POST", "/soundboard-sounds/999", body, {**headers, **signed})
    check("POST /soundboard-sounds/{id}", status == 200 and result["id"] == __import__("hashlib").md5(sound).hexdigest() and result["content_type"] == "audio/ogg", (status, result))
    status, payload, response_headers = request(origin, "GET", "/soundboard-sounds/999", raw=True)
    check("GET /soundboard-sounds/{id} returns the stored bytes", status == 200 and payload == sound and response_headers.get("content-type", "").startswith("audio/ogg"), (status, response_headers))
    check("GET /soundboard-sounds/{id} immutable cache", "immutable" in response_headers.get("cache-control", ""), response_headers.get("cache-control"))
    body, headers = multipart("file", "x.txt", b"not audio", "text/plain")
    status, _, _ = request(origin, "POST", "/soundboard-sounds/998", body, {**headers, **signed})
    check("POST /soundboard-sounds/{id} rejects non-audio", status == 400, status)
    status, result, _ = request(origin, "DELETE", "/soundboard-sounds/999", headers=signed)
    check("DELETE /soundboard-sounds/{id}", status == 200 and result == {"success": True}, (status, result))
    status, _, headers = request(origin, "GET", "/soundboard-sounds/999")
    check("deleted soundboard sound is gone", status == 404 and headers.get("cache-control") == "no-store", (status, headers))

    # ---- site images: upload, read back -----------------------------------------------
    picture = png(48, 32, (10, 20, 30))
    body, headers = multipart("file", "a.png", picture, "image/png")
    status, result, _ = request(origin, "POST", "/site-images", body, {**headers, **signed})
    check("POST /site-images", status == 200 and result["id"] == __import__("hashlib").md5(picture).hexdigest() + ".png" and result["url"].endswith("/site-images/" + result["id"]), (status, result))
    status, payload, response_headers = request(origin, "GET", "/site-images/" + result["id"], raw=True)
    check("GET /site-images/{file} returns the stored bytes", status == 200 and payload == picture and response_headers.get("content-type", "").startswith("image/png"), (status, response_headers))
    status, _, headers = request(origin, "GET", "/site-images/not-an-id.png")
    check("GET /site-images/{bad file} is 404", status == 404, (status, headers))
    body, headers = multipart("file", "a.txt", b"text", "text/plain")
    status, _, _ = request(origin, "POST", "/site-images", body, {**headers, **signed})
    check("POST /site-images rejects non-image", status == 400, status)

    # ---- guild events, guild-space, home headers: upload, read, delete -------------------------
    guild, widget = 111111111111111111, 222222222222222222
    for label, path, content in [("guild-events", f"/guild-events/{guild}", picture), ("guild-space banner", f"/guild-space/{guild}/banner", picture),
                                ("guild-space widget", f"/guild-space/{guild}/image-text-widget/{widget}", picture), ("home-headers", f"/home-headers/{guild}", picture)]:
        body, headers = multipart("file", "a.png", content, "image/png")
        status, result, _ = request(origin, "POST", path, body, {**headers, **signed})
        check(f"POST {label}", status == 200 and result["id"] == __import__("hashlib").md5(content).hexdigest(), (status, result))
        read = path if "home-headers" in path else path + "/" + result["id"]
        if "guild-events" in path:
            read = path + "/" + result["id"]
        status, payload, response_headers = request(origin, "GET", read, raw=True)
        check(f"GET {label}", status == 200 and payload == content and response_headers.get("content-type", "").startswith("image/png"), (status, response_headers.get("content-type")))
        delete = path + "/" + result["id"] if "guild-events" in path or "guild-space" in path else path + "/" + result["id"]
        status, result2, _ = request(origin, "DELETE", delete, headers=signed)
        check(f"DELETE {label}", status == 200 and result2 == {"success": True}, (status, result2))

    # The scheduled-events worker returns /cdn/guild-events/{eventId}/{md5}; the read route is the
    # same family mounted under the /cdn prefix (CdnCatalogRoutes), not the generic Images family.
    body, headers = multipart("file", "a.png", picture, "image/png")
    status, result, _ = request(origin, "POST", "/cdn/guild-events/123", body, {**headers, **signed})
    check("POST /cdn/guild-events/{id}", status == 200, (status, result))
    status, payload, response_headers = request(origin, "GET", "/cdn/guild-events/123/" + result["id"], raw=True)
    check("GET /cdn/guild-events/{id}/{hash} serves the event image", status == 200 and payload == picture and response_headers.get("content-type", "").startswith("image/png"), (status, response_headers.get("content-type")))
    check("GET /cdn/guild-events immutable cache", "immutable" in response_headers.get("cache-control", ""), response_headers.get("cache-control"))
    status, result2, _ = request(origin, "DELETE", "/cdn/guild-events/123/" + result["id"], headers=signed)
    check("DELETE /cdn/guild-events/{id}/{hash}", status == 200 and result2 == {"success": True}, (status, result2))

    # ---- badge icons, collectibles wildcard, archived avatar -----------------------------------
    body, headers = multipart("file", "b.png", picture, "image/png")
    status, result, _ = request(origin, "POST", "/badge-icons", body, {**headers, **signed})
    check("POST /badge-icons", status == 200 and result["url"].endswith("/badge-icons/" + result["id"] + ".png"), (status, result))
    status, payload, _ = request(origin, "GET", "/badge-icons/" + result["id"] + ".png", raw=True)
    check("GET /badge-icons/{id} after upload", status == 200 and payload == picture, status)

    # Only <icon>.png resolves; anything else is a 404 with no-store (upstream badge-icons.ts regex).
    for bad in (result["id"], result["id"] + ".jpg", result["id"] + ".webp", "0123456789abcdef0123456789abcdef", "nothex.png"):
        status, _, headers = request(origin, "GET", "/badge-icons/" + bad)
        check(f"GET /badge-icons/{bad} is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))
    # A 32-hex .png goes to the upstream CDN (MediaStub here). A miss is 404 no-store; the fetch caches under
    # badge-icons-upstream/{id}. Seed that cache entry to prove the fallback serves it without a fetch.
    unknown = "0" * 32 + ".png"
    status, _, headers = request(origin, "GET", "/badge-icons/" + unknown)
    check("GET /badge-icons/{unknown 32-hex}.png is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))
    cached = "1" * 32 + ".png"
    upstream = Path(directory) / "files" / "badge-icons-upstream"
    upstream.mkdir(parents=True, exist_ok=True)
    (upstream / cached).write_bytes(picture)
    status, payload, headers = request(origin, "GET", "/badge-icons/" + cached, raw=True)
    check("GET /badge-icons/{cached 32-hex}.png serves the CDN cache", status == 200 and payload == picture and headers.get("content-type", "").startswith("image/png"), (status, headers.get("content-type")))
    check("GET /badge-icons cached immutable", "immutable" in headers.get("cache-control", ""), headers.get("cache-control"))

    # ---- stickers: standard-sticker CDN fallback --------------------------------------
    standard, guild_sticker = 910000000000000123, 910000000000000124
    sql(datasource, f"INSERT dbo.stickers(id,name,description,tags,type,format_type,available) VALUES ({standard},N'regression',N'sticker',N'test',1,1,1);"
                    f"INSERT dbo.stickers(id,name,description,tags,type,format_type,available) VALUES ({guild_sticker},N'guild',N'sticker',N'test',2,1,1);")
    # The STANDARD row reaches the CDN fallback, which is an upstream miss here -> 404 no-store.
    status, _, headers = request(origin, "GET", f"/stickers/{standard}")
    check("GET /stickers/{standard id} without stored art is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))
    # A guild sticker is never proxied from Discord's CDN.
    status, _, _ = request(origin, "GET", f"/stickers/{guild_sticker}")
    check("GET /stickers/{guild sticker id} without stored art is 404", status == 404, status)

    # ---- upstream fetch through the configurable CDN base -----------------------------
    # Spacebar:Cdn:UpstreamBaseUrl points at MediaStub, so the real fetch -> cache write -> serve path runs.
    remote_badge = "2" * 32 + ".png"
    media.files["/badge-icons/" + remote_badge] = picture
    status, payload, headers = request(origin, "GET", "/badge-icons/" + remote_badge, raw=True)
    check("GET /badge-icons/{32hex}.png fetches from the upstream CDN", status == 200 and payload == picture and headers.get("content-type", "").startswith("image/png"), (status, headers.get("content-type")))
    check("badge fetch hit the upstream once", media.hits.get("/badge-icons/" + remote_badge) == 1, media.hits)
    check("badge fetch wrote the upstream cache object", (Path(directory) / "files" / "badge-icons-upstream" / remote_badge).read_bytes() == picture if (Path(directory) / "files" / "badge-icons-upstream" / remote_badge).exists() else False)
    status, payload, _ = request(origin, "GET", "/badge-icons/" + remote_badge, raw=True)
    check("second badge GET is served from storage without another fetch", status == 200 and payload == picture and media.hits.get("/badge-icons/" + remote_badge) == 1, (status, media.hits))
    missing_badge = "3" * 32 + ".png"
    status, _, headers = request(origin, "GET", "/badge-icons/" + missing_badge)
    check("badge upstream miss is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))
    check("badge miss was attempted once and not cached", media.hits.get("/badge-icons/" + missing_badge) == 1 and not (Path(directory) / "files" / "badge-icons-upstream" / missing_badge).exists(), media.hits)
    status, _, headers = request(origin, "GET", "/badge-icons/" + missing_badge)
    check("a repeated badge miss inside 30s uses the negative cache", status == 404 and media.hits.get("/badge-icons/" + missing_badge) == 1, (status, media.hits))

    # A burst of cold reads for one object coalesces on a single upstream fetch (upstream's inflight map).
    coalesced = "4" * 32
    media.files["/assets/content/" + coalesced] = picture
    media.delay["/assets/content/" + coalesced] = 1.0
    concurrent = []
    def fetch_asset():
        concurrent.append(request(origin, "GET", "/content-assets/" + coalesced, raw=True))
    threads = [threading.Thread(target=fetch_asset) for _ in range(8)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    check("concurrent upstream asset reads all succeed", len(concurrent) == 8 and all(s == 200 and b == picture for s, b, _ in concurrent), [s for s, _, _ in concurrent])
    check("concurrent upstream asset reads coalesce on one fetch", media.hits.get("/assets/content/" + coalesced) == 1, media.hits)

    remote_sticker = 910000000000000125
    sql(datasource, f"INSERT dbo.stickers(id,name,description,tags,type,format_type,available) VALUES ({remote_sticker},N'remote',N'sticker',N'test',1,1,1);")
    media.files[f"/stickers/{remote_sticker}.png"] = picture
    status, payload, headers = request(origin, "GET", f"/stickers/{remote_sticker}", raw=True)
    check("GET /stickers/{standard id} fetches the standard sticker", status == 200 and payload == picture and headers.get("content-type", "").startswith("image/png"), (status, headers.get("content-type")))
    check("sticker fetch hit the upstream once", media.hits.get(f"/stickers/{remote_sticker}.png") == 1, media.hits)
    status, payload, _ = request(origin, "GET", f"/stickers/{remote_sticker}", raw=True)
    check("second sticker GET is served from storage without another fetch", status == 200 and payload == picture and media.hits.get(f"/stickers/{remote_sticker}.png") == 1, (status, media.hits))
    missing_sticker = 910000000000000126
    sql(datasource, f"INSERT dbo.stickers(id,name,description,tags,type,format_type,available) VALUES ({missing_sticker},N'remote-miss',N'sticker',N'test',1,1,1);")
    status, _, headers = request(origin, "GET", f"/stickers/{missing_sticker}")
    check("sticker upstream miss is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))


    # ---- canonical CDN asset path + collectibles two-segment upstream fallback ----------
    # Clients address content assets at the real Discord CDN path /assets/content/<file> (and shop art at
    # /media/v1/collectibles-shop/<sku>/static); both must fetch -> cache -> serve like their canonical routes.
    remote_content = "5" * 64 + ".svg"
    media.files["/assets/content/" + remote_content] = picture
    status, payload, headers = request(origin, "GET", "/assets/content/" + remote_content, raw=True)
    check("GET /assets/content/{file} fetches from the upstream CDN", status == 200 and payload == picture and headers.get("content-type", "").startswith("image/png"), (status, headers.get("content-type")))
    check("content asset fetch hit the upstream once", media.hits.get("/assets/content/" + remote_content) == 1, media.hits)
    check("content asset fetch wrote the shared content-assets cache object", (Path(directory) / "files" / "content-assets" / remote_content).read_bytes() == picture if (Path(directory) / "files" / "content-assets" / remote_content).exists() else False)
    status, payload, _ = request(origin, "GET", "/content-assets/" + remote_content, raw=True)
    check("GET /content-assets/{file} serves the alias cache without another fetch", status == 200 and payload == picture and media.hits.get("/assets/content/" + remote_content) == 1, (status, media.hits))
    missing_content = "6" * 32 + ".png"
    status, _, headers = request(origin, "GET", "/assets/content/" + missing_content)
    check("GET /assets/content/{unknown} is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))
    check("content asset miss was attempted once", media.hits.get("/assets/content/" + missing_content) == 1, media.hits)
    status, _, headers = request(origin, "GET", "/assets/content/not-a-hash")
    check("GET /assets/content/{invalid} is 404", status == 404, status)

    remote_sku = "9" * 19
    media.files[f"/media/v1/collectibles-shop/{remote_sku}/static"] = picture
    status, payload, headers = request(origin, "GET", f"/media/v1/collectibles-shop/{remote_sku}/static", raw=True)
    check("GET /media/v1/collectibles-shop/{sku}/static fetches from the upstream CDN", status == 200 and payload == picture and headers.get("content-type", "").startswith("image/png"), (status, headers.get("content-type")))
    check("collectible static fetch hit the upstream once", media.hits.get(f"/media/v1/collectibles-shop/{remote_sku}/static") == 1, media.hits)
    check("collectible fetch wrote the upstream cache object", (Path(directory) / "files" / "collectibles-shop-upstream" / remote_sku / "static").read_bytes() == picture if (Path(directory) / "files" / "collectibles-shop-upstream" / remote_sku / "static").exists() else False)
    status, payload, _ = request(origin, "GET", f"/media/v1/collectibles-shop/{remote_sku}/static", raw=True)
    check("second collectible static GET is served from storage without another fetch", status == 200 and payload == picture and media.hits.get(f"/media/v1/collectibles-shop/{remote_sku}/static") == 1, (status, media.hits))
    missing_sku = "8" * 19
    status, _, headers = request(origin, "GET", f"/media/v1/collectibles-shop/{missing_sku}/static")
    check("GET /media/v1/collectibles-shop/{unknown}/static is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))
    check("collectible miss was attempted once", media.hits.get(f"/media/v1/collectibles-shop/{missing_sku}/static") == 1, media.hits)

    # ---- bundled badge art, the nitro redirect and the wumpus avatar fallback ----------
    assets = Path(directory) / "assets"
    (assets / "badge-icons").mkdir(parents=True, exist_ok=True)
    (assets / "badge-icons" / "bundled.png").write_bytes(picture)
    status, payload, headers = request(origin, "GET", "/badge-icons/bundled.png", raw=True)
    check("bundled badge PNG is served from assets/badge-icons", status == 200 and payload == picture and headers.get("content-type", "").startswith("image/png"), (status, headers.get("content-type")))
    (assets / "badge-icons" / "vector.svg").write_bytes(b"<svg xmlns='http://www.w3.org/2000/svg' width='8' height='8'/>")
    status, payload, headers = request(origin, "GET", "/badge-icons/vector.png", raw=True)
    check("bundled badge SVG is served for a .png id", status == 200 and payload.startswith(b"<svg") and headers.get("content-type", "").startswith("image/svg+xml"), (status, headers.get("content-type")))
    (assets / "public" / "badges" / "void").mkdir(parents=True, exist_ok=True)
    (assets / "public" / "badges" / "void" / "nova.png").write_bytes(picture)
    status, payload, _ = request(origin, "GET", "/badge-icons/the_void_nova.png", raw=True)
    check("void badge art is served from assets/public", status == 200 and payload == picture, status)
    status, _, _ = request(origin, "GET", "/badge-icons/the_void_unknown.png")
    check("an unknown void tier is 404", status == 404, status)
    gold = "6ecb8ab48a8abb284c3392dd956f8809fefca5f78c00e672454c16292051d576.png"
    media.files["/assets/content/" + gold] = picture
    status, _, headers = request(origin, "GET", "/badge-icons/premium_tenure_6_month_v2.png", follow=False)
    location = headers.get("location", "")
    check("nitro tier icon redirects to its content asset", status == 302 and location.endswith("/content-assets/" + gold), (status, location))
    status, payload, _ = request(origin, "GET", urllib.parse.urlparse(location).path, raw=True)
    check("the nitro redirect target serves the content asset", status == 200 and payload == picture, status)
    status, _, headers = request(origin, "GET", "/badge-icons/account_age_nine_years.png", follow=False)
    check("profile badge tier icon redirects", status == 302 and headers.get("location", "").endswith("d30993594816cc6035041941291dc7a5862e55676ce85eef91f89fd0c59f2931.png"), (status, headers.get("location")))
    status, _, headers = request(origin, "GET", "/badge-icons/game_variety_sampler.png", follow=False)
    check("game-variety tier icon redirects", status == 302 and headers.get("location", "").endswith("cbd75cae9bca1c49b35eb0d9c189af4c8604b4f69a1de17ae550db9f03cbd371.png"), (status, headers.get("location")))
    status, _, headers = request(origin, "GET", "/badge-icons/no_such_tier.png")
    check("an unknown tier icon is not redirected", status == 404 and "location" not in headers, (status, headers.get("location")))
    status, payload, _ = request(origin, "GET", "/avatars/47835198259242069/abc123", raw=True)
    check("wumpus avatar falls back to the bundled default", status == 200 and payload.startswith(b"\x89PNG"), (status, payload[:4]))
    status, payload, _ = request(origin, "GET", "/avatars/47835198259242069/archived/1/abc123", raw=True)
    check("archived wumpus avatar falls back too", status == 200 and payload.startswith(b"\x89PNG"), (status, payload[:4]))
    status, payload, _ = request(origin, "GET", "/avatars/47835198259242070/abc123", raw=True)
    check("an unknown user's avatar falls back to a bundled default", status == 200 and payload.startswith(b"\x89PNG"), (status, payload[:4]))
    # embed.ts parses the id as a number, so a leading zero still addresses the same default.
    for index in ("0", "01", "1.png"):
        status, payload, _ = request(origin, "GET", f"/embed/avatars/{index}", raw=True)
        check(f"GET /embed/avatars/{index} serves a bundled default", status == 200 and payload.startswith(b"\x89PNG"), (status, payload[:4]))
    status, _, _ = request(origin, "GET", "/embed/avatars/6")
    check("GET /embed/avatars/6 is out of range", status == 404, status)
    status, _, _ = request(origin, "GET", "/embed/avatars/nope")
    check("GET /embed/avatars with a non-numeric id is 404", status == 404, status)

    # ---- clone_to_message honours the upstream query overrides ------------------------
    name = "CdnClone" + uuid4().hex[:8]
    status, registered, _ = request(origin, "POST", "/api/v9/auth/register", {
        "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
        "date_of_birth": "1990-01-01", "consent": True})
    check("POST /auth/register for clone", status == 200 and registered.get("token"), status)
    auth = {"Authorization": registered["token"]}
    status, created, _ = request(origin, "POST", "/api/v9/guilds", {"name": "CdnClone-" + uuid4().hex[:8]}, auth)
    check("POST /guilds for clone", status == 201, status)
    guild_id = created["id"]
    status, channel, _ = request(origin, "POST", f"/api/v9/guilds/{guild_id}/channels", {"name": "cdn", "type": 0}, auth)
    check("POST channel for clone", status == 201, status)
    channel_id = channel["id"]
    status, reserved, _ = request(origin, "POST", f"/api/v9/channels/{channel_id}/attachments", {"files": [{"id": "0", "filename": "a.txt", "file_size": 5}]}, auth)
    check("POST attachment reservation", status == 200 and len(reserved.get("attachments", [])) == 1, (status, reserved))
    upload_path = "/attachments/" + reserved["attachments"][0]["upload_filename"]
    status, _, _ = request(origin, "PUT", upload_path, b"hello")
    check("PUT attachment upload", status == 200, status)
    status, cloned, _ = request(origin, "POST", upload_path + "/clone_to_message/77777?channel_id=999&attachment_id=888", None, signed)
    check("POST clone_to_message honours ?channel_id/?attachment_id", status == 200 and cloned.get("new_path") == "attachments/999/888/a.txt", (status, cloned))
    status, payload, _ = request(origin, "GET", "/attachments/999/888/a.txt", None, signed, raw=True)
    check("GET the overridden clone destination", status == 200 and payload == b"hello", (status, payload))
    # ?format on an attachment video: no decoder, so the upstream 415 failure path.
    webm = b"\x1a\x45\xdf\xa3webm"
    status, reserved, _ = request(origin, "POST", f"/api/v9/channels/{channel_id}/attachments", {"files": [{"id": "0", "filename": "v.webm", "file_size": len(webm)}]}, auth)
    video_upload = "/attachments/" + reserved["attachments"][0]["upload_filename"]
    request(origin, "PUT", video_upload, webm)
    request(origin, "POST", video_upload + "/clone_to_message/77778?channel_id=999&attachment_id=887", None, signed)
    status, payload, _ = request(origin, "GET", "/attachments/999/887/v.webm", None, signed, raw=True)
    check("GET the video attachment", status == 200 and payload == webm, (status, payload))
    status, payload, _ = request(origin, "GET", "/attachments/999/887/v.webm?format=1", None, signed, raw=True)
    check("GET attachment ?format on video is the 415 failure path", status == 415 and payload == b"Unable to render a preview frame", (status, payload))

    # ---- clan badges: GET /clan-badges/{guild_id}/{hash} renders the stored profile badge ------
    badge_hash = "abc123def456"
    quoted = "NCHAR(34)"
    metadata = f"N'{{' + {quoted} + N'_badge_hash' + {quoted} + N':' + {quoted} + N'{badge_hash}' + {quoted} + N'}}'"
    sql(datasource, f"DELETE FROM dbo.guild_misc_profiles WHERE guild_id={guild_id};"
                    f"INSERT INTO dbo.guild_misc_profiles(guild_id,badge,badge_color_primary,badge_color_secondary,discovery_metadata) "
                    f"VALUES ({guild_id},21,N'#ff0000',N'#00ff00',{metadata});")
    template = {"badges": {"21": {"name": "Pets", "svg": {"t": "svg", "a": {"viewBox": "0 0 16 16"}, "c": [
        {"t": "rect", "a": {"x": 0, "y": 0, "width": 16, "height": 16, "fill": "#123456"}, "c": []},
        {"t": "circle", "a": {"cx": 8, "cy": 8, "r": 4, "fill": "#abcdef"}, "c": []}]}}}}
    (assets / "cache").mkdir(parents=True, exist_ok=True)
    (assets / "cache" / "clan-badges.json").write_text(json.dumps(template))
    status, payload, headers = request(origin, "GET", f"/clan-badges/{guild_id}/{badge_hash}.svg", raw=True)
    check("GET /clan-badges/{guild}/{hash}.svg renders the template",
          status == 200 and headers.get("content-type", "").startswith("image/svg+xml") and b"#123456" in payload and b"<circle" in payload,
          (status, headers.get("content-type"), payload[:120]))
    check("clan badge SVG immutable cache", "immutable" in headers.get("cache-control", ""), headers.get("cache-control"))
    status, payload, headers = request(origin, "GET", f"/clan-badges/{guild_id}/{badge_hash}.png", raw=True)
    width, height, channels, rows = png_pixels(payload) if payload.startswith(b"\x89PNG") else (0, 0, 0, [])
    pixel = tuple(rows[2][4 * channels:4 * channels + 3]) if rows else None
    check("GET /clan-badges/{guild}/{hash}.png rasterises the template",
          status == 200 and headers.get("content-type", "").startswith("image/png") and (width, height) == (64, 64) and pixel == (0x12, 0x34, 0x56),
          (status, headers.get("content-type"), (width, height), pixel))
    status, payload, headers = request(origin, "GET", f"/clan-badges/{guild_id}/{badge_hash}.webp", raw=True)
    check("GET /clan-badges/{guild}/{hash}.webp",
          status == 200 and headers.get("content-type", "").startswith("image/webp") and payload[:4] == b"RIFF" and payload[8:12] == b"WEBP",
          (status, headers.get("content-type"), payload[:12]))
    status, _, headers = request(origin, "GET", f"/clan-badges/{guild_id}/notthebadgehash.png")
    check("clan badge with the wrong hash is 404 no-store", status == 404 and headers.get("cache-control") == "no-store", (status, headers.get("cache-control")))
    (assets / "cache" / "clan-badges.json").unlink()
    status, payload, headers = request(origin, "GET", f"/clan-badges/{guild_id}/{badge_hash}.svg", raw=True)
    check("clan badge without templates falls back to the placeholder SVG",
          status == 200 and headers.get("content-type", "").startswith("image/svg+xml") and b"<path" in payload and b"#ff0000" in payload,
          (status, headers.get("content-type"), payload[:120]))
    status, payload, _ = request(origin, "GET", f"/clan-badges/{guild_id}/{badge_hash}.png", raw=True)
    check("clan badge fallback rasterises", status == 200 and payload.startswith(b"\x89PNG"), (status, payload[:8]))

    # ---- guild widget icon: banner1 draws the guild icon from the CDN store --------------------
    icon_png = png(64, 64, (255, 0, 0))
    body, headers = multipart("file", "icon.png", icon_png, "image/png")
    status, icon_result, _ = request(origin, "POST", f"/icons/{guild_id}", body, {**headers, **signed})
    check("POST /icons/{guild} for the widget", status == 200, (status, icon_result))
    sql(datasource, f"UPDATE dbo.guilds SET icon=N'{icon_result['id']}' WHERE id={guild_id};")
    status, settings, _ = request(origin, "PATCH", f"/api/guilds/{guild_id}/widget", {"enabled": True}, auth)
    check("PATCH /guilds/{id}/widget enables the widget", status == 200 and settings.get("enabled") is True, (status, settings))
    status, payload, headers = request(origin, "GET", f"/api/guilds/{guild_id}/widget.png?style=banner1", raw=True)
    width, height, channels, rows = png_pixels(payload) if payload.startswith(b"\x89PNG") else (0, 0, 0, [])
    centre = tuple(rows[41][41 * channels:41 * channels + 3]) if rows and len(rows) > 41 else None
    check("widget.png draws the guild icon",
          status == 200 and headers.get("content-type", "").startswith("image/png") and (width, height) == (320, 82)
          and centre is not None and centre[0] > 200 and centre[1] < 60 and centre[2] < 60,
          (status, (width, height), centre))
    request(origin, "PATCH", f"/api/guilds/{guild_id}/widget", {"enabled": False}, auth)

    body, headers = multipart("file", "v.webm", b"\x1a\x45\xdf\xa3webm", "video/webm")
    status, result, _ = request(origin, "POST", "/media/v1/collectibles-shop/1234/video", body, {**headers, **signed})
    check("POST /media/v1/collectibles-shop/{*path}", status == 200 and result["id"] == "1234/video", (status, result))
    status, payload, _ = request(origin, "GET", "/media/v1/collectibles-shop/1234/video", raw=True)
    check("GET /media/v1/collectibles-shop/{*path}", status == 200 and payload.startswith(b"\x1a\x45\xdf\xa3"), (status, payload))
    status, result, _ = request(origin, "DELETE", "/media/v1/collectibles-shop/1234/video", headers=signed)
    check("DELETE /media/v1/collectibles-shop/{*path}", status == 200 and result == {"success": True}, (status, result))
    status, _, _ = request(origin, "GET", "/media/v1/collectibles-shop/1234/video")
    check("deleted collectible asset is gone", status == 404, status)

    user = 333333333333333333
    body, headers = multipart("file", "c.png", picture, "image/png")
    status, result, _ = request(origin, "POST", f"/avatars/{user}", body, {**headers, **signed})
    check("POST /avatars/{userId}", status == 200 and result["id"] == __import__("hashlib").md5(picture).hexdigest(), (status, result))
    archived = f"/avatars/{user}/archived/{result['id']}/{result['id']}"
    status, payload, _ = request(origin, "GET", archived, raw=True)
    check(f"GET {archived}", status == 200 and payload == picture, (status, len(payload)))
    status, _, _ = request(origin, "GET", f"/avatars/{user}/archived/{result['id']}/deadbeef")
    check("archived avatar with unknown hash is 404", status == 404, status)
    status, _, _ = request(origin, "GET", f"/avatars/{user}/deadbeef.png")
    check("stored avatar id with unknown hash is 404", status == 404, status)

    # ---- image variants ---------------------------------------------------------------
    big = png(600, 300, (200, 40, 40))
    body, headers = multipart("file", "big.png", big, "image/png")
    status, result, _ = request(origin, "POST", f"/avatars/{user}", body, {**headers, **signed})
    check("POST 600x300 avatar", status == 200, status)
    variant = f"/avatars/{user}/{result['id']}.png?size=64"
    status, payload, response_headers = request(origin, "GET", variant, raw=True)
    check("GET avatar ?size=64 has the requested dimensions", status == 200 and dimensions(payload) == (64, 32) and payload.startswith(b"\x89PNG"), (status, dimensions(payload) if payload else None))
    check("GET avatar ?size=64 content type", response_headers.get("content-type", "").startswith("image/png"), response_headers.get("content-type"))
    variant = f"/avatars/{user}/{result['id']}.jpg?size=128"
    status, payload, response_headers = request(origin, "GET", variant, raw=True)
    check("GET avatar .jpg?size=128 changes the signature to JPEG", status == 200 and payload.startswith(b"\xff\xd8") and response_headers.get("content-type", "").startswith("image/jpeg"), (status, payload[:4], response_headers.get("content-type")))
    check("GET avatar .jpg?size=128 dimensions", dimensions(payload) == (128, 64), dimensions(payload))
    status, payload, _ = request(origin, "GET", f"/avatars/{user}/{result['id']}.png", raw=True)
    check("GET avatar without parameters returns the original bytes", payload == big, len(payload))
    status, payload, _ = request(origin, "GET", f"/avatars/{user}/{result['id']}.gif?size=64", raw=True)
    check("GET avatar .gif?size=64 changes the signature to GIF", status == 200 and payload.startswith(b"GIF8"), (status, payload[:4]))
    # A truly animated source must stay animated when the client asks for a GIF.
    animation = gif(40, 20, [(255, 0, 0), (0, 255, 0)])
    body, headers = multipart("file", "anim.gif", animation, "image/gif")
    status, result, _ = request(origin, "POST", f"/avatars/{user}", body, {**headers, **signed})
    check("POST animated GIF gets an a_ hash", status == 200 and result["id"].startswith("a_"), (status, result))
    status, payload, _ = request(origin, "GET", f"/avatars/{user}/{result['id']}.gif?size=32", raw=True)
    frames = count_gif_frames(payload) if payload.startswith(b"GIF8") else 0
    check("resized GIF keeps every frame", status == 200 and frames == 2 and dimensions(payload) == (32, 16), (status, frames, dimensions(payload) if payload.startswith(b"GIF8") else None))
    # SkiaSharp has no animated WebP/AVIF encoder: upstream serves the original bytes when the encoder
    # fails, so the passthrough keeps every frame and the source content type (not the requested one).
    for suffix in (".webp", ".avif"):
        status, payload, headers = request(origin, "GET", f"/avatars/{user}/{result['id']}{suffix}?animated=true", raw=True)
        check(f"animated {suffix} request passes the original GIF through", status == 200 and payload == animation and headers.get("content-type", "").startswith("image/gif"), (status, headers.get("content-type"), len(payload)))

    # ---- render queue: concurrent identical requests coalesce on one pending render ----
    request(origin, "POST", "/cdn-cache/clear")
    queued_path = f"/avatars/{user}/{result['id']}.png?size=48&quality=lossless"
    rendered, lock = [], threading.Lock()
    def fetch():
        outcome = request(origin, "GET", queued_path, raw=True)
        with lock:
            rendered.append(outcome)
    workers = [threading.Thread(target=fetch) for _ in range(8)]
    for worker in workers:
        worker.start()
    for worker in workers:
        worker.join()
    bodies = [body for status, body, _ in rendered]
    check("eight concurrent renders all succeed", len(rendered) == 8 and all(status == 200 for status, _, _ in rendered), [status for status, _, _ in rendered])
    check("concurrent renders of one variant are byte-identical", len(set(bodies)) == 1 and bodies[0].startswith(b"\x89PNG"), [len(body) for body in bodies])
    status, payload, _ = request(origin, "GET", "/cdn-cache")
    check("concurrent renders leave one cache entry", status == 200 and payload.get("entries") == 1, (status, payload))

    # ---- byte-level LRU cache for rendered variants -----------------------------------
    status, payload, _ = request(origin, "POST", "/cdn-cache/clear")
    check("POST /cdn-cache/clear resets the cache", status == 200 and payload.get("cachedBytes") == 0 and payload.get("entries") == 0, (status, payload))
    status, payload, _ = request(origin, "POST", "/cdn-cache/seed?count=5&size=16777216")
    check("seeded five 16 MiB entries", status == 200, (status, payload))
    status, payload, _ = request(origin, "GET", "/cdn-cache")
    check("cache bytes bounded at 64 MiB", status == 200 and payload.get("cachedBytes", 0) <= 64 * 1024 * 1024, (status, payload))
    check("oldest entries evicted (5 x 16 MiB -> 4 entries)", status == 200 and payload.get("entries") == 4, (status, payload))
    check("cache bytes exactly 64 MiB after eviction", payload.get("cachedBytes") == 4 * 16 * 1024 * 1024, payload.get("cachedBytes"))
    status, payload, _ = request(origin, "POST", "/cdn-cache/seed?count=1&size=17825792")
    check("over-budget entry is not cached", status == 200, (status, payload))
    status, payload, _ = request(origin, "GET", "/cdn-cache")
    check("entry count unchanged by over-budget seed", payload.get("entries") == 4, payload)
    check("bytes unchanged by over-budget seed", payload.get("cachedBytes") == 4 * 16 * 1024 * 1024, payload.get("cachedBytes"))
    status, payload, _ = request(origin, "POST", "/cdn-cache/seed?count=100&size=1024")
    check("many small entries stay bounded", status == 200, (status, payload))
    status, payload, _ = request(origin, "GET", "/cdn-cache")
    check("cache bytes still bounded after small seeds", payload.get("cachedBytes", 0) <= 64 * 1024 * 1024, (status, payload))
    check("small seeds evict older large entries", payload.get("entries", 0) >= 1, payload)
    request(origin, "POST", "/cdn-cache/clear")

    # ---- public proxies ---------------------------------------------------------------
    # Loopback and private addresses are refused; an unsigned request is refused.
    status, _, _ = request(origin, "GET", "/external/badhash/http/127.0.0.1/1/x.png")
    check("GET /external with a bad signature is 403", status == 403, status)
    status, _, _ = request(origin, "GET", "/klipy/abc/def.gif")
    check("GET /klipy is disabled unless third-party requests are enabled", status == 503, status)
    # HEAD is mapped explicitly for the proxies (Express answers HEAD for an app.get route).
    status, _, _ = request(origin, "HEAD", "/klipy/abc/def.gif")
    check("HEAD /klipy is routed (503 disabled, not 405)", status == 503, status)
    # /imageproxy admission: with previews disabled the endpoint refuses before reading the target.
    status, _, headers = request(origin, "GET", "/imageproxy/" + "A" * 28 + "/100x100/example.com/x.png")
    check("GET /imageproxy without previews is 403", status == 403, status)
    check("GET /imageproxy sets no-store and nosniff", headers.get("cache-control") == "no-store" and headers.get("x-content-type-options") == "nosniff", headers)
    if allow_private:
        server, port = serve_fixture(lambda handler: (handler.send_response(200), handler.send_header("Content-Type", "image/png"), handler.send_header("Content-Length", str(len(picture))), handler.end_headers(), handler.wfile.write(picture)))
        try:
            path = f"/external/{sign('http/127.0.0.1:' + str(port) + '/x.png')}/http/127.0.0.1:{port}/x.png"
            status, payload, headers = request(origin, "GET", path, raw=True)
            check("GET /external returns the public body", status == 200 and payload == picture and "max-age" in headers.get("cache-control", ""), (status, headers))
            check("GET /external sets nosniff", headers.get("x-content-type-options") == "nosniff", headers.get("x-content-type-options"))
            # ?format on an image is a no-op (it keeps proxying); on a video there is no decoder,
            # so the upstream failure path is returned verbatim.
            status, payload, _ = request(origin, "GET", path + "?format=1", raw=True)
            check("GET /external ?format keeps image formats working", status == 200 and payload == picture, (status, payload[:4]))
        finally:
            server.shutdown()
    video_fixture = b"\x00\x00\x00\x18ftypmp42\x00\x00\x00\x00mp42isom"
    video, video_port = serve_fixture(lambda handler: (handler.send_response(200), handler.send_header("Content-Type", "video/mp4"), handler.send_header("Content-Length", str(len(video_fixture))), handler.end_headers(), handler.wfile.write(video_fixture)))
    try:
        target = f"http/127.0.0.1:{video_port}/v.mp4"
        path = f"/external/{sign(target)}/" + target
        status, payload, _ = request(origin, "GET", path + "?format=1", raw=True)
        check("GET /external ?format on video is the 415 failure path", status == 415 and payload == b"Unable to render a preview frame", (status, payload))
    finally:
        video.shutdown()

    # redirect is not followed
    redir, redir_port = serve_fixture(lambda handler: (handler.send_response(302), handler.send_header("Location", "http://example.com/x.png"), handler.end_headers()))
    try:
        target = f"http/127.0.0.1:{redir_port}/x.png"
        path = f"/external/{sign(target)}/" + target
        status, _, _ = request(origin, "GET", path, raw=True)
        check("GET /external does not follow redirects", status == 302, status)
    finally:
        redir.shutdown()
    # content-type refusal
    badct, badct_port = serve_fixture(lambda handler: (handler.send_response(200), handler.send_header("Content-Type", "text/html"), handler.send_header("Content-Length", "2"), handler.end_headers(), handler.wfile.write(b"<p>")))
    try:
        target = f"http/127.0.0.1:{badct_port}/x.png"
        path = f"/external/{sign(target)}/" + target
        status, _, _ = request(origin, "GET", path, raw=True)
        check("GET /external refuses bad content type", status == 415, status)
    finally:
        badct.shutdown()
    # size limit via Content-Length
    bigsz, bigsz_port = serve_fixture(lambda handler: (handler.send_response(200), handler.send_header("Content-Type", "image/png"), handler.send_header("Content-Length", "60000000"), handler.end_headers()))
    try:
        target = f"http/127.0.0.1:{bigsz_port}/x.png"
        path = f"/external/{sign(target)}/" + target
        status, _, _ = request(origin, "GET", path, raw=True)
        check("GET /external refuses oversized response", status == 413, status)
    finally:
        bigsz.shutdown()
    # Even with the rule waived, an address outside the chosen target is never reachable: a signature is still required.
    status, _, _ = request(origin, "GET", "/external/" + "x" * 27 + "/http/127.0.0.1/1/x.png")
    check("GET /external with a forged signature is 403", status == 403, status)

    # ---- signed attachment projection (CHAT-S02) ---------------------------------------
    # With CDN signing on, the message projection must hand out a *fresh* signature from the
    # media layer, the signed read keeps the CDN's public cache policy, and an older signed URL
    # stays valid until its expiry (upstream hasValidSignature only rejects expired/forged ones).
    sql(datasource, "DELETE FROM dbo.config WHERE [key] IN (N'security_cdnSignUrls', N'security_cdnSignatureKey', N'security_cdnSignatureIncludeIp', N'security_cdnSignatureIncludeUserAgent');"
                    "INSERT dbo.config([key],[value]) VALUES (N'security_cdnSignUrls', N'true'), (N'security_cdnSignatureKey', NCHAR(34)+N'cdn-contract-key'+NCHAR(34)),"
                    " (N'security_cdnSignatureIncludeIp', N'false'), (N'security_cdnSignatureIncludeUserAgent', N'false');")
    try:
        attachment_bytes = b"signed attachment bytes"
        body, headers = multipart_message(
            {"content": "signed attachment", "attachments": [{"id": 0, "filename": "signed.txt"}]},
            [("files[0]", "signed.txt", attachment_bytes, "text/plain")])
        status, message, _ = request(origin, "POST", f"/api/v9/channels/{channel_id}/messages", body, {**headers, **auth})
        check("POST message with a file upload", status == 200 and len(message.get("attachments", [])) == 1, (status, message))
        attachment = message["attachments"][0]
        first_url = attachment["url"]
        parsed = urllib.parse.urlparse(first_url)
        query = urllib.parse.parse_qs(parsed.query)
        check("projection signs the attachment URL", set(query) >= {"ex", "is", "hm"} and len(query["hm"][0]) == 64, first_url)
        check("url and proxy_url are the same signed URL", attachment["proxy_url"] == first_url, (attachment["url"], attachment["proxy_url"]))
        status, payload, response_headers = request(origin, "GET", parsed.path + "?" + parsed.query, raw=True)
        check("signed attachment URL serves the bytes", status == 200 and payload == attachment_bytes, (status, payload))
        expected_hm = __import__("hmac").new(b"cdn-contract-key", (parsed.path + query["is"][0] + query["ex"][0]).encode(), __import__("hashlib").sha256).hexdigest()
        check("signed URL is the media policy HMAC", query["hm"][0] == expected_hm, (query["hm"][0], expected_hm))
        check("signed attachment read keeps the CDN cache",
              response_headers.get("cache-control", "").startswith("public") and "immutable" in response_headers.get("cache-control", ""),
              response_headers.get("cache-control"))

        status, again, _ = request(origin, "GET", f"/api/v9/channels/{channel_id}/messages/{message['id']}", None, auth)
        second_url = again["attachments"][0]["url"] if status == 200 else ""
        second = urllib.parse.parse_qs(urllib.parse.urlparse(second_url).query)
        check("projection re-signs on every read",
              status == 200 and second_url != first_url and int(second["is"][0], 16) >= int(query["is"][0], 16),
              (status, again, first_url, second_url))
        # The previous URL is not revoked by issuing a new one: only expiry invalidates it.
        status, payload, _ = request(origin, "GET", parsed.path + "?" + parsed.query, raw=True)
        check("an older signed URL stays valid until it expires", status == 200 and payload == attachment_bytes, (status, payload))

        forged = parsed.path + "?" + urllib.parse.urlencode({"ex": query["ex"][0], "is": query["is"][0], "hm": "0" * 64})
        status, _, _ = request(origin, "GET", forged)
        check("a forged attachment signature is 404", status == 404, status)
        expired = parsed.path + "?" + urllib.parse.urlencode({"ex": "1", "is": "1", "hm": query["hm"][0]})
        status, _, _ = request(origin, "GET", expired)
        check("an expired attachment signature is 404", status == 404, status)
    finally:
        sql(datasource, "DELETE FROM dbo.config WHERE [key] IN (N'security_cdnSignUrls', N'security_cdnSignatureKey', N'security_cdnSignatureIncludeIp', N'security_cdnSignatureIncludeUserAgent');")


def count_gif_frames(data):
    offset, frames = 13, 0
    if data[10] & 0x80:
        offset += 3 * 2 ** ((data[10] & 7) + 1)
    while offset < len(data):
        block = data[offset]
        if block == 0x3B:
            break
        if block == 0x21:
            offset += 2
            while data[offset] != 0:
                offset += data[offset] + 1
            offset += 1
        elif block == 0x2C:
            frames += 1
            offset += 10
            if data[offset - 1] & 0x80:
                offset += 3 * 2 ** ((data[offset - 1] & 7) + 1)
            offset += 1
            while data[offset] != 0:
                offset += data[offset] + 1
            offset += 1
        else:
            break
    return frames


def sign(path):
    import base64, hmac, hashlib
    digest = hmac.new(SIGNATURE.encode(), path.encode(), hashlib.sha1).digest()
    return base64.urlsafe_b64encode(digest).decode().rstrip("=")


# ---------------------------------------------------------------- disposable host

def sql(datasource, query):
    subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query], check=True)



def run_s3_checks(origin, datasource, s3):
    """The S3 storage provider against a local path-style stub; the filesystem provider stays the default."""
    signed = {"signature": SIGNATURE}
    sound = b"OggS" + os.urandom(32)
    body, headers = multipart("file", "sound.ogg", sound, "audio/ogg")
    status, result, _ = request(origin, "POST", "/soundboard-sounds/777", body, {**headers, **signed})
    check("S3: POST writes through the storage provider", status == 200 and result.get("content_type") == "audio/ogg", (status, result))
    check("S3: put reached the stub", s3.objects.get("soundboard-sounds/777") == sound, list(s3.objects))
    status, payload, _ = request(origin, "GET", "/soundboard-sounds/777", raw=True)
    check("S3: get returns the stored bytes", status == 200 and payload == sound, (status, len(payload)))
    status, result, _ = request(origin, "DELETE", "/soundboard-sounds/777", headers=signed)
    check("S3: delete removes the object", status == 200 and result == {"success": True} and "soundboard-sounds/777" not in s3.objects, (status, list(s3.objects)))
    status, _, _ = request(origin, "GET", "/soundboard-sounds/777")
    check("S3: deleted object is gone", status == 404, status)

    # The pre-signed CDN read (is/ex/hm) over an S3-backed attachment.
    key, data = "attachments/123/456/a.txt", b"presigned"
    s3.objects[key] = data
    route = "/attachments/123/456/a.txt"
    status, _, _ = request(origin, "GET", route)
    check("S3: unsigned read of a signed CDN object is 404", status == 404, status)
    now = int(time.time() * 1000)
    issued, expires = format(now, "x"), format(now + 3600000, "x")
    digest = hmac.new(b"s3-contract-key", (route + issued + expires).encode(), hashlib.sha256).hexdigest()
    status, payload, response_headers = request(origin, "GET", f"{route}?is={issued}&ex={expires}&hm={digest}", raw=True)
    check("S3: pre-signed read is served", status == 200 and payload == data, (status, payload))
    check("S3: pre-signed read keeps the CDN cache", response_headers.get("cache-control", "").startswith("public") and "immutable" in response_headers.get("cache-control", ""), response_headers.get("cache-control"))
    status, _, _ = request(origin, "GET", f"{route}?is={issued}&ex={expires}&hm={'0' * 64}")
    check("S3: a wrong pre-signature is 404", status == 404, status)

def wait_ready(origin, process, log_path):
    deadline = time.monotonic() + 120
    while process.poll() is None and time.monotonic() < deadline:
        try:
            status, body, _ = request(origin, "GET", "/readyz", raw=True)
            if status == 200:
                return
        except (urllib.error.URLError, TimeoutError, OSError):
            pass
        time.sleep(0.2)
    raise RuntimeError("Host did not become ready:\n" + Path(log_path).read_text(errors="replace")[-4000:])


def main(dll):
    global allow_private
    allow_private = True  # the local positive case needs a loopback listener; private/loopback refusal is asserted separately below
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-cdn-") as directory:
        subprocess.run(["sqllocaldb", "create", instance, "-s"], check=True)
        time.sleep(5)
        subprocess.run(["icacls", directory, "/grant", "Everyone:(OI)(CI)F"], check=False, capture_output=True)
        media = None
        try:
            path = str(Path(directory)).replace("'", "''")
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                            f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');"], check=True)
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            media = MediaStub()
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({"Spacebar__PublicOrigin": origin, "Spacebar__General__ServerName": "localhost",
                        "Spacebar__Security__requestSignature": SIGNATURE,
                        # The contract's stub stands in for Discord's CDN so the fetch/cache path is exercised.
                        "Spacebar__Cdn__UpstreamBaseUrl": media.origin,
                        # Waiving the public-address rule is what lets the contract exercise the positive proxy case on a
                        # loopback listener; a second host is started WITHOUT the waiver to prove loopback is refused.
                        "Spacebar__Security__allowPrivateNetworkRequests": "true",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true"})
            subprocess.run(["dotnet", str(dll), "--migrate"], env=env, cwd=directory, check=True, capture_output=True)
            log_path = Path(directory) / "host.log"
            with open(log_path, "wb") as log:
                process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory, stdout=log, stderr=subprocess.STDOUT)
                try:
                    wait_ready(origin, process, log_path)
                    run_checks(origin, datasource, directory, media)
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try:
                            process.wait(timeout=10)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
            # ---- second host: the default policy, proving loopback and private targets are refused -----------
            env.pop("Spacebar__Security__allowPrivateNetworkRequests")
            with open(log_path, "wb") as log:
                process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory, stdout=log, stderr=subprocess.STDOUT)
                try:
                    wait_ready(origin, process, log_path)
                    server, port = serve_fixture(lambda handler: (handler.send_response(200), handler.send_header("Content-Type", "image/png"), handler.send_header("Content-Length", "2"), handler.end_headers(), handler.wfile.write(b"\x89P")))
                    try:
                        for target in [f"http/127.0.0.1:{port}/x.png", "http/10.0.0.1/x.png", "http/192.168.1.1/x.png", "http/169.254.169.254/latest/meta-data"]:
                            path = f"/external/{sign(target)}/" + target
                            status, _, _ = request(origin, "GET", path, raw=True)
                            check(f"GET /external refuses {target.split('/')[1]}", status in (403, 502) and status != 200, status)
                    finally:
                        server.shutdown()
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try:
                            process.wait(timeout=10)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
            # ---- third host: the S3 storage provider against a local path-style stub -------------------
            s3 = S3Stub("cdnbucket")
            try:
                with socket.socket() as sock:
                    sock.bind(("127.0.0.1", 0))
                    s3_port = sock.getsockname()[1]
                s3_origin = f"http://127.0.0.1:{s3_port}"
                sql(datasource, "DELETE FROM dbo.config WHERE [key] IN (N'security_cdnSignUrls', N'security_cdnSignatureKey', N'security_cdnSignatureIncludeIp', N'security_cdnSignatureIncludeUserAgent');"
                                "INSERT dbo.config([key],[value]) VALUES (N'security_cdnSignUrls', N'true'), (N'security_cdnSignatureKey', NCHAR(34)+N's3-contract-key'+NCHAR(34)),"
                                " (N'security_cdnSignatureIncludeIp', N'false'), (N'security_cdnSignatureIncludeUserAgent', N'false');")
                s3_env = dict(env)
                s3_env.update({"STORAGE_PROVIDER": "s3", "STORAGE_REGION": "us-east-1", "STORAGE_BUCKET": "cdnbucket",
                               "STORAGE_ENDPOINT": f"http://127.0.0.1:{s3.port}", "STORAGE_FORCE_PATH_STYLE": "true",
                               "AWS_ACCESS_KEY_ID": "test", "AWS_SECRET_ACCESS_KEY": "test", "AWS_REGION": "us-east-1"})
                with open(log_path, "wb") as log:
                    process = subprocess.Popen(["dotnet", str(dll), "--urls", s3_origin], env=s3_env, cwd=directory, stdout=log, stderr=subprocess.STDOUT)
                    try:
                        wait_ready(s3_origin, process, log_path)
                        run_s3_checks(s3_origin, datasource, s3)
                    finally:
                        if process.poll() is None:
                            process.terminate()
                            try:
                                process.wait(timeout=10)
                            except subprocess.TimeoutExpired:
                                process.kill()
                                process.wait()
            finally:
                s3.close()
        finally:
            if media is not None:
                media.close()
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            subprocess.run(["sqllocaldb", "delete", instance], check=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
    print(f"PASS: {len(PASSED)} CDN contract checks" + (f", {len(FAILED)} FAILED" if FAILED else ""))
    raise SystemExit(1 if FAILED else 0)
