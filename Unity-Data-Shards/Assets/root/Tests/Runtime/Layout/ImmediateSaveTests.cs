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
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
using Saesentsessis.Persistence.Threading;
#endif
using UnityEngine.TestTools;
using Kind = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationKind;
#if PERSISTENCE_HAS_UNITASK
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
#else
using StringTask = System.Threading.Tasks.Task<string>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="SaveManager.TrySaveImmediately"/> over both layouts: what it stores matches an asynchronous save, it
	/// keeps versions and writes metadata, a crash at any step leaves the old save or the new one, multi-file leaves
	/// replaced files to the next asynchronous save, a busy slot or file is refused, and storages without
	/// synchronous members report it.
	/// </summary>
	public class ImmediateSaveTests
	{
		private const string Slot = "hero";
		private const string Missing = "(none)";

		private static readonly Guid A = new("1aa30000-0000-4000-8000-00000000000a");
		private static readonly Guid B = new("1aa30000-0000-4000-8000-00000000000b");

		public static IEnumerable<string> Layouts() => new[] { "single-file", "multi-file" };

		private string _directory;

		[SetUp]
		public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "uds-immediate-" + Guid.NewGuid().ToString("N"));

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		#region What it stores

		[UnityTest]
		public IEnumerator TrySaveImmediately_AnySave_LoadsLikeAnAsyncSave([ValueSource(nameof(Layouts))] string layout) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, new MemoryStorage());
			var shards = Shards((A, 1), (B, 1));

			Assert.IsTrue(manager.SupportsImmediateSave);
			Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, default, out var first));
			Assert.IsFalse(first.KeptPrevious);

			Change(shards, A, 2);
			Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, new SaveOptions(keepPreviousAs: SlotVersionNames.Previous), out var second));
			Assert.IsTrue(second.KeptPrevious);
			Assert.IsTrue(second.MetadataSaved);

			Assert.AreEqual("a=2 b=1", Describe(await manager.LoadAsync(Slot)));
			Assert.AreEqual("a=1 b=1", Describe(await manager.LoadVersionAsync(Slot, SlotVersionNames.Previous)));
		});

		[UnityTest]
		public IEnumerator TrySaveImmediately_AnySave_StoresTheKeysAnAsyncSaveStores([ValueSource(nameof(Layouts))] string layout) => AsyncTest.Run(async () =>
		{
			var asyncStorage = new MemoryStorage();
			var immediateStorage = new MemoryStorage();

			using (var manager = CreateManager(layout, asyncStorage))
			{
				var shards = Shards((A, 1), (B, 1));
				await manager.SaveAsync(Slot, shards);
				Change(shards, B, 2);
				await manager.SaveAsync(Slot, shards, new SaveOptions(keepPreviousAs: SlotVersionNames.Previous));
			}

			using (var manager = CreateManager(layout, immediateStorage))
			{
				var shards = Shards((A, 1), (B, 1));
				Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, default, out _));
				Change(shards, B, 2);
				Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, new SaveOptions(keepPreviousAs: SlotVersionNames.Previous), out _));

			}

			// B's replaced file is named by "old" on both sides, so even multi-file's deferred delete keeps it.
			CollectionAssert.AreEquivalent(asyncStorage.Data.Keys, immediateStorage.Data.Keys);
		});

		[UnityTest]
		public IEnumerator TrySaveImmediately_WithMetadata_WritesTheMetadataFile([ValueSource(nameof(Layouts))] string layout) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, new MemoryStorage());
			var summary = Encoding.UTF8.GetBytes("chapter 3");

			Assert.IsTrue(manager.TrySaveImmediately(Slot, Shards((A, 1)), new SaveOptions(summary), out var result));
			Assert.IsTrue(result.MetadataSaved);

			using var metadata = await manager.ReadMetadataAsync(Slot);
			Assert.AreEqual(SlotMetadataState.Matches, metadata.State);
			Assert.AreEqual("chapter 3", Encoding.UTF8.GetString(metadata.Data.ToArray()));
		});

		[UnityTest]
		public IEnumerator TrySaveImmediately_MultiFile_LeavesReplacedFilesToTheNextAsyncSave() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager("multi-file", storage);
			var shards = Shards((A, 1), (B, 1));

			await manager.SaveAsync(Slot, shards);
			Change(shards, A, 2);
			Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, default, out _));

			Assert.AreEqual(3, ShardFiles(storage), "A's replaced file stays until an asynchronous save");

			Change(shards, B, 2);
			await manager.SaveAsync(Slot, shards);

			Assert.AreEqual(2, ShardFiles(storage), "one file per shard");
			Assert.AreEqual("a=2 b=2", Describe(await manager.LoadAsync(Slot)));
		});

		[UnityTest]
		public IEnumerator TrySaveImmediately_OverFileStorageAndAChain_RoundTrips([ValueSource(nameof(Layouts))] string layout) => AsyncTest.Run(async () =>
		{
			using (var manager = CreateManager(layout, new TransformStorage(new FileStorage(_directory), new XorTransform((byte)0x5A))))
				Assert.IsTrue(manager.TrySaveImmediately(Slot, Shards((A, 3), (B, 4)), default, out _));

			using var reader = CreateManager(layout, new TransformStorage(new FileStorage(_directory), new XorTransform((byte)0x5A)));
			Assert.AreEqual("a=3 b=4", Describe(await reader.LoadAsync(Slot)));
		});

		#endregion

		#region Crash safety

		[UnityTest]
		public IEnumerator TrySaveImmediately_CrashAtAnyStep_LeavesTheOldSaveOrTheNewOne([ValueSource(nameof(Layouts))] string layout,
			[Values(false, true)] bool fallbacks) => AsyncTest.Run(async () =>
		{
			var failures = new StringBuilder();
			var summary = Encoding.UTF8.GetBytes("chapter 2");
			var steps = 0;

			for (var crashAfter = 0; ; crashAfter++)
			{
				var memory = new MemoryStorage();

				using (var writer = CreateManager(layout, memory))
					await writer.SaveAsync(Slot, Shards((A, 1), (B, 1)));

				// With fallbacks, keeping and moving are copies (as over PlayerPrefs), each step crashable.
				var storage = new SynchronousFaultInjectingStorage(memory, ownsInner: false) { UseFallbacks = fallbacks };
				var completed = false;
				var result = default(SaveResult);

				using (var manager = CreateManager(layout, storage))
				{
					var shards = await manager.LoadAsync(Slot);
					Change(shards, A, 2);
					Change(shards, B, 2);
					storage.CrashAfter(crashAfter);

					try
					{
						completed = manager.TrySaveImmediately(Slot, shards,
							new SaveOptions(summary, SlotVersionNames.Previous), out result);
					}
					catch (InjectedStorageFaultException exception) when (exception.IsCrash)
					{
					}
				}

				// Read before Recover, which clears it.
				var crashed = storage.HasCrashed;
				storage.Recover();

				using (var reader = CreateManager(layout, memory))
				{
					var live = await DescribeAsync(reader, null);
					var old = await DescribeAsync(reader, SlotVersionNames.Previous);

					// New live save: old must be the previous one. Old live save: old is missing, or a copy of it (the
					// fallback copies before it writes).
					var whole = live == "a=2 b=2" ? old == "a=1 b=1" : live == "a=1 b=1" && (old == Missing || old == "a=1 b=1");

					if (whole == false)
						failures.Append($"crash after {crashAfter}: live {live}, old {old}\n{storage.DescribeLog()}\n");

					// A crash in the metadata step fails nothing: the file then reads as stale.
					if (completed)
					{
						using var metadata = await reader.ReadMetadataAsync(Slot);
						var expected = result.MetadataSaved ? SlotMetadataState.Matches : SlotMetadataState.Stale;

						if (metadata.State != expected)
							failures.Append($"crash after {crashAfter}: metadata {metadata.State}, expected {expected}\n");
					}
				}

				// Until a run gets through without reaching its crash: every step before it has been crashed on.
				if (crashed == false)
				{
					steps = crashAfter;
					break;
				}
			}

			Assert.Greater(steps, 0);
			Assert.IsEmpty(failures.ToString());
		});

		#endregion

		#region Refusals

		[UnityTest]
		public IEnumerator TrySaveImmediately_AnotherSaveInFlight_ReturnsFalseAndChangesNothing() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			var storage = new SynchronousFaultInjectingStorage(memory).Delay(Kind.Write, 50);
			using var manager = CreateManager("multi-file", storage);

			var running = manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
			var before = memory.Data.Count;
			var waiting = Shards((A, 9), (B, 9));

			Assert.IsFalse(manager.TrySaveImmediately(Slot, waiting, default, out var result), "the same slot");
			Assert.AreEqual(default(SaveResult), result);
			Assert.AreEqual(before, memory.Data.Count);
			Assert.IsTrue(waiting.All(shard => shard.IsDirty), "a refused save clears no dirty flag");

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
			Assert.IsTrue(manager.TrySaveImmediately("other", Shards((A, 3)), default, out _), "another slot isn't locked");
