"""Voice-channel effects and guild powerups contract.

Disposable SpacebarCheck<random> LocalDB only. Builds nothing; run after
`dotnet build` of Server/Spacebar.Server. Never touches Spacebar or SpacebarTest
on a shared instance — this script creates and deletes its own LocalDB.

Upstream (discord-oss e9d908f3):
  POST /api/channels/:channel_id/voice-channel-effects
  GET  /api/guilds/:guild_id/powerups
"""

import argparse
import json
import os
import socket as socket_module
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec

try:
    import websocket
except ImportError:  # pragma: no cover - the suite already depends on one of these
    websocket = None

PROJECT = Path(__file__).absolute().parents[3] / "Spacebar.API"

FAKE_PION_IPC = r'''
param([string]$PipeName, [string]$LogPath)
$ErrorActionPreference = 'Stop'
$pipe = [System.IO.Pipes.NamedPipeServerStream]::new($PipeName, [System.IO.Pipes.PipeDirection]::InOut, 1, [System.IO.Pipes.PipeTransmissionMode]::Byte, [System.IO.Pipes.PipeOptions]::Asynchronous)
$log = $null
$log = [System.IO.StreamWriter]::new($LogPath, $true, [System.Text.Encoding]::UTF8)
$log.AutoFlush = $true
$log.WriteLine("fake-ipc: listening on $PipeName")
try {
    $pipe.WaitForConnection()
    $log.WriteLine("fake-ipc: connected")
    while ($true) {
        $header = [byte[]]::new(4)
        $read = 0
        while ($read -lt 4) { $n = $pipe.Read($header, $read, 4 - $read); if ($n -le 0) { throw 'ipc eof' }; $read += $n }
        $length = ([int]$header[0] -shl 24) -bor ([int]$header[1] -shl 16) -bor ([int]$header[2] -shl 8) -bor [int]$header[3]
        $body = [byte[]]::new($length)
        $read = 0
        while ($read -lt $length) { $n = $pipe.Read($body, $read, $length - $read); if ($n -le 0) { throw 'ipc eof' }; $read += $n }
        $text = [System.Text.Encoding]::UTF8.GetString($body)
        $log.WriteLine($text)
        $message = $text | ConvertFrom-Json
        if ($message.type -eq 'request') {
            $clientId = [string]$message.payload.clientId
            $reply = @{ id = $message.id; type = 'response'; payload = @{ type = 'response'; clientId = $clientId }; error = $null } | ConvertTo-Json -Compress -Depth 8
            $out = [System.Text.Encoding]::UTF8.GetBytes($reply)
            $len = $out.Length
            $hdr = [byte[]]@((($len -shr 24) -band 255), (($len -shr 16) -band 255), (($len -shr 8) -band 255), ($len -band 255))
            $pipe.Write($hdr, 0, 4); $pipe.Write($out, 0, $out.Length); $pipe.Flush()
            if ($message.payload.type -eq 'join') {
                $event = @{ id = ''; type = 'event'; payload = @{ type = 'connected'; clientId = $clientId }; error = $null } | ConvertTo-Json -Compress -Depth 8
                $out = [System.Text.Encoding]::UTF8.GetBytes($event)
                $len = $out.Length
                $hdr = [byte[]]@((($len -shr 24) -band 255), (($len -shr 16) -band 255), (($len -shr 8) -band 255), ($len -band 255))
                $pipe.Write($hdr, 0, 4); $pipe.Write($out, 0, $out.Length); $pipe.Flush()
            }
        }
    }
} catch {
    if ($log) { $log.WriteLine("ERROR: $_") }
} finally {
    if ($log) { $log.Dispose() }
    $pipe.Dispose()
}
'''


def start_fake_ipc(directory: Path):
    """A named-pipe stand-in for the Pion Go SFU IPC endpoint (4-byte BE length + JSON envelope).
    It acknowledges requests and logs every frame, so the host's moderate message can be asserted."""
    pipe = "sfu-ipc-" + uuid4().hex[:12]
    log = Path(directory) / "pion-ipc.log"
    script = Path(directory) / "fake-pion-ipc.ps1"
    script.write_text(FAKE_PION_IPC, encoding="utf-8")
    stderr = open(Path(directory) / "fake-pion-ipc.stderr.log", "wb")
    try:
        process = subprocess.Popen(
            ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(script),
             "-PipeName", pipe, "-LogPath", str(log)],
            stdout=subprocess.DEVNULL, stderr=stderr)
    finally:
        stderr.close()
    return process, pipe, log


