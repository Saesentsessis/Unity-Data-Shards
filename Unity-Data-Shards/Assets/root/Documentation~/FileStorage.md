# File Storage

Class: `FileStorage` (namespace `Saesentsessis.Persistence.Storage`), created with `new FileStorage(rootDirectory, fileExtension)`
or from a `FileStorageDescriptor`

The default storage: each key is a file under one root folder. Writes are crash-safe, reads go straight into native
memory, and it works on every platform Unity builds for, WebGL included.

## Overview

A storage is the bottom of the pipeline: it stores bytes under string keys. The [layout](SingleFileSaveLayout.md)
decides the keys; `FileStorage` turns each one into a file at `<root>/<key>.<extension>`.

```csharp
using System.IO;
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using UnityEngine;

// <persistentDataPath>/slot-1.save
var storage = new FileStorage();

// <persistentDataPath>/Saves/slot-1.dat
var custom = new FileStorage(Path.Combine(Application.persistentDataPath, "Saves"), "dat");

using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
```

- **No practical size limit.** A file can be up to 2 GB, the limit of the native buffers the pipeline uses. Reading a
  larger file throws `IOException`.
- **Nothing is copied on the way to disk.** `WriteAsync` writes straight from the buffer it is given, on a pool thread.
  With [Single File](SingleFileSaveLayout.md), that buffer is the one the shards were serialized into.
- **Reads don't block a thread.** A read goes through Unity's `AsyncReadManager` directly into the `NativeArray` it
  returns, and usually completes on a later frame. Only the small file-system checks before it run on a pool thread.
- **It can list its keys** (`IListableStorage`), for a load-game screen; see [Listing](#listing).
- **Disposing it** clears its cache of resolved paths. It holds no open files between operations.

> [!NOTE]
> **Create it on the main thread** when you leave the root empty: the default root is
> `Application.persistentDataPath`, which Unity only allows on the main thread.

### Keys

- **`/` nests on every platform.** The key `saves/slot-1` is the file `<root>/saves/slot-1.save`. Missing folders are
  created on the first write. [Multi File](MultiFileSaveLayout.md) relies on this: its shard keys are
  `slot/<id>-<generation>`.
- **A backslash is refused on every platform** (since 0.7.0), in keys and in the extension, with
  `InvalidPathException`. It is a folder separator on Windows only, so one key would name a nested file on a PC and a
  flat file on a phone; on Android a file named with one is written but can't be read back. Use `/`.
- **Keys can't leave the root.** Every key is resolved to a full path and must stay inside the root folder. `../x`,
  rooted paths like `C:/x` or `/etc/x`, and any other route out throw `InvalidPathException`; so does a key that
  resolves to a folder. A key like `a/../b` that stays inside is fine. These checks run in every build: they are not
  behind a scripting define.
- **An empty or null key** throws `InvalidPathException`.
- **Case follows the file system.** `Slot1` and `slot1` are one file on Windows and (by default) macOS, two files on
  Linux and Android. Pick one spelling per slot.

### Crash-safe writes

A write never overwrites the live file in place:

1. The data goes to `<file>.tmp`, which is flushed to disk.
2. The live file, if there is one, is renamed to `<file>.bak`.
3. `<file>.tmp` is renamed to the live name, and `<file>.bak` is deleted.

A crash at any step leaves a readable save: before step 2 the old file is untouched; between steps 2 and 3 the next
read finds no live file, restores `<file>.bak` and loads the previous save. A stale `.bak` or `.tmp` from an earlier
crash never blocks a later write. `ExistsAsync` counts a `.bak` as a save, and `DeleteAsync` removes all three files.

> [!NOTE]
> An empty file reads as "not found": `TryReadAsync` only returns data for a file with at least one byte.

### Moving and copying keys

`FileStorage` implements `IMovableStorage`, so [kept versions](SlotVersions.md) are made on disk:

- **`WriteKeepingPreviousAsync(key, data, previousKey)`** is the write above with the live file renamed to
  `previousKey` instead of being deleted, so keeping the previous save costs no extra I/O. A crash leaves the key with
  the old save or the new one; the previous key holds the save it is being given or the one it held before.
- **`MoveAsync(source, destination)`** renames the file, replacing the destination through the same `.bak` step.
- **`CopyAsync(source, destination)`** copies the file into the destination's `.tmp`, flushes it, and renames it into
  place. The bytes never pass through the game's memory.

All three hold both files' locks (taken in one fixed order, so two of them can't deadlock) and refuse two keys that
name the same file, letter case included.

### One operation per file at a time

Two `FileStorage` instances over the same folder name the same files, so the lock that orders operations on a file is
process-wide and keyed by the file's full path (compared without case), not held by one instance. Reads, writes and
deletes of a file wait for each other; different files never wait. This is what lets the [Save Viewer](SaveViewer.md)
refresh while the game saves in Play Mode: it builds its own storage and still meets the game's operations on the
same lock.

The lock is compiled in under `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` and always in the Editor. In a player build
without that define it costs nothing and does nothing, and your own code is responsible for not running two
operations on one slot at once (see [SaveManager](SaveManager.md)). The locks are dropped when Play Mode is left, so
with domain reload disabled an operation that never finished can't keep a file locked into the next play session.

Two processes over one folder (two Editors, or the Editor and a built game) are not coordinated.

### WebGL

