# Backlog

Known issues and ideas not scheduled for a release yet. Newest first.

## Issues

### Native file operations on iOS (deferred by the user 2026-12-26, maybe 0.8.1)

- **State:** `ShimFileOperations` with `PersistenceFileIO.c` compiles for iOS and passes on WebGL and, as a .NET program, on a
  Mac. It has never run on an iPhone, so iOS players use `System.IO` unless `PERSISTENCE_NATIVE_IOS_FILES` is defined.
- **To do:** run the test app from the private checks repository (`ios.yml`) on an iPhone. It passes when the screen says
  "All test(s) succeeded" and "file operations: ShimFileOperations". Then remove the define from `PlatformFileOperations`, `FileStorage.md`
  and mention it in the CHANGELOG. Waiting for a working cable.

### Style pass over the older package code (deferred by the user 2026-12-12)

- **Done:** the code written for 0.8.0's immediate saves, leftovers and native file operations follows
  `~/.claude/docs/csharp-unity-code-style.md` (2026-12-12).
- **Open:** the rest of the package: `var` where the type isn't obvious (scalars, `out var`, method results),
  lines past 120 columns (async test signatures across the whole suite), two-part test names instead of
  `Subject_Condition_Expectation`, member order in older files (`SaveManager` has methods after its nested types).
- **Decided (2026-12-26):** the two layout write calls new in 0.8.0 take a `LayoutWrite` struct; `ISaveLayout.WriteAsync`
  keeps its parameters (released API, custom layouts implement it).
- **Recommended, the user hasn't said otherwise:** `Populate` keeps throwing `NotSupportedException` when a storage
  can't list (the released `PopulateAsync` does); `StorageBusyException` stays (a Try/bool result would need a third
  outcome on every synchronous storage call).

### Struct shards without boxing (raised by the user 2026-12-09; to think through, no design yet)

- **Now:** only classes can be shards. `IDataShard` says implementations must be reference types and `ShardStore`
  rejects value types (`ShardStore.cs`, `IsValueType`). The whole path is typed for objects: the store holds
  `IDataShard` references, `ISerializer` takes `Serialize(object value, Type type, ...)` and returns `object` from
  `Deserialize`, and `ClearDirty()` mutates the shard in place. A struct passed through any of these would be boxed,
  and a boxed copy's dirty flag or loaded data never reaches the original.
- **Goal:** save and load structs with no boxing and no other per-shard overhead (no extra allocation, copy or
  virtual call per shard beyond what a class shard pays), while each keeps its `SerializableGuid` and stays
  addressable by it like a class shard.
- **Questions to answer:** where struct shards live (a typed container per struct type, e.g. a native or managed
  array of `T` plus a GUID index, registered in or beside `ShardStore`); how the serializer reaches them without
  `object` (a generic `Serialize<T>(in T, IBufferWriter<byte>)` path, with an `unmanaged` fast path that writes the
  struct's memory straight into the arena); how dirty tracking works without mutating a copy (a dirty bit per
  element in the container rather than on the struct); how load hands data back (written into the container, not
  returned as `object`); what migrations and the import pipeline see; how `IsDirty` / `ClearDirty()` and the type
  table's stored type name map onto a struct; and how the arena's per-shard path (`ShardBlobRange`, capture rule)
  treats a container of N structs: as N shards, or as one blob.
- **Constraints:** IL2CPP/AOT (generic paths must be emitted at compile time, no reflection over `T`); envelope and
  layout formats may change freely before 1.0; class shards must keep working unchanged.

### Statics under the 6000.5 lifecycle rules (reviewed 2026-12-08; `StorageGate` done, the rest open)

- **Now:** only `StorageGate` carries a statics-cleanup attribute. With domain reload off, every other static lives
  across play sessions.
- **Done 2026-12-08:** `StorageGate.Gates` is reset when play mode is left (`StorageGate.Reset`, `[OnExitingPlayMode]`
  on 6000.5+, `playModeStateChanged` before, `PERSISTENCE_LEGACY_LIFECYCLE` forces the older path), and carries
  `[NoAutoStaticsCleanup]`. It is the only type handled so far.
- **A choice:** `PlayerPrefsStorage.WarnedKeys` (integrity checks) makes the oversize warning fire once per key per
  Editor session rather than per play session.
