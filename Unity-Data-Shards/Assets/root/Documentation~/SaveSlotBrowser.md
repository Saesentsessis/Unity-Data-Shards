# Save Slot Browser

Class: `SaveSlotBrowser` (namespace `Saesentsessis.Persistence`), built from a storage and a layout

Lists the save slots a storage holds and reads a slot's header without loading it: what a load-game screen needs.
The [Save Viewer](SaveViewer.md) window is built on it.

## Overview

Build the browser from the same storage and layout you gave the [`SaveManager`](SaveManager.md):

```csharp
var storage = new FileStorage();
var layout = new MultiFileSaveLayout(storage);
var browser = new SaveSlotBrowser(storage, layout);

var slots = new List<SaveSlotInfo>();
await browser.PopulateAsync(slots);   // lists keys; opens no save

foreach (var slot in slots)
    Debug.Log($"{slot.Slot}: {slot.TotalBytes} bytes, {slot.KeyCount} keys, {slot.ModifiedUtc}");

// Only for the slot the player actually selects:
var header = await browser.ReadHeaderAsync(slots[0].Slot);

if (header.Status == SaveSlotStatus.Ok)
    Debug.Log($"{header.RecordCount} shards, written {header.WrittenUtc}");
```

Browsing has two steps, and they cost very different amounts:

- **`PopulateAsync` reads no save.** It asks the storage which keys exist (a directory walk for
  [`FileStorage`](FileStorage.md)) and groups them into slots. Sizes and write times come from that listing.
- **`ReadHeaderAsync` reads the whole slot key.** Through a [`TransformStorage`](TransformStorage.md) the chain has to
  be reversed from the start (Deflate decodes in order, the HMAC covers the whole file), so there is no cheaper
  partial read. Read headers only for slots the player looks at: reading every header of 200 saves reads 200 files
  to draw one screen.

