# Serializers

Interface: `ISerializer` (namespace `Saesentsessis.Persistence.Core`); built in: `UnityJsonSerializer`, plus
`NewtonsoftJsonSerializer` when Newtonsoft JSON is installed, and four more as samples

A serializer turns one shard into bytes and back. The [SaveManager](SaveManager.md) calls it once per shard, appending
every shard to one shared buffer, and the layout and storage take it from there.

## Overview

The contract has three members:

```csharp
public interface ISerializer
{
    bool SupportsBackgroundSerialization { get; }

    void Serialize(object value, Type type, IBufferWriter<byte> writer);

    object Deserialize(ReadOnlySpan<byte> data, Type type);
}
```

- **`Serialize` appends** to a standard `IBufferWriter<byte>`. The pipeline owns the memory: every shard of a save is
  written into one buffer (the arena), back to back, so the serializer never allocates an output buffer and never has
  to know the size up front.
- **`Deserialize` reads** one shard's bytes as a span sliced straight out of the loaded save, and returns a new
  instance of `type`.
- **`SupportsBackgroundSerialization`** tells the manager whether both calls may run off the main thread. When it is
  `true`, the manager serializes and deserializes on the thread pool and returns to the main thread before it touches
  the layout and storage. Return `false` when the serializer touches `UnityEngine.Object` state or any other
  main-thread-only API.

The package ships one serializer with no dependencies (`UnityJsonSerializer`), one that compiles when its package is
installed (`NewtonsoftJsonSerializer`), and four samples for libraries Unity can't detect as packages.

> [!WARNING]
> **A save doesn't record which serializer wrote it.** Switching serializers makes every existing save unreadable:
> the new one is handed bytes in the old one's format. Choose before you ship, or convert old saves yourself.

## Scripting

| Member                                                           | Description                                                                                              |
|------------------------------------------------------------------|----------------------------------------------------------------------------------------------------------|
| `SupportsBackgroundSerialization`                                | Whether `Serialize` and `Deserialize` may run on the thread pool.                                        |
| `Serialize(object value, Type type, IBufferWriter<byte> writer)` | Appends `value`, of runtime type `type`, to `writer`.                                                    |
| `Deserialize(ReadOnlySpan<byte> data, Type type)`                | Reads one shard of type `type` from `data` and returns it.                                               |
| `Serialize<T>(T value, IBufferWriter<byte> writer)`              | Extension (`SerializerExtensions`, namespace `Saesentsessis.Persistence`): `Serialize` with `typeof(T)`. |
| `Deserialize<T>(ReadOnlySpan<byte> data)`                        | Extension: `Deserialize` with `typeof(T)`, cast to `T`.                                                  |

## Choosing a serializer

| Serializer                   | Where                                             | Private `[SerializeField]` fields       | `SerializableGuid` as | Extra cost                                          | IL2CPP                              |
|------------------------------|---------------------------------------------------|-----------------------------------------|-----------------------|-----------------------------------------------------|-------------------------------------|
| `UnityJsonSerializer`        | built in                                          | yes                                     | `{"head":…,"tail":…}` | a UTF-16 string per shard, on save and on load      | works                               |
| `NewtonsoftJsonSerializer`   | built in, needs `com.unity.nuget.newtonsoft-json` | yes                                     | 32-digit hex string   | its own work per value and a string per id on save; a string per shard on load | preserve shard types from stripping |
| `SystemTextJsonSerializer`   | sample                                            | yes, with the default options           | 32-digit hex string   | none                                                | preserve shard types from stripping |
| `MessagePackShardSerializer` | sample                                            | only with MessagePack's own annotations | 16 raw bytes          | a `byte[]` copy per shard on load                   | needs `mpc`-generated resolvers     |
| `MemoryPackShardSerializer`  | sample                                            | only with MemoryPack's own annotations  | 16 raw bytes          | none                                                | works (source generated)            |
| `ProtobufNetSerializer`      | sample                                            | yes                                     | two `fixed64`         | none                                                | preserve shard types from stripping |

All six declare `SupportsBackgroundSerialization = true`.

