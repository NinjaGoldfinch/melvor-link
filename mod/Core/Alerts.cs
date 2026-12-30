namespace MelvorLink.Core;

/// <summary>
/// Evaluates snapshots and deaths against thresholds to produce open, worsened, and resolved alert events.
/// </summary>
public sealed class Alerts(string session, AlertSettings? settings = null)
{
    const string Service = "melvor-idle-2";

    static readonly string[] AlertOrder = ["food", "ammo", "runes", "supply", "idle", "farming", "wine", "ranching", "bank"];

    readonly AlertSettings _settings = settings ?? new AlertSettings();
    readonly Dictionary<string, OpenAlert> _open = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> _supplyWaitSince = new(StringComparer.Ordinal);
    readonly HashSet<string> _armedSupplies = new(StringComparer.Ordinal);

    long _nextId;
    string? _character;
    DateTimeOffset? _first;
    DateTimeOffset? _last;
    bool _settled;
    bool _actionSeen;
    (string SkillId, string Target)? _lastAction;
    DateTimeOffset? _idleSince;
    DateTimeOffset? _farmingReadySince;
    DateTimeOffset? _ranchingSince;

    sealed record OpenAlert(
        int Level, string Severity, string Kind, string? ItemId = null, int? Quantity = null, string? ItemName = null);

    public IReadOnlyList<AlertEvent> Update(Snapshot snapshot)
    {
        var events = new List<AlertEvent>();
        DateTimeOffset at = snapshot.TakenAt;

        if (_character != null && snapshot.Character != _character)
        {
            ResolveAll(_character, at, events);
            Reset();
        }

        if (_last != null && ((_settings.Gap > TimeSpan.Zero && at - _last.Value > _settings.Gap) || at < _last.Value))
        {
            _first = null;
            _settled = false;
            ClearWaits();
        }

        _character = snapshot.Character;
        _last = at;

        if (!_settled)
        {
            _first ??= at;
            if (at - _first.Value < _settings.Settle) return events;
            _settled = true;
        }

        EvaluateFood(snapshot, events);
        EvaluateAmmo(snapshot, events);
        EvaluateRunes(snapshot, events);
        EvaluateActivitySupply(snapshot, events);
        EvaluateIdle(snapshot, events);
        EvaluateFarming(snapshot, events);
        EvaluateWine(snapshot, events);
        EvaluateRanching(snapshot, events);
        EvaluateBank(snapshot, events);

        return events;
    }

    public IReadOnlyList<AlertEvent> Died(Death death)
    {
        _actionSeen = false;
        _idleSince = null;

        string title = death.ItemId != null && death.Quantity != null
            ? $"Died, lost {death.Quantity} {death.ItemId}"
            : "Died, lost nothing";

        var fields = new Dictionary<string, object?>
        {
            ["character"] = death.Character,
            ["item_id"] = death.ItemId,
            ["quantity"] = death.Quantity,
        };

        return [NewEvent("death", "combat.death", "error", state: null, dedupeKey: null, title, fields, death.At)];
    }

    public IReadOnlyList<AlertEvent> Closed(DateTimeOffset at)
    {
        var events = new List<AlertEvent>();
        if (_character != null) ResolveAll(_character, at, events);
        Reset();
        return events;
    }

    void Reset()
    {
        _character = null;
        _first = null;
        _last = null;
        _settled = false;
        _actionSeen = false;
        _lastAction = null;
        ClearWaits();
        _open.Clear();
    }

    void ClearWaits()
    {
        _idleSince = null;
        _farmingReadySince = null;
        _ranchingSince = null;
        _supplyWaitSince.Clear();
        _armedSupplies.Clear();
    }

    void ResolveAll(string character, DateTimeOffset at, List<AlertEvent> events)
    {
        foreach (string name in AlertOrder)
        {
            if (!_open.Remove(name, out OpenAlert? open)) continue;
            events.Add(ResolveEvent(name, open, character, at, EmptyFields(name, character), "Character closed"));
        }
    }

    void EvaluateFood(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Combat is not { } combat)
        {
            ResolveIfOpen("food", snapshot.Character, snapshot.TakenAt, "The fight ended",
                SupplyFields(snapshot.Character, null, null, null), events);
            return;
        }

        if (combat.Food is not { } food)
        {
            OpenOrWorsen("food", "combat.food_low", 2, "error", snapshot.Character, snapshot.TakenAt,
                "No food selected", SupplyFields(snapshot.Character, null, 0, null), events, itemId: null, quantity: 0);
            return;
        }

