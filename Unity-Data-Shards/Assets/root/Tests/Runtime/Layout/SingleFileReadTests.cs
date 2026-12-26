using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Loading a single-file slot copies nothing: the file read from storage is the result's buffer and the
	/// payload is a view into its tail. Until 0.8.0 the payload was copied into a second buffer.
	/// </summary>
	public class SingleFileReadTests
	{
		private const string Slot = "single-read-slot";

		/// <summary>
		/// Forwards to a <see cref="MemoryStorage"/>, recording the allocator each read asked for and keeping a
		/// copy of the array it handed out, so a test can tell whether that array was released.
		/// </summary>
		private sealed class RecordingStorage : IStorage
		{
			public readonly MemoryStorage Inner = new();
			public Allocator LastAllocator;
			public NativeArray<byte> LastRead;

			public async StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
			{
				LastAllocator = allocator;
				var result = await Inner.TryReadAsync(key, allocator, cancellation);
				LastRead = result.Data;
				return result;
			}

			public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
				=> Inner.WriteAsync(key, data, cancellation);

			public BoolTask ExistsAsync(string key, CancellationToken cancellation = default) => Inner.ExistsAsync(key, cancellation);

			public TaskType DeleteAsync(string key, CancellationToken cancellation = default) => Inner.DeleteAsync(key, cancellation);

			public void Dispose() { }
		}

		private static bool IsReleased(NativeArray<byte> array)
		{
			// With collection checks on (the Editor), touching a released array throws.
			try
			{
				_ = array[0];
				return false;
			}
			catch (ObjectDisposedException)
			{
				return true;
			}
			catch (InvalidOperationException)
			{
				return true;
			}
		}

		private static async TaskType SaveInto(RecordingStorage storage, int count)
		{
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, CreateShards(count));
		}

		private static List<IDataShard> CreateShards(int count)
		{
			var shards = new List<IDataShard>(count);

			for (var i = 0; i < count; i++)
				shards.Add(new TestShard(Guid.NewGuid(), i, $"shard-{i}"));

			return shards;
		}

		private static unsafe long Address(NativeArray<byte> array) => (long)array.GetUnsafeReadOnlyPtr();

		[UnityTest]
		public IEnumerator Read_PayloadIsTheTailOfTheFileNotACopy([Values(0, 1, 40)] int count) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			var layout = new SingleFileSaveLayout(storage);

			using (var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage)))
				await manager.SaveAsync(Slot, CreateShards(count));

			var result = await layout.ReadAsync(Slot, Allocator.Persistent);

			try
			{
				Assert.IsTrue(result.Owner.IsCreated, "The result must own the file it read.");
				Assert.AreEqual(storage.Data[Slot].Length, result.Owner.Length, "The owned buffer is the whole file.");

				if (result.Payload.Length > 0)
					Assert.AreEqual(Address(result.Owner) + result.Owner.Length - result.Payload.Length, Address(result.Payload),
						"The payload must be a view into the end of the file, not a second buffer.");
				else
					Assert.AreEqual(0, count);
			}
			finally
			{
				result.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator Read_InTheCallersAllocator_RoundTripsThroughTheManager(
			[Values(Allocator.Persistent, Allocator.TempJob)] Allocator allocator) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			var shards = CreateShards(5);

			using (var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage)))
				await manager.SaveAsync(Slot, shards);

			var layout = new SingleFileSaveLayout(storage);
			var result = await layout.ReadAsync(Slot, allocator);
			result.Dispose();

			using var reader = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			var loaded = (await reader.LoadAsync(Slot)).AsShardStore();

			Assert.AreEqual(5, loaded.Count);

			foreach (var original in shards)
			{
				Assert.IsTrue(loaded.TryGet<TestShard>(original.Identifier, out var restored));
				Assert.AreEqual(((TestShard)original).text, restored.text);
			}
		});

		[UnityTest]
		public IEnumerator Read_AsksStorageForTheCallersAllocator(
			[Values(Allocator.Persistent, Allocator.TempJob)] Allocator allocator) => AsyncTest.Run(async () =>
		{
			var storage = new RecordingStorage();
			await SaveInto(storage, 3);

			var result = await new SingleFileSaveLayout(storage).ReadAsync(Slot, allocator);
			result.Dispose();

			// The file becomes the result's buffer, so it must be read in the allocator the caller will free it with.
			Assert.AreEqual(allocator, storage.LastAllocator);
		});

