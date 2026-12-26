# Transform Storage

Class: `TransformStorage` (namespace `Saesentsessis.Persistence.Storage`), created with
`new TransformStorage(inner, transforms)` or from a `TransformStorageDescriptor`; transforms in
`Saesentsessis.Persistence.Storage.Transforms`

A storage that wraps another storage and passes every value through a chain of reversible transforms: compression,
encryption, masking. Layouts and `SaveManager` don't know the chain is there, so it works with every layout and
every backend.

## Overview

On write, the transforms run in the order you list them (`Apply`); on read, in reverse order (`Reverse`). **Compress
first, then encrypt**: encrypted bytes look random and don't compress.

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;

var storage = new TransformStorage(
    new FileStorage(),
    new DeflateTransform(),                 // Apply runs first on write
    new AesCbcHmacTransform(key));          // Reverse runs first on read

var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
```

- **The unit of work is one storage key, not one save.** [`SingleFileSaveLayout`](SingleFileSaveLayout.md) writes a
  whole save under one key, so each transform sees the whole save. [`MultiFileSaveLayout`](MultiFileSaveLayout.md)
  writes the envelope plus one key per shard, so the chain runs N + 1 times on small blobs: compression works less
  well on small inputs, and encryption adds its IV and tag to every file.
- **The storage owns everything it is given.** Disposing it disposes the inner storage and every transform that
  implements `IDisposable`. A layout disposes its storage, so disposing the `SaveManager` releases the whole chain.
  If the constructor throws (a null inner storage or a null transform), it disposes what it was given before
  throwing, so nothing leaks from `new TransformStorage(inner, new XorTransform(key), null)`.
- **Listing, `ExistsAsync` and `DeleteAsync` go straight to the inner storage.** The chain changes values, never
  keys. Sizes in a listing are the bytes at rest (compressed, encrypted). If the inner storage can't list,
  `PopulateAsync` throws `NotSupportedException`.
- **The chain runs where the file does.** Over `FileStorage`, transforming and reading or writing are one trip to the
  thread pool, so compressing a large save doesn't stall a frame. Over a storage that stays on the main thread
  (PlayerPrefs, Cloud Save, WebGL), the chain does too.
- **No transforms means no work.** With an empty chain every call goes straight through.

> [!IMPORTANT]
> **A transform instance belongs to exactly one storage.** Don't give the same instance to two chains. Transforms
> keep scratch state for the operation in progress (the cipher's IV and buffer, the compressor's stream adapter), so
> two storages using one instance would interleave through it and corrupt both saves. Build a new transform for
> each storage; `TransformStorageDescriptor` does that on every `Create()`. This rule also means there is only ever
> one owner to dispose a transform.

> [!NOTE]
> **Overlapping operations are safe.** The chain runs through pairs of native buffers that the storage pools and
> reuses. A write keeps its pair until the inner storage has finished with the bytes, so saves to different slots
> through one `TransformStorage` can run at the same time; each overlapping write takes its own pair, which then stays
> in the pool. (Before 0.7.1, overlapping writes shared one buffer and could store each other's bytes.)

### Memory

The chain runs through two native buffers that the storage keeps for its lifetime (at least 4 KB each, grown to the
largest value seen): each step reads one and writes the other.

- **Write:** the last step's buffer goes to the inner storage as it is, with no extra copy.
- **Read:** the inner storage's bytes go through the chain, and the result is copied once into a new `NativeArray`
  in the allocator the caller asked for.

A transform that writes nothing for a non-empty input makes the write throw `InvalidOperationException`, since the
save would otherwise be lost.

## Properties

Constructor parameters, and the same settings on `TransformStorageDescriptor`:

| Property     | Description                                                                                             | Default |
|--------------|---------------------------------------------------------------------------------------------------------|---------|
| `inner`      | The storage the chain wraps. Can be another `TransformStorage`. Required.                              | -       |
| `transforms` | The chain, in write order. The descriptor holds a transform descriptor per step.                        | empty   |

## Scripting

| Member                                        | Description                                                                          |
|-----------------------------------------------|--------------------------------------------------------------------------------------|
| `TransformStorage(inner, params transforms)`  | Wraps `inner`. Takes ownership of `inner` and every transform.                       |
| `TryReadAsync(key, allocator, ct)`            | Reads from the inner storage and reverses the chain.                                 |
| `WriteAsync(key, data, ct)`                   | Applies the chain and writes the result to the inner storage.                        |
| `ExistsAsync(key, ct)`, `DeleteAsync(key, ct)` | Forwarded to the inner storage.                                                     |
| `PopulateAsync(destination, ct)`              | Forwarded when the inner storage implements `IListableStorage`; otherwise throws.    |
| `MoveAsync`, `CopyAsync`                      | `IMovableStorage`: move or copy the stored bytes as they are, without running the chain; through the inner storage's own move when it has one, by reading and writing its bytes otherwise. |
| `WriteKeepingPreviousAsync(key, data, previousKey, ct)` | Applies the chain once, then keeps the previous stored bytes as they are (see [Slot Versions](SlotVersions.md)). |
| `TryRead`, `Write`, `WriteKeepingPrevious`, `Move`, `Delete`, `Populate` | `ISynchronousStorage`, when the inner storage's synchronous members work (`SupportsSynchronous`): the chain runs on the calling thread. Otherwise they throw `NotSupportedException`. |
| `CanRunOffMainThread`                         | Whether the inner storage's does. The chain then also runs on the thread pool; each transform still runs one call at a time. |
| `Dispose()`                                   | Frees the buffers, disposes the transforms and the inner storage.                    |

## Shipped transforms

| Transform             | Ships in                     | Dependency           | What it is                                                     |
|-----------------------|------------------------------|----------------------|----------------------------------------------------------------|
| `XorTransform`        | Runtime                      | none                 | Byte masking with a repeating pattern. Obfuscation only.       |
| `DeflateTransform`    | Runtime                      | none                 | Compression through `System.IO.Compression.DeflateStream`.     |
| `AesCbcHmacTransform` | Runtime                      | none                 | AES-256-CBC with an HMAC-SHA256 tag, encrypt-then-MAC.         |
| `LZ4Transform`        | Sample: LZ4 Compression      | K4os.Compression.LZ4 | Fast compression, modest ratio. Pure managed C#.               |
| `ZstdTransform`       | Sample: Zstd Compression     | ZstdSharp.Port       | Better ratio than LZ4, slower both ways. Pure managed C#.      |

Each has a descriptor for the Inspector (`XorTransformDescriptor`, `DeflateTransformDescriptor`,
`AesCbcHmacTransformDescriptor`, and `LZ4TransformDescriptor` / `ZstdTransformDescriptor` in the samples); see
[Descriptors](Descriptors.md).

### XorTransform

Masks every byte with a repeating pattern. Output and input have the same length, nothing is added, and `Apply` and
`Reverse` are the same operation. The loop is Burst-compiled.

```csharp
var storage = new TransformStorage(new FileStorage(), new XorTransform(0x5A3C96E1u));
```

- **Constructors** take the pattern as a `byte`, `int`, `uint`, `long`, `ulong`, `int2`-`int4`, `uint2`-`uint4`,
  `v128`, `v256` or a `ReadOnlySpan<byte>` of any length. Patterns of 1, 2, 4, 8, 16 or 32 bytes take the fastest
  path.
- **An empty or all-zero pattern throws `ArgumentException`.** It would store the data unmasked.
- **It is `IDisposable`**: the pattern lives in native memory, and the owning `TransformStorage` frees it.

> [!WARNING]
> **XOR has no security value.** A save file is full of known bytes (the `SHRD` magic sits at a fixed offset in
> every envelope), and the pattern falls out of them at once. It stops a player from editing a save in a text editor
> and nothing more. Use `AesCbcHmacTransform` when you need to detect tampering.

### DeflateTransform

Compression with `DeflateStream`, the only compressor .NET offers without a third-party library.

```csharp
new DeflateTransform();                             // CompressionLevel.Optimal
new DeflateTransform(CompressionLevel.Fastest);
```

- **Framing:** `[originalLength:4 LE][deflate stream]`, the same as the LZ4 and Zstd samples.
- **No intermediate buffer** in either direction: the compressor writes straight into the chain's buffer, and the
  decompressor reads straight from the input bytes.
- **The length prefix is never trusted.** Deflate data ends by itself, so decompression is driven by the stream, each
  buffer request is capped at `TransformLimits.MaxReservation` (2 MB), and the result must match the prefix exactly.
  A wrong or truncated file throws `SaveCorruptedException`. See [Untrusted length prefixes](#untrusted-length-prefixes).

> [!WARNING]
> **Unity has a historical report of `DeflateStream` losing bytes under IL2CPP.** Save and load a real save on each
> target platform before you ship `DeflateTransform`. The LZ4 and Zstd samples are pure managed C# and don't depend
> on Unity's compression code.

### AesCbcHmacTransform

AES-256 in CBC mode with PKCS7 padding, then an HMAC-SHA256 tag over the result (encrypt-then-MAC).

```csharp
// From key bytes (at least 16):
var aes = new AesCbcHmacTransform(keyBytes);

