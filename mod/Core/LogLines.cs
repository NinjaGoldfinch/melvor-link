namespace MelvorLink.Core;

/// <summary>Log lines from the connection, waiting for the game's thread to write them. The oldest is dropped.</summary>
public sealed class LogLines
{
    public const int Max = 64;

    readonly Lock _lock = new();
    readonly Queue<string> _lines = new();

    public void Add(string line)
    {
        lock (_lock)
        {
            if (_lines.Count == Max) _lines.Dequeue();
            _lines.Enqueue(line);
        }
    }

    public bool TryTake(out string line)
    {
        lock (_lock)
        {
            bool taken = _lines.TryDequeue(out string? next);
            line = next ?? "";
            return taken;
        }
    }
}

/// <summary>Allows one line for each reason in a given time. Not for use by two threads at once.</summary>
public sealed class LogLimit(TimeProvider time, TimeSpan every)
{
    readonly Dictionary<string, long> _last = new(StringComparer.Ordinal);

    public bool Allow(string reason)
    {
        if (_last.TryGetValue(reason, out long last) && time.GetElapsedTime(last) < every) return false;
        _last[reason] = time.GetTimestamp();
        return true;
    }

    public void Clear() => _last.Clear();
}
