"""MISC CLIENT surface contract (meowcord harvest, checked against discord-oss e9d908f3).

By default this creates a disposable SpacebarCheck<random> LocalDB, migrates it and starts the
already-built server DLL on a free loopback port. Pass --origin/--datasource/--disposable-host
only to reuse a loopback host you already started and own.

    python Test/Spacebar.Server/contracts/client_extras_contract.py --dll <Spacebar.Server.dll>

Covers gifs/*, games/autocomplete, games/detectable/exclusions, hub-waitlist/signup,
family-center/@me, content-inventory/users/*, beaker, gateway/bot,
attachments/refresh-urls + both false-positive reports, guild-recommendations and
incidents/unresolved.json.

External GIF providers are never contacted: no Klipy/Tenor key is configured on the
disposable host, so the contract asserts the disabled-provider shapes. unverified: live
Klipy/Tenor search, suggest, trending and category payloads.
"""

import argparse
import json
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host, sql


def http(origin, method, path, token=None, body=None, headers=None):
    data = None if body is None else json.dumps(body).encode()
    extra = {"Content-Type": "application/json"}
    if token:
        extra["Authorization"] = token
    if headers:
        extra.update(headers)
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=extra)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        kind = response.headers.get("Content-Type", "")
        parsed = json.loads(raw) if raw and "application/json" in kind else None
        return response.status, parsed


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, headers=None):
        nonlocal checks
        status, result = http(origin, method, path, token, body, headers)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Client" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={
            "username": name, "email": name.lower() + "@example.org", "password": "Test!9" + uuid4().hex,
            "date_of_birth": "1990-01-01", "consent": True,
        })
        return result["token"], call("GET", "/auth/whoami", result["token"])["id"]

    owner, owner_id = register("Owner")
    viewer, _viewer_id = register("Viewer")

    guild = call("POST", "/guilds", owner, {"name": "ClientExtras-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "extras", "type": 0}, expected=201)
    cid = channel["id"]

    # ---- gifs: providers / suggest / trending-search / select -------------------------
    providers = call("GET", "/gifs/providers", owner)
    assert providers == {"defaultProvider": "klipy", "providers": {}}, providers
    no_auth = call("GET", "/gifs/providers", expected=400)
    assert no_auth["code"] == 40001, no_auth

    assert call("GET", "/gifs/suggest?q=cat", owner) == []
    assert call("GET", "/gifs/trending-search", owner) == []
    too_long = call("GET", "/gifs/suggest?q=" + "x" * 201, owner, expected=400)
    assert too_long["errors"]["q"]["_errors"][0]["code"] == "BASE_TYPE_BAD_LENGTH", too_long
    bad_provider = call("GET", "/gifs/suggest?provider=" + "p" * 33, owner, expected=400)
    assert bad_provider["errors"]["provider"]["_errors"][0]["code"] == "BASE_TYPE_BAD_LENGTH", bad_provider
    call("POST", "/gifs/select", owner, {}, expected=204)

    # ---- gifs: search / trending / trending-gifs (no provider configured) -------------
    missing_q = call("GET", "/gifs/search", owner, expected=400)
    assert missing_q["errors"]["q"]["_errors"][0]["code"] == "BASE_TYPE_REQUIRED", missing_q
    long_q = call("GET", "/gifs/search?q=" + "x" * 201, owner, expected=400)
    assert long_q["errors"]["q"]["_errors"][0]["code"] == "BASE_TYPE_BAD_LENGTH", long_q
    long_locale = call("GET", "/gifs/search?q=cat&locale=" + "l" * 17, owner, expected=400)
    assert long_locale["errors"]["locale"]["_errors"][0]["code"] == "BASE_TYPE_BAD_LENGTH", long_locale
    bad_format = call("GET", "/gifs/search?q=cat&media_format=nope", owner, expected=400)
    assert bad_format["errors"]["media_format"]["_errors"][0]["code"] == "BASE_TYPE_CHOICES", bad_format

    search_off = call("GET", "/gifs/search?q=cat", owner, expected=503)
    assert search_off == {"message": "This GIF provider is not configured. Ask the instance administrator to enable it."}, search_off
    trending_off = call("GET", "/gifs/trending", owner, expected=503)
    assert trending_off == {"message": "This GIF provider is not configured."}, trending_off
    trending_gifs_off = call("GET", "/gifs/trending-gifs", owner, expected=503)
    assert trending_gifs_off == {"message": "This GIF provider is not configured."}, trending_gifs_off

    # ---- games ----------------------------------------------------------------------
    # The live Discord catalog is merged when externalRequests.discordGames is on, so use a row
    # this contract owns instead of depending on the committed sample.
    custom_game_id = 910000000000000123
    custom_game_name = "ContractGame" + uuid4().hex[:8]
    sql(datasource, f"INSERT dbo.custom_games(id,name,icon_hash) VALUES ({custom_game_id},N'{custom_game_name}',N'abc123');")
    found = call("GET", "/games/autocomplete?q=" + custom_game_name, owner)
    assert [game["id"] for game in found] == [str(custom_game_id)], found
    assert set(found[0]) == {"id", "name", "icon", "platform_availability"}, found[0]
    assert found[0]["name"] == custom_game_name and found[0]["icon"] == "abc123", found[0]
    assert found[0]["platform_availability"] == [], found[0]
    assert call("GET", "/games/autocomplete?q=", owner) == []
    exclusions = call("GET", "/games/detectable/exclusions", owner)
    assert exclusions == {"executables": [], "patterns": []}, exclusions

    # ---- beaker / gateway bot --------------------------------------------------------
    call("POST", "/beaker", owner, {}, expected=204)
    unauthorized = call("POST", "/beaker", expected=400)
    assert unauthorized["code"] == 40001, unauthorized
    # GET /gateway/bot is BotToken in the official spec (measured upstream answered publicly;
    # the spec wins here, see spec_route_auth_contract.py): no credential gets the native 40001
    # shape, an authenticated user token gets the native bot-only 403/50001 shape, and only a
    # bot token (Bot-prefixed or raw) sees the limits payload. GET /gateway stays public and is
    # asserted by smoke.py / spec_route_auth.
    no_credential = call("GET", "/gateway/bot", expected=400)
    assert no_credential["code"] == 40001, no_credential
    user_denied = call("GET", "/gateway/bot", owner, expected=403)
    assert user_denied["code"] == 50001, user_denied
    gateway_app = call("POST", "/applications", owner, {"name": "GatewayBot" + uuid4().hex[:8]})
    bot_token = call("POST", f"/applications/{gateway_app['id']}/bot", owner, {})["token"]
    for credential in ("Bot " + bot_token, bot_token):
        bot = call("GET", "/gateway/bot", credential)
        assert bot["shards"] == 1 and isinstance(bot["url"], str), bot
        assert bot["session_start_limit"] == {"total": 1000, "remaining": 999, "reset_after": 14400000, "max_concurrency": 1}, bot

    # ---- attachments ----------------------------------------------------------------
    message = call("POST", f"/channels/{cid}/messages", owner, {"content": "attachment probe"})
    attachment_id = 900000000000000777
    sql(datasource, f"INSERT dbo.attachments(id,filename,size,message_id,channel_id,content_type) "
                    f"VALUES ({attachment_id},N'probe.txt',5,{message['id']},{cid},N'text/plain');")
    # The CDN endpoint defaults to <origin>/cdn, and refresh-urls only accepts URLs under it.
    url = f"{origin}/cdn/attachments/{cid}/{attachment_id}/probe.txt"
    refreshed = call("POST", "/attachments/refresh-urls", owner, {"attachment_urls": [url]})
    assert len(refreshed["refreshed_urls"]) == 1, refreshed
    signed = refreshed["refreshed_urls"][0]
    assert signed.startswith(url + "?"), signed
    assert all(part in signed for part in ("ex=", "is=", "hm=")), signed

    no_auth = call("POST", "/attachments/refresh-urls", body={"attachment_urls": [url]}, expected=400)
    assert no_auth["code"] == 40001, no_auth
    for invalid in ({}, {"attachment_urls": "nope"}, {"attachment_urls": [1]},
                    {"attachment_urls": [url] * 51}, {"attachment_urls": ["x" * 2049]}):
        status, result = http(origin, "POST", "/attachments/refresh-urls", owner, invalid)
        assert status == 400, (invalid if len(str(invalid)) < 200 else "51 urls", status, result)
        checks += 1

    call("POST", "/attachments/report-false-positive", owner, {}, expected=204)
    call("POST", "/attachments/sender-report-false-positive", owner, {}, expected=204)

    # ---- guild recommendations ------------------------------------------------------
    sql(datasource, f"UPDATE dbo.guilds SET features=N'[' + CHAR(34) + N'DISCOVERABLE' + CHAR(34) + N']' WHERE id={gid};")
    recommendations = call("GET", "/guild-recommendations", viewer)
    assert list(recommendations) == ["recommended_guilds", "load_id"], recommendations
    assert recommendations["load_id"].startswith("server_recs/") and len(recommendations["load_id"]) == len("server_recs/") + 32, recommendations["load_id"]
    listed = {item["id"]: item for item in recommendations["recommended_guilds"]}
    assert gid in listed, listed.keys()
    assert listed[gid]["name"] == guild["name"] and "created_at" in listed[gid], listed[gid]
    call("GET", "/guild-recommendations", expected=400)

    # ---- pre-existing client fixtures (meowcord-only where discord-oss has no route) --
    waitlist = call("POST", "/hub-waitlist/signup", owner, {"email": "student@example.edu", "school": "Example"})
    assert waitlist == {"email": "student@example.edu", "school": "Example", "user_id": owner_id, "email_domain": "example.edu"}, waitlist
    bad_waitlist = call("POST", "/hub-waitlist/signup", owner, {"email": "student@example.edu"}, expected=400)
    assert bad_waitlist["code"] == 50035, bad_waitlist

    family = call("GET", "/family-center/@me", owner)
    assert family == {"teen_audit_log": None, "linked_users": [], "users": []}, family
    inventory = call("GET", "/content-inventory/users/@me", owner)
    assert inventory == {"request_id": None, "entries": [], "unranked_game_entries": [], "expired_at": None,
                         "refresh_stale_inbox_after_ms": None, "wait_ms_until_next_fetch": 1800000}, inventory
    assert call("GET", f"/content-inventory/users/{owner_id}/outbox", owner) == {"entries": []}
    assert call("GET", f"/content-inventory/users/@me/similar-games/{custom_game_id}", owner) == {"similar_games": []}
    for gated in ("/family-center/@me", "/content-inventory/users/@me", f"/content-inventory/users/{owner_id}/outbox"):
        unauthorized = call("GET", gated, expected=400)
        assert unauthorized["code"] == 40001, (gated, unauthorized)
    incidents = call("GET", "/incidents/unresolved.json")
    assert set(incidents) == {"page", "incidents"} and isinstance(incidents["incidents"], list), incidents
    assert isinstance(incidents["page"], dict) and "id" in incidents["page"], incidents["page"]

    print(f"PASS: {checks} client-extras checks")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    parser.add_argument("--origin", help="Loopback origin of an already-running disposable host")
    parser.add_argument("--disposable-host", action="store_true", help="Confirm a supplied --origin host/database is new and disposable")
    parser.add_argument("--datasource", help=r"SQL Server LocalDB datasource, e.g. (localdb)\SpacebarCheckXXXXXXXXXXXX")
    args = parser.parse_args()
    if args.origin:
        if not args.disposable_host or urlparse(args.origin).hostname not in ("127.0.0.1", "localhost", "::1"):
            parser.error("Use a loopback fresh test host and explicitly pass --disposable-host")
        if not args.datasource:
            parser.error("--datasource is required with --origin")
        run_contract(args.origin.rstrip("/"), args.datasource)
    else:
        with disposable_host(args.dll) as (origin, datasource):
            run_contract(origin, datasource)


if __name__ == "__main__":
    main()
