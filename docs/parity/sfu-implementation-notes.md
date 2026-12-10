# SFU implementation notes

Comparison of the Spacebar WebRTC backends so the native C# SFU can mirror their
semantics without copying their code. Compiled 2026-12-09 from temporary clones;
nothing here was committed.

## 0. Sources and citation convention

| Short name | Repository | Branch / commit | What it is |
| --- | --- | --- | --- |
| `mediasoup-webrtc` | `spacebarchat/mediasoup-webrtc` | `main` `db9211b1be` | TypeScript `SignalingDelegate` over a mediasoup worker. |
| `mediasoup-fork` | `spacebarchat/mediasoup-fork` | `sc-dev` `926465be79` | The mediasoup Node binding used by `mediasoup-webrtc` (`package.json` dependency). |
| `medooze` | `spacebarchat/medooze-media-server` | `main` `b7da3316f0` | Node native addon around Medooze's C++ `libmediaserver`. This is a media engine, not a Spacebar voice server. |
| `pion-webrtc` | `spacebarchat/pion-webrtc` | `main` `f5ec90bd9a` | TS signaling delegate plus the Go `pion-sfu`. |
| `types` | `spacebarchat/spacebar-webrtc-types` | `main` `d6d667cffd` | The `SignalingDelegate` / `WebRtcClient` contract every backend implements. |
| `spacebar-js` | Spacebar server reference checkout in this workspace (`Spacebar/src/webrtc`) | `fb69198a` | The gateway that drives the delegate and owns the voice opcodes. |
| `spacebar-cs` | `spacebar-cs-snapshot` | local | C# voice gateway, Pion adapter and DAVE broker. |

Citations are `repo:path:line` (or `repo:path:line-line`). `mediasoup-fork` paths are
relative to `node/src/`; `medooze` paths are relative to `lib/`; `pion-webrtc` paths
include `pion-signaling/` or `pion-sfu/`; `spacebar-cs` paths are relative to the
snapshot root.

## 1. The three SFU models

### mediasoup-webrtc

A thin, incomplete reference adapter. `MediasoupSignalingDelegate` starts two
mediasoup workers bound to the configured UDP port range
(`mediasoup-webrtc:src/MediasoupSignalingDelegate.ts:31-58`). Each voice room is a
`VoiceRoom` holding one mediasoup `Router`, assigned round-robin to a worker
(`MediasoupSignalingDelegate.ts:215-244`; `src/VoiceRoom.ts:18-27`). Each client
gets one `WebRtcTransport` when it sends its offer
(`MediasoupSignalingDelegate.ts:130-155`). Publishing creates a `Producer` per
track, and every other participant gets a `Consumer` for that producer
(`src/MediasoupWebRtcClient.ts:113-209`, `261-286`). There is no simulcast
configuration, no SVC, no audio-level observer, no renegotiation, and the README
says video does not currently work (`mediasoup-webrtc:README.md:4`). The SFU
terminates ICE, DTLS and SRTP; the gateway only exchanges SDP and SSRC metadata.

### medooze

A native media engine exposed to Node through SWIG/NAN. `Endpoint` owns one
`RTPBundleTransport`, i.e. one UDP socket and one ICE/DTLS endpoint shared by all
transports (`medooze:lib/Endpoint.ts:123-156`, `144-153`). A `Transport` is one
peer connection's ICE/DTLS/SRTP session (`lib/Transport.ts:158-225`). Incoming
media becomes `IncomingStream` / `IncomingStreamTrack` (publisher side;
`lib/Transport.ts:953-999`), outgoing media becomes `OutgoingStream` /
`OutgoingStreamTrack` (subscriber side; `lib/Transport.ts:705-939`), and an
`OutgoingStreamTrack.attachTo(incomingTrack)` creates a `Transponder` that
forwards and can select simulcast/SVC layers and target bitrate
(`lib/OutgoingStream.ts:123-165`; `lib/OutgoingStreamTrack.ts:394-409`;
`lib/Transponder.ts:317`, `725`, `756`). SDP is negotiated by
`SDPManagerUnified` (`lib/SDPManagerUnified.ts:288-460`).

Medooze has **no room, user or opcode model**. Spacebar wires it in only as the
`WRTC_LIBRARY` package: the gateway loads a `SignalingDelegate` from that package,
and the old medooze adapter is referenced as
`//mediaServer = require('medooze-spacebar-wrtc')`
(`spacebar-js:src/webrtc/util/MediaServer.ts:45-50`). Room bookkeeping,
authentication, SSRC exchange and DAVE all live in the gateway
(`spacebar-js:src/webrtc/opcodes/*.ts`), not in this repository. README lists
Linux, macOS and Raspberry Pi only (`medooze:README.md:7-11`), so it is not a
Windows answer by itself.

### Pion (comparison baseline)

The TS delegate keeps the room/client/SSRC bookkeeping and speaks a length-prefixed
JSON IPC protocol to a Go SFU (`pion-webrtc:pion-signaling/src/IpcClient.ts`).
`join` creates the room entry and sends `join`
(`pion-signaling/src/PionSignalingDelegate.ts:54-95`). `onOffer` parses the
client SDP, rebuilds an Opus + H264/RTX offer, sends it over IPC, and returns a
compact answer (`PionSignalingDelegate.ts:98-263`). The Go SFU creates one
`PeerConnection` per client (`pion-sfu/main.go:79-133`), one recvonly transceiver
per published track (`main.go:178-214`), one downstream "multiplex" audio and
video track per subscriber (`main.go:90-97`), and a fan-out loop that preserves
the publisher SSRC but rewrites the payload type per subscriber
(`main.go:352-445`; `pion-sfu/multiplextrack.go:78-91`).

### mediasoup-fork (engine behind mediasoup-webrtc)

`Router` creates `WebRtcTransport`s, optionally through a shared `WebRtcServer`
so many transports share the same UDP/TCP listen sockets
(`mediasoup-fork:Router.ts:445-476`, `669-670`; `WebRtcServer.ts:12-28`,
`250`). A transport is DTLS-connected with the remote fingerprints
(`WebRtcTransport.ts:493-523`); ICE parameters/candidates and DTLS parameters are
read back from the transport (`WebRtcTransport.ts:320-353`). Producers are created
per published track (`Transport.ts:730-858`), consumers per subscriber per
producer (`Transport.ts:860-1032`), with per-consumer MID, payload-type mapping
and header-extension-ID mapping (`Transport.ts:910-921`, `986-997`). Pause/resume
exists on both sides (`Producer.ts:425-469`; `Consumer.ts:597-642`), preferred
simulcast layers and keyframe requests are consumer operations
(`Consumer.ts:643-699`, `741-753`), and audio levels come from an
`AudioLevelObserver` (`Router.ts:1443-1513`; `AudioLevelObserver.ts:15-64`,
`101-145`).

## 2. Feature matrix

