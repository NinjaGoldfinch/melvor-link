# Plan

One heading is one task. Tasks 4, 5 and 6 end with the owner. The prototype is done when task 4 is: food runs low in the game, and an alert arrives.

Statuses are as in docs/DESIGN.md. The numbers in task 1 are **Proposed**: they are starting values, to be tuned from the log.

## Done

- [x] The starter mod, checked in the game (2026-12-29)
- [x] Farming plots counted from the plot's state
- [x] Runes, and when food, ammo and runes run out
- [x] Level progress and XP per hour in the snapshot
- [x] The bridge serves several players, each with a token of their own. Only the owner's alerts reach `ninja-notify`
- [x] Action supplies in the snapshot, translated supply names, and the `supply` alert
- [x] `/status` has the owner's new layout with emojis, and says what was last done when the game is closed
- [x] Open alerts expire at the hub after 2 hours and the bridge renews them, so that a restart leaves none behind
- [x] The mods' reconnects are spread over 4 to 8 seconds, and the log says when the bridge restarts
- [x] The mod has a release zip of its own, from `mod-v*` tags, with its own changelog and an announcement in Discord
- [x] The bridge passes an alert's `body` on to `ninja-notify`, words its own alerts, and `/status` has the next level first and lines for actions or kills and gold an hour
- [x] Every alert has clear wording in `body`, and `food_out`, `ammo_out`, `runes_out`, `wine_out` and `bank_full` open with their own `dedupe_key`
- [x] Idle stop reasons (`stopped`), ranching needs and feed warnings (`ranching.needs`, `ranching.feed`, `feed`, `feed_out`), and full-bank lost items (`bank.lost`, `bank_lost`)
- [x] Activity deaths and food (`activity.death`, `activity.food_out`), bait (`bait_out`), the bonfire (`bonfire`), failed automatic farming (`farm_failing`), the grain mill (`mill`) and slayer tasks (`slayer_done`)
- [x] The mod sends actions or kills an hour and gold an hour (`action.actions_per_hour`, `action.gold_per_hour`); not yet tried in the game

## 1. Mod: alerts

The mod decides when something needs the owner, and writes each alert to its log. Nothing is sent yet.

**Shape**

- [x] `mod/Core` has one class that takes each snapshot, after its times are filled in, and returns the alerts that changed. It also takes a death, which comes from an event and not from a snapshot.
- [x] An alert is a `ninja-contract` v1 event, as in `contract/examples`. The plugin logs it as one line, `alert ` and its JSON. Core does not know where alerts go.
- [x] Each alert says once that it opened and once that it resolved. When it gets worse, the low alert resolves and a separate worse alert opens with its own `dedupe_key` and higher severity.
- [x] `dedupe_key` is `melvor-idle-2:<character>:<name>`, with the name from the table. No alert is `critical` and none sets `needs_action`: those are for servers.
- [x] Every number below is in one settings record with these defaults. A settings file comes in task 2.
- [x] `LowSupply` goes when nothing uses it.

**The alerts**

