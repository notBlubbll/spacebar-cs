// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Security;
using SIPSorcery.Net;
using SIPSorcery.Sys;
using SIPSorceryMedia.Abstractions;

namespace Spacebar.Server;

/// <summary>Codecs and m-line details extracted from a remote offer.</summary>
public sealed record SdpOfferInfo(
    bool HasAudio,
    bool HasVideo,
    int OpusPayloadType,
    int VideoPayloadType,
    int RtxPayloadType,
    string? VideoCodec,
    string? VideoFmtp,
    string Setup,
    int MidExtensionId = 1);

/// <summary>
/// Owns the SIPSorcery WebRTC endpoint factory: one <see cref="RTCPeerConnection"/> per peer,
/// bound to the configured UDP port range, plus SDP normalisation/answer post-processing.
/// SIPSorcery is an endpoint library, not an SFU, so this class deliberately contains only
/// transport/SDP concerns; routing lives in SfuEngine and the forwarder.
/// </summary>
public sealed class SipsorceryMedia : IDisposable
{
    private readonly SfuOptions options;
    private readonly RTCCertificate2? certificate;

    public SipsorceryMedia(SfuOptions options)
    {
        this.options = options;
        certificate = LoadCertificate(options);
    }

    public RTCPeerConnection CreatePeerConnection()
    {
        var config = new RTCConfiguration
        {
            X_BindAddress = IPAddress.Any,
            iceServers = [],
            X_UseRtpFeedbackProfile = true,
            X_GatherTimeoutMs = (int)options.IceGatheringTimeout.TotalMilliseconds,
        };
        if (certificate is not null) config.certificates2 = [certificate];
        return new RTCPeerConnection(config, 0, new PortRange(options.PortMin, options.PortMax));
    }

    public async Task<string> CreateAnswerAsync(SfuPeer peer, string offerSdp, CancellationToken ct)
    {
        var pc = peer.Connection ?? throw new InvalidOperationException("peer connection has not been created");
        var offer = NormalizeOffer(offerSdp);
        var info = ParseOffer(offer);
        EnsurePreOfferTracks(pc, info);

        var result = pc.setRemoteDescription(new RTCSessionDescriptionInit { type = RTCSdpType.offer, sdp = offer });
        if (result != SetDescriptionResultEnum.OK)
            throw new InvalidOperationException($"SIPSorcery rejected the offer: {result}");

        // SIPSorcery 10.0.21 unconditionally makes the answerer the controlling ICE agent for an
        // offer (RTCPeerConnection.setRemoteDescription sets _rtpIceChannel.IsController = true).
        // RtpIceChannel.IsController has only a public getter in this version, so flip it through
        // reflection: the Go SFU is the controlled/lite side and glare breaks interop.
        try
        {
            var channel = pc.GetRtpChannel();
            typeof(RtpIceChannel).GetProperty("IsController")?.SetValue(channel, false);
        }
        catch { /* role stays as SIPSorcery chose */ }

        ConfigureStreams(peer, info);

        var answer = pc.createAnswer(new RTCAnswerOptions { X_WaitForIceGatheringToComplete = true });
        await pc.setLocalDescription(answer);
        await WaitForIceGatheringAsync(pc, ct);

        var sdp = pc.localDescription?.sdp?.ToString() ?? throw new InvalidOperationException("SIPSorcery produced no local answer SDP");
        AssignStreamMids(peer, sdp);
        return PostProcessAnswer(sdp, options.PublicIp, info.MidExtensionId);
    }