- **Small saves, no dependencies:** `UnityJsonSerializer`. It reads and writes the same fields as the Inspector.
- **JSON with converters, polymorphism or settings:** `NewtonsoftJsonSerializer`.
- **Large saves:** a buffer-native serializer (System.Text.Json, MessagePack, MemoryPack, protobuf-net) or Newtonsoft,
  which writes UTF-8 straight into the arena. `UnityJsonSerializer` leaves about twice the save in garbage;
  Newtonsoft leaves less on saves but more on loads. Figures: [Performance](Performance.md).

> [!IMPORTANT]
> **Check that your shard's state survives the round trip.** The canonical shard keeps its id in a private
> `[SerializeField]` field behind a get-only `Identifier`. The two built-in serializers, the System.Text.Json sample
> (with its default options) and the protobuf-net sample follow Unity's rule and save such fields. MessagePack and
> MemoryPack serialize what their own attributes say, and a field they don't know about is silently dropped: an id
> that comes back all zeros is the usual sign.

## UnityJsonSerializer

Namespace `Saesentsessis.Persistence.Serialization`. Uses `JsonUtility`, so it serializes exactly what Unity serializes:
public fields and private `[SerializeField]` fields, of types Unity can serialize, and no properties, dictionaries or
polymorphic references. The constructor takes `prettyPrint` (default `false`) for indented JSON.

```csharp
var manager = new SaveManager(new UnityJsonSerializer(), layout);
```

`JsonUtility` has no streaming API: it returns a `string`, so every shard is built as UTF-16 text and then encoded into
the arena (the serializer counts the UTF-8 length first and reserves exactly that). Loading decodes each blob into a
string again. That copy is the cost of this serializer; it is a good default for small saves and the wrong one for
large ones. `JsonUtility` writes a null string as empty, so a `null` comes back as `""`.

## NewtonsoftJsonSerializer

Namespace `Saesentsessis.Persistence.Serialization.Newtonsoft`. Its assembly compiles by itself once
`com.unity.nuget.newtonsoft-json` (2.0.0 or newer) is installed; there is nothing to set up.

```csharp
using Saesentsessis.Persistence.Serialization.Newtonsoft;

var manager = new SaveManager(new NewtonsoftJsonSerializer(), layout);

// Or with your own settings, starting from the package's defaults:
var settings = NewtonsoftJsonSerializer.CreateDefaultSettings();
settings.Formatting = Formatting.Indented;
var custom = new NewtonsoftJsonSerializer(settings);
```

- **Defaults when you pass no settings** (`CreateDefaultSettings()` returns a fresh copy of them): Newtonsoft's own,
  except
  - `ObjectCreationHandling.Replace`: a list the shard already holds (filled by a field initializer or its
    constructor) is replaced by the loaded one. With Newtonsoft's default `Auto` the loaded items are appended to it,
    so such a list grows on every load.
  - `DateParseHandling.None`: a string that looks like a date stays a string in members typed `object` or `JToken`.

  `MaxDepth` stays at Newtonsoft's 64. Settings you pass are used as given, so start them from
  `CreateDefaultSettings()` (not `new JsonSerializerSettings()`) unless you want Newtonsoft's behaviour.

- **Unity's member rules by default.** Unless the settings already have a `ContractResolver`, it uses
  `UnitySerializationContractResolver`: public instance fields and private `[SerializeField]` fields, base classes
  included, skipping `[NonSerialized]` and `[JsonIgnore]`, and no properties. A shard written for
  `UnityJsonSerializer` round-trips unchanged. Set your own resolver to get Newtonsoft's usual property-based contract.
- **Ids as hex strings.** It adds `SerializableGuidNewtonsoftConverter` unless the settings already contain one. The
  converter writes the 32-digit form and reads any form `SerializableGuid.TryParse` accepts; `null` reads as `Empty`.
- **The settings object you pass is changed:** the resolver and converter are added to it.
- **Writing goes straight into the arena** through a UTF-8 adapter, with no string per shard; the converter still
  allocates one string per id. Loading decodes each blob into a string first.

## Samples

Four serializers ship as samples, for libraries that come as DLLs rather than as packages Unity can detect. Import one
from **Window > Package Manager > Unity Data Shards > Samples**; each has its own assembly definition and a README with
the installation steps for its library. Samples are copied into your project, so you can change them.