        EvaluateSupply("food", "combat.food_low", "Food", food, snapshot.Character, snapshot.TakenAt, events);
    }

    void EvaluateAmmo(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Combat is not { } combat)
        {
            ResolveIfOpen("ammo", snapshot.Character, snapshot.TakenAt, "The fight ended",
                SupplyFields(snapshot.Character, null, null, null), events);
            return;
        }

        if (combat.Ammo is not { } ammo)
        {
            ResolveIfOpen("ammo", snapshot.Character, snapshot.TakenAt, "No ammo needed",
                SupplyFields(snapshot.Character, null, null, null), events);
            return;
        }

        EvaluateSupply("ammo", "combat.ammo_low", "Ammo", ammo, snapshot.Character, snapshot.TakenAt, events);
    }

    void EvaluateSupply(
        string name, string kind, string label, Supply supply,
        string character, DateTimeOffset at, List<AlertEvent> events)
    {
        var fields = SupplyFields(character, supply.Id, supply.Quantity, supply.RunsOutAt);

        if (_open.TryGetValue(name, out OpenAlert? open) && IsSupplyResolved(supply, open, at))
        {
            _open.Remove(name);
            events.Add(ResolveEvent(name, open, character, at, fields));
            return;
        }

        if (supply.Quantity <= 0)
        {
            OpenOrWorsen(name, kind, 2, "error", character, at, $"No {label.ToLowerInvariant()} left",
                fields, events, supply.Id, supply.Quantity);
            return;
        }

        bool low = supply.Quantity <= _settings.SupplyOpenQuantity
            || (supply.RunsOutAt is { } runsOut && runsOut - at <= _settings.SupplyOpenTime);
        if (low)
        {
            OpenOrWorsen(name, kind, 1, "warn", character, at, $"Low {label.ToLowerInvariant()}: {supply.Quantity} left",
                fields, events, supply.Id, supply.Quantity);
        }
    }

    bool IsSupplyResolved(Supply supply, OpenAlert open, DateTimeOffset at)
    {
        if (supply.RunsOutAt is { } runsOut)
        {
            return runsOut - at > _settings.SupplyResolveTime
                && supply.Quantity > _settings.SupplyResolveQuantity;
        }

        return supply.Quantity > _settings.SupplyResolveQuantity
            && (supply.Quantity > (open.Quantity ?? int.MaxValue) || supply.Id != open.ItemId);
    }

    void EvaluateRunes(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Combat is not { } combat)
        {
            ResolveIfOpen("runes", snapshot.Character, snapshot.TakenAt, "The fight ended",
                RuneFields(snapshot.Character, null, null, null, null), events);
            return;
        }

        if (combat.Spell is not { } spell || spell.Runes.Count == 0)
        {
            ResolveIfOpen("runes", snapshot.Character, snapshot.TakenAt, "No runes needed",
                RuneFields(snapshot.Character, combat.Spell?.Id, null, null, null), events);
            return;
        }

        DateTimeOffset at = snapshot.TakenAt;
        RuneSupply? uncastable = spell.Runes
            .Where(r => r.PerCast > 0 && r.Quantity < r.PerCast)
            .OrderBy(r => r.Quantity / r.PerCast)
            .ThenBy(r => r.RunsOutAt ?? DateTimeOffset.MaxValue)
            .FirstOrDefault();

        if (_open.TryGetValue("runes", out OpenAlert? open) && uncastable == null && AreRunesResolved(spell, open, at))
        {
            _open.Remove("runes");
            RuneSupply? shown = spell.Runes.FirstOrDefault(r => r.Id == open.ItemId);
            events.Add(ResolveEvent("runes", open, snapshot.Character, at,
                RuneFields(snapshot.Character, spell.Id, shown?.Id ?? open.ItemId, shown?.Quantity, shown?.RunsOutAt)));
            return;
        }

        if (uncastable != null)
        {
            OpenOrWorsen("runes", "combat.runes_low", 2, "error", snapshot.Character, at,
                $"Not enough {uncastable.Id} to cast",
                RuneFields(snapshot.Character, spell.Id, uncastable.Id, uncastable.Quantity, uncastable.RunsOutAt),
                events, uncastable.Id, uncastable.Quantity);
            return;
        }

        RuneSupply? soonest = spell.Runes
            .Where(r => r.RunsOutAt != null)
            .OrderBy(r => r.RunsOutAt!.Value)
            .FirstOrDefault();
        if (soonest?.RunsOutAt is { } runsOut && runsOut - at <= _settings.SupplyOpenTime)
        {
            OpenOrWorsen("runes", "combat.runes_low", 1, "warn", snapshot.Character, at,
                $"Low runes: {soonest.Id} ({soonest.Quantity} left)",
                RuneFields(snapshot.Character, spell.Id, soonest.Id, soonest.Quantity, soonest.RunsOutAt),
                events, soonest.Id, soonest.Quantity);
        }
    }

    bool AreRunesResolved(SpellInfo spell, OpenAlert open, DateTimeOffset at)
    {
        bool allKnown = spell.Runes.All(r => r.RunsOutAt != null);
        if (allKnown) return spell.Runes.All(r => r.RunsOutAt!.Value - at > _settings.SupplyResolveTime);

        bool noKnownSoon = spell.Runes.All(r => r.RunsOutAt == null || r.RunsOutAt.Value - at > _settings.SupplyResolveTime);
        if (!noKnownSoon) return false;

        int minCasts = spell.Runes
            .Where(r => r.PerCast > 0)
            .Select(r => r.Quantity / r.PerCast)
            .DefaultIfEmpty(int.MaxValue)
            .Min();
        if (minCasts <= _settings.RuneResolveCasts) return false;

        RuneSupply? last = spell.Runes.FirstOrDefault(r => r.Id == open.ItemId);
        return last == null || last.Quantity > (open.Quantity ?? int.MaxValue);
    }

    void EvaluateActivitySupply(Snapshot snapshot, List<AlertEvent> events)
    {
        DateTimeOffset at = snapshot.TakenAt;
        (string SkillId, string Target)? currentAction = snapshot.Action is { } action
            ? (action.SkillId, action.Target)
            : null;

        if (currentAction != _lastAction)
        {
            _supplyWaitSince.Clear();
            _armedSupplies.Clear();
            if (_open.Remove("supply", out OpenAlert? prev))
            {
                events.Add(NewEvent("supply", prev.Kind, prev.Severity, "resolved",
                    DedupeKey(snapshot.Character, "supply"), "The activity ended",
                    ActivitySupplyFields(snapshot.Character, prev.ItemId, prev.ItemName, null, null), at));
            }
            _lastAction = currentAction;
        }

        if (snapshot.Action is not { } active) return;

        IReadOnlyList<UsedSupply> supplies = active.Supplies ?? [];
        var stillWaiting = new HashSet<string>(StringComparer.Ordinal);
        foreach (UsedSupply s in supplies)
        {
            if (s.RunsOutAt is { } runsOut && runsOut - at > _settings.SupplyResolveTime)
            {
                stillWaiting.Add(s.Id);
                if (!_supplyWaitSince.TryGetValue(s.Id, out DateTimeOffset since))
                {
                    since = at;
                    _supplyWaitSince[s.Id] = since;
                }
                if (at - since >= _settings.SupplyArmTime)
                    _armedSupplies.Add(s.Id);
            }
        }
        foreach (string id in _supplyWaitSince.Keys.Where(id => !stillWaiting.Contains(id)).ToList())
            _supplyWaitSince.Remove(id);

        if (_open.TryGetValue("supply", out OpenAlert? open))
        {
            UsedSupply? current = supplies.FirstOrDefault(s => s.Id == open.ItemId);
            if (current == null)
            {
                _open.Remove("supply");
                events.Add(ResolveEvent("supply", open, snapshot.Character, at,
                    ActivitySupplyFields(snapshot.Character, open.ItemId, open.ItemName, null, null),
                    $"{open.ItemName} is no longer used"));
            }
            else if (current.RunsOutAt is { } runsOut && runsOut - at > _settings.SupplyResolveTime)
            {
                _open.Remove("supply");
                events.Add(ResolveEvent("supply", open, snapshot.Character, at,
                    ActivitySupplyFields(snapshot.Character, open.ItemId, open.ItemName, current.Quantity, current.RunsOutAt),
                    $"{open.ItemName} is no longer low"));
            }
            return;
        }

        UsedSupply? soonest = supplies
            .Where(s => _armedSupplies.Contains(s.Id)
                && s.RunsOutAt is { } runsOut
                && runsOut - at <= _settings.SupplyOpenTime)
            .OrderBy(s => s.RunsOutAt!.Value)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .FirstOrDefault();

        if (soonest != null)
        {
            _armedSupplies.Remove(soonest.Id);
            OpenOrWorsen("supply", "activity.supply_low", 1, "warn", snapshot.Character, at,
                $"Low {soonest.Name}: {soonest.Quantity} left",
                ActivitySupplyFields(snapshot.Character, soonest.Id, soonest.Name, soonest.Quantity, soonest.RunsOutAt),
                events, soonest.Id, itemName: soonest.Name);
        }
    }

    void EvaluateIdle(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Action != null)
        {
            _actionSeen = true;
            _idleSince = null;
            ResolveIfOpen("idle", snapshot.Character, snapshot.TakenAt, "Action started",
                new Dictionary<string, object?> { ["character"] = snapshot.Character }, events);
            return;
        }

        if (!_actionSeen) return;

        UpdateTimedAlert(
            ref _idleSince, _settings.Idle, active: true,
            "idle", "activity.idle", "warn", snapshot.Character, snapshot.TakenAt,
            "No active action", "Action started",
            new Dictionary<string, object?> { ["character"] = snapshot.Character }, events);
    }

    void EvaluateFarming(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Farming is not { } farming) return;
        string openTitle = farming.Ready == 1 ? "1 farming plot ready" : $"{farming.Ready} farming plots ready";
        UpdateTimedAlert(
            ref _farmingReadySince, _settings.Farming, farming.Ready > 0,
            "farming", "farming.ready", "info", snapshot.Character, snapshot.TakenAt,
            openTitle, "No farming plots ready",
            new Dictionary<string, object?> { ["character"] = snapshot.Character, ["ready"] = farming.Ready }, events);
    }

    void EvaluateWine(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Farming is not { } farming) return;
        IReadOnlyList<Supply> items = farming.AutomationItems ?? [];
        DateTimeOffset at = snapshot.TakenAt;

        if (_open.TryGetValue("wine", out OpenAlert? open) && IsWineResolved(items, at))
        {
            _open.Remove("wine");
            Supply? shown = items.FirstOrDefault(i => i.Id == open.ItemId);
            string? title = shown == null ? "No automation uses it now" : null;
            events.Add(ResolveEvent("wine", open, snapshot.Character, at,
                SupplyFields(snapshot.Character, shown?.Id ?? open.ItemId, shown?.Quantity, shown?.RunsOutAt), title));
            return;
        }

        Supply? worse = items
            .Where(i => i.Quantity <= 0 || i.RunsOutAt == null || i.RunsOutAt.Value <= at)
            .OrderBy(i => i.RunsOutAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
        if (worse != null)
        {
            OpenOrWorsen("wine", "farming.wine_low", 2, "warn", snapshot.Character, at,
                $"Out of automation item: {worse.Id}",
                SupplyFields(snapshot.Character, worse.Id, worse.Quantity, worse.RunsOutAt),
                events, worse.Id, worse.Quantity);
            return;
        }

        Supply? soonest = items
            .Where(i => i.RunsOutAt != null)
            .OrderBy(i => i.RunsOutAt!.Value)
            .FirstOrDefault();
        if (soonest?.RunsOutAt is { } runsOut && runsOut - at <= _settings.WineOpenTime)
        {
            OpenOrWorsen("wine", "farming.wine_low", 1, "info", snapshot.Character, at,
                $"Low automation item: {soonest.Id}",
                SupplyFields(snapshot.Character, soonest.Id, soonest.Quantity, soonest.RunsOutAt),
                events, soonest.Id, soonest.Quantity);
        }
    }

    bool IsWineResolved(IReadOnlyList<Supply> items, DateTimeOffset at) =>
        items.Count == 0
        || items.All(i => i.Quantity > 0 && i.RunsOutAt is { } t && t - at > _settings.WineResolveTime);

    void EvaluateRanching(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Ranching is not { } ranching) return;
        UpdateTimedAlert(
            ref _ranchingSince, _settings.Ranching, ranching.NeedsAttention,
            "ranching", "ranching.attention", "info", snapshot.Character, snapshot.TakenAt,
            "Ranching needs attention", "Ranching no longer needs attention",
            new Dictionary<string, object?> { ["character"] = snapshot.Character, ["animals"] = ranching.Animals }, events);
    }

    void EvaluateBank(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Bank is not { } bank) return;
        int free = bank.Max - bank.Used;
        var fields = new Dictionary<string, object?>
        {
            ["character"] = snapshot.Character,
            ["used"] = bank.Used,
            ["max"] = bank.Max,
            ["free"] = free,
        };

        if (_open.TryGetValue("bank", out OpenAlert? open) && free > _settings.BankResolveFree)
        {
            _open.Remove("bank");
            events.Add(ResolveEvent("bank", open, snapshot.Character, snapshot.TakenAt, fields));
            return;
        }

        if (free <= 0)
        {
            OpenOrWorsen("bank", "bank.full", 2, "warn", snapshot.Character, snapshot.TakenAt,
                "Bank is full", fields, events);
        }
        else if (free <= _settings.BankOpenFree)
        {
            OpenOrWorsen("bank", "bank.full", 1, "info", snapshot.Character, snapshot.TakenAt,
                $"Bank nearly full: {free} free", fields, events);
        }
    }

    void UpdateTimedAlert(
        ref DateTimeOffset? since, TimeSpan after, bool active,
        string name, string kind, string severity, string character, DateTimeOffset at,
        string openTitle, string resolvedTitle, Dictionary<string, object?> fields, List<AlertEvent> events)
    {
        if (!active)
        {
            since = null;
            ResolveIfOpen(name, character, at, resolvedTitle, fields, events);
            return;
        }

        since ??= at;
        if (at - since.Value >= after) OpenOrWorsen(name, kind, 1, severity, character, at, openTitle, fields, events);
    }

    void OpenOrWorsen(
        string name, string kind, int level, string severity, string character, DateTimeOffset at,
        string title, Dictionary<string, object?> fields, List<AlertEvent> events,
        string? itemId = null, int? quantity = null, string? itemName = null)
    {
        if (_open.TryGetValue(name, out OpenAlert? existing) && level <= existing.Level) return;

        _open[name] = new OpenAlert(level, severity, kind, itemId, quantity, itemName);
        events.Add(NewEvent(name, kind, severity, "open", DedupeKey(character, name), title, fields, at));
    }

    void ResolveIfOpen(
        string name, string character, DateTimeOffset at, string title,
        Dictionary<string, object?> fields, List<AlertEvent> events)
    {
        if (!_open.Remove(name, out OpenAlert? open)) return;
        events.Add(NewEvent(name, open.Kind, open.Severity, "resolved", DedupeKey(character, name), title, fields, at));
    }

    AlertEvent ResolveEvent(
        string name, OpenAlert open, string character, DateTimeOffset at, Dictionary<string, object?> fields, string? title = null) =>
        NewEvent(name, open.Kind, open.Severity, "resolved", DedupeKey(character, name), title ?? ResolvedTitle(name), fields, at);

    AlertEvent NewEvent(
        string name, string kind, string severity, string? state, string? dedupeKey,
        string title, Dictionary<string, object?> fields, DateTimeOffset occurredAt) =>
        new(1, $"{session}:{name}:{++_nextId}", Service, kind, severity, state, dedupeKey, title, fields, occurredAt);

    static string DedupeKey(string character, string name) => $"{Service}:{character}:{name}";

    static string ResolvedTitle(string name) => name switch
    {
        "food" => "Food is no longer low",
        "ammo" => "Ammo is no longer low",
        "runes" => "Runes are no longer low",
        "idle" => "Action started",
        "farming" => "No farming plots ready",
        "wine" => "Farming automation items are no longer low",
        "ranching" => "Ranching no longer needs attention",
        "bank" => "Bank has free space",
        _ => "Resolved",
    };

    static Dictionary<string, object?> SupplyFields(string character, string? itemId, int? quantity, DateTimeOffset? runsOutAt) =>
        new()
        {
            ["character"] = character,
            ["item_id"] = itemId,
            ["quantity"] = quantity,
            ["runs_out_at"] = runsOutAt,
        };

    static Dictionary<string, object?> RuneFields(
        string character, string? spellId, string? itemId, int? quantity, DateTimeOffset? runsOutAt) =>
        new()
        {
            ["character"] = character,
            ["spell_id"] = spellId,
            ["item_id"] = itemId,
            ["quantity"] = quantity,
            ["runs_out_at"] = runsOutAt,
        };

    static Dictionary<string, object?> ActivitySupplyFields(
        string character, string? itemId, string? itemName, long? quantity, DateTimeOffset? runsOutAt) =>
        new()
        {
            ["character"] = character,
            ["item_id"] = itemId,
            ["item"] = itemName,
            ["quantity"] = quantity,
            ["runs_out_at"] = runsOutAt,
        };

    static Dictionary<string, object?> EmptyFields(string name, string character) => name switch
    {
        "food" or "ammo" or "wine" => SupplyFields(character, null, null, null),
        "runes" => RuneFields(character, null, null, null, null),
        "supply" => ActivitySupplyFields(character, null, null, null, null),
        "farming" => new() { ["character"] = character, ["ready"] = null },
        "ranching" => new() { ["character"] = character, ["animals"] = null },
        "bank" => new() { ["character"] = character, ["used"] = null, ["max"] = null, ["free"] = null },
        _ => new() { ["character"] = character },
    };
}
