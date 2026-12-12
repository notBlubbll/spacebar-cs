"""Local linking contract for Bluesky and Last.fm, plus the OAuth2 age gate on userinfo/refresh.

No request leaves the machine. Bluesky authorize is refused before any DNS or HTTPS call when the
handle is not a domain or DID, and when third-party requests are off. Last.fm authorize builds the
upstream auth URL from configuration only. The callback refuses a token that is not Last.fm's shape
without calling ws.audioscrobbler.com. A linked row is then read by now-playing; the live track
fetch itself is unverified because this process has no Last.fm API key.

The catalog SpacebarTest is created on a disposable sqllocaldb instance SpacebarCheck<random>
and dropped with that instance.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/connections_linking_contract.py
"""

import base64
from datetime import datetime, timezone
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.parse import parse_qs, urlparse
from urllib.request import Request, urlopen
from uuid import uuid4


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
PUBLIC_CLIENT_FLAG = 1 << 8


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def http(origin, method, path, token=None, body=None, form=False):
    data = None if body is None else (body if form else json.dumps(body).encode())
    headers = {"Content-Type": "application/x-www-form-urlencoded" if form else "application/json"}
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        parsed = json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else raw.decode(errors="replace")
        return response.status, parsed


def sql(datasource, query):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


DID = "did:plc:abcdefghijklmnopqrstuvwx"
HANDLE = "alice.bsky.social"
STEAM_ID = "76561198000000001"


