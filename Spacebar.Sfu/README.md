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
--port-max, --cert <pfx>, --cert-password, --room-types, --self-test.
On Windows the default endpoint is the named pipe sfu-ipc; --ipc still accepts an
AF_UNIX path. The DTLS certificate is generated when --cert is absent.

## IPC operations

join, leave, offer, publish, stop-publish, subscribe, unsubscribe, moderate,
keyframe, native, ping (also a bare envelope type "ping"), plus the unsolicited
connected frame. moderate, native and keyframe are C#-owned extensions: the pinned
Go dispatcher has no cases for them.

## Status

Implemented: IPC framing/correlation; rooms/peers/tracks; SDP offer/answer with Opus + H264/VP8;
ICE/DTLS; connected event; SSRC bookkeeping; RTP ingress demux by peer+SSRC; per-subscriber
payload-type rewrite with publisher SSRC/sequence/timestamp/marker preserved; bounded pacing;
RTCP PLI/FIR relay; NACK resend buffer; moderation; keyframe rate limiting; audio-level observer;
unsubscribe/resubscribe; reconnect.

Verification:
- `--self-test`: PASS
- `tests/interop.py --signalling-only`: **29 PASS / 0 FAIL / 3 SKIP**
- `tests/interop.py --media-seconds 2`: **37 PASS / 0 FAIL / 1 SKIP** (3 aiortc peers, 440/660/880 Hz,
  320x240 VP8, PLI, unsubscribe, leave, reconnect)

Known limitations:
- No simulcast/RID, no RTX (`rtx_ssrc`), no `max_framerate`/`max_resolution` (SIPSorcery 10.0.21).
- The SFU multiplexes all publishers of a media kind onto one downstream m-line and preserves the
  publisher SSRC, matching the Go SFU. aiortc keys its jitter buffer by sequence number rather than
  SSRC, so it cannot decode two publishers on one m-line; browsers demux by SSRC. The harness uses
  one observer per publisher and marks the multi-SSRC decode SKIP.
- The PLI test is a late-subscriber approximation (no packet-loss injection).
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


## IPC note for the API adapter (video codec)

`PionSignalingAdapter.OnOfferAsync` now derives the compact answer's `m=audio`/`a=rtcp`
port from the answer's `a=candidate` line and the reported video codec from the answer's
video `a=rtpmap` (VP8/VP9/H264), falling back to `H264`.

If the SFU wants to report the codec without the adapter re-parsing SDP, add an optional
`videoCodec` field (camelCase; the adapter also accepts `video_codec`) to the offer
response payload, set from `SfuPeer.SelectedVideoCodec`. It is purely optional: the
adapter already falls back to SDP and then H264, and the field is null-suppressed so it does
not change existing frames.
