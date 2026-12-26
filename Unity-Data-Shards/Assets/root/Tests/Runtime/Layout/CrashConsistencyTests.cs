using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using KeysTask = Cysharp.Threading.Tasks.UniTask<string[]>;
using StorageTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Tests.MemoryStorage>;
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
#else
using IntTask = System.Threading.Tasks.Task<int>;
using KeysTask = System.Threading.Tasks.Task<string[]>;
using StorageTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Tests.MemoryStorage>;
using StringTask = System.Threading.Tasks.Task<string>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// A crash at any point of a save or a delete must leave the slot whole: the previous save or the
	/// new one, or (for a delete) no save at all, never a mix of the two and never a slot that throws on
	/// load. Each test replays the operation once per crash point, from no operation completed to all of
	/// them, and reports every point that broke the rule.
	/// </summary>
	/// <remarks>
	/// The storage under test is <see cref="MemoryStorage"/>, whose single writes are atomic, so these
	/// tests judge the layouts' order of writes, not a storage's own crash safety (FileStorageCrashTests).
	/// </remarks>
	public class CrashConsistencyTests
	{
		private const string Slot = "crash";
		private const string Missing = "(no save)";

		/// <summary>Multi-file over a storage it may use on the thread pool: all files in one trip.</summary>
		private const string Background = "multi-file in the background";

		private static readonly Guid First = new("2c7d1b5f-1111-4c37-9a51-3e8b2f7d0001");
		private static readonly Guid Second = new("2c7d1b5f-2222-4c37-9a51-3e8b2f7d0002");
		private static readonly Guid Third = new("2c7d1b5f-3333-4c37-9a51-3e8b2f7d0003");
		private static readonly Guid Fourth = new("2c7d1b5f-4444-4c37-9a51-3e8b2f7d0004");

		/// <summary>The save on the slot when the crashing operation starts.</summary>
		private static readonly (Guid Id, int Value)[] Previous = { (First, 10), (Second, 20), (Third, 30) };

		/// <summary>The save being written: two shards changed, one dropped, one added.</summary>
		private static readonly (Guid Id, int Value)[] Next = { (First, 11), (Second, 21), (Fourth, 40) };

		public static IEnumerable<string> Layouts() => new[] { "single-file", "multi-file", Background };

		[UnityTest]
		public IEnumerator SaveCrash_AtEveryStep_LeavesThePreviousOrTheNewSave([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var baseline = await BaselineAsync(layout);
			var steps = await CountSaveStepsAsync(layout, baseline);
			var failures = new StringBuilder();

			for (var completed = 0; completed <= steps; completed++)
			{
				var storage = Clone(baseline);
				var log = await SaveCrashingAfterAsync(layout, storage, completed);
				var state = await DescribeAsync(layout, storage);

				if (state != Describe(Previous) && state != Describe(Next))
					failures.Append($"crash after {completed} of {steps} operations: loaded {state}\n{log}\n");
			}

			Assert.IsTrue(failures.Length == 0,
				$"{layout}: expected {Describe(Previous)} or {Describe(Next)} after every crash.\n{failures}");
		});

		[UnityTest]
		public IEnumerator SaveCrash_ThenASuccessfulSave_LeavesNoStrayKeys([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var baseline = await BaselineAsync(layout);
			var steps = await CountSaveStepsAsync(layout, baseline);
			var expected = await KeysAfterCleanSaveAsync(layout);
			var failures = new StringBuilder();

			for (var completed = 0; completed <= steps; completed++)
			{
				var storage = Clone(baseline);
				await SaveCrashingAfterAsync(layout, storage, completed);

				// The game starts again, loads what is there and saves the next state.
				using (var manager = CreateManager(layout, storage))
				{
					if (await manager.ExistsAsync(Slot))
					{
						try { await manager.LoadAsync(Slot); }
						catch (Exception) { /* judged by the test above */ }
					}

					await manager.SaveAsync(Slot, Shards(Next));
				}

				// Compared without generations: after a real history the rewritten shards are a
				// generation further than in a save into an empty storage, which is right.
				var keys = storage.Data.Keys.Select(WithoutGeneration).OrderBy(k => k, StringComparer.Ordinal).ToArray();
				if (keys.SequenceEqual(expected) == false)
					failures.Append($"crash after {completed} of {steps}: keys {string.Join(", ", keys)}\n");
			}

			Assert.IsTrue(failures.Length == 0,
				$"{layout}: expected exactly {string.Join(", ", expected)} after the next save.\n{failures}");
		});

		[UnityTest]
		public IEnumerator DeleteCrash_AtEveryStep_LeavesTheSaveWholeOrGone([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var baseline = await BaselineAsync(layout);
			var steps = await CountDeleteStepsAsync(layout, baseline);
			var failures = new StringBuilder();

			for (var completed = 0; completed <= steps; completed++)
			{
				var storage = Clone(baseline);
				var log = await DeleteCrashingAfterAsync(layout, storage, completed);
				var state = await DescribeAsync(layout, storage);

				if (state != Describe(Previous) && state != Missing)
					failures.Append($"crash after {completed} of {steps} operations: found {state}\n{log}\n");
			}

			Assert.IsTrue(failures.Length == 0,
				$"{layout}: expected {Describe(Previous)} or {Missing} after every crash.\n{failures}");
		});

		[UnityTest]
		public IEnumerator DeleteCrash_ThenDeleteAgain_LeavesNoKeys([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var baseline = await BaselineAsync(layout);
			var steps = await CountDeleteStepsAsync(layout, baseline);
			var failures = new StringBuilder();

			for (var completed = 0; completed <= steps; completed++)
			{
				var storage = Clone(baseline);
				await DeleteCrashingAfterAsync(layout, storage, completed);

				using (var manager = CreateManager(layout, storage))
					await manager.DeleteAsync(Slot);

				if (storage.Data.Count != 0)
					failures.Append($"crash after {completed} of {steps}: left {string.Join(", ", storage.Data.Keys)}\n");
			}

			Assert.IsTrue(failures.Length == 0, $"{layout}: a second delete must remove everything.\n{failures}");
		});

		private static SaveManager CreateManager(string layout, IStorage storage)
		{
			ISaveLayout saveLayout = layout == "single-file"
				? new SingleFileSaveLayout(storage)
				: new MultiFileSaveLayout(storage);
			return new SaveManager(new UnityJsonSerializer(), saveLayout);
		}

		private static List<IDataShard> Shards((Guid Id, int Value)[] state)
			=> state.Select(s => (IDataShard)new TestShard(s.Id, s.Value)).ToList();

		private static string Describe((Guid Id, int Value)[] state)
			=> string.Join(", ", state.OrderBy(s => s.Id).Select(s => $"{s.Id.ToString().Substring(0, 8)}={s.Value}"));

		private static async StorageTask BaselineAsync(string layout)
		{
			var storage = new MemoryStorage { OffMainThread = layout == Background };
			using var manager = CreateManager(layout, Faulty(storage, ownsInner: false));
			await manager.SaveAsync(Slot, Shards(Previous));
			return storage;
		}

		private static FaultInjectingStorage Faulty(MemoryStorage storage, bool ownsInner = true)
			=> storage.OffMainThread
				? new SynchronousFaultInjectingStorage(storage, ownsInner)
				: new FaultInjectingStorage(storage, ownsInner);

		private static MemoryStorage Clone(MemoryStorage source)
		{
			var clone = new MemoryStorage { OffMainThread = source.OffMainThread };
			foreach (var pair in source.Data)
				clone.Data[pair.Key] = (byte[])pair.Value.Clone();

			return clone;
		}

		/// <summary>Loads the slot with a fresh manager and describes what it holds, or how it failed.</summary>
		private static async StringTask DescribeAsync(string layout, MemoryStorage storage)
		{
			using var manager = CreateManager(layout, Faulty(storage, ownsInner: false));

			try
			{
				if (await manager.ExistsAsync(Slot) == false)
					return Missing;

				var loaded = (await manager.LoadAsync(Slot)).AsShardStore();
				return Describe(loaded.Cast<TestShard>().Select(s => ((Guid)s.Identifier, s.value)).ToArray());
			}
			catch (Exception exception)
			{
				return $"{exception.GetType().Name}: {exception.Message}";
			}
		}

		/// <summary>
		/// The game loaded the previous save, then saves the next one; the storage crashes after
		/// <paramref name="completed"/> operations. Returns the storage log.
		/// </summary>
		private static async StringTask SaveCrashingAfterAsync(string layout, MemoryStorage storage, int completed)
		{
			var faulty = Faulty(storage, ownsInner: false);
			using var manager = CreateManager(layout, faulty);
			await manager.LoadAsync(Slot);
			faulty.Log.Clear();
			faulty.CrashAfter(completed);

			try { await manager.SaveAsync(Slot, Shards(Next)); }
			catch (InjectedStorageFaultException exception) when (exception.IsCrash) { }

			return faulty.DescribeLog();
		}

		private static async StringTask DeleteCrashingAfterAsync(string layout, MemoryStorage storage, int completed)
		{
			var faulty = Faulty(storage, ownsInner: false);
			using var manager = CreateManager(layout, faulty);
			await manager.LoadAsync(Slot);
			faulty.Log.Clear();
			faulty.CrashAfter(completed);

			try { await manager.DeleteAsync(Slot); }
			catch (InjectedStorageFaultException exception) when (exception.IsCrash) { }

			return faulty.DescribeLog();
		}

		private static async IntTask CountSaveStepsAsync(string layout, MemoryStorage baseline)
		{
			var faulty = Faulty(Clone(baseline));
			using var manager = CreateManager(layout, faulty);
			await manager.LoadAsync(Slot);
			faulty.Log.Clear();
			await manager.SaveAsync(Slot, Shards(Next));
			return faulty.Log.Count;
		}

		private static async IntTask CountDeleteStepsAsync(string layout, MemoryStorage baseline)
		{
			var faulty = Faulty(Clone(baseline));
			using var manager = CreateManager(layout, faulty);
			await manager.LoadAsync(Slot);
			faulty.Log.Clear();
			await manager.DeleteAsync(Slot);
			return faulty.Log.Count;
		}

		private static async KeysTask KeysAfterCleanSaveAsync(string layout)
		{
			var storage = new MemoryStorage();
			using (var manager = CreateManager(layout, storage))
				await manager.SaveAsync(Slot, Shards(Next));

			return storage.Data.Keys.Select(WithoutGeneration).OrderBy(k => k, StringComparer.Ordinal).ToArray();
		}

		/// <summary>A multi-file key without its <c>-&lt;8 hex&gt;</c> generation suffix.</summary>
		private static string WithoutGeneration(string key)
			=> key.Length > 9 && key[key.Length - 9] == '-' ? key.Substring(0, key.Length - 9) : key;
	}
}
