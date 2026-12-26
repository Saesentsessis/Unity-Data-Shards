using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
using Unity.Collections;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using ManagedSaveLayoutTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.ManagedSaveLayoutResult>;
using SaveLayoutTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using BoolTask = System.Threading.Tasks.Task<bool>;
using ManagedSaveLayoutTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.ManagedSaveLayoutResult>;
using SaveLayoutTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="SaveManager.TryLoadAsync"/>: every way a load can end has its status, and
	/// <see cref="SaveManager.LoadAsync"/> throws exactly what the result carries.
	/// </summary>
	public class TryLoadTests
	{
		private const string Slot = "slot";
		private const string Single = "single-file";
		private const string Multi = "multi-file";
		private const int FormatVersionOffset = 8;

		private static readonly string[] Layouts = { Single, Multi };
		private static readonly Guid First = new("11111111-2222-3333-4444-555555555555");
		private static readonly Guid Second = new("66666666-7777-8888-9999-aaaaaaaaaaaa");

		private string _directory;

		[SetUp]
		public void SetUp()
			=> _directory = Path.Combine(Path.GetTempPath(), "uds-tryload-" + Guid.NewGuid().ToString("N"));

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		#region Statuses

		[UnityTest]
		public IEnumerator TryLoad_SavedSlot_ReturnsCleanShards([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager(layout, new MemoryStorage());
			await manager.SaveAsync(Slot, Shards(5));

			LoadResult result = await manager.TryLoadAsync(Slot);

			Assert.AreEqual(LoadStatus.Loaded, result.Status);
			Assert.IsTrue(result.IsLoaded);
			Assert.IsNull(result.Exception);
			Assert.AreEqual(2, result.Shards.Count);
			Assert.AreEqual(5, ((TestShard)result.Shards[0]).value);
			Assert.IsFalse(result.Shards[0].IsDirty);
			Assert.IsFalse(result.WasMigrated);
			Assert.IsFalse(result.RecoveredFromCrash);
			Assert.DoesNotThrow(result.ThrowIfFailed);
		});

		[UnityTest]
		public IEnumerator TryLoad_NothingSaved_IsNotFound([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager(layout, new MemoryStorage());

			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.NotFound);
			await AssertLoadThrowsAsync<SaveNotFoundException>(manager);

			await manager.SaveAsync(Slot, Shards(1));
			AssertFailed(await manager.TryLoadVersionAsync(Slot, SlotVersionNames.Previous), LoadStatus.NotFound);
		});

		[Test]
		public void Default_Result_IsAnEmptyNotFound()
		{
			var result = default(LoadResult);

			Assert.AreEqual(LoadStatus.NotFound, result.Status);
			Assert.IsEmpty(result.Shards);
		}

		[UnityTest]
		public IEnumerator TryLoad_DamagedSave_IsCorrupted([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using SaveManager manager = CreateManager(layout, storage);
			await manager.SaveAsync(Slot, Shards(1));
			storage.Data[Slot][^1] ^= 0xFF;

			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.Corrupted);
			await AssertLoadThrowsAsync<SaveCorruptedException>(manager);
		});

		[UnityTest]
		public IEnumerator TryLoad_OtherFormatVersion_IsUnsupported([ValueSource(nameof(Layouts))] string layout,
			[Values(3, 99)] int version) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using SaveManager manager = CreateManager(layout, storage);
			await manager.SaveAsync(Slot, Shards(1));
			storage.Data[Slot][FormatVersionOffset] = (byte)version;
			EnvelopeCodec.PatchChecksum(storage.Data[Slot]);

			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.UnsupportedVersion);
		});

		[UnityTest]
		public IEnumerator TryLoad_ShardNewerThanItsClass_IsUnsupported() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateRetypingManager(
				static type => new SerializedType(type.TypeName, type.AssemblyName, type.SchemaVersion + 1));
			await manager.SaveAsync(Slot, Shards(1));

			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.UnsupportedVersion);
			await AssertLoadThrowsAsync<SaveCorruptedException>(manager);
		});

		[UnityTest]
		public IEnumerator TryLoad_TypeThisBuildLacks_IsDeserializationFailed() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateRetypingManager(
				static type => new SerializedType("Gone.Shard", type.AssemblyName, type.SchemaVersion));
			await manager.SaveAsync(Slot, Shards(1));

			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.DeserializationFailed);
			await AssertLoadThrowsAsync<InvalidOperationException>(manager);
		});

		[UnityTest]
		public IEnumerator TryLoad_SerializerThrows_IsDeserializationFailed([Values(false, true)] bool background)
			=> AsyncTest.Run(async () =>
		{
			using var manager = new SaveManager(new UnreadableSerializer(background),
				new SingleFileSaveLayout(new MemoryStorage()));
			await manager.SaveAsync(Slot, Shards(1));

			LoadResult result = await manager.TryLoadAsync(Slot);

			AssertFailed(result, LoadStatus.DeserializationFailed);
			Assert.IsInstanceOf<FormatException>(result.Exception);
			await AssertLoadThrowsAsync<FormatException>(manager);
		});

		[UnityTest]
		public IEnumerator TryLoad_StorageThrowsOnce_IsStorageFailedAndTheNextLoads(
			[ValueSource(nameof(Layouts))] string layout) => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using SaveManager manager = CreateManager(layout, storage);
			await manager.SaveAsync(Slot, Shards(1));
			storage.FailWhen(static (kind, _) => kind == FaultInjectingStorage.OperationKind.Read);

			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.StorageFailed);

			storage.Recover();
			Assert.IsTrue((await manager.TryLoadAsync(Slot)).IsLoaded);
		});

		[UnityTest]
		public IEnumerator TryLoad_ManagedLayoutThrows_ReturnsTheStatus() => AsyncTest.Run(async () =>
		{
			var layout = new ThrowingManagedLayout { Exception = new SaveNotFoundException("nothing") };
			using var manager = new SaveManager(new UnityJsonSerializer(), layout);

			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.NotFound);

			layout.Exception = new IOException("in use");
			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.StorageFailed);
		});

		#endregion

		#region Still thrown

		[UnityTest]
		public IEnumerator TryLoad_CancelledToken_Throws() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager(Single, new MemoryStorage());
			await manager.SaveAsync(Slot, Shards(1));
			using var source = new CancellationTokenSource();
			source.Cancel();

			Assert.IsInstanceOf<OperationCanceledException>(
				await CatchAsync(async () => await manager.TryLoadAsync(Slot, source.Token)));
		});

		[UnityTest]
		public IEnumerator TryLoad_StorageTimesOut_IsStorageFailed() => AsyncTest.Run(async () =>
		{
			var layout = new ThrowingManagedLayout { Exception = new OperationCanceledException("timed out") };
			using var manager = new SaveManager(new UnityJsonSerializer(), layout);

			AssertFailed(await manager.TryLoadAsync(Slot), LoadStatus.StorageFailed);
		});

		[UnityTest]
		public IEnumerator TryLoad_WrongCall_Throws() => AsyncTest.Run(async () =>
		{
			SaveManager manager = CreateManager(Single, new MemoryStorage());

			Assert.Throws<ArgumentNullException>(() => _ = manager.TryLoadAsync(null));
			Assert.Throws<ArgumentException>(() => _ = manager.TryLoadVersionAsync(Slot, "not a version"));

			manager.Dispose();
			Assert.IsInstanceOf<ObjectDisposedException>(
				await CatchAsync(async () => await manager.TryLoadAsync(Slot)));
		});

		#endregion

		#region Flags

		[UnityTest]
		public IEnumerator TryLoad_OldShard_IsMigratedUntilTheNextSave() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			var migrations = new MigrationRegistry();
			migrations.Register(new LegacyToModernMigration());

			using (SaveManager old = CreateManager(Single, storage))
				await old.SaveAsync(Slot, new List<IDataShard> { new LegacyShard(First, 7), new TestShard(Second, 1) });

			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage), migrations);
			LoadResult result = await manager.TryLoadAsync(Slot);

			Assert.IsTrue(result.WasMigrated);
			Assert.AreEqual(7, ((ModernShard)result.Shards[0]).points);

			await manager.SaveAsync(Slot, result.Shards);
			Assert.IsFalse((await manager.TryLoadAsync(Slot)).WasMigrated);
		});

		[UnityTest]
		public IEnumerator TryLoad_CrashDuringTheLastWrite_IsRecoveredUntilTheNextSave(
			[ValueSource(nameof(Layouts))] string layout, [Values(false, true)] bool transformed)
			=> AsyncTest.Run(async () =>
		{
			using (SaveManager before = CreateManager(layout, CreateFileStorage(transformed)))
				await before.SaveAsync(Slot, Shards(1));

			InterruptWrite();
			IStorage storage = CreateFileStorage(transformed);
			using SaveManager manager = CreateManager(layout, storage);

			// A load screen reads the slot first, which already puts the file back.
			using (NativeArray<byte> data = (await storage.TryReadAsync(Slot, Allocator.Persistent)).Data)
				Assert.IsTrue(data.IsCreated);

			LoadResult result = await manager.TryLoadAsync(Slot);

			Assert.IsTrue(result.RecoveredFromCrash);
			Assert.AreEqual(1, ((TestShard)result.Shards[0]).value);

			await manager.SaveAsync(Slot, Shards(2));
			Assert.IsFalse((await manager.TryLoadAsync(Slot)).RecoveredFromCrash);
		});

		[UnityTest]
		public IEnumerator Read_RecoveredKey_IsForgottenOnceItChanges([Values] Change change)
			=> AsyncTest.Run(async () =>
		{
			var storage = new FileStorage(_directory);
			using var data = new NativeArray<byte>(new byte[] { 1, 2, 3 }, Allocator.Persistent);
			storage.Write(Slot, data);
			InterruptWrite();

			Assert.IsTrue(IsRecovered(storage, Slot));
			Assert.IsTrue(IsRecovered(storage, Slot), "every read reports it until the key changes");

			switch (change)
			{
				case Change.Write: storage.Write(Slot, data); break;
				case Change.WriteAsync: await storage.WriteAsync(Slot, data); break;
				case Change.WriteKeepingPrevious: storage.WriteKeepingPrevious(Slot, data, "kept"); break;
				case Change.WriteKeepingPreviousAsync:
					await storage.WriteKeepingPreviousAsync(Slot, data, "kept");
					break;
				case Change.Delete: storage.Delete(Slot); break;
				case Change.DeleteAsync: await storage.DeleteAsync(Slot); break;
				case Change.MoveAway: await storage.MoveAsync(Slot, "moved"); break;
				case Change.CopyOver:
					storage.Write("other", data);
					await storage.CopyAsync("other", Slot);
					break;
			}

			// Through another instance, so only the change above can have made this one forget.
			new FileStorage(_directory).Write(Slot, data);
			Assert.IsFalse(IsRecovered(storage, Slot));
		});

		#endregion

		#region As a store

		[UnityTest]
		public IEnumerator TryLoadAsStore_ChangedShard_IsTheOnlyOneSaved() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using SaveManager manager = CreateManager(Multi, storage);
			await manager.SaveAsync(Slot, Shards(1));

			LoadResult result = await manager.TryLoadAsStoreAsync(Slot);
			ShardStore store = result.Shards.AsShardStore();
			Assert.AreSame(result.Shards, store);

			var changed = (TestShard)store[0];
			changed.value = 2;
			changed.MarkDirty();
			storage.WriteCounts.Clear();
			await manager.SaveAsync(Slot, store);

			Assert.AreEqual(2, storage.WriteCounts.Count, "one shard file and the envelope");
		});

		[UnityTest]
		public IEnumerator TryLoadAsStore_NothingSaved_IsNotFound() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager(Single, new MemoryStorage());

			AssertFailed(await manager.TryLoadAsStoreAsync(Slot), LoadStatus.NotFound);
		});

		#endregion

		#region Helpers

		private static List<IDataShard> Shards(int value)
			=> new() { new TestShard(First, value), new TestShard(Second, 100) };

		private static SaveManager CreateManager(string layout, IStorage storage)
		{
			ISaveLayout saveLayout = layout == Multi
				? new MultiFileSaveLayout(storage)
				: new SingleFileSaveLayout(storage);

			return new SaveManager(new UnityJsonSerializer(), saveLayout);
		}

		private static SaveManager CreateRetypingManager(Func<SerializedType, SerializedType> retype)
			=> new(new UnityJsonSerializer(), new RetypingLayout(new SingleFileSaveLayout(new MemoryStorage()), retype));

		private IStorage CreateFileStorage(bool transformed)
		{
			var files = new FileStorage(_directory);
			return transformed ? new TransformStorage(files, new XorTransform(0x5A3C96E1u)) : files;
		}

		/// <summary>What a crash between a write's two renames leaves: the previous file, as <c>.bak</c>.</summary>
		private void InterruptWrite()
		{
			string live = Path.Combine(_directory, Slot + ".save");
			File.Move(live, live + ".bak");
		}

		private static bool IsRecovered(FileStorage storage, string key)
		{
			using StorageReadResult read = storage.TryRead(key, Allocator.Persistent);
			Assert.IsTrue(read.Found);
			return read.RecoveredFromCrash;
		}

		private static void AssertFailed(in LoadResult result, LoadStatus status)
		{
			Assert.AreEqual(status, result.Status, result.Exception?.ToString());
			Assert.IsFalse(result.IsLoaded);
			Assert.IsEmpty(result.Shards);
			Assert.IsNotNull(result.Exception);
		}

		private static async TaskType AssertLoadThrowsAsync<T>(SaveManager manager) where T : Exception
			=> Assert.IsInstanceOf<T>(await CatchAsync(async () => await manager.LoadAsync(Slot)));

		private static async System.Threading.Tasks.Task<Exception> CatchAsync(Func<TaskType> action)
		{
			try
			{
				await action();
				return null;
			}
			catch (Exception exception)
			{
				return exception;
			}
		}

		public enum Change
		{
			Write,
			WriteAsync,
			WriteKeepingPrevious,
			WriteKeepingPreviousAsync,
			Delete,
			DeleteAsync,
			MoveAway,
			CopyOver,
		}

		/// <summary>Changes the stored type names and versions on their way out, as another build's save has them.</summary>
		private sealed class RetypingLayout : ISaveLayout
		{
			private readonly ISaveLayout _inner;
			private readonly Func<SerializedType, SerializedType> _retype;

			public RetypingLayout(ISaveLayout inner, Func<SerializedType, SerializedType> retype)
			{
				_inner = inner;
				_retype = retype;
			}

			public bool RequiresFullSnapshot => _inner.RequiresFullSnapshot;

			public int HeaderReservation(in SaveEnvelope envelope, int blobCount)
				=> _inner.HeaderReservation(envelope, blobCount);

			public TaskType WriteAsync(string slot, SaveEnvelope envelope, NativeArray<byte> payload,
				NativeArray<ShardBlobRange> ranges, CancellationToken cancellation = default)
				=> _inner.WriteAsync(slot, envelope, payload, ranges, cancellation);

			public async SaveLayoutTask ReadAsync(string slot, Allocator allocator,
				CancellationToken cancellation = default)
			{
				SaveLayoutResult result = await _inner.ReadAsync(slot, allocator, cancellation);

				for (var i = 0; i < result.Envelope.TypeCount; i++)
					result.Envelope.TypesArray[i] = _retype(result.Envelope.TypesArray[i]);

				return result;
			}

			public BoolTask ExistsAsync(string slot, CancellationToken cancellation = default)
				=> _inner.ExistsAsync(slot, cancellation);

			public TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
				=> _inner.DeleteAsync(slot, cancellation);

			public void Dispose() => _inner.Dispose();
		}

		/// <summary>A managed layout whose reads throw <see cref="Exception"/>.</summary>
		private sealed class ThrowingManagedLayout : IManagedSaveLayout
		{
			public Exception Exception;

			public bool RequiresFullSnapshot => true;

			public TaskType WriteAsync(string slot, SaveEnvelope envelope, ReadOnlyMemory<byte> payload,
				ReadOnlyMemory<ShardBlobRange> ranges, CancellationToken cancellation = default)
				=> throw new NotSupportedException();

			public ManagedSaveLayoutTask ReadAsync(string slot, CancellationToken cancellation = default)
				=> throw Exception;

			public BoolTask ExistsAsync(string slot, CancellationToken cancellation = default)
				=> throw new NotSupportedException();

			public TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
				=> throw new NotSupportedException();

			public void Dispose()
			{
			}
		}

		/// <summary>Writes like the JSON serializer and can't read anything back.</summary>
		private sealed class UnreadableSerializer : ISerializer
		{
			private readonly UnityJsonSerializer _inner = new();

			public UnreadableSerializer(bool background) => SupportsBackgroundSerialization = background;

			public bool SupportsBackgroundSerialization { get; }

			public void Serialize(object value, Type type, IBufferWriter<byte> writer)
				=> _inner.Serialize(value, type, writer);

			public object Deserialize(ReadOnlySpan<byte> data, Type type) => throw new FormatException("unreadable");
		}

		#endregion
	}
}
