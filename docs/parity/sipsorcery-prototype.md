# SIPSorcery as an SFU media engine - feasibility spike

**Verdict: yes for a small mesh/SFU forwarder.** One .NET process hosted three
`RTCPeerConnection`s (one per aiortc client, 3 audio + 3 video m-lines each),
forwarded raw RTP between them, rewrote SSRC/payload type, and relayed RTCP PLI/FIR.
All three aiortc peers decoded both other peers' tones, and all three decoded
320x240 VP8 video from both publishers.

This directory is a throwaway clone of SIPSorcery plus a `prototype/` folder. Nothing
was committed and `spacebar-cs-snapshot` was not touched.

## Environment

| Component | Version |
|---|---|
| OS | Windows (win32) |
| .NET SDK | 11.0.101 (runtimes 8/9/10/11 installed) |
| SIPSorcery | 10.0.21, commit `98d0e46bfd20736bbceaf4ae64a7ebea65229923` (2026-12-09) |
| Target framework used | `net10.0` (library has netstandard2.0 ... net10.0 TFMs; runs fine on the net11 runtime) |
| aiortc | 1.17.2 |
| PyAV | 19.0.2 |
| NumPy | 2.5.5 |
| Python | 3.15.2 |

SIPSorcery does not target net11 yet, but `dotnet build src/SIPSorcery/SIPSorcery.csproj -f net10.0`
succeeds under SDK 11 and the resulting app runs on the net11 runtime.

## Layout

```
sipsorcery-sfu/                 cloned SIPSorcery repository (git clone --depth 1)
  src/SIPSorcery/              library under test
  prototype/
    SfuPrototype/              C# console SFU (Program.cs, SfuPrototype.csproj)
    client.py                  3-peer aiortc client (audio, --video for video)
    README.md                  this report
```

## Build and run

```powershell
cd sipsorcery-sfu
dotnet build srcSIPSorcerySIPSorcery.csproj -f net10.0 -c Release
cd prototypeSfuPrototype
dotnet build -c Release
# terminal 1
.inRelease
et10.0SfuPrototype.exe --seconds 45 --peers 3
# terminal 2 (audio)
python ..client.py --seconds 10
# terminal 2 (audio + 320x240 video)
python ..client.py --video --seconds 16
# force a PLI and drop the first video packet to prove keyframe recovery
$env:SFU_FORCE_PLI='1'; python ..client.py --video --seconds 16
```

The C# process listens for newline-delimited JSON on `127.0.0.1:9000`:
client sends `{id, offer, video}`, server replies `{type:"answer", sdp}`.
ICE is non-trickle: aiortc waits for gathering to complete and SIPSorcery answers with
`X_WaitForIceGatheringToComplete = true`.

## Results

### Audio (3 peers, 440/660/880 Hz)

Client log from the successful run:

```
[B] decoded remote 440 Hz ...  [B] decoded remote 880 Hz ...
[B] AUDIO OK, decoded all remote tones [440, 880]
[C] decoded remote 440 Hz ...  [C] decoded remote 660 Hz ...
[C] AUDIO OK, decoded all remote tones [440, 660]
[A] decoded remote 660 Hz ...  [A] decoded remote 880 Hz ...
[A] AUDIO OK, decoded all remote tones [660, 880]
```

Server side: each publisher's RTP was received on its publish m-line (index 2) and
forwarded to the two subscribers, e.g.:

```
[sfu] B: RX audio idx=2 ssrc=0DB8A6C4 pt=96 seq=7376 ts=3103227709 len=405
[sfu] FWD B->A@0 ssrc=0000A000 pt=96 seq=7376 ...
[sfu] FWD B->C@1 ssrc=0000A201 pt=96 seq=7376 ...
[sfu] A: RX audio idx=2 ssrc=0A99C7FE pt=96 ...
```

### Video (3 peers, VP8 320x240)

```
[A] decoded remote video 320x240 (yuv420p)
[B] decoded remote video 320x240 (yuv420p)
[C] decoded remote video 320x240 (yuv420p)
... (each peer decodes both publishers)
```

With `SFU_FORCE_PLI=1` the first video packet of each pair is dropped and a PLI is
sent to the publisher. Publishers answered with a fresh keyframe (sequence number
jumped, VP8 keyframe bit detected) and all peers still decoded 320x240. aiortc's own
PLIs were also received and relayed:

```
[sfu] B: RTCP PLI target=0000B100
[sfu] B: forwarded keyframe request to A ssrc=4F643C9E
[sfu] KEYFRAME A seq=20266 ssrc=4F643C9E count=4
```

