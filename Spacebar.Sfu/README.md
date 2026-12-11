# Spacebar.Sfu

Native C# SFU core built on SIPSorcery 10.0.21. It speaks the same IPC as the Go
pion-sfu (4-byte big-endian length + UTF-8 JSON, 10 MiB cap), so the existing
Spacebar.API/Util/Pion adapter and PionIpcClient need no changes.

## Build and run

```powershell
dotnet build Spacebar.sln --artifacts-path .artifacts
dotnet run --project Spacebar.Sfu --artifacts-path .artifacts -- --self-test
dotnet run --project Spacebar.Sfu --artifacts-path .artifacts -- --ipc /tmp/sfu-ipc.sock --public-ip 203.0.113.10 --port-min 50000 --port-max 50100
```

Options: --ipc <unix-socket-path>, --pipe <name>, --public-ip, --port-min,
--port-max, --cert <pfx>, --cert-password, --room-types, --self-test, --test-hooks.
On Windows the default endpoint is the named pipe sfu-ipc; --ipc still accepts an
AF_UNIX path. The DTLS certificate is generated when --cert is absent.

## IPC operations

join, leave, offer, publish, stop-publish, subscribe, unsubscribe, moderate,
keyframe, native, ping (also a bare envelope type "ping"), plus the unsolicited
connected frame. moderate, native and keyframe are C#-owned extensions: the pinned
Go dispatcher has no cases for them. The offer answer optionally carries
`videoCodec`. `stats` (always) and `drop` (only with `--test-hooks`) are
diagnostic extensions used by the Python harnesses.

## Status

Implemented: IPC framing/correlation; rooms/peers/tracks; SDP offer/answer with Opus + H264/VP8;
ICE/DTLS; connected event; SSRC bookkeeping; RTP ingress demux by peer+SSRC; per-subscriber
payload-type rewrite with publisher SSRC/sequence/timestamp/marker preserved; bounded pacing;
RTCP PLI/FIR relay; NACK resend buffer; moderation; keyframe rate limiting; audio-level observer;
unsubscribe/resubscribe; reconnect.

Simulcast/RID and RTX (2026-12-10):
- Offers are parsed for a=simulcast:send, a=rid:... send, a=ssrc-group:SIM and the RID /
  repaired-RID extmap ids. The answer mirrors a=simulcast:recv, a=rid:... recv,
  a=ssrc-group:SIM and the RID extmaps.
- Each publisher video track keeps one SfuLayer per RID/SSRC (quality rank, own resend
  buffer, last-keyframe cache). Incoming packets are mapped by RID header extension first,
  then SSRC. A subscription selects one layer (default: highest); subscribe accepts an
  optional rid or quality and a second subscribe with either switches layers and sends a
  PLI. Only the selected layer is forwarded; its SSRC/sequence/timestamp are preserved.
- RTX is negotiated in the answer (a=rtpmap rtx/90000, a=fmtp apt=, a=ssrc-group:FID).
  A NACK is answered with an RFC 4588 packet (RTX PT/SSRC, 2-byte OSN, original payload),
  falling back to a plain resend when RTX was not negotiated. A packet missing from every
  buffer triggers a NACK-to-publisher and a PLI. Incoming publisher RTX is depacketised by
  OSN when the original is still buffered.
- Optional sequence-number translation across a layer switch (SfuOptions.TranslateSequenceNumbers,
  off by default).

Verification:
- `--self-test`: PASS, 99 assertions (IPC, rooms, 3-peer media, moderation, 3-layer
  simulcast/switch/keyframe-cache/RTX, DAVE-opaque RTX, DAVE header preservation, NACK demux
  registration + peer-level MediaSSRC routing, a=rid/fmtp limit parsing)
- `tests/simulcast_rtx.py`: **111 PASS / 0 FAIL / 0 SKIP** (self-test + live IPC simulcast answer)
- `tests/interop.py --signalling-only`: **31 PASS / 0 FAIL / 3 SKIP**
- `tests/interop.py --media-seconds 2`: **39 PASS / 0 FAIL / 1 SKIP** (3 aiortc peers, 440/660/880 Hz,
  320x240 VP8, PLI, unsubscribe, leave, reconnect)
- `tests/golive.py --media-seconds 2`: **17 PASS / 0 FAIL / 1 SKIP** (Go Live stream rooms,
  cross-room publish/subscribe, decoded audio+video, forced gap -> aiortc NACK -> SFU resend;
  the remaining SKIP is aiortc not offering an RTX payload type, so the live path is a plain
  resend and RFC 4588 wrapping is asserted by the self-test)
