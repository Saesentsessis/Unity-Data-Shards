# Backlog

Known issues and ideas not scheduled for a release yet. Newest first.

## Issues

### Check the two things the Save Viewer work left unverified (2026-12-08, from the 2026-07-30 design notes)

- **`[SerializeReference]` fields on `SaveViewerWindow` across an Editor restart.** An `EditorWindow` is a
  `ScriptableObject`, so the storage and layout descriptors serialize per window; whether they survive a full restart
  through the layout file was never checked. Fallback if they don't: a `ScriptableSingleton` keyed by a window GUID.
- **The fallback dispatcher without UniTask.** `PersistenceMainThreadDispatcher` (`PersistenceTaskFallback.cs`) drains
  through the PlayerLoop and `EditorApplication.update`. Not confirmed in a real run with UniTask uninstalled: that the
  window's refresh completes in edit mode, and that main-thread marshaling works in PlayMode.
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

### Import pipeline without a hard `SaveManager` dependency (README "Upcoming Changes")

- **What:** `ShardImportPipeline` holds a `SaveManager` and ends by committing a save through it. The pipeline should
  take objects and emit ready shards; persisting them through `SaveManager` becomes an optional last step.
- **Keep:** the legacy source is never read, moved or deleted by the pipeline (an import stays reversible);
  deterministic ids from strings stay opt-in for the importer.
- **Not decided:** the shape of the output (a `ShardStore`, a list of shards) and what `ImportResult` reports when
  nothing is saved.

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