## How the prototype works

* 3 clients; each offer has `m=audio` x3 then `m=video` x3:
  two receive m-lines per media type, then one send m-line.
* SIPSorcery answers with one `RTCPeerConnection` per client, all m-lines
  BUNDLEd on one UDP socket from a `PortRange`.
* Received RTP is read from each media stream's `OnRtpPacketReceivedByIndex`.
* Forwarding calls `subscriber.AudioStreamList[slot].SendRtpRaw(payload, ts, marker, pt, seq)`.
  `SendRtpRaw` builds a fresh RTP header from the subscriber stream's local track
  (its own SSRC), so the publisher SSRC is replaced and the payload type is the one the
  subscriber negotiated.
* PLI/FIR from a subscriber is mapped from its local SSRC back to the publisher and
  re-sent with `publisher.Pc.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(...))`.

## API cheat sheet (SIPSorcery 10.0.21)

| Need | API |
|---|---|
| Peer connection + UDP port range | `new RTCPeerConnection(RTCConfiguration, int bindPort = 0, PortRange portRange = null)` |
| Port range | `new SIPSorcery.Sys.PortRange(startEven, end, shuffle: true)` |
| Bind address | `RTCConfiguration.X_BindAddress` (e.g. `IPAddress.Loopback`) |
| STUN/TURN | `RTCConfiguration.iceServers` |
| Certificate | auto self-signed ECDSA; supply `RTCConfiguration.certificates2` to reuse one |
| Apply remote offer | `pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp })` returns `SetDescriptionResultEnum` |
| Create answer | `pc.createAnswer(new RTCAnswerOptions { X_WaitForIceGatheringToComplete = true })` |
| Apply answer | `await pc.setLocalDescription(answer)` |
| Add local track | `pc.addTrack(new MediaStreamTrack(SDPMediaTypesEnum.audio, false, formats, MediaStreamStatusEnum.SendOnly))` |
| Local track SSRC | `MediaStreamTrack.Ssrc { get; set; }` |
| Streams | `pc.AudioStreamList`, `pc.VideoStreamList` (public `List<T>`) |
| Per-stream local/remote | `stream.LocalTrack`, `stream.RemoteTrack` (public setters) |
| Attach shared socket | `stream.AddRtpChannel(pc.GetRtpChannel())` |
| Receive RTP | `stream.OnRtpPacketReceivedByIndex += (index, ep, media, RTPPacket pkt) => ...` |
| Send raw RTP | `stream.SendRtpRaw(byte[] payload, uint timestamp, int marker, int pt, ushort seq)` |
| RTCP receive | `stream.OnReceiveReportByIndex += (index, ep, media, RTCPCompoundPacket) => ...` |
| RTCP send | `pc.SendRtcpFeedback(SDPMediaTypesEnum.video, RTCPFeedback)` |
| PLI | `new RTCPFeedback(senderSsrc, mediaSsrc, PSFBFeedbackTypesEnum.PLI)` |
| FIR | `RTCPFeedback.CreateFullIntraRequest(senderSsrc, targetSsrc, seq)` |
| ICE role | `pc.GetRtpChannel().IsController` (`RtpIceChannel`) |
| Peer state | `pc.onconnectionstatechange`, `pc.oniceconnectionstatechange` |

`RTPPacket.Header` exposes `SyncSource`, `PayloadType`, `SequenceNumber`,
`Timestamp`, `MarkerBit`; `RTPPacket.Payload` is the codec payload.

## Minimal skeleton

