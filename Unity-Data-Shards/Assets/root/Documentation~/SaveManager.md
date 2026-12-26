# Save Manager

Class: `SaveManager` (namespace `Saesentsessis.Persistence`), created with its constructor or with `SaveManagerBuilder`

The entry point of the package. A manager saves a set of shards into a slot, loads them back, checks whether a slot
exists and deletes it. It holds one serializer, one layout (which holds the storage) and optionally a migration
registry, and it owns all of them.

## Overview

A manager joins three parts: a [serializer](Serializers.md) turns each shard into bytes, a layout
([Single File](SingleFileSaveLayout.md) or [Multi File](MultiFileSaveLayout.md)) arranges those bytes into storage
keys, and a storage ([FileStorage](FileStorage.md), [PlayerPrefsStorage](PlayerPrefsStorage.md),
[CloudSaveStorage](CloudSaveStorage.md)) writes the keys to a medium.

```csharp
using System;
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;

var storage = new FileStorage();                    // Application.persistentDataPath
var layout  = new SingleFileSaveLayout(storage);    // one checksummed file per slot
var manager = new SaveManager(new UnityJsonSerializer(), layout);

var playerId = SerializableGuidExtensions.Compute("player");

var store = new ShardStore();
store.Add(new PlayerShard(playerId) { level = 3, health = 87.5f });

await manager.SaveAsync("slot-1", store);

var loaded = await manager.LoadAsStoreAsync("slot-1");
loaded.TryGet<PlayerShard>(playerId, out var player);
```

`PlayerShard` is the shard from [Data Shard](IDataShard.md). A slot is any non-empty string; the layout and storage
decide what it becomes on the medium (a file name, a PlayerPrefs key, a cloud file).

- **Create one manager per configuration and keep it.** The manager caches per slot: the save envelope (type table
  and records), a buffer of blob ranges and the size of the last save, so repeated saves of the same slot allocate
  little. A new manager per save throws that away.
- **The manager owns the chain.** Disposing it disposes the layout, which disposes its storage, which (for a
  [TransformStorage](TransformStorage.md)) disposes its transforms. Don't share a layout or storage between managers.
