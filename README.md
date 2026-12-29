# melvor-link

Sends what a Melvor Idle 2 character is doing to Discord: alerts as they happen (death, low food or ammo, idle, farming, ranching, a full bank) and a status when asked. The mod only reads the game. It never changes it.

**Status:** early. The mod logs snapshots and alerts to `MelvorModLoader.log`. With a settings file it also connects to a bridge, sends it both and answers its status request. The bridge itself is not written yet. [docs/PLAN.md](docs/PLAN.md) has what comes next.

```text
Melvor Idle 2 (PC)          bridge                     Discord
  mod  ---- WebSocket --->  alerts --> ninja-notify --> channels
       <--- status? ------  /melvor status <----------> the owner
```

| Part | What it is |
|---|---|
| `mod/Core` | C#, no game reference: messages, thresholds, connection logic. Tested without the game |
| `mod/Plugin` | C#, the Melvor Mod Loader plugin. Thin: reads the game and calls Core |
| `bridge` | Rust: takes the mod's WebSocket, forwards alerts to `ninja-notify`, answers status queries |
| `contract/examples` | Example messages, read by the tests of both sides |

- [docs/DESIGN.md](docs/DESIGN.md): the decisions, and what was read in the game's code
- [docs/PLAN.md](docs/PLAN.md): the tasks, in order

## Checking a change

`just setup` once, with network. Then `just check`, which needs none.

The plugin compiles against three DLLs in `/opt/melvor-refs`: a reference copy of the game's (names and signatures, no code), Melvor Mod Loader's and Godot's. They are not in this repository and must never be: others own them.

## CI

`ci.yml` runs the same `just check` on `ngf-ci-ca1`, through a runner of this repository's own with the label `ci`. That server needs the .NET 10 SDK and `/opt/melvor-refs`, both put there by hand, as on the factory's box. No Windows runner is needed: the mod's DLL is the same whichever system builds it.

Keep this repository private. A public one would let a stranger's pull request run code on the runner.

## Installing on the PC

Needs the .NET 10 SDK and Melvor Mod Loader. Close the game first.

```powershell
dotnet build mod/Plugin -c Release -p:Install=true -p:GameDir="G:\SteamLibrary\steamapps\common\Melvor Idle 2"
```

This builds against the real game and puts the mod in `mods\MelvorLink`. Its log lines are in `MelvorModLoader.log` in the game folder.

## Settings

The mod reads `%APPDATA%\MelvorLink\settings.json` once, when it loads. Make the folder and the file yourself, and edit the file in an editor such as Notepad. Do not write it with a command that holds the token: PowerShell keeps typed commands in a history file.

```json
{
  "address": "ws://127.0.0.1:8790",
  "token": "example-token-not-real",
  "alerts": { "supply_open_minutes": 30, "supply_resolve_minutes": 45 }
}
```

- `address` is where the bridge listens: `wss://`, or `ws://` to the same computer only.
- `token` must be long and random (32 random bytes or more), and is the one the bridge is given. The one above is made up.
- `alerts` can be left out. [docs/DESIGN.md](docs/DESIGN.md#settings-file) lists every number with its range.

The file is outside the game's folder, so the mod folder can be shared without the token. Without the file the mod only logs. Errors in it are written to `MelvorModLoader.log`.

## After a game update

Make new reference copies from the new DLL and replace the ones on the factory's box and on `ngf-ci-ca1`. `just check` then shows every name that changed.

## Credits

The plugin runs on [Melvor Mod Loader](https://github.com/falorfrozen-cmd/MelvorModLoader) by falorfrozen. Which game classes to read was learnt from it and from [MI2 Notifications](https://github.com/realisotope/MI2_Notifications). Not affiliated with Games by Malcs or Jagex.

## Licence

MIT, for the code in this repository. See [LICENSE](LICENSE). It does not cover the game, Melvor Mod Loader or their DLLs.
