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
