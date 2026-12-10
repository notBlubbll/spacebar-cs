# Native C# SFU design (SIPSorcery)

Status: design proposal, 2026-12-09. No code has been written for `Spacebar.Sfu` yet.
Scope: replace the external Go `pion-sfu` with a C# SFU while keeping the existing
`Spacebar.API/Util/Pion/**` adapter and the Discord voice opcode surface unchanged.

Sources read for this design (all cloned to
`D:\Users\Administrator\AppData\Local\Temp\opencode\native-sfu`):

| Repo | Ref | Used for |
| --- | --- | --- |
| `spacebarchat/pion-webrtc` | `main` `f5ec90b` | Go SFU (`pion-sfu/*.go`) and Node signaling (`pion-signaling/src/*.ts`) |
| `spacebarchat/mediasoup-webrtc` | `main` `db9211b` | Current mediasoup-backed signaling adapter |
| `spacebarchat/medooze-media-server` | `main` `b7da331` | C++/Node SFU patterns (bundle, ICE-lite, simulcast, transponder) |
| `sipsorcery-org/sipsorcery` | `master` `98d0e46` | WebRTC endpoint APIs and their limits |
| `spacebarchat/spacebar-webrtc-types` | `main` `d6d667c` | The `SignalingDelegate` / `WebRtcClient` contract |
| `spacebarchat/mediasoup-fork` | `sc-dev` `926465b` | Router/Transport/Producer/Consumer semantics |

Note on the Pion pin: the adapter comments cite `f5ec90bd9a16e324fb910605e0864f639d9f82ad`
(`PionIpcClient.cs:2`), and the current `main` clone is exactly `f5ec90b`. The adapter's payload
model is nevertheless a superset of the Go dispatcher: it sends `moderate`, `native` and
`keyframe` (`PionSignalingAdapter.cs:180-208`) which have no case in `pion-sfu/ipc.go:140-153`.
A C# SFU that wants the adapter to keep working unchanged must implement those extra ops even
though the Go reference at this commit does not.

---

## 0. Executive summary

SIPSorcery is a WebRTC **endpoint** library, not an SFU. It gives us ICE, DTLS, SRTP,
SDP offer/answer, RTP/RTCP parsing and a peer connection; it does **not** give us a router, a
shared ICE UDP mux, ICE-lite, simulcast/RID handling, per-consumer RTP rewriting or a pacer.
Those are the parts `Spacebar.Sfu` has to own.

The design therefore keeps the existing `PionSignalingAdapter` as the Discord-facing
signaling layer and makes `Spacebar.Sfu` a wire-compatible IPC server behind it:

```
VoiceEndpoint / DAVE / VoiceSessions      (unchanged)
        |
PionSignalingAdapter + PionIpcClient      (unchanged)
        |  4-byte big-endian length + JSON
Spacebar.Sfu (SIPSorcery)                 (new)
        |  ICE/DTLS/SRTP
   Discord clients
```

Three SIPSorcery limits drive the plan:

1. **No ICE-lite agent.** SIPSorcery parses `a=ice-lite` and uses it to pick the ICE role,
   but its ICE checklist still sends connectivity checks (`RtpIceChannel.cs:1676-1682`).
   Interop is expected to work with a full browser agent but is not guaranteed to be
   RFC 8445 lite behavior.
2. **No shared UDP mux across peer connections.** Every `RTCPeerConnection` binds its own
   RTP socket (`RTCPeerConnection.cs:561-562`, `RTPSession.cs:2580-2609`). The Go SFU binds
   one `ice.UDPMux` for all peers (`main.go:523-538`). A single-port deployment therefore
   needs a `SfuUdpMux` (a SIPSorcery extension) or a port range.
3. **No simulcast/RID model.** SIPSorcery's SDP parser recognises a fixed attribute set and
   keeps everything else as opaque extra attributes (`SDP.cs:502-530`, `1114-1124`).
   `Spacebar.Sfu` now parses RID/simulcast itself and post-processes the answer text
   (implemented 2026-12-10); the SIPSorcery object still has no layer model.

The first shippable milestone is audio-only, 3 participants, one H264 layer, subscribe /
unsubscribe, PLI and moderation, using a port range. Keep `Spacebar:Voice:Sfu:Provider=pion`
as the default until the native path passes the same Tier 1/Tier 2 contracts.

---

## 1. Exact IPC protocol

### 1.1 Transport and framing

- Unix domain socket at `/tmp/<pipeName>.sock`; the stale socket file is removed before bind
  (`pion-sfu/ipc.go:47-50`, `pion-sfu/main.go:23`). On Windows the Go listener deliberately
  returns `Windows Named Pipe not implemented yet` because `go-winio` was broken
  (`pion-sfu/ipc.go:38-45`).
- The Node client uses `\\.\pipe\<pipeName>` on Windows and `/tmp/<pipeName>.sock` otherwise
  (`IpcClient.ts:35-44`). The C# adapter can dial either (`PionIpcClient.cs:215-234`).
- One frame = **4-byte big-endian unsigned length** + that many UTF-8 JSON bytes
  (`pion-sfu/ipc.go:56-82`, `IpcClient.ts:84-98`).
- The Go side rejects a length above **10 MiB** and closes the connection
  (`pion-sfu/ipc.go:72-75`); the C# client uses the same `MaxFrameBytes`
  (`PionIpcClient.cs:105`, `164-183`, `236-251`).
- Invalid JSON is logged and skipped, not fatal (`pion-sfu/ipc.go:86-89`).
- Only one IPC connection is accepted at a time; a second is closed
  (`pion-sfu/main.go:607-615`). When the connection ends, every peer is cleaned up
  (`pion-sfu/main.go:630-643`).

### 1.2 Envelope and payload

Go (`pion-sfu/ipc.go:22-36`):

```go
type IpcMessage struct {
    ID      string        `json:"id"`
    Type    string        `json:"type"`
    Payload SignalMessage `json:"payload"`
    Error   string        `json:"error,omitempty"`
}
type SignalMessage struct {
    Type        string `json:"type"`
    ClientID    string `json:"clientId"`
    SDP         string `json:"sdp,omitempty"`
    TrackType   string `json:"trackType,omitempty"`
    PublisherID string `json:"publisherId,omitempty"`
    SSRC        uint32 `json:"ssrc,omitempty"`
}
```

The TypeScript contract is identical (`IpcClient.ts:6-20`). The C# adapter adds optional
fields used by its superset ops: `rtxSsrc`, `blockAudio`, `blockVideo`, `deaf`, `mode`, `key`,
`audioPayloadType`, `videoPayloadType`, `rtxPayloadType` (`PionIpcClient.cs:69-89`).

JSON is camelCase. Go `omitempty` drops empty strings, zero numbers and `false`; a C# server
must treat an absent bool as `false` and an absent `ssrc` as `0`, not as an error.

### 1.3 Operations

At the pinned Go commit (`pion-sfu/ipc.go:117-155`):

| Op (`payload.type`) | Direction | Payload fields | Success response | Notes |
| --- | --- | --- | --- | --- |
| `ping` (envelope `type`) | client → server | none | envelope `type:"response"`, same `id`, `payload.type:"pong"` | `ipc.go:97-102`. Note the envelope type is `response`, not `pong`. |
| `join` | client → server | `clientId` | `payload.type:"joined"`, `clientId` | `ipc.go:118-125`; creates the peer connection and master tracks (`main.go:79-132`). |
| `leave` | client → server | `clientId` | `payload.type:"left"`, `clientId` | `ipc.go:126-133`; cleans peer and subscriptions (`main.go:448-480`). |
| `offer` | client → server | `clientId`, `sdp` | `payload.type:"answer"`, `clientId`, `sdp` | `ipc.go:141-142`; Go sets remote, creates answer, gathers ICE, returns local SDP (`main.go:145-175`). |
| `publish` | client → server | `clientId`, `trackType` (`audio`/`video`) | none | `ipc.go:143-144`; adds a recvonly transceiver (`main.go:178-214`). |
| `stop-publish` | client → server | `clientId`, `trackType` | none | `ipc.go:145-146`; flips the forwarding flag (`main.go:217-259`). |
| `subscribe` | client → server | `clientId`, `publisherId`, `trackType` | `payload.type:"subscribed"`, `clientId`, `publisherId`, `trackType`, `ssrc` | `ipc.go:147-148`; waits up to 5 s for the publisher track, records the subscription, sends PLI (`main.go:262-324`). |
| `unsubscribe` | client → server | `clientId`, `publisherId`, `trackType` | none | `ipc.go:149-150`; removes the subscription (`main.go:327-350`). |
| `connected` | server → client (unsolicited) | `clientId` | n/a | Sent as envelope `type:"response"` with `id:""` when the peer connection reaches `connected` (`main.go:116-128`). |
| error | server → client | echoes the request payload | envelope `type:"response"`, same `id`, `error` string | `ipc.go:157-160`, `163-189`. |

