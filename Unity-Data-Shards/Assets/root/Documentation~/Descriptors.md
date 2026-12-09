# Descriptors

Interfaces: `IStorageDescriptor` and `ITransformDescriptor` (namespace
`Saesentsessis.Persistence.Configuration.Storage`), `ISaveLayoutDescriptor` (namespace
`Saesentsessis.Persistence.Configuration.Layout`); each has one `Create()`

Serializable settings that build a storage, a transform or a layout. Put them on a `ScriptableObject` or a
`MonoBehaviour` to configure the save backend in the Inspector instead of in code. The [Save Viewer](SaveViewer.md)
uses the same descriptors.

## Overview

A storage is a live object: it holds caches and locks, it is `IDisposable`, and its constructor may call Unity APIs
that only work on the main thread. None of that can be serialized. What you serialize is a descriptor, plain data that
knows how to build one:

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Configuration.Layout;
using Saesentsessis.Persistence.Configuration.Storage;
using Saesentsessis.Persistence.Serialization;
using UnityEngine;

[CreateAssetMenu(menuName = "Game/Save Settings")]
public class SaveSettings : ScriptableObject
{
    [SerializeReference] public IStorageDescriptor storage;
    [SerializeReference] public ISaveLayoutDescriptor layout;

    public SaveManager CreateManager()
    {
        var builtStorage = storage.Create();
        var builtLayout = layout.Create(builtStorage); // the layout owns the storage from here

        return new SaveManager(new UnityJsonSerializer(), builtLayout);
    }
}
```

- **Fields are `[SerializeReference]`.** The interface types can only be serialized by reference.
- **`Create()` builds a new instance on every call**, and the caller owns it. A descriptor keeps no reference to what
  it built.
- **A layout owns its storage.** `ISaveLayoutDescriptor.Create(storage)` builds the layout over the storage you pass,
  and both shipped layouts dispose that storage with themselves. Dispose the layout (or the `SaveManager` that holds
  it), not the storage as well.
- **Build on the main thread**, for example in `Awake` or `Start`: some constructors read `Application` properties
  or `PlayerPrefs`.

> [!NOTE]
> **Choosing an implementation in the Inspector.** Unity's Inspector shows a `[SerializeReference]` field but has no
> way to choose which class goes into it. The package's picker (`[SubclassPicker]`) is internal: it draws the Save
> Viewer and the descriptors' own nested fields, and isn't available to your scripts. For your own assets, write a
> small `PropertyDrawer` over `TypeCache.GetTypesDerivedFrom<IStorageDescriptor>()`, assign the descriptors from code,
> or use a package such as [SerializeReference Extensions](https://github.com/mackysoft/Unity-SerializeReferenceExtensions).
> The descriptors are ordinary serializable classes and work with any of these.

## Shipped descriptors

| Descriptor                                                                     | Builds                                                     |
|--------------------------------------------------------------------------------|------------------------------------------------------------|
| `FileStorageDescriptor`                                                        | [`FileStorage`](FileStorage.md)                            |
| `PlayerPrefsStorageDescriptor`                                                 | [`PlayerPrefsStorage`](PlayerPrefsStorage.md)              |
| `TransformStorageDescriptor`                                                   | [`TransformStorage`](TransformStorage.md); holds other descriptors |
| `CloudSaveStorageDescriptor`                                                   | [`CloudSaveStorage`](CloudSaveStorage.md); compiled only when Cloud Save is installed |
| `XorTransformDescriptor`, `DeflateTransformDescriptor`, `AesCbcHmacTransformDescriptor` (namespace `Saesentsessis.Persistence.Configuration.Storage.Transforms`) | The shipped transforms |
| `SingleFileSaveLayoutDescriptor`, `MultiFileSaveLayoutDescriptor`             | [`SingleFileSaveLayout`](SingleFileSaveLayout.md), [`MultiFileSaveLayout`](MultiFileSaveLayout.md) |

## Properties

### File Storage Descriptor

| Property        | Description                                                                                                                       |
|-----------------|-----------------------------------------------------------------------------------------------------------------------------------|
| Root Directory  | Folder the saves go in, with a browse button. Empty: `Application.persistentDataPath`. A relative path resolves against the process working directory, which in the Editor is not the project folder. |
| File Extension  | Added to every key: a save lands at `<root>/<key>.<extension>`. Default `save`. An empty extension, or one with a path separator or a backslash, makes `Create()` throw `InvalidPathException`. |

### PlayerPrefs Storage Descriptor

| Property  | Description                                                                                                                         |
|-----------|-------------------------------------------------------------------------------------------------------------------------------------|
| Postfix   | Appended to every key as it is, so a slot `slot0` is stored as `slot0save` with the default `save`. Needed to list slots.          |
| Options   | `FlushOnWrite` (default): calls `PlayerPrefs.Save()` after every write.                                                            |

### Transform Storage Descriptor

| Property    | Description                                                                                                                     |
|-------------|---------------------------------------------------------------------------------------------------------------------------------|
| Inner       | The storage the chain wraps; any storage descriptor, including another Transform Storage Descriptor. `Create()` throws when empty. |
| Transforms  | Transform descriptors, applied top to bottom on write and bottom to top on read. Put compression above encryption: ciphertext doesn't compress. An empty entry makes `Create()` throw before anything is built. |

The built `TransformStorage` owns the inner storage and every transform, and disposes them with itself. If building
fails partway (a transform or the inner storage throws), the transforms already built are disposed before the
exception reaches you.

### Cloud Save Storage Descriptor

| Property            | Description                                                                                                       |
|---------------------|-------------------------------------------------------------------------------------------------------------------|
| Reserved Character  | Replaces `/` in keys, which Cloud Save's key rules don't allow. Must not appear in your slot names: a key that already contains it is rejected. Default `.`. |

### Xor Transform Descriptor

| Property  | Description                                                                         |
|-----------|-------------------------------------------------------------------------------------|
| Pattern   | Bytes XORed over the data, repeated. Must not be empty or all zero: `Create()` throws `InvalidOperationException` then, saying to fill in the pattern. |

XOR is obfuscation, not encryption: it stops a player editing a save in a text editor and nothing more.

### Deflate Transform Descriptor

| Property           | Description                                                                         |
|--------------------|-------------------------------------------------------------------------------------|
| Compression Level  | `System.IO.Compression.CompressionLevel`. Default `Optimal`.                       |

### AES-CBC + HMAC Transform Descriptor

| Property  | Description                                                                                                            |
|-----------|------------------------------------------------------------------------------------------------------------------------|
| Key Path  | Path to a file holding the raw key bytes (at least 16, at most 65,535), with a browse button. `Create()` throws when empty. |
| Options   | `ClearPooledArrays` (default): clears the transform's pooled buffers when they are returned or grown.                 |

> [!IMPORTANT]
> **The descriptor stores a path to a key file, never the key.** A key typed into an Inspector field would be
> written into the asset, and into every repository the asset is committed to. The file is read only when `Create()`
> runs, so it doesn't have to exist on the machine editing the asset. Its bytes are read into native memory and
> zeroed as soon as the transform has derived its keys.
>
> The path goes to `File.OpenRead` as written: a relative path resolves against the process working directory, and
> the file must be reachable through the file system on the target platform (Android's `StreamingAssets` is inside the
> APK and is not). Whatever ships the key with the game also ships it to players, so this is tamper detection, not
> secrecy; see [Transform Storage](TransformStorage.md).

### Layout descriptors

`SingleFileSaveLayoutDescriptor` and `MultiFileSaveLayoutDescriptor` have no settings.

## Scripting

| Member                                     | Description                                                                         |
|--------------------------------------------|-------------------------------------------------------------------------------------|
| `IStorageDescriptor.Create()`              | Builds a new storage. The caller owns and disposes it.                              |
| `ITransformDescriptor.Create()`            | Builds a new transform. Must never return the same instance twice: a transform belongs to exactly one `TransformStorage`. |
| `ISaveLayoutDescriptor.Create(IStorage)`   | Builds a layout over the storage. The layout owns the storage.                     |

## Writing your own

A descriptor for your own storage, transform or layout is a `[Serializable]` class with a parameterless constructor
that implements one of the interfaces:

```csharp
[Serializable]
public sealed class MyStorageDescriptor : IStorageDescriptor
{
    [SerializeField] private string folder = "saves";

    public IStorage Create() => new MyStorage(folder);
}
```

It appears in the Save Viewer's pickers, and inside `TransformStorageDescriptor`, as soon as it compiles. Keep only
plain settings in it, never key bytes, passwords or tokens: everything serialized ends up in the asset. See
[Custom Storages](CustomStorages.md) and [Custom Layouts](CustomLayouts.md).

`[SystemPath]`, which draws the folder and file fields above with a browse button, is internal to the package like
`[SubclassPicker]`.
