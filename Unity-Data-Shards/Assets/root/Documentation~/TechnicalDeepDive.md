# Technical Deep Dive

How a save travels from shards to the storage medium and back, what the package guarantees about memory, threads
and ownership along the way, and which scripting defines change its behaviour. What it costs, measured:
[Performance](Performance.md).

## 1. The Arena

`SaveManager.SaveAsync` does its work in four steps:

1. **Capture.** Still on the calling thread, before anything is awaited, it records which shards this save writes
   in a bit array of `N` bits: every dirty shard, plus every clean one the layout doesn't hold yet (see
   [Dirty tracking](IDataShard.md#dirty-tracking-and-incremental-saves)).
2. **Envelope.** It builds the save's type table and records, or reuses the ones cached for the slot when the same
   `ShardStore` saves again without having gained or lost shards.
3. **Serialize.** Every captured shard is serialized into one growable buffer, the **arena**, through an
   `IBufferWriter<byte>`. The boundaries of each blob are recorded as `ShardBlobRange` values (id, offset, length).
4. **Write.** The layout turns the arena into storage keys and hands them to the storage.

The arena is a native buffer. Its first save in a slot starts at 16 KB and grows as needed; every later save
starts at the size the previous save of that slot wrote plus about 6%, so in the steady state it doesn't grow during
serialization. The range array is a `NativeArray<ShardBlobRange>` kept per slot and reused across saves; it is
released when the slot is deleted or the manager disposed.

**The shards are serialized into their final position.** Before anything is written, the layout declares how much
room it needs in front of the data:

|                        | `HeaderReservation`                        | `BlobReservation`        |
|------------------------|--------------------------------------------|--------------------------|
| `SingleFileSaveLayout` | `ExactEncodedSize(envelope) + 4 + 24N + 4` | 0                        |
| `MultiFileSaveLayout`  | 0                                          | 8 (the per-file xxHash3) |

The manager skips those gaps as it serializes, so the layout only has to fill them in afterwards:

- [Single File](SingleFileSaveLayout.md) writes its envelope, range block and payload length into the head and
  hands storage **the same buffer**: the arena is the file.
- [Multi File](MultiFileSaveLayout.md) writes each blob's hash into the eight bytes in front of it and hands
  storage a `GetSubArray` view over hash and blob, one per shard file.

Neither layout copies the payload. That the envelope has to come before the payload never required a copy; it only
required the envelope's encoded size to be known exactly before serialization, which
`EnvelopeCodec.ExactEncodedSize` supplies. An upper bound would not do: the slack would become a gap the format
can't describe.

**What a save allocates in native memory**, in the steady state, not counting the storage medium:

|                        | Per save                                |
|------------------------|-----------------------------------------|
| Arena                  | one buffer, the size of what is written |
| Blob ranges            | none: reused per slot                   |
| Dirty set              | `N` bits                                |
| `SingleFileSaveLayout` | nothing                                 |
| `MultiFileSaveLayout`  | one envelope-sized buffer               |

The layouts differ in how many keys a save touches, not in copies, and both are all-or-nothing. Single-file peaks at
the whole save and commits it in one atomic write. Multi-file peaks the same and writes `N + 1` keys: the dirty shard
files first, each under a new generation's key so no file the previous envelope names is overwritten, then the
envelope as the commit point, then deletes of the files the commit replaced. A crash at any point loads the previous
save or the new one. The envelope only ever references blobs that were written before it.

> [!NOTE]
> **Writing your own `ISaveLayout`?** `HeaderReservation` and `BlobReservation` are default interface members that
> return 0, so a layout that ignores them gets a gapless arena and has nothing to add. Override them only to claim
> space you intend to fill. If you do, the blob offsets in `ranges` are **absolute within the buffer** (they already
> include your header), and the buffer handed to `WriteAsync` arrives with the gaps in place. The shipped layouts'
> `WriteAsync` expect their own reservations: if you call them directly with a buffer of your own, leave that space
> in front of the data. See [Custom Layouts](CustomLayouts.md).

The managed pipeline (`IManagedSaveLayout`) serializes into a pooled `byte[]` instead, with no reservations; the
package ships no implementation of it yet.

## 2. Envelope Format v5

Every save begins with an envelope, at offset 0 of the slot's key in both layouts, so a save's header can be read
without knowing which layout wrote it (the [Save Viewer](SaveViewer.md) and
[`SaveSlotBrowser`](SaveSlotBrowser.md) rely on this).

```text
[Checksum:8] | hashed region:
  [FormatVersion:4][Magic:4 "SHRD"][TimestampUtc:8][TypeCount:4][RecordCount:4]
  [MetadataHash:8][Sequence:8][MetadataLength:4][Flags:4][Reserved:8]   <- v5: a 64-byte header
  per type:   [nameLen:4][utf8 name][asmLen:4][utf8 asm][schemaVersion:4]
  per record: [guid:16][typeIndex:4][generation:4]   <- one memcpy for the whole block
  (single-file layouts append [ranges][payload] here)
```

The record's generation names the file a shard lives in, for layouts that never overwrite a shard file
([`MultiFileSaveLayout`](MultiFileSaveLayout.md)); single-file leaves it at 0. Every save is written in v5. Saves in
**format v4** (0.4.0 to 0.7.1: the same layout with 20-byte records and no generation) are still read, with every
generation 0. A release that only knows v4 refuses a v5 save as `UnsupportedVersion`: a save made by a newer version
is reported as such, not as corrupted.

The v5 header is 64 bytes; v4's is the first 32, and its later fields read as zero. `MetadataHash` and
`MetadataLength` reference the save's [metadata file](SlotMetadata.md) (0 without one), so a reader can tell whether
the file still belongs to the save. `Sequence`, `Flags` and `Reserved` are written as zero and ignored on read: room
for later fields without a format version (a per-slot save counter is the planned use of `Sequence`).

- **Little-endian only.** The fixed 64-byte header and the record block are written as raw struct memory, so their
  memory layout is the file layout. Every Unity target is little-endian; on a big-endian host the codec throws
  `PlatformNotSupportedException` rather than write files nothing can read back. Variable-length fields go through
  `BinaryPrimitives`. Every header field sits on its natural alignment.
- **Fixed record stride.** A record is 24 bytes (`Pack = 4`; 20 in v4), the same under Mono and IL2CPP, so a save
  written in the Editor reads in a player.
- **The checksum covers everything after itself.** xxHash3-64 over the rest of the buffer, including the version,
  the magic and the type table: a corrupted type name is as fatal as a corrupted blob, and a flipped version bit
  can't steer the reader to a different decoder. In a single-file save it also covers the ranges and the payload.
- **Validated before anything is allocated.** The layouts verify the checksum before parsing. The decoder then
  checks the magic first (so foreign data is reported as foreign, not as a corrupt save), then the version. Both
  counts live in the fixed header, so impossible ones are rejected against the remaining byte count before any
  array is allocated; each count is also capped at 1,000,000 and each string at 64 KB, and every record's type index
  must point into the type table. All of these throw `SaveCorruptedException` with a reason.

Each type entry stores the shard type's full name, assembly name and schema version. That is what
[migrations](Migrations.md) are keyed by, so they work after the old class is deleted.

> [!IMPORTANT]
> **Format v3 (0.3.x) cannot be read.** Its version field sat outside the checksummed region and its two counts were
> split across the variable-length type table. v4 was a clean break with no upgrade path. v5 (0.8.0) reads v4; the
> format may still change before 1.0, and the package's tests load the saves every release since 0.6.0 wrote.

## 3. Ownership

- **`IStorage.WriteAsync` doesn't copy.** The caller guarantees the buffer stays valid until the returned task
  completes, so the bytes go from the buffer to the medium untouched. With the shipped layouts that buffer is the
  arena the serializer wrote into: [`FileStorage`](FileStorage.md) streams it straight from unmanaged memory and
  [`CloudSaveStorage`](CloudSaveStorage.md) wraps it in an `UnmanagedMemoryStream`.
  [`PlayerPrefsStorage`](PlayerPrefsStorage.md) is the exception, not by choice: `PlayerPrefs.SetString` takes a
  `string`, so the payload is base64-encoded into one.
- **`IStorage.TryReadAsync` reports a missing key with `Found == false`**: no exception, no extra `Exists` round
  trip. When `Found` is true the result owns a `NativeArray` and whoever consumes it disposes it. An empty stored
  payload reads as not found.
- **Disposal cascades down the chain.** `SaveManager`, `ShardStore`, layouts and storages implement `IDisposable`.
  Disposing a `SaveManager` disposes its layout, the layout disposes its storage, and a
  [`TransformStorage`](TransformStorage.md) disposes its inner storage and its transforms (also when its constructor
  rejects the chain). So one `using var manager = ...` releases everything. Each object belongs to exactly one
  owner: don't share a storage or a transform between two chains. Process-wide helpers (the storage locks, the
  shared PlayerPrefs reader) are never disposed by a storage.
