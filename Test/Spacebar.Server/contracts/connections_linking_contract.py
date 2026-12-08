"""Local linking contract for Bluesky and Last.fm, plus the OAuth2 age gate on userinfo/refresh.

No request leaves the machine. Bluesky authorize is refused before any DNS or HTTPS call when the
handle is not a domain or DID, and when third-party requests are off. Last.fm authorize builds the
upstream auth URL from configuration only. The callback refuses a token that is not Last.fm's shape
without calling ws.audioscrobbler.com. A linked row is then read by now-playing; the live track
fetch itself is unverified because this process has no Last.fm API key.

The catalog SpacebarTest is created on a disposable sqllocaldb instance ZircordCheck<random>
and dropped with that instance.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/contracts/connections_linking_contract.py
"""

import hashlib
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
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


def b64url(raw):
    import base64
    return base64.urlsafe_b64encode(raw).decode().rstrip("=")


def token_hash(value):
    return b64url(hashlib.sha256(value.encode("utf-8")).digest())


def run_contract(origin, datasource):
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
    assert parsed.scheme == "https" and parsed.netloc == "www.last.fm" and parsed.path == "/api/auth/", started["url"]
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
    assert playing == {"track": None} or (isinstance(playing, dict) and "track" in playing), playing
    print("PASS: a linked last.fm account answers now-playing")
    print("unverified: auth.getSession was not sent (a malformed token is refused locally). now-playing returned no live track for the contract key")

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
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    root = Path(r"D:\Users\Administrator\AppData\Local\Temp\opencode")
    root.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="spacebar-linking-", dir=root) as directory:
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
                    run_contract(origin, datasource)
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


if __name__ == "__main__":
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
