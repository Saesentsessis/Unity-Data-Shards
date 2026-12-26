# Backups

A save policy built on Unity Data Shards' [slot versions](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotVersions.md): every save keeps
the previous one as `old`, timed automatic backups rotate behind it, a manual backup is one call, and a load falls back
to `old` or the newest backup that still loads. It uses only `SaveManager`'s public calls, so copy it and change what your game
needs.

## What it keeps

With `BackupPolicy.Default`:

- **`old`**: the save before the last one, replaced on every save.
- **Up to 4 automatic backups** (`backup_auto-<yyyyMMdd-HHmmss>`, UTC). One is made when the newest is at least
  2 hours old. The newest is kept for good only when it is 12 hours newer than the one before it, otherwise the next
  backup replaces it. A slot saved regularly ends up with one backup at most 2 hours old and three 12 hours apart.
- **Manual backups** (`backup_manual-<time>`) and **damaged saves** (`backup_damaged-<time>`) are never pruned.

A backup's name holds the time it was made. It is `old` renamed, so it holds the save before the previous one (the
previous one becomes the new `old`), and a slot's first backup appears on its third save. With Keep Previous off, a
backup is the previous save itself.

## Usage

```csharp
using Saesentsessis.Persistence.Samples.Backups;

var saver = new BackupSaver(manager, BackupPolicy.Default);

// Manual and quick saves leave a history. A metadata file (what a load screen shows) is optional,
// and every kept version carries its own.
await saver.SaveAsync("world", store, summaryBytes);

// A "Back up now" button.
await saver.BackUpNowAsync("world");

// Load, falling back to old, or else the newest backup that loads, when the live save is damaged.
var load = await saver.LoadOrRestoreAsync("world");

if (load.WasRestored)
    Debug.LogWarning($"The save was damaged; restored '{load.RestoredFrom}'.");
```

Save autosaves that rotate through their own slots through the `SaveManager` directly: those slots are their own
history, and keeping versions of them costs storage for nothing.

`BackupPolicy` is serializable, so it can sit in a `MonoBehaviour` or `ScriptableObject` and be tuned in the Inspector:

| Setting                 | Meaning                                                                       | Default |
|-------------------------|-------------------------------------------------------------------------------|---------|
| Keep Previous           | Keep the save before the last one as `old`.                                   | on      |
| Max Auto Backups        | Automatic backups kept per slot; 0 turns them off.                            | 4       |
| First Backup After      | A backup is made when the newest is at least this old (seconds).              | 7200    |
| Backup Interval         | Older backups are kept at least this far apart (seconds).                     | 43200   |
| Keep Damaged            | Keep a live save that failed to load when a version replaces it.              | on      |

## Costs

- **`FileStorage`:** keeping `old` and rotating it into a backup are file renames: no extra I/O per save.
- **Cloud Save and PlayerPrefs:** every kept version is a copy. Keeping `old` downloads and uploads the previous save
  again on every save, and each version is one of the player's 200 Cloud Save files. Turn `Keep Previous` off there,
  or save through `BackupSaver` only for manual saves.
- The slot's backups are listed once per slot per `BackupSaver`; after that it keeps track itself.

## Requirements

- A `SaveManager` whose layout keeps versions: `SingleFileSaveLayout` or `MultiFileSaveLayout`.
- A storage that can list its keys (every shipped storage; PlayerPrefs only where its listing works).

## Tests

`Tests/` holds this sample's tests. They compile only in a project with the Test Framework installed, and appear in
the Test Runner (PlayMode) once the sample is imported.
