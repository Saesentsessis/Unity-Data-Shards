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
  A [multi-file](MultiFileSaveLayout.md#one-trip-to-the-thread-pool) load reads all its files on one pool thread instead.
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
  Linux and Android. Pick one spelling per slot. For names players type, use [`SlotName`](SlotName.md).

### Crash-safe writes

A write never overwrites the live file in place:

1. The data goes to `<file>.tmp`, which is flushed to disk.
2. The live file, if there is one, is renamed to `<file>.bak`.
3. `<file>.tmp` is renamed to the live name, and `<file>.bak` is deleted.

A crash at any step leaves a readable save: before step 2 the old file is untouched; between steps 2 and 3 the next
read finds no live file, restores `<file>.bak` and loads the previous save. A stale `.bak` or `.tmp` from an earlier
crash never blocks a later write. `ExistsAsync` counts a `.bak` as a save, and `DeleteAsync` removes all three files.

A read that had to restore the `.bak` sets `StorageReadResult.RecoveredFromCrash`, and so does every later read of that
key through the same `FileStorage` until the key is written, moved or deleted. `SaveManager.TryLoadAsync` passes it on
([`LoadResult.RecoveredFromCrash`](SaveManager.md#loading-without-exceptions)), also when a load screen read the slot
first. Give both the same storage: another instance, or the next session, finds an ordinary file.

### Checking what was written

With `verifyWrites: true` (off by default), every write and copy reads its `.tmp` file back and compares it byte for
byte before step 2. If anything differs, the operation throws `IOException`, the save is reported as failed, and the
old save is still the live one:

```csharp
var storage = new FileStorage(verifyWrites: true);
```

It costs one more read of every file written and, until the operation returns, native memory of the file's size; a copy
costs twice both. An [immediate save](SaveManager.md#saving-immediately) spends that time on the main thread.

> [!NOTE]
> The system may answer that read from its cache, so the check finds a write that went wrong on its way to the disk (a
> driver, an antivirus or a sync tool that changed or cut the file), not a disk that fails. Damage that happens later is
> found when the save is loaded: its checksum covers every byte. [Kept versions](SlotVersions.md) are what a game can
> then go back to.

### Allocations

On most platforms `FileStorage` calls the OS directly, so reading, writing, renaming and deleting a file allocate no
managed memory, and a write goes from the save's memory to the file with no copy:

| Platform | Through |
|---|---|
| Windows (Editor and players) | kernel32 |
| Android | libc |
| macOS, Linux (Editors and players) | the C library's non-variadic functions (`fopen`, `fwrite`, `rename`...) |
| WebGL | a C source plug-in the package ships (`Runtime/Plugins/Native/PersistenceFileIO.c`), compiled into the player by Emscripten |
| iOS, consoles, UWP | `System.IO` |

`System.IO` allocates about 0.9 KB per call on Unity's runtimes (path handling) and 3.6 KB per opened file, so one
crash-safe write costs about 10 KB of garbage where it is still used. Paths too long for the classic Windows APIs
(260 characters) or for a 1 KB UTF-8 buffer elsewhere fall back to `System.IO` too.

WebGL goes through a plug-in because `open` is variadic: WebAssembly passes variadic arguments through a memory
pointer, so a plain P/Invoke can't call it. Apple's arm64 ABI has the same problem (it passes them on the stack), so
macOS uses only non-variadic functions.

iOS has a native implementation too (the same plug-in), but it is off because it hasn't been tested on a device. To
try it, add `PERSISTENCE_NATIVE_IOS_FILES` to the scripting define symbols for iOS.

### Leftovers

A crash while the `.tmp` is written leaves it beside the untouched save, and a crash right after step 3's rename
leaves the old `.bak` beside the new file. Neither is ever read or listed, and the key's next write or delete removes
them, but a key that is never written again (a dated backup, a shard file of a shard the game dropped) keeps them.

`DeleteLeftoversAsync()` (`ICleanableStorage`) walks the root and deletes every `.tmp` file and every `.bak` whose live
file exists; a `.bak` alone is a save a crash interrupted, which reads restore, so it stays. It returns how many files
it deleted. A file whose key is locked at that moment belongs to an operation in flight and is skipped. Only files
matching those two suffixes are returned by the walk, so a folder without leftovers costs one directory walk and no
allocation per file. Usually called through [`SaveManager.DeleteLeftoversAsync`](SaveManager.md#leftovers).

With `deleteLeftoversWhenListing: true`, every listing (`PopulateAsync`, also the ones `MultiFileSaveLayout` and
`SaveSlotBrowser` take) deletes the leftovers it walks past. It needs `ENABLE_PERSISTENCE_SAFE_CONCURRENCY`: the
constructor throws `NotSupportedException` without it, in the Editor too.

> [!IMPORTANT]
> The clean-up tells a leftover from a file in use by the per-file locks, which exist under
> `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` and in the Editor. In a player without the define, call `DeleteLeftoversAsync`
> only while nothing writes to the folder (at startup, before the first save): a save in flight could lose its `.tmp`
> and fail.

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
| `deleteLeftoversWhenListing` | Every listing also deletes [leftovers](#leftovers). Needs `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` (`NotSupportedException` otherwise). | `false` |
| `verifyWrites` | Every write and copy is [read back and compared](#checking-what-was-written) before it replaces the save there. | `false` |

`FileStorageDescriptor` has the same four fields for the Inspector: an empty root means `persistentDataPath`, and the
extension defaults to `save` (see [Descriptors](Descriptors.md)).

## Scripting

| Member                             | Description                                                                                                                                                                  |
|------------------------------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `TryReadAsync(key, allocator, ct)` | Reads the file into a new `NativeArray`, restoring a `.bak` first if the live file is missing. `Found == false` for a missing or empty file. The caller disposes the result. |
| `WriteAsync(key, data, ct)`        | Writes `data` with the tmp/bak sequence, on a pool thread. Doesn't copy it first: `data` must stay valid until the task completes. `FileStream` passes it through a pooled 80 KB buffer.   |
| `ExistsAsync(key, ct)`             | Whether the file or its `.bak` exists.                                                                                                                                       |
| `DeleteAsync(key, ct)`             | Deletes the file and its `.bak` and `.tmp`. Folders, even empty ones, are left in place.                                                                                     |
| `MoveAsync(source, destination, ct)` | `IMovableStorage`: renames the file, replacing `destination`. False when `source` has no file.                                                                          |
| `CopyAsync(source, destination, ct)` | `IMovableStorage`: copies the file on disk, replacing `destination`. False when `source` has no file.                                                                   |
| `WriteKeepingPreviousAsync(key, data, previousKey, ct)` | `IMovableStorage`: the crash-safe write, renaming the previous file to `previousKey`. Returns whether there was one.                                  |
| `DeleteLeftoversAsync(ct)`         | `ICleanableStorage`: deletes the `.tmp` files and stale `.bak` files crashes left; returns how many (see [Leftovers](#leftovers)). |
| `TryRead`, `Write`, `WriteKeepingPrevious`, `Move`, `Delete`, `Populate` | `ISynchronousStorage`: the same operations on the calling thread, for [immediate saves](SaveManager.md#saving-immediately). Not on WebGL (`SupportsSynchronous` is false there). A file whose lock stays held for 100 ms throws `StorageBusyException`. |
| `CanRunOffMainThread`              | `ISynchronousStorage`: true except on WebGL, so a multi-file save or load does all its files in one trip to the thread pool.                                                |
| `PopulateAsync(destination, ct)`   | `IListableStorage`: appends one `StorageKeyInfo` (key, size, last write time) per save file under the root and returns how many it added. Doesn't clear `destination`.       |
| `Dispose()`                        | Clears the path cache. The process-wide file locks stay, since other storages may share them.                                                                                |

Every member throws `InvalidPathException` for a key that breaks the [key rules](#keys).

## Listing

`PopulateAsync` walks the root and every folder under it, on a pool thread, and reports each file ending in
`.<extension>` as a key: the path relative to the root, without the extension, with `/` as the separator on every
platform. Size and write time come from the walk itself, so no file is opened. A key from the listing can be passed
straight back to `TryReadAsync`.

- `.tmp` files are never listed. A `.bak` is listed only when its live file is missing (a slot that crashed
  mid-write), since a read restores it. With `deleteLeftoversWhenListing`, the others are deleted on the way.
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
