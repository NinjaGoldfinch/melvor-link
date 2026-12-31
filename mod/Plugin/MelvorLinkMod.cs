using System.Collections.Concurrent;
using System.Text.Json;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Characters;
using GamesByMalcs.Melvor2.Components.Equipment;
using GamesByMalcs.Melvor2.Components.Inventories;
using GamesByMalcs.Melvor2.Components.SlayerTasks;
using GamesByMalcs.Melvor2.Entities.Agility;
using GamesByMalcs.Melvor2.Entities.Combat;
using GamesByMalcs.Melvor2.Entities.Thieving;
using GamesByMalcs.Melvor2.EventBus;
using MelvorLink.Core;
using MelvorModLoader;

namespace MelvorLink;

/// <summary>
/// Reads the game on Frame, evaluates alerts, writes snapshots and alerts to MelvorModLoader.log and hands
/// them to the connection to the bridge.
/// </summary>
public sealed class MelvorLinkMod : IMod
{
    const long EveryMs = 5000;

    readonly LogLines _lines = new();
    readonly ConcurrentQueue<Death> _deaths = new();
    readonly ConcurrentQueue<QueuedSlayerTask> _slayer = new();

    AlertSettings _settings = new();
    ISink? _sink;
    ModContext _ctx = null!;
    Alerts _alerts = null!;
    Game? _game;
    CombatEntity? _combat;
    ThievingEntity? _thieving;
    AgilityEntity? _agility;
    SlayerTasksComponent? _slayerTasks;
    EventChannel<ActionPerformedEventArgs>? _actionChannel;
    EventHandler<ActionPerformedEventArgs>? _onAction;
    EnemyComponent? _enemy;
    EventHandler<EnemyKilledEventArgs>? _onKilled;
    ActionCounter _actions = new();
    GameReader _reader = null!;
    SupplyTimes _times = null!;
    UseCounter _uses = new();
    string _characterName = "";
    long _next;
    long _nextError;

    sealed record QueuedSlayerTask(
        DateTimeOffset At, string Character, string MasterId, string EnemyId, string? EnemyName, int Length);