#if ENABLE_UNITY_COLLECTIONS_CHECKS
		[UnityTest]
		public IEnumerator Read_KeepsTheFileUntilTheResultIsDisposed() => AsyncTest.Run(async () =>
		{
			var storage = new RecordingStorage();
			await SaveInto(storage, 3);

			var result = await new SingleFileSaveLayout(storage).ReadAsync(Slot, Allocator.Persistent);

			Assert.IsFalse(IsReleased(storage.LastRead), "The payload is a view into the file: it must outlive the read.");

			result.Dispose();

			Assert.IsTrue(IsReleased(storage.LastRead), "Disposing the result must release the file it owns.");
		});

		[UnityTest]
		public IEnumerator Read_ThatFailsToUnpack_ReleasesTheFile() => AsyncTest.Run(async () =>
		{
			var storage = new RecordingStorage();
			await SaveInto(storage, 3);
			storage.Inner.Data[Slot][20] ^= 0xFF;

			SaveCorruptedException corrupted = null;

			try { await new SingleFileSaveLayout(storage).ReadAsync(Slot, Allocator.Persistent); }
			catch (SaveCorruptedException exception) { corrupted = exception; }

			Assert.IsNotNull(corrupted);
			Assert.IsTrue(IsReleased(storage.LastRead), "No result owns the file when unpacking fails, so the read must release it.");
		});
#endif

		// Not left to GetSubArray: its check exists only under ENABLE_UNITY_COLLECTIONS_CHECKS, and a
		// Windows player built the view past the end without complaint.
		[TestCase(10, 16)]
		[TestCase(17, 0)]
		[TestCase(-1, 4)]
		[TestCase(0, -1)]
		[TestCase(8, int.MaxValue)]
		[TestCase(int.MaxValue, 8)]
		public void ViewConstructor_OutOfRange_ThrowsAndLeavesTheBufferToTheCaller(int offset, int length)
		{
			var buffer = new NativeArray<byte>(16, Allocator.Persistent);
			var ranges = new NativeArray<ShardBlobRange>(0, Allocator.Persistent);

			try
			{
				Assert.Throws<ArgumentOutOfRangeException>(() => _ = new SaveLayoutResult(default, buffer, offset, length, ranges));
				Assert.IsTrue(buffer.IsCreated, "A result that was never built owns nothing.");
				Assert.DoesNotThrow(() => _ = buffer[15]);
			}
			finally
			{
				buffer.Dispose();
				ranges.Dispose();
			}
		}

		[TestCase(0, 16)]
		[TestCase(4, 12)]
		[TestCase(16, 0)]
		[TestCase(0, 0)]
		public void ViewConstructor_RangeTouchingTheBufferEdges_IsAccepted(int offset, int length)
		{
			var buffer = new NativeArray<byte>(16, Allocator.Persistent);
			for (var i = 0; i < buffer.Length; i++)
				buffer[i] = (byte)i;

			var result = new SaveLayoutResult(default, buffer, offset, length,
				new NativeArray<ShardBlobRange>(0, Allocator.Persistent));

			try
			{
				Assert.AreEqual(length, result.Payload.Length);
				if (length > 0)
					Assert.AreEqual((byte)(offset + length - 1), result.Payload[length - 1]);
			}
			finally
			{
				result.Dispose();
			}
		}

		[Test]
		public void Dispose_OfAViewResult_ReleasesTheOwnerOnce()
		{
			var buffer = new NativeArray<byte>(64, Allocator.Persistent);
			var ranges = new NativeArray<ShardBlobRange>(0, Allocator.Persistent);
			var result = new SaveLayoutResult(default, buffer, 48, 16, ranges);

			Assert.AreEqual(16, result.Payload.Length);

			// Disposing the view itself would throw; the result must release the owner instead, and a
			// second Dispose must find nothing left to release.
			Assert.DoesNotThrow(() => result.Dispose());
			Assert.DoesNotThrow(() => result.Dispose());
			Assert.IsFalse(result.Owner.IsCreated);
		}

		[Test]
		public void Dispose_OfAnOwnedPayload_StillReleasesIt()
		{
			// The original constructor, used by layouts that assemble the payload themselves (multi-file).
			var payload = new NativeArray<byte>(8, Allocator.Persistent);
			var result = new SaveLayoutResult(default, payload, new NativeArray<ShardBlobRange>(0, Allocator.Persistent));

			Assert.IsFalse(result.Owner.IsCreated);
			result.Dispose();
			Assert.IsFalse(result.Payload.IsCreated);
		}
	}
}