| Capability | mediasoup-webrtc (+ mediasoup-fork) | medooze | Pion | What the C# SFU should copy |
| --- | --- | --- | --- | --- |
| **Room types** | `"guild-voice"`, `"dm-voice"`, `"stream"` (`VoiceRoom.ts:15`, `120-121`). A user may be in many stream rooms but only one guild/DM voice room; join disconnects the old session (`MediasoupSignalingDelegate.ts:76-98`). Stream id is the server id, voice room id is the channel id (`spacebar-js:opcodes/Identify.ts:30`, `80-81`). | No room concept at all. The application creates a `Transport`/stream per peer (`medooze:Endpoint.ts:256-295`). | Same three room types and same one-voice-room policy (`PionSignalingDelegate.ts:54-95`; `VoiceRoom.ts`). Stream rooms are ordinary `PeerConnection`s. | Room registry keyed by room id with a type, plus the one-voice-room-per-user rule and unlimited stream-room membership. Do not put this in the media engine. |
| **Join / leave** | Create room+router if absent, add client to room map (`MediasoupSignalingDelegate.ts:224-244`; `VoiceRoom.ts:31-34`). Leave removes client, closes other clients' consumers of its producers, then its consumers/producers/transport (`VoiceRoom.ts:70-105`). | App creates a transport and incoming stream; `Transport.stop()` tears down native tracks and ICE/DTLS (`Transport.ts:953-999`; `Endpoint.ts:495-514`). | TS room bookkeeping plus IPC `join`/`leave` (`PionSignalingDelegate.ts:91-93`, `265-268`); Go adds/removes a peer (`main.go:79-140`, `448-483`). | Idempotent join/leave; leave must close *consumers of the leaver's producers on other peers* before closing the producers. |
| **Publish** | One `Producer` per kind per client, created with client-declared SSRCs and client-derived codec capabilities (`MediasoupWebRtcClient.ts:113-209`). `paused:false`. | Incoming RTP already arrives on the transport; `IncomingStream.createTrack()` exposes it (`Transport.ts:953-999`; `IncomingStream.ts:270-280`). Mute is `IncomingStream.mute()` (`IncomingStream.ts:141-151`). | `publish` IPC adds a recvonly transceiver (`main.go:178-214`); `OnTrack` records the SSRC and starts forwarding (`main.go:352-445`). | Producer per (client, kind), bound to the negotiated SSRC/PT, with pause/resume. Publishing is a media-plane operation, not a second SDP negotiation. |
| **Subscribe** | One `Consumer` per subscriber per producer; `consume()` uses the subscriber's caps (`MediasoupWebRtcClient.ts:244-286`; `mediasoup-fork:Transport.ts:860-1032`). | One `OutgoingStreamTrack` + `Transponder` per subscription (`OutgoingStreamTrack.ts:394-409`; `Transponder.ts:148-209`). | One entry in a per-peer subscription map; media is fanned out onto the subscriber's single multiplex track (`main.go:262-325`, `352-445`). | Consumer per subscriber per producer (needed for per-subscriber PT/extmap/layers), or a documented multiplex equivalent. The SSRC accessor must return the subscriber's SSRC, never the publisher's. |
| **SSRC / PT mapping** | Publisher sends its SSRC; mediasoup gives each consumer its own `rtpParameters.encodings[].ssrc` and `rtx.ssrc` (`MediasoupWebRtcClient.ts:76-99`). PT and header-extension ids are remapped per consumer (`mediasoup-fork:Transport.ts:986-997`). | Incoming track `getSSRCs()` returns `{media,fec,rtx}` (`IncomingStreamTrack.ts:825-831`); outgoing track `getSSRCs()` returns its own `{media,fec,rtx}` (`OutgoingStreamTrack.ts:298-307`). | Go SFU preserves the publisher SSRC but rewrites PT to the subscriber's negotiated PT (`main.go:415`; `multiplextrack.go:78-91`). Because the SSRC is preserved, the subscribe reply returns that same SSRC as the subscriber's downstream SSRC (`main.go:320-324`). | Explicit per-subscriber map `{publisherId, kind} -> {audioSsrc, videoSsrc, rtxSsrc}` plus per-subscriber PT and extmap maps. Never assume the publisher SSRC is what the subscriber sees. |
| **Simulcast / SVC** | Not configured. One encoding, `scalabilityMode`/`rid` are commented out (`MediasoupWebRtcClient.ts:180-193`). The engine supports it: `Producer.type` is `simple/simulcast/svc` (`Producer.ts:131`), `Consumer.setPreferredLayers()` (`Consumer.ts:643-699`). | Yes: multiple encodings per incoming track (`IncomingStreamTrack.ts:603-681`), layer stats (`IncomingStreamTrack.ts:773-800`), `Transponder.select()` / `selectEncoding()` / `setTargetBitrate()` (`Transponder.ts:725`, `756`, `317`). | No simulcast: one encoding per direction; the Go SFU just forwards. | Design the data model for N encodings per producer from day one (`rid`, `ssrc`, `rtxSsrc`, `active`, layer indexes) even if the first release only accepts one. Expose `setPreferredLayers` per consumer. |
| **RTCP PLI / NACK** | Router codec caps include `nack`, `nack pli`, `ccm fir`, `goog-remb`, `transport-cc` (`MediasoupSignalingDelegate.ts:270-280`). Engine stores RTX and processes NACK per consumer (`Consumer.ts:29-100`; `Transport.ts:860-932`), and `requestKeyFrame()` sends PLI (`Consumer.ts:741-753`). The adapter never calls it. | Native engine handles NACK/RTX and sends PLI (`IncomingStreamTrack.ts:903`, `942`; capability list `MediaServer.ts:339-345`). | Subscribe sends a PLI, and the interceptor registry keeps RTCP reports/TWCC (`main.go:305-315`, `565-571`). PLI-on-interval is commented out (`main.go:364-377`). | Negotiate NACK/RTX per codec, keep a send buffer for retransmits, send PLI on subscribe and on keyframe loss, rate-limit it, and do not rely on a periodic PLI. |
| **Moderation** | None in the adapter. The gateway applies mute/deaf/video flags only where the backend exposes it; mediasoup has no moderation API. | The gateway applies send/hear flags; native engine has mute on streams/tracks (`IncomingStream.ts:141-151`; `OutgoingStreamTrack.ts:312-327`). | TS contract has no moderation; the C# Pion adapter added `moderate` IPC (`spacebar-cs:Spacebar.API/Util/Pion/PionSignalingAdapter.cs:182-188`), enforced in the Go SFU by dropping audio/video and deafening. | Moderation belongs in the media plane: block a publisher's audio/video before forwarding and stop audio to a deaf subscriber. Expose it as internal SFU API, not as a voice opcode. |
| **Go Live / stream rooms** | Same room machinery with `type:"stream"`; multiple stream rooms per user allowed (`MediasoupSignalingDelegate.ts:76-98`). | No special handling; the app would create a one-way outgoing stream per viewer (`OutgoingStream.ts:41-75`). | Same room machinery; the stream ticket is redeemed at IDENTIFY (`spacebar-js:Identify.ts:57-78`). | Stream room = normal room with `type=stream`, owner-only publish, viewer subscriptions, and no one-voice-room eviction. Keyframe interval for stream publishers is 5000 ms (`spacebar-cs:VoiceEndpoint.cs:522`). |
| **Reconnect / resume** | No resume in the SFU. The gateway handles it; mediasoup transport/producers would have to survive. | No resume in the engine; transport/streams survive as long as the native objects do. | Gateway handles RESUME; the IPC peer is not recreated (`spacebar-cs:VoiceSessions.cs:92-145`). | Keep the transport, producers, consumers and SSRC maps alive for the 30 s resume window; RESUME must reattach the socket to the same media session, never re-run join/offer. |
| **Codec selection** | Router caps: Opus PT 111, H264 PT 102 only (`MediasoupSignalingDelegate.ts:248-288`). Client payload types are looked up by codec name (`VoiceRoom.ts:60-67`). `selectedVideoCodec` is hard-coded `"H264"` (`MediasoupSignalingDelegate.ts:180`). | Rich capabilities: Opus/PCMU/PCMA; VP8/VP9/H264/AV1/H265, RTX and simulcast (`MediaServer.ts:323-355`). SDP negotiates. | Media engine registers Opus 111, H264 103, RTX 104 (`main.go:36-73`). TS rebuilds offer with the client's H264/RTX PTs (`PionSignalingDelegate.ts:165-178`). | Build per-client RTP capabilities from the offer, intersect with router/engine caps, and report the actually selected codec. Do not hard-code H264 or the payload type. |
| **SDP / ICE / DTLS** | Parses offer, creates ICE-lite transport with `listenInfos`/announced address, connects DTLS with the remote sha-256 fingerprint and role `"client"`, then returns a compact `m=audio` answer with fingerprint, `c=`, `a=rtcp:`, ufrag, pwd and one candidate (`MediasoupSignalingDelegate.ts:114-180`). Engine: `WebRtcTransport.ts:493-523`, getters `320-353`. | Full SDP: `SDPManagerUnified.processRemoteDescription()` creates the transport, sets local/remote RTP properties, answers, and creates incoming/outgoing streams from m-lines (`SDPManagerUnified.ts:288-460`; `Transport.ts:525-565`). Remote ICE/DTLS are constructor inputs (`Transport.ts:158-230`); remote candidates are added explicitly (`Transport.ts:634-661`). ICE-lite and end-of-candidates are set locally (`Endpoint.ts:279-283`). | TS rewrites SDP, forces `:actpass -> :active`, sends it over IPC; Go sets remote description, creates answer, gathers, returns full SDP (`PionSignalingDelegate.ts:112-263`; `main.go:145-176`). Go is ICE-lite on one UDP mux with address rewrite (`main.go:500-538`). | Support both compact `m=audio` offers and full `v=0` SDP. Normalize `a=setup` instead of hard-coding a DTLS role. Return real server ICE ufrag/pwd/candidate (announced public IP and real port). Decide explicitly whether remote ICE credentials are passed to the engine or learned by ICE-lite. |
| **DAVE interaction** | None in mediasoup or medooze. RTP is forwarded opaquely; mediasoup never inspects payload. | None. SRTP is terminated at the transport, but the DAVE frame is inside the RTP payload and is forwarded unchanged by the transponder. | None in the Go SFU. The gateway brokers MLS and the SFU relays ciphertext (`spacebar-cs:Parity.md:27`, `73`). | Treat DAVE media as opaque: relay payloads and RTCP, never decrypt or transcode. Keep DAVE groups keyed by room id at the gateway (`Parity.md:73`). If the payload is opaque, do not depend on payload inspection for speaking detection. |
| **Audio level / speaking** | No observer in the adapter. Engine has `AudioLevelObserver` with `volumes`/`silence` (`Router.ts:1443-1513`; `AudioLevelObserver.ts:53-55`, `101-145`). | `ActiveSpeakerDetector` / `ActiveSpeakerMultiplexer` helpers exist (`MediaServer.ts:9-12`, `229`). | No audio-level detection; SPEAKING is relayed from the client opcode. | Use the client SPEAKING opcode as the source of truth; optionally use an audio-level observer when media is not DAVE-encrypted. |
| **Transport sharing / ports** | One transport per client; ports from the worker range (`MediasoupSignalingDelegate.ts:50-51`). Fork can share `WebRtcServer` sockets across transports (`Router.ts:551-553`, `669-670`). | One `Endpoint` = one bundled UDP socket for all transports (`Endpoint.ts:123-153`). | One UDP mux/port for the whole Go SFU (`main.go:500-538`). | Prefer a single shared UDP port/mux (NAT-friendly) with a `WebRtcServer`-style object, and expose the real announced address. |
| **Pause / resume** | Producer always `paused:false` (`MediasoupWebRtcClient.ts:151`, `209`). Video consumers start paused and are resumed after a fixed 2 s timer (`MediasoupWebRtcClient.ts:274-283`). Engine supports pause/resume on both (`Producer.ts:425-469`; `Consumer.ts:597-642`). | Mute/unmute on incoming/outgoing (`IncomingStream.ts:141-151`; `OutgoingStream.ts:99-108`); transponder layer/bitrate selection. | Track forwarding is skipped while not published (`main.go:405-409`); no consumer pause. | Pause consumers until the subscriber is ready, resume on keyframe rather than a blind timer; support producer pause (mute) separately from consumer pause. |
| **Keyframe on subscribe** | None in the adapter (no `requestKeyFrame` call). | `SendPLI()` is available (`IncomingStreamTrack.ts:903`). | Subscribe sends PLI (`main.go:305-315`). | Send PLI on every new video subscription, retry after ~250 ms and ~1 s, and rate-limit per publisher. |
| **Cleanup ordering** | Leave: delete client, close other peers' consumers of its producers, close own consumers, producers, transport (`VoiceRoom.ts:70-105`). | Stop transport -> native tracks -> streams (`Transport.ts` stop; `IncomingStream.ts:304-318`; `OutgoingStream.ts:290-303`). | Remove peer, close published tracks, delete other peers' subscriptions, close PC (`main.go:448-483`). | Same ordering; make every close idempotent and remove room when the last client leaves. |