The C# adapter additionally sends these ops. They are **not** in the pinned Go dispatcher and
must be implemented if `PionSignalingAdapter` is to remain unchanged:

| Op | Payload fields | Adapter sender |
| --- | --- | --- |
| `moderate` | `clientId`, `blockAudio`, `blockVideo`, `deaf` | `PionSignalingAdapter.cs:180-186` |
| `native` (request/response) | `clientId`, `ssrc`, `mode`, `key` (base64), `audioPayloadType`, `videoPayloadType`, `rtxPayloadType` | `PionSignalingAdapter.cs:188-199` |
| `keyframe` | `clientId` | `PionSignalingAdapter.cs:201-208` |

There is no `close` op in the Go source; close is `leave` plus the IPC disconnect. The
adapter's `moderate`, `native` and `keyframe` names are therefore a protocol extension owned
by the C# side, not a second Go implementation we can diff against.

### 1.4 Request/response correlation

- Requests carry a UUID (`randomUUID()` in `IpcClient.ts:148,167`; `Guid.NewGuid().ToString("N")`
  in `PionIpcClient.cs:143`). The id is opaque to the server.
- The client keeps `pendingRequests: Map<string, PendingRequest>` and resolves/rejects when a
  frame with `type:"response"` and the same id arrives (`IpcClient.ts:100-118`,
  `142-159`). The default timeout is 5000 ms (`IpcClient.ts:142`; adapter config
  `RequestTimeoutMs`, `PionRegistration.cs:28`).
- Only `join`, `leave`, `offer`, `subscribe`, `native` and `ping` ever get a success response.
  `publish`, `stop-publish`, `unsubscribe`, `moderate` and `keyframe` are fire-and-forget:
  their errors come back as a response with an id that has no pending entry, so
  `IpcClient.handleMessage` logs them as "unprompted" and drops them
  (`IpcClient.ts:119-136`). This is an upstream bug the C# SFU should not rely on; emit
  errors for the request id anyway and log them server-side.

### 1.5 Errors

The Go server sends `IpcMessage{ID: requestID, Type:"response", Payload: requestPayload,
Error: message}` (`pion-sfu/ipc.go:157-160`, `163-189`). The TS client rejects with
`new Error(message.error)` (`IpcClient.ts:111-114`); the C# client throws
`PionIpcRemoteException` (`PionIpcClient.cs:265-271`).

Observed error paths: missing `clientId` is ignored without a reply (`ipc.go:107-110`);
unknown op (`151-153`); peer not found (`136-139`); duplicate join (`main.go:80-82`);
publish twice (`195-197`); subscribe to a missing publisher (`276-278`), to a publisher that
never produces within 5 s (`290-292`), or twice (`298-301`); unsubscribe when not subscribed
(`342-345`).

---

## 2. Room / peer / track model

### 2.1 Rooms live in the adapter, not the Go SFU

The Go SFU has no room type at all: `Sfu` is just `peers map[string]*Peer` (`pion-sfu/sfu.go:5-30`).
Rooms, users and room types exist only in `pion-signaling`:

- `VoiceRoom` holds `Map<userId, PionWebRtcClient>` plus `id`, `type`, `sfu`
  (`VoiceRoom.ts:4-19`).
- Three room types: `guild-voice`, `dm-voice`, `stream` (`VoiceRoom.ts:8`).
- A user may be in only one guild/DM voice room, but in many simultaneous `stream` rooms;
  `join` scans guild/DM rooms and disconnects a stale client first
  (`PionSignalingDelegate.ts:60-80`). The same rule is in the mediasoup adapter
  (`MediasoupSignalingDelegate.ts:76-97`).

Consequence for the C# SFU: `join` over IPC carries only `clientId`, so the SFU cannot know
the room or user unless the payload is extended. The design keeps room semantics in
`PionSignalingAdapter` (unchanged) and treats the SFU as one global peer pool in IPC mode.
`SfuRoom` exists for in-process hosting and for a future backwards-compatible extension of
`join` with optional `roomId`/`userId`/`roomType` fields; when those are absent the server
uses a single implicit room.

### 2.2 Peer

`Peer` (`pion-sfu/peer.go:9-27`):

- `id` = the adapter's `uniqueId` (a GUID).
- `pc *webrtc.PeerConnection`.
- `audioPublished`, `videoPublished *PublishedTrack`, guarded by `mu`.
- `isAudioPublished`, `isVideoPublished` booleans: the moderation/stop-publish gates.
- `masterAudio`, `masterVideo *MultiplexTrack`: one downstream track per media kind,
  added to the peer connection at join (`main.go:89-99`).
- `subscriptions map[string]bool`, keyed `publisherID + "_" + trackType`
  (`peer.go:25-26`).

`PublishedTrack` is just `{track *webrtc.TrackLocalStaticRTP, ssrc, stop chan struct{}}`
(`peer.go:44-50`). The `track` field is never assigned in the current source; the SSRC and
stop channel are what the forwarding loop uses.

### 2.3 Publish

`publish` only adds a recvonly transceiver (`main.go:206-211`). The actual published track is
created asynchronously in `OnTrack` when the first RTP arrives (`main.go:354-391`).
There is **no renegotiation** after publish: the client's initial offer must already contain
the receive direction for the publisher's m-line, or the new transceiver will never be
negotiated. `updateSDP` is unimplemented in both signaling adapters
(`PionSignalingDelegate.ts:270-272`, `MediasoupSignalingDelegate.ts:187-189`). The C# SFU
must preserve this constraint unless it adds a server-initiated offer (not in the IPC
protocol today).

### 2.4 Subscribe and forwarding

- `subscribe` waits up to 5 s for the publisher's `PublishedTrack` to exist
  (`main.go:280-294`), records `subscriptions[publisherId_trackType] = true`
  (`296-303`), sends a PLI to the publisher (`307-315`) and replies with the publisher's
  SSRC (`317-323`).
- The publisher's read loop takes each RTP packet, rewrites SSRC to itself (a no-op), and
  fans it out to every peer whose subscription key is set, calling `masterTrack.WriteRTP`
  (`main.go:394-440`).
- `unsubscribe` only clears the map entry (`main.go:327-350`); the master track stays bound.
- The master track is a custom `TrackLocal` with `bindings: Map<SSRC, {payloadType,
  writeStream}>` (`multiplextrack.go:11-31`). `Bind` chooses Opus for audio and H264 for
  video from the receiver's negotiated codecs (`34-64`), and `WriteRTP` copies the packet,
  rewrites **payload type per binding** but **keeps the publisher SSRC** (`78-94`). This is
  the central trick: one m-line and one local track carry many publisher SSRCs, and each
  subscriber's browser demultiplexes by SSRC.
- There is no sequence-number, timestamp or extension-id rewrite. Packets from different
  publishers on the same m-line keep their own SSRC/seq/timestamp spaces, which is valid
  because the receiver's jitter buffer is per SSRC.

### 2.5 Moderation, close and reconnect

- No moderation in the Go main source. The C# adapter sends `moderate` with
  `blockAudio` (mute/suppress), `blockVideo` (stage suppression or no STREAM) and `deaf`
  (`PionSignalingAdapter.cs:180-186`; applied from `VoiceEndpoint.cs:465-476`).
- `leave` removes the peer, closes published tracks, deletes every other peer's
  subscriptions to it, and closes the peer connection (`main.go:448-480`).
- IPC disconnect tears down all peers (`main.go:630-643`).
- Node `IpcClient` reconnects in a 1 s loop while the close was not an error
  (`IpcClient.ts:65-80`); the C# client has a capped backoff 250 ms → 5 s
  (`PionIpcClient.cs:106-107`, `185-213`). After a reconnect, clients must `join` again
  because the Go server discarded all peer state.

---

## 3. SDP / ICE / DTLS

### 3.1 What the Go SFU does

Media engine (`pion-sfu/main.go:35-75`):

- Opus, 48 kHz, 2 channels, PT 111, `minptime=10;usedtx=1;useinbandfec=1`.
- H264, 90 kHz, PT 103, `level-asymmetry-allowed=1;packetization-mode=1;
  profile-level-id=42e01f;x-google-max-bitrate=2500`.
- RTX, 90 kHz, PT 104, `apt=103`.
- **No VP8/VP9.** The mediasoup adapter also offers only Opus + H264
  (`MediasoupSignalingDelegate.ts:248-289`); medooze supports VP8/VP9/H264
  (`README.md:61-72`).

ICE (`main.go:494-540`):

