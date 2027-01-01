namespace MelvorLink.Core;

/// <summary>
/// Evaluates snapshots and deaths against thresholds to produce open and resolved alert events.
/// </summary>
public sealed class Alerts(string session, AlertSettings? settings = null)
{
    const string Service = "melvor-idle-2";

    // Every periodic alert, in the order they resolve together.
    static readonly string[] AlertOrder =
    [
        AlertName.Food, AlertName.FoodOut, AlertName.Ammo, AlertName.AmmoOut, AlertName.Runes, AlertName.RunesOut,
        AlertName.Supply, AlertName.BaitOut, AlertName.Idle, AlertName.Farming, AlertName.Wine, AlertName.WineOut,
        AlertName.FarmFailing, AlertName.Mill, AlertName.Bonfire, AlertName.Ranching, AlertName.Feed, AlertName.FeedOut,
        AlertName.Bank, AlertName.BankFull, AlertName.BankLost,
    ];

    /// <summary>The name of every alert: the periodic ones, and those that happen once.</summary>
    public static IReadOnlyList<string> Names { get; } = [.. AlertOrder, AlertName.Death, AlertName.Slayer];

    AlertSettings _settings = settings ?? new AlertSettings();
    readonly Dictionary<string, OpenAlert> _open = new(StringComparer.Ordinal);
    readonly Dictionary<string, DateTimeOffset> _supplyWaitSince = new(StringComparer.Ordinal);
    readonly HashSet<string> _armedSupplies = new(StringComparer.Ordinal);
    readonly HashSet<string> _toldLostItems = new(StringComparer.Ordinal);
    readonly HeldSupplyTracker _foodTracker = new();
    readonly HeldSupplyTracker _baitTracker = new();

    readonly Dictionary<string, long> _nextId = new(StringComparer.Ordinal);
    string? _character;
    DateTimeOffset? _first;
    DateTimeOffset? _last;
    bool _settled;
    bool _actionSeen;
    (string SkillId, string Target)? _lastAction;
    ActionInfo? _currentAction;
    bool _hasPrevSnapshot;
    (string SkillId, string Target)? _prevSnapshotAction;
    ActionInfo? _lastSeenAction;
    DateTimeOffset? _lastSeenActionAt;
    DateTimeOffset? _lastSeenActionStart;
    string? _lastEnemy;
    DateTimeOffset? _idleSince;
    StopReason? _stopReason;
    DateTimeOffset? _farmingReadySince;
    DateTimeOffset? _farmFailingSince;
    DateTimeOffset? _ranchingSince;
    string? _millRecipeId;
    // Apart from _open, so that farm_failing does not depend on whether the wine group is on.
    bool _wineRanOut;

    sealed record OpenAlert(
        string Severity, string Kind, string? ItemId = null, int? Quantity = null, string? ItemName = null,
        (string SkillId, string Target)? Action = null);

    sealed class HeldSupplyTracker
    {
        (string SkillId, string Target)? _action;
        readonly HashSet<string> _armed = new(StringComparer.Ordinal);
        readonly HashSet<string> _blocked = new(StringComparer.Ordinal);

        public void Feed(ActionInfo? action, bool inFight, HeldItem? item, int resolveQuantity)
        {
            (string, string)? key = action != null && !inFight ? (action.SkillId, action.Target) : null;
            if (key != _action)
            {
                _action = key;
                _armed.Clear();
                _blocked.Clear();
            }

            if (key == null || item is not { Quantity: > 0 }) return;

            if (_blocked.Contains(item.Id))
            {
                if (item.Quantity <= resolveQuantity) return;
                _blocked.Remove(item.Id);
            }

            _armed.Add(item.Id);
        }

        public bool IsArmed(string id) => _armed.Contains(id);

        public void MarkOpened(string id)
        {
            _armed.Remove(id);
            _blocked.Add(id);
        }

        /// <summary>Gives back what <see cref="MarkOpened"/> used, while the skill and target are the same.</summary>
        public void Rearm(string id, (string SkillId, string Target)? action)
        {
            if (action != _action) return;
            _blocked.Remove(id);
            _armed.Add(id);
        }

        public void Clear()
        {
            _action = null;
            _armed.Clear();
            _blocked.Clear();
        }
    }

    /// <summary>
    /// Takes new settings between two snapshots. An open alert of a group that is now off resolves. Nothing
    /// else is reset; new limits count from the next snapshot.
    /// </summary>
    public IReadOnlyList<AlertEvent> Use(AlertSettings settings, DateTimeOffset at)
    {
        AlertGroup wentOff = settings.Off & ~_settings.Off;
        AlertGroup cameOn = _settings.Off & ~settings.Off;
        _settings = settings;

        var events = new List<AlertEvent>();
        if (_character is not { } character) return events;

        (string title, string? body) = AlertText.SwitchedOff(character, _currentAction);
        foreach (string name in AlertOrder)
        {
            if (!_open.TryGetValue(name, out OpenAlert? open)) continue;
            AlertGroup group = AlertGroups.Of(name);
            if ((wentOff & group) != 0)
            {
                // It stays in _open, so that tracking goes on. Not through Emit, which would hold it back.
                events.Add(NewEvent(
                    name, open.Kind, open.Severity, "resolved", DedupeKey(character, name),
                    title, body, EmptyFields(name, character), at));
            }
            else if ((cameOn & group) != 0)
            {
                // Nobody has this one: the next snapshot opens it again if its condition holds.
                _open.Remove(name);
                Rearm(name, open);
            }
        }
        return events;
    }

