using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
using UnityEngine.TestTools;
using Kind = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationKind;
#if PERSISTENCE_HAS_UNITASK
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using StringTask = System.Threading.Tasks.Task<string>;
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Files interrupted operations leave behind: <see cref="FileStorage"/>'s <c>.tmp</c> and stale <c>.bak</c>
	/// files (<see cref="ICleanableStorage"/>), <see cref="MultiFileSaveLayout"/>'s shard files no envelope
	/// names (<see cref="ICleanableSaveLayout"/>), and <see cref="SaveManager.DeleteLeftoversAsync"/> over both.
	/// </summary>
	public class LeftoverTests
	{
		private const string Slot = "hero";
		private const string Missing = "(none)";

		// A shard key of the slot no envelope names: the new file of a save that crashed before its commit.
		private const string OrphanSegment = "0123456789abcdef0123456789abcdef-0000000a";

		private static readonly Guid A = new("1e570000-0000-4000-8000-00000000000a");
		private static readonly Guid B = new("1e570000-0000-4000-8000-00000000000b");

		private static readonly byte[] Bytes = Encoding.UTF8.GetBytes("bytes");

		private string _directory;

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "uds-leftovers-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_directory);
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		#region FileStorage

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_FileStorage_DeletesTmpAndStaleBakAndKeepsSavesAndALoneBak() => AsyncTest.Run(async () =>
		{
			var storage = new FileStorage(_directory);
			await WriteAsync(storage, "a");
			await WriteAsync(storage, "b");

			Touch("a.save.tmp");
			Touch("c.save.tmp");
			Touch("b.save.bak");
			Touch("slot/x.save.tmp");
			Touch("d.save.bak");
			Touch("notes.txt.tmp");

			Assert.AreEqual(4, await storage.DeleteLeftoversAsync());

			CollectionAssert.AreEquivalent(new[] { "a.save", "b.save", "d.save.bak", "notes.txt.tmp" }, Files(),
				"saves, a .bak a reader restores, and files of other extensions stay");
			Assert.AreEqual("a", await ReadAsync(storage, "a"));
			Assert.AreEqual("bytes", await ReadAsync(storage, "d"), "a lone .bak is a save a crash interrupted");
			Assert.AreEqual(0, await storage.DeleteLeftoversAsync(), "nothing left the second time");
		});

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_FileStorageWriteFailedBeforeRename_DeletesItsTmp() => AsyncTest.Run(async () =>
		{
			try
			{
				await WriteAsync(new FileStorage(_directory, null, new FailingMoves()), "a");
				Assert.Fail("the injected failure didn't surface");
			}
			catch (IOException)
			{
			}

			CollectionAssert.AreEquivalent(new[] { "a.save.tmp" }, Files());

			var storage = new FileStorage(_directory);
			Assert.IsFalse(await storage.ExistsAsync("a"), "a .tmp is never a save");
			Assert.AreEqual(1, await storage.DeleteLeftoversAsync());
			CollectionAssert.IsEmpty(Files());
		});

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_FileStorageKeyLocked_SkipsItsFiles() => AsyncTest.Run(async () =>
		{
			var storage = new FileStorage(_directory);
			Touch("a.save.tmp");

			// What a write in flight holds from creating its .tmp until it renamed it.
			var gate = StorageGate.Get(Path.GetFullPath(Path.Combine(_directory, "a.save")));
			gate.Enter();

			try
			{
				Assert.AreEqual(0, await storage.DeleteLeftoversAsync(), "a locked key's .tmp is in use");
				CollectionAssert.AreEquivalent(new[] { "a.save.tmp" }, Files());
			}
			finally
			{
				gate.Exit();
			}

			Assert.AreEqual(1, await storage.DeleteLeftoversAsync());
		});
#endif

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		[UnityTest]
		public IEnumerator PopulateAsync_FileStorageWithLeftoverFlag_DeletesLeftoversAndListsSaves() => AsyncTest.Run(async () =>
		{
			var storage = new FileStorage(_directory, null, deleteLeftoversWhenListing: true);
			await WriteAsync(storage, "a");
			Touch("a.save.bak");
			Touch("b.save.tmp");
			Touch("c.save.bak");

			var keys = new List<StorageKeyInfo>();
			await storage.PopulateAsync(keys);

			CollectionAssert.AreEquivalent(new[] { "a", "c" }, keys.Select(k => k.Key));
			CollectionAssert.AreEquivalent(new[] { "a.save", "c.save.bak" }, Files());
		});

		[UnityTest]
		public IEnumerator PopulateAsync_FileStorageWithoutLeftoverFlag_DeletesNothing() => AsyncTest.Run(async () =>
		{
			var storage = new FileStorage(_directory);
			Touch("b.save.tmp");

			await storage.PopulateAsync(new List<StorageKeyInfo>());

			CollectionAssert.AreEquivalent(new[] { "b.save.tmp" }, Files());
		});
#else
		[Test]
		public void FileStorage_LeftoverFlagWithoutSafeConcurrency_Throws()
		{
			Assert.Throws<NotSupportedException>(() => new FileStorage(_directory, null, deleteLeftoversWhenListing: true));
			Assert.DoesNotThrow(() => new FileStorage(_directory));
		}
#endif

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_TransformStorage_ForwardsToTheInnerStorage() => AsyncTest.Run(async () =>
		{
			Touch("a.save.tmp");

			using (var overFiles = new TransformStorage(new FileStorage(_directory), new XorTransform((byte)0x5A)))
				Assert.AreEqual(1, await overFiles.DeleteLeftoversAsync());

			using var overMemory = new TransformStorage(new MemoryStorage());
			Assert.AreEqual(0, await overMemory.DeleteLeftoversAsync(), "a storage without leftovers has none");
		});

		#endregion

		#region SaveManager over MultiFileSaveLayout

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_MultiFile_DeletesOnlyShardFilesNoEnvelopeNames() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = CreateManager("multi-file", storage))
			{
				await writer.SaveAsync(Slot, Shards((A, 1), (B, 1)));
				await writer.SaveAsync(Slot + "2", Shards((A, 7)));
			}

			storage.Data[$"{Slot}/{OrphanSegment}"] = Bytes;
			storage.Data[$"lost/{OrphanSegment}"] = Bytes;
			var before = storage.Data.Keys.ToList();

			using var manager = CreateManager("multi-file", storage);
			Assert.AreEqual(2, await manager.DeleteLeftoversAsync());

			CollectionAssert.AreEquivalent(before.Where(k => k.EndsWith(OrphanSegment, StringComparison.Ordinal) == false),
				storage.Data.Keys);
			Assert.AreEqual("a=1 b=1", Describe(await manager.LoadAsync(Slot)));
			Assert.AreEqual("a=7", Describe(await manager.LoadAsync(Slot + "2")));
		});

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_MultiFileKeptVersion_KeepsTheFilesItNames() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = CreateManager("multi-file", storage))
			{
				var shards = Shards((A, 1), (B, 1));
				await writer.SaveAsync(Slot, shards);
				Change(shards, A, 2);
				await writer.SaveAsync(Slot, shards, new SaveOptions(keepPreviousAs: SlotVersionNames.Previous));
			}

			storage.Data[$"{Slot}/{OrphanSegment}"] = Bytes;

			using var manager = CreateManager("multi-file", storage);
			Assert.AreEqual(1, await manager.DeleteLeftoversAsync());

			Assert.AreEqual("a=2 b=1", await DescribeAsync(manager, null));
			Assert.AreEqual("a=1 b=1", await DescribeAsync(manager, SlotVersionNames.Previous), "old's own shard file stays");
		});

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_MultiFileDamagedEnvelope_LeavesTheSlotAlone([Values(false, true)] bool version) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = CreateManager("multi-file", storage))
			{
				var shards = Shards((A, 1), (B, 1));
				await writer.SaveAsync(Slot, shards);
				Change(shards, A, 2);
				await writer.SaveAsync(Slot, shards, new SaveOptions(keepPreviousAs: SlotVersionNames.Previous));
			}

			var damaged = storage.Data[version ? SlotVersionNames.BuildKey(Slot, SlotVersionNames.Previous) : Slot];
			damaged[^1] ^= 0xFF;
			storage.Data[$"{Slot}/{OrphanSegment}"] = Bytes;
			var before = storage.Data.Keys.ToList();

			using var manager = CreateManager("multi-file", storage);
			Assert.AreEqual(0, await manager.DeleteLeftoversAsync());
			CollectionAssert.AreEquivalent(before, storage.Data.Keys, "what a damaged envelope names can't be known");
		});

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_MultiFileSlotWithoutEnvelopes_DeletesAllItsShardFiles() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = CreateManager("multi-file", storage))
				await writer.SaveAsync(Slot, Shards((A, 1), (B, 1)));

			// A delete that crashed after removing the envelope, before the shard files.
			storage.Data.Remove(Slot);

			using var manager = CreateManager("multi-file", storage);
			Assert.AreEqual(2, await manager.DeleteLeftoversAsync());
			CollectionAssert.IsEmpty(storage.Data.Keys);
		});

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_MultiFileOverFileStorage_DeletesBothKinds() => AsyncTest.Run(async () =>
		{
			using (var writer = CreateManager("multi-file", new FileStorage(_directory)))
				await writer.SaveAsync(Slot, Shards((A, 1), (B, 1)));

			Touch($"{Slot}/{OrphanSegment}.save");
			Touch($"{Slot}.save.tmp");

			using var manager = CreateManager("multi-file", new FileStorage(_directory));
			Assert.AreEqual(2, await manager.DeleteLeftoversAsync());

			Assert.IsFalse(File.Exists(Path.Combine(_directory, Slot, OrphanSegment + ".save")));
			Assert.IsFalse(File.Exists(Path.Combine(_directory, Slot + ".save.tmp")));
			Assert.AreEqual("a=1 b=1", Describe(await manager.LoadAsync(Slot)));
		});

		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_SingleFileWithoutLeftovers_DeletesNothing() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager("single-file", storage);
			await manager.SaveAsync(Slot, Shards((A, 1)));

			// The save itself deletes once (the metadata file it doesn't know yet); counted from here on.
			var before = storage.DeleteCount;

			Assert.AreEqual(0, await manager.DeleteLeftoversAsync());
			Assert.AreEqual(before, storage.DeleteCount);
		});

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_DuringASave_KeepsTheSavesNewFiles() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();

			using (var writer = CreateManager("multi-file", memory))
				await writer.SaveAsync(Slot, Shards((A, 1), (B, 1)));

			// Listed as a slot with shard files, so its clean-up has to wait for the save in flight, whose new
			// shard file no envelope names until the commit.
			using var manager = CreateManager("multi-file", new FaultInjectingStorage(memory).Delay(Kind.Write, 50));
			var shards = await manager.LoadAsync(Slot);
			Change(shards, A, 2);

			var save = manager.SaveAsync(Slot, shards);
			var deleted = await manager.DeleteLeftoversAsync();
			await save;

			Assert.AreEqual(0, deleted, "the slot's clean-up waited for its save");
			Assert.AreEqual("a=2 b=1", Describe(await manager.LoadAsync(Slot)));
		});