    SupplyTimes NewTimes() => new(_settings.Settle);

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        string session = Guid.NewGuid().ToString("N")[..8];
        Connect(session);
        _alerts = new Alerts(session, _settings);
        _times = NewTimes();
        ctx.Frame += OnFrame;
        ctx.Log("Loaded. Logs snapshots and alerts every 5 seconds; "
            + (_sink == null ? "will not connect." : "will connect to the bridge."));
    }

    // Without settings or a connection the mod still logs.
    void Connect(string session)
    {
        try
        {
            LoadedSettings loaded = SettingsFile.Load();
            foreach (string line in loaded.Log) _ctx.Log(line);
            _settings = loaded.Alerts;
            if (loaded is not { Address: { } address, Token: { } token }) return;
            var connection = new BridgeConnection(
                address, token, session, to => new ClientSocket(to), TimeProvider.System,
                pause => Task.Delay(pause), Random.Shared.NextDouble, _lines);
            // Task.Run, so that nothing of it continues on this thread, the game's main one.
            _ = Task.Run(connection.RunAsync);
            _sink = connection;
        }
        catch (Exception e)
        {
            _ctx.Log($"Could not set up the connection ({e.GetType().Name}).");
        }
    }

    void OnFrame()
    {
        long now = Environment.TickCount64;
        try
        {
            Game? game = GameAccess.CurrentGame is { IsSaveLoaded: true } open ? open : null;
            if (!ReferenceEquals(game, _game)) Rebind(game);
            if (game != null)
            {
                SyncSlayerTasks();
                SyncEnemy();
            }
            DrainDeaths();
            DrainSlayer();
            while (_lines.TryTake(out string line)) _ctx.Log(line);
            if (now < _next) return;
            _next = now + EveryMs;
            if (game != null)
            {
                Snapshot snapshot = _times.Update(_reader.Read(game, _actions), _uses.Totals());
                _ctx.Log("snapshot " + JsonSerializer.Serialize(snapshot, Wire.Options));
                _sink?.SnapshotTaken(snapshot);
                LogAlerts(_alerts.Update(snapshot));
            }
        }
        catch (Exception e)
        {
            if (now >= _nextError)
            {
                _nextError = now + EveryMs;
                _ctx.Log("The game could not be read: " + e);
            }
        }
    }

    void DrainDeaths()
    {
        while (_deaths.TryDequeue(out Death? death)) LogAlerts(_alerts.Died(death));
    }

    void DrainSlayer()
    {
        if (_slayer.IsEmpty) return;
        var tasks = new List<SlayerTask>();
        while (_slayer.TryDequeue(out QueuedSlayerTask? item))
        {
            bool? autoSlayer = null;
            string? nextId = null;
            string? nextName = null;
            int? nextLength = null;
            try
            {
                if (_combat?.SlayerTasks?.ActiveMasters is { } masters)
                {
                    foreach (var (master, state) in masters)
                    {
                        if (!string.Equals(master.Id, item.MasterId, StringComparison.Ordinal)) continue;
                        autoSlayer = state.AutoSlayerEnabled;
                        if (state.CurrentTask is { } next)
                        {
                            nextId = next.Id;
                            try { nextName = next.DisplayName.Text; }
                            catch { }
                            nextLength = state.TaskLength;
                        }
                        break;
                    }
                }
            }
            catch
            {
            }
            tasks.Add(new SlayerTask(
                item.At, item.Character, item.EnemyId, item.EnemyName, item.Length,
                autoSlayer, nextId, nextName, nextLength));
        }
        if (tasks.Count > 0) LogAlerts(_alerts.SlayerDone(tasks));
    }

    void LogAlerts(IReadOnlyList<AlertEvent> alerts)
    {
        foreach (AlertEvent alert in alerts)
        {
            _ctx.Log("alert " + JsonSerializer.Serialize(alert, Wire.Options));
            _sink?.AlertRaised(alert);
        }
    }

    // A new Game object comes with every character that is opened.
    void Rebind(Game? game)
    {
        if (_game != null)
        {
            _game.ActionManager.ActionStarted -= OnStarted;
            _game.ActionManager.ActionStopped -= OnStopped;
        }
        if (_combat != null)
        {
            _combat.Action.PlayerDied -= OnDied;
            _combat.Equipment.AmmoConsumed -= OnAmmo;
            _combat.Food.Inventory.ItemAdded -= OnTaken;
            _combat.MagicSpells.Inventory.ItemAdded -= OnTaken;
        }
        if (_thieving != null)
        {
            try { _thieving.Action.Died -= OnThievingDied; }
            catch (Exception e) { _ctx.Log("Could not unbind thieving: " + e); }
        }
        if (_agility != null)
        {
            try { _agility.Action.Died -= OnAgilityDied; }
            catch (Exception e) { _ctx.Log("Could not unbind agility: " + e); }
        }
        if (_slayerTasks != null)
        {
            try { _slayerTasks.TaskCompleted -= OnSlayerTaskCompleted; }
            catch (Exception e) { _ctx.Log("Could not unbind slayer: " + e); }
        }

        if (_actionChannel != null && _onAction != null)
        {
            try { _actionChannel.Unsubscribe(_onAction); }
            catch (Exception e) { _ctx.Log("Could not unbind the event bus: " + e); }
            _actionChannel = null;
        }
        UnbindKills();

        try
        {
            DrainDeaths();
        }
        catch (Exception e) { _ctx.Log("Could not drain deaths: " + e); }
        try
        {
            DrainSlayer();
        }
        catch (Exception e) { _ctx.Log("Could not drain slayer tasks: " + e); }
        try
        {
            if (_game != null) LogAlerts(_alerts.Closed(DateTimeOffset.Now));
        }
        catch (Exception e) { _ctx.Log("Could not finish old character alerts: " + e); }
        if (game == null) _sink?.SnapshotTaken(null);

        _game = game;
        _times = NewTimes();
        _uses = new();
        _reader = new(text => _ctx.Log(text));
        ActionCounter actions = new();
        _actions = actions;
        // The handlers keep their own character's counter, so a late event never counts for the next one.
        _onAction = (_, e) =>
        {
            try { actions.ActionDone(e.IsSubAction); }
            catch { }
        };
        _onKilled = (_, _) =>
        {
            try { actions.EnemyKilled(); }
            catch { }
        };
        _combat = game == null ? null : GameReader.Entity<CombatEntity>(game, "MelvorBase:Combat");
        _thieving = game == null ? null : GameReader.Entity<ThievingEntity>(game, "MelvorBase:Thieving");
        _agility = game == null ? null : GameReader.Entity<AgilityEntity>(game, "MelvorBase:Agility");
        _slayerTasks = null;
        Volatile.Write(ref _characterName, game?.CharacterName ?? "");
        if (game != null)
        {
            game.ActionManager.ActionStarted += OnStarted;
            game.ActionManager.ActionStopped += OnStopped;
        }
        if (_combat != null)
        {
            _combat.Action.PlayerDied += OnDied;
            _combat.Equipment.AmmoConsumed += OnAmmo;
            _combat.Food.Inventory.ItemAdded += OnTaken;
            _combat.MagicSpells.Inventory.ItemAdded += OnTaken;
        }
        else if (game != null)
        {
            _ctx.Log("Combat entity was not found.");
        }
        if (_thieving != null)
        {
            try { _thieving.Action.Died += OnThievingDied; }
            catch (Exception e) { _ctx.Log("Could not bind thieving: " + e); }
        }
        else if (game != null)
        {
            _ctx.Log("Thieving entity was not found.");
        }
        if (_agility != null)
        {
            try { _agility.Action.Died += OnAgilityDied; }
            catch (Exception e) { _ctx.Log("Could not bind agility: " + e); }
        }
        else if (game != null)
        {
            _ctx.Log("Agility entity was not found.");
        }
        if (game != null)
        {
            BindActions(game);
            SyncSlayerTasks();
            SyncEnemy();
        }
        _ctx.Log(game == null ? "No character is open." : "Watching " + game.CharacterName);
    }

    void BindActions(Game game)
    {
        try
        {
            if (GameReader.Entity<EventBusEntity>(game, "MelvorBase:EventBus") is not { } bus)
            {
                _ctx.Log("Event bus was not found. Actions an hour are not sent.");
                return;
            }
            var channel = bus.BusComponent.EventBus.ActionPerformed;
            channel.Subscribe(_onAction!);
            _actionChannel = channel;
            _actions.WatchesActions = true;
        }
        catch (Exception e) { _ctx.Log("Could not bind the event bus: " + e); }
    }

    // Combat may make a new enemy component, so it is compared as the slayer tasks are.
    void SyncEnemy()
    {
        try
        {
            var current = _combat?.Enemy;
            if (ReferenceEquals(current, _enemy)) return;
            UnbindKills();
            _enemy = current;
            if (current == null) return;
            try
            {
                current.Killed += _onKilled;
                _actions.WatchesKills = true;
            }
            catch (Exception e) { _ctx.Log("Could not bind kills: " + e); }
        }
        catch (Exception e)
        {
            _ctx.Log("Could not check the enemy: " + e);
        }
    }

    void UnbindKills()
    {
        _actions.WatchesKills = false;
        if (_enemy == null) return;
        try { _enemy.Killed -= _onKilled; }
        catch (Exception e) { _ctx.Log("Could not unbind kills: " + e); }
        _enemy = null;
    }

    void SyncSlayerTasks()
    {
        try
        {
            var current = _combat?.SlayerTasks;
            if (ReferenceEquals(current, _slayerTasks)) return;
            if (_slayerTasks != null)
            {
                try { _slayerTasks.TaskCompleted -= OnSlayerTaskCompleted; }
                catch (Exception e) { _ctx.Log("Could not unbind slayer: " + e); }
            }
            _slayerTasks = current;
            if (_slayerTasks != null)
            {
                try { _slayerTasks.TaskCompleted += OnSlayerTaskCompleted; }
                catch (Exception e) { _ctx.Log("Could not bind slayer: " + e); }
            }
        }
        catch (Exception e)
        {
            _ctx.Log("Could not check slayer tasks: " + e);
        }
    }

    // These can come on the game's background thread (offline progress). Nothing here may throw into the game.
    void OnStarted(object? sender, ActionStartedEventArgs e) => Event("started " + e.Action.Entity.Id);
    void OnStopped(object? sender, ActionStoppedEventArgs e) => Event("stopped " + e.Action.Entity.Id);

    void OnDied(object? sender, PlayerDiedEventArgs e) => RecordDeath(e, DeathPlace.Fight);
    void OnThievingDied(object? sender, PlayerDiedEventArgs e) => RecordDeath(e, DeathPlace.Thieving);
    void OnAgilityDied(object? sender, PlayerDiedEventArgs e) => RecordDeath(e, DeathPlace.Agility);

    void RecordDeath(PlayerDiedEventArgs e, DeathPlace place)
    {
        try
        {
            string character = Volatile.Read(ref _characterName);
            if (e.LostItem is { } lost)
            {
                string? itemName = null;
                try { itemName = lost.Item.DisplayName.GetPluralText(1); }
                catch { }
                _deaths.Enqueue(new Death(DateTimeOffset.Now, character, lost.Item.Id, (int)lost.Quantity, itemName, place));
            }
            else
            {
                _deaths.Enqueue(new Death(DateTimeOffset.Now, character, Place: place));
            }
        }
        catch { }
    }

    void OnSlayerTaskCompleted(object? sender, TaskCompletedEventArgs e)
    {
        try
        {
            string character = Volatile.Read(ref _characterName);
            string? enemyName = null;
            try { enemyName = e.Enemy.DisplayName.Text; }
            catch { }
            _slayer.Enqueue(new QueuedSlayerTask(
                DateTimeOffset.Now, character, e.Master.Id, e.Enemy.Id, enemyName, e.TaskLength));
        }
        catch { }
    }

    void OnAmmo(object? sender, AmmoConsumedEventArgs e)
    {
        try
        {
            _uses.Add(e.Item.Id, 1);
            if (e.Slot.Quantity % 100 == 0) Event($"ammo {e.Item.Id} {e.Slot.Quantity}");
        }
        catch { }
    }

    void OnTaken(object? sender, ItemAddedEventArgs e)
    {
        try { _uses.Add(e.Item.Id, -(long)e.Quantity); }
        catch { }
    }

    void Event(string text)
    {
        try { _ctx.Log($"event {text} (offline: {GameAccess.IsComputingOffline})"); }
        catch { }
    }
}
