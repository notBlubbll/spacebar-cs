namespace Spacebar.Server;

/// <summary>A 42-bit millisecond timestamp since 2015, a 10-bit node, and a 12-bit counter.</summary>
public sealed class SpacebarSnowflake
{
    private const long Epoch = 1420070400000;
    private readonly object sync = new();
    private readonly int node;
    private long lastMillisecond = -1;
    private int sequence;

    public SpacebarSnowflake(IConfiguration configuration)
    {
        node = configuration.GetValue<int>("Spacebar:SnowflakeNode");
        if (node is < 0 or > 1023)
            throw new InvalidOperationException("Spacebar:SnowflakeNode must be between 0 and 1023.");
    }

    public long Next()
    {
        lock (sync)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Epoch;
            if (now > lastMillisecond)
            {
                lastMillisecond = now;
                sequence = 0;
            }
            else if (++sequence == 4096)
            {
                // A burst or a wall-clock correction must never reuse a previously issued ID.
                lastMillisecond++;
                sequence = 0;
            }
            return (lastMillisecond << 22) | ((long)node << 12) | (uint)sequence;
        }
    }
}
