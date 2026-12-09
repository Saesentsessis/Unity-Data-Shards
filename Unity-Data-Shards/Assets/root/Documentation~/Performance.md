# Performance

What a save costs in memory for each combination of serializer, layout and storage, and how those figures are
obtained. Every combination writes the same bytes; they differ in how much memory it takes to get them there.

## Methodology

The figures are **derived from the source, not profiled**: each one is traceable to a specific allocation site, so
a change that invalidates a number shows up in review. Read them as what the pipeline asks for, not as what an
allocator or the operating system commits. The full derivation, with formulas, theoretical minima and the history
per release, is the maintainers'
[performance assessment](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/docs/performance-assesment.md).
The current figures come from its 0.6.0 section; 0.7.0 did not change the save pipeline's buffers.

- **Scenario:** one save of **100 shards of 1 KB each** (about 105 KB on disk), every shard dirty, so the
  single-file and multi-file layouts move comparable work.
- **Steady state:** the slot has been saved before, so the arena starts at the size the previous save wrote (see
  [The Arena](TechnicalDeepDive.md#1-the-arena)).
- **Counted:** every native allocation in the pipeline, every `ArrayPool` rental (pooled memory is still resident),
  serializer intermediates that grow with the payload, and the base64 `string` `PlayerPrefsStorage` builds, at 2
  bytes per character.
- **Not counted:** storage keys, task and closure objects, buffer writer instances and other fixed-size bookkeeping
  that doesn't grow with the save, and the write to the medium itself.
- **Excluded:** compression and encryption. A [`TransformStorage`](TransformStorage.md) chain costs what its
  transforms cost, not what the pipeline does.
- **Copies** are payload-sized memory copies, in multiples of the payload.

## Allocation per Save

| Serializer                  | Layout      | Storage              | Allocated  | Copies |
|-----------------------------|-------------|----------------------|------------|--------|
| buffer-native or Newtonsoft | single-file | `FileStorage`        | **105 KB** | **0**  |
| buffer-native or Newtonsoft | single-file | `CloudSaveStorage`   | 105 KB     | 0      |
| buffer-native or Newtonsoft | multi-file  | `FileStorage`        | 103 KB     | 0      |
| buffer-native or Newtonsoft | single-file | `PlayerPrefsStorage` | 383 KB     | 1x     |
| `UnityJsonSerializer`       | single-file | `FileStorage`        | 305 KB     | 1x     |
| `UnityJsonSerializer`       | multi-file  | `PlayerPrefsStorage` | 578 KB     | 2x     |

**Buffer-native** means the MemoryPack, MessagePack, System.Text.Json and protobuf-net sample serializers: anything
writing through `IBufferWriter<byte>`. `NewtonsoftJsonSerializer` joins them, since it encodes UTF-8 straight into
the arena. All five cost the same, byte for byte. See [Serializers](Serializers.md).

## What Drives the Cost

- **Single-file + `FileStorage` + a buffer-native serializer is the cheapest path**, and it is at the theoretical
  minimum: one buffer the size of the save, no payload copies. The arena the shards are serialized into is the file
  handed to storage. Single-file reaches the same 105 KB on `CloudSaveStorage`.
- **`UnityJsonSerializer` costs about three times as much.** `JsonUtility` returns a `string`, so every shard exists
  once as UTF-16 text and is then encoded into the arena; `JsonUtility` has no streaming API to avoid that. It is a
  fine default for small saves and the wrong choice for large ones.
- **`PlayerPrefsStorage` adds about 2.67 times the save size**, because `PlayerPrefs.SetString` takes a `string`
  and base64 in UTF-16 is four characters, eight bytes, per three bytes of data. Nothing in the package can improve
  on that: use [`FileStorage`](FileStorage.md) for saves of any size.

### Peak versus total

With `PlayerPrefsStorage`, **multi-file has a far lower peak** than single-file, although their totals are close.
Single-file builds one string the size of the whole save (about 279 KB in this scenario); multi-file builds one
small string per shard file and lets it go before the next. On iOS and tvOS the platform's preference-store
limit measures that peak, so multi-file is the safer pairing there. See [PlayerPrefs Storage](PlayerPrefsStorage.md).

### What remains above the minimum

- **Multi-file keeps a payload-sized arena** it doesn't need: it writes one shard file at a time, so in principle it
  needs only one blob's worth of memory. Its 103 KB is far above that floor (the assessment puts it at about 47
  times). Removing the arena needs layout-driven serialization, which is on the roadmap
  (see [Upcoming Changes](../README.md#upcoming-changes)).
- **`UnityJsonSerializer`** keeps one UTF-16 string per shard while serializing.
- **`MultiFileSaveLayout`** builds a key string per shard file it writes.

Every other remaining copy is a format conversion a backend's API forces (`JsonUtility`'s string, PlayerPrefs'
base64), not the pipeline moving bytes for its own convenience.

## Per-Save Bookkeeping

Besides the arena, a steady-state save allocates only:

- a bit array with one bit per shard, for the dirty set;
- with multi-file, one buffer for the envelope.

The per-slot range array is reused across saves, and when the same `ShardStore` saves to a slot again without its
membership having changed, the envelope's type table and records are reused too. Details are in
[The Arena](TechnicalDeepDive.md#1-the-arena).

## Threads and Frames

- With a serializer that supports background serialization (the built-in ones and every sample), serializing,
  deserializing and migrating run on the thread pool, off the main thread.
- Entering a free slot or file lock completes synchronously on both async backends. Before 0.7.0, with UniTask,
  every save, load and delete under `ENABLE_PERSISTENCE_SAFE_CONCURRENCY`, and every `FileStorage` read in the
  Editor, waited one frame for it (see [Threading and Concurrency](TechnicalDeepDive.md#4-threading-and-concurrency)).
- With UniTask installed, awaiting the package's calls doesn't allocate; without it they return `Task`s (see
  [Async Backend](TechnicalDeepDive.md#6-async-backend)).
