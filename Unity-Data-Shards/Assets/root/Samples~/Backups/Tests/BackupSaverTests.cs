using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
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
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

namespace Saesentsessis.Persistence.Samples.Backups.Tests
{
	/// <summary>
	/// The Backups sample's policy over both layouts: the default rotation, saves without <c>old</c>, manual
	/// backups, and recovery from a damaged live save. Compiled only where the sample is imported and the
	/// Test Framework is installed.
	/// </summary>
	public class BackupSaverTests
	{
		private const string Slot = "world";

		private static readonly DateTime Start = new(2026, 9, 26, 2, 19, 4, DateTimeKind.Utc);

		public static IEnumerable<string> Layouts() => new[] { "single-file", "multi-file" };

		[UnityTest]
		public IEnumerator Default_KeepsOneRecentBackupAndThreeSpacedTwelveHoursApart([ValueSource(nameof(Layouts))] string layout)
			=> Run(async () =>
		{
			var clock = new Clock(Start);
			using var manager = CreateManager(layout, new InMemoryStorage());
			var saver = new BackupSaver(manager, BackupPolicy.Default, clock.Now);

			// A save every hour for three days.
			for (var hour = 0; hour < 72; hour++)
			{
				await saver.SaveAsync(Slot, Shards(hour));
				clock.Advance(TimeSpan.FromHours(1));
			}

			var backups = await AutoBackupsAsync(manager);
			var now = clock.Now();

			Assert.AreEqual(4, backups.Count, Describe(backups));
			Assert.LessOrEqual(now - backups[0], TimeSpan.FromHours(2) + TimeSpan.FromHours(1), Describe(backups));

			for (var i = 1; i < backups.Count - 1; i++)
				Assert.GreaterOrEqual(backups[i] - backups[i + 1], TimeSpan.FromHours(12), Describe(backups));

			Assert.AreEqual(70, await LoadValueAsync(manager, SlotVersionNames.Previous), "old is the save before the last");
			Assert.AreEqual(71, await LoadValueAsync(manager, null));
		});

		[UnityTest]
		public IEnumerator ABackup_IsOldRotated_SoItHoldsTheSaveBeforeThePreviousOne([ValueSource(nameof(Layouts))] string layout) => Run(async () =>
		{
			var clock = new Clock(Start);
			using var manager = CreateManager(layout, new InMemoryStorage());
			var saver = new BackupSaver(manager, BackupPolicy.Default, clock.Now);

			Assert.IsFalse(await saver.SaveAsync(Slot, Shards(1)), "nothing to back up yet");
			clock.Advance(TimeSpan.FromMinutes(10));
			Assert.IsFalse(await saver.SaveAsync(Slot, Shards(2)), "a backup is due, but there is no old to rotate yet");
			clock.Advance(TimeSpan.FromMinutes(10));
			Assert.IsTrue(await saver.SaveAsync(Slot, Shards(3)), "old rotates into the first backup");

			var backups = await AutoBackupsAsync(manager);
			Assert.AreEqual(1, backups.Count);
			Assert.AreEqual(1, await LoadValueAsync(manager, SlotVersionNames.Backup(BackupPolicy.AutoTag, backups[0])),
				"the backup holds what old held: the save before the previous one");
			Assert.AreEqual(2, await LoadValueAsync(manager, SlotVersionNames.Previous));

			clock.Advance(TimeSpan.FromMinutes(10));
			Assert.IsFalse(await saver.SaveAsync(Slot, Shards(4)), "the next one waits two hours");
		});

