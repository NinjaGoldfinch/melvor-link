namespace MelvorLink.Core;

/// <summary>One farming automation item reading: bank quantity, estimated daily use, and highest cost per step.</summary>
public readonly record struct AutomationReading(
    string Id, int Quantity, double PerDay, int StepCost = 1, string? Name = null);

/// <summary>
/// Tracks farming automation items per opened character and computes when each runs out.
/// Readings at 0 a day or less are treated as not in the estimate. An item that leaves the estimate
/// while used up (0 left or below one step's cost) stays listed with a null RunsOutAt until
/// no plot is empty or it is used again.
/// </summary>
public sealed class AutomationItems
{
    static readonly TimeSpan Furthest = TimeSpan.FromDays(36525);

    readonly Dictionary<string, (int Quantity, bool UsedUp, string? Name)> _active = new(StringComparer.Ordinal);
    readonly Dictionary<string, (int Quantity, string? Name)> _held = new(StringComparer.Ordinal);

    public IReadOnlyList<Supply> Update(IEnumerable<AutomationReading> readings, int emptyPlots, DateTimeOffset now)
    {
        var byId = new Dictionary<string, AutomationReading>(StringComparer.Ordinal);
        foreach (AutomationReading reading in readings) byId[reading.Id] = reading;

        var result = new List<Supply>();
        var nextActive = new Dictionary<string, (int Quantity, bool UsedUp, string? Name)>(StringComparer.Ordinal);

        foreach (AutomationReading r in byId.Values)
        {
            if (r.PerDay <= 0) continue;
            bool usedUp = IsUsedUp(r.Quantity, r.StepCost);
            nextActive[r.Id] = (r.Quantity, usedUp, r.Name);
            _held.Remove(r.Id);

            DateTimeOffset runsOutAt = usedUp ? now : RunsOutAt(now, r.Quantity, r.PerDay);
            result.Add(new Supply(r.Id, r.Quantity, runsOutAt, r.Name));
        }

        foreach ((string id, (int prevQuantity, bool prevUsedUp, string? prevName)) in _active)
        {
            if (nextActive.ContainsKey(id) || emptyPlots <= 0) continue;

            if (byId.TryGetValue(id, out AutomationReading r))
            {
                if (IsUsedUp(r.Quantity, r.StepCost)) _held[id] = (r.Quantity, r.Name ?? prevName);
            }
            else if (prevUsedUp)
            {
                _held[id] = (prevQuantity, prevName);
            }
        }

        _active.Clear();
        foreach ((string id, var state) in nextActive) _active[id] = state;

        if (emptyPlots <= 0)
        {
            _held.Clear();
        }
        else
        {
            foreach (string id in _held.Keys.ToList())
            {
                if (byId.TryGetValue(id, out AutomationReading r))
                    _held[id] = (r.Quantity, r.Name ?? _held[id].Name);
                (int quantity, string? name) = _held[id];
                result.Add(new Supply(id, quantity, null, name));
            }
        }

        result.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
        return result;
    }

    static bool IsUsedUp(int quantity, int stepCost) => quantity <= 0 || quantity < stepCost;

    static DateTimeOffset RunsOutAt(DateTimeOffset now, int quantity, double perDay)
    {
        double days = quantity / perDay;
        if (double.IsNaN(days) || double.IsInfinity(days) || days >= Furthest.TotalDays) return now + Furthest;
        long ticks = (long)(days * TimeSpan.TicksPerDay);
        return ticks >= Furthest.Ticks ? now + Furthest : now.AddTicks(ticks);
    }
}