```csharp
var config = new RTCConfiguration
{
    iceServers = new List<RTCIceServer>(),
    X_BindAddress = IPAddress.Loopback,          // or Any / public IP
};
var pc = new RTCPeerConnection(config, 0, new PortRange(12000, 12120, shuffle: true));

pc.oniceconnectionstatechange += s => Console.WriteLine($"ICE {s}");

var res = pc.setRemoteDescription(new RTCSessionDescriptionInit
{
    type = RTCSdpType.offer,
    sdp = offerSdp,
});
if (res != SetDescriptionResultEnum.OK) throw new Exception(res.ToString());

// The offer's send m-line got an inactive placeholder; answer it recvonly.
int pub = 2; // index of the m-line with a=sendonly (detect via RemoteTrack.StreamStatus)
pc.AudioStreamList[pub].LocalTrack = new MediaStreamTrack(
    SDPMediaTypesEnum.audio, false,
    pc.AudioStreamList[pub].RemoteTrack.Capabilities.ToList(),
    MediaStreamStatusEnum.RecvOnly);

// One outgoing track per receive m-line. Assign directly to the stream: addTrack()
// would append a new m-line if every stream already has a local track.
int slot = 0;
foreach (int i in Enumerable.Range(0, pc.AudioStreamList.Count).Where(i => i != pub))
{
    var stream = pc.AudioStreamList[i];
    var track = new MediaStreamTrack(
        SDPMediaTypesEnum.audio, false,
        stream.RemoteTrack.Capabilities.ToList(),
        MediaStreamStatusEnum.SendOnly);
    track.Ssrc = (uint)(0xA000 + slot);
    stream.LocalTrack = track;

    // A recvonly m-line has no RTCP session and no RTP channel of its own.
    if (stream.RtcpSession == null || stream.RtcpSession.IsClosed)
    {
        stream.RtcpSession = null;
        stream.CreateRtcpSession("sfu");
        stream.RtcpSession.Start();
    }
    if (stream.GetRTPChannel() == null) stream.AddRtpChannel(pc.GetRtpChannel());

    // Forward publisher RTP to this slot.
    stream.OnRtpPacketReceivedByIndex += (idx, ep, media, pkt) => { /* see OnRtp above */ };
    slot++;
}

var answer = pc.createAnswer(new RTCAnswerOptions { X_WaitForIceGatheringToComplete = true });
await pc.setLocalDescription(answer);
Console.WriteLine(answer.sdp);
```

Forwarding one packet (inside the receive handler):

```csharp
stream.SendRtpRaw(pkt.Payload, pkt.Header.Timestamp, pkt.Header.MarkerBit,
                  subscriberPayloadType, pkt.Header.SequenceNumber);
```

## Pitfalls found (with evidence)

1. **`addTrack` after `setRemoteDescription` appends m-lines instead of filling them.**
   `setRemoteDescription` puts an inactive placeholder `LocalTrack` on every m-line
   (`RTPSession.cs` ~1369). `GetNextAudioStreamByLocalTrack` then finds no free stream and creates a
   new one: a 3-line offer got a 4-line answer, then 5 lines for the next client, and aiortc
   rejected it with `ValueError: Media sections in answer do not match offer`.
   Fix: assign `stream.LocalTrack = track` yourself on the intended m-line.

2. **Answer m-line order is grouped by media type.** SIPSorcery emits all audio streams then all
   video streams (`GetMediaStreams()`). If the offer interleaves audio/video, the answer's
   `(kind, mid)` sequence won't match and aiortc rejects it. The client must offer
   `a,a,a,v,v,v` (create all transceivers in that order).

3. **A receive-only m-line has no RTP channel and its RTCP session is closed.**
   With m-line 2 as the client's send line, m-lines 0/1 got `a=inactive` and a closed RTCP session;
   `SendRtpRaw` silently did nothing (`GetRTPChannel()` was null) and aiortc never bound the
   second track (no `a=ssrc`). Fix: reopen the RTCP session and call
   `AddRtpChannel(pc.GetRtpChannel())`. After that both remote tones decoded.

4. **`RTPSession.OnRtpPacketReceivedByIndex` did not fire in this setup.** Subscribing to the
   aggregate event yielded nothing, while subscribing directly to each `MediaStream`'s
   `OnRtpPacketReceivedByIndex` worked. The prototype uses the per-stream events.

5. **ICE nominated endpoint vs actual RTP source on a multi-homed host.** With the machine's
   LAN/VPN addresses, ICE nominated `100.65.73.114:49778` but aiortc sent RTP from
   `5.175.249.56:49784`; SIPSorcery dropped every packet:
   `RTP packet with SSRC ... received from unrecognised end point`. Pinning both ends to
   loopback (`X_BindAddress = IPAddress.Loopback` and
   `aioice.ice.get_host_addresses = lambda ...: ['127.0.0.1']`) fixed it.

6. **Payload-type collisions in BUNDLE.** aiortc's video offer uses PT 101 for H264 while
   SIPSorcery added PT 101 for audio telephone-event. SIPSorcery warns (RFC 8843 9.1.1) but
   proceeds. A real deployment should remove telephone-event or renumber codecs.

7. **`SendRtpRaw` takes a payload, not a whole RTP packet.** It rebuilds the header from the
   stream's local track (SSRC), timestamp/marker/PT/seq arguments, and negotiated header
   extensions (MID). That is exactly what an SFU needs for SSRC/PT rewriting, but header
   extensions from the publisher (abs-send-time, transport-cc, audio level) are dropped.