- `tests/moderation.py`: **14 PASS / 0 FAIL / 0 SKIP** (blockAudio/blockVideo/deaf and unblocking)

Known limitations:
- Simulcast layer discovery is best-effort. RID from the RTP header extension is authoritative;
  SSRC-only simulcast maps by `a=ssrc-group:SIM` order; without either, layers are ranked by
  arrival order. Quality ranks come from RID names (low/mid/high) or the announcement order.
- The answer mirrors the offer's RID/SIM lines and advertises one RTX SSRC per peer (`a=ssrc-group:FID`
  with the master-track SSRC). Because the SFU multiplexes publishers on one m-line, all RTX for a
  subscriber shares that SSRC; the 2-byte OSN still identifies the original packet. RTX is SRTP
  protected like any other packet, but RTX under DAVE (which authenticates RTP headers) is unverified.
- Sequence translation across a layer switch is optional and off by default; it only matters for a
  client that shares one jitter buffer across SSRCs, since layers keep their own SSRC.
- `max_framerate`/`max_resolution`: parsed, not enforced. SIPSorcery 10.0.21 models
  `a=fmtp` only as an opaque string on `SDPAudioVideoMediaFormat.Fmtp` and does not model
  `a=imageattr` or `a=rid` restrictions at all, so `SipsorceryMedia.ParseOffer` parses the
  raw offer text: video fmtp parameters (`max-framerate`/`max-fps`, `max-resolution`,
  `max-fs`, ...) into `SdpOfferInfo.VideoFmtpParameters` and per-layer `a=rid`
  restrictions (`maxwidth`/`maxheight`/`max-fps`) into `SfuLayer.MaxWidth/MaxHeight/
  MaxFramerate`. They are advisory publisher declarations: the SFU forwards opaque encoded
  packets and cannot transcode, resize or frame-drop to a declared limit without corrupting
  inter-frame references (only the publisher encoder can honour them); subscribers pick a
  layer instead. Discord's own `VideoStream.max_framerate/max_resolution` are relayed by the
  API adapter (`VoiceEndpoint` constants), not carried over SFU IPC, and the Go SFU likewise
  forwards regardless of them.
- ICE-lite is advertisement-only, and there is no single-UDP-mux across peers (both
  SIPSorcery 10.0.21 limits, documented rather than faked):
  - ICE-lite: SIPSorcery parses `a=ice-lite` from a remote offer only to force the
    controlling role and never emits it or runs a lite agent (no equivalent of Pion's
    `SetLite(true)` / `SetIncludeLoopbackCandidate`); its `RtpIceChannel` always gathers
    candidates and runs connectivity checks. `PostProcessAnswer` textually inserts
    `a=ice-lite` so the answer shape matches the Go SFU/adapter, but functionally the peer
    runs full ICE as the controlled agent (the `IsController` reflection flip in
    `CreateAnswerAsync`). Clients must tolerate the extra checks; aiortc/browsers do, as the
    suites above show.
  - Single UDP mux: `RTCPeerConnection` is constructed media- and RTCP-multiplexed *within*
    one peer (one `RtpIceChannel` socket, `a=rtcp-mux`), but every peer owns its own channel
    bound to a port from `--port-min/--port-max`. SIPSorcery exposes no API to inject a shared
    socket or a pre-demux packet tap keyed by ICE ufrag, so the Go SFU's one-socket-for-all-peers
    mux cannot be reproduced without forking its socket layer. Peer count is therefore bounded
    by the configured port range (roughly one even port pair per peer), on top of the one
    downstream m-line per kind described below.
- The SFU multiplexes all publishers of a media kind onto one downstream m-line and preserves the
  publisher SSRC, matching the Go SFU. aiortc keys its jitter buffer by sequence number rather than
  SSRC, so it cannot decode two publishers on one m-line; browsers demux by SSRC. The harness uses
  one observer per publisher and marks the multi-SSRC decode SKIP.
- The PLI test is a late-subscriber approximation (no packet-loss injection).
- NACK routing is fixed (SFU-S01). SIPSorcery's `RTPSession` only resends (and only raises
  `OnReceiveReportByIndex`) when `GetMediaStream(MediaSSRC)` finds a stream whose
  `LocalTrack.Ssrc` matches or whose `SdpSsrc` contains the SSRC; egress preserves the
  publisher SSRC, so a receiver NACK was discarded before any SFU handler ran. The SFU now
  registers every forwarded publisher/layer SSRC in the subscriber egress track's `SdpSsrc`
  (`SfuPeer.RegisterEgressDemuxSsrcs`, called at subscribe/switch in `SfuEngine` and lazily
  on first fan-out in `SfuRtpForwarder`); SDP generation uses `LocalTrack.Ssrc` only, so no
  extra `a=ssrc` lines appear. The delivered NACK is then mapped back via
  `SfuRtcpHandler.TrackResolver` (engine `FindTrackBySsrc`) to the subscription and answered
  from the resend buffer with RFC 4588 RTX when negotiated, plain resend otherwise. Receiver
  PLI/FIR delivered the same way now reach the relay too. Verified live: `tests/golive.py`
  forced-gap check (aiortc `nackCount=1` -> SFU `nacks 0->1`, `resends 0->5`) plus
  self-test peer-level assertions.
