// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Threading.Channels;
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// One subscriber's view of one <see cref="SfuTrack"/>: the analogue of a mediasoup Consumer
/// or the Go master-track binding. It owns the subscriber's payload types, the selected
/// simulcast layer, the egress <see cref="MediaStream"/>, a bounded packet queue and the
/// paced send loop.
/// </summary>
public sealed class SfuSubscription : IDisposable
{
    private readonly Channel<RTPPacket> queue;
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private CancellationTokenSource? drainCts;
    private Task? drainTask;
    private long forwarded;
    private long dropped;
    private int dropNext;
    private int rtxSequence = Random.Shared.Next(0, ushort.MaxValue);
    private SfuLayer? selectedLayer;
    private bool pendingTranslation;
    private bool hasTranslation;
    private int sequenceOffset;
    private ushort lastSentSequence;

    public SfuSubscription(SfuPeer subscriber, SfuTrack track, int payloadType, int rtxPayloadType = 0)
    {
        Subscriber = subscriber;
        Track = track;
        PayloadType = payloadType;
        RtxPayloadType = rtxPayloadType;
        var capacity = track.Kind == SfuTrackKind.Video ? 256 : 512;
        queue = Channel.CreateBounded<RTPPacket>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public SfuPeer Subscriber { get; }
    public SfuTrack Track { get; }
    public int PayloadType { get; set; }
    public int RtxPayloadType { get; set; }
    public bool Paused { get; set; }

    /// <summary>The simulcast layer this subscription forwards. Null for a single-layer track.</summary>
    public SfuLayer? SelectedLayer => Volatile.Read(ref selectedLayer);
    public string? SelectedRid => SelectedLayer?.Rid;
    public int? SelectedQuality => SelectedLayer?.Quality;

    /// <summary>RTX SSRC advertised to the subscriber (0 disables RTX wrapping).</summary>
    public uint RtxSsrc { get; set; }

    /// <summary>
    /// When true, sequence numbers continue across a layer switch. Off by default: layers
    /// keep their own SSRC and the receiver demultiplexes by SSRC, so translation is only
    /// useful for clients with a single shared jitter buffer.
    /// </summary>
    public bool TranslateSequenceNumbers { get; set; }

    /// <summary>The subscriber media stream this subscription sends on.</summary>
    public MediaStream? Stream { get; internal set; }
    /// <summary>The MID of <see cref="Stream"/>, used for the MID RTP header extension.</summary>
    public string? StreamMid { get; internal set; }
    public SfuPacer? Pacer { get; internal set; }

    public long ForwardedCount => Interlocked.Read(ref forwarded);
    public long DroppedCount => Interlocked.Read(ref dropped);

    /// <summary>Test hook: silently discard the next N packets (they stay in the resend buffer).</summary>
    public void DropNext(int count) => Interlocked.Exchange(ref dropNext, Math.Max(0, count));

    /// <summary>Test hook: replaces the SIPSorcery send with a captured sink.</summary>
    internal Func<SfuSubscription, RTPPacket, CancellationToken, Task>? SendOverride { get; set; }

    public void SelectLayer(SfuLayer? layer, bool translateSequenceNumbers = false)
    {
        Volatile.Write(ref selectedLayer, layer);
        TranslateSequenceNumbers = translateSequenceNumbers;
        pendingTranslation = translateSequenceNumbers && lastSentSequence != 0;
        hasTranslation = false;
    }

    /// <summary>True when a packet from <paramref name="ssrc"/> belongs to the selected layer.</summary>
    public bool AcceptsSsrc(uint ssrc)
    {
        var layer = SelectedLayer;
        return layer is null || layer.Ssrc == 0 || layer.Ssrc == ssrc;
    }

    public void Start(SfuPacer? pacer = null)
    {
        if (drainTask is not null) return;
        Pacer = pacer;
        drainCts = new CancellationTokenSource();
        drainTask = Task.Run(() => DrainAsync(drainCts.Token));
    }

    public void Stop()
    {
        try { drainCts?.Cancel(); } catch { /* best effort */ }
        queue.Writer.TryComplete();
        drainCts = null;
        drainTask = null;
    }

    /// <summary>
    /// Bounded enqueue. Video drops the oldest queued packet when full, audio drops the newest:
    /// the publisher's receive loop is never blocked and audio is never starved by video.
    /// </summary>
    public void Enqueue(RTPPacket packet)
    {
        if (queue.Writer.TryWrite(packet)) return;
        if (Track.Kind == SfuTrackKind.Video && queue.Reader.TryRead(out _))
        {
            if (queue.Writer.TryWrite(packet)) return;
        }
        Interlocked.Increment(ref dropped);
    }

    public void EnqueueRange(IEnumerable<RTPPacket> packets)
    {
        foreach (var packet in packets) Enqueue(packet);
    }

    private async Task DrainAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var packet in queue.Reader.ReadAllAsync(ct))
            {
                try { await SendRtpAsync(packet, ct); }
                catch (OperationCanceledException) { break; }
                catch (Exception e)
                {
                    Subscriber.Rtcp?.ReportError($"forward {Track.Id} -> {Subscriber.UniqueId}: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Rewrites one publisher packet for this subscriber and sends it. SSRC, sequence number,
    /// timestamp and marker are preserved; only the payload type and extension ids change
    /// (and the sequence number when translation was explicitly requested).
    /// </summary>
    public Task SendRtpAsync(byte[] packet, CancellationToken ct) =>
        SendRtpAsync(new RTPPacket(packet), ct);

    public async Task SendRtpAsync(RTPPacket source, CancellationToken ct)
    {
        if (Paused) return;
        if (Interlocked.Decrement(ref dropNext) >= 0)
        {
            Interlocked.Increment(ref dropped);
            return;
        }
        var rewritten = SfuRtpRewriter.Rewrite(this, source);
        // Sequence translation rewrites a DAVE-authenticated header field, so it is disabled
        // for encrypted tracks just like the payload-type/extension rewrite.
        if (TranslateSequenceNumbers && !Track.Encrypted)
        {
            if (pendingTranslation && !hasTranslation)
            {
                sequenceOffset = unchecked((ushort)(lastSentSequence + 1 - source.Header.SequenceNumber));
                hasTranslation = true;
                pendingTranslation = false;
            }
            if (hasTranslation)
                rewritten.Header.SequenceNumber = unchecked((ushort)(rewritten.Header.SequenceNumber + sequenceOffset));
        }
        lastSentSequence = rewritten.Header.SequenceNumber;
        await sendGate.WaitAsync(ct);
        try
        {
            if (Pacer is not null) await Pacer.WaitAsync(rewritten.Header.PayloadSize, ct);
            if (SendOverride is not null)
            {
                await SendOverride(this, rewritten, ct);
            }
            else if (Stream is not null)
            {
                SipsorceryMedia.SendRawRtp(Stream, rewritten);
            }
            Interlocked.Increment(ref forwarded);
        }
        finally
        {
            sendGate.Release();
        }
    }

    /// <summary>
    /// RFC 4588 retransmission: wrap the cached original in the subscriber's RTX PT/SSRC,
    /// prefix the original sequence number and keep the original timestamp/marker. Falls
    /// back to a plain resend when RTX was not negotiated.
    /// </summary>
    public async Task SendRtxAsync(byte[] originalPacket, CancellationToken ct)
    {
        var original = new RTPPacket(originalPacket);
        if (RtxPayloadType == 0 || RtxSsrc == 0)
        {
            await SendRtpAsync(originalPacket, ct);
            return;
        }

        var payload = original.GetPayloadBytes();
        var rtxPayload = new byte[payload.Length + 2];
        rtxPayload[0] = (byte)(original.Header.SequenceNumber >> 8);
        rtxPayload[1] = (byte)(original.Header.SequenceNumber & 0xFF);
        payload.CopyTo(rtxPayload, 2);

        var sequence = unchecked((ushort)Interlocked.Increment(ref rtxSequence));
        var header = new RTPHeader
        {
            Version = 2,
            PaddingFlag = 0,
            MarkerBit = original.Header.MarkerBit,
            PayloadType = RtxPayloadType,
            SequenceNumber = sequence,
            Timestamp = original.Header.Timestamp,
            SyncSource = RtxSsrc,
            CSRCList = [],
            CSRCCount = 0,
            PayloadSize = rtxPayload.Length,
        };
        var packet = new RTPPacket(rtxPayload.Length) { Header = header, Payload = rtxPayload };

        await sendGate.WaitAsync(ct);
        try
        {
            if (SendOverride is not null)
            {
                await SendOverride(this, packet, ct);
            }
            else if (Stream is not null)
            {
                SipsorceryMedia.SendRawRtp(Stream, packet);
            }
            Interlocked.Increment(ref forwarded);
        }
        finally
        {
            sendGate.Release();
        }
    }

    public void RequestKeyFrame() => Track.Publisher.Rtcp?.RequestKeyframe(Track, SelectedLayer?.Ssrc);

    public void Dispose()
    {
        Stop();
        sendGate.Dispose();
    }
}
