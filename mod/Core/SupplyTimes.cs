namespace MelvorLink.Core;

/// <summary>One item's recent use totals, and from them when it runs out.</summary>
internal sealed class UseRate
{
    static readonly TimeSpan Window = TimeSpan.FromMinutes(60);
    static readonly TimeSpan Enough = TimeSpan.FromMinutes(10);
    static readonly TimeSpan Furthest = TimeSpan.FromDays(36525);   // further off could overflow the date

    readonly List<(DateTimeOffset At, long Used)> _readings = [];
    string? _id;

    public void Forget() => _readings.Clear();

    /// <summary>Takes a reading. Total is cumulative use so far; usable is how much of the quantity can still be used.</summary>
    public DateTimeOffset? Add(DateTimeOffset at, string id, long total, int usable)
    {
        // An earlier time means the PC's clock was set back.
        if (id != _id || (_readings.Count > 0 && at < _readings[^1].At)) Forget();
        _id = id;
        _readings.Add((at, total));
        _readings.RemoveAll(r => at - r.At > Window);

        long used = total - _readings[0].Used;
        TimeSpan span = at - _readings[0].At;
        if (span < Enough || used <= 0) return null;
        double ticks = (double)span.Ticks * usable / used;
        return ticks > Furthest.Ticks ? null : at.AddTicks((long)ticks);
    }
}

/// <summary>
/// Fills in when food, ammo and runes run out, from the snapshots and cumulative use totals it is given in
/// turn. The time left comes from the snapshot's quantity and the rate from the totals. Nothing is read until
/// the settling time after the first snapshot: a character just opened may not have had its offline progress
/// applied, which would look like use. The same follows a wake from sleep, so when a settling time is set, a
/// wait longer than it between two snapshots starts all of this again.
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

    public Snapshot Update(Snapshot snapshot, IReadOnlyDictionary<string, long> used)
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
                Food = Timed(_food, at, combat.Food, used),
                Ammo = Timed(_ammo, at, combat.Ammo, used),
                Spell = Timed(at, combat.Spell, used),
            },
        };
    }

    void Forget()
    {
        _food.Forget();
        _ammo.Forget();
        _runes.Clear();
    }

    static Supply? Timed(UseRate rate, DateTimeOffset at, Supply? supply, IReadOnlyDictionary<string, long> used)
    {
        if (supply != null) return supply with { RunsOutAt = rate.Add(at, supply.Id, used.GetValueOrDefault(supply.Id), supply.Quantity) };
        rate.Forget();
        return null;
    }

    SpellInfo? Timed(DateTimeOffset at, SpellInfo? spell, IReadOnlyDictionary<string, long> used)
    {
        // The same rune can have another cost in another spell.
        if (spell?.Id != _spell) _runes.Clear();
        _spell = spell?.Id;
        if (spell == null) return null;

        foreach (string gone in _runes.Keys.Except(spell.Runes.Select(r => r.Id)).ToList()) _runes.Remove(gone);
        return spell with { Runes = spell.Runes.Select(rune => Timed(at, rune, used)).ToList() };
    }

    RuneSupply Timed(DateTimeOffset at, RuneSupply rune, IReadOnlyDictionary<string, long> used)
    {
        if (!_runes.TryGetValue(rune.Id, out UseRate? rate)) _runes[rune.Id] = rate = new UseRate();
        // Too few for one cast is run out.
        int usable = rune.PerCast > 0 ? rune.Quantity - rune.Quantity % rune.PerCast : rune.Quantity;
        return rune with { RunsOutAt = rate.Add(at, rune.Id, used.GetValueOrDefault(rune.Id), usable) };
    }
}