- `settingEngine.SetLite(true)` (`502`) → ICE-lite.
- `SetNetworkTypes([]webrtc.NetworkType{webrtc.NetworkTypeUDP4})` (`505`).
- `SetICEAddressRewriteRules(... External: publicIp, AsCandidateType: host,
  Mode: replace)` (`509-513`) so SDP advertises the public IP behind NAT.
- One UDP socket on `0.0.0.0:<port>` wrapped in `ice.NewUDPMuxDefault` and shared by every
  peer connection (`523-538`).

Answer generation (`main.go:145-175`): `SetRemoteDescription(offer)`, `CreateAnswer`,
`SetLocalDescription(answer)`, wait for `GatheringCompletePromise`, then return
`pc.LocalDescription().SDP`. Because of ICE-lite + the mux, the real answer contains no
`a=candidate` lines, only `a=end-of-candidates` (documented in `Pion/README.md:48`).

DTLS role: the adapter rewrites `a=setup:actpass` to `a=setup:active` before sending the
offer to Go (`PionSignalingDelegate.ts:231`; C# `PionSignalingAdapter.cs:325-326`). The Go
SFU therefore answers `a=setup:passive` and is the DTLS server.

Interceptors: only TWCC sender and RTCP reports are registered
(`main.go:542-571`). There is no NACK interceptor and no PLI/RTX interceptor; PLI is sent
manually on subscribe.

### 3.2 What SIPSorcery actually provides

| Requirement | SIPSorcery evidence | Verdict |
| --- | --- | --- |
| Parse `a=ice-lite` | `SDP.cs:136`, `169`, `582-586` | Parses it. |
| Use ICE-lite role | `RTCPeerConnection.cs:1038` (`SetInitialIceRole(... IceImplementationEnum.lite ...)`), `1146-1157` | Only role selection. |
| Act as a lite agent (never send checks) | `RtpIceChannel.cs:1676-1682` sends waiting entries regardless of `IsController`; `1888-1938` builds the STUN check | **Not implemented.** |
| Shared UDP mux across PCs | `RTCPeerConnection.cs:561-562` binds per PC; `RTPSession.cs:2580-2609` creates a socket per RTP channel | **Not implemented.** Use `PortRange` (`PortRange.cs:34`) or add a mux. |
| Public IP rewrite | No NAT 1:1 rule; `RTCPeerConnection.addLocalIceCandidate` (`2188`) and `SIPPacketMangler.MangleSDP` (`SIPPacketMangler.cs:49`) exist | Manual SDP/candidate post-processing. |
| DTLS role | `IceRole` (`RTCPeerConnection.cs:299`), `NegotiateDtlsRole` (`1172-1199`), `OfferDtlsRole` (`1207`) | Force passive by rewriting the remote offer or setting the role after `setRemoteDescription`. |
| DTLS certificate | `RTCConfiguration.certificates2` (`IRTCPeerConnection.cs:318`), `RTCCertificate2` (`275-303`) | Can load an operator certificate. |
| Opus/H264/VP8 receive | `AudioEncoder.cs:99-108`; `RtpVideoFramer.cs:42-44` | Supported as media types. |
| RTX retransmission | SDP parses `rtx/90000` (`SDP.cs:1106`); NACK only resends original packets (`RTPSession.cs:3114-3122`) | RTX must be implemented by the SFU (now done: answer lines are injected as text and `SfuRtcpHandler` wraps retransmissions). |

Recommended construction for the SFU answerer:

1. `new RTCPeerConnection(config, 0, new PortRange(portMin, portMax))` with
   `X_BindAddress = 0.0.0.0`, `X_UseRtpFeedbackProfile = true`, `iceServers = []`.
2. Add one local audio `MediaStreamTrack` (Opus 111) and one local video track (H264 103 +
   RTX 104) so the answer has send directions. These are the "master" tracks.
3. `setRemoteDescription(offer)` after normalising `a=setup:actpass` to `active` and
   clamping the offer (length, ICE credentials, fingerprint, extmap).
4. `createAnswer()`, `setLocalDescription(answer)`.
5. Post-process the answer: replace host candidate addresses with `PublicIp`, keep the real
   bound port, insert `a=ice-lite` if using the lite approximation, and keep the SIPSorcery
   ICE ufrag/pwd and DTLS fingerprint.
6. Return the compact answer fragment expected by `PionSignalingAdapter.OnOfferAsync`
   (`PionSignalingAdapter.cs:395-406`) or a full SDP if the adapter is extended.

### 3.3 Codec selection

For Go parity the SFU should negotiate **only Opus and H264 (+ RTX)** and report
`selectedVideoCodec = "H264"`. VP8 is present in SIPSorcery's depacketiser
(`RtpVideoFramer.cs:42-44`) and medooze (`README.md:61-72`), but adding it changes what
`PionSignalingAdapter` reports and what `spacebar-webrtc-types` expects
(`index.d.ts:58-64` lists opus/VP8/VP9/H264). Treat VP8 as a later, separately tested
capability, not part of the first parity milestone.

---

## 4. RTP forwarding design

### 4.1 Packet flow

```
publisher browser
  │ SRTP
  ▼
SIPSorcery RTCPeerConnection (SfuPeer)
  │ OnRtpPacketReceivedByIndex (RTPSession.cs:569, 899-905)
  ▼
SfuTrack demux by (peerId, SSRC)
  │
  ├─► SfuSubscription A ──► PT/SSRC rewrite ──► SRTP protect ──► RTPChannel.Send ──► subscriber A
  ├─► SfuSubscription B ──► ...
  └─► SfuResendBuffer (per publisher)
```

### 4.2 Ingress

- `RTCPeerConnection.OnRtpPacketReceivedByIndex` is inherited from `RTPSession`
  (`RTPSession.cs:569`) and fires after SRTP unprotect and RTP parse for each media stream.
- Key publishers by `(peer.UniqueId, RTPHeader.SyncSource)`. The Go SFU discovers the track
  SSRC in `OnTrack` (`main.go:380-391`); the C# SFU can do the same from the first packet or
  from SIPSorcery's remote track `MediaStream.RemoteTrack.Ssrc`.
- The publisher's audio and video are separate `SfuTrack`s. RTX packets arrive on the RTX
  SSRC; map them to the media track via `apt` and keep the RTX SSRC for NACK/RTX.

### 4.3 Egress and rewriting

The Go `MultiplexTrack.WriteRTP` keeps the publisher SSRC and rewrites only the payload
type per subscriber (`multiplextrack.go:78-94`). The C# design reproduces that:

- One `SfuSubscription` per `(subscriber, publisherTrack)`.
- Each subscription has the subscriber's negotiated `PayloadType` (and optionally
  `RtxPayloadType`), a per-subscription sequence-number space for RTX only, and a reference
  to the subscriber's `MediaStream` for that media kind.
- Forwarded RTP header: SSRC = publisher SSRC, PT = subscriber PT, sequence number and
  timestamp = publisher values (unchanged), marker bit unchanged, header extensions
  preserved (phase 1) or re-mapped by URI (phase 2).
- The media stream's local track SSRC is used only for SDP signaling; it is not the
  forwarded SSRC. This mirrors Go: the answer advertises the master track SSRC, but packets
  carry the publisher SSRC.

**Critical SIPSorcery limitation:** the high-level `RTPSession.SendRtpRaw`
(`RTPSession.cs:3490-3528`) delegates to `MediaStream.SendRtpRaw`, which builds the header
from `LocalTrack.Ssrc` (`MediaStream.cs:951-957`). It cannot preserve an arbitrary publisher
SSRC. The design therefore uses the low-level path:

```csharp
var stream = peer.AudioStream;                 // MediaStream
var secure = stream.GetSecurityContext();      // MediaStream.cs:628
var channel = stream.GetRTPChannel();          // MediaStream.cs:760
var packet = BuildRtpPacket(header, payload);  // RTPPacket.GetBytes()
var buffer = packet;
var res = secure.ProtectRtpPacket(buffer, buffer.Length, out var protectedLength); // SecureContext.cs:20
channel.Send(RTPChannelSocketsEnum.RTP, stream.DestinationEndPoint, buffer[..protectedLength]); // RTPChannel.cs:270
```

Risks of this path: it bypasses SIPSorcery's RTCP sender/receiver bookkeeping and its NACK
resend buffer, so the SFU must maintain its own sequence/SSRC maps and RTCP handling. It is
the only way to keep Go's SSRC-preserving behavior without changing SIPSorcery.

### 4.4 RTCP: PLI, NACK, keyframes

