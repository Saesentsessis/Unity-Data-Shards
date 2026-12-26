# Autosave

Saves a shard list on its own: on a timer, when the application pauses, loses focus or quits, and when asked. The
last few autosaves are kept as [slot versions](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotVersions.md)
of one slot, so the newest is always that slot's live save. Blockers hold triggers back while the game is in a state
that mustn't be saved, and a window shows who blocks what. It uses only `SaveManager`'s public calls, so copy it and
change what your game needs.

## Requirements

- **`com.saesentsessis.unity-collections-specialized` 0.4.0 or newer** (the savers and blockers live in its
  generational tables). Without it the project stops with a compile error that says so. Add it from OpenUPM:

  ```json
  "scopedRegistries": [
    { "name": "package.openupm.com", "url": "https://package.openupm.com", "scopes": [ "com.saesentsessis" ] }
  ],
  "dependencies": {
    "com.saesentsessis.unity-collections-specialized": "0.4.0"
  }
  ```

- A layout that keeps versions (`SingleFileSaveLayout` or `MultiFileSaveLayout`) and a storage that can list its keys
  (every shipped storage; PlayerPrefs only where its listing works), unless `MaxAutosaves` is 1.

## Usage

```csharp
using Saesentsessis.Persistence.Samples.Autosave;

// Every 5 minutes, on pause and on quit; the last 3 autosaves are kept.
var saver = AutoSaver.Create(manager, store, AutoSaveSettings.Default,
    static (self, destination) => WriteSummary(destination));   // the metadata file, optional

saver.Completed += result => Debug.Log($"Autosaved ({result.Trigger}).");
saver.Failed += failure => Debug.LogException(failure.Exception);

// Hold triggers back while the game mustn't be saved. Blockers stack, per trigger.
using (saver.Block(AutoSaveTriggers.All, "cutscene"))
    await PlayCutsceneAsync();

// Pausing and resuming are reported by the game (only a MonoBehaviour receives them).
void OnApplicationPause(bool paused) => AutoSaver.NotifyPaused(paused);

// A "Save" button, or a checkpoint: saves now and starts the timer again.
await saver.SaveNowAsync();

// When the session ends.
saver.Dispose();
```

Loading: `manager.LoadAsync("autosave")` is the newest autosave; `manager.ListVersionsAsync("autosave", list)` lists
the older ones (`backup_auto-<time>`, the time each was replaced), and `LoadVersionAsync` loads one.

## Triggers

| Trigger     | When                                                                                     |
|-------------|------------------------------------------------------------------------------------------|
| `Interval`  | After `Interval` of unscaled time without an autosave. A blocked timer pauses, then continues. Time the application spent suspended doesn't count. |
| `Pause`     | `AutoSaver.NotifyPaused(true)`. On mobile, the last reliable moment before the OS may end the app. |
| `FocusLoss` | `Application.focusChanged` to false. Off by default: on desktop it saves on every alt-tab. |
| `Quit`      | `Application.wantsToQuit`. Players only; mobile platforms usually end the app without it.  |

**Pause and quit save immediately** where the manager can (`SaveManager.SupportsImmediateSave`: `FileStorage` except
on WebGL, `PlayerPrefsStorage`): the save is on storage before the call returns. Unity runs no further frame while a
mobile app is in the background, so an async save started there would only finish after the player comes back. The cost
is one blocked frame: serialization and the write run on the main thread. Elsewhere (Cloud Save, WebGL) they save
asynchronously: a pause save finishes over the next frames, and a quit is held back until its save is done.

> [!WARNING]
> An immediate save needs the slot to itself, and without *Safe Concurrency* the whole `SaveManager`. When another
> operation is running at that moment, the pause save falls back to the async one. So leave `FocusLoss` off on mobile:
> focus is lost right before the pause, and its async save is then in the way.

Autosaves of one saver never overlap: the triggers that fire during one run together, once, after it, unless a blocker
holds them by then. `SaveNowAsync` ignores blockers and waits for an autosave in progress. Every autosave that goes
through restarts the timer, and so does calling `SaveNowAsync`. A failed autosave raises `Failed` and the next trigger
tries again; a failed delete of an old autosave is logged and retried after the next one. Cancelling `SaveNowAsync`
throws and raises nothing.

## Blockers

`saver.Block(triggers, reason)` returns an `AutoSaveBlocker`; dispose it to release. It carries its saver, so whoever
holds it needs nothing else. Disposing twice, or after the saver, does nothing.

**Window/Saesentsessis/Persistence/Autosave** lists every saver in play mode, when its timer saves next, how many of its
triggers are on and blocked, and, unfolded, who blocks each: the reason and the calling member, file and line (click it
to open the code). Those are recorded in the Editor and under `ENABLE_PERSISTENCE_INTEGRITY_CHECKS`; a player without
the define keeps only the blockers themselves. In the Editor, blockers of live savers that were never released are
reported as warnings when play mode ends.

## Settings

`AutoSaveSettings` is serializable for the Inspector:

| Setting             | Meaning                                                                  | Default                     |
|---------------------|--------------------------------------------------------------------------|-----------------------------|
| Slot                | The slot every autosave saves to.                                        | `autosave`                  |
| Interval Seconds    | Whole unscaled seconds between timed autosaves (`TimeSpan Interval` in code). | 300                    |
| Max Autosaves       | Autosaves kept, the live save included; 1 keeps no versions.             | 3                           |
| Triggers            | What makes it save.                                                      | Interval, Pause, Quit       |
| Tag                 | The tag in the kept versions' names (`backup_<tag>-<time>`).             | `auto`                      |

## Costs

- **`FileStorage`:** keeping the previous autosave is a rename, and `MultiFileSaveLayout` versions share shard files,
  so an autosave writes what changed. Cloud Save and PlayerPrefs copy the previous save for each kept version.
- The slot's versions are listed once per saver, on its first async autosave or clean-up. An immediate autosave deletes
  no old versions. The next async one does, and so does a clean-up 5 seconds after a saver is created and after each
  resume, so short mobile sessions don't pile them up. It runs only where the manager saves immediately.
- Saving the same shard list to another slot (a manual save) makes the next autosave with `MultiFileSaveLayout` write
  every shard: the other save cleared flags the autosave slot hasn't received.
- Main thread only. Nothing is allocated per frame; an autosave allocates its version name. An `AutoSaver` is 8 bytes,
  an `AutoSaveBlocker` 16, and a saver's native state 32.
- Leaving play mode clears the savers but keeps their generations, so with domain reload off a handle left in a static
  field never matches a saver of the next session.

## How it is built

| Type | Job |
|------|-----|
| `AutoSaveRuntime` | The only static state: what handles and triggers call. `.Lifecycle` holds what Unity calls. |
| `SaverTable`, `AutoSaverState` | The savers, by generational handle. |
| `AutoSaveTimers` | The running timers; a blocked one leaves the list. |
| `BlockerTable`, `TriggerBlockCounts`, `BlockerJournal` | Blockers, their counts per trigger, and who holds them. |
| `AutoSaveSession` | One saver's autosaves, one at a time, and its events. |
| `AutoSaveVersionRing` | The kept autosaves of one slot. |
| `AutoSaveQuitGate` | Holds a quit back until its autosaves are done. |
| `AutoSavePlayerLoop` | The tick at the end of the PlayerLoop's Update phase. |

## Tests

`Tests/` holds this sample's tests. They compile only in a project with the Test Framework installed, and appear in
the Test Runner (PlayMode) once the sample is imported.
