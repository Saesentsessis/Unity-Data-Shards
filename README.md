<div align="center">
    <h1>Unity Data Shards</h1>

[![OpenUPM](https://img.shields.io/npm/v/com.saesentsessis.unity-data-shards?label=OpenUPM&registry_uri=https://package.openupm.com&labelColor=333A41 'OpenUPM package')](https://openupm.com/packages/com.saesentsessis.unity-data-shards/)
[![Unity Editor](https://img.shields.io/badge/Editor-X?style=flat&logo=unity&labelColor=333A41&color=2A2A2A 'Unity Editor supported')](https://unity.com/releases/editor/archive)
[![Unity Runtime](https://img.shields.io/badge/Runtime-X?style=flat&logo=unity&labelColor=333A41&color=2A2A2A 'Unity Runtime supported')](https://unity.com/releases/editor/archive)
[![Tests Passed](https://github.com/Saesentsessis/Unity-Data-Shards/actions/workflows/release.yml/badge.svg 'Tests Passed')](https://github.com/Saesentsessis/Unity-Data-Shards/actions/workflows/release.yml)<br/>
[![Releases](https://img.shields.io/github/release/Saesentsessis/Unity-Data-Shards.svg)](https://github.com/Saesentsessis/Unity-Data-Shards/releases)
[![Stars](https://img.shields.io/github/stars/Saesentsessis/Unity-Data-Shards 'Stars')](https://github.com/Saesentsessis/Unity-Data-Shards/stargazers)
[![License](https://img.shields.io/github/license/Saesentsessis/Unity-Data-Shards?label=License&labelColor=333A41)](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/LICENSE)

</div>

**Unity Data Shards** is a performance-first save-system abstraction. Save data is
modeled as a flat set of **shards** — GUID-identified units serialized independently —
flowing through a zero-copy arena pipeline into pluggable serializers, layouts, and
storage backends.

One payload-sized native allocation per save — the arena — regardless of shard count, plus a bitmask of
the dirty set. Shards are serialized into their final position, so the recommended configuration
copies the payload zero times on its way to disk. No exact-size buffer contracts. No main-thread
serialization stalls.

![Logo](https://raw.githubusercontent.com/Saesentsessis/Unity-Data-Shards/main/resources/images/Logo.png)

## The Problem & The Solution

Typical Unity save systems serialize one monolithic object graph: every save rewrites
everything, every schema change risks the whole file, and the serializer's allocation
habits leak into your frame time. Worse, most serializer contracts force either a
double serialization pass (pre-measuring the output size) or a full intermediate copy.

**This package splits save data into independent shards and pools their bytes in a
single contiguous arena.** Serializers append through the standard
`IBufferWriter<byte>` protocol, so the pipeline — not the serializer — owns the memory.
Dirty tracking makes incremental saves write only what changed; the envelope (type
table + records) is cached per slot and rebuilt only when membership changes; blob-level
migrations upgrade old data before deserialization, even when the original C# type no
longer exists.

```text
IDataShard[] ──► ISerializer ──► arena (NativeList<byte> / pooled byte[])
                                   │  layout framing reserved in place,
                                   │  + ShardBlobRange[] (id, offset, length)
                                   ▼
                              ISaveLayout  (fills the reservations — no payload copy)
                                   │  envelope codec v5 + xxHash3 checksum
                                   ▼
                          [TransformStorage]  (optional compression/encryption chain)
                                   ▼
                               IStorage  (FileStorage / PlayerPrefsStorage / custom)
```

## Core Features

- **Arena Pipeline:** all shard bytes land in one contiguous buffer indexed by
blittable `(id, offset, length)` ranges. **One** payload-sized native allocation per save whatever the
shard count — the range array is reused per slot, and layouts reserve their framing inside the
arena rather than assembling in a buffer of their own. Disposal is a couple of frees instead of one
per shard.
- **`IBufferWriter<byte>` Serializer Contract:** no exact-size returns, no pre-measure
pass, no intermediate copies. Any writer-based serializer (MessagePack-CSharp,
`Utf8JsonWriter`, custom binary) plugs in directly.
- **Background Serialization:** serializers declaring `SupportsBackgroundSerialization`
run on the thread pool; the pipeline restores main-thread affinity before touching
Unity APIs — even on exception paths.
- **Incremental Saves:** shards expose `IsDirty`; layouts that don't require a full
snapshot receive only dirty blobs — plus any shard the layout reports it is *not* already
holding, so a restored shard or a save-as never commits an envelope over missing files. The
save envelope is cached per slot and invalidated by a `ShardStore` generation counter.
- **Integrity by Default:** envelope format v5 is little-endian, fully bounds-checked
on read, and gated by an xxHash3-64 checksum over everything past the checksum field
itself — the version, the magic and both counts are inside the hashed region, so a
flipped version bit cannot steer the reader to a different decoder. Corruption throws
`SaveCorruptedException` before a single byte is parsed.
- **Hostile Saves, Not Just Corrupt Ones:** a save file is treated as untrusted input.
Storage keys are confined to the save root by full-path normalization; a compressed
payload's declared output length is bounded by the format's maximum expansion before
anything is reserved; envelope counts are checked against the remaining bytes up front.
None of it is behind a scripting define. Where you need to detect *deliberate* edits
rather than accidental damage, `AesCbcHmacTransform`'s keyed tag does what the
envelope's unkeyed checksum cannot — anyone can recompute a checksum.
- **Blob-Level Migrations:** `IShardMigration` transforms raw serialized bytes keyed by
the *stored type name*, so schema upgrades can reshape fields and rename types even
after the legacy class was deleted.
- **Crash-Safe File Storage:** atomic tmp/bak write dance with automatic backup
restore. Reads go through `AsyncReadManager` straight into unmanaged memory — no managed
intermediate and no thread blocked on the transfer. Writes stream from that same unmanaged buffer
on a pool thread, so nothing is copied and the main thread is never held.
- **Transform Chain:** `TransformStorage` decorates any storage backend with a
reversible `IStorageTransform` chain — zero changes to the manager or layouts.
Dependency-free `DeflateTransform`, `AesCbcHmacTransform` (AES-256-CBC + HMAC-SHA256,
encrypt-then-MAC) and `XorTransform` ship in the box; LZ4 and Zstandard are one-file
samples.
- **Slot Versions:** a save can keep the previous one as `old`, and any slot can keep dated
backups, listed, loaded and restored through `SaveManager`. With `FileStorage` keeping the previous
save is a rename, no extra I/O; multi-file versions share the shard files that didn't change. The
Backups sample adds timed automatic backups and a load that restores the newest version that loads.
- **Save Demo sample:** a scene with a tiny game and its save menu: save under any name, load, undo a save, delete,
and list saves with a summary. The place to start.
- **Autosave sample:** saves on a timer, on pause, focus loss and quit, keeps the last few autosaves as
versions of one slot, and lets the game block triggers while it must not be saved (a cutscene, a fight), with a
window that shows who blocks what. Needs `com.saesentsessis.unity-collections-specialized`.

## Key Types

Unity Data Shards is a 0.x preview: following Semantic Versioning, its public API may change between minor versions
until 1.0.

**Core**

| Type               | Purpose                                                                                                | Reference                                                                                                                                          |
|--------------------|--------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------|
| `SaveManager`      | Runs the pipeline: saves, loads, deletes and checks slots; caches each slot's envelope.                | [Save Manager](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SaveManager.md)           |
| `IDataShard`       | A unit of save data with a stable `SerializableGuid`; dirty tracking, schema versions, saving structs. | [Data Shard](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/IDataShard.md)              |
| `ShardStore`       | A GUID-indexed set of shards with O(1) lookup and a generation counter.                                | [Shard Store](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/ShardStore.md)             |
| `SerializableGuid` | Blittable, Unity-serializable 128-bit id; deterministic ids from strings.                              | [Serializable Guid](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SerializableGuid.md) |
| `ISerializer`      | Shard to bytes through `IBufferWriter<byte>`; the built-in, integrated and sample serializers.         | [Serializers](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/Serializers.md)            |

**Layouts**

| Type                   | Purpose                                                                            | Reference                                                                                                                                               |
|------------------------|------------------------------------------------------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------|
| `SingleFileSaveLayout` | One checksummed file per slot, written atomically.                                 | [Single File Layout](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SingleFileSaveLayout.md) |
| `MultiFileSaveLayout`  | One checksummed file per shard plus an envelope; changed shards only, atomic.      | [Multi File Layout](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/MultiFileSaveLayout.md)   |
| `ISaveLayout`          | Writing your own layout: reservations, `IIncrementalSaveLayout`, `ISlotKeyMapper`. | [Custom Layouts](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/CustomLayouts.md)            |

**Storages**

| Type                 | Purpose                                                                         | Reference                                                                                                                                              |
|----------------------|---------------------------------------------------------------------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------|
| `FileStorage`        | Files under a root folder: crash-safe writes, confined keys, WebGL persistence. | [File Storage](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/FileStorage.md)               |
| `PlayerPrefsStorage` | PlayerPrefs values, with per-platform size budgets and slot listing.            | [PlayerPrefs Storage](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/PlayerPrefsStorage.md) |
| `CloudSaveStorage`   | Unity Gaming Services Cloud Save files (optional integration).                  | [Cloud Save Storage](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/CloudSaveStorage.md)    |
| `TransformStorage`   | Compression and encryption chain over any storage; the shipped transforms.      | [Transform Storage](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/TransformStorage.md)     |
| `IStorage`           | Writing your own storage or transform.                                          | [Custom Storages](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/CustomStorages.md)         |

`FileStorage` is the default and has no size ceiling worth naming. The other two do:

| Backend              | Size ceiling                                    | Use it for                          |
|----------------------|-------------------------------------------------|-------------------------------------|
| `FileStorage`        | 2 GB arena limit                                | anything: this is the default       |
| `PlayerPrefsStorage` | ~1.5 KB of save data advised; hard cap on Apple | settings, a slot index, small flags |
| `CloudSaveStorage`   | 1 GiB per file, **200 files per player**        | cloud sync, **with `SingleFileSaveLayout`**; see [Quotas](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/CloudSaveStorage.md#quotas) |

All three can list their slots for a load-game screen; `PlayerPrefsStorage` only on some platforms and only with a
postfix set (see [Listing slots](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/PlayerPrefsStorage.md#listing-slots)).

**Data over time**

| Type                   | Purpose                                                                          | Reference                                                                                                                                                 |
|------------------------|----------------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------------------------|
| `MigrationRegistry`    | Upgrades old shard data on load, raw or typed, even after the old class is gone. | [Migrations](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/Migrations.md)                     |
| `ShardImportPipeline`  | Converts saves from another system into shards, once.                            | [Shard Import Pipeline](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/ShardImportPipeline.md) |
| `IVersionedSaveLayout` | Keeps the previous save and backups of a slot; lists, loads and restores them.   | [Slot Versions](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotVersions.md)                |

**Tools**

| Type                  | Purpose                                                                             | Reference                                                                                                                                         |
|-----------------------|-------------------------------------------------------------------------------------|---------------------------------------------------------------------------------------------------------------------------------------------------|
| `SaveSlotBrowser`     | Lists existing slots and reads their headers without loading them.                  | [Save Slot Browser](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SaveSlotBrowser.md) |
| Save Viewer           | Editor window that lists and decodes the slots of any backend.                      | [Save Viewer](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SaveViewer.md)            |
| `IStorageDescriptor`  | Serializable recipes for storages, transforms and layouts, picked in the Inspector. | [Descriptors](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/Descriptors.md)           |
| `ISlotMetadataLayout` | An optional file per save, in your own format, read without loading the save.       | [Slot Metadata](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotMetadata.md)        |
| `SlotName`            | Turns a name a player typed into a slot name that is safe everywhere, and back.     | [Slot Names](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotName.md)               |

How it works inside: [Technical Deep Dive](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/TechnicalDeepDive.md). What each configuration costs:
[Performance](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/Performance.md).

## Quick Start

A piece of save data is a **shard**: a plain class with a stable id. The game has one player, so a constant id is
enough. Paste both classes into one file named `Game.cs` and put `Game` on an object in a scene:

```csharp
using System;
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using UnityEngine;

[Serializable]
public class PlayerData : IDataShard
{
    public static readonly SerializableGuid Id = SerializableGuidExtensions.Compute("player");

    public int level = 1;
    public float health = 100f;

    public SerializableGuid Identifier => Id;
}

public class Game : MonoBehaviour
{
    private SaveManager _saves;
    private ShardStore _store;
    private PlayerData _player;

    private async void Start()
    {
        // JSON, one checksummed file per slot, under Application.persistentDataPath.
        _saves = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(new FileStorage()));

        LoadResult result = await _saves.TryLoadAsStoreAsync("slot-1");

        if (result.Status != LoadStatus.NotFound)
            result.ThrowIfFailed();     // damaged or unreadable: don't start a new game over it

        _store = result.Shards.AsShardStore();

        if (_store.TryGet(PlayerData.Id, out _player) == false)
            _store.Add(_player = new PlayerData());     // first launch
    }

    public async void Save()
    {
        _player.level++;
        await _saves.SaveAsync("slot-1", _store);
    }

    private void OnDestroy() => _saves?.Dispose();
}
```

> [!WARNING]
> Don't change shards while a save is running: they are read on a background thread, so a change then may be saved half
> or not at all.

From here:

- **See it in a scene:** import the **Save Demo** sample (Package Manager > Unity Data Shards > Samples): a tiny game
  with a save menu, whose `GameSaves.cs` is a complete save system to copy.
- **Many objects of a kind** (enemies, chests): give each shard its own stored id, and add dirty tracking so that
  `MultiFileSaveLayout` writes only what changed. See [Data Shard](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/IDataShard.md).
- **Structs** go inside a class shard: [Saving structs](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/IDataShard.md#saving-structs).
- **When a load fails:** [Loading without exceptions](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SaveManager.md#loading-without-exceptions).

## Performance

Measured in an IL2CPP Windows player (i5-11400F, NVMe SSD) with 100 shards of 1 KB, `FileStorage` and the built-in
`UnityJsonSerializer`:

|                                              | Main thread | Total  | Garbage |
|----------------------------------------------|-------------|--------|---------|
| Single-file, save everything                 | 0.14 ms     | 4.3 ms | 201 KB  |
| Single-file, load                            | 0.06 ms     | 1.2 ms | 369 KB  |
| Multi-file, save one changed shard           | 0.12 ms     | 3.6 ms | 11 KB   |
| By hand: `JsonUtility` + `File.WriteAllText` | 5.8 ms      | 5.8 ms | 204 KB  |

The garbage is the serializer's: with one that allocates nothing, a single-file save leaves 2.6 KB, whatever its size.
Multi-file is slow when everything changes (about 0.12 s for 100 files), so pick the layout by how much of a save
changes. Every configuration, larger saves and how to repeat the measurement:
[Performance](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/Performance.md).

## Requirements

- Unity **2022.3** or newer
- [`com.unity.collections`](https://docs.unity3d.com/Packages/com.unity.collections@latest) **2.1.4** or newer
- [`com.unity.burst`](https://docs.unity3d.com/Packages/com.unity.burst@latest) **1.8.0** or newer
- *(optional)* [`com.cysharp.unitask`](https://github.com/Cysharp/UniTask) **2.0.0** or newer — enables the UniTask backend
- *(optional)* [`com.unity.services.cloudsave`](https://docs.unity.com/ugs/manual/cloud-save/manual) **3.0.0** or newer — enables `CloudSaveStorage`, which uploads through that version's `SaveAsync(string, Stream)` overload

## Installation

### Method 1: OpenUPM (Recommended)

You can install this package via the [OpenUPM](https://openupm.com/) CLI:

```bash
openupm add com.saesentsessis.unity-data-shards
```

Or manually add the scoped registry to your `Packages/manifest.json`:

```json
{
  "dependencies": {
    "com.saesentsessis.unity-data-shards": "0.8.0"
  },
  "scopedRegistries": [
    {
      "name": "OpenUPM",
      "url": "https://package.openupm.com",
      "scopes": [
        "com.saesentsessis"
      ]
    }
  ]
}
```

It is also recommended (but not required) to install the `com.cysharp.unitask` package: awaiting the package's calls then
allocates less, and they usually end a frame sooner:

```json
{
  "dependencies": {
    "com.saesentsessis.unity-data-shards": "0.8.0",
    "com.cysharp.unitask": "2.0.0"
  },
  "scopedRegistries": [
    {
      "name": "OpenUPM",
      "url": "https://package.openupm.com",
      "scopes": [
        "com.saesentsessis",
        "com.cysharp"
      ]
    }
  ]
}
```

### Method 2: Unity package installer

1. Download the latest `.unitypackage` from [GitHub Releases page](https://github.com/Saesentsessis/Unity-Data-Shards/releases).
   - _Direct Link:_ [Unity-Data-Shards-Installer.unitypackage](https://github.com/Saesentsessis/Unity-Data-Shards/releases/download/0.8.0/Unity-Data-Shards-Installer.unitypackage)
2. Import the downloaded package into your Unity project.
3. The installer will automatically configure OpenUPM in your `manifest.json` file and install the package dependencies.

### Method 3: Manual installation

1. Open Unity and navigate to `Window` -> `Package Manager`.
2. Click on the `+` icon in the top left corner and select `Add package from git URL...`.
3. ```
   https://github.com/Saesentsessis/Unity-Data-Shards.git?path=Unity-Data-Shards/Assets/root
   ```
4. Click Add.

You can specify exact release version of this package like this:

```
https://github.com/Saesentsessis/Unity-Data-Shards.git?path=Unity-Data-Shards/Assets/root#0.8.0
```

You can repeat all steps for the optional dependency repository:
```
https://github.com/Cysharp/UniTask.git?path=src/UniTask/Assets/Plugins/UniTask
```

## Upcoming Changes

Rough sketches, not commitments — anything here may change shape or not ship at all.

- Storage integrations. All four are key→bytes stores that `IStorage` already fits; what each of
  them adds is conflict resolution between devices, which the interface has no concept of today.
  - [ ] Steam Cloud
  - [ ] Google Play Games (Saved Games)
  - [ ] Epic Online Services (Player Data Storage)
  - [ ] PlayFab (Entity Files)
- Serializer integrations.
  - [ ] Odin Serializer
  - [ ] FlatBuffers, via [FlatSharp](https://github.com/jamescourtney/FlatSharp)'s attribute-driven
    contracts — the official `flatc`-generated API is schema-first and exposes nothing an
    `ISerializer` could be implemented against.
- [ ] **Layout-driven serialization.** Invert the manager/layout relationship so a layout pulls one
  shard at a time instead of being handed a full arena. This is what would bring
  `MultiFileSaveLayout` from 47× its theoretical floor down to it — see
  [docs/performance-assesment.md](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/docs/performance-assesment.md).

## Contributing

Pull requests are welcome and genuinely wanted. The whole package is built around swappable
contracts, so the most valuable contributions are new implementations of them:

- **Serializer backends** (`ISerializer`) — anything with an `IBufferWriter<byte>`-shaped API:
  Odin Serializer, Ceras, FlatBuffers, Bond, a hand-rolled binary format.
- **Storage backends** (`IStorage` / `IManagedStorage`) — Steam Cloud, PlayFab, Epic Online
  Services, Google Play Games saved games, iCloud, a plain HTTP endpoint, an in-memory test double.
- **Storage transforms** (`IStorageTransform`) — compression, encryption, integrity, or anything
  else that is reversible.

That list is not a fence. Bug reports, bug fixes, performance work, new layouts, migrations,
tests, platform findings, typo corrections and documentation improvements are all appreciated —
if it makes the package better, open a PR or an
[issue](https://github.com/Saesentsessis/Unity-Data-Shards/issues).

A few things that make a PR easy to merge: keep it focused on one change, match the surrounding
code style, add tests for anything with behavior, and note the change in `CHANGELOG.md`. If you
are unsure whether an idea fits, open an issue first and ask — that is cheaper than writing code
in the wrong direction.

## Credits

This package was inspired by:

- **git-amend** — [Better Save/Load using Data Binding in Unity](https://youtu.be/z1sMhGIgfoo?si=EdouhvjAMAMoth8I)
- **Valheim** (Iron Gate) — its world backups: the previous save kept as `.old`, plus timed, dated auto backups;
  the model for [slot versions](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotVersions.md)
- **Baldur's Gate 3** (Larian Studios) — its rotating ring of autosave slots, each autosave replacing the oldest

## License

Licensed under the [MIT License](LICENSE).