- For a DAVE/E2EE track the per-subscriber header rewrite is bypassed entirely: the publisher's
  payload type, header-extension ids (MID/RID), CSRCs and sequence number are preserved, because
  libdave authenticates the header as associated data. The subscriber must therefore accept the
  publisher's PT/extmap layout; sequence translation across a layer switch is disabled for these
  tracks. Clear-media rewriting is unchanged.
- Reconnect is kill/restart/rejoin; peer state is discarded on disconnect.

## SIPSorcery 10.0.21 API notes

The design doc was written against SIPSorcery master; 10.0.21 differs:

- RTCPeerConnection(RTCConfiguration configuration, int bindPort = 0, PortRange portRange = null, bool videoAsPrimary = false).
- RTCConfiguration.certificates2 is List<RTCCertificate2>; RTCCertificate2.Certificate
  is a BouncyCastle X509Certificate and PrivateKey is an AsymmetricKeyParameter.
- RTCConfiguration.X_BindAddress, iceServers, X_UseRtpFeedbackProfile and
  X_GatherTimeoutMs are fields.
- pc.setRemoteDescription(RTCSessionDescriptionInit) returns SetDescriptionResultEnum;
  pc.createAnswer(RTCAnswerOptions) returns RTCSessionDescriptionInit;
  pc.localDescription.sdp is an SDP, not a string.
- RtpIceChannel.IsController has an internal setter. 10.0.21 forces the answerer to
  controlling for an offer, so this project flips it back to controlled by reflection.
- For an offer, 10.0.21 always answers a=setup:active (DTLS client) regardless of the
  remote setup line. That is compatible with the adapter's compact answer, which omits
  a=setup (RFC 4145 defaults an answer to active).
- `a=rid` and `a=simulcast` are not modelled: the SDP parser stores them in
  `SDPMediaAnnouncement.ExtraMediaAttributes`. The RID extmap is not in
  `HeaderExtensions` either, because `RTPHeaderExtension.GetRTPHeaderExtensionCore` only knows
  a fixed URI set. Spacebar.Sfu parses both from the raw offer text itself.
- `a=ssrc-group` collapses into one `SsrcGroupID` + `SsrcAttributes` field, so SIM and FID cannot
  both be represented by the SDP object. The answer is post-processed as text to add
  `a=simulcast:recv`, `a=rid:... recv`, `a=extmap` for RID, `a=ssrc-group:SIM` and
  `a=rtpmap/a=fmtp/a=ssrc-group:FID` for RTX.
- SIPSorcery does not negotiate RTX: it parses `rtx/90000` in an offer but never emits an RTX
  format in the answer, and its NACK path only resends original packets. The SFU adds the
  answer lines and wraps retransmissions (RFC 4588) itself.
- RTCP demux: `RTPSession.OnReceiveRTCPPacket` calls `MediaStream.ResendLostPackets` only when
  `MediaSSRC == LocalTrack.Ssrc`, and raises `OnReceiveReportByIndex` only when
  `GetMediaStream(compound)` finds a stream (matching `LocalTrack.Ssrc` or an `SdpSsrc` entry).
  The SFU therefore registers forwarded publisher SSRCs in the egress track's `SdpSsrc`
  (see Known limitations, NACK routing).
- ICE-lite/single-mux: see Known limitations. `RtpIceChannel` has no lite mode and
  `RTCPeerConnection` always creates its own per-peer socket; there is no shared-socket or
  ufrag-demux injection point.


## IPC note for the API adapter (video codec)

`PionSignalingAdapter.OnOfferAsync` now derives the compact answer's `m=audio`/`a=rtcp`
port from the answer's `a=candidate` line and the reported video codec from the answer's
video `a=rtpmap` (VP8/VP9/H264), falling back to `H264`.

If the SFU wants to report the codec without the adapter re-parsing SDP, add an optional
`videoCodec` field (camelCase; the adapter also accepts `video_codec`) to the offer
response payload, set from `SfuPeer.SelectedVideoCodec`. It is purely optional: the
adapter already falls back to SDP and then H264, and the field is null-suppressed so it does
not change existing frames.
