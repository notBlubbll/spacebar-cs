"""GIF provider surface contract for a disposable SpacebarCheck LocalDB host.

Starts a loopback stand-in for api.klipy.com and api.tenor.com, points the host at it
through Spacebar:Integrations:Gifs:{Klipy,Tenor}:baseUrl, and exercises every GIF route,
provider selection, caching, the 503/502 error paths and the /api/admin/gifs round trip.
No real provider key is ever used.

    python Test/Spacebar.Server/contracts/gifs_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
import collections
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import subprocess
import tempfile
import threading
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host, sql

MEDIA = "https://media.example.test"
SEARCH_MESSAGE = "This GIF provider is not configured. Ask the instance administrator to enable it."
CONFIGURED_MESSAGE = "This GIF provider is not configured."
UNAVAILABLE_MESSAGE = "The GIF provider is temporarily unavailable."
SEARCH_FAILED_MESSAGE = "The GIF provider could not complete the search. Try again or choose another provider."


def http(origin, method, path, token=None, body=None, raw=False):
    data = None if body is None else json.dumps(body).encode()
    extra = {"Content-Type": "application/json"}
    if token:
        extra["Authorization"] = token
    url = (path if raw else "/api/v9" + path)
    request = Request(origin + url, data=data, method=method, headers=extra)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        payload = response.read()
        kind = response.headers.get("Content-Type", "")
        parsed = json.loads(payload) if payload and "application/json" in kind else None
        return response.status, parsed


# ---------------------------------------------------------------- provider stub

def info(name, width, height):
    return {"url": f"{MEDIA}/{name}.gif", "width": width, "height": height, "size": 100}


def klipy_item(i):
    return {
        "id": i,
        "slug": f"slug-{i}",
        "title": f"Klipy {i}",
        "file": {
            "hd": {kind: info(f"hd-{kind}-{i}", 10 + n, 20 + n) for n, kind in enumerate(("gif", "mp4", "webm", "webp"))},
            "md": {kind: info(f"md-{kind}-{i}", 20 + n, 30 + n) for n, kind in enumerate(("gif", "mp4", "webm", "webp"))},
            "sm": {kind: info(f"sm-{kind}-{i}", 30 + n, 40 + n) for n, kind in enumerate(("gif", "mp4", "webm", "webp"))},
        },
        "tags": [],
        "type": "gif",
        "blur_preview": "",
    }


def tenor_item(i):
    return {
        "id": f"tenor{i}",
        "title": f"Tenor {i}",
        "itemurl": f"https://tenor.com/view/{i}",
        "media": [{
            "gif": {"url": f"{MEDIA}/t-gif-{i}.gif", "dims": [100 + i, 200 + i]},
            "tinywebm": {"url": f"{MEDIA}/t-tinywebm-{i}.webm", "dims": [50, 60], "preview": f"{MEDIA}/t-preview-{i}.webp"},
            "mp4": {"url": f"{MEDIA}/t-mp4-{i}.mp4", "dims": [70, 80]},
            "webp": {"url": f"{MEDIA}/t-webp-{i}.webp", "dims": [40, 50]},
        }],
    }


class GifStub:
    """One loopback listener for both providers; the path family decides which."""

    def __init__(self):
        self.hits = collections.Counter()
        self.queries = []
        self.behavior = "ok"
        stub = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def end_headers(self):
                # The API host's HttpClient pools connections; close each one explicitly so a
                # parallel contract run cannot race a reused connection against this stub.
                self.send_header("Connection", "close")
                super().end_headers()

            def do_GET(self):
                stub.handle(self)

            def log_message(self, fmt, *args):
                return

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.origin = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self):
        self.server.shutdown()

    def handle(self, handler):
        parsed = urlparse(handler.path)
        query = {k: v[0] for k, v in parse_qs(parsed.query, keep_blank_values=True).items()}
        parts = [part for part in parsed.path.split("/") if part]
        if parts[:2] == ["api", "v1"] and len(parts) >= 5 and parts[3] == "gifs":
            provider, endpoint = "klipy", parts[4]
        elif parts[:1] == ["v1"] and len(parts) >= 2:
            provider, endpoint = "tenor", parts[1]
        else:
            handler.send_response(404)
            handler.send_header("Content-Length", "0")
            handler.end_headers()
            return
        self.hits[(provider, endpoint)] += 1
        self.queries.append((provider, endpoint, query))
        if self.behavior == "http500":
            handler.send_response(500)
            handler.send_header("Content-Length", "0")
            handler.end_headers()
            return
        if self.behavior == "invalid_json":
            body = b"not json"
        elif self.behavior == "invalid_shape":
            body = json.dumps({"result": False, "data": {}} if provider == "klipy" else {"results": "nope", "tags": "nope"}).encode()
        else:
            body = json.dumps(self.payload(provider, endpoint, query)).encode()
        handler.send_response(200)
        handler.send_header("Content-Type", "application/json")
        handler.send_header("Content-Length", str(len(body)))
        handler.end_headers()
        handler.wfile.write(body)

    @staticmethod
    def payload(provider, endpoint, query):
        if provider == "klipy":
            if endpoint == "categories":
                return {"result": True, "data": {"locale": query.get("locale", "en"), "categories": [
                    {"category": "c1", "query": "cats", "preview_url": f"{MEDIA}/cat1.gif"},
                    {"category": "c2", "query": "dogs", "preview_url": f"{MEDIA}/dog1.gif"},
                    {"category": "c3", "query": "owls", "preview_url": f"{MEDIA}/owl1.gif"},
                ]}}
            return {"result": True, "data": {"current_page": 1, "per_page": int(query.get("per_page", "5")),
                                              "has_next": False, "data": [klipy_item(i) for i in range(1, 6)]}}
        if endpoint == "categories":
            return {"tags": [{"searchterm": "cats", "image": f"{MEDIA}/tcat.gif"},
                             {"searchterm": "dogs", "image": f"{MEDIA}/tdog.gif"}]}
        if endpoint == "search_suggestions":
            return {"results": ["cat", "cats", "caterpillar", "catfish"]}
        return {"results": [tenor_item(i) for i in range(1, 6)]}


# ---------------------------------------------------------------- host helpers

def register(origin, label):
    name = "Gif" + label + uuid4().hex[:8]
    status, result = http(origin, "POST", "/auth/register", body={
        "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
        "date_of_birth": "1990-01-01", "consent": True,
    })
    assert status == 200, (status, result)
    status, me = http(origin, "GET", "/auth/whoami", result["token"])
    assert status == 200, (status, me)
    return result["token"], int(me["id"])


def set_config(datasource, key, json_value):
    """One MERGE fed on stdin, so a path's slashes and quotes never touch sqlcmd's command line."""
    literal = json_value.replace("'", "''")
    query = ("SET NOCOUNT ON;\nMERGE dbo.config AS t USING (SELECT N'" + key + "' AS [key]) AS s ON t.[key] = s.[key] "
             "WHEN MATCHED THEN UPDATE SET [value] = N'" + literal + "' "
             "WHEN NOT MATCHED THEN INSERT ([key], [value]) VALUES (N'" + key + "', N'" + literal + "');\nGO\n")
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b"],
                            input=query, capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)


def run_contract(origin, datasource, stub):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, raw=False):
        nonlocal checks
        status, result = http(origin, method, path, token, body, raw)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def query(provider, endpoint, index=-1):
        matches = [q for p, e, q in stub.queries if p == provider and e == endpoint]
        return matches[index]

    operator, operator_id = register(origin, "Operator")
    plain, _ = register(origin, "Plain")
    sql(datasource, f"UPDATE dbo.users SET rights = 1 WHERE id = {operator_id};")

    # ============================================================== admin: initial
    initial = call("GET", "/admin/gifs", operator)
    assert initial["enabled"] is True and initial["defaultProvider"] == "klipy", initial
    assert initial["klipy"] == {"enabled": False, "key_set": False}, initial   # IntegrationDefaults seeds false
    assert initial["tenor"] == {"enabled": True, "key_set": False}, initial
    assert initial["providers"] == {}, initial
    assert call("GET", "/admin/gifs", plain, expected=403)["code"] == 50013
    assert call("GET", "/admin/gifs", expected=400)["code"] == 40001

    # ============================================================== admin: validation
    for bad in ({"nope": 1}, {"enabled": "yes"}, {"defaultProvider": "bogus"},
                {"klipy": {"nope": 1}}, {"klipy": {"enabled": "yes"}},
                {"klipy": {"apiKey": "has space"}}, {"klipy": {"apiKey": "a/b"}},
                {"klipy": {"apiKey": "x" * 513}}, {"klipy": {"clearKey": "yes"}}):
        result = call("PATCH", "/admin/gifs", operator, bad, expected=400)
        assert result["code"] == 50035, (bad, result)
    assert call("PATCH", "/admin/gifs", plain, {"enabled": True}, expected=403)["code"] == 50013

    # ============================================================== admin: enable both
    configured = call("PATCH", "/admin/gifs", operator, {
        "enabled": True, "defaultProvider": "klipy",
        "klipy": {"enabled": True, "apiKey": "contract-klipy-key"},
        "tenor": {"enabled": True, "apiKey": "contract-tenor-key"},
    })
    assert configured["enabled"] is True and configured["defaultProvider"] == "klipy", configured
    assert configured["klipy"] == {"enabled": True, "key_set": True}, configured
    assert configured["tenor"] == {"enabled": True, "key_set": True}, configured
    assert set(configured["providers"]) == {"klipy", "tenor"}, configured
    assert "contract-klipy-key" not in json.dumps(configured) and "contract-tenor-key" not in json.dumps(configured), configured

    # ============================================================== providers + fallback
    listed = call("GET", "/gifs/providers", operator)
    assert listed == {"defaultProvider": "klipy", "providers": {"klipy": {"available": True}, "tenor": {"available": True}}}, listed
    assert call("GET", "/gifs/providers", expected=400)["code"] == 40001
    discovery = call("GET", "/_spacebar/api/v1/integrations/gif", raw=True)
    assert discovery == {"providers": {"klipy": {"available": True}, "tenor": {"available": True}}}, discovery

    # ============================================================== Klipy
    stub.hits.clear()
    result = call("GET", "/gifs/search?q=cat&provider=klipy", operator)
    assert len(result) == 5 and result[0] == {
        "id": "1", "title": "Klipy 1", "url": "https://klipy.com/gifs/slug-1",
        "src": f"{MEDIA}/sm-gif-1.gif", "gif_src": f"{MEDIA}/hd-gif-1.gif",
        "width": 30, "height": 40, "preview": f"{MEDIA}/hd-gif-1.gif",
    }, result[0]
    sent = query("klipy", "search")
    assert sent["q"] == "cat" and sent["locale"] == "en" and sent["per_page"] == "50", sent
    call("GET", "/gifs/search?q=cat&provider=klipy&locale=fr&limit=2", operator)
    sent = query("klipy", "search")
    assert sent["locale"] == "fr" and sent["per_page"] == "2", sent
    assert len(call("GET", "/gifs/search?q=cat&provider=klipy&limit=2", operator)) == 2
    assert len(call("GET", "/gifs/search?q=cat&provider=klipy&limit=0", operator)) == 5
    assert len(call("GET", "/gifs/search?q=cat&provider=klipy&limit=-3", operator)) == 1
    # media_format: search defaults to gif; webm maps to webm; anything else to mp4
    assert call("GET", "/gifs/search?q=cat&provider=klipy&media_format=webm", operator)[0]["src"] == f"{MEDIA}/sm-webm-1.gif"
    assert call("GET", "/gifs/search?q=cat&provider=klipy&media_format=mediumgif", operator)[0]["src"] == f"{MEDIA}/sm-mp4-1.gif"
    # trending-gifs has no media_format default -> mp4; trending uses the query value. Each call uses a
    # distinct locale because the cache key normalises a missing media_format to "gif" while the
    # conversion uses the raw value, so the first call for a locale wins.
    assert call("GET", "/gifs/trending-gifs?provider=klipy&locale=t1", operator)[0]["src"] == f"{MEDIA}/sm-mp4-1.gif"
    assert call("GET", "/gifs/trending-gifs?provider=klipy&locale=t2&media_format=gif", operator)[0]["src"] == f"{MEDIA}/sm-gif-1.gif"
    trending = call("GET", "/gifs/trending?provider=klipy&locale=t3", operator)
    assert [c["name"] for c in trending["categories"]] == ["cats", "dogs", "owls"], trending
    assert trending["categories"][0]["src"] == f"{MEDIA}/cat1.gif", trending
    assert trending["gifs"][0]["src"] == f"{MEDIA}/sm-mp4-1.gif", trending["gifs"][0]
    assert query("klipy", "trending")["per_page"] == "50"
    assert query("klipy", "categories")["locale"] == "t3"
    assert call("GET", "/gifs/trending-search?provider=klipy", operator) == ["cats", "dogs", "owls"]
    assert call("GET", "/gifs/trending-search?provider=klipy&limit=2", operator) == ["cats", "dogs"]
    assert call("GET", "/gifs/suggest?q=cat&provider=klipy", operator) == []   # Klipy has no suggest

    # caching: trending gifs 1h, categories 24h; search is never cached
    stub.hits.clear()
    call("GET", "/gifs/trending-gifs?provider=klipy&locale=cache", operator)
    call("GET", "/gifs/trending-gifs?provider=klipy&locale=cache", operator)
    assert stub.hits[("klipy", "trending")] == 1, stub.hits
    call("GET", "/gifs/trending-search?provider=klipy&locale=cache2", operator)
    call("GET", "/gifs/trending-search?provider=klipy&locale=cache2", operator)
    assert stub.hits[("klipy", "categories")] == 1, stub.hits
    call("GET", "/gifs/search?q=cache&provider=klipy", operator)
    call("GET", "/gifs/search?q=cache&provider=klipy", operator)
    assert stub.hits[("klipy", "search")] == 2, stub.hits

    # ============================================================== Tenor
    stub.hits.clear()
    result = call("GET", "/gifs/search?q=cat&provider=tenor", operator)
    assert result[0] == {
        "id": "tenor1", "title": "Tenor 1", "url": "https://tenor.com/view/1",
        "src": f"{MEDIA}/t-tinywebm-1.webm", "gif_src": f"{MEDIA}/t-gif-1.gif",
        "width": 50, "height": 60, "preview": f"{MEDIA}/t-preview-1.webp",
    }, result[0]
    sent = query("tenor", "search")
    assert sent["q"] == "cat" and sent["locale"] == "en_US" and sent["limit"] == "50" and sent["key"] == "contract-tenor-key", sent
    assert call("GET", "/gifs/search?q=cat&provider=tenor&media_format=gif", operator)[0]["src"] == f"{MEDIA}/t-gif-1.gif"
    assert call("GET", "/gifs/search?q=cat&provider=tenor&media_format=gif", operator)[0]["preview"] == f"{MEDIA}/t-gif-1.gif"
    assert call("GET", "/gifs/search?q=cat&provider=tenor&media_format=mediumgif", operator)[0]["src"] == f"{MEDIA}/t-tinywebm-1.webm"
    # trending-gifs defaults to gif for Tenor (unlike Klipy's mp4)
    assert call("GET", "/gifs/trending-gifs?provider=tenor", operator)[0]["src"] == f"{MEDIA}/t-gif-1.gif"
    assert query("tenor", "trending")["limit"] == "50"
    trending = call("GET", "/gifs/trending?provider=tenor", operator)
    assert [c["name"] for c in trending["categories"]] == ["cats", "dogs"], trending
    assert query("tenor", "categories")["type"] == "featured"
    assert call("GET", "/gifs/trending-search?provider=tenor", operator) == ["cats", "dogs"]
    suggestions = call("GET", "/gifs/suggest?q=ca&provider=tenor&limit=2", operator)
    assert suggestions == ["cat", "cats"], suggestions
    assert query("tenor", "search_suggestions")["limit"] == "2"
    assert call("GET", "/gifs/suggest?q=ca&provider=tenor&limit=99", operator) == ["cat", "cats", "caterpillar", "catfish"]
    assert query("tenor", "search_suggestions")["limit"] == "10"
    assert call("GET", "/gifs/suggest?q=&provider=tenor", operator) == []

    stub.hits.clear()
    call("GET", "/gifs/trending-gifs?provider=tenor&locale=cache", operator)
    call("GET", "/gifs/trending-gifs?provider=tenor&locale=cache", operator)
    assert stub.hits[("tenor", "trending")] == 1, stub.hits
    call("GET", "/gifs/trending-search?provider=tenor&locale=cache2", operator)
    call("GET", "/gifs/trending-search?provider=tenor&locale=cache2", operator)
    assert stub.hits[("tenor", "categories")] == 1, stub.hits

    # ============================================================== query validation
    assert call("GET", "/gifs/search?provider=tenor&q=" + "x" * 201, operator, expected=400)["errors"]["q"]["_errors"][0]["code"] == "BASE_TYPE_BAD_LENGTH"
    assert call("GET", "/gifs/search?q=x&provider=" + "p" * 33, operator, expected=400)["errors"]["provider"]["_errors"][0]["code"] == "BASE_TYPE_BAD_LENGTH"
    assert call("GET", "/gifs/search?q=x&media_format=nope", operator, expected=400)["errors"]["media_format"]["_errors"][0]["code"] == "BASE_TYPE_CHOICES"
    assert call("GET", "/gifs/search?q=x&limit=abc", operator, expected=400)["errors"]["limit"]["_errors"][0]["code"] == "BASE_TYPE_INVALID"
    assert call("GET", "/gifs/search", operator, expected=400)["errors"]["q"]["_errors"][0]["code"] == "BASE_TYPE_REQUIRED"
    # trending does not declare media_format, so an unknown one is not a choices error (the provider still gets it)
    call("GET", "/gifs/trending?provider=klipy&media_format=nope", operator)

    # ============================================================== provider errors (502)
    stub.behavior = "http500"
    for path, message in (("/gifs/search?q=err&provider=klipy&locale=e1", SEARCH_FAILED_MESSAGE),
                          ("/gifs/trending-gifs?provider=klipy&locale=e2", UNAVAILABLE_MESSAGE),
                          ("/gifs/trending?provider=klipy&locale=e3", UNAVAILABLE_MESSAGE),
                          ("/gifs/search?q=err&provider=tenor&locale=e4", SEARCH_FAILED_MESSAGE)):
        assert call("GET", path, operator, expected=502) == {"message": message}, path
    assert call("GET", "/gifs/suggest?q=e&provider=tenor&locale=e5", operator) == []
    assert call("GET", "/gifs/trending-search?provider=tenor&locale=e6", operator) == []
    stub.behavior = "invalid_json"
    assert call("GET", "/gifs/search?q=bad&provider=klipy&locale=e7", operator, expected=502) == {"message": SEARCH_FAILED_MESSAGE}
    stub.behavior = "invalid_shape"
    assert call("GET", "/gifs/search?q=bad&provider=klipy&locale=e8", operator, expected=502) == {"message": SEARCH_FAILED_MESSAGE}
    assert call("GET", "/gifs/search?q=bad&provider=tenor&locale=e9", operator, expected=502) == {"message": SEARCH_FAILED_MESSAGE}
    stub.behavior = "ok"

    # ============================================================== selection + disable
    # An unknown provider id falls back to the default.
    assert call("GET", "/gifs/search?q=cat&provider=bogus", operator)[0]["id"] == "1"
    # Prefer tenor, disable it: the default falls back to the first available (klipy).
    call("PATCH", "/admin/gifs", operator, {"defaultProvider": "tenor", "tenor": {"enabled": False}})
    assert call("GET", "/gifs/providers", operator)["defaultProvider"] == "klipy"
    assert call("GET", "/gifs/search?q=cat", operator)[0]["id"] == "1"   # no provider -> default klipy
    # Both disabled: providers {} and the 503 messages.
    call("PATCH", "/admin/gifs", operator, {"klipy": {"enabled": False}})
    assert call("GET", "/gifs/providers", operator) == {"defaultProvider": "tenor", "providers": {}}, call("GET", "/gifs/providers", operator)
    assert call("GET", "/gifs/search?q=cat", operator, expected=503) == {"message": SEARCH_MESSAGE}
    assert call("GET", "/gifs/trending", operator, expected=503) == {"message": CONFIGURED_MESSAGE}
    assert call("GET", "/gifs/trending-gifs", operator, expected=503) == {"message": CONFIGURED_MESSAGE}
    assert call("GET", "/gifs/suggest?q=cat", operator) == []
    assert call("GET", "/gifs/trending-search", operator) == []
    # Master switch off.
    call("PATCH", "/admin/gifs", operator, {"enabled": False, "klipy": {"enabled": True}, "tenor": {"enabled": True}})
    assert call("GET", "/gifs/providers", operator) == {"defaultProvider": "tenor", "providers": {}}
    assert call("GET", "/gifs/search?q=cat", operator, expected=503) == {"message": SEARCH_MESSAGE}
    call("PATCH", "/admin/gifs", operator, {"enabled": True})

    # ============================================================== apiKeyPath + clearKey
    key_file = Path(tempfile.mkdtemp(prefix="gif-key-")) / "tenor.key"
    key_file.write_text("  path-tenor-key  \n", encoding="utf-8")
    call("PATCH", "/admin/gifs", operator, {"tenor": {"clearKey": True}})
    assert call("GET", "/admin/gifs", operator)["tenor"]["key_set"] is False
    set_config(datasource, "integrations_gifs_tenor_apiKeyPath", json.dumps(key_file.as_posix()))
    assert call("GET", "/admin/gifs", operator)["tenor"]["key_set"] is True
    assert call("GET", "/gifs/search?q=cat&provider=tenor", operator)[0]["id"] == "tenor1"
    assert query("tenor", "search")["key"] == "path-tenor-key", query("tenor", "search")
    set_config(datasource, "integrations_gifs_tenor_apiKeyPath", "null")

    # A key that cannot resolve leaves the provider unavailable even though key_set is true.
    call("PATCH", "/admin/gifs", operator, {"tenor": {"clearKey": True}})
    set_config(datasource, "integrations_gifs_tenor_apiKey", json.dumps("still-configured"))
    assert call("GET", "/admin/gifs", operator)["tenor"]["key_set"] is True
    set_config(datasource, "integrations_gifs_tenor_apiKeyPath", json.dumps((Path(tempfile.gettempdir()) / ("does-not-exist-" + uuid4().hex)).as_posix()))
    set_config(datasource, "integrations_gifs_tenor_apiKey", "null")
    assert call("GET", "/admin/gifs", operator)["tenor"]["key_set"] is True   # apiKeyPath is configured
    assert "tenor" not in call("GET", "/admin/gifs", operator)["providers"]   # but it cannot resolve
    set_config(datasource, "integrations_gifs_tenor_apiKeyPath", "null")

    print(f"PASS: {checks} gif checks")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    stub = GifStub()
    try:
        with disposable_host(args.dll, prefix="spacebar-gifs-", extra_env={
            "Spacebar__Integrations__Gifs__Klipy__baseUrl": stub.origin,
            "Spacebar__Integrations__Gifs__Tenor__baseUrl": stub.origin,
        }) as (origin, datasource):
            run_contract(origin, datasource, stub)
    finally:
        stub.close()


if __name__ == "__main__":
    main()