- **Pass a `ShardStore` when you can.** `SaveAsync` takes any `IReadOnlyList<IDataShard>`, but only a
  [ShardStore](ShardStore.md) guarantees unique ids and lets the manager reuse the cached envelope (see
  [The envelope cache](#the-envelope-cache)).
- **The calls are asynchronous.** They return `UniTask` when [UniTask](https://github.com/Cysharp/UniTask) is
  installed and `Task` otherwise; nothing needs configuring. Call them from the main thread.

> [!WARNING]
> **Don't change a shard while it is being saved.** With a serializer that runs on the thread pool (both built-in ones
> do), shards are read there while `SaveAsync` is in flight. A change made meanwhile is a data race, and its dirty
> flag is lost when the save clears the flags it captured.

## Scripting

| Member                                                                   | Description                                                                                                                                                 |
|--------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `SaveManager(ISerializer, ISaveLayout, MigrationRegistry = null)`        | Creates a manager over a native-memory layout (both shipped layouts). The registry, when given, is bound to the serializer.                                 |
| `SaveManager(ISerializer, IManagedSaveLayout, MigrationRegistry = null)` | Creates a manager over a managed-memory layout. No such layout ships yet (see [Managed layouts](#managed-layouts)).                                         |
| `SaveAsync(slot, shards, cancellation)`                                  | Serializes the shards that need writing and commits them to the slot. Clears the dirty flags of the shards it wrote, once the write succeeded.              |
| `LoadAsync(slot, cancellation)`                                          | Reads the slot, migrates old blobs and returns the shards as an `IReadOnlyList<IDataShard>`, in the order they were saved. Every loaded shard starts clean. |
| `LoadAsStoreAsync(slot, cancellation)`                                   | Extension: `LoadAsync` wrapped in a new [ShardStore](ShardStore.md).                                                                                        |
| `TryLoadAsync(slot, cancellation)`, `TryLoadVersionAsync(slot, version, cancellation)` | `LoadAsync` / `LoadVersionAsync` for a load that may fail: returns a `LoadResult` with the shards or the reason instead of throwing. See [Loading without exceptions](#loading-without-exceptions). |
| `TryLoadAsStoreAsync(slot, cancellation)`                                | Extension: `TryLoadAsync` whose `Shards` is a `ShardStore` when it loaded; get it with `result.Shards.AsShardStore()`.                                      |
| `ExistsAsync(slot, cancellation)`                                        | Whether the slot holds a save.                                                                                                                              |
| `DeleteAsync(slot, cancellation)`                                        | Deletes the slot and drops what the manager cached for it. Deleting a missing slot does nothing.                                                            |
| `SaveAsync(slot, shards, SaveOptions, cancellation)`                      | `SaveAsync` with options: a [metadata file](SlotMetadata.md) for the save, and keeping the previous save as a [version](SlotVersions.md). Returns a `SaveResult` (`KeptPrevious`, `MetadataSaved`); nothing after the commit fails the save. |
| `ReadMetadataAsync(slot, version, verify, cancellation)`                 | Reads a save's [metadata file](SlotMetadata.md), checked against the save by default. `SupportsMetadata` says whether the layout stores them. |
| `LoadVersionAsync`, `ListVersionsAsync`, `CopyToVersionAsync`, `CopyVersionAsync`, `RenameVersionAsync`, `RestoreVersionAsync`, `DeleteVersionAsync` | Kept versions of a slot: see [Slot Versions](SlotVersions.md). Throw `NotSupportedException` when the layout has none (`SupportsVersions`). |
| `TrySaveImmediately(slot, shards, options, out result)`                   | Saves before returning, on the calling thread; false when the slot or a file is in use. See [Saving immediately](#saving-immediately). `SupportsImmediateSave` says whether the layout and storage can. |
| `DeleteLeftoversAsync(cancellation)`                                     | Deletes the files crashed or failed saves and deletes left behind; returns how many. See [Leftovers](#leftovers). |
| `ImportAsync(pipeline, slot, overwrite, cancellation)`                   | Extension: runs a [ShardImportPipeline](ShardImportPipeline.md) and saves its shards into the slot, unless the slot already holds a save.                   |
| `Dispose()`                                                              | Releases the manager and the whole chain under it. Deferred while operations are in flight (see [Disposing](#disposing)).                                   |

`AsShardStore()` (an extension on `IReadOnlyList<IDataShard>`) wraps any shard list in a `ShardStore`, and returns
the list itself when it already is one.

Every member that takes a slot throws `ArgumentNullException` for a null or empty one, and `ArgumentException` for a
name the layout can't store (`ISaveLayout.ValidateSlot`): a last segment, after a `/`, that is a
[version name](SlotVersions.md#version-names), or for `MultiFileSaveLayout` a shard file's. For names players type,
use [`SlotName`](SlotName.md).

### SaveManagerBuilder

A fluent alternative to the constructors. It takes a migration registry or a `MigrationRegistryBuilder`, and picks the
constructor that matches the layout.

```csharp
var manager = new SaveManagerBuilder()
    .WithSerializer(new UnityJsonSerializer())
    .WithLayout(new SingleFileSaveLayout(new FileStorage()))
    .WithMigrations(new MigrationRegistryBuilder()
        .Add(new PlayerV1ToV2()))
    .Build();
```

| Member                                                                           | Description                                                                                                                                              |
|----------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------|
| `WithSerializer(ISerializer)`                                                    | Sets the serializer. Required.                                                                                                                           |
| `WithLayout(ISaveLayout)` / `WithLayout(IManagedSaveLayout)`                     | Sets the layout. Required; the last call wins.                                                                                                           |
| `WithMigrations(MigrationRegistry)` / `WithMigrations(MigrationRegistryBuilder)` | Sets the [migrations](Migrations.md), ready or as a builder. Optional; the last call wins.                                                               |
| `Build()`                                                                        | Builds the registry (when a builder was given) and creates the manager. Throws `InvalidOperationException` when the serializer or the layout is missing. |

The builder checks for a missing serializer or layout; the constructors don't, so prefer the builder when the parts
come from configuration.

## Saving

`SaveAsync` decides which shards to write the moment it is called, before anything is awaited:

- **A layout that writes the whole slot** ([Single File](SingleFileSaveLayout.md), `RequiresFullSnapshot` is `true`)
  gets every shard.
- **A layout that writes shards separately** ([Multi File](MultiFileSaveLayout.md)) gets every shard whose `IsDirty`
  is `true`, **plus every clean shard whose blob the layout doesn't hold yet**. The second part covers a shard that
  was removed and added back unmodified, and a slot loaded and then saved under another name: in both cases the shard
  is clean but its blob isn't there.

After the write succeeds the manager calls `ClearDirty()` on exactly the shards it wrote. A save that fails or is
cancelled clears nothing, so the next save writes those shards again.

> [!NOTE]
> A layout that writes per shard but doesn't implement `IIncrementalSaveLayout` can't tell the manager which blobs it
> holds, so the manager writes every shard on every save, and says so once with a warning in the Editor and in
> development builds. See [Custom Layouts](CustomLayouts.md).

### The envelope cache

Every save starts with an envelope: the list of shard types (full name, assembly, schema version) and one record per
shard (id and type). Building it means a pass over all shards and a dictionary lookup per type.

When `SaveAsync` gets a `ShardStore`, the manager keeps the envelope per slot and reuses it while the same store
instance is saved to that slot and its `Generation` hasn't changed, so an incremental save of one dirty shard skips
the pass. Adding, removing or clearing shards changes `Generation` and rebuilds the envelope on the next save. The
store is held weakly: the cache never keeps a store alive. Any other list gets a new envelope on every save.

### Memory

Each save serializes every captured shard into one native buffer (the arena), sized from the slot's previous save
(16 KB at least), so a steady stream of saves of one slot doesn't regrow it. Layouts declare the room they need in
front of the data, and the shards are written straight into their final position; the shipped layouts don't copy the
payload. The arena is freed when the save returns. Details: [Technical Deep Dive](TechnicalDeepDive.md) and
[Performance](Performance.md).

## Loading

`LoadAsync` reads the slot through the layout, checks it, and deserializes every shard:

- a blob with the shard class's current schema version is deserialized directly;
- a blob with an older version goes through the [migrations](Migrations.md) registered for its stored type name and
  version, even when the class with that name no longer exists;
- a blob with a newer version than the class throws (an older build can't read what a newer one wrote).

The result is a new set of shard instances every time. To query it by id, call `LoadAsStoreAsync`. Keep using the
loaded store for later saves: saving the same store instance is what lets the manager reuse its cached envelope.

**Incremental saves need the same list.** A shard is clean relative to the slot that loaded or saved it, so the
manager skips clean shards only when you save the list it last loaded into, or saved from, that slot.
`LoadAsStoreAsync` counts (the store takes the list's place). Any other list is written whole:
- shards loaded from another slot;
- a version from `LoadVersionAsync`;
- a list you wrapped yourself (`AsShardStore()`, `new ShardStore(...)`). After that first save, the list is the
  slot's and later saves are incremental again.

Only [`MultiFileSaveLayout`](MultiFileSaveLayout.md) writes changed shards alone; with single-file every save is
whole anyway.

| Failure                                                 | Exception                                                |
|---------------------------------------------------------|----------------------------------------------------------|
| Null serializer or layout (constructor)                 | `ArgumentNullException`                                  |
| Null or empty slot (every call)                         | `ArgumentNullException`                                  |
| The manager was disposed (every call)                   | `ObjectDisposedException`                                |
| The slot holds no save                                  | `SaveNotFoundException` (an `InvalidOperationException`) |
| Checksum mismatch, truncated data, a missing shard file | `SaveCorruptedException`, with a `Reason`                |
| A stored type that can't be resolved                    | `InvalidOperationException`                              |
| A stored type that doesn't implement `IDataShard`       | `SecurityException`                                      |
| A blob newer than the class's `[ShardSchema]` version   | `SaveCorruptedException`, `UnsupportedVersion`           |
| The token was cancelled                                 | `OperationCanceledException`                             |

### Loading without exceptions

`TryLoadAsync` is the same load, returning a `LoadResult`. Its `Status` says how the load ended, so a missing slot on a
first launch needs no `ExistsAsync` before it (one storage request less, which counts with a cloud storage):

```csharp
LoadResult result = await manager.TryLoadAsStoreAsync("slot-1");

switch (result.Status)
{
    case LoadStatus.Loaded:
        StartGame(result.Shards.AsShardStore());
        break;
    case LoadStatus.NotFound:
        StartNewGame();
        break;
    case LoadStatus.Corrupted:
        OfferBackups();                  // see Slot Versions
        break;
    case LoadStatus.UnsupportedVersion:
        ShowUpdateTheGame();             // the save is fine: don't overwrite it
        break;
    default:
        ShowError(result.Exception);     // don't overwrite it either
        break;
}
```

| `Status`                | What happened                                                                                                    |
|-------------------------|------------------------------------------------------------------------------------------------------------------|
| `NotFound`              | The slot, or the version, holds no save.                                                                         |
| `Loaded`                | `Shards` holds the save.                                                                                         |
| `Corrupted`             | The save is damaged, or it is encrypted and the key is wrong.                                                    |
| `UnsupportedVersion`    | The save's format, or a shard's schema, is one this build doesn't read. Usually a newer version of the game wrote it. |
| `StorageFailed`         | The storage couldn't be read (a file in use, no connection). The save may be fine; trying again may work.        |
| `DeserializationFailed` | The save passed its checks, but a stored type is missing from this build, or the serializer or a migration threw. A newer build that added a shard class ends here too. |

- `Exception` is what `LoadAsync` would have thrown (null when loaded); `ThrowIfFailed()` throws it.
- `WasMigrated` is true when any shard went through a [migration](Migrations.md). The file keeps the old data until the
  next save.
- `RecoveredFromCrash` is true when a crash interrupted the last write and this is the save from before it, so the
  player may have lost some progress. Only [`FileStorage`](FileStorage.md#crash-safe-writes) reports it, alone or under
  a `TransformStorage`.
- Wrong calls still throw: a refused slot name, a disposed manager, an operation on a slot in use (integrity checks),
  a layout without versions. So does cancelling the token (`OperationCanceledException`).

## Threading

When the serializer reports `SupportsBackgroundSerialization` (both built-in serializers do), the manager moves
serialization and deserialization, migrations included, to the thread pool and returns to the main thread before it
calls the layout and storage, also when the work failed or was cancelled. Serializers that return `false` run on the
calling thread.

The asynchronous backend is chosen at compile time: with UniTask installed (the `PERSISTENCE_HAS_UNITASK` define is set
by the package) every call returns `UniTask` / `UniTask<T>`; without it, `Task` / `Task<T>`, and a dispatcher driven by
the PlayerLoop (and by `EditorApplication.update` in the Editor) brings work back to the main thread. Code that only
awaits the calls compiles against either.

## Concurrency

**One operation per slot at a time.** The buffers under a save are single-use, so starting a second `SaveAsync`,
`LoadAsync` or `DeleteAsync` on a slot before the first one finished breaks the manager's contract. Different slots may
run at the same time. What a broken contract does depends on two scripting defines, toggled from
**Tools > Saesentsessis > Persistence** (both are switched on the first time the package loads in a project):

| Define                                     | Overlapping operations on one slot                                          |
|--------------------------------------------|-----------------------------------------------------------------------------|
| `ENABLE_PERSISTENCE_SAFE_CONCURRENCY`      | Wait for each other: the manager holds a real lock per slot.                |
| `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` only | The second one throws `InvalidOperationException` at once, naming the slot. |
| Neither                                    | Nothing checks; the overlap corrupts the slot's state.                      |

The simplest rule that works in every build: await each save before starting the next one for the same slot. Two
processes writing one save directory are not protected against.

## Disposing

`Dispose()` releases the cached envelopes, the per-slot buffers and the chain under the manager: layout, storage,
transforms.

- **It is safe while operations are running**, which is what happens when play mode stops or a scene unloads during a
  save. Running saves, loads and deletes finish on the resources they started with, and the release happens when the
  last of them returns. That release runs on the main thread (a storage's `Dispose` may call main-thread-only APIs such
  as `PlayerPrefs.Save`), and an exception from it is logged instead of failing the operation that just finished.
- **With nothing in flight** the release happens at once, and an exception from it reaches the caller.
- **After `Dispose`** every call throws `ObjectDisposedException`. Calling `Dispose` again does nothing.

```csharp
public sealed class SaveService : MonoBehaviour
{
    private SaveManager _manager;

    private void Awake()
    {
        _manager = new SaveManager(new UnityJsonSerializer(),
            new SingleFileSaveLayout(new FileStorage()));
    }

    private void OnDestroy() => _manager.Dispose();
}
```

Disposing the manager doesn't dispose the shards; a [ShardStore](ShardStore.md) does that for shards that implement
`IDisposable`.

## Saving immediately

`TrySaveImmediately(slot, shards, options, out result)` does what `SaveAsync` does before it returns: the shards are
serialized on the calling thread and the layout writes through its storage's synchronous members. It is for the
moments no later frame is guaranteed. On Android the update loop stops once `OnApplicationPause(true)` returns, so an
asynchronous save started there finishes only when the app comes back, and not at all if the OS ends it in the
background (measured on a Xiaomi 15C: the file was written 13 s later, after the resume).

```csharp
void OnApplicationPause(bool paused)
{
    if (paused == false)
        return;

    // False: another save is running, and waiting for it here could never end. Start an asynchronous save
    // instead; it finishes when the app comes back (or the running one already covers this state).
    if (manager.SupportsImmediateSave == false || manager.TrySaveImmediately("autosave", store, default, out _) == false)
        _ = manager.SaveAsync("autosave", store);
}
```

- **Same result as `SaveAsync`:** the same keys and bytes, versions (`SaveOptions.KeepPreviousAs`), the metadata file,
  dirty flags and crash safety (the envelope is still the commit point).
- **Returns false, leaving the save as it was, when it would overlap another operation**, which may need this thread
  to finish, so waiting for it could never end:
  - under `ENABLE_PERSISTENCE_SAFE_CONCURRENCY`: when another operation holds the slot or one of its files (a file lock
    held by a write on a pool thread is waited for up to 100 ms);
  - without it: when **any** other operation of this manager is in flight, any slot. The slot and file locks don't
    exist in such a player, so this is the only check.

  `MultiFileSaveLayout` may leave new shard files of a refused save behind; nothing names them, and a later save or
  `DeleteLeftoversAsync` removes them.
- **Where it works (`SupportsImmediateSave`):** both shipped layouts over `FileStorage` (not on WebGL, where a file is
  stored only once an asynchronous IndexedDB sync completes), `PlayerPrefsStorage` (main thread only) and a
  `TransformStorage` over either. Not over Cloud Save. Otherwise it throws `NotSupportedException`.
- **Cost:** the calling thread does all the work; keep the save small where the thread has a deadline (Android gives
  pausing little time). A slot's first save per manager also lists the storage and reads every version's envelope;
  an earlier save in the session (or loading the slot) pays that instead. `MultiFileSaveLayout` writes one file per
  changed shard, each flushed to the disk, and deletes the files the *previous* commit replaced rather than this
  one's, so each save deletes at most one commit's worth.
- Capabilities: `ISynchronousSaveLayout` (layouts) and `ISynchronousStorage` (storages); a storage that can't take its
  lock in time throws `StorageBusyException`.

## Leftovers

A crash can leave files that nothing reads and that only the next write or delete of the same key removes:
`FileStorage`'s `.tmp` and stale `.bak` files, and `MultiFileSaveLayout`'s shard files that no envelope names (the new
files of a save that crashed before its commit, or the replaced ones of a save that crashed after it). A slot saved
again cleans its own; a slot or a key never touched again keeps them. `DeleteLeftoversAsync()` removes them, for the
game to call when it suits (at startup, or from a settings menu); nothing calls it for you.

- **The storage's first** (`ICleanableStorage`; see [FileStorage](FileStorage.md#leftovers)), **then each slot's**
  (`ICleanableSaveLayout`): every slot with shard files is listed again, its envelope and every kept version's are read,
  and each shard file none of them names is deleted. A slot with an envelope that is there but can't be read is left
  alone. `SingleFileSaveLayout` has nothing of its own.
- **Each slot is cleaned like any other operation on it,** never at the same time as one, so a save in flight keeps
  the files it hasn't committed yet.
- **Cost:** one walk of the save folder, then, with `MultiFileSaveLayout`, one listing per slot with shard files plus a
  read of its envelopes (records only). Over Cloud Save each listing and read is a request.
- Returns 0 when the layout has no clean-up (a custom layout that doesn't implement `ICleanableSaveLayout`).

> [!IMPORTANT]
> Without `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` nothing keeps the clean-up apart from operations in flight: it throws
> `InvalidOperationException` while this manager has one, and must not overlap a save started meanwhile, through this
> manager or any other storage over the same folder.

## Migrations

The registry passed to the constructor (or to `SaveManagerBuilder.WithMigrations`) is bound to the manager's
serializer, so [typed migrations](Migrations.md) can deserialize and reserialize through it. A registry holds one
serializer: give each manager its own registry when two managers use different serializers.

## Managed layouts

`IManagedSaveLayout` and `IManagedStorage` are the managed-memory counterparts of `ISaveLayout` and `IStorage`, for
media that can't take native memory. The manager runs a pipeline for them (a pooled `byte[]` arena instead of a native
one), but **no implementation ships yet**: choosing that path means writing both a layout and a storage yourself, and
the managed layout gets no header or blob reservations. Stay on the native path unless a backend forces it.