## 3. The contract

`types:index.d.ts` is the only interface all backends share. It is deliberately
small: media-plane operations, SSRC metadata and a connected event. It has no
moderation, native-UDP, keyframe or layer methods; those are backend extensions.

### 3.1 `SignalingDelegate`

| Member (`types:index.d.ts`) | Meaning | mediasoup-webrtc | medooze | Pion | C# SFU: expose directly or translate? |
| --- | --- | --- | --- | --- | --- |
| `start(public_ip, portMin, portMax)` (`66-71`) | Initialize the media engine. | Creates two workers on the port range (`MediasoupSignalingDelegate.ts:25-58`). | App creates `Endpoint(ip)` and calls `setPortRange` (`medooze:MediaServer.ts:104-107`, `155-169`). | Spawns/supervises Go SFU or connects IPC (`PionSignalingDelegate.ts:21-51`). | **Direct.** Native engine startup; port range or single mux port. |
| `stop()` (`72`) | Shut down. | No-op (`MediasoupSignalingDelegate.ts:199-201`). | `Endpoint.stop()` (`Endpoint.ts:495-514`). | Stops rooms, IPC and child process (`PionSignalingDelegate.ts:311-318`). | **Direct.** Must actually close transports and workers. |
| `join(roomId,userId,ws,type)` (`73-78`) | Register a participant and return its client. | Enforces one voice room, creates room/router, adds client (`MediasoupSignalingDelegate.ts:76-103`, `224-244`). | No equivalent; the app creates a transport and incoming stream (`Endpoint.ts:256-295`; `Transport.ts:953-999`). | Room map + IPC `join` (`PionSignalingDelegate.ts:54-95`). | **Direct.** Room registry and client object; when using Pion, additionally send IPC `join`. |
| `onOffer(client, offer, codecs)` (`79-83`) | Negotiate the client's SDP and return the answer plus selected video codec. | Creates transport, stores codecs/extensions, connects DTLS, builds compact answer (`MediasoupSignalingDelegate.ts:108-181`; `VoiceRoom.ts:36-68`). | `SDPManagerUnified.processRemoteDescription()` creates transport, sets properties and answers (`SDPManagerUnified.ts:288-460`). | Rebuilds SDP and does an IPC request/response (`PionSignalingDelegate.ts:98-263`). | **Direct** for the native engine. **Translate** to `offer` IPC when the provider is Pion. |
| `onClientClose(client)` (`84`) | Remove a participant. | Calls room leave (`MediasoupSignalingDelegate.ts:183-185`; `VoiceRoom.ts:70-105`). | App stops the transport/streams. | Room leave + IPC `leave` (`PionSignalingDelegate.ts:265-268`). | **Direct**, plus IPC `leave` for Pion. |
| `updateSDP(offer)` (`85`) | Renegotiation. | Throws "not implemented" (`MediasoupSignalingDelegate.ts:187-189`). | `SDPManagerUnified.renegotiate()` exists (`SDPManagerUnified.ts:270-287`). | Not implemented (`PionSignalingDelegate.ts:270-272`). | Expose it, even if the first release rejects; resume and track changes may need it. |
| `getClientsForRtcServer(rtcServerId)` (`86`) | Members of a room. | Room map lookup (`MediasoupSignalingDelegate.ts:191-199`). | App-level. | Room map lookup (`PionSignalingDelegate.ts:274-280`). | **Direct.** |
| `ip` (`87`) | Public announced address. | Configured `public_ip` (`MediasoupSignalingDelegate.ts:203-205`). | Endpoint IP / candidate IP (`Endpoint.ts:144-153`). | Configured IP (`PionSignalingDelegate.ts:299-301`). | **Direct**, and it must be the address in the SDP candidate. |
| `port` (`88`) | Announced UDP port. | Hard-coded `9999` with the comment "idk" (`MediasoupSignalingDelegate.ts:207-209`). | `Endpoint.getLocalPort()` (`Endpoint.ts:244-248`). | Configured port (`PionSignalingDelegate.ts:303-305`). | **Direct.** Never hard-code; use the real bound port. |