| Name | Opens | Resolves | Severity |
|---|---|---|---|
| `food` | In combat: `runs_out_at` is within 30 minutes, or 10 or fewer are left | More than 45 minutes and more than 15 left, or the fight ends | `warn` |
| `food_out` | In combat: none left or none selected; or in thieving/agility: selected `action.food` reaches 0 after being above 0 on the same skill and target | More than 45 minutes and more than 15 left (combat), any `action.food` above 0 (activity), or the fight/activity ends | `error` |
| `ammo` | In combat with a weapon that needs it: `runs_out_at` is within 30 minutes, or 10 or fewer are left | More than 45 minutes and more than 15 left, no ammo needed, or the fight ends | `warn` |
| `ammo_out` | In combat with a weapon that needs it: 0 left | More than 45 minutes and more than 15 left, no ammo needed, or the fight ends | `error` |
| `runes` | In combat with a spell: the rune that runs out first is within 30 minutes | More than 45 minutes, or the fight or the spell ends | `warn` |
| `runes_out` | In combat with a spell: too few of a rune for one cast | More than 45 minutes and every rune castable, or the fight or the spell ends | `error` |
| `supply` | An armed item in `action.supplies` (over 45 minutes for 5 minutes) is within 30 minutes | More than 45 minutes, no longer listed, or the action stops (with `has run out` when a reason entry names that item) or changes `skill_id` or `target` | `warn` |
| `bait_out` | Fishing or hunting: selected `action.bait` reaches 0 after being above 0 on the same skill and target | Any `action.bait` above 0, or the skill/target changes, stops, or a fight runs | `info` |
| `idle` | No action for 10 seconds, after one was seen active; title gives the stop reason when known | An action starts | `warn` |
| `farming` | A plot has been ready for 60 seconds | None is ready | `info` |
| `wine` | An automation's item runs out within 12 hours | More than 18 hours, or nothing uses it | `info` |
| `wine_out` | An automation's item has none left or has `runs_out_at` at or before now / null while empty plots remain | More than 18 hours, or nothing uses it | `warn` |
| `farm_failing` | An entry in `farming.failing` for 60 seconds without a break while `wine_out` is not open | `farming.failing` is empty | `warn` |
| `mill` | `farming.mill` was active on the same recipe and is now off and cannot run | Active, can run again, or another/no recipe | `info` |
| `bonfire` | `bonfire` is burning and `runs_out_at` is within 30 minutes | Over 45 minutes, paused, or gone out | `info` |
| `ranching` | Attention has been needed for 5 minutes without a break; body lists each present need | It is not needed | `info` |
| `feed` | A feed in `ranching.feed` runs out within 12 hours (`wine_open_hours`) | More than 18 hours (`wine_resolve_hours`), no longer listed, or `per_feeding` is 0 | `info` |
| `feed_out` | A feed in `ranching.feed` has `quantity` below `per_feeding` (`per_feeding > 0`) | More than 18 hours (`wine_resolve_hours`) and enough for a feeding, no longer listed, or `per_feeding` is 0 | `warn` |
| `bank` | 5 or fewer free slots (above 0) | More than 8 free slots | `info` |
| `bank_full` | 0 free slots; body includes `Lost:` if items were lost by then | More than 8 free slots | `warn` |
| `bank_lost` | Untold item appears in `bank.lost` while `bank_full` is open and the bank is full | Resolves with `bank_full` when more than 8 slots are free | `warn` |

- **Death** (`combat.death`, or `activity.death` while thieving or on an agility course) is one event with no `dedupe_key` and no `state`, of severity `error`, that says what was lost.
- **Slayer task** (`combat.slayer_done`) is one `info` event with no `dedupe_key` and no `state` when a task finishes with auto slayer off, naming the completed task and the next task if one is set.

**Rules**

- [x] A death stops the action. No idle alert follows until another action has started and stopped.
- [x] Nothing opens in the first 30 seconds after a character is opened, or after a wait of over 30 seconds between two snapshots, as when the PC sleeps: offline progress may not have been applied. A death during offline progress is still reported.
- [x] When another character is opened or none is, the open alerts are resolved.
- [x] An unknown `runs_out_at` alone never opens an alert.
- [x] A value that moves back and forth across a limit does not send more than one alert.
- [x] There is no alert for low health. Eating is automatic, so food is what matters.
- [x] Times come from the snapshots, so no test sleeps.

**What to read**

- Wine: `farming.Passive.GetWineUsageEstimate()` returns a `Dictionary<Item, double>` of each item the farming plots reference and how many a day, by the game's own estimate; a planted plot with its automations off still adds its item at 0 a day (which is treated as not in the estimate). The quantity is `farming.Passive.Inventory.GetQuantity(item)`. Put them in the snapshot as a list, each with an id, a quantity and `runs_out_at`, which needs no waiting here.
- Farming: with auto-harvest on, a plot that stays ready means that the harvest failed: the bank is full or the wine has run out.
- Ranching: `RequiresAttention` is true when an enclosure's maintenance or its animals' average happiness, hunger or satisfaction is at 75% or less, or when an animal wants to be petted.
- Death: `PlayerDied` can be raised on the game's background thread. The handler only puts it in a thread-safe queue, and the `Frame` event empties the queue.

**Also**

- [x] `contract/examples` has a food alert that opens and resolves, and a death.
- [x] docs/DESIGN.md gains the facts above.

## 2. Mod: connection

- [x] Where alerts go is a part that can be swapped, with the bridge as the first. A Discord webhook may come later
- [x] One task owns the socket's sends, through a bounded queue that never blocks the game
- [x] Reconnect with a growing, partly random pause from 4 to 60 seconds, then send a fresh snapshot and the alerts that are still open
- [x] KeepAliveTimeout is set, and a read is always pending
- [x] A settings file: address, token, and the numbers of task 1. An unknown key is an error in the log, and the rest of the file still counts
- [x] The plugin uses it, and answers `status.get`
- [x] Nothing about the owner is in the code: no address of theirs, channel, topic or token

