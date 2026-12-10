# Native Pion signaling adapter (multi-party SFU path)

This module ports the **signaling adapter** half of [`spacebarchat/pion-webrtc@f5ec90bd9a16e324fb910605e0864f639d9f82ad`](https://github.com/spacebarchat/pion-webrtc/tree/f5ec90bd9a16e324fb910605e0864f639d9f82ad): `pion-signaling/src/{PionSignalingDelegate,PionWebRtcClient,VoiceRoom,IpcClient}.ts`. It is a native replacement for the Node.js process that previously spoke to the **operator-run Go SFU** (`pion-sfu/*.go`, unchanged except for one documented, non-shipped test-fixture patch — see "Platform boundaries"). It is the multi-party (3+ participant, audio+video+Go-Live-stream) counterpart to `Spacebar.API/Controllers/API/Media/RtcAudioPeer.cs`, which remains the built-in two-party fallback and is untouched by this module. License: [AGPL-3.0-or-later](../COPYING), Spacebar/Pion-webrtc and their contributors.

## Scope and ownership

This module owns `Spacebar.API/Util/Pion/**`; the host integration is `Spacebar.API/Program.cs` (one `AddSpacebarPionSfu` call) and `Spacebar.API/Controllers/API/Media/VoiceEndpoint.cs` (the voice WebSocket's SFU branch). Both are wired: see "Registration and VoiceEndpoint hook" below for the exact opcode-by-opcode mapping that exists in the tree.

| File | Ports |
|---|---|
| `PionIpcClient.cs` | `pion-signaling/src/IpcClient.ts` — length-prefixed JSON framing, request/response correlation, ping/pong, bounded-backoff reconnect. Wire-identical to the peer Go side, `pion-sfu/ipc.go`. |
| `PionSignalingAdapter.cs` | `PionSignalingDelegate.ts` + `PionWebRtcClient.ts` + `VoiceRoom.ts` — room/client bookkeeping, SSRC maps, publish/subscribe, and the SDP relay in `onOffer`. |
| `PionSfuProcess.cs` | `PionSignalingDelegate.ts`'s `startSfu()` — optional, operator-configured process supervision with bounded-restart. |
| `PionRegistration.cs` | The DI/config wiring a host registers; see below. |
| `tests/Spacebar.Pion.Verify/` | A standalone NDJSON console harness that drives the adapter directly (see "Verification"). |
| `tests/Verify.ps1`, `tests/interop_audio.py` | The two-tier verification run. |

## How this differs architecturally from the two-party path

`RtcAudioPeer.cs` embeds `libdatachannel` directly in-process and terminates DTLS/SRTP itself. This module is a **pure signaling relay** to a separate, operator-run process (matching upstream): it never touches RTP/RTCP/SRTP bytes or key material. A real participant's own ICE username fragment, password and DTLS fingerprint are forwarded to the Go SFU verbatim as if the SFU were negotiating directly with that participant; the SFU's own ICE/DTLS material comes back to that same participant unchanged. Actual ICE connectivity checks, DTLS and SRTP happen directly between the real client and the SFU's UDP socket — never through this C# process, matching a real SFU topology (and unlike a general-purpose proxy, nothing here can be told to relay or forward to an arbitrary external destination: the only two endpoints involved are the authenticated voice participant and the one operator-configured SFU process).

## Connect only to a configured local IPC endpoint — no arbitrary command execution

* `PionIpcClient` connects to exactly one endpoint from `PionIpcEndpoint`/`PionRegistration`, constructed once from `IConfiguration` at startup: a Unix domain socket path or (for a verified custom build only — see below) a Windows named pipe name. No request, voice ticket, SDP, or any other client-controlled value is ever used to construct this endpoint.
* `PionSfuProcess` (optional) starts **exactly one fixed command line** — the configured `BinaryPath` with `-ip <PublicIp> -port <Port>`, both from configuration, not request data — with `UseShellExecute=false` (no shell interpretation) and no argument built from a request. If `BinaryPath` is unset (the default), this process is never started; the operator is expected to run and supervise the SFU themselves and only configure the IPC endpoint.
* All voice/session/room authorization (guild/DM voice tickets, Go Live stream tickets, signed user/session scoping) stays exactly where it already is — the SQL-backed ticket checks in `Spacebar.API/Controllers/API/Media/VoiceEndpoint.cs` / `Gateway/GatewayVoice.cs`. This module receives only an **already-authorized** `(roomId, userId, PionRoomType)` triple from the caller; it performs no authentication of its own and has no access to voice tickets, session tokens, or the database.

## Multi-party signaling lifecycle ported

| Discord voice opcode (`util/Constants.ts`) | Upstream TS handler | Native method |
|---|---|---|
| `IDENTIFY` (0) → room join | `mediaServer.join()` | `PionSignalingAdapter.JoinAsync` |
| `SELECT_PROTOCOL` (1) / `SESSION_DESCRIPTION` (4) | `onSelectProtocol.ts` → `mediaServer.onOffer()` | `PionSignalingAdapter.OnOfferAsync` |
| `VIDEO` (12) | `Video.ts`'s `onVideo`/`subscribeToProducers` | `PublishTrackAsync` / `StopPublishingTrackAsync` / `SubscribeToTrackAsync` / `UnsubscribeFromTrackAsync` / `IsProducing` / `IsSubscribed` |
| `SPEAKING` (5) | `Speaking.ts` | Caller reads the per-publisher outgoing SSRC via `PionClient.Outgoing`/`SubscribeToTrackAsync`'s result to build the opcode-5 payload (speaking itself has no SFU-side state; this is a pure passthrough upstream too) |
| `CLIENT_DISCONNECT` (13), socket close | `Close.ts`, `onClientClose` | `OnClientCloseAsync` |
| Room/client registry across all of the above | `VoiceRoom.ts`, `PionWebRtcClient.ts` | `PionClient`/internal `PionRoom`, SSRC maps (`PionSsrcs`), `ClientsInRoom` |

SSRC maps are ported field-for-field: `PionClient.Incoming` (own published audio/video/rtx SSRC) and `PionClient.Outgoing` (per-publisher-user-id subscribed SSRCs), matching `getIncomingStreamSSRCs`/`getOutgoingStreamSSRCsForUser`. `PionRoomType.Stream` rooms allow the same user in several rooms simultaneously (Go Live viewers), matching upstream; `GuildVoice`/`DmVoice` enforce the single-active-room-per-user rule and disconnect a stale session first, exactly like `join()`.

### `connected` lifecycle and `HELLO`

The real Discord voice `HELLO`/heartbeat lifecycle lives entirely in `VoiceEndpoint.cs` already and is unaffected. What this module adds is the **IPC-level** `connected` event (`PionIpcClient.ClientConnected`, mirroring `IpcClient.ts`'s unprompted `"connected"` message handling and `PionWebRtcClient.emitter`): `PionClient.WhenConnectedAsync()` resolves once the real Go SFU reports the peer's WebRTC transport is up (`pc.OnConnectionStateChange` → `PeerConnectionStateConnected` in `pion-sfu/main.go`), which is what upstream's `Identify.ts` awaits before calling `subscribeToProducers`.

### Porting notes (where this is not a byte-for-byte copy)

* **`JoinAsync` is awaited, not fire-and-forget.** Upstream's `join()` calls `this.ipc.send({type:"join",...})` without waiting for a response. This port awaits the real `"joined"`/error response so a Go-side join failure surfaces to the caller immediately instead of leaving a phantom room entry. The wire message is identical either way.
* **`OnOfferAsync`'s answer candidate.** Upstream's `onOffer` does `answerSdp.candidates[0]` unconditionally. Verified against the actual, unmodified `pion-sfu/main.go` (ICE-lite + a single custom `ice.NewUDPMuxDefault`, no `SetNAT1To1IPs`): its real answers contain **zero** `a=candidate` lines (only `a=end-of-candidates`) — `candidates[0]` would be `undefined` in the pinned TS too. This is a latent gap in the pinned upstream source, not something to copy faithfully. The real reachable address is known regardless — it is exactly the operator's configured `PublicIp`/`Port`, the one UDP mux every connection shares — so `OnOfferAsync` uses a real candidate line from Go's answer when present (a differently configured SFU build might emit one) and otherwise synthesizes a host candidate at that known, correct address. Confirmed Go answers *do* carry fully genuine ICE ufrag/pwd and DTLS fingerprint, which are used unmodified.
* **Rest of the SDP relay is a faithful, verified port**: the RTP header extension lookup (first media's `a=extmap:`), the `isChromium`-gated transport-wide-CC/video-orientation extensions, the fixed Opus/H264/RTX `fmtp` lines, the compact `m=audio {port} ICE/SDP` answer template (upstream always returns this compact form, even for a full `v=0` offer — ported as-is), and the `actpass`→`active` DTLS role forcing are all reproduced and were exercised against the real Go engine (see "Verification").

## Registration and VoiceEndpoint hook (as wired in this tree)

1. **Host wiring**: `Spacebar.API/Program.cs` calls `builder.Services.AddSpacebarPionSfu(builder.Configuration)` once before `builder.Build()`. It adds nothing unless `Spacebar:Voice:Sfu:Enabled=true` (see configuration table below) — `GetService<PionSignalingAdapter>()` is `null` otherwise, so existing behavior is unaffected by default.

2. **VoiceEndpoint branch** (`Spacebar.API/Controllers/API/Media/VoiceEndpoint.cs` and its partials), after the existing SQL ticket authentication:
   * `IDENTIFY` → `Identify`: `pion.JoinAsync(roomId, userId, PionRoomType.{GuildVoice,DmVoice,Stream}, ct)`. Go Live tickets use `PionRoomType.Stream` with the stream id as room id; guild/DM voice use the channel id.
   * `SELECT_PROTOCOL` (1) → `SelectProtocol`: `pion.OnOfferAsync` for WebRTC (its answer is sent as `SESSION_DESCRIPTION` (4) with `audio_codec:"opus"`, the adapter's `video_codec` and `media_session_id`), or `pion.UseNativeTransportAsync` for `protocol:"udp"` (opcode 4 carries the generated key, encryption `mode` and negotiated payload types).
   * `VIDEO` (12) → `Video`: `PublishTrackAsync`/`StopPublishingTrackAsync` for this peer's audio/video/RTX SSRCs, `SubscribeToTrackAsync` for every other publisher (`SubscribeRoom`), then a per-subscriber opcode-12 announcement. Both subscribe and publish wait (bounded) for the SFU's `connected` event via `WhenConnectedAsync`, matching `Identify.ts`'s await before `subscribeToProducers`.
   * Moderation → `ApplyModeration` (on `IDENTIFY` and every 5 s ticket re-check): `pion.ModerateAsync` with `blockAudio` (server mute/suppress), `blockVideo` (stage suppression or missing STREAM) and `deaf` (server deafen).
   * Close / leave → `VoiceSessions.EndSession`: `pion.OnClientCloseAsync` releases the SFU room entry, then notifies the remaining room (opcodes 13 and 11).
   * DAVE: `VoiceDave.Room` keys the MLS group by `PionClient.RoomId`, so SFU sessions join the same DAVE group as the rest of their media room; `Announce` calls `voiceDave.Join` after subscribing.

   `PionSignalingAdapter` returns plain data (SDP strings, nullable `uint` SSRCs), not JSON/WebSocket types, so the host keeps full control over opcode framing and `Send`/`Notify` sequencing.

### Configuration (`Spacebar:Voice:Sfu:*`)

| Key | Meaning |
|---|---|
| `Provider` | `pion` (default) or `sipsorcery`. Selects which SFU process serves the IPC endpoint; the adapter is identical either way. |
| `Enabled` | Must be `true` to register anything. Default: disabled. |
| `PublicIp` | The Go SFU's advertised IPv4 address (same as the Go binary's `-ip`). Required when enabled. |
| `Port` | The Go SFU's UDP port (same as `-port`) — a separate port/process from the two-party `Spacebar:Voice:BindIp`/`WRTC_PORT_MIN` transport. Required for `Provider=pion`; optional for `sipsorcery` (defaults to `PortMin`). |
| `IpcTransport` | `UnixSocket` (default off-Windows) or `WindowsNamedPipe`. See platform boundaries below before choosing the latter. |
| `IpcPath` | Socket path or pipe name. Defaults to upstream's own default (`/tmp/sfu-ipc.sock` off-Windows). |
| `RequestTimeoutMs` | Per-request timeout (join/offer/subscribe). Default 5000, matching upstream's `IpcClient.ts` default. |
| `BinaryPath` | Optional: have the host launch and supervise the Go SFU binary itself (bounded restart, ≤5 restarts/minute). Omit this to run/supervise the SFU yourself and only point `IpcPath`/`PublicIp`/`Port` at it. |
| `Sipsorcery:BinaryPath` | Optional: the `Spacebar.Sfu` executable to launch when `Provider=sipsorcery` (bounded restart, ≤5 restarts/minute). Omit to run it separately against the same `IpcPath`. |
| `Sipsorcery:PortMin` / `Sipsorcery:PortMax` | UDP range passed to `Spacebar.Sfu` as `--port-min`/`--port-max` (fallback: top-level `PortMin`/`PortMax`; default 50000-50100). |
| `Sipsorcery:CertificatePath` / `Sipsorcery:CertificatePassword` | Optional PFX passed as `--cert`/`--cert-password` (fallback: top-level keys). Without it the SFU generates a DTLS certificate. |

### Native SIPSorcery provider (`Provider=sipsorcery`)

Set `Spacebar:Voice:Sfu:Provider=sipsorcery` to point the same adapter at the in-repo
`Spacebar.Sfu` host instead of the Go `pion-sfu`. Both speak the identical IPC protocol
(4-byte big-endian length + camelCase JSON), so `PionIpcClient` and `PionSignalingAdapter`
are unchanged; only the process that serves the socket differs.

`SipsorcerySfuProcess` mirrors `PionSfuProcess`: it launches exactly one fixed command line
built from configuration (`--ipc <socket>` or `--pipe <name>`, `--public-ip`, `--port-min`,
`--port-max`, optional `--cert`/`--cert-password`), with no shell and no request-derived
argument, and caps restarts at five per minute. The native SFU supports a Windows named pipe
(`--pipe`) as well as an AF_UNIX socket, so `Provider=sipsorcery` works on Windows where the
pinned Go listener does not.

The adapter's compact answer takes `m=audio` / `a=rtcp` from the answer's `a=candidate`
port (falling back to the configured `Port` when the answer has no candidate, i.e. the Go
ICE-lite case) and reports the answer's video codec, preferring an optional
`videoCodec`/`video_codec` IPC field and otherwise parsing the video `a=rtpmap`
(VP8/VP9/H264), then `H264`. Exact lines: `PionSignalingAdapter.cs:408` (`answerPort`
seed), `:417` (candidate port), `:428` (codec), `:433`/`:436` (compact m-line / rtcp),
`:441` (return), `:300` (`ParseVideoCodec`); the optional IPC fields are
`PionIpcClient.cs:92-93`.

## Bounded framing, reconnect and cancellation

* **Framing**: every frame is a 4-byte big-endian length prefix + UTF-8 JSON, wire-identical to `pion-sfu/ipc.go`. Both directions reject a frame over 10 MiB (matching Go's own ceiling) rather than allocating unbounded memory.
* **Reconnect**: on any connect/read/write failure, `PionIpcClient` retries with a fixed, capped backoff schedule (250ms, 500ms, 1s, 2s, then 5s repeating) — never a tight loop, never unbounded growth. All pending requests fail immediately with `PionIpcDisconnectedException` on disconnect so callers do not hang.
* **Cancellation**: every public async method accepts a `CancellationToken`; `PionIpcClient.DisposeAsync`/`PionSfuProcess.StopAsync` cancel and await the background loops cleanly on host shutdown.

## Platform boundaries — be exact about what works where

The pinned upstream Go listener, **as pinned, unmodified**, does not run on Windows at all: `pion-sfu/ipc.go:getListener` literally returns `fmt.Errorf("Windows Named Pipe not implemented yet")` for `GOOS=="windows"`, matching the upstream README's Linux/macOS-only claim. This module does not change that fact and does not ship a Windows build of the Go SFU.

* **This C# adapter** (`PionIpcClient`/`PionSignalingAdapter`) is itself cross-platform .NET and supports dialing a Unix domain socket (the real, standard transport the real SFU uses on Linux/macOS) from any OS, including Windows (`System.Net.Sockets.UnixDomainSocketEndPoint` works on Windows 10 1803+). It also offers a Windows named pipe transport for forward/operator compatibility, but **no verification was performed of any Windows-side Go listener** because none exists upstream to test against; do not read the mere presence of `PionIpcTransport.WindowsNamedPipe` as a claim that the real Go SFU runs on Windows. `PionRegistration` logs an explicit warning if `BinaryPath` is configured on Windows for exactly this reason.
* **Genuinely supported deployment (not exercised in this run)**: operator runs `pion-sfu` on Linux or macOS (per upstream), and the native Spacebar host (on any OS the main server already supports) dials it over a Unix domain socket — a path reachable only when both processes share a filesystem/namespace (same host, or a shared mount/sidecar container), consistent with "local IPC endpoint only."
* **What was verified on this development machine (Windows)**: the real, unmodified-except-for-transport Go engine's actual signaling and SDP logic, via one small, explicitly documented, never-shipped test-only patch to `pion-sfu/ipc.go`'s Windows branch (adds a Unix-socket listener reachable only via the `PION_FIXTURE_SOCKET` env var `tests/Verify.ps1` sets) plus binding the disposable test UDP mux to loopback instead of `0.0.0.0` and enabling `SetIncludeLoopbackCandidate(true)` (Pion filters loopback host candidates by default, so without it the mux registers no candidate and every STUN check is dropped). This patch exists solely so the pinned Go *engine* logic (not a mock) could be exercised at all on this machine; it is not part of this module and is not a statement that the real binary runs on Windows.

## Verification — two tiers, clearly distinguished

Both tiers are driven by `tests/Verify.ps1` (PowerShell 7.4+; downloads a pinned Go SDK, clones the exact pinned `pion-webrtc` commit, applies the one documented fixture patch above, and builds both the Go SFU and the C# harness from scratch into a disposable temp directory):

```powershell
pwsh -NoProfile -File Spacebar.API/Util/Pion/tests/Verify.ps1
```

The provider wiring is also checked by `tests/SfuProviderSmoke.ps1`: it builds `Spacebar.Sfu` and `Spacebar.Pion.Verify`, starts the native SFU on a temporary AF_UNIX socket, and asserts the real `PionIpcClient` completes a ping/pong round trip. It needs no Go SDK and no aiortc.

**Tier 1 (always runs): real IPC/signaling fidelity against the real Go engine, no real media.** `tests/Spacebar.Pion.Verify` is a small NDJSON console harness that links directly against the real `PionIpcClient.cs`/`PionSignalingAdapter.cs` (not a reimplementation) and drives it like a host would. Verified in this environment:
* Real connect over a real local socket to the real compiled Go SFU process (`ipcState=Connected`).
* Real `join` lifecycle: two users join one room and receive distinct, Go-acknowledged client IDs.
* Real `offer`/answer SDP exchange **against the genuine Pion webrtc stack** (not a stub): the synthetic-but-well-formed offers sent are accepted by Go's real SDP parser, which replies with a real, freshly generated DTLS fingerprint and ICE credentials each time (verified distinct per call).
* `subscribe` correctly reports "no publisher yet" when no real media session exists — this is the honest boundary of synthetic-offer testing: Go only learns a track exists once a real remote peer's RTP actually arrives (`pc.OnTrack`), which synthetic SDP alone cannot trigger. This is why Tier 2 exists.
* `publish` (audio ssrc) is recorded by the adapter (`IsProducing`) and sent over the real IPC transport; `moderate` (`blockAudio`) is accepted by the real Go SFU.
* Go Live `Stream` rooms: the same user joins two stream rooms at once and remains registered in both (the adapter's per-user single-room rule applies only to guild/DM voice).
* **Bounded reconnect**: killing the Go process, confirming the client reports a disconnected state, restarting a fresh Go process, and confirming automatic reconnection (observed within a few seconds, well inside the capped backoff schedule) — followed by a successful `join` proving the reconnected session is fully usable.

**Tier 2 (runs when Python 3.10+ with `aiortc`/`av`/`numpy` are available; otherwise clearly skipped, never silently treated as passing): genuine end-to-end multi-party audio.** `tests/interop_audio.py` drives the same NDJSON harness while two independent, real `aiortc` peers each generate a real WebRTC offer, complete **real ICE, DTLS and SRTP directly against the real Go SFU's UDP socket** (never through the C# process, which only relays SDP text — see "How this differs architecturally"), each publishes a distinct tone (440 Hz / 660 Hz), subscribes to the other's audio via the real adapter (`subscribe` returning a genuine non-zero SSRC this time, now that real tracks exist), and each must decode the *other* peer's real tone — via FFT peak-frequency check — after real transit through the Go SFU's real RTP-forwarding `MultiplexTrack`. This is full multi-party media proof, not a 2-peer special case: subscriptions are per-publisher, so a third participant joining would subscribe to both existing publishers independently with no code path specific to "two".

Verified on this development machine, 2026-12-09 (Windows 11, PowerShell 7.7.1): **Tier 1 passed in full** — real connect, real join, two offer/answer exchanges with distinct genuine credentials, no-publisher subscribe, publish, moderate, two simultaneous Go Live stream rooms, leave, and bounded reconnect with a working post-reconnect join. **Tier 2 passed on 2026-12-10**: with Python 3.15.2 / `aiortc` 1.17.2 / `av` 19.0.2 / `numpy` 2.5.5, both real aiortc peers completed ICE, DTLS and SRTP against the genuine Go SFU, each subscribed to the other's real track (`subscribe` returned non-zero SSRCs 3863801732 / 204477011), and each decoded the other peer's real tone (FFT peaks 650.0 Hz and 450.0 Hz for the 660/440 Hz sources) through the SFU's real RTP forwarding. Three defects were fixed to get there: Pion filters loopback candidates by default (the fixture now enables `SetIncludeLoopbackCandidate(true)`), the compact answer now carries the SFU's `a=setup` DTLS role (it previously hard-coded `passive` while the SFU answers `active`, so both sides became DTLS clients and the handshake failed with `UnexpectedMessage`), and `interop_audio.py` now serializes harness calls and keeps publish/subscribe off the asyncio loop so ICE consent freshness is not stalled.

Separately, `voice_powerups_contract.py` drives the host's **Windows named-pipe client** against a fake IPC server and observes the `moderate` frame (`blockAudio=true, blockVideo=true, deaf=false`) for a suppressed stage session. That verifies the C# client, the framing and `VoiceEndpoint`'s moderation wiring, not the Go listener (which has no Windows transport).

## Remaining unverified (exact reasons)

* **End-to-end SFU media (Tier 2)**: audio is verified end-to-end (2026-12-10); video through the SFU and real Discord/libdave clients are still unverified.
* **Native UDP transport with a real client**: Tier 1 does not exercise it (it needs a real UDP/SRTP sender); no real client has sent UDP media through `UseNativeTransportAsync`.
* **Video end-to-end through the SFU**: Tier 2 covers audio only even when it passes.
* **Real Discord/libdave client interoperability and DAVE media encryption through the SFU**: the host brokers MLS groups, but no real libdave client has been run against this SFU path.
* **Windows IPC for the Go SFU**: `pion-sfu/ipc.go` returns an error for `GOOS=="windows"` upstream; only the documented test-fixture patch runs here.
* **A real Linux/macOS deployment**: every engine run here uses that Windows fixture patch and a loopback UDP mux, not a production SFU host.

## Gaps and non-goals

* This module does not implement any part of the Discord voice WebSocket protocol itself (HELLO/heartbeat/IDENTIFY opcode framing) — that is, and remains, `Spacebar.API/Controllers/API/Media/VoiceEndpoint.cs`'s job for both the two-party and SFU paths.
* No TURN/relay candidate support (matches upstream: `NetworkTypeUDP4` host candidates only, ICE-lite).
* DAVE end-to-end encryption, stage channels' moderation semantics, and screen-share-specific framing are out of scope here exactly as they are in the pinned upstream source.
* The Go engine itself (RTP forwarding, SRTP, keyframe requests, `MultiplexTrack`) is **unmodified, operator-run upstream code** — this module ports only its Node.js-side signaling counterpart, per the task.
* A production Windows deployment of the Go SFU side has not been attempted or claimed; see "Platform boundaries".