- **`ShardStore.Dispose`** disposes every shard that implements `IDisposable`. A `SaveManager` never disposes the
  stores or shards you pass it.

### Disposing while an operation runs

Since 0.7.0, `SaveManager.Dispose` is safe to call while saves, loads or deletes are still running, which is what
happens when play mode stops or a scene unloads mid-save:

- Operations already in flight run to completion on the resources they started with. The release (the cached
  envelopes, the per-slot range buffers, the layout and the storage under it) happens when the last of them returns.
- That deferred release runs **on the main thread**, because a storage's `Dispose` may call main-thread-only Unity
  APIs (`PlayerPrefsStorage` calls `PlayerPrefs.Save`). An exception from it is logged, not thrown, so it never
  turns a save that succeeded into a failed one.
- With nothing in flight, `Dispose` releases at once, on the calling thread, and an exception reaches the caller.
- After `Dispose`, `SaveAsync`, `LoadAsync`, `ExistsAsync` and `DeleteAsync` throw `ObjectDisposedException`.
  Calling `Dispose` again does nothing.

## 4. Threading and Concurrency

**Background serialization.** When the serializer reports `SupportsBackgroundSerialization` (both built-in
serializers and every sample do), `SaveAsync` and `LoadAsync` move serialization, deserialization and migrations to
the thread pool. They return to the main thread before calling the layout and the storage, and before returning to
you, on every path, including exceptions and cancellation. Layouts and storages may therefore use Unity APIs.

