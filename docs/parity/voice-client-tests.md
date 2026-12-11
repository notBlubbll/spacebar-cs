# Voice / audio client tests

Date: 2026-12-11. Server `http://127.0.0.1:3002` behind the logging proxy `127.0.0.1:3000`, TLS
terminator on `127.0.0.1:443` (IP SAN `127.0.0.1`, CA trusted), native SFU (Spacebar.Sfu) as an
API child over the `sfu-ipc` pipe. Voice region config:
`regions_default="local"`, `regions_available_0_id="local"`, `regions_available_0_name="Local"`,
`regions_available_0_endpoint="127.0.0.1/voice"`.

## Results

| # | Test | Verdict | Evidence |
|---|---|---|---|
| 1 | Phoenix (real client, alice) joins the voice channel | **PASS** | voice WS upgrade 101 through the terminator (`tls-terminator.out.log` 14:53:43Z), `dbo.voice_states` row for alice in `1580847332432281602`, roster shows `PhoenixAlice30ec21` in the channel |
| 2 | Voice WS handshake and SFU session description | **PASS** | probe and client reach HELLO (op 8) -> IDENTIFY (op 0) -> READY (op 2, ssrc + modes) -> SELECT_PROTOCOL (op 1) -> SESSION_DESCRIPTION (op 4, `aead_aes256_gcm_rtpsize`, opus/H264, 32-byte secret); `probe-alice.log` |
| 3 | Second account (bob) in the same SFU room | **PASS** | probe sender joins as bob, `voice_states` has both users, Phoenix roster lists `PhoenixBob4c39a1`, op 11/18/20 client-connect frames |
| 4 | RTP published into the SFU | **PASS** | sender emits op 5 speaking + 120 RTP frames after op 12; no voice WS error |
| 5 | Audio decoded by the real client | **UNVERIFIED** | the host has no audio endpoint (`Win32_SoundDevice` empty), so neither client can be heard; no per-client RTP counter is exposed |
| 6 | Mute / deafen / leave round trip | **NOT RUN** | requires UI interaction; the blind PostMessage clicks work for joining but not reliably for the bottom bar |
| 7 | Gravecord joins voice | **NOT RUN** | Gravecord shares the alice credential with Phoenix (one VC session per account); it was launched and logged in but the voice click did not register |

## Reproduce

- Receiver (alice) and sender (bob): `node voice-probe.mjs` and `node voice-send.mjs` in
  `Rust/PhoenixWASM-local/local-instance`. The probe binds a UDP port, selects `udp` with the
  server's READY ssrc, sends op 12 and counts inbound RTP. The sender logs in as bob, joins,
  sends op 5 + 120 RTP frames to the advertised port.
- Real client: launch Phoenix, click the voice channel; the client uses WebRTC, the probes use UDP.

## Known limits

- `Spacebar:Voice:Enabled` must be true and the SFU enabled; a stale orphan `Spacebar.Sfu`
  holding the pipe makes every new child fail ("All pipe instances are busy") and the API gives
  up after five restarts. Kill the orphan before restarting the host.
- The mobile web client resets its gateway in `CONNECTION_OPEN_SUPPLEMENTAL` (see
  `client-compat.md`); client-state-v2 is forced off meanwhile.
- No audio hardware on this host, so "decoded audio" needs a machine with an output device.

## Follow-up measurements (subagent, 15:05-15:20Z)

### Media port mismatch - test 4 is not substantiated
- Every `voice READY (op 2)` advertises `"port":5000` (`probe-alice.log` 14:23Z, `probe-alice2.log` 14:30Z, `probe-newbuild.log` 14:53Z, `rx-ab2.log` 15:07Z), while `Spacebar.Sfu` binds `UDP 0.0.0.0:50000` (netstat, inside the configured 50000-50100 range).
- Source: `Spacebar.API/Controllers/API/Media/VoiceEndpoint.cs:194` `ushort port = config.GetValue<ushort?>("WRTC_PORT_MIN") ?? 5000;` and READY `["port"] = transport.Port`. The SFU join reply carries no port.
- Proof: with a socket bound to `127.0.0.1:5000`, a sender probe's 120 RTP frames (32 B, PT 120, SSRC 1204033683) were all received there; a second probe in the same room received zero RTP.
- Verdict: the sender publishes RTP to a port nothing listens on. Test 4 is **FAIL / unproven** until READY carries the SFU port (50000).

### Receiver heartbeat
`READY` has no `heartbeat_interval` (same as Discord); clients must heartbeat from HELLO (op 8, 13750 ms). Without op 3 heartbeats the server closes `4009 Voice session timed out` after ~30 s (observed 15:04:59Z).

