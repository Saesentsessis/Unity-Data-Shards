using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="MultiFileSaveLayout"/> doing all of a slot's files in one trip to the thread pool, when the storage
	/// allows it (<see cref="ISynchronousStorage.CanRunOffMainThread"/>), and one by one when it doesn't. The crash
	/// safety of both is <see cref="CrashConsistencyTests"/>' subject.
	/// </summary>
	public class BackgroundTripTests
	{
		private const string Slot = "trip";
		private const int ShardCount = 12;

		[UnityTest]
		public IEnumerator EveryOperation_StorageAllowsIt_TouchesShardFilesOnThePoolOnly() => AsyncTest.Run(async () =>
		{
			var storage = new RecordingStorage(offMainThread: true);
			using var manager = CreateManager(storage);
			List<IDataShard> shards = Shards(1);

			await manager.SaveAsync(Slot, shards);
			Change(shards, 2);
			await manager.SaveAsync(Slot, shards);
			Assert.AreEqual(Expected(2), Describe(await manager.LoadAsync(Slot)));
			await manager.DeleteAsync(Slot);

			CollectionAssert.IsEmpty(storage.Awaited, "a shard file was awaited on its own");
			CollectionAssert.IsEmpty(storage.OnMainThread, "a shard file was touched on the main thread");
			Assert.AreEqual(ShardCount * 2, storage.Writes);
			Assert.AreEqual(ShardCount, storage.Reads);
			Assert.AreEqual(ShardCount * 2, storage.Deletes, "replaced files, then the slot's");
			CollectionAssert.IsEmpty(storage.Data.Keys);
		});

		[UnityTest]
		public IEnumerator EveryOperation_StorageDoesNotAllowIt_StaysOnTheMainThread() => AsyncTest.Run(async () =>
		{
			var storage = new RecordingStorage(offMainThread: false);
			using var manager = CreateManager(storage);
			List<IDataShard> shards = Shards(1);

			await manager.SaveAsync(Slot, shards);
			Change(shards, 2);
			await manager.SaveAsync(Slot, shards);
			Assert.AreEqual(Expected(2), Describe(await manager.LoadAsync(Slot)));
			await manager.DeleteAsync(Slot);

			Assert.AreEqual(ShardCount * 5, storage.Awaited.Count, "two saves, a load, and two rounds of deletes");
			Assert.AreEqual(ShardCount * 5, storage.OnMainThread.Count);
			CollectionAssert.IsEmpty(storage.Data.Keys);
		});

		[UnityTest]
		public IEnumerator SaveAndLoad_FilesBusyForAWhile_WaitInsteadOfFailing() => AsyncTest.Run(async () =>
		{
			var storage = new RecordingStorage(offMainThread: true);
			using var manager = CreateManager(storage);
			List<IDataShard> shards = Shards(1);
			await manager.SaveAsync(Slot, shards);

			Change(shards, 2);
			storage.BusyTimes = 5;
			await manager.SaveAsync(Slot, shards);
			Assert.AreEqual(0, storage.BusyTimes);

			storage.BusyTimes = 5;
			Assert.AreEqual(Expected(2), Describe(await manager.LoadAsync(Slot)));
			Assert.AreEqual(0, storage.BusyTimes);
			Assert.AreEqual(ShardCount + 1, storage.Data.Count, "the replaced files are gone");
		});

		[UnityTest]
		public IEnumerator Save_CancelledBetweenFiles_KeepsThePreviousSave() => AsyncTest.Run(async () =>
		{
			var storage = new RecordingStorage(offMainThread: true);
			using var cancellation = new CancellationTokenSource();

			using (var manager = CreateManager(storage))
			{
				List<IDataShard> shards = Shards(1);
				await manager.SaveAsync(Slot, shards);
				Change(shards, 2);
				storage.BeforeWrite = () =>
				{
					if (storage.Writes == ShardCount + 3)
						cancellation.Cancel();
				};

				await ExpectCancelled(async () => await manager.SaveAsync(Slot, shards, cancellation.Token));
				Assert.AreEqual(ShardCount + 4, storage.Writes, "the file being written is finished, no other started");
			}

			storage.BeforeWrite = null;

			using (var manager = CreateManager(storage))
			{
				Assert.AreEqual(Expected(1), Describe(await manager.LoadAsync(Slot)));
				await manager.SaveAsync(Slot, Shards(3));
				Assert.AreEqual(ShardCount + 1, storage.Data.Count, "the cancelled save's files are swept");
			}
		});

		[UnityTest]
		public IEnumerator Load_CancelledBetweenFiles_Throws() => AsyncTest.Run(async () =>
		{
			var storage = new RecordingStorage(offMainThread: true);
			using var manager = CreateManager(storage);
			using var cancellation = new CancellationTokenSource();
			await manager.SaveAsync(Slot, Shards(1));

			storage.BeforeRead = () =>
			{
				if (storage.Reads == 3)
					cancellation.Cancel();
			};

			await ExpectCancelled(async () => await manager.LoadAsync(Slot, cancellation.Token));
			Assert.AreEqual(4, storage.Reads);
		});

		[UnityTest]
		public IEnumerator TwoSlotsAtOnce_OverFilesAndTransforms_BothRoundTrip() => AsyncTest.Run(async () =>
		{
			string directory = Path.Combine(Path.GetTempPath(), "uds-trip-" + Guid.NewGuid().ToString("N"));

			try
			{
				var storage = new TransformStorage(new FileStorage(directory), new ScratchTransform(),
					new ScratchTransform());
				using var manager = CreateManager(storage);

				for (var round = 1; round <= 5; round++)
				{
					var first = manager.SaveAsync("first", Shards(round));
					var second = manager.SaveAsync("second", Shards(round + 100));
					await first;
					await second;

					var firstLoad = manager.LoadAsync("first");
					var secondLoad = manager.LoadAsync("second");
					Assert.AreEqual(Expected(round), Describe(await firstLoad));
					Assert.AreEqual(Expected(round + 100), Describe(await secondLoad));
				}
			}
			finally
			{
				Directory.Delete(directory, true);
			}
		});

		[UnityTest]
		public IEnumerator TransformStorage_SingleFile_RunsTheChainWhereTheStorageCanFollow(
			[Values] bool offMainThread) => AsyncTest.Run(async () =>
		{
			var transform = new ScratchTransform();
			var inner = new MemoryStorage { OffMainThread = offMainThread };
			using var manager = new SaveManager(new UnityJsonSerializer(),
				new SingleFileSaveLayout(new TransformStorage(inner, transform)));
			List<IDataShard> shards = Shards(1);

			await manager.SaveAsync(Slot, shards);
			Change(shards, 2);
			await manager.SaveAsync(Slot, shards, new SaveOptions(keepPreviousAs: "old"));
			Assert.AreEqual(Expected(2), Describe(await manager.LoadAsync(Slot)));
			Assert.AreEqual(Expected(1), Describe(await manager.LoadVersionAsync(Slot, "old")));

			Assert.AreEqual(4, transform.Calls);
			Assert.AreEqual(offMainThread ? 0 : 4, transform.CallsOnMainThread);
		});

		[UnityTest]
		public IEnumerator TransformStorage_CancelledOnThePool_ThrowsAndWritesNothing() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage { OffMainThread = true };
			using var storage = new TransformStorage(inner, new ScratchTransform());
			using var cancellation = new CancellationTokenSource();
			var data = new NativeArray<byte>(64, Allocator.Persistent);
			cancellation.Cancel();

			try
			{
				await ExpectCancelled(async () => await storage.WriteAsync("key", data, cancellation.Token));
				CollectionAssert.IsEmpty(inner.Data.Keys);
			}
			finally
			{
				data.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator TransformStorage_UsedFromTwoThreads_RunsOneCallAtATime() => AsyncTest.Run(async () =>
		{
			string directory = Path.Combine(Path.GetTempPath(), "uds-trip-" + Guid.NewGuid().ToString("N"));
			var data = new NativeArray<byte>(64, Allocator.Persistent);

			try
			{
				var transform = new ScratchTransform();
				using var storage = new TransformStorage(new FileStorage(directory), transform);

				System.Threading.Tasks.Task other = System.Threading.Tasks.Task.Run(() =>
				{
					for (var i = 0; i < 20; i++)
						storage.Write("pool", data);
				});

				for (var i = 0; i < 20; i++)
					storage.Write("main", data);

				await other;
				Assert.AreEqual(40, transform.Calls);
				Assert.IsFalse(transform.HasOverlapped);
			}
			finally
			{
				data.Dispose();
				Directory.Delete(directory, true);
			}
		});

		[Test]
		public void CanRunOffMainThread_EachStorage_SaysWhatItAllows()
		{
			string directory = Path.Combine(Path.GetTempPath(), "uds-trip-" + Guid.NewGuid().ToString("N"));
			using var files = new TransformStorage(new FileStorage(directory));
			using var prefs = new TransformStorage(new PlayerPrefsStorage(".uds-trip"));

			Assert.IsTrue(files.CanRunOffMainThread);
			Assert.IsFalse(prefs.CanRunOffMainThread, "PlayerPrefs is a main-thread API");
		}

		private static async TaskType ExpectCancelled(Func<System.Threading.Tasks.Task> operation)
		{
			try
			{
				await operation();
			}
			catch (OperationCanceledException)
			{
				return;
			}

			Assert.Fail("Expected the operation to be cancelled.");
		}

		private static SaveManager CreateManager(IStorage storage)
			=> new(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));

		private static List<IDataShard> Shards(int value)
			=> Enumerable.Range(0, ShardCount)
				.Select(i => (IDataShard)new TestShard(IdOf(i), value * 1000 + i))
				.ToList();

		private static void Change(List<IDataShard> shards, int value)
		{
			for (var i = 0; i < shards.Count; i++)
			{
				var shard = (TestShard)shards[i];
				shard.value = value * 1000 + i;
				shard.MarkDirty();
			}
		}

		private static string Expected(int value)
			=> string.Join(" ", Enumerable.Range(0, ShardCount).Select(i => value * 1000 + i));

		private static string Describe(IEnumerable<IDataShard> shards)
			=> string.Join(" ", shards.Cast<TestShard>().Select(static shard => shard.value).OrderBy(static v => v));

		private static Guid IdOf(int index) => new(0x7a1b0000 + index, 0, 0x4000, 0x80, 0, 0, 0, 0, 0, 0, 1);

		/// <summary>
		/// A memory storage that notes how shard files are reached: awaited or not, and on which thread; it can also
		/// report itself busy.
		/// </summary>
		private sealed class RecordingStorage : IStorage, IListableStorage, ISynchronousStorage
		{
			public readonly List<string> Awaited = new();
			public readonly List<string> OnMainThread = new();
			public int Writes;
			public int Reads;
			public int Deletes;

			/// <summary>How many of the next synchronous calls report busy.</summary>
			public int BusyTimes;

			public Action BeforeWrite;
			public Action BeforeRead;

			private readonly MemoryStorage _inner = new();

			public RecordingStorage(bool offMainThread) => CanRunOffMainThread = offMainThread;

			public Dictionary<string, byte[]> Data => _inner.Data;

			public bool SupportsSynchronous => true;

			public bool CanRunOffMainThread { get; }

			public StorageReadResult TryRead(string key, Allocator allocator)
			{
				ThrowIfBusy();

				if (Note(key))
				{
					BeforeRead?.Invoke();
					Reads++;
				}

				return _inner.TryRead(key, allocator);
			}

			public void Write(string key, NativeArray<byte> data)
			{
				ThrowIfBusy();

				if (Note(key))
				{
					BeforeWrite?.Invoke();
					Writes++;
				}

				_inner.Write(key, data);
			}

			public bool WriteKeepingPrevious(string key, NativeArray<byte> data, string previousKey)
				=> _inner.WriteKeepingPrevious(key, data, previousKey);

			public bool Move(string source, string destination) => _inner.Move(source, destination);

			public void Delete(string key)
			{
				ThrowIfBusy();

				if (Note(key))
					Deletes++;

				_inner.Delete(key);
			}

			public int Populate(IList<StorageKeyInfo> destination) => _inner.Populate(destination);

			public StorageReadTask TryReadAsync(string key, Allocator allocator,
				CancellationToken cancellation = default)
			{
				NoteAwaited(key);
				return _inner.TryReadAsync(key, allocator, cancellation);
			}

			public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
			{
				NoteAwaited(key);
				return _inner.WriteAsync(key, data, cancellation);
			}

			public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
			{
				NoteAwaited(key);
				return _inner.DeleteAsync(key, cancellation);
			}

			public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
				=> _inner.ExistsAsync(key, cancellation);

			public IntTask PopulateAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation = default)
				=> _inner.PopulateAsync(destination, cancellation);

			public void Dispose() => _inner.Dispose();

			private void ThrowIfBusy()
			{
				if (BusyTimes <= 0)
					return;

				BusyTimes--;
				throw new StorageBusyException("Busy.");
			}

			private void NoteAwaited(string key)
			{
				if (Note(key))
					Awaited.Add(key);
			}

			// Shard files only: the envelope is looked up on its own before a slot's first save. Metadata has a key
			// beside them.
			private bool Note(string key)
			{
				int separator = key.LastIndexOf('/');

				if (separator < 0 || MultiFileSaveLayout.IsShardSegment(key.AsSpan(separator + 1)) == false)
					return false;

				if (PersistenceTask.IsMainThread)
					OnMainThread.Add(key);

				return true;
			}
		}

		/// <summary>
		/// Copies through a scratch buffer of its own, as a cipher does, and notices overlapping calls.
		/// </summary>
		private sealed class ScratchTransform : IStorageTransform
		{
			private readonly byte[] _scratch = new byte[64 * 1024];
			private int _running;

			public int Calls { get; private set; }

			public int CallsOnMainThread { get; private set; }

			public bool HasOverlapped { get; private set; }

			public void Apply(ReadOnlySpan<byte> src, System.Buffers.IBufferWriter<byte> dst) => Copy(src, dst);

			public void Reverse(ReadOnlySpan<byte> src, System.Buffers.IBufferWriter<byte> dst) => Copy(src, dst);

			private void Copy(ReadOnlySpan<byte> src, System.Buffers.IBufferWriter<byte> dst)
			{
				if (Interlocked.Increment(ref _running) != 1)
					HasOverlapped = true;

				if (PersistenceTask.IsMainThread)
					CallsOnMainThread++;

				src.CopyTo(_scratch);
				Thread.SpinWait(2000);
				_scratch.AsSpan(0, src.Length).CopyTo(dst.GetSpan(src.Length));
				dst.Advance(src.Length);
				Calls++;
				Interlocked.Decrement(ref _running);
			}
		}
	}
}
