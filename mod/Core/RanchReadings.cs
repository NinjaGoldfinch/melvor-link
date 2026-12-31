namespace MelvorLink.Core;

/// <summary>One ranching enclosure's needs, as plain values copied from the game.</summary>
public sealed record EnclosureReading(
    int Animals, double Maintenance, double Hunger, double Happiness, double Satisfaction, int WantingPets);

/// <summary>One animal's feed requirement and preservation chance, as plain values copied from the game.</summary>
public sealed record FeedReading(
    string Id, string Name, int InBank, double Eaten, double PreservationChance);

/// <summary>Computes ranching attention counts and feed depletion times.</summary>
public static class RanchReadings
{
    const double AttentionThreshold = 0.75;
    const int MaxFeeds = 10;
    static readonly TimeSpan Furthest = TimeSpan.FromDays(36525);

    public static RanchingNeeds Needs(IReadOnlyList<EnclosureReading> enclosures)
    {
        int pets = 0;
        int repairs = 0;
        int? lowestMaintenance = null;
        int hungry = 0;
        int unhappy = 0;
        int unsatisfied = 0;

        foreach (EnclosureReading e in enclosures)
        {
            if (e.Animals <= 0) continue;

            if (e.WantingPets > 0) pets += e.WantingPets;
            if (e.Maintenance <= AttentionThreshold)
            {
                repairs++;
                int pct = (int)Math.Floor(Math.Round(Math.Clamp(e.Maintenance, 0.0, 1.0) * 100.0, 4));
                if (lowestMaintenance is not { } low || pct < low) lowestMaintenance = pct;
            }
            if (e.Hunger <= AttentionThreshold) hungry++;
            if (e.Happiness <= AttentionThreshold) unhappy++;
            if (e.Satisfaction <= AttentionThreshold) unsatisfied++;
        }

        return new RanchingNeeds(pets, repairs, lowestMaintenance, hungry, unhappy, unsatisfied);
    }

    public static IReadOnlyList<FeedSupply>? Feed(
        IReadOnlyList<FeedReading> readings, DateTimeOffset? nextFeedingAt, TimeSpan? interval) =>
        CapFeed(AllFeed(readings, nextFeedingAt, interval));

    public static IReadOnlyList<FeedSupply>? AllFeed(
        IReadOnlyList<FeedReading> readings, DateTimeOffset? nextFeedingAt, TimeSpan? interval)
    {
        var totals = new Dictionary<string, (string Name, int Quantity, double PerFeeding)>(StringComparer.Ordinal);
        foreach (FeedReading r in readings)
        {
            if (!double.IsFinite(r.PreservationChance) || !double.IsFinite(r.Eaten)) return null;

            double chance = Math.Clamp(r.PreservationChance, 0.0, 1.0);
            double used = Math.Max(0.0, r.Eaten) * (1.0 - chance);
            if (totals.TryGetValue(r.Id, out var existing))
            {
                string name = string.IsNullOrEmpty(existing.Name) ? r.Name : existing.Name;
                totals[r.Id] = (name, existing.Quantity, existing.PerFeeding + used);
            }
            else
            {
                totals[r.Id] = (r.Name, r.InBank, used);
            }
        }

        var result = new List<FeedSupply>(totals.Count);
        foreach ((string id, (string name, int quantity, double rawPerFeeding)) in totals)
        {
            double perFeeding = Math.Round(rawPerFeeding, 3);
            DateTimeOffset? runsOutAt = RunsOutAt(quantity, perFeeding, nextFeedingAt, interval);
            result.Add(new FeedSupply(id, name, quantity, perFeeding, runsOutAt));
        }

        result.Sort((a, b) =>
        {
            int byTime = (a.RunsOutAt, b.RunsOutAt) switch
            {
                (null, null) => 0,
                (null, not null) => 1,
                (not null, null) => -1,
                ({ } at, { } bt) => at.CompareTo(bt),
            };
            return byTime != 0 ? byTime : string.CompareOrdinal(a.Id, b.Id);
        });

        return result;
    }

    public static IReadOnlyList<FeedSupply>? CapFeed(IReadOnlyList<FeedSupply>? feeds)
    {
        if (feeds is null || feeds.Count <= MaxFeeds) return feeds;
        var capped = new FeedSupply[MaxFeeds];
        for (int i = 0; i < MaxFeeds; i++) capped[i] = feeds[i];
        return capped;
    }

    public static TimeSpan? IntervalFromMs(double milliseconds)
    {
        if (!double.IsFinite(milliseconds) || milliseconds <= 0) return null;
        double ticks = milliseconds * TimeSpan.TicksPerMillisecond;
        if (ticks > TimeSpan.MaxValue.Ticks) return null;
        long count = (long)ticks;
        return count > 0 ? TimeSpan.FromTicks(count) : null;
    }

    static DateTimeOffset? RunsOutAt(
        int quantity, double perFeeding, DateTimeOffset? nextFeedingAt, TimeSpan? interval)
    {
        if (nextFeedingAt is not { } next || interval is not { } iv || iv <= TimeSpan.Zero || perFeeding <= 0)
            return null;

        double feedings = Math.Floor(Math.Max(0, quantity) / perFeeding);
        double extraIntervals = Math.Max(0.0, feedings - 1.0);
        double extraTicks = extraIntervals * iv.Ticks;
        if (!double.IsFinite(extraTicks) || extraTicks > Furthest.Ticks) return null;

        long ticks = (long)extraTicks;
        if (ticks > (DateTimeOffset.MaxValue - next).Ticks) return null;
        return next.AddTicks(ticks);
    }
}