- On subscribe, send a PLI to the publisher (`main.go:307-315`). In C#:
  `RTCPFeedback(senderSsrc, mediaSsrc, PSFBFeedbackTypesEnum.PLI)` and
  `RTPSession.SendRtcpFeedback(mediaType, feedback)` (`RTPSession.cs:3585-3598`;
  enum at `RTCPFeedback.cs:63-80`).
- Inbound PLI/FIR from a subscriber arrives in `OnReceiveReport`
  (`RTPSession.cs:640-655`, raised at `3172`) as an `RTCPCompoundPacket`. Inspect
  `FeedbackMessages`, match `PSFBFeedbackTypesEnum.PLI` (`RTCPFeedback.cs:245`) or FIR
  (`249-263`), map `MediaSSRC` to the `SfuTrack`, and relay a PLI to the publisher. Rate
  limit to one per 500 ms per track.
- NACK: SIPSorcery only auto-resends packets for a **local** track
  (`RTPSession.cs:3114-3122`); `RtpPacketResendBuffer` and `MediaStream.ResendLostPackets`
  are `internal` (`RtpPacketResendBuffer.cs:22`, `MediaStream.cs:1136`). Implement
  `SfuResendBuffer` (ring of recent packets per publisher) and answer generic NACK
  (`RTCPFeedback.LostSequenceNumbers`, `RTCPFeedback.cs:132-136`).
- RTX (implemented): if the subscriber negotiated RTX, `SfuSubscription.SendRtxAsync` wraps the
  cached original in the RTX PT and the peer's RTX SSRC with a 2-byte OSN; otherwise it resends
  the original packet unchanged. A miss in every buffer sends a NACK upstream and a PLI.
  Publisher RTX ingress is depacketised by OSN when the original is still buffered. Go does
  neither (no NACK interceptor), so this is a Tier 2 improvement, not a parity requirement.
- Keyframe request op: the adapter's `keyframe` op (`PionSignalingAdapter.cs:201-208`)
  should send a PLI to the publisher, not a new SDP.

### 4.5 Simulcast and layers

Baseline (before the 2026-12-10 implementation): single encoding. The Go SFU has one SSRC per
published track and no RID/layer selection; `spacebar-webrtc-types` has a `VideoStream` shape
(`type, rid, ssrc, active, quality, rtx_ssrc, max_bitrate, max_framerate, max_resolution`,
`index.d.ts:35-45`) but the Pion adapter only relays it.

Later: parse `a=rid`/`a=simulcast` from the offer. SIPSorcery stores them as extra attributes
(`SDP.cs:530`, `1114-1124`), so the SFU can read them from `SDPMediaAnnouncement` extras and
build one layer per RID/SSRC. Layer selection needs an IPC extension (`setPreferredLayers`
is not in the current protocol); until then, select by bitrate or keep the highest layer.
Mediasoup's model is the reference: encodings with `rid` in `RtpParameters`, scalability
modes parsed by `scalabilityModes.ts:1-27`, and `Consumer.setPreferredLayers`
(`Consumer.ts:643-695`).

**Implemented (2026-12-10).** `SdpOfferInfo` carries the RID/repaired-RID extmap ids,
`a=simulcast:send` RIDs and `a=ssrc-group:SIM` SSRCs. `SfuTrack` holds a list of
`SfuLayer`s (RID, SSRC, quality rank, own resend buffer, last-keyframe cache) and
`SfuSubscription` selects one (default highest). `subscribe` accepts optional `rid` or
`quality`; subscribing again with one switches layers, flushes the cached keyframe and sends
a PLI. `SfuRtpForwarder` drops packets from non-selected layers while preserving the
selected layer's SSRC/sequence/timestamp. Sequence translation across a switch is optional
(`SfuOptions.TranslateSequenceNumbers`). The answer is post-processed as text because
SIPSorcery cannot represent these attributes. Limitations: SSRC-only simulcast relies on SIM
order, and a per-peer RTX SSRC is shared by all publishers on the m-line (OSN disambiguates).

### 4.6 Jitter and pacing

- No jitter buffer: forward packets as they arrive, like Go. A small per-subscriber queue
  absorbs bursts.
- No pacer exists in SIPSorcery. Add `SfuPacer` (token bucket per subscription, e.g. 2.5 Mbps
  video / 64 kbps audio) and drop or coarsen when the bucket is empty. TWCC feedback can
  drive the target rate; SIPSorcery has `RTCPTWCCFeedback` and a `TWCCBitrateController`, but
  the SFU must wire them.
- Backpressure policy: bounded `Channel<RTPPacket>` per subscription (e.g. 256 packets);
  drop oldest video packets first, never drop audio, and never block the publisher's receive
  loop.

---

## 5. C# class design: `Spacebar.Sfu`

Project: `Server/Spacebar.Sfu/Spacebar.Sfu.csproj`, `net11.0`, root namespace
`Spacebar.Server`, references `SIPSorcery` (NuGet or project reference) and shares the
existing `Spacebar.API/Util/Pion` wire types (or a small `Spacebar.Sfu.Protocol` project so
both sides can reference the same DTOs without a circular dependency).

```
Spacebar.Sfu/
  Program.cs                         // standalone host
  SfuOptions.cs
  SfuServiceCollectionExtensions.cs  // AddSpacebarSfu
  SfuHostedService.cs
  Ipc/
    SfuIpcServer.cs                  // Unix socket + Windows named pipe
    SfuIpcConnection.cs              // framing, correlation, dispatch
    SfuIpcProtocol.cs                // DTOs, JSON source-gen context
  Core/
    SfuEngine.cs                     // op dispatch, peer/room registries
    SfuRoom.cs
    SfuPeer.cs
    SfuTrack.cs
    SfuSubscription.cs
    SfuTrackBinding.cs
    SfuAudioLevelObserver.cs
  Media/
    SipsorceryMedia.cs               // PC factory, SDP normalisation/answer
    SipsorceryPeerConnection.cs      // wraps RTCPeerConnection + streams
    SfuRtpForwarder.cs               // fan-out loop
    SfuRtcpHandler.cs                // PLI/FIR/NACK/RTCP
    SfuPacer.cs
    SfuResendBuffer.cs
    SfuUdpMux.cs                     // target: shared-port demux (needs SIPSorcery work)
  Native/
    SfuNativeTransport.cs            // optional `native` op (UDP/SRTP key)
```

### 5.1 Core classes

| Class | Kind | Responsibility | Key members |
| --- | --- | --- | --- |
| `SfuOptions` | record | Operator config; mirrors `PionRegistration` keys plus native SFU keys | `Provider`, `Enabled`, `PublicIp`, `Port`, `PortMin`, `PortMax`, `IpcTransport`, `IpcPath`, `RequestTimeoutMs`, `CertificatePath`, `CertificatePassword`, `WorkerCount`, `MaxFrameBytes`, `EnableTwcc`, `EnableNack`, `EnableSimulcast` |
| `SfuIpcServer` | `BackgroundService` | Owns the listening endpoint and accept loop; one active connection by default | `StartAsync`, `ExecuteAsync`, `Endpoint`, `ActiveConnection`, `MaxFrameBytes` |
| `SfuIpcConnection` | sealed | Length-prefixed JSON read/write, pending-request map, ping/pong, error replies | `ReadLoopAsync`, `SendResponseAsync`, `DispatchAsync`, `WriteAsync` |
| `SfuEngine` | sealed, `IAsyncDisposable` | Op dispatch and global peer registry; implements the IPC superset | `JoinAsync`, `OfferAsync`, `PublishAsync`, `StopPublishAsync`, `SubscribeAsync`, `UnsubscribeAsync`, `ModerateAsync`, `UseNativeTransportAsync`, `RequestKeyframeAsync`, `LeaveAsync` |
| `SfuRoom` | sealed | Room type and membership; enforces one guild/DM voice room per user, many stream rooms | `Id`, `Type`, `Peers`, `JoinAsync`, `LeaveAsync`, `ApplyModerationAsync`, `GetClients` |
| `SfuPeer` | sealed | One participant's `RTCPeerConnection`, published tracks, master send tracks, subscription maps | `UniqueId`, `UserId`, `RoomId`, `Connection`, `IncomingSsrcs`, `OutgoingSsrcs`, `PublishedTracks`, `Subscriptions`, `Connected`, `WhenConnectedAsync` |
| `SfuTrack` | sealed | One publisher media track (audio/video/RTX) | `Id`, `Publisher`, `Kind`, `SourceSsrc`, `RtxSsrc`, `Codec`, `Subscribers`, `Paused`, `WriteRtp` |
| `SfuSubscription` | sealed | One subscriber's view of one `SfuTrack` | `Subscriber`, `Track`, `PayloadType`, `RtxPayloadType`, `Paused`, `SendRtp`, `RequestKeyFrame` |
| `SfuTrackBinding` | struct | Per-subscriber PT/SSRC/stream binding, the analogue of Go's `trackBinding` (`multiplextrack.go:11-14`) | `PayloadType`, `RtxPayloadType`, `MediaStream`, `SequenceNumber` (RTX only) |
| `SipsorceryMedia` | sealed | Creates/normalises `RTCPeerConnection`s, owns certificates and SDP answer rewriting | `CreatePeerConnection`, `CreateAnswerAsync`, `AddMasterTrack`, `SendRawRtp`, `SendRtcpFeedback` |
| `SipsorceryPeerConnection` | sealed | Thin wrapper over `RTCPeerConnection` exposing streams, RTCP events and ICE state | `PeerConnection`, `AudioStream`, `VideoStream`, `OnRtp`, `OnRtcp`, `AddIceCandidate` |
| `SfuRtpForwarder` | sealed | Fan-out loop, rewrites PT, applies pacing and backpressure | `RunAsync`, `FanOut`, `Enqueue` |
| `SfuRtcpHandler` | sealed | PLI/FIR relay, NACK/RTX, receiver reports | `OnRtcpAsync`, `RequestKeyframe`, `HandleNack` |
| `SfuPacer` | sealed | Token bucket per subscription | `TryConsume`, `PumpAsync` |
| `SfuResendBuffer` | sealed | Bounded per-publisher packet cache for NACK | `Add`, `TryGet`, `Capacity` |
| `SfuAudioLevelObserver` | sealed | Computes per-publisher audio level for the SPEAKING opcode | `OnRtp`, `Levels`, `Silence` |
| `SfuUdpMux` | sealed (target) | Shared UDP socket and demux by ICE ufrag / remote tuple; enables Go's single-port model | `Bind`, `Register`, `Unregister`, `DemuxAsync` |

