# Multi File Save Layout

Class: `MultiFileSaveLayout` (namespace `Saesentsessis.Persistence.Layout`), created with `new MultiFileSaveLayout(storage)`
or from a `MultiFileSaveLayoutDescriptor`

An incremental save layout: one key for the slot's envelope plus one key per shard. A save rewrites only the shards
that changed, then the envelope.

## Overview

With [`FileStorage`](FileStorage.md) and the slot `"slot-1"`, a save of three shards looks like this on disk:

```text
<root>/slot-1.save                                     the envelope
<root>/slot-1/3f2a...9c01.save                         one file per shard,
<root>/slot-1/8b7e...04d2.save                         named by the shard's id
<root>/slot-1/c4d0...77ae.save
```

A shard's key is `slot/<id>`, where `<id>` is 32 lowercase hex characters: the id's 16 bytes in memory order, which
is not the order `Guid.ToString("N")` prints. Each shard file is `[xxHash3-64:8][the shard's bytes]`; the envelope file
holds the envelope alone.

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
- **The envelope is written last.** Shard files go first, the envelope after them. The envelope is the commit point:
  until it is written, a load still reads the previous envelope.
- **Each file is checked on its own.** A shard file whose hash doesn't match, or that is missing, fails the load with
  `SaveCorruptedException` (`ChecksumMismatch`, `MissingFile`). The envelope has its own checksum.
- **It owns the storage.** Disposing the layout disposes the storage it was given; disposing the `SaveManager`
  disposes the layout.

> [!WARNING]
> **A crash mid-save can mix two saves.** Each file is written atomically by the storage, but the slot as a whole is
> not. If the game dies after some shard files were written and before the envelope, the next load reads the old
> envelope over a mix of old and new shard files. Shards are independent by design, so each one still loads, but two
> shards that must agree with each other (an inventory and the gold spent on it) can disagree. Keep data that must
> stay consistent in one shard, or use [Single File](SingleFileSaveLayout.md).

### Removed shards and the orphan sweep

When you remove a shard from the store and save, its file is no longer needed. The layout remembers, per slot, the
list of shards it last saw on storage (from a load or a save) and deletes the files that dropped out of it. It
deletes them **after** the envelope is written: a crash in between leaves an unused file behind, which costs disk
space and nothing else; the other order could leave a committed envelope pointing at a deleted file.

The same list tells `SaveManager` which shards already have a file. That is what makes a removed shard that you add
back unchanged get written again, and what makes "load slot A, save as slot B" write every shard into B.

### The first save of a session is a full write

The list is kept per layout instance, in memory. A layout that hasn't loaded or saved a slot yet doesn't know what is
on storage for it, so the first save of that slot writes every shard. Load the slot first and the first save is
incremental.

> [!NOTE]
> **Files from before the layout saw the slot stay behind.** If a fresh layout saves a slot without loading it first
> (a "new game" written over an existing slot, say), shard files of the old save that aren't in the new one are not
> deleted. `DeleteAsync` doesn't remove them either: it deletes the files the current envelope lists, then the
> envelope. Loads never read them, so they only cost space; with [Cloud Save](CloudSaveStorage.md) they also count
> against the player's file cap. Delete a slot before writing a new game into it.

> [!WARNING]
> **One layout instance per save folder.** The list of files each layout remembers is only correct while nothing else
> changes that slot's files. Two layouts (or two `SaveManager`s) saving the same slots over one storage, or files
> deleted by hand while the game runs, can make a layout believe a shard's file still exists when it doesn't. The
> next save then skips that clean shard and commits an envelope that can't be loaded.

### Cloud storage and file caps

Each slot costs one key per shard plus one for the envelope. Cloud Save caps a player at **200 files** across all
their slots, and this package is comfortable with more shards than that. Pair `MultiFileSaveLayout` with
`FileStorage` locally and use [Single File](SingleFileSaveLayout.md) in the cloud. See
[CloudSaveStorage](CloudSaveStorage.md).

A [`TransformStorage`](TransformStorage.md) under this layout runs its transforms once per key: a save that writes N
shard files compresses or encrypts N + 1 times.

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
| `WriteAsync(slot, envelope, payload, ranges, ct)` | Writes one file per blob in `ranges`, then the envelope, then deletes the files of shards that left the slot.                                                           |
| `ReadAsync(slot, allocator, ct)`                  | Reads the envelope and every shard file it lists, checks each hash and joins the shards into one payload. Throws `InvalidOperationException` when the slot has no save. |
| `ExistsAsync(slot, ct)`                           | Whether the storage has the slot's envelope key.                                                                                                                        |
| `DeleteAsync(slot, ct)`                           | Deletes every shard file the envelope lists, then the envelope. A corrupted envelope still gets deleted; the shard files it would have listed stay.                     |
| `GetPersistedIds(slot)`                           | `IIncrementalSaveLayout`: the shard ids this instance knows to have a file, in envelope order. Empty for a slot it hasn't loaded or saved.                              |
| `TryGetSlot(key, out slot)`                       | `ISlotKeyMapper`: the part of the key before the first `/`. A key without `/` is the slot's envelope. Used by [`SaveSlotBrowser`](SaveSlotBrowser.md).                  |
| `Dispose()`                                       | Forgets every slot's list and disposes the storage.                                                                                                                     |

> [!NOTE]
> **Keep `/` out of slot names when you list slots.** Saving and loading a slot named `"saves/slot-1"` works, but
> `TryGetSlot` cuts a key at its first `/`, so [`SaveSlotBrowser`](SaveSlotBrowser.md) would report that slot as part
> of a slot named `"saves"`. Put slots in different folders with separate storages instead (one `FileStorage` root
> per folder).

## Memory and cost

**Saving** serializes only the shards being written, into one buffer, with 8 bytes left free in front of each.
`BlobReservation` asks `SaveManager` for that gap, so each shard file is the hash plus the shard's bytes, already next
to each other in the buffer: the layout writes the hash into the gap and hands storage a view of that part of the
buffer, without copying. The envelope is encoded into a small buffer of its own. Peak memory follows the shards
being written, not the whole slot. (`SaveManager` sizes the buffer from the slot's previous save, at least 16 KB, so
the first small save after a full write still allocates the full size once.)

**Loading** reads every shard file listed in the envelope and copies each into one joined payload, so a load briefly
holds about twice the slot. A slot over 2 GB in total can't be loaded (`SaveCorruptedException`, `FileIsTooLarge`).

Per shard, storage carries 28 bytes on top of the shard's own bytes (a 20-byte record in the envelope, an 8-byte hash
in the file), plus whatever a file costs on the medium. Every key is also one round trip to the storage: many small
shards cost more I/O calls than one file, which matters most for cloud storage.

With `PlayerPrefsStorage`, multi-file keeps the peak lower than single-file: PlayerPrefs stores strings, and
single-file builds one string the size of the whole save while multi-file builds one small string per shard. See
[Performance](Performance.md).
