using TabExtend.Protocol;

namespace TabExtend.Host.Core.Streaming;

/// <summary>
/// AIMD Adaptive Bitrate controller tuned for ultra-low-latency LAN / USB desktop streaming.
/// Reduces bitrate aggressively on packet loss or high decode/jitter latency, and ramps up
/// smoothly when link telemetry stays clean.
/// </summary>
public sealed class AdaptiveBitrateController
{
    public int MinBitrateBps { get; }
    public int MaxBitrateBps { get; }
    public int CurrentBitrateBps { get; private set; }

    private DateTimeOffset _lastAdjustment = DateTimeOffset.MinValue;

    public AdaptiveBitrateController(int initialBitrateBps, int minBitrateBps = 2_000_000, int maxBitrateBps = 45_000_000)
    {
        MinBitrateBps = Math.Max(500_000, minBitrateBps);
        MaxBitrateBps = Math.Max(MinBitrateBps, maxBitrateBps);
        CurrentBitrateBps = Math.Clamp(initialBitrateBps, MinBitrateBps, MaxBitrateBps);
    }

    public int Evaluate(StatsReportMessage stats, bool enabled)
    {
        if (!enabled)
            return CurrentBitrateBps;

        var now = DateTimeOffset.UtcNow;
        if ((now - _lastAdjustment).TotalMilliseconds < 400)
            return CurrentBitrateBps;

        _lastAdjustment = now;

        // Severe loss (> 2%) or extreme jitter (> 18 ms) or high decode backlog (> 22 ms)
        if (stats.PacketLossRate > 0.02f || stats.JitterMs > 18.0f || stats.DecodeLatencyMs > 22.0f)
        {
            CurrentBitrateBps = Math.Max(MinBitrateBps, (int)(CurrentBitrateBps * 0.72f));
        }
        // Mild congestion (> 0.4% loss or > 10 ms jitter)
        else if (stats.PacketLossRate > 0.004f || stats.JitterMs > 10.0f)
        {
            CurrentBitrateBps = Math.Max(MinBitrateBps, (int)(CurrentBitrateBps * 0.88f));
        }
        // Healthy link: additive increase (+10% or +750 kbps)
        else if (stats.PacketLossRate < 0.001f && stats.DecodeLatencyMs < 12.0f)
        {
            int step = Math.Max(750_000, (int)(CurrentBitrateBps * 0.10f));
            CurrentBitrateBps = Math.Min(MaxBitrateBps, CurrentBitrateBps + step);
        }

        return CurrentBitrateBps;
    }
}
