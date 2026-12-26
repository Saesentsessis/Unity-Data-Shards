# Multi File Save Layout

Class: `MultiFileSaveLayout` (namespace `Saesentsessis.Persistence.Layout`), created with `new MultiFileSaveLayout(storage)`
or from a `MultiFileSaveLayoutDescriptor`

An incremental save layout: one key for the slot's envelope plus one key per shard. A save writes only the shards
that changed, then the envelope, and lands whole or not at all: a crash at any point leaves the previous save or the
new one, never a mix.

> [!IMPORTANT]
> **With Unity Cloud Save, use [`SingleFileSaveLayout`](SingleFileSaveLayout.md), not this layout.** Cloud Save caps a
> player at 200 files across all their slots, and this layout spends one per shard plus one per slot; every shard file
> is also its own network request. This layout is meant for local storage such as [`FileStorage`](FileStorage.md).
> Details: [Cloud storage and file caps](#cloud-storage-and-file-caps).

## Overview

With [`FileStorage`](FileStorage.md) and the slot `"slot-1"`, a save of three shards looks like this on disk:

```text
<root>/slot-1.save                                     the envelope
<root>/slot-1/3f2a...9c01-00000004.save                one file per shard, named by the
<root>/slot-1/8b7e...04d2-00000001.save                shard's id and the file's generation
<root>/slot-1/c4d0...77ae-00000002.save
```

A shard's key is `slot/<id>-<generation>`: `<id>` is 32 lowercase hex characters (the id's 16 bytes in memory order,
which is not the order `Guid.ToString("N")` prints) and `<generation>` is 8 lowercase hex characters, counting the
times the shard was rewritten. Generation 0 has no suffix (`slot/<id>`): that is how saves from 0.7.1 and earlier
(envelope format v4) name their files, and they load as they are. Each shard file is
`[xxHash3-64:8][the shard's bytes]`; the envelope file holds the envelope alone.

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;

using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(new FileStorage()));

var loaded = await manager.LoadAsStoreAsync("slot-1");
loaded.TryGet<PlayerShard>(playerId, out var player);

