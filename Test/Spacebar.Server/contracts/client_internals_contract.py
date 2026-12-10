"""Client-internal parity: accepted-tester activity grants, widget report snapshots,
alert-action field errors and full MESSAGE_UPDATE, and the widget picker identity source.

Upstream discord-oss e9d908f3:
  src/api/activities/index.ts (testerApplicationIds, canTestApplication, activityShelf)
  src/api/util/utility/reports.ts:283-289 + handlers/ApplicationWidgets.ts:255 snapshotWidget
  src/api/routes/guilds/#guild_id/auto-moderation/alert-action.ts
  src/api/routes/widget-configs/featured.ts (ApplicationIdentity)

    python Test/Spacebar.Server/contracts/client_internals_contract.py --dll <Spacebar.Server.dll>
"""

import argparse
import json
import subprocess
import time
from pathlib import Path
from uuid import uuid4

from accounts_apps_extra_contract import http, register
from disposable_host import disposable_host
from gateway_behavior_contract import Socket


def query(datasource, statement):
    # stdin, not -Q: Windows argv quoting strips the double quotes inside JSON literals.
    result = subprocess.run(
        ["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-l", "60", "-h", "-1", "-y", "8000"],
        input="SET NOCOUNT ON;\n" + statement, capture_output=True, text=True)
    assert result.returncode == 0, (statement, result.stdout, result.stderr)
    # No -W (it conflicts with -y): trim the fixed-width padding sqlcmd adds.
    return "\n".join(line.rstrip() for line in result.stdout.splitlines()).strip()


def literal(value):
    return "'" + value.replace("'", "''") + "'"


