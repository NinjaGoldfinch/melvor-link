namespace MelvorLink.Core;

/// <summary>One skill's tracker readings, as plain values copied from the game.</summary>
public sealed record SkillReading(
    string Id, string Name, int Level, bool AtCap, double XpIntoLevel, double XpToNextLevel, IReadOnlyList<double> Samples);

/// <summary>Computes per-skill level progress, XP per hour, and time to next level from tracker samples.</summary>
public static class LevelProgress
{
    public static readonly TimeSpan ShortestPeriod = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan MinimumCovered = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan Furthest = TimeSpan.FromDays(36525);

    public static IReadOnlyList<SkillInfo> Skills(
        DateTimeOffset now, TimeSpan samplePeriod, IReadOnlyList<SkillReading> readings)
    {
        bool single = readings.Count == 1;
        var entries = new List<(double Gain, SkillInfo Info)>(readings.Count);

        foreach (SkillReading r in readings)
        {
            double gain = 0;
            foreach (double sample in r.Samples) gain += sample;
            if (!single && !(gain > 0)) continue;

            double coveredTicks = samplePeriod > TimeSpan.Zero ? (double)r.Samples.Count * samplePeriod.Ticks : 0;
            long? xpPerHour = null;
            DateTimeOffset? nextLevelAt = null;
            if (coveredTicks >= MinimumCovered.Ticks && double.IsFinite(gain) && gain > 0)
            {
                xpPerHour = (long)Math.Round(gain * TimeSpan.TicksPerHour / coveredTicks);
                if (!r.AtCap)
                {
                    double ticks = Math.Max(0, r.XpToNextLevel) * coveredTicks / gain;
                    if (ticks <= Furthest.Ticks && ticks <= (DateTimeOffset.MaxValue - now).Ticks)
                        nextLevelAt = now.AddTicks((long)ticks);
                }
            }

            long? xpIntoLevel = r.AtCap ? null : Math.Max(0L, (long)Math.Floor(r.XpIntoLevel));
            long? xpToNextLevel = r.AtCap ? null : Math.Max(1L, (long)Math.Ceiling(r.XpToNextLevel));
            entries.Add((gain, new SkillInfo(r.Id, r.Name, r.Level, xpIntoLevel, xpToNextLevel, xpPerHour, nextLevelAt)));
        }

        entries.Sort((a, b) =>
        {
            int byGain = b.Gain.CompareTo(a.Gain);
            return byGain != 0 ? byGain : string.CompareOrdinal(a.Info.Id, b.Info.Id);
        });

        var result = new List<SkillInfo>(entries.Count);
        foreach ((_, SkillInfo info) in entries) result.Add(info);
        return result;
    }
}