**Don't change a shard during a save.** With background serialization the shard is read on a pool thread while
`SaveAsync` is in flight; a change made meanwhile is a data race, and its dirty flag is lost when the save clears
the flags it captured.

**One operation in flight per slot.** The arenas, `PooledArrayBufferWriter` and `TransformStorage`'s ping-pong
buffers are single-operation by design, so overlapping `SaveAsync`, `LoadAsync` or `DeleteAsync` calls on the
**same** slot of one `SaveManager` break the contract. Different slots may run concurrently. What a broken contract
does depends on the build:

| Build                                 | Overlapping calls on one slot                                    |
|---------------------------------------|------------------------------------------------------------------|
| `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` | queue behind a real per-slot lock and run one after the other    |
| `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` | the second call throws `InvalidOperationException` at once       |
| neither                               | nothing checks; the overlap corrupts the operation's buffers    |

`DeleteAsync` evicts the slot's cached envelope and deletes the data inside one locked section, so a concurrent
save can't repopulate the cache for a slot being deleted.

**Storage locks are per resource, process-wide.** Two `FileStorage` instances over one directory name the same
files, so the lock that guards a file (its tmp/bak write sequence, and the read that may restore a `.bak`) is keyed
by the resolved absolute path, case-insensitively, not held by either instance. They meet on it without referencing
each other. That is what makes the [Save Viewer](SaveViewer.md) safe to refresh while play mode saves: it builds
its own storage and could never be handed the game's. The storage locks are compiled in under
`ENABLE_PERSISTENCE_SAFE_CONCURRENCY` and **always in the Editor**; a player without the define has no viewer, so
the only caller left is your own code, which the define governs.

**Free locks cost nothing.** A free slot or file is entered synchronously, from any thread, on both async backends
(0.7.0; before, with UniTask, each entry waited one frame and threw on a pool thread). A contended entry resumes
like any awaited `Task`.