`FileStorage` is the storage to use on WebGL. The browser's file system lives in memory and Unity only copies it to
IndexedDB when the application quits, which a closing tab doesn't reliably trigger. `FileStorage` syncs to IndexedDB
after every write and delete, so a completed `WriteAsync` means the save is stored, not just in memory. Before the
first read it loads the folder back from IndexedDB. There is nothing to set up; the plugin ships with the package.

A failed sync is logged as an error, not thrown: the write itself succeeded, and the data stays in memory for the
session.

> [!IMPORTANT]
> **Saves don't survive a redeploy unless you pin the root.** On WebGL, `Application.persistentDataPath` is
> `/idbfs/<hash of the page's URL folder>`, so serving the build from a new URL (itch.io and most CI deploys do that
> on every upload) gives a new folder, and the game no longer sees its saves. They are still in IndexedDB, under the
> old folder.
>
> Pass a fixed root under `/idbfs/` to pin it:
>
> ```csharp
> var storage = new FileStorage("/idbfs/your-game-a7f3c1");   // any stable, unique id
> ```
>
> Unity (checked on 2022.3 and 6) already stores `/idbfs` as a whole in IndexedDB and loads it at startup, so the
> folder needs no mount of its own; where Unity stores only its own subfolder, the package mounts the pinned folder
> itself. Choose the id once and never change it: changing it loses saves the same way
> a new URL does. A root that is neither under `persistentDataPath` nor under `/idbfs/` is memory-only, and logs a
> warning saying so.

> [!NOTE]
> **A pinned root is loaded on first use.** Whichever call comes first on a fresh page (read, write, delete,
> `ExistsAsync` or listing) mounts the folder and loads it from IndexedDB before it looks, so a "Continue" button
> checked with `SaveManager.ExistsAsync` at startup sees the save. (Before 0.7.1, `ExistsAsync` and listing skipped
> that step and saw an empty folder.) With the default root (`persistentDataPath`) Unity loads the folder at startup.

## Properties

| Property        | Description                                                                                                                                                                                                                                                                                  | Default                                          |
|-----------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|--------------------------------------------------|
| `rootDirectory` | The folder saves go in. Resolved to a full path once, in the constructor. A relative path resolves against the process's working directory, which differs between the Editor and players: use an absolute one.                                                                               | `Application.persistentDataPath` (null or empty) |
| `fileExtension` | Appended to every key after a dot. A leading dot is ignored (`".dat"` and `"dat"` are the same). Empty, whitespace, a backslash, a character the platform forbids in file names, or an extension ending in `.tmp` or `.bak` (any case) throws `InvalidPathException`: the extension is what keeps saves apart from their `.tmp` and `.bak` files. | `save` (null)                                    |

`FileStorageDescriptor` has the same two fields for the Inspector: an empty root means `persistentDataPath`, and the
extension defaults to `save` (see [Descriptors](Descriptors.md)).

## Scripting

| Member                             | Description                                                                                                                                                                  |
|------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `TryReadAsync(key, allocator, ct)` | Reads the file into a new `NativeArray`, restoring a `.bak` first if the live file is missing. `Found == false` for a missing or empty file. The caller disposes the result. |
| `WriteAsync(key, data, ct)`        | Writes `data` with the tmp/bak sequence, on a pool thread. Doesn't copy: `data` must stay valid until the task completes.                                                    |
| `ExistsAsync(key, ct)`             | Whether the file or its `.bak` exists.                                                                                                                                       |
| `DeleteAsync(key, ct)`             | Deletes the file and its `.bak` and `.tmp`. Folders, even empty ones, are left in place.                                                                                     |
| `MoveAsync(source, destination, ct)` | `IMovableStorage`: renames the file, replacing `destination`. False when `source` has no file.                                                                          |
| `CopyAsync(source, destination, ct)` | `IMovableStorage`: copies the file on disk, replacing `destination`. False when `source` has no file.                                                                   |
| `WriteKeepingPreviousAsync(key, data, previousKey, ct)` | `IMovableStorage`: the crash-safe write, renaming the previous file to `previousKey`. Returns whether there was one.                                  |
| `PopulateAsync(destination, ct)`   | `IListableStorage`: appends one `StorageKeyInfo` (key, size, last write time) per save file under the root and returns how many it added. Doesn't clear `destination`.       |
| `Dispose()`                        | Clears the path cache. The process-wide file locks stay, since other storages may share them.                                                                                |

Every member throws `InvalidPathException` for a key that breaks the [key rules](#keys).

## Listing

`PopulateAsync` walks the root and every folder under it, on a pool thread, and reports each file ending in
`.<extension>` as a key: the path relative to the root, without the extension, with `/` as the separator on every
platform. Size and write time come from the walk itself, so no file is opened. A key from the listing can be passed
straight back to `TryReadAsync`.

- `.tmp` files are never listed. A `.bak` is listed only when its live file is missing (a slot that crashed
  mid-write), since a read restores it.
- A root that doesn't exist yet (a fresh install) lists nothing rather than failing.
- Files under the root that aren't saves (other extensions) are ignored, but every `.<extension>` file under the root
  is reported, so give each storage its own folder or its own extension.

To turn keys into slots, use [`SaveSlotBrowser`](SaveSlotBrowser.md) with the same storage and layout:

```csharp
var storage = new FileStorage();
var layout = new MultiFileSaveLayout(storage);
var browser = new SaveSlotBrowser(storage, layout);

var slots = new List<SaveSlotInfo>();
await browser.PopulateAsync(slots);
```