PERK_APPLICATION = "1340102344645283891"
LEVEL_SKUS = {"1341586379779604621", "1341586379779604622", "1341586379779604623"}
PERKS = [
    ("1493634428604252161", "Server Theme", "server-theme", 3, "GUILD_THEME", "theme"),
    ("1351706802684952639", "Server Tag", "server-tag", 3, "GUILD_TAGS", "tag"),
    ("1395150519886024775", "Pets Badge Pack", "pets-badge-pack", 3, "GUILD_TAGS_BADGE_PACK_PETS", "tag"),
    ("1395150923734581339", "Flex Badge Pack", "flex-badge-pack", 5, "GUILD_TAGS_BADGE_PACK_FLEX", "tag"),
    ("1466209416922667288", "Plant Badge Pack", "plant-badge-pack", 3, "GUILD_TAGS_BADGE_PACK_PLANT", "tag"),
    ("1466209416931055898", "Creepy Crawlies Badge Pack", "creepy-crawlies-badge-pack", 2, "GUILD_TAGS_BADGE_PACK_CREEPY_CRAWLIES", "tag"),
    ("1354906318279807056", "Enhanced Role Styles", "enhanced-role-styles", 3, "ENHANCED_ROLE_COLORS", "roles"),
    ("1387197800336330924", "Custom Invite Link", "custom-invite-link", 5, "VANITY_URL", "invite"),
    ("1479204648718958665", "250MB Uploads", "250mb-uploads", 3, "MAX_FILE_SIZE_250_MB", "uploads"),
]


def perk(guild, user, sku, name, slug, price, feature, image):
    art = f"/assets/powerups/{image}.svg"
    return {
        "id": sku, "sku_id": sku, "application_id": PERK_APPLICATION, "user_id": user, "guild_id": guild,
        "type": 4, "deleted": False, "consumed": False, "starts_at": None, "ends_at": None, "gift_code_flags": 0,
        "sku": {
            "id": sku, "type": 5, "application_id": PERK_APPLICATION, "product_line": 9, "name": name, "slug": slug,
            "flags": 0, "access_type": 1, "features": [], "show_age_gate": False, "premium": False,
            "dependent_sku_id": None, "manifest_labels": None, "release_date": None,
            "powerup_metadata": {
                "boost_price": price,
                "guild_features": {
                    "features": [feature],
                    "additional_emoji_slots": 0,
                    "additional_sticker_slots": 0,
                    "additional_sound_slots": 0,
                },
                "animated_image_url": art,
                "static_image_url": art,
            },
        },
    }


def entitlements(guild, user):
    return [perk(guild, user, *row) for row in PERKS]


def run(*args, **kwargs):
    return subprocess.run(args, check=True, **kwargs)