// From a passphrase, through PBKDF2-SHA256:
var aes = new AesCbcHmacTransform("passphrase", salt, iterations: 100_000);
```

- **Framing:** `[IV:16][ciphertext][HMAC:32]`. The tag covers `IV || ciphertext`. A fresh random IV per write means
  the same save encrypts differently every time. Each key grows by 49 to 64 bytes (IV, padding, tag), once per file.
- **The tag is checked first.** `Reverse` verifies the tag in constant time before anything is decrypted. A changed
  file or a wrong key throws `SaveCorruptedException` (reason `ChecksumMismatch`).
- **Two keys from one.** The cipher key and the MAC key are derived from your key with HMAC-SHA256 and distinct
  labels, so one key never serves both purposes.
- **Passphrase rules:** the passphrase must not be empty, the salt must be at least 8 bytes and the same on save and
  load, and `iterations` must be at least 16,384 (default 100,000).
- **Key handling:** the derived keys are kept once, not read back from `Aes.Key` per call (that getter returns a
  copy each time), and are wiped in `Dispose()`. With `Options.ClearPooledArrays` (the default) the scratch buffer
  is cleared whenever it is returned to the pool, also when it grows, so plaintext doesn't stay behind in pooled
  arrays.
- **It is `IDisposable`**, and the owning `TransformStorage` disposes it.

> [!WARNING]
> **In a shipped game this is obfuscation, not secrecy.** The key is inside the build, and a determined player can
> extract it. What the tag does give you is real tamper detection: the envelope's own xxHash3 checksum is unkeyed,
> so anyone editing a save can recompute it, while forging the HMAC needs the key. Never use this for data that must
> stay secret from the player.

> [!IMPORTANT]
> **IL2CPP strips AES unless you preserve it.** Add this to `Assets/link.xml`:
>
> ```xml
> <linker>
>     <assembly fullname="System.Core">
>         <type fullname="System.Security.Cryptography.AesManaged" preserve="all" />
>     </assembly>
> </linker>
> ```

AES-GCM would be the better primitive, but it compiles everywhere and throws `PlatformNotSupportedException` at
runtime on iOS, tvOS and WebGL, so it isn't used.

**From the Inspector**, `AesCbcHmacTransformDescriptor` holds a **path to a key file**, never the key bytes: a key
typed into an Inspector field would be written into the asset and into whatever the asset is committed to. The file
is read only when `Create()` runs (so it doesn't need to exist on the machine that edits the asset), it must hold at
least 16 bytes and at most 65,535, the path goes to `File.OpenRead` as written, and the bytes are read into native
memory and zeroed once the transform has derived its keys.

### LZ4 and Zstd samples

Two compression transforms ship as samples, because each needs a library the package doesn't bundle. Import them from
**Window > Package Manager > Unity Data Shards > Samples**; each sample's README explains how to install its library
through NuGetForUnity.

|                    | `LZ4Transform`                                   | `ZstdTransform`                                       |
|--------------------|--------------------------------------------------|-------------------------------------------------------|
| Namespace          | `Saesentsessis.Persistence.Storage.Transforms.LZ4` | `Saesentsessis.Persistence.Storage.Transforms.Zstd` |
| Library            | K4os.Compression.LZ4                             | ZstdSharp.Port                                        |
| Constructor        | `LZ4Transform(LZ4Level level = L00_FAST)`        | `ZstdTransform(int level = 3)`                        |
| Ratio              | modest                                           | better                                                |
| Speed              | fast both ways                                   | slower both ways                                      |
| Use it for         | frequent saves, load time                        | large saves, cloud uploads                            |

Both use the `[originalLength:4 LE][compressed]` framing. They decode into a buffer of exactly the declared size, so
they rely on the ratio check below, and a corrupt or truncated file throws `SaveCorruptedException`. Both are pure
managed C# with no native binaries.

## Untrusted length prefixes

Every compression transform stores the uncompressed length in front of its data. That number comes from the file,
which means from whoever last edited it: reserving a buffer from it directly would let a file of a few hundred bytes
ask for gigabytes. So each decoder first checks it against `TransformLimits`:

- **The declared length must fit the format's maximum expansion** for the bytes actually present: 1032:1 for
  Deflate, 255:1 for LZ4, 32768:1 for Zstd. Any buffer request stays in proportion to the file someone really wrote.
- **Deflate also caps every single buffer request at 2 MB** and lets the stream decide when the data ends. LZ4 and
  Zstd decode into one buffer of the declared size and can't grow it step by step, so for them the ratio check is
  the whole defence.

The ratios are each format's real maximum, not a guess at typical data. The check runs only when a save is read, so a
limit set too low would reject saves that were written without complaint, which is data loss: Zstd legitimately
reaches 4519:1 on a repeating pattern and 32202:1 on 32 MB of zeroes.

> [!TIP]
> **Put `AesCbcHmacTransform` after the compression transform** and the exposure goes away: `Reverse` runs the
> cipher first, so the tag is verified before a single compressed byte is looked at, and forging the tag needs the
> key. The envelope's xxHash3 doesn't help here: it is unkeyed, and it is checked only after the whole chain has run.

| Member                                                         | Description                                                              |
|----------------------------------------------------------------|--------------------------------------------------------------------------|
| `TransformLimits.DeflateMaxRatio`                              | 1032.                                                                    |
| `TransformLimits.LZ4MaxRatio`                                  | 255.                                                                     |
| `TransformLimits.ZstdMaxRatio`                                 | 32768.                                                                   |
| `TransformLimits.MaxReservation`                               | 2 MB: the largest single buffer request for a decoder that can grow.     |
| `ValidateDeclaredLength(declared, compressedLength, maxRatio, algorithm)` | Throws `SaveCorruptedException` for a negative length or one past the ratio. |
| `ClampReservation(remaining)`                                  | Caps a request at `MaxReservation`, and at least 1 byte.                 |

Use the same helpers in your own compression transform; see [Custom Storages](CustomStorages.md).
