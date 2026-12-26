using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
using UnityEngine;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using SaveLayoutTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using SaveLayoutTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="SaveManager"/> entry points at their edges: bad input, cancellation, deletion and
	/// disposal. The happy paths live in <c>SaveSystemTests</c>.
	/// </summary>
	public class SaveManagerEdgeTests
	{
		private const string Slot = "edge-slot";
		private const string DisposeFailure = "GatedStorage was told to fail its Dispose.";

		/// <summary>
		/// A custom incremental layout that does not report what it holds: every member forwards to
		/// a real one, but the type itself offers no <see cref="IIncrementalSaveLayout"/>.
		/// </summary>
		private sealed class SilentIncrementalLayout : ISaveLayout
		{
			// Held by its interface: the reservation members are default interface implementations
			// on some layouts and so are only callable through it.
			private readonly ISaveLayout _inner;

			public SilentIncrementalLayout(IStorage storage) => _inner = new MultiFileSaveLayout(storage);

			public bool RequiresFullSnapshot => false;

			public int HeaderReservation(in SaveEnvelope envelope, int blobCount)
				=> _inner.HeaderReservation(envelope, blobCount);

			public int BlobReservation => _inner.BlobReservation;

			public TaskType WriteAsync(string slot, SaveEnvelope envelope, NativeArray<byte> payload,
				NativeArray<ShardBlobRange> ranges, CancellationToken cancellation = default)
				=> _inner.WriteAsync(slot, envelope, payload, ranges, cancellation);

			public SaveLayoutTask ReadAsync(string slot, Allocator allocator, CancellationToken cancellation = default)
				=> _inner.ReadAsync(slot, allocator, cancellation);

			public BoolTask ExistsAsync(string slot, CancellationToken cancellation = default)
				=> _inner.ExistsAsync(slot, cancellation);

			public TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
				=> _inner.DeleteAsync(slot, cancellation);

			public void Dispose() => _inner.Dispose();
		}

		/// <summary>
		/// Holds every write open until released, so a save can be kept in flight while the test
		/// starts another one. The bytes are stored before it waits.
		/// </summary>
		private sealed class GatedStorage : IStorage
		{
			public readonly MemoryStorage Inner = new();
			public readonly System.Threading.Tasks.TaskCompletionSource<bool> WriteStarted = new();
			public readonly System.Threading.Tasks.TaskCompletionSource<bool> ReadStarted = new();

			/// <summary>When set, reads wait for <see cref="Release"/> too, after fetching their bytes.</summary>
			public bool HoldReads;

			/// <summary>When set, deletes wait for <see cref="Release"/> too, after removing the key.</summary>
			public bool HoldDeletes;

			public int DisposeCount;

			/// <summary>Whether the last <see cref="Dispose"/> ran on the main thread.</summary>
			public bool DisposedOnMainThread;

			/// <summary>When set, <see cref="Dispose"/> throws after counting itself.</summary>
			public bool ThrowOnDispose;

			private readonly System.Threading.Tasks.TaskCompletionSource<bool> _release = new();

			public void Release() => _release.TrySetResult(true);

			public async StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
			{
				var result = await Inner.TryReadAsync(key, allocator, cancellation);
				ReadStarted.TrySetResult(true);

				if (HoldReads)
					await _release.Task;

				return result;
			}

			public async TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
			{
				await Inner.WriteAsync(key, data, cancellation);
				WriteStarted.TrySetResult(true);
				await _release.Task;
			}

			public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
				=> Inner.ExistsAsync(key, cancellation);

			public async TaskType DeleteAsync(string key, CancellationToken cancellation = default)
			{
				await Inner.DeleteAsync(key, cancellation);

				if (HoldDeletes)
					await _release.Task;
			}

			public void Dispose()
			{
				DisposeCount++;
				DisposedOnMainThread = PersistenceTask.IsMainThread;
				Inner.Dispose();

				if (ThrowOnDispose)
					throw new InvalidOperationException(DisposeFailure);
			}
		}

		private static SaveManager CreateManager(out MemoryStorage storage, bool multiFile = false)
		{
			storage = new MemoryStorage();

			return multiFile
				? new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage))
				: new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
		}

		private static ShardStore CreateShards(int count)
		{
			var store = new ShardStore(count);

			for (var i = 0; i < count; i++)
				store.Add(new TestShard(Guid.NewGuid(), i, $"shard-{i}"));

			return store;
		}

		#region Caller input

		[UnityTest]
		public IEnumerator EveryOperation_NullOrEmptySlot_IsRejectedByName() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage);
			var shards = CreateShards(1);
			var rejected = 0;

			// Never stripped by a define: this is caller input on public entry points, and a null
			// slot that reaches a backend fails there in a way that says nothing about the mistake.
			foreach (var slot in new[] { null, string.Empty })
			{
				try { await manager.SaveAsync(slot, shards); }
				catch (ArgumentNullException e) when (e.ParamName == "slot") { rejected++; }

				try { await manager.LoadAsync(slot); }
				catch (ArgumentNullException e) when (e.ParamName == "slot") { rejected++; }

				try { await manager.ExistsAsync(slot); }
				catch (ArgumentNullException e) when (e.ParamName == "slot") { rejected++; }

				try { await manager.DeleteAsync(slot); }
				catch (ArgumentNullException e) when (e.ParamName == "slot") { rejected++; }
			}

			Assert.AreEqual(8, rejected);
			Assert.AreEqual(0, storage.Data.Count, "A rejected call must not touch storage.");
			Assert.AreEqual(0, storage.DeleteCount);
			Assert.IsTrue(((TestShard)shards[0]).IsDirty, "A rejected save must leave the shards untouched.");
		});

		#endregion

		#region Cancellation

		[UnityTest]
		public IEnumerator Save_CancelledToken_ThrowsWritesNothingAndKeepsShardsDirty(
			[Values(false, true)] bool multiFile) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage, multiFile);
			var shards = CreateShards(3);

			using var source = new CancellationTokenSource();
			source.Cancel();

			var cancelled = false;
			try { await manager.SaveAsync(Slot, shards, source.Token); }
			catch (OperationCanceledException) { cancelled = true; }

			Assert.IsTrue(cancelled);
			Assert.AreEqual(0, storage.Data.Count, "A cancelled save must not leave a partial slot behind.");

			foreach (var shard in shards)
				Assert.IsTrue(((TestShard)shard).IsDirty, "Dirty flags are cleared only by a save that completed.");
		});

		[UnityTest]
		public IEnumerator Save_AfterACancelledSave_Succeeds() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var shards = CreateShards(3);

			using (var source = new CancellationTokenSource())
			{
				source.Cancel();

				try { await manager.SaveAsync(Slot, shards, source.Token); }
				catch (OperationCanceledException) { }
			}

			// The slot's gate and its cached envelope must both have been released on the way out.
			await manager.SaveAsync(Slot, shards);

			Assert.AreEqual(3, (await manager.LoadAsync(Slot)).Count);
		});

		[UnityTest]
		public IEnumerator Load_CancelledToken_Throws() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			await manager.SaveAsync(Slot, CreateShards(3));

			using var source = new CancellationTokenSource();
			source.Cancel();

			var cancelled = false;
			try { await manager.LoadAsync(Slot, source.Token); }
			catch (OperationCanceledException) { cancelled = true; }

			Assert.IsTrue(cancelled);
			Assert.AreEqual(3, (await manager.LoadAsync(Slot)).Count, "A cancelled load must not block the next one.");
		});

		#endregion

		#region A slot that is busy

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY

		[UnityTest]
		public IEnumerator Save_CancelledWhileWaitingForTheSlot_DoesNotLetTheNextSaveIn() => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage();

			// Not a background serializer: everything up to the storage write runs synchronously,
			// so a save that got past the gate would have written by the time SaveAsync returns.
			using var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));
			var shards = CreateShards(2);

			var first = manager.SaveAsync(Slot, shards);
			await storage.WriteStarted.Task;

			using var source = new CancellationTokenSource();
			var waiting = manager.SaveAsync(Slot, shards, source.Token);
			source.Cancel();

			var cancelled = false;
			try { await waiting; }
			catch (OperationCanceledException) { cancelled = true; }

			Assert.IsTrue(cancelled, "A save cancelled while it waits for the slot must report the cancellation.");

			// The cancelled save never held the slot. Had it released it anyway, this one would walk
			// straight in beside the save that is still writing.
			var third = manager.SaveAsync(Slot, shards);

			Assert.AreEqual(1, storage.Inner.WriteCounts[Slot],
				"A third save must still wait for the first: one operation per slot.");

			storage.Release();
			await first;
			await third;

			Assert.AreEqual(2, storage.Inner.WriteCounts[Slot]);
		});

