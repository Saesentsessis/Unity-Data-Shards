using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using ByteArrayTask = Cysharp.Threading.Tasks.UniTask<byte[]>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using ByteArrayTask = System.Threading.Tasks.Task<byte[]>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	public class TransformStorageTests
	{
		private const string Key = "transform-slot";

		#region Test doubles

		/// <summary>
		/// Prepends a tag on Apply and verifies it on Reverse. Chaining two with different tags makes
		/// ordering self-checking: if the chain reverses in the wrong order the assert fires inside
		/// the transform, so a passing test genuinely proves the order rather than just the result.
		/// </summary>
		private sealed class TaggedPrefixTransform : IStorageTransform
		{
			private readonly byte _tag;

			public TaggedPrefixTransform(byte tag) => _tag = tag;

			public void Apply(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				var span = dst.GetSpan(src.Length + 1);
				span[0] = _tag;
				src.CopyTo(span[1..]);
				dst.Advance(src.Length + 1);
			}

			public void Reverse(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				Assert.Greater(src.Length, 0, $"Transform 0x{_tag:x2} reversed an empty buffer.");
				Assert.AreEqual(_tag, src[0],
					$"Transform 0x{_tag:x2} saw tag 0x{src[0]:x2} — the chain reversed in the wrong order.");

				var body = src[1..];
				body.CopyTo(dst.GetSpan(body.Length));
				dst.Advance(body.Length);
			}
		}

		/// <summary>Doubles every byte, so the chain has to cope with a transform that grows its input.</summary>
		private sealed class DuplicateBytesTransform : IStorageTransform
		{
			public void Apply(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				var span = dst.GetSpan(src.Length * 2);

				for (var i = 0; i < src.Length; i++)
				{
					span[i * 2] = src[i];
					span[i * 2 + 1] = src[i];
				}

				dst.Advance(src.Length * 2);
			}

			public void Reverse(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				Assert.AreEqual(0, src.Length % 2, "Duplicated payload must have an even length.");

				var span = dst.GetSpan(src.Length / 2);

				for (var i = 0; i < src.Length; i += 2)
				{
					Assert.AreEqual(src[i], src[i + 1], $"Duplicated pair at {i} does not match.");
					span[i / 2] = src[i];
				}

				dst.Advance(src.Length / 2);
			}
		}

		/// <summary>Counts invocations, to assert the per-storage-key contract on multi-file layouts.</summary>
		private sealed class CountingTransform : IStorageTransform
		{
			public int ApplyCalls;
			public int ReverseCalls;

			public void Apply(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				ApplyCalls++;
				Passthrough(src, dst);
			}

			public void Reverse(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				ReverseCalls++;
				Passthrough(src, dst);
			}

			private static void Passthrough(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				src.CopyTo(dst.GetSpan(src.Length));
				dst.Advance(src.Length);
			}
		}

		/// <summary>
		/// Holds every write open until <see cref="Release"/> and only then copies the bytes it was
		/// handed, as <c>FileStorage</c> does when it writes from the buffer on a pool thread. A buffer
		/// that something else reused while the write was in flight shows up as the wrong bytes.
		/// </summary>
		private sealed class DeferredCopyStorage : IStorage
		{
			public readonly MemoryStorage Inner = new();
			public int WritesStarted;
			public bool Disposed;

			private readonly System.Threading.Tasks.TaskCompletionSource<bool> _release = new();

			public void Release() => _release.TrySetResult(true);

			public async TaskType WriteAsync(string key, NativeArray<byte> data, System.Threading.CancellationToken cancellation = default)
			{
				WritesStarted++;
				await _release.Task;
				await Inner.WriteAsync(key, data, cancellation);
			}

			public StorageReadTask TryReadAsync(string key, Allocator allocator, System.Threading.CancellationToken cancellation = default)
				=> Inner.TryReadAsync(key, allocator, cancellation);

			public BoolTask ExistsAsync(string key, System.Threading.CancellationToken cancellation = default)
				=> Inner.ExistsAsync(key, cancellation);

			public TaskType DeleteAsync(string key, System.Threading.CancellationToken cancellation = default)
				=> Inner.DeleteAsync(key, cancellation);

			public void Dispose() => Disposed = true;
		}

		#endregion

		#region Helpers

		/// <summary>Fixed 32-byte key: tests must be deterministic, so no RNG here.</summary>
		private static byte[] TestKey()
		{
			var key = new byte[32];

			for (var i = 0; i < key.Length; i++)
				key[i] = (byte)(i * 7 + 1);

			return key;
		}

		private static byte[] Payload(int length, int seed = 0)
		{
			var bytes = new byte[length];

			for (var i = 0; i < length; i++)
				bytes[i] = (byte)((i * 31 + seed) % 251);

			return bytes;
		}

		private static async TaskType WriteAsync(IStorage storage, string key, byte[] bytes)
		{
			var data = new NativeArray<byte>(bytes, Allocator.Persistent);

			try
			{
				await storage.WriteAsync(key, data);
			}
			finally
			{
				data.Dispose();
			}
		}

		private static async ByteArrayTask ReadAsync(IStorage storage, string key)
		{
			var result = await storage.TryReadAsync(key, Allocator.Persistent);

			if (result.Found == false)
				return null;

			try
			{
				return result.Data.ToArray();
			}
			finally
			{
				result.Data.Dispose();
			}
		}

		#endregion

		[UnityTest]
		public IEnumerator NoTransforms_PassThroughUntouched() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner);
			var payload = Payload(64);

			await WriteAsync(storage, Key, payload);

			CollectionAssert.AreEqual(payload, inner.Data[Key],
				"With no transforms the inner storage must receive the bytes verbatim.");
			CollectionAssert.AreEqual(payload, await ReadAsync(storage, Key));
		});

		[UnityTest]
		public IEnumerator SingleTransform_RoundTrips() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner, new TaggedPrefixTransform(0xAA));
			var payload = Payload(128);

			await WriteAsync(storage, Key, payload);

			Assert.AreEqual(payload.Length + 1, inner.Data[Key].Length, "The tag must reach storage.");
			Assert.AreEqual(0xAA, inner.Data[Key][0]);
			CollectionAssert.AreEqual(payload, await ReadAsync(storage, Key));
		});

		[UnityTest]
		public IEnumerator TwoTransforms_ApplyInOrder_ReverseInReverse() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner,
				new TaggedPrefixTransform(0xA1),
				new TaggedPrefixTransform(0xB2));

			var payload = Payload(32);
			await WriteAsync(storage, Key, payload);

			var atRest = inner.Data[Key];

			// Declaration order applies first, so its tag ends up innermost.
			Assert.AreEqual(0xB2, atRest[0], "The last transform's tag must be outermost at rest.");
			Assert.AreEqual(0xA1, atRest[1], "The first transform's tag must sit beneath it.");
			CollectionAssert.AreEqual(payload, atRest[2..]);

			CollectionAssert.AreEqual(payload, await ReadAsync(storage, Key));
		});

		[UnityTest]
		public IEnumerator ThreeTransforms_PingPongBuffersStayCorrect() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner,
				new TaggedPrefixTransform(0x01),
				new TaggedPrefixTransform(0x02),
				new TaggedPrefixTransform(0x03));

			var payload = Payload(256);
			await WriteAsync(storage, Key, payload);

			// Three steps force the front/back arenas to rotate rather than just swap once.
			Assert.AreEqual(payload.Length + 3, inner.Data[Key].Length);
			CollectionAssert.AreEqual(payload, await ReadAsync(storage, Key));
		});

		[UnityTest]
		public IEnumerator RepeatedWrites_LargeThenSmall_DoNotBleedStaleBytes() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner, new TaggedPrefixTransform(0x7F));

			var large = Payload(4096, seed: 1);
			var small = Payload(16, seed: 2);

			await WriteAsync(storage, Key, large);
			await WriteAsync(storage, Key, small);

            // The arenas are reused across calls; without the Clear() the second write would carry
            // the tail of the first.
			Assert.AreEqual(small.Length + 1, inner.Data[Key].Length,
				"A smaller second write must not inherit the previous payload's length.");
			CollectionAssert.AreEqual(small, await ReadAsync(storage, Key));
		});

		[UnityTest]
		public IEnumerator SizeChangingTransform_RoundTrips() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner, new DuplicateBytesTransform());
			var payload = Payload(100);

			await WriteAsync(storage, Key, payload);

			Assert.AreEqual(payload.Length * 2, inner.Data[Key].Length);
			CollectionAssert.AreEqual(payload, await ReadAsync(storage, Key));
		});

		[UnityTest]
		public IEnumerator MixedGrowAndShrink_RoundTrips() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner,
				new DuplicateBytesTransform(),
				new TaggedPrefixTransform(0x5C),
				new DuplicateBytesTransform());

			var payload = Payload(48);
			await WriteAsync(storage, Key, payload);

			CollectionAssert.AreEqual(payload, await ReadAsync(storage, Key));
		});

		[UnityTest]
		public IEnumerator MissingKey_ReportsNotFound() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner, new TaggedPrefixTransform(0x11));

			var result = await storage.TryReadAsync("absent", Allocator.Persistent);

			Assert.IsFalse(result.Found, "A missing key must report NotFound, not run the reverse chain.");
		});

		[UnityTest]
		public IEnumerator ExistsAndDelete_DelegateToInner() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner, new TaggedPrefixTransform(0x22));

			await WriteAsync(storage, Key, Payload(8));

			Assert.IsTrue(await storage.ExistsAsync(Key));

			await storage.DeleteAsync(Key);

			Assert.IsFalse(await storage.ExistsAsync(Key));
			Assert.IsFalse(inner.Data.ContainsKey(Key), "Delete must reach the inner storage.");
		});

		[Test]
		public void Dispose_CascadesToInnerStorage()
		{
			var inner = new MemoryStorage();
			// Not a `using`: disposing exactly once, explicitly, is what this test is asserting.
			var storage = new TransformStorage(inner, new TaggedPrefixTransform(0x33));

			storage.Dispose();

			Assert.IsTrue(inner.Disposed, "Disposing the decorator must dispose the storage it wraps.");
		}

		/// <summary>Counts Dispose calls so the ownership rule can be asserted rather than assumed.</summary>
		private sealed class DisposableTransform : IStorageTransform, IDisposable
		{
			public int DisposeCount;

			public void Apply(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				src.CopyTo(dst.GetSpan(src.Length));
				dst.Advance(src.Length);
			}

			public void Reverse(ReadOnlySpan<byte> src, IBufferWriter<byte> dst) => Apply(src, dst);

			public void Dispose() => DisposeCount++;
		}

		[Test]
		public void Dispose_DisposesItsTransforms()
		{
			// A transform belongs to exactly one storage — sharing is prohibited because the scratch
			// state transforms carry is per-operation — so ownership is unambiguous and the chain is
			// released with the storage. Without this a XorTransform's native pattern buffer and an
			// AesCbcHmacTransform's cipher would leak on every chain that was ever built.
			var transform = new DisposableTransform();

			using (new TransformStorage(new MemoryStorage(), transform))
			{
			}

			Assert.AreEqual(1, transform.DisposeCount, "The storage owns its chain and must release it.");
		}

		[Test]
		public void Dispose_DisposesEveryTransformInTheChain()
		{
			var first = new DisposableTransform();
			var second = new DisposableTransform();

			using (new TransformStorage(new MemoryStorage(), first, second))
			{
			}

			Assert.AreEqual(1, first.DisposeCount);
			Assert.AreEqual(1, second.DisposeCount, "A later transform must not be skipped.");
		}

		[Test]
		public void Constructor_RejectsNullTransformElement()
		{
			// Caught at construction rather than as a NullReferenceException on the first save.
			Assert.Throws<ArgumentNullException>(() =>
				new TransformStorage(new MemoryStorage(), new XorTransform(0x11), null));
		}

		[Test]
		public void Constructor_ReleasesWhatItWasHanded_WhenItThrows()
		{
			var inner = new MemoryStorage();
			var transform = new DisposableTransform();

			// Written the way a caller actually writes it: the arguments are constructed inline, so
			// when the constructor throws there is no reference left to dispose them through. The
			// storage owns them either way, so a failed construction has to release them or their
			// native buffers leak — which is exactly how this surfaced, as a leaked XorTransform
			// pattern from the test above.
			Assert.Throws<ArgumentNullException>(() =>
				new TransformStorage(inner, transform, null));

			Assert.AreEqual(1, transform.DisposeCount, "A rejected chain must still be released.");
			Assert.IsTrue(inner.Disposed, "The inner storage is owned on the failure path too.");
		}

		[UnityTest]
		public IEnumerator CompressThenEncrypt_RoundTrips() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();

			// The documented order: compress first, because ciphertext does not compress.
			using var storage = new TransformStorage(inner,
				new DeflateTransform(),
				new AesCbcHmacTransform(TestKey()));

			var payload = new byte[4096];
			await WriteAsync(storage, Key, payload);

			Assert.Less(inner.Data[Key].Length, payload.Length,
				"Compressing before encrypting must still shrink a repetitive payload.");
			CollectionAssert.AreEqual(payload, await ReadAsync(storage, Key));
		});

		#region Overlapping operations

		[UnityTest, Timeout(10000)]
		public IEnumerator OverlappingWrites_EachStoresItsOwnBytes(
			[Values(1, 3)] int transforms, [Values(false, true)] bool secondIsLarger) => AsyncTest.Run(async () =>
		{
			var inner = new DeferredCopyStorage();
			var chain = new IStorageTransform[transforms];

			for (var i = 0; i < transforms; i++)
				chain[i] = new TaggedPrefixTransform((byte)(0x10 + i));

			using var storage = new TransformStorage(inner, chain);

			// Different lengths both ways: a shared buffer would also have had to grow under the first write.
			var first = Payload(secondIsLarger ? 500 : 9000, seed: 1);
			var second = Payload(secondIsLarger ? 9000 : 500, seed: 2);

			var a = WriteAsync(storage, "slot-a", first);
			var b = WriteAsync(storage, "slot-b", second);
			Assert.AreEqual(2, inner.WritesStarted, "Both writes must be in flight at once for this test to mean anything.");

			inner.Release();
			await a;
			await b;

			CollectionAssert.AreEqual(first, await ReadAsync(storage, "slot-a"), "The first write stored the second one's bytes.");
			CollectionAssert.AreEqual(second, await ReadAsync(storage, "slot-b"));
			Assert.AreEqual(2, storage.PooledBufferPairs, "The overlap needed a second pair, which stays pooled for reuse.");
		});

		[UnityTest]
		public IEnumerator SequentialOperations_ReuseOneBufferPair() => AsyncTest.Run(async () =>
		{
			using var storage = new TransformStorage(new MemoryStorage(), new TaggedPrefixTransform(0x21), new TaggedPrefixTransform(0x22));

			for (var i = 0; i < 5; i++)
			{
				var payload = Payload(1000 * (i + 1), seed: i);
				await WriteAsync(storage, Key, payload);
				CollectionAssert.AreEqual(payload, await ReadAsync(storage, Key));
			}

			Assert.AreEqual(1, storage.PooledBufferPairs, "Saves that never overlap must keep reusing a single pair.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator WriteFinishingAfterDispose_FreesItsPairWithoutThrowing() => AsyncTest.Run(async () =>
		{
			var inner = new DeferredCopyStorage();
			var storage = new TransformStorage(inner, new TaggedPrefixTransform(0x31));

			var write = WriteAsync(storage, Key, Payload(2000));
			storage.Dispose();

			inner.Release();
			await write;

			// Its pair went back to a released pool, so it was freed instead of kept: a leak would show as
			// "Found N leak(s)" in the run log. And the storage takes no new work.
			Assert.AreEqual(0, storage.PooledBufferPairs);
			Assert.IsTrue(inner.Disposed);
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator SaveManager_SavesToTwoSlotsAtOnce_BothLoad() => AsyncTest.Run(async () =>
		{
			var inner = new DeferredCopyStorage();
			var storage = new TransformStorage(inner, new XorTransform(0x5A), new TaggedPrefixTransform(0x41));
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));

			// An autosave and a manual save to another slot, both writing at the same time.
			var a = manager.SaveAsync("slot-a", new List<IDataShard> { new TestShard(Guid.NewGuid(), 111, "first slot") });
			var b = manager.SaveAsync("slot-b", new List<IDataShard> { new TestShard(Guid.NewGuid(), 222, new string('b', 4000)) });

			for (var frame = 0; frame < 300 && inner.WritesStarted < 2; frame++)
				await PersistenceTask.Yield();

			Assert.AreEqual(2, inner.WritesStarted);

			inner.Release();
			await a;
			await b;

			Assert.AreEqual(111, ((TestShard)(await manager.LoadAsync("slot-a"))[0]).value);
			Assert.AreEqual(222, ((TestShard)(await manager.LoadAsync("slot-b"))[0]).value);
		});

		#endregion

		[UnityTest]
		public IEnumerator SaveManager_SingleFile_OverTransformStorage_RoundTrips() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner, new XorTransform(0x5A), new TaggedPrefixTransform(0x99));
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));

			var id = Guid.NewGuid();
			await manager.SaveAsync(Key, new List<IDataShard> { new TestShard(id, 4242, "transformed") });

			var loaded = await manager.LoadAsync(Key);

			Assert.AreEqual(1, loaded.Count);
			Assert.AreEqual(4242, ((TestShard)loaded[0]).value,
				"The v4 envelope and its checksum must survive the transform chain.");
		});

		[UnityTest]
		public IEnumerator SaveManager_MultiFile_RunsTransformOncePerStorageKey() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			var counter = new CountingTransform();
			using var storage = new TransformStorage(inner, counter);
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));

			var shards = new List<IDataShard>
			{
				new TestShard(Guid.NewGuid(), 1, "a"),
				new TestShard(Guid.NewGuid(), 2, "b"),
				new TestShard(Guid.NewGuid(), 3, "c")
			};

			await manager.SaveAsync(Key, shards);

			// The unit of work is one storage key: a multi-file layout writes one envelope file plus
			// one file per shard, so the transform runs N+1 times on individual blobs — not once on a
			// whole save.
			Assert.AreEqual(shards.Count + 1, counter.ApplyCalls,
				"Expected one Apply per storage key (envelope + one per shard).");

			var loaded = await manager.LoadAsync(Key);
			Assert.AreEqual(shards.Count, loaded.Count);
		});

		[UnityTest]
		public IEnumerator TamperedBytesAtRest_ThrowSaveCorrupted() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorage();
			using var storage = new TransformStorage(inner, new XorTransform(0x5A));
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));

			await manager.SaveAsync(Key, new List<IDataShard> { new TestShard(Guid.NewGuid(), 7, "x") });

			// Flip a byte in the middle of the stored payload; after the reverse chain the envelope
			// checksum must reject it.
			var stored = inner.Data[Key];
			stored[stored.Length / 2] ^= 0xFF;

			var threw = false;

			try { await manager.LoadAsync(Key); }
			catch (SaveCorruptedException) { threw = true; }

			Assert.IsTrue(threw, "Tampering beneath the transform chain must surface as SaveCorruptedException.");
		});
	}
}
