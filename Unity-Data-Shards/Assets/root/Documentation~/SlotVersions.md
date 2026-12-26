# Slot Versions

Interfaces: `IVersionedSaveLayout`, `IMovableStorage` (namespace `Saesentsessis.Persistence.Core`); used through
[`SaveManager`](SaveManager.md)

A slot can keep **versions** of itself next to the live save: the previous save (`old`) and any number of backups. Both
shipped layouts implement `IVersionedSaveLayout`, so every `SaveManager` built on them can keep, list, load, restore and
delete versions. The package ships the mechanism only. Nothing is kept unless a call asks for it, and which saves to
keep, how many and how often (timed backup rotation, autosave slots, quick saves) is your game's policy, built on the
calls below.

## Overview

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Core;

// Save, keeping what the slot held before as "old".
await manager.SaveAsync("hero", store, new SaveOptions(keepPreviousAs: SlotVersionNames.Previous));

// "Back up now": copy the live save to a dated backup, without saving.
await manager.CopyToVersionAsync("hero", SlotVersionNames.Backup("manual", DateTime.UtcNow));

// What is there.
var versions = new List<SlotVersionInfo>();
await manager.ListVersionsAsync("hero", versions);

// Look at one, or make it the live save again (the backup stays).
var shards = await manager.LoadVersionAsync("hero", SlotVersionNames.Previous);
await manager.RestoreVersionAsync("hero", SlotVersionNames.Previous);
```

- **A version is a whole save** under the key `slot/<version>`, in the same format as the live save, so it loads,
  migrates and decodes like one.
- **`LoadAsync` never falls back to a version.** A corrupted live save throws, as before; trying versions is the caller's
  decision (the Backups sample's `LoadOrRestoreAsync` does it).
- **Deleting a slot deletes its versions**, before the save itself: a crash part way leaves the save whole, never
  versions without a save (which the next game in that slot would take for its own).
- **A plain `SaveAsync` leaves every version alone.**
- **Each version carries its own [metadata file](SlotMetadata.md)**, when its save had one, so a backup list can show
  what each backup holds.

## Version names

| Name                                  | Made with                              | Meaning                                                              |
|---------------------------------------|----------------------------------------|----------------------------------------------------------------------|
| `old`                                 | `SlotVersionNames.Previous`            | The save the slot held before its last keeping save.                 |
| `backup_<tag>-<yyyyMMdd-HHmmss>`      | `SlotVersionNames.Backup(tag, time)`   | A backup. The tag (1 to 32 ASCII letters and digits) says what made it (`auto`, `manual`, `quick`...); the time is UTC. |

A backup's time comes from its name, so a listing sorts and dates backups without reading them. For the same reason
backups are found only by listing, so **backup names need a storage that can list its keys**: over one that can't
(PlayerPrefs on some platforms, a custom storage), keeping, copying or renaming to a backup name throws
`NotSupportedException`, and only `old` can be kept. Seconds are the
resolution: two backups with one tag in the same second share a name, and the second replaces the first.

**Reserved slot names.** Slot names may nest with `/`, so the slot `chapter/old` and the previous version of the slot
`chapter` would be the same key. Every `SaveManager` call therefore refuses a slot whose last segment (after a `/`) is
`old` or has the backup shape, in any letter case, with `ArgumentException`. This holds whether or not you keep
versions, so turning backups on later never strands a slot. A slot without `/` may be called anything, `old` included.

## Scripting

| `SaveManager` member                                     | Description                                                                                                       |
|----------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------|
| `SupportsVersions`                                       | Whether the layout implements `IVersionedSaveLayout`. The other members throw `NotSupportedException` when not.   |
| `SaveAsync(slot, shards, new SaveOptions(keepPreviousAs: version), ct)` | Saves, keeping the previous save as `version` (replacing it). Returns whether there was one to keep. |
| `LoadVersionAsync(slot, version, ct)`                    | Loads a version like `LoadAsync` loads the live save. `SaveNotFoundException` when there is no such version. `TryLoadVersionAsync` returns a [`LoadResult`](SaveManager.md#loading-without-exceptions) instead of throwing.  |
| `ListVersionsAsync(slot, destination, ct)`               | Appends a `SlotVersionInfo` per version (name, UTC time, size). Needs a storage that can list.                    |
| `CopyToVersionAsync(slot, version, ct)`                  | Copies the live save to `version` without saving. False when the slot has no save.                                |
| `CopyVersionAsync(slot, from, to, ct)`                   | Copies a version (or the live save, `from` null) to another, replacing it.                                        |
| `RenameVersionAsync(slot, from, to, ct)`                 | Renames a version, replacing `to`. False when there is no `from`.                                                 |
| `RestoreVersionAsync(slot, version, keepPreviousAs, ct)` | Makes a version the live save; the version stays. Keeps the live save as `keepPreviousAs` when given.             |
| `DeleteVersionAsync(slot, version, ct)`                  | Deletes a version; a missing one is not an error.                                                                 |

`SlotVersionInfo.TimestampUtc` is a backup's time from its name. For `old` it is the storage's modification time, or,
where the storage reports none (Cloud Save), the time in the save's own header (one read, remembered until a version of
that slot changes). `Size` is the version key's size: for `MultiFileSaveLayout` the envelope only, since shard files are
shared.

### Restoring

`RestoreVersionAsync` checks the version before it changes anything: single-file verifies the file's checksum,
multi-file reads the envelope and every shard file it names. A damaged version throws `SaveCorruptedException` and the
live save stays.

- `keepPreviousAs` null replaces the live save. Given, the live save becomes that version, and naming the restored
  version there swaps the two (an undo you can undo).
- **Shards you loaded before the restore are stale.** Load the slot again before saving it. If a game saves its old
  shards anyway, `MultiFileSaveLayout` writes every shard on that save (it reports no persisted shards until the next
  load or save), so the result is the in-memory state, never a mix with the restored files.

## Cost per layout and storage

| Operation                  | `SingleFileSaveLayout`                                    | `MultiFileSaveLayout`                                     |
|----------------------------|-----------------------------------------------------------|-----------------------------------------------------------|
| Keeping save, `FileStorage` | a rename, **no extra I/O**                               | the envelope renamed; replaced shard files are kept       |
| Keeping save, other storage | one extra read and write of the whole save              | one extra read and write of the envelope                  |
| Copy / rename / restore    | one file (`FileStorage` copies or renames on disk)        | one envelope; no shard file is copied                     |
| Disk space per version     | a full save                                               | the envelope plus the shards that changed since           |

Over a storage that implements `IMovableStorage` (`FileStorage`, and `TransformStorage` over it) versions are made by
renaming and copying files on disk. Over any other storage the layouts read the value and write it under the new key
(`StorageKeyOperations`). `TransformStorage` moves and copies the stored bytes as they are, compressed and encrypted:
the chain runs once per save, never for a version.

### Cloud Save

Cloud Save can't rename, so every version is a copy, and every version is a file:

> [!WARNING]
> - **Each kept version doubles that save's traffic.** With `SingleFileSaveLayout`, keeping `old` on every save
>   downloads the previous save and uploads it again before uploading the new one: three transfers of the save instead
>   of one. Keep versions on manual saves, or at intervals, not on every autosave.
> - **Each version is one of the player's 200 files.** A single-file slot with `old` and N backups uses N + 2 files.
>   With `MultiFileSaveLayout` a version also keeps every shard file that changed after it, so a few versions of a
>   slot with many changing shards can use up the quota quickly.
> - **Listing versions** is one request; the time of `old` costs one download, once per session and slot.

## Crash safety

A crash during any version operation leaves every key whole: the live save is the previous one or the new one, and a
version holds the save it had or the one it is being given.

- `FileStorage` keeps the previous file through the same renames as its crash-safe write (the file it moved aside
  becomes the version instead of being deleted). One window: a crash after the new save is in place but before the
  rename into the version leaves the version holding what it held before.
- Without `IMovableStorage`, the previous value is copied before the slot is overwritten, so a crash in between leaves
  it twice, never zero times.
- `MultiFileSaveLayout` deletes a shard file only once no envelope, live or kept, names it, and never reuses a
  generation a version still names. A new layout instance finds a slot's versions by listing once per slot; over a
  storage that can't list, only `old` is found that way.

## Writing your own

A custom layout opts in by implementing `IVersionedSaveLayout` (see [Custom Layouts](CustomLayouts.md)); a custom
storage that can move keys cheaply implements `IMovableStorage` (see [Custom Storages](CustomStorages.md)). Without
`IMovableStorage` every storage still works, through the copy fallback.
