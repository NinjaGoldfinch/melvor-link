# Design

Statuses: **Agreed** (the owner said so), **Proposed** (recommended, not confirmed).

## Shape

- **Agreed:** a C# mod for Melvor Idle 2 connects out over a WebSocket. A backend speaks to Discord. Alerts: death, low food or ammo, idle, farming, ranching, bank. Status on request.
- **Agreed:** all of it is built in the factory.
- **Proposed:** a second program, `melvor-bot` in `bot/`, keeps a card with the owner's status in one message in a channel ([The bot](#the-bot)). It has a Discord application of its own and asks the bridge for the card, so the bridge holds no bot token.
- **Agreed** (the owner, 2026-12-31): the bridge and the bot have one version, in `[workspace.package]` in the root `Cargo.toml`.
- **Proposed:** the backend is a small Rust bridge. It sends alerts to `ninja-notify`'s `POST /v1/events` and has its own Discord application for `/status`, which shows each player their own game ([Status in Discord](#status-in-discord)). The command is `/status` and each player gets it: both are the owner's choices. The hub's bot overwrites the whole command list of its own application, so the two must not share one.
- **Proposed:** the address is a setting with no built-in value. The one in use since 2026-12-30 is a `wss://` address that a Cloudflare Tunnel passes to `127.0.0.1:8790` on the server. Port 8765 is the factory's web UI, which an SSH tunnel also opens on the PC.
- **Proposed:** the mod sends a token in its first message, and the bridge refuses a browser's `Origin`.

## Messages

`contract/examples` is the reference. One envelope: `v`, `type`, `id`. The `data` of an `event` is a `ninja-contract` v1 event. Send `state: "resolved"` with the same `dedupe_key` when a problem ends.

