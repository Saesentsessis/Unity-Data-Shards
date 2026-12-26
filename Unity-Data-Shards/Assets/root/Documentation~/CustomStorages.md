# Custom Storages

Interfaces: `IStorage`, `IListableStorage` and `IStorageTransform` (namespace `Saesentsessis.Persistence.Core`)

How to write your own storage backend (a platform save API, a database, a server) and your own transform for
[`TransformStorage`](TransformStorage.md).

## Overview

A storage is a key-value store of bytes. The layout decides the keys and the bytes; the storage only keeps them. It
never sees shards, envelopes or slots as such.

- **Keys** are strings from the layout: the slot name with [`SingleFileSaveLayout`](SingleFileSaveLayout.md), and the
  slot name plus `slot/<32 hex>-<8 hex>` per shard with [`MultiFileSaveLayout`](MultiFileSaveLayout.md) (the suffix is
  the file's generation; saves from before 0.8.0 have none). If your medium doesn't
  allow `/`, map it to another character and back, as [`CloudSaveStorage`](CloudSaveStorage.md) does. Never change a
  key string in place: callers keep keys in dictionaries.
- **Values** are `NativeArray<byte>`, so the bytes can go from the serializer's buffer to the medium without a copy.
- **Threading.** `SaveManager` calls layouts and storages on the main thread when you call it from there, so a
  storage may use main-thread-only Unity APIs. There is one operation per slot at a time, but different slots can
  run at once, so a storage can get overlapping calls for different keys. Only a storage that says it can
  (`ISynchronousStorage.CanRunOffMainThread`) is called from the thread pool.
- **Ownership.** The layout owns its storage and disposes it; a `TransformStorage` owns the storage it wraps.
  `Dispose()` releases what this instance holds and nothing shared with other instances.

## Writing an IStorage

| Member                                | What the pipeline expects                                                                          |
|---------------------------------------|----------------------------------------------------------------------------------------------------|
| `TryReadAsync(key, allocator, ct)`    | A `StorageReadResult` holding a new `NativeArray` in the given allocator, or `StorageReadResult.NotFound`. A missing key is not an exception. |
| `WriteAsync(key, data, ct)`           | Store the bytes. **Don't copy unless you must, and don't keep `data`:** it is valid and unchanged until your task completes, and not after. |
| `ExistsAsync(key, ct)`                | Whether the key has data, ideally without reading it.                                              |
| `DeleteAsync(key, ct)`                | Remove the key. A missing key is not an error.                                                     |
| `Dispose()`                           | Release this instance's resources.                                                                 |

`StorageReadResult` rules:

- **The caller owns `Data` when it is found** and disposes it. Allocate it with the `allocator` you are given.
- **`RecoveredFromCrash`** (optional, second constructor argument): set it when a crash interrupted the key's last write
  and this is the value from before it. A storage that wraps another one passes it on.
- **`Found` is `Data.IsCreated`**, so it can't disagree with the buffer. `StorageReadResult.NotFound` is `default`.
- **Return not found for an empty stored value**, as the shipped storages do, rather than an empty array.
- `Dispose()` on a result is safe whether or not it was found.

Damaged data is reported by the layers above (checksums, envelope checks), so a storage only throws for real I/O
failures.

### Task types

The methods return `UniTask` when UniTask is installed and `Task` otherwise, so your code must compile against the
same backend as the package. Add a version define to your assembly definition, as the package's own assemblies do:

```json
"versionDefines": [
    {
        "name": "com.cysharp.unitask",
        "expression": "2.0.0",
        "define": "PERSISTENCE_HAS_UNITASK"
    }
]
```

and alias the task types at the top of each file. `PersistenceTask` (namespace `Saesentsessis.Persistence.Threading`)
gives you `CompletedTask` and `FromResult` on either backend:

```csharp
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

/// <summary>Keeps saves in memory. Copies in and out, so it doesn't depend on the caller's buffers.</summary>
public sealed class MemoryStorage : IStorage, IListableStorage
{
    private readonly Dictionary<string, byte[]> _data = new();

    public StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
    {
        if (_data.TryGetValue(key, out var bytes) == false || bytes.Length == 0)
            return PersistenceTask.FromResult(StorageReadResult.NotFound);

        var result = new NativeArray<byte>(bytes.Length, allocator, NativeArrayOptions.UninitializedMemory);
        result.CopyFrom(bytes);
        return PersistenceTask.FromResult(new StorageReadResult(result));
    }

    public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
    {
        _data[key] = data.ToArray();
        return PersistenceTask.CompletedTask;
    }

    public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
        => PersistenceTask.FromResult(_data.ContainsKey(key));

    public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
    {
        _data.Remove(key);
        return PersistenceTask.CompletedTask;
    }

    public IntTask PopulateAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation = default)
    {
        foreach (var pair in _data)
            destination.Add(new StorageKeyInfo(pair.Key, pair.Value.Length));

        return PersistenceTask.FromResult(_data.Count);
    }

    public void Dispose() => _data.Clear();
}
```

The package's tests use a storage much like this one (`Tests/Runtime/TestDoubles/MemoryStorage.cs`).

## Listing: IListableStorage

Implement `IListableStorage` when your medium can say which keys it holds; [`SaveSlotBrowser`](SaveSlotBrowser.md)
and the [Save Viewer](SaveViewer.md) use it. It is optional: a storage without it saves and loads normally.

`PopulateAsync(destination, ct)` rules:

- **Append, don't clear.** Several storages may fill one list. Return how many entries you added.
- **Return keys in the form `TryReadAsync` accepts**, never file paths: a path would expose the root folder a file
  backend keeps its keys under.
- **`StorageKeyInfo(key, size, modifiedUtcTicks)`**: `size` is the stored size (before any transform is reversed),
  and `modifiedUtcTicks` is the last write time in UTC ticks, or 0 when the medium has none.
- **Get sizes and times from the listing itself.** Listing is meant to be cheap; reading every value to measure it
  defeats that.
- **Order doesn't matter.** Consumers sort.
- **If you can't list in some situation, throw `NotSupportedException`** with a message saying why. An empty result
  reads as "no saves exist".
- Cancellation is best effort.

## Moving keys: IMovableStorage

Implement `IMovableStorage` when your medium can move or copy a value between keys without the bytes passing through
the game (a rename, a server-side copy). [Slot versions](SlotVersions.md) use it; without it they read the value and
write it under the new key (`StorageKeyOperations`), which works on every storage.

- **`MoveAsync(source, destination)`** and **`CopyAsync(source, destination)`** replace `destination`, and return
  false, changing nothing, when `source` holds no value.
- **`WriteKeepingPreviousAsync(key, data, previousKey)`** writes `data` like `WriteAsync` and moves the value `key`
  held to `previousKey`. It returns whether there was one; when there wasn't, `previousKey` stays as it was.
- **Crash safety:** a value is never lost. A move leaves it under one of the two keys; a keeping write leaves `key`
  with the old value or the new one, as a plain write does.

## Saving immediately: ISynchronousStorage

Implement `ISynchronousStorage` when your medium can store a value before the call returns (a local file, an in-memory
store), so `SaveManager.TrySaveImmediately` can save over it. The members mirror the asynchronous ones: `TryRead`,
`Write`, `WriteKeepingPrevious`, `Move`, `Delete`, `Populate` (throw `NotSupportedException` when you can't list), and
`SupportsSynchronous`, false where they don't work on this platform. Keep the crash safety of the asynchronous
members. A member that would wait for an operation that may need the calling thread should give up and throw
`StorageBusyException` instead; `StorageKeyOperations.AsSynchronous(storage)` tells a decorator whether its inner
storage has them.

Return true from `CanRunOffMainThread` (false unless you implement it) when those members can also be called from a
thread-pool thread while operations on other keys run elsewhere: no main-thread Unity APIs, and any table of yours
that they touch is thread-safe. [`MultiFileSaveLayout`](MultiFileSaveLayout.md#one-trip-to-the-thread-pool) then does all
files of a save or a load in one trip to the thread pool instead of awaiting them one by one, which in a game costs
a frame or more per file. There, a `StorageBusyException` makes it try again rather than fail.

## Writing an IStorageTransform

A transform is a reversible step in a [`TransformStorage`](TransformStorage.md) chain: `Apply` on write, `Reverse` on
read. Both read a `ReadOnlySpan<byte>` and append to an `IBufferWriter<byte>`.

```csharp
using System;
using System.Buffers;
using Saesentsessis.Persistence.Core;

/// <summary>Inverts every bit. An example only; it hides nothing.</summary>
public sealed class InvertTransform : IStorageTransform
{
    public void Apply(ReadOnlySpan<byte> src, IBufferWriter<byte> dst) => Invert(src, dst);

    public void Reverse(ReadOnlySpan<byte> src, IBufferWriter<byte> dst) => Invert(src, dst);

    private static void Invert(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
    {
        var target = dst.GetSpan(src.Length);

        for (var i = 0; i < src.Length; i++)
            target[i] = (byte)~src[i];

        dst.Advance(src.Length);
    }
}
```

- **Reversible, not necessarily deterministic.** `Reverse` must rebuild exactly what `Apply` was given, for every
  input. `Apply` may produce different output each time: an encrypting transform should use a fresh IV per call.
- **Always write.** For a non-empty input, both methods must append something. A step that writes nothing truncates
  the chain, and `TransformStorage` throws rather than lose the save. A pass-through has to copy.
- **Append to the writer.** Don't assume it starts empty; write through `GetSpan` / `Advance`.
- **No state between calls.** Scratch buffers kept for reuse are fine, as long as nothing from one call affects the
  next. One instance runs one call at a time, so it doesn't need to be thread-safe. A call may come from a
  thread-pool thread, so don't use Unity APIs that need the main thread.
- **The input can be any key's bytes**, a whole save or one shard file. Don't parse it as a save.
- **`Reverse` reads untrusted bytes.** Report damage as `SaveCorruptedException`, not as whatever a library throws,
  and never size a buffer from a number in the data without checking it. A compression transform should check its
  declared length with `TransformLimits.ValidateDeclaredLength` (see
  [Untrusted length prefixes](TransformStorage.md#untrusted-length-prefixes)) and use the same
  `[originalLength:4 LE][compressed]` framing as the shipped ones.
- **Implement `IDisposable` if you hold native memory or keys.** The `TransformStorage` that owns the transform
  disposes it. A transform belongs to one storage only.

### Contract tests

The package's test assembly (`Saesentsessis.Persistence.Tests`, namespace `Saesentsessis.Persistence.Tests`) has two
abstract NUnit fixtures that check what the chain relies on. Every shipped transform passes them:

| Fixture                              | What it checks                                                                         |
|--------------------------------------|----------------------------------------------------------------------------------------|
| `StorageTransformContractTests`      | `Reverse` undoes `Apply` for lengths from 0 to 4096; empty and incompressible inputs; a payload bigger than one buffer request; `Apply` appends rather than resetting the writer; a reused instance doesn't leak bytes from a larger earlier call; round trips through a `TransformStorage`, also repeated. |
| `CompressionTransformContractTests`  | Everything above, plus: repetitive data really shrinks; a hostile length prefix is rejected on the ratio check (`SaveCorruptedException`, reason `EnvelopeIsTooLarge`) before anything is reserved; a shortened prefix, a truncated body and a payload shorter than the prefix all throw `SaveCorruptedException`. |

To run them against your transform, derive a fixture and return a **new** instance from `CreateTransform()` on every
call:

```csharp
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Tests;

public sealed class InvertTransformTests : StorageTransformContractTests
{
    protected override string TransformName => "Invert";

    protected override IStorageTransform CreateTransform() => new InvertTransform();
}
```

The fixtures are in the package's test assembly, which Unity compiles only for projects that list the package in
`testables` in `Packages/manifest.json`. Do that, and reference `Saesentsessis.Persistence.Tests` from your test
assembly definition. Override `LengthPrefixSize` in a compression fixture if your prefix isn't 4 bytes.

## IManagedStorage

`IManagedStorage` is a managed-memory version of `IStorage`: `WriteAsync` takes `ReadOnlyMemory<byte>`, and
`TryReadAsync` returns a `ManagedStorageReadResult` holding `Memory<byte>`. It is meant for media where native memory
is impractical.

Nothing in the package implements or calls it. `SaveManager` reaches managed storage only through an
`IManagedSaveLayout` you write yourself (`new SaveManager(serializer, managedLayout)`), and no layout of that kind
ships yet. Write an `IStorage` unless you are also writing that layout; see [Custom Layouts](CustomLayouts.md).

## Configuring a custom storage in the Inspector

To pick your storage in an Inspector, write a descriptor: a `[Serializable]` class that implements
`IStorageDescriptor` (or `ITransformDescriptor` for a transform) with a parameterless constructor and a `Create()`
that returns a **new** instance every call. See [Descriptors](Descriptors.md).

```csharp
using System;
using Saesentsessis.Persistence.Configuration.Storage;
using Saesentsessis.Persistence.Core;

[Serializable]
public sealed class MemoryStorageDescriptor : IStorageDescriptor
{
    public IStorage Create() => new MemoryStorage();
}
```