    /// <summary>
    /// SIPSorcery rejects a single-m-line offer when the matching stream has no local track
    /// (RTPSession.SetRemoteDescription returns NoMatchingMediaType). Multi-m-line offers skip
    /// that check, but adding one placeholder per offered media type keeps both shapes working;
    /// ConfigureStreams replaces them with direction-correct tracks afterwards.
    /// </summary>
    private void EnsurePreOfferTracks(RTCPeerConnection pc, SdpOfferInfo offer)
    {
        if (offer.HasAudio)
        {
            var pt = offer.OpusPayloadType != 0 ? offer.OpusPayloadType : 111;
            var audioTrack = new MediaStreamTrack(new AudioFormat(pt, "opus", 48000, 2, "minptime=10;usedtx=1;useinbandfec=1"), MediaStreamStatusEnum.SendRecv);
            if (pc.AudioStreamList.Count == 0) pc.addTrack(audioTrack);
            var audioStream = pc.AudioStreamList.FirstOrDefault();
            if (audioStream is { LocalTrack: null }) audioStream.LocalTrack = audioTrack;
        }
        if (offer.HasVideo && offer.VideoCodec is not null)
        {
            var pt = offer.VideoPayloadType != 0 ? offer.VideoPayloadType : 103;
            var videoTrack = new MediaStreamTrack(new VideoFormat(pt, offer.VideoCodec, 90000, offer.VideoFmtp ?? ""), MediaStreamStatusEnum.SendRecv);
            if (pc.VideoStreamList.Count == 0) pc.addTrack(videoTrack);
            var videoStream = pc.VideoStreamList.FirstOrDefault();
            if (videoStream is { LocalTrack: null }) videoStream.LocalTrack = videoTrack;
        }
    }

    /// <summary>
    /// After setRemoteDescription, every m-line gets a local track that matches the remote
    /// direction: remote send becomes local receive (publisher ingress), remote receive
    /// becomes local send (subscriber egress). SIPSorcery only wires a channel/RTCP session
    /// for m-lines it considers active, so receive-only lines are reopened here (prototype
    /// pitfall 3). Local tracks are assigned directly; addTrack would append new m-lines.
    /// </summary>
    private void ConfigureStreams(SfuPeer peer, SdpOfferInfo offer)
    {
        var pc = peer.Connection ?? throw new InvalidOperationException("peer connection has not been created");
        peer.ClearStreams();
        peer.MidExtensionId = offer.MidExtensionId;
        peer.AudioPayloadType = offer.OpusPayloadType != 0 ? offer.OpusPayloadType : 111;
        peer.VideoPayloadType = offer.VideoPayloadType != 0 ? offer.VideoPayloadType : 103;
        peer.RtxPayloadType = offer.RtxPayloadType;
        peer.SelectedVideoCodec = offer.VideoCodec;

        var ssrc = (uint)Random.Shared.Next(0x01000000, 0x7F000000);
        for (var i = 0; i < pc.AudioStreamList.Count; i++)
            ConfigureStream(peer, pc.AudioStreamList[i], SDPMediaTypesEnum.audio, ref ssrc);
        for (var i = 0; i < pc.VideoStreamList.Count; i++)
            ConfigureStream(peer, pc.VideoStreamList[i], SDPMediaTypesEnum.video, ref ssrc);

        peer.AudioMasterTrack = (peer.AudioIngressStreams.FirstOrDefault() ?? peer.AudioEgressStreams.FirstOrDefault())?.LocalTrack;
        peer.VideoMasterTrack = (peer.VideoIngressStreams.FirstOrDefault() ?? peer.VideoEgressStreams.FirstOrDefault())?.LocalTrack;
        if (offer.HasAudio && peer.AudioMasterTrack is null)
            options.WriteLog("Offer has an audio m-line but no usable audio stream was configured.");
        if (offer.HasVideo && peer.VideoMasterTrack is null)
            options.WriteLog("Offer has a video m-line but no usable video stream was configured.");
    }