### 5.2 Public surface sketch

```csharp
namespace Spacebar.Server;

public sealed record SfuOptions
{
    public string Provider { get; init; } = "pion";      // "pion" | "native"
    public bool Enabled { get; init; }
    public string PublicIp { get; init; } = "";
    public int Port { get; init; } = 5000;              // legacy Pion / mux port
    public int PortMin { get; init; } = 50000;
    public int PortMax { get; init; } = 50100;
    public PionIpcTransport IpcTransport { get; init; } = PionIpcEndpoint.Default.Transport;
    public string IpcPath { get; init; } = PionIpcEndpoint.Default.Path;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public string? CertificatePath { get; init; }
    public string? CertificatePassword { get; init; }
    public int WorkerCount { get; init; } = 4;
    public int MaxFrameBytes { get; init; } = 10 * 1024 * 1024;
    public bool EnableTwcc { get; init; } = true;
    public bool EnableNack { get; init; } = true;
    public bool EnableSimulcast { get; init; } = false;
}

public static class SfuServiceCollectionExtensions
{
    public static IServiceCollection AddSpacebarSfu(this IServiceCollection services, IConfiguration configuration);
}
```

`WorkerCount` is **not** a process count: SIPSorcery runs in-process. It controls the
forwarding concurrency (per-room or per-worker task shards) and the thread-pool hints, not
separate SFU processes.

### 5.3 IPC server details

`SfuIpcServer` must accept both transports:

- Unix: `new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)`,
  `Bind(new UnixDomainSocketEndPoint(path))`, delete a stale path first (as Go does,
  `ipc.go:49`).
- Windows: `NamedPipeServerStream(pipeName, PipeDirection.InOut, maxNumberOfServerInstances: 1,
  PipeTransmissionMode.Byte, PipeOptions.Asynchronous)`.

