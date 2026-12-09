using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using NUnit.Framework;
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Configuration.Layout;
using Saesentsessis.Persistence.Configuration.Storage;
using Saesentsessis.Persistence.Configuration.Storage.Transforms;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
using Unity.Collections;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Descriptors are what the Save Viewer and inspector-configured games build their backends
	/// from. Their fields are private and serialized, so the tests fill them the way Unity does.
	/// </summary>
	public class DescriptorTests
	{
		private const string Slot = "described-slot";

		private string _directory;

		/// <summary>An in-memory inner storage, so a described chain can be inspected afterwards.</summary>
		private sealed class MemoryStorageDescriptor : IStorageDescriptor
		{
			public MemoryStorage Created;

			public IStorage Create() => Created = new MemoryStorage();
		}

		/// <summary>A transform that only counts its disposal, so a leaked one is visible.</summary>
		private sealed class TrackedTransform : IStorageTransform, IDisposable
		{
			public int DisposeCount;

			public void Apply(ReadOnlySpan<byte> src, System.Buffers.IBufferWriter<byte> dst)
			{
				src.CopyTo(dst.GetSpan(src.Length));
				dst.Advance(src.Length);
			}

			public void Reverse(ReadOnlySpan<byte> src, System.Buffers.IBufferWriter<byte> dst) => Apply(src, dst);

			public void Dispose() => DisposeCount++;
		}

		/// <summary>Builds <see cref="TrackedTransform"/>s, or throws when told to.</summary>
		private sealed class TrackedTransformDescriptor : ITransformDescriptor
		{
			public bool Throw;
			public readonly List<TrackedTransform> Built = new();

			public IStorageTransform Create()
			{
				if (Throw)
					throw new InvalidOperationException("TrackedTransformDescriptor was told to fail.");

				var transform = new TrackedTransform();
				Built.Add(transform);
				return transform;
			}
		}

		private sealed class ThrowingStorageDescriptor : IStorageDescriptor
		{
			public IStorage Create() => throw new InvalidOperationException("ThrowingStorageDescriptor was told to fail.");
		}

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "uds-descriptor-tests-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_directory);
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, recursive: true);
		}

		private static T With<T>(T descriptor, string field, object value)
		{
			var info = typeof(T).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
			Assert.IsNotNull(info, $"{typeof(T).Name}.{field} was renamed; a rename breaks every serialized descriptor.");

			info.SetValue(descriptor, value);
			return descriptor;
		}

		private string WriteKeyFile(int length)
		{
			var path = Path.Combine(_directory, "key-" + length + ".bin");
			var key = new byte[length];

			for (var i = 0; i < length; i++)
				key[i] = (byte)(i * 7 + 1);

			File.WriteAllBytes(path, key);
			return path;
		}

		private static byte[] Apply(IStorageTransform transform, byte[] input)
		{
			using var output = new PooledArrayBufferWriter(64);
			transform.Apply(input, output);
			return output.WrittenSpan.ToArray();
		}

		private static byte[] Reverse(IStorageTransform transform, byte[] input)
		{
			using var output = new PooledArrayBufferWriter(64);
			transform.Reverse(input, output);
			return output.WrittenSpan.ToArray();
		}

		private static void Release(object built)
		{
			if (built is IDisposable disposable)
				disposable.Dispose();
		}

		#region Layout descriptors

		[UnityTest]
		public IEnumerator LayoutDescriptors_BuildALayoutOverTheGivenStorage() => AsyncTest.Run(async () =>
		{
			var single = new MemoryStorage();
			var multi = new MemoryStorage();
			var shards = new List<IDataShard> { new TestShard(Guid.NewGuid(), 1), new TestShard(Guid.NewGuid(), 2) };

			var singleLayout = new SingleFileSaveLayoutDescriptor().Create(single);
			var multiLayout = new MultiFileSaveLayoutDescriptor().Create(multi);

			Assert.IsInstanceOf<SingleFileSaveLayout>(singleLayout);
			Assert.IsInstanceOf<MultiFileSaveLayout>(multiLayout);

			using (var manager = new SaveManager(new UnityJsonSerializer(), singleLayout))
				await manager.SaveAsync(Slot, shards);

			using (var manager = new SaveManager(new UnityJsonSerializer(), multiLayout))
				await manager.SaveAsync(Slot, shards);

			Assert.AreEqual(1, single.Data.Count, "Single-file: the whole slot under one key.");
			Assert.AreEqual(3, multi.Data.Count, "Multi-file: an envelope and one key per shard.");
		});

		#endregion

		#region Storage descriptors

		[UnityTest]
		public IEnumerator FileStorageDescriptor_UsesItsRootAndExtension() => AsyncTest.Run(async () =>
		{
			var descriptor = With(With(new FileStorageDescriptor(), "rootDirectory", _directory), "fileExtension", "dat");

			using var storage = descriptor.Create();
			var data = new NativeArray<byte>(new byte[] { 1, 2, 3 }, Allocator.Persistent);

			try
			{
				await storage.WriteAsync("slot", data);
			}
			finally
			{
				data.Dispose();
			}

			Assert.IsInstanceOf<FileStorage>(storage);
			Assert.IsTrue(File.Exists(Path.Combine(_directory, "slot.dat")),
				"The described root and extension decide where a key lands.");
		});

		[Test]
		public void FileStorageDescriptor_Defaults_BuildAStorage()
		{
			// An untouched descriptor is what a freshly added inspector entry holds.
			IStorage storage = null;

			Assert.DoesNotThrow(() => storage = new FileStorageDescriptor().Create());
			Assert.IsInstanceOf<FileStorage>(storage);

			storage.Dispose();
		}

		[Test]
		public void PlayerPrefsStorageDescriptor_BuildsAPlayerPrefsStorage()
		{
			var storage = With(new PlayerPrefsStorageDescriptor(), "postfix", ".uds-descriptor-test").Create();

			Assert.IsInstanceOf<PlayerPrefsStorage>(storage);
			Assert.DoesNotThrow(() => storage.Dispose());
		}

		[Test]
		public void TransformStorageDescriptor_WithoutInner_ThrowsNamingTheProblem()
		{
			var exception = Assert.Throws<InvalidOperationException>(() => new TransformStorageDescriptor().Create());

			StringAssert.Contains("inner storage", exception.Message);
		}

		[Test]
		public void TransformStorageDescriptor_WithoutTransforms_BuildsAPassThrough()
		{
			var inner = new MemoryStorageDescriptor();
			var descriptor = With(new TransformStorageDescriptor(), "inner", inner);

			var storage = descriptor.Create();

			Assert.IsInstanceOf<TransformStorage>(storage);

			storage.Dispose();
			Assert.IsTrue(inner.Created.Disposed, "The built chain owns the storage it wraps.");
		}

		[UnityTest]
		public IEnumerator TransformStorageDescriptor_AppliesItsTransformsToWhatIsStored() => AsyncTest.Run(async () =>
		{
			var inner = new MemoryStorageDescriptor();
			var transforms = new ITransformDescriptor[]
			{
				new DeflateTransformDescriptor(),
				With(new XorTransformDescriptor(), "pattern", new byte[] { 0x5A, 0xC3, 0x11 })
			};
			var descriptor = With(With(new TransformStorageDescriptor(), "inner", inner), "transforms", transforms);

			var plain = new MemoryStorage();
			var id = Guid.NewGuid();
			var shards = new List<IDataShard> { new TestShard(id, 42, new string('x', 400)) };

			using (var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(plain)))
				await manager.SaveAsync(Slot, shards);

			using (var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(descriptor.Create())))
			{
				await manager.SaveAsync(Slot, shards);

				var stored = inner.Created.Data[Slot];
				Assert.Less(stored.Length, plain.Data[Slot].Length, "The described chain must compress what it stores.");
				CollectionAssert.AreNotEqual(plain.Data[Slot], stored);

				var loaded = (await manager.LoadAsync(Slot)).AsShardStore();
				Assert.IsTrue(loaded.TryGet<TestShard>(id, out var shard), "The chain must reverse on the way back.");
				Assert.AreEqual(42, shard.value);
			}

			Assert.IsTrue(inner.Created.Disposed);
		});

		[Test]
		public void XorTransformDescriptor_WithAnEmptyOrZeroPattern_SaysToFillInThePattern(
			[Values(0, 1, 2)] int variant)
		{
			// A freshly added XOR entry has no pattern. It used to fail inside XorTransform's constructor
			// with a message about its parameter, while the tooltip claimed it would "mask nothing".
			var pattern = variant switch { 0 => null, 1 => new byte[0], _ => new byte[] { 0, 0, 0 } };
			var descriptor = With(new XorTransformDescriptor(), "pattern", pattern);

			var exception = Assert.Throws<InvalidOperationException>(() => descriptor.Create());

			StringAssert.Contains("Pattern is empty or all zero", exception.Message);
		}

		[Test]
		public void TransformStorageDescriptor_WithAnEmptyEntry_ThrowsBeforeBuildingAnything()
		{
			var first = new TrackedTransformDescriptor();
			var descriptor = With(With(new TransformStorageDescriptor(), "inner", new MemoryStorageDescriptor()),
				"transforms", new ITransformDescriptor[] { first, null });

			var exception = Assert.Throws<InvalidOperationException>(() => descriptor.Create());

			StringAssert.Contains("Transform 1 of 2 is empty", exception.Message);
			Assert.AreEqual(0, first.Built.Count, "Nothing may be built for a chain that is rejected anyway.");
		}

		[Test]
		public void TransformStorageDescriptor_WhenTheInnerStorageFails_ReleasesTheBuiltTransforms()
		{
			var first = new TrackedTransformDescriptor();
			var second = new TrackedTransformDescriptor();
			var descriptor = With(With(new TransformStorageDescriptor(), "inner", new ThrowingStorageDescriptor()),
				"transforms", new ITransformDescriptor[] { first, second });

			Assert.Throws<InvalidOperationException>(() => descriptor.Create());

			Assert.AreEqual(1, first.Built[0].DisposeCount, "A transform nothing owns yet must be released, not leaked.");
			Assert.AreEqual(1, second.Built[0].DisposeCount);
		}

		[Test]
		public void TransformStorageDescriptor_WhenALaterTransformFails_ReleasesTheEarlierOnes()
		{
			var first = new TrackedTransformDescriptor();
			var failing = new TrackedTransformDescriptor { Throw = true };
			var inner = new MemoryStorageDescriptor();
			var descriptor = With(With(new TransformStorageDescriptor(), "inner", inner),
				"transforms", new ITransformDescriptor[] { first, failing });

			Assert.Throws<InvalidOperationException>(() => descriptor.Create());

			Assert.AreEqual(1, first.Built[0].DisposeCount);
			Assert.IsNull(inner.Created, "The inner storage comes after the transforms, so it was never built.");
		}

		[Test]
		public void TransformStorageDescriptor_EachCreate_BuildsAnIndependentChain()
		{
			var inner = new MemoryStorageDescriptor();
			var transforms = new ITransformDescriptor[] { With(new XorTransformDescriptor(), "pattern", new byte[] { 1 }) };
			var descriptor = With(With(new TransformStorageDescriptor(), "inner", inner), "transforms", transforms);

			var first = descriptor.Create();
			var firstInner = inner.Created;
			var second = descriptor.Create();

			Assert.AreNotSame(first, second);
			Assert.AreNotSame(firstInner, inner.Created, "A transform belongs to one storage, so nothing may be shared.");

			first.Dispose();
			Assert.IsFalse(inner.Created.Disposed, "Disposing one built chain must not reach into another.");

			second.Dispose();
		}

		#endregion

		#region Transform descriptors

		[Test]
		public void XorTransformDescriptor_BuildsAMaskThatIsItsOwnInverse()
		{
			var transform = With(new XorTransformDescriptor(), "pattern", new byte[] { 0x0F, 0xF0 }).Create();
			var input = new byte[] { 1, 2, 3, 4, 5 };

			try
			{
				Assert.IsInstanceOf<XorTransform>(transform);

				var masked = Apply(transform, input);
				CollectionAssert.AreNotEqual(input, masked);
				CollectionAssert.AreEqual(input, Reverse(transform, masked));
			}
			finally
			{
				Release(transform);
			}
		}

		[Test]
		public void DeflateTransformDescriptor_BuildsARoundTrippingCompressor(
			[Values(CompressionLevel.Optimal, CompressionLevel.Fastest, CompressionLevel.NoCompression)] CompressionLevel level)
		{
			var transform = With(new DeflateTransformDescriptor(), "compressionLevel", level).Create();
			var input = new byte[2000];

			try
			{
				Assert.IsInstanceOf<DeflateTransform>(transform);
				CollectionAssert.AreEqual(input, Reverse(transform, Apply(transform, input)));
			}
			finally
			{
				Release(transform);
			}
		}

		[Test]
		public void AesDescriptor_WithoutKeyPath_ThrowsNamingTheProblem()
		{
			var exception = Assert.Throws<InvalidOperationException>(() => new AesCbcHmacTransformDescriptor().Create());

			StringAssert.Contains("key file", exception.Message);
		}

		[Test]
		public void AesDescriptor_MissingKeyFile_Throws()
		{
			var descriptor = With(new AesCbcHmacTransformDescriptor(), "keyPath", Path.Combine(_directory, "absent.bin"));

			Assert.Throws<FileNotFoundException>(() => descriptor.Create());
		}

		[Test]
		public void AesDescriptor_KeyFileTooShort_Throws([Values(0, 1, 15)] int length)
		{
			var descriptor = With(new AesCbcHmacTransformDescriptor(), "keyPath", WriteKeyFile(length));

			Assert.Throws<ArgumentException>(() => descriptor.Create());
		}

		[Test]
		public void AesDescriptor_FileTooLargeToBeAKey_ThrowsBeforeReadingIt()
		{
			// Almost certainly the wrong file was picked; a megabyte of "key" must not be read in.
			var descriptor = With(new AesCbcHmacTransformDescriptor(), "keyPath", WriteKeyFile(ushort.MaxValue + 1));

			Assert.Throws<ArgumentException>(() => descriptor.Create());
		}

		[Test]
		public void AesDescriptor_LargestAcceptedKeyFile_Builds()
		{
			var transform = With(new AesCbcHmacTransformDescriptor(), "keyPath", WriteKeyFile(ushort.MaxValue)).Create();

			Assert.IsInstanceOf<AesCbcHmacTransform>(transform);
			Release(transform);
		}

		[Test]
		public void AesDescriptor_SameKeyFile_BuildsInteroperableTransforms([Values(16, 32, 64)] int keyLength)
		{
			var path = WriteKeyFile(keyLength);
			var writer = With(new AesCbcHmacTransformDescriptor(), "keyPath", path).Create();
			var reader = With(new AesCbcHmacTransformDescriptor(), "keyPath", path).Create();
			var input = new byte[] { 10, 20, 30, 40, 50, 60, 70 };

			try
			{
				var sealedBytes = Apply(writer, input);

				CollectionAssert.AreNotEqual(input, sealedBytes);
				CollectionAssert.AreEqual(input, Reverse(reader, sealedBytes),
					"Two sessions reading one key file must be able to open each other's saves.");
			}
			finally
			{
				Release(writer);
				Release(reader);
			}
		}

		[Test]
		public void AesDescriptor_DifferentKeyFiles_CannotOpenEachOthersData()
		{
			var writer = With(new AesCbcHmacTransformDescriptor(), "keyPath", WriteKeyFile(32)).Create();
			var reader = With(new AesCbcHmacTransformDescriptor(), "keyPath", WriteKeyFile(48)).Create();

			try
			{
				var sealedBytes = Apply(writer, new byte[] { 1, 2, 3 });

				Assert.Throws<SaveCorruptedException>(() => Reverse(reader, sealedBytes));
			}
			finally
			{
				Release(writer);
				Release(reader);
			}
		}

		[Test]
		public void AesDescriptor_Create_LeavesTheKeyFileUntouched()
		{
			var path = WriteKeyFile(32);
			var before = File.ReadAllBytes(path);

			Release(With(new AesCbcHmacTransformDescriptor(), "keyPath", path).Create());

			// The descriptor zeroes its own copy of the key; that must never reach the file.
			CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
		}

		#endregion
	}
}
