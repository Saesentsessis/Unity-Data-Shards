# Shard Store

Class: `ShardStore` (namespace `Saesentsessis.Persistence`), created with `new ShardStore()` or returned by
`SaveManager.LoadAsStoreAsync`

A flat set of [shards](IDataShard.md) indexed by id. It is what you pass to `SaveManager.SaveAsync` and what a load
gives back: a list in a fixed order plus a dictionary from `SerializableGuid` to shard.

## Overview

```csharp
var store = new ShardStore();

store.Add(new PlayerShard(playerId));
store.Add(new InventoryShard(inventoryId));

await manager.SaveAsync("slot-1", store);

var loaded = await manager.LoadAsStoreAsync("slot-1");

if (loaded.TryGet<PlayerShard>(playerId, out var player))
    Debug.Log(player.level);
```

- **Ids are unique.** `Add` returns `false` and keeps the first shard when a shard with the same id is already in the
  store, whatever its type. The copy constructor throws `ArgumentException` on a duplicate.
- **Flat, no nesting.** Every shard is serialized on its own; the store has no hierarchy to rebuild on load. Shards
  that belong together are found by their ids.
- **Order.** Enumeration and the indexer follow insertion order, and a save stores the shards in that order. `Remove`
  moves the last shard into the removed one's place, so removing changes the order of what follows.
- **`Generation`** goes up on every membership change (`Add`, `Remove`, `Clear`, and Unity deserialization), and only
  then. `SaveManager` uses it to reuse the cached save envelope while a store's membership stays the same (see
  [Save Manager](SaveManager.md#the-envelope-cache)). Changing a shard's data doesn't change it.
- **It isn't thread-safe.** Change it from one thread, and not while a save of it is in flight.

> [!NOTE]
> **Shards must be classes.** With `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` defined, `Add` throws `ArgumentException` for
> a value-type shard; without it, nothing checks and a struct is boxed, so dirty tracking and loading work on the boxed
> copy. See [Saving structs](IDataShard.md#saving-structs).

### Loading into a store

A load creates new shard instances every time. `LoadAsStoreAsync(slot)` (or `LoadAsync(slot)` followed by
`AsShardStore()`) puts them in a new store, in the order they were saved. Keep using that store for later saves: the
manager reuses the cached envelope for the same store instance, and the loaded shards start clean, so an incremental
layout writes only what changes.

`AsShardStore()` returns the list itself when it already is a `ShardStore`, so it never copies one.

### Serialized by Unity

`ShardStore` is `[Serializable]` and keeps its shards in a `[SerializeReference]` list, so a store can be a field of a
`MonoBehaviour` or `ScriptableObject` and shows its shards in the Inspector. The dictionary is rebuilt after Unity
deserializes the store.

Unity's own serialization doesn't go through `Add`, so it can't reject duplicates: duplicating an element in the
Inspector gives two shards with one id. The store logs an error naming the id when that happens; only the last of them
is reachable by id, and the others would never load back. Null elements are skipped.

### Disposing

`Dispose()` disposes every shard that implements `IDisposable`. It doesn't remove them from the store, and it isn't
called by `SaveManager`: dispose a store yourself when its shards own native memory or other resources.

## Scripting

| Member                                            | Description                                                                                                     |
|---------------------------------------------------|-----------------------------------------------------------------------------------------------------------------|
| `ShardStore()`, `ShardStore(int capacity)`        | Creates an empty store, optionally with room for `capacity` shards.                                             |
| `ShardStore(IReadOnlyList<IDataShard> source)`    | Creates a store holding the shards of `source`, in order. Throws `ArgumentException` on a duplicate id.         |
| `Count`                                           | Number of shards.                                                                                               |
| `this[int index]`                                 | The shard at `index`, in store order.                                                                           |
| `Generation`                                      | Changes on every membership change.                                                                             |
| `Add(IDataShard)`                                 | Adds a shard. False when a shard with that id is already present.                                               |
| `Remove(SerializableGuid)` / `Remove(IDataShard)` | Removes the shard with that id. False when there is none (or the reference is null). Linear in the shard count. |
| `Contains(SerializableGuid)`                      | Whether a shard with that id is present.                                                                        |
| `TryGet(SerializableGuid, out IDataShard)`        | Finds a shard by id.                                                                                            |
| `TryGet<T>(SerializableGuid, out T)`              | Finds a shard by id and type. False, and null, when it is missing or of another type.                           |
| `Clear()`                                         | Removes every shard.                                                                                            |
| `GetEnumerator()`                                 | Enumerates in store order, without allocating (a `List<IDataShard>.Enumerator`).                                |
| `Dispose()`                                       | Disposes the shards that implement `IDisposable`.                                                               |
| `AsShardStore()`                                  | Extension on `IReadOnlyList<IDataShard>`: the list itself when it is a store, otherwise a new store over it.    |

`ShardStore` implements `IReadOnlyList<IDataShard>`, so it can go anywhere the package takes a shard list.

## Without a store

`SaveManager.SaveAsync` takes any `IReadOnlyList<IDataShard>`, a plain `List<IDataShard>` or an array included. Two
things are lost: nothing checks that the ids are unique (a save with two shards of one id can't be wrapped in a store
after loading: `AsShardStore` throws `ArgumentException`), and the manager builds a new envelope on every save instead
of caching it.