8. **DTLS role:** SIPSorcery answered aiortc's `actpass` with `a=setup:active` (it becomes the
   DTLS client). It works with aiortc, but browsers/SFU deployments should know the answerer
   is active by default.

9. **ICE is a full implementation, not ICE-lite.** `RtpIceChannel` performs connectivity
   checks and nomination; when answering a normal offer it stays controlled. There is no
   `ice-lite` switch (the SDP constant exists but is only parsed). A lite-style SFU
   deployment gets extra checks, but interoperability is fine.

10. **Port range is RTP pairs.** `PortRange` hands out even ports (RTP) with the next odd port
    for RTCP; with `a=rtcp-mux` only the even port is used. The prototype used
    `12000-12040` and saw ports 12002...12038.

11. **Certificate:** each `RTCPeerConnection` generates a fresh self-signed ECDSA certificate
    by default. For a real SFU, generate one `RTCCertificate2` and put it in
    `RTCConfiguration.certificates2` so all client connections share a fingerprint.

12. **Video keyframes:** raw forwarding does not create keyframes. A late subscriber needs a
    keyframe request. Relaying PLI/FIR works (verified), and `SendRtcpFeedback` can also
    request one proactively. Without it a subscriber that misses the first keyframe never decodes.

## Mapping to the `spacebar-webrtc-types` contract

| Contract | Prototype / SIPSorcery |
|---|---|
| `start(public_ip, portMin, portMax)` | `RTCConfiguration.X_BindAddress` + `new PortRange(portMin, portMax, shuffle: true)` |
| `join(roomId, userId, ws, type)` | `Peer` object + TCP JSON signalling (a WebSocket would be the production transport) |
| `onOffer(client, offer, codecs)` | `setRemoteDescription(offer)` -> `createAnswer()` -> `setLocalDescription` |
| `onClientClose(client)` | `pc.Close(reason)` |
| `publishTrack(type, ssrc)` | The client's send m-line; the publisher SSRC is learned from RTP (can be pre-set with `initIncomingSSRCs`) |
| `subscribeToTrack(user, type)` | Pre-allocated receive m-line + local track; mapping in `AudioSlotForPeer`/`VideoSlotForPeer` |
| `getIncomingStreamSSRCs` | `PublisherAudioSsrc`/`PublisherVideoSsrc` (learned) or `RemoteTrack.SdpSsrc` |
| `getOutgoingStreamSSRCsForUser` | `stream.LocalTrack.Ssrc` per slot |
| `initIncomingSSRCs` | Not used; SIPSorcery learns SSRC from the first RTP packet. Can be extended by setting `RemoteTrack.SdpSsrc` |
| `VideoStream.rid` / simulcast | **Not supported.** No simulcast/RID handling in SIPSorcery 10.0.21 (grep found none). |
| `VideoStream.rtx_ssrc` | **Not exposed.** No RTX-specific API; answer only advertises the primary codec. |
| `VideoStream.max_bitrate` | Partly: `MediaStreamTrack.MaximumBandwidth` maps to SDP TIAS. |
| `VideoStream.max_framerate` / `max_resolution` | **Not supported** in SDP generation (no imageattr/max-fr attributes). |
| `Codec.rtx_payload_type` | Not modelled; RTX is not negotiated explicitly. |

## What is missing for a production SFU

* Simulcast/RID layer selection, RTX, and per-layer keyframe handling (SIPSorcery has no RID
  or RTX API; a forwarder would need to parse RID header extensions and rewrite SSRCs itself).
* Congestion control: SIPSorcery has TWCC parsing and NACK resend buffers, but no bandwidth
  estimator/rate allocator.
* A proper renegotiation path: the prototype pre-allocates two receive m-lines per client so
  no renegotiation is needed. `RTCPeerConnection` can create offers/answers again, but
  m-line bookkeeping is application responsibility.
* Sharing one DTLS certificate, TURN for non-host candidates, and a real signalling
  transport (WebSocket) instead of the JSON-over-TCP test harness.
* Packet loss handling: generic NACK is negotiated and SIPSorcery keeps a resend buffer, but
  this prototype does not relay NACK between subscribers and publishers.

## Artifacts

Logs and SDP captures are in `prototype/SfuPrototype/` (`sfu_audio17.log`,
`sfu_video2.log`, `offer_*.sdp`, `answer_*.sdp`). They are generated files from the runs
above; delete them freely.