#else
			Assert.IsFalse(manager.TrySaveImmediately("other", Shards((A, 3)), default, out _),
				"without slot locks any operation in flight refuses it");
#endif

			await running;
			Assert.AreEqual("a=1 b=1", Describe(await manager.LoadAsync(Slot)));
			Assert.IsTrue(manager.TrySaveImmediately(Slot, waiting, default, out _), "free again");
			Assert.AreEqual("a=9 b=9", Describe(await manager.LoadAsync(Slot)));
		});

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
		[UnityTest]
		public IEnumerator TrySaveImmediately_FileInUse_ReturnsFalse() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager("single-file", new FileStorage(_directory));
			var gate = StorageGate.Get(Path.GetFullPath(Path.Combine(_directory, Slot + ".save")));
			gate.Enter();

			try
			{
				Assert.IsFalse(manager.TrySaveImmediately(Slot, Shards((A, 1)), default, out _));
			}
			finally
			{
				gate.Exit();
			}

			Assert.IsTrue(manager.TrySaveImmediately(Slot, Shards((A, 1)), default, out _));
			Assert.AreEqual("a=1", Describe(await manager.LoadAsync(Slot)));
		});

		[UnityTest]
		public IEnumerator TrySaveImmediately_MultiFileEnvelopeInUse_ReturnsFalseAndKeepsTheSave() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager("multi-file", new FileStorage(_directory));
			var shards = Shards((A, 1), (B, 1));
			await manager.SaveAsync(Slot, shards);
			Change(shards, A, 2);

			// The commit point is busy: the new shard file may already be written, the save is still the old one.
			var gate = StorageGate.Get(Path.GetFullPath(Path.Combine(_directory, Slot + ".save")));
			gate.Enter();

			try
			{
				Assert.IsFalse(manager.TrySaveImmediately(Slot, shards, default, out _));
			}
			finally
			{
				gate.Exit();
			}

			using (var reader = CreateManager("multi-file", new FileStorage(_directory)))
				Assert.AreEqual("a=1 b=1", Describe(await reader.LoadAsync(Slot)));

			Assert.IsTrue(shards[0].IsDirty, "still to be saved");
			Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, default, out _));
			Assert.AreEqual("a=2 b=1", Describe(await manager.LoadAsync(Slot)));
		});