### 3.2 `WebRtcClient`

| Member (`types:index.d.ts`) | Meaning | mediasoup-webrtc | medooze | Pion | C# SFU |
| --- | --- | --- | --- | --- | --- |
| `websocket` (`14`) | Signaling socket. | Stored in the client (`MediasoupWebRtcClient.ts:43-47`). | Not part of the engine. | Stored (`PionWebRtcClient.ts:14-34`). | Keep as opaque `T`; never assume a concrete socket type. |
| `user_id` (`15`) | Authenticated user. | Stored (`MediasoupWebRtcClient.ts:45`). | App-level. | Stored (`PionWebRtcClient.ts:15`). | Direct. |
| `voiceRoomId` (`16`) | Room key. | Stored (`MediasoupWebRtcClient.ts:46`). | App-level. | Stored (`PionWebRtcClient.ts:16`). | Direct. |
| `webrtcConnected` (`17`) | Media transport is connected. | Set true after `transport.connect()` (`MediasoupSignalingDelegate.ts:155-156`). | Derivable from `getDTLSState()` (`Transport.ts:568-570`). | Set from the IPC `connected` event (`IpcClient.ts` handler; `PionSignalingAdapter.cs:100-105`). | Direct. Drive it from ICE+DTLS connected, not from the WebSocket. |
| `emitter` (`18`, `ClientEmitter:3-11`) | Emits `"connected"`. | Emitted once after DTLS connect (`MediasoupSignalingDelegate.ts:156`). | App would emit on DTLS state. | Emitted from IPC `connected` (`IpcClient.ts`). | Direct. Emit exactly once; subscribers wait on it. |
| `videoStream` (`19`, `VideoStream:35-45`) | Publisher's active video descriptor (`type,rid,ssrc,active,quality,rtx_ssrc,max_bitrate,max_framerate,max_resolution`). | Field exists (`MediasoupWebRtcClient.ts:23`) but the adapter does not populate it. | Rich layer stats are available (`IncomingStreamTrack.ts:201-206`). | Set before publishing and relayed in VIDEO (`spacebar-js:Video.ts:108`, `143-148`). | Direct. Store the best active stream and relay it per subscriber with the subscriber's SSRCs. |
| `initIncomingSSRCs(ssrcs)` (`20`) | Record what the client sends. | Stores (`MediasoupWebRtcClient.ts:54-56`). | Incoming track SSRCs come from SDP (`IncomingStreamTrack.ts:825-831`). | Stores (`PionWebRtcClient.ts:37-39`). | Direct. |
| `getIncomingStreamSSRCs()` (`21`) | Publisher's SSRCs. | Returns video/rtx as 0 when not producing video (`MediasoupWebRtcClient.ts:58-70`). | Incoming track SSRCs. | Returns stored map (`PionWebRtcClient.ts:41-43`). | Direct; keep the "video/rtx 0 when not producing video" rule. |
| `getOutgoingStreamSSRCsForUser(user_id)` (`22`) | SSRCs the given subscriber receives for this publisher. | Derived from that subscriber's consumers (`MediasoupWebRtcClient.ts:76-99`). | Outgoing track SSRCs (`OutgoingStreamTrack.ts:298-307`). | Per-user map filled by subscribe (`PionWebRtcClient.ts:45-47`, `90-103`). | Direct and authoritative. This is what SPEAKING/VIDEO announcements must use. |
| `isProducingAudio()` / `isProducingVideo()` (`23-24`) | Whether a producer exists. | Checks the producer object (`MediasoupWebRtcClient.ts:102-107`). | Checks incoming tracks (`IncomingStream.ts:172-199`). | Checks stored SSRC (`PionWebRtcClient.ts:49-55`). | Direct. |
| `publishTrack(type, ssrc)` (`25`) | Start forwarding a published track. | `transport.produce()` with codec caps and SSRC encodings (`MediasoupWebRtcClient.ts:109-213`). | The incoming stream already exists; app creates/attaches tracks (`Transport.ts:953-999`). | Records SSRC and sends IPC `publish` (`PionWebRtcClient.ts:57-68`). | Direct (create producer); translate to IPC only for Pion. |
| `stopPublishingTrack(type)` (`26`) | Stop a published track. | Closes every consumer of that producer in the room, then the producer (`MediasoupWebRtcClient.ts:215-237`). | Mute/stop incoming track (`IncomingStream.ts:141-151`; `IncomingStreamTrack.ts:1030`). | Clears SSRC and sends IPC `stop-publish` (`PionWebRtcClient.ts:70-82`). | Direct. Must also close downstream consumers. |
| `subscribeToTrack(user_id, type)` (`27-30`) | Start receiving another user's track. | `transport.consume()` with subscriber caps, video paused then resumed after 2 s, push consumer (`MediasoupWebRtcClient.ts:239-287`). | Create outgoing track and `attachTo(incoming)` -> transponder (`OutgoingStream.ts:123-165`; `OutgoingStreamTrack.ts:394-409`). | IPC `subscribe`, store returned SSRC (`PionWebRtcClient.ts:84-104`). | Direct (create consumer). Translate to IPC for Pion. Check `router.canConsume()` first (`mediasoup-fork:Router.ts:1519-1548`). |
| `unSubscribeFromTrack(user_id, type)` (`31`) | Stop receiving. | Closes and removes the consumer (`MediasoupWebRtcClient.ts:289-310`). | `detach()` / stop outgoing track (`OutgoingStream.ts:166-176`; `OutgoingStreamTrack.ts:439-465`). | Clears map and sends IPC `unsubscribe` (`PionWebRtcClient.ts:106-125`). | Direct. |
| `isSubscribedToTrack(user_id, type)` (`32`) | Whether a subscription exists. | Finds a consumer by producer id (`MediasoupWebRtcClient.ts:312-327`). | Checks attached transponder (`OutgoingStreamTrack.ts:342-344`). | Checks per-user SSRC map (`PionWebRtcClient.ts:127-132`). | Direct. |