    // Gives back what opening this alert used up.
    void Rearm(string name, OpenAlert open)
    {
        switch (name)
        {
            case AlertName.Supply:
                _armedSupplies.Add(open.ItemId!);
                break;
            case AlertName.FoodOut when open.Kind == "activity.food_out":
                _foodTracker.Rearm(open.ItemId!, open.Action);
                break;
            case AlertName.BaitOut:
                _baitTracker.Rearm(open.ItemId!, open.Action);
                break;
            case AlertName.Mill:
                _millRecipeId = open.ItemId;
                break;
            case AlertName.BankFull:
                _toldLostItems.Clear();
                break;
        }
    }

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
            _hasPrevSnapshot = false;
            _prevSnapshotAction = null;
            _lastSeenActionStart = null;
            ClearWaits();
        }

        _character = snapshot.Character;
        _last = at;
        _currentAction = snapshot.Action;
        _lastEnemy = snapshot.Combat != null && snapshot.Action is { SkillId: "MelvorBase:Combat" } act
            ? act.Target
            : null;
        TrackSeenAction(snapshot.Action, at);
        _foodTracker.Feed(snapshot.Action, snapshot.Combat != null, snapshot.Action?.Food, _settings.SupplyResolveQuantity);
        _baitTracker.Feed(snapshot.Action, snapshot.Combat != null, snapshot.Action?.Bait, _settings.SupplyResolveQuantity);
        TrackMill(snapshot.Farming);

        if (!_settled)
        {
            _first ??= at;
            if (at - _first.Value < _settings.Settle) return events;
            _settled = true;
        }

        if (snapshot.Action != null)
            _stopReason = null;
        else if (_actionSeen && _idleSince == null)
            _stopReason = StopReasons.Why(_lastSeenAction, _lastSeenActionAt, snapshot);

        EvaluateFood(snapshot, events);
        EvaluateAmmo(snapshot, events);
        EvaluateRunes(snapshot, events);
        EvaluateActivitySupply(snapshot, events);
        EvaluateBait(snapshot, events);
        EvaluateIdle(snapshot, events);
        EvaluateFarming(snapshot, events);
        EvaluateWine(snapshot, events);
        EvaluateFarmFailing(snapshot, events);
        EvaluateMill(snapshot, events);
        EvaluateBonfire(snapshot, events);
        EvaluateRanching(snapshot, events);
        EvaluateFeed(snapshot, events);
        EvaluateBank(snapshot, events);

        return events;
    }

    public IReadOnlyList<AlertEvent> Died(Death death)
    {
        _actionSeen = false;
        _idleSince = null;
        _stopReason = null;
        _currentAction = null;
        _prevSnapshotAction = null;
        _lastSeenAction = null;
        _lastSeenActionAt = null;
        _lastSeenActionStart = null;

        string kind = death.Place == DeathPlace.Fight ? "combat.death" : "activity.death";
        string? enemy = death.Place == DeathPlace.Fight && death.Character == _character ? _lastEnemy : null;
        (string title, string? body) = AlertText.Death(enemy, death);

        var fields = new Dictionary<string, object?>
        {
            ["character"] = death.Character,
            ["item_id"] = death.ItemId,
            ["quantity"] = death.Quantity,
        };

        var events = new List<AlertEvent>();
        Emit(events, AlertName.Death, kind, "error", state: null, dedupeKey: null, title, body, fields, death.At);
        return events;
    }

    public IReadOnlyList<AlertEvent> SlayerDone(IReadOnlyList<SlayerTask> tasks)
    {
        SlayerTask? newest = null;
        foreach (SlayerTask task in tasks)
        {
            if (task.AutoSlayer != false) continue;
            if (newest == null || task.At >= newest.At) newest = task;
        }
        if (newest == null) return [];

        ActionInfo? action = newest.Character == _character ? _currentAction : null;
        (string title, string? body) = AlertText.SlayerDone(newest, action);
        var fields = new Dictionary<string, object?>
        {
            ["character"] = newest.Character,
            ["enemy_id"] = newest.EnemyId,
            ["length"] = newest.Length,
            ["next_enemy_id"] = newest.NextId,
            ["next_length"] = newest.NextLength,
        };
        var events = new List<AlertEvent>();
        Emit(events, AlertName.Slayer, "combat.slayer_done", "info", state: null, dedupeKey: null, title, body, fields, newest.At);
        return events;
    }

    public IReadOnlyList<AlertEvent> Closed(DateTimeOffset at)
    {
        var events = new List<AlertEvent>();
        if (_character != null) ResolveAll(_character, at, events);
        Reset();
        return events;
    }

    void TrackSeenAction(ActionInfo? action, DateTimeOffset at)
    {
        if (action is { } current)
        {
            var key = (current.SkillId, current.Target);
            if (!_hasPrevSnapshot)
                _lastSeenActionStart = null;
            else if (_prevSnapshotAction != key)
                _lastSeenActionStart = at;

            _lastSeenAction = current;
            _lastSeenActionAt = at;
            _prevSnapshotAction = key;
        }
        else
        {
            _prevSnapshotAction = null;
        }
        _hasPrevSnapshot = true;
    }

    void Reset()
    {
        _character = null;
        _first = null;
        _last = null;
        _settled = false;
        _actionSeen = false;
        _lastAction = null;
        _currentAction = null;
        _hasPrevSnapshot = false;
        _prevSnapshotAction = null;
        _lastSeenAction = null;
        _lastSeenActionAt = null;
        _lastSeenActionStart = null;
        _lastEnemy = null;
        _millRecipeId = null;
        _wineRanOut = false;
        _foodTracker.Clear();
        _baitTracker.Clear();
        ClearWaits();
        _open.Clear();
        _toldLostItems.Clear();
    }

    void ClearWaits()
    {
        _idleSince = null;
        _stopReason = null;
        _farmingReadySince = null;
        _farmFailingSince = null;
        _ranchingSince = null;
        _supplyWaitSince.Clear();
        _armedSupplies.Clear();
    }

    void ResolveAll(string character, DateTimeOffset at, List<AlertEvent> events)
    {
        (string title, string? body) = AlertText.CharacterClosed(character);
        foreach (string name in AlertOrder)
        {
            if (!_open.Remove(name, out OpenAlert? open)) continue;
            Emit(events,
                name, open.Kind, open.Severity, "resolved", DedupeKey(character, name),
                title, body, EmptyFields(name, character), at);
        }
    }

    void EvaluateFood(Snapshot snapshot, List<AlertEvent> events)
    {
        (string SkillId, string Target)? currentAction = snapshot.Action is { } act
            ? (act.SkillId, act.Target)
            : null;

        if (_open.TryGetValue(AlertName.FoodOut, out OpenAlert? openOut) && openOut.Kind == "activity.food_out")
        {
            if (snapshot.Combat != null || currentAction != openOut.Action)
            {
                (string title, string? body) = AlertText.ActivityEnded(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.FoodOut, snapshot.Character, snapshot.TakenAt, title, body,
                    SupplyFields(snapshot.Character, null, null, null), events);
                return;
            }

            if (snapshot.Action?.Food is { Quantity: > 0 } restocked)
            {
                (string title, string? body) = AlertText.Restocked(
                    restocked.Name, restocked.Id, restocked.Quantity, null, snapshot.TakenAt,
                    snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.FoodOut, snapshot.Character, snapshot.TakenAt, title, body,
                    SupplyFields(snapshot.Character, restocked.Id, restocked.Quantity, null), events);
            }
            return;
        }

        if (snapshot.Combat is not { } combat)
        {
            (string title, string? body) = AlertText.FightEnded(snapshot.Character, snapshot.Action);
            var fields = SupplyFields(snapshot.Character, null, null, null);
            ResolveIfOpen(AlertName.Food, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
            if (ResolveIfOpen(AlertName.FoodOut, snapshot.Character, snapshot.TakenAt, title, body, fields, events))
                return;

            if (snapshot.Action is { Food: { Quantity: <= 0 } held } active && _foodTracker.IsArmed(held.Id))
            {
                _foodTracker.MarkOpened(held.Id);
                (string openTitle, string? openBody) = AlertText.ActivityFoodOut(snapshot.Character, active);
                _open[AlertName.FoodOut] = new OpenAlert(
                    "error", "activity.food_out", held.Id, held.Quantity, held.Name,
                    (active.SkillId, active.Target));
                Emit(events,
                    AlertName.FoodOut, "activity.food_out", "error", "open",
                    DedupeKey(snapshot.Character, AlertName.FoodOut),
                    openTitle, openBody, SupplyFields(snapshot.Character, held.Id, held.Quantity, null),
                    snapshot.TakenAt);
            }
            return;
        }

        if (combat.Food is not { } food)
        {
            OpenWorse(
                AlertName.Food, AlertName.FoodOut, "combat.food_out", "error", snapshot.Character, snapshot.TakenAt,
                AlertText.FoodOut(combat.Hp, combat.MaxHp, snapshot.Character, snapshot.Action),
                SupplyFields(snapshot.Character, null, 0, null),
                low => (
                    AlertText.HasRunOut(low.ItemName, low.ItemId, snapshot.Character, snapshot.Action),
                    SupplyFields(snapshot.Character, low.ItemId, 0, null)),
                events, itemId: null, quantity: 0, itemName: null);
            return;
        }

        EvaluateSupply(
            AlertName.Food, AlertName.FoodOut, "combat.food_low", "combat.food_out", "🍖", food, snapshot, events);
    }

    void EvaluateAmmo(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Combat is not { } combat)
        {
            (string title, string? body) = AlertText.FightEnded(snapshot.Character, snapshot.Action);
            var fields = SupplyFields(snapshot.Character, null, null, null);
            ResolveIfOpen(AlertName.Ammo, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
            ResolveIfOpen(AlertName.AmmoOut, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
            return;
        }

        if (combat.Ammo is not { } ammo)
        {
            var fields = SupplyFields(snapshot.Character, null, null, null);
            foreach (string key in (ReadOnlySpan<string>)[AlertName.Ammo, AlertName.AmmoOut])
            {
                if (_open.Remove(key, out OpenAlert? open))
                {
                    (string title, string? body) = AlertText.NoLongerUsed(
                        open.ItemName, open.ItemId, snapshot.Character, snapshot.Action);
                    Emit(events,
                        key, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, key),
                        title, body, fields, snapshot.TakenAt);
                }
            }
            return;
        }

        EvaluateSupply(
            AlertName.Ammo, AlertName.AmmoOut, "combat.ammo_low", "combat.ammo_out", "🏹", ammo, snapshot, events);
    }

    void EvaluateSupply(
        string lowName, string outName, string lowKind, string outKind, string emoji,
        Supply supply, Snapshot snapshot, List<AlertEvent> events)
    {
        string character = snapshot.Character;
        DateTimeOffset at = snapshot.TakenAt;
        var fields = SupplyFields(character, supply.Id, supply.Quantity, supply.RunsOutAt);

        if (TryResolveSupply(outName, isLow: false, supply, snapshot, fields, events)) return;
        if (TryResolveSupply(lowName, isLow: true, supply, snapshot, fields, events)) return;

        if (supply.Quantity <= 0)
        {
            (string Title, string? Body) outText = outName == AlertName.FoodOut
                ? AlertText.FoodOut(snapshot.Combat!.Hp, snapshot.Combat.MaxHp, character, snapshot.Action)
                : AlertText.AmmoOut(character, snapshot.Action);

            OpenWorse(
                lowName, outName, outKind, "error", character, at, outText, fields,
                low => outName == AlertName.FoodOut
                    ? (AlertText.HasRunOut(supply.Name, supply.Id, character, snapshot.Action), fields)
                    : (AlertText.HasRunOut(low.ItemName, low.ItemId, character, snapshot.Action),
                        SupplyFields(character, low.ItemId, supply.Quantity, supply.RunsOutAt)),
                events, supply.Id, supply.Quantity, supply.Name);
            return;
        }

        bool low = supply.Quantity <= _settings.SupplyOpenQuantity
            || (supply.RunsOutAt is { } runsOut && runsOut - at <= _settings.SupplyOpenTime);
        if (low)
        {
            (string Title, string? Body) lowText = AlertText.SupplyOpen(
                emoji, supply.Name, supply.Id, supply.Quantity, supply.RunsOutAt, at, nextLine: null,
                character, snapshot.Action);
            OpenLow(lowName, outName, lowKind, "warn", character, at, lowText, fields, events,
                supply.Id, supply.Quantity, supply.Name);
        }
    }

    bool TryResolveSupply(
        string name, bool isLow, Supply supply, Snapshot snapshot,
        Dictionary<string, object?> fields, List<AlertEvent> events)
    {
        if (!_open.TryGetValue(name, out OpenAlert? open) || !IsSupplyResolved(supply, open, snapshot.TakenAt))
            return false;

        _open.Remove(name);
        (string title, string? body) = isLow && supply.Id != open.ItemId
            ? AlertText.NoLongerUsed(open.ItemName, open.ItemId, snapshot.Character, snapshot.Action)
            : AlertText.Restocked(
                supply.Name, supply.Id, supply.Quantity, supply.RunsOutAt, snapshot.TakenAt,
                snapshot.Character, snapshot.Action);

        Emit(events,
            name, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, name),
            title, body, fields, snapshot.TakenAt);
        return true;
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
            (string title, string? body) = AlertText.FightEnded(snapshot.Character, snapshot.Action);
            var fields = RuneFields(snapshot.Character, null, null, null, null);
            ResolveIfOpen(AlertName.Runes, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
            ResolveIfOpen(AlertName.RunesOut, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
            return;
        }

        if (combat.Spell is not { } spell || spell.Runes.Count == 0)
        {
            var fields = RuneFields(snapshot.Character, combat.Spell?.Id, null, null, null);
            foreach (string key in (ReadOnlySpan<string>)[AlertName.Runes, AlertName.RunesOut])
            {
                if (_open.Remove(key, out OpenAlert? open))
                {
                    (string title, string? body) = AlertText.NoLongerUsed(
                        open.ItemName, open.ItemId, snapshot.Character, snapshot.Action);
                    Emit(events,
                        key, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, key),
                        title, body, fields, snapshot.TakenAt);
                }
            }
            return;
        }

        DateTimeOffset at = snapshot.TakenAt;
        RuneSupply? uncastable = spell.Runes
            .Where(r => r.PerCast > 0 && r.Quantity < r.PerCast)
            .OrderBy(r => r.Quantity / r.PerCast)
            .ThenBy(r => r.RunsOutAt ?? DateTimeOffset.MaxValue)
            .FirstOrDefault();

        if (uncastable == null)
        {
            foreach (string key in (ReadOnlySpan<string>)[AlertName.RunesOut, AlertName.Runes])
            {
                if (_open.TryGetValue(key, out OpenAlert? open) && AreRunesResolved(spell, open, at))
                {
                    _open.Remove(key);
                    RuneSupply? shown = spell.Runes.FirstOrDefault(r => r.Id == open.ItemId);
                    (string title, string? body) = shown != null
                        ? AlertText.Restocked(
                            shown.Name, shown.Id, shown.Quantity, shown.RunsOutAt, at,
                            snapshot.Character, snapshot.Action)
                        : AlertText.NoLongerUsed(open.ItemName, open.ItemId, snapshot.Character, snapshot.Action);
                    Emit(events,
                        key, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, key),
                        title, body,
                        RuneFields(snapshot.Character, spell.Id, shown?.Id ?? open.ItemId, shown?.Quantity, shown?.RunsOutAt),
                        at);
                    return;
                }
            }
        }

        if (uncastable != null)
        {
            var fields = RuneFields(snapshot.Character, spell.Id, uncastable.Id, uncastable.Quantity, uncastable.RunsOutAt);
            (string Title, string? Body) outText = AlertText.RunesOut(
                spell.Name, spell.Id, uncastable.Name, uncastable.Id, uncastable.Quantity, uncastable.PerCast,
                snapshot.Character, snapshot.Action);
            OpenWorse(
                AlertName.Runes, AlertName.RunesOut, "combat.runes_out", "error", snapshot.Character, at, outText, fields,
                _ => (AlertText.HasRunOut(uncastable.Name, uncastable.Id, snapshot.Character, snapshot.Action), fields),
                events, uncastable.Id, uncastable.Quantity, uncastable.Name);
            return;
        }

        RuneSupply? soonest = spell.Runes
            .Where(r => r.RunsOutAt != null)
            .OrderBy(r => r.RunsOutAt!.Value)
            .FirstOrDefault();
        if (soonest?.RunsOutAt is { } runsOut && runsOut - at <= _settings.SupplyOpenTime)
        {
            RuneSupply? next = spell.Runes
                .Where(r => !string.Equals(r.Id, soonest.Id, StringComparison.Ordinal)
                    && r.RunsOutAt is { } t && t >= at && t - at <= TimeSpan.FromHours(24))
                .OrderBy(r => r.RunsOutAt!.Value)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .FirstOrDefault();
            string? nextLine = next != null ? AlertText.NextSupplyLine(next.Name, next.Id, next.RunsOutAt, at) : null;
            (string Title, string? Body) lowText = AlertText.SupplyOpen(
                "🔮", soonest.Name, soonest.Id, soonest.Quantity, soonest.RunsOutAt, at, nextLine,
                snapshot.Character, snapshot.Action);
            OpenLow(
                AlertName.Runes, AlertName.RunesOut, "combat.runes_low", "warn", snapshot.Character, at, lowText,
                RuneFields(snapshot.Character, spell.Id, soonest.Id, soonest.Quantity, soonest.RunsOutAt),
                events, soonest.Id, soonest.Quantity, soonest.Name);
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
            if (_open.Remove(AlertName.Supply, out OpenAlert? prev))
            {
                (string title, string? body) = snapshot.Action == null
                    && _stopReason is { Kind: StopCauseKind.OutOfSupply, ItemId: { } stoppedId }
                    && string.Equals(stoppedId, prev.ItemId, StringComparison.Ordinal)
                    ? AlertText.HasRunOut(prev.ItemName, prev.ItemId, snapshot.Character, snapshot.Action)
                    : AlertText.ActivityEnded(snapshot.Character, snapshot.Action);
                Emit(events,
                    AlertName.Supply, prev.Kind, prev.Severity, "resolved", DedupeKey(snapshot.Character, AlertName.Supply),
                    title, body, ActivitySupplyFields(snapshot.Character, prev.ItemId, prev.ItemName, null, null), at);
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

        if (_open.TryGetValue(AlertName.Supply, out OpenAlert? open))
        {
            UsedSupply? current = supplies.FirstOrDefault(s => s.Id == open.ItemId);
            if (current == null)
            {
                _open.Remove(AlertName.Supply);
                (string title, string? body) = AlertText.NoLongerUsed(
                    open.ItemName, open.ItemId, snapshot.Character, snapshot.Action);
                Emit(events,
                    AlertName.Supply, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, AlertName.Supply),
                    title, body, ActivitySupplyFields(snapshot.Character, open.ItemId, open.ItemName, null, null), at);
            }
            else if (current.RunsOutAt is { } runsOut && runsOut - at > _settings.SupplyResolveTime)
            {
                _open.Remove(AlertName.Supply);
                (string title, string? body) = AlertText.Restocked(
                    current.Name, current.Id, current.Quantity, current.RunsOutAt, at,
                    snapshot.Character, snapshot.Action);
                Emit(events,
                    AlertName.Supply, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, AlertName.Supply),
                    title, body,
                    ActivitySupplyFields(snapshot.Character, open.ItemId, open.ItemName, current.Quantity, current.RunsOutAt),
                    at);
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
            List<UsedSupply> lowSupplies = supplies
                .Where(s => s.RunsOutAt is { } runsOut && runsOut - at <= _settings.SupplyOpenTime)
                .OrderBy(s => s.RunsOutAt!.Value)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToList();

            (string Title, string? Body) text;
            if (lowSupplies.Count >= 2)
            {
                text = AlertText.MultiSupplyOpen(lowSupplies, at, snapshot.Character, snapshot.Action);
            }
            else
            {
                string emoji = active.Food is { } f && string.Equals(soonest.Id, f.Id, StringComparison.Ordinal)
                    ? "🍖"
                    : active.Bait is { } b && string.Equals(soonest.Id, b.Id, StringComparison.Ordinal)
                        ? "🪱"
                        : active.SkillId == "MelvorBase:Hunting"
                            ? "🪤"
                            : soonest.Kind == "currency" && snapshot.Combat != null
                                ? "🙏"
                                : "📦";
                UsedSupply? next = supplies
                    .Where(s => !string.Equals(s.Id, soonest.Id, StringComparison.Ordinal)
                        && s.RunsOutAt is { } t && t >= at && t - at <= TimeSpan.FromHours(24))
                    .OrderBy(s => s.RunsOutAt!.Value)
                    .ThenBy(s => s.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                string? nextLine = next != null ? AlertText.NextSupplyLine(next.Name, next.Id, next.RunsOutAt, at) : null;
                text = AlertText.SupplyOpen(
                    emoji, soonest.Name, soonest.Id, soonest.Quantity, soonest.RunsOutAt, at, nextLine,
                    snapshot.Character, snapshot.Action);
            }

            _open[AlertName.Supply] = new OpenAlert("warn", "activity.supply_low", soonest.Id, ItemName: soonest.Name);
            Emit(events,
                AlertName.Supply, "activity.supply_low", "warn", "open", DedupeKey(snapshot.Character, AlertName.Supply),
                text.Title, text.Body,
                ActivitySupplyFields(snapshot.Character, soonest.Id, soonest.Name, soonest.Quantity, soonest.RunsOutAt),
                at);
        }
    }

    void EvaluateBait(Snapshot snapshot, List<AlertEvent> events)
    {
        (string SkillId, string Target)? currentAction = snapshot.Action is { } act
            ? (act.SkillId, act.Target)
            : null;

        if (_open.TryGetValue(AlertName.BaitOut, out OpenAlert? open))
        {
            if (snapshot.Combat != null || currentAction != open.Action)
            {
                (string title, string? body) = AlertText.ActivityEnded(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.BaitOut, snapshot.Character, snapshot.TakenAt, title, body,
                    SupplyFields(snapshot.Character, null, null, null), events);
                return;
            }

            if (snapshot.Action?.Bait is { Quantity: > 0 } restocked)
            {
                (string title, string? body) = AlertText.Restocked(
                    restocked.Name, restocked.Id, restocked.Quantity, null, snapshot.TakenAt,
                    snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.BaitOut, snapshot.Character, snapshot.TakenAt, title, body,
                    SupplyFields(snapshot.Character, restocked.Id, restocked.Quantity, null), events);
            }
            return;
        }

        if (snapshot.Combat == null && snapshot.Action is { Bait: { Quantity: <= 0 } bait } active && _baitTracker.IsArmed(bait.Id))
        {
            _baitTracker.MarkOpened(bait.Id);
            (string openTitle, string? openBody) = AlertText.BaitOut(bait.Name, bait.Id, snapshot.Character, active);
            _open[AlertName.BaitOut] = new OpenAlert(
                "info", "activity.bait_out", bait.Id, bait.Quantity, bait.Name,
                (active.SkillId, active.Target));
            Emit(events,
                AlertName.BaitOut, "activity.bait_out", "info", "open",
                DedupeKey(snapshot.Character, AlertName.BaitOut),
                openTitle, openBody, SupplyFields(snapshot.Character, bait.Id, bait.Quantity, null),
                snapshot.TakenAt);
        }
    }

    void EvaluateIdle(Snapshot snapshot, List<AlertEvent> events)
    {
        var fields = new Dictionary<string, object?> { ["character"] = snapshot.Character };
        if (snapshot.Action != null)
        {
            _actionSeen = true;
            _idleSince = null;
            (string title, string? body) = AlertText.IdleResolved(snapshot.Character, snapshot.Action);
            ResolveIfOpen(AlertName.Idle, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
            return;
        }

        if (!_actionSeen) return;

        _idleSince ??= snapshot.TakenAt;
        if (snapshot.TakenAt - _idleSince.Value < _settings.Idle || _open.ContainsKey(AlertName.Idle)) return;

        TimeSpan? duration = _lastSeenActionStart is { } start && _lastSeenActionAt is { } end && end >= start
            ? end - start
            : null;
        ActionInfo last = _lastSeenAction ?? new ActionInfo("", "");
        (string openTitle, string? openBody) = AlertText.IdleOpen(
            last, duration, snapshot.Character, snapshot.Action, _stopReason);
        _open[AlertName.Idle] = new OpenAlert("warn", "activity.idle");
        Emit(events,
            AlertName.Idle, "activity.idle", "warn", "open", DedupeKey(snapshot.Character, AlertName.Idle),
            openTitle, openBody, fields, snapshot.TakenAt);
    }

    void EvaluateFarming(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Farming is not { } farming) return;
        var fields = new Dictionary<string, object?> { ["character"] = snapshot.Character, ["ready"] = farming.Ready };
        if (farming.Ready <= 0)
        {
            _farmingReadySince = null;
            (string title, string? body) = AlertText.FarmingResolved(snapshot.Character, snapshot.Action);
            ResolveIfOpen(AlertName.Farming, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
            return;
        }

        _farmingReadySince ??= snapshot.TakenAt;
        if (snapshot.TakenAt - _farmingReadySince.Value < _settings.Farming || _open.ContainsKey(AlertName.Farming)) return;

        (string openTitle, string? openBody) = AlertText.FarmingOpen(
            farming.Ready, farming.Growing, farming.NextReadyAt, snapshot.TakenAt,
            snapshot.Character, snapshot.Action);
        _open[AlertName.Farming] = new OpenAlert("info", "farming.ready");
        Emit(events,
            AlertName.Farming, "farming.ready", "info", "open", DedupeKey(snapshot.Character, AlertName.Farming),
            openTitle, openBody, fields, snapshot.TakenAt);
    }

    void EvaluateWine(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Farming is not { } farming) return;
        IReadOnlyList<Supply> items = farming.AutomationItems ?? [];
        DateTimeOffset at = snapshot.TakenAt;

        if (IsWineResolved(items, at))
        {
            _wineRanOut = false;
            foreach (string key in (ReadOnlySpan<string>)[AlertName.WineOut, AlertName.Wine])
            {
                if (_open.Remove(key, out OpenAlert? open))
                {
                    Supply? shown = items.FirstOrDefault(i => i.Id == open.ItemId);
                    (string title, string? body) = shown == null
                        ? AlertText.NoLongerUsed(open.ItemName, open.ItemId, snapshot.Character, snapshot.Action)
                        : AlertText.Restocked(
                            shown.Name, shown.Id, shown.Quantity, shown.RunsOutAt, at,
                            snapshot.Character, snapshot.Action);
                    Emit(events,
                        key, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, key),
                        title, body,
                        SupplyFields(snapshot.Character, shown?.Id ?? open.ItemId, shown?.Quantity, shown?.RunsOutAt),
                        at);
                    return;
                }
            }
        }

        Supply? worse = items
            .Where(i => i.Quantity <= 0 || i.RunsOutAt == null || i.RunsOutAt.Value <= at)
            .OrderBy(i => i.RunsOutAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();
        if (worse != null)
        {
            var fields = SupplyFields(snapshot.Character, worse.Id, worse.Quantity, worse.RunsOutAt);
            (string Title, string? Body) outText = AlertText.WineOut(
                worse.Name, worse.Id, farming.Empty, snapshot.Character, snapshot.Action);
            OpenWorse(
                AlertName.Wine, AlertName.WineOut, "farming.wine_out", "warn", snapshot.Character, at, outText, fields,
                _ => (AlertText.HasRunOut(worse.Name, worse.Id, snapshot.Character, snapshot.Action), fields),
                events, worse.Id, worse.Quantity, worse.Name);
            _wineRanOut = true;
            return;
        }

        Supply? soonest = items
            .Where(i => i.RunsOutAt != null)
            .OrderBy(i => i.RunsOutAt!.Value)
            .FirstOrDefault();
        if (soonest?.RunsOutAt is { } runsOut && runsOut - at <= _settings.WineOpenTime)
        {
            (string Title, string? Body) lowText = AlertText.SupplyOpen(
                "🍷", soonest.Name, soonest.Id, soonest.Quantity, soonest.RunsOutAt, at, nextLine: null,
                snapshot.Character, snapshot.Action);
            OpenLow(
                AlertName.Wine, AlertName.WineOut, "farming.wine_low", "info", snapshot.Character, at, lowText,
                SupplyFields(snapshot.Character, soonest.Id, soonest.Quantity, soonest.RunsOutAt),
                events, soonest.Id, soonest.Quantity, soonest.Name);
        }
    }

    bool IsWineResolved(IReadOnlyList<Supply> items, DateTimeOffset at) =>
        items.Count == 0
        || items.All(i => i.Quantity > 0 && i.RunsOutAt is { } t && t - at > _settings.WineResolveTime);

    void EvaluateFarmFailing(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Farming is not { Failing: { } failing })
        {
            _farmFailingSince = null;
            return;
        }

        if (failing.Count == 0)
        {
            _farmFailingSince = null;
            if (_open.ContainsKey(AlertName.FarmFailing))
            {
                (string title, string? body) = AlertText.FarmFailingResolved(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.FarmFailing, snapshot.Character, snapshot.TakenAt, title, body,
                    FarmFailingFields(snapshot.Character, 0), events);
            }
            return;
        }

        if (_open.ContainsKey(AlertName.FarmFailing)) return;
        if (_wineRanOut)
        {
            _farmFailingSince = null;
            return;
        }

        _farmFailingSince ??= snapshot.TakenAt;
        if (snapshot.TakenAt - _farmFailingSince.Value < _settings.Farming) return;

        (string openTitle, string? openBody) = AlertText.FarmFailingOpen(failing, snapshot.Character, snapshot.Action);
        _open[AlertName.FarmFailing] = new OpenAlert("warn", "farming.automation_failed");
        Emit(events,
            AlertName.FarmFailing, "farming.automation_failed", "warn", "open",
            DedupeKey(snapshot.Character, AlertName.FarmFailing),
            openTitle, openBody, FarmFailingFields(snapshot.Character, failing.Count), snapshot.TakenAt);
    }

    static string MillRecipeKey(MillInfo mill) => mill.RecipeId ?? mill.Name;

    void TrackMill(FarmingInfo? farming)
    {
        if (farming is not { MillRead: true }) return;
        if (farming.Mill is not { } mill)
        {
            _millRecipeId = null;
            return;
        }

        string key = MillRecipeKey(mill);
        if (mill.Active)
        {
            _millRecipeId = key;
            return;
        }

        if (mill.CanRun || !string.Equals(_millRecipeId, key, StringComparison.Ordinal))
            _millRecipeId = null;
    }

    void EvaluateMill(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Farming is not { MillRead: true } farming) return;
        var fields = new Dictionary<string, object?> { ["character"] = snapshot.Character };

        if (_open.TryGetValue(AlertName.Mill, out OpenAlert? open))
        {
            MillInfo? mill = farming.Mill;
            if (mill == null)
            {
                (string title, string? body) = AlertText.MillRecipeChanged(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.Mill, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
                return;
            }
            if (mill.Active)
            {
                (string title, string? body) = AlertText.MillRunningAgain(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.Mill, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
                return;
            }
            if (!string.Equals(MillRecipeKey(mill), open.ItemId, StringComparison.Ordinal))
            {
                (string title, string? body) = AlertText.MillRecipeChanged(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.Mill, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
                return;
            }
            if (mill.CanRun)
            {
                (string title, string? body) = AlertText.MillCanRunAgain(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.Mill, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
                return;
            }
            return;
        }

        if (farming.Mill is { Active: false, CanRun: false } current)
        {
            string key = MillRecipeKey(current);
            if (string.Equals(_millRecipeId, key, StringComparison.Ordinal))
            {
                _millRecipeId = null;
                (string title, string? body) = AlertText.MillStopped(snapshot.Character, snapshot.Action);
                _open[AlertName.Mill] = new OpenAlert("info", "farming.mill_stopped", key);
                Emit(events,
                    AlertName.Mill, "farming.mill_stopped", "info", "open",
                    DedupeKey(snapshot.Character, AlertName.Mill), title, body, fields, snapshot.TakenAt);
            }
        }
    }

    void EvaluateBonfire(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Bonfire is not { } bonfire) return;
        DateTimeOffset at = snapshot.TakenAt;

        if (_open.ContainsKey(AlertName.Bonfire))
        {
            if (!bonfire.Burning)
            {
                (string title, string? body) = bonfire.Paused
                    ? AlertText.BonfirePaused(snapshot.Character, snapshot.Action)
                    : AlertText.BonfireOut(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.Bonfire, snapshot.Character, at, title, body,
                    BonfireFields(snapshot.Character, bonfire.RunsOutAt), events);
                return;
            }

            if (bonfire.RunsOutAt is { } resolvedAt && resolvedAt - at > _settings.SupplyResolveTime)
            {
                (string title, string? body) = AlertText.BonfireFuelAgain(snapshot.Character, snapshot.Action);
                ResolveIfOpen(AlertName.Bonfire, snapshot.Character, at, title, body,
                    BonfireFields(snapshot.Character, resolvedAt), events);
            }
            return;
        }

        if (bonfire.Burning && bonfire.RunsOutAt is { } runsOut && runsOut - at <= _settings.SupplyOpenTime)
        {
            (string title, string? body) = AlertText.BonfireOpen(runsOut, at, snapshot.Character, snapshot.Action);
            _open[AlertName.Bonfire] = new OpenAlert("info", "firemaking.bonfire_low");
            Emit(events,
                AlertName.Bonfire, "firemaking.bonfire_low", "info", "open",
                DedupeKey(snapshot.Character, AlertName.Bonfire),
                title, body, BonfireFields(snapshot.Character, runsOut), at);
        }
    }

    void EvaluateRanching(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Ranching is not { } ranching) return;
        var fields = new Dictionary<string, object?> { ["character"] = snapshot.Character, ["animals"] = ranching.Animals };
        if (!ranching.NeedsAttention)
        {
            _ranchingSince = null;
            (string title, string? body) = AlertText.RanchingResolved(snapshot.Character, snapshot.Action);
            ResolveIfOpen(AlertName.Ranching, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
            return;
        }

        _ranchingSince ??= snapshot.TakenAt;
        if (snapshot.TakenAt - _ranchingSince.Value < _settings.Ranching || _open.ContainsKey(AlertName.Ranching)) return;

        (string openTitle, string? openBody) = AlertText.RanchingOpen(
            snapshot.Character, snapshot.Action, ranching.Needs);
        _open[AlertName.Ranching] = new OpenAlert("info", "ranching.attention");
        Emit(events,
            AlertName.Ranching, "ranching.attention", "info", "open", DedupeKey(snapshot.Character, AlertName.Ranching),
            openTitle, openBody, fields, snapshot.TakenAt);
    }

    void EvaluateFeed(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Ranching is not { } ranching || (ranching.AllFeed ?? ranching.Feed) is not { } feeds) return;
        DateTimeOffset at = snapshot.TakenAt;
        bool hasKnownSchedule = ranching.NextFeedingAt != null
            && ranching.FeedingInterval is { } iv
            && iv > TimeSpan.Zero;

        foreach (string key in (ReadOnlySpan<string>)[AlertName.FeedOut, AlertName.Feed])
        {
            if (!_open.TryGetValue(key, out OpenAlert? open)) continue;
            FeedSupply? current = feeds.FirstOrDefault(f => string.Equals(f.Id, open.ItemId, StringComparison.Ordinal));
            if (current == null || current.PerFeeding <= 0)
            {
                _open.Remove(key);
                (string title, string? body) = AlertText.NoLongerUsed(
                    open.ItemName, open.ItemId, snapshot.Character, snapshot.Action);
                Emit(events,
                    key, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, key),
                    title, body,
                    SupplyFields(snapshot.Character, open.ItemId, current?.Quantity, null),
                    at);
                return;
            }
            bool restocked = current.Quantity >= current.PerFeeding
                && (current.RunsOutAt is { } runsOut
                    ? runsOut - at > _settings.WineResolveTime
                    : hasKnownSchedule);
            if (restocked)
            {
                _open.Remove(key);
                (string title, string? body) = AlertText.Restocked(
                    current.Name, current.Id, current.Quantity, current.RunsOutAt, at,
                    snapshot.Character, snapshot.Action);
                Emit(events,
                    key, open.Kind, open.Severity, "resolved", DedupeKey(snapshot.Character, key),
                    title, body,
                    SupplyFields(snapshot.Character, current.Id, current.Quantity, current.RunsOutAt),
                    at);
                return;
            }
        }

        FeedSupply? worse = feeds
            .Where(f => f.PerFeeding > 0 && f.Quantity < f.PerFeeding)
            .OrderBy(f => f.RunsOutAt ?? DateTimeOffset.MinValue)
            .ThenBy(f => f.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        if (worse != null)
        {
            var fields = SupplyFields(snapshot.Character, worse.Id, worse.Quantity, worse.RunsOutAt);
            (string Title, string? Body) outText = AlertText.FeedOut(worse, snapshot.Character, snapshot.Action);
            OpenWorse(
                AlertName.Feed, AlertName.FeedOut, "ranching.feed_out", "warn", snapshot.Character, at, outText, fields,
                _ => (AlertText.HasRunOut(worse.Name, worse.Id, snapshot.Character, snapshot.Action), fields),
                events, worse.Id, worse.Quantity, worse.Name);
            return;
        }

        FeedSupply? soonest = feeds
            .Where(f => f.PerFeeding > 0 && f.RunsOutAt != null)
            .OrderBy(f => f.RunsOutAt!.Value)
            .ThenBy(f => f.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        if (soonest?.RunsOutAt is { } lowAt && lowAt - at <= _settings.WineOpenTime)
        {
            (string Title, string? Body) lowText = AlertText.FeedOpen(
                soonest, ranching.FeedingInterval, at, snapshot.Character, snapshot.Action);
            OpenLow(
                AlertName.Feed, AlertName.FeedOut, "ranching.feed_low", "info", snapshot.Character, at, lowText,
                SupplyFields(snapshot.Character, soonest.Id, soonest.Quantity, soonest.RunsOutAt),
                events, soonest.Id, soonest.Quantity, soonest.Name);
        }
    }

    void EvaluateBank(Snapshot snapshot, List<AlertEvent> events)
    {
        if (snapshot.Bank is not { } bank) return;
        int free = bank.Max - bank.Used;
        var fields = BankFields(snapshot.Character, bank.Used, bank.Max, free);

        if (free > 0) _toldLostItems.Clear();

        if (free > _settings.BankResolveFree)
        {
            (string title, string? body) = AlertText.BankResolved(free, bank.Max, snapshot.Character, snapshot.Action);
            if (_open.ContainsKey(AlertName.BankFull))
            {
                ResolveIfOpen(AlertName.BankFull, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
                ResolveIfOpen(AlertName.BankLost, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
                return;
            }
            if (_open.ContainsKey(AlertName.Bank))
            {
                ResolveIfOpen(AlertName.Bank, snapshot.Character, snapshot.TakenAt, title, body, fields, events);
                return;
            }
        }

        if (free <= 0)
        {
            if (!_open.ContainsKey(AlertName.BankFull))
            {
                (string Title, string? Body) plainText = AlertText.BankFull(snapshot.Character, snapshot.Action);
                (string Title, string? Body) fullText = AlertText.BankFull(snapshot.Character, snapshot.Action, bank.Lost);
                OpenWorse(
                    AlertName.Bank, AlertName.BankFull, "bank.full", "warn", snapshot.Character, snapshot.TakenAt,
                    fullText, fields, _ => (plainText, fields), events);
                if (bank.Lost != null)
                {
                    foreach (LostItem item in bank.Lost) _toldLostItems.Add(item.Id);
                }
            }
            else if (!_open.ContainsKey(AlertName.BankLost) && bank.Lost != null)
            {
                var untold = new List<LostItem>();
                foreach (LostItem item in bank.Lost)
                {
                    if (!_toldLostItems.Contains(item.Id)) untold.Add(item);
                }
                if (untold.Count > 0)
                {
                    foreach (LostItem item in untold) _toldLostItems.Add(item.Id);
                    (string title, string? body) = AlertText.ItemsLost(untold, snapshot.Character, snapshot.Action);
                    _open[AlertName.BankLost] = new OpenAlert("warn", "bank.item_lost");
                    Emit(events,
                        AlertName.BankLost, "bank.item_lost", "warn", "open", DedupeKey(snapshot.Character, AlertName.BankLost),
                        title, body, fields, snapshot.TakenAt);
                }
            }
        }
        else if (free <= _settings.BankOpenFree)
        {
            (string Title, string? Body) lowText = AlertText.BankOpen(
                free, bank.Max, snapshot.Character, snapshot.Action);
            OpenLow(AlertName.Bank, AlertName.BankFull, "bank.nearly_full", "info", snapshot.Character, snapshot.TakenAt,
                lowText, fields, events);
        }
    }

    void OpenLow(
        string lowName, string outName, string kind, string severity, string character, DateTimeOffset at,
        (string Title, string? Body) text, Dictionary<string, object?> fields, List<AlertEvent> events,
        string? itemId = null, int? quantity = null, string? itemName = null)
    {
        if (_open.ContainsKey(lowName) || _open.ContainsKey(outName)) return;

        _open[lowName] = new OpenAlert(severity, kind, itemId, quantity, itemName);
        Emit(events,
            lowName, kind, severity, "open", DedupeKey(character, lowName),
            text.Title, text.Body, fields, at);
    }

    void OpenWorse(
        string lowName, string outName, string kind, string severity, string character, DateTimeOffset at,
        (string Title, string? Body) outText, Dictionary<string, object?> outFields,
        Func<OpenAlert, ((string Title, string? Body) Text, Dictionary<string, object?> Fields)> resolveLow,
        List<AlertEvent> events,
        string? itemId = null, int? quantity = null, string? itemName = null)
    {
        if (_open.ContainsKey(outName)) return;

        if (_open.Remove(lowName, out OpenAlert? low))
        {
            ((string Title, string? Body) lowText, Dictionary<string, object?> lowFields) = resolveLow(low);
            Emit(events,
                lowName, low.Kind, low.Severity, "resolved", DedupeKey(character, lowName),
                lowText.Title, lowText.Body, lowFields, at);
        }

        _open[outName] = new OpenAlert(severity, kind, itemId, quantity, itemName);
        Emit(events,
            outName, kind, severity, "open", DedupeKey(character, outName),
            outText.Title, outText.Body, outFields, at);
    }

    bool ResolveIfOpen(
        string name, string character, DateTimeOffset at, string title, string? body,
        Dictionary<string, object?> fields, List<AlertEvent> events)
    {
        if (!_open.Remove(name, out OpenAlert? open)) return false;
        Emit(events,
            name, open.Kind, open.Severity, "resolved", DedupeKey(character, name),
            title, body, fields, at);
        return true;
    }

    // The one way an alert goes out: nothing of a group that is off is sent.
    void Emit(
        List<AlertEvent> events, string name, string kind, string severity, string? state, string? dedupeKey,
        string title, string? body, Dictionary<string, object?> fields, DateTimeOffset occurredAt)
    {
        // Made also when held back, so that its number is used.
        AlertEvent alert = NewEvent(name, kind, severity, state, dedupeKey, title, body, fields, occurredAt);
        if ((_settings.Off & AlertGroups.Of(name)) == 0) events.Add(alert);
    }

    AlertEvent NewEvent(
        string name, string kind, string severity, string? state, string? dedupeKey,
        string title, string? body, Dictionary<string, object?> fields, DateTimeOffset occurredAt)
    {
        long number = _nextId.GetValueOrDefault(name) + 1;
        _nextId[name] = number;
        return new(1, $"{session}:{name}:{number}", Service, kind, severity, state, dedupeKey, title, fields, occurredAt, body);
    }

    static string DedupeKey(string character, string name) => $"{Service}:{character}:{name}";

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

    static Dictionary<string, object?> BankFields(string character, int used, int max, int free) =>
        new()
        {
            ["character"] = character,
            ["used"] = used,
            ["max"] = max,
            ["free"] = free,
        };

    static Dictionary<string, object?> BonfireFields(string character, DateTimeOffset? runsOutAt) =>
        new()
        {
            ["character"] = character,
            ["runs_out_at"] = runsOutAt,
        };

    static Dictionary<string, object?> FarmFailingFields(string character, int? failing) =>
        new()
        {
            ["character"] = character,
            ["failing"] = failing,
        };

    static Dictionary<string, object?> EmptyFields(string name, string character) => name switch
    {
        AlertName.Food or AlertName.FoodOut or AlertName.Ammo or AlertName.AmmoOut or AlertName.Wine or AlertName.WineOut or AlertName.Feed or AlertName.FeedOut or AlertName.BaitOut => SupplyFields(character, null, null, null),
        AlertName.Runes or AlertName.RunesOut => RuneFields(character, null, null, null, null),
        AlertName.Bonfire => BonfireFields(character, null),
        AlertName.FarmFailing => FarmFailingFields(character, null),
        AlertName.Supply => ActivitySupplyFields(character, null, null, null, null),
        AlertName.Farming => new() { ["character"] = character, ["ready"] = null },
        AlertName.Ranching => new() { ["character"] = character, ["animals"] = null },
        AlertName.Bank or AlertName.BankFull or AlertName.BankLost => new() { ["character"] = character, ["used"] = null, ["max"] = null, ["free"] = null },
        _ => new() { ["character"] = character },
    };
}
