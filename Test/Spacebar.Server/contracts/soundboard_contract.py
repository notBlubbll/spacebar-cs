"""Soundboard playback behavior contract.

By default this creates a disposable SpacebarCheck<random> LocalDB, migrates it and starts the
already-built server DLL on a free loopback port. Pass --origin and --datasource only to reuse a
loopback host you already started and own.

    python Test/Spacebar.Server/contracts/soundboard_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll

The host must permit registration and guild creation. There is no REST path to join a voice
channel (only the gateway's opcode 4 VOICE_STATE_UPDATE creates a dbo.voice_states row), so this
contract seeds that row directly via sqlcmd against the disposable datasource - the same
technique smoke.py's own authenticated_workflows() already uses for state with no HTTP path
(e.g. mfa_enabled, avatar_decorations). Verifying VOICE_CHANNEL_EFFECT_SEND delivery requires a
real gateway connection (an IDENTIFY is enough to subscribe; no voice opcode needs to be sent by
the observing connection), via the websocket-client package. Rows are unique to this test.
"""

import argparse
import json
import time
from pathlib import Path
from urllib.error import HTTPError
from urllib.parse import urlparse
from urllib.request import Request, urlopen
from uuid import uuid4

import websocket

from disposable_host import PROJECT, disposable_host, sql


def http(origin, method, path, token=None, body=None):
    data = None if body is None else json.dumps(body).encode()
    request = Request(origin + "/api/v9" + path, data=data, method=method,
                      headers={"Content-Type": "application/json", **({"Authorization": token} if token else {})})
    try:
        response = urlopen(request, timeout=20)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        return response.status, json.loads(raw) if raw and "application/json" in response.headers.get("Content-Type", "") else None


def gateway_connect(origin, token):
    url = origin.replace("https://", "wss://", 1).replace("http://", "ws://", 1) + "/gateway"
    ws = websocket.create_connection(url, timeout=40)
    hello = json.loads(ws.recv())
    assert hello.get("op") == 10, hello
    ws.send(json.dumps({"op": 2, "d": {"token": token, "properties": {"os": "test", "browser": "test", "device": "test"}, "capabilities": 0}}))
    while True:
        message = json.loads(ws.recv())
        if message.get("t") == "READY":
            return ws
        assert message.get("op") == 0, message  # anything but a dispatch before READY is a handshake failure


def wait_for_dispatch(ws, event_name, timeout=10):
    ws.settimeout(timeout)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            message = json.loads(ws.recv())
        except websocket.WebSocketTimeoutException:
            break
        if message.get("op") == 0 and message.get("t") == event_name:
            return message["d"]
    raise AssertionError(f"Timed out waiting for gateway dispatch {event_name}")


