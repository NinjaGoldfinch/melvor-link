# CLAUDE.md

- `just check` is the gate. A change must pass it. Run it as `timeout 300 just check < /dev/null`.
- A `dotnet build` of your own needs `--no-restore -m:1 -p:UseSharedCompilation=false`. Without `-m:1` it fails in the sandbox with "0 Error(s)".
- Put a time limit on any command that builds or tests, and keep it apart from commands that write files.
- Never commit a DLL, or code copied out of the game or from another mod. Melvor Mod Loader's licence allows small, credited excerpts only.
- **You cannot run the game.** Compiling proves that names exist, not that values are right. Say in the pull request what the owner must look at in the game, as a short list.
- Put logic in `mod/Core`, with tests. `mod/Plugin` only reads the game and calls Core.
- The network's thread never touches a game or Godot object. Reads happen in the loader's `Frame` event.
- A handler of a game event never throws, never blocks and can run on the game's background thread.
- The mod only reads the game. No message may change the game. The mod writes in one place only, its own folder MelvorLink in the application data folder, to save settings.json there, and only when the player saves in the mod's own window. No message from the bridge and no game event may cause a write.
- Compare ids, never names: names are translated.
- A pull request adds its line to the changelog of the part it changes, under `## Unreleased`, and never to another's: `mod/CHANGELOG.md` for what a player sees in the mod, `bot/CHANGELOG.md` for what a reader of the card sees, `bridge/CHANGELOG.md` for what changes for whoever runs the bridge.
- A change to a message changes `contract/examples` in the same pull request, so both sides' tests see it.
- Tests use no network and do not sleep.
- British spelling. No AI attribution in commits, pull requests or documents.