- **Only need `[NoAutoStaticsCleanup]` with a reason** (kept on purpose): `SerializedTypeHelper`, `ShardSchemaHelper`,
  `PlayerPrefsUtils`, `PersistenceMainThreadDispatcher`, the `[ThreadStatic]` writers (`NewtonsoftJsonSerializer`, the
  System.Text.Json sample), `SubclassPickerDrawer`'s caches, and the types whose statics are immutable
  (`PooledArrayBufferWriter`, `SerializableGuid`, `EnvelopeCodec`, `UnityJsonSerializer`, `AesCbcHmacTransform`,
  `WindowsPlayerPrefsReader`, `SerializableGuidDrawer`, `SaveViewerWindow`, the MessagePack sample's resolver, some
  test classes). `WebGLFileSystem` only exists in WebGL players. No static holds native memory.
- **Pattern to follow:** the one in the user's other packages (`~/.claude/docs/unity-lifecycle.md`): attributes under
  `#if UNITY_6000_5_OR_NEWER`, explicit resets from lifecycle methods with a pre-6000.5 fallback behind a
  `PERSISTENCE_LEGACY_LIFECYCLE` define.
- **Checked on 6000.7.0b4** (package installed by `file:` path in a clean project): compiles, and the analyzer raised
  **no UAL0010**; it is not established whether it inspects packages at all. It did warn about
  `[Conditional("DEVELOPMENT_BUILD")]` in `SaveManager.cs` (UAC0009: the directive is deprecated).

### Check the two things the Save Viewer work left unverified (2026-12-08, from the 2026-07-30 design notes)

- **`[SerializeReference]` fields on `SaveViewerWindow` across an Editor restart: confirmed.** The user closed and
  reopened the Editor on 2026-12-08 and the window kept its storage and layout descriptors (File Storage with its root
  and extension, Single File layout). The slot list is not kept, by design (it is `[NonSerialized]`).
- **The fallback dispatcher without UniTask: confirmed.** The user refreshed the Save Viewer in the dev project
  (no UniTask installed) on 2026-12-08 and it works. Main-thread marshaling in PlayMode is exercised by the import
  tests on the `Task` backend.
- **Play mode with domain reload disabled.** Scene for it: `Assets/SaveViewerCheck/SaveViewerCheck.unity` in the dev
  project (menu `Tools/Saesentsessis/Persistence/Open Save Viewer Check Scene`); its `FileStorageWriteOnStart` saves
  through a `FileStorage` on `Start` and can repeat. Confirmed by the user on 2026-12-08 with domain reload disabled:
  one save on Start, the viewer listed it during play, and the window kept its list after play mode was left. Not
  confirmed: a save interrupted by stopping play mode (Repeat Every Seconds > 0, several rounds, Refresh after each
  stop), which is the case `StorageGate.Reset` exists for; only the tests cover it.
- **How:** remove UniTask from the dev project (or use a `Unity-Tests/` project without it), open the Save Viewer on a
  `FileStorage`, refresh, restart the Editor, then run the PlayMode suite.

### Layout-driven serialization for `MultiFileSaveLayout` (README "Upcoming Changes"; plan written 2026-08-03)

- **Why:** multi-file allocates the whole save (about 103 KB at 100 shards of 1 KB) to write it one file at a time, while
  it never looks at more than one blob: its floor is `max(8 + largest blob, envelope)`, about 2.2 KB, **47x lower**
  (`docs/performance-assesment.md`, "Gap to the floor"). The gap is the manager's payload arena: the manager serializes
  everything before handing it over, which single-file needs and multi-file doesn't. Single-file already sits at its
  floor.
- **Contract (planned):** a third optional capability next to `IIncrementalSaveLayout`, not a replacement for
  `ISaveLayout.WriteAsync`: `IStreamingSaveLayout.WriteAsync(slot, envelope, IShardBlobSource blobs, cancellation)`,
  where `IShardBlobSource` exposes `Count`, `IdAt(index)`, `SupportsBackgroundSerialization` and
  `SerializeInto(index, IArenaWriter)`. When the layout implements it, `SaveManager` allocates no payload arena and no
  range array. The layout serializes each shard into one scratch buffer (hash gap reserved as today), writes it, and
  writes the envelope last (still the commit point).
- **The open question is thread affinity.** Serialization wants the thread pool, `PlayerPrefs` writes need the main
  thread, and inverting interleaves the two. Options: (1) serialize on the calling thread (loses background
  serialization: not acceptable for large saves); (2) hop per shard (2N context switches: measure before choosing; at
  1000 shards it likely costs more than the ~100 KB saved); (3) two scratch buffers, serializing shard i+1 on the pool
  while shard i is written (peak `2 x (8 + largest blob)`, two hops in total, serialization overlaps I/O). Option 3 is
  the one worth building: the buffers must not swap while a write is in flight.