**Play mode with domain reload disabled.** The storage locks are static, so without a domain reload they would
outlive a play session, and a file whose operation never finished would stay locked for the rest of the Editor
session. They are dropped when play mode is left (0.7.0): through Unity's `[OnExitingPlayMode]` lifecycle attribute
on Unity 6000.5 and newer, through `EditorApplication.playModeStateChanged` before. An operation still holding a
lock at that moment releases the lock it was handed, never a newer one, so dropping them is safe.

**Two processes** over one save directory (two Editors, or an Editor and a standalone build) are out of scope: no
lock coordinates them.

## 5. Safety Checks and Scripting Defines

| Define                                | Set by                                                     | Effect                                                                                                                                                                                                                                                          |
|---------------------------------------|------------------------------------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` | menu **Tools/Saesentsessis/Persistence/Integrity Checks**  | Programmer-error checks on your own data: buffer capacity, envelope counts and string length on **write**, rejection of value-type shards in `ShardStore`, the one-operation-per-slot detector, a warning for PlayerPrefs values over Unity's 2 KB guidance, and, in the Editor, a warning for shards changed without their [dirty flag](IDataShard.md#dirty-tracking-and-incremental-saves). |
| `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` | menu **Tools/Saesentsessis/Persistence/Safe Concurrency**  | A real per-slot lock in `SaveManager`, the per-file storage locks in players, and concurrent key caches inside the storages.                                                                                                                                    |
| `PERSISTENCE_HAS_UNITASK`             | detected: `com.cysharp.unitask` 2.0.0 or newer is installed | The UniTask async backend (section 6).                                                                                                                                                                                                                          |
| `PERSISTENCE_LEGACY_LIFECYCLE`        | you, in **Player Settings > Scripting Define Symbols**     | On Unity 6000.5 and newer, drops the storage locks through `playModeStateChanged` instead of the `[OnExitingPlayMode]` attribute. Only for working around a problem with the lifecycle attributes.                                                            |

The two menu items toggle their define for the active build target; the checkmark reads the define back. Both are
switched **on** the first time the package loads in a project in the Editor, and that is recorded in the project's
user settings, so turning one off sticks. In batch mode the package never touches the defines: a CI project
declares the ones it wants in its `ProjectSettings`. Clear them in a shipping build's target if you want the checks
stripped.

Two categories of check are **never** gated and run in every build, because stripping them would remove a security
or correctness boundary, not an assert:

- **validation of untrusted data read from storage:** checksums, bounds, count plausibility, type resolution (only
  types implementing `IDataShard` are ever instantiated), and the decompression limits of the
  [compression transforms](TransformStorage.md);
- **validation of caller input on public entry points:** a null or empty slot, a call on a disposed `SaveManager`,
  a null transform in a chain, and `FileStorage`'s path confinement. A key may not escape the save root, whether by
  `..`, by a rooted path, or by anything else the platform's own normalization would resolve outward.
  **A key or file extension may not contain a backslash, on any platform** (0.7.0, `InvalidPathException`). It
  separates directories on Windows only, so the same key would name different files on a PC and on a phone, and on
  Android a file named with one can be written but not read back. Nest keys with `/`.

## 6. Async Backend

The async API is the same with or without [UniTask](https://github.com/Cysharp/UniTask):

- **With UniTask 2.0.0 or newer installed**, the package detects it (the `PERSISTENCE_HAS_UNITASK` version define,
  nothing to configure) and its async methods return `UniTask` and `UniTask<T>`. Recommended: awaits allocate less
  (see [Performance](Performance.md#unitask)).
- **Without it**, the same methods return `Task` and `Task<T>`. Returning to the main thread goes through a small
  dispatcher driven by the PlayerLoop (and by `EditorApplication.update` in the Editor), not through a
  `SynchronizationContext`.

Code that awaits the calls or holds the results in `var` compiles either way; code that names `Task` in a variable
or field type has to change when UniTask is installed or removed.

On WebGL there is only one thread. Work the package would hand to the thread pool (`FileStorage`'s file access, and
serialization with a serializer that supports background serialization) runs inline there instead: a hop to the
thread pool on a single-threaded page does not come back (`PersistenceTask.HasThreadPool` is false there). On WebGL
the file system lives in memory, so the file work is a memory copy, not a disk access.