### 3.3 Supporting types

- `SSRCs` (`types:index.d.ts:47-51`): `audio_ssrc`, `video_ssrc`, `rtx_ssrc`, all optional.
  Treat "absent" and `0` as equivalent on the wire, but never send `audio_ssrc: 0` in a
  VIDEO announcement: the client breaks (`spacebar-js:Video.ts:139-141`;
  `spacebar-cs:VoiceEndpoint.cs:633-648`).
- `VideoStream` (`types:index.d.ts:35-45`): the announcement shape. `type` is
  `"video"` even when the client called it `"screen"` (`spacebar-js:Video.ts:108`).
- `RtpHeader` (`types:index.d.ts:53-56`): `{uri,id}`. The uri is the RTP header
  extension name; the id is per-client and must be re-mapped per consumer.
- `Codec` (`types:index.d.ts:58-64`): `{name,type,priority,payload_type,rtx_payload_type?}`.
  The union only names Opus/VP8/VP9/H264, but backends such as medooze support more.
- `ClientEmitter` (`types:index.d.ts:3-11`): only the `"connected"` event is contractual.

### 3.4 Expose directly vs translate to Pion IPC

**Expose directly** in the native C# SFU: `start`/`stop`, `ip`/`port`, room
registry (`join`, `onClientClose`, `getClientsForRtcServer`), SDP negotiation
(`onOffer`, `updateSDP`), transport connect, producer/consumer lifecycle,
SSRC/PT/extmap maps, `webrtcConnected` and the `"connected"` event, pause/resume,
keyframe requests and moderation.

**Translate to the Pion IPC** only when the configured provider is Pion:
`join`/`leave` -> `join`/`leave`; `onOffer` -> `offer`; `publishTrack`/
`stopPublishingTrack` -> `publish`/`stop-publish`; `subscribeToTrack`/
`unSubscribeFromTrack` -> `subscribe`/`unsubscribe`; `"connected"` <-
the IPC `connected` event; the SSRC accessor <- the `subscribed` reply plus the
local per-user map (`pion-sfu/ipc.go:29-35`; `PionSignalingAdapter.cs:110-300`).
Moderation, native UDP and keyframe are Pion-specific extensions outside the
published contract (`PionSignalingAdapter.cs:182-208`).

## 4. Voice opcode mapping

The opcodes are **not** implemented by mediasoup, medooze or the Pion Go SFU.
They are owned by the Spacebar voice gateway, which calls the `SignalingDelegate`
(`spacebar-js:src/webrtc/opcodes/*.ts`; `spacebar-cs:VoiceEndpoint.cs:245-349`).
Therefore mediasoup-webrtc and medooze "use" the same mapping as Pion at the
opcode level; the only differences are how each delegate realizes the calls.

| Op | Name | Direction | Gateway action | Delegate calls |
| --- | --- | --- | --- | --- |
| 0 | `IDENTIFY` | in | Authenticate guild/DM voice state or a Go Live stream ticket; choose room id and type; generate server SSRCs; reply READY. | `join`, `initIncomingSSRCs`; later `emitter "connected"`. (`VoiceEndpoint.cs:245-259`, `390-462`; `spacebar-js:Identify.ts:27-122`) |
| 1 | `SELECT_PROTOCOL` | in | `webrtc`: negotiate SDP. `udp`: native transport (SFU only), allocate secret key and mode. Reply SESSION_DESCRIPTION. | `onOffer` (webrtc); native transport + `Video` (udp). (`VoiceEndpoint.cs:297-299`, `490-551`; `spacebar-js:SelectProtocol.ts:21-38`) |
| 2 | `READY` | out | SSRC, ip, port, encryption modes, experiments, requested streams. | none (gateway). (`VoiceEndpoint.cs:447-462`) |
| 3 | `HEARTBEAT` | in | Update liveness; reply HEARTBEAT_ACK. | none. (`VoiceEndpoint.cs:283-295`) |
| 4 | `SESSION_DESCRIPTION` | out | `{sdp, media_session_id, audio_codec:"opus", video_codec, dave_protocol_version}`; for UDP also `{mode, secret_key, keyframe_interval}`. | none (reply to `onOffer`/native). (`VoiceEndpoint.cs:522-531`, `541`) |
| 5 | `SPEAKING` | in/out | Relay speaking state to every other participant with the SSRC that participant receives. Moderated users are relayed as silent. No SELECT_PROTOCOL gate in the SFU path (`Parity.md:25` still says 4003; the current handler at `VoiceEndpoint.cs:596-603` does not gate). | `getClientsForRtcServer`, `getOutgoingStreamSSRCsForUser`. (`VoiceEndpoint.cs:583-603`; `spacebar-js:Speaking.ts:23-39`) |
| 6 | `HEARTBEAT_ACK` | out | Echo nonce. | none. |
| 7 | `RESUME` | in | Reattach a dropped socket to an existing session within 30 s, replay sequenced frames, reply RESUMED. | none; must preserve the same media client. (`VoiceEndpoint.cs:260-282`; `VoiceSessions.cs:92-145`) |
| 8 | `HELLO` | out | `{v, heartbeat_interval:13750}`. | none. (`VoiceEndpoint.cs:383-388`) |
| 9 | `RESUMED` | out | Resume accepted. | none. |
| 11 | `CLIENTS_CONNECT` | out | Tell a joiner who else is present. | `getClientsForRtcServer`. (`VoiceEndpoint.cs:554-580`) |
| 12 | `VIDEO` | in/out | Publish/stop video, subscribe others, acknowledge with MEDIA_SINK_WANTS, announce per-subscriber SSRCs. | `publishTrack`, `stopPublishingTrack`, `subscribeToTrack`, `getOutgoingStreamSSRCsForUser`, `isProducing*`, `isSubscribed*`. (`VoiceEndpoint.cs:305-307`, `675-760`; `spacebar-js:Video.ts:23-207`) |
| 13 | `CLIENT_DISCONNECT` | out | End the session. | none. |
| 14 | `SESSION_UPDATE` | in | Ignored. | none. (`VoiceEndpoint.cs:317-318`) |
| 15 | `MEDIA_SINK_WANTS` | in/out | Inbound ignored; outbound `{any:100}` ack after VIDEO. | none. (`spacebar-js:Video.ts:73`) |
| 16 | `VOICE_BACKEND_VERSION` | in/out | `{voice, rtc_worker, dave_protocol_version}`. | none. (`VoiceEndpoint.cs:309-315`) |
| 18 | `CLIENT_FLAGS` | out | Per-user flags (0). | none. (`VoiceEndpoint.cs:554-580`) |
| 20 | `CLIENT_PLATFORM` | out | Per-user platform (0). | none. |
| 21 | `DAVE_PROTOCOL_PREPARE_TRANSITION` | out | MLS transition prepare (or sole-member reset). | none. (`Parity.md:27`, `55`) |
| 22 | `DAVE_PROTOCOL_EXECUTE_TRANSITION` | out | Execute transition. | none. |
| 23 | `DAVE_PROTOCOL_TRANSITION_READY` | in | Client ready for transition. | none. (`VoiceEndpoint.cs:320-324`) |
| 24 | `DAVE_PROTOCOL_PREPARE_EPOCH` | out | Prepare epoch. | none. |
| 25 | `MLS_EXTERNAL_SENDER_PACKAGE` | out | External sender package (binary). | none. |
| 26 | `MLS_KEY_PACKAGE` | in | Client key package (binary). | none. (`VoiceEndpoint.cs:330-334`) |
| 27 | `MLS_PROPOSALS` | out | Add/remove proposals (binary). | none. |
| 28 | `MLS_COMMIT_WELCOME` | in | Commit + welcome (binary). | none. (`VoiceEndpoint.cs:345-348`) |
| 29 | `MLS_ANNOUNCE_COMMIT_TRANSITION` | out | Commit transition announcement. | none. |
| 30 | `MLS_WELCOME` | out | Welcome for an added member. | none. |
| 31 | `MLS_INVALID_COMMIT_WELCOME` | in | Client rejected a commit/welcome. | none. (`VoiceEndpoint.cs:325-329`) |
| 32 | `NO_ROUTE` | in | Ignored. | none. |

