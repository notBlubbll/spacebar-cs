// SPDX-License-Identifier: AGPL-3.0-or-later
// libdatachannel 0.24 C API (rtc/rtc.h). ICE, DTLS fingerprint verification, SRTP replay
// protection, encryption and key lifetime stay in the transport library.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Spacebar.Server;

/// <summary>
/// One participant's libdatachannel PeerConnection on the two-peer fallback. Each peer has a
/// bidirectional Opus audio track and, when the client offers one, a bidirectional video track.
/// Incoming RTP is relayed to <see cref="Partner"/> with the header rewritten for the receiver's
/// negotiated payload type and SSRC. This is a passthrough relay: no decode, transcode, simulcast
/// or jitter buffering. Upstream discord-oss has no two-peer media path at all (all media goes
/// through the SFU in src/webrtc/opcodes/Video.ts and util/MediaServer.ts), so video here is an
/// extension of the native fallback rather than a port.
/// </summary>
internal sealed class RtcAudioPeer : IDisposable
{
    internal readonly record struct VideoCodec(string Name, int PayloadType);

    // Codecs the relay can pass through. The answer keeps the client's own payload order, so two
    // peers of the same client type agree; the list here is only the supported set.
    private static readonly string[] VideoPreference = ["H264", "VP8", "VP9", "H265", "AV1"];

    private readonly int pc;
    private int audioTrack = -1, videoTrack = -1;
    private bool closed;
    private readonly Lock sync = new();
    private readonly TaskCompletionSource gathering = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int audioPayload = -1;
    private Dictionary<int, string> videoPayloads = [];
    private int keyframeRequested;
    internal uint AudioSsrc { get; } = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    internal uint VideoSsrc { get; } = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    internal volatile RtcAudioPeer? Partner;
    internal volatile bool MaySend;
    internal volatile bool MayHear;
    internal volatile bool SendingVideo;
    internal bool HasVideo => videoTrack >= 0;

    /// <summary>Ask the remote sender for a keyframe (RTCP PLI) on the video track. A relay can
    /// lose the sender's first keyframe before the subscriber joins, so announcements request one.</summary>
    internal void RequestKeyframe() { if (videoTrack >= 0) Native.rtcRequestKeyframe(videoTrack); }
    internal string? VideoCodecName => videoPayloads.Count == 0 ? null : videoPayloads.Values.First();

    private sealed record TrackOwner(RtcAudioPeer Peer, bool Video);

    private static readonly ConcurrentDictionary<int, RtcAudioPeer> Peers = new();
    private static readonly ConcurrentDictionary<int, TrackOwner> Tracks = new();

    private static readonly Native.StateCallback Gathered = (id, state, _) => { if (state == 2 && Peers.TryGetValue(id, out var peer)) peer.gathering.TrySetResult(); };

