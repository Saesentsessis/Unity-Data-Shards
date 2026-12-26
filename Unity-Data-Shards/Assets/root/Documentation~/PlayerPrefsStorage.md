# PlayerPrefs Storage

Class: `PlayerPrefsStorage` (namespace `Saesentsessis.Persistence.Storage`), created with `new PlayerPrefsStorage()` or
from a `PlayerPrefsStorageDescriptor`

A storage that keeps each key's bytes in Unity's `PlayerPrefs`. It is the small-payload backend: use it for settings,
a slot index or a few flags, and [`FileStorage`](FileStorage.md) for real save data.

## Overview

`PlayerPrefs` stores strings, so every value is written as **base64**: 4 characters for every 3 bytes. Both
directions cost one allocation (the base64 string), and the decoded bytes go straight into the `NativeArray` the
caller receives.

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;

var storage = new PlayerPrefsStorage(postfix: ".save");
var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
```

- **The postfix is appended to every key.** Slot `slot-1` with postfix `.save` is stored as the PlayerPrefs key
  `slot-1.save`. It keeps your saves apart from Unity's own entries and from the game's other settings, and
  [listing slots](#listing-slots) requires one.
- **Every write is flushed by default.** `Options.FlushOnWrite` calls `PlayerPrefs.Save()` after each write, so a save
  reported as finished is on disk. Without it, Unity writes the store when it decides to, and a crash or a closed
  browser tab can lose a save the game was told had succeeded. `PlayerPrefs.Save()` is synchronous, so a flush costs
  a write of the whole store on the main thread.
- **Main thread only.** `PlayerPrefs` only works on the main thread. `SaveManager` calls layouts and storages on the
  main thread when you call it from there, also with a serializer that runs on the thread pool.
- **`Dispose()` calls `PlayerPrefs.Save()`** and deletes nothing.
- **An empty value reads as not found**, like a missing key.

> [!WARNING]
> **`PlayerPrefs.DeleteAll()` deletes your saves too.** They are ordinary PlayerPrefs entries, so anything that
> clears PlayerPrefs (a "reset settings" button, a debug menu) also clears them.

## Properties

Constructor parameters, and the same settings on `PlayerPrefsStorageDescriptor`:

| Property  | Description                                                                                         | Default                                         |
|-----------|-----------------------------------------------------------------------------------------------------|-------------------------------------------------|
| `postfix` | Appended to every key. Required for listing. `null` or empty: keys are stored as they are.          | none (constructor), `"save"` (descriptor)       |
| `options` | `PlayerPrefsStorage.Options` flags. `FlushOnWrite`: call `PlayerPrefs.Save()` after every write.    | `FlushOnWrite`                                  |

## Scripting

| Member                                    | Description                                                                                                |
|-------------------------------------------|------------------------------------------------------------------------------------------------------------|
| `PlayerPrefsStorage(postfix, options)`    | Creates the storage. Both parameters are optional.                                                         |
| `TryReadAsync(key, allocator, ct)`        | Decodes the key's value into a new `NativeArray`, or returns not found. Throws on a corrupted base64 value. |
| `WriteAsync(key, data, ct)`               | Encodes and stores the bytes; flushes with `FlushOnWrite`. Throws `IOException` past the iOS/tvOS ceiling. |
| `ExistsAsync(key, ct)`                    | `PlayerPrefs.HasKey` on the stored key.                                                                    |
| `DeleteAsync(key, ct)`                    | `PlayerPrefs.DeleteKey`. Doesn't flush.                                                                    |
| `PopulateAsync(destination, ct)`          | Lists the keys that end in the postfix (see [Listing slots](#listing-slots)).                              |
| `TryGetSlot(storageKey, out slot)`        | `ISlotKeyMapper`: a key is its own slot. For use without a layout; usually you pass the layout instead.     |
| `Dispose()`                               | Calls `PlayerPrefs.Save()`.                                                                                |
| `Options.FlushOnWrite`                    | Flag: flush after every write.                                                                             |

Every call completes synchronously; the returned task is already finished. The same operations are also available
without a task (`ISynchronousStorage`: `TryRead`, `Write`, `WriteKeepingPrevious`, `Move`, `Delete`, `Populate`), for
[immediate saves](SaveManager.md#saving-immediately). Keeping and moving copy the value: PlayerPrefs can't rename.

## Value size limits

Every limit below is measured on the **base64 string**, since that is what PlayerPrefs stores, so the save data that
fits is three quarters of it. Unity's own guidance is to keep a PlayerPrefs value at **2 KB or smaller** and to write
anything larger to a file under `Application.persistentDataPath`, which is what `FileStorage` does. 2 KB of base64 is
about **1.5 KB of save data**.

| Platform          | What the platform enforces                                                            | What this storage does     |
|-------------------|---------------------------------------------------------------------------------------|----------------------------|
| **tvOS**          | Apple warns at 512 KB and **terminates the app** at 1 MB                              | throws past 512 KB         |
| **iOS**           | iOS 13+ rejects a write of 4 MiB or more (`CFPreferences` / `NSUserDefaults`)         | throws past 4 MiB          |
| **Windows**       | the registry is bounded by available memory; Microsoft advises 2048 bytes or less     | warns past 2 KB            |
| **Android**       | `SharedPreferences` is bounded by the size of a Java string; the whole XML is parsed into memory | warns past 2 KB |
| **macOS / Linux** | no documented ceiling                                                                 | warns past 2 KB            |
| **WebGL**         | IndexedDB, with a quota the browser decides                                           | warns past 2 KB            |

These are two different kinds of number:

- **The Apple limits are real ceilings.** Past them the platform drops the write or ends the process, so
  `WriteAsync` throws an `IOException` before `PlayerPrefs` is called. This check is in every build.
- **Everything else is advice about load time.** Every platform reads the whole preferences store into memory, so
  large values slow down startup. Under `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` a value past 2 KB logs a warning once
  per key; it is still stored, and nothing is thrown.

> [!NOTE]
> On iOS and tvOS the limit covers the **whole defaults store**, not one value. Passing the check is necessary but
> not enough: several values under the cap can still add up past it, and nothing in PlayerPrefs lets the storage
> see the total. Use `FileStorage` for save data of any size on those platforms.

> [!NOTE]
> The 1 MB limit often quoted for web builds belonged to the removed Unity Web Player and doesn't apply to WebGL.
> On WebGL the risk is flushing, not size: PlayerPrefs reaches IndexedDB only when it is saved, and a closing tab
> may not give Unity the time. Keep `FlushOnWrite` on there.

A [compression transform](TransformStorage.md) in front of the storage helps when a save is close to a limit.

## Listing slots

Unity has no API that lists PlayerPrefs keys, so `PopulateAsync` reads the store Unity itself writes to. Values are
still read through `PlayerPrefs`; the platform readers only answer which keys exist.

| Platform                    | Store read                                                    | Notes                                                    |
|-----------------------------|---------------------------------------------------------------|----------------------------------------------------------|
| Windows (player and Editor) | Registry: `HKCU\Software\<company>\<product>`; the Editor uses `HKCU\Software\Unity\UnityEditor\<company>\<product>` | Both handled |
| macOS                       | The user's preferences (`NSUserDefaults`)                     | Asks macOS, not the file, which is seconds behind        |
| Linux                       | `~/.config/unity3d/<company>/<product>/prefs`                 | Honours `XDG_CONFIG_HOME`                                |
| Android                     | `SharedPreferences` `<package>.v2.playerprefs`                | **Requires the Android PlayerPrefs Reader sample**       |
| iOS, tvOS, WebGL, consoles  | -                                                             | Throws `NotSupportedException`; use `FileStorage`        |

```csharp
var storage = new PlayerPrefsStorage(postfix: ".save");
var layout = new SingleFileSaveLayout(storage);
var browser = new SaveSlotBrowser(storage, layout);