Close codes that matter to the SFU: `4013` transport unavailable (IPC/media
failure), `4003` select first (VIDEO on the Pion path), `4011` room full,
`4016` unknown encryption mode, `4006` resume invalid
(`spacebar-cs:VoiceEndpoint.cs:353-357`; `Parity.md:26`).

### 4.1 Where they differ from Pion

The opcode *numbers* do not differ. These are the real differences:

1. **Process boundary.** Pion routes media control over IPC; mediasoup and
   medooze are in-process native engines. A Pion IPC failure becomes close
   `4013` (`VoiceEndpoint.cs:354`), whereas an in-process engine failure should
   be a transport error on the affected session, not necessarily a gateway
   close.
2. **Join timing.** The TS Pion delegate sends `join` fire-and-forget
   (`PionSignalingDelegate.ts:93`), while the C# adapter awaits the IPC request
   (`PionSignalingAdapter.cs:110-140`). The native SFU should complete room and
   transport setup before READY.
3. **SDP shape and codec selection.** Pion rebuilds a full SDP and forces
   H264/RTX (`PionSignalingDelegate.ts:165-231`); mediasoup returns a compact
   `m=audio` answer and hard-codes `"H264"` (`MediasoupSignalingDelegate.ts:158-180`);
   medooze negotiates a full answer from capabilities
   (`SDPManagerUnified.ts:288-460`). The SESSION_DESCRIPTION opcode is identical,
   but what it carries is not.
4. **Downstream SSRC ownership.** Pion's Go SFU multiplexes all publishers onto
   one downstream track per subscriber and keeps the publisher SSRC
   (`main.go:415`; `multiplextrack.go:78-91`). mediasoup creates one consumer per
   producer with its own SSRC (`mediasoup-fork:Transport.ts:860-932`). medooze uses
   one outgoing track/transponder per subscription (`OutgoingStream.ts:123-165`).
   `getOutgoingStreamSSRCsForUser` hides this, but the announcement and client
   demux behavior depend on which model is chosen.
5. **RESUME.** Pion's Go SFU is unaware of resume; the gateway reattaches the
   socket to the same `PionClient` (`VoiceSessions.cs:92-145`). mediasoup and
   medooze have no resume either. The native SFU must keep the media session
   alive across resume; nothing in the opcode mapping tells it to.
6. **DAVE.** Identical for all backends: the gateway brokers MLS and the SFU
   relays ciphertext (`Parity.md:27`, `73`). Pion, mediasoup and medooze all
   forward DAVE frames opaquely; none derives media keys.

## 5. What the C# SFU must not miss

1. **Consumer per subscriber per producer** (or a documented multiplex
   equivalent). Per-subscriber PT, extmap and layer selection require it
   (`mediasoup-fork:Transport.ts:860-1032`).
2. **Producer pause/resume and consumer pause/resume** as separate states.
   Start video consumers paused and resume after the first keyframe, not after a
   fixed 2 s (`mediasoup-fork:Consumer.ts:597-642`; `MediasoupWebRtcClient.ts:274-283`).
3. **RTP capabilities** per client from its offer, intersected with the router's
   caps, and `canConsume(producerId, caps)` before every consume
   (`mediasoup-fork:Router.ts:1519-1548`).
4. **Transport connect** with the remote sha-256 DTLS fingerprint and the correct
   DTLS role derived from `a=setup` (`WebRtcTransport.ts:493-523`). Do not hard-code
   `role:"client"` (`MediasoupSignalingDelegate.ts:151`).
5. **ICE candidates**: announce the real public IP and bound port; include
   foundation, component, transport, priority, address, port and type. mediasoup
   ICE-lite exposes `iceParameters`/`iceCandidates` (`WebRtcTransport.ts:320-333`);
   medooze takes remote candidates explicitly (`Transport.ts:634-661`); Pion uses
   one UDP mux with address rewrite (`main.go:500-538`).
6. **Payload-type and header-extension mapping per consumer.** This is the most
   common interop failure: MID, abs-send-time, transport-cc, audio-level and
   playout-delay all have per-client ids (`mediasoup-fork:Transport.ts:986-997`;
   `PionSignalingDelegate.ts:136-227`).
7. **SSRC uniqueness and RTX `apt` mapping.** Publisher SSRCs are not subscriber
   SSRCs; RTX SSRC must pair with its primary (`MediasoupWebRtcClient.ts:76-99`;
   `PionSignalingAdapter.cs:260-262`).
8. **Keyframe request on subscribe** (PLI), with retry and rate limiting
   (`pion-sfu/main.go:305-315`; `mediasoup-fork:Consumer.ts:741-753`).
9. **NACK/RTX and RTCP feedback negotiation** (`nack`, `nack pli`, `ccm fir`,
   `goog-remb`, `transport-cc`) and a retransmission buffer
   (`MediasoupSignalingDelegate.ts:270-280`).
10. **Simulcast/SVC data model**: encodings with `rid`, SSRC, RTX SSRC, active
    flag, spatial/temporal layers, plus `setPreferredLayers` per consumer
    (`mediasoup-fork:Producer.ts:131`, `Consumer.ts:643-699`; `IncomingStreamTrack.ts:603-681`).
11. **Audio-level observer** only as an optional speaking source; the gateway
    SPEAKING opcode is authoritative (`Router.ts:1443-1513`).
12. **Moderation in the media plane**: mute/suppress blocks the publisher,
    deafen blocks delivery to the subscriber. Do not implement it only by
    dropping gateway messages.
13. **Stream rooms**: multiple per user, owner-only publish, 5 s keyframe
    interval, no one-voice-room eviction (`MediasoupSignalingDelegate.ts:76-98`;
    `VoiceEndpoint.cs:523`).
14. **Resume**: keep transport/producers/consumers/SSRC maps for 30 s and
    reattach, do not rejoin (`VoiceSessions.cs:92-145`).
15. **DAVE opacity**: forward payloads and RTCP unchanged; never decrypt.
    If audio-level detection is needed, do not assume it works on encrypted
    payloads.