@contextmanager
def disposable_host(dll, sfu=False):
    instance = "SpacebarCheck" + uuid4().hex[:12]
    datasource = "(localdb)\\" + instance
    # A plain directory: LocalDB's service account cannot open a Python TemporaryDirectory
    # (same note as voice_contract.py), and the named-pipe log lives here too.
    directory = Path(os.environ.get("TEMP", r"D:\Users\Administrator\AppData\Local\Temp")) / "opencode" / ("voice-powerups-" + uuid4().hex[:8])
    directory.mkdir(parents=True, exist_ok=True)
    ipc_process = ipc_log = None
    run("sqllocaldb", "create", instance, "-s")
    try:
        try:
            path = str(Path(directory)).replace("'", "''")
            run("sqlcmd", "-S", datasource, "-E", "-C", "-b", "-Q",
                f"CREATE DATABASE [SpacebarTest] ON (NAME=N'SpacebarTest', FILENAME=N'{path}\\data.mdf') "
                f"LOG ON (NAME=N'SpacebarTest_log', FILENAME=N'{path}\\log.ldf');")
            with socket_module.socket() as sock:
                sock.bind(("127.0.0.1", 0))
                port = sock.getsockname()[1]
            origin = f"http://127.0.0.1:{port}"
            key_path = Path(directory) / "instance.pem"
            key_path.write_bytes(ec.generate_private_key(ec.SECP521R1()).private_bytes(
                serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
            env = {k: v for k, v in os.environ.items() if not k.lower().startswith(("spacebar__", "connectionstrings__", "storage_", "event_transmission"))}
            env.update({
                "ASPNETCORE_URLS": origin,
                "Spacebar__PublicOrigin": origin,
                "Spacebar__General__ServerName": "localhost",
                "ConnectionStrings__Spacebar": f"Server={datasource};Initial Catalog=SpacebarTest;Integrated Security=true;TrustServerCertificate=true;Connect Timeout=120",
                "Spacebar__Auth__PrivateKeyPath": str(key_path),
                "Spacebar__register__defaultRights": "875069521787905",
                "Spacebar__Voice__Enabled": "true",
                # Shorten the stream-time sampler so the contract sees a tick promptly.
                "Spacebar__Voice__StreamSampleIntervalSeconds": "2",
                "Spacebar__Limits__Rate__Enabled": "false",
            })
            if sfu:
                # A local fake SFU IPC endpoint: no Go toolchain or real SFU is needed to observe
                # the moderate message the host emits for a suppressed stage session.
                ipc_process, pipe, ipc_log = start_fake_ipc(directory)
                with socket_module.socket(socket_module.AF_INET, socket_module.SOCK_DGRAM) as udp:
                    udp.bind(("127.0.0.1", 0))
                    sfu_port = udp.getsockname()[1]
                env.update({
                    "Spacebar__Voice__Sfu__Enabled": "true",
                    "Spacebar__Voice__Sfu__PublicIp": "127.0.0.1",
                    "Spacebar__Voice__Sfu__Port": str(sfu_port),
                    "Spacebar__Voice__Sfu__IpcTransport": "WindowsNamedPipe",
                    "Spacebar__Voice__Sfu__IpcPath": pipe,
                })
            run("dotnet", str(dll), "--migrate", env=env, cwd=directory)
            with tempfile.TemporaryFile(mode="w+", encoding="utf-8", errors="replace") as log, subprocess.Popen(
                    ["dotnet", str(dll)], env=env, cwd=directory, stdout=log, stderr=log) as server:
                try:
                    deadline = time.monotonic() + 180
                    while True:
                        try:
                            with urlopen(origin + "/readyz", timeout=2) as resp:
                                if resp.status == 200:
                                    break
                        except OSError:
                            pass
                        if server.poll() is not None or time.monotonic() > deadline:
                            log.seek(0)
                            raise RuntimeError("Native host did not become ready:\n" + log.read()[-4000:])
                        time.sleep(0.2)
                    yield origin, datasource, ipc_log
                except BaseException:
                    log.seek(0)
                    print(log.read()[-4000:], file=sys.stderr)
                    if ipc_log is not None and ipc_log.exists():
                        print("--- fake SFU IPC log ---\n" + ipc_log.read_text(encoding="utf-8", errors="replace")[-4000:], file=sys.stderr)
                    ipc_stderr = Path(directory) / "fake-pion-ipc.stderr.log"
                    if ipc_stderr.exists():
                        print("--- fake SFU IPC stderr ---\n" + ipc_stderr.read_text(encoding="utf-8", errors="replace")[-4000:], file=sys.stderr)
                    raise
                finally:
                    server.terminate()
                    try:
                        server.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        server.kill()
                        server.wait()
        finally:
            if ipc_process is not None and ipc_process.poll() is None:
                ipc_process.terminate()
                try: ipc_process.wait(timeout=5)
                except subprocess.TimeoutExpired: ipc_process.kill()
            subprocess.run(["sqllocaldb", "stop", instance, "-k"], check=False)
            run("sqllocaldb", "delete", instance)
    finally:
        import shutil
        shutil.rmtree(directory, ignore_errors=True)


def sql(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-Q", query],
                            capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"sqlcmd failed ({result.returncode}):\n{result.stdout}\n{result.stderr}")


def http(origin, method, path, token=None, body=None, headers=None):
    data = None if body is None else json.dumps(body).encode()
    merged = {"Content-Type": "application/json"}
    if headers:
        merged.update(headers)
    headers = merged
    if token:
        headers["Authorization"] = token
    request = Request(origin + "/api/v9" + path, data=data, method=method, headers=headers)
    try:
        response = urlopen(request, timeout=30)
    except HTTPError as error:
        response = error
    with response:
        raw = response.read()
        if not raw:
            return response.status, None
        if "application/json" in response.headers.get("Content-Type", ""):
            return response.status, json.loads(raw)
        return response.status, raw


def gateway(origin, token):
    if websocket is None:
        raise RuntimeError("python package websocket-client is required")
    url = origin.replace("https://", "wss://", 1).replace("http://", "ws://", 1) + "/gateway"
    ws = websocket.create_connection(url, timeout=40)
    hello = json.loads(ws.recv())
    assert hello.get("op") == 10, hello
    ws.send(json.dumps({"op": 2, "d": {"token": token, "properties": {"os": "test", "browser": "test", "device": "test"}, "capabilities": 0}}))
    while True:
        message = json.loads(ws.recv())
        if message.get("t") == "READY":
            return ws
        assert message.get("op") == 0, message


def wait_dispatch(ws, name, timeout=10):
    ws.settimeout(timeout)
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        try:
            message = json.loads(ws.recv())
        except websocket.WebSocketTimeoutException:
            break
        if message.get("op") == 0 and message.get("t") == name:
            return message["d"]
    raise AssertionError(f"timed out waiting for {name}")


def collect(ws, name, seconds):
    ws.settimeout(0.25)
    found = []
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        try:
            message = json.loads(ws.recv())
        except Exception:
            continue
        if message.get("op") == 0 and message.get("t") == name:
            found.append(message["d"])
    return found


def voice_gateway(origin):
    url = origin.replace("https://", "wss://", 1).replace("http://", "ws://", 1) + "/voice?v=8"
    ws = websocket.create_connection(url, timeout=40)
    hello = json.loads(ws.recv())
    assert hello.get("op") == 8, hello
    return ws


def voice_identify(ws, server_id, user_id, session_id, token):
    ws.send(json.dumps({"op": 0, "d": {"server_id": str(server_id), "user_id": str(user_id),
                                      "session_id": session_id, "token": token}}))
    deadline = time.monotonic() + 15
    while time.monotonic() < deadline:
        opcode, raw = ws.recv_data()
        if opcode == 8:  # close
            code = int.from_bytes(raw[:2], "big") if len(raw) >= 2 else None
            raise AssertionError(f"voice socket closed before READY: {code} {raw[2:].decode('utf-8', 'replace')}")
        if opcode == 2:  # binary
            continue
        message = json.loads(raw)
        if message.get("op") == 2:
            return message["d"]
    raise AssertionError("voice READY not received")


def wait_voice_state(ws, channel_id, user_id, timeout=10):
    # The whole guild audience sees every member's voice state, so match the user too.
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        state = wait_dispatch(ws, "VOICE_STATE_UPDATE", timeout=max(0.5, deadline - time.monotonic()))
        if str(state.get("channel_id")) == str(channel_id) and str(state.get("user_id")) == str(user_id):
            return state
    raise AssertionError("no VOICE_STATE_UPDATE for the joined channel and user")


def int_scalar(datasource, query):
    result = subprocess.run(["sqlcmd", "-S", datasource, "-d", "SpacebarTest", "-E", "-C", "-I", "-b", "-h", "-1", "-W",
                             "-Q", "SET NOCOUNT ON; " + query], capture_output=True, text=True)
    if result.returncode != 0:
        raise RuntimeError(f"sqlcmd failed ({result.returncode}):\n{result.stdout}\n{result.stderr}")
    out = result.stdout.strip()
    return 0 if out in ("", "NULL") else int(out)


def contract(origin, datasource, ipc_log=None):
    checks = 0

    def call(method, path, token=None, body=None, expected=200):
        nonlocal checks
        status, result = http(origin, method, path, token, body)
        assert status == expected, (method, path, expected, status, result)
        checks += 1
        return result

    def register(label):
        name = "Fx" + label + uuid4().hex[:8]
        result = call("POST", "/auth/register", body={"username": name, "email": name.lower() + "@example.org",
                      "password": "Test!9" + uuid4().hex, "date_of_birth": "1990-01-01", "consent": True})
        token = result["token"]
        return token, call("GET", "/auth/whoami", token)["id"]

    owner, _owner_id = register("Owner")
    speaker, speaker_id = register("Speaker")
    viewer, viewer_id = register("Viewer")
    hidden, hidden_id = register("Hidden")
    outsider, outsider_id = register("Outsider")
    peer, peer_id = register("Peer")

    guild = call("POST", "/guilds", owner, {"name": "Effects-" + uuid4().hex[:8]}, expected=201)
    gid = guild["id"]
    call("PATCH", f"/guilds/{gid}", owner, {"features": ["DISCOVERABLE"]})
    channel = call("POST", f"/guilds/{gid}/channels", owner, {"name": "voice", "type": 2}, expected=201)
    cid = channel["id"]
    for token in (speaker, viewer, hidden):
        call("PUT", f"/guilds/{gid}/members/@me", token)
    # Member overwrite deny VIEW_CHANNEL (bit 10). Upstream's route does not consult this bit;
    # the native gateway ChannelViewers rule does, for who receives the effect.
    call("PUT", f"/channels/{cid}/permissions/{hidden_id}", owner, {"type": 1, "allow": "0", "deny": "1024"}, expected=204)

    effect = f"/channels/{cid}/voice-channel-effects"
    missing = "999999999999999999"

    reason = "a" * 513
    status, too_long = http(origin, "POST", effect, speaker, {"emoji_name": "wave"}, {"X-Audit-Log-Reason": reason})
    assert status == 400 and too_long["code"] == 50035, (status, too_long)
    assert too_long["errors"]["x-audit-log-reason"]["_errors"] == [
        {"code": "BASE_TYPE_MAX_LENGTH", "message": "Must be 512 or fewer in length."}]
    checks += 1

    bad_channel = call("POST", "/channels/not-a-snowflake/voice-channel-effects", speaker, {"emoji_name": "wave"}, expected=400)
    assert bad_channel["code"] == 50035
    assert bad_channel["errors"]["channel_id"]["_errors"][0]["code"] == "NUMBER_TYPE_COERCE"
    assert "not snowflake" in bad_channel["errors"]["channel_id"]["_errors"][0]["message"]
    checks += 1

    unauth = call("POST", effect, body={"emoji_name": "wave"}, expected=401)
    assert unauth["code"] == 0 and unauth["message"] == "401: Unauthorized"
    assert unauth["request"] == f"POST /api/v9{effect}"
    checks += 1

    # No voice_states row: the handler's own 400, not a permission or unknown-channel error.
    for token in (speaker, outsider):
        denied = call("POST", effect, token, {"emoji_name": "wave"}, expected=400)
        assert denied == {"code": 400, "message": "You must be connected to this voice channel", "request": f"POST /api/v9{effect}"}, denied
        checks += 1
    unknown = call("POST", f"/channels/{missing}/voice-channel-effects", speaker, {"emoji_name": "wave"}, expected=400)
    assert unknown["message"] == "You must be connected to this voice channel" and unknown["code"] == 400
    checks += 1

    def seed_voice(user_id, channel_id, guild_id):
        state = uuid4().int % (1 << 61) or 1
        guild_sql = "NULL" if guild_id is None else str(guild_id)
        sql(datasource, "SET NOCOUNT ON; DELETE dbo.voice_states WHERE user_id=" + user_id + "; "
            "INSERT dbo.voice_states (id,guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_video,suppress) "
            f"VALUES ({state},{guild_sql},{channel_id},{user_id},N'contract',0,0,0,0,0,0);")

    seed_voice(speaker_id, cid, gid)
    empty = call("POST", effect, speaker, {}, expected=400)
    assert empty == {"code": 400, "message": "emoji_id or emoji_name is required", "request": f"POST /api/v9{effect}"}, empty
    checks += 1
    blank = call("POST", effect, speaker, {"emoji_id": "", "emoji_name": None}, expected=400)
    assert blank["message"] == "emoji_id or emoji_name is required"
    checks += 1

    fields = call("POST", effect, speaker, {
        "emoji_id": 5, "emoji_name": "x" * 33, "animation_type": 1.5, "animation_id": "no",
    }, expected=400)
    assert fields["code"] == 50035 and fields["message"] == "Invalid Form Body", fields
    assert fields["request"] == f"POST /api/v9{effect}"
    assert fields["errors"] == {
        "emoji_id": {"_errors": [{"code": "BASE_TYPE_STRING", "message": "Must be a string."}]},
        "emoji_name": {"_errors": [{"code": "BASE_TYPE_MAX_LENGTH", "message": "Must be 32 or fewer in length."}]},
        "animation_type": {"_errors": [{"code": "NUMBER_TYPE_COERCE", "message": "Must be an integer."}]},
        "animation_id": {"_errors": [{"code": "NUMBER_TYPE_COERCE", "message": "Must be an integer."}]},
    }, fields["errors"]
    checks += 1

    emoji_row = str(uuid4().int % (1 << 62) or 7)
    sql(datasource, "SET NOCOUNT ON; INSERT dbo.emojis (id,animated,available,guild_id,user_id,managed,name,require_colons,roles) "
        f"VALUES ({emoji_row},1,1,{gid},{speaker_id},0,N'party',1,N'[]');")

    viewer_ws = gateway(origin, viewer)
    hidden_ws = gateway(origin, hidden)
    try:
        assert call("POST", effect, speaker, {"emoji_name": "wave", "animation_type": 2, "animation_id": 7}, expected=204) is None
        payload = wait_dispatch(viewer_ws, "VOICE_CHANNEL_EFFECT_SEND")
        assert payload == {
            "channel_id": cid, "guild_id": gid, "user_id": speaker_id,
            "emoji": {"id": None, "name": "wave", "animated": False},
            "animation_type": 2, "animation_id": 7,
        }, payload
        checks += 1
        assert collect(hidden_ws, "VOICE_CHANNEL_EFFECT_SEND", 1.5) == []
        checks += 1

        assert call("POST", effect, speaker, {"emoji_id": emoji_row, "emoji_name": "override"}, expected=204) is None
        custom = wait_dispatch(viewer_ws, "VOICE_CHANNEL_EFFECT_SEND")
        assert custom["emoji"] == {"id": emoji_row, "name": "override", "animated": True}, custom
        assert custom["animation_type"] == 0 and isinstance(custom["animation_id"], int) and 0 <= custom["animation_id"] < 20
        assert custom["channel_id"] == cid and custom["guild_id"] == gid and custom["user_id"] == speaker_id
        checks += 1

        assert call("POST", effect, speaker, {"emoji_id": missing}, expected=204) is None
        unknown_emoji = wait_dispatch(viewer_ws, "VOICE_CHANNEL_EFFECT_SEND")
        assert unknown_emoji["emoji"] == {"id": missing, "name": None, "animated": False}, unknown_emoji
        checks += 1
    finally:
        viewer_ws.close()
        hidden_ws.close()

    # Denied VIEW does not block the send. Upstream route({}) has no permission option.
    seed_voice(hidden_id, cid, gid)
    assert call("POST", effect, hidden, {"emoji_name": "shh", "animation_type": 1, "animation_id": 3}, expected=204) is None
    checks += 1
    viewer_ws = gateway(origin, viewer)
    hidden_ws = gateway(origin, hidden)
    try:
        assert call("POST", effect, hidden, {"emoji_name": "shh", "animation_type": 1, "animation_id": 4}, expected=204) is None
        seen = wait_dispatch(viewer_ws, "VOICE_CHANNEL_EFFECT_SEND")
        assert seen["user_id"] == hidden_id and seen["emoji"]["name"] == "shh" and seen["animation_id"] == 4
        assert collect(hidden_ws, "VOICE_CHANNEL_EFFECT_SEND", 1.5) == []
        checks += 1
    finally:
        viewer_ws.close()
        hidden_ws.close()

    dm = call("POST", "/users/@me/channels", speaker, {"recipients": [peer_id]})
    dm_id = dm["id"]
    seed_voice(speaker_id, dm_id, None)
    speaker_ws = gateway(origin, speaker)
    peer_ws = gateway(origin, peer)
    try:
        assert call("POST", f"/channels/{dm_id}/voice-channel-effects", speaker,
                    {"emoji_name": "dm", "animation_type": 0, "animation_id": 1}, expected=204) is None
        for ws in (speaker_ws, peer_ws):
            got = wait_dispatch(ws, "VOICE_CHANNEL_EFFECT_SEND")
            assert got == {
                "channel_id": dm_id, "user_id": speaker_id,
                "emoji": {"id": None, "name": "dm", "animated": False},
                "animation_type": 0, "animation_id": 1,
            }, got
            assert "guild_id" not in got
            checks += 1
    finally:
        speaker_ws.close()
        peer_ws.close()

    power = f"/guilds/{gid}/powerups"
    no_token = call("GET", power, expected=401)
    assert no_token["code"] == 0 and no_token["message"] == "401: Unauthorized" and "request" not in no_token
    checks += 1
    listed = call("GET", power, outsider)
    assert listed == entitlements(gid, outsider_id), listed
    assert LEVEL_SKUS.isdisjoint({row["sku_id"] for row in listed})
    checks += 1
    member_list = call("GET", power, speaker)
    assert member_list == entitlements(gid, speaker_id)
    checks += 1
    ghost = call("GET", f"/guilds/{missing}/powerups", outsider)
    assert ghost == entitlements(missing, outsider_id)
    checks += 1

    # --- StreamTimeSampler persists Go Live watch time to user_activity_stats ---------------
    # Go Live needs a streaming-capable region; seed one in dbo.config (this instance only).
    region_id = "powerups-stream-region"
    sql(datasource, "SET NOCOUNT ON; "
        f"DELETE dbo.config WHERE [key] LIKE 'regions[_]%'; "
        f"INSERT dbo.config([key],[value]) VALUES "
        f"('regions_default',CHAR(34)+'{region_id}'+CHAR(34)),"
        f"('regions_available_0_id',CHAR(34)+'{region_id}'+CHAR(34)),"
        f"('regions_available_0_name',CHAR(34)+'Powerups Region'+CHAR(34)),"
        f"('regions_available_0_endpoint',CHAR(34)+'stream.powerups.invalid:443'+CHAR(34));")
    # creditActivity only counts a user who granted personalization consent.
    sql(datasource, "UPDATE dbo.users SET account_preferences="
        "N'{'+CHAR(34)+'consents'+CHAR(34)+':{'+CHAR(34)+'personalization'+CHAR(34)+':true}}' "
        f"WHERE id IN ({speaker_id},{_owner_id});")

    owner_gw = gateway(origin, speaker)
    watcher_gw = gateway(origin, owner)
    owner_voice = watcher_voice = None
    try:
        # The owner joins, starts a Go Live stream, then both sides open stream voice sessions.
        owner_gw.send(json.dumps({"op": 4, "d": {"guild_id": gid, "channel_id": cid, "self_mute": False, "self_deaf": False}}))
        owner_state = wait_voice_state(owner_gw, cid, speaker_id)
        wait_dispatch(owner_gw, "VOICE_SERVER_UPDATE")
        owner_gw.send(json.dumps({"op": 18, "d": {"channel_id": cid, "guild_id": gid, "type": "guild"}}))
        created = wait_dispatch(owner_gw, "STREAM_CREATE")
        owner_ticket = wait_dispatch(owner_gw, "STREAM_SERVER_UPDATE")
        stream_key, stream_id = created["stream_key"], created["rtc_server_id"]

        watcher_gw.send(json.dumps({"op": 4, "d": {"guild_id": gid, "channel_id": cid, "self_mute": False, "self_deaf": False}}))
        watcher_state = wait_voice_state(watcher_gw, cid, _owner_id)
        wait_dispatch(watcher_gw, "VOICE_SERVER_UPDATE")
        watcher_gw.send(json.dumps({"op": 20, "d": {"stream_key": stream_key}}))
        watcher_ticket = wait_dispatch(watcher_gw, "STREAM_SERVER_UPDATE")

        owner_voice = voice_gateway(origin)
        voice_identify(owner_voice, stream_id, speaker_id, owner_state["session_id"], owner_ticket["token"])
        watcher_voice = voice_gateway(origin)
        voice_identify(watcher_voice, stream_id, _owner_id, watcher_state["session_id"], watcher_ticket["token"])

        # The sampler interval is overridden to 2 s in disposable_host.
        deadline = time.monotonic() + 30
        while int_scalar(datasource, f"SELECT streaming_seconds FROM dbo.user_activity_stats WHERE user_id={speaker_id}") == 0:
            assert time.monotonic() < deadline, "streaming_seconds did not move"
            time.sleep(0.5)
        checks += 1
        print("PASS: Go Live watch time persists to user_activity_stats.streaming_seconds")
    finally:
        for ws in (owner_voice, watcher_voice):
            if ws is not None:
                try: ws.close()
                except Exception: pass
        owner_gw.close()
        watcher_gw.close()

    # --- SFU moderation IPC shape: a suppressed stage session emits moderate(blockAudio,
    # blockVideo, deaf). Upstream Identify.ts:103-115 moderate() feeds the media server, and
    # PionSignalingAdapter.ModerateAsync serializes it as the IPC payload asserted here.
    if ipc_log is not None:
        stage = call("POST", f"/guilds/{gid}/channels", owner, {"name": "stage", "type": 2}, expected=201)["id"]
        sql(datasource, f"UPDATE dbo.channels SET type=13 WHERE id={stage};")
        stage_gw = gateway(origin, owner)
        stage_voice = None
        try:
            stage_gw.send(json.dumps({"op": 4, "d": {"guild_id": gid, "channel_id": stage, "self_mute": False, "self_deaf": False}}))
            state = wait_voice_state(stage_gw, stage, _owner_id)
            server_update = wait_dispatch(stage_gw, "VOICE_SERVER_UPDATE")
            call("PATCH", f"/guilds/{gid}/voice-states/{_owner_id}", owner,
                 {"channel_id": stage, "suppress": True, "self_mute": False, "self_deaf": False}, expected=204)
            deadline = time.monotonic() + 10
            while time.monotonic() < deadline:
                update = wait_dispatch(stage_gw, "VOICE_STATE_UPDATE")
                if str(update.get("channel_id")) == str(stage) and str(update.get("user_id")) == str(_owner_id) and update.get("suppress") is True:
                    break
            else:
                raise AssertionError("stage suppression was not broadcast")
            stage_voice = voice_gateway(origin)
            voice_identify(stage_voice, gid, _owner_id, state["session_id"], server_update["token"])
            moderation = None
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline and moderation is None:
                if ipc_log.exists():
                    for line in ipc_log.read_text(encoding="utf-8", errors="replace").splitlines():
                        try: message = json.loads(line)
                        except ValueError: continue
                        payload = message.get("payload") or {}
                        if payload.get("type") == "moderate" and payload.get("blockAudio") is True:
                            moderation = payload
                            break
                if moderation is None: time.sleep(0.25)
            assert moderation is not None, "no moderate IPC frame for the suppressed stage session"
            assert moderation.get("blockVideo") is True and moderation.get("deaf") is False, moderation
            assert isinstance(moderation.get("clientId"), str) and moderation["clientId"], moderation
            checks += 1
            print("PASS: SFU moderation IPC frame carries blockAudio=true, blockVideo=true, deaf=false for a suppressed stage session")
        finally:
            if stage_voice is not None: stage_voice.close()
            stage_gw.close()

    call("DELETE", f"/guilds/{gid}", owner, expected=204)
    print(f"PASS: {checks} voice-channel-effect and guild-powerup checks")
    return checks


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dll", type=Path, default=PROJECT / "bin" / "Debug" / "net11.0" / "Spacebar.Server.dll")
    args = parser.parse_args()
    dll = args.dll if args.dll.is_absolute() else (Path.cwd() / args.dll)
    # Keep the mapped-drive path. Resolving R:\ back to UNC breaks `dotnet <dll>`.
    dll = Path(os.path.abspath(dll))
    if not dll.is_file():
        parser.error(f"missing built host: {dll}")
    with disposable_host(dll, sfu=True) as (origin, datasource, ipc_log):
        if not datasource.startswith("(localdb)\\SpacebarCheck"):
            raise SystemExit("refusing to run against a non-disposable datasource")
        contract(origin, datasource, ipc_log)
