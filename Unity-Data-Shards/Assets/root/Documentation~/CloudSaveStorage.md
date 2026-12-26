# Cloud Save Storage

Class: `CloudSaveStorage` (namespace `Saesentsessis.Persistence.Storage.CloudSave`), created with
`new CloudSaveStorage()` or from a `CloudSaveStorageDescriptor`; available when Unity Cloud Save is installed

A storage that keeps each key as a player file in Unity Gaming Services (UGS) **Cloud Save**, through its Files API.
Any layout works on top of it, so a save goes to the cloud with the same `SaveManager` code as a local one.

> [!IMPORTANT]
> **Use [`SingleFileSaveLayout`](SingleFileSaveLayout.md) with this storage.** A single-file slot is one Cloud Save file
> and one request per save or load, whatever its shard count. [`MultiFileSaveLayout`](MultiFileSaveLayout.md) spends one
> of the player's 200 files per shard in every slot and one request per changed shard, so it runs into the file limit
> (see [Quotas](#quotas)) and multiplies the requests. Keep multi-file for local storage.

## Overview

`CloudSaveStorage` lives in its own assembly, `Saesentsessis.Persistence.CloudSave`. That assembly compiles only when
the `com.unity.services.cloudsave` package is in the project (it defines `PERSISTENCE_HAS_CLOUDSAVE`), so the package
has no dependency on UGS until you install it. It needs **Cloud Save 3.0 or newer**: uploads go through the
`SaveAsync(string, Stream)` overload, which appeared in 3.0.

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage.CloudSave;
using Unity.Services.Authentication;
using Unity.Services.Core;

// Your code initializes UGS and signs the player in, before any save or load.
await UnityServices.InitializeAsync();
await AuthenticationService.Instance.SignInAnonymouslyAsync();

var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(new CloudSaveStorage()));
await manager.SaveAsync("slot-1", store);
```

- **You initialize UGS and sign in.** The storage never touches authentication, so the sign-in method and the
  services' lifetime stay yours. Every call throws `InvalidOperationException` while the player isn't signed in.
- **`/` in keys is remapped.** Cloud Save doesn't allow `/` in a file name, and
  [`MultiFileSaveLayout`](MultiFileSaveLayout.md) writes `slot/<hex>-<generation>` keys. The storage replaces `/` with a
  reserved character (`.` by default) on the way out and back on the way in. Unity's SDK reference lists only letters,
  digits, `-` and `_` as valid in a file name, but the service accepts `.`: checked live on 2026-12-10 with Cloud Save
  3.4.1, together with a multi-file save and load through this storage. **Slot names must not contain the reserved
  character**: a key that already contains it throws `ArgumentException`. With the default, `slot.1` is refused;
  `slot-1` is fine.
- **Writes don't copy the save.** The upload reads the buffer the layout produced through an `UnmanagedMemoryStream`.
  A read receives the file from UGS as a managed `byte[]` and copies it into the `NativeArray` the caller gets.
- **Cancellation is checked before each request.** The UGS calls take no cancellation token, so a request already
  sent runs to the end.
- **Not found is not an error.** A missing file reads as not found, and deleting a missing file succeeds. Other UGS
  failures (network, quota, rate limits) arrive as Cloud Save's own exceptions.
- **`ExistsAsync` asks for the file's metadata**, one request, without downloading the file.

## Properties

| Property                                   | Description                                                                         | Default |
|--------------------------------------------|-------------------------------------------------------------------------------------|---------|
| `reservedChar` (`reservedCharacter` on the descriptor) | Replaces `/` in keys. Must not appear in your slot names.               | `.`     |

## Scripting

| Member                                | Description                                                                                         |
|---------------------------------------|-----------------------------------------------------------------------------------------------------|
| `CloudSaveStorage(reservedChar)`      | Creates the storage.                                                                                |
| `TryReadAsync(key, allocator, ct)`    | Downloads the file, or returns not found.                                                           |
| `WriteAsync(key, data, ct)`           | Uploads the bytes. Throws `IOException` over 1 GiB, before anything is sent.                        |
| `ExistsAsync(key, ct)`                | Whether the file exists (one metadata request).                                                     |
| `DeleteAsync(key, ct)`                | Deletes the file; a missing file is not an error.                                                   |
| `PopulateAsync(destination, ct)`      | Lists the player's files with their sizes (see [Listing slots](#listing-slots)).                    |
| `Dispose()`                           | Clears the key cache. UGS itself is left alone.                                                     |

Keys over 255 characters, or containing the reserved character, throw `ArgumentException` from every call.

## Quotas

Cloud Save limits each player (there is no limit on the number of players):

| Quota              | Value   | Checked                                                          |
|--------------------|---------|------------------------------------------------------------------|
| Total file storage | 1 GiB   | by UGS                                                           |
| Single file size   | 1 GiB   | by this storage, before the upload: `IOException`                |
| Number of files    | **200** | by UGS                                                           |
| File name length   | 255     | by this storage, on the incoming key: `ArgumentException`        |

The storage checks the two limits a single call can see, so a save that can't fit fails before it spends the
player's bandwidth. The running totals per player would need an extra request to read, so UGS reports those itself,
as a `CloudSaveException`, when they are reached.

> [!WARNING]
> **The 200-file limit rules out `MultiFileSaveLayout` for most games.** That layout uses one file per shard plus one
> for the envelope, so a slot of N shards spends N + 1 of the player's 200 files, counted across all their slots.
> Past about 199 shards in total the save can't be stored at all. [`SingleFileSaveLayout`](SingleFileSaveLayout.md)
> uses one file per slot however many shards it holds, and a single-file save won't come near the size limits.
> Use multi-file with [`FileStorage`](FileStorage.md) locally and single-file in the cloud.

To send fewer bytes, put a compression transform in front of the storage with [`TransformStorage`](TransformStorage.md)
(the Zstd sample has the best ratio of the shipped options):

```csharp
var storage = new TransformStorage(new CloudSaveStorage(), new DeflateTransform());
```

## Kept versions

Cloud Save can't rename a file, so [slot versions](SlotVersions.md) are copies, and each one is a file:

- **Keeping the previous save doubles that save's traffic.** With `SingleFileSaveLayout`, a keeping save downloads the
  previous save and uploads it again under `slot.old` before uploading the new one. Keep versions on manual saves or at
  intervals, not on every autosave.
- **Each version is one of the player's 200 files.** A single-file slot with `old` and N backups uses N + 2. With
  `MultiFileSaveLayout` a version also keeps every shard file that changed after it.
- The time of `old` in a listing costs one download per slot and session (the listing reports no modification times).
- A save with a [metadata file](SlotMetadata.md) uses one more file, and so does each of its versions.

## Listing slots

`CloudSaveStorage` implements `IListableStorage`, so a [`SaveSlotBrowser`](SaveSlotBrowser.md) can list the player's
cloud saves. One request returns every file with its size; nothing is downloaded.

- **Every file of the player is listed**, not only the ones this storage wrote. If other code stores Cloud Save
  files for the same player, they come back too, and the layout decides whether they look like slots.
- **The reserved character is turned back into `/`**, so the keys match what the layout wrote.
- **Modification times are 0.** Cloud Save reports one, but this version doesn't read it yet.

> [!NOTE]
> The package's automated tests don't cover `CloudSaveStorage`: they would need a UGS project and a signed-in player.
> It was checked by hand against a live project (2026-12-10: file names with `.`, `_` and `-`; a single-file and a
> multi-file save, load and delete). Try a save, a load and a listing against your own project before you ship.

## Configuring it in the Inspector

`CloudSaveStorageDescriptor` (namespace `Saesentsessis.Persistence.Configuration.Storage`, in the same assembly)
builds the storage from a serialized reserved character. See [Descriptors](Descriptors.md).