16. **Idempotent cleanup** in the order: other peers' consumers of the leaver's
    producers -> own consumers -> producers -> transport -> room entry
    (`VoiceRoom.ts:70-105`; `pion-sfu/main.go:448-483`).
17. **Real port and address**: never hard-code the announced port
    (`MediasoupSignalingDelegate.ts:207-209`).

## 5a. DAVE + RTX semantics in the native SFU (implemented 2026-12-10)

DAVE (Discord Audio Video Encryption) encrypts the media frame inside the RTP
payload. The SFU never has the MLS/epoch keys, so it must treat the payload as
opaque ciphertext; it may still route, select a simulcast layer and retransmit.
The native SFU now carries an explicit flag instead of guessing from the bytes.

**IPC flag.** `SfuIpcPayload.Encrypted` (`bool?`, JSON `encrypted`,
null-suppressed) is accepted on `join`, `publish`, `subscribe` and `native`
(`Spacebar.Sfu/Ipc/SfuIpcProtocol.cs`). Absent means `false`, so the old
clear-media behaviour is unchanged. The C# adapter sets `PionClient.Encrypted`
from the negotiated `dave_protocol_version` in `VoiceEndpoint.SelectProtocol`
(`Spacebar.API/Controllers/API/Media/VoiceEndpoint.cs:509-513`; resumed
sessions re-sync it in `VoiceSessions.ResumeSession`) and sends it with
`publish`, `subscribe` and `native`
(`Spacebar.API/Util/Pion/PionSignalingAdapter.cs`). The flag is per track:
`SfuTrack.Encrypted` propagates to every `SfuLayer.Encrypted`, including
layers created later (`Spacebar.Sfu/Core/SfuTrack.cs`).

**Behaviour when the flag is set:**

- **No keyframe inspection or cache.** `SfuLayer.OnPacket` increments its
  packet counter and returns before `SfuKeyframeDetector`; `TryGetKeyframe`
  always returns false (`Spacebar.Sfu/Core/SfuLayer.cs`). Ciphertext can look
  like a VP8/H264 keyframe by accident, and a cached "keyframe" would be
  undecodable for a late subscriber.
- **Resend buffer still records everything.** `SfuTrack.WriteRtp` adds every
  forwarded packet to the track buffer and to the selected layer buffer before
  fan-out, exactly as for clear media (`Spacebar.Sfu/Core/SfuTrack.cs`).
- **NACK → RFC 4588 RTX unchanged.** `SfuRtcpHandler.HandleNack` reads the
  cached opaque packet and `SfuSubscription.SendRtxAsync` prefixes the
  original sequence number, keeps the original timestamp/marker and uses the
  subscriber's RTX payload type and SSRC. The RTX payload after the two OSN
  bytes is byte-identical to the cached payload, including the DAVE
  `0xFAFA` trailer (`Spacebar.Sfu/Media/SfuRtcpHandler.cs`,
  `Spacebar.Sfu/Core/SfuSubscription.cs`). A NACK for a packet that is gone is
  still forwarded to the publisher as a generic NACK.
- **No PLI/keyframe recovery.** `SfuRtcpHandler.RequestKeyframe` returns
  immediately for an encrypted track, which also covers subscriber PLIs,
  subscribe-time PLIs and the NACK-miss fallback; the `keyframe` IPC op is
  ignored with a log line (`Spacebar.Sfu/Core/SfuEngine.cs`). The publisher
  owns its keyframe cadence and late-subscriber recovery.
- **Forwarding and layer selection unchanged.** The publisher SSRC, sequence
  number, timestamp and marker bit are preserved; RID/quality selection,
  layer switching and inbound RTX recovery still work because they use
  SSRC/RID/OSN, never the payload (`Spacebar.Sfu/Media/SfuRtpForwarder.cs`,
  `Spacebar.Sfu/Core/SfuEngine.cs`).
- **Header preservation.** For an encrypted track `SfuRtpRewriter.Rewrite`
  returns an exact copy of the publisher packet: payload type, header-extension
  ids/values (MID, RID, repaired RID, everything else), CSRCs and the extension
  profile are unchanged. Optional sequence-number translation across a layer
  switch is also skipped. The forwarder still selects the RID/layer by SSRC, so
  simulcast switching is unaffected (`Spacebar.Sfu/Media/SfuRtpRewriter.cs`,
  `Spacebar.Sfu/Core/SfuSubscription.cs`).

**Limits.**

- A late subscriber of an encrypted track gets no cached keyframe and no PLI;
  it can only decode from the publisher's next keyframe.
- **Tradeoff of header preservation.** The subscriber must accept the
  publisher's payload type and header-extension ids/MID. Discord negotiates one
  codec/PT layout per DAVE session, so this is the safe choice, but a subscriber
  that insists on its own PT or MID would drop the packet. The alternative
  (rewriting only fields DAVE does not authenticate) is not implementable here
  because libdave's exact AAD is not exposed to the SFU; preserving the whole
  header is the conservative option.
- The per-subscriber rewrite is unchanged for clear media and the self-test
  asserts it (subscriber PT, subscriber MID id, unknown extensions dropped).
  For an encrypted track the self-test asserts the opposite: publisher PT 103
  stays 103 for a subscriber that negotiated 100, publisher MID id 1/value
  `pub-mid` stays, no subscriber MID id 3 is injected, extension 7 survives, and
  a translation request does not change the sequence number
  (`Spacebar.Sfu/SelfTest/SfuMediaSelfTest.cs`).
- The RTX wrapper is safe because the receiver depacketises it back to the
  original header before decrypting. End-to-end NACK under DAVE is still limited
  by SIPSorcery (section 5d).

## 5b. Real libdave/MLS interoperability (2026-12-10)

`Test/Spacebar.Server/contracts/dave_libdave_contract.py` drives two real MLS
clients through Discord's libdave C API against the voice gateway. PASS: 11.

- libdave **1.3.0**, prebuilt Windows x64:
  `D:\Users\Administrator\AppData\Local\Temp\opencode\libdave-win\bin\libdave.dll`
  (header `...\include\dave\dave.h`, import lib `...\lib\libdave.lib`). It is a
  static build over mlspp + BoringSSL, so no C++ toolchain is needed. The ctypes
  binding is `Test/Spacebar.Server/contracts/libdave.py`.
- Each client mirrors `DaveSessionManager.ts`: SELECT_PROTOCOL -> opcode 25
  external sender, `Init` + key package, `ProcessProposals` -> opcode 28
  commit+welcome; exactly one commit is accepted (opcode 29 to the committer,
  opcode 30 welcome to the added member), then opcode 23 ready -> opcode 22
  execute. Both clients end in the same MLS epoch (identical 32-byte epoch
  authenticator) and derive the same per-user key ratchet; an Opus frame
  encrypted by A decrypts on B byte-identically, and the reverse direction too.
- The real DAVE ciphertext is handed to the SFU self-test through
  `SFU_DAVE_SAMPLE_FRAME`: `SfuTrack.Encrypted` forwards it byte-identically and
  a NACK produces RFC 4588 RTX whose payload is the original 2-byte OSN plus the
  identical DAVE frame (`Spacebar.Sfu/SelfTest/SfuSimulcastRtxSelfTest.cs`).
- Closing the last member exercises opcode 24
  `{protocol_version:1, epoch:1}` -> libdave re-Init + key package and opcode 21
  `{transition_id:0}`.

