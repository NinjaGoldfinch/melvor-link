namespace MelvorLink.Core;

/// <summary>Computes bonfire burning state and depletion time from FiremakingEntity.Bonfire values.</summary>
public static class Bonfires
{
    static readonly TimeSpan Furthest = TimeSpan.FromDays(36525);

    public static BonfireInfo Read(bool active, bool hasTime, bool paused, double timeLeftMs, DateTimeOffset now)
    {
        bool burning = active && !paused && hasTime && !double.IsNaN(timeLeftMs) && timeLeftMs > 0;
        bool isPaused = active && hasTime && paused;
        DateTimeOffset? runsOutAt = burning ? RunsOutAt(timeLeftMs, now) : null;
        return new BonfireInfo(burning, runsOutAt) { Paused = isPaused };
    }

    static DateTimeOffset? RunsOutAt(double timeLeftMs, DateTimeOffset now)
    {
        if (!double.IsFinite(timeLeftMs) || timeLeftMs <= 0) return null;
        double ticks = timeLeftMs * TimeSpan.TicksPerMillisecond;
        if (!double.IsFinite(ticks) || ticks > Furthest.Ticks) return null;
        long count = (long)ticks;
        if (count > (DateTimeOffset.MaxValue - now).Ticks) return null;
        return now.AddTicks(count);
    }
}
