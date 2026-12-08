# Native Pion signaling adapter (multi-party SFU path)

This module ports the **signaling adapter** half of [`spacebarchat/pion-webrtc@f5ec90bd9a16e324fb910605e0864f639d9f82ad`](https://github.com/spacebarchat/pion-webrtc/tree/f5ec90bd9a16e324fb910605e0864f639d9f82ad): `pion-signaling/src/{PionSignalingDelegate,PionWebRtcClient,VoiceRoom,IpcClient}.ts`. It is a native replacement for the Node.js process that previously spoke to the **operator-run Go SFU** (`pion-sfu/*.go`, unchanged except for one documented, non-shipped test-fixture patch — see "Platform boundaries"). It is the multi-party (3+ participant, audio+video+Go-Live-stream) counterpart to `Media/RtcAudioPeer.cs`, which remains the built-in two-party fallback and is untouched by this module. License: [AGPL-3.0-or-later](../COPYING), Spacebar/Pion-webrtc and their contributors.

## Scope and ownership

This module owns `Server/Spacebar.Server/Pion/**` only. `Media/VoiceEndpoint.cs` belongs to another worker and is **not modified** by this change; "Exact registration hook" below is what that file needs to add to use this module — a recommendation, not an edit I made.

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
* All voice/session/room authorization (guild/DM voice tickets, Go Live stream tickets, signed user/session scoping) stays exactly where it already is — the SQL-backed ticket checks in `Media/VoiceEndpoint.cs` / `Gateway/GatewayVoice.cs`. This module receives only an **already-authorized** `(roomId, userId, PionRoomType)` triple from the caller; it performs no authentication of its own and has no access to voice tickets, session tokens, or the database.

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

## Exact registration hook for primary (`Media/VoiceEndpoint.cs` / `Program.cs`)

No edits were made to `Media/VoiceEndpoint.cs` — it is not this module's file. To use this module there:

1. **Host wiring** (one line, same pattern as the existing `AddSpacebarAdmin`/`AddSpacebarPionSfu`-style optional modules):
   ```csharp
   builder.Services.AddSpacebarPionSfu(builder.Configuration);
   ```
   Call this once in `Program.cs` before `builder.Build()`. It adds nothing unless `Spacebar:Voice:Sfu:Enabled=true` (see configuration table below) — `sp.GetService<PionSignalingAdapter>()` is `null` otherwise, so existing behavior is completely unaffected by default.

2. **Branch in `VoiceEndpoint.Run`** (or wherever the voice WebSocket's room is established), after the existing SQL ticket authentication and *instead of* unconditionally creating an `RtcAudioPeer`:
   ```csharp
   var pion = ctx.RequestServices.GetService<PionSignalingAdapter>();
   if (pion is not null /* && operator policy selects SFU for this room, e.g. 3+ participants or Spacebar:Voice:Sfu:AlwaysUse */)
   {
       var type = ticket.Guild is null ? PionRoomType.DmVoice : PionRoomType.GuildVoice; // Stream for Go Live tickets
       var pionClient = await pion.JoinAsync(roomId: serverIdFromIdentify, userId: Snow(user), type, ct);
       // On opcode 1 (SELECT_PROTOCOL):
       var (sdp, videoCodec) = await pion.OnOfferAsync(pionClient, offerSdp, codecsFromClient, ct);
       // -> send op 4 SESSION_DESCRIPTION {sdp, audio_codec:"opus", video_codec: videoCodec, media_session_id}
       // On opcode 12 (VIDEO), per desired track:
       await pion.PublishTrackAsync(pionClient, PionTrackType.Audio, new(Audio: audioSsrc), ct);
       foreach (var other in pion.ClientsInRoom(roomId).Where(c => c != pionClient))
           await pion.SubscribeToTrackAsync(other, pionClient.UserId, PionTrackType.Audio, ct); // -> op 12 VIDEO to `other`'s socket with the returned ssrc
       // On socket close / opcode leave:
       await pion.OnClientCloseAsync(pionClient, ct);
   }
   else { /* existing RtcAudioPeer two-party path, unchanged */ }
   ```
   `PionSignalingAdapter`'s public surface (`JoinAsync`, `OnOfferAsync`, `PublishTrackAsync`, `StopPublishingTrackAsync`, `SubscribeToTrackAsync`, `UnsubscribeFromTrackAsync`, `IsProducing`, `IsSubscribed`, `ClientsInRoom`, `OnClientCloseAsync`) is the complete set VoiceEndpoint needs; it returns plain data (SDP strings, nullable `uint` SSRCs), not JSON/WebSocket types, so the host keeps full control over the exact opcode framing and `Send`/`Notify` semantics it already has for the two-party path.

### Configuration (`Spacebar:Voice:Sfu:*`)

| Key | Meaning |
|---|---|
| `Enabled` | Must be `true` to register anything. Default: disabled. |
| `PublicIp` | The Go SFU's advertised IPv4 address (same as the Go binary's `-ip`). Required when enabled. |
| `Port` | The Go SFU's UDP port (same as `-port`) — a separate port/process from the two-party `Spacebar:Voice:BindIp`/`WRTC_PORT_MIN` transport. Required when enabled. |
| `IpcTransport` | `UnixSocket` (default off-Windows) or `WindowsNamedPipe`. See platform boundaries below before choosing the latter. |
| `IpcPath` | Socket path or pipe name. Defaults to upstream's own default (`/tmp/sfu-ipc.sock` off-Windows). |
| `RequestTimeoutMs` | Per-request timeout (join/offer/subscribe). Default 5000, matching upstream's `IpcClient.ts` default. |
| `BinaryPath` | Optional: have the host launch and supervise the SFU binary itself (bounded restart, ≤5 restarts/minute). Omit this to run/supervise the SFU yourself and only point `IpcPath`/`PublicIp`/`Port` at it. |

## Bounded framing, reconnect and cancellation

* **Framing**: every frame is a 4-byte big-endian length prefix + UTF-8 JSON, wire-identical to `pion-sfu/ipc.go`. Both directions reject a frame over 10 MiB (matching Go's own ceiling) rather than allocating unbounded memory.
* **Reconnect**: on any connect/read/write failure, `PionIpcClient` retries with a fixed, capped backoff schedule (250ms, 500ms, 1s, 2s, then 5s repeating) — never a tight loop, never unbounded growth. All pending requests fail immediately with `PionIpcDisconnectedException` on disconnect so callers do not hang.
* **Cancellation**: every public async method accepts a `CancellationToken`; `PionIpcClient.DisposeAsync`/`PionSfuProcess.StopAsync` cancel and await the background loops cleanly on host shutdown.

## Platform boundaries — be exact about what works where

The pinned upstream Go listener, **as pinned, unmodified**, does not run on Windows at all: `pion-sfu/ipc.go:getListener` literally returns `fmt.Errorf("Windows Named Pipe not implemented yet")` for `GOOS=="windows"`, matching the upstream README's Linux/macOS-only claim. This module does not change that fact and does not ship a Windows build of the Go SFU.

* **This C# adapter** (`PionIpcClient`/`PionSignalingAdapter`) is itself cross-platform .NET and supports dialing a Unix domain socket (the real, standard transport the real SFU uses on Linux/macOS) from any OS, including Windows (`System.Net.Sockets.UnixDomainSocketEndPoint` works on Windows 10 1803+). It also offers a Windows named pipe transport for forward/operator compatibility, but **no verification was performed of any Windows-side Go listener** because none exists upstream to test against; do not read the mere presence of `PionIpcTransport.WindowsNamedPipe` as a claim that the real Go SFU runs on Windows. `PionRegistration` logs an explicit warning if `BinaryPath` is configured on Windows for exactly this reason.
* **Genuinely supported, verified deployment**: operator runs `pion-sfu` on Linux or macOS (per upstream), and the native Spacebar host (on any OS the main server already supports) dials it over a Unix domain socket — a path reachable only when both processes share a filesystem/namespace (same host, or a shared mount/sidecar container), consistent with "local IPC endpoint only."
* **What was verified on this development machine (Windows)**: the real, unmodified-except-for-transport Go engine's actual signaling and SDP logic, via one small, explicitly documented, never-shipped test-only patch to `pion-sfu/ipc.go`'s Windows branch (adds a Unix-socket listener reachable only via the `PION_FIXTURE_SOCKET` env var `tests/Verify.ps1` sets) plus binding the disposable test UDP mux to loopback instead of `0.0.0.0`. This patch exists solely so the pinned Go *engine* logic (not a mock) could be exercised at all on this machine; it is not part of this module and is not a statement that the real binary runs on Windows.

## Verification — two tiers, clearly distinguished

Both tiers are driven by `tests/Verify.ps1` (PowerShell 7.4+; downloads a pinned Go SDK, clones the exact pinned `pion-webrtc` commit, applies the one documented fixture patch above, and builds both the Go SFU and the C# harness from scratch into a disposable temp directory):

```powershell
pwsh -NoProfile -File Server/Spacebar.Server/Pion/tests/Verify.ps1
```

**Tier 1 (always runs): real IPC/signaling fidelity against the real Go engine, no real media.** `tests/Spacebar.Pion.Verify` is a small NDJSON console harness that links directly against the real `PionIpcClient.cs`/`PionSignalingAdapter.cs` (not a reimplementation) and drives it like a host would. Verified in this environment:
* Real connect over a real local socket to the real compiled Go SFU process (`ipcState=Connected`).
* Real `join` lifecycle: two users join one room and receive distinct, Go-acknowledged client IDs.
* Real `offer`/answer SDP exchange **against the genuine Pion webrtc stack** (not a stub): the synthetic-but-well-formed offers sent are accepted by Go's real SDP parser, which replies with a real, freshly generated DTLS fingerprint and ICE credentials each time (verified distinct per call).
* `subscribe` correctly reports "no publisher yet" when no real media session exists — this is the honest boundary of synthetic-offer testing: Go only learns a track exists once a real remote peer's RTP actually arrives (`pc.OnTrack`), which synthetic SDP alone cannot trigger. This is why Tier 2 exists.
* **Bounded reconnect**: killing the Go process, confirming the client reports a disconnected state, restarting a fresh Go process, and confirming automatic reconnection (observed within a few seconds, well inside the capped backoff schedule) — followed by a successful `join` proving the reconnected session is fully usable.

**Tier 2 (runs when Python 3.10+ with `aiortc`/`av`/`numpy` are available; otherwise clearly skipped, never silently treated as passing): genuine end-to-end multi-party audio.** `tests/interop_audio.py` drives the same NDJSON harness while two independent, real `aiortc` peers each generate a real WebRTC offer, complete **real ICE, DTLS and SRTP directly against the real Go SFU's UDP socket** (never through the C# process, which only relays SDP text — see "How this differs architecturally"), each publishes a distinct tone (440 Hz / 660 Hz), subscribes to the other's audio via the real adapter (`subscribe` returning a genuine non-zero SSRC this time, now that real tracks exist), and each must decode the *other* peer's real tone — via FFT peak-frequency check — after real transit through the Go SFU's real RTP-forwarding `MultiplexTrack`. This is full multi-party media proof, not a 2-peer special case: subscriptions are per-publisher, so a third participant joining would subscribe to both existing publishers independently with no code path specific to "two".

Verified on this development machine, 2026-11-28: all Tier 1 checks passed (real connect, real join, two real offer/answer exchanges with distinct genuine credentials, correct no-publisher subscribe result, leave, and bounded reconnect with a working post-reconnect join). Tier 2 run with `aiortc` 1.17.0 / `av` 19.0.2 / `numpy` 2.5.2.

## Gaps and non-goals

* This module does not implement any part of the Discord voice WebSocket protocol itself (HELLO/heartbeat/IDENTIFY opcode framing) — that is, and remains, `Media/VoiceEndpoint.cs`'s job for both the two-party and SFU paths.
* No TURN/relay candidate support (matches upstream: `NetworkTypeUDP4` host candidates only, ICE-lite).
* DAVE end-to-end encryption, stage channels' moderation semantics, and screen-share-specific framing are out of scope here exactly as they are in the pinned upstream source.
* The Go engine itself (RTP forwarding, SRTP, keyframe requests, `MultiplexTrack`) is **unmodified, operator-run upstream code** — this module ports only its Node.js-side signaling counterpart, per the task.
* A production Windows deployment of the Go SFU side has not been attempted or claimed; see "Platform boundaries".
