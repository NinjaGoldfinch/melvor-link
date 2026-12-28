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
/// The first version: writes what it reads to MelvorModLoader.log and connects to nothing, so the names and
/// numbers can be checked against the screen before anything is built on them.
/// </summary>
public sealed class MelvorLinkMod : IMod
{
    const long EveryMs = 5000;

    ModContext _ctx = null!;
    Game? _game;
    CombatEntity? _combat;
    long _next;
    SupplyTimes _times = NewTimes();
    UseCounter _uses = new();

    // The save can be reported as loaded just before offline progress is applied.
    static SupplyTimes NewTimes() => new(TimeSpan.FromSeconds(30));

    public void OnLoad(ModContext ctx)
    {
        _ctx = ctx;
        ctx.Frame += OnFrame;
        ctx.Log("Loaded. Logs a snapshot every 5 seconds; connects to nothing.");
    }

    void OnFrame()
    {
        long now = Environment.TickCount64;
        if (now < _next) return;
        _next = now + EveryMs;
        try
        {
            Game? game = GameAccess.CurrentGame is { IsSaveLoaded: true } open ? open : null;
            if (!ReferenceEquals(game, _game)) Rebind(game);
            if (game != null) _ctx.Log("snapshot " + JsonSerializer.Serialize(_times.Update(GameReader.Read(game), _uses.Totals()), Wire.Options));
        }
        catch (Exception e) { _ctx.Log("The game could not be read: " + e); }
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
        _game = game;
        _times = NewTimes();
        _uses = new();
        _combat = game == null ? null : GameReader.Entity<CombatEntity>(game, "MelvorBase:Combat");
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
        _ctx.Log(game == null ? "No character is open." : "Watching " + game.CharacterName);
    }

    // These can come on the game's background thread (offline progress). Nothing here may throw into the game.
    void OnStarted(object? sender, ActionStartedEventArgs e) => Event("started " + e.Action.Entity.Id);
    void OnStopped(object? sender, ActionStoppedEventArgs e) => Event("stopped " + e.Action.Entity.Id);
    void OnDied(object? sender, PlayerDiedEventArgs e) => Event("died, lost " + (e.LostItem == null ? "nothing" : $"{e.LostItem.Quantity} {e.LostItem.Item.Id}"));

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
