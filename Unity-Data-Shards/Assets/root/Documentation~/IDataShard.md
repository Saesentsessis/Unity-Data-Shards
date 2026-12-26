# Data Shard

Interface: `IDataShard` (namespace `Saesentsessis.Persistence.Core`), with the `[ShardSchema]` attribute

A unit of save data: a class with a stable id that is serialized on its own. A save is a set of shards, usually held
in a [`ShardStore`](ShardStore.md), and each shard becomes one blob in the save.

## Overview

A shard is any class that implements `IDataShard`. It has one required member, `Identifier`, and two optional ones
for dirty tracking:

```csharp
using System;
using Saesentsessis.Persistence.Core;
using UnityEngine;

[Serializable]
[ShardSchema(1)]
public class PlayerShard : IDataShard
{
    [SerializeField] private SerializableGuid id;
    [SerializeField] public int level;
    [SerializeField] public float health;

    [NonSerialized] private bool _dirty = true;

    public PlayerShard() { }
    public PlayerShard(Guid guid) => id = guid;

    public SerializableGuid Identifier => id;
    public bool IsDirty => _dirty;
    public void ClearDirty() => _dirty = false;
    public void MarkDirty() => _dirty = true;
}
```

- **The id is the shard's identity in every save.** It must stay the same for the life of the data: generate it once
  (`Guid.NewGuid()`), or derive it from a stable string with
  [`SerializableGuidExtensions.Compute`](SerializableGuid.md), and serialize it with the shard. Two shards in one store
  may not share an id.
