# Design

Statuses: **Agreed** (the owner said so), **Proposed** (recommended, not confirmed).

## Shape

- **Agreed:** a C# mod for Melvor Idle 2 connects out over a WebSocket. A backend speaks to Discord. Alerts: death, low food or ammo, idle, farming, ranching, bank. Status on request.
- **Agreed:** all of it is built in the factory.
- **Proposed:** the backend is a small Rust bridge. It sends alerts to `ninja-notify`'s `POST /v1/events` and has its own Discord application for `/melvor status`. The hub's bot overwrites the whole command list of its own application, so the two must not share one.
- **Proposed:** the address is a setting, first `ws://127.0.0.1:8790`. Port 8765 is the factory's web UI, which an SSH tunnel also opens on the PC.
- **Proposed:** the mod sends a token in its first message, and the bridge refuses a browser's `Origin`.

## Messages

`contract/examples` is the reference. One envelope: `v`, `type`, `id`. The `data` of an `event` is a `ninja-contract` v1 event. Send `state: "resolved"` with the same `dedupe_key` when a problem ends.

`runs_out_at` (food, ammo, each rune) is worked out in `mod/Core` from what combat used over up to 60 minutes (food eaten, ammo shot, and runes taken by spells and imbuements), and the time left is worked out from the quantity in the snapshot. Selling, upgrading, equipping or restocking is not counted as use and changes the time in proportion. It is null until there are 10 minutes of readings and some use, or when it is over 100 years off. The readings are forgotten when the character, the item or the spell changes or combat stops, and none are kept for 30 seconds after a character is opened. A wait of over 30 seconds between two snapshots, as when the PC sleeps, forgets them and starts those 30 seconds again.

## Read in the game's code (save version 0.11.9)

- **Death stops combat.** `CombatActionComponent.PlayerDied` is raised, then the action stops. An idle alert always follows a death unless it is suppressed.
- **Between enemies** combat stays started: the spawn timer runs inside the action. `Action.IsStarted` is false only when the fight has ended.
- **Ammo** is needed when `CurrentWeapon.Weapon.RequiredAmmoType` is not null. The game takes an empty stack off. With none equipped the player cannot attack, but the fight goes on.
- **Food** is eaten from the bank. Eating is automatic for everyone: it happens when a hit leaves health at or below 25% of the maximum, before modifiers (`Stats.AutoEatThreshold`). It does nothing when no food is selected or none is left. A hit larger than the health left kills before any food is eaten. So running out of food is the danger, not low health by itself.
- **Runes** are needed when `MagicSpells.CanUseSpells` is true, which follows the attack style. They are taken from the bank; `MagicSpells.Inventory` gives how many there are. `SelectedSpell.RuneStats.RuneCosts` is the cost after modifiers, never below 1. A cast can use none (`RunePreservationChance`). Without enough of every rune, or with no spell selected, the player cannot attack, but the fight goes on. A selected imbuement uses runes of its own, which are not in that list.
- **Combat supply use.** `combat.Food.Inventory` and `combat.MagicSpells.Inventory` are each a `TrackableInventory` of their own around the bank. Their `ItemAdded` event carries an `Item` and a `Quantity`, which is negative when items are taken; it fires only for food eaten and runes taken by spells and imbuements, not for selling, upgrading or equipping. `combat.Equipment.AmmoConsumed` fires once for each piece of ammo used, with `Item` saying which, and unequipping does not raise it. Preserved food, ammo or runes raise none of these events. All three can fire on the game's background thread during offline progress.
- **Farming plots** use `QueuedTimer`; ranching uses `TickTimer`. Both have `TicksLeft`.
- **A farming plot's state** is in `plot.State`, and the plot's own properties of the same names mean something narrower. `State.CanPlant` is true for every empty plot, but `plot.CanPlant` only once a crop is selected. `State.CanWater` is true for a growing or regrowing plot, watered or not, but `plot.CanWater` is false once it is watered. A plot giving its bonus can be neither planted, watered nor harvested, and its timer is the end of the bonus.
- **Farming automations** (plant, water, harvest, compost) are paid for from the bank and the wallet each time, often in wine. When the cost cannot be paid, that step is skipped and the game logs `CantAffordAutomationEventLogEntry`. The crops already planted keep growing.
- **Ranching** feeds from one shared `FoodConsumptionTimer`. `RequiresAttention` covers what the player should look at.
- **Offline progress** runs on a background thread, with no `Frame`. Events are raised there. The game's `EventLog` keeps its own entries afterwards.
- **Opening a character:** `IsSaveLoaded` becomes true a little before offline progress starts, so a snapshot can be taken in between. The next one then holds hours of change a few seconds later. The same background run follows a wake from sleep.

## Seen in the running game (2026-12-29)

- Health, food, the enemy and the farming counts matched the screen, a plot giving its bonus among them.
- `Frame` still comes when the window is minimised: snapshots stayed 5 seconds apart.
- Changing from one activity to another left about a second with none active. An idle alert must wait longer than that.
- In a magic fight of over 10 minutes, `runs_out_at` for two runes and food was within 3% of the combat footer's time, measured while use was still worked out from falls in quantity.

## Only the running game can show

- That new values match the screen.
- `runs_out_at` for ammo, and `runs_out_at` after a wake from sleep (not yet checked).
- How long a snapshot takes on a large save.
