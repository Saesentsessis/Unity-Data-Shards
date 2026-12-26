# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.8.0] - Unreleased

### Changed

- **BREAKING (save format): envelope format v5.** The header is 64 bytes (was 32): it adds the hash and length of the save's metadata file and reserves 20 bytes (`Sequence`, `Flags`, `Reserved`), always written as zero, for later fields. Each shard record carries a 4-byte generation (records are 24 bytes, were 20). Saves in format v4 (0.4.0 to 0.7.1) still load, with every generation 0. Saves written by 0.8.0 can't be read by earlier releases, which refuse them as `UnsupportedVersion`: roll a game back across this version and its newer saves won't load.
- **`MultiFileSaveLayout` saves are all-or-nothing.** A rewritten shard goes to a new key, `slot/<id>-<8 hex generation>`, instead of overwriting its file, and the envelope (written last, the commit point) names the generation of every shard. A crash at any point now loads the previous save or the new one. The files a commit replaced are deleted after it, and the first save of each slot per layout sweeps stray shard files through a listing (every shipped storage can list). Costs: one delete per rewritten shard, one listing per slot and layout, and until the deletes run, two files for each rewritten shard (with Cloud Save that is up to 2N + 1 files for a save of N changed shards). Keys without a suffix are generation 0, so older saves load as they are. A slot name whose last segment looks like a shard key with a generation (32 hex, `-`, 8 hex) is refused.
- **`NewtonsoftJsonSerializer` constructed without settings uses `ObjectCreationHandling.Replace` and `DateParseHandling.None`.** With Newtonsoft's default, a list a shard already held (filled by a field initializer or its constructor) got the loaded items appended, so it grew on every load. A string that looks like a date now stays a string in `object` or `JToken` members. Settings you pass are used as given; start them from the new `NewtonsoftJsonSerializer.CreateDefaultSettings()` to get the same behaviour.
- **Migration chains are checked when they are complete:** `MigrationRegistryBuilder.Build()` and the `SaveManager` constructor run the new `MigrationRegistry.Validate()`, which throws one `InvalidOperationException` listing every gap, overshoot, cycle and non-shard target type, instead of each surfacing on the first load of an affected save. A same-type step that starts at or above its type's current `[ShardSchema]` version can never run, and is removed with a warning.
- **`SingleFileSaveLayout` loads without copying the payload.** The file is read in the caller's allocator and the payload is a view into it; until now it was copied into a second buffer, so a load briefly held twice the save.
- **`MultiFileSaveLayout` saves, loads and deletes all of a slot's files in one trip to the thread pool** over `FileStorage`, alone or under a `TransformStorage`. It used to come back to the main thread after every file, which in a game costs a frame or more each: at 60 FPS, loading 100 shards took about 300 frames. A custom storage opts in with the new `ISynchronousStorage.CanRunOffMainThread`; others are still awaited file by file. A `TransformStorage`'s transforms may therefore run on a thread-pool thread, still one call at a time.
- **`TransformStorage` compresses and encrypts on the thread pool** over `FileStorage` (any storage with `CanRunOffMainThread`), together with the file it reads or writes. With `SingleFileSaveLayout` the whole save went through the chain on the main thread, which took several milliseconds per 100 KB with `DeflateTransform`.
- **The save buffer takes the size it needs.** It was a `NativeList`, which rounds its capacity up to a power of two, so a 1 MB save held 2 MB of native memory. A slot's next save now starts at the last one's size plus about 6%.
- `NewtonsoftJsonSerializer` takes its character buffers from the shared array pool instead of allocating new ones for every shard.
- A negative `[ShardSchema]` version throws `InvalidOperationException` naming the type, the first time the type is saved or loaded.
- **A save skips clean shards only for the shard list the slot was loaded into or saved from.** `LoadAsStoreAsync` counts. Any other list is written whole with `MultiFileSaveLayout`: shards loaded from another slot, a version loaded with `LoadVersionAsync`, or a list you wrapped yourself (`AsShardStore()`, `new ShardStore(...)`). For the last, only its first save is whole. See Fixed.
- **Loads throw more precise exceptions, all still derived from `InvalidOperationException`:** `SaveNotFoundException` for a slot or version without a save; `SaveCorruptedException` with the reason `UnsupportedVersion` for a shard newer than its class's `[ShardSchema]`; `SaveCorruptedException` for a `PlayerPrefsStorage` value that isn't base64. All three were a plain `InvalidOperationException`. Code that restores a backup on every `SaveCorruptedException` should leave `UnsupportedVersion` alone: that save isn't damaged.
- `SaveManager.SaveAsync` and `LoadAsync` throw a null or refused slot name at the call, before returning a task; they used to throw it from the returned task.
- `FileStorage`'s process-wide file locks (in the Editor, and with `ENABLE_PERSISTENCE_SAFE_CONCURRENCY`) are a fixed set of 64 shared by hash instead of one per file path, so their memory no longer grows with the number of files written. Two unrelated files can occasionally wait for each other; one file is still never written by two operations at once.
- **Clean-up after a committed `MultiFileSaveLayout` save can't fail the save any more.** It no longer takes the caller's cancellation token; a delete that fails is logged as a warning and retried by the next sweep.
- **Slot names reserved for kept versions and metadata files are refused.** Every `SaveManager` call throws `ArgumentException` for a slot whose last segment, after a `/`, is `old`, `backup_<tag>-<yyyyMMdd-HHmmss>`, `meta` or `meta_<version>`, in any letter case: those name the versions and metadata files of the slot before that `/`. The check asks the layout (`ISaveLayout.ValidateSlot`), so `MultiFileSaveLayout`'s shard-shaped names are now refused by loads, existence checks and deletes too, not only by saves. Slot names without `/` are unaffected.
- `MultiFileSaveLayout` lists the storage before the first save of each slot rather than after it, and reads the envelope of each kept version it finds there, so no save deletes or overwrites a file a version still names.
- The README and the Cloud Save and multi-file pages recommend `SingleFileSaveLayout` with Cloud Save up front: multi-file spends one of the player's 200 files per shard and one request per changed shard.

### Added