def run_contract(origin, datasource):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, status, result.get("code") if isinstance(result, dict) else None)
        checks += 1
        return result

    def register(label):
        name = "Sound" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, owner_id = register("Owner")
    member, member_id = register("Member")
    observer, observer_id = register("Observer")
    foreign_owner, _ = register("ForeignOwner")

    guild = call("POST", "/guilds", owner, {"name": "Soundboard-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    foreign = call("POST", "/guilds", foreign_owner, {"name": "SoundboardForeign-" + uuid4().hex[:8]}, expected=201)
    fid = foreign["id"]

    try:
        # /members/@me is a self-join of an already-public/discoverable guild, not a generic add;
        # mark it discoverable up front so member/observer can join (also exercised later, as intended,
        # by endpoint 2's own success case).
        call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
        channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "effects", "type": 2}, expected=201)
        cid = channel["id"]
        call("PUT", f"/guilds/{gid}/members/@me", member)
        call("PUT", f"/guilds/{gid}/members/@me", observer)

        # fb69198a's own default @everyone permission constant (2251804225) predates USE_SOUNDBOARD (bit
        # 42) and USE_EXTERNAL_SOUNDS (bit 45): a freshly created guild's members cannot use the
        # soundboard at all until a role grants those bits, same as upstream.
        base_permissions = 2251804225
        call("PATCH", f"/guilds/{gid}/roles/{gid}", owner,
             {"permissions": str(base_permissions | (1 << 42) | (1 << 45))})

        # Manage bits: CREATE_GUILD_EXPRESSIONS (43) allows without MFA; otherwise
        # MANAGE_EMOJIS_AND_STICKERS (30) is required and goes through hasWithMfa.
        sound_body = {"name": "perm sound", "sound": "data:audio/mpeg;base64,AA=="}
        call("POST", f"/guilds/{gid}/soundboard-sounds", member, sound_body, expected=403)
        call("PATCH", f"/guilds/{gid}/roles/{gid}", owner,
             {"permissions": str(base_permissions | (1 << 42) | (1 << 45) | (1 << 43))})
        expressions_sound = call("POST", f"/guilds/{gid}/soundboard-sounds", member, sound_body, expected=201)
        call("PATCH", f"/guilds/{gid}/roles/{gid}", owner,
             {"permissions": str(base_permissions | (1 << 42) | (1 << 45) | (1 << 30))})
        sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={gid};")
        refused = call("POST", f"/guilds/{gid}/soundboard-sounds", member, sound_body, expected=403)
        assert refused["code"] == 60003, refused
        refused = call("PATCH", f"/guilds/{gid}/soundboard-sounds/{expressions_sound['id']}", member, {"name": "nope"}, expected=403)
        assert refused["code"] == 60003, refused
        sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={member_id};")
        call("POST", f"/guilds/{gid}/soundboard-sounds", member, sound_body, expected=201)
        call("PATCH", f"/guilds/{gid}/soundboard-sounds/{expressions_sound['id']}", member, {"name": "mfa ok"})
        sql(datasource, f"UPDATE dbo.users SET mfa_enabled=0 WHERE id={member_id};")
        sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={gid};")
        call("PATCH", f"/guilds/{gid}/roles/{gid}", owner,
             {"permissions": str(base_permissions | (1 << 42) | (1 << 45))})

        play = f"/channels/{cid}/send-soundboard-sound"

        # Not connected to the voice channel at all: the voice-state check (not a permission check)
        # is what must fail here, so permissions were already granted above.
        error = call("POST", play, member, {"sound_id": "1"}, expected=400)
        assert error["code"] == 0, error

        def seed_voice_state(user_id):
            state_id = uuid4().int % (1 << 61)
            sql(datasource, "SET NOCOUNT ON; DELETE dbo.voice_states WHERE user_id=" + user_id + "; "
                f"INSERT dbo.voice_states (id,guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_video,suppress) "
                f"VALUES ({state_id},{gid},{cid},{user_id},N'contract-session',0,0,0,0,0,0);")

        seed_voice_state(member_id)
        seed_voice_state(observer_id)

        observer_ws = gateway_connect(origin, observer)
        try:
            # Default sound: no source_guild_id key at all (upstream omits the undefined key; it is
            # never serialized as null), a present guild_id (a guild voice channel), and the hardcoded
            # animation_type/animation_id nulls.
            call("POST", play, member, {"sound_id": "1"}, expected=204)
            effect = wait_for_dispatch(observer_ws, "VOICE_CHANNEL_EFFECT_SEND")
            assert effect["channel_id"] == cid and effect["guild_id"] == gid and effect["user_id"] == member_id
            assert effect["sound_id"] == "1" and effect["sound_volume"] == 1
            assert effect["emoji"] == {"id": None, "name": "\U0001F986"}
            assert effect["animation_type"] is None and effect["animation_id"] is None
            assert "source_guild_id" not in effect
            assert set(effect) == {"channel_id", "guild_id", "user_id", "sound_id", "sound_volume", "emoji", "animation_type", "animation_id"}
            checks += 1

            home_sound = call("POST", f"/guilds/{gid}/soundboard-sounds", owner,
                              {"name": "home sound", "sound": "data:audio/mpeg;base64,AA==", "emoji_name": "woof"}, expected=201)
            call("POST", play, member, {"sound_id": home_sound["id"]}, expected=204)
            effect = wait_for_dispatch(observer_ws, "VOICE_CHANNEL_EFFECT_SEND")
            assert effect["sound_id"] == home_sound["id"] and effect["source_guild_id"] == gid
            assert effect["sound_volume"] == 1 and effect["emoji"] == {"id": None, "name": "woof"}
            assert set(effect) == {"channel_id", "guild_id", "user_id", "sound_id", "sound_volume", "source_guild_id", "emoji", "animation_type", "animation_id"}
            checks += 1
        finally:
            observer_ws.close()

        # Exists, belongs to this guild, but available=0: treated the same as unknown (no play path
        # upstream ever flips this column false, but the column exists for exactly this purpose).
        broken_sound = call("POST", f"/guilds/{gid}/soundboard-sounds", owner,
                            {"name": "broken sound", "sound": "data:audio/mpeg;base64,AA=="}, expected=201)
        sql(datasource, f"UPDATE dbo.soundboard_sounds SET available=0 WHERE id={broken_sound['id']}")
        error = call("POST", play, member, {"sound_id": broken_sound["id"]}, expected=404)
        assert error["code"] == 0, error

        # Cross-guild: member has USE_EXTERNAL_SOUNDS on the destination channel (granted above) but
        # never joined the foreign guild that owns this sound -> Missing Access (50001), not Missing
        # Permissions - the two upstream checks are independent and this isolates the membership one.
        foreign_sound = call("POST", f"/guilds/{fid}/soundboard-sounds", foreign_owner,
                             {"name": "foreign sound", "sound": "data:audio/mpeg;base64,AA=="}, expected=201)
        error = call("POST", play, member, {"sound_id": foreign_sound["id"]}, expected=403)
        assert error["code"] == 50001, error

        # GET /soundboard-sounds/{sound_id}/guild/{guild_id}: a discoverable-guild projection, not a
        # sound-metadata lookup. Real sound/real guild but not (yet) discoverable -> 404.
        error = call("GET", f"/soundboard-sounds/{foreign_sound['id']}/guild/{fid}", member, expected=404)
        assert error["code"] == 0 and error["message"] == "Unknown Guild", error

        # Guild A was already marked DISCOVERABLE above (needed for the member/observer self-join).
        projection = call("GET", f"/soundboard-sounds/{home_sound['id']}/guild/{gid}", member)
        assert projection["id"] == gid and "name" in projection and "approximate_member_count" in projection
        assert "sound_id" not in projection and "volume" not in projection  # guild projection, not the sound

        # Sound exists, guild exists and is now discoverable, but they don't reference each other.
        error = call("GET", f"/soundboard-sounds/{home_sound['id']}/guild/{fid}", member, expected=404)
        assert error["code"] == 0, error
    finally:
        call("DELETE", f"/guilds/{gid}", owner, expected=204)
        call("DELETE", f"/guilds/{fid}", foreign_owner, expected=204)
    print(f"PASS: {checks} soundboard playback HTTP checks, plus 2 gateway VOICE_CHANNEL_EFFECT_SEND deliveries")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin/Debug/net11.0/Spacebar.Server.dll",
                        help="Already-built server DLL used when this script starts its own host")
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