var slots = new List<SaveSlotInfo>();
await browser.PopulateAsync(slots);
```

> [!IMPORTANT]
> **Listing needs a non-empty postfix and throws `InvalidOperationException` without one.** PlayerPrefs is a shared
> namespace: without a postfix nothing separates your saves from Unity's own `unity.player_session_count` or the
> game's audio settings, and every key in the store would be listed as a save slot.

- **Sizes and modification times are 0.** A size would mean reading every save's whole value just to draw a list,
  and no platform's prefs store records when a key was written. A slot list from PlayerPrefs shows names only.
- **Keys are listed without the postfix**, in the form the layout wrote them, so the layout's `ISlotKeyMapper` maps
  them to slots as usual (also the `slot/<hex>` keys of [`MultiFileSaveLayout`](MultiFileSaveLayout.md)).
- **An unsupported platform throws rather than returning nothing.** An empty list would read as "no saves exist",
  which a load-game screen must never show by mistake.
- **The listing reads the store, not PlayerPrefs.** With `FlushOnWrite` off, a key written since the last `PlayerPrefs.Save()`
  may not be listed yet.

See [Save Slot Browser](SaveSlotBrowser.md) for the browser itself.

### Android: the PlayerPrefs Reader sample

On Android, listing needs the **Android PlayerPrefs Reader** sample: a small Java class that reads the
`SharedPreferences` file and returns only the keys that end in your postfix. Reading, writing and deleting work
without it; only listing needs it.

1. **Window > Package Manager > Unity Data Shards > Samples > Android PlayerPrefs Reader > Import.** The Java file
   lands under `Plugins/Android/`, where Unity compiles it.
2. **Rebuild the APK.** The class is compiled into the build, so importing the sample changes nothing in a build
   that already exists.

Without it, `PopulateAsync` throws a `NotSupportedException` that names the sample.

> [!WARNING]
> **"I imported it and it still throws" means the APK wasn't rebuilt.** The failure lasts until you build again.
> If your project uses a custom Gradle template that restricts source sets, move `PlayerPrefsReader.java` into an
> `.androidlib` folder; the class name and method signature are what matter.

The sample needs no manifest entry, no permission and no dependency. There is no fallback in C# on purpose: listing
through JNI alone would turn every key in the store into a managed string before checking the postfix, so a game
with a few hundred settings would allocate a few hundred strings to find three saves. The Java side filters first,
so only matching keys cross into C#, in one call.