- **Kept versions of a slot** (the previous save and backups): `IVersionedSaveLayout`, implemented by both layouts, and on `SaveManager`: `SaveOptions.KeepPreviousAs`, `LoadVersionAsync`, `ListVersionsAsync`, `CopyToVersionAsync`, `CopyVersionAsync`, `RenameVersionAsync`, `RestoreVersionAsync`, `DeleteVersionAsync` and `SupportsVersions`. A version is a whole save under `slot/<version>`; `SlotVersionNames` builds and parses the names (`old`, `backup_<tag>-<yyyyMMdd-HHmmss>` in UTC) and `SlotVersionInfo` describes a listed one. Nothing is kept unless a call asks for it, `LoadAsync` never falls back to a version, a restore checks the version before it changes anything, and deleting a slot deletes its versions, first, so a crash part way never leaves versions without their save. Backup-named versions need a storage that can list its keys (`NotSupportedException` otherwise); `old` works on any. `MultiFileSaveLayout` versions share shard files, so a version costs only the shards that changed after it. See the new Slot Versions page.
- **A metadata file per save:** `SaveOptions.Metadata` stores bytes of your own beside the save (`slot/meta`, any format), which a load screen reads with `SaveSlotBrowser.ReadMetadataAsync` without reading the save; `SaveSlotInfo.HasMetadata` comes from the listing. The envelope records the file's hash and length, so `SaveManager.ReadMetadataAsync` reports whether a file still belongs to its save (`SlotMetadataState`). Versions carry their own files; a save without metadata removes the file an earlier save left (a file the layout hasn't seen is deleted once, then known to be absent, so a game without metadata pays nothing after that). The file is written after the save is committed, and a failure there never fails the save: it is logged and reported in `SaveResult.MetadataSaved`. `ISlotMetadataLayout`, implemented by both layouts.
- `SaveManager.SaveAsync(slot, shards, SaveOptions, ...)`: a save's metadata file and the version to keep the previous save as; returns a `SaveResult` (`KeptPrevious`, `MetadataSaved`).
- `IMovableStorage` (`MoveAsync`, `CopyAsync`, `WriteKeepingPreviousAsync`): moves and copies between keys inside the storage. `FileStorage` implements it with renames and on-disk copies, so keeping the previous save costs no extra I/O; `TransformStorage` moves stored bytes without running its chain. `StorageKeyOperations` falls back to a read and a write on any other storage.
- `ISaveLayout.ValidateSlot(slot)`, a default interface member `SaveManager` calls on every operation.
- **`SaveManager.TryLoadAsync(slot)` returns how a load ended instead of throwing** (also `TryLoadVersionAsync`, and `TryLoadAsStoreAsync` as an extension): a `LoadResult` with a `Status` (`Loaded`, `NotFound`, `Corrupted`, `UnsupportedVersion`, `StorageFailed`, `DeserializationFailed`), the shards or the exception, `WasMigrated`, and `RecoveredFromCrash` when a crash interrupted the last write and `FileStorage` put the previous save back. Wrong calls and a cancelled token still throw.
- `StorageReadResult.RecoveredFromCrash` and `SaveLayoutResult.RecoveredFromCrash`, which carry that flag from a storage through a layout.
- **`SlotName` turns a name a player typed into a slot name that is safe on every platform and storage, and back.** `TryCreate` accepts any script, spaces, punctuation and emoji, gives every name its own slot (letter case included), and says why it refuses one (`SlotNameError`); `TryGetName` returns the name for a load screen.
- **`SaveManager.DeleteLeftoversAsync()` removes files crashes left behind:** `FileStorage`'s `.tmp` files and `.bak` files beside their live file, and `MultiFileSaveLayout`'s shard files that no envelope, live or kept, names in slots that were never saved again. Each slot is cleaned like any other operation on it; a slot with an unreadable envelope is left alone. Without `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` it throws while the manager has an operation in flight. New capabilities: `ICleanableStorage` (`FileStorage`, `TransformStorage`), `ICleanableSaveLayout` (both layouts), `StorageKeyOperations.DeleteLeftoversAsync`.
- **`SaveManager.TrySaveImmediately(slot, shards, options, out result)` saves before returning**, on the calling thread, for the moments no later frame is guaranteed: on Android the update loop stops once `OnApplicationPause(true)` returns, so an asynchronous save started there only finished after the app came back (measured on a Xiaomi 15C). It stores what `SaveAsync` stores, with versions, the metadata file and the same crash safety, and returns false, leaving the save as it was, when it would overlap another operation: under `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` when the slot or one of its files is in use, otherwise when any other operation of the manager is in flight. `SupportsImmediateSave` is true for both shipped layouts over `FileStorage` and `PlayerPrefsStorage` (neither on WebGL) and a `TransformStorage` over either; not over Cloud Save. `MultiFileSaveLayout` deletes the files a commit replaced with the slot's next save. New capabilities: `ISynchronousStorage` (`TryRead`, `Write`, `WriteKeepingPrevious`, `Move`, `Delete`, `Populate`), `ISynchronousSaveLayout`, `StorageBusyException`, `StorageKeyOperations.AsSynchronous`. A layout gets the save as one `LayoutWrite` struct (`Slot`, `KeepPreviousAs`, `Envelope`, `Payload`, `Ranges`), here and in `IVersionedSaveLayout.WriteKeepingPreviousAsync`.
- **`FileStorage` allocates nothing for a file it has used before on Windows, macOS, Linux, Android and WebGL.** It calls the OS directly instead of `System.IO` (kernel32 on Windows; libc on Android; the C library's non-variadic functions on macOS and Linux; on WebGL a C source plug-in the package ships, `Runtime/Plugins/Native/PersistenceFileIO.c`, since `open` is variadic and WebAssembly can't call it through a plain P/Invoke), which on Unity's runtimes allocates about 0.9 KB per call for path handling and 3.6 KB per opened file: one write with its crash-safe rename sequence cost 10 KB, one read 5 KB, so a multi-file save of 80 changed shards left about 800 KB of garbage. Both now measure 37 bytes, the measuring loop's own floor. A key used for the first time still builds its path strings, and multi-file writes every rewritten shard under a new key: about 3 KB per file. Writes go from the save's memory to the file with no copy. iOS, consoles and UWP keep `System.IO`; iOS has a native implementation that is off until it is tested on a device, and the `PERSISTENCE_NATIVE_IOS_FILES` scripting define turns it on.
- **`FileStorage` writes no longer allocate the size of the save above 1 MB.** Unity's `FileStream` copies span data through a pooled array as large as the data, and the shared pool keeps nothing above 1 MB, so every write of a larger file allocated a new array of its size (measured on Mono and IL2CPP: 8 MB per 8 MB write). Writes now pass the data in 80 KB slices.
- `FileStorage(rootDirectory, fileExtension, deleteLeftoversWhenListing)` and the descriptor field of the same name: every listing deletes the leftovers it walks past. Needs `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` (`NotSupportedException` otherwise).
- **`FileStorage(..., verifyWrites)`** and the descriptor field of the same name, off by default: every write and copy reads its `.tmp` file back and compares it before it replaces the old save; a file that differs fails the save with an `IOException`, and the old save stays. Costs one more read per file and native memory of the file's size meanwhile (twice both for a copy).
- **The Editor warns about a forgotten `MarkDirty()`.** With `ENABLE_PERSISTENCE_INTEGRITY_CHECKS`, a save that skips clean shards compares their data with what was last saved or loaded and names the ones that changed, whose changes the save leaves out. Editor only, so players do no extra work; saves and loads with an incremental layout serialize the shards once more there.
- **Backups sample:** `BackupSaver` and `BackupPolicy`, a save policy on slot versions (each save can pass its metadata file along): the previous save kept as `old`, timed automatic backups (by default up to 4: one at most 2 hours old, the rest 12 hours apart), manual backups that are never pruned, and `LoadOrRestoreAsync`, which, when the live save fails its checks, restores `old` or else the newest backup that loads, and keeps the damaged save. Its tests ship in the sample and compile where the Test Framework is installed.
- **Save Demo sample:** a scene with a tiny game and its save menu: save under any name, load, undo a save, delete, and list saves with a summary read from metadata files. `GameSaves.cs` is a small complete save system to copy, `GameState.cs` shows typed access over a `ShardStore`. Needs no other package and works in every render pipeline.
- **Autosave sample:** `AutoSaver` saves a shard list on a timer (unscaled time, whole seconds in the Inspector), when the game reports a pause, on focus loss and on quit, each switched on in `AutoSaveSettings`, and on `SaveNowAsync`. Pause and quit save before they return where the manager can (`SupportsImmediateSave`); elsewhere the quit waits for the save. It keeps the last few autosaves (3 by default) as dated versions of one slot, so the newest is always the slot's live save (a clean-up after a start and after a resume deletes the ones that pause saves leave past the limit), and an optional writer gives each its metadata file. `AutoSaver.Block(triggers, reason)` returns a disposable blocker; blockers stack per trigger, a blocked timer pauses and continues, and Window/Saesentsessis/Persistence/Autosave shows who blocks which trigger (reason and call site, recorded in the Editor and under `ENABLE_PERSISTENCE_INTEGRITY_CHECKS`). Savers and blockers are generational handles into native tables (stale use throws in every build). Needs `com.saesentsessis.unity-collections-specialized` 0.4.0; importing the sample without it stops with a compile error that says so. Its tests ship in the sample.
- `PlayerLoopUtils` (`Saesentsessis.Persistence.Utils`): inserts, removes and finds systems in a `PlayerLoopSystem` tree, by parent type or directly under the root.
- `NewtonsoftJsonSerializer.CreateDefaultSettings()`, `MigrationRegistry.Validate()`.
- `ShardRecord.Generation`, `SaveEnvelope.OldestReadableFormatVersion`.
- `SaveLayoutResult(envelope, buffer, payloadOffset, payloadLength, ranges)`: a result whose payload is a view into a buffer it owns and releases. A range outside the buffer throws `ArgumentOutOfRangeException` in players too, not only where Collections checks are on.
- **Saves from every release since 0.6.0 are tested to load.** The test suite carries saves written by 0.6.0, 0.7.0 and 0.7.1 in eight configurations (single-file and multi-file; XOR, Deflate and AES, alone and chained; `UnityJsonSerializer` and Newtonsoft), including a shard migrated on load, and checks that the current version loads them, reads their headers, and saves them again. Each release adds its own.

### Fixed

