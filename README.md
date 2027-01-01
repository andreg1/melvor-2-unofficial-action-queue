# Melvor Idle 2: Unofficial Action Queue

> **Unofficial fan mod.** Not affiliated with or endorsed by Games By Malcs or Jagex. Melvor Idle and
> RuneScape are trademarks of their owners. Use at your own risk; back up your save first.

Queue up skill actions and let them run back to back: *mine copper for 500 actions, then smelt bars
until the ore runs out, then train Woodcutting to level 50*. The queue runs on the game's own tick,
so it also keeps going during offline progress, including after the game was closed.

Built against game version **0.11.9-alpha.7**.

## Install

**You need:** Windows, Melvor Idle 2 on Steam, and [PowerShell 7](https://aka.ms/powershell)
(`winget install Microsoft.PowerShell`). You don't need the .NET SDK or Visual Studio.

1. **Find the game folder.** In Steam, right-click *Melvor Idle 2*, then *Manage → Browse local files*.
   It's usually `C:\Program Files (x86)\Steam\steamapps\common\Melvor Idle 2`.
2. **Put this mod in a folder named `ModSource` inside the game folder.** Choose one:
   - **With git:**
     ```powershell
     cd "C:\Program Files (x86)\Steam\steamapps\common\Melvor Idle 2"
     git clone https://github.com/andreg1/melvor-2-unofficial-action-queue.git ModSource
     ```
   - **Without git:** click **Code → Download ZIP** on this page, extract it into the game folder,
     and rename the extracted folder to `ModSource`.

   You should end up with `...\Melvor Idle 2\ModSource\build.ps1`. The scripts find the game from
   their parent folder, so the location matters.
3. **Close the game**, open PowerShell 7 in the `ModSource` folder, and run:
   ```powershell
   pwsh -ExecutionPolicy Bypass -File patch.ps1   # adds the mod-loader hook to the game DLL (backs up the original)
   pwsh -ExecutionPolicy Bypass -File build.ps1   # compiles Mods\ModLoader.dll and Mods\ActionQueue\ActionQueue.dll, then starts the game
   ```
   `-ExecutionPolicy Bypass` stops Windows from blocking scripts that came from a downloaded ZIP.
   On its first run, `patch.ps1` downloads [Mono.Cecil](https://github.com/jbevain/cecil) 0.11.6 from
   nuget.org and checks its SHA-256 before using it.
4. `build.ps1` starts the game through Steam when it's done (add `-NoLaunch` to skip that). Load
   your character: the Action Queue panel appears, minimized.

If a script fails with "access denied", run PowerShell as administrator and try again.

**Updating the mod:** run `git pull` (or download the ZIP again), close the game, and run `build.ps1` again. It starts the game when it's done.

**After a game update:** Steam overwrites the game DLL when the game updates (or when you verify
files). Close the game and run `patch.ps1` again. It detects the new original and backs it up first.

## Use

The panel appears minimized each time you load a character. Drag its title to move it, and press **+** to expand it.

1. Choose a skill and what to do in the two dropdowns at the top of the panel. Adding an entry never
   interrupts what you're doing.
   - Locked recipes are shown as "(locked)" and can still be queued. The queue skips them until they unlock.
   - Anything the game is still hiding from you is left out of the list.
   - Crafting skills preselect the recipe you have selected in the game.
   - The recipe box is a search box: what you type stays after you pick, so you can type
     "dawnsteel" once and add each Dawnsteel item in turn. The Add button names the picked recipe.
   - Each recipe shows the game's Completion Log mark for its product: a check if you've found it,
     a cross if not. Type "new" to list only the ones you haven't found ("dawnsteel new"), or "found".
2. Choose a **Stop Condition**. These are the game's own options, set up with the game's own
   item and quantity controls:
   - **Artisan skills, Cooking, Herblore:** exactly the list from the game's crafting page.
     That's Recipe Creations, Products Gained, Products Owned, Ingredients Spent,
     Ingredients Remaining and Reach Level.
   - **Firemaking:** the same, without Recipe Creations.
   - **Gathering skills:** Products Gained, Products Owned and Reach Level, plus **Actions Performed**.
   - **Every skill:** also has **None** (run until the game stops it) and **Time (minutes)**.
     Offline time counts towards minutes.
   - **Skills with a Mastery Guild:** also have these mastery options.
     - **Next Mastery Task** runs until any one unfinished Mastery Guild task for this recipe completes.
     - **Recipe Mastery Tasks** runs until every Mastery Guild task that mentions this recipe or
       its products is complete.
     - **Specific Mastery Tasks** lists the recipe's unfinished tasks with tick boxes. The entry runs
       until every task you tick is complete, then the queue moves on. Tasks you didn't tick don't stop it.
     - Picking one shows the recipe's tasks under the Stop Condition, with progress and estimates.
     - They only appear when the recipe has such tasks. (Entries added with the old
       "Next Mastery Unlock" option still work.)
   - **Until X runs out** (one per consumable in use): runs until a potion, oven mitts, catalyst or other
     toolbelt item that gets used up is gone from the skill's toolbelt, or until the selected fishing bait
     (or a hunting animal's bait) runs out in the bank. **Until any consumable runs out** appears when
     more than one is in use. Only items equipped or selected now are listed; if the item isn't there
     when the entry's turn comes, the entry is skipped.
   - The list shows how long **None** would run (until out of materials) if started now.
3. Press **Add to end** or **Add to start** (the picked recipe is named just above them).
   Add to start puts the entry where the queue goes next: right after the running entry, so it runs
   next without interrupting, or first when the queue is stopped. Repeat for as many entries as you want, then press **Start**. If the first
   entry is the action that's already running, it carries on without restarting.

The queue uses the game's own goal and condition objects to decide when an entry is done.
The panel shows live progress for the running entry, such as `(1,234/50,000)`.

Entry controls:
- **Click a row** to edit it: its skill, target, stop condition (with its values) and slayer rules
  load into the picker above, the row is marked "edit", and the add buttons become **Save changes**
  and **Cancel**. Saving replaces the entry in the same place. If the skill and target stay the same,
  progress is kept (when the stop type is unchanged) and a running entry keeps running with the new
  stop. If you pick another target for the running entry, it stops and the edited entry starts in
  its place.
- `^` and `v` reorder entries.
- `x` removes an entry.

Footer controls:
- **Skip** ends the current entry.
- **Loop** restarts from the top after the last entry.
- **Saved…** opens the saved queues:
  - type a name and press **Save** to keep the queue for later. It saves from the current entry on,
    with the current entry's progress (e.g. 616/4,800), and leaves out entries already done.
  - type a name and press **New** to build a saved queue from scratch while the current queue keeps
    running. The list switches to the new queue (a "Building saved queue" banner on top): the picker,
    row editing and `^` `v` `x` work on it, with estimates as if it started now. Status, Pause and
    Skip still control the running queue, and the minimized view shows it. **Save** stores it (it
    stays open for more changes; rename it in the banner to save a copy), **Close** goes back to the
    running queue (click twice if there are unsaved changes). An unsaved queue is kept if you close
    the game.
  - pick a saved queue and press **Load** to replace the current queue with it, or **Append** to add it to the end.
  - **Delete** (click twice) removes a saved queue.
  - Saved queues are shared by all your characters (`saved_queues.json`).
- **–** (top right) minimizes the panel to just the status, the current entry's progress and Pause/Skip. **+** expands it again.

How the queue behaves:
- If an entry can't start (missing materials, level too low), the queue skips it and shows why.
- **New versions:** once per game start the mod reads the latest version number from this GitHub
  repo (nothing about you or your save is sent). If it's newer, a gold line in the panel says so:
  click it to open this page, or `x` to hide it for that version. Updating stays manual (download,
  then run `build.ps1`). To turn the check off, set `"CheckForUpdates": false` in `ui.json` in the
  mod's data folder (the game's user data folder, under `mods\ActionQueue`; the mod logs the
  exact path at startup).
- **Pause** (and Clear, or loading a saved queue over it) also stops what the queue was doing in the game.
- If you start a different action by hand, the queue pauses and won't fight you.
- Pausing keeps the current entry's counted progress (actions, minutes, or goals like Products
  Gained), so pressing Start carries on from e.g. 616/4,800 instead of starting over.
- If you stop the current action by hand, the queue moves on to the next entry.
- **Time estimates:** each entry shows roughly how long it has left (e.g. "· ~25m"), and a line under
  the status shows the total and when the queue should finish. Estimates come from each recipe's
  action time and your current items, and switch to the measured speed once an entry has run a few
  actions. Speeds measured on earlier runs are remembered (`rates.json`), so estimates improve the
  more you use a recipe. Item amounts are a plain estimate from the recipe: its listed output and
  full ingredient cost and step count, without doubling, preservation or step skipping, so real
  runs usually do a little better. Chance drops (bird nests, seeds, gems, fishing specials) count as quantity x chance,
  the average. Luck-based mastery tasks (early breaks, instant cuts, double damage, skipped steps, preservation,
  astrology events) show an average such as "1 every ~3h" from the chance and action speed. Mastery task stops use each task's own progress (e.g. 1,787 / 2,500): "Next
  Mastery Task" shows the soonest task, "Recipe Mastery Tasks" and "Specific Mastery Tasks" the slowest. "no end" marks entries
  that only stop when you stop them. Entries are estimated in queue order: each one counts the items earlier entries
  are expected to make and use. A **red** time means the entry will run out of materials before
  its stop condition; hover the row for details (and, for mastery stops, each task's estimate). For
  "until it stops" crafting entries, hovering names the ingredient that runs out first.
- **Offline:** the queue keeps advancing while the game catches up on offline time, both after
  sleep or alt-tab and after closing the game. Whenever the game saves, the queue's position and the
  current entry's progress are saved next to it. When that save loads, the queue resumes at the
  same point before the catch-up runs. If you load a different save (an older backup or a cloud
  save), the queue loads paused.

Supported skills:
- Gathering: Woodcutting, Mining, Fishing, Thieving, Agility, Hunting, Astrology.
- Crafting: every Artisan skill, Cooking, Firemaking and Herblore.
- Combat: single monsters, dungeons and slayer tasks (see below).

Combat:
- Pick **Combat** as the skill. The target list has every monster as "Enemy (Area)", then every
  dungeon ("Dungeon: …"), then every slayer master ("Slayer tasks: …"). Monsters show the
  Completion Log check/cross for enemies you've killed before.
- Stop conditions: **Kills** (dungeons: **Dungeon Completions**; slayer: **Slayer Tasks Completed**),
  **Reach \<skill\> Level** for each combat skill (Attack, Strength, Defence, Hitpoints, Ranged, Magic,
  Prayer, Slayer), and **Products Gained / Owned** for the enemy's or dungeon's drops. There's no
  time stop for combat.
- **Slayer tasks** fight the master's current task (asking for one if there's none) and move on to
  each new task by themselves, with or without the game's auto-slayer.
- **Slayer task rules:** picking a slayer master shows its monsters with two checkboxes (monsters
  you've blocked in the game are listed as "(blocked)" without them, since they're never given as tasks).
  - **Don't fight:** if the task is that monster, the queue rerolls it (paying the reroll cost) until it
    gets one that isn't on the list. If you can't afford a reroll, or every monster is on the list,
    the entry is skipped and the row says why.
  - **Extend:** tasks for that monster are extended once (paying the extension cost). If you can't
    afford it, the task runs at its normal length.
  - Your picks are remembered per master and saved with each entry; the row shows e.g.
    "don't fight 3, extend 2".
  - **Slayer log:** hovering a slayer entry shows its log: totals, currency spent and the latest
    15 events with their times ("New task: Wolf (40 kills)", "Skipped Ghost → Wolf (40 kills), 3
    rerolls, 3,600 Slayer Coins", "Extended Black Dragon (+50 kills, net +7,500 Slayer Coins)", which is
    the whole task's Slayer Coins per kill × kills minus the extension cost, so you see whether the
    farm pays). Once
    something is rerolled or extended the row also shows the counts (e.g. "rerolled 12, extended 3").
    Events during offline progress get the game time they happened at, not the time the game caught up. The log belongs to the queue entry (all tasks it fights, not one log per monster) and is kept
    across restarts.
    Every event is also appended to `slayer_<character>.log` in the mod's data folder (next to the
    queue file), for the full history.
