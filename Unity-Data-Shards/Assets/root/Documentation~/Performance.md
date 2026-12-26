# Performance

What a save and a load cost with each combination of serializer, layout and storage: garbage, native memory, time on
the main thread, and how long the player waits. The figures are measured, by a benchmark that ships with the package's
tests, so you can repeat them on your own hardware.

## Methodology

- **Scenario:** **100 shards of about 1 KB each** (a save of 88 to 104 KB, depending on the format), every shard changed,
  a slot that has been saved before. A quarter of each shard is numbers, the rest is text.
- **Machine:** Intel Core i5-11400F, an NVMe SSD, Windows 10. Unity 6000.3.16f1, an IL2CPP development player, no
  UniTask, neither `ENABLE_PERSISTENCE_*` define. For phones, see [On Phones](#on-phones).
- **Garbage:** managed memory allocated per operation, on every thread, from Unity's profiler counter. What the
  operation returns counts too: a load's garbage includes the loaded shards themselves.
- **Native memory:** the most native memory held at once, sampled while the operation runs and before each write.
- **Main thread:** the time the operation takes from the main thread. **Total:** from the call to the end, without
  waiting for frames. Both are the median of 41 runs, or of at least 11 where
  they took over 8 seconds.
- **Frames:** how many frames pass in a game at 60 FPS until the awaited call returns. The game keeps running
  meanwhile.
- **Binary (floor):** a serializer written for the benchmark, which copies fields straight into the buffer and allocates
  nothing. What its rows show is the package's own cost, the least any serializer can reach. The MessagePack,
  MemoryPack, System.Text.Json and protobuf-net samples weren't measured.
- **By hand:** what a game does without a save system: one object, `JsonUtility`, and `File.WriteAllText` or
  `File.ReadAllText` on the main thread, with no checksum and no crash safety.

`CloudSaveStorage` isn't measured: its cost is the network's. Encryption isn't either.

### Running it yourself

The benchmark is `SavePipelineBenchmark.Pipeline_EveryConfiguration` in the package's tests, marked `[Explicit]`: add the
package to `testables` in your `manifest.json` and run that one test in a standalone player from the Test Runner. It
logs these tables. The environment variable `UDS_BENCH_DIR` chooses the folder, and so the disk, it writes to.

## Saving

| Storage              | Layout      | Serializer                 | Garbage | Native memory | Main thread | Total   | Frames |
|----------------------|-------------|----------------------------|---------|---------------|-------------|---------|--------|
| `FileStorage`        | single-file | binary (floor)             | 2.6 KB  | 96 KB         | 0.10 ms     | 3.8 ms  | 2      |
| `FileStorage`        | single-file | `NewtonsoftJsonSerializer` | 163 KB  | 112 KB        | 0.14 ms     | 5.0 ms  | 3      |
| `FileStorage`        | single-file | `UnityJsonSerializer`      | 201 KB  | 120 KB        | 0.14 ms     | 4.3 ms  | 3      |
| `FileStorage`        | multi-file  | binary (floor)             | 292 KB  | 95 KB         | 0.78 ms     | 121 ms  | 9      |
| `FileStorage`        | multi-file  | `NewtonsoftJsonSerializer` | 452 KB  | 111 KB        | 0.80 ms     | 122 ms  | 10     |
| `FileStorage`        | multi-file  | `UnityJsonSerializer`      | 490 KB  | 116 KB        | 0.78 ms     | 121 ms  | 10     |
| `PlayerPrefsStorage` | single-file | binary (floor)             | 240 KB  | 96 KB         | 0.20 ms     | 0.30 ms | 1      |
| `PlayerPrefsStorage` | single-file | `NewtonsoftJsonSerializer` | 439 KB  | 112 KB        | 0.30 ms     | 1.9 ms  | 2      |
| `PlayerPrefsStorage` | single-file | `UnityJsonSerializer`      | 475 KB  | 120 KB        | 0.28 ms     | 1.3 ms  | 2      |
| `PlayerPrefsStorage` | multi-file  | binary (floor)             | 282 KB  | 95 KB         | 6.3 ms      | 6.4 ms  | 1      |
| `PlayerPrefsStorage` | multi-file  | `NewtonsoftJsonSerializer` | 482 KB  | 111 KB        | 6.3 ms      | 8.1 ms  | 2      |
| `PlayerPrefsStorage` | multi-file  | `UnityJsonSerializer`      | 517 KB  | 116 KB        | 6.1 ms      | 7.4 ms  | 2      |
| by hand              | one object  | `JsonUtility`              | 204 KB  | –             | 5.8 ms      | 5.8 ms  | –      |

Saving **one changed shard** of the 100 with multi-file and `UnityJsonSerializer`:

| Storage              | Garbage | Native memory | Main thread | Total   | Frames |
|----------------------|---------|---------------|-------------|---------|--------|
| `FileStorage`        | 11 KB   | 19 KB         | 0.12 ms     | 3.6 ms  | 3      |
| `PlayerPrefsStorage` | 15 KB   | 25 KB         | 0.13 ms     | 0.18 ms | 1      |

Single-file has no such row: it always writes the whole save.

## Loading

| Storage              | Layout      | Serializer                 | Garbage | Native memory | Main thread | Total   | Frames |
|----------------------|-------------|----------------------------|---------|---------------|-------------|---------|--------|
| `FileStorage`        | single-file | binary (floor)             | 171 KB  | 92 KB         | 0.04 ms     | 0.29 ms | 4      |
| `FileStorage`        | single-file | `NewtonsoftJsonSerializer` | 610 KB  | 106 KB        | 0.10 ms     | 2.1 ms  | 5      |
| `FileStorage`        | single-file | `UnityJsonSerializer`      | 369 KB  | 112 KB        | 0.06 ms     | 1.2 ms  | 5      |
| `FileStorage`        | multi-file  | binary (floor)             | 183 KB  | 90 KB         | 0.07 ms     | 3.3 ms  | 2      |
| `FileStorage`        | multi-file  | `NewtonsoftJsonSerializer` | 622 KB  | 104 KB        | 0.08 ms     | 5.1 ms  | 3      |
| `FileStorage`        | multi-file  | `UnityJsonSerializer`      | 382 KB  | 106 KB        | 0.08 ms     | 4.5 ms  | 3      |
| `PlayerPrefsStorage` | single-file | binary (floor)             | 406 KB  | 92 KB         | 0.41 ms     | 0.53 ms | 1      |
| `PlayerPrefsStorage` | single-file | `NewtonsoftJsonSerializer` | 884 KB  | 106 KB        | 0.53 ms     | 2.4 ms  | 2      |
| `PlayerPrefsStorage` | single-file | `UnityJsonSerializer`      | 641 KB  | 112 KB        | 0.56 ms     | 1.9 ms  | 2      |
| `PlayerPrefsStorage` | multi-file  | binary (floor)             | 429 KB  | 88 KB         | 6.1 ms      | 6.2 ms  | 1      |
| `PlayerPrefsStorage` | multi-file  | `NewtonsoftJsonSerializer` | 907 KB  | 102 KB        | 6.2 ms      | 8.2 ms  | 2      |
| `PlayerPrefsStorage` | multi-file  | `UnityJsonSerializer`      | 664 KB  | 106 KB        | 6.1 ms      | 7.6 ms  | 2      |
| by hand              | one object  | `JsonUtility`              | 570 KB  | –             | 1.1 ms      | 1.1 ms  | –      |

Multi-file holds about twice its figure for a moment at the end of a load, while the shard files are joined into one
buffer; the sampling misses it.

## Larger Saves

Single-file with `FileStorage`:

| Shards        | Serializer                 | Save: garbage | Native memory | Main thread | Total   | Load: garbage | Main thread | Total   |
|---------------|----------------------------|---------------|---------------|-------------|---------|---------------|-------------|---------|
| 50 of 10 KB   | binary (floor)             | 2.6 KB        | 480 KB        | 0.13 ms     | 3.2 ms  | 828 KB        | 0.10 ms     | 0.90 ms |
| 50 of 10 KB   | `NewtonsoftJsonSerializer` | 404 KB        | 544 KB        | 0.25 ms     | 12.5 ms | 2,478 KB      | 0.16 ms     | 5.7 ms  |
| 50 of 10 KB   | `UnityJsonSerializer`      | 1,002 KB      | 597 KB        | 0.18 ms     | 5.8 ms  | 1,827 KB      | 0.15 ms     | 5.0 ms  |
| 50 of 10 KB   | by hand, `JsonUtility`     | 1,006 KB      | –             | 6.4 ms      | 6.4 ms  | 2,831 KB      | 5.7 ms      | 5.7 ms  |
| 1,000 of 1 KB | binary (floor)             | 2.6 KB        | 960 KB        | 0.29 ms     | 4.7 ms  | 1,653 KB      | 0.21 ms     | 2.9 ms  |
| 1,000 of 1 KB | `NewtonsoftJsonSerializer` | 1,606 KB      | 1,120 KB      | 0.29 ms     | 18.9 ms | 6,038 KB      | 0.32 ms     | 17.9 ms |
| 1,000 of 1 KB | `UnityJsonSerializer`      | 1,989 KB      | 1,131 KB      | 0.28 ms     | 12.8 ms | 3,639 KB      | 0.33 ms     | 13.5 ms |
| 1,000 of 1 KB | by hand, `JsonUtility`     | 1,971 KB      | –             | 9.4 ms      | 9.4 ms  | 5,572 KB      | 10.9 ms     | 10.9 ms |

## Compressed Saves

Single-file with `FileStorage` under a [`TransformStorage`](TransformStorage.md) with `DeflateTransform`, 100 shards of
1 KB:

| Serializer                 | Stored             | Save: garbage | Main thread | Total  | Load: garbage | Main thread | Total   |
|----------------------------|--------------------|---------------|-------------|--------|---------------|-------------|---------|
| binary (floor)             | 28 KB (was 89 KB)  | 12 KB         | 0.11 ms     | 4.8 ms | 213 KB        | 0.05 ms     | 0.50 ms |
| `NewtonsoftJsonSerializer` | 30 KB (was 104 KB) | 185 KB        | 0.16 ms     | 7.1 ms | 651 KB        | 0.07 ms     | 2.2 ms  |
| `UnityJsonSerializer`      | 30 KB (was 103 KB) | 210 KB        | 0.12 ms     | 5.8 ms | 450 KB        | 0.06 ms     | 1.7 ms  |

Compressing costs time, not frames: it runs on the thread pool, together with the file.

## Saving Immediately

[`TrySaveImmediately`](SaveManager.md#saving-immediately) with `FileStorage`, 100 shards of 1 KB. The whole time is spent
on the calling thread:

| Layout      | Serializer                 | Garbage | Time   |
|-------------|----------------------------|---------|--------|
| single-file | binary (floor)             | 0.1 KB  | 4.1 ms |
| single-file | `NewtonsoftJsonSerializer` | 160 KB  | 5.0 ms |
| single-file | `UnityJsonSerializer`      | 198 KB  | 3.9 ms |
| multi-file  | binary (floor)             | 286 KB  | 120 ms |
| multi-file  | `NewtonsoftJsonSerializer` | 446 KB  | 123 ms |
| multi-file  | `UnityJsonSerializer`      | 484 KB  | 119 ms |

## On Phones

The same benchmark on a Redmi 15C (a budget phone, Android 15) and a Xiaomi 11T (Android 14), with `FileStorage` and
`UnityJsonSerializer`. Garbage and native memory are about the same as on the PC.

| Shards and operation                       | 15C: main thread | Total   | Frames | 11T: main thread | Total   | Frames |
|--------------------------------------------|------------------|---------|--------|------------------|---------|--------|
| 100 of 1 KB, single-file: save             | 0.35 ms          | 6.3 ms  | 3      | 0.18 ms          | 3.4 ms  | 3      |
| 100 of 1 KB, single-file: load             | 0.51 ms          | 5.9 ms  | 5      | 0.28 ms          | 3.4 ms  | 5      |
| 100 of 1 KB, multi-file: save all          | 3.1 ms           | 342 ms  | 34     | 0.60 ms          | 106 ms  | 22     |
| 100 of 1 KB, multi-file: save one changed  | 0.48 ms          | 6.8 ms  | 3      | 0.21 ms          | 3.6 ms  | 4      |
| 100 of 1 KB, multi-file: load              | 0.69 ms          | 40.4 ms | 3      | 0.15 ms          | 7.7 ms  | 3      |
| 100 of 1 KB, single-file, compressed: save | 0.55 ms          | 15.3 ms | 4      | 0.18 ms          | 8.8 ms  | 4      |
| 100 of 1 KB, by hand: save                 | 3.9 ms           | 3.9 ms  | –      | 1.3 ms           | 1.3 ms  | –      |
| 1,000 of 1 KB, single-file: save           | 1.3 ms           | 57.4 ms | 5      | 0.41 ms          | 21.6 ms | 6      |
| 1,000 of 1 KB, single-file: load           | 1.7 ms           | 61.1 ms | 8      | 0.57 ms          | 25.3 ms | 9      |
| 1,000 of 1 KB, by hand: save               | 37.6 ms          | 37.6 ms | –      | 12.8 ms          | 12.8 ms | –      |
| 1,000 of 1 KB, by hand: load               | 59.9 ms          | 59.9 ms | –      | 21.4 ms          | 21.4 ms | –      |

The main thread stays free on phones too: at most about 3 ms, for a multi-file save that rewrites every file. The rest
happens on the thread pool, where a large save takes several frames to finish. By hand, the game stands still for the
whole time.

## What the Figures Say

- **The main thread hardly notices.** With `FileStorage`, a save or load takes 0.04 to 0.3 ms of it with single-file,
  even with 1,000 shards, and about 1 ms for a multi-file save that rewrites 100 files. By hand, all of the time is
  the main thread's.
- **Single-file is the choice when most of the save changes.** It writes one file, and most of its time is the disk's:
  the file is flushed before it replaces the old one.
- **Multi-file is the choice when little changes.** One changed shard costs 11 KB of garbage instead of 201 KB, for about
  the same time. Rewriting all 100 shards writes 101 files, each flushed and renamed on its own: about 0.12 s here, and
  longer on a slower disk.
- **The serializer decides the garbage.** `JsonUtility` returns a `string`, so every shard exists once as UTF-16 text:
  about twice the save. `NewtonsoftJsonSerializer` writes into the buffer without that string, and what it allocates
  is its own work per value: less than `UnityJsonSerializer` on saves, more on loads. With a serializer that
  allocates nothing, a single-file save leaves 2.6 KB, whatever its size.
- **It isn't always faster than doing it by hand.** For 1,000 small shards the hand-written save is done sooner in total
  (9.4 ms against 12.8 ms with the same `JsonUtility`): one call per shard costs more than one call for everything. What
  the package buys is the main thread, checksums, crash safety and saving shard by shard.
- **`PlayerPrefsStorage` adds about 2.7 times the save in garbage**, because `PlayerPrefs.SetString` takes a `string`, and
  base64 in UTF-16 is eight bytes per three bytes of data. It works on the main thread and only hands the values to
  PlayerPrefs, which is why it looks fast. Use [`FileStorage`](FileStorage.md) for saves of any size.

### Where the rest goes

- **Multi-file leaves about 3 KB of garbage per file it writes** with `FileStorage`: a rewritten shard gets a new key,
  and the key and its paths are strings. A file the storage has written before costs nothing, which is why
  single-file doesn't show it.
- **Multi-file keeps a buffer for all the shards it writes**, though it writes one at a time. Removing it needs
  layout-driven serialization, which is on the roadmap (see [Upcoming Changes](../README.md#upcoming-changes)).
- **`PlayerPrefsStorage` with single-file builds one string the size of the whole save**, multi-file one small string per
  shard. On iOS and tvOS the platform's preference-store limit measures that peak, so multi-file is the safer pairing
  there. See [PlayerPrefs Storage](PlayerPrefsStorage.md).

### Copies

The benchmark can't count memory copies; this is from the source. With a serializer that writes through
`IBufferWriter<byte>`, a save copies the payload **zero times** on its way to `FileStorage`: the shards are serialized into
their final position, and storage is handed the same memory (see [The Arena](TechnicalDeepDive.md#1-the-arena)).
`UnityJsonSerializer` adds one, encoding its string as UTF-8, and `PlayerPrefsStorage` one, its base64 text. A single-file
load copies nothing before deserialization; a multi-file load copies each shard file once. The maintainers'
[performance assessment](https://github.com/Saesentsessis/Unity-Data-Shards/blob/main/docs/performance-assesment.md)
has the derivation and the history per release.

## UniTask

With UniTask installed, an operation allocates about 1 to 3 KB less (a single-file save with the binary serializer
1.5 KB instead of 2.6 KB) and usually ends a frame sooner. Its awaits allocate far less than `Task`s, not nothing.

## Threads and Frames

- With a serializer that supports background serialization (the built-in ones and every sample), serializing,
  deserializing and migrating run on the thread pool, off the main thread.
- With `FileStorage`, multi-file reads and writes all its files in one trip to the thread pool. Before 0.8.0 it returned
  to the main thread after every file, and the same 100 shards took about 200 frames to save and 300 to load. See
  [One trip to the thread pool](MultiFileSaveLayout.md#one-trip-to-the-thread-pool).
- Entering a free slot or file lock completes synchronously on both async backends. Before 0.7.0, with UniTask,
  every save, load and delete under `ENABLE_PERSISTENCE_SAFE_CONCURRENCY`, and every `FileStorage` read in the
  Editor, waited one frame for it (see [Threading and Concurrency](TechnicalDeepDive.md#4-threading-and-concurrency)).
