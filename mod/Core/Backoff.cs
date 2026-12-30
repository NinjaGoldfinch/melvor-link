namespace MelvorLink.Core;

/// <summary>
/// The pause before each new attempt to connect. Its limit goes 8, 16, 32 and 60 seconds, and the pause is
/// random between half the limit and the limit. So the first is spread, and the mods that a restart of the
/// bridge closed at the same moment do not all come back at once.
/// </summary>
public sealed class Backoff(Func<double> random)
{
    const double First = 8;
    const double Most = 60;

    /// <summary>A connection that lasts this long starts the pauses again from the first limit.</summary>
    public static readonly TimeSpan Lasting = TimeSpan.FromSeconds(60);

    double _limit = First;

    /// <summary>Connected is how long the last connection lasted, or zero when there was none.</summary>
    public TimeSpan Next(TimeSpan connected, bool refused)
    {
        if (connected >= Lasting) _limit = First;
        if (refused) _limit = Most;
        double seconds = _limit / 2 + random() * _limit / 2;
        _limit = Math.Min(Most, _limit * 2);
        return TimeSpan.FromSeconds(seconds);
    }
}