- **If you die**, the queue pauses ("Paused: you died …") instead of starting the next entry.
  Check your food and gear, then press Start.
- A monster entry pauses the queue if the game's auto-slayer switches you to another enemy (it
  looks like you picked another enemy). Use a slayer entry for slayer tasks.
- Combat times are measured only: an entry shows "?" until it has run a few kills (or a fight
  against that enemy was measured before).

Each character's queue is saved to
`%APPDATA%\Games By Malcs\Melvor Idle 2\mods\ActionQueue\queue_<character>.json`.

## Uninstall

- **Turn off just this mod:** create an empty file named `disabled` in `Mods\ActionQueue\`.
- **Remove everything:** run `pwsh -File patch.ps1 -Restore`, or verify the game files in Steam,
  then delete the `Mods` folder.

## How it works

The game is Godot 4 + C# (.NET 10) and has no official mod support, so:

- **`patch.ps1`** uses Mono.Cecil to add one method to `GamesByMalcs.Melvor2.Main` and call it at the
  start of `Main._Ready()`. That method loads `Mods\ModLoader.dll` into the game's own
  AssemblyLoadContext. If anything fails, it logs the error and the game starts normally.
- **`ModLoader`** loads every DLL in `Mods\<name>\` and calls any `public static void ModInit(Main main)`
  it finds. Other mods can use the same loader.
- **`ActionQueue`** follows `Main.State` to find the running `Game`. It adds a ticking entity to
  `Game.TickingEntities`, and it counts completed actions from the game's `EventBus.ActionPerformed`.
  Each skill has a small adapter in `Adapters.cs` that knows how to capture the current target and
  restart it using the game's own public methods, such as `SelectTree`, `SelectRock` and `SelectRecipe` + `StartCreating`.

No .NET SDK is needed. `build.ps1` uses the Roslyn compiler bundled with PowerShell 7 and compiles
against the game's own assemblies. Logs go to `%APPDATA%\Games By Malcs\Melvor Idle 2\logs\godot.log`
and are prefixed with `[ModLoader]` and `[ActionQueue]`.

## Caveats

This modifies the game client of an alpha game that has cloud saves. Use it at your own risk.
The queue only calls the same methods the game's own buttons call, but a game update can rename
things. If the log shows `[ActionQueue]` errors after an update, the adapters need updating.

## License

MIT; see [LICENSE](LICENSE). This repository contains no game code or assets.
