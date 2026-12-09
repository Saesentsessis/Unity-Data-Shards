# Shard Import Pipeline

Class: `ShardImportPipeline` (namespace `Saesentsessis.Persistence.Import`), built with `ShardImportPipelineBuilder`

Turns save data written before your game used this package (a `PlayerData` class saved with `JsonUtility`, a
PlayerPrefs string, a binary file of your own) into shards, once. Save the shards as an ordinary save, and from then
on the slot loads like any other.

## Overview

[Migrations](Migrations.md) only work on saves this package wrote: they need the envelope with its type table and
checksum. Foreign data has none of that, so it goes through this separate, one-shot step that runs **before** the
load path.

You read the old data yourself; the package never parses a foreign format. For each kind of old object you write an
importer that maps it to shards:

```csharp
using System.Collections.Generic;
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Import;

public sealed class InventoryImporter : IShardImporter<LegacySave>
{
    // False when the mapping touches UnityEngine.Object state.
    public bool SupportsBackgroundImport => true;

    public void Import(LegacySave legacy, ICollection<IDataShard> sink)
    {
        sink.Add(new InventoryShard(SerializableGuidExtensions.Compute("player/inventory"), legacy.Items));
    }
}
```

Then register the importers and the data, build the pipeline and run it:

```csharp
var legacy = JsonUtility.FromJson<LegacySave>(File.ReadAllText(oldPath)); // your format, your code

var pipeline = new ShardImportPipelineBuilder()
    .AddImporter(new InventoryImporter())   // importers and data are registered separately
    .AddImporter(new StatsImporter())       // several importers may read the same legacy type
    .AddData(legacy)
    .AddDataRange(legacyEnemies)            // many objects of one type share one step
    .Build();                               // pairs them by type; throws if data has no importer

// Convert and save in one call. manager.ImportAsync(pipeline, "slot0") is the same call.
var result = await pipeline.ImportAsync(manager, "slot0");

ShardStore store;

if (result.Status == ImportStatus.SkippedExistingSave)
    store = await manager.LoadAsStoreAsync("slot0"); // adopted on an earlier run
else
    store = result.Store;                            // fresh import, ready to use
```

To get the shards without saving anything (to inspect them, merge them into a store you already have, or save them
later yourself), run it without a manager:

```csharp
ShardStore imported = await pipeline.ImportAsync(); // runs the importers, writes nothing
```

- **Run once.** When saving, a slot that already holds a save makes the call do nothing: no importer runs, and the
  result is `SkippedExistingSave`. It is safe to call on every startup. Pass `overwrite: true` to import again over
  the existing save.
- **All or nothing.** If an importer throws, two shards share an id, or the save fails, nothing is saved, and the
  shards already produced that implement `IDisposable` are disposed.
- **Your old save is never touched.** The pipeline doesn't read, move or delete the legacy source. Delete it yourself
  once you are sure the import worked; until then the import can be redone.
- **Ids are up to you.** Old data usually has no GUIDs. `SerializableGuidExtensions.Compute("player/inventory")` makes
  the same id from the same string every time, so the shard can be found again after the import; use
  `Guid.NewGuid()` when the id doesn't need to be predictable. The pipeline never makes ids for you.

> [!NOTE]
> `manager.ImportAsync(pipeline, slot)` is an extension method in `Saesentsessis.Persistence.Import`, so it needs
> `using Saesentsessis.Persistence.Import;`.

## Scripting

### ShardImportPipelineBuilder

| Member                                         | Description                                                                                                                                             |
|------------------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------|
| `AddImporter<TLegacy>(IShardImporter<TLegacy>)` | Registers an importer for a legacy type. Several importers may share one type; each runs over all of that type's data.                                 |
| `AddData<TLegacy>(TLegacy)`                    | Registers one legacy object, keyed by the **static** type `TLegacy`. Pass the type argument explicitly to feed a subclass to an importer of its base type. |
| `AddDataRange<TLegacy>(IReadOnlyList<TLegacy>)` | Registers several objects of one type. Use this for arrays and lists: `AddData(array)` would register the whole array as one object.                    |
| `WithOptions(ImportOptions)`                   | Sets the run options.                                                                                                                                   |
| `Build()`                                      | Pairs data with importers and returns the pipeline. Throws when no data was added, or when a data type has no importer (naming every such type).        |

An importer whose type got no data only logs a warning at `Build()` and doesn't run.

### ShardImportPipeline

