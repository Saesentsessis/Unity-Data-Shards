using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Unity.Collections;
using UnityEngine;
using UnityEngine.TestTools;
using Kind = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationKind;
#if PERSISTENCE_HAS_UNITASK
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using BoolTask = System.Threading.Tasks.Task<bool>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
using StringTask = System.Threading.Tasks.Task<string>;
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Regression tests for the findings of the 0.8.0 audit (2026-12-10). Each test reproduces one
	/// finding's failure scenario and fails on the code before its fix.
	/// </summary>
	public class AuditRegressionTests
	{
		private const string Slot = "hero";
		private const string Old = SlotVersionNames.Previous;
		private const string Missing = "(none)";

		private static readonly Guid A = new("a0d17000-0000-4000-8000-00000000000a");
		private static readonly Guid B = new("a0d17000-0000-4000-8000-00000000000b");
		private static readonly Guid C = new("a0d17000-0000-4000-8000-00000000000c");

		private static readonly string Manual = SlotVersionNames.Backup("manual", new DateTime(2026, 9, 28, 21, 56, 21, DateTimeKind.Utc));

		public static IEnumerable<string> Layouts() => new[] { "single-file", "multi-file" };

		#region a. Clean shards that the slot doesn't hold

		[UnityTest]
		public IEnumerator SavingALoadedVersion_IntoItsSlot_WritesTheVersionsShards() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager("multi-file", new MemoryStorage());

			await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
			await manager.SaveAsync(Slot, Shards((A, 2), (B, 2)), new SaveOptions(keepPreviousAs: Old));

			await manager.LoadAsync(Slot);
			var version = await manager.LoadVersionAsync(Slot, Old);
			await manager.SaveAsync(Slot, version);

			Assert.AreEqual("a=1 b=1", await DescribeAsync(manager, null), "the slot holds what was saved into it");
		});

		[UnityTest]
		public IEnumerator SavingShardsLoadedFromAnotherSlot_WritesThemAll() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = CreateManager("multi-file", storage))
			{
				await writer.SaveAsync("b", Shards((A, 5), (B, 5)));
				await writer.SaveAsync("a", Shards((A, 1), (B, 1)));
			}

			using var manager = CreateManager("multi-file", storage);
			await manager.LoadAsync("b");
			var fromA = await manager.LoadAsync("a");

			await manager.SaveAsync("b", fromA);

			Assert.AreEqual("a=1 b=1", Describe(await manager.LoadAsync("b")));
		});

		[UnityTest]
		public IEnumerator AVersionCallBeforeTheFirstSave_DoesNotMakeTheSaveIncremental() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = CreateManager("multi-file", storage))
			{
				await writer.SaveAsync("x", Shards((A, 5), (B, 5)));
				await writer.SaveAsync("y", Shards((A, 1), (B, 1)));
			}

			var layout = new MultiFileSaveLayout(storage);
			using var manager = new SaveManager(new UnityJsonSerializer(), layout);
			var fromY = await manager.LoadAsync("y");

			// A backup policy's rotation runs before the save, and looks at the slot's envelope.
			await manager.CopyToVersionAsync("x", Manual);
			Assert.AreEqual(0, PersistedCount(layout, "x"), "a slot only looked at for a version call reports nothing");

			await manager.SaveAsync("x", fromY);

			Assert.AreEqual("a=1 b=1", Describe(await manager.LoadAsync("x")));
			Assert.AreEqual("a=5 b=5", Describe(await manager.LoadVersionAsync("x", Manual)));
		});

		[UnityTest]
		public IEnumerator OneListSavedToTwoSlotsInTurn_KeepsBothCurrent() => AsyncTest.Run(async () =>
		{
			// An autosave ring, or a manual slot beside an autosave: the save to one slot clears the flags of
			// shards the other slot hasn't received yet.
			using var manager = CreateManager("multi-file", new MemoryStorage());
			var shards = Shards((A, 1), (B, 1));

			await manager.SaveAsync("a", shards);
			await manager.SaveAsync("b", shards);
			Change(shards, A, 2);
			await manager.SaveAsync("a", shards);
			await manager.SaveAsync("b", shards);

			Assert.AreEqual("a=2 b=1", Describe(await manager.LoadAsync("a")));
			Assert.AreEqual("a=2 b=1", Describe(await manager.LoadAsync("b")));
		});

		[UnityTest]
		public IEnumerator AListLoadedFromOneSlot_SavedToAnother_ThenBack_KeepsTheFirstCurrent() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = CreateManager("multi-file", storage))
				await writer.SaveAsync("a", Shards((A, 1), (B, 1)));

			using var manager = CreateManager("multi-file", storage);
			var shards = await manager.LoadAsync("a");

			// The quick-save next to an autosave: the save to "b" clears A's flag, which "a" never received.
			Change(shards, A, 2);
			await manager.SaveAsync("b", shards);
			await manager.SaveAsync("a", shards);

			Assert.AreEqual("a=2 b=1", Describe(await manager.LoadAsync("a")));
		});

		[UnityTest]
		public IEnumerator RepeatedSavesToOneSlot_AfterAnotherSlot_AreIncrementalAgain() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager("multi-file", storage);
			var shards = Shards((A, 1), (B, 1));

			await manager.SaveAsync("a", shards);
			await manager.SaveAsync("b", shards);
			await manager.SaveAsync("a", shards);

			Change(shards, A, 2);
			var before = storage.WriteCounts.Values.Sum();
			await manager.SaveAsync("a", shards);

			Assert.AreEqual(2, storage.WriteCounts.Values.Sum() - before, "one shard file and the envelope");
			Assert.AreEqual("a=2 b=1", Describe(await manager.LoadAsync("a")));
		});

		[UnityTest]
		public IEnumerator LoadAsStore_ThenSave_StaysIncremental() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = CreateManager("multi-file", storage))
				await writer.SaveAsync(Slot, Shards((A, 1), (B, 1), (C, 1)));

			using var manager = CreateManager("multi-file", storage);
			var store = await manager.LoadAsStoreAsync(Slot);
			((TestShard)store.First(s => (Guid)s.Identifier == A)).value = 2;
			((TestShard)store.First(s => (Guid)s.Identifier == A)).MarkDirty();

			var before = storage.WriteCounts.Values.Sum();
			await manager.SaveAsync(Slot, store);

			Assert.AreEqual(2, storage.WriteCounts.Values.Sum() - before, "one shard file and the envelope");
			Assert.AreEqual("a=2 b=1 c=1", Describe(await manager.LoadAsync(Slot)));
		});

		#endregion

		#region b. Version records after a failed operation

		[UnityTest]
		public IEnumerator AFailedKeepingSave_ThenAPlainSave_KeepsTheVersionLoadable() => AsyncTest.Run(async () =>
		{
			// A storage that can't move keys: the keeping save copies the envelope into "old" first.
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = CreateManager("multi-file", storage);
			var store = Shards((A, 1), (B, 1));

			await manager.SaveAsync(Slot, store);
			Change(store, A, 2);
			await manager.SaveAsync(Slot, store, new SaveOptions(keepPreviousAs: Old));

			// The copy into "old" succeeds, the new envelope's write fails.
			Change(store, A, 3);
			storage.FailWhen((kind, key) => kind == Kind.Write && key == Slot);

			try
			{
				await manager.SaveAsync(Slot, store, new SaveOptions(keepPreviousAs: Old));
				Assert.Fail("The injected failure didn't surface.");
			}
			catch (InjectedStorageFaultException)
			{
			}

			storage.Recover();
			Change(store, A, 4);
			await manager.SaveAsync(Slot, store);

			Assert.AreEqual("a=4 b=1", await DescribeAsync(manager, null));
			Assert.AreEqual("a=2 b=1", await DescribeAsync(manager, Old), "old names files the clean-up must not delete");
		});

		#endregion

		#region c. FileStorage's path cache

		[UnityTest]
		public IEnumerator FileStorage_ForgetsThePathsOfDeletedAndMovedKeys() => AsyncTest.Run(async () =>
		{
			var directory = Path.Combine(Path.GetTempPath(), "uds-paths-" + Guid.NewGuid().ToString("N"));

			try
			{
				using var storage = new FileStorage(directory);

				for (var i = 0; i < 10; i++)
					await WriteAsync(storage, "k" + i, "value");

				Assert.AreEqual(10, storage.CachedPathCount);

				for (var i = 0; i < 5; i++)
					await storage.DeleteAsync("k" + i);

				Assert.AreEqual(5, storage.CachedPathCount, "deleted keys leave the cache");

				await storage.MoveAsync("k5", "moved");
				Assert.AreEqual(5, storage.CachedPathCount, "a move's source leaves it, its destination joins it");
			}
			finally
			{
				if (Directory.Exists(directory))
					Directory.Delete(directory, true);
			}
		});

		[UnityTest]
		public IEnumerator MultiFile_OverFileStorage_DoesNotCacheEveryGeneration() => AsyncTest.Run(async () =>
		{
			var directory = Path.Combine(Path.GetTempPath(), "uds-paths-" + Guid.NewGuid().ToString("N"));

			try
			{
				var storage = new FileStorage(directory);
				using var manager = CreateManager("multi-file", storage);
				var store = Shards((A, 0), (B, 0));

				for (var i = 1; i <= 20; i++)
				{
					Change(store, A, i);
					await manager.SaveAsync(Slot, store);
				}

				// The envelope, B's file and A's live generation, plus at most a few being replaced.
				Assert.LessOrEqual(storage.CachedPathCount, 5, "each save's replaced generation was deleted, and forgotten");
			}
			finally
			{
				if (Directory.Exists(directory))
					Directory.Delete(directory, true);
			}
		});

		#endregion

		#region e. Clean-up after the commit

		[UnityTest]
		public IEnumerator CancellingAfterTheCommit_DoesNotFailTheSave() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = CreateManager("multi-file", storage);
			var store = Shards((A, 1), (B, 1));
			await manager.SaveAsync(Slot, store);

			// The caller cancels just as the replaced file's delete starts, after the envelope is written.
			using var cancellation = new CancellationTokenSource();
			storage.Delay(Kind.Delete, 1);
			storage.FailWhen((kind, _) =>
			{
				if (kind == Kind.Delete)
					cancellation.Cancel();

				return false;
			});

			Change(store, A, 2);
			await manager.SaveAsync(Slot, store, cancellation.Token);

			Assert.IsFalse(store[0].IsDirty, "the committed save cleared the dirty flag");
			Assert.AreEqual("a=2 b=1", await DescribeAsync(manager, null));
		});

		[UnityTest]
		public IEnumerator AFailedSweep_IsRetriedByTheNextSave() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();

			using (var writer = CreateManager("multi-file", memory))
				await writer.SaveAsync(Slot, Shards((A, 1), (B, 1)));

			// A file a crashed save left behind: a shard key no envelope names.
			var stray = Slot + "/0123456789abcdef0123456789abcdef-00000009";
			memory.Data[stray] = new byte[] { 1, 2, 3 };

			var storage = new FaultInjectingStorage(memory, ownsInner: false);
			using var manager = CreateManager("multi-file", storage);
			var store = (await manager.LoadAsync(Slot)).ToList();

			storage.FailWhen((kind, _) => kind == Kind.Delete);
			LogAssert.Expect(LogType.Warning, new Regex("deleting the files it no longer needs failed"));
			Change(store, A, 2);
			await manager.SaveAsync(Slot, store);
			Assert.IsTrue(memory.Data.ContainsKey(stray), "the sweep's delete failed");

			storage.Recover();
			Change(store, A, 3);
			await manager.SaveAsync(Slot, store);

			Assert.IsFalse(memory.Data.ContainsKey(stray), "the next save swept again");
			Assert.AreEqual("a=3 b=1", Describe(await manager.LoadAsync(Slot)));
		});

		#endregion

		#region f. Delete order, unknown versions, backups without listing

		[UnityTest]
		public IEnumerator Delete_RemovesTheVersionsBeforeTheSave([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = CreateManager(layout, storage);

			await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
			await manager.SaveAsync(Slot, Shards((A, 2), (B, 2)), new SaveOptions(keepPreviousAs: Old));
			await manager.CopyToVersionAsync(Slot, Manual);
			storage.Log.Clear();

			await manager.DeleteAsync(Slot);

			var deletes = storage.Log.Where(o => o.Kind == Kind.Delete).Select(o => o.Key).ToList();
			var envelope = deletes.IndexOf(Slot);
			var lastVersion = deletes.FindLastIndex(k => SlotVersionNames.IsReservedSlot(k));
			var firstShard = deletes.FindIndex(k => k.StartsWith(Slot + "/", StringComparison.Ordinal) && SlotVersionNames.IsReservedSlot(k) == false);

			Assert.GreaterOrEqual(envelope, 0, storage.DescribeLog());
			Assert.Less(lastVersion, envelope, "every version goes before the save\n" + storage.DescribeLog());

			if (firstShard >= 0)
				Assert.Greater(firstShard, envelope, "shard files go after the envelope\n" + storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator DeleteCrash_NeverLeavesVersionsWithoutTheirSave([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var baseline = new MemoryStorage();

			using (var manager = CreateManager(layout, baseline))
			{
				await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
				await manager.SaveAsync(Slot, Shards((A, 2), (B, 2)), new SaveOptions(keepPreviousAs: Old));
				await manager.CopyToVersionAsync(Slot, Manual);
			}

			var counter = new FaultInjectingStorage(Clone(baseline));

			using (var manager = CreateManager(layout, counter))
				await manager.DeleteAsync(Slot);

			var steps = counter.Log.Count;
			var failures = new StringBuilder();

			for (var completed = 0; completed <= steps; completed++)
			{
				var storage = Clone(baseline);
				var faulty = new FaultInjectingStorage(storage, ownsInner: false);

				using (var manager = CreateManager(layout, faulty))
				{
					faulty.CrashAfter(completed);

					try { await manager.DeleteAsync(Slot); }
					catch (InjectedStorageFaultException exception) when (exception.IsCrash) { }
				}

				var orphans = storage.Data.Keys.Where(k => SlotVersionNames.IsReservedSlot(k)).ToList();

				if (storage.Data.ContainsKey(Slot) == false && orphans.Count > 0)
					failures.Append($"crash after {completed} of {steps}: versions {string.Join(", ", orphans)} without their save\n");
			}

			Assert.IsTrue(failures.Length == 0, failures.ToString());
		});

		[UnityTest]
		public IEnumerator DeletingAVersionThisInstanceDidNotKnow_DeletesItsFiles() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			var storage = new UnlistableStorage(memory);
			using var other = CreateManager("multi-file", storage);
			using var manager = CreateManager("multi-file", storage);

			await other.SaveAsync(Slot, Shards((A, 1), (B, 1)));

			// This instance looks at the slot while it has no "old" yet.
			await manager.DeleteVersionAsync(Slot, Old);

			// Another instance keeps the previous save; this one loads the result, then deletes "old".
			await other.SaveAsync(Slot, Shards((A, 2), (B, 2)), new SaveOptions(keepPreviousAs: Old));
			await manager.LoadAsync(Slot);
			await manager.DeleteVersionAsync(Slot, Old);

			var shardFiles = memory.Data.Keys.Count(k => k.StartsWith(Slot + "/", StringComparison.Ordinal));
			Assert.AreEqual(2, shardFiles, "old's files went with it: " + string.Join(", ", memory.Data.Keys));
		});

		[UnityTest]
		public IEnumerator Backups_NeedAStorageThatCanList([ValueSource(nameof(Layouts))] string layout) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, new UnlistableStorage(new MemoryStorage()));

			await manager.SaveAsync(Slot, Shards((A, 1)));
			Assert.IsTrue((await manager.SaveAsync(Slot, Shards((A, 2)), new SaveOptions(keepPreviousAs: Old))).KeptPrevious, "old works anywhere");

			await AssertNotSupportedAsync(async () => await manager.SaveAsync(Slot, Shards((A, 3)), new SaveOptions(keepPreviousAs: Manual)));
			await AssertNotSupportedAsync(async () => await manager.CopyToVersionAsync(Slot, Manual));
			await AssertNotSupportedAsync(async () => await manager.RenameVersionAsync(Slot, Old, Manual));
			await AssertNotSupportedAsync(() => manager.RestoreVersionAsync(Slot, Old, Manual));

			Assert.AreEqual("a=2", Describe(await manager.LoadAsync(Slot)), "nothing changed");
			Assert.AreEqual("a=1", Describe(await manager.LoadVersionAsync(Slot, Old)));
		});

		#endregion

		#region h. Synchronous argument checks

		[Test]
		public void SaveAndLoad_RefuseABadSlot_BeforeReturningATask()
		{
			using var manager = CreateManager("multi-file", new MemoryStorage());

			Assert.Throws<ArgumentNullException>(() => manager.SaveAsync(null, Shards((A, 1))));
			Assert.Throws<ArgumentException>(() => manager.SaveAsync("x/old", Shards((A, 1))));
			Assert.Throws<ArgumentException>(() => manager.LoadAsync("x/old"));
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
				.Select(s => $"{((Guid)s.Identifier == A ? "a" : (Guid)s.Identifier == B ? "b" : "c")}={s.value}"));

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

		// Span locals are forbidden in async tests.
		private static int PersistedCount(MultiFileSaveLayout layout, string slot) => layout.GetPersistedIds(slot).Length;

		private static MemoryStorage Clone(MemoryStorage source)
		{
			var clone = new MemoryStorage();
			foreach (var pair in source.Data)
				clone.Data[pair.Key] = (byte[])pair.Value.Clone();

			return clone;
		}

		private static async TaskType WriteAsync(IStorage storage, string key, string text)
		{
			var data = new NativeArray<byte>(Encoding.UTF8.GetBytes(text), Allocator.Persistent);

			try
			{
				await storage.WriteAsync(key, data);
			}
			finally
			{
				data.Dispose();
			}
		}

		private static async TaskType AssertNotSupportedAsync(Func<TaskType> action)
		{
			try
			{
				await action();
			}
			catch (NotSupportedException)
			{
				return;
			}

			Assert.Fail("Expected NotSupportedException.");
		}

		/// <summary>A storage that can't list its keys (PlayerPrefs on some platforms, a custom backend).</summary>
		private sealed class UnlistableStorage : IStorage
		{
			private readonly IStorage _inner;

			public UnlistableStorage(IStorage inner) => _inner = inner;

			public StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
				=> _inner.TryReadAsync(key, allocator, cancellation);

			public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
				=> _inner.WriteAsync(key, data, cancellation);

			public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
				=> _inner.ExistsAsync(key, cancellation);

			public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
				=> _inner.DeleteAsync(key, cancellation);

			public void Dispose() => _inner.Dispose();
		}

		#endregion
	}
}
