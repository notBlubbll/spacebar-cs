// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;

namespace Spacebar.Server;

/// <summary>
/// Token bucket used to pace one subscription's egress. SIPSorcery has no pacer, so the SFU
/// smooths bursts itself. Tokens are allowed to go negative: the next call waits for the debt
/// to be refilled, which keeps a single drain loop honest without dropping packets.
/// </summary>
public sealed class SfuPacer
{
    private readonly object gate = new();
    private readonly double bytesPerSecond;
    private readonly double burstBytes;
    private double tokens;
    private long lastTimestamp;

    public SfuPacer(double bytesPerSecond, double burstBytes)
    {
        this.bytesPerSecond = Math.Max(1, bytesPerSecond);
        this.burstBytes = Math.Max(1, burstBytes);
        tokens = this.burstBytes;
        lastTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>Default egress budgets: 128 kbps audio, 2.5 Mbps video.</summary>
    public static SfuPacer For(SfuTrackKind kind) => kind == SfuTrackKind.Audio
        ? new SfuPacer(16_000, 4_000)
        : new SfuPacer(312_500, 64_000);

    public async Task WaitAsync(int bytes, CancellationToken ct)
    {
        TimeSpan delay;
        lock (gate)
        {
            Refill();
            tokens -= bytes;
            delay = tokens >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-tokens / bytesPerSecond);
        }
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
    }

    private void Refill()
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = (now - lastTimestamp) / (double)Stopwatch.Frequency;
        lastTimestamp = now;
        tokens = Math.Min(burstBytes, tokens + elapsed * bytesPerSecond);
    }
}
