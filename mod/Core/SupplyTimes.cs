namespace MelvorLink.Core;

/// <summary>One item's recent quantities, and from them when it runs out.</summary>
internal sealed class UseRate
{
    static readonly TimeSpan Window = TimeSpan.FromMinutes(60);
    static readonly TimeSpan Enough = TimeSpan.FromMinutes(10);
    static readonly TimeSpan Furthest = TimeSpan.FromDays(36525);   // further off could overflow the date

    readonly List<(DateTimeOffset At, int Quantity)> _readings = [];
    string? _id;

    public void Forget() => _readings.Clear();

    /// <summary>Takes a reading. Usable is how much of the quantity can still be used.</summary>
    public DateTimeOffset? Add(DateTimeOffset at, string id, int quantity, int usable)
    {
        // An earlier time means the PC's clock was set back.
        if (id != _id || (_readings.Count > 0 && at < _readings[^1].At)) Forget();
        _id = id;
        _readings.Add((at, quantity));
        _readings.RemoveAll(r => at - r.At > Window);

        // Only falls count, so buying or finding more does not hide the use.
        long used = 0;
        for (int i = 1; i < _readings.Count; i++)
            used += Math.Max(0L, (long)_readings[i - 1].Quantity - _readings[i].Quantity);

        TimeSpan span = at - _readings[0].At;
        if (span < Enough || used == 0) return null;
        double ticks = (double)span.Ticks * usable / used;
        return ticks > Furthest.Ticks ? null : at.AddTicks((long)ticks);
    }
}

/// <summary>
/// Fills in when food, ammo and runes run out, from the snapshots it is given in turn. The time is each
/// snapshot's own. Nothing is read until the settling time after the first snapshot: a character just opened
/// may not have had its offline progress applied, which would look like use. The same follows a wake from
/// sleep, so when a settling time is set, a wait longer than it between two snapshots starts all of this again.
/// </summary>
public sealed class SupplyTimes(TimeSpan settle = default)
{
    readonly UseRate _food = new();
    readonly UseRate _ammo = new();
    readonly Dictionary<string, UseRate> _runes = [];
    DateTimeOffset? _first;
    DateTimeOffset? _last;
    bool _settled;
    string? _character;
    string? _spell;

    public Snapshot Update(Snapshot snapshot)
    {
        DateTimeOffset at = snapshot.TakenAt;
        if (settle > TimeSpan.Zero && at - _last > settle)
        {
            Forget();
            _first = null;
            _settled = false;
        }
        _last = at;

        if (!_settled)
        {
            if (_first == null || at < _first) _first = at;
            if (at - _first.Value < settle) return snapshot;
            _settled = true;
        }

        if (snapshot.Character != _character) Forget();
        _character = snapshot.Character;

        if (snapshot.Combat is not { } combat)
        {
            Forget();
            return snapshot;
        }
        return snapshot with
        {
            Combat = combat with
            {
                Food = Timed(_food, at, combat.Food),
                Ammo = Timed(_ammo, at, combat.Ammo),
                Spell = Timed(at, combat.Spell),
            },
        };
    }

    void Forget()
    {
        _food.Forget();
        _ammo.Forget();
        _runes.Clear();
    }

    static Supply? Timed(UseRate rate, DateTimeOffset at, Supply? supply)
    {
        if (supply != null) return supply with { RunsOutAt = rate.Add(at, supply.Id, supply.Quantity, supply.Quantity) };
        rate.Forget();
        return null;
    }

    SpellInfo? Timed(DateTimeOffset at, SpellInfo? spell)
    {
        // The same rune can have another cost in another spell.
        if (spell?.Id != _spell) _runes.Clear();
        _spell = spell?.Id;
        if (spell == null) return null;

        foreach (string gone in _runes.Keys.Except(spell.Runes.Select(r => r.Id)).ToList()) _runes.Remove(gone);
        return spell with { Runes = spell.Runes.Select(rune => Timed(at, rune)).ToList() };
    }

    RuneSupply Timed(DateTimeOffset at, RuneSupply rune)
    {
        if (!_runes.TryGetValue(rune.Id, out UseRate? rate)) _runes[rune.Id] = rate = new UseRate();
        // Too few for one cast is run out.
        int usable = rune.PerCast > 0 ? rune.Quantity - rune.Quantity % rune.PerCast : rune.Quantity;
        return rune with { RunsOutAt = rate.Add(at, rune.Id, rune.Quantity, usable) };
    }
}