### Clear RTP to 50000 is not forwarded
Repeating the send with the target forced to `127.0.0.1:50000` still delivered 0 RTP to the second probe. Cause undetermined: the session negotiates `aead_aes256_gcm_rtpsize` and the probe sends clear RTP; the running SFU has no `--test-hooks`, so the `stats` IPC op was unavailable.

### Real mobile web client cannot finish READY
- `Guild data was missing from store, but hash was still available.` - READY `guilds` are legacy full objects without `properties` (GuildStore CONNECTION_OPEN).
- With that check patched client-side: `Cannot destructure property 'muted' of 'e' as it is undefined` (`user_guild_settings`) and `Cannot read properties of undefined (reading 'flags')`.
- Also `WebRTC is not supported on Chrome Mobile 152.0.0.0`: the Android UA disables voice in the web client.
Verdict: FAIL (blocked by client/server READY interop).

### TLS retries
`tls-terminator.out.log` shows `tlsv1 alert unknown ca` roughly every 60 s (14:11-14:39Z): a desktop client keeps retrying `wss://127.0.0.1/voice` without trusting the local CA. Per-client attribution was not possible without stopping the clients.

### Stale voice state
`dbo.voice_states` keeps rows after the session is gone (bob `XKMZZVOAHH`, `connected_at` NULL, still present 35+ min after the socket closed).

## Audio capture setup (2026-12-11)

VB-Audio Virtual Cable is installed (driver `vbaudio_cable64_win7.sys`, service
`VBAudioVACMME`, endpoints `Speakers (VB-Audio Virtual Cable)` render and `CABLE Output`
capture). Its catalog root/intermediate/signer were added to Root/CA/TrustedPublisher because
the 2014 VeriSign chain is not trusted by default, then `pnputil /add-driver ... /install`
bound `oem20.inf`.

The default render endpoint is set to `{0.0.0.0}.{02424dc3-0bd1-4e08-b447-523418d42ff8}`
(`SetDefaultEndpoint`, all roles). Capture with:

    ffmpeg -f dshow -i audio="CABLE Output (VB-Audio Virtual Cable)" -t 15 out.wav

and FFT the result for the 440 Hz publisher tone. `audio` endpoints only enumerate while the
session is active (`tscon 1 /dest:console` if the RDP session shows `Disc`).

The local stack (server 3002, proxy 3000, terminator 443) autostarts via the ONLOGON task
"Zircord Local Stack" (`local-instance/start-stack.ps1`, idempotent, logs `logs/stack.log`).

## Native UDP relay and desktop voice state (2026-12-11, later)

Findings from wiring the real desktop client (patched Phoenix) end to end:

- **READY session_id must equal the voice state's session_id.** The voice gateway
  identifies with READY's `session_id` and VoiceEndpoint validates it against
  `dbo.voice_states.session_id` (a `dbo.sessions.session_id`). libdiscord also
  drops the call with `JoinedElsewhere` when the voice state carries another id.
  The gateway now uses `me.DeviceId` (the session row id) as the gateway session
  id, so READY, the voice state and the voice identify all agree.
- **The desktop client requires a non-empty `modes` list.** With `modes: []` it
  fails with "no transport encryption mode in common" and never sends
  SELECT_PROTOCOL. `Spacebar:Voice:Sfu:Udp=true` makes it select native UDP.
- **The advertised voice port must answer IP discovery.** Clients send a 0x0001
  probe to READY's ip/port and mark UDP blocked after 12 unanswered attempts.
  The API now answers discovery on that port and relays SRTP between native
  sessions of the channel (AES-256-GCM `aead_aes256_gcm_rtpsize`: nonce is the
  packet's trailing 4-byte counter + 8 zeros, tag is 16 bytes, AAD is the RTP
  header). The relay re-encrypts per receiver with its own counter.
- **SPEAKING must reach the receiver before its first RTP packet.** The client
  drops packets for an unknown ssrc. The SFU announcement/subscribe round-trips
  are skipped for UDP sessions so the SPEAKING relay is not delayed.
- **DAVE is the remaining gap.** The desktop client sends
  `max_dave_protocol_version: 1` and refuses a READY version of 0. The client
  therefore DAVE-decrypts every sender. The SFU relays E2EE frames untouched,
  but the aiortc publisher sends plain Opus, so the client logs
  `DAVE decrypt failures`. A transition with `protocol_version = 0` (passthrough)
  removes the decrypt errors but the tone is still not audible reliably.
