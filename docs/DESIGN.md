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

`runs_out_at` (food, ammo, each rune) is worked out in `mod/Core` from the falls in quantity over up to 60 minutes of snapshots. It is null until there are 10 minutes of readings and some use, or when it is over 100 years off. The readings are forgotten when the character, the item or the spell changes or combat stops, and none are kept for 30 seconds after a character is opened.

## Read in the game's code (save version 0.11.9)

- **Death stops combat.** `CombatActionComponent.PlayerDied` is raised, then the action stops. An idle alert always follows a death unless it is suppressed.
- **Ammo** is needed when `CurrentWeapon.Weapon.RequiredAmmoType` is not null. The game takes an empty stack off. With none equipped the player cannot attack, but the fight goes on.
- **Food** is eaten from the bank.
- **Runes** are needed when `MagicSpells.CanUseSpells` is true and there is a `SelectedSpell`. Its `RuneStats.RuneCosts` gives each cast's cost, and `MagicSpells.Inventory` how many there are.
- **Farming plots** use `QueuedTimer`; ranching uses `TickTimer`. Both have `TicksLeft`.
- **Ranching** feeds from one shared `FoodConsumptionTimer`. `RequiresAttention` covers what the player should look at.
- **Offline progress** runs on a background thread, with no `Frame`. Events are raised there. The game's `EventLog` keeps its own entries afterwards.

## Only the running game can show

- That the values match the screen.
- How `runs_out_at` compares with the combat footer's own "until depleted" time.
- Whether `Frame` still comes at a useful rate when the window is minimised.
- How long a snapshot takes on a large save.