The browser holds no state and owns nothing: it doesn't dispose the storage, and it needs no connection to the
`SaveManager` that writes the slots (see [Concurrency](#concurrency)).

## Scripting

### SaveSlotBrowser

| Member                                                    | Description                                                                                                                                                  |
|-----------------------------------------------------------|--------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `SaveSlotBrowser(IStorage, ISlotKeyMapper)`               | Builds a browser. The mapper is normally the layout; both shipped layouts implement `ISlotKeyMapper`.                                                       |
| `CanList`                                                 | Whether the storage implements `IListableStorage`. A wrapper such as `TransformStorage` reports true and may still fail when what it wraps can't list.      |
| `PopulateAsync(IList<SaveSlotInfo>, CancellationToken)`   | Appends one entry per slot, ordered by slot name (ordinal), and returns how many it added. The list isn't cleared. Throws `NotSupportedException` when the storage can't list. |
| `ReadHeaderAsync(string slot, CancellationToken)`         | Reads and decodes the slot's envelope header. Never throws except for cancellation and a null or empty slot: every failure is a `Status`.                   |
| `ReadMetadataAsync(slot, version, verify, CancellationToken)` | Reads a save's [metadata file](SlotMetadata.md) without reading the save (unchecked by default; `verify` reads the save's envelope to check it). Dispose the result. |

### SaveSlotInfo

| Member              | Description                                                                                                  |
|---------------------|--------------------------------------------------------------------------------------------------------------|
| `Slot`              | The slot name, as `SaveManager` accepts it. [`SlotName.TryGetName`](SlotName.md) turns it back into a typed name. |
| `TotalBytes`        | Bytes the slot occupies across all its keys, as stored (still compressed and encrypted).                    |
| `KeyCount`          | Storage keys the slot uses: 1 with a single-file layout, 1 + the number of shards with a multi-file one.    |
| `ModifiedUtcTicks`  | The latest write time across the slot's keys, in UTC ticks; 0 when the storage doesn't know.                |
| `HasModifiedTime`   | Whether `ModifiedUtcTicks` holds a usable time.                                                              |
| `ModifiedUtc`       | `ModifiedUtcTicks` as a `DateTime`.                                                                          |
| `HasMetadata`       | Whether the live save has a [metadata file](SlotMetadata.md), from the listing alone.                       |
| `MetadataBytes`     | Its stored size, or -1 without one.                                                                          |

### SaveSlotHeader

Every field but `Status` means nothing unless `Status` is `Ok`.

| Member           | Description                                                                                                 |
|------------------|-------------------------------------------------------------------------------------------------------------|
| `Status`         | The outcome; check it first.                                                                                |
| `FormatVersion`  | Envelope format version the save was written with.                                                         |
| `TimestampUtc`   | When the save was written, in UTC ticks, as stored in the envelope.                                        |
| `HasTimestamp`   | Whether `TimestampUtc` can be read as a date. False for a damaged or edited value.                         |
| `WrittenUtc`     | `TimestampUtc` as a `DateTime`. Never throws.                                                               |
| `RecordCount`    | Number of shards in the save.                                                                               |
| `TypeCount`      | Number of distinct shard types.                                                                             |
| `Checksum`       | The envelope's stored xxHash3-64 checksum.                                                                  |
| `MetadataLength` | Length of the [metadata file](SlotMetadata.md) the save was written with; 0 without one.                   |

### SaveSlotStatus

| Value                 | Meaning                                                                                                   |
|-----------------------|-----------------------------------------------------------------------------------------------------------|
| `Ok`                  | The header was decoded and the checksum matched.                                                         |
| `Missing`             | No data under the slot key.                                                                               |
| `Corrupted`           | The bytes arrived but failed the checksum, were truncated, or held impossible counts.                    |
| `Foreign`             | Not a Data Shards save: the format marker is missing.                                                    |
| `UnsupportedVersion`  | A Data Shards save in a format version this build can't read.                                            |
| `Unreadable`          | The bytes couldn't be read at all: an I/O or permission error, or a transform (decryption) that rejected them. |

## How keys become slots

Two capabilities work together, and both are optional interfaces:

| Piece              | Role                                                                                       |
|--------------------|--------------------------------------------------------------------------------------------|
| `IListableStorage` | Storage capability: "which keys do you hold?" Returns a `StorageKeyInfo` (key, size, last write time) per key. |
| `ISlotKeyMapper`   | Layout capability: "which slot does this key belong to?"                                  |
| `SaveSlotBrowser`  | Combines the two: a `SaveSlotInfo` per slot, a `SaveSlotHeader` on request.               |

- With [`SingleFileSaveLayout`](SingleFileSaveLayout.md) each key is a slot.
- With [`MultiFileSaveLayout`](MultiFileSaveLayout.md) a slot's shard keys (`slot/<guid hex>-<generation>`) are folded into the
  slot's entry, so `KeyCount` and `TotalBytes` cover the whole slot. Shard files left behind without their envelope
  key still show up as a slot; its header reads `Missing`.
- Keys the layout doesn't recognize are skipped.
- The header needs no layout: every layout writes the envelope at the start of the slot's own key.

| Storage                                       | Lists                                                                         |
|-----------------------------------------------|-------------------------------------------------------------------------------|
| [`FileStorage`](FileStorage.md)               | Yes: files with its extension under its root, including subfolders. A slot that only has a `.bak` file (a crash mid-write) is listed, since loading restores it. A missing root folder lists nothing. |
| [`CloudSaveStorage`](CloudSaveStorage.md)     | Yes.                                                                          |
| [`TransformStorage`](TransformStorage.md)     | Forwards to the storage it wraps.                                             |
| [`PlayerPrefsStorage`](PlayerPrefsStorage.md) | On some platforms only; see below.                                            |
| Your own storage                              | When it implements `IListableStorage`; see [Custom Storages](CustomStorages.md). |

Check `CanList` before showing a list, and still handle `NotSupportedException` from `PopulateAsync`.

## PlayerPrefs slots

Unity has no API to list PlayerPrefs keys, so `PlayerPrefsStorage` reads the store Unity writes to, only to find which
keys exist. Values are still read through `PlayerPrefs`.

| Platform                    | Store read                                                    | Notes                                                       |
|-----------------------------|---------------------------------------------------------------|-------------------------------------------------------------|
| Windows (player and Editor) | Registry, `HKCU\Software\<company>\<product>`                 | The Editor reads its own branch, `HKCU\Software\Unity\UnityEditor\<company>\<product>`. |
| macOS                       | The `NSUserDefaults` property list under `~/Library/Preferences` | Binary `bplist00`; several known file names are tried.    |
| Linux                       | `~/.config/unity3d/<company>/<product>/prefs`                 | Honours `XDG_CONFIG_HOME`.                                  |
| Android                     | `SharedPreferences` `<package>.v2.playerprefs`                | **Requires the Android PlayerPrefs Reader sample.**         |
| iOS, tvOS, WebGL, consoles  | Nothing                                                        | `PopulateAsync` throws `NotSupportedException`; use `FileStorage` there. |

The platform is chosen at compile time, so the Editor always reads the Editor's own prefs, whatever the build target.

```csharp
var storage = new PlayerPrefsStorage(postfix: ".save"); // listing needs a postfix
var browser = new SaveSlotBrowser(storage, new SingleFileSaveLayout(storage));
await browser.PopulateAsync(slots);
```

> [!IMPORTANT]
> **Listing needs a non-empty postfix.** PlayerPrefs is shared with Unity's own entries and your game's settings;
> without a postfix every key in the store would come back as a slot, so `PopulateAsync` throws
> `InvalidOperationException` instead.

- **`TotalBytes` and the write time are 0.** Measuring a size would mean reading every save's value to draw a list,
  and no prefs store records a write time per key. A PlayerPrefs slot list shows names only.
- **Android needs the sample.** Import *Android PlayerPrefs Reader* from the Package Manager's Samples tab and
  **rebuild the APK**: the helper is Java code compiled into the build, so importing it without a rebuild changes
  nothing. Without it, `PopulateAsync` throws `NotSupportedException` saying so. The helper filters keys in Java,
  so listing costs one string per matching key instead of one per stored key.

## Concurrency

A browser needs no wiring to be safe next to a running save. `FileStorage` locks each file by its full path for the
whole process, so a header read waits for a save to the same file to finish, even when the save comes from another
`FileStorage` instance, such as the game's while the Save Viewer reads. In the Editor that lock is always on; in a
player it is compiled in with `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` (see [Technical Deep Dive](TechnicalDeepDive.md)).

`PlayerPrefsStorage` is used from the main thread only, so its reads can't overlap a save.