player.level++;
player.MarkDirty();
await manager.SaveAsync("slot-1", loaded);   // rewrites the player's file and the envelope, nothing else
```

- **Only what changed is written.** `RequiresFullSnapshot` is `false`, so [`SaveManager`](SaveManager.md) serializes a
  shard only when it is dirty, or when the layout doesn't hold its file yet (see [IDataShard](IDataShard.md#dirty-tracking-and-incremental-saves)).
  Shards without dirty tracking report `IsDirty == true` and are written every time.
- **A shard file is never overwritten.** A rewritten shard goes to its next generation's key, and the envelope, written
  last, names the generation of every shard it commits. The envelope is the commit point: until it is written, a load
  reads the previous envelope over the previous, untouched files.
- **Each file is checked on its own.** A shard file whose hash doesn't match, or that is missing, fails the load with
  `SaveCorruptedException` (`ChecksumMismatch`, `MissingFile`). The envelope has its own checksum.
- **It owns the storage.** Disposing the layout disposes the storage it was given; disposing the `SaveManager`
  disposes the layout.

### A save is all-or-nothing

Every storage write is atomic on its own (for `FileStorage`, through its `.tmp` / `.bak` steps), and nothing the
previous envelope names is touched before the new envelope is written. So a crash at any point of a save loads either
the previous save or the new one, whole; the package's tests crash the storage after every single operation of a save
to check exactly that. Before 0.8.0 shard files were overwritten in place, and a crash between them and the envelope loaded the
old envelope over a mix of old and new shards.

### Replaced files, removed shards and the sweep

After the envelope is written, the layout deletes the files the commit replaced: the previous generation of each
shard it rewrote, and the files of shards you removed from the store. It remembers, per slot, which shards it last
saw on storage (from a load or a save) and at which generation, so it knows those files without reading the
previous envelope again. Deleting them **after** the commit is what keeps the guarantee: a crash in between leaves
unused files behind, never a committed envelope pointing at a deleted file.

Those unused files, and the new files of a save that crashed before its commit, are removed by a sweep: the first save
of each slot after the layout was created lists the storage's keys and deletes every shard file of that slot the new
envelope doesn't name. Every shipped storage can list. Over a storage that can't, such files stay until the slot is
deleted; they cost space and nothing else, since a load only reads the files its envelope names.

The same list tells `SaveManager` which shards already have a file. That is what makes a removed shard that you add
back unchanged get written again, and what makes "load slot A, save as slot B" write every shard into B.

### The first save of a session is a full write

The list is kept per layout instance, in memory. A layout that hasn't loaded or saved a slot yet doesn't know what is
on storage for it, so the first save of that slot writes every shard. Load the slot first (with `LoadAsync`, or
`LoadAsStoreAsync` for a store) and save the list you loaded, and the first save is incremental. A different list
(shards from another slot, a loaded version, a list you wrapped yourself) is written whole, so a slot never keeps
files that the saved shards don't match (see [Save Manager](SaveManager.md)).

That first save also reads the slot's previous envelope (a small read: 64 bytes plus about 24 per shard) before
writing, so a "new game" written over an existing slot without loading it still deletes the old game's shard files
afterwards. Only a previous envelope that can't be decoded leaves them; `DeleteAsync` removes those too (see below).

> [!WARNING]
> **One layout instance per save folder.** The list of files each layout remembers is only correct while nothing else
> changes that slot's files. Two layouts (or two `SaveManager`s) saving the same slots over one storage, or files
> deleted by hand while the game runs, can make a layout believe a shard's file still exists when it doesn't. The
> next save then skips that clean shard and commits an envelope that can't be loaded.

### Cloud storage and file caps

Each slot costs one key per shard plus one for the envelope. Cloud Save caps a player at **200 files** across all
their slots, and this package is comfortable with more shards than that: three slots of 70 shards are already over.
Each shard file is also its own request, so a save of N changed shards is N + 1 uploads where single-file makes one,
plus N deletes of the replaced files after the commit, and a save briefly holds two files for each shard it rewrites
(up to 2N + 1 files for the slot until the deletes are done). **Use [`SingleFileSaveLayout`](SingleFileSaveLayout.md)
with Cloud Save**, and keep `MultiFileSaveLayout` for `FileStorage` and other local storage. See
[CloudSaveStorage](CloudSaveStorage.md).

A [`TransformStorage`](TransformStorage.md) under this layout runs its transforms once per key: a save that writes N
shard files compresses or encrypts N + 1 times.

### One trip to the thread pool

Over `FileStorage`, alone or under a `TransformStorage`, a save writes all of its files in one trip to a thread-pool
thread, and a load's reads and a clean-up's deletes do the same. Any other storage is awaited file by file. In a game
each of those waits ends in a later frame, so a save of N changed shards then takes at least N frames. A
[custom storage](CustomStorages.md#saving-immediately-isynchronousstorage) opts in with
`ISynchronousStorage.CanRunOffMainThread`. On WebGL, which has no threads, files are always awaited one by one.

Cancelling a save is noticed between files: the file being written is finished, and the previous save stays.

### Kept versions

The layout keeps [versions](SlotVersions.md) of a slot as envelopes under `slot/<version>` that **share the shard
files**: keeping the previous save, copying, renaming or restoring a version moves or copies one envelope, never a
shard file. A shard file is deleted once no envelope, live or kept, names it, so a version costs only the shards that
changed after it; and a new generation never reuses one a version still names. A layout finds a slot's versions by
listing the storage once per slot (over a storage that can't list, only `old`). In the cloud each version's envelope,
and every shard file only a version still names, counts against the 200-file cap.

## Properties

| Property  | Description                                                                                               | Default  |
|-----------|-----------------------------------------------------------------------------------------------------------|----------|
| `storage` | The storage the slot is written to. Required (`ArgumentNullException` otherwise). The layout disposes it. | Required |

`MultiFileSaveLayoutDescriptor` has no settings of its own: its `Create(storage)` wraps the storage you pass it (see
[Descriptors](Descriptors.md)).

## Scripting

| Member                                            | Description                                                                                                                                                             |
|---------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `RequiresFullSnapshot`                            | Always `false`: only dirty shards and shards without a file are serialized.                                                                                             |
| `BlobReservation`                                 | 8: the bytes reserved in front of every shard for its file's hash.                                                                                                      |
| `WriteAsync(slot, envelope, payload, ranges, ct)` | Writes one file per blob in `ranges` under the shard's next generation, then the envelope (filling in each record's `Generation`), then deletes the replaced generations and the files of shards that left the slot. The first save of a slot per layout also sweeps stray files through a listing. |
| `ReadAsync(slot, allocator, ct)`                  | Reads the envelope and every shard file it lists, checks each hash and joins the shards into one payload. Throws `SaveNotFoundException` when the slot has no save. |
| `ExistsAsync(slot, ct)`                           | Whether the storage has the slot's envelope key.                                                                                                                        |
| `DeleteAsync(slot, ct)`                           | Deletes the envelope first, then the slot's versions and shard files. With a storage that can list its keys (every shipped one), it deletes every shard key and version of the slot, of any generation, so files a corrupted or missing envelope can't name go too; otherwise it deletes the files the envelope, `old` and the versions this instance knows name. |
| `GetPersistedIds(slot)`                           | `IIncrementalSaveLayout`: the shard ids this instance knows to have a file, in envelope order. Empty for a slot it hasn't loaded or saved.                              |
| `TryGetSlot(key, out slot)`                       | `ISlotKeyMapper`: for a shard file (last segment is 32 hex characters, optionally `-` and 8 more) or a version (`old`, `backup_<tag>-<time>`), the part before that last `/`; for any other key, the whole key, which is the slot's envelope. Used by [`SaveSlotBrowser`](SaveSlotBrowser.md). |
| `IVersionedSaveLayout` members                    | Kept versions: see [Slot Versions](SlotVersions.md). A restore reads the version whole (every shard file and its hash) before anything is written. |
| `Dispose()`                                       | Forgets every slot's list and disposes the storage.                                                                                                                     |

> [!NOTE]
> **Slot names may contain `/`** (`"saves/slot-1"` saves, loads and lists under its full name), with one exception:
> the last segment of a slot name may not look like a shard file's (32 hex characters, optionally followed by `-` and
> 8 more) or a version's (see [Slot Versions](SlotVersions.md#version-names)). `SaveManager` refuses such a name on
> every call, and `WriteAsync` with `ArgumentException`.

## Memory and cost

**Saving** serializes only the shards being written, into one buffer, with 8 bytes left free in front of each.
`BlobReservation` asks `SaveManager` for that gap, so each shard file is the hash plus the shard's bytes, already next
to each other in the buffer: the layout writes the hash into the gap and hands storage a view of that part of the
buffer, without copying. The envelope is encoded into a small buffer of its own. Peak memory follows the shards
being written, not the whole slot. (`SaveManager` sizes the buffer from the slot's previous save, at least 16 KB, so
the first small save after a full write still allocates the full size once.)

**Loading** reads every shard file listed in the envelope and copies each into one joined payload, so a load briefly
holds about twice the slot. A slot over 2 GB in total can't be loaded (`SaveCorruptedException`, `FileIsTooLarge`).

Per shard, storage carries 32 bytes on top of the shard's own bytes (a 24-byte record in the envelope, an 8-byte hash
in the file), plus whatever a file costs on the medium. Every key is also one round trip to the storage: many small
shards cost more I/O calls than one file, which matters most for cloud storage. Copy-on-write adds one delete per
rewritten shard after the commit, and one listing per slot the first time a layout saves it.

With `PlayerPrefsStorage`, multi-file keeps the peak lower than single-file: PlayerPrefs stores strings, and
single-file builds one string the size of the whole save while multi-file builds one small string per shard. See
[Performance](Performance.md).