#else
		[UnityTest]
		public IEnumerator DeleteLeftoversAsync_DuringASaveWithoutSafeConcurrency_Throws() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage()).Delay(Kind.Write, 50);
			using var manager = CreateManager("multi-file", storage);

			var save = manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));

			try
			{
				await manager.DeleteLeftoversAsync();
				Assert.Fail("expected an InvalidOperationException");
			}
			catch (InvalidOperationException)
			{
			}

			await save;
			Assert.AreEqual("a=1 b=1", Describe(await manager.LoadAsync(Slot)));
		});
#endif

		#endregion

		#region Helpers

		private void Touch(string relative)
		{
			var path = Path.Combine(_directory, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(path));
			File.WriteAllBytes(path, Bytes);
		}

		private IEnumerable<string> Files()
			=> Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories)
				.Select(f => f.Substring(_directory.Length + 1).Replace('\\', '/'));

		private static async TaskType WriteAsync(IStorage storage, string key)
		{
			using var data = new NativeArray<byte>(Encoding.UTF8.GetBytes(key), Allocator.Persistent);
			await storage.WriteAsync(key, data);
		}

		private static async StringTask ReadAsync(IStorage storage, string key)
		{
			using var read = await storage.TryReadAsync(key, Allocator.Persistent);
			return read.Found ? Encoding.UTF8.GetString(read.Data.ToArray()) : Missing;
		}

		private static SaveManager CreateManager(string layout, IStorage storage)
		{
			ISaveLayout saveLayout = layout == "multi-file" ? new MultiFileSaveLayout(storage) : new SingleFileSaveLayout(storage);
			return new SaveManager(new UnityJsonSerializer(), saveLayout);
		}

		private static List<IDataShard> Shards(params (Guid Id, int Value)[] state)
			=> state.Select(s => (IDataShard)new TestShard(s.Id, s.Value)).ToList();

		private static void Change(IReadOnlyList<IDataShard> shards, Guid id, int value)
		{
			var shard = (TestShard)shards.First(s => (Guid)s.Identifier == id);
			shard.value = value;
			shard.MarkDirty();
		}

		private static string Describe(IEnumerable<IDataShard> shards)
			=> string.Join(" ", shards.Cast<TestShard>()
				.OrderBy(s => (Guid)s.Identifier)
				.Select(s => $"{((Guid)s.Identifier == A ? "a" : "b")}={s.value}"));

		private static async StringTask DescribeAsync(SaveManager manager, string version)
		{
			try
			{
				return Describe(version == null ? await manager.LoadAsync(Slot) : await manager.LoadVersionAsync(Slot, version));
			}
			catch (Exception exception)
			{
				return $"{exception.GetType().Name}: {exception.Message}";
			}
		}

		/// <summary>The real file system, except that every rename fails: a write stops with its <c>.tmp</c> written.</summary>
		private sealed class FailingMoves : IFileOperations
		{
			public bool FileExists(string path) => PlatformFileOperations.Instance.FileExists(path);

			public bool DirectoryExists(string path) => PlatformFileOperations.Instance.DirectoryExists(path);

			public long FileLength(string path) => PlatformFileOperations.Instance.FileLength(path);

			public void CreateDirectory(string path) => PlatformFileOperations.Instance.CreateDirectory(path);

			public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
				=> PlatformFileOperations.Instance.WriteAndFlush(path, data);

			public void CopyAndFlush(string source, string destination)
				=> PlatformFileOperations.Instance.CopyAndFlush(source, destination);

			public void Move(string source, string destination) => throw new IOException("Injected: the rename failed.");

			public void Delete(string path) => PlatformFileOperations.Instance.Delete(path);
		}

		#endregion
	}
}
