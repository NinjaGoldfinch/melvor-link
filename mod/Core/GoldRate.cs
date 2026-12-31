using System.Numerics;

namespace MelvorLink.Core;

/// <summary>
/// One item's or currency's tracker samples, with what one of it is worth in gold, as plain values copied
/// from the game.
/// </summary>
public sealed record GoldReading(long Price, IReadOnlyList<long> Samples);

/// <summary>Computes the footer's gold an hour: what was gained less what was used, at what it sells for.</summary>
public static class GoldRate
{
    public const string GoldPieces = "MelvorBase:GoldPieces";

    /// <summary>What one is worth in gold: nothing when it sells for another currency.</summary>
    public static long Price(string? currencyId, long quantity) =>
        string.Equals(currencyId, GoldPieces, StringComparison.Ordinal) ? quantity : 0;

    /// <summary>
    /// Null when under 60 seconds are covered, when nothing worth gold was gained or used, or when the rate does
    /// not fit. Gains and use that balance give 0.
    /// </summary>
    public static long? PerHour(TimeSpan samplePeriod, IReadOnlyList<GoldReading> readings)
    {
        if (samplePeriod <= TimeSpan.Zero) return null;

        BigInteger total = 0;
        bool moved = false;
        int covered = 0;
        foreach (GoldReading r in readings)
        {
            covered = Math.Max(covered, r.Samples.Count);
            if (r.Price == 0) continue;
            foreach (long sample in r.Samples)
            {
                if (sample == 0) continue;
                moved = true;
                total += (BigInteger)sample * r.Price;
            }
        }

        BigInteger coveredTicks = (BigInteger)covered * samplePeriod.Ticks;
        if (!moved || coveredTicks < LevelProgress.MinimumCovered.Ticks) return null;
        return Hourly(total, coveredTicks);
    }

    /// <summary>
    /// The amount over the covered ticks as a rate an hour, rounded to even as <see cref="Math.Round(double)"/>
    /// does but without loss. Null when it does not fit. <paramref name="coveredTicks"/> is above 0.
    /// </summary>
    internal static long? Hourly(BigInteger amount, BigInteger coveredTicks)
    {
        BigInteger rate = BigInteger.DivRem(amount * TimeSpan.TicksPerHour, coveredTicks, out BigInteger rest);
        int half = (BigInteger.Abs(rest) * 2).CompareTo(coveredTicks);
        if (half > 0 || (half == 0 && !rate.IsEven)) rate += rest.Sign;
        return rate >= long.MinValue && rate <= long.MaxValue ? (long)rate : null;
    }
}