- **`MultiFileSaveLayout` could keep a slot's old shard files when other shards were saved into it.** Loading slot B, then loading slot A and saving A's shards into B (same shard ids, same order) wrote only the dirty ones: B kept its own clean shards, so it loaded as a mix of both slots. Fixed by the shard-list rule under Changed.
- **`MultiFileSaveLayout` could keep stale shards in a slot when one shard list was saved to two slots in turn.** Saving a list to slot A, then B, then changing a shard and saving to A and B again wrote only dirty shards to B; the save to A had already cleared the flag, so B kept the old shard. A list now counts as already stored only for the slot it was last loaded into or saved from; saving it to another slot writes it whole.
- **Cancelling a `MultiFileSaveLayout` save after its commit made it report a failure.** The deletes of replaced files ran with the caller's token, so a committed save threw `OperationCanceledException` (or a storage error) and left its dirty flags set.
- **`FileStorage` accepted an extension ending in `.tmp` or `.bak`**, the suffixes of its own temporary and backup files. With the extension `tmp`, the slot `a.tmp` was stored as `a.tmp.tmp`, the temporary file of every save to the slot `a`: one slot's save overwrote the other's, and a crash could restore one slot's data into the other. Such extensions now throw `InvalidPathException` from the constructor.
- **A crash during a `MultiFileSaveLayout` save could load a mix of two saves.** Shard files were overwritten in place before the envelope, so a crash in between left the previous envelope over some new and some old shard files; each file's own checksum still matched, so the mix loaded without an error. Fixed by the copy-on-write keys above.
- **A shard dropped from a multi-file slot could leave its file behind for good** when the game stopped between the envelope commit and the file's deletion: the next session learned the slot from the new envelope, which no longer named the file. The listing sweep removes it.
- **`FileStorage` could read an older save after a newer one was written.** Reads went through `AsyncReadManager`'s path-based `Read`, which keeps the file open in a cache keyed by path. Once a slot had been read, the next save replaced the file, and a later read of that slot still went to the old file: a longer new save failed with `IOException (Truncated)`, a shorter one came back as the start of the old save, which the checksum then rejected as corrupted. Loading, saving and loading again in one session was enough. Each read now opens its own handle (`AsyncReadManager.OpenFileAsync`) and closes it when done.
- **A crash during a `MultiFileSaveLayout` delete could leave a slot that failed to load.** Shard files were deleted before the envelope, so a crash in between left an envelope naming missing files (`SaveCorruptedException`). The envelope, the slot's commit point, now goes first; shard files a crash leaves behind are removed by the next delete or the next save's sweep.
- **The type menu of the Save Viewer and of `TransformStorageDescriptor` had several defects.** Picking a type threw when the Inspector had been rebuilt while the menu was open. A duplicated transform in the list shared its settings with the original, so an edit of one changed both; it now gets its own copy. The menu was disabled with several objects selected; each now gets its own instance. Types from a single namespace are listed directly instead of in a submenu.
- **On macOS, listing `PlayerPrefsStorage` slots could miss a save from the last few seconds, or still show a deleted one.** The keys came from the preferences file, which macOS writes 4 to 5 seconds after `PlayerPrefs.Save()` (measured on macOS 15). They now come from macOS itself, which knows them at once. Saving and loading weren't affected.

### Documentation

- **The Performance page has measured figures** instead of ones computed from the source: garbage, native memory, main-thread time, total time and frames for saves and loads, in an IL2CPP player, next to a hand-written `JsonUtility` save. The benchmark behind them ships with the tests (`SavePipelineBenchmark`, run by name). The old figures were wrong in places: they counted no garbage for Newtonsoft, and a buffer that could really take twice the save.
- **Added:** a Slot Names page (`SlotName`, and what each layout and storage allows in a slot name), a Slot Metadata page, and a Slot Versions page (names, costs per layout and storage, Cloud Save limits, crash safety), a README feature entry, and version sections on the layout, `FileStorage`, `TransformStorage`, Cloud Save, custom layout and custom storage pages.
- The README describes the Autosave sample beside the Backups sample.
- The README's Quick Start is one file that runs as pasted: a shard with a constant id, a load that starts a new game only when there is no save, and a save. Dirty tracking and ids per object moved to the Data Shard page, where they already were.
- The README's credits list two more games that inspired the package.
- The package's README shows the logo too: both READMEs link images and repository files by absolute GitHub URL and are now identical, so the Package Manager copy matches the GitHub page.


## [0.7.1] - 2026-12-09

### Changed

- `MultiFileSaveLayout` refuses a slot name whose last `/`-separated segment is exactly 32 hex characters (`ArgumentException` on save): that is what a shard file's key looks like, so such a slot could not be told apart from another slot's shard file. Any other name, `/` included, works.
- `XorTransformDescriptor.Create()` with an empty or all-zero pattern throws `InvalidOperationException` naming the Pattern field, instead of the constructor's `ArgumentException`.
- `SaveManager`'s constructors throw `ArgumentNullException` for a null serializer or layout. A null layout used to fail inside the pipeline's constructor, and a null serializer only on the first save.

### Fixed

- **`TransformStorage` corrupted overlapping saves.** It ran every write through one pair of buffers and kept the result in them until the inner storage finished writing, so a save to another slot meanwhile overwrote it: the first file got the second save's bytes, or, when the buffer had to grow, the in-flight write read freed memory. `SaveManager` allows saves to different slots at the same time. The buffers are now pooled per write; a stream of saves that never overlap still reuses one pair and allocates nothing.
- **`MultiFileSaveLayout` left shard files behind for good.** A layout only knew the files of slots it had read or written in the session, so writing over a slot without loading it first (a new game into an old slot) kept the old game's files forever, and `DeleteAsync` deleted only the files the current envelope listed (none, when that envelope was corrupted or missing). The first save of an unseen slot now reads its previous envelope once and sweeps what the new save dropped, and `DeleteAsync` removes every shard file of the slot when the storage can list its keys (every shipped storage can). With Cloud Save, those files counted against the player's file cap.
- **`MultiFileSaveLayout` listed a slot named `saves/slot-1` as `saves`**: it cut keys at the first `/`. A key is now a shard file only when its last segment is 32 hex characters.
- **WebGL: every save with a background serializer (the default `UnityJsonSerializer` included) never completed.** The pipeline hopped to the thread pool to serialize, and on a single-threaded page that hop never came back. It now serializes inline on WebGL.
- **WebGL: a pinned root under `/idbfs/` could not be loaded or saved durably.** Unity (2022.3 and 6) mounts IndexedDB storage on the whole `/idbfs` folder and loads it at startup; the package mounted a second one inside it for the pinned root, which made every IndexedDB sync fail ("IDBFS populate failed … FS error"). A root that is already inside an IndexedDB mount is now left on it. Checked in WebGL builds on Unity 2022.3.62f3 and 6000.0.85f2: a save written on one visit is found by `ExistsAsync` and by slot listing as the first call on the next.
- **WebGL, pinned root: `FileStorage.ExistsAsync` and slot listing saw an empty folder** on a fresh page until a read, write or delete had loaded it from IndexedDB, so a "Continue" button reported no save. Both now load the folder first.
- `FileStorage.DeleteAsync` threw `DirectoryNotFoundException` for a key whose folder doesn't exist (Mono's `File.Delete` throws for a missing folder). It is a no-op now, as `IStorage` specifies.
- `TransformStorageDescriptor.Create()` leaked the transforms it had built (AES and XOR hold native memory) when a later transform or the inner storage failed to build, and threw `NullReferenceException` for an empty entry. It now checks for empty entries before building anything and releases what it built on failure.
- The Cloud Save integration was enabled from Cloud Save 2.0.0, but it needs 3.0.0 (`Files.Player`, `SaveAsync` with a `Stream`); with 2.x installed the project failed to compile. It is now enabled from 3.0.0.
- **Installing the package broke compilation in a project without the Test Framework.** The package's EditMode test assembly lacked the `UNITY_INCLUDE_TESTS` constraint its runtime test assembly has, so Unity compiled it in every project and failed on the missing NUnit reference.
- Samples: the protobuf-net serializer read its registered-types set outside its lock while another thread could be adding to it.

### Documentation

