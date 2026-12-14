"""IP-identity cutover and profile-widget contract.

Login and registration persist upstream iph1_ HMAC-SHA256 address hashes (not the plaintext
address) on dbo.users.registration_ip / registration_ip_group and dbo.sessions.last_seen_ip /
last_seen_ip_group. A ban stored as either the plaintext address or that hash still blocks
register, login and an existing session. GET/PUT /users/@me/widgets and suggested-games follow
the upstream widget routes. Billing country (ACC-S05) answers 200 {} when the ipdata provider
fails and the provider country_code when it works, against a local stub.

The catalog name SpacebarTest is created on a brand-new sqllocaldb instance SpacebarCheck<random>
and dropped with that instance. It is not the shared Spacebar or SpacebarTest database.

Usage (from repo root, after a normal build):
  python Test/Spacebar.Server/ip_identity_contract.py
"""

import argparse
import base64
import hashlib
import hmac
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.request import Request, urlopen
from uuid import uuid4

from accounts_apps_extra_contract import make_stub


PROJECT = Path(__file__).resolve().parents[3] / "Spacebar.API"
MIGRATION = PROJECT.parent / "Spacebar.DbModel" / "Sql" / "0032_ip_identity.sql"
SURFACES = json.dumps({
    "widget_top": {"layout": "widget_top_hero", "components": {}},
    "widget_bottom": {"layout": "widget_bottom_stats", "components": {}},
    "add_widget_preview": {"layout": "add_widget_preview_hero", "components": {}},
})


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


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
        parsed = json.loads(raw) if raw else None
        return response.status, parsed


def sql(datasource, query):
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W", "-w", "65535"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout.strip()


def ip_hash(secret, key):
    digest = hmac.new(secret.encode(), key.encode(), hashlib.sha256).digest()
    return "iph1_" + base64.urlsafe_b64encode(digest).decode().rstrip("=")


def field_code(body, name):
    return body["errors"][name]["_errors"][0]


