using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
using Unity.Collections;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.TestTools;
using Debug = UnityEngine.Debug;
using Stopwatch = System.Diagnostics.Stopwatch;
#if PERSISTENCE_HAS_NEWTONSOFT
using Saesentsessis.Persistence.Serialization.Newtonsoft;
#endif
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Tests.Benchmarks
{
	/// <summary>
	/// Measures saves and loads per serializer, layout and storage: garbage, native memory held, time on the main
	/// thread and from start to end, and the frames a game at 60 FPS waits for it. The tables in <c>Documentation~/Performance.md</c> come from it.
	/// </summary>
	/// <remarks>
	/// Explicit: run it by name, in a development player (the counters need one) with neither
	/// <c>ENABLE_PERSISTENCE_*</c> define, as a shipped game has it. It logs Markdown tables and asserts only that the
	/// counters work. <c>UDS_BENCH_DIR</c> chooses the folder, and so the disk, the files go to. With UniTask only the
	/// garbage is measured: its continuations can't be run outside the player loop.
	/// </remarks>
	[Explicit("Benchmark: run by name; logs tables.")]
	public class SavePipelineBenchmark
	{
		private const string Slot = "bench";
		private const string CompressedStorage = "FileStorage + Deflate";
		private const int Warmup = 8;
		private const int Iterations = 10;
		private const int TimedIterations = 41;
		private const int FewestTimedIterations = 11;
		private const int FrameIterations = 3;
		private const int GameFrameRate = 60;
		private const int TimeoutMilliseconds = 60 * 60 * 1000;
		private const int ControlBytes = 1024 * 1024;

		// Slow storage gets fewer timed runs, not a longer benchmark.
		private static readonly TimeSpan _timingBudget = TimeSpan.FromSeconds(8);

		private readonly StringBuilder _report = new();
		private ProfilerRecorder _garbage;
		private string _directory;
		private double _idleGarbage;
		private long _nativeBase;
		private long _nativePeak;
		private int _framesTaken;
		private int _previousFrameRate;
		private int _previousVSync;
		private int _previousSleepTimeout;

		[SetUp]
		public void SetUp()
		{
			_previousFrameRate = Application.targetFrameRate;
			_previousVSync = QualitySettings.vSyncCount;
			_previousSleepTimeout = Screen.sleepTimeout;
			QualitySettings.vSyncCount = 0;
			Screen.sleepTimeout = SleepTimeout.NeverSleep;
			Application.targetFrameRate = -1;

			string root = Environment.GetEnvironmentVariable("UDS_BENCH_DIR");
			_directory = Path.Combine(string.IsNullOrEmpty(root) ? Application.temporaryCachePath : root,
				"uds-bench-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_directory);
			_garbage = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
			_report.Clear();
		}

		[TearDown]
		public void TearDown()
		{
			Application.targetFrameRate = _previousFrameRate;
			QualitySettings.vSyncCount = _previousVSync;
			Screen.sleepTimeout = _previousSleepTimeout;
			_garbage.Dispose();
			Directory.Delete(_directory, true);
		}

		[UnityTest, Timeout(TimeoutMilliseconds)]
		public IEnumerator Pipeline_EveryConfiguration()
		{
			IEnumerator control = MeasureControls();

			while (control.MoveNext())
				yield return control.Current;

			foreach (IEnumerator table in new[]
			{
				Table(100, 1024, AllCases()),
				Table(50, 10 * 1024, SingleFileCases()),
				Table(1000, 1024, SingleFileCases()),
			})
				while (table.MoveNext())
					yield return table.Current;

			// Line by line: Android's log cuts a long message.
			foreach (string line in _report.ToString().Split('\n'))
				Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}", line.TrimEnd());

			Debug.Log("[Bench] end");
		}

		private static IEnumerable<Case> AllCases()
		{
			foreach (string storage in new[] { "FileStorage", "PlayerPrefsStorage" })
				foreach (string layout in new[] { "single-file", "multi-file" })
					foreach (string serializer in Serializers())
						yield return new Case(serializer, layout, storage);

			foreach (string serializer in Serializers())
				yield return new Case(serializer, "single-file", CompressedStorage);
		}

		private static IEnumerable<Case> SingleFileCases()
			=> Serializers().Select(static serializer => new Case(serializer, "single-file", "FileStorage"));

		private static IEnumerable<string> Serializers()
		{
			yield return "binary";
#if PERSISTENCE_HAS_NEWTONSOFT
			yield return "Newtonsoft";
#endif
			yield return "UnityJson";
		}

		// The counters against known allocations, one of them on a pool thread, and the frames' own garbage.
		private IEnumerator MeasureControls()
		{
			for (var i = 0; i < 30; i++)
				yield return null;

			long idle = 0;

			for (var i = 0; i < 60; i++)
			{
				yield return null;
				idle += _garbage.LastValue;
			}

			_idleGarbage = idle / 60.0;
			GC.KeepAlive(new byte[ControlBytes]);
			yield return null;
			double main = _garbage.LastValue - _idleGarbage;

			using (var done = new ManualResetEventSlim())
			{
				ThreadPool.QueueUserWorkItem(_ =>
				{
					GC.KeepAlive(new byte[ControlBytes]);
					done.Set();
				});
				done.Wait();
			}

			yield return null;
			double pool = _garbage.LastValue - _idleGarbage;

			long before = Profiler.GetTotalAllocatedMemoryLong();
			var native = new NativeArray<byte>(ControlBytes, Allocator.Persistent);
			long held = Profiler.GetTotalAllocatedMemoryLong() - before;
			native.Dispose();

			_report.AppendLine($"[Bench] {SystemInfo.processorType}; {SystemInfo.operatingSystem}; Unity " +
				$"{Application.unityVersion}; {Backend()}; {TaskBackend()}; {Defines()}; files in {_directory}");
			_report.AppendLine($"[Bench] control, {ControlBytes} bytes each: main thread {main:F0}, " +
				$"pool thread {pool:F0}, native {held}; idle frame {_idleGarbage:F0}");

			Assert.That(main, Is.InRange(ControlBytes, ControlBytes * 1.05), "managed counter, main thread");
			Assert.That(pool, Is.InRange(ControlBytes, ControlBytes * 1.05), "managed counter, pool thread");
			Assert.That(held, Is.InRange(ControlBytes, ControlBytes * 1.05), "native counter");
		}

		private IEnumerator Table(int count, int size, IEnumerable<Case> cases)
		{
			_report.AppendLine().AppendLine($"[Bench] {count} shards of {size} bytes");
			_report.AppendLine(
				"| Storage | Layout | Serializer | Stored | Operation | Garbage | Native | Main thread | Total | Frames |");
			_report.AppendLine("|---|---|---|---|---|---|---|---|---|---|");

			foreach (Case current in cases)
			{
				string label = $"| {current.Storage} | {current.Layout} | {current.Serializer} | " +
					$"{Kilobytes(Stored(current, count, size))} |";
				ShardStore store = CreateStore(count, size);

				using var manager = CreateManager(current, CreateStorage(current));
				var probe = new ProbingStorage(CreateStorage(current), SampleNative);
				using var probed = CreateManager(current, probe);

				var operations = new List<(string Name, Func<SaveManager, TaskType> Run)>
				{
					("save all", async m => { MarkDirty(store, count); await m.SaveAsync(Slot, store); }),
					("load", async m => await m.LoadAsync(Slot)),
				};

				if (current.Layout == "multi-file")
					operations.Insert(1, ("save 1 changed",
						async m => { MarkDirty(store, 1); await m.SaveAsync(Slot, store); }));

				foreach ((string name, Func<SaveManager, TaskType> run) in operations)
				{
					IEnumerator measured = Measure($"{label} {name} |", () => run(manager), () => run(probed));

					while (measured.MoveNext())
						yield return measured.Current;

					IEnumerator counted = CountFrames(() => run(manager));

					while (counted.MoveNext())
						yield return counted.Current;

					_report.AppendLine($" {_framesTaken} |");
				}

				if (current.Storage != "PlayerPrefsStorage")
				{
					IEnumerator immediate = MeasureCall($"{label} save all, immediately |", () =>
					{
						MarkDirty(store, count);

						if (manager.TrySaveImmediately(Slot, store, default, out _) == false)
							throw new InvalidOperationException("The slot is busy.");
					});

					while (immediate.MoveNext())
						yield return immediate.Current;
				}

				IEnumerator deleted = Await(manager.DeleteAsync(Slot));

				while (deleted.MoveNext())
					yield return deleted.Current;
			}

			IEnumerator baseline = HandWritten(count, size);

			while (baseline.MoveNext())
				yield return baseline.Current;
		}

		/// <summary>
		/// What a game does without a save system: one object, one string, one file, on the main thread.
		/// </summary>
		private IEnumerator HandWritten(int count, int size)
		{
			var state = new WholeState { shards = CreateStore(count, size).Cast<BenchmarkShard>().ToArray() };
			string path = Path.Combine(_directory, "whole.json");
			string label = "| `File.WriteAllText` | one object | `JsonUtility` | " +
				$"{Kilobytes(JsonUtility.ToJson(state).Length)} |";

			foreach ((string name, Action call) in new (string, Action)[]
			{
				("save all", () => File.WriteAllText(path, JsonUtility.ToJson(state))),
				("load", () => GC.KeepAlive(JsonUtility.FromJson<WholeState>(File.ReadAllText(path)))),
			})
			{
				IEnumerator measured = MeasureCall($"{label} {name} |", call);

				while (measured.MoveNext())
					yield return measured.Current;
			}
		}

		private IEnumerator MeasureCall(string label, Action call)
		{
			for (var i = 0; i < Warmup; i++)
				call();

			yield return null;

			for (var i = 0; i < Iterations; i++)
				call();

			yield return null;
			double garbage = (_garbage.LastValue - _idleGarbage) / Iterations;
			var times = new List<double>(TimedIterations);
			Stopwatch budget = Stopwatch.StartNew();

			while (HasTimeFor(times.Count, budget))
			{
				long start = Stopwatch.GetTimestamp();
				call();
				times.Add((Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency);
			}

			string time = Milliseconds(Median(times));
			_report.AppendLine($"{label} {Kilobytes(garbage)} | – | {time} | {time} | 0 |");
			yield return null;
		}

		/// <summary>
		/// How many frames pass until <paramref name="run"/> ends in a game at 60 FPS, where a continuation waits for
		/// the next frame; the middle of a few runs, in <see cref="_framesTaken"/>.
		/// </summary>
		private IEnumerator CountFrames(Func<TaskType> run)
		{
			var frames = new double[FrameIterations];
			Application.targetFrameRate = GameFrameRate;

			for (var i = 0; i < FrameIterations; i++)
			{
				yield return null;
				int start = Time.frameCount;
				IEnumerator running = Await(run());

				while (running.MoveNext())
					yield return running.Current;

				frames[i] = Time.frameCount - start;
			}

			Application.targetFrameRate = -1;
			_framesTaken = (int)Median(frames);
		}

#if PERSISTENCE_HAS_UNITASK
		private IEnumerator Measure(string label, Func<TaskType> run, Func<TaskType> probed)
		{
			for (var i = 0; i < Warmup; i++)
			{
				IEnumerator warm = Await(run());

				while (warm.MoveNext())
					yield return warm.Current;
			}

			yield return null;
			yield return null;
			var frames = 0;
			double garbage = 0;

			for (var i = 0; i < Iterations; i++)
			{
				Cysharp.Threading.Tasks.UniTask<bool>.Awaiter awaiter = Finish(run()).GetAwaiter();

				do
				{
					yield return null;
					garbage += _garbage.LastValue;
					frames++;
				}
				while (awaiter.IsCompleted == false);

				awaiter.GetResult();
			}

			yield return null;
			garbage += _garbage.LastValue;
			frames++;

			garbage -= frames * _idleGarbage;
			_report.Append($"{label} {Kilobytes(garbage / Iterations)} | – | – | – |");
		}

		private static async Cysharp.Threading.Tasks.UniTask<bool> Finish(TaskType task)
		{
			await task;
			return true;
		}

		private static IEnumerator Await(TaskType task) => Cysharp.Threading.Tasks.UniTask.ToCoroutine(() => task);
#else
		private IEnumerator Measure(string label, Func<TaskType> run, Func<TaskType> probed)
		{
			var pump = new MainThreadPump();

			for (var i = 0; i < Warmup; i++)
				pump.Run(run);

			yield return null;

			for (var i = 0; i < Iterations; i++)
				pump.Run(run);

			yield return null;
			double garbage = (_garbage.LastValue - _idleGarbage) / Iterations;

			var main = new List<double>(TimedIterations);
			var total = new List<double>(TimedIterations);
			Stopwatch budget = Stopwatch.StartNew();

			while (HasTimeFor(total.Count, budget))
			{
				(TimeSpan mainThread, TimeSpan all) = pump.Run(run);
				main.Add(mainThread.TotalMilliseconds);
				total.Add(all.TotalMilliseconds);
			}

			yield return null;
			var native = new double[Iterations];
			pump.OnIdle = SampleNative;

			for (var i = 0; i < Warmup + Iterations; i++)
			{
				_nativeBase = Profiler.GetTotalAllocatedMemoryLong();
				_nativePeak = _nativeBase;
				pump.Run(probed);
				native[i % Iterations] = _nativePeak - _nativeBase;
			}

			_report.Append($"{label} {Kilobytes(garbage)} | {Kilobytes(Median(native))} | " +
				$"{Milliseconds(Median(main))} | {Milliseconds(Median(total))} |");
			yield return null;
		}

		private static IEnumerator Await(TaskType task)
		{
			while (task.IsCompleted == false)
				yield return null;

			task.GetAwaiter().GetResult();
		}
#endif

		private void SampleNative() => _nativePeak = Math.Max(_nativePeak, Profiler.GetTotalAllocatedMemoryLong());

		private static bool HasTimeFor(int done, Stopwatch budget)
			=> done < TimedIterations && (done < FewestTimedIterations || budget.Elapsed < _timingBudget);

		private IStorage CreateStorage(Case current) => current.Storage switch
		{
			"FileStorage" => new FileStorage(Path.Combine(_directory, current.Layout)),
			CompressedStorage => new TransformStorage(new FileStorage(Path.Combine(_directory, "deflate")),
				new DeflateTransform()),
			_ => new PlayerPrefsStorage(".uds-bench"),
		};

		private static SaveManager CreateManager(Case current, IStorage storage)
		{
			ISerializer serializer = current.Serializer switch
			{
				"binary" => new BinaryShardSerializer(),
#if PERSISTENCE_HAS_NEWTONSOFT
				"Newtonsoft" => new NewtonsoftJsonSerializer(),
#endif
				_ => new UnityJsonSerializer(),
			};

			ISaveLayout layout = current.Layout == "multi-file"
				? new MultiFileSaveLayout(storage)
				: new SingleFileSaveLayout(storage);

			return new SaveManager(serializer, layout);
		}

		private static ShardStore CreateStore(int count, int size)
		{
			var store = new ShardStore();

			for (var i = 0; i < count; i++)
				store.Add(new BenchmarkShard(i, size));

			return store;
		}

		private static void MarkDirty(ShardStore store, int count)
		{
			for (var i = 0; i < count; i++)
				((BenchmarkShard)store[i]).MarkDirty();
		}

		// Saved once into memory; its storage completes at once and the only hop is the serializer's.
		private static long Stored(Case current, int count, int size)
		{
			var storage = new MemoryStorage();
			using SaveManager manager = CreateManager(current, current.Storage == CompressedStorage
				? new TransformStorage(storage, new DeflateTransform())
				: storage);

			if (manager.TrySaveImmediately(Slot, CreateStore(count, size), default, out _) == false)
				throw new InvalidOperationException("Nothing else uses this storage.");

			return storage.Data.Values.Sum(static data => (long)data.Length);
		}

		private static double Median(IEnumerable<double> values)
		{
			double[] sorted = values.OrderBy(static value => value).ToArray();
			return sorted[sorted.Length / 2];
		}

		private static string Kilobytes(double bytes)
			=> (bytes / 1024).ToString("F1", CultureInfo.InvariantCulture) + " KB";

		private static string Milliseconds(double value)
			=> value.ToString("F2", CultureInfo.InvariantCulture) + " ms";

		private static string Backend()
		{
#if ENABLE_IL2CPP
			return "IL2CPP";
#else
			return "Mono";
#endif
		}

		private static string TaskBackend()
		{
#if PERSISTENCE_HAS_UNITASK
			return "UniTask";
#else
			return "Task";
#endif
		}

		private static string Defines()
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || ENABLE_PERSISTENCE_INTEGRITY_CHECKS || ENABLE_UNITY_COLLECTIONS_CHECKS
			return "checks ON: not a shipped game's numbers";
#else
			return "checks off";
#endif
		}

		private readonly struct Case
		{
			public readonly string Serializer;
			public readonly string Layout;
			public readonly string Storage;

			public Case(string serializer, string layout, string storage)
			{
				Serializer = serializer;
				Layout = layout;
				Storage = storage;
			}
		}

		[Serializable]
		private sealed class WholeState
		{
			public BenchmarkShard[] shards;
		}
	}
}