#endif

		#endregion

		#region Deferred deletes

		[UnityTest]
		public IEnumerator TrySaveImmediately_MultiFileOnlyImmediateSaves_DoesNotAccumulateFiles() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager("multi-file", storage);
			var shards = Shards((A, 0), (B, 0));

			for (var value = 1; value <= 6; value++)
			{
				Change(shards, A, value);
				Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, default, out _));
			}

			// B, the live A, and the A the last save replaced (deleted by the next save).
			Assert.AreEqual(3, ShardFiles(storage));
			Assert.AreEqual("a=6 b=0", Describe(await manager.LoadAsync(Slot)));
		});

		[UnityTest]
		public IEnumerator TrySaveImmediately_MultiFileFileAVersionNames_SurvivesTheDeferredDelete() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager("multi-file", storage);
			var shards = Shards((A, 1), (B, 1));

			await manager.SaveAsync(Slot, shards);
			Change(shards, B, 2);
			Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, new SaveOptions(keepPreviousAs: SlotVersionNames.Previous), out _));

			Change(shards, A, 2);
			await manager.SaveAsync(Slot, shards);
			Change(shards, A, 3);
			Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, default, out _));

			Assert.AreEqual("a=3 b=2", Describe(await manager.LoadAsync(Slot)));
			Assert.AreEqual("a=1 b=1", Describe(await manager.LoadVersionAsync(Slot, SlotVersionNames.Previous)),
				"B's replaced file is named by old");
		});

		[UnityTest]
		public IEnumerator DeleteAsync_MultiFileOverStorageThatCantList_DeletesDeferredFiles() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage { Listable = false };
			using var manager = CreateManager("multi-file", storage);
			var shards = Shards((A, 1), (B, 1));

			await manager.SaveAsync(Slot, shards);
			Change(shards, A, 2);
			Assert.IsTrue(manager.TrySaveImmediately(Slot, shards, default, out _));
			Assert.AreEqual(3, ShardFiles(storage));

			await manager.DeleteAsync(Slot);
			CollectionAssert.IsEmpty(storage.Data.Keys);
		});

		#endregion

		#region Support

		[Test]
		public void SupportsImmediateSave_StorageWithoutSynchronousMembers_IsFalseAndSaveThrows()
		{
			using var overFaults = CreateManager("multi-file", new FaultInjectingStorage(new MemoryStorage()));
			Assert.IsFalse(overFaults.SupportsImmediateSave);
			Assert.Throws<NotSupportedException>(() => overFaults.TrySaveImmediately(Slot, Shards((A, 1)), default, out _));

			using var overChain = CreateManager("single-file", new TransformStorage(new FaultInjectingStorage(new MemoryStorage())));
			Assert.IsFalse(overChain.SupportsImmediateSave);

			using var turnedOff = CreateManager("single-file", new MemoryStorage { Synchronous = false });
			Assert.IsFalse(turnedOff.SupportsImmediateSave);

			using var overFiles = CreateManager("single-file", new TransformStorage(new FileStorage(_directory)));
			Assert.IsTrue(overFiles.SupportsImmediateSave);
		}

		#endregion

		#region Helpers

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
			catch (InvalidOperationException exception) when (exception.Message.StartsWith("No ", StringComparison.Ordinal))
			{
				return Missing;
			}
			catch (Exception exception)
			{
				return $"{exception.GetType().Name}: {exception.Message}";
			}
		}

		// Shard files of the slot, any shard, any generation: "hero/<32 hex>" or "hero/<32 hex>-<8 hex>".
		private static int ShardFiles(MemoryStorage storage)
			=> storage.Data.Keys.Count(key => key.StartsWith(Slot + "/", StringComparison.Ordinal)
				&& (key.Length == Slot.Length + 1 + 32 || key.Length == Slot.Length + 1 + 41));

		#endregion
	}
}
