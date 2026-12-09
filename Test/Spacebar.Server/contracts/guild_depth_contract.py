"""Guild depth contract: widget PNG/JSON/shield, integrations, 13 analytics reports and the remaining
discord-oss guild routes, run end-to-end against a new, disposable SQL Server LocalDB instance and a
freshly-started native host (same lifecycle as smoke.py / join_requests_contract.py).

Never points at the real Spacebar/SpacebarTest databases: a brand-new sqllocaldb instance named
ZircordCheck<random> is created, migrated and torn down by this script alone. No sa password or
connection string is ever written to a source file; the one used here lives only in this process's env.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/guild_depth_contract.py
"""

import argparse
import base64
from contextlib import contextmanager
import hashlib
import hmac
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
# A well-known minimal valid 1x1 transparent PNG (same fixture as accounts_apps_extra_contract.py).
PNG_1X1_B64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


def totp(secret):
    """Current 6-digit TOTP for a raw secret, the same HMAC-SHA1 step the server checks."""
    digest = hmac.new(secret, (int(time.time()) // 30).to_bytes(8, "big"), hashlib.sha1).digest()
    offset = digest[-1] & 15
    return str((int.from_bytes(digest[offset:offset + 4], "big") & 0x7FFFFFFF) % 1_000_000).zfill(6)


def http(origin, method, path, token=None, body=None, raw=False, headers=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                       headers={"Content-Type": "application/json", **(headers or {}), **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        payload = response.read()
        if raw:
            return response.status, payload, response.headers
        return response.status, (json.loads(payload) if payload and "application/json" in response.headers.get("Content-Type", "") else None)


@contextmanager
def server(dll, env, directory, origin):
    with tempfile.TemporaryFile() as log:
        process = subprocess.Popen(["dotnet", str(dll), "--urls", origin], env=env, cwd=directory,
                                     stdout=log, stderr=subprocess.STDOUT)
        try:
            deadline = time.monotonic() + 120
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
            try:
                yield
            except Exception:
                # Dump the host log for the failing run: assertion messages carry no server-side detail.
                log.seek(0)
                tail = "\n".join(log.read().decode(errors="replace").splitlines()[-80:])
                print("---- native host log tail ----\n" + tail + "\n---- end host log ----")
                raise
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def sql(datasource, query):
    # Feed the batch through stdin: Windows command-line quoting mangles JSON double quotes in -Q.
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise RuntimeError(result.stdout + result.stderr + "\n" + query)


def valid_png(payload):
    """True for a decodable PNG: signature, IHDR first, every chunk CRC-correct, IDAT inflates to the raster."""
    if not payload.startswith(b"\x89PNG\r\n\x1a\n"):
        return False
    offset, chunks, header = 8, [], None
    idat = b""
    while offset + 12 <= len(payload):
        length = struct.unpack(">I", payload[offset:offset + 4])[0]
        kind = payload[offset + 4:offset + 8]
        data = payload[offset + 8:offset + 8 + length]
        crc = struct.unpack(">I", payload[offset + 8 + length:offset + 12 + length])[0]
        if zlib.crc32(kind + data) & 0xFFFFFFFF != crc:
            return False
        if header is None and kind != b"IHDR":
            return False
        if kind == b"IHDR":
            header = struct.unpack(">IIBBBBB", data)
        elif kind == b"IDAT":
            idat += data
        chunks.append(kind)
        offset += 12 + length
        if kind == b"IEND":
            break
    if not header or b"IDAT" not in chunks or chunks[-1] != b"IEND":
        return False
    width, height, depth, color, _, _, _ = header
    try:
        raster = zlib.decompress(idat)
    except zlib.error:
        return False
    stride = width * 4 + 1  # RGBA8 with a per-row filter byte
    return depth == 8 and color == 6 and len(raster) == stride * height


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200, headers=None):
        nonlocal checks
        status, result = http(origin, method, path, token, body, headers=headers)
        assert status == expected, (method, path, status, result if isinstance(result, dict) else result)
        checks += 1
        return result

    def register(label):
        name = "Gd" + label + uuid4().hex[:8]
        password = "Test!9" + uuid4().hex
        email = name.lower() + "@example.org"
        result = call("POST", "/auth/register", body={"username": name, "email": email,
                      "password": password, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"], email, password

    owner, owner_id, owner_email, owner_password = register("Owner")
    member, member_id, _, _ = register("Member")
    outsider, outsider_id, _, _ = register("Outsider")
    # The outsider is approved into the guild by the join-request flow below; keep a separate
    # account that never joins for the non-member discovery/visibility checks.
    stranger, stranger_id, _, _ = register("Stranger")

    guild = call("POST", "/guilds", owner, {"name": "DepthGuild-" + uuid4().hex[:6]}, expected=201)
    gid = guild["id"]
    channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "general", "type": 0}, expected=201)
    cid = channel["id"]
    try:
        # Non-members hit the permission gate before any id lookup: discord-oss getPermission
        # throws EntityNotFound(Member) -> 404 UNKNOWN_MEMBER (10007), not 403 MISSING_ACCESS,
        # for every member-scoped route (Route.ts permission middleware).
        for method, path, body in (
            ("GET", f"/guilds/{gid}/members", None),
            ("GET", f"/guilds/{gid}/members/{member_id}", None),
            ("PATCH", f"/guilds/{gid}/members/{member_id}", {"nick": "nope"}),
            ("DELETE", f"/guilds/{gid}/members/{member_id}", None),
            ("PATCH", f"/guilds/{gid}/members/@me", {"nick": "nope"}),
            ("GET", f"/channels/{cid}", None),
            ("PATCH", f"/channels/{cid}", {"name": "nope"}),
            ("PATCH", f"/guilds/{gid}", {"name": "nope"}),
            ("GET", f"/guilds/{gid}/space/widgets/hydrate", None),
        ):
            denied = call(method, path, outsider, body, expected=404)
            assert denied["code"] == 10007, (method, path, denied)
        # ---- part 5: guild PATCH ownership transfer + home_header -----------------------------------
        patched = call("PATCH", f"/guilds/{gid}", owner, {"home_header": "data:image/png;base64," + PNG_1X1_B64})
        assert patched["home_header"] and len(patched["home_header"]) == 32, patched["home_header"]
        call("PATCH", f"/guilds/{gid}", owner, {"home_header": None})
        # Transfer is owner-only and the target must be a non-bot member. Upstream's PUT with a
        # concrete member_id is the bot access-token path (MISSING_REQUIRED_OAUTH2_SCOPE for a
        # user token), so the owner seats the target through a guild invite instead.
        invite = call("POST", f"/channels/{cid}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
        call("POST", "/invites/" + invite["code"], member, expected=200)
        member_invite = invite["code"]
        call("PATCH", f"/guilds/{gid}", member, {"owner_id": owner_id}, expected=403)
        call("PATCH", f"/guilds/{gid}", owner, {"owner_id": outsider_id}, expected=404)
        transferred = call("PATCH", f"/guilds/{gid}", owner, {"owner_id": member_id})
        assert transferred["owner_id"] == member_id, transferred["owner_id"]
        # The previous owner still holds MANAGE_GUILD via the @everyone role; hand ownership back.
        call("PATCH", f"/guilds/{gid}", member, {"owner_id": owner_id})
        assert call("GET", f"/guilds/{gid}", owner)["owner_id"] == owner_id
        checks += 1

        # ---- part 5: member PATCH mute/deaf/channel move ---------------------------------------------
        call("PATCH", f"/guilds/{gid}/members/{member_id}", owner, {"mute": True}, expected=400)  # not connected to voice
        sql(datasource, "INSERT dbo.voice_states(id,user_id,channel_id,guild_id,session_id,deaf,mute,self_deaf,self_mute,self_video,self_stream,suppress) "
                        f"VALUES (9001,{member_id},{cid},{gid},N's1',0,0,0,0,0,0,0);")
        voice = call("POST", f"/guilds/{gid}/channels", owner, {"name": "talk", "type": 2}, expected=201)
        muted = call("PATCH", f"/guilds/{gid}/members/{member_id}", owner, {"mute": True, "deaf": True})
        assert muted["mute"] is True and muted["deaf"] is True, (muted["mute"], muted["deaf"])
        moved = call("PATCH", f"/guilds/{gid}/members/{member_id}", owner, {"channel_id": voice["id"]})
        assert moved["mute"] is True
        sql(datasource, f"DELETE dbo.voice_states WHERE id=9001;")

        # ---- part 5: role PATCH icon replace ---------------------------------------------------------
        # Upstream roles POST answers res.json(role) (200), unlike guild/channel/emoji creation (201).
        role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "Iconic"}, expected=200)
        denied = call("PATCH", f"/guilds/{gid}/roles/{role['id']}/members", outsider, {"member_ids": [member_id]}, expected=404)
        assert denied["code"] == 10007, denied
        denied = call("PATCH", f"/guilds/{gid}/roles/{role['id']}", outsider, {"name": "nope"}, expected=404)
        assert denied["code"] == 10007, denied
        icon = call("PATCH", f"/guilds/{gid}/roles/{role['id']}", owner, {"icon": "data:image/png;base64," + PNG_1X1_B64})
        assert icon["icon"] and len(icon["icon"]) == 32, icon["icon"]
        assert call("PATCH", f"/guilds/{gid}/roles/{role['id']}", owner, {"icon": None})["icon"] is None
        call("PATCH", f"/guilds/{gid}/roles/{role['id']}", owner, {"icon": "not-a-data-uri"}, expected=400)

        # ---- part 5: channel PATCH default_reaction_emoji + forum tag reconciliation --------------
        forum = call("POST", f"/guilds/{gid}/channels", owner, {"name": "forum", "type": 15}, expected=201)
        with_reaction = call("PATCH", f"/channels/{forum['id']}", owner, {"default_reaction_emoji": {"emoji_name": "🔥"}})
        assert with_reaction["default_reaction_emoji"] == {"emoji_id": None, "emoji_name": "🔥"}, with_reaction["default_reaction_emoji"]
        with_tags = call("PATCH", f"/channels/{forum['id']}", owner, {"available_tags": [{"name": "news"}, {"name": "help", "moderated": True}]})
        assert [t["name"] for t in with_tags["available_tags"]] == ["news", "help"], with_tags["available_tags"]
        tag_id = with_tags["available_tags"][0]["id"]
        kept = call("PATCH", f"/channels/{forum['id']}", owner, {"available_tags": [{"id": tag_id, "name": "announce"}, {"name": "misc"}]})
        names = {t["name"]: t["id"] for t in kept["available_tags"]}
        assert names["announce"] == tag_id and set(names) == {"announce", "misc"}, kept["available_tags"]
        call("PATCH", f"/channels/{forum['id']}", owner, {"available_tags": [{"name": f"t{i}"} for i in range(21)]}, expected=400)
        call("PATCH", f"/channels/{cid}", owner, {"available_tags": [{"name": "x"}]}, expected=400)

        # ---- part 5: theme upstream fields ----------------------------------------------------------
        theme = call("PATCH", f"/guilds/{gid}/theme", owner, {"preset_id": 7, "enabled": True,
                      "custom_user_theme_settings": {"colors": ["#aabbcc"], "gradient_color_stops": [0, 100], "gradient_angle": 45, "base_mix": 20}})
        assert theme["preset_id"] == 7 and theme["enabled"] is True and theme["theme"]["preset_id"] == 7, theme
        assert theme["custom_user_theme_settings"]["colors"] == ["#aabbcc"] and theme["custom_user_theme_settings"]["gradient_angle"] == 45, theme
        assert call("GET", f"/guilds/{gid}/theme", member)["preset_id"] == 7
        aliased = call("PATCH", f"/guilds/{gid}/theme", owner, {"theme_colors": ["#112233"], "theme_gradient_angle": 90})
        # discord-oss theme.ts returns only {theme,preset_id,custom_user_theme_settings,enabled};
        # the fork's legacy theme_colors alias is storage-only and must not leak into the response.
        assert aliased["custom_user_theme_settings"]["colors"] == ["#112233"] and "theme_colors" not in aliased, aliased
        call("PATCH", f"/guilds/{gid}/theme", member, {"enabled": False}, expected=403)

        # ---- part 5: member-verification join-request transitions ----------------------------------
        call("PATCH", f"/guilds/{gid}/member-verification", owner, {"enabled": True, "description": "Read the rules",
                       "form_fields": [{"field_type": "TERMS", "label": "I agree", "required": True}, {"field_type": "PARAGRAPH", "label": "Why?", "required": False}]})
        sql(datasource, "UPDATE dbo.guilds SET features = N'[' + CHAR(34) + N'MEMBER_VERIFICATION_GATE_ENABLED' + CHAR(34) "
                        f"+ N',' + CHAR(34) + N'MEMBER_VERIFICATION_MANUAL_APPROVAL' + CHAR(34) + N']' WHERE id={gid};")
        invite = call("POST", f"/channels/{cid}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
        # Loading the form with an invite code as a non-member starts a join request (draft) for an apply guild.
        with_guild = call("GET", f"/guilds/{gid}/member-verification?invite_code={invite['code']}&with_guild=true", outsider)
        assert with_guild["guild"]["id"] == gid and with_guild["guild"]["approximate_member_count"] >= 1, with_guild
        # member-verification.ts:31-37 spreads invite-guild fields plus both approximate counts.
        assert with_guild["guild"]["name"] == call("GET", f"/guilds/{gid}", owner)["name"], with_guild["guild"]
        assert isinstance(with_guild["guild"]["features"], list) and "approximate_presence_count" in with_guild["guild"], with_guild["guild"]
        started = call("GET", f"/guilds/{gid}/requests/@me", outsider)
        assert started["application_status"] == "STARTED"
        call("PUT", f"/guilds/{gid}/requests/@me", outsider, {"form_fields": [{"response": True}, {"response": "Because"}]})
        # Replacing the form with TERMS-only fields drops the guild out of apply mode and bulk-approves pending requests.
        settled = call("PATCH", f"/guilds/{gid}/member-verification", owner,
                       {"form_fields": [{"field_type": "TERMS", "label": "I agree", "required": True}]})
        assert "MEMBER_VERIFICATION_MANUAL_APPROVAL" not in call("GET", f"/guilds/{gid}", owner)["features"]
        assert call("GET", f"/join-requests/{started['id']}", owner)["application_status"] == "APPROVED"
        call("GET", f"/guilds/{gid}/members/{outsider_id}", owner)

        # ---- part 4: join-request guilds / own member / integration ids ----------------------------
        applicant, applicant_id, _, _ = register("Applicant")
        sql(datasource, "UPDATE dbo.guilds SET features = N'[' + CHAR(34) + N'MEMBER_VERIFICATION_GATE_ENABLED' + CHAR(34) "
                        f"+ N',' + CHAR(34) + N'MEMBER_VERIFICATION_MANUAL_APPROVAL' + CHAR(34) + N']' WHERE id={gid};")
        call("POST", "/invites/" + invite["code"], applicant)
        pending = call("GET", "/users/@me/join-request-guilds", applicant)
        assert any(g["id"] == gid for g in pending), pending
        mine = call("GET", f"/users/@me/guilds/{gid}/member", owner)
        assert mine["user"]["id"] == owner_id and gid not in mine["roles"], mine
        # users/@me/guilds/#guild_id/member.ts throws UNKNOWN_GUILD (404) when the caller is not a member.
        call("GET", f"/users/@me/guilds/{gid}/member", applicant, expected=404)

        # ---- part 2: integrations list + delete emits GUILD_INTEGRATIONS_UPDATE --------------------
        assert call("GET", f"/guilds/{gid}/integrations", owner) == []
        call("GET", f"/guilds/{gid}/integrations", applicant, expected=404)
        sql(datasource, f"""
            INSERT dbo.users(id,username,discriminator,desktop,mobile,premium,premium_type,bot,bio,[system],nsfw_allowed,mfa_enabled,created_at,verified,disabled,deleted,flags,public_flags,purchased_flags,premium_usage_flags,rights,data,fingerprints)
                VALUES (7001,N'Robo',N'0001',0,0,0,0,1,N'',0,1,0,SYSUTCDATETIME(),1,0,0,0,0,0,0,1,N'{{}}',N'[]');
            INSERT dbo.applications(id,name,hook,bot_public,bot_require_code_grant,verify_key,flags,owner_id,bot_user_id) VALUES (7001,N'Robo App',1,1,0,N'k',0,{owner_id},7001);
            INSERT dbo.members(id,guild_id,joined_at,deaf,mute,pending,bio,flags,settings) VALUES (7001,{gid},SYSUTCDATETIME(),0,0,0,N'',0,N'{{"message_notifications":1}}');
            INSERT dbo.member_roles([index],role_id) SELECT [index],{gid} FROM dbo.members WHERE guild_id={gid} AND id=7001;
            UPDATE dbo.guilds SET member_count=member_count+1 WHERE id={gid};
        """)
        integrations = call("GET", f"/guilds/{gid}/integrations", owner)
        assert len(integrations) == 1 and integrations[0]["id"] == "7001" and integrations[0]["type"] == "discord", integrations
        assert integrations[0]["application"]["bot"]["id"] == "7001" and integrations[0]["user"]["id"] == owner_id, integrations[0]
        assert call("GET", f"/users/@me/guilds/integration-application-ids", owner) == {gid: ["7001"]}
        call("DELETE", f"/guilds/{gid}/integrations/7001", owner, expected=204)
        assert call("GET", f"/guilds/{gid}/integrations", owner) == []
        call("DELETE", f"/guilds/{gid}/integrations/7001", owner, expected=404)
        # GUILD_INTEGRATIONS_UPDATE rides the native event bus (SpacebarEvents.PublishToUser); the
        # accompanying audit trail is what an HTTP client can observe, so assert it here.
        audit = call("GET", f"/guilds/{gid}/audit-logs?action_type=1", owner)
        assert audit["audit_log_entries"], audit

        # ---- part 1: widget settings / PNG / JSON / shield ------------------------------------------
        call("GET", f"/guilds/{gid}/widget.json", expected=400)  # disabled: EMBED_DISABLED
        settings = call("PATCH", f"/guilds/{gid}/widget", owner, {"enabled": True, "channel_id": cid})
        assert settings == {"enabled": True, "channel_id": cid}, settings
        assert call("GET", f"/guilds/{gid}/widget", owner) == {"enabled": True, "channel_id": cid}
        status, png, headers = http(origin, "GET", f"/guilds/{gid}/widget.png", raw=True)
        assert status == 200 and headers.get_content_type() == "image/png" and valid_png(png), (status, headers.get("Content-Type"), png[:16])
        checks += 1
        width, height = struct.unpack(">II", png[16:24])
        # Width depends on the host font (Verdana vs platform fallback); height is fixed.
        assert width >= 80 and height == 20, (width, height)  # "Discord" + "N Online" shield
        for style, size in (("banner1", (320, 82)), ("banner2", (320, 76)), ("banner3", (320, 68)), ("banner4", (320, 194))):
            status, png, _ = http(origin, "GET", f"/guilds/{gid}/widget.png?style={style}", raw=True)
            assert status == 200 and valid_png(png) and struct.unpack(">II", png[16:24]) == size, (style, status)
            checks += 1
        call("GET", f"/guilds/{gid}/widget.png?style=nope", expected=400)
        # widget.json: only members with a real online-like presence are listed, with that status.
        # last_seen is stamped so the 15s presence sweep (which expires rows with a null/stale last_seen)
        # cannot turn these fixtures offline between the INSERT and the widget request.
        sql(datasource, f"INSERT dbo.sessions(user_id,session_id,activities,client_info,status,client_status,last_seen) VALUES "
                        f"({owner_id},N'gd-online',N'[]',N'{{}}',N'idle',N'{{}}',SYSUTCDATETIME()),({member_id},N'gd-off',N'[]',N'{{}}',N'invisible',N'{{}}',SYSUTCDATETIME());")
        widget = call("GET", f"/guilds/{gid}/widget.json")
        assert [m["id"] for m in widget["members"]] == [owner_id] and widget["members"][0]["status"] == "idle", widget["members"]
        assert widget["members"][0]["avatar"] is None and "/embed/avatars/" in widget["members"][0]["avatar_url"], widget["members"][0]
        assert widget["instant_invite"] and widget["name"] == call("GET", f"/guilds/{gid}", owner)["name"]
        status, svg, headers = http(origin, "GET", f"/guilds/{gid}/shield.svg", raw=True)
        assert status == 200 and b"image/svg+xml" in headers.get_content_type().encode() and b"1 online" in svg, (status, svg[:80])
        checks += 1
        sql(datasource, "DELETE dbo.sessions WHERE session_id IN (N'gd-online',N'gd-off');")
        call("PATCH", f"/guilds/{gid}/widget", owner, {"enabled": False, "channel_id": None})

        # ---- part 3: analytics (VIEW_GUILD_INSIGHTS) -------------------------------------------------
        reports = ["overview", "engagement/overview", "engagement/base", "engagement/text-channels", "engagement/voice-channels",
                   "growth-activation/overview", "growth-activation/joins", "growth-activation/leavers", "growth-activation/joins-by-source",
                   "growth-activation/joins-by-invite-link", "growth-activation/activation", "growth-activation/retention", "growth-activation/membership"]
        sql(datasource, f"UPDATE dbo.roles SET permissions=N'524288' WHERE guild_id={gid} AND id={gid};")
        joined_today = call("GET", f"/guilds/{gid}/analytics/growth-activation/joins", owner)
        assert joined_today and joined_today[0]["joins"] >= 1, joined_today
        for report in reports:
            result = call("GET", f"/guilds/{gid}/analytics/{report}", owner)
            assert isinstance(result, list), (report, result)
            call("GET", f"/guilds/{gid}/analytics/{report}", applicant, expected=404)
        call("GET", f"/guilds/{gid}/analytics/overview", applicant, expected=404)
        sql(datasource, f"UPDATE dbo.roles SET permissions=N'0' WHERE guild_id={gid} AND id={gid};")
        call("GET", f"/guilds/{gid}/analytics/overview", member, expected=403)

        # ---- part 4: discovery search / emoji guild / top-* -----------------------------------------
        call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
        found = call("GET", "/discoverable-guilds/search?query=depthguild", stranger)
        assert found["total_count"] >= 1 and any(g["id"] == gid for g in found["guilds"]) and found["limit"] == 24, found
        listing = call("GET", "/discoverable-guilds?limit=1", stranger)
        assert listing["total"] >= 1 and len(listing["guilds"]) == 1, listing
        emoji = call("POST", f"/guilds/{gid}/emojis", owner, {"name": "gdsmile", "image": "data:image/png;base64," + PNG_1X1_B64}, expected=201)
        emoji_guild = call("GET", f"/emojis/{emoji['id']}/guild", stranger)
        assert emoji_guild["id"] == gid and emoji_guild["name"].startswith("DepthGuild"), emoji_guild
        call("GET", f"/emojis/1/guild", expected=404)
        top = call("GET", f"/guilds/{gid}/top-emojis", owner)
        assert top == {"items": []}, top
        call("POST", f"/channels/{cid}/messages", owner, {"content": f"<:gdsmile:{emoji['id']}> <a:x:{emoji['id']}>"})
        ranked = call("GET", f"/guilds/{gid}/top-emojis", owner)
        assert ranked["items"] and ranked["items"][0]["emoji_id"] == emoji["id"] and ranked["items"][0]["emoji_rank"] == 1, ranked
        assert call("GET", f"/guilds/{gid}/top-read-channels", owner)[0] == cid
        assert call("GET", f"/guilds/{gid}/top-soundboard-sounds", owner) == {"items": []}
        # Member.IsInGuildOrFail: a non-member (even a DISCOVERABLE lurker) is UNKNOWN_MEMBER.
        denied = call("GET", f"/guilds/{gid}/top-emojis", stranger, expected=404)
        assert denied["code"] == 10007, denied
        denied = call("GET", f"/guilds/{gid}/top-soundboard-sounds", stranger, expected=404)
        assert denied["code"] == 10007, denied

        # ---- part 4: members-search / mfa / ack / migrate / role connections -----------------------
        call("POST", f"/guilds/{gid}/members-search", member, {"limit": 5}, expected=403)
        search = call("POST", f"/guilds/{gid}/members-search", owner, {"limit": 5, "and_query": {"usernames": {"or_query": ["GDMEMBER"]}}})
        assert search["total_result_count"] == 1 and search["members"][0]["member"]["user"]["id"] == member_id, search
        assert search["members"][0]["member"]["roles"] == [] and search["members"][0]["join_source_type"] == 5, search["members"][0]
        assert search["members"][0]["source_invite_code"] == member_invite, search["members"][0]
        # The 0063 columns drive the source/incident filters exactly like members-search.ts:91,63.
        sql(datasource, f"UPDATE dbo.members SET source_invite_code=N'FILTERCODE', join_source_type=5, unusual_dm_activity_until=DATEADD(hour,1,SYSUTCDATETIME()) WHERE guild_id={gid} AND id={member_id};")
        def member_ids(query):
            result = call("POST", f"/guilds/{gid}/members-search", owner, {"limit": 100, **query})
            return [m["member"]["user"]["id"] for m in result["members"]]
        assert member_ids({"and_query": {"source_invite_code": {"or_query": ["FILTERCODE"]}}}) == [member_id]
        assert member_ids({"and_query": {"source_invite_code": {"or_query": ["OTHER"]}}}) == []
        assert member_id in member_ids({"and_query": {"join_source_type": {"or_query": [5]}}})
        now_ms = int(time.time() * 1000)
        assert member_id in member_ids({"and_query": {"safety_signals": {"unusual_dm_activity_until": {"range": {"gte": now_ms, "lte": now_ms + 7_200_000}}}}})
        assert member_id not in member_ids({"and_query": {"safety_signals": {"unusual_dm_activity_until": {"range": {"gte": now_ms + 7_200_000}}}}})
        role_query = call("POST", f"/guilds/{gid}/members-search", owner, {"or_query": {"role_ids": {"or_query": [role["id"]]}}})
        assert role_query["total_result_count"] == 0, role_query
        assert call("POST", f"/guilds/{gid}/members-search", owner, {"limit": 1001})["total_result_count"] >= 1  # clamped to 1000
        # mfa.ts refuses ELEVATED (level 1) unless the guild owner has MFA, and requireMfa demands a
        # recent mfa_verified ticket from the caller. Enable TOTP on the owner (session stays valid),
        # then log in and finish MFA so the guild call can present that ticket.
        secret = os.urandom(20)
        sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1,totp_secret=N'{base64.b32encode(secret).decode()}',totp_last_ticket=NULL WHERE id={owner_id};")
        if time.time() % 30 > 27:
            time.sleep(30 - (time.time() % 30) + 0.3)
        challenge = call("POST", "/auth/login", body={"login": owner_email, "password": owner_password})
        assert challenge.get("mfa") is True and challenge.get("ticket"), challenge
        recent = call("POST", "/mfa/finish", owner, {"ticket": challenge["ticket"], "mfa_type": "totp", "data": totp(secret)})
        assert recent.get("token"), recent
        mfa_headers = {"X-Discord-MFA-Authorization": recent["token"]}
        assert call("POST", f"/guilds/{gid}/mfa", owner, {"level": 1}, headers=mfa_headers) == {"level": 1}
        assert call("GET", f"/guilds/{gid}", owner)["mfa_level"] == 1
        assert call("POST", f"/guilds/{gid}/mfa", owner, {"level": 0}, headers=mfa_headers) == {"level": 0}
        call("POST", f"/guilds/{gid}/mfa", owner, {"level": 2}, expected=400)
        call("POST", f"/guilds/{gid}/mfa", member, {"level": 1}, expected=403)
        call("POST", f"/guilds/{gid}/ack/21/{cid}", member, expected=204)
        call("POST", f"/guilds/{gid}/ack/21/{cid}", stranger, expected=404)
        assert call("POST", f"/guilds/{gid}/migrate-command-scope", owner) == {"integration_ids_with_app_commands": []}
        call("POST", f"/guilds/{gid}/migrate-command-scope", applicant, expected=404)
        assert call("GET", f"/guilds/{gid}/roles/{role['id']}/connections/configuration", member) == []
        stored = call("PUT", f"/guilds/{gid}/roles/{role['id']}/connections/configuration", owner, [{"type": "youtube", "id": "yt"}])
        assert stored == [{"type": "youtube", "id": "yt"}], stored
        assert call("GET", f"/guilds/{gid}/roles/{role['id']}/connections/configuration", member) == [{"type": "youtube", "id": "yt"}]
        call("PUT", f"/guilds/{gid}/roles/{role['id']}/connections/configuration", member, [], expected=403)

        # ---- part 4: bulk guild settings + clan ------------------------------------------------------
        call("PATCH", f"/users/@me/guilds/{gid}/settings", member, {"muted": True})
        bulk = call("PATCH", "/users/@me/guilds/settings", member, {"guilds": {gid: {"message_notifications": 2}}})
        assert len(bulk) == 1 and bulk[0]["guild_id"] == gid and bulk[0]["message_notifications"] == 2 and bulk[0]["muted"] is True, bulk
        assert bulk[0]["channel_overrides"] == [] and bulk[0]["version"] >= 1, bulk[0]
        assert call("GET", f"/users/@me/guilds/{gid}/settings", member)["message_notifications"] == 2
        call("PATCH", "/users/@me/guilds/settings", member, {"guilds": {"1": {"message_notifications": 2}}}, expected=404)
        call("PUT", "/users/@me/clan", member, {"identity_guild_id": gid, "identity_enabled": True}, expected=400)  # no server tag yet
        call("PATCH", f"/guilds/{gid}/profile", owner, {"tag": "DEPT"})
        clan = call("PUT", "/users/@me/clan", member, {"identity_guild_id": gid, "identity_enabled": True})
        assert clan["primary_guild"]["tag"] == "DEPT" and clan["primary_guild"]["identity_guild_id"] == gid, clan["primary_guild"]
        cleared = call("PUT", "/users/@me/clan", member, {"identity_guild_id": None, "identity_enabled": False})
        assert cleared["primary_guild"]["identity_enabled"] is False, cleared["primary_guild"]

        # ---- part 5: invites (group DM, defaults) -----------------------------------------------------
        plain = call("POST", f"/channels/{cid}/invites", owner, {}, expected=201)
        assert plain["max_age"] == 86400 and plain["temporary"] is False, plain
        forever = call("POST", f"/channels/{cid}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
        assert forever["max_age"] == 0 and forever["expires_at"] is None, forever
        # A group DM needs the creator plus two others (one other is a plain DM, which cannot host an invite).
        # The outsider stays out of it so the non-recipient invite attempt below is UNKNOWN_CHANNEL.
        group = call("POST", "/users/@me/channels", owner, {"recipients": [member_id, stranger_id]})
        assert group["type"] == 3, group
        group_invite = call("POST", f"/channels/{group['id']}/invites", owner, {}, expected=201)
        assert len(group_invite["code"]) == 8 and group_invite["channel"]["id"] == group["id"] and group_invite["inviter"]["id"] == owner_id, group_invite
        call("POST", f"/channels/{group['id']}/invites", outsider, expected=404)
        joined_group = call("POST", "/invites/" + group_invite["code"], outsider)
        assert joined_group["channel"]["id"] == group["id"] and joined_group["new_member"] is True, joined_group
        assert joined_group["approximate_member_count"] >= 3, joined_group
        group_messages = call("GET", f"/channels/{group['id']}/messages", outsider)
        assert any(message["type"] == 1 for message in group_messages), [m["type"] for m in group_messages]
        sql(datasource, f"DELETE dbo.recipients WHERE channel_id={group['id']} AND user_id={outsider_id};")

        # ---- part 5: templates (hydrated guild + template settings) ---------------------------------
        call("PATCH", f"/guilds/{gid}", owner, {"description": "Templated", "verification_level": 3, "afk_timeout": 900})
        # templates.ts documents 200 for POST (res.json), unlike guild/channel creation.
        template = call("POST", f"/guilds/{gid}/templates", owner, {"name": "DepthTemplate", "description": "x"})
        created = call("POST", "/guilds/templates/" + template["code"], member, {"name": "FromTemplate-" + uuid4().hex[:6]}, expected=201)
        assert created["description"] == "Templated" and created["verification_level"] == 3 and created["afk_timeout"] == 900, (created["description"], created["verification_level"], created["afk_timeout"])
        assert created["roles"] and created["channels"] and created["members"][0]["user"]["id"] == member_id, created.keys()
        assert call("GET", "/guilds/templates/" + template["code"], member)["usage_count"] == 1
        call("DELETE", f"/guilds/{created['id']}", member, expected=204)

        # ---- part 5: sticker packs are ensured ------------------------------------------------------
        # sticker-packs/index.ts uses route() with the default required authentication.
        packs = call("GET", "/sticker-packs", owner)
        assert isinstance(packs["sticker_packs"], list), packs

        # ---- part 5: user-facing ban CRUD (bans.ts) --------------------------------------------------
        call("PUT", f"/guilds/{gid}/bans/{stranger_id}", owner, {"delete_message_seconds": 0, "reason": "contract"}, expected=204)
        ban_list = call("GET", f"/guilds/{gid}/bans", owner)
        assert any(b["user"]["id"] == stranger_id and b["reason"] == "contract" for b in ban_list), ban_list
        one_ban = call("GET", f"/guilds/{gid}/bans/{stranger_id}", owner)
        assert one_ban["user"]["id"] == stranger_id, one_ban
        call("GET", f"/guilds/{gid}/bans/999999999999999999", owner, expected=404)
        call("GET", f"/guilds/{gid}/bans", stranger, expected=403)
        call("GET", f"/guilds/{gid}/bans?limit=1001", owner, expected=400)
        call("GET", f"/guilds/{gid}/bans?after={stranger_id}", owner)
        call("GET", f"/guilds/{gid}/bans?before={stranger_id}", owner)
        call("PUT", f"/guilds/{gid}/bans/{owner_id}", owner, {}, expected=403)  # owner cannot ban self
        call("PUT", f"/guilds/{gid}/bans/{stranger_id}", owner, {}, expected=204)  # already banned: no-op
        call("DELETE", f"/guilds/{gid}/bans/{stranger_id}", owner, expected=204)
        call("GET", f"/guilds/{gid}/bans/{stranger_id}", owner, expected=404)
        # bans.ts DELETE finds the row and deletes it; a self-executed ban row is not filtered out.
        sql(datasource, f"INSERT dbo.bans(id,guild_id,user_id,executor_id,reason) VALUES (770000000000000001,{gid},{stranger_id},{stranger_id},N'self');")
        call("DELETE", f"/guilds/{gid}/bans/{stranger_id}", owner, expected=204)
        call("GET", f"/guilds/{gid}/bans/{stranger_id}", owner, expected=404)
        call("DELETE", f"/guilds/{gid}/bans/{stranger_id}", owner, expected=404)
        # ---- subagent batch: rtc_region, lurker preview, invite JSON, role positions, projection ----
        # channels.rtc_region is a voice/stage-only string column (migration 0071).
        voice_region = call("POST", f"/guilds/{gid}/channels", owner, {"name": "region", "type": 2, "rtc_region": "us-east"}, expected=201)
        assert voice_region["rtc_region"] == "us-east", voice_region.get("rtc_region")
        changed = call("PATCH", f"/channels/{voice_region['id']}", owner, {"rtc_region": "eu-west"})
        assert changed["rtc_region"] == "eu-west", changed.get("rtc_region")
        cleared = call("PATCH", f"/channels/{voice_region['id']}", owner, {"rtc_region": None})
        assert cleared["rtc_region"] is None, cleared.get("rtc_region")
        text_region = call("PATCH", f"/channels/{cid}", owner, {"rtc_region": "eu-west"})
        assert "rtc_region" not in text_region or text_region["rtc_region"] is None, text_region.get("rtc_region")

        # Member projection carries upstream's PublicMemberProjection fields.
        projected = call("GET", f"/guilds/{gid}/members/{member_id}", owner)
        for key in ("unusual_dm_activity_until", "avatar_decoration_data", "collectibles", "display_name_styles"):
            assert key in projected, (key, projected.keys())

        # Role create shifts EVERY non-@everyone role; delete leaves the gap.
        before_positions = {row["id"]: row["position"] for row in call("GET", f"/guilds/{gid}/roles", owner)}
        fresh_role = call("POST", f"/guilds/{gid}/roles", owner, {"name": "Shifted", "position": 1}, expected=200)
        after_positions = {row["id"]: row["position"] for row in call("GET", f"/guilds/{gid}/roles", owner)}
        for role_id, position in before_positions.items():
            if role_id == gid:
                assert after_positions[role_id] == position, ("everyone moved", role_id, position, after_positions[role_id])
            else:
                assert after_positions[role_id] == position + 1, ("role not shifted", role_id, position, after_positions[role_id])
        call("DELETE", f"/guilds/{gid}/roles/{fresh_role['id']}", owner, expected=204)
        kept = {row["id"]: row["position"] for row in call("GET", f"/guilds/{gid}/roles", owner)}
        for role_id, position in after_positions.items():
            if role_id == fresh_role["id"]:
                assert role_id not in kept
            else:
                assert kept[role_id] == position, ("delete renumbered", role_id, position, kept[role_id])

        # Timeout disconnects voice (VoiceChannels.move(..., null)).
        sql(datasource, f"INSERT dbo.voice_states(id,user_id,channel_id,guild_id,session_id,deaf,mute,self_deaf,self_mute,self_video,self_stream,suppress) "
                        f"VALUES (9002,{member_id},{voice_region['id']},{gid},N's2',0,0,0,0,0,0,0);")
        timeout_at = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + 3600))
        timed_out = call("PATCH", f"/guilds/{gid}/members/{member_id}", owner, {"communication_disabled_until": timeout_at})
        assert timed_out["communication_disabled_until"] is not None, timed_out
        sql(datasource, "IF EXISTS(SELECT 1 FROM dbo.voice_states WHERE id=9002 AND channel_id IS NOT NULL) THROW 51000,'timeout did not disconnect voice',1;")
        sql(datasource, "DELETE dbo.voice_states WHERE id=9002;")

        # Onboarding GET needs no membership.
        onboarding = call("GET", f"/guilds/{gid}/onboarding", stranger)
        assert onboarding["guild_id"] == gid and onboarding["prompts"] == [], onboarding

        # Guild invite join answers the public invite JSON key set, not the raw row.
        rejoin = call("POST", "/invites/" + member_invite, member)
        assert rejoin["new_member"] is False, rejoin
        assert {"code", "type", "guild_id", "flags", "expires_at", "approximate_member_count", "is_nickname_changeable",
                "new_member", "show_verification_form", "roles", "channel", "guild", "profile", "inviter"} <= set(rejoin), rejoin.keys()

        # Raid pause refuses a non-member's join until it expires.
        sql(datasource, f"MERGE dbo.guild_raid_state AS t USING (SELECT {gid} guild_id) AS s ON t.guild_id=s.guild_id "
                        "WHEN MATCHED THEN UPDATE SET invites_paused_until=DATEADD(hour,1,SYSUTCDATETIME()) "
                        "WHEN NOT MATCHED THEN INSERT (guild_id,invites_paused_until) VALUES (s.guild_id,DATEADD(hour,1,SYSUTCDATETIME()));")
        raider, raider_id, _, _ = register("Raider")
        paused = call("POST", "/invites/" + member_invite, raider, expected=403)
        assert paused["message"] == "Invites to this server are paused.", paused
        sql(datasource, f"UPDATE dbo.guild_raid_state SET invites_paused_until=DATEADD(hour,-1,SYSUTCDATETIME()) WHERE guild_id={gid};")
        call("POST", "/invites/" + member_invite, raider)
        call("DELETE", f"/guilds/{gid}/members/{raider_id}", owner, expected=204)

        # Lurker preview: no membership row, joined_at null in the HTTP preview payload.
        sql(datasource, f"UPDATE dbo.guilds SET features=N'[' + CHAR(34) + N'DISCOVERABLE' + CHAR(34) + N']' WHERE id={gid};")
        lurker, lurker_id, _, _ = register("Lurker")
        preview = call("PUT", f"/guilds/{gid}/members/@me?lurker=true", lurker)
        assert preview["joined_at"] is None and preview["members"] == [], (preview.get("joined_at"), preview.get("members"))
        call("GET", f"/guilds/{gid}/members/{lurker_id}", owner, expected=404)

        # A kick on an MFA-level guild needs a second factor (members/#member_id/index.ts:520).
        # An earlier TOTP ticket flow enabled MFA on the owner; clear it so this assertion
        # actually exercises the missing-factor path.
        sql(datasource, f"UPDATE dbo.users SET mfa_enabled=0 WHERE id={owner_id};")
        sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={gid};")
        kick = call("DELETE", f"/guilds/{gid}/members/{member_id}", owner, expected=403)
        assert kick["code"] == 60003, kick
        sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={gid};")

        # ---- permission MFA gate (discord-oss Permissions.assertMfa) --------------------------------
        # Elevated permissions require MFA when the guild has mfa_level != 0 and the caller has no
        # second factor: {code:60003,message:"Two factor is required for this operation"} with 403.
        mfa_guild = call("POST", "/guilds", owner, {"name": "MfaGuild-" + uuid4().hex[:6]}, expected=201)
        mfa_gid = mfa_guild["id"]
        mfa_channel = call("POST", f"/guilds/{mfa_gid}/channels", owner, {"name": "mfa", "type": 0}, expected=201)
        mfa_role = call("POST", f"/guilds/{mfa_gid}/roles", owner, {"name": "MfaRole"}, expected=200)
        # An earlier ticket flow enabled TOTP on the owner and never cleared it.
        sql(datasource, f"UPDATE dbo.users SET mfa_enabled=0 WHERE id={owner_id};")
        sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={mfa_gid};")
        for method, path, body in (
            ("PATCH", f"/channels/{mfa_channel['id']}", {"name": "mfa-renamed"}),
            ("POST", f"/guilds/{mfa_gid}/roles", {"name": "MfaRole2"}),
            ("PATCH", f"/guilds/{mfa_gid}/roles/{mfa_role['id']}", {"name": "MfaRole3"}),
            ("PATCH", f"/guilds/{mfa_gid}", {"name": "MfaGuildRenamed"}),
        ):
            refused = call(method, path, owner, body, expected=403)
            assert refused["code"] == 60003, (method, path, refused)
        # The same calls pass once the account has a second factor.
        sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={owner_id};")
        call("PATCH", f"/channels/{mfa_channel['id']}", owner, {"name": "mfa-renamed"})
        call("PATCH", f"/guilds/{mfa_gid}", owner, {"name": "MfaGuildRenamed"})
        sql(datasource, f"UPDATE dbo.users SET mfa_enabled=0 WHERE id={owner_id};")

        print(f"PASS: {checks} guild depth HTTP checks (widget PNG/JSON/shield, integrations, 13 analytics "
              "reports, guild/member/role/channel/theme/verification/invite/template/discovery round-trips)")
    finally:
        sql(datasource, "DELETE dbo.sessions WHERE session_id IN (N'gd-online',N'gd-off');")
        call("DELETE", f"/guilds/{gid}", owner, expected=204)


def main(dll):
    instance = "ZircordCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    with tempfile.TemporaryDirectory(prefix="spacebar-guilddepth-") as directory:
        # Python's private DACL hides TemporaryDirectory from LocalDB's service token.
        run("icacls", directory, "/inheritance:e")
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
                         "Spacebar__General__InstanceName": "Discord",
                         # This script registers several fixture accounts; registration is limited to
                         # 2 per 12h per address upstream and throttling is not what it tests.
                         "Spacebar__Limits__Rate__Enabled": "false",
                         # No outbound fetches: the sticker-pack import must be a no-op, never a test dependency.
                         "Spacebar__externalRequests__discordStickerPacks": "false",
                        "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                        # Otherwise the first guild auto-registers as the instance auto-join target, making
                        # every later registration an instant member (unrelated to this contract).
                        "Spacebar__guild__autoJoin__enabled": "false"})
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with server(dll, env, directory, origin):
                run_contract(origin, datasource)
        finally:
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
