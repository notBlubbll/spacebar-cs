"""Admin staff/site/worker surfaces that this slice added, against a disposable LocalDB.

Covers the routes registered from Admin/PublicSitePages.cs, Admin/AdminCommerce.cs,
Admin/StatusEndpoints.cs and Integrations/AdminInstanceIntegrations.cs plus the connection
routes in Integrations/UserConnectionEndpoints.cs:

  GET/PATCH /api/admin/gifs
  GET/PATCH /api/admin/connections and PATCH /api/admin/connections/{id}
  GET /api/admin/store, GET /api/admin/store/catalog
  DELETE /api/admin/store/items/{id}, DELETE /api/admin/store/packs/{id}
  GET /api/admin/games, DELETE /api/admin/games/{id}
  GET /api/admin/sticker-packs, DELETE pack, DELETE sticker
  GET /guidelines /terms /tos /privacy /admin /appeal /developers
  GET /status/history /status/uptime /status/history.atom /static/wordmark
  GET /.well-known/discord-oss, GET /__development/build_overrides
  GET /api/status/incidents.json
  POST /users/@me/connections/{name}/{id}
  GET  /users/@me/connections/{name}/{id}/now-playing
  GET  /connections/{name}/client-metadata.json

A brand-new sqllocaldb instance named SpacebarCheck<random> is created, migrated and torn
down by this script. It never opens the Spacebar or SpacebarTest databases.
"""

import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen, build_opener, HTTPRedirectHandler
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
OPERATOR = 1 << 0
VIEW_USERS = 1 << 51
KEY = "fixture-klipy-token"
SECRET = "fixture-client-secret"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


