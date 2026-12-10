# Slot Metadata

Interfaces: `ISlotMetadataLayout`, types `SaveOptions`, `SlotMetadata`, `SlotMetadataState`; used through
[`SaveManager`](SaveManager.md) and [`SaveSlotBrowser`](SaveSlotBrowser.md)

A save can carry one optional **metadata file** of your own beside it: what a load screen shows (chapter, playtime,
character level, a small thumbnail). The package never reads it, so the format is entirely yours: JSON, a binary
struct, an image. A load screen reads only these small files, never the saves themselves. Both shipped layouts store
them.

## Overview

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Core;

// Saving: the shards, plus your file.
var summary = Encoding.UTF8.GetBytes(JsonUtility.ToJson(new SaveSummary { Chapter = 3, Playtime = 7260 }));
await manager.SaveAsync("hero", store, new SaveOptions(summary));

// A load screen: list the slots, then read each one's file, nothing else.
var browser = new SaveSlotBrowser(storage, layout);
var slots = new List<SaveSlotInfo>();
await browser.PopulateAsync(slots);

foreach (var slot in slots)
{
    if (slot.HasMetadata == false)
        continue;

    using var metadata = await browser.ReadMetadataAsync(slot.Slot);
    var shown = JsonUtility.FromJson<SaveSummary>(Encoding.UTF8.GetString(metadata.Data.AsReadOnlySpan()));
}
```

- **Where it lives:** `slot/meta` beside the live save, and `slot/meta_<version>` beside each
  [kept version](SlotVersions.md), so a backup list can show what each backup holds. The names are reserved: a slot
  name ending in `/meta` or `/meta_<version>` is refused.
- **Through the same storage as the save:** a [`TransformStorage`](TransformStorage.md) chain compresses and encrypts
  it too, so it never shows what the save hides.
- **Optional on every save.** A save without metadata removes the file an earlier save left. The layout remembers,
  per file, whether it exists: its own writes, moves and deletes, and every envelope it reads, tell it (multi-file also
  learns from the listing it takes anyway). A file it doesn't know about yet is deleted once, then known to be absent,
  so after that a game without metadata pays nothing.
- **A save is never failed by its metadata.** The file is written after the save is committed and its shards are
  marked clean. If that step fails, the failure is logged and reported in `SaveResult.MetadataSaved`; the file then
  reads as `Stale` until the next save. The step doesn't take your cancellation token: cancelling then would only leave
  the file behind the save.
- **No size limit of its own.** Keep it small: a load screen reads one per slot. A thumbnail can be the whole file, or
  part of it.
- **Zero copy:** the bytes you pass are pinned for the save and written as they are. Keep them unchanged until the
  save completes.

## Does the file belong to its save?

The save and its file are written one after the other: the save first, then the file. A crash in between, or a
failed write of the file, leaves the previous file beside the new save. The save's envelope records the hash and
length of the file it was written with, so a reader can tell:

| `SlotMetadataState` | Meaning                                                                                           |
|---------------------|---------------------------------------------------------------------------------------------------|
| `None`              | No file, and (when checked) the save references none.                                             |
| `Unverified`        | The file wasn't checked against its save.                                                         |
| `Matches`           | The file is the one the save was written with.                                                    |
| `Stale`             | The file isn't the save's: different, missing although referenced, or present although not.       |

Checking reads the save's envelope: a small file for [`MultiFileSaveLayout`](MultiFileSaveLayout.md) (cheap enough
for a load screen to ask for), the whole save for [`SingleFileSaveLayout`](SingleFileSaveLayout.md). So
`SaveManager.ReadMetadataAsync` checks by default (a game reading the slot it is about to load), and
`SaveSlotBrowser.ReadMetadataAsync` doesn't (a load screen reading many; pass `verify: true` with multi-file). A save
that can't be read or decoded to check against returns the file as `Unverified`. A stale file only ever describes
another save of the same slot, and the next save repairs it.

## Scripting

| Member                                                                  | Description                                                                                                 |
|-------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------|
| `SaveOptions(metadata, keepPreviousAs)`                                 | What a save does besides writing shards: its metadata file, and keeping the previous save as a version.    |
| `SaveManager.SaveAsync(slot, shards, options, ct)`                      | Saves with those options. Returns a `SaveResult`: `KeptPrevious`, and `MetadataSaved` (false when the metadata step failed after the commit). |
| `SaveManager.ReadMetadataAsync(slot, version, verify, ct)`              | Reads the file of the live save (`version` null) or a version. Checks it by default. Dispose the result.    |
| `SaveManager.SupportsMetadata`                                          | Whether the layout implements `ISlotMetadataLayout`.                                                        |
| `SaveSlotBrowser.ReadMetadataAsync(slot, version, verify, ct)`          | The same without a manager; doesn't check by default.                                                       |
| `SaveSlotInfo.HasMetadata`, `MetadataBytes`                             | From the listing: whether the live save has a file, and its stored size (-1 without one).                   |
| `SaveSlotHeader.MetadataLength`                                         | The length of the file the save was written with; 0 without one.                                            |
| `SlotMetadata.Data`, `Found`, `State`, `Dispose()`                      | The file's bytes (yours to dispose), whether there is one, and how it relates to its save.                  |
| `SlotVersionNames.MetadataKey(slot, version)`                           | The storage key of a metadata file.                                                                         |

## Costs

- **One extra write per save with metadata,** after the save, and one key per slot (plus one per kept version). With
  [Cloud Save](CloudSaveStorage.md) each is one of the player's 200 files: a slot with metadata, `old` and four
  backups uses 12 files instead of 6.
- **For a game that never uses metadata:** nothing with `MultiFileSaveLayout`, which learns from the envelopes and the
  listing it reads anyway. With `SingleFileSaveLayout`, one delete per file it doesn't know yet, per session: the
  slot's live file on its first save, and a version's on the first operation that touches it. Over `FileStorage` a
  delete of a missing file is a file-system check; over Cloud Save it is one request.
- Keeping, copying, renaming, restoring and deleting a version move or copy its file along when it has one: a rename
  over `FileStorage`, a read and a write elsewhere.

## Writing your own layout

Implement `ISlotMetadataLayout`: `CommitMetadataAsync`, which `SaveManager` calls after each committed save (move the
live file into the kept version when there is one, then write the new file or remove the old one), and
`ReadMetadataAsync`; and move version files along with your versions. See [Custom Layouts](CustomLayouts.md).
