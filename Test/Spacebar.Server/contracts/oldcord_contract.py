"""Oldcord (2015-2018) route compatibility contract.

Boots a disposable SpacebarCheck<random> LocalDB host (see disposable_host.py),
seeds one operator account in SQL, and walks every route implemented by
Controllers/API/Missing/OldcordCompat.cs at the pinned oldcord revision
bc70d77a1453e003966d9fae0c19c239c40473fa: status code, response shape and the
session/admin gates. Provider-backed behaviour (Tenor search with no provider
configured, the Twitch connections exchange) is asserted only at its local
fallback shape and marked unverified in docs/parity/oldcord-routes.md.

    python Test/Spacebar.Server/contracts/oldcord_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
import json
import subprocess
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from disposable_host import PROJECT, disposable_host, sql

CHECKS = 0


def http(origin, method, path, token=None, body=None, headers=None):
    data = None if body is None else json.dumps(body).encode()
    merged = {"Content-Type": "application/json", **(headers or {})}
    if token:
        merged["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=merged)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        kind = response.headers.get("Content-Type", "")
        parsed = json.loads(raw) if raw and "application/json" in kind else None
        return response.status, parsed


def call(origin, method, path, token=None, body=None, expected=200, headers=None):
    global CHECKS
    status, result = http(origin, method, path, token, body, headers)
    assert status == expected, (method, path, status, result)
    CHECKS += 1
    return result


def sql_scalar(datasource, query):
    """Run a batch and return its trimmed stdout (one scalar value per query here)."""
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W"],
        input="SET NOCOUNT ON;\n" + query + "\nGO\n", capture_output=True, text=True)
    assert result.returncode == 0, (result.stdout, result.stderr, query)
    return result.stdout.strip()


def register(origin, label):
    name = "Oldc" + label + uuid4().hex[:8]
    result = call(origin, "POST", "/auth/register", body={
        "username": name, "email": name.lower() + "@example.org",
        "password": "Check!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True,
    })
    token = result["token"]
    return token, str(call(origin, "GET", "/auth/whoami", token)["id"])


def run_contract(origin, datasource):
    global CHECKS
    owner, owner_id = register(origin, "Owner")
    member, member_id, = register(origin, "Member")
    outsider, outsider_id = register(origin, "Outsider")
    victim, victim_id = register(origin, "Victim")
    victim2, victim2_id = register(origin, "Victim2")
    staff_target, staff_target_id = register(origin, "Staff")
    # The operator bit (AdminAccess.Operator) opens every legacy admin gate.
    sql(datasource, f"UPDATE dbo.users SET rights = rights | 1 WHERE id = {owner_id};")

    guild = call(origin, "POST", "/guilds", owner, {"name": "OldcordGuild-" + uuid4().hex[:6]}, expected=201)
    gid = str(guild["id"])
    channel = call(origin, "POST", f"/guilds/{gid}/channels", owner, {"name": "general", "type": 0}, expected=201)
    cid = str(channel["id"])
    invite = call(origin, "POST", f"/channels/{cid}/invites", owner, {"max_age": 0, "max_uses": 0}, expected=201)
    call(origin, "POST", "/invites/" + invite["code"], member)
    message = call(origin, "POST", f"/channels/{cid}/messages", owner, {"content": "oldcord hello"})
    mid = str(message["id"])

    # ---- unauthenticated gates (session routes answer 40001/400) -------------------------------
    for method, path, body in (
        ("GET", f"/guilds/{gid}/embed", None),
        ("GET", "/users/@me/feed", None),
        ("POST", "/hypesquad/online", {"house_id": 1}),
        ("GET", "/admin/@me", None),
        ("GET", "/oauth2/applications", None),
        ("GET", "/instance_invites", None),
    ):
        status, _ = http(origin, method, path, None, body)
        assert status in (400, 401), (method, path, status)
    CHECKS += 6

    # ---- guild embed/widget ----------------------------------------------------------------------
    unknown = call(origin, "GET", "/guilds/999999999999999999/embed", owner, expected=404)
    assert unknown["code"] == 10004, unknown
    embed = call(origin, "GET", f"/guilds/{gid}/embed", owner)
    assert embed["enabled"] is False and embed["channel_id"] is None and isinstance(embed["member_count"], int), embed
    patch = call(origin, "PATCH", f"/guilds/{gid}/embed", owner, {"enabled": True, "channel_id": cid})
    assert patch["enabled"] is True and patch["channel_id"] == cid and "member_count" in patch, patch
    assert call(origin, "GET", f"/guilds/{gid}/embed", member)["enabled"] is True
    denied = call(origin, "PATCH", f"/guilds/{gid}/embed", member, {"enabled": False}, expected=403)
    assert denied["code"] == 50013, denied
    badchan = call(origin, "PATCH", f"/guilds/{gid}/embed", owner, {"channel_id": "999999999999999999"}, expected=404)
    assert badchan["code"] == 10003, badchan
    CHECKS += 5

    # ---- legacy nick alias -------------------------------------------------------------------------
    nicked = call(origin, "PATCH", f"/guilds/{gid}/members/@me/nick", member, {"nick": "LegacyNick"})
    assert nicked == {"nick": "LegacyNick"}, nicked
    member_row = call(origin, "GET", f"/guilds/{gid}/members/{member_id}", owner)
    assert member_row["nick"] == "LegacyNick", member_row
    cleared = call(origin, "PATCH", f"/guilds/{gid}/members/@me/nick", member, {"nick": None})
    assert cleared == {"nick": None}, cleared
    CHECKS += 3

    # ---- guild ack + boost -------------------------------------------------------------------------
    call(origin, "POST", f"/guilds/{gid}/ack", owner, {}, expected=204)
    call(origin, "POST", f"/guilds/{gid}/ack", outsider, {}, expected=404)
    before = call(origin, "GET", f"/guilds/{gid}", owner)["premium_subscription_count"]
    boost = call(origin, "PUT", f"/guilds/{gid}/premium/subscriptions", owner, {})
    assert boost["guild_id"] == gid and boost["user_id"] == owner_id and boost["ended"] is False and boost["id"], boost
    after = call(origin, "GET", f"/guilds/{gid}", owner)["premium_subscription_count"]
    assert after == before + 1, (before, after)
    call(origin, "PUT", "/guilds/999999999999999999/premium/subscriptions", owner, {}, expected=404)
    CHECKS += 5

    # ---- hypesquad -----------------------------------------------------------------------------------
    def flags_of(user_id):
        return int(sql_scalar(datasource, f"SELECT flags FROM dbo.users WHERE id={user_id};"))

    call(origin, "POST", "/hypesquad/online", owner, {"house_id": 2}, expected=204)
    flags = flags_of(owner_id)
    assert flags & 128 and not flags & 64 and not flags & 256, flags
    bad_house = call(origin, "POST", "/hypesquad/online", owner, {"house_id": 99}, expected=400)
    assert bad_house == {"code": 400, "message": "Invalid house ID (Expected: 1, 2, 3)"}, bad_house
    call(origin, "POST", "/hypesquad/online", owner, {}, expected=400)
    call(origin, "DELETE", "/hypesquad/online", owner, expected=204)
    assert flags_of(owner_id) & (64 | 128 | 256) == 0
    call(origin, "POST", "/hypesquad/the-true-one", owner, {}, expected=204)
    house_blob = sql_scalar(datasource, f"SELECT data FROM dbo.users WHERE id={owner_id};")
    assert "the-true-one" in house_blob, house_blob
    call(origin, "DELETE", "/hypesquad/the-true-one", owner, expected=204)
    CHECKS += 8

    # ---- tutorial / feed / activities (fixed fixtures, exact oldcord shapes) --------------------------
    tutorial = call(origin, "GET", "/tutorial/", owner)
    assert tutorial["indicators_suppressed"] is True and "direct-messages" in tutorial["indicators_confirmed"], tutorial
    assert call(origin, "GET", "/users/@me/feed", owner) == []
    assert call(origin, "GET", "/users/@me/feed/settings", owner) == []
    assert call(origin, "GET", "/users/@me/activities", owner) == []
    CHECKS += 4

    # ---- redeem-code via the entitlement grant path -----------------------------------------------------
    sql(datasource, "INSERT dbo.store_skus (id,application_id,type,product_line,name,slug,premium,exclusive,flags,access_type) "
                    "VALUES (N'gift-card:OLDCORD-TEST-1',0,0,7,N'Oldcord Test Gift',N'oldcord-test-gift',0,0,4,1);")
    redeemed = call(origin, "POST", "/users/@me/entitlements/redeem-code", owner, {"code": "OLDCORD-TEST-1"})
    assert isinstance(redeemed, list) and len(redeemed) == 1, redeemed
    assert redeemed[0]["gift_code"] == "OLDCORD-TEST-1" and redeemed[0]["sku_id"] == "gift-card:OLDCORD-TEST-1", redeemed
    assert redeemed[0]["user_id"] == owner_id, redeemed
    mine = call(origin, "GET", "/users/@me/entitlements", owner)
    assert any(e["id"] == redeemed[0]["id"] for e in mine), mine
    unknown_code = call(origin, "POST", "/users/@me/entitlements/redeem-code", owner, {"code": "NOPE-123"}, expected=404)
    assert unknown_code["code"] == 10038, unknown_code
    call(origin, "POST", "/users/@me/entitlements/redeem-code", owner, {"code": "bad code!"}, expected=400)
    CHECKS += 5

    # ---- DM open alias -------------------------------------------------------------------------------------
    dm = call(origin, "POST", f"/users/{member_id}/channels", owner, {})
    assert dm["type"] == 1 and any(r["id"] == member_id for r in dm["recipients"]), dm
    again = call(origin, "POST", f"/users/{member_id}/channels", owner, {"recipients": [member_id]})
    assert again["id"] == dm["id"], (dm, again)
    call(origin, "POST", f"/users/{member_id}/channels", None, {}, expected=400)
    CHECKS += 3

    # ---- instance_invites (old panel shape over dbo.instance_invites) ---------------------------------------
    empty_listing = call(origin, "GET", "/instance_invites", member)
    assert empty_listing["invites"] == [] and isinstance(empty_listing["max_invites"], int), empty_listing
    sql(datasource, f"INSERT dbo.instance_invites (code,creator_id,staff,note,max_uses,uses,created_at,expires_at) "
                    f"VALUES (N'OLDCORD1',{owner_id},0,NULL,1,0,SYSUTCDATETIME(),NULL);")
    listing = call(origin, "GET", "/instance_invites", owner)
    seeded = [i for i in listing["invites"] if i["code"] == "OLDCORD1"]
    assert seeded and seeded[0]["used"] is False and seeded[0]["index"] >= 1 and seeded[0]["timestamp"] and seeded[0]["date"], listing
    CHECKS += 3

    # ---- tenor search alias (unverified: no GIF provider key is configured) -----------------------------------
    assert call(origin, "GET", "/integrations/tenor/search?q=cat", owner) == []
    assert call(origin, "GET", "/integrations/tenor/search", owner) == []
    CHECKS += 2

    # ---- voice ice + game news (public in oldcord) --------------------------------------------------------------
    ice = call(origin, "GET", "/voice/ice")
    assert ice["servers"] and all(s["url"].startswith("stun:") for s in ice["servers"]), ice
    news = call(origin, "GET", "/game-news")
    assert isinstance(news, list) and news and all("title" in n and "type" in n for n in news), news
    CHECKS += 2

    # ---- oauth2 applications ---------------------------------------------------------------------------------------
    app = call(origin, "POST", "/oauth2/applications", owner, {"name": "Legacy App"})
    app_id = str(app["id"])
    assert app["name"] == "Legacy App" and app["owner"]["id"] == owner_id, app
    listed = call(origin, "GET", "/oauth2/applications", owner)
    assert any(a["id"] == app_id for a in listed), listed
    assert not any(a["id"] == app_id for a in call(origin, "GET", "/oauth2/applications", member))
    assert call(origin, "GET", f"/oauth2/applications/{app_id}", owner)["name"] == "Legacy App"
    hidden = call(origin, "GET", f"/oauth2/applications/{app_id}", member, expected=404)
    assert hidden["code"] == 10002, hidden
    patched_app = call(origin, "PATCH", f"/oauth2/applications/{app_id}", owner,
                       {"description": "oldcord app", "bot_public": False})
    assert patched_app["description"] == "oldcord app" and patched_app["bot_public"] is False, patched_app
    call(origin, "PATCH", f"/oauth2/applications/{app_id}", owner, {"name": "x"}, expected=400)
    bot = call(origin, "POST", f"/oauth2/applications/{app_id}/bot", owner, {})
    assert bot["token"], bot
    bot_again = call(origin, "POST", f"/oauth2/applications/{app_id}/bot", owner, {}, expected=400)
    assert bot_again["code"] == 400, bot_again
    assert call(origin, "GET", f"/oauth2/applications/{app_id}", owner)["bot"] is not None
    CHECKS += 10

    app2 = call(origin, "POST", "/oauth2/applications", owner, {"name": "Delete Me"})
    call(origin, "POST", f"/oauth2/applications/{app2['id']}/delete", owner, {}, expected=204)
    call(origin, "GET", f"/oauth2/applications/{app2['id']}", owner, expected=404)
    app3 = call(origin, "POST", "/oauth2/applications", owner, {"name": "Delete Two"})
    call(origin, "DELETE", f"/oauth2/applications/{app3['id']}", owner, expected=204)
    call(origin, "GET", f"/oauth2/applications/{app3['id']}", owner, expected=404)
    CHECKS += 5

    # ---- single-click auth --------------------------------------------------------------------------------------------
    single = call(origin, "POST", "/auth/register/single-click", body={})
    assert single["token"] and len(single["login"]) == 50, single
    who1 = call(origin, "GET", "/auth/whoami", single["token"])
    logged = call(origin, "POST", "/auth/login/single-click", body={"login": single["login"]})
    assert logged["token"], logged
    who2 = call(origin, "GET", "/auth/whoami", logged["token"])
    assert str(who1["id"]) == str(who2["id"]), (who1, who2)
    bad_login = call(origin, "POST", "/auth/login/single-click", body={"login": "not-a-real-login"}, expected=400)
    assert bad_login["code"] == 400 and "login" in bad_login, bad_login
    call(origin, "POST", "/auth/login/single-click", body={}, expected=400)
    CHECKS += 5

    # ---- connections callback (unverified: no Twitch exchange configured) ----------------------------------------------
    unauth_cb = call(origin, "GET", "/connections/twitch/callback?code=abc", expected=401)
    assert unauth_cb["code"] == 40001, unauth_cb
    twitch_cb = call(origin, "GET", "/connections/twitch/callback?code=abc", owner, expected=400)
    assert "connecting your account" in twitch_cb["message"], twitch_cb
    steam_cb = call(origin, "GET", "/connections/steam/callback?code=abc", owner, expected=400)
    assert steam_cb["message"] == "Unsupported platform", steam_cb
    CHECKS += 3

    # ---- gitea webhook ------------------------------------------------------------------------------------------------------
    hook = call(origin, "POST", f"/channels/{cid}/webhooks", owner, {"name": "Gitea Hook"})
    hook_id, hook_token = str(hook["id"]), hook["token"]
    gitea_body = {"content": "gitea hello", "embeds": [{"title": "Build", "color": 123}]}
    call(origin, "POST", f"/webhooks/{hook_id}/{hook_token}/gitea", None, gitea_body, expected=204)
    call(origin, "POST", f"/webhooks/{hook_id}/{hook_token}/gitea", None, gitea_body, expected=204,
         headers={"X-Gitea-Event": "push"})
    messages = call(origin, "GET", f"/channels/{cid}/messages?limit=10", owner)
    assert any(m.get("content") == "gitea hello" for m in messages), messages
    call(origin, "POST", f"/webhooks/{hook_id}/wrong-token/gitea", None, gitea_body, expected=401,
         headers={"X-Gitea-Event": "push"})
    call(origin, "POST", "/webhooks/999999999999999999/nope/gitea", None, gitea_body, expected=404,
         headers={"X-Gitea-Event": "push"})
    CHECKS += 5

    # ---- legacy admin ----------------------------------------------------------------------------------------------------------------
    plain_denied = call(origin, "GET", "/admin/@me", member, expected=403)
    assert plain_denied["code"] == 50013, plain_denied
    me_admin = call(origin, "GET", "/admin/@me", owner)
    assert me_admin["id"] == owner_id and me_admin["username"] and me_admin["staff_details"]["privilege"] == 4, me_admin
    assert me_admin["needs_mfa"] is False, me_admin

    bot_lookup = call(origin, "GET", f"/admin/bots/{app_id}", owner)
    assert bot_lookup["id"] == app_id and isinstance(bot_lookup["guilds"], list), bot_lookup
    call(origin, "GET", "/admin/bots/999999999999999999", owner, expected=404)
    call(origin, "GET", f"/admin/bots/{app_id}", member, expected=403)

    missing_params = call(origin, "GET", "/admin/messages", owner, expected=400)
    assert missing_params["code"] == 9000004, missing_params
    context = call(origin, "GET", f"/admin/messages?channelId={cid}", owner)
    assert any(str(m["id"]) == mid for m in context), context
    by_id = call(origin, "GET", f"/admin/messages?messageId={mid}", owner)
    assert any(str(m["id"]) == mid for m in by_id), by_id
    doomed = call(origin, "POST", f"/channels/{cid}/messages", owner, {"content": "delete me"})
    call(origin, "DELETE", f"/admin/messages/{doomed['id']}", owner, expected=204)
    call(origin, "GET", f"/admin/messages?messageId={doomed['id']}", owner, expected=404)
    CHECKS += 10

    staff_list = call(origin, "GET", "/admin/staff", owner)
    assert any(s["id"] == owner_id for s in staff_list), staff_list
    promoted = call(origin, "POST", "/admin/staff", owner, {"user_id": staff_target_id, "privilege": 2})
    assert promoted["id"] == staff_target_id and promoted["staff_details"]["privilege"] == 2, promoted
    already = call(origin, "POST", "/admin/staff", owner, {"user_id": staff_target_id, "privilege": 2}, expected=400)
    assert already["code"] == 400, already
    bad_priv = call(origin, "POST", "/admin/staff", owner, {"user_id": member_id, "privilege": 9}, expected=400)
    assert bad_priv["code"] == 9000003, bad_priv
    call(origin, "POST", "/admin/staff", owner, {"user_id": "999999999999999999", "privilege": 1}, expected=404)
    updated = call(origin, "POST", f"/admin/staff/{staff_target_id}", owner, {"privilege": 3})
    assert updated["staff_details"]["privilege"] == 3, updated
    call(origin, "DELETE", f"/admin/staff/{staff_target_id}/audit-logs", owner, expected=204)
    call(origin, "DELETE", f"/admin/staff/{staff_target_id}", owner, expected=204)
    assert not any(s["id"] == staff_target_id for s in call(origin, "GET", "/admin/staff", owner))
    call(origin, "POST", "/admin/staff", member, {"user_id": outsider_id, "privilege": 1}, expected=403)
    CHECKS += 12

    # settings POST (nested modern shape, then a flat oldcord key) - restored to permissive values after.
    call(origin, "POST", "/admin/settings", owner, {"register": {"allowMultipleAccounts": True}}, expected=204)
    settings = call(origin, "GET", "/admin/settings", owner)
    assert settings["register"]["allowMultipleAccounts"] is True, settings
    call(origin, "POST", "/admin/settings", owner, {"oldcord_probe": {"enabled": True}}, expected=204)
    probe = sql_scalar(datasource, "SELECT [value] FROM dbo.config WHERE [key]=N'oldcord_probe';")
    assert "enabled" in probe, probe
    call(origin, "POST", "/admin/settings", member, {"register": {"allowMultipleAccounts": True}}, expected=403)
    CHECKS += 6

    # moderate: disable, then delete.
    disabled_entry = call(origin, "POST", f"/admin/users/{victim_id}/moderate/disable", owner,
                          {"disabled_until": "FOREVER", "internal_reason": "contract test"})
    assert disabled_entry["action"] == "disable_user" and disabled_entry["moderated"]["id"] == victim_id, disabled_entry
    assert disabled_entry["moderated"]["until_forever"] is True and disabled_entry["reasoning"] == "contract test", disabled_entry
    call(origin, "POST", f"/admin/users/{victim_id}/moderate/disable", owner,
         {"disabled_until": "FOREVER", "internal_reason": "again"}, expected=403)
    assert sql_scalar(datasource, f"SELECT CAST(disabled AS int) FROM dbo.users WHERE id={victim_id};") == "1"
    missing_reason = call(origin, "POST", f"/admin/users/{member_id}/moderate/disable", owner,
                          {"disabled_until": "FOREVER"}, expected=400)
    assert missing_reason.get("missing_field") == "internal_reason", missing_reason
    audit_logs = call(origin, "GET", "/admin/staff/audit-logs", owner)
    assert any(e["action"] == "disable_user" and e["actioned_by"]["id"] == owner_id for e in audit_logs), audit_logs
    deleted_entry = call(origin, "POST", f"/admin/users/{victim2_id}/moderate/delete", owner,
                         {"internal_reason": "contract test"})
    assert deleted_entry["action"] == "delete_user" and deleted_entry["moderated"]["id"] == victim2_id, deleted_entry
    status, _ = http(origin, "GET", "/auth/whoami", victim2)
    assert status in (400, 401), status
    call(origin, "POST", f"/admin/users/{owner_id}/moderate/delete", owner, {"internal_reason": "self"}, expected=404)
    call(origin, "POST", f"/admin/users/{member_id}/moderate/disable", member,
         {"disabled_until": "FOREVER", "internal_reason": "nope"}, expected=403)
    CHECKS += 11

    print(f"PASS: oldcord contract ({CHECKS} checks, 43 routes)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll")
    args = parser.parse_args()
    with disposable_host(args.dll, prefix="spacebar-oldcord-") as (origin, datasource):
        run_contract(origin, datasource)


if __name__ == "__main__":
    main()