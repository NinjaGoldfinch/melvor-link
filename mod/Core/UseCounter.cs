namespace MelvorLink.Core;

/// <summary>
/// Counts what combat uses by item id. Any thread may call it, a total only grows, and a new counter is
/// made with every character.
/// </summary>
public sealed class UseCounter
{
    readonly Lock _lock = new();
    readonly Dictionary<string, long> _totals = [];

    public void Add(string id, long amount)
    {
        if (amount <= 0) return;
        lock (_lock) _totals[id] = _totals.GetValueOrDefault(id) + amount;
    }

    public IReadOnlyDictionary<string, long> Totals()
    {
        lock (_lock) return new Dictionary<string, long>(_totals);
    }
}
