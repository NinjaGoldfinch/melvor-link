using System.Numerics;

namespace MelvorLink.Core;

/// <summary>
/// Counts whole actions and enemies killed. Any thread may add to it, a total only grows, and a new counter is
/// made with every character.
/// </summary>
public sealed class ActionCounter
{
    const string Combat = "MelvorBase:Combat";

    long _actions;
    long _kills;

    /// <summary>Whether the game's events for actions are being listened to. Set on the game's thread.</summary>
    public bool WatchesActions { get; set; }

    /// <summary>Whether the game's events for kills are being listened to. Set on the game's thread.</summary>
    public bool WatchesKills { get; set; }

    /// <summary>A step that is only part of an action does not count.</summary>
    public void ActionDone(bool isSubAction)
    {
        if (!isSubAction) Interlocked.Increment(ref _actions);
    }

    public void EnemyKilled() => Interlocked.Increment(ref _kills);

    /// <summary>Kills in a fight, else actions. Null when what would be counted is not watched.</summary>
    public long? Count(string skillId) =>
        string.Equals(skillId, Combat, StringComparison.Ordinal)
            ? WatchesKills ? Interlocked.Read(ref _kills) : null
            : WatchesActions ? Interlocked.Read(ref _actions) : null;
}

/// <summary>
/// Computes actions an hour from readings of an <see cref="ActionCounter"/> over the last 10 minutes of the
/// game's ticks. Used on one thread, and a new one is made with every character.
/// </summary>
public sealed class ActionRate
{
    /// <summary>Far above the readings of 10 minutes, so that a very short tick cannot fill the memory.</summary>
    public const int MaxReadings = 256;

    readonly List<(long Tick, long Count)> _readings = [];
    string _skillId = "";
    string _target = "";

    /// <summary>How many readings are kept.</summary>
    public int Kept => _readings.Count;

    /// <summary>
    /// Takes one reading and returns the rate, or null when under 60 seconds of ticks are covered, when no action
    /// was added in them or when the rate does not fit. A null count or tick forgets the readings.
    /// </summary>
    public long? Update(string skillId, string target, long? count, long? tick, TimeSpan tickLength)
    {
        if (count is not { } total || tick is not { } now || tickLength <= TimeSpan.Zero)
        {
            _readings.Clear();
            return null;
        }

        if (!string.Equals(skillId, _skillId, StringComparison.Ordinal)
            || !string.Equals(target, _target, StringComparison.Ordinal)
            || (_readings.Count > 0 && (now < _readings[^1].Tick || total < _readings[^1].Count)))
        {
            _readings.Clear();
            _skillId = skillId;
            _target = target;
        }

        if (_readings.Count == 0 || now > _readings[^1].Tick) _readings.Add((now, total));
        else if (_readings.Count > 1) _readings[^1] = (now, total);

        // The newest reading that is 10 minutes old or more stays as the base, so one that covers hours counts
        // whole until newer ones cover 10 minutes.
        BigInteger window = LevelProgress.ShortestPeriod.Ticks;
        while (_readings.Count > 1 && Span(_readings[1].Tick, _readings[^1].Tick, tickLength) >= window)
            _readings.RemoveAt(0);
        if (_readings.Count > MaxReadings) _readings.RemoveAt(1);

        BigInteger covered = Span(_readings[0].Tick, _readings[^1].Tick, tickLength);
        BigInteger done = (BigInteger)_readings[^1].Count - _readings[0].Count;
        if (covered < LevelProgress.MinimumCovered.Ticks || done <= 0) return null;
        return GoldRate.Hourly(done, covered);
    }

    static BigInteger Span(long from, long to, TimeSpan tickLength) => ((BigInteger)to - from) * tickLength.Ticks;
}