`SfuIpcConnection` uses `System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian` for the
length, `ArrayPool<byte>` for bodies, and `System.Text.Json` source generation
(`SfuIpcJsonContext`) with camelCase. Writes are serialized with a `SemaphoreSlim` to avoid
interleaving (Go's `IpcConnection.mu`, `ipc.go:17`). A frame larger than `MaxFrameBytes`
closes the connection; malformed JSON is logged and skipped.

### 5.4 Lifecycle sequence (offer)

1. Adapter sends `join{clientId}`. `SfuEngine` creates `SfuPeer`, `SipsorceryMedia`
   creates the `RTCPeerConnection`, adds master audio/video tracks, and replies `joined`.
2. Adapter sends `offer{clientId,sdp}`. `SipsorceryMedia` normalises the offer, calls
   `setRemoteDescription`, `createAnswer`, `setLocalDescription`, waits for ICE gathering,
   post-processes candidates/public IP, and replies `answer{sdp}`.
3. ICE/DTLS complete. SIPSorcery raises `onconnectionstatechange(connected)`; `SfuEngine`
   sends the unsolicited `connected{clientId}` response.
4. Adapter sends `publish{trackType}`. `SfuEngine` records intent and ensures a receive
   direction. On the first RTP packet, `SfuTrack` is created and registered.
5. Adapter sends `subscribe{clientId,publisherId,trackType}`. `SfuEngine` waits for the
   track, creates `SfuSubscription`, sends a PLI to the publisher, and replies
   `subscribed{ssrc}`.
6. RTP flows through `SfuRtpForwarder`; RTCP flows through `SfuRtcpHandler`.
7. `leave` or socket close tears down subscriptions, tracks and the peer connection.

---

## 6. Integration plan

### 6.1 Configuration

| Key | Default | Meaning |
| --- | --- | --- |
| `Spacebar:Voice:Sfu:Provider` | `pion` | `pion` = existing Go SFU; `sipsorcery` = `Spacebar.Sfu`. Keep `pion` as the default until parity. |
| `Spacebar:Voice:Sfu:Enabled` | `false` | Existing switch; must be `true` to register either provider (`PionRegistration.cs:19-20`). |
| `Spacebar:Voice:Sfu:PublicIp` | required | Advertised IPv4 address; same value the Go binary gets via `-ip` (`main.go:484-492`). |
| `Spacebar:Voice:Sfu:Port` | required for Pion; `PortMin` for sipsorcery | Go SFU UDP port / the adapter's compact-answer port hint. |
| `Spacebar:Voice:Sfu:Sipsorcery:PortMin` / `PortMax` | `50000` / `50100` (or top-level `PortMin`/`PortMax`) | Native SIPSorcery UDP range passed as `--port-min`/`--port-max`. |
| `Spacebar:Voice:Sfu:IpcTransport` | platform default | `UnixSocket` or `WindowsNamedPipe` (`PionRegistration.cs:63-75`). |
| `Spacebar:Voice:Sfu:IpcPath` | platform default | Socket path or pipe name. |
| `Spacebar:Voice:Sfu:RequestTimeoutMs` | `5000` | IPC request timeout (`PionRegistration.cs:28`). |
| `Spacebar:Voice:Sfu:BinaryPath` | unset | Optional process supervision of the Go binary (`PionSfuProcess.cs`). |
| `Spacebar:Voice:Sfu:Sipsorcery:BinaryPath` | unset | Optional process supervision of `Spacebar.Sfu` (`SipsorcerySfuProcess.cs`); when unset, run it yourself against the same IPC endpoint. |
| `Spacebar:Voice:Sfu:Sipsorcery:CertificatePath` / `CertificatePassword` (fallback: top-level) | generated self-signed | Native DTLS certificate, passed as `--cert`/`--cert-password` and loaded into `RTCConfiguration.certificates2`. |
| `Spacebar:Voice:Sfu:WorkerCount` | `4` | Native forwarding concurrency, not process count. |
| `Spacebar:Voice:Sfu:EnableTwcc` / `EnableNack` / `EnableSimulcast` | `true` / `true` / `false` | Native feature gates. |

### 6.2 Standalone

Run `Spacebar.Sfu` as its own process (Windows service, systemd unit or container). The IPC
endpoint is `--ipc <unix-socket>` (or `--pipe <name>` on Windows):

```
dotnet Spacebar.Sfu.dll \
  --ipc /tmp/sfu-ipc.sock \
  --public-ip 203.0.113.10 --port-min 50000 --port-max 50100 \
  --cert /etc/spacebar/sfu.pfx --cert-password secret
```

Then point the API at it. `PionIpcClient` and `PionSignalingAdapter` are unchanged; only
the process serving the endpoint differs:

```json
"Spacebar": { "Voice": { "Sfu": {
  "Enabled": true,
  "Provider": "sipsorcery",
  "PublicIp": "203.0.113.10",
  "IpcTransport": "UnixSocket",
  "IpcPath": "/tmp/sfu-ipc.sock",
  "Sipsorcery": { "PortMin": 50000, "PortMax": 50100 }
} } }
```

Alternatively set `Spacebar:Voice:Sfu:Sipsorcery:BinaryPath` to the `Spacebar.Sfu`
executable: the host then starts and supervises it (bounded restart) with those same flags.
This is the recommended first deployment because it isolates crashes and lets the SFU run on
a media host while the API stays elsewhere.

### 6.3 In-process

Not implemented in the current tree: `SfuIpcServer` lives in the `Spacebar.Sfu` executable, so run it as a separate process (§6.2). The sketch below is the target.

```csharp
builder.Services.AddSpacebarPionSfu(builder.Configuration); // existing adapter
builder.Services.AddSpacebarSfu(builder.Configuration);     // new IPC server
```

`SfuIpcServer` starts before `PionIpcClient` connects (the client already retries with
backoff, `PionIpcClient.cs:185-213`). The endpoint is a local Unix socket or named pipe.
In-process saves a hop and is easiest on Windows (named pipes work in C#, unlike the Go
listener). It is less isolated: an SFU crash takes the API down unless the SFU is hosted in a
separate process.

### 6.4 Keeping `VoiceEndpoint` and DAVE unchanged

`VoiceEndpoint` talks to `PionSignalingAdapter`, never to the SFU directly
(`VoiceEndpoint.cs:166`, `424-431`, `528-531`, `612-626`). DAVE stays a host-side MLS group
keyed by `PionClient.RoomId`; the SFU relays encrypted payloads and never sees DAVE keys
(`VoiceEndpoint.cs:372-374`, `578`). The only SFU-visible effect of moderation is the
`moderate` IPC op (`VoiceEndpoint.cs:465-476`).

One DAVE risk to validate: the SFU rewrites the RTP payload type per subscriber
(`multiplextrack.go:84-89`). If DAVE authenticates the RTP header as associated data, a PT
rewrite could break decryption. Keep SSRC, sequence number, timestamp and marker bit
unchanged (as Go does), and test with libdave before claiming DAVE + SFU works.

### 6.5 Cutover

1. Land `Spacebar.Sfu` behind `Provider=sipsorcery` and `Enabled=false`.
2. Run Tier 1 IPC contracts against both providers.
3. Run Tier 2 aiortc audio/video against both.
4. Flip the default only after a full parity report; keep `Provider=pion` as a one-line
   rollback.

---

## 7. Test plan

### 7.1 Tier 0: unit

- Framing: split/merged TCP reads, 0-length body, exactly 10 MiB, 10 MiB + 1 (must close),
  partial header, partial body.
- JSON: unknown fields, absent booleans, `ssrc:0`, invalid UTF-8, malformed JSON (skip).
- Correlation: response with matching id, unknown id, duplicate id, timeout, cancellation,
  concurrent requests, concurrent writes.
- Core maps: SSRC → track, `(publisher, type)` → subscription, PT rewrite per subscriber,
  duplicate subscribe, unsubscribe unknown.
- Resend buffer: wrap-around, capacity eviction, age eviction, NACK bitmask.

### 7.2 Tier 1: IPC harness (no media)

Reuse `Spacebar.Pion.Verify` as the client harness and run it against `SfuIpcServer`:

| Case | Expected |
| --- | --- |
| connect / reconnect | server accepts one, cleans peers on disconnect, accepts the next |
| `ping` | response id echo, `payload.type=pong` |
| `join` twice | second gets duplicate-join error |
| `join` then `leave` | `left`, peer gone |
| `offer` without join | "client not found" error |
| `offer` with valid SDP | answer contains ICE ufrag/pwd, DTLS fingerprint, candidate/public IP |
| `publish` audio/video | no success response; subsequent state visible |
| `subscribe` before publisher track | timeout error after 5 s |
| `subscribe` after fake track | `subscribed` with SSRC |
| `unsubscribe` twice | second error |
| `moderate` / `native` / `keyframe` | C# extension ops accepted; document that Go would reject them |
| oversized frame | connection closed |
| malformed JSON | connection stays open |

The harness must also run the reverse direction: real `PionIpcClient` against a fake IPC
server that replays recorded Go frames, to prove wire compatibility byte-for-byte
(including the `connected` unsolicited frame and error payload echo).

### 7.3 Tier 2: real media (aiortc)

Extend `Spacebar.API/Util/Pion/tests/interop_audio.py`:

- 2 peers: each publishes a distinct tone, subscribes to the other, FFT peak check.
- 3 peers: each subscribes to both others; verify no cross-talk and per-SSRC demux.
- Video: H264 test pattern; verify frames arrive; force a PLI by dropping a keyframe and
  assert a new keyframe arrives within 2 s.
- Subscribe/unsubscribe: unsubscribe stops packets within 1 s; resubscribe resumes.
- Pause/resume: publish paused, no packets; resume, packets.
- Reconnect: kill the SFU, restart, client rejoins, media resumes.
- Moderation: `blockAudio` stops audio forwarding; `blockVideo` stops video; `deaf`
  stops audio to that subscriber only.

Tier 2 must use loopback or a deterministic lab network. The current README records a
2026-12-09 aiortc run where STUN was unanswered and ICE failed (`Pion/README.md:108-110`);
the native SFU design must not treat that as a pass. Require ICE connected + DTLS connected
+ decoded media before marking green.

### 7.4 Tier 3: Go parity comparison

Run the same scenario script against:

- Go `pion-sfu` (Tier 1 IPC + Tier 2 media), and
- `Spacebar.Sfu` (same script).

Compare an event trace: `joined`, `answer` SDP fields (ICE ufrag/pwd/fingerprint/candidate
count), `connected`, `subscribed` SSRC, RTP packet counts per SSRC, PLI counts, and final
`left`. Differences must be listed in the findings with a reason.

### 7.5 Tier 4: load and soak

- 10 peers × 3 tracks × 30 min, 1% simulated loss, measure CPU, GC, memory, end-to-end
  latency, and dropped packets per subscription.
- Port-range exhaustion: verify a clean error when all ports are used.
- IPC reconnect storm: 100 cycles, no leaked peers or sockets.

### 7.6 Acceptance criteria for `Provider=native`

- All Tier 0/1 contracts pass.
- Tier 2 audio 3-peer and H264 video pass on Chrome and Firefox.
- No regression in `Spacebar.API/Util/Pion` adapter tests.
- Port range documented; single-port mode either works via `SfuUdpMux` or is explicitly
  marked unsupported.
- DAVE + SFU combination tested or explicitly listed as unverified.

---

## 8. Contract mapping: `SignalingDelegate` / `WebRtcClient`

Source: `spacebar-webrtc-types/index.d.ts` (`d6d667c`).

### 8.1 `SignalingDelegate` (`index.d.ts:66-89`)

| Contract member | C# SFU design | Where the Pion IPC differs |
| --- | --- | --- |
| `start(public_ip, portMin, portMax)` (`67-71`) | `SfuOptions.PublicIp/PortMin/PortMax`; `SfuIpcServer.StartAsync` + `SipsorceryMedia.Initialize` | No `start` op on the wire. Go gets `-ip/-port` process args (`main.go:484-492`); the adapter gets config (`PionRegistration.cs:19-31`). |
| `stop()` (`72`) | `SfuHostedService.StopAsync`: close rooms/peers, then the IPC listener | Go handles SIGINT/SIGTERM and removes the socket (`main.go:587-598`). |
| `join<T>(roomId, userId, ws, type)` (`73-78`) | `SfuEngine.JoinAsync` → `SfuRoom.JoinAsync` → `SfuPeer`; `ws` stays in the API host | IPC `join` carries only `clientId` (`ipc.go:118-125`). Room, user and type are adapter-side (`PionSignalingDelegate.ts:82-93`). |
| `onOffer<T>(client, offer, codecs)` (`79-83`) | `SfuEngine.OfferAsync` → `SipsorceryMedia.CreateAnswerAsync`; returns `{sdp, selectedVideoCodec}` | IPC `offer` carries only `clientId` + `sdp` (`ipc.go:141-142`). `codecs` is used adapter-side to normalise the offer (`PionSignalingDelegate.ts:112-231`). |
| `onClientClose<T>(client)` (`84`) | `SfuEngine.LeaveAsync` → `SfuRoom.LeaveAsync` + IPC `leave` | IPC `leave` (`ipc.go:126-133`); cleanup `main.go:448-480`. |
| `updateSDP(offer)` (`85`) | Optional `SfuEngine.RenegotiateAsync`; not required for parity | Upstream throws "not implemented" (`PionSignalingDelegate.ts:270-272`; `MediasoupSignalingDelegate.ts:187-189`). |
| `getClientsForRtcServer<T>(rtcServerId)` (`86`) | `SfuRoom.Peers` snapshot | Adapter-only (`PionSignalingDelegate.ts:274-280`); no IPC. |
| `get ip()` (`87`) | `SfuOptions.PublicIp` | Adapter field (`PionSignalingAdapter.cs:83-84`); Go `-ip`. |
| `get port()` (`88`) | `SfuOptions.Port` (mux) or `PortMin` | Adapter field (`PionSignalingAdapter.cs:84`); Go `-port`. |

### 8.2 `WebRtcClient` (`index.d.ts:13-33`)

| Contract member | C# SFU design | Where the Pion IPC differs |
| --- | --- | --- |
| `websocket: T` (`14`) | Host-owned; not in the SFU | `PionWebRtcClient` has no websocket field (`PionWebRtcClient.ts:7`); the adapter holds it. |
| `user_id` (`15`) | `SfuPeer.UserId` (optional; IPC knows only `clientId`) | Adapter owns the mapping (`PionWebRtcClient.ts:25`). |
| `voiceRoomId` (`16`) | `SfuPeer.RoomId` (optional; implicit room in IPC mode) | Adapter owns it (`PionWebRtcClient.ts:26`). |
| `webrtcConnected` (`17`) | `SfuPeer.Connected`, set by the `connected` frame | `IpcClient.ts:127-135`; `main.go:116-128`. |
| `emitter` with `connected` (`18`, `3-11`) | `PionIpcClient.ClientConnected` event + `SfuPeer.WhenConnectedAsync` | Same event path. |
| `videoStream?: VideoStream` (`19`, `35-45`) | `SfuTrack.VideoStream` (layer metadata) | Initial single layer; mediasoup maps encodings. |
| `initIncomingSSRCs(ssrcs)` (`20`) | `SfuPeer.IncomingSsrcs = ssrcs` | Adapter records it on the client (`PionWebRtcClient.ts:37-39`); `VoiceEndpoint` seeds the audio SSRC (`VoiceEndpoint.cs:455-456`). |
| `getIncomingStreamSSRCs()` (`21`) | `SfuPeer.IncomingSsrcs` | `PionWebRtcClient.ts:41-43`. |
| `getOutgoingStreamSSRCsForUser(user_id)` (`22`) | `SfuPeer.OutgoingSsrcs[userId]` | `PionWebRtcClient.ts:45-47`. |
| `isProducingAudio()` (`23`) | `SfuPeer.PublishedTracks.Audio != null` | `PionWebRtcClient.ts:49-51`. |
| `isProducingVideo()` (`24`) | `SfuPeer.PublishedTracks.Video != null` | `PionWebRtcClient.ts:53-55`. |
| `publishTrack(type, ssrc)` (`25`) | `SfuEngine.PublishAsync`; record SSRCs, ensure receive direction; `SfuTrack` appears on first RTP | IPC `publish` has `trackType` and optional `ssrc` (`ipc.go:143-144`; adapter adds ssrc/rtxSsrc, `PionSignalingAdapter.cs:168-178`). |
| `stopPublishingTrack(type)` (`26`) | `SfuEngine.StopPublishAsync`; mark track paused and clear SSRCs | IPC `stop-publish` (`ipc.go:145-146`). |
| `subscribeToTrack(user_id, type)` (`27-30`) | `SfuEngine.SubscribeAsync` → IPC `subscribe`; create `SfuSubscription`; PLI to publisher | `ipc.go:147-148`; `main.go:262-324`. |
| `unSubscribeFromTrack(user_id, type)` (`31`) | `SfuEngine.UnsubscribeAsync` → IPC `unsubscribe`; remove subscription | `ipc.go:149-150`. |
| `isSubscribedToTrack(user_id, type)` (`32`) | `SfuPeer.Subscriptions.ContainsKey((userId, type))` | `PionWebRtcClient.ts:127-132`. |

### 8.3 Supporting shapes

| Shape | Fields | C# SFU mapping |
| --- | --- | --- |
| `VideoStream` (`index.d.ts:35-45`) | `type`, `rid`, `ssrc`, `active`, `quality`, `rtx_ssrc`, `max_bitrate`, `max_framerate`, `max_resolution` | `SfuTrack.Kind`, `Rid`, `SourceSsrc`, `Enabled`, `Quality`, `RtxSsrc`, `LayerLimits` |
| `SSRCs` (`47-51`) | `audio_ssrc`, `video_ssrc`, `rtx_ssrc` | `SfuSsrcs(Audio, Video, Rtx)` on `SfuPeer.IncomingSsrcs` / `OutgoingSsrcs` |
| `RtpHeader` (`53-56`) | `uri`, `id` | `SfuHeaderExtension(Uri, Id)`; re-map by URI per subscriber in phase 2 |
| `Codec` (`58-64`) | `name` (`opus`/`VP8`/`VP9`/`H264`), `type`, `priority`, `payload_type`, `rtx_payload_type` | `SfuCodec(Name, Kind, Preference, PayloadType, RtxPayloadType)` |

Note the naming mismatch the C# SFU must absorb: `WebRtcClient.publishTrack` means "I am
sending media to the SFU", while `SignalingDelegate.join` means "register this participant".
The IPC calls them `publish` and `join`; mediasoup calls the same things `produce` and
`consume`.

---

## 9. Mediasoup-fork semantics the C# SFU must reproduce

Source: `spacebarchat/mediasoup-fork` `sc-dev` (`926465b`), `node/src/*.ts`.

| Behavior | Mediasoup evidence | C# SFU requirement | Priority |
| --- | --- | --- | --- |
| Per-peer WebRTC transport with ICE-lite controlled role, ICE parameters/candidates and DTLS parameters | `Router.createWebRtcTransport` `Router.ts:445-540`; `WebRtcTransport.iceRole` `WebRtcTransport.ts:313-315`; `iceParameters` `320-322`; `iceCandidates` `327-329`; `dtlsParameters` `348-350` | `SfuPeer` + `SipsorceryMedia` must expose ICE ufrag/pwd, candidate set, DTLS fingerprint/role. SIPSorcery is not a lite agent; advertise `a=ice-lite` and force controlled role. | P0 |
| Transport connect: remote DTLS fingerprint + role | `WebRtcTransport.connect` `WebRtcTransport.ts:493-520` | `setRemoteDescription` then force DTLS passive/active as the offer dictates. | P0 |
| Produce: validate RTP parameters, map codecs/encodings, create Producer | `Transport.produce` `Transport.ts:730-853`; `ortc.validateRtpParameters` `ortc.ts:80-...`; mapping `309-380` | On first RTP, validate PT/SSRC against the negotiated SDP, create `SfuTrack`, keep codec and RTX association. | P0 |
| Consume per subscriber: build consumer RTP parameters, assign MID, remap PT/header extensions | `Transport.consume` `Transport.ts:860-1010`; `ortc.getConsumerRtpParameters` `ortc.ts:555-650` | One `SfuSubscription` per subscriber/track; rewrite PT and header-extension ids per subscriber. | P0 |
| Codec compatibility check before consuming | `Router.canConsume` `Router.ts:1519-1550`; `ortc.canConsume` `ortc.ts:519-546` | Reject subscribe if the subscriber's codecs cannot consume the publisher track. | P0 |
| SSRC/PT mapping between producer and consumers | `ortc.getProducerRtpParametersMapping` `ortc.ts:309-380`; `getConsumableRtpParameters` `414-513`; consumer mapping `555-650` | Keep publisher SSRC for Go parity; maintain per-subscriber PT map. If mediasoup parity is preferred later, assign per-consumer SSRCs instead (this changes the adapter's `subscribed.ssrc` semantics). | P0 |
| Simulcast: encodings with RID, scalability modes, preferred layers | `scalabilityModes.ts:1-27`; `Consumer.setPreferredLayers` `Consumer.ts:643-695`; producer encodings `Transport.ts:730-853` | Phase 2: parse `a=rid`/`a=simulcast`, create one track per layer, select layer per subscriber. SIPSorcery does not model these attributes (`SDP.cs:530`, `1114-1124`). | P2 |
| PLI/NACK: keyframe request and negotiated RTCP feedback | `Consumer.requestKeyFrame` `Consumer.ts:741-750`; feedback filtering `ortc.ts:597-599` | `SfuRtcpHandler` must relay PLI/FIR to the publisher and answer NACK from `SfuResendBuffer`; RTX if negotiated. | P1 |
| Pause/resume producer and consumer | `Producer.pause/resume` `Producer.ts:425-466`; `Consumer.pause/resume` `Consumer.ts:597-638` | `SfuTrack.Paused`, `SfuSubscription.Paused`; stop forwarding without tearing down the track. | P1 |
| Audio-level observer for speaking detection | `Router.createAudioLevelObserver` `Router.ts:1443-1513`; `AudioLevelObserver.ts:101-155` | `SfuAudioLevelObserver` computes per-publisher level and emits volumes/silence for the SPEAKING opcode. | P1 |
| Shared WebRTC server sockets (single UDP/TCP port, ICE ufrag demux) | `WebRtcServer.ts:46-53` (dump: udpSockets, tcpServers, localIceUsernameFragments, tupleHashes), `288-303` | `SfuUdpMux` target: one socket, demux by ICE ufrag and remote tuple. SIPSorcery has no cross-PC mux. | P2 (blocker for single-port parity) |
| RTCP CNAME and reduced-size RTCP | `ortc.ts:508-511` (`rtcp: {cname, reducedSize:true}`) | Configure `RTPSession`/`RTCP` to use reduced-size RTCP and a stable CNAME per peer. | P1 |

Mediasoup's model is **per-consumer**: each subscriber gets its own consumer RTP parameters
and SSRC mapping. The Go Pion SFU does the opposite: it keeps the publisher SSRC and shares
one master track per media kind. For this project the adapter's `subscribed.ssrc` and
`getOutgoingStreamSSRCsForUser` contract (`index.d.ts:22`, `47-51`) assumes the Go behavior,
so the C# SFU should preserve publisher SSRCs in phase 1 and document any later switch to
per-consumer SSRCs as a contract change.

---

## 10. Risks and unknowns

| # | Risk | Exact SIPSorcery API / evidence | Impact | Mitigation | Status |
| --- | --- | --- | --- | --- | --- |
| 1 | No true ICE-lite agent | `SDP.IceImplementation` (`SDP.cs:169`, `582-586`); `RTCPeerConnection.SetInitialIceRole` (`RTCPeerConnection.cs:1038`, `1146-1157`); `RtpIceChannel.SendConnectivityCheck` (`RtpIceChannel.cs:1676-1682`, `1888-1938`) | Interop may work but is not RFC 8445 lite; a strict remote agent could reject our checks | Advertise `a=ice-lite`, force `RtpIceChannel.IsController=false`, test Chrome/Firefox; upstream an ICE-lite mode if needed | **Blocker for strict parity**; expected to work in practice |
| 2 | No shared UDP mux across peer connections | `RTCPeerConnection` ctor `RTCPeerConnection.cs:561-562`; `RTPSession.CreateRtpChannel` `RTPSession.cs:2580-2609`; `PortRange` `PortRange.cs:34` | Go uses one port for all peers; SIPSorcery needs one port per peer, so the adapter's fixed `Port` answer (`PionSignalingAdapter.cs:398-405`) is wrong for all but one peer | MVP: port range + adapter preferring the real `a=candidate` (`PionSignalingAdapter.cs:382-388`) or a 2-line adapter change to use the candidate port in the compact template. Target: `SfuUdpMux` / upstream shared-socket support | **Blocker for single-port parity** |
| 3 | High-level send cannot preserve publisher SSRC | `RTPSession.SendRtpRaw` (`RTPSession.cs:3490-3528`) → `MediaStream.SendRtpRaw` (`MediaStream.cs:875-893`) → `CreateSendHeader` uses `LocalTrack.Ssrc` (`MediaStream.cs:951-957`) | Go's multiplexing trick cannot be reproduced with the public send API | Low-level path: `MediaStream.GetRTPChannel()` (`MediaStream.cs:760`), `GetSecurityContext()` (`628`), `SecureContext.ProtectRtpPacket` (`SecureContext.cs:20`), `RTPChannel.Send` (`RTPChannel.cs:270`) | Mitigable; needs careful RTCP bookkeeping |
| 4 | Inbound PLI/FIR has no dedicated event | `RTPSession.OnReceiveReport` (`RTPSession.cs:640`, raised `3172`); `PSFBFeedbackTypesEnum.PLI` (`RTCPFeedback.cs:66`) | Subscriber keyframe requests would be dropped | Parse `RTCPCompoundPacket.FeedbackMessages` in `OnReceiveReport`; rate-limit and relay PLI to publisher | Mitigable |
| 5 | NACK/RTX machinery is internal or absent | NACK auto-resend only for local tracks (`RTPSession.cs:3114-3122`); `RtpPacketResendBuffer` is `internal` (`RtpPacketResendBuffer.cs:22`); RTX is parsed (`SDP.cs:1106`) but not retransmitted | Forwarded video cannot recover loss through SIPSorcery's built-in path | Implement `SfuResendBuffer` and RTX wrapping; forward NACK upstream as a fallback | Mitigable |
| 6 | No simulcast/RID model | SDP parser handles a fixed attribute set and stores the rest (`SDP.cs:502-530`, `1114-1124`); no `a=simulcast` / `a=rid` handling found | Cannot do layer selection in phase 1 | Parse extras manually; create per-RID tracks; extend IPC with preferred layers | **Blocker for simulcast**, not for parity (Go has none) |
| 7 | DTLS role must be forced | `IceRole` (`RTCPeerConnection.cs:299`), `NegotiateDtlsRole` (`1172-1199`), `OfferDtlsRole` (`1207`) | Wrong role causes DTLS handshake failure | Rewrite remote offer `a=setup:actpass` → `active` (as Go adapter does, `PionSignalingDelegate.ts:231`) or set the role after `setRemoteDescription` | Mitigable |
| 8 | No NAT 1:1 address rewrite | `RTCPeerConnection.addLocalIceCandidate` (`2188`), `RTPSession.CreateOffer/CreateAnswer(IPAddress)` (`RTPSession.cs:980`, `1028`), `SIPPacketMangler.MangleSDP` (`SIPPacketMangler.cs:49`) | Answer may advertise private IPs behind NAT | Post-process SDP and candidate lines with `PublicIp`; add a public host candidate | Mitigable |
| 9 | No pacer / per-consumer BWE | `RTCPTWCCFeedback` (`RTCPTWCCFeedback.cs`), `TWCCBitrateController` (`core/TWCCBitrateController.cs`) exist, but no send pacer | Bursts can overflow subscriber queues | `SfuPacer` token bucket + bounded channels; wire TWCC later | Mitigable |
| 10 | `WorkerCount` cannot mean processes | SIPSorcery is in-process; no multi-worker native SFU | Misleading config | Document as forwarding concurrency; scale by running multiple `Spacebar.Sfu` processes with separate IPC endpoints only if the adapter is sharded | Design constraint |
| 11 | Header-extension IDs are per-browser and Go forwards them unchanged | `main.go:415-416` (only SSRC rewrite); `MultiplexTrack.WriteRTP` (`multiplextrack.go:78-94`) | Subscriber may misinterpret publisher extension IDs | Phase 2: map extensions by URI per subscription (`RtpHeader` contract, `index.d.ts:53-56`) | Known upstream limitation |
| 12 | DAVE + RTP rewriting | DAVE relays E2EE frames (`VoiceEndpoint.cs:372-374`); SFU rewrites PT (`multiplextrack.go:84-89`) | If DAVE authenticates the RTP header, PT rewrite breaks decryption | Keep SSRC/seq/timestamp/marker unchanged; test with libdave; if needed, per-subscriber PT only when DAVE is off | **Unknown, must test** |
| 13 | IPC op skew (`moderate`/`native`/`keyframe`) | Adapter sends them (`PionSignalingAdapter.cs:180-208`); pinned Go dispatcher has no cases (`ipc.go:140-153`) | A C# SFU must implement them, but there is no Go reference to diff against | Implement from adapter semantics and the `PionIpcPayload` fields (`PionIpcClient.cs:69-89`); write contracts | Known gap |
| 14 | Windows named pipe | Go listener returns an error (`ipc.go:38-45`); C# client/server can use `NamedPipeServerStream` (`PionIpcClient.cs:228-233`) | None for C#; improves Windows support | Native SFU can run on Windows; keep Unix socket for parity | Opportunity |
| 15 | Allocation / GC in the packet path | `RTPPacket` allocates; `GetBytes()` copies; per-packet LINQ in places | Tail latency at scale | `ArrayPool<byte>`, pre-sized buffers, per-subscription channels, no LINQ in the hot path | Mitigable |

### 10.1 Blockers to report up front

- **ICE-lite is not implemented** in `RtpIceChannel`; only SDP parsing and role selection exist.
  The SFU can advertise lite and act controlled, but it may still send checks.
- **Single-port mux is not possible** with the public SIPSorcery API today; a port range
  (and a small adapter/candidate-port accommodation) is required, or an upstream
  `SfuUdpMux`/SIPSorcery change.
- **Simulcast is not possible** without manual RID parsing and an IPC extension; this is
  acceptable for Go parity because Go has no simulcast either.

Everything else (SSRC-preserving egress, PLI relay, NACK buffer, public-IP rewrite, DTLS
role, codec negotiation, moderation) is implementable on top of the current SIPSorcery
surface with the APIs named above.