Two gateway gaps were found and fixed by real mlspp interop
(`Spacebar.API/Controllers/API/Media/VoiceDave.cs`):

1. `MlsExternalSender.Sign` emitted a raw r||s ECDSA signature (Node's default);
   mlspp/OpenSSL verify the ASN.1 DER ECDSA-Sig-Value. It now signs
   `DSASignatureFormat.Rfc3279DerSequence`; mlspp rejected the old form with
   "Message signature failed to verify".
2. `DaveSession` was mutated from two voice socket loops at once. Upstream is a
   single-threaded Node process, so the port now serializes each group through an
   async gate (`Serialize`). Without it two simultaneous key packages made
   `Update()` propose the same member twice and corrupted the shared proposal
   list.

### 5c. Native SFU end-to-end verification (2026-12-10)

All numbers are from the Release build of this working tree; the aiortc harnesses
run in `D:\Users\Administrator\AppData\Local\Temp\opencode\voice-venv`.

| Command | Result |
| --- | --- |
| `Spacebar.Sfu --self-test` | PASS, 88 `ok:` assertions |
| `tests/simulcast_rtx.py` | **100 PASS / 0 FAIL / 0 SKIP** (88 self-test + IPC simulcast answer + DAVE flag) |
| `tests/interop.py --signalling-only` | **31 PASS / 0 FAIL / 3 SKIP** |
| `tests/interop.py --media-seconds 2` | **39 PASS / 0 FAIL / 1 SKIP** (3 aiortc peers, 440/660/880 Hz, 320x240 VP8) |
| `tests/golive.py --media-seconds 2` | **15 PASS / 0 FAIL / 2 SKIP** |
| `tests/moderation.py` | **14 PASS / 0 FAIL / 0 SKIP** |
| `voice_contract.py --dll Spacebar.API/bin/Debug/net11.0/Spacebar.Server.dll` | **63 checks passed** |

**Go Live / stream rooms.** `tests/golive.py` joins the same user into three
different `stream` rooms with three peers; none is evicted (a second
guild-voice join would evict the first, asserted by the IPC self-test). A
streamer in `stream-1` publishes Opus + VP8 and two viewers in `stream-2` and
`stream-3` subscribe across rooms. The subscribe reply carries the publisher's
SSRC for both kinds, the viewer decodes the 440 Hz tone and 320x240 VP8 frames,
and leaving the streamer removes the cross-room subscription (re-subscribe is
`publisher not found`) while the viewer IPC stays healthy. Room policy and
cleanup are also covered in-process by `SfuIpcSelfTest`
(`Spacebar.Sfu/Core/SfuEngine.cs`, `Core/SfuRoom.cs`).

**Moderation media effects.** `tests/moderation.py` measures the SFU's
per-subscription forwarding counters plus decoded media:
`blockAudio` stops audio forwarding (88 -> 88 packets) while video keeps
flowing; unblocking resumes it (88 -> 128). `blockVideo` stops video forwarding
(445 -> 445) while audio keeps flowing; unblocking resumes it (447 -> 495).
`deaf` stops inbound audio to the moderated subscriber (429 -> 429) while video
keeps flowing; undeafing resumes it (429 -> 469). The self-test additionally
covers unblocking and that deaf does not stop video. `SfuTrack.Blocked` is
separate from the `stop-publish` `Paused` flag, so unblocking never resumes a
stopped track (`Spacebar.Sfu/Core/SfuTrack.cs`, `Core/SfuRoom.cs`,
`Media/SfuRtpForwarder.cs`).

**Video end-to-end.** aiortc publishes a real VP8 track (H264 is selectable with
`--video-codec h264`), the SFU forwards it and the subscriber decodes 320x240
frames (69 frames in the Go Live run, 71 in interop). The offer answer now
includes `videoCodec` (`SfuIpcPayload.VideoCodec`, from
`SfuPeer.SelectedVideoCodec`), and the harnesses assert it is `VP8` when VP8 was
requested. Subscribe replies assert the SSRC is the publisher's.

**RTX/NACK caveat.** RTX negotiation, RFC 4588 wrapping, per-layer resend
buffers and NACK -> RTX are proven deterministically by the self-test and the
simulcast harness. In a real aiortc session, a forced 5-packet gap does make
aiortc emit a NACK (`nackCount=1`), but SIPSorcery routes NACK by matching
`MediaSSRC` to the stream's `LocalTrack.Ssrc`; the SFU deliberately preserves
the publisher SSRC on egress, so that NACK is discarded before
`MediaStream.OnNackReceived` or `OnReceiveReportByIndex` fires
(`Spacebar.Sfu/Media/SfuRtcpHandler.cs`). End-to-end NACK -> RTX is therefore
`unverified:` in golive.py, not failed, and is a SIPSorcery architecture limit
rather than an SFU bug. aiortc also does not offer RTX for these m-lines, so the
live RTX lines are only exercised by `tests/simulcast_rtx.py`.

## 6. Lessons and risks

- **mediasoup-webrtc is a demo, not a reference implementation.** README says
  video is broken (`README.md:4`); codec selection is hard-coded H264; the port
  is 9999; there is no simulcast, audio-level observer, keyframe request or
  renegotiation; video consumers resume on a timer. Copy its data model, not its
  shortcuts.
- **medooze is an engine, not a Spacebar server.** It provides Endpoint,
  Transport, streams, transponders and SDP managers; the gateway must still do
  rooms, auth, opcodes, SSRC exchange and DAVE. Its README does not list Windows,
  and the build compiles a large native library (`binding.gyp`).
- **Pion is the only end-to-end wired backend in C#, but its Go SFU has no
  Windows IPC listener** (`pion-sfu/ipc.go:38-45`), and SFU media is still
  unverified in the snapshot (`Parity.md:73`, `101`).
- **Three different downstream models are in play** (multiplex track preserving
  publisher SSRC; consumer per producer; transponder per subscription). Pick one
  and make the SSRC/PT/extmap maps the single source of truth.
- **Per-subscriber mapping is where interop breaks**, not ICE or DTLS. Budget
  real test time for MID/extmap/PT/RTX.
- **DAVE limits what the SFU can observe.** Opaque payloads mean speaking
  detection, layer selection and keyframe heuristics cannot rely on content
  inspection.
- **Resume is a gateway feature that constrains the SFU's lifetime model.** If
  the SFU tears down on socket close, RESUME cannot work.
- **ICE-lite is not "no ICE".** The SFU must still validate the remote ICE
  credentials and consent, and the answer must carry a usable candidate.
- **One UDP port is much friendlier to NAT and firewalls** than a large port
  range; medooze and Pion both use one mux, and mediasoup supports it through
  `WebRtcServer` (`mediasoup-fork:WebRtcServer.ts:12-28`, `250`).

## 7. Quick recommendations for the native C# SFU

- Model: `Room -> Participant -> Producer(kind, encodings) -> Consumer(per subscriber)`,
  with `Transport` per participant and a shared `WebRtcServer`-style UDP mux.
- Keep a per-subscriber `SsrcMap` and `RtpMapping` (PT + extmap) and make
  `getOutgoingStreamSSRCsForUser` read only from it.
- Implement the `SignalingDelegate` contract exactly, and keep moderation,
  native UDP and keyframe as internal extensions.
- Use the Pion IPC adapter only behind its provider flag; never leak IPC types
  into the native SFU.
- Treat DAVE as an opaque pass-through and keep resume above the media plane.