- **Corrected:**
  - `XorTransform` and `XorTransformDescriptor` said an empty or all-zero pattern masks nothing; it throws.
  - `AesCbcHmacTransformDescriptor` said `TransformStorage` doesn't dispose the transform; it does.
  - PlayerPrefs listing messages named only Windows and Android (macOS and Linux readers exist), and `SaveSlotBrowser.CanList`, `IListableStorage` and the Save Viewer implied PlayerPrefs can't list.
  - The Save Viewer described an unreadable slot (I/O or decryption failure) as a failed checksum.
  - `FileStorageDescriptor` said a relative root resolves against the Unity installation in the editor; it is the project folder.
  - `EnvelopeCodec.Write` said it writes the checksum as zero.
  - Sample READMEs: the LZ4 and Zstd namespaces, the System.Text.Json default options (they keep private `[SerializeField]` fields; your own options replace them entirely) and the protobuf-net member rules.
- **Added:** a reference page per type in the package's `Documentation~` folder (`SaveManager`, `IDataShard`, `ShardStore`, `SerializableGuid`, serializers, both layouts and custom layouts, `FileStorage`, `PlayerPrefsStorage`, `CloudSaveStorage`, `TransformStorage` and the transforms, custom storages, migrations, the import pipeline, `SaveSlotBrowser`, the Save Viewer, descriptors), plus a technical deep dive and a performance page. The README keeps the overview, Quick Start and installation, and links each type to its page from the Key Types tables.
- **Added:** how to save structs: wrap them in one class shard that indexes them by their own ids (`IDataShard` page, "Saving structs"), with what that costs.
- `package.json` now carries `documentationUrl`, `changelogUrl` and `licensesUrl`.

## [0.7.0] - 2026-12-08

### Changed

- A disposed `SaveManager` throws `ObjectDisposedException` from `SaveAsync`, `LoadAsync`, `ExistsAsync` and `DeleteAsync`. Until now such a call ran into the released chain and failed wherever that happened to break. Calling `Dispose` twice is safe.
- **BREAKING:** the import pipeline no longer needs a `SaveManager`. It converts legacy data into shards and returns them; committing them to a slot is an optional last step.

  | 0.6.0 | 0.7.0 |
  |---|---|
  | `new ShardImportPipelineBuilder(manager)` | `new ShardImportPipelineBuilder()` |
  | `pipeline.RunAsync(slot)` | `pipeline.ImportAsync(manager, slot)` |
  | `.WithOptions(new ImportOptions { Overwrite = true })` … `.RunAsync(slot)` | `pipeline.ImportAsync(manager, slot, overwrite: true)` |

  `ImportResult`, `ImportStatus` and `ImportOptions.CapacityHint` are unchanged.
- **BREAKING:** `FileStorage` rejects a key or file extension containing a backslash, on every platform, with `InvalidPathException`. A backslash is a directory separator on Windows only, so such a key named different files per platform, and on Android a save written under one could not be read back. Nest keys with `/`; on Windows `a\b` and `a/b` are the same file.

### Added

- `ShardImportPipeline.ImportAsync()` runs the importers and returns the shards as a `ShardStore` without saving anything. A pipeline can be run more than once.
- `SaveManager.ImportAsync(pipeline, slot, overwrite)`, the committing call written from the manager's side.

### Fixed