		[UnityTest]
		public IEnumerator WithoutOld_TheBackupIsTheKeptPreviousSave([ValueSource(nameof(Layouts))] string layout) => Run(async () =>
		{
			var clock = new Clock(Start);
			using var manager = CreateManager(layout, new InMemoryStorage());
			var policy = new BackupPolicy(false, 2, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
			var saver = new BackupSaver(manager, policy, clock.Now);

			for (var i = 0; i < 6; i++)
			{
				await saver.SaveAsync(Slot, Shards(i));
				clock.Advance(TimeSpan.FromHours(1));
			}

			var versions = new List<SlotVersionInfo>();
			await manager.ListVersionsAsync(Slot, versions);

			Assert.IsFalse(versions.Any(v => v.IsPrevious), "no old");
			Assert.AreEqual(2, versions.Count);
			Assert.AreEqual(4, await LoadValueAsync(manager, versions.OrderByDescending(v => v.TimestampUtcTicks).First().Name));
		});

		[UnityTest]
		public IEnumerator ManualBackups_AreNeverPruned([ValueSource(nameof(Layouts))] string layout) => Run(async () =>
		{
			var clock = new Clock(Start);
			using var manager = CreateManager(layout, new InMemoryStorage());
			var saver = new BackupSaver(manager, BackupPolicy.Default, clock.Now);

			Assert.IsNull(await saver.BackUpNowAsync(Slot), "no save to back up");

			await saver.SaveAsync(Slot, Shards(1));
			var manual = await saver.BackUpNowAsync(Slot);

			for (var hour = 0; hour < 60; hour++)
			{
				clock.Advance(TimeSpan.FromHours(1));
				await saver.SaveAsync(Slot, Shards(hour + 2));
			}

			Assert.AreEqual(1, await LoadValueAsync(manager, manual));
		});

		[UnityTest]
		public IEnumerator LoadOrRestore_RestoresTheNewestVersionThatLoads([ValueSource(nameof(Layouts))] string layout)
			=> Run(async () =>
		{
			var clock = new Clock(Start);
			var storage = new InMemoryStorage();
			using var manager = CreateManager(layout, storage);
			var saver = new BackupSaver(manager, BackupPolicy.Default, clock.Now);

			for (var i = 1; i <= 4; i++)
			{
				await saver.SaveAsync(Slot, Shards(i));
				clock.Advance(TimeSpan.FromHours(3));
			}

			var healthy = await saver.LoadOrRestoreAsync(Slot);
			Assert.IsFalse(healthy.WasRestored);
			Assert.AreEqual(4, Value(healthy.Shards));

			// The live save is damaged: "old" (the save before it) comes back, and the damaged one is kept.
			storage.Damage(Slot);
			var recovered = await saver.LoadOrRestoreAsync(Slot);

			Assert.AreEqual(SlotVersionNames.Previous, recovered.RestoredFrom);
			Assert.AreEqual(3, Value(recovered.Shards));
			Assert.AreEqual(3, await LoadValueAsync(manager, null), "the restored save is the live one now");
			Assert.IsNotNull(recovered.DamagedKeptAs);
			await AssertCorruptedAsync(manager, recovered.DamagedKeptAs);

			// Live and old both damaged: the newest automatic backup.
			storage.Damage(Slot);
			storage.Damage(Slot + "/" + SlotVersionNames.Previous);
			recovered = await saver.LoadOrRestoreAsync(Slot);

			Assert.IsTrue(BackupPolicy.IsAutoBackup(recovered.RestoredFrom), recovered.RestoredFrom);
			Assert.AreEqual(2, Value(recovered.Shards));
		});

		[UnityTest]
		public IEnumerator LoadOrRestore_WithNothingThatLoads_ThrowsTheLiveSavesError() => Run(async () =>
		{
			var storage = new InMemoryStorage();
			using var manager = CreateManager("single-file", storage);
			var saver = new BackupSaver(manager, BackupPolicy.Default, new Clock(Start).Now);

			await saver.SaveAsync(Slot, Shards(1));
			storage.Damage(Slot);

			try
			{
				await saver.LoadOrRestoreAsync(Slot);
				Assert.Fail("Expected SaveCorruptedException.");
			}
			catch (SaveCorruptedException)
			{
			}
		});

		[UnityTest]
		public IEnumerator LoadOrRestore_ASaveFromANewerBuild_ThrowsAndChangesNothing(
			[ValueSource(nameof(Layouts))] string layout) => Run(async () =>
		{
			var storage = new InMemoryStorage();
			using var manager = CreateManager(layout, storage);
			var saver = new BackupSaver(manager, BackupPolicy.Default, new Clock(Start).Now);

			await saver.SaveAsync(Slot, Shards(1));
			await saver.SaveAsync(Slot, Shards(2));
			storage.MakeNewer(Slot);
			byte[] newer = storage.Bytes(Slot);

			try
			{
				await saver.LoadOrRestoreAsync(Slot);
				Assert.Fail("Expected SaveCorruptedException.");
			}
			catch (SaveCorruptedException exception)
			{
				Assert.AreEqual(SaveCorruptedExceptionReason.UnsupportedVersion, exception.Reason);
			}

			CollectionAssert.AreEqual(newer, storage.Bytes(Slot), "the newer save is still the live one");
		});

		[UnityTest]
		public IEnumerator LoadOrRestore_PrefersOld_OverTheBackupTheLastSaveMade() => Run(async () =>
		{
			// A clock ahead of the real one, so backup names sort after old's real header time: by time
			// alone, the backup the last save made (holding an older save) would come first.
			var clock = new Clock(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
			var storage = new InMemoryStorage();
			using var manager = CreateManager("single-file", storage);
			var saver = new BackupSaver(manager, BackupPolicy.Default, clock.Now);

			for (var i = 1; i <= 3; i++)
			{
				await saver.SaveAsync(Slot, Shards(i));
				clock.Advance(TimeSpan.FromHours(3));
			}

			// Live 3, old 2, and the backup the third save made holds 1.
			storage.Damage(Slot);
			var recovered = await saver.LoadOrRestoreAsync(Slot);

			Assert.AreEqual(SlotVersionNames.Previous, recovered.RestoredFrom);
			Assert.AreEqual(2, Value(recovered.Shards));
		});

		[UnityTest]
		public IEnumerator BackupsInTheSameSecond_KeepTheNewestOnStorage() => Run(async () =>
		{
			var clock = new Clock(Start);
			using var manager = CreateManager("single-file", new InMemoryStorage());
			var policy = new BackupPolicy(true, 4, TimeSpan.Zero, TimeSpan.FromHours(12));
			var saver = new BackupSaver(manager, policy, clock.Now);

			// The clock never moves: every backup after the first has the same name.
			for (var i = 1; i <= 6; i++)
				await saver.SaveAsync(Slot, Shards(i));

			var backups = await AutoBackupsAsync(manager);
			Assert.AreEqual(1, backups.Count);
			Assert.AreEqual(4, await LoadValueAsync(manager, SlotVersionNames.Backup(BackupPolicy.AutoTag, backups[0])),
				"the backup the last rotation wrote is still there");
		});

		[UnityTest]
		public IEnumerator ABackupCounts_EvenWhenTheSaveAfterItsRotationFails() => Run(async () =>
		{
			var clock = new Clock(Start);
			var storage = new InMemoryStorage();
			using var manager = CreateManager("single-file", storage);
			var policy = new BackupPolicy(true, 1, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
			var saver = new BackupSaver(manager, policy, clock.Now);

			await saver.SaveAsync(Slot, Shards(1));
			clock.Advance(TimeSpan.FromHours(2));
			await saver.SaveAsync(Slot, Shards(2));
			clock.Advance(TimeSpan.FromHours(2));

			// The rotation succeeds, the save after it fails.
			storage.FailWritesTo = Slot;

			try
			{
				await saver.SaveAsync(Slot, Shards(3));
				Assert.Fail("The injected failure didn't surface.");
			}
			catch (System.IO.IOException)
			{
			}

			storage.FailWritesTo = null;
			clock.Advance(TimeSpan.FromHours(2));
			await saver.SaveAsync(Slot, Shards(4));

			Assert.AreEqual(1, (await AutoBackupsAsync(manager)).Count, "the limit holds the backup made before the failure too");
		});

		[UnityTest]
		public IEnumerator WithoutAutomaticBackups_AStorageThatCannotList_StillKeepsOld() => Run(async () =>
		{
			var storage = new InMemoryStorage { Listable = false };
			using var manager = CreateManager("single-file", storage);
			var policy = new BackupPolicy(true, 0, TimeSpan.Zero, TimeSpan.Zero);
			var saver = new BackupSaver(manager, policy, new Clock(Start).Now);

			await saver.SaveAsync(Slot, Shards(1));
			await saver.SaveAsync(Slot, Shards(2));

			Assert.AreEqual(1, await LoadValueAsync(manager, SlotVersionNames.Previous));
		});

		[UnityTest]
		public IEnumerator LoadOrRestore_DisposesTheShardsItOnlyLoadedToCheck() => Run(async () =>
		{
			var storage = new InMemoryStorage();
			using var manager = CreateManager("single-file", storage);
			var saver = new BackupSaver(manager, BackupPolicy.Default, new Clock(Start).Now);

			await saver.SaveAsync(Slot, new List<IDataShard> { new TrackedShard(First, 1) });
			await saver.SaveAsync(Slot, new List<IDataShard> { new TrackedShard(First, 2) });
			storage.Damage(Slot);
			TrackedShard.Disposed = 0;

			var recovered = await saver.LoadOrRestoreAsync(Slot);

			Assert.AreEqual(SlotVersionNames.Previous, recovered.RestoredFrom);
			Assert.AreEqual(1, TrackedShard.Disposed, "the shard loaded only to check old");
		});

		[Test]
		public void Policy_RefusesNegativeSettings()
		{
			Assert.Throws<ArgumentOutOfRangeException>(() => new BackupPolicy(true, -1, TimeSpan.Zero, TimeSpan.Zero));
			Assert.Throws<ArgumentOutOfRangeException>(() => new BackupPolicy(true, 1, TimeSpan.FromSeconds(-1), TimeSpan.Zero));
		}

		[Test]
		public void Policy_FractionsOfASecond_RoundUpToWholeSeconds()
		{
			var policy = new BackupPolicy(true, 1, TimeSpan.FromMilliseconds(1500), TimeSpan.FromDays(400));

			Assert.AreEqual(TimeSpan.FromSeconds(2), policy.FirstBackupAfter);
			Assert.AreEqual(TimeSpan.FromDays(400), policy.BackupInterval);
			Assert.Throws<ArgumentOutOfRangeException>(() => new BackupPolicy(true, 1, TimeSpan.MaxValue, TimeSpan.Zero));
		}

		#region Helpers

		private static SaveManager CreateManager(string layout, IStorage storage)
		{
			ISaveLayout saveLayout = layout == "multi-file" ? new MultiFileSaveLayout(storage) : new SingleFileSaveLayout(storage);
			return new SaveManager(new UnityJsonSerializer(), saveLayout);
		}

		private static readonly Guid First = new("b4c0f5e1-0000-4000-8000-000000000001");
		private static readonly Guid Second = new("b4c0f5e1-0000-4000-8000-000000000002");

		// Two shards, so multi-file versions share one file and differ in the other.
		private static List<IDataShard> Shards(int value)
			=> new() { new ProgressShard(First, value), new ProgressShard(Second, 7) };

		private static int Value(IReadOnlyList<IDataShard> shards)
			=> shards.OfType<ProgressShard>().First(s => (Guid)s.Identifier == First).value;

		private static async IntTask LoadValueAsync(SaveManager manager, string version)
			=> Value(version == null ? await manager.LoadAsync(Slot) : await manager.LoadVersionAsync(Slot, version));

		private static async TaskType AssertCorruptedAsync(SaveManager manager, string version)
		{
			try
			{
				await manager.LoadVersionAsync(Slot, version);
				Assert.Fail($"Expected '{version}' to be the damaged save.");
			}
			catch (SaveCorruptedException)
			{
			}
		}

		private static async System.Threading.Tasks.Task<List<DateTime>> AutoBackupsAsync(SaveManager manager)
		{
			var versions = new List<SlotVersionInfo>();
			await manager.ListVersionsAsync(Slot, versions);

			return versions.Where(v => BackupPolicy.IsAutoBackup(v.Name))
				.Select(v => v.TimestampUtc)
				.OrderByDescending(t => t)
				.ToList();
		}

		private static string Describe(List<DateTime> backups)
			=> string.Join(", ", backups.Select(t => t.ToString("MM-dd HH:mm")));

#if PERSISTENCE_HAS_UNITASK
		private static IEnumerator Run(Func<Cysharp.Threading.Tasks.UniTask> body)
			=> Cysharp.Threading.Tasks.UniTask.ToCoroutine(body);
#else
		private static IEnumerator Run(Func<System.Threading.Tasks.Task> body)
		{
			var task = body();

			while (task.IsCompleted == false)
				yield return null;

			if (task.IsFaulted)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(task.Exception!.InnerExceptions[0]).Throw();
		}
#endif

		/// <summary>A clock the test moves by hand.</summary>
		private sealed class Clock
		{
			private DateTime _now;

			public Clock(DateTime start) => _now = start;

			public DateTime Now() => _now;

			public void Advance(TimeSpan by) => _now += by;
		}

		[Serializable]
		public sealed class ProgressShard : IDataShard
		{
			[SerializeField] private SerializableGuid id;
			[SerializeField] public int value;

			public ProgressShard() { }

			public ProgressShard(Guid id, int value)
			{
				this.id = id;
				this.value = value;
			}

			public SerializableGuid Identifier => id;
		}

		[Serializable]
		public sealed class TrackedShard : IDataShard, IDisposable
		{
			public static int Disposed;

			[SerializeField] private SerializableGuid id;
			[SerializeField] public int value;

			public TrackedShard() { }

			public TrackedShard(Guid id, int value)
			{
				this.id = id;
				this.value = value;
			}

			public SerializableGuid Identifier => id;

			public void Dispose() => Disposed++;
		}

		/// <summary>An in-memory storage that can list its keys (unless told not to), damage one, and fail writes to one.</summary>
		private sealed class InMemoryStorage : IStorage, IListableStorage
		{
			private readonly Dictionary<string, byte[]> _data = new();

			/// <summary>Writes to this key throw <see cref="System.IO.IOException"/>.</summary>
			public string FailWritesTo;

			/// <summary>False: listing throws <see cref="NotSupportedException"/>, as PlayerPrefs does on some platforms.</summary>
			public bool Listable = true;

			public void Damage(string key) => _data[key][_data[key].Length - 1] ^= 0xFF;

			/// <summary>Raises the envelope's format version (at offset 8) past the one this build writes.</summary>
			public void MakeNewer(string key)
			{
				_data[key][8]++;
				EnvelopeCodec.PatchChecksum(_data[key]);
			}

			public byte[] Bytes(string key) => (byte[])_data[key].Clone();

			public StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
			{
				if (_data.TryGetValue(key, out var bytes) == false)
					return PersistenceTask.FromResult(StorageReadResult.NotFound);

				var result = new NativeArray<byte>(bytes, allocator);
				return PersistenceTask.FromResult(new StorageReadResult(result));
			}

			public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
			{
				if (key == FailWritesTo)
					throw new System.IO.IOException($"Injected failure writing '{key}'.");

				_data[key] = data.ToArray();
				return PersistenceTask.CompletedTask;
			}

			public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
				=> PersistenceTask.FromResult(_data.ContainsKey(key));

			public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
			{
				_data.Remove(key);
				return PersistenceTask.CompletedTask;
			}

			public IntTask PopulateAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation = default)
			{
				if (Listable == false)
					throw new NotSupportedException("This storage can't list here.");

				foreach (var pair in _data)
					destination.Add(new StorageKeyInfo(pair.Key, pair.Value.Length));

				return PersistenceTask.FromResult(_data.Count);
			}

			public void Dispose() { }
		}

		#endregion
	}
}
