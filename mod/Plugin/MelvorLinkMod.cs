using System.Collections.Concurrent;
using System.Text.Json;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Equipment;
using GamesByMalcs.Melvor2.Components.Inventories;
using GamesByMalcs.Melvor2.Entities.Combat;
using MelvorLink.Core;
using MelvorModLoader;

namespace MelvorLink;

/// <summary>
/// Reads the game on Frame, evaluates alerts, and writes snapshots and alerts to MelvorModLoader.log.
/// Connects to nothing yet.
/// </summary>
public sealed class MelvorLinkMod : IMod
{
    const long EveryMs = 5000;

    readonly AlertSettings _settings = new();
    readonly ConcurrentQueue<Death> _deaths = new();

    ModContext _ctx = null!;
    Alerts _alerts = null!;
    Game? _game;
    CombatEntity? _combat;
    GameReader _reader = new();
    SupplyTimes _times = null!;
    UseCounter _uses = new();
    string _characterName = "";
    long _next;
    long _nextError;

    SupplyTimes NewTimes() => new(_settings.Settle);

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        _alerts = new Alerts(Guid.NewGuid().ToString("N")[..8], _settings);
        _times = NewTimes();
        ctx.Frame += OnFrame;
        ctx.Log("Loaded. Logs snapshots and alerts every 5 seconds; connects to nothing.");
    }

    void OnFrame()
    {
        long now = Environment.TickCount64;
        try
        {
            Game? game = GameAccess.CurrentGame is { IsSaveLoaded: true } open ? open : null;
            if (!ReferenceEquals(game, _game)) Rebind(game);
            DrainDeaths();
            if (now < _next) return;
            _next = now + EveryMs;
            if (game != null)
            {
                Snapshot snapshot = _times.Update(_reader.Read(game), _uses.Totals());
                _ctx.Log("snapshot " + JsonSerializer.Serialize(snapshot, Wire.Options));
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

    void LogAlerts(IReadOnlyList<AlertEvent> alerts)
    {
        foreach (AlertEvent alert in alerts)
            _ctx.Log("alert " + JsonSerializer.Serialize(alert, Wire.Options));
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

        try
        {
            DrainDeaths();
            if (_game != null) LogAlerts(_alerts.Closed(DateTimeOffset.Now));
        }
        catch (Exception e) { _ctx.Log("Could not finish old character alerts: " + e); }

        _game = game;
        _times = NewTimes();
        _uses = new();
        _reader = new();
        _combat = game == null ? null : GameReader.Entity<CombatEntity>(game, "MelvorBase:Combat");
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
        _ctx.Log(game == null ? "No character is open." : "Watching " + game.CharacterName);
    }

    // These can come on the game's background thread (offline progress). Nothing here may throw into the game.
    void OnStarted(object? sender, ActionStartedEventArgs e) => Event("started " + e.Action.Entity.Id);
    void OnStopped(object? sender, ActionStoppedEventArgs e) => Event("stopped " + e.Action.Entity.Id);

    void OnDied(object? sender, PlayerDiedEventArgs e)
    {
        try
        {
            string character = Volatile.Read(ref _characterName);
            _deaths.Enqueue(e.LostItem is { } lost
                ? new Death(DateTimeOffset.Now, character, lost.Item.Id, (int)lost.Quantity)
                : new Death(DateTimeOffset.Now, character));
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
