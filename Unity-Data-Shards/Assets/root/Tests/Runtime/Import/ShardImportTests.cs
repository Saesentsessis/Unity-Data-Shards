using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Import;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Threading;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	public class ShardImportTests
	{
		private const string Slot = "import-slot";
		private const string LegacyKey = "legacy-blob";

		/// <summary>Stand-in for a user's pre-existing, non-shard save shape.</summary>
		private sealed class LegacyBlob
		{
			public int Coins;
			public int Gems;
			public Guid Id;
		}

		/// <summary>A second legacy type, for unused-importer and multi-type cases.</summary>
		private sealed class OtherLegacy
		{
			public int Value;
		}

		/// <summary>Maps a legacy blob onto shards; thread behaviour is configurable per test.</summary>
		private sealed class BlobImporter : IShardImporter<LegacyBlob>
		{
			private readonly Guid[] _ids;
			private readonly Action _onImport;

			public BlobImporter(bool background, Guid[] ids, Action onImport = null)
			{
				SupportsBackgroundImport = background;
				_ids = ids;
				_onImport = onImport;
			}

			public bool SupportsBackgroundImport { get; }
			public bool RanOnMainThread { get; private set; }
			public bool Ran { get; private set; }

			public void Import(LegacyBlob legacy, ICollection<IDataShard> sink)
			{
				Ran = true;
				RanOnMainThread = PersistenceTask.IsMainThread;
				_onImport?.Invoke();

				for (var i = 0; i < _ids.Length; i++)
					sink.Add(new TestShard(_ids[i], legacy.Coins + i));
			}
		}

		/// <summary>Emits one shard per payload using the payload's own id, for duplicate attribution.</summary>
		private sealed class IdImporter : IShardImporter<LegacyBlob>
		{
			public IdImporter(bool background = false) => SupportsBackgroundImport = background;

			public bool SupportsBackgroundImport { get; }

			public void Import(LegacyBlob legacy, ICollection<IDataShard> sink)
				=> sink.Add(new TestShard(legacy.Id, legacy.Coins));
		}

		/// <summary>Records how the pipeline drove it, so batching can be asserted.</summary>
		private sealed class RecordingImporter : IShardImporter<LegacyBlob>
		{
			public readonly List<object> Sinks = new();
			public int Invocations;

			public RecordingImporter(bool background) => SupportsBackgroundImport = background;

			public bool SupportsBackgroundImport { get; }

			public void Import(LegacyBlob legacy, ICollection<IDataShard> sink)
			{
				// A batched step reuses one sink for every payload; separate steps would each bring
				// their own. Single-threaded within a step, so no locking needed.
				Invocations++;

				if (Sinks.Contains(sink) == false)
					Sinks.Add(sink);

				sink.Add(new TestShard(legacy.Id, legacy.Coins));
			}
		}

		private sealed class ThrowingImporter : IShardImporter<LegacyBlob>
		{
			public ThrowingImporter(bool background) => SupportsBackgroundImport = background;

			public bool SupportsBackgroundImport { get; }

			public void Import(LegacyBlob legacy, ICollection<IDataShard> sink)
				=> throw new InvalidOperationException("importer boom");
		}

		private sealed class OtherImporter : IShardImporter<OtherLegacy>
		{
			public bool SupportsBackgroundImport => false;

			public void Import(OtherLegacy legacy, ICollection<IDataShard> sink)
				=> sink.Add(new TestShard(Guid.NewGuid(), legacy.Value));
		}

		/// <summary>Produces nothing: a legacy object that maps onto no shard at all.</summary>
		private sealed class SilentImporter : IShardImporter<LegacyBlob>
		{
			public bool SupportsBackgroundImport => false;

			public void Import(LegacyBlob legacy, ICollection<IDataShard> sink) { }
		}

		/// <summary>A shard that owns something, so a failed run's cleanup can be observed.</summary>
		private sealed class DisposableShard : IDataShard, IDisposable
		{
			public DisposableShard(Guid id) => Identifier = id;

			public SerializableGuid Identifier { get; }
			public int DisposeCount { get; private set; }

			public void Dispose() => DisposeCount++;
		}

		/// <summary>Hands out the disposable shards it was given, one per payload.</summary>
		private sealed class DisposableImporter : IShardImporter<LegacyBlob>
		{
			private readonly DisposableShard[] _shards;
			private int _next;

			public DisposableImporter(bool background, params DisposableShard[] shards)
			{
				SupportsBackgroundImport = background;
				_shards = shards;
			}

			public bool SupportsBackgroundImport { get; }

			public void Import(LegacyBlob legacy, ICollection<IDataShard> sink)
				=> sink.Add(_shards[_next++]);
		}

		/// <summary>Makes every save fail after the conversion has succeeded.</summary>
		private sealed class ThrowingSerializer : ISerializer
		{
			public bool SupportsBackgroundSerialization => false;

			public void Serialize(object value, Type type, IBufferWriter<byte> writer)
				=> throw new InvalidOperationException("serializer boom");

			public object Deserialize(ReadOnlySpan<byte> data, Type type)
				=> throw new InvalidOperationException("serializer boom");
		}

		/// <summary>
		/// A main-thread-only serializer that records where it was driven from, which is where
		/// <c>SaveAsync</c> was started.
		/// </summary>
		private sealed class ThreadRecordingSerializer : ISerializer
		{
			private readonly UnityJsonSerializer _inner = new();

			public int SerializeCalls;
			public bool AlwaysOnMainThread = true;

			public bool SupportsBackgroundSerialization => false;

			public void Serialize(object value, Type type, IBufferWriter<byte> writer)
			{
				SerializeCalls++;
				AlwaysOnMainThread &= PersistenceTask.IsMainThread;
				_inner.Serialize(value, type, writer);
			}

			public object Deserialize(ReadOnlySpan<byte> data, Type type) => _inner.Deserialize(data, type);
		}

		/// <summary>
		/// The pipeline finishes on the main thread, but where a caller that awaited from a pool
		/// thread resumes belongs to its own await: UniTask continues inline (the main thread),
		/// Task has no context to return to and continues on the pool.
		/// </summary>
		private static void AssertResumedWhereTheBackendPutsIt(bool resumedOnMainThread)
		{
#if PERSISTENCE_HAS_UNITASK
			Assert.IsTrue(resumedOnMainThread, "UniTask resumes the caller where the pipeline finished: the main thread.");
#else
			Assert.IsFalse(resumedOnMainThread, "A Task awaited from a pool thread resumes on the pool.");
#endif
		}

		private static SaveManager CreateManager(out MemoryStorage storage)
		{
			storage = new MemoryStorage();
			// A pre-existing foreign blob the pipeline must never touch.
			storage.Data[LegacyKey] = new byte[] { 1, 2, 3, 4 };
			return new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
		}

		private static LegacyBlob Blob() => new() { Coins = 100, Gems = 5, Id = Guid.NewGuid() };

		#region Conversion without a SaveManager

		[UnityTest]
		public IEnumerator ImportAsync_WithoutManager_ReturnsTheShardsAsAStore() => AsyncTest.Run(async () =>
		{
			var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

			// No SaveManager, layout or storage exists anywhere in this test.
			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, ids))
				.AddData(Blob())
				.Build()
				.ImportAsync();

			Assert.IsNotNull(store);
			Assert.AreEqual(2, store.Count);
			Assert.IsTrue(store.TryGet<TestShard>(ids[0], out var first));
			Assert.IsTrue(store.TryGet<TestShard>(ids[1], out var second));
			Assert.AreEqual(100, first.value, "The importer's mapping must reach the store unchanged.");
			Assert.AreEqual(101, second.value);
		});

		[UnityTest]
		public IEnumerator ImportAsync_WithoutManager_LeavesShardsDirty() => AsyncTest.Run(async () =>
		{
			var id = Guid.NewGuid();

			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { id }))
				.AddData(Blob())
				.Build()
				.ImportAsync();

			Assert.IsTrue(store.TryGet<TestShard>(id, out var shard));
			Assert.IsTrue(shard.IsDirty, "Nothing was saved, so the conversion must not clear dirty flags.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_BackgroundOnly_ReturnsOnMainThread() => AsyncTest.Run(async () =>
		{
			var background = new BlobImporter(background: true, new[] { Guid.NewGuid() });

			var store = await new ShardImportPipelineBuilder()
				.AddImporter(background)
				.AddData(Blob())
				.Build()
				.ImportAsync();

			Assert.IsTrue(PersistenceTask.IsMainThread, "The conversion must hand its store back on the main thread.");
			Assert.IsFalse(background.RanOnMainThread, "A background importer must run off the main thread.");
			Assert.AreEqual(1, store.Count);
		});

		[UnityTest]
		public IEnumerator ImportAsync_CalledFromPoolThread_RunsSyncImportersOnMainThread() => AsyncTest.Run(async () =>
		{
			var main = new BlobImporter(background: false, new[] { Guid.NewGuid() });
			var background = new BlobImporter(background: true, new[] { Guid.NewGuid() });

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(main)
				.AddImporter(background)
				.AddData(Blob())
				.Build();

			await PersistenceTask.SwitchToThreadPool();
			var startedOnMainThread = PersistenceTask.IsMainThread;

			var store = await pipeline.ImportAsync();
			var returnedOnMainThread = PersistenceTask.IsMainThread;

			Assert.IsFalse(startedOnMainThread, "The test must call the pipeline from a pool thread.");
			Assert.IsTrue(main.RanOnMainThread,
				"A non-background importer touches Unity state; a caller on a pool thread must not drag it there.");
			Assert.IsFalse(background.RanOnMainThread);
			AssertResumedWhereTheBackendPutsIt(returnedOnMainThread);
			Assert.AreEqual(2, store.Count);
		});

		[UnityTest]
		public IEnumerator ImportAsync_CalledFromPoolThread_BackgroundOnly_Completes() => AsyncTest.Run(async () =>
		{
			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: true, new[] { Guid.NewGuid() }))
				.AddData(Blob())
				.Build();

			await PersistenceTask.SwitchToThreadPool();

			var store = await pipeline.ImportAsync();
			var returnedOnMainThread = PersistenceTask.IsMainThread;

			AssertResumedWhereTheBackendPutsIt(returnedOnMainThread);
			Assert.AreEqual(1, store.Count);
		});

		[UnityTest]
		public IEnumerator ImportAsync_RunTwice_ConvertsAgainIntoANewStore() => AsyncTest.Run(async () =>
		{
			var importer = new RecordingImporter(background: false);
			var payloads = new[] { Blob(), Blob(), Blob() };

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(importer)
				.AddDataRange(payloads)
				.Build();

			var first = await pipeline.ImportAsync();
			var second = await pipeline.ImportAsync();

			Assert.AreNotSame(first, second, "Each run must build its own store.");
			Assert.AreEqual(3, first.Count);
			Assert.AreEqual(3, second.Count);
			Assert.AreEqual(6, importer.Invocations, "A second run converts every payload again.");

			for (var i = 0; i < payloads.Length; i++)
			{
				Assert.AreEqual((SerializableGuid)payloads[i].Id, first[i].Identifier);
				Assert.AreEqual((SerializableGuid)payloads[i].Id, second[i].Identifier);
				Assert.AreNotSame(first[i], second[i], "The stores must not share shard instances.");
			}
		});

		[UnityTest]
		public IEnumerator ImportAsync_CancelledBeforeStart_ThrowsAndRunsNoImporter() => AsyncTest.Run(async () =>
		{
			var main = new BlobImporter(background: false, new[] { Guid.NewGuid() });
			var background = new BlobImporter(background: true, new[] { Guid.NewGuid() });

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(main)
				.AddImporter(background)
				.AddData(Blob())
				.Build();

			using var source = new CancellationTokenSource();
			source.Cancel();

			var cancelled = false;
			try { await pipeline.ImportAsync(source.Token); }
			catch (OperationCanceledException) { cancelled = true; }

			Assert.IsTrue(cancelled);
			Assert.IsFalse(main.Ran || background.Ran, "A cancelled run must not start any importer.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_ImporterProducesNothing_ReturnsEmptyStore() => AsyncTest.Run(async () =>
		{
			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new SilentImporter())
				.AddData(Blob())
				.Build()
				.ImportAsync();

			Assert.IsNotNull(store);
			Assert.AreEqual(0, store.Count);
		});

		[UnityTest]
		public IEnumerator ImportAsync_CapacityHintSmallerThanOutput_StillReturnsEveryShard() => AsyncTest.Run(async () =>
		{
			var payloads = new[] { Blob(), Blob(), Blob(), Blob(), Blob() };

			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new IdImporter())
				.AddDataRange(payloads)
				.WithOptions(new ImportOptions { CapacityHint = 1 })
				.Build()
				.ImportAsync();

			Assert.AreEqual(payloads.Length, store.Count, "The hint is a starting size, never a limit.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_OneImporterEmittingSeveralShardsPerPayload_KeepsThemAll() => AsyncTest.Run(async () =>
		{
			// One importer instance emits the same two ids per payload, so two payloads collide;
			// with one payload it must simply produce both shards.
			var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: true, ids))
				.AddData(Blob())
				.Build()
				.ImportAsync();

			Assert.AreEqual(3, store.Count);

			for (var i = 0; i < ids.Length; i++)
				Assert.AreEqual((SerializableGuid)ids[i], store[i].Identifier, "Shards keep the order the importer added them in.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_BackgroundAndSyncSteps_OrderBackgroundFirst() => AsyncTest.Run(async () =>
		{
			var syncId = Guid.NewGuid();
			var backgroundId = Guid.NewGuid();

			// Registered sync first, on purpose: the documented order is by group, not registration.
			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { syncId }))
				.AddImporter(new BlobImporter(background: true, new[] { backgroundId }))
				.AddData(Blob())
				.Build()
				.ImportAsync();

			Assert.AreEqual((SerializableGuid)backgroundId, store[0].Identifier,
				"Background steps drain first, then the main-thread steps.");
			Assert.AreEqual((SerializableGuid)syncId, store[1].Identifier);
		});

		[UnityTest]
		public IEnumerator ImportAsync_SeveralLegacyTypes_ConvertsEachWithItsOwnImporter() => AsyncTest.Run(async () =>
		{
			var blobId = Guid.NewGuid();

			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new OtherImporter())
				.AddImporter(new BlobImporter(background: false, new[] { blobId }))
				.AddData(new OtherLegacy { Value = 7 })
				.AddData(Blob())
				.AddData(new OtherLegacy { Value = 8 })
				.Build()
				.ImportAsync();

			Assert.AreEqual(3, store.Count);
			Assert.AreEqual(7, ((TestShard)store[0]).value, "Steps follow the order payload types were first added in.");
			Assert.AreEqual(8, ((TestShard)store[1]).value, "Payloads of one type stay together in their step.");
			Assert.AreEqual((SerializableGuid)blobId, store[2].Identifier);
		});

		[UnityTest]
		public IEnumerator ImportAsync_DuplicateIds_ThrowsNamingImporter() => AsyncTest.Run(async () =>
		{
			var shared = Guid.NewGuid();

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { shared }))
				.AddImporter(new BlobImporter(background: false, new[] { shared }))
				.AddData(Blob())
				.Build();

			var message = string.Empty;
			try { await pipeline.ImportAsync(); }
			catch (ArgumentException e) { message = e.Message; }

			StringAssert.Contains(nameof(BlobImporter), message,
				"A duplicate id must name the importer that produced it.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_DuplicateBetweenBackgroundAndSync_NamesTheSyncImporter() => AsyncTest.Run(async () =>
		{
			var collision = Guid.NewGuid();
			var payload = new LegacyBlob { Id = collision, Coins = 1 };

			// Background steps drain first, so the main-thread importer is the one found colliding.
			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new RecordingImporter(background: true))
				.AddImporter(new IdImporter())
				.AddData(payload)
				.Build();

			var message = string.Empty;
			try { await pipeline.ImportAsync(); }
			catch (ArgumentException e) { message = e.Message; }

			StringAssert.Contains(nameof(IdImporter), message);
		});

		[UnityTest]
		public IEnumerator ImportAsync_DuplicateWithinBackgroundBatch_NamesOffendingPayload() => AsyncTest.Run(async () =>
		{
			var collision = Guid.NewGuid();

			var payloads = new[]
			{
				new LegacyBlob { Id = collision, Coins = 1 },
				new LegacyBlob { Id = Guid.NewGuid(), Coins = 2 },
				new LegacyBlob { Id = Guid.NewGuid(), Coins = 3 },
				new LegacyBlob { Id = collision, Coins = 4 }
			};

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new IdImporter(background: true))
				.AddDataRange(payloads)
				.Build();

			var message = string.Empty;
			try { await pipeline.ImportAsync(); }
			catch (ArgumentException e) { message = e.Message; }

			StringAssert.Contains("payload 3 of 4", message,
				"A background batch must attribute a duplicate to its payload as a sync batch does.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_DuplicateWithSeveralShardsPerPayload_NamesOffendingPayload() => AsyncTest.Run(async () =>
		{
			// Each payload yields three shards with the same three ids, so the second payload's
			// first shard collides: sink index 3 belongs to payload 1, not to "payload 3".
			var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, ids))
				.AddDataRange(new[] { Blob(), Blob() })
				.Build();

			var message = string.Empty;
			try { await pipeline.ImportAsync(); }
			catch (ArgumentException e) { message = e.Message; }

			StringAssert.Contains("payload 1 of 2", message,
				"Payload attribution must count payloads, not shards.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_DuplicateIds_DisposesEveryProducedShard() => AsyncTest.Run(async () =>
		{
			var collision = Guid.NewGuid();
			var first = new DisposableShard(collision);
			var second = new DisposableShard(collision);
			var fromBackground = new DisposableShard(Guid.NewGuid());

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new DisposableImporter(background: false, first))
				.AddImporter(new DisposableImporter(background: false, second))
				.AddImporter(new DisposableImporter(background: true, fromBackground))
				.AddData(Blob())
				.Build();

			var threw = false;
			try { await pipeline.ImportAsync(); }
			catch (ArgumentException) { threw = true; }

			Assert.IsTrue(threw);
			Assert.AreEqual(1, first.DisposeCount, "The store never reaches the caller, so the pipeline must release it.");
			Assert.AreEqual(1, second.DisposeCount, "The rejected duplicate is nobody else's to release either.");
			Assert.AreEqual(1, fromBackground.DisposeCount);
		});

		[UnityTest]
		public IEnumerator ImportAsync_ImporterThrows_DisposesShardsOtherImportersProduced() => AsyncTest.Run(async () =>
		{
			var fromSync = new DisposableShard(Guid.NewGuid());
			var fromBackground = new DisposableShard(Guid.NewGuid());

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new DisposableImporter(background: false, fromSync))
				.AddImporter(new DisposableImporter(background: true, fromBackground))
				.AddImporter(new ThrowingImporter(background: false))
				.AddData(Blob())
				.Build();

			var threw = false;
			try { await pipeline.ImportAsync(); }
			catch (InvalidOperationException e) when (e.Message.Contains("importer boom")) { threw = true; }

			Assert.IsTrue(threw);
			Assert.AreEqual(1, fromSync.DisposeCount);
			Assert.AreEqual(1, fromBackground.DisposeCount);
		});

		[UnityTest]
		public IEnumerator ImportAsync_Succeeds_DisposesNothing() => AsyncTest.Run(async () =>
		{
			var shard = new DisposableShard(Guid.NewGuid());

			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new DisposableImporter(background: true, shard))
				.AddData(Blob())
				.Build()
				.ImportAsync();

			Assert.AreEqual(0, shard.DisposeCount, "A returned store belongs to the caller.");
			Assert.AreSame(shard, store[0]);
		});

		[UnityTest]
		public IEnumerator ImportAsync_SyncImporterThrows_SurfacesAndStillJoins() => AsyncTest.Run(async () =>
		{
			var background = new BlobImporter(background: true, new[] { Guid.NewGuid() });

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(background)
				.AddImporter(new ThrowingImporter(background: false))
				.AddData(Blob())
				.Build();

			var threw = false;
			try { await pipeline.ImportAsync(); }
			catch (InvalidOperationException e) when (e.Message.Contains("importer boom")) { threw = true; }

			Assert.IsTrue(threw, "A failing sync importer must surface its exception.");
			Assert.IsTrue(background.Ran, "Scheduled background work must still be joined, not orphaned.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_BackgroundImporterThrows_Surfaces() => AsyncTest.Run(async () =>
		{
			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new ThrowingImporter(background: true))
				.AddData(Blob())
				.Build();

			var threw = false;
			try { await pipeline.ImportAsync(); }
			catch (Exception e) when (e.ToString().Contains("importer boom")) { threw = true; }

			Assert.IsTrue(threw, "A failing background importer must surface its exception.");
		});

		[UnityTest]
		public IEnumerator ImportAsync_BothGroupsThrow_SurfacesBothFailures() => AsyncTest.Run(async () =>
		{
			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new ThrowingImporter(background: true))
				.AddImporter(new ThrowingImporter(background: false))
				.AddData(Blob())
				.Build();

			AggregateException caught = null;
			try { await pipeline.ImportAsync(); }
			catch (AggregateException e) { caught = e; }

			Assert.IsNotNull(caught, "Two independent failures must not be reduced to one.");
			Assert.AreEqual(2, caught.InnerExceptions.Count);
		});

		[UnityTest]
		public IEnumerator ImportAsync_Store_CanBeSavedThroughAnyManager() => AsyncTest.Run(async () =>
		{
			using var first = CreateManager(out _);
			using var second = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(new MemoryStorage()));
			var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

			var store = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, ids))
				.AddData(Blob())
				.Build()
				.ImportAsync();

			await first.SaveAsync("a", store);

			// Saving cleared the dirty flags; the second manager's layout holds nothing yet, so it
			// must still write every shard (the capture rule, not the dirty flag, decides).
			await second.SaveAsync("b", store);

			var fromFirst = await first.LoadAsStoreAsync("a");
			var fromSecond = await second.LoadAsStoreAsync("b");

			Assert.AreEqual(2, fromFirst.Count);
			Assert.AreEqual(2, fromSecond.Count);
			Assert.IsTrue(fromSecond.TryGet<TestShard>(ids[1], out var shard));
			Assert.AreEqual(101, shard.value);
		});

		#endregion

		#region Conversion committed through a SaveManager

		[UnityTest]
		public IEnumerator Import_RoundTripsAndLeavesLegacySourceIntact() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage);
			var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, ids))
				.AddData(Blob())
				.Build();

			var result = await pipeline.ImportAsync(manager, Slot);

			Assert.AreEqual(ImportStatus.Imported, result.Status);
			Assert.IsTrue(result.WasImported);
			Assert.AreEqual(2, result.ShardCount);
			Assert.IsNotNull(result.Store, "An imported run must hand back the store.");

			var loaded = await manager.LoadAsStoreAsync(Slot);
			Assert.AreEqual(2, loaded.Count, "Imported shards must be readable through a normal load.");

			for (var i = 0; i < ids.Length; i++)
			{
				Assert.IsTrue(loaded.TryGet<TestShard>(ids[i], out var shard), "Every imported id must load back.");
				Assert.AreEqual(100 + i, shard.value, "Imported values must survive the save.");
			}

			CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, storage.Data[LegacyKey],
				"The legacy source must never be modified or deleted by an import.");
		});

		[UnityTest]
		public IEnumerator Import_Committed_ClearsDirtyFlagsOnTheReturnedStore() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var id = Guid.NewGuid();

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { id }))
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			Assert.IsTrue(result.Store.TryGet<TestShard>(id, out var shard));
			Assert.IsFalse(shard.IsDirty, "The returned store is what was just saved, so it must be clean.");
		});

		[UnityTest]
		public IEnumerator Import_SecondRun_SkipsExistingSave() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage);

			await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { Guid.NewGuid() }))
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			var writesAfterFirst = storage.WriteCounts[Slot];
			var main = new BlobImporter(background: false, new[] { Guid.NewGuid() });
			var background = new BlobImporter(background: true, new[] { Guid.NewGuid() });

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(main)
				.AddImporter(background)
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			Assert.AreEqual(ImportStatus.SkippedExistingSave, result.Status);
			Assert.IsFalse(result.WasImported);
			Assert.IsNull(result.Store);
			Assert.AreEqual(0, result.ShardCount);
			Assert.AreEqual(writesAfterFirst, storage.WriteCounts[Slot], "A skipped import must not write.");
			Assert.IsFalse(main.Ran || background.Ran, "A skipped import must not run any importer.");
		});

		[UnityTest]
		public IEnumerator Import_SamePipelineSecondRun_SkipsExistingSave() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var importer = new RecordingImporter(background: false);

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(importer)
				.AddData(Blob())
				.Build();

			var first = await pipeline.ImportAsync(manager, Slot);
			var second = await pipeline.ImportAsync(manager, Slot);

			Assert.AreEqual(ImportStatus.Imported, first.Status);
			Assert.AreEqual(ImportStatus.SkippedExistingSave, second.Status,
				"Run-once is a property of the slot, so calling it on every startup is safe.");
			Assert.AreEqual(1, importer.Invocations);
		});

		[UnityTest]
		public IEnumerator Import_Overwrite_ReimportsOverExistingSave() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var oldId = Guid.NewGuid();
			var newIds = new[] { Guid.NewGuid(), Guid.NewGuid() };

			await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { oldId }))
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, newIds))
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot, overwrite: true);

			Assert.AreEqual(ImportStatus.Imported, result.Status);
			Assert.AreEqual(2, result.ShardCount);

			var loaded = await manager.LoadAsStoreAsync(Slot);
			Assert.AreEqual(2, loaded.Count, "The slot must hold the second import only.");
			Assert.IsFalse(loaded.Contains(oldId), "The first import's shard must be gone.");
			Assert.IsTrue(loaded.Contains(newIds[0]) && loaded.Contains(newIds[1]));
		});

		[UnityTest]
		public IEnumerator Import_OverwriteOnEmptySlot_Imports() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { Guid.NewGuid() }))
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot, overwrite: true);

			Assert.AreEqual(ImportStatus.Imported, result.Status);
			Assert.IsTrue(await manager.ExistsAsync(Slot));
		});

		[UnityTest]
		public IEnumerator Import_OtherSlotExists_StillImports() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new IdImporter())
				.AddData(Blob())
				.Build();

			await pipeline.ImportAsync(manager, "slot-a");
			var result = await pipeline.ImportAsync(manager, "slot-b");

			Assert.AreEqual(ImportStatus.Imported, result.Status, "The run-once check is per slot.");
			Assert.IsTrue(await manager.ExistsAsync("slot-a"));
			Assert.IsTrue(await manager.ExistsAsync("slot-b"));
		});

		[UnityTest]
		public IEnumerator Import_MultiFileLayout_WritesEveryShardFile() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));
			var payloads = new[] { Blob(), Blob(), Blob() };

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(new IdImporter(background: true))
				.AddDataRange(payloads)
				.Build()
				.ImportAsync(manager, Slot);

			Assert.AreEqual(3, result.ShardCount);
			Assert.AreEqual(4, storage.Data.Count, "One envelope plus one file per imported shard.");

			var loaded = await manager.LoadAsStoreAsync(Slot);

			for (var i = 0; i < payloads.Length; i++)
				Assert.IsTrue(loaded.Contains(payloads[i].Id));
		});

		[UnityTest]
		public IEnumerator Import_NullManager_ThrowsBeforeRunningImporters() => AsyncTest.Run(async () =>
		{
			var importer = new BlobImporter(background: false, new[] { Guid.NewGuid() });

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(importer)
				.AddData(Blob())
				.Build();

			ArgumentNullException caught = null;
			try { await pipeline.ImportAsync(null, Slot); }
			catch (ArgumentNullException e) { caught = e; }

			Assert.IsNotNull(caught);
			Assert.AreEqual("manager", caught.ParamName);
			Assert.IsFalse(importer.Ran);
		});

		[UnityTest]
		public IEnumerator Import_NullOrEmptySlot_ThrowsBeforeRunningImporters() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage);
			var importer = new BlobImporter(background: false, new[] { Guid.NewGuid() });

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(importer)
				.AddData(Blob())
				.Build();

			var writesBefore = storage.Data.Count;
			var rejected = 0;

			// overwrite: true skips the exists check, which is the path where a bad slot would
			// otherwise only be noticed after a full conversion.
			foreach (var slot in new[] { null, string.Empty })
			{
				foreach (var overwrite in new[] { false, true })
				{
					try { await pipeline.ImportAsync(manager, slot, overwrite); }
					catch (ArgumentNullException e) when (e.ParamName == "slot") { rejected++; }
				}
			}

			Assert.AreEqual(4, rejected);
			Assert.IsFalse(importer.Ran, "A bad slot must be rejected before any importer runs.");
			Assert.AreEqual(writesBefore, storage.Data.Count);
		});

		[UnityTest]
		public IEnumerator Import_CancelledBeforeStart_ThrowsAndWritesNothing() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage);
			var importer = new BlobImporter(background: false, new[] { Guid.NewGuid() });

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(importer)
				.AddData(Blob())
				.Build();

			using var source = new CancellationTokenSource();
			source.Cancel();

			var cancelled = false;
			try { await pipeline.ImportAsync(manager, Slot, overwrite: true, source.Token); }
			catch (OperationCanceledException) { cancelled = true; }

			Assert.IsTrue(cancelled);
			Assert.IsFalse(importer.Ran);
			Assert.IsFalse(storage.Data.ContainsKey(Slot));
		});

		[UnityTest]
		public IEnumerator Import_SaveFails_SurfacesAndDisposesTheStore() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new ThrowingSerializer(), new SingleFileSaveLayout(storage));
			var shard = new DisposableShard(Guid.NewGuid());

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new DisposableImporter(background: false, shard))
				.AddData(Blob())
				.Build();

			var threw = false;
			try { await pipeline.ImportAsync(manager, Slot); }
			catch (Exception e) when (e.ToString().Contains("serializer boom")) { threw = true; }

			Assert.IsTrue(threw, "A failed save must surface, not report a committed import.");
			Assert.AreEqual(1, shard.DisposeCount, "The caller never receives the store, so the pipeline releases it.");
			Assert.IsFalse(storage.Data.ContainsKey(Slot), "A failed import must not leave a slot behind.");
		});

		[UnityTest]
		public IEnumerator Import_ConversionFails_WritesNothing() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage);

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: true, new[] { Guid.NewGuid() }))
				.AddImporter(new ThrowingImporter(background: false))
				.AddData(Blob())
				.Build();

			var threw = false;
			try { await pipeline.ImportAsync(manager, Slot); }
			catch (InvalidOperationException e) when (e.Message.Contains("importer boom")) { threw = true; }

			Assert.IsTrue(threw);
			Assert.IsFalse(storage.Data.ContainsKey(Slot), "A failed conversion must never commit a partial import.");
			Assert.IsFalse(await manager.ExistsAsync(Slot));
		});

		[UnityTest]
		public IEnumerator Import_ImporterProducesNothing_CommitsAnEmptySave() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new SilentImporter())
				.AddData(Blob())
				.Build();

			var result = await pipeline.ImportAsync(manager, Slot);

			Assert.AreEqual(ImportStatus.Imported, result.Status);
			Assert.AreEqual(0, result.ShardCount);
			Assert.IsTrue(await manager.ExistsAsync(Slot),
				"An import that yields nothing still marks the slot adopted, so it does not rerun on every startup.");

			var again = await pipeline.ImportAsync(manager, Slot);
			Assert.AreEqual(ImportStatus.SkippedExistingSave, again.Status);
		});

		[UnityTest]
		public IEnumerator Import_BackgroundImporter_RunsOffMainThread() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var background = new BlobImporter(background: true, new[] { Guid.NewGuid() });
			var main = new BlobImporter(background: false, new[] { Guid.NewGuid() });

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(background)
				.AddImporter(main)
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			Assert.IsTrue(background.Ran && main.Ran);
			Assert.IsFalse(background.RanOnMainThread, "A background importer must run off the main thread.");
			Assert.IsTrue(main.RanOnMainThread, "A non-background importer must run on the main thread.");
			Assert.AreEqual(2, result.ShardCount, "Both groups' shards must reach the store.");
			Assert.IsTrue(PersistenceTask.IsMainThread, "The import must return on the main thread.");
		});

		[UnityTest]
		public IEnumerator Import_CalledFromPoolThread_ConvertsAndSavesOnMainThread() => AsyncTest.Run(async () =>
		{
			var serializer = new ThreadRecordingSerializer();
			using var manager = new SaveManager(serializer, new SingleFileSaveLayout(new MemoryStorage()));
			var main = new BlobImporter(background: false, new[] { Guid.NewGuid() });
			var background = new BlobImporter(background: true, new[] { Guid.NewGuid() });

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(main)
				.AddImporter(background)
				.AddData(Blob())
				.Build();

			await PersistenceTask.SwitchToThreadPool();

			var result = await pipeline.ImportAsync(manager, Slot);
			var returnedOnMainThread = PersistenceTask.IsMainThread;

			Assert.IsTrue(main.RanOnMainThread);
			Assert.AreEqual(2, serializer.SerializeCalls);
			Assert.IsTrue(serializer.AlwaysOnMainThread,
				"A serializer that does not support background work runs where SaveAsync started: the save must begin on the main thread.");
			AssertResumedWhereTheBackendPutsIt(returnedOnMainThread);
			Assert.AreEqual(ImportStatus.Imported, result.Status);
		});

		[UnityTest]
		public IEnumerator Import_SyncGroup_RunsInParallelWithBackgroundGroup() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			using var gate = new ManualResetEventSlim(false);
			var signalled = false;

			// The background importer blocks until the main-thread importer releases it. This only
			// completes if the sync group runs concurrently rather than after the pool group.
			var background = new BlobImporter(background: true, new[] { Guid.NewGuid() },
				onImport: () => signalled = gate.Wait(TimeSpan.FromSeconds(5)));

			var main = new BlobImporter(background: false, new[] { Guid.NewGuid() },
				onImport: () => gate.Set());

			await new ShardImportPipelineBuilder()
				.AddImporter(background)
				.AddImporter(main)
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			Assert.IsTrue(signalled, "Sync importers must run in parallel with scheduled background importers.");
		});

		[UnityTest]
		public IEnumerator Import_BatchesPayloadsOfTheSameTypeIntoOneStep() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var importer = new RecordingImporter(background: true);
			var payloads = new[] { Blob(), Blob(), Blob(), Blob() };

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(importer)
				.AddDataRange(payloads)
				.Build()
				.ImportAsync(manager, Slot);

			Assert.AreEqual(payloads.Length, importer.Invocations, "Every payload must be converted.");
			Assert.AreEqual(payloads.Length, result.ShardCount);
			Assert.AreEqual(1, importer.Sinks.Count,
				"Same-type payloads must share one batched step (one sink, one scheduled task) — not one step each.");
		});

		[UnityTest]
		public IEnumerator Import_AddDataAndAddDataRangeOfOneType_ShareOneStep() => AsyncTest.Run(async () =>
		{
			var importer = new RecordingImporter(background: false);

			var store = await new ShardImportPipelineBuilder()
				.AddImporter(importer)
				.AddData(Blob())
				.AddDataRange(new[] { Blob(), Blob() })
				.AddData(Blob())
				.Build()
				.ImportAsync();

			Assert.AreEqual(4, store.Count);
			Assert.AreEqual(4, importer.Invocations);
			Assert.AreEqual(1, importer.Sinks.Count, "However payloads of one type were added, they form one step.");
		});

		[UnityTest]
		public IEnumerator Import_MultipleImportersForSameType_AllRun() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var first = new BlobImporter(background: false, new[] { Guid.NewGuid() });
			var second = new BlobImporter(background: false, new[] { Guid.NewGuid() });

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(first)
				.AddImporter(second)
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			Assert.IsTrue(first.Ran && second.Ran, "Every importer registered for a type must run.");
			Assert.AreEqual(2, result.ShardCount);
		});

		[UnityTest]
		public IEnumerator Import_DuplicateWithinBatch_NamesOffendingPayload() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out var storage);
			var collision = Guid.NewGuid();

			// Payload 2 repeats payload 1's id.
			var payloads = new[]
			{
				new LegacyBlob { Id = Guid.NewGuid(), Coins = 1 },
				new LegacyBlob { Id = collision, Coins = 2 },
				new LegacyBlob { Id = collision, Coins = 3 }
			};

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new IdImporter())
				.AddDataRange(payloads)
				.Build();

			var message = string.Empty;
			try { await pipeline.ImportAsync(manager, Slot); }
			catch (ArgumentException e) { message = e.Message; }

			StringAssert.Contains(nameof(IdImporter), message);
			StringAssert.Contains("payload 2 of 3", message,
				"A duplicate inside a batch must identify which payload produced it.");
			Assert.IsFalse(storage.Data.ContainsKey(Slot), "A rejected import must not be committed.");
		});

		[UnityTest]
		public IEnumerator Import_StepOrderFollowsRegistrationOrder() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var firstId = Guid.NewGuid();
			var secondId = Guid.NewGuid();

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { firstId }))
				.AddImporter(new BlobImporter(background: false, new[] { secondId }))
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			Assert.AreEqual((SerializableGuid)firstId, result.Store[0].Identifier,
				"Steps must run in importer registration order.");
			Assert.AreEqual((SerializableGuid)secondId, result.Store[1].Identifier);
		});

		#endregion

		#region SaveManager.ImportAsync extension

		[UnityTest]
		public IEnumerator ManagerImportAsync_CommitsLikeThePipelineOverload() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: true, ids))
				.AddData(Blob())
				.Build();

			var result = await manager.ImportAsync(pipeline, Slot);

			Assert.AreEqual(ImportStatus.Imported, result.Status);
			Assert.AreEqual(2, result.ShardCount);

			var loaded = await manager.LoadAsStoreAsync(Slot);
			Assert.IsTrue(loaded.Contains(ids[0]) && loaded.Contains(ids[1]));
		});

		[UnityTest]
		public IEnumerator ManagerImportAsync_ExistingSave_SkipsUnlessOverwriting() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);
			var importer = new RecordingImporter(background: false);

			var pipeline = new ShardImportPipelineBuilder()
				.AddImporter(importer)
				.AddData(Blob())
				.Build();

			await manager.ImportAsync(pipeline, Slot);
			var skipped = await manager.ImportAsync(pipeline, Slot);
			var overwritten = await manager.ImportAsync(pipeline, Slot, overwrite: true);

			Assert.AreEqual(ImportStatus.SkippedExistingSave, skipped.Status);
			Assert.AreEqual(ImportStatus.Imported, overwritten.Status);
			Assert.AreEqual(2, importer.Invocations, "Only the first and the overwriting call convert.");
		});

		[Test]
		public void ManagerImportAsync_NullPipeline_Throws()
		{
			using var manager = CreateManager(out _);

			var exception = Assert.Throws<ArgumentNullException>(() => manager.ImportAsync(null, Slot));

			Assert.AreEqual("pipeline", exception.ParamName);
		}

		#endregion

		#region Builder

		[Test]
		public void Build_PayloadWithoutImporter_ThrowsNamingType()
		{
			var exception = Assert.Throws<InvalidOperationException>(() =>
				new ShardImportPipelineBuilder().AddData(Blob()).Build());

			StringAssert.Contains(nameof(LegacyBlob), exception.Message,
				"An unmatched payload type must be named.");
		}

		[Test]
		public void Build_SeveralPayloadTypesWithoutImporter_NamesEveryType()
		{
			var exception = Assert.Throws<InvalidOperationException>(() =>
				new ShardImportPipelineBuilder()
					.AddData(Blob())
					.AddData(new OtherLegacy())
					.Build());

			StringAssert.Contains(nameof(LegacyBlob), exception.Message);
			StringAssert.Contains(nameof(OtherLegacy), exception.Message,
				"Every unmatched type must be reported at once, not only the first.");
		}

		[UnityTest]
		public IEnumerator Build_ImporterWithoutPayload_WarnsButSucceeds() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(out _);

			LogAssert.Expect(LogType.Warning, new Regex(nameof(OtherImporter)));

			var result = await new ShardImportPipelineBuilder()
				.AddImporter(new BlobImporter(background: false, new[] { Guid.NewGuid() }))
				.AddImporter(new OtherImporter())   // registered, but no OtherLegacy payload added
				.AddData(Blob())
				.Build()
				.ImportAsync(manager, Slot);

			Assert.AreEqual(ImportStatus.Imported, result.Status,
				"An unused importer is a warning, not a failure.");
			Assert.AreEqual(1, result.ShardCount);
		});

		[Test]
		public void EmptyPipeline_Throws()
		{
			Assert.Throws<InvalidOperationException>(() => new ShardImportPipelineBuilder().Build());
		}

		[Test]
		public void Build_ImportersButNoPayload_Throws()
		{
			Assert.Throws<InvalidOperationException>(() =>
				new ShardImportPipelineBuilder()
					.AddImporter(new BlobImporter(background: false, new[] { Guid.NewGuid() }))
					.Build());
		}

		[Test]
		public void AddImporter_Null_Throws()
		{
			Assert.Throws<ArgumentNullException>(() =>
				new ShardImportPipelineBuilder().AddImporter<LegacyBlob>(null));
		}

		[Test]
		public void AddDataRange_Null_Throws()
		{
			Assert.Throws<ArgumentNullException>(() =>
				new ShardImportPipelineBuilder().AddDataRange<LegacyBlob>(null));
		}

		#endregion

		#region Deterministic ids

		[Test]
		public void DeterministicGuid_IsStableAcrossCallsAndDistinctPerKey()
		{
			var first = SerializableGuidExtensions.Compute("player/inventory");
			var again = SerializableGuidExtensions.Compute("player/inventory");
			var other = SerializableGuidExtensions.Compute("player/stats");

			Assert.AreEqual(first, again, "The same key must always yield the same id.");
			Assert.AreNotEqual(first, other, "Different keys must yield different ids.");
			Assert.AreNotEqual(SerializableGuid.Empty, first);
			Assert.AreEqual(first, SerializableGuidExtensions.Compute("player/inventory".AsSpan()),
				"String and span overloads must agree.");
		}

		[Test]
		public void DeterministicGuid_HandlesKeysLongerThanTheStackBuffer()
		{
			var key = new string('k', 512);

			Assert.AreEqual(SerializableGuidExtensions.Compute(key), SerializableGuidExtensions.Compute(key),
				"Long keys take the pooled-buffer path and must stay stable.");
		}

		#endregion
	}
}
