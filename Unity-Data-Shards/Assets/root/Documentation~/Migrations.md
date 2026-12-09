# Migrations

Class: `MigrationRegistry` (namespace `Saesentsessis.Persistence`), holding `IShardMigration` and
`TypedShardMigration<TOld, TNew>` steps (namespace `Saesentsessis.Persistence.Core`); passed to a
[`SaveManager`](SaveManager.md)

Converts shards saved with an older schema into the current one while a save loads. A migration works on one shard
blob at a time, before it is deserialized, so the class that wrote the old data doesn't have to exist any more.

## Overview

Every save stores, for each shard type, its **full type name and its schema version** (from
[`[ShardSchema]`](IDataShard.md#schema-versions)). A migration is registered for exactly that pair: "the blob that was
stored as `Game.PlayerShard` version 1". When `LoadAsync` meets a type:

1. If a migration is registered for the stored name and version, the blob goes through the chain of migrations that
   starts there. The stored type is never looked up, so it may have been renamed or deleted.
2. Otherwise the stored type is resolved and the blob is deserialized as it is. A stored version **newer** than the
   class's `[ShardSchema]` throws.

The chain runs step by step: each step reads the blob and writes a new one for its `ToType` at its `ToVersion`, and
the next step is looked up under that type's name and that version. It stops when no migration starts at the
current state. The result must then be exactly at the `[ShardSchema]` version of the final type, otherwise the load
throws.

```csharp
var migrations = new MigrationRegistry();
migrations.Register(new PlayerV1ToV2());
migrations.Register(new PlayerV2ToV3());

var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(new FileStorage()), migrations);
```

The same with the builders:

```csharp
var manager = new SaveManagerBuilder()
    .WithSerializer(new UnityJsonSerializer())
    .WithLayout(new SingleFileSaveLayout(new FileStorage()))
    .WithMigrations(new MigrationRegistryBuilder()
        .Add(new PlayerV1ToV2())
        .Add(new PlayerV2ToV3()))
    .Build();
```

Migrations change data only on the way in; nothing is written back during a load. The shard is stored in its current
shape the next time it is written, and until then every load migrates it again. With
[`SingleFileSaveLayout`](SingleFileSaveLayout.md) that is the next save; with
[`MultiFileSaveLayout`](MultiFileSaveLayout.md) it is the next save in which the shard is dirty, since a loaded shard
starts clean.

> [!WARNING]
> **An older version with no migration loads as it is.** If a save holds `PlayerShard` version 1, the class is at
> version 3 and no migration starts at version 1, the blob is deserialized straight into the version 3 class without
> any error. With `JsonUtility` that means renamed fields come back at their defaults. Register a migration from
> every version that shipped in a build, not only from the previous one.

There are two kinds of migration:

- **Typed** (`TypedShardMigration<TOld, TNew>`): the old blob is deserialized into a class you keep for this purpose,
  you convert it in C#, and the result is serialized again. No knowledge of the wire format is needed. Start here.
- **Raw** (`IShardMigration`): you get the blob's bytes and write new bytes. Use it when there is no class to
  deserialize into, or when converting through objects is too slow.

Both kinds live in one registry and chain into each other.

## Scripting

### MigrationRegistry

| Member                                                    | Description                                                                                                                                                 |
|-----------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `MigrationRegistry()`                                     | An empty registry.                                                                                                                                          |
| `MigrationRegistry(IReadOnlyList<IShardMigration>)`       | A registry with these migrations, validated like `Register`.                                                                                               |
| `Register(IShardMigration)`                               | Adds a migration. Throws `ArgumentException` when one is already registered for the same stored name and version, or when a same-type step doesn't raise the version. |
| `Validate()`                                              | Checks every chain against the current shard types: removes unreachable same-type steps with a warning, throws for gaps, overshoots, cycles and non-shard targets (see [Rules and limits](#rules-and-limits)). |
| `HasMigration(string typeName, int version)`              | Whether a chain starts at this stored state.                                                                                                                |
| `MigrateToLatest(ReadOnlySpan<byte>, string, int, out Type)` | Runs the chain on one blob and returns a `PooledArrayBufferWriter` holding the result, which the caller disposes. `SaveManager` calls it; you normally don't. |

### MigrationRegistryBuilder

| Member                     | Description                                                          |
|----------------------------|----------------------------------------------------------------------|
| `Add(IShardMigration)`     | Collects a raw or typed migration. Returns the builder.             |
| `Build()`                  | Creates the `MigrationRegistry`, with the same checks as `Register`. |

`SaveManagerBuilder.WithMigrations` takes either a `MigrationRegistry` or a `MigrationRegistryBuilder`.

### IShardMigration

| Member                                                 | Description                                                                                    |
|--------------------------------------------------------|------------------------------------------------------------------------------------------------|
| `FromTypeName`                                         | The stored type name this step accepts: the namespace-qualified `Type.FullName`, no assembly. |
| `FromVersion`                                          | The stored schema version this step accepts.                                                   |
| `ToType`                                               | The type the produced blob is for. It must exist in the current code.                          |
| `ToVersion`                                            | The schema version of the produced blob.                                                       |
| `Migrate(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)` | Reads the old blob and writes the new one.                                                 |

### TypedShardMigration&lt;TOld, TNew&gt;

`TNew` must be a class implementing `IDataShard`. `TOld` can be any type the configured serializer can deserialize
the old blob into.

| Member                                       | Description                                                                                                             |
|----------------------------------------------|-------------------------------------------------------------------------------------------------------------------------|
| `TypedShardMigration(int fromVersion, int toVersion)` | Protected constructor: the stored version this step accepts and the version it produces.                      |
| `Convert(TOld old)`                          | Abstract. Returns the new shard built from the old data.                                                                |
| `FromTypeName`                               | Virtual. Defaults to `typeof(TOld).FullName`; override it when the stored name is not `TOld`'s name.                   |
| `ToType`                                     | `typeof(TNew)`.                                                                                                         |
| `Migrate(...)`                               | Deserializes the blob as `TOld`, calls `Convert`, serializes the result as `TNew`. Throws when no serializer is bound. |

`ISerializerAware` (namespace `Saesentsessis.Persistence.Core`) is the interface through which a migration receives
the serializer: `BindSerializer(ISerializer)`. `TypedShardMigration` implements it explicitly. Implement it on a raw
migration that needs the serializer too.

## Typed migrations

Keep the old shape as a plain class, named however you like, and write the conversion:

```csharp
// The shape PlayerShard had at version 1. Kept only for migration.
[Serializable]
public class PlayerShardV1
{
    [SerializeField] private SerializableGuid id;
    public int value;

    public SerializableGuid Identifier => id;
}

public sealed class PlayerV1ToV2 : TypedShardMigration<PlayerShardV1, PlayerShard>
{
    public PlayerV1ToV2() : base(fromVersion: 1, toVersion: 2) { }

    // The blob was stored under PlayerShard's name, not PlayerShardV1's.
    public override string FromTypeName => "Game.Persistence.PlayerShard";

    protected override PlayerShard Convert(PlayerShardV1 old)
        => new PlayerShard(old.Identifier, points: old.value);
}
```

- **Carry the id over.** `Convert` builds a new object; if it doesn't copy the identifier, the shard loads with a
  different id (or none) and your code won't find it.
- **The old class's fields must match the stored data.** The serializer reads the blob into `TOld` by its own rules,
  so field names (and, for binary serializers, order or keys) must be the ones the old version wrote.
- **Override `FromTypeName`** whenever `TOld` is not the class that wrote the blob, as above. If you migrate from a
  class that still exists under its old name, the default is right.

### Where the serializer comes from

A typed migration needs the `SaveManager`'s serializer. The manager hands it to the registry when it is constructed,
and the registry passes it to every `ISerializerAware` migration it holds. A migration registered after that is bound
at once, so the order of registering and constructing doesn't matter.

Calling `Migrate` on a typed migration that never reached a `SaveManager` throws `InvalidOperationException`. A
registry shared by two managers is bound to the serializer of the one constructed last; give each manager its own
registry when they use different serializers.

## Raw migrations

A raw migration reshapes the bytes your serializer wrote. With `UnityJsonSerializer` the blob is UTF-8 JSON:

```csharp
public sealed class PlayerV1ToV2 : IShardMigration
{
    public string FromTypeName => "Game.Persistence.PlayerShard";
    public int FromVersion => 1;
    public Type ToType => typeof(PlayerShard);
    public int ToVersion => 2;

    public void Migrate(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
    {
        // Renames the field "value" to "points".
        var json = Encoding.UTF8.GetString(src).Replace("\"value\"", "\"points\"");
        dst.Write(Encoding.UTF8.GetBytes(json));
    }
}
```

`src` is only valid during the call. Write the whole result into `dst`; nothing else is kept. A raw migration is tied
to the serializer's wire format: if you change serializers, the raw migrations written for the old one no longer
apply to new saves, but they still have to read the saves the old one wrote.

## Renamed, moved and deleted classes

The registry is keyed by the **stored** name, so a migration can start from a type that no longer exists:

- **Renamed class or namespace.** Register a migration from the old full name to the new type. A step that changes
  type may keep or even lower the version (`OldName` v3 to `NewName` v1 is valid); only a step that stays on the same
  type must raise it.
- **Deleted class.** Same thing: the old class is never loaded, because a registered migration skips type
  resolution. Keep a snapshot class for a typed migration, or use a raw one.
- **Class moved to another assembly** with the same full name. The save also stores the assembly name, so the old
  entry no longer resolves. The registry ignores assemblies: register a migration from the unchanged name and the old
  version to the moved class, and raise its `[ShardSchema]` version, because a same-type step must advance.

## Rules and limits

- **One migration per stored state.** Registering a second migration for the same name and version throws: the
  registry doesn't support branching paths.
- **Same-type steps must raise the version.** A step whose `FromTypeName` equals `ToType.FullName` and whose
  `ToVersion` is not greater than `FromVersion` is rejected at registration.
- **Chains are checked when they are complete** (`Validate()`, run by `MigrationRegistryBuilder.Build()` and by the
  `SaveManager` constructor; call it yourself after registering steps one by one). It throws one
  `InvalidOperationException` listing every problem:
  - a **gap**: a chain stops below its final type's current `[ShardSchema]` version;
  - an **overshoot**: a step goes past the current version, so data at its start could never become current data;
  - a **cycle**, across types included (A to B to A);
  - a step whose target type is not an `IDataShard` class.

  A same-type step that starts at or above its type's current version (`Player v3 -> v4` while `Player` is at v3) is
  **removed with one warning**: no save of this build can reach it. A step from a type name that no longer resolves
  (deleted code) is never treated that way.
- **Steps registered after the manager was built** are checked when a save loads: a chain that ends below or above
  the current version throws there ("chain is broken"), and a chain longer than 64 steps (a cycle) stops with
  `InvalidOperationException` instead of looping forever.
- **A step may skip versions** (`v1 -> v3`): it only has to land on the current version, or on a state the next step
  starts from.
- **A failing step fails the load.** Whatever `Migrate` or `Convert` throws comes out of `LoadAsync`; nothing is
  written back.
- Each step reads one buffer and writes the other; the two buffers are pooled and reused along the chain, so a long
  chain keeps at most two copies of the blob.

> [!NOTE]
> **Migrations can run on a worker thread.** When the serializer reports `SupportsBackgroundSerialization` (both
> `UnityJsonSerializer` and `NewtonsoftJsonSerializer` do), loading deserializes, and migrates, on the thread pool.
> Keep migrations stateless, and don't touch `UnityEngine.Object`s or other main-thread APIs in them.

## Migrations and imports

Migrations only apply to data that already has a save envelope, written by this package. To adopt save data written
by something else (a `JsonUtility` file of your own, a PlayerPrefs string), use the
[import pipeline](ShardImportPipeline.md), which turns it into shards once.