def run_contract(origin, datasource, secret, screen_received, screen_lock, ipdata_state):
    checks = 0
    loopback = ip_hash(secret, "127.0.0.1")

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        if method == "PATCH" and path == "/users/@me": print("DBG", status, body, flush=True)
        assert status == expected, (method, path, status, result)
        checks += 1
        return result

    def register(label):
        name = "Ip" + label + uuid4().hex[:8]
        password = "Test!9" + uuid4().hex
        email = name.lower() + "@example.org"
        result = call("POST", "/auth/register", body={
            "username": name, "email": email, "password": password,
            "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        user_id = int(call("GET", "/auth/whoami", token)["id"])
        return token, user_id, email, password

    # The runner already applied 0032. Applying the script again must not add a second column or index.
    for _ in range(2):
        run("sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-i", str(MIGRATION))
        checks += 1
    assert sql(datasource, """
        SELECT CONCAT(
          CASE WHEN COL_LENGTH('dbo.users','registration_ip')=128 THEN 1 ELSE 0 END,
          CASE WHEN COL_LENGTH('dbo.users','registration_ip_group')=128 THEN 1 ELSE 0 END,
          CASE WHEN COL_LENGTH('dbo.sessions','last_seen_ip_group')=128 THEN 1 ELSE 0 END,
          (SELECT COUNT(*) FROM sys.indexes WHERE name IN
            (N'ix_users_registration_ip', N'ix_users_registration_ip_group', N'ix_sessions_last_seen_ip_group')),
          CASE WHEN EXISTS(SELECT 1 FROM dbo.spacebar_schema_migrations WHERE name=N'0032_ip_identity.sql') THEN 1 ELSE 0 END);
        """) == "11131"
    checks += 1

    token, user_id, email, password = register("A")
    stored = sql(datasource, f"""
        SELECT CONCAT(u.registration_ip, '|', u.registration_ip_group, '|', s.last_seen_ip, '|', s.last_seen_ip_group, '|',
          CASE WHEN u.registration_ip LIKE N'%127.0.0.1%' OR s.last_seen_ip LIKE N'%127.0.0.1%' THEN 1 ELSE 0 END)
        FROM dbo.users u JOIN dbo.sessions s ON s.user_id=u.id WHERE u.id={user_id};
        """)
    assert stored == f"{loopback}|{loopback}|{loopback}|{loopback}|0", stored
    checks += 1
    bad, body = http(origin, "POST", "/auth/login", body={"login": email, "password": "not-the-password"})
    assert bad == 400 and body["code"] == 50035 and field_code(body, "login")["code"] == "INVALID_LOGIN", body
    assert field_code(body, "password")["code"] == "INVALID_LOGIN", body
    checks += 1
    assert call("GET", "/auth/whoami", token)["id"] == str(user_id)
    logged = call("POST", "/auth/login", body={"login": email, "password": password})
    assert "token" in logged and logged["user_id"] == str(user_id), logged
    assert sql(datasource, f"""
        SELECT CONCAT(COUNT(*), '|', COUNT(DISTINCT last_seen_ip), '|', MIN(last_seen_ip_group))
        FROM dbo.sessions WHERE user_id={user_id};
        """) == f"2|1|{loopback}"
    checks += 1

    def ban(address, ban_id, allow=0):
        sql(datasource, f"""
            INSERT dbo.instance_bans (id, ip_address, reason, is_allowlisted)
            VALUES ({ban_id}, N'{address}', N'contract', {allow});""")

    def unban(ban_id):
        sql(datasource, f"DELETE dbo.instance_bans WHERE id={ban_id};")

    def blocked_session():
        status, body = http(origin, "GET", "/auth/whoami", token)
        assert status == 400 and body["code"] == 40001, (status, body)

    ban("127.0.0.1", 910000000000000001)
    blocked_session()
    checks += 1
    status, body = http(origin, "POST", "/auth/login", body={"login": email, "password": password})
    assert status == 403 and body["message"] == "Sign-in from this network is blocked on this instance", body
    checks += 1
    status, body = http(origin, "POST", "/auth/register", body={
        "username": "IpBan" + uuid4().hex[:8], "email": uuid4().hex[:8] + "@example.org",
        "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
    assert status == 403 and body["message"] == "Registration is unavailable.", body
    checks += 1
    unban(910000000000000001)
    assert call("GET", "/auth/whoami", token)["id"] == str(user_id)

    ban(loopback, 910000000000000002)
    blocked_session()
    checks += 1
    status, body = http(origin, "POST", "/auth/login", body={"login": email, "password": password})
    assert status == 403 and body["message"] == "Sign-in from this network is blocked on this instance", body
    checks += 1
    unban(910000000000000002)
    assert call("GET", "/auth/whoami", token)["id"] == str(user_id)
    ban(loopback, 910000000000000003, allow=1)
    assert call("GET", "/auth/whoami", token)["id"] == str(user_id)
    unban(910000000000000003)

    status, body = http(origin, "GET", "/users/@me/widgets")
    assert status == 400 and body["code"] == 40001, (status, body)
    checks += 1
    assert call("GET", "/users/@me/widgets", token) == {"widgets": []}
    created = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "note", "text": "hello"}}]})
    assert len(created["widgets"]) == 1 and created["widgets"][0]["data"] == {"type": "note", "text": "hello"}, created
    widget_id = created["widgets"][0]["id"]
    assert widget_id.isdigit() and len(widget_id) > 4, created
    checks += 1
    kept = call("PUT", "/users/@me/widgets", token, {"widgets": [{"id": widget_id, "data": {"type": "note", "text": "again"}}]})
    assert kept["widgets"][0]["id"] == widget_id and kept["widgets"][0]["data"]["text"] == "again", kept
    assert call("GET", "/users/@me/widgets", token) == kept
    empty = call("PUT", "/users/@me/widgets", token, {"widgets": []})
    assert empty == {"widgets": []} and call("GET", "/users/@me/widgets", token) == {"widgets": []}
    too_many = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "note"}}] * 13}, expected=400)
    assert field_code(too_many, "widgets")["code"] == "BASE_TYPE_BAD_LENGTH", too_many
    long_text = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "note", "text": "x" * 257}}]}, expected=400)
    assert field_code(long_text, "widgets.0.data.text")["code"] == "BASE_TYPE_MAX_LENGTH", long_text

    other_token, other_id, _, _ = register("B")
    app_id = 920000000000000001
    other_app = 920000000000000002
    surfaces = SURFACES.replace("'", "''")
    sql(datasource, f"""
        INSERT dbo.applications (id, name, hook, bot_public, bot_require_code_grant, verify_key, flags, owner_id)
        VALUES ({app_id}, N'Own widget', 0, 1, 0, N'k', 0, {user_id}),
               ({other_app}, N'Their widget', 0, 1, 0, N'k', 0, {other_id});
        INSERT dbo.application_widget_configs (application_id, config_id, surfaces, is_public)
        VALUES ({app_id}, 1, N'{surfaces}', 0), ({other_app}, 2, N'{surfaces}', 0);
        """)
    owned = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "application", "application_id": str(app_id), "extra": "drop"}}]})
    assert owned["widgets"][0]["data"] == {"type": "application", "application_id": str(app_id)}, owned
    checks += 1
    missing = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "application", "application_id": "930000000000000009"}}]}, expected=400)
    assert field_code(missing, "widgets.0.data")["message"] == "This application has no profile widget.", missing
    foreign = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "application", "application_id": str(other_app)}}]}, expected=400)
    assert field_code(foreign, "widgets.0.data")["message"] == "Only the application's owner can add this widget.", foreign
    duplicate = call("PUT", "/users/@me/widgets", token, {"widgets": [
        {"data": {"type": "application", "application_id": str(app_id)}},
        {"data": {"type": "application", "application_id": str(app_id)}},
    ]}, expected=400)
    assert field_code(duplicate, "widgets")["message"] == "Each application widget can only be added once.", duplicate
    sql(datasource, f"UPDATE dbo.application_widget_configs SET is_public=1 WHERE application_id={other_app};")
    published = call("PUT", "/users/@me/widgets", token, {"widgets": [{"data": {"type": "application", "application_id": str(other_app)}}]})
    assert published["widgets"][0]["data"]["application_id"] == str(other_app), published
    checks += 1

    game_id = 930000000000000011
    sql(datasource, f"""
        INSERT dbo.custom_games (id, name) VALUES ({game_id}, N'Minecraft'), ({game_id + 1}, N'Not A Suggested Game');
        """)
    suggested = call("GET", "/users/@me/widgets/suggested-games", token)
    assert suggested["suggested_wishlist_games"] == [] and suggested["suggested_games"] == [str(game_id)], suggested
    checks += 1
    # The other account's session still authenticates after the caller's widget writes.
    assert call("GET", "/auth/whoami", other_token)["id"] == str(other_id)

    # ---------------------------------------------------------------- 8. account/profile fields
    png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGBgAAAABQABpfZFQAAAAABJRU5ErkJggg=="

    # global_name: trim, 32-char cap, empty -> null, projected privately and publicly.
    renamed = call("PATCH", "/users/@me", token, {"global_name": "  Display Name  "})
    assert renamed["global_name"] == "Display Name", renamed
    too_long = call("PATCH", "/users/@me", token, {"global_name": "x" * 33}, expected=400)
    assert "global_name" in too_long["errors"], too_long
    cleared = call("PATCH", "/users/@me", token, {"global_name": "   "})
    assert cleared.get("global_name") is None, cleared
    call("PATCH", "/users/@me", token, {"global_name": "Public Name"})
    assert call("GET", "/users/@me", token)["global_name"] == "Public Name"
    assert call("GET", f"/users/{user_id}", token)["global_name"] == "Public Name"

    # flags: only PREMIUM_PROMO_DISMISSED (1<<5) and HAS_UNREAD_URGENT_MESSAGES (1<<13) mutate.
    flagged = call("PATCH", "/users/@me", token, {"flags": (1 << 5) | (1 << 13) | 1})
    assert int(flagged["flags"]) & 8224 == 8224 and int(flagged["flags"]) & 1 == 0, flagged["flags"]
    cleared_flags = call("PATCH", "/users/@me", token, {"flags": 0})
    assert int(cleared_flags["flags"]) & 8224 == 0, cleared_flags["flags"]

    # recent_avatars: seed ten, upload prepends/de-dupes/caps at ten, avatar_id selects and wins.
    seed = json.dumps([{"id": str(1000 + i), "storage_hash": f"seed{i}", "description": None} for i in range(1, 11)])
    sql(datasource, f"UPDATE dbo.users SET recent_avatars=N'{seed}' WHERE id={user_id};")
    uploaded = call("PATCH", "/users/@me", token, {"avatar": png, "avatar_description": "uploaded"})
    uploaded_hash = uploaded["avatar"]
    assert uploaded_hash
    gallery = call("GET", "/users/@me/avatars", token)["avatars"]
    assert len(gallery) == 10 and gallery[0]["storage_hash"] == uploaded_hash and gallery[0]["description"] == "uploaded", gallery
    assert [x["storage_hash"] for x in gallery].count(uploaded_hash) == 1 and gallery[-1]["storage_hash"] == "seed9", gallery
    call("PATCH", "/users/@me", token, {"avatar": png})
    again = call("GET", "/users/@me/avatars", token)["avatars"]
    assert len(again) == 10 and [x["storage_hash"] for x in again].count(uploaded_hash) == 1, again
    picked = again[4]
    selected = call("PATCH", "/users/@me", token, {"avatar_id": picked["id"]})
    assert selected["avatar"] == picked["storage_hash"], selected
    over = call("PATCH", "/users/@me", token, {"avatar_id": picked["id"], "avatar": png})
    assert over["avatar"] == picked["storage_hash"], over
    assert call("GET", "/users/@me/avatars", token)["avatars"][0]["storage_hash"] == uploaded_hash
    unknown_avatar = call("PATCH", "/users/@me", token, {"avatar_id": "999999999999999999"}, expected=400)
    assert field_code(unknown_avatar, "avatar_id")["code"] == "UNKNOWN_AVATAR", unknown_avatar
    call("DELETE", f"/users/@me/avatars/{picked['id']}", token, expected=204)
    assert all(x["id"] != picked["id"] for x in call("GET", "/users/@me/avatars", token)["avatars"])

    # typing_indicator_style: emoji lookup, clamps, 32 code points, empty -> null.
    emoji_id = 943000000000000001
    sql(datasource, f"INSERT dbo.emojis (id, animated, available, guild_id, user_id, managed, name, require_colons, roles) VALUES ({emoji_id}, 1, 1, NULL, {user_id}, 0, N'party', 1, N'[]');")
    styled = call("PATCH", "/users/@me", token, {"typing_indicator_style": {
        "emojis": [{"custom_emoji_id": str(emoji_id)}, {"unicode_emoji": "😀"}],
        "animation": 3, "typing_suggestion": 7, "custom_text": "  hi   there  "}})
    style = styled["typing_indicator_style"]
    assert style["animation"] == 3 and style["typing_suggestion"] == 7 and style["custom_text"] == "hi there", style
    assert style["emojis"][0] == {"custom_emoji_id": str(emoji_id), "animated": True}, style
    assert style["emojis"][1]["unicode_emoji"] == "😀", style
    # The request schema enforces the upstream maximums before the handler's clamp can run.
    over = call("PATCH", "/users/@me", token, {"typing_indicator_style": {"animation": 9, "typing_suggestion": 9}}, expected=400)
    assert any(k.endswith("animation") for k in over["errors"]) and any(k.endswith("typing_suggestion") for k in over["errors"]), over
    long_text = call("PATCH", "/users/@me", token, {"typing_indicator_style": {"custom_text": "y" * 40}})
    assert long_text["typing_indicator_style"]["custom_text"] == "y" * 32
    empty_style = call("PATCH", "/users/@me", token, {"typing_indicator_style": {"emojis": [], "animation": 0, "typing_suggestion": 0, "custom_text": "   "}})
    assert empty_style["typing_indicator_style"] is None
    missing_emoji = call("PATCH", "/users/@me", token, {"typing_indicator_style": {"emojis": [{"custom_emoji_id": "999999999999"}]}}, expected=400)
    assert missing_emoji["message"] == "That custom emoji doesn't exist", missing_emoji
    call("PATCH", "/users/@me", token, {"typing_indicator_style": {"emojis": [{}]}}, expected=400)

    # nameplate / profile collectibles resolved from store rows this test creates.
    pack, nameplate, effect, frame = 941000000000000001, 941000000000000002, 941000000000000003, 941000000000000004
    sql(datasource, f"""
        INSERT dbo.store_packs (id, name) VALUES ({pack}, N'Contract pack');
        INSERT dbo.store_items (id, pack_id, type, name, label, data) VALUES
          ({nameplate}, {pack}, 2, N'Gold', N'Gold label', N'{{"palette":"#abcdef"}}'),
          ({effect}, {pack}, 1, N'Glow', N'Glow label', N'{{"palette":"#123456"}}'),
          ({frame}, {pack}, 3, N'Frame', N'Frame label', N'{{}}');
        """)
    plate = call("PATCH", "/users/@me", token, {"nameplate_sku_id": str(nameplate)})
    assert plate["collectibles"]["nameplate"] == {"asset": f"nameplates/custom/{nameplate}/", "sku_id": str(nameplate), "label": "Gold label", "palette": "#abcdef", "expires_at": None}, plate["collectibles"]
    assert call("PATCH", "/users/@me", token, {"nameplate_sku_id": None})["collectibles"]["nameplate"] is None
    unknown_plate = call("PATCH", "/users/@me", token, {"nameplate_sku_id": "999999999999999999"}, expected=400)
    assert field_code(unknown_plate, "nameplate_sku_id")["code"] == "50057", unknown_plate
    profile_effect = call("PATCH", "/users/@me/profile", token, {"collectibles_sku_ids": [str(effect)]})
    assert any(x["sku_id"] == str(effect) and x["type"] == 1 for x in profile_effect["collectibles"]), profile_effect
    profile_frame = call("PATCH", "/users/@me/profile", token, {"collectibles_sku_ids": [str(frame)]})
    assert any(x["sku_id"] == str(frame) and x["type"] == 3 for x in profile_frame["collectibles"]), profile_frame
    effect_only = call("PATCH", "/users/@me/profile", token, {"profile_effect_id": str(effect)})
    assert any(x["sku_id"] == str(effect) and x["type"] == 1 for x in effect_only["collectibles"]), effect_only
    cleared_effect = call("PATCH", "/users/@me/profile", token, {"profile_effect_id": None})
    assert all(x["type"] != 1 for x in cleared_effect["collectibles"]), cleared_effect
    unknown_effect = call("PATCH", "/users/@me/profile", token, {"profile_effect_id": "999999999999999999"}, expected=400)
    assert field_code(unknown_effect, "profile_effect_id")["code"] == "50057", unknown_effect

    # The fixture shop catalogue (AvatarDecorations.cs) is a shop-only list behind the native
    # purchase route; GET /collectibles-shop itself is the upstream catalog projection now. Profile
    # SKU resolution reads dbo.store_items (upstream Collectibles.item), so a fixture SKU is
    # purchasable but never accepted as a nameplate.
    fixture_sku = "nameplate_gold"
    assert call("POST", "/collectibles-shop/purchase", token, {"sku_id": fixture_sku})["success"] is True
    assert any(row["sku_id"] == fixture_sku for row in call("GET", "/users/@me/collectibles", token)["collectibles"])
    fixture_rejected = call("PATCH", "/users/@me", token, {"nameplate_sku_id": fixture_sku}, expected=400)
    assert field_code(fixture_rejected, "nameplate_sku_id")["code"] == "50057", fixture_rejected
    assert call("PATCH", "/users/@me", token, {"nameplate_sku_id": str(nameplate)})["collectibles"]["nameplate"]["sku_id"] == str(nameplate)

    # @me/index.ts accepts the legacy avatar_decoration_id as the same SKU field; the
    # avatar_decoration_sku_id wins when both are present.
    decoration = 941000000000000009
    sql(datasource, f"INSERT dbo.avatar_decorations (id,asset,approved,uploader_id,allowed_user_ids,allowed_guild_ids,allowed_role_ids) "
                    f"VALUES ({decoration}, N'decorations/alias.png', 1, {user_id}, N'[]', N'[]', N'[]');")
    by_alias = call("PATCH", "/users/@me", token, {"avatar_decoration_id": str(decoration)})
    assert by_alias["avatar_decoration_data"]["sku_id"] == str(decoration), by_alias
    both = call("PATCH", "/users/@me", token, {"avatar_decoration_id": None, "avatar_decoration_sku_id": str(decoration)})
    assert both["avatar_decoration_data"]["sku_id"] == str(decoration), both
    assert call("PATCH", "/users/@me", token, {"avatar_decoration_sku_id": None})["avatar_decoration_data"] is None

    # UserModifySchema fields @me/index.ts never reads are accepted and discarded, not 400s.
    ignored = call("PATCH", "/users/@me", token, {"legacy_username": "old", "date_of_birth": "1990-01-01",
                                                  "push_provider": "apns", "push_token": "tok", "code": "123456"})
    assert not {"legacy_username", "date_of_birth", "push_provider", "push_token", "code"} & set(ignored), ignored
    # A 200 is the assertion: profileMetadata always carries popout_animation_particle_type.
    skipped_profile = call("PATCH", "/users/@me/profile", token, {"emoji_id": None, "popout_animation_particle_type": None})
    assert "emoji_id" not in skipped_profile, skipped_profile

    # Public user projection carries the system flag (PublicUserProjection), and a bot
    # profile carries its application summary (#user_id/profile.ts profileApplication).
    assert call("GET", f"/users/{user_id}", token)["system"] is False
    sql(datasource, f"UPDATE dbo.users SET [system]=1 WHERE id={user_id};")
    try:
        assert call("GET", f"/users/{user_id}", token)["system"] is True
        assert call("GET", "/users/@me", token)["system"] is True
    finally:
        sql(datasource, f"UPDATE dbo.users SET [system]=0 WHERE id={user_id};")

    bot_app = 943000000000000010
    sql(datasource, f"""
        UPDATE dbo.users SET bot=1 WHERE id={user_id};
        INSERT dbo.applications (id,name,hook,bot_public,bot_require_code_grant,verify_key,flags,owner_id,bot_user_id,install_params,custom_install_url)
        VALUES ({bot_app},N'Contract Bot',0,1,0,N'contract-key',64,{user_id},{user_id},N'{{"scopes":["bot"],"permissions":"0"}}',N'https://example.test/install');
        """)
    try:
        bot_profile = call("GET", f"/users/{user_id}/profile", token)
        application = bot_profile["application"]
        assert application["id"] == str(bot_app) and application["flags"] == 64 and application["verified"] is False, application
        assert application["popular_application_command_ids"] == [] and application["storefront_available"] is False, application
        assert application["custom_install_url"] == "https://example.test/install", application
        assert application["install_params"] == {"scopes": ["bot"], "permissions": "0"}, application
        assert application["integration_types_config"]["0"]["oauth2_install_params"] == {"scopes": ["bot"], "permissions": "0"}, application
        assert application["integration_types_config"]["1"]["oauth2_install_params"] == {"scopes": ["applications.commands"], "permissions": "0"}, application
    finally:
        sql(datasource, f"UPDATE dbo.users SET bot=0 WHERE id={user_id};")
        sql(datasource, f"DELETE dbo.applications WHERE id={bot_app};")

    # Legacy settings GET overlays the proto document.
    call("PATCH", "/users/@me/settings", token, {"afk_timeout": 120})
    assert call("GET", "/users/@me/settings", token)["afk_timeout"] == 120
    sql(datasource, f"UPDATE dbo.user_settings_protos SET user_settings=JSON_MODIFY(user_settings,'$.voiceAndVideo.afkTimeout',77) WHERE user_id={user_id};")
    assert call("GET", "/users/@me/settings", token)["afk_timeout"] == 77

    # Profile privacy: FRIENDS_ONLY hides the profile from a stranger, shows it to self and a friend.
    sql(datasource, f"UPDATE dbo.users SET bio=N'secret bio' WHERE id={user_id};")
    sql(datasource, f"UPDATE dbo.user_settings_protos SET user_settings=N'{{\"versions\":{{\"clientVersion\":0,\"serverVersion\":0,\"dataVersion\":1}},\"privacy\":{{\"profileVisibility\":1}}}}' WHERE user_id={user_id};")
    limited = call("GET", f"/users/{user_id}/profile", other_token)
    assert limited.get("private") is True, limited
    assert limited["connected_accounts"] == [] and limited["badges"] == [] and limited["widgets"] == [], limited
    assert limited["user_profile"]["bio"] == "" and limited["user_profile"]["pronouns"] == "", limited["user_profile"]
    own = call("GET", f"/users/{user_id}/profile", token)
    assert not own.get("private") and own["user_profile"]["bio"] == "secret bio", own["user_profile"]
    sql(datasource, f"INSERT dbo.relationships (id, from_id, to_id, type) VALUES (942000000000000001, {user_id}, {other_id}, 1);")
    friend_view = call("GET", f"/users/{user_id}/profile", other_token)
    assert not friend_view.get("private") and friend_view["user_profile"]["bio"] == "secret bio", friend_view["user_profile"]

    # PATCH /users/@me with a new password returns the key the upstream handler sends.
    pw_token, _, _, pw = register("Password")
    rotated = call("PATCH", "/users/@me", pw_token, {"password": pw, "new_password": "Test!9" + uuid4().hex})
    assert "token" in rotated and "newToken" not in rotated, rotated.keys()
    assert call("GET", "/auth/whoami", rotated["token"])["id"]

    # IdentityModeration.ts assertIdentityNameAllowed on PATCH /users/@me: the default blocked
    # term list and the upstream NAME_NOT_ALLOWED field shape, for username and global_name.
    before_name = call("GET", "/users/@me", token)["username"]
    blocked_username = call("PATCH", "/users/@me", token, {"username": "nigger1", "password": password}, expected=400)
    assert field_code(blocked_username, "username") == {
        "code": "NAME_NOT_ALLOWED",
        "message": "Choose a different name. This name is not allowed on this instance."}, blocked_username
    assert call("GET", "/users/@me", token)["username"] == before_name
    blocked_global = call("PATCH", "/users/@me", token, {"global_name": "faggot"}, expected=400)
    assert field_code(blocked_global, "global_name")["code"] == "NAME_NOT_ALLOWED", blocked_global
    # Leetspeak and separators are folded the same way upstream normalizeIdentityName does.
    assert field_code(call("PATCH", "/users/@me", token, {"username": "n1gg3r", "password": password}, expected=400), "username")["code"] == "NAME_NOT_ALLOWED"

    # users/@me/index.ts discriminator rules: a pomelo collision is a username error, a malformed
    # or taken explicit tag is INVALID_DISCRIMINATOR, and a legacy username collision allocates one.
    other_username = sql(datasource, f"SELECT LOWER(username) FROM dbo.users WHERE id={other_id};")
    pomelo_collision = call("PATCH", "/users/@me", token, {"username": other_username, "password": password}, expected=400)
    assert field_code(pomelo_collision, "username")["code"] == "USERNAME_ALREADY_TAKEN", pomelo_collision
    sql(datasource, f"UPDATE dbo.users SET discriminator=N'1111' WHERE id={user_id};")
    malformed = call("PATCH", "/users/@me", token, {"discriminator": "abcd", "password": password}, expected=400)
    assert field_code(malformed, "discriminator") == {"code": "INVALID_DISCRIMINATOR", "message": "Discriminator must be 4 digits."}, malformed
    legacy_name = call("GET", "/users/@me", token)["username"]
    sql(datasource, f"UPDATE dbo.users SET username=N'{legacy_name}', discriminator=N'2222' WHERE id={other_id};")
    taken_tag = call("PATCH", "/users/@me", token, {"discriminator": "2222", "password": password}, expected=400)
    assert field_code(taken_tag, "discriminator") == {"code": "INVALID_DISCRIMINATOR", "message": "This discriminator is already in use."}, taken_tag
    sql(datasource, f"UPDATE dbo.users SET username=N'Collide{uuid4().hex[:6].upper()}', discriminator=N'1111' WHERE id={other_id};")
    collision_name = sql(datasource, f"SELECT username FROM dbo.users WHERE id={other_id};")
    allocated = call("PATCH", "/users/@me", token, {"username": collision_name, "password": password})
    assert allocated["username"] == collision_name and allocated["discriminator"] != "1111", allocated
    assert sql(datasource, f"SELECT discriminator FROM dbo.users WHERE id={user_id};") == allocated["discriminator"]

    # Registration screening is skipped while externalRequests.thirdParty is off (the host
    # below never enables it), even with the provider flags and keys configured.
    sql(datasource, """
        MERGE dbo.config AS t USING (SELECT N'register_enableAbuseIpDb' AS [key]) AS s ON t.[key]=s.[key]
          WHEN MATCHED THEN UPDATE SET [value]=N'true' WHEN NOT MATCHED THEN INSERT([key],[value]) VALUES(N'register_enableAbuseIpDb',N'true');
        MERGE dbo.config AS t USING (SELECT N'security_abuseIpDbApiKey' AS [key]) AS s ON t.[key]=s.[key]
          WHEN MATCHED THEN UPDATE SET [value]=N'\"abuse-key\"' WHEN NOT MATCHED THEN INSERT([key],[value]) VALUES(N'security_abuseIpDbApiKey',N'\"abuse-key\"');
        """)
    with screen_lock:
        before = len(screen_received)
    register("ScreenOff")
    with screen_lock:
        assert len(screen_received) == before, screen_received
    checks += 1

    # ACC-S05: upstream CountryLookup answers 200 {} when the ipdata provider fails
    # (non-2xx or malformed payload); a working provider still returns its country_code.
    # Failures are not cached, so each phase reaches the stub.
    ipdata_state["status"], ipdata_state["body"] = 500, b'{"error":"boom"}'
    assert call("GET", "/users/@me/billing/country-code", token) == {}
    assert call("GET", "/users/@me/billing/location-info", token) == {}
    checks += 2
    ipdata_state["status"], ipdata_state["body"] = 200, b"not-json"
    assert call("GET", "/users/@me/billing/country-code", token) == {}
    checks += 1
    ipdata_state["body"] = json.dumps({"country_code": "DE"}).encode()
    assert call("GET", "/users/@me/billing/country-code", token) == {"country_code": "DE"}
    checks += 1
    ipdata_state["status"], ipdata_state["body"] = 200, b"{}"

    print(f"PASS: {checks} ip-identity and profile-widget checks")


def main(dll):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    secret = secrets.token_urlsafe(32)
    screen_port, screen_received, screen_lock, screen_stop, _screen_state = make_stub()
    ipdata_port, _ipdata_received, _ipdata_lock, ipdata_stop, ipdata_state = make_stub()
    with tempfile.TemporaryDirectory(prefix="spacebar-ip-") as directory:
        # The SQL Server service account needs write access to the data/log files.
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
            env.update({
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true",
                "Spacebar__guild__autoJoin__enabled": "false",
                "Spacebar__Security__IpHashSecret": secret,
                "Spacebar__Security__AbuseIpDbBaseUrl": "http://127.0.0.1:" + str(screen_port),
                "Spacebar__Security__IpDataBaseUrl": "http://127.0.0.1:" + str(ipdata_port) + "/",
                "Spacebar__Security__IpDataApiKey": "country-test-key",
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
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
                    run_contract(origin, datasource, secret, screen_received, screen_lock, ipdata_state)
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try:
                            process.wait(timeout=8)
                        except subprocess.TimeoutExpired:
                            process.kill()
                            process.wait()
        finally:
            ipdata_stop()
            screen_stop()
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    main(args.dll.resolve(strict=True))
