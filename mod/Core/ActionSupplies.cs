namespace MelvorLink.Core;

/// <summary>One item or currency tracker reading, as plain values copied from the game.</summary>
public sealed record SupplyReading(
    string Id, string Name, string Kind, long Quantity, IReadOnlyList<long> Samples);

/// <summary>Computes which supplies the active action is using up and when each runs out.</summary>
public static class ActionSupplies
{
    const int MaxSupplies = 10;

    public static IReadOnlyList<UsedSupply> InUse(
        DateTimeOffset now, TimeSpan samplePeriod, IReadOnlyList<SupplyReading> readings, CombatInfo? combat)
    {
        HashSet<string>? excluded = null;
        if (combat != null)
        {
            excluded = new HashSet<string>(StringComparer.Ordinal);
            if (combat.Food != null) excluded.Add(combat.Food.Id);
            if (combat.Ammo != null) excluded.Add(combat.Ammo.Id);
            if (combat.Spell != null)
            {
                foreach (RuneSupply rune in combat.Spell.Runes) excluded.Add(rune.Id);
            }
        }

        var byId = new Dictionary<string, UsedSupply>(StringComparer.Ordinal);
        foreach (SupplyReading r in readings)
        {
            if (excluded != null && excluded.Contains(r.Id)) continue;

            long sum = 0;
            foreach (long sample in r.Samples) sum += sample;
            if (sum >= 0) continue;

            double coveredTicks = samplePeriod > TimeSpan.Zero ? (double)r.Samples.Count * samplePeriod.Ticks : 0;
            DateTimeOffset? runsOutAt = null;
            if (coveredTicks >= LevelProgress.MinimumCovered.Ticks)
            {
                double quantity = Math.Max(0.0, r.Quantity);
                double ticks = quantity * coveredTicks / -(double)sum;
                if (ticks <= LevelProgress.Furthest.Ticks && ticks <= (DateTimeOffset.MaxValue - now).Ticks)
                    runsOutAt = now.AddTicks((long)ticks);
            }

            var candidate = new UsedSupply(r.Id, r.Name, r.Kind, r.Quantity, runsOutAt);
            if (!byId.TryGetValue(r.Id, out UsedSupply? existing) || IsEarlier(candidate.RunsOutAt, existing.RunsOutAt))
                byId[r.Id] = candidate;
        }

        var result = new List<UsedSupply>(byId.Values);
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

        if (result.Count > MaxSupplies) result.RemoveRange(MaxSupplies, result.Count - MaxSupplies);
        return result;
    }

    static bool IsEarlier(DateTimeOffset? candidate, DateTimeOffset? existing) =>
        candidate is { } c && (existing is not { } e || c < e);
}