### System.Text.Json

`SystemTextJsonSerializer` (namespace `Saesentsessis.Persistence.Serialization.SystemTextJson`). `Utf8JsonWriter`
writes straight into the arena and reading parses the span directly. Install `System.Text.Json` as a managed plugin
(NuGetForUnity, for instance) and mark the DLLs **Auto Referenced**.

- **Default options:** public fields (`IncludeFields`), private `[SerializeField]` fields (added by a resolver
  modifier), and the zero-allocation `SerializableGuidJsonConverter`.
- **Own options replace the defaults entirely.** `new SystemTextJsonSerializer(options)` adds neither the converter nor
  the private-field modifier: add both yourself if you need them.
- System.Text.Json also writes public properties, `Identifier` and `IsDirty` included, and doesn't honour
  `[NonSerialized]`. Mark such members `[JsonIgnore]`.
- It runs on reflection (Unity can't run its source generator), so on IL2CPP preserve your shard types with a
  `link.xml` or `[Preserve]`.

### MessagePack

`MessagePackShardSerializer` (namespace `Saesentsessis.Persistence.Serialization.MessagePack`). Writes into the arena;
reading copies each blob into a `byte[]` first, because MessagePack's non-generic entry point takes memory, not a span.
Ids are written by `SerializableGuidMessagePackFormatter` as a 16-byte binary value.

- The default options use `MyApplicationResolver`, which puts the id formatter in front of `StandardResolver`. Shards
  need `[MessagePackObject]` and `[Key(n)]` on their members (and `[IgnoreMember]` on `Identifier` and `IsDirty`); a
  shard without a contract throws `MessagePackSerializationException` when it is saved.
- **IL2CPP has no runtime code generation:** run MessagePack's `mpc` generator and add its resolver to
  `MyApplicationResolver`, or saves and loads that work in the Editor throw on device.

### MemoryPack

`MemoryPackShardSerializer` (namespace `Saesentsessis.Persistence.Serialization.MemoryPack`). The tightest fit for the
pipeline: it writes into the arena and reads the span with no encoding step. Ids are written as their 16 raw bytes; the
formatter is registered once per process when the serializer type is first used.

- Every shard type must be `[MemoryPackable] partial`; mark `Identifier` and `IsDirty` `[MemoryPackIgnore]`. MemoryPack
  can't serialize arbitrary classes.
- Everything is generated at compile time, so IL2CPP needs no extra step.

### protobuf-net

`ProtobufNetSerializer` (namespace `Saesentsessis.Persistence.Serialization.ProtobufNet`). Needs protobuf-net 3 or
newer. Ids go through `SerializableGuidSurrogate` as two `fixed64` values.

- No attributes needed: on first use of a shard type it registers public fields, private `[SerializeField]` fields and
  public read/write properties (get-only ones such as `Identifier` are skipped), skipping `[NonSerialized]`.
- **Field numbers follow declaration order**, fields first, then properties. Protobuf is positional: inserting,
  reordering or removing a member renumbers the ones after it and old saves decode wrongly. Add members only at the
  end, or treat the change as a [migration](Migrations.md); for full control, annotate shards with `[ProtoContract]` /
  `[ProtoMember(n)]` and pass your own `RuntimeTypeModel`.
- It runs on reflection: on IL2CPP preserve your shard types from stripping.

## SerializableGuid on the wire

Each serializer that writes ids as something other than its default member layout does so through a converter, so a
shard's `SerializableGuid` fields cost the same in every shard type:

| Serializer                 | Converter                              | Encoding                                        |
|----------------------------|----------------------------------------|-------------------------------------------------|
| `UnityJsonSerializer`      | none                                   | the two `ulong` fields, `head` and `tail`       |
| `NewtonsoftJsonSerializer` | `SerializableGuidNewtonsoftConverter`  | 32-digit hex string                             |
| System.Text.Json sample    | `SerializableGuidJsonConverter`        | 32-digit hex string, formatted on the stack     |
| MessagePack sample         | `SerializableGuidMessagePackFormatter` | 16-byte binary, `Head` and `Tail` little-endian |
| MemoryPack sample          | `SerializableGuidMemoryPackFormatter`  | 16 raw bytes                                    |
| protobuf-net sample        | `SerializableGuidSurrogate`            | two `fixed64` fields                            |

See [Serializable Guid](SerializableGuid.md) for the text form.

## Writing your own

Any library that can write to an `IBufferWriter<byte>` (or to a span you get from one) fits the contract:

```csharp
public sealed class MyBinarySerializer : ISerializer
{
    public bool SupportsBackgroundSerialization => true;

    public void Serialize(object value, Type type, IBufferWriter<byte> writer)
        => MyFormat.Write(value, type, writer);   // append into the arena

    public object Deserialize(ReadOnlySpan<byte> data, Type type)
        => MyFormat.Read(data, type);             // read from the shard's slice
}
```

What the pipeline needs from it:

- **Append; never rewind.** The writer already holds the shards serialized before this one (and space reserved by the
  layout). Write after what is there, and advance by exactly what you wrote. A serializer that resets the writer
  corrupts every shard but the last, and only a save with several shards shows it.
- **Ask for what you write.** `GetSpan(n)` may return more than `n`; asking for far more than you'll write makes the
  arena grow and copy for nothing.
- **Read only the span, and don't keep it.** `data` is a slice of the loaded save, valid only during the call.
- **Round-trip every bit** of each `SerializableGuid`, default and empty values (a "skip defaults" option must not
  turn a value into a missing member), and any Unicode text.
- **Fail loudly.** Throw on a type you can't serialize rather than writing nothing: an empty blob fails much later, at
  load.
- **Be thread-safe when `SupportsBackgroundSerialization` is `true`.** One instance may serve several managers, each
  on its own pool thread. Keep per-call scratch in locals or `[ThreadStatic]` fields, never in instance fields.

Pass a serializer to `SaveManager` or `SaveManagerBuilder.WithSerializer`. The manager also hands it to the migration
registry, so [typed migrations](Migrations.md) deserialize and reserialize old shards with it.

## Contract tests

The package's tests state what any serializer has to satisfy, in one abstract NUnit fixture,
`SerializerContractTests` (`Tests/Runtime/Integrations/SerializerContractTests.cs`). A derived fixture supplies the
serializer and a shard type annotated for it:

| Override                                                   | Supplies                                       |
|------------------------------------------------------------|------------------------------------------------|
| `Backend`                                                  | A name for assertion messages.                 |
| `CreateSerializer()`                                       | A new serializer.                              |
| `CreateShard(SerializableGuid id, int value, string text)` | A shard of a type the serializer supports.     |
| `ReadShard(IDataShard)`                                    | The `value` and `text` read back from a shard. |

It checks:

- the shard round-trips with every field intact, and `SupportsBackgroundSerialization` can be read;
- `Serialize` appends to a writer that already holds bytes, leaves them untouched, and the appended part deserializes
  on its own;
- every bit of a `SerializableGuid` survives, at the boundary values (`0`, `1`, `ulong.MaxValue`, the sign bit);
- default ids, `0` and empty strings survive; long and non-ASCII text (emoji included) survives;
- through a real `SaveManager` over an in-memory storage: a single-file and a multi-file round trip, 100 shards in one
  arena coming back with the right values, an incremental save that rewrites no clean shard file, and a second save
  replacing the first.

The four samples run it (`SystemTextJsonSerializerTests`, `MessagePackSerializerTests`, `MemoryPackSerializerTests`,
`ProtobufNetSerializerTests`), each behind a scripting define you add with the library: `PERSISTENCE_HAS_SYSTEMTEXTJSON`,
`PERSISTENCE_HAS_MESSAGEPACK`, `PERSISTENCE_HAS_MEMORYPACK`, `PERSISTENCE_HAS_PROTOBUF`. `NewtonsoftJsonSerializer` has
its own tests (round trip, hex ids, surrogate pairs, writer reuse), compiled when Newtonsoft is installed;
`UnityJsonSerializer` is what most of the package's other tests run on.

To test your own serializer, copy `SerializerContractTests.cs` into a test assembly of yours, together with the test
doubles it uses (`TestDoubles/MemoryStorage.cs` and `AsyncTest.cs`), and derive from it.
