using System.Threading.Channels;

namespace MelvorLink.Core;

/// <summary>
/// What waits to be sent. The game's thread and the connection both call it, so every method takes one short
/// lock, with no I/O inside it.
/// </summary>
public sealed class Outbox
{
    public const int MaxAlerts = 256;
    public const int MaxRequests = 16;

    /// <summary>One thing to send.</summary>
    public abstract record Item;
    public sealed record SnapshotItem(Snapshot? Snapshot) : Item;
    public sealed record AlertItem(AlertEvent Alert) : Item;
    /// <summary>Snapshot is the newest one at the time of sending.</summary>
    public sealed record AnswerItem(Request Request, Snapshot? Snapshot) : Item;

    readonly Lock _lock = new();

    // A writer never runs the reader's continuation, so the game's thread only leaves a note.
    readonly Channel<bool> _signal = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, AllowSynchronousContinuations = false });

    readonly List<(AlertEvent Alert, long Order)> _alerts = [];
    readonly Dictionary<string, (AlertEvent Alert, long Order)> _open = new(StringComparer.Ordinal);
    readonly Queue<AlertEvent> _repeat = new();
    readonly Queue<Request> _requests = new();

    Snapshot? _snapshot;
    bool _snapshotWaits;
    bool _snapshotFirst;
    long _snapshotOrder;
    long _order;
    bool _full;

    public void SnapshotTaken(Snapshot? snapshot)
    {
        lock (_lock)
        {
            _snapshot = snapshot;
            if (!_snapshotWaits) _snapshotOrder = ++_order;
            _snapshotWaits = true;
        }
        _signal.Writer.TryWrite(true);
    }

    /// <summary>True when the store has just started to drop its oldest alerts.</summary>
    public bool AlertRaised(AlertEvent alert)
    {
        bool startedToDrop = false;
        lock (_lock)
        {
            long order = ++_order;
            if (alert.DedupeKey is { } key)
            {
                _alerts.RemoveAll(waiting => waiting.Alert.DedupeKey == key);
                if (alert.State == "resolved") _open.Remove(key);
                else _open[key] = (alert, order);
            }
            _alerts.Add((alert, order));
            if (_alerts.Count > MaxAlerts)
            {
                _alerts.RemoveAt(0);
                startedToDrop = !_full;
                _full = true;
            }
        }
        _signal.Writer.TryWrite(true);
        return startedToDrop;
    }

    /// <summary>False when too many requests wait and this one is dropped.</summary>
    public bool Requested(Request request)
    {
        lock (_lock)
        {
            if (_requests.Count >= MaxRequests) return false;
            _requests.Enqueue(request);
        }
        _signal.Writer.TryWrite(true);
        return true;
    }

    /// <summary>
    /// Starts a connection: the newest snapshot goes first, then the open alerts that are not waiting.
    /// Requests of an older connection are forgotten.
    /// </summary>
    public void Begin()
    {
        lock (_lock)
        {
            _requests.Clear();
            _snapshotFirst = true;
            _repeat.Clear();
            var waiting = new HashSet<AlertEvent>(_alerts.Select(a => a.Alert), ReferenceEqualityComparer.Instance);
            foreach (var (alert, _) in _open.Values.OrderBy(open => open.Order))
                if (!waiting.Contains(alert)) _repeat.Enqueue(alert);
        }
    }

    /// <summary>The next thing to send, or null when nothing waits. An alert stays until <see cref="Sent"/>.</summary>
    public Item? Next()
    {
        lock (_lock)
        {
            if (_snapshotFirst)
            {
                _snapshotFirst = false;
                _snapshotWaits = false;
                return new SnapshotItem(_snapshot);
            }

            while (_repeat.TryDequeue(out AlertEvent? repeat))
            {
                // Not one that was replaced or resolved since Begin.
                if (_open.TryGetValue(repeat.DedupeKey!, out var open) && ReferenceEquals(open.Alert, repeat))
                    return new AlertItem(repeat);
            }

            if (_requests.TryDequeue(out Request? request)) return new AnswerItem(request, _snapshot);

            if (_snapshotWaits && (_alerts.Count == 0 || _snapshotOrder < _alerts[0].Order))
            {
                _snapshotWaits = false;
                return new SnapshotItem(_snapshot);
            }

            return _alerts.Count > 0 ? new AlertItem(_alerts[0].Alert) : null;
        }
    }

    /// <summary>The alert's send has finished. One that has replaced it meanwhile stays.</summary>
    public void Sent(AlertEvent alert)
    {
        lock (_lock)
        {
            _alerts.RemoveAll(waiting => ReferenceEquals(waiting.Alert, alert));
            if (_alerts.Count < MaxAlerts) _full = false;
        }
    }

    /// <summary>Completes when something has been handed over since the last time it completed.</summary>
    public Task Work() => _signal.Reader.ReadAsync().AsTask();
}
