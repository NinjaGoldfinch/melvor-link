# melvor-link

Sends what a Melvor Idle 2 character is doing to Discord: alerts as they happen (death, low food or ammo, idle, farming, ranching, a full bank) and a status when asked. The mod only reads the game. It never changes it.

**Status:** early. The mod logs snapshots and alerts to `MelvorModLoader.log`. With a settings file it also connects to a bridge and sends it both. The bridge passes alerts on, reports when the game has gone, and answers `/status` in Discord with each player's own game. A second program, the bot, keeps a card with the owner's status in a Discord channel; it has a release and a unit, but has not yet been tried against Discord. [docs/PLAN.md](docs/PLAN.md) has what comes next.

```text
Melvor Idle 2 (PC)          bridge                     Discord
  mod  ---- WebSocket --->  alerts --> ninja-notify --> channels
                            /discord <---- HTTPS ------ /status, from each player
                            /card <------- loopback --- bot ---- HTTPS ---> one message in a channel
```

| Part | What it is |
|---|---|
| `mod/Core` | C#, no game reference: messages, thresholds, connection logic. Tested without the game |
| `mod/Plugin` | C#, the Melvor Mod Loader plugin. Thin: reads the game and calls Core |
| `bridge` | Rust: takes the mod's WebSocket, forwards alerts to `ninja-notify`, answers `/status`, gives the owner's status card on loopback |
| `bot` | Rust: asks the bridge for the card and keeps one Discord message equal to it |
| `contract/examples` | Example messages, read by the tests of both sides |

- [docs/DESIGN.md](docs/DESIGN.md): the decisions, and what was read in the game's code
- [docs/PLAN.md](docs/PLAN.md): the tasks, in order

## Checking a change

`just setup` once, with network. Then `just check`, which needs none.

The plugin compiles against three DLLs in `/opt/melvor-refs`: a reference copy of the game's (names and signatures, no code), Melvor Mod Loader's and Godot's. They are not in this repository and must never be: others own them.

## CI

