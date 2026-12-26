# Save Demo

A tiny game with a save menu: mine gold, buy items, save under any name, load, undo a save, delete. Open
`Save Demo.unity` and press Play. It needs no other package and works in every render pipeline.

## What to look at

| File | Shows |
|---|---|
| `GameSaves.cs` | The whole save system of a game: one `SaveManager`, and save, load, undo, delete and list in about ten lines each. Start copying here. |
| `GameState.cs` | Typed access (`state.Hero`, `state.Inventory`) over the `ShardStore`. A shard an old save doesn't have starts with its default values. |
| `HeroShard.cs`, `InventoryShard.cs` | Two shards with constant ids and dirty tracking; the inventory keeps a list of structs. |
| `SaveSummary.cs` | The line the save list shows, stored as the save's [metadata file](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotMetadata.md), so listing loads no save. |
| `SaveDemo.cs` | The screen: what to do for each load result, and why the buttons are off while a save runs. |

## Try

- **A name with any characters**, `what?` or `Збереження 1`. [`SlotName`](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotName.md)
  turns it into a safe slot name and back.
- **Undo save.** Every save keeps [the one before it](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/Unity-Data-Shards/Assets/root/Documentation~/SlotVersions.md).
  Undo swaps the two and loads the older one; pressing it again swaps them back.
- **Damage a save.** Change a character of a `.save` file in a text editor and press Load: the checksum finds it, the
  running game stays as it is, and Undo save brings the previous save back.
- **`Multi File` and `Compress`** on the `Save Demo` object, before pressing Play. Every combination has its own folder,
  because one can't read the other's files.

The saves are in `SaveDemo` under `Application.persistentDataPath`. **Window > Saesentsessis > Persistence > Save Viewer**
shows what is in them.

## In your game

- The menu is drawn with IMGUI, which allocates every frame. Keep `GameSaves`, and build the screen with your own UI.
- For backups by age and automatic recovery see the Backups sample; for saving on a timer and on pause, Autosave.
