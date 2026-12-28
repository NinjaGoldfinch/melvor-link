namespace MelvorLink.Core;

/// <summary>
/// The pause before each new attempt to connect. Its limit goes 2, 4, 8 and so on to 60 seconds, and the
/// pause is random between half the limit and the limit, never under 2 seconds.
/// </summary>
public sealed class Backoff(Func<double> random)
{
    const double Least = 2;
    const double Most = 60;

    /// <summary>A connection that lasts this long starts the pauses again from 2 seconds.</summary>
    public static readonly TimeSpan Lasting = TimeSpan.FromSeconds(60);

    double _limit = Least;

    /// <summary>Connected is how long the last connection lasted, or zero when there was none.</summary>
    public TimeSpan Next(TimeSpan connected, bool refused)
    {
        if (connected >= Lasting) _limit = Least;
        if (refused) _limit = Most;
        double seconds = Math.Max(Least, _limit / 2 + random() * _limit / 2);
        _limit = Math.Min(Most, _limit * 2);
        return TimeSpan.FromSeconds(seconds);
    }
}