| Member                                                              | Description                                                                                                                  |
|---------------------------------------------------------------------|------------------------------------------------------------------------------------------------------------------------------|
| `ImportAsync(CancellationToken)`                                    | Runs every importer and returns the shards as a new `ShardStore`, which you own. Saves nothing. Can be called again; each run converts the same data again. |
| `ImportAsync(SaveManager, string slot, bool overwrite, CancellationToken)` | Checks whether the slot exists (unless `overwrite`), runs the importers and saves the result into the slot. Returns an `ImportResult`. |

### SaveManagerImportExtensions

| Member                                                                         | Description                                                |
|--------------------------------------------------------------------------------|------------------------------------------------------------|
| `ImportAsync(this SaveManager, ShardImportPipeline, string slot, bool overwrite, CancellationToken)` | Same as `pipeline.ImportAsync(manager, slot, overwrite)`. |

### IShardImporter&lt;TLegacy&gt;

| Member                                                  | Description                                                                                                         |
|---------------------------------------------------------|---------------------------------------------------------------------------------------------------------------------|
| `SupportsBackgroundImport`                              | True when `Import` may run on the thread pool. Return false when the mapping touches `UnityEngine.Object` state. Read once, when the importer is added. |
| `Import(TLegacy legacy, ICollection<IDataShard> sink)`  | Adds the shards made from one legacy object to `sink`. Called once per object.                                     |

The sink is a pooled list lent for the call: don't keep a reference to it.

### ImportResult and ImportStatus

| Member         | Description                                                                                       |
|----------------|---------------------------------------------------------------------------------------------------|
| `Status`       | `ImportStatus.Imported` (importers ran and the slot was written) or `ImportStatus.SkippedExistingSave`. |
| `Store`        | The imported shards, as saved and ready to use. Null when skipped.                               |
| `ShardCount`   | Number of shards saved; 0 when skipped.                                                           |
| `WasImported`  | `Status == ImportStatus.Imported`.                                                                |

### ImportOptions

| Property        | Description                                                                                                    |
|-----------------|----------------------------------------------------------------------------------------------------------------|
| `CapacityHint`  | Initial capacity of the returned store. 0 (the default) uses the number of legacy objects; set it when importers produce several shards per object. |

## Threads

- **Background importers run in parallel.** Every step whose importer reports `SupportsBackgroundImport` is scheduled
  on the thread pool first; the main-thread importers then run at the same time, on the main thread; both groups are
  joined before the store is built. On WebGL, which has no worker threads, the background steps run inline.
- **Batched by type.** All objects of one legacy type go through one step per importer, so importing 500 records costs
  one scheduled task, not 500. `Import` is still called once per object.
- **Main-thread work stays on the main thread.** Importers without `SupportsBackgroundImport`, the exists check and
  the save always run on the main thread, even when you call from another thread: the pipeline switches to it first.
  The run finishes on the main thread, so a caller awaiting from the main thread continues there. A caller awaiting
  from a pool thread resumes wherever its own `await` puts it (with `Task`, a pool thread).
- **Order is fixed.** The store holds the background importers' shards first, in registration order, then the
  main-thread importers' shards.
- Importers should be stateless: several may run at once, and one importer instance registered for one type runs
  over that type's objects in sequence.

## Failures

- **Duplicate ids.** Shard ids must be unique across all importers. A duplicate throws `ArgumentException` naming the
  importer and, when it had several objects, the index of the object that produced it.
- **Disposal.** When the run fails, every shard already produced that implements `IDisposable` is disposed before the
  exception reaches you. When the save fails after a successful run, the store is disposed, which disposes its shards.
- **Both groups failing.** When a main-thread importer and a background importer both throw, you get an
  `AggregateException` holding both.
- **Cancellation** is checked before the run, between the run and building the store, and during the save. An
  importer that is already running finishes.
- **Bad arguments.** A null manager or a null or empty slot throws before any importer runs.

## Upgrading from 0.6

In 0.7.0 the pipeline stopped needing a `SaveManager`: it converts and returns the shards, and saving them into a slot
is an optional last step.

| 0.6.0                                                                    | 0.7.0                                                 |
|--------------------------------------------------------------------------|-------------------------------------------------------|
| `new ShardImportPipelineBuilder(manager)`                                | `new ShardImportPipelineBuilder()`                    |
| `pipeline.RunAsync(slot)`                                                | `pipeline.ImportAsync(manager, slot)`                 |
| `.WithOptions(new ImportOptions { Overwrite = true })` … `.RunAsync(slot)` | `pipeline.ImportAsync(manager, slot, overwrite: true)` |

`ImportResult`, `ImportStatus` and `ImportOptions.CapacityHint` are unchanged.
