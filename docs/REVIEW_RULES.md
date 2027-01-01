# Review rules

The owner's standing rules for the factory's plan reviewer and pull request reviewer. The factory reads this file at the commit a task starts from, so a change applies to tasks started after it is merged. One rule per bullet.

- No agent can see the game's code or run the game. A claim about what a game value means must be in docs/DESIGN.md or in the task's text. Any other claim is a guess: the plan says so, and the pull request lists it for the owner to check in the game.
- A build proves that a name exists, not that it means what it says. Where the game has the same name on two objects, such as `plot.CanPlant` and `plot.State.CanPlant`, check in docs/DESIGN.md that the right one is read.
- The pull request says what the owner must look at in the game, as a short list: the screen to open, the field in the log and what they should show.
- A plan or change that learns something new about the game adds it to docs/DESIGN.md in the same pull request, and says whether it was read in the code, seen in the game or assumed.
- Refuse any call that changes the game, a save or a game setting, and any message that could cause one.
- The mod writes in one place only, its own folder `MelvorLink` in the application data folder, to save `settings.json` there when the player saves in the mod's own window. Refuse any creating, changing or deleting of a file outside that folder, and any write that a message from the bridge or a game event could cause.
- Refuse a token or an address in a log line, a reason, an exception's text or a `ToString`.
- Game and Godot objects are used only in the `Frame` event. Refuse a change that hands one to another thread or keeps one in a snapshot: a snapshot holds plain values, and its lists are built at once.
- A handler of a game event never throws, never blocks and does not assume the game's main thread: offline progress raises events on another one.
- Logic is in `mod/Core` with tests. A condition, a sum or a threshold in `mod/Plugin` that could be in Core is a finding.
- Time comes in as a value. A test that sleeps, reads the clock or uses the network is a finding.
- An alert says once that a problem began and once that it ended. A test covers both, and also a value that moves back and forth across its limit.
- An alert must not fire for something the game handles by itself, such as low health while there is food to eat. Check what the player would have to do about it.
- Ids are compared, never names.
- A changed message changes `contract/examples` in the same pull request. A field is null, not missing, when it does not apply.
- Refuse a DLL, or code copied out of the game or from another mod, in any file, documents and tests included. Names and a description in our own words are fine.
