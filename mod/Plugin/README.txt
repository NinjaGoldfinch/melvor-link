MelvorLink for Melvor Idle 2

What it does
Watches your character and writes alerts (death, low food, ammo or runes,
idle, farming, ranching, a full bank) to a log. With a settings file it also
sends them to a melvor-link bridge, which can pass them on to Discord.
It only reads the game. It never changes the game or your save.

You need Melvor Mod Loader.

Install
Close the game. Extract this zip into the game folder, so that the files are
in mods\MelvorLink. Start the game.

Update
Close the game and extract the new zip over the old files.

Remove
Close the game and delete the folder mods\MelvorLink. Delete
%APPDATA%\MelvorLink too if you no longer want your settings.

Settings (optional)
The file is %APPDATA%\MelvorLink\settings.json. Make it yourself and edit it
in an editor such as Notepad. Example, with a made-up token:

{
  "address": "ws://127.0.0.1:8790",
  "token": "example-token-not-real"
}

Use the address and token that whoever runs your bridge gives you. Keep the
token to yourself. Without the file the mod only writes to the log.

Log
MelvorModLoader.log in the game folder.
