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

internal sealed class RtcAudioPeer : IDisposable
{
    private readonly int pc;
    private int track = -1;
    private bool closed;
    private readonly Lock sync = new();
    private readonly TaskCompletionSource gathering = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int payload;
    internal uint Ssrc { get; } = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
    internal volatile RtcAudioPeer? Partner;
    internal volatile bool MaySend;
    internal volatile bool MayHear;

    private static readonly ConcurrentDictionary<int, RtcAudioPeer> Peers = new(), Tracks = new();
    private static readonly Native.StateCallback Gathered = (id, state, _) => { if (state == 2 && Peers.TryGetValue(id, out var peer)) peer.gathering.TrySetResult(); };
    private static readonly Native.PacketCallback Packet = (track, ptr, size, _) => {
        if (size is < 12 or > 4096 || !Tracks.TryGetValue(track, out var src) || !src.MaySend || src.Partner is not { MayHear: true } dest) return;
        var bytes = new byte[size];
        Marshal.Copy(ptr, bytes, 0, size);
        if ((bytes[0] >> 6) != 2 || (bytes[1] & 127) != src.payload) return;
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
        dest.Send(bytes, size - header + 12);
    };

    internal RtcAudioPeer(IPAddress bind, ushort port)
    {
        var c = new Native.Configuration { BindAddress = bind.ToString(), UdpMux = 1, Manual = 1, ForceMedia = 1, Min = port, Max = port };
        pc = Check(Native.rtcCreatePeerConnection(ref c));
        Peers[pc] = this;
        try { Check(Native.rtcSetGatheringStateChangeCallback(pc, Gathered)); }
        catch { Dispose(); throw; }
    }

    internal async Task<string> Answer(string offer, int? codec, IPAddress advertised, ushort port, CancellationToken ct)
    {
        if (track >= 0) throw new FormatException("Renegotiation is unsupported.");
        // Discord sends a compact transport fragment. Build an audio-only offer from the
        // negotiated Opus payload and the peer's own DTLS/ICE credentials. Untrusted SDP
        // cannot select destinations (including DNS/mDNS); the browser nominates a peer-
        // reflexive candidate via authenticated STUN to the advertised listener.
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
        if (full && (lines.Count(l => l.StartsWith("m=")) != 1 || !lines.Any(l => l.StartsWith("m=audio ") && l.Contains("UDP/TLS/RTP/SAVPF")) || !lines.Contains("a=rtcp-mux")))
            throw new FormatException("Only a single multiplexed Opus audio track is supported.");
        string fp = Field("a=fingerprint:", "sha-256 (?:[A-Fa-f0-9]{2}:){31}[A-Fa-f0-9]{2}");
        string role = Field("a=setup:","active|passive|actpass","active");
        if (role=="actpass") role="active";
        string ice = Field("a=ice-ufrag:", "[A-Za-z0-9+/]{4,256}"), pwd = Field("a=ice-pwd:", "[A-Za-z0-9+/]{22,256}");
        string mid = Field("a=mid:", "[A-Za-z0-9_-]{1,32}", "0");
        if (full)
        {
            var opus = lines.FirstOrDefault(l => Regex.IsMatch(l, @"^a=rtpmap:[0-9]{1,3} opus/48000/2$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
            if (opus == null) throw new FormatException("Opus is required.");
            codec = int.Parse(opus[9..opus.IndexOf(' ')]);
        }
        payload = codec ?? 111;
        if (payload is < 96 or > 127) throw new FormatException("Invalid Opus payload type.");
        var audio = $"m=audio 9 UDP/TLS/RTP/SAVPF {payload}\r\nc=IN IP4 0.0.0.0\r\na=mid:{mid}\r\na=sendrecv\r\na=rtcp-mux\r\na=rtpmap:{payload} opus/48000/2\r\n";
        track = Check(Native.rtcAddTrack(pc, audio + $"a=ssrc:{Ssrc} cname:spacebar\r\na=ssrc:{Ssrc} msid:spacebar audio\r\n"));
        Tracks[track] = this;
        Check(Native.rtcSetMessageCallback(track, Packet));
        string remote = $"v=0\r\no=- 1 1 IN IP4 0.0.0.0\r\ns=-\r\nt=0 0\r\na=group:BUNDLE {mid}\r\n{audio}a=setup:{role}\r\na=ice-ufrag:{ice}\r\na=ice-pwd:{pwd}\r\na=fingerprint:{fp}\r\n";
        foreach (var s in lines.Where(l => l.StartsWith("a=ssrc:")))
        {
            var number = s[7..].Split(' ')[0];
            if (uint.TryParse(number, out uint ssrc) && ssrc != 0) { remote += $"a=ssrc:{ssrc} cname:remote\r\n"; break; }
        }
        Check(Native.rtcSetRemoteDescription(pc, remote, "offer"));
        Check(Native.rtcSetLocalDescription(pc, "answer"));
        await gathering.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
        var buffer = new byte[65536];
        Check(Native.rtcGetLocalDescription(pc, buffer, buffer.Length));
        var answer = Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0)).TrimEnd().Split("\r\n");
        // Only advertise a real UDP socket bound on the operator's chosen port. An
        // explicit public IPv4 address permits a static one-to-one NAT mapping.
        var c = answer.Where(l => l.StartsWith("a=candidate:")).Select(l => l.Split(' ')).FirstOrDefault(v => v.Length >= 8 && v[2].Equals("udp", StringComparison.OrdinalIgnoreCase) && v[5] == port.ToString() && v[7] == "host");
        if (c == null) throw new IOException("No usable UDP host candidate.");
        c[4] = advertised.ToString();
        var candidate = string.Join(' ', c);
        if (!full) return $"m=audio {port} ICE/SDP\n{answer.First(l => l.StartsWith("a=fingerprint:"))}\nc=IN IP4 {advertised}\na=rtcp:{port}\n{answer.First(l => l.StartsWith("a=ice-ufrag:"))}\n{answer.First(l => l.StartsWith("a=ice-pwd:"))}\n{candidate}\n";
        return string.Join("\r\n", answer.Where(l => !l.StartsWith("a=candidate:") && l != "a=end-of-candidates")) + "\r\n" + candidate + "\r\na=end-of-candidates\r\n";
    }

    private void Send(byte[] data, int size)
    {
        lock (sync)
        {
            if (closed || track < 0 || !Native.rtcIsOpen(track)) return;
            data[1] = (byte)((data[1] & 128) | payload);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(8), Ssrc);
            Native.rtcSendMessage(track, data, size);
        }
    }

    public void Dispose()
    {
        lock (sync) { if (closed) return; closed = true; }
        MaySend = MayHear = false;
        Peers.TryRemove(pc, out _);
        if (track >= 0) { Tracks.TryRemove(track, out _); Native.rtcDeleteTrack(track); }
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
    }
}
