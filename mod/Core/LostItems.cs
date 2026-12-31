namespace MelvorLink.Core;

/// <summary>
/// Tracks items lost to a full bank per opened character.
/// </summary>
public sealed class LostItems
{
    const int MaxItems = 5;
    static readonly TimeSpan FutureSkew = TimeSpan.FromSeconds(10);

    DateTimeOffset? _prevAt;
    DateTimeOffset? _fullSince;

    public BankInfo Update(int used, int max, IReadOnlyList<LogEntry>? entries, DateTimeOffset now)
    {
        if (used < max)
        {
            _fullSince = null;
            _prevAt = now;
            return new BankInfo(used, max, entries == null ? null : []);
        }

        if (_fullSince == null)
        {
            _fullSince = _prevAt is { } prev && prev < now ? prev : now;
        }
        else if (_prevAt is { } prev && now < prev)
        {
            _fullSince = now;
        }

        _prevAt = now;

        if (entries == null) return new BankInfo(used, max, null);

        DateTimeOffset since = _fullSince.Value;
        DateTimeOffset latest = now + FutureSkew;

        var matching = entries
            .Where(e => e.Kind == LogEntryKind.BankLost
                && !string.IsNullOrEmpty(e.ItemId)
                && e.At > since
                && e.At <= latest)
            .OrderByDescending(e => e.At);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lost = new List<LostItem>(MaxItems);
        foreach (LogEntry entry in matching)
        {
            if (!seen.Add(entry.ItemId!)) continue;
            lost.Add(new LostItem(entry.ItemId!, entry.ItemName ?? ""));
            if (lost.Count >= MaxItems) break;
        }

        return new BankInfo(used, max, lost);
    }
}