def run_contract(origin, datasource):
    checks = 0

    def check(condition, detail):
        nonlocal checks
        assert condition, detail
        checks += 1

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    owner, owner_id, _ = register(origin, "IntOwner")
    tester, tester_id, _ = register(origin, "IntTester")
    outsider, outsider_id, _ = register(origin, "IntOut")

    # ---- accepted-tester activity shelf / launch grant ----------------------------------
    application = call("POST", "/applications", owner, {"name": "InternalsApp-" + uuid4().hex[:8]})
    app_id = application["id"]
    bot_token = call("POST", f"/applications/{app_id}/bot", owner, {})["token"]
    query(datasource, f"UPDATE dbo.applications SET flags = flags | 131072 WHERE id={app_id}; "
                      f"INSERT INTO dbo.embedded_activities(application_id,on_shelf,shelf_rank,config) VALUES({app_id},0,1000,N'{{}}');")

    tester_guild = call("POST", "/guilds", tester, {"name": "TesterGuild-" + uuid4().hex[:8]}, expected=201)["id"]
    tester_voice = call("POST", f"/guilds/{tester_guild}/channels", tester, {"name": "voice", "type": 2}, expected=201)["id"]
    outside_guild = call("POST", "/guilds", outsider, {"name": "OutsideGuild-" + uuid4().hex[:8]}, expected=201)["id"]
    outside_voice = call("POST", f"/guilds/{outside_guild}/channels", outsider, {"name": "voice", "type": 2}, expected=201)["id"]
    for user, guild, channel in ((tester_id, tester_guild, tester_voice), (outsider_id, outside_guild, outside_voice)):
        query(datasource, "INSERT INTO dbo.voice_states(id,guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_video,suppress) "
                          f"VALUES({int(time.time() * 1000000) + int(user) % 1000000},{guild},{channel},{user},N'session-{user}',0,0,0,0,0,0);")

    # Without an accepted tester row the unreleased activity is invisible and unlaunchable.
    shelf = call("GET", "/activities/shelf", tester)
    check(app_id not in {item["id"] for item in shelf["applications"]}, shelf)
    denied = call("POST", f"/activities/{tester_voice}/{app_id}", tester, {}, expected=404)
    check(denied["code"] == 10002, denied)

    query(datasource, f"INSERT INTO dbo.application_testers(application_id,user_id,state) VALUES({app_id},{tester_id},2);")
    shelf = call("GET", "/activities/shelf", tester)
    check(app_id in {item["id"] for item in shelf["applications"]}, shelf)
    launched = call("POST", f"/activities/{tester_voice}/{app_id}", tester, {})
    check(launched["application_id"] == app_id and launched["participants"][0]["user_id"] == str(tester_id), launched)

    # A pending (invited, not accepted) tester is still UNKNOWN_APPLICATION in a fresh channel.
    tester_voice2 = call("POST", f"/guilds/{tester_guild}/channels", tester, {"name": "voice2", "type": 2}, expected=201)["id"]
    query(datasource, "INSERT INTO dbo.voice_states(id,guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_video,suppress) "
                      f"VALUES({int(time.time() * 1000000) + 11},{tester_guild},{tester_voice2},{tester_id},N'session-second',0,0,0,0,0,0);")
    query(datasource, f"UPDATE dbo.application_testers SET state=1 WHERE application_id={app_id} AND user_id={tester_id};")
    invited = call("POST", f"/activities/{tester_voice2}/{app_id}", tester, {}, expected=404)
    check(invited["code"] == 10002, invited)
    query(datasource, f"UPDATE dbo.application_testers SET state=2 WHERE application_id={app_id} AND user_id={tester_id};")

    # ---- widget report: application_id + snapshotWidget merge ---------------------------
    surfaces = {
        "widget_top": {"layout": "widget_top_hero", "components": {"widget_top_hero": {"fields": {
            "title": {"value_type": "custom_string", "value": "Widget title"},
            "hero_image": {"value_type": "application_asset", "value": "hero"}}}}},
        "widget_bottom": {"layout": "widget_bottom_stats", "components": {"widget_bottom_stats": {"fields": {
            "stat_1": {"value_type": "data", "value": "score"},
            "stat_2": {"value_type": "data", "value": "missing", "fallback": {"value_type": "custom_string", "value": "Fallback"}}}}}},
        "add_widget_preview": {"layout": "add_widget_preview_hero", "components": {}},
    }
    assets = [{"key": "hero", "asset_id": "asset123", "width": 32, "height": 32, "is_animated": False}]
    query(datasource, "INSERT INTO dbo.application_widget_configs(application_id,config_id,surfaces,assets,is_public) "
                      f"VALUES({app_id},{app_id},{literal(json.dumps(surfaces))},{literal(json.dumps(assets))},0);")
    query(datasource, "INSERT INTO dbo.application_widget_data(application_id,user_id,username,data) "
                      f"VALUES({app_id},{tester_id},N'tester',N'{{\"score\":\"42\"}}');")
    widget_id = "900000000000000321"
    query(datasource, f"UPDATE dbo.users SET profile_widgets={literal(json.dumps([{'id': widget_id, 'data': {'type': 'application', 'application_id': app_id}}]))} WHERE id={tester_id};")

    menu = call("GET", "/reporting/menu/widget", owner)
    report = call("POST", "/reporting/widget", owner, {
        "name": "widget", "version": menu["version"], "variant": menu["variant"], "language": "en-US",
        "breadcrumbs": [menu["root_node_id"]], "user_id": tester_id, "widget_id": widget_id})
    where = f"FROM dbo.reports WHERE id={report['report_id']}"
    stored_app = query(datasource, f"SELECT application_id {where};")
    snapshot_name = query(datasource, f"SELECT JSON_VALUE(snapshot,'$.name') {where};")
    snapshot_content = query(datasource, f"SELECT JSON_VALUE(snapshot,'$.content') {where};")
    attachment = query(datasource, "SELECT CONCAT(JSON_VALUE(snapshot,'$.attachments[0].filename'),N'|',"
                                   f"JSON_VALUE(snapshot,'$.attachments[0].url'),N'|',JSON_VALUE(snapshot,'$.attachments[0].content_type')) {where};")
    check(stored_app == app_id, stored_app)
    check(snapshot_name == application["name"] and "Widget title" in snapshot_content and "42" in snapshot_content
          and "Fallback" in snapshot_content, (snapshot_name, snapshot_content))
    filename, url, content_type = attachment.split("|")
    check(filename == "hero.png" and url.endswith(f"/app-assets/{app_id}/asset123.png") and content_type == "image/png", attachment)

    # ---- widget picker reads the ApplicationIdentity relation --------------------------
    identities = query(datasource, "SELECT COUNT(*) FROM sys.views WHERE name=N'application_identities';")
    check(identities == "1", identities)
    picker = call("GET", "/widget-configs/featured", tester)
    check(app_id in {item["id"] for item in picker["applications"]} and app_id in picker["configs"], picker)

    # ---- alert action: FieldErrors + full MESSAGE_UPDATE -------------------------------
    guild = call("POST", "/guilds", owner, {"name": "AlertGuild-" + uuid4().hex[:8]}, expected=201)["id"]
    channel = call("POST", f"/guilds/{guild}/channels", owner, {"name": "alerts", "type": 0}, expected=201)["id"]
    message_id = int(time.time() * 1000000) + 7
    embed = [{"type": "auto_moderation_message", "title": "AutoMod Alert",
              "fields": [{"name": "alert_actions_execution", "value": json.dumps({"actions": {}}), "inline": False}]}]
    query(datasource, "INSERT INTO dbo.messages(id,channel_id,guild_id,author_id,type,content,[timestamp],embeds,reactions,mention_everyone,tts) "
                      f"VALUES({message_id},{channel},{guild},{owner_id},24,N'',SYSUTCDATETIME(),{literal(json.dumps(embed))},N'[]',0,0);")

    invalid = call("POST", f"/guilds/{guild}/auto-moderation/alert-action", owner,
                   {"alert_action_type": 9, "channel_id": channel, "message_id": str(message_id)}, expected=400)
    check(invalid["code"] == 50035 and invalid["message"] == "Invalid Form Body"
          and invalid["errors"]["alert_action_type"]["_errors"][0]["code"] == "BASE_TYPE_CHOICES"
          and invalid["request"], invalid)

    socket = Socket(origin, owner)
    try:
        call("POST", f"/guilds/{guild}/auto-moderation/alert-action", owner,
             {"alert_action_type": 1, "channel_id": channel, "message_id": str(message_id)}, expected=204)
        deadline = time.monotonic() + 10
        update = None
        while time.monotonic() < deadline:
            frame = socket.recv(timeout=max(0.5, deadline - time.monotonic()))
            if frame.get("t") == "MESSAGE_UPDATE" and str(frame.get("d", {}).get("id")) == str(message_id):
                update = frame["d"]
                break
        check(update is not None, "no MESSAGE_UPDATE")
        check(update["channel_id"] == str(channel) and update["guild_id"] == str(guild), update)
        check(update["author"]["id"] == str(owner_id) and update["content"] == "" and update["type"] == 24, update)
        check({"id", "timestamp", "edited_timestamp", "mentions", "mention_roles", "attachments", "embeds", "pinned", "tts"} <= set(update), update)
        state = json.loads(update["embeds"][0]["fields"][0]["value"])
        check(state["actions"]["1"]["actor"] == str(owner_id), state)
    finally:
        socket.close()

    print(f"PASS: {checks} client-internal checks (tester shelf/launch, widget report snapshot, identity picker, alert action)")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=Path(__file__).absolute().parents[3] / "Spacebar.API" / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    dll = parser.parse_args().dll.absolute()
    with disposable_host(dll) as host:
        run_contract(*host)
