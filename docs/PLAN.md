# Plan

One heading is one task. Tasks 1 and 7 end with the owner in the game.

## 1. Check the starter mod in the game (the owner, no agent)

- [ ] Install it, play for ten minutes, minimise the window for two of them
- [ ] Compare the log's numbers with the screen, and write what is wrong in docs/DESIGN.md

## 2. Mod: alerts in Core

- [ ] Events for death, idle (after 1.5 seconds, not after a death), low and no food, low and no ammo, plots ready, ranch attention, bank nearly full and full
- [ ] Each says once that it began and once that it ended, and a test shows both
- [ ] After offline progress, compare before and after, and report a death or a stop that happened meanwhile

## 3. Mod: connection in Core

- [ ] One task owns the socket's sends, through a bounded queue that never blocks the game
- [ ] Reconnect with a growing, partly random pause from 2 to 60 seconds, then send a fresh snapshot
- [ ] KeepAliveTimeout is set, and a read is always pending
- [ ] Settings file: address, token, thresholds

## 4. Bridge: accept the mod

- [ ] WebSocket server with token check, `Origin` refusal and a size limit; it keeps the last snapshot
- [ ] A fake mod in the tests covers connect, drop, reconnect and nonsense messages

## 5. Bridge: alerts to ninja-notify

- [ ] Forward events, retry a failed one, and never send the same id twice
- [ ] Report the game as gone when the mod has been silent for a set time

## 6. Bridge: status in Discord

- [ ] `/melvor status`, for the owner alone, answered within Discord's 3 seconds
- [ ] Falls back to the last snapshot, with its age, when the mod does not answer

## 7. Plugin: join it up

- [ ] Plugin uses Core's alerts and connection, and answers `status.get`
- [ ] The owner checks a death, an idle, a food alert and a status in the game