## 3. Bridge

- [x] WebSocket server with a token check, `Origin` refusal and a size limit; it keeps the last snapshot
- [x] Forward alerts to `ninja-notify`, retry a failed one, and never send the same id twice
- [x] Report the game as gone when the mod has been silent for a set time, and resolve what it left open
- [x] A fake mod in the tests covers connect, drop, reconnect and nonsense messages

Changed from the task's text, **Proposed**: the client is `hyper` itself and not `hyper-util`'s pooled one, so there is no pool, redirect or proxy code; `http-body-util` is not needed; `humantime` writes the times of the bridge's own events. See also the hub's 8 KB buffer in docs/DESIGN.md.

## Release and deploy the bridge

v0.1.0 was released and deployed on 2026-12-30, with the unit on the server installed as in [deploy/README.md](../deploy/README.md).

- [x] `/healthz` answers JSON with the version, so that a deploy can tell the new program from the old one
- [x] `release.yml`: a `v*` tag builds a static bridge and publishes a release
- [x] `deploy.yml`: the owner puts one release on the server by hand
- [x] `deploy/`: the unit, an example environment file and the owner's instructions

## Release and deploy the bridge and the bot

- [x] `release.yml`: one `v*` tag builds both programs and publishes one release, `Bridge and bot <version>`, with written notes from `bot/CHANGELOG.md` and `bridge/CHANGELOG.md`
- [x] `deploy.yml`: `prod` puts the bridge on the server and `prod-bot` the bot, each by itself, and a first deploy of the bot is announced in Discord
- [x] `deploy/`: the bot's unit, example environment file and the owner's instructions
- [ ] The owner: `musl-tools` and `jq` on `ngf-ci-ca1`, then [The bot, once](../deploy/README.md#the-bot-once)
- [ ] The first tag and the first deploys, the bridge's first
- [ ] The test: the card appears in the channel once; while a skill runs it changes about once a minute, and within about 10 seconds when the activity changes; with the game closed it says so after about 2 minutes and then stays; after a restart of the bot the same message goes on, and after the message is deleted a new one appears; a deploy of the bot alone posts its changes and nothing of the bridge's, and a deploy of the bridge posts nothing; during the bot's deploy `MelvorModLoader.log` shows no lost connection

## 4. Set it up (the owner, no agent)

- [x] `ninja-notify` has a token for the bridge and a route for `melvor-idle-2`, with a Discord channel and an ntfy topic of its own
- [x] Run the bridge, install the mod with its settings, and see a real alert arrive (an idle alert, 2026-12-30)

Every alert goes to Discord. Only `warn` and `error` also go to the phone, so farming, ranching and "has stopped" do not.

## 5. Status in Discord

- [x] `/status`, which shows each player their own game, answered within Discord's 3 seconds, from the bridge's own Discord application. Discord sends it to `POST /discord` through the tunnel; the bridge connects to nothing
- [x] Shows each skill's level, progress to the next, XP per hour and when the next level comes, from `action.skills`, and the fight, farming, ranching and the bank
- [x] Answers from the last snapshot, with its age, and says when there has been no news. It never asks the mod: `status.get` stays unused
- [ ] The owner sets up the application ([deploy/README.md](../deploy/README.md#the-discord-command-once)) and checks it in the game

## 6. Status card in Discord

One message in a channel that shows the owner's status and is kept up to date.

- [x] The bridge gives the owner's card to a program on the same server: `GET /card` on a loopback listener of its own, with a token of its own ([docs/DESIGN.md](DESIGN.md#the-card))
- [x] A Discord bot, a second program (`melvor-bot`), keeps one message up to date from it ([docs/DESIGN.md](DESIGN.md#the-bot)). Not yet tried against Discord
- [ ] The owner sets up the bot and its tokens, and checks that the tunnel does not reach the card

## Later

- **An unsafe fight:** warn when an enemy can kill from the health at which eating starts. `Enemy.Stats.MaxHit` is before armour, resistance and ward, and says nothing about special attacks, so it is not enough by itself.
- **A public version (the owner is considering it):** each player gives the mod their own Discord webhook or ntfy address, so nobody needs the bridge or `ninja-notify`. The repository itself can be public before that: [README.md](../README.md#ci) has the two settings that keep strangers' code off the runners.
- **Melvor Idle 1.**