The `data` of an alert holds `body`, a short plain-text summary that the bridge passes on ([What it sends to the hub](#what-it-sends-to-the-hub)). `food-low-event.json`, `food-out-event.json`, `food-resolved-event.json`, `death-event.json`, `supply-low-event.json`, `supply-resolved-event.json`, `feed-low-event.json` and `thieving-death-event.json` in `contract/examples` carry the new titles and `body` (the older `*-text-event.json` examples were removed).

**Proposed.** Actions and gold an hour (`action.actions_per_hour`, `action.gold_per_hour`), both whole numbers or null, and used by no alert:

- `gold_per_hour` is the sum of the footer's bank total for gold alone, over the period and target range of `action.skills`: each `period.Items` sample times what the item sells for in gold (0 for another currency), and each `period.Currencies` sample of gold. Things used up count below 0, so it can be below 0. `period.Equipables` do not count. It is null without a tracker or range, under 60 seconds of samples, when nothing worth gold was gained or used, when it does not fit 64 bits and when the read fails (logged once for each character). Gains and use that balance exactly give 0. **Assumed:** an item without `SellsFor` or without its `Currency` is worth 0.
- `actions_per_hour` counts whole actions, and enemies killed when `skill_id` is `MelvorBase:Combat`. The handlers only add to a counter. With each snapshot the counter and the tracker's `CurrentTick` are kept as a reading, and the rate is the difference between the newest and the oldest kept, by ticks and not by the clock. Readings cover the last 10 minutes of ticks: the oldest kept is the newest one that is at least 10 minutes old, so in normal play the window is up to one snapshot longer, and after offline progress one reading counts whole until newer ones cover 10 minutes. At most 256 readings are kept. Another skill or target, another character, or a tick or count that goes backwards starts afresh, and a stop on the same skill and target keeps the readings. It is null under 60 seconds of ticks, without an action added in them and when what would be counted is not watched.
- **Assumed**, not seen in the game: that the target can be compared by its shown text (the snapshot holds no id for it), that the tracker whose `CurrentTick` counts is that of the active action's entity, and that the steps of passive skills, such as automatic farming, may be published on the event bus and so be counted with the active action.

**Agreed** (the owner, 2026-12-31): alert wording and `body` rules:

- Plain text only (no Markdown, no backslashes, no Discord `<t:...>` times); only facts the player does not have yet (names, numbers, times, reasons), with no advice or game explanation. An alert with no detail lines has only its title and last line.
- Names from the game have control characters, line breaks and direction controls removed, and are cut to 50 characters without splitting a surrogate pair; missing or blank names fall back to the id's part after the colon. Titles are cut at 200 characters and bodies at 600, dropping whole detail lines from the end and never the last line.
- The last line of each `body`, after an empty line, is `<character> · <skill>: <target>`, omitting `: <target>` without a target and showing only `<character>` when nothing runs (or for a death or closed character). `MelvorBase:Combat` is `Fighting`; other skills use the matching `name` in `action.skills`, else the id's part after the colon.
- Numbers use commas (`N0`, invariant culture). Time left is rounded down to at most one unit (`less than a minute`, else `about N minute(s)/hour(s)/day(s)`), with the 12-hour clock time in brackets under 24 hours in the snapshot's own offset and never by the PC's culture. Idle duration uses at most two neighbouring units (days, hours, minutes), rounded down, and is given only when the mod saw that skill and target start, counting to the last snapshot that had it.
- **Proposed:** an alert that was open when its group was switched off resolves with `🔕 Alert switched off`, no detail lines and the usual last line.
- Accepted readings and limits: `Next` lines, restocked lines and idle durations carry no clock time; times round down (23 hours 59 minutes is `about 23 hours`); a gap over 30 seconds or clock set-back forgets an activity's start so an idle alert after a gap has no duration; a daylight-saving change during the time left puts the clock time an hour off; with no food selected while some is in the bank, today's condition still treats it as none left, so a low food alert resolves as `has run out` when deselected.

Each periodic alert speaks once when it opens (`state: "open"`) and once when it resolves (`state: "resolved"`). The alerts with two levels (`food`, `ammo`, `runes`, `wine`, `bank`) split their worse state into a separate alert (`food_out`, `ammo_out`, `runes_out`, `wine_out`, `bank_full`) with its own `dedupe_key` ending in that name (`melvor-idle-2:<character>:<name>`), because an open event for an already open incident posts nothing new in Discord or on the phone (read in `ninja-notify`, commit 5bbcad2). The kinds are `combat.food_low`/`combat.food_out`, `combat.ammo_low`/`combat.ammo_out`, `combat.runes_low`/`combat.runes_out`, `farming.wine_low`/`farming.wine_out`, and `bank.nearly_full`/`bank.full`. When a worse alert opens while the low one is open, the low alert resolves first in the same update (`🛑 <item> has run out`, or `🛑 Bank is full` for the bank), then the worse alert opens. While the worse alert is open, the low one does not open. Getting better without resolving sends nothing and keeps the worse alert open until its resolving condition holds. A death emits one `error` event with `state: null` and `dedupe_key: null`, names the enemy from the last snapshot's `action.target` while fighting (`MelvorBase:Combat`) and the lost item's translated name when given, and clears the idle tracker's seen-action flag so no idle alert follows until another action starts and stops.

Resolving with an unknown time: when food, ammo or runes (low or out) are open and `runs_out_at` is null, food and ammo resolve only when more than 15 remain and either the quantity is higher than when the alert was last sent or the item is another one (for `food_out` and `ammo_out` a different id counts as restocked). Runes resolve when no known `runs_out_at` is within 45 minutes, the scarcest rune has more than 10 casts, and the rune named in the last sent alert has a higher quantity or is no longer in the spell.

Farming automation items (`farming.automation_items`): an item at 0 a day or less is treated as not in the estimate. An item in the estimate with 0 left or fewer than one step's cost gets `runs_out_at` set to the snapshot time. An item that leaves the estimate while used up stays listed with `runs_out_at: null` until no plot is empty or it is used again, keeping any wine alert open even if restocked in the meantime.

`runs_out_at` (food, ammo, each rune) is worked out in `mod/Core` from what combat used over up to 60 minutes (food eaten, ammo shot, and runes taken by spells and imbuements), and the time left is worked out from the quantity in the snapshot. Selling, upgrading, equipping or restocking is not counted as use and changes the time in proportion. It is null until there are 10 minutes of readings and some use, or when it is over 100 years off. The readings are forgotten when the character, the item or the spell changes or combat stops, and none are kept for 30 seconds after a character is opened. A wait of over 30 seconds between two snapshots, as when the PC sleeps, forgets them and starts those 30 seconds again. Alerts follow the same 30-second settling window, clearing running waits across a wait or clock set-back while keeping open alerts and whether an action was seen; closing or changing character resolves open alerts under the old name and resets `Alerts` for a fresh 30-second settle.

**Proposed.** Action skills (`action.skills`): null when the active entity has no tracker, and an empty list when nothing is to be shown. At the level cap, `xp_into_level`, `xp_to_next_level` and `next_level_at` are null; below the cap `xp_to_next_level` rounds up so it is never 0. `xp_per_hour` covers up to the last 10 minutes on the present target and is null until 60 seconds of samples are covered or when the gain is 0; `next_level_at` is null when the rate is null, at the cap, or over 100 years off. When one skill is tracked it is always listed; when several are, only those with XP in that range are kept (highest gain first, then by id), so after a change of attack style in the same fight the old style's skill stays listed until its XP is 10 minutes old.

**Proposed.** Action supplies (`action.supplies`) and supply names: null when the active entity has no tracker, and an empty list when nothing is used up. It uses the same 10-minute period and target range as `action.skills`. An entry is included when its sample sum over the range is below 0, with `kind` (`item` or `currency`) and a 64-bit `quantity`. `runs_out_at` is null until 60 seconds of samples are covered or when over 100 years off, and equals the snapshot time when 0 is left. An item in both `Items` and `Equipables` is listed once with the earlier time (keeping that entry's quantity; null counts as latest, and on a tie the first wins). In a fight, what `combat` already lists (food, ammo and the spell's runes) is left out by id. Entries are ordered soonest first, null times last, then by id, and at most 10 are kept. Translated `name`s (only for showing, never compared) are also sent on `action.supplies`, `combat.food`, `combat.ammo`, `spell.runes` and `farming.automation_items`; when ammo is needed and none is equipped, `RequiredAmmoType.DisplayName.Text` compiles against the reference DLLs and is used (not yet tried in the running game).

**Proposed.** Activity supply alert (`supply`, kind `activity.supply_low`, severity `warn`): watches `action.supplies`. An item is armed once its `runs_out_at` has been later than `supply_resolve_minutes` (45 minutes) in every snapshot for 5 minutes, so a small batch that was never going to last does not alert. When an armed item is within `supply_open_minutes` (30 minutes), it opens once (fields `character`, `item_id`, `item`, `quantity`, `runs_out_at`) and disarms only that item; at most one item is tracked open at a time, choosing the armed item with the earliest known time (then by id). When it opens and other entries in `action.supplies` are also within `supply_open_minutes` (armed or not), the title is `📦 <N> supplies running low` with up to 5 lines (`<name>: <quantity> left, <left> (<clock>)`), soonest first and no `Next`; otherwise it uses `🪤` while hunting, `🙏` for a currency in a fight or `📦` otherwise, titled `<emoji> <name> running low` with `Next: <other>, in <left>.` if another supply is within 24 hours. It resolves when that item is over 45 minutes away (`✅ <name> restocked`), is no longer listed (`✅ <name> is no longer used`, with `quantity` and `runs_out_at` null), or when the action stops or its `skill_id` or `target` changes (`✅ The activity has ended`, or `🛑 <name> has run out` when the action stops with a reason entry naming that item). An unknown time neither opens nor resolves it, and breaks a running 5-minute wait without disarming an already armed item. Stopping or changing `skill_id` or `target` disarms every item, as do a gap, a clock set-back, settling and closing or changing character.

**Proposed.** Stop reasons (`stopped`), ranching needs and feed (`ranching.needs`, `ranching.feed`), and lost bank items (`bank.lost`):

- `stopped` is null while an action runs or when the event log could not be read; otherwise `{ "reason_at", "bank_lost_at", "stops_when_full" }` with the newest UTC-converted timestamp of each log entry kind (or null) and `StopActionOnBankFull` (or null). The stop cause is worked out once on the first evaluated snapshot without an action (allowing entries from `lastSeenAt - 10s` inclusive to `taken_at + 10s` inclusive, so a clock set-back gives no reason). A reason entry counts first: it names the soonest supply from the last snapshot with the action whose `runs_out_at` is within 2 minutes of `lastSeenAt` (`⏸️ <skill> stopped: out of <supply>`), else `out of traps` for `MelvorBase:Hunting` or `out of materials`; else a bank-lost entry with `stops_when_full` true and the bank full gives `the bank is full`; otherwise the plain `⏸️ <skill> stopped` title is kept, with no reason line in the body. Accepted limits: an entry from an earlier action can be matched if the next action is stopped by hand within 10 seconds, and a loss from an automatic harvest just as a skill is stopped by hand with a full bank can look like a bank-full stop.
- `bank.lost` lists at most 5 distinct `{ "id", "name" }` entries (newest first) from `BankFullItemEventLogEntry` entries strictly after the snapshot when the bank became full (or the earlier of the previous snapshot's time and `taken_at` when turning full across a clock set-back; its own time if already full on the first snapshot) and up to `taken_at + 10s`; it is empty when the bank has room and null if the log was not read. A clock set-back while full restarts the window at `taken_at`. `bank_full` includes `Lost: <names>.` when items have already been lost (the `bank` alert it resolves keeps its plain text). While `bank_full` is open and the bank is full, any untold item in `bank.lost` opens `bank_lost` (`bank.item_lost`, `warn`, `🎒 Items are being lost`) once with `Lost: <names>.` and `bank` fields; it never opens when the bank has room, forgets remembered ids whenever the bank has room, and resolves in the same update as `bank_full`.
- `ranching.needs` holds `{ "pets", "repairs", "lowest_maintenance", "hungry", "unhappy", "unsatisfied" }` across enclosures with animals (counts at `0.75` or less, `lowest_maintenance` as the floor of the percentage after 6-decimal rounding or null when no repair is needed). `ranching` lists one line for each non-zero need (`✋`, `🔨`, `🌾`, `💔`, `🧸`) in order, with singulars.
- `ranching.feed` lists up to 10 `{ "id", "name", "quantity", "per_feeding", "runs_out_at" }` entries (soonest first, null last, then by id; empty with no animals; null when `Stats` is null or any value is non-finite). `per_feeding` sums `Eaten * (1 - chance)` clamped to 0..1 and rounded to 3 decimals; `runs_out_at` is `next_feeding_at` plus `max(0, floor(quantity / per_feeding) - 1)` feeding intervals, or null without a running timer, valid interval, `per_feeding > 0`, or over 100 years off. The full feed list and the feeding interval stay in memory only (`[JsonIgnore]`) so alerts check every feed and format the hourly rate in `feed`. `feed` (`ranching.feed_low`, `info`) and `feed_out` (`ranching.feed_out`, `warn`) track the open item by id (`wine_open_hours` 12h, `wine_resolve_hours` 18h; `feed_out` when `quantity < per_feeding` and `per_feeding > 0`); a null `runs_out_at` while the feeding timer and interval are known and `quantity >= per_feeding > 0` means over 100 years off and resolves as restocked, while an unknown timer or interval resolves nothing. When another feed runs out while `feed` is open for a different item, the resolved `feed` event names the feed that ran out.

**Proposed.** Non-combat deaths and food (`activity.death`, `activity.food_out`), bait (`bait_out`), the bonfire (`bonfire`), failed automatic farming (`farm_failing`), the grain mill (`mill`) and slayer tasks (`slayer_done`):

- `action.food` and `action.bait` (`{ "id", "name", "quantity" }`) are null when not applicable or unreadable: `action.food` applies while thieving or on an agility course with food chosen; `action.bait` applies while fishing with bait chosen, or hunting an animal with `UseBait` and a `PreferredBait`.
- `bonfire` (`{ "burning", "runs_out_at" }`) is null when `MelvorBase:Firemaking` is missing or unreadable. `burning` is active, not paused, with time and positive time left; `runs_out_at` is null unless burning with a finite time within 100 years. A `[JsonIgnore]` `Paused` flag (active, with time and paused) separates paused from gone out.
- `farming.failing` lists at most 5 distinct `{ "what", "id", "name" }` entries (ordered `plant`, `harvest`, `compost`, then by id), empty when nothing fails and null when farming is absent or unreadable. `plant`: purchased plot with `AutoPlant`, `plot.CanPlant`, a selected recipe whose `Requirements` and `AutomationRequirements` (null counts as met) are met and `!CanAffordSelectedRecipe()`. `harvest`: purchased plot with `AutoHarvest`, `CanHarvest`, a `ReadyToHarvestProduct.Item` with bank quantity 0 while `bank.used >= bank.max`. `compost`: purchased plot with `AutoCompost`, `Plot.Category.CanCompost`, and `SelectedCompost` with bank quantity 0.
- `farming.mill` (`{ "active", "can_run", "name" }`) is null when farming is absent, no recipe is chosen or the mill could not be read; a `[JsonIgnore]` `RecipeId` identifies the recipe by id and a `[JsonIgnore]` `MillRead` flag separates `no recipe chosen` from a failed read so an unread mill (or null `farming`) neither opens, resolves nor forgets the remembered recipe.
- Thieving and agility deaths use kind `activity.death` (`error`, no `state`, no `dedupe_key`, `💀 You died while thieving` / `💀 You died on an agility course`, `Lost: ...`) and clear the idle tracker until another action starts and stops.
- `food_out` also covers `action.food` (`activity.food_out`, `error`, `🛑 No food left`, no detail lines) and `bait_out` covers `action.bait` (`activity.bait_out`, `info`, `🪱 <name> has run out`, no detail lines). Both arm an id only once its quantity is above 0 on that skill and target (tracked before settling and kept across gaps); after opening, the same id re-arms on that skill and target only once its quantity is above `supply_resolve_quantity` (15), so small fluctuations do not repeat alerts. Any item with quantity above 0 resolves as `✅ <name> restocked`, and changing skill or target, stopping or starting a fight resolves as `✅ The activity has ended`; null food/bait on the same skill and target leaves an open alert open. When a combat `food_out` resolves without a fight, `EvaluateFood` returns so an `activity.food_out` opens one snapshot later at the earliest (keeping the waiting `resolved` out of collision with a same-key `open` in `Outbox`). `supply` checks `action.food` (`🍖`) and `action.bait` (`🪱`) before `🪤`, `🙏` and `📦` (keeping `📦` when several are low).
- `bonfire` (`firemaking.bonfire_low`, `info`, fields `character`, `runs_out_at`) opens when burning within `supply_open_minutes` (`🔥 The bonfire is nearly out`, `About N minutes left (<clock>).` or `Less than a minute left (<clock>).`), and resolves above `supply_resolve_minutes` (`✅ The bonfire has fuel again`), when `Paused` (`✅ The bonfire is paused`) or otherwise not burning (`🔥 The bonfire has gone out`). Null bonfire or unknown `runs_out_at` neither opens nor resolves.
- `farm_failing` (`farming.automation_failed`, `warn`, fields `character`, `failing` count) opens after `farming_seconds` continuously non-empty (`🌱 Automatic farming failed`, lines `<name>: not enough to plant it`, `<name>: no room in the bank to harvest it`, `<name>: none left`) and resolves when empty (`✅ Automatic farming is fine again`). While `wine_out` is open it does not open and its wait restarts (accepted limit: `farm_failing` is held back even when seeds or bank room are what is missing). A null list stops the wait and resolves nothing.
- `mill` (`farming.mill_stopped`, `info`, field `character`) remembers the recipe id while active and forgets when off and `can_run` (manual stop) or on another/no recipe; it opens when off, `!can_run` and the remembered id matches (`⚙️ The grain mill is out of resources`), and resolves when active (`✅ The grain mill is running again`), `can_run` (`✅ The grain mill can run again`) or on another/no recipe (`✅ The grain mill's recipe has changed`).
- Slayer completion (`combat.slayer_done`, `info`, no `state`, no `dedupe_key`, fields `character`, `enemy_id`, `length`, `next_enemy_id`, `next_length`) reports only when `AutoSlayerEnabled` is false (unknown counts as not off): `✅ Slayer task done: <length> <enemy>`, `New task: <length> <next>.` (omitted when none). The handler queues the master's id (never a game object) on any thread; `Frame` reads `ActiveMasters` and sends the batch to `SlayerDone`, which works while settling, emits at most one alert for the newest matching entry (collapsing offline progress batches) and uses the last snapshot's action of the same character.

### On the connection

**Proposed.** Each message has an envelope `id` of `m-` and a number that grows for as long as the mod runs.

| From | `type` | Holds | When |
|---|---|---|---|
| mod | `hello` | `session`, `sent_at`, `token` | Always first on a connection |
| mod | `snapshot` | `session`, `sent_at`, `data`: the snapshot, or null when no character is open | The newest one after connecting, then each new one |
| mod | `event` | `session`, `sent_at`, `data`: the alert | An alert keeps its `data.id` each time it is sent; the envelope gets a new `id` |
| bridge | `request` | `method`, `params` | `status.get` is the only method. Its `params` are `{}`, and the mod ignores any it is given. The bridge does not send it ([Status in Discord](#status-in-discord)) |
| mod | `response` | `reply_to`, `ok`, `data` | For `status.get`, `ok` true and the whole newest snapshot, or null. For another method, `ok` false and `{ "error": "unknown_method" }` |

Anything else the mod receives, broken JSON and unknown types included, is ignored, with a log line at most once a minute that does not repeat it. No message can change the game, the settings or the mod.

## Settings file

**Proposed.** `MelvorLink/settings.json` in the user's application data folder (on Windows `%APPDATA%`). It is outside the game's folder, so a mod folder can be shared without the token. The mod reads it when it loads, and writes it only when the player saves ([Saving the file](#saving-the-file)). It is UTF-8, or UTF-16 with a byte order mark, and at most 64 KB.

```json
{
  "address": "ws://127.0.0.1:8790",
  "token": "example-token-not-real",
  "alerts": {
    "settle_seconds": 30,
    "gap_seconds": 30,
    "supply_open_minutes": 30,
    "supply_resolve_minutes": 45,
    "supply_open_quantity": 10,
    "supply_resolve_quantity": 15,
    "rune_resolve_casts": 10,
    "idle_seconds": 10,
    "farming_seconds": 60,
    "wine_open_hours": 12,
    "wine_resolve_hours": 18,
    "ranching_minutes": 5,
    "bank_open_free": 5,
    "bank_resolve_free": 8,
    "off": []
  }
}
```

The numbers in the example are the defaults. All are whole numbers.

| Key in `alerts` | Range |
|---|---|
| `settle_seconds` | 10 to 300 |
| `gap_seconds` | 10 to 3600 |
| `supply_open_minutes`, `supply_resolve_minutes` | 1 to 1440 |
| `supply_open_quantity`, `supply_resolve_quantity`, `rune_resolve_casts` | 0 to 1000000 |
| `idle_seconds` | 2 to 86400 |
| `farming_seconds` | 0 to 86400 |
| `wine_open_hours`, `wine_resolve_hours` | 1 to 8760 |
| `ranching_minutes` | 0 to 1440 |
| `bank_open_free`, `bank_resolve_free` | 0 to 1000 |

- `address` is `wss://`, or `ws://` to this computer only (`localhost`, 127.0.0.0/8 or `[::1]`), because the token would otherwise cross the network in the clear. An address with a user name, password, query or fragment is refused. .NET's normal certificate checks apply.
- The lower limit of 10 for `settle_seconds` and `gap_seconds` is there because snapshots come 5 seconds apart. It removes the value 0, which `Alerts` and `SupplyTimes` treat as "off".
- A resolving limit must be greater than its opening one (supply minutes, supply quantity, wine hours, bank slots). If not, both get their defaults.
- `supply_open_minutes` and `supply_resolve_minutes` govern combat supplies, the `supply` alert on `action.supplies`, and `bonfire`. Its 5-minute arming delay (`SupplyArmTime`) lives in `AlertSettings` only and is not in the settings file. `supply_resolve_quantity` also sets the quantity above which non-combat `food_out` and `bait_out` re-arm on the same skill and target. `farming_seconds` governs both `farming` and `farm_failing`. `wine_open_hours` and `wine_resolve_hours` govern both `wine`/`wine_out` and `feed`/`feed_out`.
- No file: one log line with the path, the default numbers and no connection. No address or no token: no connection, and a line saying which. There is no built-in address or token.
- An unknown key is an error in the log that names it, and the rest still counts. A value of the wrong type or out of range is an error, and that value gets its default. Broken JSON, or a file that cannot be read, is an error, with the defaults and no connection.
- No log line repeats a value from the file.

### Groups of alerts

**Proposed.** `off` in `alerts` lists the groups whose alerts are not wanted; it is empty by default. A value that is not a list is an error and no group is off. An entry that is not a group's name, or that is there twice, is an error that gives its position and never its text, and the other entries count.

| Group | Alerts |
|---|---|
| `death` | `death` |
| `supplies` | `food`, `food_out`, `ammo`, `ammo_out`, `runes`, `runes_out`, `supply`, `bait_out`, `bonfire` |
| `idle` | `idle` |
| `farming` | `farming`, `farm_failing`, `mill` |
| `wine` | `wine`, `wine_out`, `feed`, `feed_out` |
| `ranching` | `ranching` |
| `bank` | `bank`, `bank_full`, `bank_lost` |
| `slayer` | `slayer` |

- An alert of a group that is off is never sent or logged, open or resolved. What `Alerts` tracks goes on, so the other groups behave the same, `farm_failing` included, which waits for a wine that ran out whether or not `wine` is on.
- Switched off while the game runs, each open alert of the group resolves once (`🔕 Alert switched off`). Nothing else is reset.
- Switched on again, an alert opens at the next snapshot when its opening condition holds and its own waiting time has passed. One that is between its opening and its resolving limit does not open. `bank_full` then names the lost items again, so `bank_lost` does not open with it.
- New limits count from the next snapshot, and an open alert stays open until its resolving limit is met.
- The count in `data.id` (`<session>:<name>:<count>`) is one for all alerts. An alert that is held back takes its number too, so a group that is off from the start changes no other group's ids. Switching while the game runs can move the later numbers: each `switched off` takes one, and so does an alert that opens again.

### Saving the file

**Agreed** (the owner, 2026-12-31): there is a settings window in the game, and it may write the mod's own settings file. The game, its saves and its settings stay read-only. The window itself comes with the next change.

**Proposed.** How `mod/Core` writes it:

- A save holds only what the player changed, out of `address`, `token`, `off`, `supply_open_minutes`, `idle_seconds`, `farming_seconds`, `wine_open_hours`, `ranching_minutes` and `bank_open_free`. The file is read again, only those keys change, and every other key and value stays, unknown ones included. The folder and the file are made when they are missing.
- The checks are those of reading. Spaces and line breaks around the address and the token are taken off. A token that is saved must also be what the bridge takes: 32 to 1024 ASCII letters, digits and `-._~+/=`, and not the made-up one of the examples. Reading does not check this.
- When `supply_open_minutes`, `wine_open_hours` or `bank_open_free` reaches its resolving limit, that one is raised to one and a half times the opening one, rounded up (at least one more), within its range. An opening limit that leaves no room is refused.
- Nothing is written over a file that cannot be read, is over 64 KB, is not valid JSON or one object, or has a key twice at any depth (reading takes the last value), nor when `alerts` is there, is no object and must change. A file that is empty or only white space counts as `{}`.
- A settings file that is a link is refused, a dangling one too: a move would replace the link and leave the old token where nothing reads it.
- It writes UTF-8 without a byte order mark, indented, at most 64 KB, and only after reading the new bytes as a reader would and finding each change in force. The bytes go to `settings.json.<32 hex digits>.tmp` in the same folder, are flushed to the disk and moved over the old file. A failure leaves the old file whole and removes the new one. A save first removes files of exactly that name form that an earlier, crashed save left. Where Unix modes exist, the file and a new folder are for their owner only.
- A second save while one runs is refused at once. A save gives back the settings now in force, or a reason for the window, which holds no token and no address.

Tried with made-up data on 2027-01-01 (New Zealand time), on Linux, with the .NET SDK 10.0.116 in the review of the plan's approval and 10.0.405 in the plan review: `JsonNode` throws for a key twice at the top but writes a nested one back as it is; `AllowDuplicateProperties = false` refuses it at any depth; half a surrogate pair parses and then fails the write; a move over a link replaces the link; the moved file has the new file's mode.

## Connection

**Proposed.**

- One task owns all sends and one read is always pending. Nothing of it touches the game; its log lines wait for the next `Frame`.
- After connecting: `hello`, the newest snapshot, the open alerts that are not already waiting, then what waits.
- Only the newest snapshot waits. Alerts wait in order, at most 256, the oldest dropped first; a newer one with the same `dedupe_key` replaces a waiting one. An alert leaves only once its send has finished. At most 16 requests wait, and those of an old connection are forgotten.
- Connecting and each send get 10 seconds. The keep-alive interval and timeout are both 15 seconds, so a silent bridge is noticed.
- The first attempt has no pause. Before each later one the limit goes 8, 16, 32 and 60 seconds, and the pause is random between half of it and all of it. The limit goes back to 8 only after a connection has lasted 60 seconds. The longest pause is 60 seconds, so the bridge's 2 minutes before `/status` calls a game closed, and its 5 minutes before "has stopped", still hold.
- So the first pause is spread over 4 to 8 seconds, whatever ended the connection, except a refused token. A stopping bridge closes every mod's connection at the same moment, and only 16 connections may be without a good `hello`. With a first pause of always exactly 2 seconds, 16 connections all came back 2.0 seconds after a restart (tried on 2026-12-30, taken from the text of this change's task); the bridge took them all, but with more players or with strangers in those places some would be turned away.
- A close with status 1001 means that the bridge is stopping. It is logged as `The bridge is restarting. Next attempt in N seconds.` and has the usual pause. Every other close keeps its line. **Assumed**, not yet seen in the game: the tunnel passes the 1001 on. If it does not, the log gives another reason and the mod reconnects all the same.
- A close with status 1008 means the bridge refused the token; the limit is then 60 seconds. The bridge should keep reading until that close has finished: a dropped TCP connection can lose it.
- A received message over 64 KB closes the connection.
- The mod does no closing handshake: it aborts the socket, and the bridge should treat that as normal.
- The mod follows no redirect, uses no proxy for `ws://`, and sends the fixed `User-Agent` `melvor-link` and no `Origin`.
- While it keeps failing for the same reason, it logs at most once every 10 minutes.
- The address and the token can be changed while the mod runs, or given for the first time when it loaded without them. The present connection ends, there is no pause, the pauses and the log limit start afresh, and what waits, open alerts included, goes to the new address. The two always change together, and the old token is not sent again. The same ones again change nothing. Without one of them there is no connection.
- The connection takes only an address that the settings file would take, whoever gives it: `ws://` carries the token in the clear.
- Its state can be read on any thread: not set up, connecting, connected and since when, refused token, or not connected with the reason as in the log (`the bridge is restarting` for 1001), the last two with the time of the next attempt. It is connected only once the connection has lasted 3 seconds after `hello`, because a refused token closes it just after `hello`.
- Neither a change nor reading the state blocks the caller, which is the game's main thread.

Accepted limits:

- There is no acknowledgement, so an alert sent just as the connection breaks can be lost. An open one is repeated after reconnecting; a death or a "resolved" is not.
- The bridge can get the same `data.id` twice, or a "resolved" for an alert it never saw open.
- While the bridge refuses the token, each attempt still sends what waits, so deaths and "resolved" alerts from that time are lost. Open ones are repeated.
- "Connected" means only that a WebSocket has stayed open for 3 seconds after `hello`. The bridge confirms nothing, so a mistyped `wss://` address of another server gets the token and can read as connected.
- A `hello` whose send had begun when the settings changed can still reach the old address, never the new one.
- A death that already waits is still sent after `death` is switched off.
- A save puts the whole file in force, as a restart would, so an address or a token edited by hand since the game started is used from then on too.
- Another program that changes the file between a save's read and its move loses its change.
- A crash in the middle of a save can leave the new file behind until the next save. Permissions set by hand on the old file are not carried over.

## The bridge

**Proposed.** One program on a server, behind a Cloudflare Tunnel. It listens on loopback, so anyone on the internet can open a connection to it. It only keeps what it has in memory and writes no file.

### Settings

From the environment only. A missing or wrong value stops the start, with an error that names the variable and never its value.

| Variable | What it is |
|---|---|
| `MELVOR_BRIDGE_TOKEN` | Required. The token of the owner's mod |
| `MELVOR_BRIDGE_NOTIFY_TOKEN` | Required. The bridge's sender token for `ninja-notify` |
| `MELVOR_BRIDGE_NOTIFY_URL` | Required, such as `http://127.0.0.1:8490/v1/events`. Only `http://` to a loopback IP address, so no token crosses a network and the bridge needs no TLS library |
| `MELVOR_BRIDGE_LISTEN` | Default `127.0.0.1:8790`. Loopback only |
| `MELVOR_BRIDGE_GONE_SECONDS` | Default 300, from 120 to 86400. The mod can pause 60 seconds between attempts |
| `MELVOR_BRIDGE_PLAYERS` | Optional. The other players' names, such as `alice,bob`: at most 15, with commas and no spaces. A name is 1 to 16 lower-case letters and digits, starts with a letter, is not `owner` and appears once |
| `MELVOR_BRIDGE_PLAYER_<NAME>_TOKEN` | Required for each listed name, with the name in capitals. That player's token |
| `MELVOR_BRIDGE_DISCORD_PUBLIC_KEY` | Optional. The Discord application's public key, 64 hex characters. A value that is not an Ed25519 key, or is a weak one, is refused. Not a secret. It turns `/discord` on |
| `MELVOR_BRIDGE_DISCORD_OWNER` | The owner's Discord user id. Required with the public key, refused without it |
| `MELVOR_BRIDGE_PLAYER_<NAME>_DISCORD` | The same for each listed name |
| `MELVOR_BRIDGE_CARD_TOKEN` | Optional. The token of the program that asks for the card. It turns [the card](#the-card) on |
| `MELVOR_BRIDGE_CARD_LISTEN` | Default `127.0.0.1:8791`. Loopback only, not the address of `MELVOR_BRIDGE_LISTEN`, and refused without the card's token |

A Discord user id is 1 to 20 digits, a number above 0 that fits 64 bits, with no leading zero. No two players have the same one. None of the ids is a secret. The `_DISCORD` line of a name that is not listed is not read.

A token is 32 to 1024 letters, digits and `-._~+/=`, and not the made-up one of the examples. All tokens differ, the one for `ninja-notify` and the card's included. The token line of a name that is not listed is not read.

### Players

The owner is the player of `MELVOR_BRIDGE_TOKEN`, named `owner`. The others are those of `MELVOR_BRIDGE_PLAYERS`.

- **Agreed:** other players' alerts go nowhere for now. Only the owner's reach `ninja-notify`.
- **Proposed:** the token in `hello` decides whose connection it is. The message and the mod are as for one player. The token is compared with every player's in constant time, without stopping at a match. A token of another length is answered early.
- **Proposed:** each player has their own state, current connection and newest snapshot. A good `hello` replaces only the same player's older connection, and nothing a connection sends reads or changes anything of another player's.
- **Proposed:** of another player only the newest snapshot, when a fresh one last came, and what is kept for a closed game ([Status in Discord](#status-in-discord)) are kept. Their `event` messages are dropped without a log line. Nothing of theirs enters the queue: no alert, no `game.gone` and no resolving.
- **Proposed:** the limits before `hello` are shared by all players. The log lines about a player's connection and messages start with the player's name.

What is said below under "What it sends to the hub" and "The same alert, and a game that goes" is about the owner's mod only, except what fresh means.

### Connections

- The WebSocket is at `/`. `GET /healthz` answers JSON, `{"ok":true,"version":"0.5.0"}`, with the bridge's version. With the Discord settings there is also `POST /discord` ([Status in Discord](#status-in-discord)), the only thing on this listener that shows anything of a snapshot over HTTP, and only in an answer to a request that Discord signed. There is no other route on it. [The card](#the-card) has a listener of its own.
- An `Origin` header gets 403. 16 connections may be without a good `hello`; the next gets 503.
- The HTTP part has 10 seconds, at most 16 KB of headers and no keep-alive, and at most 64 connections are in it. More wait in the system's queue.
- The `hello` (`v` 1, text, at most 4 KB) must come within 10 seconds of the upgrade. Anything else, or too slow, is closed with 1002; a wrong token with 1008; a replaced mod of the same player with 1000; a player with too many connections with 1013; a stopping bridge with 1001. After a close the bridge reads and drops for at most 5 seconds.
- At most 4 connections of one player, the owner included, are alive after a good `hello`: the current one and those still being closed. A good `hello` of a player who has 4 is closed with 1013. It does not become current and changes nothing, and it keeps its place among the 16 until it has closed. The mod tries again after its usual pause.
- A message or frame over 64 KB ends the connection. At most 64 KB waits to be written.
- The bridge answers pings, sends one every 20 seconds and ends a connection on which nothing has arrived for 60.
- After `hello`, what it cannot use is ignored, with a log line at most once a minute for each player that repeats nothing of it. It sends no `request`.

### Status in Discord

**Proposed.** A player types `/status` in Discord and sees what their own character is doing, never anyone else's.

- Discord sends the command to the bridge as an HTTPS request, `POST /discord`, through the tunnel the mod uses. The bridge keeps no connection to Discord and calls nothing there. So it holds no bot token, needs no TLS library, and the unit's loopback-only rule stays.
- The bridge answers from the last snapshot it has of that player and never asks the mod. The mod's answer to `status.get` is the snapshot it has already sent, so asking would only add waiting. `status.get` stays in the mod and the contract, unused.
- The application has one command, so the command's name is not looked at and can be changed in Discord without a release. No option or other part of the request chooses a player: only the user id does.

Read in Discord's documentation on 2026-12-30, not tried against Discord: each request has `X-Signature-Ed25519` (hex) and `X-Signature-Timestamp`, and the signature covers the timestamp's bytes and then the raw body; a bad one must get 401, and Discord sends bad ones on purpose and removes an address that accepts them; `type` 1 is a ping, answered `{"type":1}` as JSON; `type` 2 is a command, answered within 3 seconds in the response to the same request, as `{"type":4,"data":{...}}`; the user is `member.user.id` in a server and `user.id` in a direct message. Read there on 2026-12-31: `embeds` and the flag 64, which shows an answer to the asker alone, in the answer to a command; `integration_types` and `contexts` on a command; a bot token or a client credentials token registers one.

The request, in this order:

1. A body over 32 KB gets 413. The 10 seconds of the HTTP part cover reading it.
2. The signature is checked over the raw bytes with `verify_strict`, before anything of the body is parsed. A header that is missing, given twice or malformed, or a signature that does not fit, gets 401 with an empty body.
3. A ping gets its answer. For a command the user id picks the player: `member.user` when there is a `member`, else `user`. A user who is no player gets "You are not set up to use this command.", which says nothing of any game or player. Broken JSON, another type or a command without a user gets 400.

Every answer to a command has `flags` 64, `allowed_mentions` `{"parse":[]}` and one embed. An embed, because ten skills with escaped names can pass the 2,000 characters of plain text; an embed's description takes 4,096. The sentence for a user who is no player is a plain `description` and nothing else.

The route takes none of the 16 places for a `hello` and changes nothing. Nothing of a body is kept or logged: it holds an interaction token, a secret for 15 minutes, and the user's id and name. At most once a minute each: "Answered a status request.", "Refused a status request from someone unknown." and "Refused a request to /discord with a wrong signature.". Another method gets 405. Without the Discord settings the path gets 404.

#### The layout

**Agreed** (the owner, 2026-12-31). The embed has no fields, which are laid out differently on a phone. A skill and a fight:

```
NinjaGoldfinch                                    author
🏹 Hunting: Wild Wolf                             title
**Level 81** ▰▰▰▰▰▰▰▱▱▱ 75%                        description
Level 82 <t:…:R>. 25,455 XP an hour
🔁 312 actions an hour
🪙 14,250 gold an hour

🪤 Reinforced Snare: 637 left, runs out <t:…:R>
🌱 Farm: 17 growing, 9 empty, next ready <t:…:R>
🎒 Bank: 221 of 2,305
```

```
⚔️ Fighting: Black Knight                         title
❤️ Health: 310 of 420                             description
☠️ 48 kills an hour
🪙 -1,200 gold an hour

**Magic 72** ▰▰▰▰▱▱▱▱▱▱ 41%
Level 73 <t:…:R>. 18,200 XP an hour
**Hitpoints 70** ▰▰▰▰▰▰▱▱▱▱ 66%
Level 71 <t:…:R>. 6,060 XP an hour

**Runs out first**
⚠️ Fire Rune: 1,150 left, <t:…:R>
🍖 Cooked Trout: 212 left, <t:…:R>
🔮 Air Rune: 9,400 left, <t:…:R>
🙏 Prayer Points: 5,300 left, <t:…:R>

🌱 Farm: **4 ready**, 13 growing
🎒 Bank: 221 of 2,305
```

- `author.name` is the character. `footer.text` is `Last updated` (**Agreed**, the owner, 2026-12-31), and `timestamp` is the wall-clock time of the last fresh snapshot (the start's plus the bridge's clock), which Discord shows in the reader's time zone. Both are left out when there was none, or when the time is past the year 9999.
- Title: an emoji, the skill, a colon and the target. The skill is the `name` of the entry in `action.skills` whose `id` is `action.skill_id`, else the id's part after the colon; `MelvorBase:Combat` is always `Fighting`. Without a target only the skill, without a skill only the target. With `action` null: `⏸️ Nothing is running`.
- The emoji is found by `skill_id`, all with the prefix `MelvorBase:`: Combat ⚔️, Hunting 🏹, Woodcutting 🪓, Fishing 🎣, Firemaking 🔥, Cooking 🍳, Mining ⛏️, Smithing 🔨, Thieving 🦹, Fletching 🪶, Crafting 🧵, Runecrafting 🔮, Herblore 🧪, Agility 🏃, Astrology ✨, Beastcrafting 🐾. Any other gets 🎮. The ids other than `MelvorBase:Combat`, and a currency in a fight being Prayer Points (🙏), come from the owner's task text and were neither read in the game's code nor seen in the game.
- Skills: at most 10, in the order given, then how many more. With one skill in the list and its id equal to `skill_id`, the line starts `**Level 81**`, else `**<name> <level>**`. The bar has 10 cells, as many full as there are whole tens in the percent, which is rounded down. **Agreed** (the owner, 2026-12-31): the second line has when the next level comes and then the rate, `Level 82 <t:…:R>. 20,971 XP an hour`. With only one of the two it has only that one, without the full stop, and it is left out when it has neither. At the level cap there is no bar and no next level, only the rate.
- **Agreed** (the owner, 2026-12-31): `🔁 312 actions an hour` from `action.actions_per_hour` and below it `🪙 14,250 gold an hour` from `action.gold_per_hour`, both whole numbers or null. Outside a fight they come directly below the skills. In a fight (`combat` is an object) the first says `☠️ 48 kills an hour` (the skull with U+FE0F) and they come directly below the health line. One is `1 action an hour` or `1 kill an hour`. Gold can be below 0: `🪙 -1,200 gold an hour`. A value that is null, missing, 0 or no whole number has no line, and neither has a number of actions below 0 or a number over the limit below, for gold with either sign.
- Supplies: `action.supplies`, and in a fight (`combat` is not null) food, ammo and every rune of the spell. Soonest first, those without a time last and shown without one. An id is shown once, at its soonest. At most 6, then `and N more`. The heading `**Runs out first**` stands only in a fight, and outside one the lines say `runs out`. A supply shows its `name`, else the id's part after the colon.
- A supply's emoji: food 🍖, ammo 🏹, runes 🔮; from `action.supplies` 🪤 while hunting (every entry), 🙏 for a currency in a fight, 🪙 for another currency, 📦 for the rest. ⚠️ takes its place when none is left or it runs out within 30 minutes of the bridge's clock. That compares the PC's time with the server's.
- Farm: `ready` in bold, `growing` and `empty`, each only when above 0, then the next ready one; no line when there is nothing to say. A plot giving its bonus is in none of them. Ranching: `🐄 Ranch: needs attention`, only then. Bank: used of the maximum, with ⚠️ in place of 🎒 when 5 or fewer slots are free.
- In a fight, health (rounded down), the skills, the supplies, and farm, ranch and bank are parts of their own. Outside one the supplies stand with farm, ranch and bank. An empty line stands between parts and never at the start, at the end or twice in a row.
- Colour: grey (0x80848E) when the game is closed or there is no news, or nothing has come since the start; else orange (0xF0A020) when any ⚠️ is shown; else green (0x3BA55D), also with no character open.
- A snapshot of which no author, title or description can be made gets the description "The game sent nothing that can be shown.".

No news and a closed game:

- Connected, but the last fresh snapshot is over 30 seconds old, or not connected for up to 2 minutes: the layout above in grey, with "No news from the game for …. This is the last it sent." as its first part. No supply gets ⚠️; a nearly full bank still does.
- No connection, and the last snapshot null or no fresh one for over 2 minutes: the title `💤 The game is closed`, then `Last seen <t:…:R>` and `Last activity: Hunting, Wild Wolf, level 81`. The 2 minutes count from the last fresh snapshot, and are there because the mod pauses up to 60 seconds between attempts. The bridge cannot tell a closed game from a PC without internet.
- Connected and the snapshot null: the title `💤 No character is open`, with the same two lines.
- Nothing since the bridge started: "Nothing has come from the game since the bridge started.", with no author, title or footer.
- For these each player's newest state keeps, from the last snapshot that was not null, only when a fresh one came, the character, and the skill, target and level as they are shown (or `nothing running`), cleaned and cut before they are kept. They are kept without backslashes, because the bridge's own events use them too ([The same alert, and a game that goes](#the-same-alert-and-a-game-that-goes)), and `/status` escapes the activity when it shows it. A null snapshot does not remove them. The level is that of the entry whose id is `skill_id`, and is left out without one. It stays in memory, and a player's is never shown to another.

Rules:

- A time in the text is shown as `<t:SECONDS:R>`, which each viewer's app counts down itself. The mod's times have an offset: the local part is read with `humantime` as if it were `Z`, and the offset is taken off. A time that cannot be read is left out.
- Age is by the bridge's clock, since the last fresh snapshot arrived, so the old one a mod sends again after reconnecting does not start it again.
- Ids are compared and, where shown, shown without the part up to the colon.
- Text of the snapshot is untrusted. Line breaks, control characters and the characters that turn the direction of text are taken out, and it is cut to 50 characters. Every ASCII punctuation character but the apostrophe and the comma gets a backslash, except in `author.name`.
- A value that is missing, of the wrong type, below 0 (gold an hour aside) or over 999,999,999,999,999 leaves out its part, and so does a next level that would pass that limit. It can never cause a panic.
- The description is at most 4,096 UTF-16 units, with whole lines left out from the end.

Read in discord/discord-api-docs on 2026-12-31: an embed takes 256 characters in `title`, 4,096 in `description`, 2,048 in `footer.text`, 256 in `author.name` and 6,000 in all of them together; leading and trailing whitespace is trimmed and not counted; `timestamp` is an ISO 8601 time.

Assumed, not read: which unit a "character" of those limits is (the bridge counts UTF-16 units), that the author's name shows no formatting, that a title shows no backslash before an escaped character, that Discord shows none before any escaped character elsewhere, and that somebody who has embeds turned off, or lacks a permission for them in a server, may see an empty answer.

### The card

**Proposed.** A second program on the same server, [the bot](#the-bot), keeps one message in a channel up to date with the owner's status. The bridge gives it the finished embed, so the layout stays in one place, `bridge/src/status.rs`.

The card is on when `MELVOR_BRIDGE_CARD_TOKEN` is set. `GET /card` with `Authorization: Bearer <token>`, on the listener of `MELVOR_BRIDGE_CARD_LISTEN`, is answered:

| Status | When |
|---|---|
| 200 | JSON: the embed that `/status` would put in `embeds` for the owner at that moment |
| 204 | No snapshot has come from the owner's mod since the bridge started. The program leaves its card as it is, so a restart does not wipe it |
| 401 | The header is missing, given twice or wrong. It is `Bearer `, written so, and the token, compared in constant time. Empty body |
| 403 | The request has an `Origin`. Empty body |
| 405 | Another method, `HEAD` included. Empty body |

- **Proposed:** the reading of 204. A null snapshot is something from the game: a mod that comes back after a restart with no character open gives 200 with "No character is open", as `/status` does.
- **Proposed:** the answer is the bare embed. `allowed_mentions` and the flag that shows an answer to the asker alone belong to what `/status` wraps around it (`discord::reply`) and are not in it. So the program that posts the card must set `allowed_mentions` to none itself, and everybody in the card's channel sees it, unlike an answer to `/status`.
- It is only ever the owner's card. Nothing of a request chooses a player.
- The listener has its own limits: 4 connections at a time (more wait in the system's queue), 10 seconds for each, no keep-alive, at most 16 KB of headers, and no body is read. It takes none of the places of the first listener, and a fault in one listener's accept does not stop the other.
- It has no other route: `/healthz`, `/discord` and the WebSocket are 404 there.
- At most once a minute: "A request for the card had a wrong token.". A good request has no line. With the card on, the start logs "The card is on <address>.". An address that cannot be bound fails the start with a line that names the variable.
- On stopping, both listeners refuse new connections at once, and open requests for the card are not waited for.

It is a listener of its own, and not a route, because:

- The Cloudflare Tunnel passes the internet to the first listener, so on that one `/card` is 404. The tunnel must never be pointed at the card's address. Its configuration is outside this repository, so checking it is the owner's.
- The program has to call Discord and holds a bot token. The bridge calls nothing outside the server and holds no bot token, and it stays so.

### The bot

**Proposed.** `melvor-bot` asks the bridge for [the card](#the-card) and keeps one message in one channel equal to it. It is a client of Discord's HTTP API only: no gateway, no command and no reading of messages. So Discord shows it as offline, which is accepted.

Settings, from the environment only, with the bridge's rules; an error names the variable and never its value:

| Variable | What it is |
|---|---|
| `MELVOR_BOT_DISCORD_TOKEN` | Required. The bot token, a secret, with the rule of the bridge's tokens |
| `MELVOR_BOT_CHANNEL` | Required. The channel's id: 1 to 20 digits, above 0, fits 64 bits, no leading zero |
| `MELVOR_BOT_CARD_URL` | Required. `http://`, a loopback IP address, a port and a path, as `http://127.0.0.1:8791/card` |
| `MELVOR_BOT_CARD_TOKEN` | Required. The same as `MELVOR_BRIDGE_CARD_TOKEN`, and not the bot token |
| `MELVOR_BOT_LISTEN` | Default `127.0.0.1:8792`. Loopback only |
| `STATE_DIRECTORY` | Required, set by systemd. One absolute path |

The card:

- The bridge is asked every 5 seconds, with 5 seconds for each request. A 204, an error or no answer leaves the card as it is. The card shows when it was last updated, so an old one can be told.
- What the bridge gives is checked: at most 16 KB, a JSON object that is not empty, and only `author` (its `name`), `title`, `description`, `color` (0 to 0xFFFFFF), `footer` (its `text`) and `timestamp`, each of the right type. What goes to Discord is built from the checked card, never from the bytes.
- An edit goes out when the card differs from the last one Discord took: at once for another title or colour, but never within 5 seconds of the last edit, else at most once every 60 seconds. An equal card is never sent, so a closed game causes no edits. A connected game with no news has a text that says how long, so it can cause an edit about once a minute.
- One request to Discord at a time, always with the newest card. Nothing queues. At least 1 second passes between an answer and the next request, whatever else is decided.
- Every message has only `embeds` with the one embed, and `allowed_mentions` `{"parse":[]}`. A new one also has a random `nonce` of 24 hex characters and `enforce_nonce`. The same nonce is used until the message's id is known. Without a random number no message is made.

The message's id:

- It is kept with the channel's id in `message.json` in `STATE_DIRECTORY`, written to a temporary file, synced and renamed. A file that is missing, broken, over 1 KB or for another channel means that a new message is made. If the folder cannot be written, or something that is not a readable regular file is in that place, the program does not start: it would otherwise post a new message at every start. If a later save fails, the id is used from memory and the save tried again every 60 seconds.
- An id from Discord or from the file has the channel's rule, so nothing else gets into a path.
- At most one new message every 10 minutes, counted from the last one made in this run.

Answers, for each request. Lines for the same fault (what was tried and the status) come at most every 10 minutes, and no line holds a token, the card, a text of Discord's or an error's text.

| Answer | What follows |
|---|---|
| 404 with code 10008 to an edit | A new message is made |
| 401, 403, any other 404 | The next attempt after 10 minutes |
| 429 | After `Retry-After`, at least 1 second and at most 1 hour. Without one that is digits with an optional decimal part: 60 seconds |
| Another 4xx | That card is dropped, and the next different one tried after 60 seconds at the earliest |
| 5xx, 3xx, a timeout, a lost connection | After 5, 10, 20, 40 and then every 60 seconds. What the message shows is then not known, so the newest card goes out even if it equals the last one taken |
| A 2xx to a new message without a usable id | The next attempt after 10 minutes. After the second in one run, no further message until a restart |

A new message whose outcome is not known (sent, and a 5xx, a broken answer or none) is tried with the same nonce on those pauses for 2 minutes, then at most once every 10 minutes, and after six of those at most once an hour, until Discord gives a definite answer. A request that never left (the name lookup, the connection or the TLS handshake failed) does not count. A repeated nonce gives back the first message with its first card, so when the card has changed since, an edit follows.

The connection and the program:

- `discord.com` and `/api/v10` are fixed in the code. HTTPS with the normal certificate checks against the roots of the `webpki-roots` crate, no redirect followed, no proxy, 10 seconds for each request, at most 64 KB of an answer. The `User-Agent` is `DiscordBot (https://github.com/NinjaGoldfinch/melvor-link, <version>)`.
- `GET /healthz` answers as the bridge's does, from the start on, and depends on neither Discord nor the bridge: a deploy would otherwise be rolled back whenever Discord is down.
- SIGTERM ends it within 5 seconds. A request under way may finish.
- The settings, `Log` and the HTTP limits are written again in small form. A shared crate would have meant changing the bridge, and depending on the bridge would bring its whole tree.

Read in Discord's documentation on 2026-12-31, not tried against Discord: `POST /channels/{channel}/messages` makes a message and `PATCH /channels/{channel}/messages/{message}` edits one of the bot's own, and both answer with it; with a `nonce` of at most 25 characters and `enforce_nonce`, a second POST with the same nonce within a few minutes gives back the first message and makes none; a `User-Agent` of the form `DiscordBot (<url>, <version>)` is required; a 429 comes with `Retry-After` in seconds, and rate limits must not be written into a program; more than 10,000 answers of 401, 403 or 429 within 10 minutes block the server's IP address.

Assumed, not read: that a deleted message is answered with 404 and code 10008 (taken from the text of the bot's task), that `nonce` behaves as described for as long as the retries above need, that an answer's head stays under 8 KB and its body under 64 KB, and that `Retry-After` is digits with an optional decimal part.

Accepted limits of the bot:

- Discord knows a nonce for a few minutes only. If the answers to a new message stay lost for longer, or the program is killed between the POST and keeping the id, a second message can be made.
- A program that fails at every start, between a POST and keeping its id, posts a message at each start. The bot's unit waits 60 seconds between starts, and longer each time up to an hour over six restarts (`RestartSec`, `RestartSteps`, `RestartMaxDelaySec`), so about 30 messages in the first day and then 24 a day. 60 seconds alone would allow 1,440. It has no `StartLimit*`: a refused `systemctl restart` ends `ninja-deploy`'s `activate` at once, with `current` on the new release and nothing put back (read in `ninja-actions` at 9d6ce2f). Read in systemd.service(5): the two keys came with systemd 254, an older one ignores them with a warning, and a successful restart does not reset the count. Tried on 2026-12-31: `systemd-analyze verify` of systemd 255 takes them. Not tried: whether a restart by hand resets the count, and the server's version.
- A program on the server that listens on the card's port while the bridge is down gets the card's token, and can make the bot post a made-up card in a channel that everybody in it sees, within the six keys and with no mention.
- The trusted roots are those of the `webpki-roots` version in the build. If Discord moves to a newer root, the bot cannot connect until the crate is raised and the bot released.
- Discord's block is for the server's IP address, and would stop the hub's messages too (read in `ninja-notify`'s architecture document: the hub sends to Discord from the same server). The pauses, the bound on new messages and the 1 second between requests keep the bot far from it.
- The card is seen by everybody in the channel, unlike an answer to `/status`. The bot token and the card's token are both in this program's memory, and it reaches the internet.

### What it sends to the hub

For each alert it builds a new event with `v`, `id`, `service`, `kind`, `severity`, `state`, `dedupe_key`, `title`, `body`, `fields` and `occurred_at`, leaving nulls out. An open one with a `dedupe_key` gets `expires_in_seconds` 7200 ([Renewing open alerts](#renewing-open-alerts)); `game.gone` gets 604800. An alert is dropped when the event made from it has more than 25 entries in `fields` or takes more than 4096 bytes as JSON, when a required key is missing or of the wrong type, `service` is not `melvor-idle-2`, `id` or `dedupe_key` is over 200 characters, `dedupe_key` does not start with `melvor-idle-2:` or is `melvor-idle-2:game`, or `fields` holds a list or an object.

`body` is copied, unchanged, when it is a string that is not blank and has at most 600 characters. Anything else leaves out only the `body`. An event with a `body` goes out with empty `fields`, because the text already says it all; one without goes out with its `fields`. A renewal has the same `body`. The limits of 25 entries and 4096 bytes count the event with its `fields` and without the `body`, so a `body` never loses an alert. When the event with its `body` would take more than 4096 bytes, which JSON escapes can cause, it goes out without the `body` and with its `fields`. No log line shows a `body`.

- One event at a time, in order. 256 may wait; a newer one with the same `dedupe_key` replaces a waiting one, and past 256 the oldest is dropped.
- Each attempt has a connection of its own, follows no redirect and uses no proxy. Only the status and `Retry-After` of the answer are read. The limit was to be 4 KB of the answer, but the smallest read buffer of hyper is 8 KB, so up to that can reach memory.
- 10 seconds for each attempt. 202 is done. 400 and 413 are dropped. Anything else is tried again with the same id, after 2, 4, 8 and so on to 60 seconds; 429 uses `Retry-After`, up to 60; 401 and 403 wait 60.
- A log line shows `kind` only when it has the shape of one (words joined by dots, at most 40 characters).

Read in `ninja-notify`'s code (commit 5bbcad2), not assumed:

- It refuses null in `state`, `dedupe_key` and the values of `fields`. It answers 202 with `duplicate` true for a `service` and `id` it has, and drops that event whole.
- It takes `occurred_at` as `2026-12-29T01:25:00.000Z`, and an empty `fields`.
- `id`, `title` and `dedupe_key` are 1 to 200 characters; `kind` at most 100; at most 25 fields, each a string, a number or a boolean; a field whose name ends in `_at` holds an RFC 3339 time. It ignores top-level keys it does not know. Copying only the listed keys keeps `quote`, `url` and `needs_action` out.
- `body` is optional, a string of at most 4,000 characters. Discord shows it as the message's text, above the `fields`. ntfy shows it as the message; without it the phone gets only `<service> · <kind>`. `fields` never reach the phone.
- For Discord the hub itself escapes everything in `title` and `body` that could be formatting, a link, a mention or a time, and keeps line breaks. So the bridge puts no backslash and no `<t:...>` in them.
- It checks in this order: size (413), token (401), rate (429), contract (400), service (403). The rate is a burst of 120, then 2 a second.
- An incident is one `service` and `dedupe_key`. An id it has seen changes nothing, not even the expiry. A `resolved` with nothing open is stored; it pushes nothing to ntfy or to a Discord route of mode `incident` or `ticket`, but a route of mode `post` posts it.
- An open event with a new id and the `dedupe_key` of an open incident moves the expiry. It posts and pushes nothing where that incident already has its message, on an ntfy route or a Discord route of mode `incident` or `ticket`. An open event whose incident has expired or was resolved opens a new incident, with a new message.

Read in `ninja-notify`'s code (commit 5bbcad2: `incidents.rs`, `outbox.rs`, `contract.rs`) and tried against that code by the reviewer of the renewal's plan, on 2026-12-31:

- The expiry counts from the moment the hub receives an event; `occurred_at` plays no part. Tried: nine renewals 20 minutes apart, each with the first event's `occurred_at`, each moved the expiry to 2 hours after itself, and the incident closed exactly 2 hours after the last one.
- A renewal sets the expiry anew also for an incident that was opened with 604800. So the first renewal after the deploy shortens an alert from before it to 2 hours.
- An id the hub has seen changes nothing, also after its incident has closed. The next renewal then opens a new incident with a new message.
- A renewal posts nothing on ntfy or on a Discord route of mode `incident` or `ticket` only where the incident's first message there was sent or still waits. Where it failed for good, was held by a silence or by the hourly limit, or was found to be gone, the renewal posts the alert there. Tried for each of the three.
- On a route of mode `post` or `thread` every renewal is posted, and `thread` also edits its first message. On a route of mode `board` it causes one edit of the board and no new message.
- The hub stores each renewal as an event and keeps it for `keep_events_days`, 90 in the hub's example: 72 a day for each alert that stays open.
- An acknowledgement stays through a renewal. The hub has no command that closes an incident.
- An event with more than 25 entries in `fields` is answered with 400 (`FIELDS_MAX`).

### Renewing open alerts

**Proposed.** The open alerts are in the bridge's memory only, so a restart can forget one. `ninja-notify` keeps them in a database and closes one that is not sent again within its `expires_in_seconds`. So the bridge keeps no copy on disk: the time is short, and an open alert is renewed.

- An open alert of the owner's goes out with `expires_in_seconds` 7200 (2 hours).
- When 20 minutes have passed since the bridge last passed it on and it is still open, the one-second tick passes it on again: the same event with a new id of the bridge's, and every other value unchanged, `occurred_at` included. So its title and `fields`, such as a quantity left, are those of the time it opened or got worse. A repeat of the mod's that is not passed on does not count.
- At most one renewal for each tick, the one passed on longest ago first.
- Every alert with a `dedupe_key` is renewed, whatever its `kind`. Only an older mod still sends a worse alert with the same key, which is renewed with its newest event. One that was resolved, by the mod or by the bridge, is not renewed.
- `game.gone` keeps 604800 and is not renewed: the game can stay closed for days. Another player's alert never reaches the hub.
- A renewal's id does not count as one of the mod's: the mod's own id still decides whether an alert was taken before.
- A renewal goes through the same queue, and the log says `Renewed <kind>.`.

### What a restart does

**Proposed.**

- On SIGTERM the bridge refuses new connections, those for the card included, closes each mod's with 1001, and has 5 seconds to send what waits (read in `bridge/src/server.rs`).
- Tried on 2026-12-30 (taken from the text of the renewal's task) with the mod's real connection code and the real bridge on one computer: the bridge ended within 10 ms, the mod saw the close, came back after its pause and sent its open alerts again with the same ids. An alert that was resolved while the bridge was down arrived afterwards.
- Tried on 2026-12-30 with 50 ms of delay each way (taken from the text of the renewal's task): what the mod sent in about the last 0.1 seconds before the close was lost.
- `/status` has nothing to show until the mod is back, and the last activity it keeps for a closed game is gone too. With the game closed it then answers that nothing has come since the bridge started (read in `bridge/src/status.rs`). The card is answered with 204 until the owner's first snapshot, so the program that posts it keeps what it has.

### The same alert, and a game that goes

- The last 1024 ids from the mod are remembered, and those of the open alerts (at most 256); none is passed on twice. A `resolved` never seen open is passed on.
- The ids the bridge makes are `bridge-<start in ms>:<number>`.
- A snapshot is fresh when its `taken_at` differs from the one before. Times are the bridge's clock.
- `game.gone` (`info`, key `melvor-idle-2:game`) opens when the last snapshot was not null and no fresh one has come for the set time. The next fresh or null snapshot resolves it, and the first snapshot after a start sends that `resolved` too. Only a snapshot resolves it.
- After the set time with no connection, each open alert is resolved with the title "💤 The game is gone". 30 seconds after a `hello`, each alert that was open before and was not sent again is resolved with "✅ No longer reported". An alert the bridge resolved and the mod then sends again goes out open with a new id.
- The events the bridge makes have empty `fields` and these titles and texts:

| Event | Title | `body` |
|---|---|---|
| `game.gone` opens | `💤 Melvor Idle 2 has stopped` | `Last activity: Hunting, Wild Wolf, level 81`, an empty line and the character |
| `game.gone` resolves | `🎮 Melvor Idle 2 is running again` | `Away for 1 hour 20 minutes.`, an empty line and the character |
| Resolved as the game went | `💤 The game is gone` | the character |
| Resolved as not sent again | `✅ No longer reported` | the character |

- What is not known leaves out its line, and an event without any line has no `body`. The character and the activity are cleaned and cut as for `/status`, so a name is at most 50 characters on one line, without backslashes. The character of an open alert is the one in the mod's `fields`, also when those do not go out. `Away for` counts from the last fresh snapshot before the gap, has at most two neighbouring units (days, hours and minutes, rounded down) and is left out when that snapshot is not known, as after a start.

### Accepted limits

- Somebody can fill the 16 places and delay the alerts. There is no limit for each address, because every client comes from 127.0.0.1. A connection without the token lasts at most about 25 seconds (10 for HTTP, 10 for `hello`, 5 to close), and can be opened again.
- Whoever fills the places for the set time makes the bridge report "has stopped" and resolve the open alerts.
- What still waits 5 seconds after SIGTERM is lost.
- An alert dropped from a full queue is not sent again, unless it is still open: then its renewal sends it.
- Open alerts past 256 are passed on, but the bridge never resolves or renews them, so the hub closes them after 2 hours.
- An alert that nobody reports any more, as after a restart with the game closed or a lost "resolved", closes by itself within 2 hours.
- An alert that the bridge resolved before a restart, and that is still open in the game, comes back with its next renewal, at most about 20 minutes later.
- A bridge or hub that is down for over 2 hours lets open alerts expire, and they are then posted once more. A shorter time can be enough: the last renewal can be 20 minutes old when the bridge stops, the mod's repeat does not move the expiry, and the next renewal comes 20 minutes after that repeat. So from about 80 minutes without the bridge, or about 100 without the hub, an alert can expire.
- A death sent as the connection breaks can still be lost.
- If the game closes around a restart, "has stopped" is not sent.
- An alert that the hub answers with 400 stays open in the bridge, and is tried and logged again every 20 minutes.
- The `Renewed` lines are not limited: three an hour for each open alert.
- The kept events of 256 open alerts, each just under 4096 bytes of JSON with 25 fields, take about 1.7 MB (measured by `bridge/tests/memory.rs` on the build machine, 2026-12-30). The queue can hold as much again. The limit is measured with the mod's id, and a renewal's id can be about 40 bytes longer.
- Two mods with the same token, so of one player, keep replacing each other. Those of different players do not.
- A player whose token leaks can have their status faked, and nothing else.
- The players' state is lost at a restart, as the owner's is.
- The owner's snapshot is kept parsed, which can take about 9 MB for a 64 KB message. Each other player's is kept as text, up to about 250 KB.
- Each player has at most 4 connections alive, and each can hold 64 KB of an unfinished message and 64 KB that waits to be written.
- A player with a token can keep the bridge busy: every message is parsed before anything else, a 64 KB message can take about 9 MB for a moment, and the bridge has one thread.
- The lines for a connection and its end are not limited. A player who connects in a loop writes two lines each time, and journald by default drops a unit's lines past 10,000 in 30 seconds (read in the defaults of systemd 255, not on the server), so such a flood can hide other lines. The flood itself carries the player's name.
- Cloudflare ends the encryption and can read every player's token. A program on the server that listens on the bridge's or the hub's port while that one is down gets the tokens sent there.
- A panic stops the bridge. What was in memory is lost, and the service manager must start it again.
- A signed request can be sent again by whoever holds it, which only Discord and Cloudflare do. It gives the status and changes nothing. The bridge does not check the age of the timestamp.
- Cloudflare and Discord can read the status.
- Somebody who fills the 64 places of the HTTP part can delay the answer to `/status` past Discord's 3 seconds.
- After a restart there is no status until the mod reconnects, and the kept last activity is lost.
- A name of only characters that Discord takes as empty can make Discord refuse that player's own answer.
- The ⚠️ and the orange colour follow the PC's clock, so a player can turn their own on or off.
- One status can take about 9 MB for a moment, to copy or parse a snapshot. The bridge has one thread, so two do not overlap.
- A program on the server can hold the card's 4 places and delay the card, but nothing else.
- A program on the server that listens on the card's port while the bridge is down gets the card's token, and can give the other program a made-up card.
- A card address that is already taken stops the whole bridge, alerts included.
- A request for the card can take about 9 MB for a moment, as one for `/status` can.
- After a restart, a snapshot with no character open makes a card without the last activity.
- Anybody can make the bridge check a signature, without any token. One check takes about 0.05 ms for an empty body and 0.11 ms for 32 KB on one core (tried on the build machine, 2026-12-31), and the bridge has one thread.
- The Discord application is public, so any user who has its link can add it and send signed commands. Each gets the fixed sentence, costs one check and reads no player's state.

### Release and deploy

**Agreed** (the owner, 2026-12-31). The bridge and the bot have one version and one `v*` tag, and each is deployed by itself: a deploy of one never touches the other, so a change to the bot restarts no bridge. The bridge, the bot and the mod each have a changelog of their own. The bot's changes are announced in Discord, the bridge's never. GitHub goes on marking this release as the latest, never the mod's: the ninja-admin panel finds the bridge's version that way.

**Proposed.** The release's title is `Bridge and bot 0.6.0`, as a title says which part a release is, like `Mod 0.2.0`. The tag stays `v0.6.0`.

**Proposed.** A `v*` tag, which must be `v` and the version under `[workspace.package]` in the root `Cargo.toml`, runs the gate, builds two static `x86_64-unknown-linux-musl` binaries and publishes a GitHub release with `melvor-bridge-x86_64-linux.tar.gz`, `melvor-bot-x86_64-linux.tar.gz` and `SHA256SUMS`. It deploys nothing. Its notes are written from the two changelogs, after a line for each program that says whether its folder, or what both are built with (`Cargo.lock`, the root `Cargo.toml`, `rust-toolchain.toml`), changed since the `v*` tag before. The release's `version.json` holds the full commit id, which in this repository is 64 hex characters (SHA-256). The owner starts `deploy.yml` by hand with a tag and a target: `prod` for the bridge (service `melvor-bridge`, status `prod/deployed`) or `prod-bot` for the bot (service `melvor-bot`, status `prod-bot/deployed`). The `deploy` action of `ninja-actions` sends that release to `ninja-deploy` on the server, which unpacks it, restarts the unit and waits for `/healthz` to give the new version, or puts the release before back. The units and the environment files are installed by hand ([deploy/README.md](../deploy/README.md)).

Read in `ninja-actions` at `v1` (9d6ce2f) and on its default branch (0f5e653) on 2026-12-31: the action checks with `sha256sum --ignore-missing --strict -c SHA256SUMS`, so two lines work with the one file it downloads; `ninja-deploy` unpacks with `--strip-components=1`, has a lock for each service in `/srv/<service>` and restarts that service's unit alone; `deploy-host-add.sh` refuses a key that another service uses. So two services on one server need nothing new there. Seen on GitHub the same day: v0.1.0 and v0.3.1 both have the status `prod/deployed`, so GitHub takes a status on a 64-character commit.

**The bridge and the bot of different versions must work together**, because one is deployed without the other. The bot refuses a card with an unknown key or a wrong type (read in `bot/src/card.rs`), so `/card` must not gain a key until a bot that knows it is deployed, and a change to `/card` keeps the older bot working.

**The announcement.** After the first good deploy of a commit with `prod-bot`, the job `announce` posts the version's section of `bot/CHANGELOG.md` at the tag, with a link to that file, through the webhook of the environment `announce`. "First" means that the commit had no successful `prod-bot/deployed` before, so a rollback posts nothing.

`deploy.yml` refuses a run that is not from `main`, and a tag with a commit that `main` lacks. A branch can carry a changed copy of the file, so this rests on settings of the repository that the owner makes: `main` changes through pull requests only, the environments `prod` and `prod-bot` allow the branch `main` only, only the owner makes or moves `v*` tags, and releases are immutable. The settings for `prod` were made on 2026-12-30 before its key was stored, and GitHub refused a test run that used `prod` from another branch. `prod-bot` is the owner's to make.

Accepted limits. What is said about `ninja-actions` was read there, not assumed.

- Whoever can start `deploy.yml` on `main` can run any release with that program's tokens. GitHub does not enforce an environment's reviewers on a private repository on the owner's plan.
- Pull requests, Dependabot's included, are built on `ngf-ci-ca1`. These workflows use the runner `proxmox` only for a `v*` tag, a `mod-v*` tag and a deploy, so it builds only what the owner has merged and tagged. For the mod it builds nothing: it publishes and announces. `release.yml` does not itself check that a tag is on `main`: that rests on only the owner making `v*` tags, and `deploy.yml` refuses a tag that is not on `main`.
- Any branch, and any pull request whose run was approved, can carry a workflow that names `proxmox`. Nothing in this repository can stop that, so the runner itself does, since 2026-12-31: `/opt/runner-guard/melvor-link.sh` on `ngf-ci-home`, owned by root and set as `ACTIONS_RUNNER_HOOK_JOB_STARTED` in a systemd drop-in of this repository's runner. It lets through a push of a `v*` or `mod-v*` tag and a `workflow_dispatch` on `main`. A workflow that needs `proxmox` for anything else needs a line there first. It kills the job's process instead of only failing, because the runner still runs steps marked `if: always()` after a failed hook (read in the runner's source, v2.338.2). Tried the same day: a job from another branch was stopped before its `if: always()` step, and a deploy from `main` got through to its own checks. mod-v0.3.0 was released through it on 2026-12-31. The runners of the owner's other repositories on that machine have no such guard.
- In a public repository a stranger's pull request runs on `ngf-ci-ca1` once the owner approves the run. What it leaves there can reach later builds, the mod's zip among them. The approval is the only thing in the way.
- A merged crate's build script still runs on `proxmox` at a tag build, as the same lasting user that holds the write token in `release` (`contents: write`) and the keys at the next deploys. It can leave changes in that user's home, which lasts between jobs (unpacked crate sources, which cargo does not check again, rustup, programs on `PATH`, the runner's own files), and so reach a later release's binaries, the token and the keys. Both deploy keys and the announcement's webhook pass through this one runner. This repository's pull requests were built there until this change of runners, and the machine has not been cleaned since.
- Read in `infra/runner-add.sh`: that machine runs one runner for each of the owner's repositories, all as the one user `runner`. So another repository's build can reach this one's keys, and a build here can reach theirs.
- `ngf-ci-ca1` also runs a pull request's release scripts and smoke tests. This repository's workflows never give it a deploy key or a token that can write to the repository. A branch's own workflow can still ask for a write token there.
- A tag's gate also runs on `ngf-ci-ca1`, so code left there by a pull request can make it pass falsely. `release` publishes only files whose digests `build` gave as its outputs: another job can replace the artifact but cannot set those outputs. This was reasoned from GitHub's documentation and not tried.
- **What the bridge's key gives:** any uploaded release runs as the unit's user, inside the unit's limits, with all its tokens. It cannot change the unit or the environment file. That is why both are installed by hand and never deployed.
- **What the bot's key gives:** any uploaded program runs as `melvor-bot` with both of the bot's tokens. It reaches the internet and every port on loopback, each service there still behind its own token, but not the server's private networks. It cannot change the unit or the environment file.
- **What the bot's token gives:** what the bot may do in the channels it sees, and the settings of its own application, which has no command and no address. It gives nothing over `/status`. Read in Discord's documentation on 2026-12-31 (Edit Current Application): a bot token can change its application's Interactions Endpoint URL and install settings. That is why the bot's application is apart from the one of `/status`.
- The unit refuses the private and link-local ranges and allows loopback. Read in systemd.resource-control(5): an address in the allow list is granted, else one in the deny list is refused, else it is granted. The limits at work are not tried: that needs the server.
- Name lookups: the program calls the system's lookup, which in the musl build reads `/etc/hosts` and `/etc/resolv.conf` and asks each name server over an ordinary IPv4 or IPv6 socket (read in a mirror of musl's source; tried with strace on 2026-12-31: plain UDP from `AF_INET`, no Unix socket, no netlink, no other file). `ProtectSystem=strict` only makes those files read-only. A name server on a refused address stops every lookup until the unit allows it.
- Tried with strace on the musl build on 2026-12-31, through the start, the state folder, a card from a made-up bridge, the name lookup and a TLS handshake that it refused: 45 system calls, all in `@system-service`, none in `@privileged` or `@resources` by systemd 255's lists, and no memory both writable and executable. Not covered: a request that Discord answers, and `MemoryMax`.
- A version of the bot that is skipped is not announced later. If GitHub did not store the status, a rollback announces again.
- `ninja-actions` is followed by a moving tag: whoever can move `v1` there gets the key at the next deploy.

### The mod's release

**Agreed.** There are two kinds of tag. A `v*` tag releases the programs on the server. A `mod-v*` tag releases the mod, which has its own version. The mod, the bot and the bridge each have a changelog of their own, and a change to one never shows in another's. Only the mod's and the bot's are announced in Discord, never the bridge's. The mod's is `mod/CHANGELOG.md`.

**Proposed.** A `mod-v*` tag, which must be `mod-v` and `<Version>` in `mod/Plugin/MelvorLink.csproj`, runs the gate, builds the mod on `ngf-ci-ca1` and publishes a release with `MelvorLink-<version>.zip` and `SHA256SUMS`, with the version's section of the changelog as its notes and without becoming the latest release. The zip is extracted into the game folder and holds `mods/MelvorLink/` with the mod's two DLLs, `README.txt` and `LICENSE.txt`. The packaging script fails when the build leaves any other file, so no DLL of the game, Godot or the loader can be in it, and when a DLL holds the path of the build folder. The job `announce` then posts the notes to a Discord channel, through a webhook in the environment `announce`.

**Agreed** (the owner, 2026-12-31). The post's title always links to the release, also while the repository is private. GitHub then shows the page only to somebody who is signed in with access, and "not found" to anyone else.

Players update by hand, so **the bridge must keep taking messages from an older mod**. A change that needs a newer bridge is deployed there before the mod is released.

Read in the loader's source (0.3.2): it loads every `.dll` directly in `mods` or one folder below it and ignores other files. It writes `Mod loaded: MelvorLink 0.2.0 (MelvorLink.dll)` with the first three parts of the DLL's version. It has no updater. Its guide for mod authors asks for a plain zip to extract into the game folder, with no installer, `.exe` or `.bat`.

Tried on 2026-12-31, on Linux: a Release build of `mod/Plugin` with `-p:DebugType=none` and `-p:GenerateDependencyFile=false` leaves exactly the two DLLs, and two clean builds in the same folder gave the same bytes. Without those two switches the folder also gets a `.pdb` and a `.deps.json`, and `MelvorLink.Core.dll` holds the build folder's path. MSBuild's `ZipDirectory` task makes the zip, so no `zip` program is needed.

Accepted limits.

- The zip is built on `ngf-ci-ca1`, where pull requests are built too, so code left there by one could change a mod's release. The digest protects the zip and the notes only between the jobs.
- The `if:` that skips a fork's pull request is no protection by itself: a fork's pull request can change the workflow it runs.
- `mod-release.yml` does not check that a tag is on `main`, as `release.yml` does not. That rests on the tag rule alone. The rule `Release tags` must cover `mod-v*` before the webhook's address is stored: the environment `announce` admits any `mod-v*` tag, and a tag runs the workflow file of its own commit.
- The webhook's address can be read by whatever runs as the shared user on `proxmox`. It lets its holder post in that one channel.

## Read in the game's code (save version 0.11.9)

- **.NET.** The game's DLL is built for .NET 10 and Godot 4.8, and uses `System.Net.Http` and `System.Net.WebSockets`, but not `System.Net.WebSockets.Client`, which the mod needs. The owner has seen that file on the PC, in the game's data folder and in the loader's.

- **Death stops combat.** `CombatActionComponent.PlayerDied` is raised, then the action stops. It can be raised on the game's background thread during offline progress. An idle alert always follows a death unless it is suppressed.
- **The combat entity** always exists once `IsSaveLoaded` is true: the game registers it before it reads the save.
- **Between enemies** combat stays started: the spawn timer runs inside the action. `Action.IsStarted` is false only when the fight has ended.
- **Ammo** is needed when `CurrentWeapon.Weapon.RequiredAmmoType` is not null. The game takes an empty stack off. With none equipped the player cannot attack, but the fight goes on.
- **Food** is eaten from the bank. Eating is automatic for everyone: it happens when a hit leaves health at or below 25% of the maximum, before modifiers (`Stats.AutoEatThreshold`). It does nothing when no food is selected or none is left. A hit larger than the health left kills before any food is eaten. So running out of food is the danger, not low health by itself.
- **Runes** are needed when `MagicSpells.CanUseSpells` is true, which follows the attack style. They are taken from the bank; `MagicSpells.Inventory` gives how many there are. `SelectedSpell.RuneStats.RuneCosts` is the cost after modifiers, never below 1. A cast can use none (`RunePreservationChance`). Without enough of every rune, or with no spell selected, the player cannot attack, but the fight goes on. A selected imbuement uses runes of its own, which are not in that list.
- **Combat supply use.** `combat.Food.Inventory` and `combat.MagicSpells.Inventory` are each a `TrackableInventory` of their own around the bank. Their `ItemAdded` event carries an `Item` and a `Quantity`, which is negative when items are taken; it fires only for food eaten and runes taken by spells and imbuements, not for selling, upgrading or equipping. `combat.Equipment.AmmoConsumed` fires once for each piece of ammo used, with `Item` saying which, and unequipping does not raise it. Preserved food, ammo or runes raise none of these events. All three can fire on the game's background thread during offline progress.
- **Farming plots** use `QueuedTimer`; ranching uses `TickTimer`. Both have `TicksLeft`.
- **A farming plot's state** is in `plot.State`, and the plot's own properties of the same names mean something narrower. `State.CanPlant` is true for every empty plot, but `plot.CanPlant` only once a crop is selected. `State.CanWater` is true for a growing or regrowing plot, watered or not, but `plot.CanWater` is false once it is watered. A plot giving its bonus can be neither planted, watered nor harvested, and its timer is the end of the bonus.
- **Farming automations** (plant, water, harvest, compost) are paid for from the bank and the wallet each time, often in wine. When the cost cannot be paid (the quantity is below what one step costs, not only at 0), that step is skipped and the game logs `CantAffordAutomationEventLogEntry`. The crops already planted keep growing. With auto-harvest on, a plot that stays ready means that the harvest failed (for example because the bank is full or the wine has run out).
- **Farming wine estimate.** `farming.Passive.GetWineUsageEstimate()` returns a `Dictionary<Item, double>` of each item and its estimated use a day, and `farming.Passive.Inventory.GetQuantity(item)` gives the bank quantity. A planted plot with its automations off still adds its item at 0 a day. A plot giving its bonus stays in the estimate, because only a plot with nothing planted is left out. The estimate leaves out a plot with nothing planted, so when wine runs out and automatic planting fails, the plots empty and the item drops out of the estimate. For each purchased plot with `AutoPlant`, `AutoHarvest`, `AutoWater` or `AutoCompost` on, `SelectedRecipe` and `PlantedRecipe` (either can be null) hold `Stats.AutomationItemCost.Values` (`Value.Item` and `Value.Quantity`), and `SelectedRecipe` stays set on an empty plot.
- **Ranching** feeds from one shared `FoodConsumptionTimer`. `RequiresAttention` is true when an enclosure's maintenance or its animals' average happiness, hunger or satisfaction is at 75% or less, or when an animal wants to be petted.
- **Offline progress** runs on a background thread, with no `Frame`. Events are raised there. The game's `EventLog` keeps its own entries afterwards.
- **Opening a character:** `IsSaveLoaded` becomes true a little before offline progress starts, so a snapshot can be taken in between. The next one then holds hours of change a few seconds later. The same background run follows a wake from sleep.
- **Action skill trackers.** Every action's entity (`action.Entity`), combat included, implements `ITrackedEntity` (`GamesByMalcs.Melvor2.Entities`), whose `Tracker` (`Components.Trackers.TrackerComponent`) drives the footer's XP rate. Its values were compared with the footer in the running game (see below).
- **Tracked experience.** `Tracker.TrackedExperience` lists `ExperienceComponent`s (one for a normal skill; combat skills plus Prayer and Slayer in combat, whether trained in the fight or not), with `Entity.Id`, `Entity.DisplayName.Text`, `Level`, `IsAtLevelCap`, `XpToNextLevel`, and `ProgressToNextLevel.Value` (XP gained since the level began). At the cap (99), `XpToNextLevel` is 0 and `ProgressToNextLevel` is (1, 1), while XP and its rate continue past the cap. `XpToNextLevel` is the XP still left to the next level, not the level's whole length.
- **Tracker periods and target range.** `Tracker.Periods` holds the footer's periods with `CycleDuration` and `SamplePeriod` in milliseconds (the second period, the footer's default, is 10 minutes in 300 samples of 2 seconds). `period.Experience.TryGetValue(component, out samples)` gives the XP gained per sample, oldest first, omitting components with no recent XP. `Tracker.GetSampleRangeForDescription(Tracker.ActionDescription, period)` reads the sample range for the present target (`Min` included, `Max` excluded, or -1 and -1 when there are none); `ActionDescription` can be null. The footer then shows no rate for the present target either, and every type of action sets a description when it starts. The tracker counts game ticks, stands still while stopped, runs through offline progress and is kept in the save.
- **Tracker supplies and footer rates (read in the code, not yet tried in the game).** `Components.Trackers.TrackerBankView.UpdateRates` computes the footer's depletion time from the same `Tracker` and sample range as `action.skills`. Beside `Experience`, an `IReadOnlyTrackerPeriod` holds `Items` (`Item` to `int` samples), `Equipables` (`Item` to `int` samples for ammo and toolbelt items) and `Currencies` (`Currency` to `long` samples); used is negative and gained is positive, and an entry is the sum of both. Quantities left come from `GetQuantity(item)` of the first of `Tracker.TrackedInventories`, `GetQuantity(currency)` of the first of `Tracker.TrackedWallets`, and `Tracker.GetEquipableQuantity(item)`. Every action's entity tracks its action's inventory and wallet (bait in Fishing, food in Thieving and Agility, and runes, food, loot and the prayer wallet in combat). `Item.DisplayName` is a `PluralString` (`GetPluralText(1)` gives the singular), `Currency.DisplayName` is a `LocalizedString` (`Text`), and `RequiredAmmoType.DisplayName.Text` compiles against the reference DLLs.
- **Spell and lost-item names (compiled against reference DLLs, not yet tried in the game).** `combat.spell.name` reads `spell.Data.DisplayName.Text` and death lost items read `lost.Item.DisplayName.GetPluralText(1)` in `OnDied`, each guarded by `try`/`catch` so a failing read yields `null` and never blocks snapshots or deaths.
- **Hunting traps (read in the code, not yet tried in the game).** Hunting uses one trap for each attempt unless preserved. With `AutoSwapToNextTrap` enabled it takes another trap by itself; without a trap left it stops and an idle alert follows. (Accepted limit: when the game swaps to another trap while the target stays the same, the new trap's use is at first spread over up to 10 minutes of samples, so a stack lasting roughly 25 to 45 minutes can look longer at first, arm and alert once, matching the footer.)
- **Event log and bank-full stop setting (read in the code, compiled against reference DLLs, not yet tried in the game).** `game.EventLog.Entries` lists up to 100 `IEventLogEntry` entries, newest first, with `EventTime` in UTC (repeated entries can move back to the top with a newer time). `ActionStoppedWithReasonEventLogEntry` is written when a skill using materials cannot pay for the next one or when hunting has no trap left (never for manual stops, stop goals, or a full bank), with translated text that does not name the material. `BankFullItemEventLogEntry` is written whenever an item is lost due to a full bank, with `CombineKey` as the `Item` (lost quantity is private). `LocalSettingsManager.Settings.Game.StopActionOnBankFull` (`GamesByMalcs.Melvor2.Settings`), on by default, stops a skill when an item it gives finds no room.
- **Ranching enclosures and feeding (read in the code, compiled against reference DLLs, not yet tried in the game).** `ActiveLand.Values` holds each land's `ActiveEnclosure` (nullable) with `ActiveAnimals`, `Maintenance`, `AvgHunger`, `AvgHappiness`, `AvgSatisfaction` (0 to 1; higher hunger means well fed) and `AnimalsWantingPets`; an enclosure with animals needs attention when any of those four is `<= 0.75` or an animal wants petting (`RequiresAttention`). Feeding happens for all animals at once when `FoodConsumptionTimer` fires; its interval is `Passive.Stats.FoodConsumptionInterval.Value` in milliseconds (an hour before modifiers; `Stats` can be null), and each animal takes `Recipe.Eats` (`Item`, `Quantity`) from `Passive.Inventory` unless preserved by `Passive.Stats.FoodPreservationChance.Total.Value` (0 to 1). An unfed animal loses `0.1` hunger each feeding.
- **Thieving and agility deaths and food (read in the code, compiled against the reference DLLs, not yet tried in the game).** `ThievingEntity` (`MelvorBase:Thieving`) and `AgilityEntity` (`MelvorBase:Agility`) each have a `Food` component (`SelectedFood?.Item`, `Inventory`) that eats automatically, and an `Action.Died` event with `PlayerDiedEventArgs` (which can come on a background thread; death can cost a toolbelt item and stops the skill).
- **Fishing and hunting bait (read in the code, compiled against the reference DLLs, not yet tried in the game).** Fishing and hunting go on without bait (bait only gives a bonus). Fishing uses `BaitComponent.SelectedBait` (nullable) and `BaitComponent.Inventory`; hunting uses `Action.CurrentAnimal` (nullable) with `UseBait`, `Animal.PreferredBait` and `Action.Inventory`.
- **The bonfire (read in the code, compiled against the reference DLLs, not yet tried in the game).** `FiremakingEntity.Bonfire` (`MelvorBase:Firemaking`) has `IsActive` and `DurationTimer` (`HasTime`, `Paused`, `TimeLeft` in milliseconds). It burns down only while firemaking does not run, and its bonus ends when out. **Assumed**, not yet seen in the game: that `Paused` is true while firemaking runs, that `IsActive` stays true then, and that an inactive bonfire with time left counts as gone out.
- **Farming plots and grain mill (read in the code, compiled against the reference DLLs, not yet tried in the game).** Purchased plots have `AutoPlant`, `plot.CanPlant` (rather than `plot.State.CanPlant`), `SelectedRecipe` (`Recipe.Id`, `Recipe.DisplayName.Text`, `Requirements.AreMet`, `AutomationRequirements?.AreMet`), `CanAffordSelectedRecipe()` (read-only), `AutoHarvest`, `CanHarvest`, `ReadyToHarvestProduct?.Item`, `AutoCompost`, `Plot.Category.CanCompost`, and `SelectedCompost`; bank quantities of `ReadyToHarvestProduct.Item` and `SelectedCompost` are read from `farming.Passive.Inventory.GetQuantity(item)` (compiles for both). Without compost a plot is still planted. `FarmingEntity.GrainMill` has `IsActive`, `SelectedRecipe` (`Recipe.Id`, `Recipe.DisplayName.Text`) and read-only `CanCreateRecipe(SelectedRecipe)`; it turns itself off when resources run out.
- **Slayer tasks (read in the code, compiled against the reference DLLs, not yet tried in the game).** `CombatEntity.SlayerTasks` (nullable, so watched on `Rebind` and before each snapshot) raises `TaskCompleted` (`TaskCompletedEventArgs` with `Master`, `Enemy`, `TaskLength`) before the next task is set. `ActiveMasters[master]` has `AutoSlayerEnabled`, `CurrentTask` (nullable) and `TaskLength`; with auto slayer off the fight goes on against the old enemy.
- **The footer's gold (read in the code, compiled against the reference DLLs, not yet tried in the game).** The footer shows one total an hour for the bank (`TrackerBankView.UpdateRates`, `BankGainLoss`). It adds, over the same samples as the XP rate, each `period.Items` sample times the item's `SellsFor.Quantity` (a 64-bit number), grouped by `SellsFor.Currency`, and each `period.Currencies` sample. Things used up count below 0 and `period.Equipables` do not count. Gold is the currency with the id `MelvorBase:GoldPieces`.
- **Actions and kills (read in the code, compiled against the reference DLLs, not yet tried in the game).** The tracker does not count actions. The entity `MelvorBase:EventBus` (`EventBusEntity`) has `BusComponent.EventBus.ActionPerformed`, with `Subscribe` and `Unsubscribe`. Every skill publishes there, with `IsSubAction` true for a step that is only part of an action (surveying and tracking in hunting, all but the last step in herblore), so one action is a swing in woodcutting and mining, a trap in hunting, an obstacle in agility. Fights publish nothing there; `CombatEntity.Enemy.Killed` is raised for each enemy killed. Both can come on the background thread during offline progress. **Assumed**, not seen in the game: that `combat.Enemy` may be replaced by another object, so it is compared on every `Frame` and bound again.
- **Ticks (read in the code, compiled against the reference DLLs, not yet tried in the game).** `Tracker.CurrentTick` counts the game's ticks while the action runs, offline progress included, and stands still while it is stopped. A tick is `Constants.TickInterval` milliseconds (`GamesByMalcs.Melvor2.Core`).

## Seen in the running game (2026-12-29)

- Health, food, the enemy and the farming counts matched the screen, a plot giving its bonus among them.
- `Frame` still comes when the window is minimised: snapshots stayed 5 seconds apart.
- Changing from one activity to another left about a second with none active. An idle alert must wait longer than that.
- In a magic fight of over 10 minutes, `runs_out_at` for two runes and food was within 3% of the combat footer's time, measured while use was still worked out from falls in quantity.
- The food, idle, rune (too few to cast) and "Character closed" alerts opened and resolved as intended.
- After a sleep of almost 6 minutes in a magic fight, `runs_out_at` was null on waking and came back 11 minutes later at a sensible value, with no false alert.
- With use counted from combat's own events, both runes were within 1% of the footer and food within 5% after 12 minutes, and selling half of one rune halved that rune's time only.
- An encrypted connection from inside the game works (the owner's test, 2026-12-30): the mod reached a public `wss://` address, which answered with an HTTP status.
- Level progress and XP per hour (2026-12-30): level and XP left were exact, and the rates were within 4% of the footer's, read moments apart. The rate was null at first after a change of target. A fight listed the footer's skills in the footer's order. At level 99 the rate stayed and the other three values were null. After reopening the character the rate was in the first snapshot.
- Settings and connection (2026-12-30): with no settings file the log gives the path and snapshots go on as before. A misspelt key is named. With no bridge listening, the failure was logged once in 3 minutes, without the token.
- The whole way, with bridge v0.1.0 on the server (2026-12-30): the mod connected through the tunnel within a second. An idle alert arrived once in Discord and once on the phone, and both changed when it was resolved. "Melvor Idle 2 has stopped" arrived after the game was closed, and changed to "is running again" once it was open again. A wrong token was refused, with the next attempt 54 seconds later. The mod logs "Connected to the bridge." before the bridge has checked the token, so that line alone does not show that the token is right.
- A ranching alert opened and resolved in Discord after 18 min 40 s (2026-12-31).

## Only the running game can show

- That new values match the screen.
- That `action.supplies` times match the footer, `combat` (including `spell.name`, unequipped needed ammo, and lost items on death) and `farming.automation_items` names are right, and whether `action.target` stays the same and holds the enemy name through a dungeon or slayer fight.
- `runs_out_at` for ammo (not yet checked).
- How long a snapshot takes on a large save.
- Whether `action.gold_per_hour` matches the footer's gold with its period on 10 minutes, and whether `action.actions_per_hour` fits the skill's time for one action, with automatic farming on and off, and counts kills in a fight.
- Stop reasons (`stopped`, idle titles after a material/trap shortage vs manual stop vs bank full), `ranching.needs` and `ranching.feed` (`per_feeding` with preservation bonus) against the ranching screen and bank, and `bank.lost` / `bank_lost` against items really lost when the bank is full.
- Whether the game keeps `action.food` and `action.bait` selected at quantity 0 or clears the selection, and whether `action.target` stays the same across one lap of an agility course.
- Whether `bonfire` sends `✅ The bonfire is paused` or `🔥 The bonfire has gone out` when firemaking starts while `bonfire_low` is open, and whether `bonfire.runs_out_at` matches the firemaking screen.
- Whether `farming.failing` (including crop/recipe names and compost quantity from `farming.Passive.Inventory`) and `farming.mill` match the farming screen, and whether `ActiveMasters[master].CurrentTask` already holds the next task on the `Frame` after `TaskCompleted`.