- **Disposing a `SaveManager` while one of its operations was still running pulled its memory out from under it.** `Dispose` returned the cached envelope's arrays to the pool and freed the slot's range buffer immediately, so a save still serializing on the thread pool came back to a cleared type table (`ArgumentNullException` out of `EnvelopeCodec.ExactEncodedSize`) or wrote into freed memory. Stopping play mode or unloading a scene mid-save was enough. `Dispose` now lets operations in flight finish and releases when the last one returns, on the main thread (a storage's `Dispose` may call main-thread-only APIs such as `PlayerPrefs.Save`), logging rather than throwing a failure of that release so it never fails the operation that finished; with nothing in flight it releases at once, as before.
- **With UniTask, every save, load and delete under `ENABLE_PERSISTENCE_SAFE_CONCURRENCY` waited one frame**, and in the Editor so did every `FileStorage` read whatever the defines: 16.7 ms per operation at 60 fps, and N frames for a multi-file load of N shards. The same calls **threw `InvalidOperationException` when made from a thread-pool thread**. A free slot or file is now entered synchronously, from any thread.
- **`SaveManager.SaveAsync` released a slot it had never entered.** Under `ENABLE_PERSISTENCE_SAFE_CONCURRENCY`, a save cancelled while waiting for a busy slot let the next save run beside the one still writing, and a save called with an already-cancelled token threw `SemaphoreFullException`. Under `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` alone, a refused overlapping save hid the next overlap from the detector.
- **With domain reload disabled, a file left locked by one play session stayed locked in the next.** A `FileStorage` operation that never finished kept its file's lock for the rest of the Editor session, so the next save or Save Viewer refresh of that file waited forever. The locks are dropped when play mode is left.
- Import:
  - importers not reporting `SupportsBackgroundImport` ran off the main thread when the import was started from another thread, and so did the save;
  - a failed import leaked the shards it had produced; those implementing `IDisposable` are now disposed, also when the save fails;
  - a null or empty slot passed together with `Overwrite` was only rejected after the whole conversion had run.
- The `Tools/Saesentsessis/Persistence` toggles took a scripting define that merely ends with a package keyword (`MY_ENABLE_PERSISTENCE_INTEGRITY_CHECKS`) for the keyword itself: the menu showed the check as enabled, and turning it off cut the tail off the other define.

### Documentation

- **Corrected:** the `ISaveLayout` and `IManagedSaveLayout` API docs still described the payload copy that 0.6.0 removed, and said an incremental layout receives only dirty shards. It receives dirty shards plus the clean ones it does not report through `IIncrementalSaveLayout`.
- The repository README's link to `docs/performance-assesment.md` pointed outside the repository.

## [0.6.0] - 2026-08-03

A pipeline pass that removes every payload copy the package was making for its own convenience.
Per-configuration figures are in [performance-assesment.md](../../../docs/performance-assesment.md).
All integrations and samples are now verified by a test coverage.

### Changed

- **BREAKING (custom pipelines only):** `ISaveLayout` gained `HeaderReservation(in SaveEnvelope, int)` and `BlobReservation` — a layout declares the space it needs *in front of* the shard data, and shards are then serialized straight into their final position. Both are default interface implementations returning 0, so **implementing `ISaveLayout` is unaffected**. What breaks is *calling* `SingleFileSaveLayout.WriteAsync` / `MultiFileSaveLayout.WriteAsync` with your own buffer: they now expect the reservations present, and blob offsets in `ranges` are absolute within that buffer, so they include the header. Going through `SaveManager` needs no change.
- **No layout copies the payload any more.** Single-file fills the reserved head of the arena it was given and hands storage that same memory — the arena *is* the file; multi-file writes each blob's hash into the eight reserved bytes ahead of it. The envelope-before-payload ordering never forced a copy, only an exact envelope size, which `ExactEncodedSize` now supplies.
- `NewtonsoftJsonSerializer` emits UTF-8 straight into the arena through an internal `TextWriter` adapter instead of building a string per shard. Output is byte-identical; it goes from the package's most allocation-hungry serializer to level with the buffer-native ones.
- `UnityJsonSerializer` reserves the exact UTF-8 length instead of the three-bytes-per-UTF-16-char worst case, which used to overrun the pre-sized arena on the last shard of every save and force a payload-sized copy. `JsonUtility` still returns a `string`, so a UTF-16 copy per shard is inherent to that backend.
- `CloudSaveStorage` uploads through Cloud Save's `SaveAsync(string, Stream)` over the buffer's own memory instead of `ToArray()`. Requires Cloud Save **3.0** or newer, which is when that overload appeared.
- `SaveManager` keeps one blob-range array per slot and reuses it, instead of allocating one per save. Released on `DeleteAsync` and `Dispose`.

### Added

- **WebGL saves now persist.** Emscripten's filesystem is in RAM and Unity only mirrors it to IndexedDB on a quit event browsers do not reliably deliver, so closing a tab discarded anything unflushed. A bundled `.jslib` now syncs after every write and delete and populates before the first read, so a completed `WriteAsync` means durable rather than resident. Nothing to configure — `FileStorage` uses it automatically.
  - **Pin the root to survive a redeploy.** `Application.persistentDataPath` is `/idbfs/<md5 of the page's directory URL>`, so every new URL — itch.io and most CI deploys, on each upload — yields a different directory and orphans existing saves. Pass `FileStorage` a fixed root under `/idbfs/` and the package mounts that path itself. A root that is neither `persistentDataPath` nor under `/idbfs/` is memory-only and warns once.
- `PersistenceTask.RunOnThreadPool` runs inline on WebGL. The platform is single-threaded, so `Task.Run` / `UniTask.RunOnThreadPool` do not fail there — they queue work until the main thread next yields, completing storage calls an unpredictable number of frames late.
- `EnvelopeCodec.ExactEncodedSize(in SaveEnvelope)` — the exact byte count `Write` appends, for callers laying data out immediately after the envelope. `MaxEncodedSize` remains the cheap ceiling for pre-sizing a growable buffer.
- Contract test suites for the optional backends, behind `PERSISTENCE_HAS_MESSAGEPACK`, `PERSISTENCE_HAS_MEMORYPACK`, `PERSISTENCE_HAS_PROTOBUF`, `PERSISTENCE_HAS_SYSTEMTEXTJSON`, `PERSISTENCE_HAS_LZ4` and `PERSISTENCE_HAS_ZSTD`. `SerializerContractTests` and `StorageTransformContractTests` (plus `CompressionTransformContractTests`) state what the pipeline requires of any `ISerializer` / `IStorageTransform` — chiefly that both append to the writer rather than assume they own it, carry no state between calls, and survive payloads larger than one reservation. Every shipped and sample implementation now runs against them; the four sample bugs below are what they found.

### Fixed

- **`TransformLimits.ZstdMaxRatio` rejected saves zstd legitimately produces.** It was 1024, described as a ceiling real data would never approach; measured, an ordinary repeating pattern reaches 4519:1 and 32 MB of zeroes 32202:1. Because the bound is only checked on read, a compressible save was written successfully and then refused at load — data loss, not a guard. Now **32768**, the format's real maximum (a 4-byte RLE block describing a full 128 KiB block), derived like `DeflateMaxRatio` and `LZ4MaxRatio`. Decompression bombs are still rejected: the claim stays bounded by the bytes actually supplied.
- **The Zstd sample leaked `ZstdSharp.ZstdException` out of `Reverse`** instead of `SaveCorruptedException`, so a caller catching the package's corruption signal could not handle a truncated or mis-sized frame.
- **The System.Text.Json sample threw on every shard it serialized.** Its resolver modifier — which opts private `[SerializeField]` fields into the contract, mirroring Unity's rule — ran for every type the resolver touched. Types owned by a converter report `JsonTypeInfoKind.None` and have no property list, and `SerializableGuid` is one *and* carries two `[SerializeField]` ulongs, so the first id serialized threw `InvalidOperationException`. The modifier now skips anything that is not `JsonTypeInfoKind.Object`.
- **The protobuf-net sample could not read back what it wrote.** `Deserialize` used the argument order of the `ReadOnlyMemory` overload against the type-first one, so the shard type arrived as the *value* and the type as `null`; protobuf-net inferred a contract for `System.RuntimeType` and threw on every load. It now uses the span overload, which also drops a `ToArray()` copy. `Serialize` no longer wraps its call in an unused `ProtoWriter.State`.
- `TransformStorage`'s constructor releases the chain it was handed when it rejects it. It owns the transforms and the inner storage, but a throwing constructor never produces the object that would dispose them — and `new TransformStorage(inner, new XorTransform(key), null)` leaves the caller no reference to release.

### Documentation

- `docs/performance-assesment.md` — allocation and memory-traffic accounting per serializer, layout and storage combination, with theoretical minima, derived from the source rather than profiled.
- README (both copies) gains a **Performance** section summarizing which pipeline configurations cost what.

## [0.5.0] - 2026-07-31

### Changed

- **BREAKING:** an `IStorageTransform` instance now belongs to exactly one `TransformStorage`, which disposes it. Sharing one between chains is no longer supported — transforms carry per-operation scratch state (the cipher's IV and arena, the decorator's ping-pong buffers), so two storages driving one instance interleave through it. Build a fresh transform per storage. Callers who disposed their own transforms should stop.
- **BREAKING:** `ISaveTransform` renamed to `IStorageTransform`. The old name described the wrong unit of work: a transform runs once **per storage key**, not per save, so a `MultiFileSaveLayout` save of N shards invokes it N+1 times on individual shard blobs. Migration is one line per implementation; both method signatures are unchanged. Its docs are corrected to match, including that the contract is reversibility rather than purity — `Apply` may be non-deterministic, so an encrypting transform can emit a fresh IV per call.
- **BREAKING:** `SaveManager.DeleteAsync` is now `async`. Cache eviction and the pipeline delete have to sit in one gated section, or a concurrent save repopulates the cache for a slot being deleted. Unchanged for `await`ing callers.
- **BREAKING:** `SaveEnvelope.Create` and the envelope's count/timestamp setters are `internal`. They hand out pooled arrays behind a `[Conditional]` bounds assert — defensible for our own code, not for a public API.
- `MultiFileSaveLayout` deletes the shard files a membership change orphans, instead of leaving them until the slot is deleted. It remembers the membership last seen on disk — from a read *or* a write, so load/remove/save is self-cleaning — and sweeps **after** the envelope is committed, since leaking a file is recoverable and dangling a committed envelope over a deleted shard is not. An unchanged membership rents nothing.
- Concurrency is now governed by **two locks at two scopes**, where 0.4.0 had none. `SlotGate` (per `SaveManager`, keyed by slot) makes one-operation-per-slot an enforced contract and guards that manager's envelope cache. `StorageGate` (static, keyed by resolved absolute path) guards the filesystem, which is process-global: two `FileStorage` instances over one directory name the same files, and a lock held on either could never see the other — so they meet on resource identity instead. Reads take it as well as writes, since a read overlapping the tmp/bak rename can have the file move out from under the handle. Keys compare case-insensitively everywhere.
  - `SlotGate` compiles to nothing without `ENABLE_PERSISTENCE_SAFE_CONCURRENCY`, degrading to a `[Conditional]` overlap detector under `ENABLE_PERSISTENCE_INTEGRITY_CHECKS`. `StorageGate` also compiles in whenever `UNITY_EDITOR` is defined, because the Save Viewer can refresh mid-save. Two *processes* over one directory remain out of scope.
- `PlayerPrefsStorage` flushes after every write by default (`Options.FlushOnWrite`). Unity's opportunistic flush could otherwise drop a save the caller was told had succeeded; `PlayerPrefs.Save()` is a synchronous main-thread write of the whole blob, so it is opt-out.
- `ShardStore` logs an error when Unity deserialization produces two shards sharing an identifier — an Inspector-duplicated element, the only route past the duplicate rejection in `Add`. It logs rather than throws because an exception out of `OnAfterDeserialize` cannot be caught by the caller and takes the Inspector with it.

### Added

- **Save-slot listing** — `IListableStorage` reports which keys a storage holds (`StorageKeyInfo`: key, size, last-modified ticks), `ISlotKeyMapper` maps a key back to its slot, and `SaveSlotBrowser` composes the two into `SaveSlotInfo` per slot plus an on-demand `SaveSlotHeader`. Enough for an in-game "load game" screen. Implemented by `FileStorage` and `CloudSaveStorage`, forwarded by `TransformStorage`, and by `PlayerPrefsStorage` on some platforms (below).
  - An **optional capability**, detected with `storage is IListableStorage` — folding it into `IStorage` would have broken every existing implementation. Both layouts implement `ISlotKeyMapper`.
  - **Two-phase on purpose:** `PopulateAsync` reads nothing, while `ReadHeaderAsync` costs a full read of the slot — a folder of two hundred saves would otherwise read two hundred files to draw one screen. Header decoding needs no layout, since every layout writes the envelope at offset 0 of the slot key, and a transform chain reverses on the way.
  - **Nothing but cancellation escapes `ReadHeaderAsync`**: corruption, I/O failure and a rejected payload all report through `SaveSlotStatus`, including the new `Unreadable` (bytes that never arrived, as against `Corrupted` — arrived and did not decode). Timestamps are total, so a hostile tick count reads as "no timestamp" (`HasTimestamp` false) rather than throwing out of a save list.
- **Save Viewer window** (`Tools/Saesentsessis/Persistence/Save Viewer`) — lists a storage's slots with size, key count and last-modified, and decodes the selected slot's envelope header. A thin shell over `SaveSlotBrowser`, so everything it shows is available at runtime. Storage and layout are picked as descriptors on the window itself, so several windows can each point at a different backend, and the configuration survives domain reloads and restarts.
- **`PlayerPrefsStorage` can list its slots** on Windows (player and editor), macOS, Linux and Android. Unity exposes no key enumeration, so each platform reads the store Unity itself writes to: the registry under `HKCU\Software\…`, the `NSUserDefaults` binary plist, `~/.config/unity3d/…/prefs`, and `SharedPreferences` named `<package>.v2.playerprefs`. Values still go through `PlayerPrefs`.
  - **A non-empty postfix is required**, and listing without one throws: PlayerPrefs is a shared namespace, so with no postfix every unrelated setting would come back as a save slot.
  - **Sizes and timestamps report 0.** Measuring a size means reading every save's full payload to draw a list, and no prefs store records a per-key modification time.
  - **Not supported:** iOS/tvOS, WebGL and consoles, which throw `NotSupportedException` naming the platform. Use `FileStorage` there — on consoles that is the right backend regardless, since certification wants explicit save-data mount and commit.
- **Sample: Android PlayerPrefs Reader** — a Java helper (no `.aar`, no dependency, no manifest entry) that `PlayerPrefsStorage` **requires** to list slots on Android. It applies the postfix filter on the Java side of JNI, so only matching keys cross: one managed string per *match* rather than per stored key. There is deliberately no managed fallback, and the missing-plugin error notes the APK must be rebuilt after importing.
- **Configuration descriptors** (`Saesentsessis.Persistence.Configuration`) — a serializable, inspector-editable recipe for a backend. `IStorageDescriptor`, `ITransformDescriptor` and `ISaveLayoutDescriptor` each expose a single `Create()`, implemented for both layouts, `FileStorage`, `PlayerPrefsStorage`, `TransformStorage`, `XorTransform` and `AesCbcHmacTransform`. A storage is a live resource — caches, gates, `IDisposable`, a constructor that touches main-thread Unity APIs — so what serializes is the recipe, not the object. `TransformStorageDescriptor` nests, so a whole `TransformStorage(FileStorage, Deflate, Aes)` chain is assembled through `[SerializeReference]` fields; `Create()` returns a fresh instance the caller owns, and disposing it releases the chain.
  - `AesCbcHmacTransformDescriptor` takes a **path to a key file**, not key bytes: a key typed into an inspector field lands in the asset and in whatever that asset is committed to. The file is read only when the transform is built, and the bytes are zeroed once subkeys are derived.
- **Storage transforms** — `TransformStorage` decorates any backend with a reversible chain:
  - `DeflateTransform` — compression over `System.IO.Compression`, no third-party dependency, and no intermediate buffer in either direction.
  - `AesCbcHmacTransform` — AES-256-CBC with an HMAC-SHA256 tag in encrypt-then-MAC order, framed `[IV:16][ciphertext][HMAC:32]`. The tag covers `IV || ciphertext` and is verified in constant time *before* anything is decrypted; a mismatch throws `SaveCorruptedException`. Independent cipher and MAC subkeys from one master key, plus a PBKDF2 passphrase overload. `AesGcm` was rejected: it compiles everywhere but throws `PlatformNotSupportedException` at runtime on iOS, tvOS and WebGL.
  - `XorTransform` — dependency-free byte masking. Its own inverse; obfuscation only, no security value.
  - All compression transforms share a `[originalLength:4 LE][compressed]` framing, and check the declared length against the public `TransformLimits` before reserving anything.
- Two samples, each with its own asmdef and install README: **LZ4 Compression Transform** (fast, modest ratio) and **Zstandard Compression Transform** (better ratio, slower). Both pure managed C#, so neither ships native binaries.
- `IIncrementalSaveLayout` — an optional layout capability reporting which shard blobs it already holds for a slot, so `SaveManager` can write a clean shard whose blob is missing. Implemented by `MultiFileSaveLayout`. A layout that does not implement it is assumed to hold nothing: safe, but it writes every shard on every save, which is announced once per layout in the editor and development builds.
- `PooledArrayBufferWriter` takes an opt-in `clearOnRelease`, zeroing the backing array before it returns to the pool — on **growth** as well as dispose, since growth is where an array escapes mid-lifetime. `AesCbcHmacTransform` sets it, so decrypted save data never reaches the next renter.
- `PlayerPrefsStorage` enforces per-platform value budgets against the base64 string it actually stores. **tvOS** (Apple warns at 512 KB, terminates at 1 MB) and **iOS** (13+ rejects ≥ 4 MiB) are real ceilings, so a write past them throws `IOException` before PlayerPrefs is called. Everywhere else has no documented ceiling, so Unity's 2 KB recommendation is logged once per key under `ENABLE_PERSISTENCE_INTEGRITY_CHECKS` and never throws. Note the Apple limits cover the whole defaults store, so passing is necessary rather than sufficient.
- `CloudSaveStorage` checks the two Cloud Save quotas a single call can see: a payload over 1 GiB and a key over the 255-character filename limit are both rejected before the upload spends the player's bandwidth. The per-player totals (1 GiB overall, **200 files**) need a round trip, so UGS reports those.

### Fixed

- **CRITICAL:** an incremental save could commit an envelope referencing shard files that were never written, producing a save that failed to load. Only dirty shards were serialized, on the assumption that the layout still held the rest — which the layout was never asked to confirm. **Loading one slot and saving it into another** hit this in 0.4.0: loading clears every dirty flag, so the destination received an envelope with no blobs at all. Capture now asks the layout what it holds (`IIncrementalSaveLayout`) and writes any shard it cannot account for. An unchanged shard set is still settled by one ordered pass, so the steady state is unaffected.
- **CRITICAL:** `FileStorage` did not confine a storage key to the save root. `Path.Combine` returns its second argument verbatim when rooted, so a key like `C:\Windows\evil` simply *became* the path being read or written, and because `Path.Combine` does not normalize, `a/../../evil` survived intact. The `../` rejection that existed was `[Conditional("ENABLE_PERSISTENCE_INTEGRITY_CHECKS")]`, so it compiled away in any build without that define — including CI and most release configurations. Confinement is now decided on `Path.GetFullPath` of the combined path, compared ordinally against a root ending in a separator, and is **never** conditional.
- Both layouts sized their envelope buffer with a flat allowance and reallocated past it. Records are 20 bytes each, so `SingleFileSaveLayout`'s 1 KB ran out at roughly **47 shards** — at the worst moment, since the payload is reserved last, doubling a payload-sized arena with the old one still alive. `MultiFileSaveLayout` had the same flaw in the scratch it reuses for the envelope. Both now reserve exactly, via the new `EnvelopeCodec.MaxEncodedSize`.
- `StorageReadResult.Found` is derived from `Data.IsCreated` rather than stored separately. A zero-length payload used to report `Found == true` beside an uncreated `NativeArray`, which throws under `ENABLE_UNITY_COLLECTIONS_CHECKS` as soon as a caller honors the documented "you own it, dispose it" contract.
- `SaveManager`'s null/empty slot check is no longer `[Conditional]`. Validating caller input on a public entry point is not an assert about our own data: with the define off, a null slot failed deep in a backend with a message that said nothing about the real mistake.
- `SaveManager.Dispose` returns its cached envelopes' pooled arrays to the pool; it previously cleared the cache and dropped them.
- `FileStorage.ExistsAsync` and `DeleteAsync` performed their filesystem calls synchronously despite returning a task. Both now go through the thread pool.
- `PlayerPrefsStorage.Dispose` threw a `NullReferenceException` in the default configuration: the key cache is only allocated when a postfix is set.

### Documentation

- **Corrected:** single-file packing was described as "a straight concatenation with no re-copy". `SingleFileSaveLayout` copies the whole payload once, into a second arena as large as itself, so peak unmanaged memory during a save is about twice the payload. That is structural — the envelope must precede the payload and its size is unknown until serialization ends, while `IStorage.WriteAsync` takes one contiguous array — and it buys the atomic whole-slot write. `MultiFileSaveLayout` moves the same bytes but never holds more than one blob. Both READMEs now compare them directly, and "two allocations per save" is qualified as the pipeline's two, with the layout's buffer named separately.
- **Corrected:** the README no longer claims the two safety defines gate path confinement or caller-input validation.
- Both READMEs gain a **Contributing** section, plus new sections on compression/encryption, configuring a backend from the Inspector, choosing a storage backend per platform, listing PlayerPrefs slots, and the Cloud Save quotas — including that the **200-file per-player cap argues against `MultiFileSaveLayout` in the cloud**, since a slot of N shards costs N+1 of the 200.


## [0.4.0] - 2026-07-28

### Changed

- **BREAKING:** envelope format **v4**. The header is now a fixed 32-byte block — `[Checksum:8][FormatVersion:4][Magic:4][TimestampUtc:8][TypeCount:4][RecordCount:4]` — followed by the type table and the record block. Only the checksum sits outside the hashed region, so the version and the magic are now covered by it; every field lands on its natural alignment; and both counts precede all variable-length data.
- **BREAKING:** format **v3 is no longer readable**. Saves written by 0.3.x are refused with `SaveCorruptedExceptionReason.UnsupportedVersion` and cannot be upgraded — delete or re-generate them. v3 placed the version *outside* the checksummed region (so it could be altered undetected) and split `TypeCount` from `RecordCount` across the variable-length type table (so neither the body size nor the record offset was knowable up front). Both were corrected by a clean break rather than a compatibility shim; `SaveEnvelopeV3` is deleted.
- **BREAKING:** the envelope format is now explicitly **little-endian only**. The header and the record block are transferred as raw struct memory, so their in-memory layout is the wire layout. Every Unity target is little-endian; a big-endian host now throws `PlatformNotSupportedException` instead of silently writing unreadable files. Variable-length fields still go through `BinaryPrimitives`.
- The record block is written and read as a single memcpy instead of field-by-field, and the header as one 32-byte store. `ShardRecord` is pinned to a 20-byte wire stride via `Pack = 4` rather than an undersized explicit `Size`, which no runtime is obliged to honor — a Mono/IL2CPP disagreement there would have made editor-written saves unreadable in a player build.
- `SaveEnvelope.Types`/`Records` now slice to the logical counts, so a pooled backing array's tail can no longer leak into a save or to a consumer.
- Wire types (`SaveEnvelopeHeader`, `SaveEnvelopeHeaderExtensions`) are `internal`: they are format details, not API.

### Added

- A `"SHRD"` magic tag in the header, validated before the version, so data that was never a Data Shards save is reported as `SaveCorruptedExceptionReason.InvalidMagic` rather than as a corrupt or unsupported save. It is also readable as ASCII in a hex dump.
- `SaveCorruptedExceptionReason.InvalidMagic`.
- An up-front plausibility check: because both counts now precede the body, the decoder rejects counts larger than the remaining bytes could possibly describe *before* allocating any array — a hostile count in a few dozen bytes of input can no longer drive a multi-megabyte allocation.
- `[Conditional("ENABLE_PERSISTENCE_INTEGRITY_CHECKS")]` guards on `SaveEnvelope.Create`, rejecting a logical count larger than its backing array (which would otherwise publish adjacent pool memory into the file).
- Codec tests: wire-layout size assertions (guarding IL2CPP divergence), magic emission and rejection, foreign-buffer rejection, unsupported-version rejection, hostile-count rejection, empty-envelope round-trip, and per-offset truncation fuzzing.

### Removed

- `SaveEnvelopeV3` and the v3 read path, along with the now-unused `ReadLong`/`ReadULong` decoders.
- The dead `TimestampUtc` write in the header factory — the pipeline stamps it at write time, which is the only correct moment given envelopes are cached and reused across saves.

## [0.3.1] - 2026-07-25

### Added

- Toggleable integrity safety checks inside pipeline. All optional validation may be disabled by toggling `Tools/Saesentsessis/Persistence/Integrity Checks` menu item.
- Toggleable safe concurrency checks inside pipeline. All safe concurrency may be disabled by toggling `Tools/Saesentsessis/Persistence/Safe Concurrency` menu item.
- `FileStorage` now validates rootDirectory, fileExtension and keys, so they don't point out of the root directory (a key containing `../` is rejected). Gated under `ENABLE_PERSISTENCE_INTEGRITY_CHECKS`.
- `IStorage`, `ISaveLayout`, `IManagedSaveLayout`, `StorageReadResult`, `ShardStore` and `SaveManager` now implement `IDisposable`, so a whole pipeline can be released deterministically.
- `SaveManager` now rejects a null or empty `slot` up front on `SaveAsync`/`LoadAsync`/`ExistsAsync`/`DeleteAsync`, instead of failing deep inside a storage backend.
- `SaveManager` now detects a record/blob-range id mismatch on load and throws `SaveCorruptedException` (`CorruptedLayout`) rather than deserializing a shard against the wrong blob.
- `SaveCorruptedException` carries a `SaveCorruptedExceptionReason` enum describing why the save was rejected (checksum mismatch, unsupported version, truncation, count overflow, missing/too-large file, corrupted layout, …).

### Fixed

- **CRITICAL:** `SerializedTypeHelper.Resolve` was able to pass **any arbitrary type** when shards were deserialized, potentially causing **severe damage** to the application. Now instantiation is hard bounded to be derived from `IDataShard`.

### Changed

- `SerializedTypeHelper.Resolve` no longer mutates strings when hitting a new type not present inside the cache. All string data mutation is now sitting inside `SerializedType.ToString` method. No extra allocations was required.
- `UnsafeStringUtils` is now an internal class, because CLR does not allow string mutation by design. You should avoid its usage and move to a safer alternative as `string.Create()`.
- **BREAKING (custom layouts):** `SaveEnvelope` now exposes `Types` and `Records` as `ReadOnlySpan<>` properties over private backing arrays, built through the new `SaveEnvelope.Create` factory, rather than as public mutable array fields. Code that reads `envelope.Types` / `envelope.Records` is unaffected; code that assigned those fields directly must use `Create`.

## [0.3.0] - 2026-07-23

### Added

- `TypedShardMigration<TOld, TNew>` — a typed migration tier that lets authors convert in plain C# (`protected abstract TNew Convert(TOld old)`) instead of reshaping raw serialized bytes. It is an adapter over `IShardMigration`, so the migration chain and `MigrationRegistry` are unchanged. The active serializer is bound automatically when the registry reaches a `SaveManager`, via the new `ISerializerAware` interface.
- `SaveManagerBuilder` and `MigrationRegistryBuilder` — fluent construction. `SaveManagerBuilder` accepts either a ready `MigrationRegistry` or a `MigrationRegistryBuilder` and selects the matching `ISaveLayout` / `IManagedSaveLayout` overload. `MigrationRegistry` also gained a bulk `IReadOnlyList<IShardMigration>` constructor.
- README "Typed migrations" and "Building a SaveManager" subsections documenting the above.
- `Saesentsessis.Persistence.Import` — a one-shot pipeline for adopting existing **non-shard** saves, separate from `MigrationRegistry` (foreign data has no envelope or checksum, so it cannot enter the load-time migration chain). `IShardImporter<TLegacy>` maps a caller-loaded legacy object onto shards; `ShardImportPipeline` / `ShardImportPipelineBuilder` schedule every `SupportsBackgroundImport` importer onto the thread pool first and run the main-thread importers concurrently with them, joining both groups before committing a single save. Skips by default when the slot already holds a save (`ImportOptions.Overwrite` opts into re-import). The legacy source is never read, moved or deleted.
- Importers and payloads are registered independently — `AddImporter<TLegacy>` / `AddData<TLegacy>` / `AddDataRange<TLegacy>` — and paired by legacy type at `Build()`. Several importers may share one legacy type; a payload type with no importer throws (naming every unmatched type), while an importer with no payloads only logs a warning. All generic construction happens at the statically-typed registration site, so the builder never reflects over types and stays IL2CPP/AOT-safe.
- Payloads of the same legacy type are batched into a single step, so a background import of N records costs one scheduled task and one pooled buffer instead of N. Duplicate ids are attributed to the exact importer and payload index.
- `PersistenceTask.WhenAll` — backend-agnostic join primitive used by the import pipeline.
- README "Importing Existing (Non-Shard) Saves" section documenting the above.

### Changed

- **BREAKING:** every namespace moved from `Persistence.*` to `Saesentsessis.Persistence.*`, matching the assembly definition names. Consumers must update their `using` directives (`using Persistence;` → `using Saesentsessis.Persistence;`, and likewise for `.Core`, `.Layout`, `.Storage`, `.Serialization`, `.Buffers`, `.Threading`, `.Import`). The `Samples~` serializers moved with it (`Saesentsessis.Persistence.Serialization.MemoryPack` and friends). No type names or behaviour changed.

## [0.2.1] - 2026-07-23

### Fixed

- `SerializableGuidExtensions.Compute` aliased the input as a `NativeArray<char>`; `char` is not a valid element type there, so the deterministic-id helper could not hash a key correctly. It now aliases the same memory as `ushort`, and the `string` overload delegates to the span overload instead of duplicating the logic.

## [0.2.0] - 2026-07-23

### Added

- Wrapped all of the `UniTask` calls inside a preprocessor directive with fallback to `System.Threading.Tasks`. `SaveManager.SaveAsync`/`LoadAsync` return `UniTask` or `Task` accordingly. Without UniTask, main-thread affinity is provided by a PlayerLoop-driven dispatcher.
- Backend-agnostic async pipeline surface support. If `UniTask` is installed, the package auto-detects it (`PERSISTENCE_HAS_UNITASK` added as an asmdef version-define on Runtime/CloudSave/Tests).
- A section inside [README.md - Async Backend (UniTask optional)](README.md#async-backend-unitask-optional) describing new behavior in more details.

### Removed

- Hard dependency on `com.cysharp.unitask` package from `package.json`. Dropped unused `UniTask` references from Newtonsoft asmdef. Non-destructive.

## [0.1.0] - 2026-07-17

### Added

- Initial preview release of Unity Data Shards.
- **Core abstractions** (`Persistence.Core`):
  - `IDataShard` — atomic unit of save data with a stable `SerializableGuid` identity and optional `IsDirty` / `ClearDirty()` tracking.
  - `ISerializer` — object ⇄ bytes over `IBufferWriter<byte>` / `ReadOnlySpan<byte>`; `SupportsBackgroundSerialization` flag opts serialization onto the thread pool.
  - `ISaveLayout` / `IManagedSaveLayout` — blob organization on storage (arena payload + `ShardBlobRange` index); `RequiresFullSnapshot` gates incremental saves.
  - `IStorage` / `IManagedStorage` — async key-value byte storage with `TryReadAsync` (missing keys report `Found == false`, no exception) and zero-copy `WriteAsync` (caller guarantees buffer lifetime until completion).
  - `ISaveTransform` — reversible byte transform (compression, encryption) chained at the storage boundary.
  - `IShardMigration` — blob-level schema migration step keyed by the *stored type name*, so legacy CLR types may be deleted; emits into a concrete destination `Type`.
  - `SerializableGuid` — blittable, Unity-serializable 128-bit identity with Burst-friendly equality and `Guid` interop.
  - `ShardSchemaAttribute` / `ShardSchemaHelper` — per-type schema versioning with a thread-safe cache.
  - `SaveCorruptedException` — thrown on checksum mismatch, truncation, or structurally impossible values.
- **Pipeline** (`Persistence`):
  - `SaveManager` — dirty-set snapshot into `NativeBitArray` before any await, per-slot envelope cache invalidated by the `ShardStore` generation counter (weakly referenced, evicted on `DeleteAsync`), background serialization with exception-safe main-thread affinity restore, per-slot arena size hints.
  - `ShardStore` — flat, GUID-indexed `IReadOnlyList<IDataShard>` with O(1) lookup, swap-back removal, membership `Generation` counter, and duplicate-id rejection in the copy constructor.
  - `MigrationRegistry` — chains blob migrations through pooled ping-pong buffers; validates broken chains, version overshoot, and cycles (64-step cap).
- **Arena buffer writers** (`Persistence.Buffers`):
  - `NativeListBufferWriter` — `IBufferWriter<byte>` over `NativeList<byte>` with a reusable `MemoryManager<byte>` bridge for `GetMemory` consumers.
  - `PooledArrayBufferWriter` — `ArrayPool<byte>`-backed managed counterpart.
- **Layout** (`Persistence.Layout`):
  - Envelope binary format **v3**: little-endian via `BinaryPrimitives`, deduplicated type table, fully bounds-checked decoding with sanity-capped counts.
  - `EnvelopeCodec` — single-pass writer (no size pre-measuring), xxHash3-64 checksum helpers (`ComputeChecksum` / `PatchChecksum` / `ValidateChecksum`) covering everything past the 12-byte prefix.
  - `SingleFileSaveLayout` — envelope + ranges + payload gather-written into one checksummed storage key per slot (atomic snapshot).
  - `MultiFileSaveLayout` — incremental layout: one envelope file per slot plus one file per shard (`slot/<guid-hex>`), each framed with an 8-byte xxHash3-64 prefix; only dirty shards' files are rewritten, the envelope is written last as the commit point.
  - `ShardBlobRange`, `SaveEnvelope`, `ShardRecord`, `SerializedType`, `SaveLayoutResult` / `ManagedSaveLayoutResult`.
- **Storage** (`Persistence.Storage`):
  - `FileStorage` — crash-safe atomic writes (tmp/bak dance with stale-backup recovery), reads via `AsyncReadManager` directly into unmanaged memory, per-key path cache, 2 GB file-size guard.
  - `PlayerPrefsStorage` — single-allocation base64 round-trip (exact decoded length from padding, `string.Create` + `Convert.TryToBase64Chars` encode).
  - `TransformStorage` — `IStorage` decorator applying an `ISaveTransform` chain through reused ping-pong arenas.
- **Serialization** (`Persistence.Serialization`):
  - `UnityJsonSerializer` — `JsonUtility`-backed serializer with single-pass UTF-8 encoding; background-capable for plain data types.
  - `SerializableGuid.TryFormatHex(Span<char>)` and `TryParse(ReadOnlySpan<char>)` — allocation-free hex format/parse used by the serializer integrations.
- **Serializer integrations** (optional, none a hard dependency):
  - `NewtonsoftJsonSerializer` — in-runtime, gated on `com.unity.nuget.newtonsoft-json` via asmdef version defines; full `JsonSerializerSettings` contract control, hex-string GUIDs.
  - Samples (`Samples~`, imported from Package Manager): **System.Text.Json** (`Utf8JsonWriter` buffer-native, stack-formatted hex GUIDs), **MessagePack** (raw 16-byte GUIDs; `mpc` resolvers required for IL2CPP), **MemoryPack** (buffer-native both ways, raw unmanaged GUIDs; shards must be `[MemoryPackable] partial`), **protobuf-net** (auto public-member mapping, fixed64 GUID surrogate). Each ships its own asmdef + install README.
- **Cloud storage** (optional, `Persistence.Storage.CloudSave`):
  - `CloudSaveStorage` — `IStorage` over the UGS Cloud Save Files API, gated on `com.unity.services.cloudsave`. Caller-initialized (no auth handling; guards against a signed-out player); remaps `/` in keys to a reserved character so `MultiFileSaveLayout` works on the cloud.
- **Editor**: `SerializableGuid` property drawer with regenerate and copy-to-clipboard buttons.
- **Tests**: round-trips (0–1000 shards, both storage backends), incremental-save dirty accounting, envelope cache reuse/invalidation, background-serialization round-trip, blob migration with type rename, broken/cyclic chain detection, codec truncation fuzzing at every byte offset, whole-file bit-flip checksum sweep, `FileStorage` crash-recovery scenarios.
- Dependencies: `com.cysharp.unitask` 2.3.3, `com.unity.collections` 2.1.4, `com.unity.burst` 1.8.0; Unity 2022.3+.

[0.6.0]: https://github.com/Saesentsessis/Unity-Data-Shards/compare/0.5.0...0.6.0
[0.5.0]: https://github.com/Saesentsessis/Unity-Data-Shards/compare/0.4.0...0.5.0
[0.4.0]: https://github.com/Saesentsessis/Unity-Data-Shards/compare/0.3.1...0.4.0
[0.3.1]: https://github.com/Saesentsessis/Unity-Data-Shards/compare/0.3.0...0.3.1
[0.3.0]: https://github.com/Saesentsessis/Unity-Data-Shards/compare/0.2.1...0.3.0
[0.2.1]: https://github.com/Saesentsessis/Unity-Data-Shards/compare/0.2.0...0.2.1
[0.2.0]: https://github.com/Saesentsessis/Unity-Data-Shards/compare/0.1.0...0.2.0
[0.1.0]: https://github.com/Saesentsessis/Unity-Data-Shards/releases/tag/0.1.0
