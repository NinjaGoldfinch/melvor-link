namespace MelvorLink.Core;

public enum LogEntryKind
{
    Reason,
    BankLost,
}

/// <summary>Plain copy of a relevant entry from the game's event log.</summary>
public sealed record LogEntry(LogEntryKind Kind, DateTimeOffset At, string? ItemId = null, string? ItemName = null);

public enum StopCauseKind
{
    OutOfSupply,
    BankFull,
}

/// <summary>Why the previous action stopped, worked out from the snapshot and event log.</summary>
public sealed record StopReason(StopCauseKind Kind, string? ItemId = null, string? ItemName = null);

/// <summary>Computes stopped metadata and infers why an action stopped.</summary>
public static class StopReasons
{
    static readonly TimeSpan LogSkew = TimeSpan.FromSeconds(10);
    static readonly TimeSpan SupplyWindow = TimeSpan.FromMinutes(2);

    public static StoppedInfo? Stopped(
        ActionInfo? action, IReadOnlyList<LogEntry>? entries, bool? stopsWhenFull)
    {
        if (action != null || entries == null) return null;

        DateTimeOffset? reasonAt = null;
        DateTimeOffset? bankLostAt = null;
        foreach (LogEntry entry in entries)
        {
            if (entry.Kind == LogEntryKind.Reason)
            {
                if (reasonAt is not { } r || entry.At > r) reasonAt = entry.At;
            }
            else if (entry.Kind == LogEntryKind.BankLost)
            {
                if (bankLostAt is not { } b || entry.At > b) bankLostAt = entry.At;
            }
        }
        return new StoppedInfo(reasonAt, bankLostAt, stopsWhenFull);
    }

    public static StopReason? Why(ActionInfo? lastAction, DateTimeOffset? lastSeenAt, Snapshot snapshot)
    {
        if (snapshot.Stopped is not { } stopped || lastSeenAt is not { } seenAt) return null;

        DateTimeOffset min = seenAt - LogSkew;
        DateTimeOffset max = snapshot.TakenAt + LogSkew;

        if (stopped.ReasonAt is { } reasonAt && reasonAt >= min && reasonAt <= max)
        {
            UsedSupply? soonest = lastAction?.Supplies?
                .Where(s => s.RunsOutAt is { } runsOut && runsOut - seenAt <= SupplyWindow)
                .OrderBy(s => s.RunsOutAt!.Value)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .FirstOrDefault();

            return soonest != null
                ? new StopReason(StopCauseKind.OutOfSupply, soonest.Id, soonest.Name)
                : new StopReason(StopCauseKind.OutOfSupply);
        }

        if (stopped.BankLostAt is { } bankAt
            && bankAt >= min
            && bankAt <= max
            && stopped.StopsWhenFull == true
            && snapshot.Bank is { } bank
            && bank.Used >= bank.Max)
        {
            return new StopReason(StopCauseKind.BankFull);
        }

        return null;
    }
}
