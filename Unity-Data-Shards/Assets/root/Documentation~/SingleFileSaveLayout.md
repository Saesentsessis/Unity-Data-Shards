# Single File Save Layout

Class: `SingleFileSaveLayout` (namespace `Saesentsessis.Persistence.Layout`), created with `new SingleFileSaveLayout(storage)`
or from a `SingleFileSaveLayoutDescriptor`

A save layout that writes a whole slot into one storage key: the envelope, the blob index and every shard's bytes in
one file, written in one atomic write. The simplest layout and the right default for most games.

## Overview

A layout decides how a save maps onto storage keys. `SingleFileSaveLayout` uses exactly one key per slot: with
[`FileStorage`](FileStorage.md) and the slot `"slot-1"`, that is the file `<root>/slot-1.save`.

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;

var layout = new SingleFileSaveLayout(new FileStorage());
using var manager = new SaveManager(new UnityJsonSerializer(), layout);

await manager.SaveAsync("slot-1", store);
```

- **Every save rewrites the whole slot.** The layout sets `RequiresFullSnapshot`, so
  [`SaveManager`](SaveManager.md) serializes every shard on every save, dirty or not. Dirty tracking on your shards
  costs nothing here and helps nothing; it matters with [Multi File](MultiFileSaveLayout.md).
- **A save lands whole or not at all.** The slot is one key, so the storage's own atomic write is the save's atomic
  write. With `FileStorage` a crash mid-save leaves the previous save intact (see
  [crash-safe writes](FileStorage.md#crash-safe-writes)).
- **One checksum covers the file.** The envelope's xxHash3-64 checksum covers everything after its own 8 bytes: the
  envelope, the blob index and the payload. One flipped bit anywhere fails the load with `SaveCorruptedException`,
  before anything is parsed.
- **No payload copy on save.** See [Peak memory](#peak-memory).
- **It owns the storage.** Disposing the layout disposes the storage it was given; disposing the `SaveManager`
  disposes the layout.

> [!NOTE]
> **Use it with cloud storage.** Cloud Save caps a player at 200 files. A single-file slot costs one of them however
> many shards it holds; a multi-file slot costs one per shard plus one. See
> [CloudSaveStorage](CloudSaveStorage.md).

### When to pick Multi File instead

`SingleFileSaveLayout` rewrites every byte of the slot on every save. That is fine for the usual save (tens of shards,
a few hundred KB) and for autosaves of that size. Consider [`MultiFileSaveLayout`](MultiFileSaveLayout.md) when a slot
is large and only a few shards change between saves, for example a big world where each save touches one region.
Both layouts land a save whole or not at all. The trade is more files and more storage calls per save, one listing
the first time a layout saves a slot, and (in the cloud) Cloud Save's 200-file limit.

### Kept versions

The layout keeps [versions](SlotVersions.md) of a slot (the previous save, backups) as whole save files under
`slot/<version>`. Over [`FileStorage`](FileStorage.md) keeping the previous save is a rename and costs no extra I/O;
over any other storage each kept version costs a read and a write of the whole save. Deleting a slot deletes its
versions.

## Properties

| Property  | Description                                                                                               | Default  |
|-----------|-----------------------------------------------------------------------------------------------------------|----------|
| `storage` | The storage the slot is written to. Required (`ArgumentNullException` otherwise). The layout disposes it. | Required |

`SingleFileSaveLayoutDescriptor` has no settings of its own: its `Create(storage)` wraps the storage you pass it (see
[Descriptors](Descriptors.md)).

## Scripting

| Member                                            | Description                                                                                                                                 |
|---------------------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------|
| `RequiresFullSnapshot`                            | Always `true`: every shard is serialized on every save.                                                                                     |
| `HeaderReservation(in SaveEnvelope, int)`         | The exact size of everything in front of the payload: envelope + 4 + 24 per blob + 4.                                                       |
| `WriteAsync(slot, envelope, payload, ranges, ct)` | Fills the reserved head of `payload`, checksums the whole buffer and hands it to storage as is.                                             |
| `ReadAsync(slot, allocator, ct)`                  | Reads the key, verifies the checksum, parses the envelope and the blob index. Throws `InvalidOperationException` when the slot has no save. |
| `ExistsAsync(slot, ct)`                           | Whether the storage has the slot's key.                                                                                                     |
| `DeleteAsync(slot, ct)`                           | Deletes the slot's key and its [versions](SlotVersions.md) (every `slot/<version>` key a listing finds; `slot/old` over a storage that can't list). |
| `TryGetSlot(key, out slot)`                       | `ISlotKeyMapper`: every non-empty key is a slot of its own, except a version's `slot/<version>`, which belongs to `slot`. Used by [`SaveSlotBrowser`](SaveSlotBrowser.md). |
| `IVersionedSaveLayout` members                    | Kept versions: see [Slot Versions](SlotVersions.md). A restore checks the version's checksum before anything is written.                    |
| `Dispose()`                                       | Disposes the storage.                                                                                                                       |

You normally don't call these yourself: `SaveManager` does. Calling `WriteAsync` directly needs a buffer laid out the
way `SaveManager` lays it out (header space reserved, blob offsets counted from the start of the buffer); see
[Custom Layouts](CustomLayouts.md).

## File format

```text
[envelope]          header, type table and record block; the checksum at offset 0 covers the whole file
[rangeCount:4]      equal to the envelope's record count
[ranges]            rangeCount x 24 bytes: [id:16][offset:4][length:4]
[payloadLength:4]
[payload]           every shard's bytes, back to back
```

All integers are little-endian. Range offsets count from the start of the payload. The envelope is described in the
[Technical Deep Dive](TechnicalDeepDive.md): a fixed 64-byte header (32 in format v4), one entry per shard type (full name, assembly
name, schema version) and a 24-byte record per shard (format v5; this layout leaves each record's generation at 0).

Per shard, the file carries 48 bytes on top of the shard's own bytes: the 24-byte record and the 24-byte range. Per
type, it carries the type's names and 12 bytes.

The envelope sits at offset 0, as in every layout, so [`SaveSlotBrowser`](SaveSlotBrowser.md) and the
[Save Viewer](SaveViewer.md) can read a slot's header without knowing the layout. Reading the header still reads the
whole file, since the checksum covers all of it.

On load every count and range is checked against the bytes actually present: a truncated or tampered file throws
`SaveCorruptedException` with a reason (`ChecksumMismatch`, `TruncatedFile`, `RecordCountOverflow`) rather than
reading past the data.

## Peak memory

**Saving** uses one buffer the size of the file (`SaveManager` sizes it from the slot's previous save, at least
16 KB, so it rarely grows while shards are serialized). Before any shard is serialized, the layout tells `SaveManager` how
many bytes it needs in front of the payload (`HeaderReservation`). The envelope's exact size is known before
serialization starts, so `SaveManager` leaves that gap and serializes the shards straight behind it. The layout then
writes the envelope, the blob index and the payload length into the gap and hands the same buffer to storage: the
buffer the shards were serialized into is the file. With `FileStorage`, nothing is copied on the way to disk.

**Loading** holds the save once: the storage reads the whole file into one buffer, in the allocator the caller asked
for, and the payload handed on for deserialization is a view into the end of that buffer. Nothing is copied. (Before
0.8.0 the layout copied the payload into a second buffer, so a load briefly held twice the save.)

Serializers and storages add their own costs on top: `UnityJsonSerializer` keeps a string per shard, and
`PlayerPrefsStorage` and transforms build their own buffers. [Performance](Performance.md) lists what each
combination allocates.
