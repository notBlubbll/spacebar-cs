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
    int AudioRtxPayloadType,
    string? VideoCodec,
    string? VideoFmtp,
    string Setup,
    int MidExtensionId = 1,
    int RidExtensionId = 0,
    int RepairedRidExtensionId = 0,
    IReadOnlyList<string>? SimulcastSendRids = null,
    IReadOnlyList<uint>? SimSsrcs = null,
    IReadOnlyList<string>? RidSendIds = null,
    IReadOnlyDictionary<string, RidStreamLimits>? RidLimits = null,
    IReadOnlyDictionary<string, string>? VideoFmtpParameters = null)
{
    /// <summary>RIDs from <c>a=simulcast:send</c>, falling back to <c>a=rid:... send</c>.</summary>
    public IReadOnlyList<string> SimulcastRids =>
        SimulcastSendRids is { Count: > 0 } ? SimulcastSendRids : RidSendIds ?? [];

    /// <summary>Video fmtp max-framerate: <c>max-framerate</c> (VP8/VP9) or <c>max-fps</c> (H264), when declared.</summary>
    public double? VideoMaxFramerate =>
        TryFmtpDouble("max-framerate") ?? TryFmtpDouble("max-fps");

    /// <summary>Video fmtp max-resolution as declared: <c>max-resolution=WxH</c>, <c>maxwidth</c>/<c>maxheight</c>, or H264 <c>max-fs</c> in macroblocks (returned raw).</summary>
    public string? VideoMaxResolutionDescription
    {
        get
        {
            if (VideoFmtpParameters is null) return null;
            if (VideoFmtpParameters.TryGetValue("max-resolution", out var r)) return r;
            if (VideoFmtpParameters.TryGetValue("maxwidth", out var w) && VideoFmtpParameters.TryGetValue("maxheight", out var h)) return w + "x" + h;
            if (VideoFmtpParameters.TryGetValue("max-fs", out var fs)) return fs + " macroblocks";
            return null;
        }
    }

    private double? TryFmtpDouble(string key) =>
        VideoFmtpParameters is not null && VideoFmtpParameters.TryGetValue(key, out var v) &&
        double.TryParse(v, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
}

/// <summary>
/// Per-RID restrictions parsed from <c>a=rid:&lt;id&gt; send ...;maxwidth=..;maxheight=..;max-fps=..</c>
/// (RFC 8858) in the offer. SIPSorcery 10.0.21 does not model a=rid at all (its SDP parser keeps
/// rid/simulcast lines as raw extra attributes and SDPAudioVideoMediaFormat exposes fmtp only as
/// an opaque string), so this SFU parses them from the raw offer text. Values are advisory:
/// they declare what the publisher sends on that layer; the SFU stores them on the layer and
/// does not enforce them by dropping frames (see README).</summary>
public sealed record RidStreamLimits(int? MaxWidth, int? MaxHeight, double? MaxFramerate);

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
        return PostProcessAnswer(sdp, options.PublicIp, info, peer);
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
        peer.AudioRtxPayloadType = offer.AudioRtxPayloadType;
        peer.SelectedVideoCodec = offer.VideoCodec;
        peer.RidExtensionId = offer.RidExtensionId;
        peer.RepairedRidExtensionId = offer.RepairedRidExtensionId;
        SeedSimulcast(peer.VideoSimulcast, offer.SimulcastRids, offer.SimSsrcs ?? [], offer.RidLimits);
        SeedSimulcast(peer.AudioSimulcast, [], []);
        if (offer.VideoMaxFramerate is not null || offer.VideoMaxResolutionDescription is not null)
            options.WriteLog($"Video fmtp limits declared by {peer.UniqueId} (advisory, not enforced): " +
                $"max_framerate={offer.VideoMaxFramerate?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}, " +
                $"max_resolution={offer.VideoMaxResolutionDescription ?? "?"}.");

        var ssrc = (uint)Random.Shared.Next(0x01000000, 0x7F000000);
        for (var i = 0; i < pc.AudioStreamList.Count; i++)
            ConfigureStream(peer, pc.AudioStreamList[i], SDPMediaTypesEnum.audio, ref ssrc);
        for (var i = 0; i < pc.VideoStreamList.Count; i++)
            ConfigureStream(peer, pc.VideoStreamList[i], SDPMediaTypesEnum.video, ref ssrc);

        peer.AudioMasterTrack = (peer.AudioIngressStreams.FirstOrDefault() ?? peer.AudioEgressStreams.FirstOrDefault())?.LocalTrack;
        peer.VideoMasterTrack = (peer.VideoIngressStreams.FirstOrDefault() ?? peer.VideoEgressStreams.FirstOrDefault())?.LocalTrack;
        if (offer.RtxPayloadType > 0)
        {
            var primary = peer.VideoMasterTrack?.Ssrc ?? 0;
            peer.RtxSsrc = (uint)Random.Shared.Next(0x10000000, 0x7F000000);
            if (peer.RtxSsrc == primary) peer.RtxSsrc++;
        }
        if (offer.HasAudio && peer.AudioMasterTrack is null)
            options.WriteLog("Offer has an audio m-line but no usable audio stream was configured.");
        if (offer.HasVideo && peer.VideoMasterTrack is null)
            options.WriteLog("Offer has a video m-line but no usable video stream was configured.");
    }

    private static void SeedSimulcast(List<SimulcastLayer> target, IReadOnlyList<string> rids, IReadOnlyList<uint> ssrcs,
        IReadOnlyDictionary<string, RidStreamLimits>? ridLimits = null)
    {
        target.Clear();
        var count = Math.Max(rids.Count, ssrcs.Count);
        for (var i = 0; i < count; i++)
        {
            var rid = i < rids.Count ? rids[i] : "";
            var ssrc = i < ssrcs.Count ? ssrcs[i] : 0;
            RidStreamLimits? limits = null;
            if (ridLimits is not null && rid.Length > 0 && ridLimits.TryGetValue(rid, out var byRid))
                limits = byRid;
            target.Add(new SimulcastLayer(rid, ssrc, QualityFor(rid, i), limits?.MaxWidth, limits?.MaxHeight, limits?.MaxFramerate));
        }
    }

    /// <summary>Parses <c>a=fmtp</c> parameters (key=value pairs separated by ';') into a case-insensitive-key dictionary preserving values verbatim.</summary>
    public static IReadOnlyDictionary<string, string> ParseFmtpParameters(string? fmtp)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(fmtp)) return parameters;
        foreach (var pair in fmtp.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0) parameters[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
        }
        return parameters;
    }

    /// <summary>Best-effort quality rank: known RID names win, otherwise the announcement order is low to high.</summary>
    public static int QualityFor(string rid, int index)
    {
        return rid.ToLowerInvariant() switch
        {
            "high" or "hi" or "h" or "full" or "f" => 300,
            "mid" or "medium" or "m" => 200,
            "low" or "lo" or "l" or "q" => 100,
            _ => index,
        };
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
        var ridExtensionId = 0;
        var repairedRidExtensionId = 0;
        var simulcastSendRids = new List<string>();
        var ridSendIds = new List<string>();
        var ridLimits = new Dictionary<string, RidStreamLimits>(StringComparer.OrdinalIgnoreCase);
        var simSsrcs = new List<uint>();

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("m=audio", StringComparison.Ordinal)) { media = "audio"; hasAudio = true; continue; }
            if (line.StartsWith("m=video", StringComparison.Ordinal)) { media = "video"; hasVideo = true; continue; }
            if (line.StartsWith("m=", StringComparison.Ordinal)) { media = "other"; continue; }
            if (line.StartsWith("a=setup:", StringComparison.Ordinal)) { setup = line["a=setup:".Length..]; continue; }
            if (line.StartsWith("a=extmap:", StringComparison.Ordinal))
            {
                var value = line["a=extmap:".Length..];
                var space = value.IndexOf(' ');
                if (space > 0 && int.TryParse(value[..space], out var extensionId))
                {
                    var uri = value[(space + 1)..];
                    // "repaired-rtp-stream-id" contains "rtp-stream-id", so test it first.
                    if (uri.Contains("repaired-rtp-stream-id", StringComparison.Ordinal)) repairedRidExtensionId = extensionId;
                    else if (uri.Contains("rtp-stream-id", StringComparison.Ordinal)) ridExtensionId = extensionId;
                    else if (uri.Contains("sdes:mid", StringComparison.Ordinal)) midExtensionId = extensionId;
                }
                continue;
            }
            if (media == "video" && line.StartsWith("a=simulcast:", StringComparison.Ordinal))
            {
                var parts = line["a=simulcast:".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i + 1 < parts.Length; i++)
                {
                    if (!parts[i].Equals("send", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var token in parts[i + 1].Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var rid = token.Trim().TrimStart('~');
                        if (rid.Length > 0) simulcastSendRids.Add(rid);
                    }
                    break;
                }
                continue;
            }
            if (media == "video" && line.StartsWith("a=rid:", StringComparison.Ordinal))
            {
                // RFC 8858: a=rid:<id> <direction> [<fmt>] *( ";" <restriction> )
                // Restrictions (maxwidth/maxheight/max-fps/max-bitrate) may be attached to the
                // direction token ("send;maxwidth=640") or follow it; parse every ';' segment.
                var rest = line["a=rid:".Length..];
                var space = rest.IndexOf(' ');
                if (space > 0)
                {
                    var rid = rest[..space].Trim();
                    var tokens = rest[(space + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    var direction = tokens.Length > 0 ? tokens[0].Split(';')[0] : "";
                    if (direction.Equals("send", StringComparison.OrdinalIgnoreCase))
                    {
                        ridSendIds.Add(rid);
                        int? maxWidth = null, maxHeight = null;
                        double? maxFps = null;
                        foreach (var segment in string.Join(";", tokens).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var eq = segment.IndexOf('=');
                            if (eq <= 0) continue;
                            var key = segment[..eq].Trim();
                            var value = segment[(eq + 1)..].Trim();
                            if (key.Equals("maxwidth", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var w)) maxWidth = w;
                            else if (key.Equals("maxheight", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var h)) maxHeight = h;
                            else if (key.Equals("max-fps", StringComparison.OrdinalIgnoreCase) &&
                                     double.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var fps)) maxFps = fps;
                        }
                        if (maxWidth.HasValue || maxHeight.HasValue || maxFps.HasValue)
                            ridLimits[rid] = new RidStreamLimits(maxWidth, maxHeight, maxFps);
                    }
                }
                continue;
            }
            if (media == "video" && line.StartsWith("a=ssrc-group:SIM", StringComparison.Ordinal))
            {
                foreach (var token in line["a=ssrc-group:SIM".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    if (uint.TryParse(token, out var ssrc)) simSsrcs.Add(ssrc);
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
        var audioRtxPt = opusPt == 0 ? 0 : audioRtpmaps
            .Where(kv => kv.Value.StartsWith("rtx", StringComparison.OrdinalIgnoreCase) &&
                         fmtps.TryGetValue(kv.Key, out var fmtp) && fmtp.Contains("apt=" + opusPt, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .FirstOrDefault();

        return new SdpOfferInfo(hasAudio, hasVideo, opusPt, videoPt, rtxPt, audioRtxPt,
            videoPt != 0 ? videoChoice.Name : null,
            videoPt != 0 ? videoFmtps.GetValueOrDefault(videoPt) : null,
            setup,
            midExtensionId,
            ridExtensionId,
            repairedRidExtensionId,
            simulcastSendRids,
            simSsrcs,
            ridSendIds,
            ridLimits.Count > 0 ? ridLimits : null,
            videoPt != 0 ? ParseFmtpParameters(videoFmtps.GetValueOrDefault(videoPt)) : null);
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
    public static string PostProcessAnswer(string sdp, string publicIp, SdpOfferInfo info, SfuPeer peer)
    {
        var midExtensionId = info.MidExtensionId;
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

        // a=ice-lite is advertisement-only here: SIPSorcery 10.0.21 has no ICE-lite agent
        // (it parses a=ice-lite from a remote offer only to force the controlling role, and
        // never emits it). The line is kept so the answer shape matches the Go SFU / adapter
        // expectations; functionally this peer runs full ICE as the controlled agent (see the
        // IsController reflection flip in CreateAnswerAsync). Documented, not faked as a mode.
        if (!lines.Any(l => l.StartsWith("a=ice-lite", StringComparison.Ordinal)))
        {
            var idx = lines.FindIndex(l => l.StartsWith("a=ice-pwd:", StringComparison.Ordinal));
            if (idx >= 0) lines.Insert(idx + 1, "a=ice-lite");
        }
        InjectSimulcastAndRtx(lines, info, peer);
        return string.Join("\r\n", lines).TrimEnd() + "\r\n";
    }

    /// <summary>
    /// SIPSorcery's SDP writer has no model for simulcast/RID or RTX, so the receive-side
    /// attributes are appended to the answer text after the fact. Sections are processed
    /// from the last to the first so earlier insertion offsets stay valid.
    /// </summary>
    private static void InjectSimulcastAndRtx(List<string> lines, SdpOfferInfo info, SfuPeer peer)
    {
        var insertions = new List<(int Index, List<string> Attributes)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].StartsWith("m=", StringComparison.Ordinal)) continue;
            var end = i + 1;
            while (end < lines.Count && !lines[end].StartsWith("m=", StringComparison.Ordinal)) end++;
            var section = lines.GetRange(i, end - i);
            bool Has(string attribute) => section.Any(l => l.Equals(attribute, StringComparison.Ordinal));
            bool HasPrefix(string prefix) => section.Any(l => l.StartsWith(prefix, StringComparison.Ordinal));
            var attributes = new List<string>();

            if (lines[i].StartsWith("m=video", StringComparison.Ordinal))
            {
                if (info.RidExtensionId > 0 && !HasPrefix($"a=extmap:{info.RidExtensionId} "))
                    attributes.Add($"a=extmap:{info.RidExtensionId} urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id");
                if (info.RepairedRidExtensionId > 0 && !HasPrefix($"a=extmap:{info.RepairedRidExtensionId} "))
                    attributes.Add($"a=extmap:{info.RepairedRidExtensionId} urn:ietf:params:rtp-hdrext:sdes:repaired-rtp-stream-id");
                var rids = info.SimulcastRids.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct().ToList();
                foreach (var rid in rids)
                    if (!Has($"a=rid:{rid} recv")) attributes.Add($"a=rid:{rid} recv");
                if (rids.Count > 0 && !HasPrefix("a=simulcast:recv"))
                    attributes.Add("a=simulcast:recv " + string.Join(";", rids));
                if (info.SimSsrcs is { Count: > 0 } && !HasPrefix("a=ssrc-group:SIM"))
                    attributes.Add("a=ssrc-group:SIM " + string.Join(" ", info.SimSsrcs));
                if (info.RtxPayloadType > 0)
                {
                    if (!HasPrefix($"a=rtpmap:{info.RtxPayloadType} "))
                        attributes.Add($"a=rtpmap:{info.RtxPayloadType} rtx/90000");
                    if (!HasPrefix($"a=fmtp:{info.RtxPayloadType} "))
                        attributes.Add($"a=fmtp:{info.RtxPayloadType} apt={info.VideoPayloadType}");
                    var primary = peer.VideoMasterTrack?.Ssrc ?? 0;
                    if (primary != 0 && peer.RtxSsrc != 0 && !HasPrefix("a=ssrc-group:FID"))
                        attributes.Add($"a=ssrc-group:FID {primary} {peer.RtxSsrc}");
                }
            }
            else if (lines[i].StartsWith("m=audio", StringComparison.Ordinal) && info.AudioRtxPayloadType > 0)
            {
                if (!HasPrefix($"a=rtpmap:{info.AudioRtxPayloadType} "))
                    attributes.Add($"a=rtpmap:{info.AudioRtxPayloadType} rtx/90000");
                if (!HasPrefix($"a=fmtp:{info.AudioRtxPayloadType} "))
                    attributes.Add($"a=fmtp:{info.AudioRtxPayloadType} apt={info.OpusPayloadType}");
                var primary = peer.AudioMasterTrack?.Ssrc ?? 0;
                if (primary != 0 && peer.RtxSsrc != 0 && !HasPrefix("a=ssrc-group:FID"))
                    attributes.Add($"a=ssrc-group:FID {primary} {peer.RtxSsrc}");
            }

            if (attributes.Count > 0) insertions.Add((end, attributes));
            i = end - 1;
        }
        for (var k = insertions.Count - 1; k >= 0; k--)
            lines.InsertRange(insertions[k].Index, insertions[k].Attributes);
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