- **Keep it a class.** The pipeline holds shards as `IDataShard` references, so a struct would be boxed, and dirty
  tracking and loading would work on the boxed copy instead of your value. `ShardStore.Add` throws for a struct when
  `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` is defined; without it nothing stops one, and it misbehaves as described. To save structs,
  wrap them (see [Saving structs](#saving-structs)).
- **Give it a parameterless constructor.** Loading creates new instances through the serializer; `JsonUtility` and
  most other serializers need one.
- **Serialize the state in fields.** `UnityJsonSerializer`, `NewtonsoftJsonSerializer` and the System.Text.Json and
  protobuf-net samples follow Unity's rules, so private `[SerializeField]` fields round-trip. The MessagePack and
  MemoryPack samples go by their own attributes and drop private state you haven't marked for them; see
  [Serializers](Serializers.md).

> [!WARNING]
> **Don't change a shard while it is being saved.** With a serializer that runs on the thread pool, the shard is read
> there while `SaveAsync` is in flight: a change made meanwhile is a data race, and its dirty flag is lost when the
> save clears the flags it captured.

### Dirty tracking and incremental saves

`IsDirty` defaults to `true` and `ClearDirty()` to doing nothing, so a shard without tracking is written on every
save. Implement both to let layouts that write shards separately ([Multi File](MultiFileSaveLayout.md)) skip shards
that haven't changed:

- `SaveAsync` captures which shards are dirty at the moment it is called, before anything is awaited.
- After the write succeeds it calls `ClearDirty()` on exactly the shards it wrote. A failed or cancelled save clears
  nothing.
- A loaded shard starts clean: `LoadAsync` clears every flag.
- A clean shard is still written when the layout doesn't hold its blob yet, for example after you removed it and
  added it back, or when you load one slot and save it into another.

`SingleFileSaveLayout` always writes the whole slot, so dirty flags only matter with layouts that write per shard.

> [!NOTE]
> **A change without the flag isn't saved**, and nothing fails. The Editor looks for that: with
> `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` defined (**Tools/Saesentsessis/Persistence/Integrity Checks**, on by default),
> every save that skips clean shards compares their data with what was last saved or loaded, and logs one warning
> naming the shards that changed. The check serializes those shards again, so saves and loads take longer in the
> Editor; players never run it. A shard whose serialized form changes by itself, like a time written in
> `OnBeforeSerialize`, is reported too.

### Schema versions

`[ShardSchema(version)]` gives the class a schema version (no attribute means version 0; a negative version throws,
naming the type, the first time the type is saved or loaded). The save stores each
shard type's **full name, assembly name and version**; on load:

- a blob with the current version is deserialized directly;
- a blob with an older version goes through the [migrations](Migrations.md) registered for that stored name and
  version. With no migration registered for it, it is deserialized as-is, without an error, so register one for
  every version whose data the current class can't read;
- a blob with a newer version than the class throws, since an older build can't read data written by a newer one.

Bump the version whenever a change would make old data deserialize wrongly. Renaming the class, its namespace or its
assembly also changes the stored name: old saves then need a migration from the old name, which works even after the
old class is deleted.

## Scripting

| Member                | Description                                                                                                         |
|-----------------------|---------------------------------------------------------------------------------------------------------------------|
| `Identifier`          | The shard's stable `SerializableGuid`. Required.                                                                    |
| `IsDirty`             | Whether the shard changed since it was last saved or loaded. Default: always `true`.                               |
| `ClearDirty()`        | Called by `SaveManager` after a successful save, for the shards it wrote, and after a load. Default: does nothing. |
| `[ShardSchema(int)]`  | The class's schema version, stored with every save. Default: 0.                                                     |

A shard that implements `IDisposable` is disposed by `ShardStore.Dispose()`, and by the import pipeline when an
import fails.

## Saving structs

Shards must be classes, but the data inside one doesn't have to be. To save many small structs, wrap them in one
class shard: the shard holds a list of structs, each struct carries its own id, and a dictionary built on first use
finds a struct by its id. The structs are never boxed, and both built-in serializers write a list of serializable
structs directly.

```csharp
using System;
using System.Collections.Generic;
using Saesentsessis.Persistence.Core;
using UnityEngine;

[Serializable]
public struct EnemyState
{
    public SerializableGuid Id;
    public Vector3 Position;
    public int Health;
}

[Serializable]
[ShardSchema(1)]
public sealed class EnemyStatesShard : IDataShard
{
    [SerializeField] private SerializableGuid id;
    [SerializeField] private List<EnemyState> states = new();

    // Built on the first lookup, so it also exists after a serializer created the shard.
    [NonSerialized] private Dictionary<SerializableGuid, int> _index;
    [NonSerialized] private bool _isDirty = true;

    public EnemyStatesShard() { }

    public EnemyStatesShard(SerializableGuid id) => this.id = id;

    public SerializableGuid Identifier => id;

    public int Count => states.Count;

    public bool IsDirty => _isDirty;

    public EnemyState this[int index] => states[index];

    private Dictionary<SerializableGuid, int> Index => _index ??= BuildIndex();

    public bool TryGet(SerializableGuid stateId, out EnemyState state)
    {
        if (Index.TryGetValue(stateId, out var index))
        {
            state = states[index];
            return true;
        }

        state = default;
        return false;
    }

    /// <summary>Adds the state, or replaces the one with the same id.</summary>
    public void Set(in EnemyState state)
    {
        if (Index.TryGetValue(state.Id, out var index))
            states[index] = state;
        else
        {
            Index.Add(state.Id, states.Count);
            states.Add(state);
        }

        _isDirty = true;
    }

    public bool Remove(SerializableGuid stateId)
    {
        if (Index.Remove(stateId, out var index) == false)
            return false;

        // Swap with the last element: no shifting, and only the moved element's index changes.
        var last = states.Count - 1;

        if (index != last)
        {
            states[index] = states[last];
            Index[states[index].Id] = index;
        }

        states.RemoveAt(last);
        _isDirty = true;
        return true;
    }

    public void ClearDirty() => _isDirty = false;

    private Dictionary<SerializableGuid, int> BuildIndex()
    {
        var index = new Dictionary<SerializableGuid, int>(states.Count);

        for (var i = 0; i < states.Count; i++)
            index[states[i].Id] = i;

        return index;
    }
}
```

Use it like any shard:

```csharp
var enemies = new EnemyStatesShard(SerializableGuidExtensions.Compute("level-1/enemies"));
enemies.Set(new EnemyState { Id = Guid.NewGuid(), Position = spawn, Health = 100 });

store.Add(enemies);
await manager.SaveAsync("slot-1", store);

// After loading:
var loaded = await manager.LoadAsStoreAsync("slot-1");
loaded.TryGet<EnemyStatesShard>(enemiesId, out var restored);
restored.TryGet(enemyId, out var state);
```

The package's tests run this exact class through both layouts, with `JsonUtility` and Newtonsoft and with 0 to
1,000 structs, and check that every struct comes back findable by its own id.

**What the wrapper costs:**

- **The whole list is one shard.** Changing one struct marks the wrapper dirty, and the next save rewrites every
  struct in it. Split the data into several wrappers (one per level, per region, per kind of thing) when only a few
  structs change between saves.
- **Elements aren't shards.** `ShardStore` finds the wrapper, not the structs in it: look a struct up through the
  wrapper (`TryGet`). Two wrappers can contain structs with the same id; only the wrappers' own ids must be unique.
- **Migrations see the whole wrapper.** A schema change in the struct is a version bump on the wrapper, and a
  migration converts the wrapper's blob, all elements at once.
- **The struct must be serializable by your serializer.** With `JsonUtility`: `[Serializable]`, and public or
  `[SerializeField]` fields of types Unity can serialize (`SerializableGuid` is one).

Struct shards saved and tracked one by one, without boxing, are being considered for a later version; until then
the wrapper is the supported way to save structs.