    private void ConfigureStream(SfuPeer peer, MediaStream stream, SDPMediaTypesEnum mediaType, ref uint ssrc)
    {
        var pc = peer.Connection!;
        var remoteStatus = stream.RemoteTrack?.StreamStatus ?? MediaStreamStatusEnum.Inactive;
        var desired = remoteStatus switch
        {
            MediaStreamStatusEnum.SendOnly => MediaStreamStatusEnum.RecvOnly,
            MediaStreamStatusEnum.RecvOnly => MediaStreamStatusEnum.SendOnly,
            MediaStreamStatusEnum.SendRecv => MediaStreamStatusEnum.SendRecv,
            _ => MediaStreamStatusEnum.Inactive,
        };

        var local = stream.LocalTrack;
        if (local is null || local.StreamStatus != desired || local.Kind != mediaType)
        {
            var capabilities = stream.RemoteTrack?.Capabilities ?? local?.Capabilities ?? [];
            var track = new MediaStreamTrack(mediaType, false, capabilities.ToList(), desired);
            track.Ssrc = ++ssrc;
            if (local is not null)
            {
                foreach (var pair in local.HeaderExtensions) track.HeaderExtensions[pair.Key] = pair.Value;
            }
            stream.LocalTrack = track;
        }

        var canReceive = desired is MediaStreamStatusEnum.RecvOnly or MediaStreamStatusEnum.SendRecv;
        var canSend = desired is MediaStreamStatusEnum.SendOnly or MediaStreamStatusEnum.SendRecv;
        if (canReceive || canSend)
        {
            // A receive-only m-line has no RTCP session and no RTP channel of its own.
            if (stream.RtcpSession is null || stream.RtcpSession.IsClosed)
            {
                stream.RtcpSession = null;
                if (!stream.CreateRtcpSession("sfu"))
                    options.WriteLog($"Could not reopen the RTCP session for {mediaType}[{stream.Index}].");
                else stream.RtcpSession?.Start();
            }
            if (stream.GetRTPChannel() is null) stream.AddRtpChannel(pc.GetRtpChannel());
        }

        if (mediaType == SDPMediaTypesEnum.audio)
        {
            peer.AudioStreams.Add(stream);
            if (canReceive) peer.AudioIngressStreams.Add(stream);
            if (canSend) peer.AudioEgressStreams.Add(stream);
        }
        else
        {
            peer.VideoStreams.Add(stream);
            if (canReceive) peer.VideoIngressStreams.Add(stream);
            if (canSend) peer.VideoEgressStreams.Add(stream);
        }
    }

    /// <summary>SIPSorcery groups answer m-lines by media type, so mids map in that order too.</summary>
    private static void AssignStreamMids(SfuPeer peer, string sdp)
    {
        var mids = new List<string>();
        foreach (var line in sdp.Replace("\r\n", "\n").Split('\n'))
            if (line.StartsWith("a=mid:", StringComparison.Ordinal)) mids.Add(line["a=mid:".Length..].Trim());
        var cursor = 0;
        foreach (var stream in peer.AudioStreams)
            peer.StreamMids[(true, stream.Index)] = cursor < mids.Count ? mids[cursor++] : stream.Index.ToString();
        foreach (var stream in peer.VideoStreams)
            peer.StreamMids[(false, stream.Index)] = cursor < mids.Count ? mids[cursor++] : stream.Index.ToString();
    }