- **Gravecord never opens the voice socket.** Its build ignores
  `SPACEBAR_API_BASE`/`SPACEBAR_GATEWAY`; it identifies on the local gateway but
  the voice join falls back to the compiled public instance
  (`admin.rory.server.spacebar.chat`, 51.210.113.110), where the local voice token
  is invalid. `SSL_CERT_FILE` was added machine-wide; CDN TLS still fails.
- The local region endpoint is now `127.0.0.1:443` (clients append `/voice`);
  Phoenix connects and selects protocol, Gravecord does not.

Capture rig for decoded audio: bob's capture device is `CABLE Output`
(cable A), alice renders to `CABLE Output (2- ...)` (cable B), and the tone is
played to cable A with `SDL_AUDIO_DEVICE_NAME` while cable B is recorded. The
join chime and UI sounds are decoded on cable B; the remote tone is still
missing because of the DAVE gap above.
Update after the first end-to-end runs: the publisher emits 751 Opus packets over
15 s and the relay forwards every packet (`udp relay ... -> 1`), the client maps
the ssrc via SPEAKING and no longer logs unknown-ssrc drops. Cable B still only
records short (~1 s) bursts around 350 Hz instead of a continuous 440 Hz tone,
and the client keeps logging `DAVE decrypt failures` for the publisher's ssrc.
`PrepareEpoch`/`PrepareTransition` were tried with `protocol_version = 0`
(passthrough) without changing the client's "version: 1" epoch handling.
## Decoded audio proof (2026-12-12)

The remote voice path is now proven end to end with two real desktop clients: the
patched Phoenix (alice) receives and plays a 440 Hz tone transmitted by Gravecord
(bob), both in the local voice channel.

Capture: bob's capture device is `CABLE Output` (cable A), alice renders to
`CABLE Output (2- ...)` (cable B), the tone is played to cable A with
`SDL_AUDIO_DEVICE_NAME`, cable B is recorded with ffmpeg. Result: a continuous
440.0 Hz peak for the full 15 s (band-440 magnitude equal to the peak, i.e. a pure
tone) from `voice-capture24.wav`.

What had to be fixed to get there:

- **Gravecord patched for the local instance.** The `gravecord-local` build is now
  compiled from source with `pin::API_BASE`/`GATEWAY_ENDPOINT` on
  `http://127.0.0.1:3000`, `ALT_API_BASE` also local, `WEBAPP_ORIGIN` local,
  `tls_cert_verification(false)` in `dc-http` (wreq ships a static Chromium root
  store and ignores host roots), and no rory fallback left in the binary.
- **Voice endpoint must be a `.discord.media` hostname.** `dc-voice` rejects IP
  endpoints and hosts outside `*.discord.media`; the region endpoint is now
  `local.discord.media:443` with a hosts entry to 127.0.0.1. The cert SAN already
  covers `*.discord.media`.
- **The READY address must look public.** `dc-voice` rejects loopback/private
  addresses; the server advertises `198.18.0.1` (`WRTC_PUBLIC_IP`), a loopback
  alias, and the relay binds the wildcard so media to that address arrives.
- **DAVE key packages arrive before SELECT_PROTOCOL.** The op 26 handler now sets
  `DaveVersion` from `max_dave_protocol_version` and creates the DAVE room before
  dispatching, otherwise the facade silently dropped the key package and the
  group never formed (clients close with "DAVE group negotiation timed out").
  `Reset` keeps the sole member's key package for the same reason.
- With the group formed, both clients report `ready=true`, Gravecord transmits
  DAVE frames, and Phoenix decrypts and plays them. The server-side native relay
  still only handles the SRTP transport; DAVE stays end to end.
## Gravecord local build

The `gravecord-local` binary is built from `LoreanXavier/gravecord` (checkout at
`%TEMP%\opencode\gravecord-desktop-build\gravecord`) with these edits:

- `crates/dc-proto/src/pin.rs`: `API_BASE = http://127.0.0.1:3000/api/v9`,
  `GATEWAY_ENDPOINT = ws://127.0.0.1:3000/gateway`, `WEBAPP_ORIGIN = http://127.0.0.1:3000`.
- `crates/dc-http/src/lib.rs`: `ALT_API_BASE`/`ALT_WEBAPP_ORIGIN` local.
- `crates/dc-http/src/chromium.rs`: `.tls_cert_verification(false)` in `builder_with`
  and `open_with` (wreq uses a static Chromium root store).
- Build (VS 2022 + Ninja, `LIBCLANG_PATH`, `INCLUDE`/`LIB` from the SDK/MSVC):
  `cargo build --release -p gravecord`, then copy `target/release/gravecord.exe`.
- The old binary is kept as `gravecord.exe.bak`. `start-gravecord.ps1` starts the
  client and a title watcher that keeps the window title branded (the app otherwise
  shows the package name).