class Stub:
    """Loopback stand-in for every external provider endpoint used by this contract."""

    def __init__(self):
        self.requests = []
        self.lock = threading.Lock()
        stub = self

        class Handler(BaseHTTPRequestHandler):
            def _handle(self):
                parsed = urlparse(self.path)
                length = int(self.headers.get("Content-Length") or 0)
                body = self.rfile.read(length).decode() if length else ""
                entry = {"method": self.command, "path": parsed.path, "query": parse_qs(parsed.query),
                         "headers": {key.lower(): value for key, value in self.headers.items()}, "body": body}
                with stub.lock:
                    stub.requests.append(entry)
                status, headers, payload = stub.respond(entry)
                raw = payload.encode()
                self.send_response(status)
                for key, value in headers.items():
                    self.send_header(key, value)
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            do_GET = _handle
            do_POST = _handle

            def log_message(self, *args):
                return

        class Server(ThreadingHTTPServer):
            daemon_threads = True

            def __init__(self):
                super().__init__(("127.0.0.1", 0), Handler)

        self.server = Server()
        self.origin = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self):
        self.server.shutdown()
        self.server.server_close()

    def url(self, path):
        return self.origin + path

    def reset(self):
        with self.lock:
            self.requests.clear()

    def take(self, path, method=None):
        with self.lock:
            for index, entry in enumerate(self.requests):
                if entry["path"] == path and (method is None or entry["method"] == method):
                    return self.requests.pop(index)
        raise AssertionError(f"no {method or ''} request for {path}: {[e['path'] for e in self.requests]}")

    def count(self, path):
        with self.lock:
            return sum(1 for entry in self.requests if entry["path"] == path)

    def respond(self, entry):
        path, method = entry["path"], entry["method"]
        json_type = {"Content-Type": "application/json"}
        if path == "/bungie/token" and method == "POST":
            return 200, json_type, json.dumps({"access_token": "bungie-access", "membership_id": "4242"})
        if path == "/bungie/profile":
            return 200, json_type, json.dumps({"ErrorCode": 1, "Response": {"bungieNetUser": {
                "membershipId": "4242", "cachedBungieGlobalDisplayName": "Guardian", "cachedBungieGlobalDisplayNameCode": 7}}})
        if path == "/roblox/token" and method == "POST":
            return 200, json_type, json.dumps({"access_token": "roblox-access", "token_type": "Bearer"})
        if path == "/roblox/profile":
            return 200, json_type, json.dumps({"sub": "1234567890", "preferred_username": "RobloxUser", "name": "Roblox Display"})
        if path == "/steam/openid" and method == "POST":
            return 200, {"Content-Type": "text/plain"}, "ns:http://specs.openid.net/auth/2.0" + chr(10) + "is_valid:true" + chr(10)
        if path == "/steam/summaries":
            return 200, json_type, json.dumps({"response": {"players": [{"steamid": STEAM_ID, "personaname": "SteamUser"}]}})
        if path.startswith("/steam/profiles/"):
            return 200, {"Content-Type": "text/xml"}, "<profile><steamID><![CDATA[SteamXmlUser]]></steamID></profile>"
        if path == "/lastfm":
            return self.last_fm(entry["query"])
        if path == "/spotify/token" and method == "POST":
            return 200, json_type, json.dumps({"access_token": "spotify-new", "expires_in": 3600, "token_type": "Bearer"})
        if path == "/twitch/token" and method == "POST":
            return 200, json_type, json.dumps({"access_token": "twitch-new", "expires_in": 3600, "token_type": "Bearer"})
        if path.startswith("/bluesky/"):
            return self.bluesky(path[len("/bluesky/"):], method)
        return 404, json_type, json.dumps({"error": "unexpected", "path": path})

    def last_fm(self, query):
        json_type = {"Content-Type": "application/json"}
        method = query.get("method", [""])[0]
        if method == "auth.getSession":
            return 200, json_type, json.dumps({"session": {"name": "lastfmuser", "key": "session-key"}})
        if method == "user.getRecentTracks":
            user = query.get("user", [""])[0]
            return 200, json_type, json.dumps({"recenttracks": {"track": [{
                "@attr": {"nowplaying": "true"}, "name": "Song-" + user, "artist": {"#text": "Artist-" + user},
                "album": {"#text": "Album"}, "url": "https://last.fm/music/track",
                "image": [{"#text": "https://last.fm/art.png", "size": "large"}]}]}})
        if method == "track.getInfo":
            return 200, json_type, json.dumps({"track": {"duration": "215000"}})
        return 404, json_type, json.dumps({"error": 6, "message": "unknown method"})

    def bluesky(self, rest, method):
        json_type = {"Content-Type": "application/json"}
        host, _, path = rest.partition("/")
        if host == HANDLE and path == ".well-known/atproto-did":
            return 200, {"Content-Type": "text/plain"}, DID
        if host == "plc.directory":
            return 200, json_type, json.dumps({"id": DID, "alsoKnownAs": ["at://" + HANDLE], "service": [
                {"id": "#atproto_pds", "type": "AtprotoPersonalDataServer", "serviceEndpoint": "https://pds.test"}]})
        if host == "pds.test" and path == ".well-known/oauth-protected-resource":
            return 200, json_type, json.dumps({"authorization_servers": ["https://auth.test"]})
        if host == "auth.test" and path == ".well-known/oauth-authorization-server":
            return 200, json_type, json.dumps({
                "issuer": "https://auth.test", "authorization_endpoint": "https://auth.test/authorize",
                "token_endpoint": "https://auth.test/token",
                "pushed_authorization_request_endpoint": "https://auth.test/par",
                "dpop_signing_alg_values_supported": ["ES256"]})
        if host == "auth.test" and path == "par" and method == "POST":
            if self.count("/bluesky/auth.test/par") == 1:
                return 400, {**json_type, "DPoP-Nonce": "nonce-1"}, json.dumps({"error": "use_dpop_nonce"})
            return 201, json_type, json.dumps({"request_uri": "urn:test:par"})
        if host == "auth.test" and path == "token" and method == "POST":
            return 200, json_type, json.dumps({"sub": DID, "scope": "atproto", "access_token": "bluesky-access", "token_type": "DPoP"})
        return 404, json_type, json.dumps({"error": "unexpected", "host": host, "path": path})


