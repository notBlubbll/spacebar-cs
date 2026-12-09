// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Threading.Channels;
using SIPSorcery.Net;

namespace Spacebar.Server;

/// <summary>
/// One subscriber's view of one <see cref="SfuTrack"/>: the analogue of a mediasoup Consumer
/// or the Go master-track binding. It owns the subscriber's payload type, the egress
/// <see cref="MediaStream"/>, a bounded packet queue and the paced send loop.
/// </summary>
public sealed class SfuSubscription : IDisposable
{
    private readonly Channel<byte[]> queue;
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private CancellationTokenSource? drainCts;
    private Task? drainTask;
    private long forwarded;
    private long dropped;

    public SfuSubscription(SfuPeer subscriber, SfuTrack track, int payloadType, int rtxPayloadType = 0)
    {
        Subscriber = subscriber;
        Track = track;
        PayloadType = payloadType;
        RtxPayloadType = rtxPayloadType;
        var capacity = track.Kind == SfuTrackKind.Video ? 256 : 512;
        queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity)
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

    /// <summary>The subscriber media stream this subscription sends on.</summary>
    public MediaStream? Stream { get; internal set; }
    /// <summary>The MID of <see cref="Stream"/>, used for the MID RTP header extension.</summary>
    public string? StreamMid { get; internal set; }
    public SfuPacer? Pacer { get; internal set; }

    public long ForwardedCount => Interlocked.Read(ref forwarded);
    public long DroppedCount => Interlocked.Read(ref dropped);

    /// <summary>Test hook: replaces the SIPSorcery send with a captured sink.</summary>
    internal Func<SfuSubscription, RTPPacket, CancellationToken, Task>? SendOverride { get; set; }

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
    public void Enqueue(byte[] packet)
    {
        if (queue.Writer.TryWrite(packet)) return;
        if (Track.Kind == SfuTrackKind.Video && queue.Reader.TryRead(out _))
        {
            if (queue.Writer.TryWrite(packet)) return;
        }
        Interlocked.Increment(ref dropped);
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
    /// timestamp and marker are preserved; only the payload type and extension ids change.
    /// </summary>
    public async Task SendRtpAsync(byte[] packet, CancellationToken ct)
    {
        if (Paused) return;
        var source = new RTPPacket(packet);
        var rewritten = SfuRtpRewriter.Rewrite(this, source);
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

    public void RequestKeyFrame() => Track.Publisher.Rtcp?.RequestKeyframe(Track);

    public void Dispose()
    {
        Stop();
        sendGate.Dispose();
    }
}