    private static readonly Native.PacketCallback Packet = (track, ptr, size, _) =>
    {
        if (size is < 12 or > 65535 || !Tracks.TryGetValue(track, out var source)) return;
        var owner = source.Peer;
        if (!owner.MaySend || owner.Partner is not { MayHear: true } destination) return;
        var bytes = new byte[size];
        Marshal.Copy(ptr, bytes, 0, size);
        if ((bytes[0] >> 6) != 2) return;
        int incoming = bytes[1] & 127, outgoing;
        if (source.Video)
        {
            if (!owner.videoPayloads.TryGetValue(incoming, out var codec)) return;
            var match = destination.videoPayloads.FirstOrDefault(x => x.Value == codec);
            if (match.Value is null) return;
            outgoing = match.Key;
        }
        else
        {
            if (incoming != owner.audioPayload || destination.audioPayload < 0) return;
            outgoing = destination.audioPayload;
        }
        int header = 12 + 4 * (bytes[0] & 15);
        if ((bytes[0] & 16) != 0)
        {
            if (header + 4 > size) return;
            header += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(header + 2));
        }
        if (header >= size) return;
        // CSRCs/header extensions (MID, audio level, TWCC) belong to the sender's leg.
        Buffer.BlockCopy(bytes, header, bytes, 12, size - header);
        bytes[0] &= 0xe0;
        destination.Send(bytes, size - header + 12, source.Video, outgoing);
        // The publisher's first keyframe may have been emitted before the subscriber arrived (or
        // before the transport was up, when an announcement-time PLI is still dropped). Once real
        // video flows, ask once for a fresh keyframe so a late receiver starts decoding.
        if (source.Video && owner.Partner is not null && Interlocked.Exchange(ref owner.keyframeRequested, 1) == 0)
            Native.rtcRequestKeyframe(owner.videoTrack);
    };

    // RTCP from the receiver arrives on this peer's outgoing track. Forward the request to the
    // partner's receiving track, which is the only place libdatachannel can send it upstream.
    private static readonly Native.PliCallback Pli = (track, _) =>
    {
        if (!Tracks.TryGetValue(track, out var owner)) return;
        var publisher = owner.Peer.Partner;
        if (publisher is { videoTrack: >= 0 }) Native.rtcRequestKeyframe(publisher.videoTrack);
    };

    private static readonly Native.RembCallback Remb = (track, bitrate, _) =>
    {
        if (!Tracks.TryGetValue(track, out var owner)) return;
        var publisher = owner.Peer.Partner;
        if (publisher is { videoTrack: >= 0 }) Native.rtcRequestBitrate(publisher.videoTrack, bitrate);
    };

    internal RtcAudioPeer(IPAddress bind, ushort port)
    {
        var c = new Native.Configuration { BindAddress = bind.ToString(), UdpMux = 1, Manual = 1, ForceMedia = 1, Min = port, Max = port };
        pc = Check(Native.rtcCreatePeerConnection(ref c));
        Peers[pc] = this;
        try { Check(Native.rtcSetGatheringStateChangeCallback(pc, Gathered)); }
        catch { Dispose(); throw; }
    }

    internal async Task<string> Answer(string offer, int? opusCodec, IReadOnlyList<VideoCodec> videoCodecs, IPAddress advertised, ushort port, CancellationToken ct)
    {
        if (audioTrack >= 0) throw new FormatException("Renegotiation is unsupported.");
        // Discord sends a compact transport fragment. Build the negotiated offer ourselves from the
        // payload types the client selected and the peer's own DTLS/ICE credentials. Untrusted SDP
        // cannot select destinations (including DNS/mDNS); the browser nominates a peer-reflexive
        // candidate via authenticated STUN to the advertised listener.
        var lines = offer.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length is < 3 or > 512 || lines.Any(l => l.Length > 2048)) throw new FormatException("Invalid SDP.");
        bool full = lines[0] == "v=0";
        string Field(string name, string pattern, string? fallback = null)
        {
            var values = lines.Where(l => l.StartsWith(name, StringComparison.Ordinal)).Select(l => l[name.Length..])
                .Where(v => name != "a=fingerprint:" || v.StartsWith("sha-256 ", StringComparison.Ordinal)).Distinct().ToArray();
            if (values.Length == 0 && fallback != null) return fallback;
            if (values.Length != 1 || !Regex.IsMatch(values[0], "\\A(?:" + pattern + ")\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) throw new FormatException("Invalid " + name);
            return values[0];
        }
        string fingerprint = Field("a=fingerprint:", "sha-256 (?:[A-Fa-f0-9]{2}:){31}[A-Fa-f0-9]{2}");
        string role = Field("a=setup:", "active|passive|actpass", "active");
        if (role == "actpass") role = "active";
        string ice = Field("a=ice-ufrag:", "[A-Za-z0-9+/]{4,256}"), pwd = Field("a=ice-pwd:", "[A-Za-z0-9+/]{22,256}");

        var media = new List<(string Kind, List<string> Lines)>();
        if (full)
        {
            foreach (var line in lines)
            {
                if (line.StartsWith("m=", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 4) throw new FormatException("Invalid media description.");
                    media.Add((parts[0][2..], [line]));
                }
                else if (media.Count > 0) media[^1].Lines.Add(line);
            }
            if (media.Count == 0 || media.Count(m => m.Kind == "audio") != 1 || media.Count(m => m.Kind == "video") > 1
                || media.Any(m => m.Kind is not ("audio" or "video")))
                throw new FormatException("Only one audio and at most one video track are supported.");
        }
        else
        {
            media.Add(("audio", []));
            if (videoCodecs.Count > 0) media.Add(("video", []));
        }

        var remoteMedia = new List<string>();
        var mids = new List<string>();
        var usedMids = new HashSet<string>(StringComparer.Ordinal);
        bool sawAudio = false, sawVideo = false;
        foreach (var (kind, section) in media)
        {
            string Mid(string fallback)
            {
                var values = full
                    ? section.Where(l => l.StartsWith("a=mid:", StringComparison.Ordinal)).Select(l => l[6..]).Distinct().ToArray()
                    : lines.Where(l => l.StartsWith("a=mid:", StringComparison.Ordinal)).Select(l => l[6..]).Distinct().ToArray();
                string value = values.Length == 0 ? fallback : values.Length == 1 ? values[0] : throw new FormatException("Invalid a=mid:");
                if (!Regex.IsMatch(value, "\\A[A-Za-z0-9_-]{1,32}\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) throw new FormatException("Invalid a=mid:");
                return value;
            }
            uint RemoteSsrc(uint avoid)
            {
                IEnumerable<string> sourceLines = full ? section : lines;
                var values = sourceLines.Where(l => l.StartsWith("a=ssrc:", StringComparison.Ordinal))
                    .Select(l => l[7..].Split(' ')[0]).Select(v => uint.TryParse(v, out var s) ? s : 0).Where(s => s != 0 && s != avoid).Distinct().ToArray();
                return values.Length == 0 ? 0 : values[0];
            }

            if (kind == "audio")
            {
                if (sawAudio) throw new FormatException("Only one audio track is supported.");
                sawAudio = true;
                int payload = opusCodec ?? 111;
                if (full)
                {
                    var opus = section.FirstOrDefault(l => Regex.IsMatch(l, @"^a=rtpmap:[0-9]{1,3} opus/48000/2$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                    if (opus == null) throw new FormatException("Opus is required.");
                    payload = int.Parse(opus[9..opus.IndexOf(' ')]);
                }
                if (payload is < 96 or > 127) throw new FormatException("Invalid Opus payload type.");
                audioPayload = payload;
                string mid = Mid("0");
                if (!usedMids.Add(mid)) throw new FormatException("Duplicate mid.");
                mids.Add(mid);
                string audio = $"m=audio 9 UDP/TLS/RTP/SAVPF {payload}\r\nc=IN IP4 0.0.0.0\r\na=mid:{mid}\r\na=sendrecv\r\na=rtcp-mux\r\na=rtpmap:{payload} opus/48000/2\r\n";
                audioTrack = Check(Native.rtcAddTrack(pc, audio + $"a=ssrc:{AudioSsrc} cname:spacebar\r\na=ssrc:{AudioSsrc} msid:spacebar audio\r\n"));
                Tracks[audioTrack] = new(this, false);
                Check(Native.rtcSetMessageCallback(audioTrack, Packet));
                uint remote = RemoteSsrc(0);
                remoteMedia.Add($"m=audio 9 UDP/TLS/RTP/SAVPF {payload}\r\nc=IN IP4 0.0.0.0\r\na=mid:{mid}\r\na=sendrecv\r\na=rtcp-mux\r\na=rtpmap:{payload} opus/48000/2\r\n" + (remote != 0 ? $"a=ssrc:{remote} cname:remote\r\n" : ""));
            }
            else
            {
                if (sawVideo) throw new FormatException("Only one video track is supported.");
                sawVideo = true;
                var codecs = new Dictionary<int, string>();
                var fmtp = new Dictionary<int, string>();
                if (full)
                {
                    foreach (var line in section)
                    {
                        var rm = Regex.Match(line, @"^a=rtpmap:([0-9]{1,3}) ([A-Za-z0-9-]+)/90000$");
                        if (!rm.Success) continue;
                        var name = Normalize(rm.Groups[2].Value);
                        if (VideoPreference.Contains(name)) codecs[int.Parse(rm.Groups[1].Value)] = name;
                    }
                    foreach (var line in section)
                    {
                        var fm = Regex.Match(line, @"^a=fmtp:([0-9]{1,3}) (.+)$");
                        if (fm.Success && codecs.ContainsKey(int.Parse(fm.Groups[1].Value)) && fm.Groups[2].Value.Length <= 512
                            && Regex.IsMatch(fm.Groups[2].Value, "\\A[A-Za-z0-9=;:,._\\- /]+\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
                            fmtp[int.Parse(fm.Groups[1].Value)] = fm.Groups[2].Value;
                    }
                }
                else foreach (var codec in videoCodecs) codecs[codec.PayloadType] = Normalize(codec.Name);
                if (codecs.Count == 0) throw new FormatException("No supported video codec.");
                videoPayloads = codecs;
                // In the compact form the offer has one mid (for audio); the video mid is ours.
                string mid = full ? Mid(mids.Contains("1") ? "2" : "1") : mids.Contains("1") ? "2" : "1";
                if (!Regex.IsMatch(mid, "\\A[A-Za-z0-9_-]{1,32}\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)) throw new FormatException("Invalid a=mid:");
                if (!usedMids.Add(mid)) throw new FormatException("Duplicate mid.");
                mids.Add(mid);
                // Keep the client's own payload order: each leg then prefers the codec its
                // client prefers, and two peers of the same client type agree.
                var ordered = codecs.ToList();
                var local = new StringBuilder($"m=video 9 UDP/TLS/RTP/SAVPF {string.Join(' ', ordered.Select(x => x.Key))}\r\nc=IN IP4 0.0.0.0\r\na=mid:{mid}\r\na=sendrecv\r\na=rtcp-mux\r\n");
                var remote = new StringBuilder(local.ToString());
                foreach (var (payload, name) in ordered)
                {
                    string rtpmap = $"a=rtpmap:{payload} {name}/90000\r\n";
                    local.Append(rtpmap);
                    remote.Append(rtpmap);
                    if (fmtp.TryGetValue(payload, out var parameters)) { local.Append($"a=fmtp:{payload} {parameters}\r\n"); remote.Append($"a=fmtp:{payload} {parameters}\r\n"); }
                    local.Append($"a=rtcp-fb:{payload} nack\r\na=rtcp-fb:{payload} nack pli\r\na=rtcp-fb:{payload} goog-remb\r\n");
                }
                local.Append($"a=ssrc:{VideoSsrc} cname:spacebar\r\na=ssrc:{VideoSsrc} msid:spacebar video\r\n");
                uint remoteSsrc = RemoteSsrc(0);
                if (remoteSsrc != 0) remote.Append($"a=ssrc:{remoteSsrc} cname:remote\r\n");
                videoTrack = Check(Native.rtcAddTrack(pc, local.ToString()));
                Tracks[videoTrack] = new(this, true);
                Check(Native.rtcSetMessageCallback(videoTrack, Packet));
                Native.rtcChainRtcpNackResponder(videoTrack, 512);
                Native.rtcChainPliHandler(videoTrack, Pli, IntPtr.Zero);
                Native.rtcChainRembHandler(videoTrack, Remb, IntPtr.Zero);
                remoteMedia.Add(remote.ToString());
            }
        }
        if (!sawAudio) throw new FormatException("Opus is required.");

        var description = new StringBuilder("v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\n");
        description.Append($"a=group:BUNDLE {string.Join(' ', mids)}\r\n");
        description.Append($"a=ice-ufrag:{ice}\r\na=ice-pwd:{pwd}\r\na=fingerprint:{fingerprint}\r\na=setup:{role}\r\n");
        foreach (var part in remoteMedia) description.Append(part);
        Check(Native.rtcSetRemoteDescription(pc, description.ToString(), "offer"));
        Check(Native.rtcSetLocalDescription(pc, "answer"));
        await gathering.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
        var buffer = new byte[65536];
        Check(Native.rtcGetLocalDescription(pc, buffer, buffer.Length));
        var answer = Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)).TrimEnd().Split("\r\n");
        // Only advertise a real UDP socket bound on the operator's chosen port. An
        // explicit public IPv4 address permits a static one-to-one NAT mapping.
        var candidate = answer.Where(l => l.StartsWith("a=candidate:")).Select(l => l.Split(' ')).FirstOrDefault(v => v.Length >= 8 && v[2].Equals("udp", StringComparison.OrdinalIgnoreCase) && v[5] == port.ToString() && v[7] == "host");
        if (candidate == null) throw new IOException("No usable UDP host candidate.");
        candidate[4] = advertised.ToString();
        var chosen = string.Join(' ', candidate);
        if (full)
        {
            // Keep each candidate on its own m-line (a trailing session-level candidate after the
            // last m-line is not seen by every client), but rewrite the host address to the
            // advertised one and drop candidates that do not belong to this listener.
            var kept = new List<string>();
            foreach (var line in answer)
            {
                if (line == "a=end-of-candidates") continue;
                if (!line.StartsWith("a=candidate:")) { kept.Add(line); continue; }
                var fields = line.Split(' ');
                if (fields.Length < 8 || !fields[2].Equals("udp", StringComparison.OrdinalIgnoreCase) || fields[5] != port.ToString() || fields[7] != "host") continue;
                fields[4] = advertised.ToString();
                kept.Add(string.Join(' ', fields));
            }
            return string.Join("\r\n", kept) + "\r\na=end-of-candidates\r\n";
        }
        string fpLine = answer.First(l => l.StartsWith("a=fingerprint:"));
        string iceLine = answer.First(l => l.StartsWith("a=ice-ufrag:"));
        string pwdLine = answer.First(l => l.StartsWith("a=ice-pwd:"));
        var compact = new StringBuilder();
        compact.Append($"m=audio {port} ICE/SDP\n{fpLine}\nc=IN IP4 {advertised}\na=rtcp:{port}\n{iceLine}\n{pwdLine}\n{chosen}\n");
        if (videoTrack >= 0) compact.Append($"m=video {port} ICE/SDP\n{fpLine}\nc=IN IP4 {advertised}\na=rtcp:{port}\n{iceLine}\n{pwdLine}\n{chosen}\n");
        return compact.ToString();
    }

    private static string Normalize(string name) => name.ToUpperInvariant() switch
    {
        "HEVC" or "H265" => "H265",
        var other => other,
    };

    private void Send(byte[] data, int size, bool video, int payload)
    {
        lock (sync)
        {
            int track = video ? videoTrack : audioTrack;
            if (closed || track < 0 || !Native.rtcIsOpen(track)) return;
            data[1] = (byte)((data[1] & 128) | payload);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), video ? VideoSsrc : AudioSsrc);
            Native.rtcSendMessage(track, data, size);
        }
    }

    public void Dispose()
    {
        lock (sync) { if (closed) return; closed = true; }
        MaySend = MayHear = false;
        Peers.TryRemove(pc, out _);
        if (audioTrack >= 0) { Tracks.TryRemove(audioTrack, out _); Native.rtcDeleteTrack(audioTrack); }
        if (videoTrack >= 0) { Tracks.TryRemove(videoTrack, out _); Native.rtcDeleteTrack(videoTrack); }
        Native.rtcDeletePeerConnection(pc);
    }

    private static int Check(int code) => code < 0 ? throw new IOException($"WebRTC transport error {code}.") : code;

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Configuration
        {
            internal IntPtr Servers; internal int ServerCount; internal IntPtr Proxy;
            [MarshalAs(UnmanagedType.LPUTF8Str)] internal string BindAddress;
            internal int Certificate, Policy;
            internal byte Tcp, UdpMux, Manual, ForceMedia;
            internal ushort Min, Max;
            internal int Mtu, MaxMessage;
        }
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void StateCallback(int id, int state, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void PacketCallback(int id, IntPtr bytes, int count, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void PliCallback(int track, IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void RembCallback(int track, uint bitrate, IntPtr user);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcCreatePeerConnection(ref Configuration config);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcDeletePeerConnection(int pc);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcAddTrack(int pc, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcDeleteTrack(int track);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcSetGatheringStateChangeCallback(int pc, StateCallback cb);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcSetMessageCallback(int track, PacketCallback cb);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcSetRemoteDescription(int pc, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp, string type);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcSetLocalDescription(int pc, string type);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcGetLocalDescription(int pc, [Out] byte[] sdp, int length);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] internal static extern bool rtcIsOpen(int id);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcSendMessage(int track, byte[] packet, int size);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcChainRtcpNackResponder(int track, uint maxStoredPacketsCount);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcChainPliHandler(int track, PliCallback cb, IntPtr user);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcChainRembHandler(int track, RembCallback cb, IntPtr user);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcRequestKeyframe(int track);
        [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)] internal static extern int rtcRequestBitrate(int track, uint bitrate);
    }
}