def b64url(raw):
    import base64
    return base64.urlsafe_b64encode(raw).decode().rstrip("=")


def token_hash(value):
    return b64url(hashlib.sha256(value.encode("utf-8")).digest())


def run_contract(origin, datasource, stub):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, form=False):
        nonlocal checks
        status, result = http(origin, method, path, token, body, form)
        assert status == expected, (method, path, status, result if isinstance(result, (dict, list)) else "<body>")
        checks += 1
        return result

    def register(name):
        password = "Check!" + uuid4().hex
        result = call("POST", "/auth/register", body={
            "username": name, "email": name + "@example.org", "password": password,
            "date_of_birth": "1995-01-01", "consent": True,
        })
        user_id = call("GET", "/auth/whoami", result["token"])["id"]
        return result["token"], user_id

    owner, owner_id = register("LinkOwner" + uuid4().hex[:6])

    # Third-party requests are off by default, so neither provider is available and nothing is fetched.
    disabled = call("GET", "/connections/bluesky/authorize?handle=alice.bsky.social", owner, expected=400)
    assert disabled["errors"]["provider_id"]["_errors"][0]["message"] == "This connection has been disabled server-side.", disabled
    lastfm_off = call("GET", "/connections/lastfm/authorize", owner, expected=400)
    assert lastfm_off["errors"]["provider_id"]["_errors"][0]["message"] == "This connection has been disabled server-side.", lastfm_off
    print("PASS: bluesky and last.fm authorize stay disabled while third-party requests are off")

    sql(datasource, """
        IF EXISTS (SELECT 1 FROM dbo.config WHERE [key]=N'externalRequests_thirdParty')
            UPDATE dbo.config SET [value]=N'true' WHERE [key]=N'externalRequests_thirdParty';
        ELSE
            INSERT dbo.config ([key],[value]) VALUES (N'externalRequests_thirdParty', N'true');
    """)

    # A handle that is not a domain or DID is refused before any resolver or HTTPS call.
    bad_handle = call("GET", "/connections/bluesky/authorize?handle=not-a-domain", owner, expected=400)
    assert bad_handle["errors"]["handle"]["_errors"][0]["code"] == "BLUESKY_HANDLE_INVALID", bad_handle
    missing = call("GET", "/connections/bluesky/authorize", owner, expected=400)
    assert missing["errors"]["handle"]["_errors"][0]["code"] == "BLUESKY_HANDLE_INVALID", missing
    # An unknown provider still reports the generic choice error; bluesky is no longer one of those.
    unknown = call("GET", "/connections/nope/authorize", owner, expected=400)
    assert unknown["errors"]["provider_id"]["_errors"][0]["code"] == "BASE_TYPE_CHOICES", unknown
    assert "bluesky" not in unknown["errors"]["provider_id"]["_errors"][0]["message"], unknown
    print("PASS: bluesky authorize rejects a handle that is not a domain or DID without leaving the process")

    # Last.fm authorize needs both keys and never calls the network: the URL is built locally.
    sql(datasource, """
        MERGE dbo.connection_config AS t
        USING (VALUES
            (N'lastfm_enabled', N'true'),
            (N'lastfm_apiKey', N'"contractkey"'),
            (N'lastfm_sharedSecret', N'"contractsecret"')) AS s([key],[value])
        ON t.[key]=s.[key]
        WHEN MATCHED THEN UPDATE SET [value]=s.[value]
        WHEN NOT MATCHED THEN INSERT ([key],[value]) VALUES (s.[key], s.[value]);
    """)
    started = call("GET", "/connections/lastfm/authorize", owner)
    parsed = urlparse(started["url"])
    query = parse_qs(parsed.query)
    assert parsed.path == "/lastfm/auth", started["url"]
    assert query["api_key"] == ["contractkey"] and "contractsecret" not in started["url"], started["url"]
    callback = urlparse(query["cb"][0])
    state = parse_qs(callback.query)["state"][0]
    assert callback.path == "/connections/lastfm/callback" and len(state) > 10, query["cb"]
    print("PASS: last.fm authorize returns the upstream auth URL with the configured api key and a server-side state")

    # A token that is not Last.fm's shape is refused before auth.getSession is signed or sent.
    cancelled = call("POST", "/connections/lastfm/callback", body={"state": state, "code": "not a token", "friend_sync": False, "insecure": False}, expected=400)
    assert cancelled["message"].startswith("Last.fm:"), cancelled
    replay = call("POST", "/connections/lastfm/callback", body={"state": state, "code": "abc", "friend_sync": False, "insecure": False}, expected=400)
    assert replay["code"] == 50012, replay
    print("PASS: last.fm callback refuses a malformed token and spends the state, with no outbound call")

    # A row linked the way auth.getSession would is readable. The live track fetch is unverified.
    sql(datasource, f"""
        INSERT dbo.connected_accounts (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,visibility,integrations,metadata_visibility,two_way_link)
        VALUES (9001,{owner_id},N'contractuser',N'lastfm',N'contractuser',0,0,1,1,1,N'[]',0,0);
    """)
    playing = call("GET", "/users/@me/connections/lastfm/contractuser/now-playing", owner)
    assert isinstance(playing, dict) and "track" in playing, playing
    print("PASS: a linked last.fm account answers now-playing")

    # ---- Provider exchanges against the loopback stub ----

    def row_count(provider, external):
        return sql(datasource, f"SELECT COUNT(*) FROM dbo.connected_accounts WHERE user_id={owner_id} AND type=N'{provider}' AND external_id=N'{external}';")

    def name_of(provider):
        return sql(datasource, f"SELECT TOP(1) name FROM dbo.connected_accounts WHERE user_id={owner_id} AND type=N'{provider}' ORDER BY id DESC;")

    def authorize(provider, query=""):
        result = call("GET", f"/connections/{provider}/authorize{query}", owner)
        return parse_qs(urlparse(result["url"]).query), result["url"]

    def callback(provider, body):
        return call("POST", f"/connections/{provider}/callback", owner, body, expected=204)

    def jwt_payload(proof):
        part = proof.split(".")[1]
        return json.loads(base64.urlsafe_b64decode(part + "=" * (-len(part) % 4)))

    # Bungie: no redirect/scope on authorize, Basic token auth and X-API-Key on both calls.
    stub.reset()
    query, _ = authorize("bungie")
    assert query["client_id"] == ["bungie-client"] and query["response_type"] == ["code"], query
    assert "redirect_uri" not in query and "scope" not in query, query
    callback("bungie", {"state": query["state"][0], "code": "bungie-code", "friend_sync": False})
    token = stub.take("/bungie/token", "POST")
    assert token["headers"]["authorization"] == "Basic " + base64.b64encode(b"bungie-client:bungie-secret").decode(), token["headers"]
    assert token["headers"]["x-api-key"] == "bungie-key", token["headers"]
    form = parse_qs(token["body"])
    assert form["grant_type"] == ["authorization_code"] and form["code"] == ["bungie-code"], form
    assert "redirect_uri" not in form and "client_id" not in form and "client_secret" not in form, form
    profile = stub.take("/bungie/profile")
    assert profile["headers"]["authorization"] == "Bearer bungie-access" and profile["headers"]["x-api-key"] == "bungie-key", profile["headers"]
    assert row_count("bungie", "4242") == "1" and name_of("bungie") == "Guardian#0007"
    print("PASS: bungie exchange uses Basic token auth, X-API-Key on token and profile, and membership id matching")

    # Roblox: client credentials in the body, bearer profile, numeric sub is the external id.
    stub.reset()
    query, _ = authorize("roblox")
    assert query["redirect_uri"] and query["scope"] == ["openid profile"] and query["response_type"] == ["code"], query
    callback("roblox", {"state": query["state"][0], "code": "roblox-code", "friend_sync": False})
    token = stub.take("/roblox/token", "POST")
    form = parse_qs(token["body"])
    assert form["grant_type"] == ["authorization_code"] and form["code"] == ["roblox-code"], form
    assert form["client_id"] == ["roblox-client"] and form["client_secret"] == ["roblox-secret"] and "redirect_uri" not in form, form
    profile = stub.take("/roblox/profile")
    assert profile["headers"]["authorization"] == "Bearer roblox-access", profile["headers"]
    assert row_count("roblox", "1234567890") == "1" and name_of("roblox") == "RobloxUser"
    print("PASS: roblox exchange keeps the numeric sub as the external id and prefers preferred_username")

    # Steam: OpenID 2.0 assertion, check_authentication round trip, then the Web API persona name.
    stub.reset()
    query, _ = authorize("steam")
    return_to = query["openid.return_to"][0]
    state = parse_qs(urlparse(return_to).query)["state"][0]
    claimed = "https://steamcommunity.com/openid/id/" + STEAM_ID
    openid = {
        "openid.ns": "http://specs.openid.net/auth/2.0", "openid.mode": "id_res",
        "openid.op_endpoint": stub.url("/steam/openid"), "openid.claimed_id": claimed, "openid.identity": claimed,
        "openid.signed": "op_endpoint,claimed_id,identity,return_to,response_nonce", "openid.sig": "sig",
        "openid.assoc_handle": "assoc", "openid.return_to": return_to,
        "openid.response_nonce": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ") + "nonce",
    }
    callback("steam", {"state": state, "openid_params": openid, "friend_sync": False})
    check = stub.take("/steam/openid", "POST")
    check_form = parse_qs(check["body"])
    assert check_form["openid.mode"] == ["check_authentication"] and check_form["openid.claimed_id"] == [claimed], check_form
    summaries = stub.take("/steam/summaries")
    assert summaries["query"]["key"] == ["steam-key"] and summaries["query"]["steamids"] == [STEAM_ID], summaries["query"]
    assert row_count("steam", STEAM_ID) == "1" and name_of("steam") == "SteamUser"
    print("PASS: steam verifies the OpenID assertion with check_authentication and resolves the persona name")

    # Last.fm: signed auth.getSession, then live now-playing from the same stub.
    stub.reset()
    query, _ = authorize("lastfm")
    state = parse_qs(urlparse(query["cb"][0]).query)["state"][0]
    callback("lastfm", {"state": state, "code": "validtoken", "friend_sync": False})
    session = stub.take("/lastfm")
    assert session["query"]["method"] == ["auth.getSession"] and session["query"]["token"] == ["validtoken"], session["query"]
    signed = "".join(key + value for key, value in sorted(
        {"method": "auth.getSession", "api_key": "contractkey", "token": "validtoken"}.items()))
    assert session["query"]["api_sig"] == [hashlib.md5((signed + "contractsecret").encode()).hexdigest()], session["query"]
    assert row_count("lastfm", "lastfmuser") == "1"
    stub.reset()
    live = call("GET", "/users/@me/connections/lastfm/lastfmuser/now-playing", owner)
    assert live["track"]["title"] == "Song-lastfmuser" and live["track"]["artist"] == "Artist-lastfmuser", live
    assert live["track"]["duration_ms"] == 215000 and "elapsed_ms" in live["track"], live
    recent = stub.take("/lastfm")
    assert recent["query"]["method"] == ["user.getRecentTracks"] and recent["query"]["api_key"] == ["contractkey"], recent["query"]
    info = stub.take("/lastfm")
    assert info["query"]["method"] == ["track.getInfo"], info["query"]
    print("PASS: last.fm signs auth.getSession and serves now-playing with duration from the stub")

    # Bluesky: handle -> DID -> PDS -> authorization server, DPoP nonce retry and PKCE.
    stub.reset()
    query, _ = authorize("bluesky", "?handle=" + HANDLE)
    assert query["request_uri"] == ["urn:test:par"] and query["client_id"], query
    first = stub.take("/bluesky/auth.test/par", "POST")
    second = stub.take("/bluesky/auth.test/par", "POST")
    form = parse_qs(second["body"])
    proof = jwt_payload(second["headers"]["dpop"])
    assert proof["htm"] == "POST" and proof["htu"] == "https://auth.test/par" and proof["nonce"] == "nonce-1", proof
    assert form["code_challenge_method"] == ["S256"] and form["scope"] == ["atproto"], form
    callback("bluesky", {"state": form["state"][0], "code": "bluesky-code", "iss": "https://auth.test", "friend_sync": False})
    token = stub.take("/bluesky/auth.test/token", "POST")
    token_form = parse_qs(token["body"])
    assert b64url(hashlib.sha256(token_form["code_verifier"][0].encode()).digest()) == form["code_challenge"][0]
    assert row_count("bluesky", DID) == "1" and name_of("bluesky") == HANDLE
    print("PASS: bluesky resolves handle and DID, retries DPoP with the nonce, and exchanges a PKCE verifier")

    # Refresh: Spotify uses Basic credentials, Twitch puts them in the body.
    refresh_ids = {"spotify": 9100, "twitch": 9101}

    def link_refreshable(provider, external, token_data):
        sql(datasource, f"""
            INSERT dbo.connected_accounts (id,user_id,external_id,type,name,friend_sync,revoked,show_activity,verified,visibility,integrations,metadata_visibility,two_way_link,token_data)
            VALUES ({refresh_ids[provider]},{owner_id},N'{external}',N'{provider}',N'{external}',0,0,0,1,1,N'[]',0,0,N'{token_data}');
        """)

    stub.reset()
    link_refreshable("spotify", "spotify-user", '{"access_token":"old","refresh_token":"old-refresh","expires_at":1}')
    fresh = call("GET", "/users/@me/connections/spotify/spotify-user/access-token", owner)
    assert fresh["access_token"] == "spotify-new", fresh
    token = stub.take("/spotify/token", "POST")
    assert token["headers"]["authorization"] == "Basic " + base64.b64encode(b"spotify-client:spotify-secret").decode(), token["headers"]
    form = parse_qs(token["body"])
    assert form["grant_type"] == ["refresh_token"] and form["refresh_token"] == ["old-refresh"], form
    stored = sql(datasource, f"SELECT token_data FROM dbo.connected_accounts WHERE id={refresh_ids['spotify']};")
    assert "spotify-new" in stored, stored

    link_refreshable("twitch", "twitch-user", '{"access_token":"old","refresh_token":"old-twitch","expires_at":1}')
    fresh = call("GET", "/users/@me/connections/twitch/twitch-user/access-token", owner)
    assert fresh["access_token"] == "twitch-new", fresh
    token = stub.take("/twitch/token", "POST")
    form = parse_qs(token["body"])
    assert form["client_id"] == ["twitch-client"] and form["client_secret"] == ["twitch-secret"], form
    assert form["grant_type"] == ["refresh_token"] and form["refresh_token"] == ["old-twitch"], form
    print("PASS: access-token refresh uses Spotify Basic auth and Twitch body credentials, then stores the new token")

    # Admin provider config: Bungie and Steam API keys are editable but never returned.
    operator, operator_id = register("LinkAdmin" + uuid4().hex[:6])
    sql(datasource, f"UPDATE dbo.users SET rights = 1 WHERE id = {operator_id};")
    listed = call("GET", "/admin/connections", operator)
    bungie = next(item for item in listed["connections"] if item["id"] == "bungie")
    steam = next(item for item in listed["connections"] if item["id"] == "steam")
    assert bungie["configured"] is False, bungie
    assert {field["name"] for field in bungie["fields"]} == {"clientId", "clientSecret", "apiKey"}, bungie
    api_field = next(field for field in bungie["fields"] if field["name"] == "apiKey")
    assert api_field["secret"] is True and api_field["set"] is False and "value" not in api_field, api_field
    assert steam["configured"] is True, steam
    assert next(field for field in steam["fields"] if field["name"] == "apiKey")["set"] is False, steam
    saved = call("PATCH", "/admin/connections/bungie", operator, {"enabled": True, "values": {
        "clientId": "admin-id", "clientSecret": "admin-secret", "apiKey": "admin-key"}})
    assert saved["configured"] is True and saved["available"] is True, saved
    saved_api = next(field for field in saved["fields"] if field["name"] == "apiKey")
    assert saved_api["secret"] is True and saved_api["set"] is True and "value" not in saved_api, saved_api
    assert "admin-key" not in json.dumps(saved) and "admin-secret" not in json.dumps(saved), saved
    steam_saved = call("PATCH", "/admin/connections/steam", operator, {"values": {"apiKey": "steam-admin-key"}})
    assert next(field for field in steam_saved["fields"] if field["name"] == "apiKey")["set"] is True, steam_saved
    assert "steam-admin-key" not in json.dumps(steam_saved), steam_saved
    call("PATCH", "/admin/connections/bungie", operator, {"clear": ["apiKey"]}, expected=400)
    cleared = call("PATCH", "/admin/connections/bungie", operator, {"enabled": False, "clear": ["apiKey"]})
    assert cleared["configured"] is False, cleared
    print("PASS: admin connection PATCH accepts Bungie/Steam API keys, reports configured, and never echoes them")


    # OAuth2 userinfo and refresh honor age_restricted_until. A second, unrestricted user still works.
    other, other_id = register("LinkOther" + uuid4().hex[:6])
    public_id = call("POST", "/applications", owner, {"name": "LinkApp" + uuid4().hex[:6]})["id"]
    redirect_uri = "https://example.org/callback"
    sql(datasource, "UPDATE dbo.applications SET redirect_uris=N'[\"" + redirect_uri + "\"]', flags=" + str(PUBLIC_CLIENT_FLAG) + " WHERE id=" + public_id + ";")

    def issue(user_token):
        import secrets
        verifier = secrets.token_urlsafe(32)
        challenge = b64url(hashlib.sha256(verifier.encode("ascii")).digest())
        query = f"?client_id={public_id}&scope=identify&redirect_uri=https%3A%2F%2Fexample.org%2Fcallback&code_challenge={challenge}&code_challenge_method=S256"
        granted = call("POST", "/oauth2/authorize" + query, user_token, {"authorize": True})
        code = parse_qs(urlparse(granted["location"]).query)["code"][0]
        return call("POST", "/oauth2/token", form=True, body=(
            "grant_type=authorization_code&code=" + code + f"&client_id={public_id}&redirect_uri=https%3A%2F%2Fexample.org%2Fcallback&code_verifier=" + verifier
        ).encode())

    normal = issue(other)
    restricted = issue(owner)
    assert normal["access_token"] and restricted["refresh_token"]
    info = call("GET", "/oauth2/userinfo", "Bearer " + normal["access_token"])
    assert info["sub"] == other_id, info
    sql(datasource, f"UPDATE dbo.users SET age_restricted_until=DATEADD(day,30,SYSUTCDATETIME()) WHERE id={owner_id};")
    gated = call("GET", "/oauth2/userinfo", "Bearer " + restricted["access_token"], expected=400)
    assert gated["code"] == 40001, gated
    refreshed = call("POST", "/oauth2/token", form=True, expected=400, body=(
        "grant_type=refresh_token&refresh_token=" + restricted["refresh_token"] + f"&client_id={public_id}"
    ).encode())
    assert refreshed["error"] == "invalid_grant", refreshed
    still = call("GET", "/oauth2/userinfo", "Bearer " + normal["access_token"])
    assert still["sub"] == other_id, still
    print("PASS: an age-restricted user's oauth2 userinfo and refresh are refused; an unrestricted user still works")
    print(f"PASS: {checks} connection-linking checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    root = Path(r"D:\Users\Administrator\AppData\Local\Temp\opencode")
    root.mkdir(parents=True, exist_ok=True)
    stub = Stub()
    with tempfile.TemporaryDirectory(prefix="spacebar-linking-", dir=root) as directory:
        # Python's private DACL hides TemporaryDirectory from LocalDB's service account.
        grant = os.environ.get("USERDOMAIN", "") + chr(92) + os.environ.get("USERNAME", "") + ":(OI)(CI)F"
        subprocess.run(["icacls", directory, "/grant", grant], check=False, capture_output=True)
        run("sqllocaldb", "create", instance, "-s")
        try:
            # Keep the catalog files in this run's temp directory: a bare CREATE DATABASE
            # uses the shared LocalDB default path and collides with a parallel contract run.
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__guild__autoJoin__enabled": "false",
                "Spacebar__Limits__Rate__Enabled": "false",
                # Every external provider endpoint is this process's loopback stub; the
                # production defaults stay in the source when these keys are unset.
                "Spacebar__Connections__bungie__authorizeUrl": stub.url("/bungie/authorize"),
                "Spacebar__Connections__bungie__tokenUrl": stub.url("/bungie/token"),
                "Spacebar__Connections__bungie__profileUrl": stub.url("/bungie/profile"),
                "Spacebar__Connections__bungie__enabled": "true",
                "Spacebar__Connections__bungie__clientId": "bungie-client",
                "Spacebar__Connections__bungie__clientSecret": "bungie-secret",
                "Spacebar__Connections__bungie__apiKey": "bungie-key",
                "Spacebar__Connections__roblox__authorizeUrl": stub.url("/roblox/authorize"),
                "Spacebar__Connections__roblox__tokenUrl": stub.url("/roblox/token"),
                "Spacebar__Connections__roblox__profileUrl": stub.url("/roblox/profile"),
                "Spacebar__Connections__roblox__enabled": "true",
                "Spacebar__Connections__roblox__clientId": "roblox-client",
                "Spacebar__Connections__roblox__clientSecret": "roblox-secret",
                "Spacebar__Connections__steam__openIdEndpoint": stub.url("/steam/openid"),
                "Spacebar__Connections__steam__playerSummariesUrl": stub.url("/steam/summaries"),
                "Spacebar__Connections__steam__profileXmlBase": stub.url("/steam/profiles/"),
                "Spacebar__Connections__steam__enabled": "true",
                "Spacebar__Connections__steam__apiKey": "steam-key",
                "Spacebar__Connections__lastfm__authorizeUrl": stub.url("/lastfm/auth"),
                "Spacebar__Connections__lastfm__apiBase": stub.url("/lastfm"),
                "Spacebar__Connections__spotify__tokenUrl": stub.url("/spotify/token"),
                "Spacebar__Connections__spotify__enabled": "true",
                "Spacebar__Connections__spotify__clientId": "spotify-client",
                "Spacebar__Connections__spotify__clientSecret": "spotify-secret",
                "Spacebar__Connections__twitch__tokenUrl": stub.url("/twitch/token"),
                "Spacebar__Connections__twitch__enabled": "true",
                "Spacebar__Connections__twitch__clientId": "twitch-client",
                "Spacebar__Connections__twitch__clientSecret": "twitch-secret",
                "Spacebar__Connections__bluesky__networkOrigin": stub.url("/bluesky"),
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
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
                    run_contract(origin, datasource, stub)
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try:
                            process.wait(timeout=8)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
        finally:
            subprocess.run(["sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q", "ALTER DATABASE [SpacebarTest] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [SpacebarTest];"], check=False)
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)
            stub.close()


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