`ci.yml` runs the same `just check` on `ngf-ci-ca1`, through a runner of this repository's own with the label `ci`, for pull requests, `main` and tags. `release.yml` also builds and tries the release there for a pull request that touches what a release is made of, and publishes nothing. That server needs the .NET 10 SDK and `/opt/melvor-refs`, both put there by hand, as on the factory's box, and also a C compiler, `musl-tools` (the bot's TLS compiles C), `file`, `curl`, `jq` and `shellcheck`. The workflow adds the musl target itself. No Windows runner is needed: the mod's DLL is the same whichever system builds it.

`release.yml` builds and publishes a tag's release of the bridge and the bot, and `deploy.yml` deploys one of them at a time (`prod` the bridge, `prod-bot` the bot), on a second runner, with the labels `self-hosted`, `linux` and `proxmox`: Debian 13 on x86_64, with rustup, `musl-tools`, `jq`, `gh`, `file`, `curl` and `shellcheck`, a user without sudo, and no .NET.

`mod-release.yml` makes the mod's release. Its build job runs on `ngf-ci-ca1`, for a `mod-v*` tag and for a pull request that touches what the mod's release is made of, which publishes nothing. For a tag only, its `release` and `announce` jobs run on the `proxmox` runner.

Both runners are the owner's own machines, and a pull request can change the workflow it runs. So while the repository is public, two things outside it must stay as they are:

- On GitHub, under Settings, Actions, General: "Require approval for all external contributors". Approving a run means running that person's code on `ngf-ci-ca1`, which also builds the mod's releases. Read the whole change first, above all workflows, scripts, build files and new packages.
- On `ngf-ci-home`, the machine behind the label `proxmox`: a guard that runs before each job of this repository's runner. It lets through `v*` and `mod-v*` tags and a deploy started from `main`, and stops every other job. [docs/DESIGN.md](docs/DESIGN.md#release-and-deploy) has how.

## Installing on the PC

Needs Melvor Mod Loader.

1. Close the game.
2. Download `MelvorLink-<version>.zip` from the newest release named `Mod <version>`.
3. Extract it into the game folder, so that the files are in `mods\MelvorLink`. To update, extract the newer zip over the old files.
4. Start the game, and look for `Mod loaded: MelvorLink <version>` in `MelvorModLoader.log` in the game folder.

The settings stay through an update, because they are outside the game's folder.

### Building it yourself

Needs the .NET 10 SDK too. Close the game first.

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

## Releasing the mod

The mod has its own version and tags, apart from the one that the bridge and the bot share ([deploy/README.md](deploy/README.md#release)).

1. In a pull request, rename `## Unreleased` in `mod/CHANGELOG.md` to the new version, such as `## 0.3.0`, and raise `<Version>` in `mod/Plugin/MelvorLink.csproj` to it. Run `scripts/changelog-section.sh mod/CHANGELOG.md 0.3.0` there: it prints the release's notes, or says what is wrong.
2. Merge it.
3. Tag that commit on `main` and push the tag: `git tag mod-v0.3.0 && git push origin mod-v0.3.0`.

`mod-release.yml` then publishes the release, which GitHub does not mark as the latest, and posts its notes to Discord. Running its `announce` job again posts again. A failed run can leave a draft release: delete it by hand before running it again.

Before the first tag, on GitHub, in this order:

1. Make the rule `Release tags` cover `mod-v*`. This must hold before the secret is stored: a tag runs the workflow file of its own commit, so until then anyone who can push a tag can read the webhook's address and get the job with `contents: write`.
2. Make the environment `announce`, limited to the tags `mod-v*` and the branch `main`. Make it before the first run: GitHub otherwise makes it by itself, without limits.
3. Only then put the address of a Discord webhook in it as the secret `DISCORD_ANNOUNCE_WEBHOOK`, in the browser. Without the secret nothing is announced.

## Running the bridge

It runs on the same server as `ninja-notify`. It builds and runs on Linux only. [deploy/README.md](deploy/README.md) has how it is released and deployed there. It reads its settings from the environment only:

| Variable | Value |
|---|---|
| `MELVOR_BRIDGE_TOKEN` | the token of the owner's mod, the same as `token` in that mod's settings |
| `MELVOR_BRIDGE_NOTIFY_TOKEN` | the bridge's sender token for `ninja-notify` |
| `MELVOR_BRIDGE_NOTIFY_URL` | `http://127.0.0.1:8490/v1/events`: `http://` to the same computer only |
| `MELVOR_BRIDGE_LISTEN` | optional, `127.0.0.1:8790` |
| `MELVOR_BRIDGE_GONE_SECONDS` | optional, 300: how long without a new snapshot until the game counts as gone |
| `MELVOR_BRIDGE_PLAYERS` | optional, the other players' names, such as `alice,bob` |
| `MELVOR_BRIDGE_PLAYER_<NAME>_TOKEN` | the token of each listed player, with the name in capitals |
| `MELVOR_BRIDGE_DISCORD_PUBLIC_KEY` | optional, the Discord application's public key. It turns `/status` on |
| `MELVOR_BRIDGE_DISCORD_OWNER` | the owner's Discord user id, with the public key only |
| `MELVOR_BRIDGE_PLAYER_<NAME>_DISCORD` | each listed player's Discord user id, with the public key only |
| `MELVOR_BRIDGE_CARD_TOKEN` | optional, a token of its own for a program on the same server. It turns `GET /card` on |
| `MELVOR_BRIDGE_CARD_LISTEN` | optional, `127.0.0.1:8791`: loopback only, not the address of `MELVOR_BRIDGE_LISTEN`, with the card's token only |

Tokens go in a file, never in a typed command: a command line shows in the process list and stays in the shell's history. First make the file empty and readable by its owner only, then put the values in with an editor:

```sh
(umask 077; touch bridge.env); chmod 600 bridge.env
```

```sh
MELVOR_BRIDGE_TOKEN=example-token-not-real
MELVOR_BRIDGE_NOTIFY_TOKEN=example-token-not-real
MELVOR_BRIDGE_NOTIFY_URL=http://127.0.0.1:8490/v1/events
```

The tokens above are made up, and the bridge refuses that value. A token is 32 to 1024 letters, digits and `-._~+/=`, and all must differ; `openssl rand -hex 32` makes one.

Other people can use the same bridge, each with a token of their own. A name is 1 to 16 lower-case letters and digits and starts with a letter; at most 15 are listed, and the owner is not one of them. Their alerts go nowhere for now: only the owner's reach `ninja-notify`. For two of them the file also has:

```sh
MELVOR_BRIDGE_PLAYERS=alice,bob
MELVOR_BRIDGE_PLAYER_ALICE_TOKEN=example-token-not-real
MELVOR_BRIDGE_PLAYER_BOB_TOKEN=example-token-not-real
```

For `/status` in Discord the file also has these, all of them or none. None is a secret. [deploy/README.md](deploy/README.md#the-discord-command-once) has how the application is made.

```sh
MELVOR_BRIDGE_DISCORD_PUBLIC_KEY=<public key>
MELVOR_BRIDGE_DISCORD_OWNER=<the owner's Discord user id>
MELVOR_BRIDGE_PLAYER_ALICE_DISCORD=<alice's Discord user id>
MELVOR_BRIDGE_PLAYER_BOB_DISCORD=<bob's Discord user id>
```

For a program on the same server that shows the owner's status, the file also has these two. The second can be left out.

```sh
MELVOR_BRIDGE_CARD_TOKEN=example-token-not-real
MELVOR_BRIDGE_CARD_LISTEN=127.0.0.1:8791
```

`GET /card` there, with `Authorization: Bearer <the card's token>`, gives the embed of the owner's `/status` as JSON, or 204 while nothing has come from the game. It is a listener of its own: never point the tunnel at it. [docs/DESIGN.md](docs/DESIGN.md#the-card) has the rest.

Then:

```sh
cargo build --release -p melvor-bridge
set -a; . ./bridge.env; set +a
./target/release/melvor-bridge
```

A service manager can read the same file, as with systemd's `EnvironmentFile=`. `GET /healthz` answers JSON with the version, such as `{"ok":true,"version":"0.2.0"}`. When the bridge runs on a server, `address` in the mod's settings is the tunnel's `wss://` address. [docs/DESIGN.md](docs/DESIGN.md#the-bridge) has its limits.

## Running the bot

It runs on the same server as the bridge, and needs the bridge's [card](#running-the-bridge) turned on. It is a client of Discord's HTTP API only, so Discord shows it as offline. It is released with the bridge and deployed by itself ([deploy/README.md](deploy/README.md#the-bot-once)). Building it needs a C compiler, and `musl-gcc` for a static musl build.

Make an application of its own in Discord's developer portal, add its bot to the server, and let it view the channel, send messages and embed links there. It reads its settings from the environment only:

| Variable | Value |
|---|---|
| `MELVOR_BOT_DISCORD_TOKEN` | the bot token. A secret |
| `MELVOR_BOT_CHANNEL` | the channel's id |
| `MELVOR_BOT_CARD_URL` | `http://127.0.0.1:8791/card`: `http://` to a loopback IP address only |
| `MELVOR_BOT_CARD_TOKEN` | the same as `MELVOR_BRIDGE_CARD_TOKEN` |
| `MELVOR_BOT_LISTEN` | optional, `127.0.0.1:8792`: loopback only, for `GET /healthz` |
| `STATE_DIRECTORY` | a folder it can write, where it keeps the message's id. systemd sets it |

Put the tokens in a file as for the bridge, never in a typed command:

```sh
(umask 077; touch bot.env); chmod 600 bot.env
```

```sh
cargo build --release -p melvor-bot
set -a; . ./bot.env; set +a
./target/release/melvor-bot
```

[docs/DESIGN.md](docs/DESIGN.md#the-bot) has when it edits, and its limits.

## After a game update

Make new reference copies from the new DLL and replace the ones on the factory's box and on `ngf-ci-ca1`. `just check` then shows every name that changed.

## Credits

The plugin runs on [Melvor Mod Loader](https://github.com/falorfrozen-cmd/MelvorModLoader) by falorfrozen. Which game classes to read was learnt from it and from [MI2 Notifications](https://github.com/realisotope/MI2_Notifications). Not affiliated with Games by Malcs or Jagex.

## Licence

MIT, for the code in this repository. See [LICENSE](LICENSE). It does not cover the game, Melvor Mod Loader or their DLLs.