#elif ENABLE_PERSISTENCE_INTEGRITY_CHECKS

		[UnityTest]
		public IEnumerator Save_OverlappingAnotherSave_IsDetectedEveryTime() => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage();
			using var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));
			var shards = CreateShards(2);

			var first = manager.SaveAsync(Slot, shards);
			await storage.WriteStarted.Task;

			var detected = 0;

			// Twice on purpose: the first refused save must not wipe the in-flight mark on its way
			// out, or the second overlap would go unnoticed and run beside the save still writing.
			for (var attempt = 0; attempt < 2; attempt++)
			{
				try { await manager.SaveAsync(Slot, shards); }
				catch (InvalidOperationException e) when (e.Message.Contains("already in flight")) { detected++; }
			}

			Assert.AreEqual(2, detected, "Every overlapping save on a busy slot must be refused.");
			Assert.AreEqual(1, storage.Inner.WriteCounts[Slot], "A refused save must not have written.");

			storage.Release();
			await first;

			// And once the slot is free again, saving works.
			await manager.SaveAsync(Slot, shards);
			Assert.AreEqual(2, storage.Inner.WriteCounts[Slot]);
		});

#endif

		[UnityTest]
		public IEnumerator Save_DifferentSlotsInFlightTogether_BothComplete() => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage();
			using var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));

			var first = manager.SaveAsync("slot-a", CreateShards(2));
			var second = manager.SaveAsync("slot-b", CreateShards(3));

			// Different slots may run concurrently under every configuration.
			storage.Release();
			await first;
			await second;

			Assert.AreEqual(2, (await manager.LoadAsync("slot-a")).Count);
			Assert.AreEqual(3, (await manager.LoadAsync("slot-b")).Count);
		});

		#endregion

		#region Delete

		[UnityTest]
		public IEnumerator Delete_RemovesTheSlot([Values(false, true)] bool multiFile) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage, multiFile);
			await manager.SaveAsync(Slot, CreateShards(3));

			await manager.DeleteAsync(Slot);

			Assert.IsFalse(await manager.ExistsAsync(Slot));
			Assert.AreEqual(0, storage.Data.Count, "Nothing of the slot may remain on storage.");
		});

		[UnityTest]
		public IEnumerator Delete_ThenSaveTheSameStore_WritesEveryShardAgain(
			[Values(false, true)] bool multiFile) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _, multiFile);
			var shards = CreateShards(4);

			await manager.SaveAsync(Slot, shards);
			await manager.DeleteAsync(Slot);

			// Every shard is clean now and the store's Generation is unchanged: only the delete
			// tells the manager that its cached envelope and the layout's membership are both stale.
			await manager.SaveAsync(Slot, shards);

			var loaded = (await manager.LoadAsync(Slot)).AsShardStore();
			Assert.AreEqual(4, loaded.Count, "A save after a delete must be complete, not incremental against nothing.");

			foreach (var original in shards)
			{
				Assert.IsTrue(loaded.TryGet<TestShard>(original.Identifier, out var shard));
				Assert.AreEqual(((TestShard)original).value, shard.value);
			}
		});

		[UnityTest]
		public IEnumerator Delete_MissingSlot_DoesNotThrow([Values(false, true)] bool multiFile) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _, multiFile);

			await manager.DeleteAsync("never-saved");

			Assert.IsFalse(await manager.ExistsAsync("never-saved"));
		});

		[UnityTest]
		public IEnumerator Delete_LeavesOtherSlotsIntact([Values(false, true)] bool multiFile) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _, multiFile);

			await manager.SaveAsync("keep", CreateShards(2));
			await manager.SaveAsync("drop", CreateShards(3));

			await manager.DeleteAsync("drop");

			Assert.IsTrue(await manager.ExistsAsync("keep"));
			Assert.AreEqual(2, (await manager.LoadAsync("keep")).Count);
		});

		#endregion

		#region Several slots

		[UnityTest]
		public IEnumerator SameStore_SavedToTwoSlots_BothLoadCompletely(
			[Values(false, true)] bool multiFile) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _, multiFile);
			var shards = CreateShards(3);

			await manager.SaveAsync("first", shards);
			await manager.SaveAsync("second", shards);

			Assert.AreEqual(3, (await manager.LoadAsync("first")).Count);
			Assert.AreEqual(3, (await manager.LoadAsync("second")).Count,
				"The second slot holds nothing yet, so clean shards must still be written to it.");
		});

		[UnityTest]
		public IEnumerator DifferentStores_SavedToDifferentSlots_DoNotMix() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var small = CreateShards(1);
			var large = CreateShards(5);

			await manager.SaveAsync("small", small);
			await manager.SaveAsync("large", large);
			await manager.SaveAsync("small", small);

			var loaded = (await manager.LoadAsync("small")).AsShardStore();

			Assert.AreEqual(1, loaded.Count);
			Assert.IsTrue(loaded.Contains(small[0].Identifier));
		});

		#endregion

		#region Dispose

		[Test]
		public void Constructor_RejectsMissingSerializerOrLayout()
		{
			var layout = new SingleFileSaveLayout(new MemoryStorage());

			Assert.AreEqual("serializer",
				Assert.Throws<ArgumentNullException>(() => new SaveManager(null, layout)).ParamName);
			Assert.AreEqual("layout",
				Assert.Throws<ArgumentNullException>(() => new SaveManager(new UnityJsonSerializer(), (ISaveLayout)null)).ParamName);
			Assert.AreEqual("layout",
				Assert.Throws<ArgumentNullException>(() => new SaveManager(new UnityJsonSerializer(), (IManagedSaveLayout)null)).ParamName);
		}

		[Test]
		public void Dispose_DisposesTheStorageThroughTheLayout()
		{
			var manager = CreateManager(out var storage);

			manager.Dispose();

			Assert.IsTrue(storage.Disposed, "Disposing the manager must release the whole pipeline under it.");
		}

		[UnityTest]
		public IEnumerator Dispose_AfterSaving_ReleasesEverythingWithoutThrowing(
			[Values(false, true)] bool multiFile) => AsyncTest.Run(async () =>
		{
			var manager = CreateManager(out var storage, multiFile);

			await manager.SaveAsync("a", CreateShards(3));
			await manager.SaveAsync("b", CreateShards(40));
			await manager.LoadAsync("a");

			// Cached envelopes, per-slot range buffers and size hints all exist by now. A leak here
			// shows up in the run log as "Found N leak(s) from callstack".
			Assert.DoesNotThrow(() => manager.Dispose());
			Assert.IsTrue(storage.Disposed);
		});

		#endregion

		#region Dispose while operations are in flight

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_DuringASave_LetsTheSaveFinishThenReleases(
			[Values(false, true)] bool multiFile) => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage();
			var manager = multiFile
				? new SaveManager(new CountingSerializer(), new MultiFileSaveLayout(storage))
				: new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));
			var shards = CreateShards(4);

			var save = manager.SaveAsync(Slot, shards);
			await storage.WriteStarted.Task;

			// What stopping play mode or unloading a scene does to a save that is still writing.
			manager.Dispose();

			Assert.AreEqual(0, storage.DisposeCount,
				"The storage must stay alive while a save that started before Dispose is still using it.");

			storage.Release();
			await save;

			Assert.AreEqual(1, storage.DisposeCount, "The release must happen once the last operation returns.");

			foreach (var shard in shards)
				Assert.IsFalse(((TestShard)shard).IsDirty, "The save completed, so it must have cleared the dirty flags.");

			// And what it wrote must be a whole, valid save: nothing it was reading was taken away.
			using var reader = multiFile
				? new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage.Inner))
				: new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage.Inner));
			var loaded = (await reader.LoadAsync(Slot)).AsShardStore();

			Assert.AreEqual(4, loaded.Count);

			foreach (var original in shards)
			{
				Assert.IsTrue(loaded.TryGet<TestShard>(original.Identifier, out var restored));
				Assert.AreEqual(((TestShard)original).value, restored.value);
			}
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_WhileSerializingOnTheThreadPool_DoesNotBreakTheSave(
			[Values(1, 5, 320)] int shardCount) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			// UnityJsonSerializer serializes on the thread pool, so SaveAsync returns here with the
			// save still in flight. This is the exact sequence that threw ArgumentNullException out
			// of EnvelopeCodec.ExactEncodedSize: Dispose cleared the cached type table and freed the
			// slot's range buffer while the save was still going to read both.
			var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			var shards = CreateShards(shardCount);

			// A first save, so the envelope for this store is in the manager's cache.
			await manager.SaveAsync(Slot, shards);

			foreach (var shard in shards)
				((TestShard)shard).MarkDirty();

			var save = manager.SaveAsync(Slot, shards);
			manager.Dispose();

			await save;

			using var reader = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			Assert.AreEqual(shardCount, (await reader.LoadAsync(Slot)).Count, "The interrupted manager's last save must load.");
			Assert.IsTrue(storage.Disposed, "The deferred release must still happen.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_DuringALoad_LetsTheLoadFinishThenReleases() => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage();
			var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));

			storage.Release();
			await manager.SaveAsync(Slot, CreateShards(3));

			var held = new GatedStorage { HoldReads = true };
			held.Inner.Data[Slot] = storage.Inner.Data[Slot];
			var reader = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(held));

			var load = reader.LoadAsync(Slot);
			await held.ReadStarted.Task;

			reader.Dispose();
			Assert.AreEqual(0, held.DisposeCount);

			held.Release();
			var loaded = await load;

			Assert.AreEqual(3, loaded.Count);
			Assert.AreEqual(1, held.DisposeCount);

			manager.Dispose();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_DuringADelete_LetsTheDeleteFinishThenReleases() => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage { HoldDeletes = true };
			var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));

			storage.Inner.Data[Slot] = new byte[] { 1 };

			var delete = manager.DeleteAsync(Slot);
			manager.Dispose();

			Assert.AreEqual(0, storage.DisposeCount);

			storage.Release();
			await delete;

			Assert.AreEqual(1, storage.DisposeCount);
			Assert.IsFalse(storage.Inner.Data.ContainsKey(Slot));
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_WithTwoOperationsInFlight_ReleasesAfterTheLastOne() => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage();
			var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));

			var first = manager.SaveAsync("slot-a", CreateShards(2));
			var second = manager.SaveAsync("slot-b", CreateShards(3));
			await storage.WriteStarted.Task;

			manager.Dispose();

			storage.Release();
			await first;
			await second;

			Assert.AreEqual(1, storage.DisposeCount, "One release, after both saves, never one per operation.");
			Assert.IsTrue(storage.Inner.Data.ContainsKey("slot-a") && storage.Inner.Data.ContainsKey("slot-b"));
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_Twice_ReleasesOnce([Values(false, true)] bool whileSaving) => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage();
			var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));

			if (whileSaving == false)
				storage.Release();

			var save = manager.SaveAsync(Slot, CreateShards(2));

			manager.Dispose();
			manager.Dispose();

			storage.Release();
			await save;

			manager.Dispose();

			Assert.AreEqual(1, storage.DisposeCount, "A second Dispose must not release the chain again.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator AfterDispose_EveryOperationThrowsObjectDisposed() => AsyncTest.Run(async () =>
		{
			var manager = CreateManager(out var storage);
			var shards = CreateShards(1);

			await manager.SaveAsync(Slot, shards);
			var writes = storage.WriteCounts[Slot];
			var deletes = storage.DeleteCount;

			manager.Dispose();

			var refused = 0;

			try { await manager.SaveAsync(Slot, shards); }
			catch (ObjectDisposedException) { refused++; }

			try { await manager.LoadAsync(Slot); }
			catch (ObjectDisposedException) { refused++; }

			try { await manager.ExistsAsync(Slot); }
			catch (ObjectDisposedException) { refused++; }

			try { await manager.DeleteAsync(Slot); }
			catch (ObjectDisposedException) { refused++; }

			Assert.AreEqual(4, refused, "A disposed manager must say so, not fail somewhere inside a released chain.");
			Assert.AreEqual(writes, storage.WriteCounts[Slot]);
			Assert.AreEqual(deletes, storage.DeleteCount, "nothing deleted after the dispose");
			Assert.IsTrue(storage.Data.ContainsKey(Slot), "A refused delete must leave the slot alone.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_AfterAFailedOperation_StillReleases() => AsyncTest.Run(async () =>
		{
			var manager = CreateManager(out var storage);

			// A load of a slot that does not exist fails; it must still count itself out.
			try { await manager.LoadAsync("never-saved"); }
			catch (Exception) { }

			using (var source = new CancellationTokenSource())
			{
				source.Cancel();

				try { await manager.SaveAsync(Slot, CreateShards(2), source.Token); }
				catch (OperationCanceledException) { }
			}

			manager.Dispose();

			Assert.IsTrue(storage.Disposed,
				"An operation that failed or was cancelled must not leave the manager waiting for it forever.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_DuringASaveThatFinishesOnThePool_ReleasesOnTheMainThread() => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage();
			var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));

			// Started off the main thread, so nothing in the save hops back to it: the write's
			// continuation, and with it the save's last line, runs on whichever thread releases it.
			var save = System.Threading.Tasks.Task.Run(async () => await manager.SaveAsync(Slot, CreateShards(2)));
			await storage.WriteStarted.Task;

			manager.Dispose();
			Assert.AreEqual(0, storage.DisposeCount);

			// Released from a pool thread: the save finishes there, and so would the release.
			await System.Threading.Tasks.Task.Run(storage.Release);
			await save;

			// The release is handed to the main thread, so it may land a frame later.
			for (var frame = 0; frame < 300 && storage.DisposeCount == 0; frame++)
				await PersistenceTask.Yield();

			Assert.AreEqual(1, storage.DisposeCount, "The deferred release must still happen.");
			Assert.IsTrue(storage.DisposedOnMainThread,
				"Storages may call main-thread-only Unity APIs from Dispose (PlayerPrefsStorage saves PlayerPrefs).");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator Dispose_DuringASave_ReleaseFailureIsLoggedNotThrownFromTheSave() => AsyncTest.Run(async () =>
		{
			var storage = new GatedStorage { ThrowOnDispose = true };
			var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));

			var save = manager.SaveAsync(Slot, CreateShards(2));
			await storage.WriteStarted.Task;

			manager.Dispose();

			LogAssert.Expect(LogType.Exception, new Regex(Regex.Escape(DisposeFailure)));
			storage.Release();

			// The save itself succeeded; what failed afterwards was the release it happened to run.
			await save;

			Assert.AreEqual(1, storage.DisposeCount);
			Assert.IsTrue(storage.Inner.Data.ContainsKey(Slot));
		});

		[Test]
		public void Dispose_WithNothingInFlight_ReleaseFailureReachesTheCaller()
		{
			var storage = new GatedStorage { ThrowOnDispose = true };
			var manager = new SaveManager(new CountingSerializer(), new SingleFileSaveLayout(storage));

			var exception = Assert.Throws<InvalidOperationException>(manager.Dispose);

			Assert.AreEqual(DisposeFailure, exception.Message);
			Assert.AreEqual(1, storage.DisposeCount);
		}

		#endregion

		#region Layouts without IIncrementalSaveLayout

		[UnityTest]
		public IEnumerator IncrementalLayoutWithoutMembership_WarnsAndWritesEveryShardEverySave() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			LogAssert.Expect(LogType.Warning, new Regex(nameof(SilentIncrementalLayout) + ".*IIncrementalSaveLayout"));

			using var manager = new SaveManager(new UnityJsonSerializer(), new SilentIncrementalLayout(storage));
			var shards = CreateShards(3);

			await manager.SaveAsync(Slot, shards);
			await manager.SaveAsync(Slot, shards);

			// A layout that cannot say what it holds is assumed to hold nothing: safe, only slower. Counted
			// per shard: each rewrite goes to its next generation's key (copy-on-write).
			var writesPerFile = storage.WriteCounts
				.GroupBy(pair => WithoutGeneration(pair.Key))
				.ToDictionary(group => group.Key, group => group.Sum(pair => pair.Value));

			foreach (var pair in writesPerFile)
				Assert.AreEqual(2, pair.Value, $"'{pair.Key}' must be rewritten by the second save although nothing was dirty.");

			Assert.AreEqual(4, writesPerFile.Count, "Three shard files and the envelope.");
			Assert.AreEqual(3, (await manager.LoadAsync(Slot)).Count);
		});

		/// <summary>A multi-file key without its <c>-&lt;8 hex&gt;</c> generation suffix.</summary>
		private static string WithoutGeneration(string key)
			=> key.Length > 9 && key[key.Length - 9] == '-' ? key.Substring(0, key.Length - 9) : key;

		#endregion
	}
}
