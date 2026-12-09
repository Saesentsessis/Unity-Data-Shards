# Save Viewer

Editor window: `SaveViewerWindow` (namespace `Saesentsessis.Persistence.Editor.SaveViewer`), opened from
**Window > Saesentsessis > Persistence > Save Viewer**

Lists the save slots a storage holds and shows the envelope header of the slot you select, in the Editor, with or
without Play Mode. It is a [`SaveSlotBrowser`](SaveSlotBrowser.md) behind a window: everything it shows is available
to your own code at runtime too.

## Overview

1. Open the window and expand **Configuration**.
2. Pick a **Storage** and a **Layout**: the same [descriptors](Descriptors.md) you would put on a settings asset, set
   up the way your game builds its `SaveManager` (same root folder and extension, same postfix, same transform
   chain).
3. Press **Refresh**. The window builds the storage and layout from the descriptors and lists the slots, newest first.
4. Click a slot to read and decode its header.

The viewer only reads. It doesn't load shards, show their contents, or change or delete anything.

- **Several windows.** The configuration is stored on the window, so each open Save Viewer can point at a different
  backend, for a game that runs several `SaveManager`s.
- **Kept across sessions.** Unity writes the window's configuration into the Editor layout, so it survives script
  reloads and Editor restarts. Resetting the window layout clears it.
- **Your own types.** The pickers list every `[Serializable]`, non-abstract class with a parameterless constructor
  that implements the descriptor interface, so descriptors you write for your own storages appear too.

> [!NOTE]
> **The storage is built on Refresh and kept.** The window builds the chain once per Refresh and holds it until the
> next Refresh, **Clear**, closing the window or a script reload. Editing the descriptors has no effect until you
> refresh. An `AesCbcHmacTransformDescriptor` reads its key file at each Refresh, so the key file must exist on this
> machine.

## Properties

| Property      | Description                                                                                                              |
|---------------|--------------------------------------------------------------------------------------------------------------------------|
| Storage       | An `IStorageDescriptor`: where the saves are. `TransformStorageDescriptor` nests another storage and its transforms.    |
| Layout        | An `ISaveLayoutDescriptor`: how keys are grouped into slots. It must implement `ISlotKeyMapper`; both shipped layouts do. |
| Refresh       | Builds the storage and layout and lists the slots. Disabled while a refresh runs.                                       |
| Clear         | Empties the list and releases the built storage (file handles, key material). Disabled when the list is empty.         |

### Slot list

| Column     | Description                                                                                              |
|------------|----------------------------------------------------------------------------------------------------------|
| Slot       | The slot name. Click it to read its header.                                                              |
| Size       | Bytes the slot occupies across its keys, as stored (compressed or encrypted bytes, if a chain is used).  |
| Keys       | Storage keys the slot uses: 1 with Single File, 1 + its shard count with Multi File.                    |
| Modified   | The latest write time, in local time; "—" when the storage doesn't record one (PlayerPrefs).            |

Slots are sorted by write time, newest first, then by name.

### Envelope panel

Shown for the selected slot once its header is read:

| Field           | Description                                             |
|-----------------|---------------------------------------------------------|
| Format version  | Envelope format version the save was written with.     |
| Written (UTC)   | The timestamp stored in the envelope.                  |
| Shards          | Number of shards in the save.                           |
| Distinct types  | Number of distinct shard types.                         |
| Checksum        | The stored xxHash3-64 checksum, in hex.                 |

When the header can't be decoded the panel shows why instead: no data under the key, not a Data Shards save, a
format version this build can't read, a corrupted save ("The envelope failed its checksum or could not be
decoded."), or data that couldn't be read at all, through an I/O or permission error or a transform such as
decryption that rejected it.

## Messages

| Message                                                    | Cause                                                                                                   |
|------------------------------------------------------------|---------------------------------------------------------------------------------------------------------|
| Choose both a storage and a layout before refreshing.      | One of the two descriptors is empty.                                                                    |
| ... does not implement ISlotKeyMapper ...                  | The layout can't group keys into slots. Implement `ISlotKeyMapper` on a custom layout.                 |
| ... cannot enumerate its keys ...                          | The storage doesn't implement `IListableStorage`.                                                       |
| No saves found.                                            | The listing worked and is empty, for example because the root folder doesn't exist yet.                |
| Any other error                                            | The exception message, such as a PlayerPrefs storage with an empty postfix, an unsupported platform, or a missing key file. |

## Using it next to a running game

You can refresh while the game saves in Play Mode. [`FileStorage`](FileStorage.md) locks each file by its full path,
for the whole Editor process, so the viewer's storage and the game's storage meet on the same lock without knowing
about each other: a header read waits until a save to that file has finished, and never sees a half-written file.
This lock is always on in the Editor, whatever the scripting defines.

Locks are released when Play Mode ends, so a save that never finished (stopping Play Mode mid-save with domain reload
disabled) doesn't leave the viewer waiting on that file.

With [`PlayerPrefsStorage`](PlayerPrefsStorage.md) the viewer lists the **Editor's** PlayerPrefs (on Windows the
`Software\Unity\UnityEditor\<company>\<product>` registry branch), which is where Play Mode saves go. It can't see a
built player's prefs. The storage needs a non-empty postfix to list; see
[Save Slot Browser](SaveSlotBrowser.md#playerprefs-slots).

If a script reload happens while a read is in flight, Unity may report the read's native buffer as leaked; the
window starts over from an empty list after a reload.
