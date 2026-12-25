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
using UnityEngine.TestTools;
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
	/// Kept versions of a slot (<see cref="IVersionedSaveLayout"/>) through <see cref="SaveManager"/>: both
	/// layouts over a storage that can't move keys (the read-and-write fallback), one that moves them
	/// atomically, and <see cref="FileStorage"/>.
	/// </summary>
	public class SlotVersionTests
	{
		private const string Slot = "hero";
		private const string Old = SlotVersionNames.Previous;
		private const string Missing = "(none)";

		private static readonly Guid A = new("5a1e0000-0000-4000-8000-00000000000a");
		private static readonly Guid B = new("5a1e0000-0000-4000-8000-00000000000b");
		private static readonly Guid C = new("5a1e0000-0000-4000-8000-00000000000c");

		private static readonly string Manual = SlotVersionNames.Backup("manual", new DateTime(2026, 9, 28, 21, 56, 21, DateTimeKind.Utc));
		private static readonly string Auto = SlotVersionNames.Backup("auto", new DateTime(2026, 9, 27, 3, 53, 41, DateTimeKind.Utc));

		private string _directory;

		public static IEnumerable<string> Layouts() => new[] { "single-file", "multi-file" };

		public static IEnumerable<string> Storages() => new[] { "memory", "movable", "file" };

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "uds-versions-" + Guid.NewGuid().ToString("N"));
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		#region Names

		[Test]
		public void Backup_FormatsTheTagAndUtcTime_AndParsesBack()
		{
			var time = new DateTime(2026, 9, 28, 21, 56, 21, DateTimeKind.Utc);
			var name = SlotVersionNames.Backup("auto", time);

			Assert.AreEqual("backup_auto-20260928-215621", name);
			Assert.IsTrue(SlotVersionNames.TryParseBackup(name, out var tag, out var parsed));
			Assert.AreEqual("auto", tag.ToString());
			Assert.AreEqual(time, parsed);
			Assert.AreEqual(DateTimeKind.Utc, parsed.Kind);
			Assert.IsTrue(SlotVersionNames.IsValid(name));
			Assert.IsTrue(SlotVersionNames.IsValid(Old));
		}

		[Test]
		public void Backup_ConvertsLocalTimeToUtc()
		{
			var local = new DateTime(2026, 9, 28, 21, 56, 21, DateTimeKind.Local);

			Assert.AreEqual(SlotVersionNames.Backup("x", local.ToUniversalTime()), SlotVersionNames.Backup("x", local));
		}

		[TestCase("")]
		[TestCase("a-b")]
		[TestCase("a_b")]
		[TestCase("tag with space")]
		[TestCase("ünï")]
		[TestCase("abcdefghijklmnopqrstuvwxyz0123456")]
		public void Backup_RefusesBadTags(string tag)
			=> Assert.Throws<ArgumentException>(() => SlotVersionNames.Backup(tag, DateTime.UtcNow));

		[TestCase("backup_auto-20260230-000000")]
		[TestCase("backup_auto-20261301-000000")]
		[TestCase("backup_auto-20260101-240000")]
		[TestCase("backup_-20260101-000000")]
		[TestCase("Backup_auto-20260101-000000")]
		[TestCase("OLD")]
		[TestCase("olds")]
		[TestCase("backup_auto-2026010-1000000")]
		public void IsValid_RefusesMalformedNames(string name)
			=> Assert.IsFalse(SlotVersionNames.IsValid(name));

		[TestCase("chapter/old", true)]
		[TestCase("chapter/OLD", true)]
		[TestCase("chapter/backup_auto-20260101-000000", true)]
		[TestCase("chapter/BACKUP_Auto-20261399-999999", true)]
		[TestCase("a/b/old", true)]
		[TestCase("old", false)]
		[TestCase("backup_auto-20260101-000000", false)]
		[TestCase("chapter/olds", false)]
		[TestCase("chapter/old/next", false)]
		[TestCase("chapter/backup_auto", false)]
		public void ReservedSlots_AreTheOnesEndingInAVersionSegment(string slot, bool reserved)
			=> Assert.AreEqual(reserved, SlotVersionNames.IsReservedSlot(slot));

		[UnityTest]
		public IEnumerator ReservedSlots_AreRefusedByTheManager([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, new MemoryStorage());

			await AssertThrowsAsync<ArgumentException>(() => manager.SaveAsync("chapter/old", Shards((A, 1))));
			await AssertThrowsAsync<ArgumentException>(() => manager.LoadAsync("chapter/Old"));
			Assert.Throws<ArgumentException>(() => manager.ExistsAsync("chapter/backup_auto-20260101-000000"));
			await AssertThrowsAsync<ArgumentException>(() => manager.DeleteAsync("chapter/old"));

			// A version name is checked as one.
			await AssertThrowsAsync<ArgumentException>(() => manager.SaveAsync("chapter", Shards((A, 1)), new SaveOptions(keepPreviousAs: "previous")));
		});

		[UnityTest]
		public IEnumerator MultiFile_RefusesShardShapedSlots_ThroughTheManager() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager("multi-file", new MemoryStorage());

			await AssertThrowsAsync<ArgumentException>(
				() => manager.LoadAsync("chapter/0123456789abcdef0123456789abcdef"));
		});

		#endregion

		#region FileStorage

		[TestCase("tmp")]
		[TestCase(".TMP")]
		[TestCase("bak")]
		[TestCase("save.bak")]
		[TestCase("x.Tmp")]
		public void FileStorage_RefusesExtensionsEndingInItsOwnSuffixes(string extension)
			=> Assert.Throws<InvalidPathException>(() => new FileStorage(_directory, extension));

		[TestCase("xtmp")]
		[TestCase("tmpx")]
		[TestCase("bakery")]
		public void FileStorage_AcceptsExtensionsThatOnlyContainThem(string extension)
			=> Assert.DoesNotThrow(() => new FileStorage(_directory, extension).Dispose());

		[UnityTest]
		public IEnumerator FileStorage_MovesCopiesAndKeepsThePrevious() => AsyncTest.Run(async () =>
		{
			using var storage = new FileStorage(_directory);

			Assert.IsFalse(await storage.MoveAsync("a", "b"), "nothing to move");
			Assert.IsFalse(await storage.CopyAsync("a", "b"), "nothing to copy");
			Assert.IsFalse(await KeepAsync(storage, "a", "1"), "a first keeping write has nothing to keep");
			Assert.AreEqual("1", await ReadAsync(storage, "a"));
			Assert.AreEqual(Missing, await ReadAsync(storage, "a/old"));

			Assert.IsTrue(await KeepAsync(storage, "a", "2"));
			Assert.AreEqual("2", await ReadAsync(storage, "a"));
			Assert.AreEqual("1", await ReadAsync(storage, "a/old"));

			Assert.IsTrue(await KeepAsync(storage, "a", "3"));
			Assert.AreEqual("2", await ReadAsync(storage, "a/old"), "the version is replaced");

			Assert.IsTrue(await storage.CopyAsync("a", "c"));
			Assert.AreEqual("3", await ReadAsync(storage, "c"));
			Assert.AreEqual("3", await ReadAsync(storage, "a"));

			Assert.IsTrue(await storage.MoveAsync("a/old", "c"));
			Assert.AreEqual("2", await ReadAsync(storage, "c"), "a move replaces the destination");
			Assert.AreEqual(Missing, await ReadAsync(storage, "a/old"));

			Assert.Throws<ArgumentException>(() => storage.MoveAsync("a", "A"));

			var keys = new List<StorageKeyInfo>();
			await storage.PopulateAsync(keys);
			CollectionAssert.AreEquivalent(new[] { "a", "c" }, keys.Select(k => k.Key), "no .tmp or .bak is left or listed");
		});

		#endregion

		#region Versions through the manager

		[UnityTest]
		public IEnumerator KeepingSave_KeepsThePreviousSave([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, CreateStorage(storageKind));

			Assert.IsFalse((await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)), new SaveOptions(keepPreviousAs: Old))).KeptPrevious, "nothing to keep yet");
			Assert.AreEqual(Missing, await DescribeVersionAsync(manager, Old));

			Assert.IsTrue((await manager.SaveAsync(Slot, Shards((A, 2), (B, 1)), new SaveOptions(keepPreviousAs: Old))).KeptPrevious);
			Assert.AreEqual("a=2 b=1", await DescribeAsync(manager));
			Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Old));

			Assert.IsTrue((await manager.SaveAsync(Slot, Shards((A, 3), (C, 1)), new SaveOptions(keepPreviousAs: Old))).KeptPrevious);
			Assert.AreEqual("a=3 c=1", await DescribeAsync(manager));
			Assert.AreEqual("a=2 b=1", await DescribeVersionAsync(manager, Old));

			// A plain save leaves the version alone.
			await manager.SaveAsync(Slot, Shards((A, 4), (C, 1)));
			Assert.AreEqual("a=2 b=1", await DescribeVersionAsync(manager, Old));
		});

		[UnityTest]
		public IEnumerator Versions_AreListedWithTheirTimes([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, CreateStorage(storageKind));
			var before = DateTime.UtcNow.AddMinutes(-1);

			await manager.SaveAsync(Slot, Shards((A, 1)));
			await manager.SaveAsync(Slot, Shards((A, 2)), new SaveOptions(keepPreviousAs: Old));
			Assert.IsTrue(await manager.CopyToVersionAsync(Slot, Manual));

			// Another slot's versions are not this slot's.
			await manager.SaveAsync("hero2", Shards((A, 9)));
			await manager.SaveAsync("hero2", Shards((A, 10)), new SaveOptions(keepPreviousAs: Old));

			var versions = new List<SlotVersionInfo>();
			Assert.AreEqual(2, await manager.ListVersionsAsync(Slot, versions));

			var old = versions.Single(v => v.IsPrevious);
			Assert.IsTrue(old.HasTimestamp && old.TimestampUtc > before, $"old's time: {old.TimestampUtc:o}");
			Assert.Greater(old.Size, 0);

			var manual = versions.Single(v => v.IsPrevious == false);
			Assert.AreEqual(Manual, manual.Name);
			Assert.AreEqual(new DateTime(2026, 9, 28, 21, 56, 21, DateTimeKind.Utc), manual.TimestampUtc);
			Assert.AreEqual("manual", TagOf(manual));
		});

		[UnityTest]
		public IEnumerator Versions_AreCopiedRenamedAndDeleted([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, CreateStorage(storageKind));

			Assert.IsFalse(await manager.CopyToVersionAsync(Slot, Manual), "no save to copy");

			await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
			Assert.IsTrue(await manager.CopyToVersionAsync(Slot, Manual));
			await manager.SaveAsync(Slot, Shards((A, 2), (B, 1)), new SaveOptions(keepPreviousAs: Old));
			await manager.SaveAsync(Slot, Shards((A, 3), (B, 2)), new SaveOptions(keepPreviousAs: Old));

			Assert.IsTrue(await manager.RenameVersionAsync(Slot, Old, Auto));
			Assert.IsFalse(await manager.RenameVersionAsync(Slot, Old, Auto), "old was renamed away");
			Assert.AreEqual(Missing, await DescribeVersionAsync(manager, Old));
			Assert.AreEqual("a=2 b=1", await DescribeVersionAsync(manager, Auto));
			Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Manual));

			Assert.IsTrue(await manager.CopyVersionAsync(Slot, Manual, Old));
			Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Old));

			await manager.DeleteVersionAsync(Slot, Manual);
			await manager.DeleteVersionAsync(Slot, Manual);
			Assert.AreEqual(Missing, await DescribeVersionAsync(manager, Manual));
			Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Old), "a copy survives its source");
			Assert.AreEqual("a=2 b=1", await DescribeVersionAsync(manager, Auto));
			Assert.AreEqual("a=3 b=2", await DescribeAsync(manager));
		});

		[UnityTest]
		public IEnumerator Restore_MakesTheVersionLive_AndKeepsIt([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, CreateStorage(storageKind));

			await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
			await manager.SaveAsync(Slot, Shards((A, 2), (C, 1)), new SaveOptions(keepPreviousAs: Old));

			await manager.RestoreVersionAsync(Slot, Old);
			Assert.AreEqual("a=1 b=1", await DescribeAsync(manager));
			Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Old), "the version stays");

			// Saving after the restore must not lose the version's files.
			var loaded = (await manager.LoadAsync(Slot)).ToList();
			((TestShard)loaded.First(s => (Guid)s.Identifier == A)).value = 5;
			((TestShard)loaded.First(s => (Guid)s.Identifier == A)).MarkDirty();
			await manager.SaveAsync(Slot, loaded);
			Assert.AreEqual("a=5 b=1", await DescribeAsync(manager));
			Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Old));
		});

		[UnityTest]
		public IEnumerator Restore_KeepingTheLiveSaveAsTheSameVersion_SwapsThem([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, CreateStorage(storageKind));

			await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
			await manager.SaveAsync(Slot, Shards((A, 2), (C, 1)), new SaveOptions(keepPreviousAs: Old));

			await manager.RestoreVersionAsync(Slot, Old, Old);
			Assert.AreEqual("a=1 b=1", await DescribeAsync(manager));
			Assert.AreEqual("a=2 c=1", await DescribeVersionAsync(manager, Old));

			await manager.RestoreVersionAsync(Slot, Old, Old);
			Assert.AreEqual("a=2 c=1", await DescribeAsync(manager));
			Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Old));

			await manager.RestoreVersionAsync(Slot, Old, Manual);
			Assert.AreEqual("a=1 b=1", await DescribeAsync(manager));
			Assert.AreEqual("a=2 c=1", await DescribeVersionAsync(manager, Manual));
		});

		[UnityTest]
		public IEnumerator Restore_OfAMissingOrDamagedVersion_ChangesNothing([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager(layout, storage);

			await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
			await manager.SaveAsync(Slot, Shards((A, 2), (B, 1)), new SaveOptions(keepPreviousAs: Old));

			await AssertThrowsAsync<InvalidOperationException>(() => manager.RestoreVersionAsync(Slot, Manual));

			// Damage a byte only the version holds: single-file, the version's own file; multi-file, one of
			// the shard files only "old" names (every shard was rewritten, so none is shared).
			var liveKeys = await LiveKeysAsync(layout, storage);
			var damaged = layout == "single-file"
				? Slot + "/" + Old
				: storage.Data.Keys.Where(k => k.StartsWith(Slot + "/", StringComparison.Ordinal)
					&& k != Slot + "/" + Old && liveKeys.Contains(k) == false).OrderBy(k => k, StringComparer.Ordinal).First();
			storage.Data[damaged][storage.Data[damaged].Length - 1] ^= 0xFF;
			var before = Snapshot(storage);

			await AssertThrowsAsync<SaveCorruptedException>(() => manager.RestoreVersionAsync(Slot, Old));
			Assert.AreEqual(before, Snapshot(storage), "nothing may change");
			Assert.AreEqual("a=2 b=1", await DescribeAsync(manager));
		});

		[UnityTest]
		public IEnumerator Delete_DeletesTheVersionsToo([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			var storage = CreateStorage(storageKind);
			using var manager = CreateManager(layout, storage);

			await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
			await manager.SaveAsync(Slot, Shards((A, 2), (B, 2)), new SaveOptions(keepPreviousAs: Old));
			await manager.CopyToVersionAsync(Slot, Manual);
			await manager.SaveAsync("other", Shards((C, 1)));

			await manager.DeleteAsync(Slot);

			var keys = new List<StorageKeyInfo>();
			await ((IListableStorage)storage).PopulateAsync(keys);
			Assert.IsTrue(keys.All(k => k.Key == "other" || k.Key.StartsWith("other/", StringComparison.Ordinal)),
				string.Join(", ", keys.Select(k => k.Key)));
			Assert.IsTrue(keys.Any(k => k.Key == "other"), "another slot survives");
		});

		[UnityTest]
		public IEnumerator SlotBrowser_GroupsVersionsIntoTheirSlot([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager(layout, storage);

			await manager.SaveAsync(Slot, Shards((A, 1)));
			await manager.SaveAsync(Slot, Shards((A, 2)), new SaveOptions(keepPreviousAs: Old));
			await manager.CopyToVersionAsync(Slot, Manual);

			ISlotKeyMapper mapper = layout == "multi-file" ? new MultiFileSaveLayout(storage) : new SingleFileSaveLayout(storage);
			var slots = new List<SaveSlotInfo>();
			await new SaveSlotBrowser(storage, mapper).PopulateAsync(slots);

			Assert.AreEqual(1, slots.Count, string.Join(", ", slots.Select(s => s.Slot)));
			Assert.AreEqual(Slot, slots[0].Slot);
		});

		[Test]
		public void ManagedLayouts_AndLayoutsWithoutVersions_SayVersionsAreNotSupported()
		{
			using var manager = new SaveManager(new UnityJsonSerializer(), new CapturingLayout());

			Assert.IsFalse(manager.SupportsVersions);
			Assert.Throws<NotSupportedException>(() => manager.SaveAsync(Slot, Shards((A, 1)), new SaveOptions(keepPreviousAs: Old)));
			Assert.Throws<NotSupportedException>(() => manager.LoadVersionAsync(Slot, Old));
		}

		#endregion

		#region Multi-file file sharing

		[UnityTest]
		public IEnumerator MultiFile_VersionsShareShardFiles_AndReleaseThemWhenReplaced() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager("multi-file", storage);
			var store = Shards((A, 1), (B, 1), (C, 1));

			await manager.SaveAsync(Slot, store);
			Assert.AreEqual(3, ShardFileCount(storage));

			Change(store, A, 2);
			await manager.SaveAsync(Slot, store, new SaveOptions(keepPreviousAs: Old));
			Assert.AreEqual(4, ShardFileCount(storage), "old keeps A's first file; B and C are shared");

			Change(store, B, 2);
			await manager.SaveAsync(Slot, store, new SaveOptions(keepPreviousAs: Old));
			Assert.AreEqual(4, ShardFileCount(storage), "A's first file went with the version that named it");
			Assert.AreEqual("a=2 b=1 c=1", await DescribeVersionAsync(manager, Old));

			await manager.DeleteVersionAsync(Slot, Old);
			Assert.AreEqual(3, ShardFileCount(storage));
			Assert.AreEqual("a=2 b=2 c=1", await DescribeAsync(manager));
		});

		[UnityTest]
		public IEnumerator MultiFile_AfterARestore_NewGenerationsSkipThoseAVersionNames() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager("multi-file", storage);
			var store = Shards((A, 1));

			await manager.SaveAsync(Slot, store);
			Change(store, A, 2);
			await manager.SaveAsync(Slot, store, new SaveOptions(keepPreviousAs: Old));

			// Live is back at A's first generation, and the manual backup holds its second.
			await manager.RestoreVersionAsync(Slot, Old, Manual);

			var loaded = (await manager.LoadAsync(Slot)).ToList();
			Change(loaded, A, 3);
			await manager.SaveAsync(Slot, loaded);

			Assert.AreEqual("a=3", await DescribeAsync(manager));
			Assert.AreEqual("a=2", await DescribeVersionAsync(manager, Manual), "the new generation didn't overwrite it");
			Assert.AreEqual("a=1", await DescribeVersionAsync(manager, Old));
		});

		[UnityTest]
		public IEnumerator MultiFile_ANewInstance_FindsTheVersions_AndKeepsTheirFiles() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			var store = Shards((A, 1), (B, 1));

			using (var manager = CreateManager("multi-file", storage))
			{
				await manager.SaveAsync(Slot, store);
				Change(store, A, 2);
				await manager.SaveAsync(Slot, store, new SaveOptions(keepPreviousAs: Old));
				await manager.CopyToVersionAsync(Slot, Manual);
			}

			// The next session: its first save sweeps the slot, which must spare the versions' files.
			using (var manager = CreateManager("multi-file", storage))
			{
				var loaded = (await manager.LoadAsync(Slot)).ToList();
				Change(loaded, A, 3);
				Change(loaded, B, 3);
				await manager.SaveAsync(Slot, loaded);

				Assert.AreEqual("a=3 b=3", await DescribeAsync(manager));
				Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Old));
				Assert.AreEqual("a=2 b=1", await DescribeVersionAsync(manager, Manual));
			}

			// A session that never loads the slot, saving over it: the same.
			using (var manager = CreateManager("multi-file", storage))
			{
				await manager.SaveAsync(Slot, Shards((C, 1)));

				Assert.AreEqual("c=1", await DescribeAsync(manager));
				Assert.AreEqual("a=1 b=1", await DescribeVersionAsync(manager, Old));
				Assert.AreEqual("a=2 b=1", await DescribeVersionAsync(manager, Manual));
			}
		});

		[UnityTest]
		public IEnumerator MultiFile_AfterARestore_SavingStaleShards_WritesEveryShard() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = CreateManager("multi-file", storage);
			var store = Shards((A, 1), (B, 1));

			await manager.SaveAsync(Slot, store);
			Change(store, A, 2);
			await manager.SaveAsync(Slot, store, new SaveOptions(keepPreviousAs: Old));
			await manager.RestoreVersionAsync(Slot, Old);

			// The game ignores the restore and saves what it had in memory: all of it, not a mix.
			await manager.SaveAsync(Slot, store);
			Assert.AreEqual("a=2 b=1", await DescribeAsync(manager));
		});

		#endregion

		#region Crashes

		[UnityTest]
		public IEnumerator KeepingSaveCrash_AtEveryStep_LeavesEachKeyWhole([ValueSource(nameof(Layouts))] string layout,
			[Values(false, true)] bool movable) => AsyncTest.Run(async () =>
		{
			// Before the crashing save: live "a=2", old "a=1".
			var baseline = new MemoryStorage();

			using (var manager = CreateManager(layout, baseline))
			{
				await manager.SaveAsync(Slot, Shards((A, 1), (B, 1)));
				await manager.SaveAsync(Slot, Shards((A, 2), (B, 1)), new SaveOptions(keepPreviousAs: Old));
			}

			var steps = await CountKeepingSaveStepsAsync(layout, baseline, movable);
			var failures = new StringBuilder();

			for (var completed = 0; completed <= steps; completed++)
			{
				var storage = Clone(baseline);
				var faulty = movable ? new MovableFaultInjectingStorage(storage, false) : new FaultInjectingStorage(storage, false);

				using (var manager = CreateManager(layout, faulty))
				{
					await manager.LoadAsync(Slot);
					faulty.Log.Clear();
					faulty.CrashAfter(completed);

					try { await manager.SaveAsync(Slot, Shards((A, 3), (C, 1)), new SaveOptions(keepPreviousAs: Old)); }
					catch (InjectedStorageFaultException exception) when (exception.IsCrash) { }
				}

				using (var manager = CreateManager(layout, storage))
				{
					var live = await DescribeAsync(manager);
					var old = await DescribeVersionAsync(manager, Old);

					if ((live == "a=2 b=1" || live == "a=3 c=1") == false || (old == "a=1 b=1" || old == "a=2 b=1") == false)
						failures.Append($"crash after {completed} of {steps}: live {live}, old {old}\n{faulty.DescribeLog()}\n");

					// The next save cleans up whatever the crash left.
					await manager.SaveAsync(Slot, Shards((A, 4), (C, 1)), new SaveOptions(keepPreviousAs: Old));

					if (await DescribeVersionAsync(manager, Old) != live)
						failures.Append($"crash after {completed}: the next keeping save didn't keep {live}\n");
				}
			}

			Assert.IsTrue(failures.Length == 0, $"{layout}, movable {movable}:\n{failures}");
		});

		[UnityTest]
		public IEnumerator FileStorage_KeepingWriteFailing_AtEveryStep_LeavesEachKeyWhole([Values(false, true)] bool torn)
			=> AsyncTest.Run(async () =>
		{
			var steps = await CountFileKeepingStepsAsync();
			var failures = new StringBuilder();

			for (var step = 0; step < steps; step++)
			{
				await PrepareFileKeepingAsync();
				var files = new CountingFileOperations { FailAt = step, Torn = torn };

				try { await KeepAsync(new FileStorage(_directory, null, files), "slot", "next"); }
				catch (IOException) { }

				using var storage = new FileStorage(_directory);
				var live = await ReadAsync(storage, "slot");
				var old = await ReadAsync(storage, "slot/old");

				// Live: the old save or the new one. Old: the version it held, or the save it is being given.
				if ((live == "live" || live == "next") == false || (old == "older" || old == "live") == false)
					failures.Append($"failing step {step} of {steps}: live {live}, old {old}\n{files.Describe()}\n");
			}

			Assert.IsTrue(failures.Length == 0, failures.ToString());
		});

		[UnityTest]
		public IEnumerator FileStorage_MoveFailing_AtEveryStep_LosesNoValue() => AsyncTest.Run(async () =>
		{
			var counter = new CountingFileOperations();
			await PrepareFileMoveAsync();
			await new FileStorage(_directory, null, counter).MoveAsync("from", "to");
			var steps = counter.Count;
			var failures = new StringBuilder();

			for (var step = 0; step < steps; step++)
			{
				await PrepareFileMoveAsync();
				var files = new CountingFileOperations { FailAt = step };

				try { await new FileStorage(_directory, null, files).MoveAsync("from", "to"); }
				catch (IOException) { }

				using var storage = new FileStorage(_directory);
				var from = await ReadAsync(storage, "from");
				var to = await ReadAsync(storage, "to");

				// Moved or not moved, never lost: "moving" is under one of the keys, "replaced" only under "to".
				var whole = from == "moving" && to == "replaced" || from == Missing && to == "moving";
				if (whole == false)
					failures.Append($"failing step {step} of {steps}: from {from}, to {to}\n{files.Describe()}\n");
			}

			Assert.IsTrue(failures.Length == 0, failures.ToString());
		});

		#endregion

		#region Helpers

		private IStorage CreateStorage(string kind) => kind switch
		{
			"memory" => new MemoryStorage(),
			"movable" => new MovableFaultInjectingStorage(new MemoryStorage()),
			_ => new FileStorage(_directory),
		};

		private static SaveManager CreateManager(string layout, IStorage storage)
		{
			ISaveLayout saveLayout = layout == "multi-file"
				? new MultiFileSaveLayout(storage)
				: new SingleFileSaveLayout(storage);
			return new SaveManager(new UnityJsonSerializer(), saveLayout);
		}

		private static List<IDataShard> Shards(params (Guid Id, int Value)[] state)
			=> state.Select(s => (IDataShard)new TestShard(s.Id, s.Value)).ToList();

		private static void Change(List<IDataShard> shards, Guid id, int value)
		{
			var shard = (TestShard)shards.First(s => (Guid)s.Identifier == id);
			shard.value = value;
			shard.MarkDirty();
		}

		private static string Describe(IEnumerable<IDataShard> shards)
			=> string.Join(" ", shards.Cast<TestShard>()
				.OrderBy(s => (Guid)s.Identifier)
				.Select(s => $"{Name((Guid)s.Identifier)}={s.value}"));

		private static string Name(Guid id) => id == A ? "a" : id == B ? "b" : id == C ? "c" : id.ToString();

		private static async StringTask DescribeAsync(SaveManager manager)
		{
			try
			{
				return await manager.ExistsAsync(Slot) ? Describe(await manager.LoadAsync(Slot)) : Missing;
			}
			catch (Exception exception)
			{
				return $"{exception.GetType().Name}: {exception.Message}";
			}
		}

		private static async StringTask DescribeVersionAsync(SaveManager manager, string version)
		{
			try
			{
				return Describe(await manager.LoadVersionAsync(Slot, version));
			}
			catch (InvalidOperationException exception) when (exception.Message.StartsWith("No version", StringComparison.Ordinal))
			{
				return Missing;
			}
			catch (Exception exception)
			{
				return $"{exception.GetType().Name}: {exception.Message}";
			}
		}

		// Span locals are forbidden in async tests.
		private static string TagOf(in SlotVersionInfo version)
			=> version.TryGetTag(out var tag) ? tag.ToString() : null;

		private static int ShardFileCount(MemoryStorage storage)
			=> storage.Data.Keys.Count(k => k.StartsWith(Slot + "/", StringComparison.Ordinal) && SlotVersionNames.IsReservedSlot(k) == false);

		/// <summary>The keys the live save reads (its envelope and, for multi-file, the shard files it names).</summary>
		private static async System.Threading.Tasks.Task<HashSet<string>> LiveKeysAsync(string layout, MemoryStorage storage)
		{
			var probe = new FaultInjectingStorage(storage, ownsInner: false);

			using (var manager = CreateManager(layout, probe))
				await manager.LoadAsync(Slot);

			return new HashSet<string>(probe.Log.Where(o => o.Kind == FaultInjectingStorage.OperationKind.Read).Select(o => o.Key));
		}

		private static string Snapshot(MemoryStorage storage)
			=> string.Join("\n", storage.Data.OrderBy(p => p.Key, StringComparer.Ordinal)
				.Select(p => p.Key + ":" + Convert.ToBase64String(p.Value)));

		private static MemoryStorage Clone(MemoryStorage source)
		{
			var clone = new MemoryStorage();
			foreach (var pair in source.Data)
				clone.Data[pair.Key] = (byte[])pair.Value.Clone();

			return clone;
		}

		private static async System.Threading.Tasks.Task<int> CountKeepingSaveStepsAsync(string layout, MemoryStorage baseline, bool movable)
		{
			var storage = Clone(baseline);
			var faulty = movable ? new MovableFaultInjectingStorage(storage, false) : new FaultInjectingStorage(storage, false);

			using var manager = CreateManager(layout, faulty);
			await manager.LoadAsync(Slot);
			faulty.Log.Clear();
			await manager.SaveAsync(Slot, Shards((A, 3), (C, 1)), new SaveOptions(keepPreviousAs: Old));
			return faulty.Log.Count;
		}

		private async TaskType PrepareFileKeepingAsync()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);

			using var storage = new FileStorage(_directory);
			await KeepAsync(storage, "slot", "older");
			await KeepAsync(storage, "slot", "live");
		}

		private async System.Threading.Tasks.Task<int> CountFileKeepingStepsAsync()
		{
			await PrepareFileKeepingAsync();
			var files = new CountingFileOperations();
			await KeepAsync(new FileStorage(_directory, null, files), "slot", "next");
			return files.Count;
		}

		private async TaskType PrepareFileMoveAsync()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);

			using var storage = new FileStorage(_directory);
			await WriteAsync(storage, "from", "moving");
			await WriteAsync(storage, "to", "replaced");
		}

		private static async System.Threading.Tasks.Task<bool> KeepAsync(IMovableStorage storage, string key, string text)
		{
			var data = new Unity.Collections.NativeArray<byte>(Encoding.UTF8.GetBytes(text), Unity.Collections.Allocator.Persistent);

			try
			{
				return await storage.WriteKeepingPreviousAsync(key, data, key + "/old");
			}
			finally
			{
				data.Dispose();
			}
		}

		private static async TaskType WriteAsync(IStorage storage, string key, string text)
		{
			var data = new Unity.Collections.NativeArray<byte>(Encoding.UTF8.GetBytes(text), Unity.Collections.Allocator.Persistent);

			try
			{
				await storage.WriteAsync(key, data);
			}
			finally
			{
				data.Dispose();
			}
		}

		private static async StringTask ReadAsync(IStorage storage, string key)
		{
			using var read = await storage.TryReadAsync(key, Unity.Collections.Allocator.Persistent);
			return read.Found ? Encoding.UTF8.GetString(read.Data.ToArray()) : Missing;
		}

		private static async TaskType AssertThrowsAsync<T>(Func<TaskType> action) where T : Exception
		{
			try
			{
				await action();
			}
			catch (T)
			{
				return;
			}

			Assert.Fail($"Expected {typeof(T).Name}.");
		}

		/// <summary>The real file system, failing the call at <see cref="FailAt"/> (a <c>.tmp</c> write torn in half for <see cref="Torn"/>).</summary>
		private sealed class CountingFileOperations : IFileOperations
		{
			private readonly List<string> _log = new();

			public int FailAt { get; set; } = -1;
			public bool Torn { get; set; }

			public int Count => _log.Count;

			public string Describe() => string.Join("\n", _log.Select((l, i) => $"  {i}: {l}"));

			public bool FileExists(string path)
			{
				Step("FileExists " + Role(path));
				return PlatformFileOperations.Instance.FileExists(path);
			}

			public bool DirectoryExists(string path)
			{
				Step("DirectoryExists");
				return PlatformFileOperations.Instance.DirectoryExists(path);
			}

			public long FileLength(string path)
			{
				Step("FileLength " + Role(path));
				return PlatformFileOperations.Instance.FileLength(path);
			}

			public void CreateDirectory(string path)
			{
				Step("CreateDirectory");
				PlatformFileOperations.Instance.CreateDirectory(path);
			}

			public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
			{
				if (Torn && _log.Count == FailAt)
				{
					_log.Add("WriteAndFlush " + Role(path) + " (torn)");
					PlatformFileOperations.Instance.WriteAndFlush(path, data.Slice(0, data.Length / 2));
					throw new IOException("Injected torn write.");
				}

				Step("WriteAndFlush " + Role(path));
				PlatformFileOperations.Instance.WriteAndFlush(path, data);
			}

			public void CopyAndFlush(string source, string destination)
			{
				Step($"CopyAndFlush {Role(source)} -> {Role(destination)}");
				PlatformFileOperations.Instance.CopyAndFlush(source, destination);
			}

			public void Move(string source, string destination)
			{
				Step($"Move {Role(source)} -> {Role(destination)}");
				PlatformFileOperations.Instance.Move(source, destination);
			}

			public void Delete(string path)
			{
				Step("Delete " + Role(path));
				PlatformFileOperations.Instance.Delete(path);
			}

			private void Step(string operation)
			{
				var index = _log.Count;
				_log.Add(operation);

				if (index == FailAt)
					throw new IOException($"Injected failure at step {index}: {operation}.");
			}

			private static string Role(string path) => Path.GetFileName(path);
		}

		#endregion
	}
}