OPENER = build_opener(NoRedirect)


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None, api=True):
    data = None if body is None else json.dumps(body).encode()
    url = origin + ("/api/v9" + path if api else path)
    request = Request(url, data=data, method=method, headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = OPENER.open(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        kind = response.headers.get("Content-Type", "")
        parsed = json.loads(raw) if raw and "application/json" in kind else raw.decode(errors="replace")
        return response.status, parsed, response.headers


def sql(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W"],
                            input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def check_limits_fixture():
    # /api/policies/instance/limits is Template() from this embedded asset with an empty
    # configuration overlay, so the asset must equal the refreshed e9d908f3 fixture body.
    asset = json.loads((PROJECT / "Resources/Assets/limits.json").read_bytes())
    fixture = json.loads((Path(__file__).resolve().parents[1] / "fixtures/upstream-http.json").read_bytes())
    assert asset == fixture["/api/policies/instance/limits"]["body"], "limits.json drifted from the e9d908f3 fixture"


def main(dll):
    check_limits_fixture()
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-adminstaff-") as directory:
        # mkdtemp grants only SYSTEM/Administrators. A non-elevated LocalDB token cannot
        # create the mdf there; the interactive user needs an explicit ACE.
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
                        "Spacebar__guild__autoJoin__enabled": "false", "Spacebar__Limits__Rate__Enabled": "false",
                        "Spacebar__Client__ActivityApplicationHost": "https://activities.example.com/some/path"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource, directory)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


def server(dll, env, directory, origin):
    from contextlib import contextmanager

    @contextmanager
    def _server():
        with tempfile.TemporaryFile() as log:
            process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory, stdout=log, stderr=subprocess.STDOUT)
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
    return _server()


def run_contract(origin, datasource, directory):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, api=True):
        nonlocal checks
        status, result, headers = http(origin, method, path, token, body, api)
        assert status == expected, (method, path, status, result if not isinstance(result, str) else result[:400])
        checks += 1
        return result, headers

    def register(label):
        name = "Asf" + label + uuid4().hex[:8]
        body = {"username": name, "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True, "email": name.lower() + "@example.org"}
        result, _ = call("POST", "/auth/register", body=body)
        return result["token"]

    def whoami(token):
        return int(call("GET", "/auth/whoami", token)[0]["id"])

    operator = register("Op")
    operator_id = whoami(operator)
    sql(datasource, f"UPDATE dbo.users SET rights = {OPERATOR} WHERE id = {operator_id};")
    plain = register("Plain")
    viewer = register("View")
    viewer_id = whoami(viewer)
    sql(datasource, f"UPDATE dbo.users SET rights = {VIEW_USERS} WHERE id = {viewer_id};")

    status, _, _ = http(origin, "GET", "/admin/gifs")
    assert status == 400, status
    checks += 1
    call("GET", "/admin/gifs", plain, expected=403)
    gifs, _ = call("GET", "/admin/gifs", operator)
    assert gifs["defaultProvider"] == "klipy" and gifs["providers"] == {} and gifs["klipy"]["key_set"] is False, gifs
    call("PATCH", "/admin/gifs", operator, {"nope": True}, expected=400)
    patched, _ = call("PATCH", "/admin/gifs", operator, {"enabled": True, "defaultProvider": "tenor", "klipy": {"enabled": True, "apiKey": KEY}})
    assert patched["enabled"] is True and patched["defaultProvider"] == "tenor" and patched["klipy"]["key_set"] is True, patched
    assert KEY not in json.dumps(patched)
    assert patched["providers"]["klipy"]["available"] is True

    listed, _ = call("GET", "/admin/connections", operator)
    github = next(item for item in listed["connections"] if item["id"] == "github")
    assert github["name"] == "GitHub" and github["fields"][1]["secret"] is True and "value" not in github["fields"][1]
    call("PATCH", "/admin/connections/github", operator, {"enabled": True}, expected=400)
    saved, _ = call("PATCH", "/admin/connections/github", operator, {"enabled": True, "values": {"clientId": "fixture-id", "clientSecret": SECRET}})
    assert saved["available"] is True and saved["fields"][1]["set"] is True
    assert SECRET not in json.dumps(saved)
    origin_set, _ = call("PATCH", "/admin/connections", operator, {"third_party": True, "connections_origin": "https://example.com"})
    assert origin_set["third_party"] is True and origin_set["callback_origin"] == "https://example.com", origin_set
    call("PATCH", "/admin/connections/nope", operator, {}, expected=404)

    call("GET", "/admin/store", plain, expected=403)
    store, _ = call("GET", "/admin/store", operator)
    assert store["packs"] == [] and "crimson" in store["palettes"] and store["sizes"]["effect"]["width"] == 450, store
    call("GET", "/admin/store/catalog", plain, expected=403)
    catalog, headers = call("GET", "/admin/store/catalog", viewer)
    assert catalog == {"items": []} and headers["ETag"], catalog
    call("DELETE", "/admin/store/items/1", operator, expected=404)
    call("DELETE", "/admin/store/packs/1", operator, expected=404)

    games, _ = call("GET", "/admin/games", operator)
    assert games == []
    sql(datasource, "INSERT dbo.custom_games (id, name, aliases) VALUES (990000000000000201, N'Contract Game', N'[]');")
    games, _ = call("GET", "/admin/games", operator)
    assert games[0]["name"] == "Contract Game" and games[0]["id"] == "990000000000000201", games
    call("DELETE", "/admin/games/990000000000000201", operator, expected=204)
    games, _ = call("GET", "/admin/games", operator)
    assert games == []
    call("DELETE", "/admin/games/990000000000000201", operator, expected=404)

    sql(datasource, """
        INSERT dbo.sticker_packs (id, name, description) VALUES (990000000000000301, N'Contract Pack', N'');
        INSERT dbo.stickers (id, name, description, available, tags, pack_id, type, format_type)
        VALUES (990000000000000302, N'wave', N'', 1, N'', 990000000000000301, 1, 1);
    """)
    packs, _ = call("GET", "/admin/sticker-packs", operator)
    assert packs["limits"]["packs"] == 500 and packs["packs"][0]["name"] == "Contract Pack" and packs["packs"][0]["stickers"][0]["name"] == "wave", packs
    call("DELETE", "/admin/sticker-packs/990000000000000301/stickers/990000000000000302", operator, expected=204)
    call("DELETE", "/admin/sticker-packs/990000000000000301", operator, expected=204)
    call("DELETE", "/admin/sticker-packs/990000000000000301", operator, expected=404)

    page, _ = call("GET", "/guidelines", api=False)
    assert "Community Guidelines" in page
    page, _ = call("GET", "/terms", api=False)
    assert "Terms of Service" in page
    page, _ = call("GET", "/tos", api=False)
    assert "Terms of Service" in page
    page, _ = call("GET", "/privacy", api=False)
    assert "Privacy Policy" in page
    sql(datasource, """
        MERGE dbo.config AS t USING (SELECT N'general_guidelinesPage' AS [key]) AS s ON t.[key]=s.[key]
        WHEN MATCHED THEN UPDATE SET [value]=N'"https://example.com/rules"'
        WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (N'general_guidelinesPage', N'"https://example.com/rules"');
    """)
    status, _, headers = http(origin, "GET", "/guidelines", api=False)
    assert status == 302 and headers["Location"] == "https://example.com/rules", (status, headers.get("Location"))
    checks += 1

    for path, needle in (("/admin", "Admin"), ("/appeal", "Appeal"), ("/developers", "Developer Portal"), ("/status/history", "Status"), ("/status/uptime", "Status")):
        body, headers = call("GET", path, api=False)
        assert needle in body and "no-cache" in headers["Cache-Control"], path
    mark, headers = call("GET", "/static/wordmark", api=False)
    assert mark.startswith("<svg") and "image/svg+xml" in headers["Content-Type"]
    docs_status, _, docs_headers = http(origin, "GET", "/developers/docs/reference", api=False)
    assert docs_status == 302 and docs_headers["Location"] == "https://docs.discord.food/", (docs_status, docs_headers.get("Location"))
    checks += 1
    portal, headers = call("GET", "/developers/applications", api=False)
    assert "Developer Portal" in portal and "portal-config" in portal and "no-cache" in headers["Cache-Control"], portal[:200]
    assert '"activityHost":"activities.example.com"' in portal, "activityApplicationHost is normalized to host only"
    css, headers = call("GET", "/developers/portal.css", api=False)
    assert "text/css" in headers["Content-Type"] and "no-cache" in headers["Cache-Control"] and len(css) > 100
    icon_status, icon, icon_headers = http(origin, "GET", "/static/email/icon.png", api=False)
    assert icon_status == 200 and "image/png" in icon_headers["Content-Type"] and "max-age=21600" in icon_headers["Cache-Control"] and "PNG" in icon, icon_headers["Content-Type"]
    checks += 1
    missing_status, _, _ = http(origin, "GET", "/static/email/nope.png", api=False)
    assert missing_status == 404, missing_status
    checks += 1
    word_status, _, _ = http(origin, "GET", "/static/email/wordmark.png", api=False)
    assert word_status == 404, word_status
    checks += 1
    # Branding.ts resolveBrandImage: a bare path is a file under the branding directory.
    branding = Path(directory) / "branding"
    branding.mkdir(parents=True, exist_ok=True)
    (branding / "icon.png").write_bytes(b"BRAND-ICON-CONTRACT")
    (branding / "logo.png").write_bytes(b"BRAND-LOGO-CONTRACT")
    sql(datasource, """
        MERGE dbo.config AS t USING (SELECT N'general_image' AS [key]) AS s ON t.[key]=s.[key]
        WHEN MATCHED THEN UPDATE SET [value]=N'"branding/icon.png"'
        WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (N'general_image', N'"branding/icon.png"');
        MERGE dbo.config AS t USING (SELECT N'client_logo' AS [key]) AS s ON t.[key]=s.[key]
        WHEN MATCHED THEN UPDATE SET [value]=N'"branding/logo.png"'
        WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (N'client_logo', N'"branding/logo.png"');
    """)
    file_icon_status, file_icon, file_icon_headers = http(origin, "GET", "/static/email/icon.png", api=False)
    assert file_icon_status == 200 and file_icon_headers["Content-Type"].startswith("image/png") and file_icon == "BRAND-ICON-CONTRACT", (file_icon_status, file_icon_headers["Content-Type"])
    checks += 1
    file_word_status, file_word, _ = http(origin, "GET", "/static/email/wordmark.png", api=False)
    assert file_word_status == 200 and file_word == "BRAND-LOGO-CONTRACT", file_word_status
    checks += 1
    wordmark, wordmark_headers = call("GET", "/static/wordmark", api=False)
    assert wordmark == "BRAND-LOGO-CONTRACT", wordmark[:80]
    status_page, status_headers = call("GET", "/status", api=False)
    assert "Status" in status_page and "no-cache" in status_headers["Cache-Control"] and "summary.json" in status_page, status_page[:180]
    discovery, discovery_headers = call("GET", "/.well-known/discord-oss", api=False)
    assert discovery["software"]["name"] == "discord-oss" and discovery["links"]["guidelines"].endswith("/guidelines"), discovery
    # instanceDiscovery.ts buildInstanceDiscovery: version from the package, an absolute icon, the
    # registration defaults and the cache header.
    assert discovery["protocol"] == 1 and discovery["e2ee"] == {"protocol": 1, "direct_messages": True}, discovery
    assert isinstance(discovery["software"]["version"], str) and discovery["software"]["version"], discovery["software"]
    assert discovery["instance"]["icon"].startswith("http"), discovery["instance"]
    assert discovery["instance"]["contact_email"] is None or discovery["instance"]["contact_email"] == discovery["instance"]["contact_email"].strip()
    registration = discovery["registration"]
    assert registration["minimum_age"] == 13 and registration["approval_required"] is False, registration
    assert registration["join_reason"] is None and isinstance(registration["open"], bool), registration
    assert isinstance(discovery["voice"]["regions"], list) and discovery["voice"]["dave"] is True, discovery["voice"]
    assert "max-age=300" in discovery_headers["Cache-Control"], discovery_headers["Cache-Control"]
    checks += 1
    overrides, _ = call("GET", "/__development/build_overrides", api=False)
    assert overrides == {}

    call("POST", "/admin/status/incidents", operator, {"name": "Contract Fiber Cut", "status": "resolved", "message": "line restored"}, expected=201)
    feed, feed_headers = call("GET", "/status/history.atom", api=False)
    assert "Contract Fiber Cut" in feed and "application/atom+xml" in feed_headers["Content-Type"], feed_headers["Content-Type"]
    history, _ = call("GET", "/status/incidents.json")
    assert "from" in history and "to" in history and history["page"] == 0, history

    # statusMetrics.ts getStatusMetrics aggregates stored buckets only: the 5-minute bucket still
    # open in the process is not shown until it rotates. Seed one stored bucket so the chart
    # aggregation is checked deterministically instead of racing a rotation.
    sql(datasource, "INSERT INTO dbo.api_response_metrics (id, bucket_at, requests, median_ms) "
                    "VALUES (999000000000000777, DATEADD(minute, -10, SYSUTCDATETIME()), 1, 4242);")
    metrics, metric_headers = call("GET", "/status/metrics.json")
    assert metrics["period"] == "day" and metrics["interval_ms"] == 300000 and len(metrics["points"]) == 288, metrics
    assert "max-age=60" in metric_headers["Cache-Control"], metric_headers["Cache-Control"]
    assert any(point["ms"] == 4242 for point in metrics["points"]), metrics["points"][-1]
    assert metrics["average_ms"] is not None and metrics["average_ms"] >= 0, metrics["average_ms"]
    bad_period, _ = call("GET", "/status/metrics.json?period=year", expected=400)
    assert bad_period["message"] == "period must be day, week or month", bad_period

    reserved, _ = call("POST", "/users/@me/connections/domain/example.com", operator, expected=400)
    assert reserved["errors"]["domain"]["_errors"][0]["code"] == "DOMAIN_RESERVED", reserved
    unknown, _ = call("POST", "/users/@me/connections/github/123", operator, expected=400)
    assert unknown["code"] == 10017, unknown
    playing, _ = call("GET", "/users/@me/connections/youtube/1/now-playing", operator, expected=400)
    assert playing["errors"]["provider_id"]["_errors"][0]["code"] == "BASE_TYPE_CHOICES", playing
    meta, headers = call("GET", "/connections/bluesky/client-metadata.json")
    assert meta["scope"] == "atproto" and meta["dpop_bound_access_tokens"] is True and "max-age=300" in headers["Cache-Control"], meta
    missing, _ = call("GET", "/connections/github/client-metadata.json", expected=400)
    assert missing["code"] == 10017, missing
    # refresh.ts is an explicit TODO that answers 204 and never exchanges a token.
    call("POST", "/connections/github/1/refresh", operator, expected=204)
    # devices.ts POST / registers a non-web push token and answers 204.
    call("POST", "/users/@me/devices", operator, {"provider": "ios", "token": "contract-device-token"}, expected=204)
    # report-false-positive.ts and the sender twin are both res.sendStatus(204).
    call("POST", "/attachments/report-false-positive", operator, {}, expected=204)
    call("POST", "/attachments/sender-report-false-positive", operator, {}, expected=204)
    # science.ts is authentication:never and res.sendStatus(204).
    call("POST", "/science", body={}, expected=204)

    print(f"PASS: {checks} admin staff/site/worker HTTP checks")


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