    public static SdpOfferInfo ParseOffer(string sdp)
    {
        var lines = sdp.Replace("\r\n", "\n").Split('\n');
        string? media = null;
        var rtpmaps = new Dictionary<int, string>();
        var fmtps = new Dictionary<int, string>();
        var audioRtpmaps = new Dictionary<int, string>();
        var videoRtpmaps = new Dictionary<int, string>();
        var videoFmtps = new Dictionary<int, string>();
        var setup = "actpass";
        var hasAudio = false;
        var hasVideo = false;
        var midExtensionId = 1;

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("m=audio", StringComparison.Ordinal)) { media = "audio"; hasAudio = true; continue; }
            if (line.StartsWith("m=video", StringComparison.Ordinal)) { media = "video"; hasVideo = true; continue; }
            if (line.StartsWith("m=", StringComparison.Ordinal)) { media = "other"; continue; }
            if (line.StartsWith("a=setup:", StringComparison.Ordinal)) { setup = line["a=setup:".Length..]; continue; }
            if (line.StartsWith("a=extmap:", StringComparison.Ordinal) &&
                line.Contains("urn:ietf:params:rtp-hdrext:sdes:mid", StringComparison.Ordinal))
            {
                var value = line["a=extmap:".Length..];
                var space = value.IndexOf(' ');
                if (space > 0 && int.TryParse(value[..space], out var midId)) midExtensionId = midId;
                continue;
            }
            if (line.StartsWith("a=rtpmap:", StringComparison.Ordinal))
            {
                var value = line["a=rtpmap:".Length..];
                var space = value.IndexOf(' ');
                if (space <= 0) continue;
                if (!int.TryParse(value[..space], out var pt)) continue;
                var encoding = value[(space + 1)..];
                if (media == "audio") audioRtpmaps[pt] = encoding;
                else if (media == "video") videoRtpmaps[pt] = encoding;
                rtpmaps[pt] = encoding;
            }
            else if (line.StartsWith("a=fmtp:", StringComparison.Ordinal))
            {
                var value = line["a=fmtp:".Length..];
                var space = value.IndexOf(' ');
                if (space <= 0) continue;
                if (!int.TryParse(value[..space], out var pt)) continue;
                fmtps[pt] = value[(space + 1)..];
                if (media == "video") videoFmtps[pt] = value[(space + 1)..];
            }
        }

        var opusPt = audioRtpmaps.FirstOrDefault(kv => kv.Value.StartsWith("opus", StringComparison.OrdinalIgnoreCase)).Key;
        var videoChoice = videoRtpmaps
            .Select(kv => (Pt: kv.Key, Name: kv.Value.Split('/')[0]))
            .Where(x => x.Name.Equals("H264", StringComparison.OrdinalIgnoreCase) ||
                        x.Name.Equals("VP8", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Name.Equals("H264", StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();
        var videoPt = videoChoice.Pt;
        var rtxPt = videoRtpmaps
            .Where(kv => kv.Value.StartsWith("rtx", StringComparison.OrdinalIgnoreCase) &&
                         fmtps.TryGetValue(kv.Key, out var fmtp) && fmtp.Contains("apt=" + videoPt, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .FirstOrDefault();

        return new SdpOfferInfo(hasAudio, hasVideo, opusPt, videoPt, rtxPt,
            videoPt != 0 ? videoChoice.Name : null,
            videoPt != 0 ? videoFmtps.GetValueOrDefault(videoPt) : null,
            setup,
            midExtensionId);
    }

    private static string NormalizeOffer(string offerSdp)
    {
        if (offerSdp.Length > 65536) throw new FormatException("Offer too large.");
        if (offerSdp.Contains('\0')) throw new FormatException("Offer contains a NUL byte.");

        var lines = offerSdp.Replace("\r\n", "\n").Split('\n');
        var normalized = new List<string>(lines.Length);
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            // The Pion adapter already rewrites :actpass to :active; normalise a raw browser
            // offer the same way so SIPSorcery's DTLS role choice is deterministic.
            if (line == "a=setup:actpass") line = "a=setup:active";
            normalized.Add(line);
        }
        return string.Join("\r\n", normalized) + "\r\n";
    }

    private async Task WaitForIceGatheringAsync(RTCPeerConnection pc, CancellationToken ct)
    {
        if (pc.iceGatheringState == RTCIceGatheringState.complete) return;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler(RTCIceGatheringState state)
        {
            if (state == RTCIceGatheringState.complete) tcs.TrySetResult();
        }
        pc.onicegatheringstatechange += Handler;
        try
        {
            await tcs.Task.WaitAsync(options.IceGatheringTimeout, ct);
        }
        catch (TimeoutException)
        {
            options.WriteLog("ICE gathering did not complete before the timeout; using the candidates gathered so far.");
        }
        finally
        {
            pc.onicegatheringstatechange -= Handler;
        }
    }

    /// <summary>Replaces private host addresses with the advertised public IP and keeps real ports.</summary>
    public static string PostProcessAnswer(string sdp, string publicIp, int midExtensionId = 1)
    {
        var lines = sdp.Replace("\r\n", "\n").Split('\n').ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!string.IsNullOrEmpty(publicIp))
            {
                if (line.StartsWith("c=IN IP4 ", StringComparison.Ordinal))
                {
                    line = "c=IN IP4 " + publicIp;
                }
                else if (line.StartsWith("a=candidate:", StringComparison.Ordinal))
                {
                    var parts = line["a=candidate:".Length..].Split(' ');
                    if (parts.Length >= 6)
                    {
                        parts[4] = publicIp;
                        line = "a=candidate:" + string.Join(' ', parts);
                    }
                }
                else if (line.StartsWith("a=rtcp:", StringComparison.Ordinal))
                {
                    var rest = line["a=rtcp:".Length..];
                    var space = rest.IndexOf(' ');
                    if (space > 0) line = "a=rtcp:" + rest[..space] + " IN IP4 " + publicIp;
                }
            }
            lines[i] = line;
        }

        if (midExtensionId > 0)
        {
            var hasMidExtension = false;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.StartsWith("m=", StringComparison.Ordinal)) hasMidExtension = false;
                else if (line.StartsWith("a=extmap:", StringComparison.Ordinal) &&
                         line.Contains("urn:ietf:params:rtp-hdrext:sdes:mid", StringComparison.Ordinal)) hasMidExtension = true;
                else if (line.StartsWith("a=mid:", StringComparison.Ordinal) && !hasMidExtension)
                {
                    lines.Insert(i + 1, $"a=extmap:{midExtensionId} urn:ietf:params:rtp-hdrext:sdes:mid");
                    i++;
                    hasMidExtension = true;
                }
            }
        }

        if (!lines.Any(l => l.StartsWith("a=ice-lite", StringComparison.Ordinal)))
        {
            var idx = lines.FindIndex(l => l.StartsWith("a=ice-pwd:", StringComparison.Ordinal));
            if (idx >= 0) lines.Insert(idx + 1, "a=ice-lite");
        }
        return string.Join("\r\n", lines).TrimEnd() + "\r\n";
    }

    /// <summary>
    /// Low-level egress used by the forwarding slice: SRTP-protects a fully built RTP packet and
    /// sends it on the subscriber's media stream, preserving the publisher SSRC (SIPSorcery's
    /// high-level SendRtpRaw would rewrite it from the local track).
    /// </summary>
    public static SocketError SendRawRtp(MediaStream stream, RTPPacket packet)
    {
        var channel = stream.GetRTPChannel();
        var secure = stream.GetSecurityContext();
        var raw = packet.GetBytes();
        // SRTP appends an authentication tag in place, so keep spare capacity after the packet.
        var buffer = new byte[raw.Length + 64];
        raw.CopyTo(buffer, 0);
        var sendLength = raw.Length;
        if (secure?.ProtectRtpPacket is not null)
        {
            var result = secure.ProtectRtpPacket(buffer, raw.Length, out sendLength);
            if (result != 0) throw new InvalidOperationException($"SRTP protect failed with code {result}.");
        }
        return channel.Send(RTPChannelSocketsEnum.RTP, stream.DestinationEndPoint, buffer[..sendLength]);
    }

    private static RTCCertificate2? LoadCertificate(SfuOptions options)
    {
        if (string.IsNullOrEmpty(options.CertificatePath)) return null;
        var x509 = X509CertificateLoader.LoadPkcs12FromFile(options.CertificatePath, options.CertificatePassword);
        AsymmetricAlgorithm? key = x509.GetRSAPrivateKey();
        key ??= x509.GetECDsaPrivateKey();
        if (key is null) throw new InvalidOperationException("The configured certificate has no usable private key.");
        var pair = key switch
        {
            RSA rsa => DotNetUtilities.GetRsaKeyPair(rsa),
            ECDsa ec => DotNetUtilities.GetECDsaKeyPair(ec),
            _ => DotNetUtilities.GetKeyPair(key),
        };
        return new RTCCertificate2
        {
            Certificate = DotNetUtilities.FromX509Certificate(x509),
            PrivateKey = pair.Private,
        };
    }

    public void Dispose() { }
}