- **Costs:** a second save path in `SaveManager`; the per-slot arena size hint means "largest blob" for streaming
  layouts; layout authors can now serialize a shard twice or never (add an integrity-checked assert that each index is
  visited exactly once).
- **Unchanged:** cross-file atomicity, the orphan sweep, `IIncrementalSaveLayout`, the read path, dirty flags.
- **Order:** (1) the two interfaces with the manager serializing synchronously, proved against the existing round-trip
  tests; (2) convert `MultiFileSaveLayout`, with a test that pins the peak scratch size; (3) the double-buffered
  pipeline behind the same contract.
- **Don't start without a reason:** multi-file's allocation is now exactly the save size. This is the right change for
  a project saving thousands of small shards and over-engineering for one saving a dozen.
- The full working plan (`docs/performance-minimization-plan.md`) exists only in a local git stash on `dev/main`.

### Storage integrations: Steam Cloud, Google Play Games, Epic Online Services, PlayFab (README "Upcoming Changes")

- **What:** four more backends: Steam Cloud, Google Play Games (Saved Games), Epic Online Services (Player Data
  Storage), PlayFab (Entity Files). All are key -> bytes stores that `IStorage` already fits.
- **Missing first:** conflict resolution between devices, which `IStorage` has no concept of today. Design that before
  the first of them.
- **Placement:** a dependency UPM can detect goes in `Runtime/Integrations/<Name>/` behind a version define; a
  loose-DLL SDK goes in `Samples~/<Name>/`. `MultiFileSaveLayout` costs N+1 files per slot, which matters wherever a
  backend caps the file count (Cloud Save: 200 per player).

### Serializer integrations: Odin Serializer, FlatBuffers through FlatSharp (README "Upcoming Changes")

- **Odin Serializer:** an `ISerializer` over it.
- **FlatBuffers:** through [FlatSharp](https://github.com/jamescourtney/FlatSharp)'s attribute-driven contracts; the
  official `flatc`-generated API is schema-first and gives an `ISerializer` nothing to implement against.
- **For both:** pass `SerializerContractTests`, write straight into the `IBufferWriter<byte>` arena, and handle shards
  that keep state in private `[SerializeField]` fields (or document the requirement, as the MessagePack sample does).

### PlayerPrefs slot listing on iOS/tvOS, WebGL and consoles (left out of 0.5.0, 2026-07-31)

- **Now:** `PlayerPrefsStorage` listing throws `NotSupportedException` naming the platform there
  (`PlayerPrefsStorage.cs`); Windows, macOS, Linux and Android work.
- **iOS / tvOS:** needs a native `.mm` plugin over `NSUserDefaults` (`dictionaryRepresentation` keys). Unity adds an
  implicit prefix to PlayerPrefs keys on iOS; its exact form must be confirmed on a device, not taken from a forum post.
  No iOS device is available here.
- **WebGL:** PlayerPrefs is one undocumented binary file in IndexedDB.
- **Consoles:** under NDA; `FileStorage` is the right backend there anyway (certification wants explicit mount and
  commit).
- **Alternative that works everywhere:** a self-maintained index key listing the storage's own keys: no native code,
  one extra write per save. Not decided whether to build it.

### A shipped `IManagedSaveLayout` / `IManagedStorage` implementation (deferred by the user)

- **Now:** both interfaces exist and `SaveManager` has a pipeline for them (pooled managed buffers), but the package
  ships no implementation, and the README says so.
- **Also missing:** a reservation contract for `IManagedSaveLayout` (`SaveManager.cs`, the managed `Serialize`: "no
  reservation contract yet"), so a managed layout would copy where the native ones no longer do.
- **Status:** future work, not a priority (user).

### Migrations that receive a parsed JSON node (deferred by the user)

- **What:** a third migration tier above the raw `IShardMigration` and `TypedShardMigration<TOld, TNew>`: the migration
  gets a parsed document/node to edit, so a small field change doesn't need both CLR types.
- **Where:** with the Newtonsoft integration and the System.Text.Json sample (it needs a JSON library, so it can't live
  in the dependency-free core), as adapters over `IShardMigration`.
- **Status:** design notes only, nothing built.

### Known and left as they are (user's decisions, reaffirmed 2026-07-30)

Listed so audits stop re-reporting them. Don't change them unless the user asks.

- **In-place string mutation through `fixed`** (`UnsafeStringUtils`, `SerializedTypeHelper.ResolveMiss`; "D1" in the
  audit lists).
- **`ShardStore.Remove` is O(n)** (`IndexOf` before the swap-back removal).
