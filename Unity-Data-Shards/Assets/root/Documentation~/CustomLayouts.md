# Custom Layouts

Interface: `ISaveLayout` (namespace `Saesentsessis.Persistence.Core`), with the optional `IIncrementalSaveLayout` and
`ISlotKeyMapper`

How to write your own save layout: the part of the pipeline that decides which storage keys a save occupies and what
bytes go into each. Most games never need one; [Single File](SingleFileSaveLayout.md) and
[Multi File](MultiFileSaveLayout.md) cover the usual cases.

## Overview

[`SaveManager`](SaveManager.md) serializes the shards into one buffer (the payload arena) and hands the layout three
things: the slot name, the envelope (the save's metadata: shard types and one record per shard) and the arena with a
list of blob ranges (`ShardBlobRange`: shard id, offset, length). The layout writes them to an
[`IStorage`](CustomStorages.md) in whatever shape it wants. On load it does the reverse and returns a
`SaveLayoutResult`.

A layout implements `ISaveLayout`, and may add two optional capabilities:

- `IIncrementalSaveLayout`, if it writes shards separately and can say which ones it already holds;
- `ISlotKeyMapper`, if it should work with [`SaveSlotBrowser`](SaveSlotBrowser.md) and the [Save Viewer](SaveViewer.md).

Write a layout when the storage shape itself must change: a format another tool reads, shards grouped into a few
files by region, a slot split across two backends. To compress or encrypt, use a
[`TransformStorage`](TransformStorage.md) instead; to talk to a new backend, write a [storage](CustomStorages.md).

> [!NOTE]
> **Async return types follow the package's backend.** With UniTask installed, `WriteAsync` and `DeleteAsync` return
> `UniTask`, `ReadAsync` returns `UniTask<SaveLayoutResult>` and `ExistsAsync` returns `UniTask<bool>`. Without it they
> are `Task`, `Task<SaveLayoutResult>` and `Task<bool>`. The samples below use `Task`; write your layout for the one
> your project has.

### The contract

**Full or incremental.** `RequiresFullSnapshot` decides what a save hands you.

- `true`: `ranges` holds every shard, every save. Simple and always safe.
- `false`: `ranges` holds only the shards `SaveManager` decided to write (the dirty ones, plus the ones you don't
  report as held; see [below](#iincrementalsavelayout)). The envelope still lists **every** shard. You promise that
  every shard in the envelope and not in `ranges` is already on storage from an earlier save.

**Ranges.** `ranges.Length` is the number of blobs in this save. Offsets are absolute within `payload`, so they
include any space you reserved. The blobs are in the order of the shard list given to `SaveAsync`, which is also the
order of the envelope's records; in a full snapshot, `ranges[i]` belongs to `envelope.Records[i]`.

**Record generations.** Each envelope record has a `Generation` (format v5, 0.8.0), stored with the envelope and read
back with it. `SaveManager` leaves it at 0, and [`MultiFileSaveLayout`](MultiFileSaveLayout.md) uses it to name which
file holds each shard so that a save never overwrites one. The records are read-only outside the package, so a custom
layout can read a generation but not set one yet; ignore it unless you are reading saves written by multi-file.

**Buffers are borrowed.** `payload` and `ranges` stay valid until the task you return completes. Don't keep them, and
don't dispose them. `IStorage.WriteAsync` has the same rule, so you can hand it a slice of `payload`
(`payload.GetSubArray(...)`) and await it without copying.

**The envelope.** Encode it with `EnvelopeCodec.Write(envelope, writer)` and then `EnvelopeCodec.PatchChecksum(bytes)`
over everything the checksum should cover (it hashes everything past the first 8 bytes of the span you give it). On
read, call `EnvelopeCodec.ValidateChecksum(bytes)` first and `EnvelopeCodec.Read(bytes, out consumed)` after.
`ExactEncodedSize(envelope)` is the exact size; `MaxEncodedSize(envelope)` a cheap upper bound for growable buffers.

**Put the envelope at offset 0 of the slot's own key.** `SaveSlotBrowser.ReadHeaderAsync` and the Save Viewer read a
slot's header from there without asking the layout.

**Reading.** Return a `SaveLayoutResult(envelope, payload, ranges)` allocated with the `allocator` you're given; the
caller owns and disposes it. When the payload already sits inside a buffer you read (the file, say), return
`SaveLayoutResult(envelope, buffer, payloadOffset, payloadLength, ranges)` instead: the payload is a view into
`buffer`, nothing is copied, and `Dispose` releases the whole buffer. A range outside `buffer` throws
`ArgumentOutOfRangeException` in every build (the buffer stays yours then). `ranges[i]` must belong to `envelope.Records[i]` (the ids are compared, and a mismatch
throws `SaveCorruptedException` with `CorruptedLayout`), and offsets count from the start of the returned payload. The
shipped layouts throw `SaveNotFoundException` when the slot has no save; throw it too, or `SaveManager.TryLoadAsync`
reports `StorageFailed` instead of `NotFound`. Copy `RecoveredFromCrash` from the read of the envelope to the result.

**Treat stored data as untrusted.** Verify checksums before parsing, check every length and offset against the bytes
you actually have, and throw `SaveCorruptedException` with a reason when something is off. Never index past the data.

**Threads and ownership.** `SaveManager` calls the layout on the main thread in normal use: after serializing on the
thread pool it switches back to the main thread before calling `WriteAsync`, so a layout or storage may touch Unity
APIs. Only one operation per slot runs at a time ([SaveManager](SaveManager.md) states who guarantees it), so a
layout's per-slot state needs no lock of its own; different slots may run at the same time. The shipped layouts dispose their storage in `Dispose()`, and `SaveManager` disposes its layout; follow the
same rule so one `using var manager` releases everything.

### Reserving room in front of the data

A layout that writes bytes **in front of** shard data (a header, a per-blob checksum) would have to copy the whole
payload into a buffer of its own to make room. Ask for the room up front instead and the shards are serialized
straight into their final place:

- `HeaderReservation(in SaveEnvelope envelope, int blobCount)`: bytes to leave free before the first blob.
- `BlobReservation`: bytes to leave free before every blob.

Both default to 0, so a layout that ignores them works unchanged. If you use them:

- **The reservation must be exact and filled completely.** The payload starts at the next byte and no format here can
  express a gap. Size an envelope with `ExactEncodedSize`, never with the bound. The reserved bytes arrive
  uninitialised.
- **Offsets include the reservation.** With `HeaderReservation` = H, the first blob starts at H or later. With
  `BlobReservation` = B, blob `i` has B free bytes at `ranges[i].Offset - B`. Subtract H if your file stores offsets
  relative to the payload, as single-file does.

| Shipped layout         | `HeaderReservation`                        | `BlobReservation`        |
|------------------------|--------------------------------------------|--------------------------|
| `SingleFileSaveLayout` | `ExactEncodedSize(envelope) + 4 + 24N + 4` | 0                        |
| `MultiFileSaveLayout`  | 0                                          | 8 (the per-file xxHash3) |

Single-file fills its head and hands storage the arena itself: the arena is the file. Multi-file writes each blob's
hash into the 8 bytes before it and hands storage a `GetSubArray` view of hash plus blob.

> [!NOTE]
> Calling `SingleFileSaveLayout.WriteAsync` or `MultiFileSaveLayout.WriteAsync` from your own code (to wrap one, say)
> needs a buffer with their reservations already in place. A wrapping layout should forward both members to the
> layout it wraps, as in the sample below.

### IIncrementalSaveLayout

An incremental layout (`RequiresFullSnapshot == false`) is handed only the shards `SaveManager` writes. Dirty flags
alone aren't enough to decide that: a shard can be clean and still have nothing on storage. Two ordinary sequences
get there:

- load a slot, remove a shard, save (its file is deleted), add the same shard back unchanged, save again: the shard is
  clean, so it isn't written, and the envelope lists a file that no longer exists;
- load slot A and save it as slot B: loading clears every dirty flag, so B gets an envelope and no shard data.

`IIncrementalSaveLayout.GetPersistedIds(slot)` closes both. `SaveManager` writes a shard when it is dirty **or** when
its id isn't in that list.

- **Never report an id whose data might be missing.** Over-reporting gives a save that can't be loaded;
  under-reporting only costs bytes. An empty span means "I hold nothing" and makes every shard be written.
- **The span is read once, synchronously**, before anything is awaited. It may point into your own storage, so it
  only has to stay valid until your next call.
- **Return the ids in envelope order** when you can: an unchanged shard set is then settled with one ordered pass and
  no hash set.

**What not implementing it costs.** A layout with `RequiresFullSnapshot == false` that doesn't implement
`IIncrementalSaveLayout` is treated as holding nothing: every shard is written on every save, which is always safe and
never incremental. `SaveManager` logs a warning when it is created with such a layout, in the Editor and in
development builds.

### ISlotKeyMapper

[`SaveSlotBrowser`](SaveSlotBrowser.md) lists a storage's keys and needs to know which slot each key belongs to.
`TryGetSlot(storageKey, out slot)` answers that:

- return `false` for a key your layout never writes, so it is skipped;
- return `slot` as a **slice of `storageKey`**, so grouping a listing allocates nothing;
- `slot.Length == storageKey.Length` means the key is the slot's own key, the one holding the envelope; a shorter
  slot means the key is one of the slot's other files.

Single-file maps every key to itself. Multi-file returns the part before the last `/` when the last segment is
32 hex characters, optionally followed by `-` and 8 more (a shard file and its generation), and the whole key
otherwise.

### IVersionedSaveLayout

Implement it to support [slot versions](SlotVersions.md): a save that keeps the previous one, and versions read,
listed, copied, renamed, restored and deleted. Store a version under `SlotVersionNames.BuildKey(slot, version)` in the
same format as the live save, so every reader of a save reads it too; move and copy keys through
`StorageKeyOperations`, which uses the storage's `IMovableStorage` when it has one. Your `DeleteAsync` should delete
the slot's versions, and your `ISlotKeyMapper` should fold version keys into their slot
(`SlotVersionNames.TryGetVersionKey`).

`WriteKeepingPreviousAsync(LayoutWrite write, ct)` takes the save in one struct: what `WriteAsync` gets (`Slot`,
`Envelope`, `Payload`, `Ranges`) and `KeepPreviousAs`, the version the previous save becomes. The caller owns the
arrays, as with `WriteAsync`.

### ISlotMetadataLayout

Implement it to store a save's optional [metadata file](SlotMetadata.md). `SaveManager` calls `CommitMetadataAsync`
after every save your `WriteAsync` committed: move `SlotVersionNames.MetadataKey(slot)` to `MetadataKey(slot, keptAs)`
when the previous save was kept, then write the new file there, or remove it when the save has none. Move and copy
`MetadataKey(slot, version)` along with your versions, and read files back in `ReadMetadataAsync`. The envelope already
carries the file's hash and length, so a reader can check a file against its save. A failure in `CommitMetadataAsync`
is logged and reported in `SaveResult`, never thrown to the caller of the save.

### ISynchronousSaveLayout

Implement it so `SaveManager.TrySaveImmediately` works with your layout: `Write(in LayoutWrite write)` writes what
`WriteAsync` would (or `WriteKeepingPreviousAsync`, when `write.KeepPreviousAs` isn't null), through
`StorageKeyOperations.AsSynchronous(storage)`, and `CommitMetadata` does what `CommitMetadataAsync` does.
`SupportsSynchronous` is whether your storage's synchronous members work here. Clean-up that isn't needed for the save
to be whole may wait for the slot's next save.

### Slot names

`SaveManager` calls `ISaveLayout.ValidateSlot(slot)` on every operation. The default refuses the names
`SlotVersionNames` reserves for versions and their metadata files (a last segment `old`, `backup_<tag>-<time>`,
`meta` or `meta_<version>`); override it when your keys
have shapes of their own a slot name could collide with, and keep calling `SlotVersionNames.ThrowIfReservedSlot`.

### Managed layouts

`IManagedSaveLayout` is a managed-memory version of `ISaveLayout`: the arena is a pooled `byte[]`, `WriteAsync` takes
`ReadOnlyMemory<byte>` and `ReadOnlyMemory<ShardBlobRange>`, and `ReadAsync` returns a `ManagedSaveLayoutResult`.
`SaveManager` and `SaveManagerBuilder.WithLayout` accept one. The package ships no implementation, and the managed
path has no reservations yet (`HeaderReservation` and `BlobReservation` don't exist there), so a managed layout that
needs a header copies the payload. Its storage counterpart, `IManagedStorage`, has no implementation either. Prefer
`ISaveLayout`.

## Scripting

`ISaveLayout`:

| Member                                            | Description                                                                                                    |
|---------------------------------------------------|----------------------------------------------------------------------------------------------------------------|
| `RequiresFullSnapshot`                            | `true`: every shard is handed over on every save. `false`: only the shards `SaveManager` decided to write.     |
| `HeaderReservation(in SaveEnvelope, int)`         | Bytes to leave free before the first blob. Default: 0.                                                         |
| `BlobReservation`                                 | Bytes to leave free before every blob. Default: 0.                                                             |
| `WriteAsync(slot, envelope, payload, ranges, ct)` | Writes the save. `payload` includes the reserved space, which this method fills. Borrowed until the task ends. |
| `ReadAsync(slot, allocator, ct)`                  | Reads the save. Returns envelope, payload and ranges; the caller owns the result.                              |
| `ExistsAsync(slot, ct)`                           | Whether a save exists for the slot.                                                                            |
| `DeleteAsync(slot, ct)`                           | Removes everything the slot stored.                                                                            |
| `ValidateSlot(slot)`                              | Throws `ArgumentException` for a slot name the layout can't store. Default: the reserved version names.       |
| `Dispose()`                                       | Releases the layout. The shipped layouts dispose their storage here.                                           |

Optional capabilities:

| Member                                         | Description                                                                                          |
|------------------------------------------------|------------------------------------------------------------------------------------------------------|
| `IIncrementalSaveLayout.GetPersistedIds(slot)` | Ids whose data the layout holds for the slot. Empty: holds nothing.                                  |
| `ISlotKeyMapper.TryGetSlot(key, out slot)`     | The slot a storage key belongs to, as a slice of the key; `false` for a key the layout never writes. |
| `IVersionedSaveLayout`                         | Kept versions of a slot; see [Slot Versions](SlotVersions.md).                                       |

Helpers (`Saesentsessis.Persistence.Layout`):

| Member                                        | Description                                                                                       |
|-----------------------------------------------|---------------------------------------------------------------------------------------------------|
| `EnvelopeCodec.ExactEncodedSize(in envelope)` | The exact number of bytes `Write` appends.                                                        |
| `EnvelopeCodec.MaxEncodedSize(in envelope)`   | A cheap upper bound, for growable buffers.                                                        |
| `EnvelopeCodec.Write(in envelope, writer)`    | Appends the envelope to an `IBufferWriter<byte>`. The checksum field is left for `PatchChecksum`. |
| `EnvelopeCodec.PatchChecksum(span)`           | Hashes everything past the first 8 bytes of `span` and writes the hash into them.                 |
| `EnvelopeCodec.ValidateChecksum(span)`        | Throws `SaveCorruptedException` when the stored hash doesn't match.                               |
| `EnvelopeCodec.Read(span, out consumed)`      | Parses an envelope, checking every count against the bytes present.                               |
| `SaveLayoutResult(envelope, payload, ranges)` | What `ReadAsync` returns. `Dispose()` frees the payload and the ranges.                           |
| `ShardBlobRange(id, offset, length)`          | One blob in the arena.                                                                            |

## Sample: a wrapping layout

A layout that forwards everything to another layout and logs how long each save took. It shows the members a wrapper
must forward: the reservations (or the inner layout gets a buffer without the room it expects), the persisted ids (or
an incremental inner layout falls back to full writes) and the key mapping (or slot listing stops working).

```csharp
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Unity.Collections;

public sealed class TimedLayout : ISaveLayout, IIncrementalSaveLayout, ISlotKeyMapper
{
    private readonly ISaveLayout _inner;

    public TimedLayout(ISaveLayout inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    public bool RequiresFullSnapshot => _inner.RequiresFullSnapshot;

    public int BlobReservation => _inner.BlobReservation;

    public int HeaderReservation(in SaveEnvelope envelope, int blobCount)
        => _inner.HeaderReservation(envelope, blobCount);

    public async Task WriteAsync(string slot, SaveEnvelope envelope, NativeArray<byte> payload,
        NativeArray<ShardBlobRange> ranges, CancellationToken cancellation = default)
    {
        var watch = Stopwatch.StartNew();
        await _inner.WriteAsync(slot, envelope, payload, ranges, cancellation);
        UnityEngine.Debug.Log($"Saved '{slot}': {ranges.Length} shards in {watch.ElapsedMilliseconds} ms");
    }

    public Task<SaveLayoutResult> ReadAsync(string slot, Allocator allocator, CancellationToken cancellation = default)
        => _inner.ReadAsync(slot, allocator, cancellation);

    public Task<bool> ExistsAsync(string slot, CancellationToken cancellation = default)
        => _inner.ExistsAsync(slot, cancellation);

    public Task DeleteAsync(string slot, CancellationToken cancellation = default)
        => _inner.DeleteAsync(slot, cancellation);

    // An empty span means "holds nothing", which is always safe.
    public ReadOnlySpan<SerializableGuid> GetPersistedIds(string slot)
        => _inner is IIncrementalSaveLayout incremental ? incremental.GetPersistedIds(slot) : default;

    public bool TryGetSlot(ReadOnlySpan<char> storageKey, out ReadOnlySpan<char> slot)
    {
        if (_inner is ISlotKeyMapper mapper)
            return mapper.TryGetSlot(storageKey, out slot);

        slot = default;
        return false;
    }

    public void Dispose() => _inner.Dispose();
}
```

```csharp
using var manager = new SaveManager(serializer, new TimedLayout(new MultiFileSaveLayout(new FileStorage())));
```

For a layout written from scratch, the two shipped layouts are the reference: `SingleFileSaveLayout.cs` and
`MultiFileSaveLayout.cs` in `Runtime/Layout/` show the envelope encoding, the reservations, the read-side validation
and (in multi-file) the membership tracking.
