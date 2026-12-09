using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using UnityEngine;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_NEWTONSOFT
using Saesentsessis.Persistence.Serialization.Newtonsoft;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The "Saving structs" pattern from <c>Documentation~/IDataShard.md</c>: one class shard wraps a list of structs,
	/// each with its own id. The types below are the page's example, so the page shows code these tests run.
	/// </summary>
	public class StructWrapperShardTests
	{
		[Serializable]
		public struct EnemyState
		{
			public SerializableGuid Id;
			public Vector3 Position;
			public int Health;
		}

		[Serializable]
		[ShardSchema(1)]
		public sealed class EnemyStatesShard : IDataShard
		{
			[SerializeField] private SerializableGuid id;
			[SerializeField] private List<EnemyState> states = new();

			// Built on the first lookup, so it also exists after a serializer created the shard.
			[NonSerialized] private Dictionary<SerializableGuid, int> _index;
			[NonSerialized] private bool _isDirty = true;

			public EnemyStatesShard() { }

			public EnemyStatesShard(SerializableGuid id) => this.id = id;

			public SerializableGuid Identifier => id;

			public int Count => states.Count;

			public bool IsDirty => _isDirty;

			public EnemyState this[int index] => states[index];

			private Dictionary<SerializableGuid, int> Index => _index ??= BuildIndex();

			public bool TryGet(SerializableGuid stateId, out EnemyState state)
			{
				if (Index.TryGetValue(stateId, out var index))
				{
					state = states[index];
					return true;
				}

				state = default;
				return false;
			}

			/// <summary>Adds the state, or replaces the one with the same id.</summary>
			public void Set(in EnemyState state)
			{
				if (Index.TryGetValue(state.Id, out var index))
					states[index] = state;
				else
				{
					Index.Add(state.Id, states.Count);
					states.Add(state);
				}

				_isDirty = true;
			}

			public bool Remove(SerializableGuid stateId)
			{
				if (Index.Remove(stateId, out var index) == false)
					return false;

				// Swap with the last element: no shifting, and only the moved element's index changes.
				var last = states.Count - 1;

				if (index != last)
				{
					states[index] = states[last];
					Index[states[index].Id] = index;
				}

				states.RemoveAt(last);
				_isDirty = true;
				return true;
			}

			public void ClearDirty() => _isDirty = false;

			private Dictionary<SerializableGuid, int> BuildIndex()
			{
				var index = new Dictionary<SerializableGuid, int>(states.Count);

				for (var i = 0; i < states.Count; i++)
					index[states[i].Id] = i;

				return index;
			}
		}

		private static readonly SerializableGuid ShardId = Guid.Parse("6f1d2f0e-1c1b-4a52-9d8e-3c2b8f4a7e10");

		private static EnemyStatesShard CreateShard(int count)
		{
			var shard = new EnemyStatesShard(ShardId);

			for (var i = 0; i < count; i++)
				shard.Set(new EnemyState { Id = Guid.NewGuid(), Position = new Vector3(i, i * 2, -i), Health = 100 - i });

			return shard;
		}

		private static int TotalWrites(MemoryStorage storage)
		{
			var total = 0;

			foreach (var count in storage.WriteCounts.Values)
				total += count;

			return total;
		}

		private static void AssertSameStates(EnemyStatesShard expected, EnemyStatesShard actual)
		{
			Assert.AreEqual(expected.Identifier, actual.Identifier);
			Assert.AreEqual(expected.Count, actual.Count);

			for (var i = 0; i < expected.Count; i++)
			{
				var state = expected[i];

				Assert.IsTrue(actual.TryGet(state.Id, out var restored), $"State {i} must be found by its own id after loading.");
				Assert.AreEqual(state.Position, restored.Position);
				Assert.AreEqual(state.Health, restored.Health);
			}
		}

		private static IEnumerator RoundTrip(ISerializer serializer, int count, bool multiFile) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			var original = CreateShard(count);

			using (var manager = multiFile
				? new SaveManager(serializer, new MultiFileSaveLayout(storage))
				: new SaveManager(serializer, new SingleFileSaveLayout(storage)))
			{
				await manager.SaveAsync("slot", new ShardStore { original });
				Assert.IsFalse(original.IsDirty, "A completed save clears the wrapper's dirty flag.");
			}

			using var reader = multiFile
				? new SaveManager(serializer, new MultiFileSaveLayout(storage))
				: new SaveManager(serializer, new SingleFileSaveLayout(storage));
			var loaded = await reader.LoadAsStoreAsync("slot");

			Assert.IsTrue(loaded.TryGet<EnemyStatesShard>(ShardId, out var restored));
			AssertSameStates(original, restored);
		});

		[UnityTest]
		public IEnumerator RoundTrip_WithJsonUtility_KeepsEveryStructAndItsId(
			[Values(0, 1, 1000)] int count, [Values(false, true)] bool multiFile)
			=> RoundTrip(new UnityJsonSerializer(), count, multiFile);

#if PERSISTENCE_HAS_NEWTONSOFT
		[UnityTest]
		public IEnumerator RoundTrip_WithNewtonsoft_KeepsEveryStructAndItsId([Values(1, 1000)] int count)
			=> RoundTrip(new NewtonsoftJsonSerializer(), count, false);
#endif

		[Test]
		public void Set_WithAKnownId_ReplacesInsteadOfAdding()
		{
			var shard = CreateShard(3);
			var target = shard[1];
			shard.ClearDirty();

			target.Health = 7;
			shard.Set(target);

			Assert.AreEqual(3, shard.Count);
			Assert.IsTrue(shard.TryGet(target.Id, out var updated));
			Assert.AreEqual(7, updated.Health);
			Assert.IsTrue(shard.IsDirty, "Any change marks the wrapper dirty, so the next save writes it.");
		}

		[Test]
		public void Remove_KeepsEveryOtherStateFindable([Values(0, 2, 4)] int removed)
		{
			var shard = CreateShard(5);
			var ids = new SerializableGuid[5];

			for (var i = 0; i < 5; i++)
				ids[i] = shard[i].Id;

			Assert.IsTrue(shard.Remove(ids[removed]));
			Assert.IsFalse(shard.Remove(ids[removed]));
			Assert.AreEqual(4, shard.Count);

			for (var i = 0; i < 5; i++)
				Assert.AreEqual(i != removed, shard.TryGet(ids[i], out _), $"State {i}");
		}

		[UnityTest]
		public IEnumerator EditingOneStruct_RewritesTheWholeWrapper() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));
			var shard = CreateShard(50);
			var bystander = new TestShard(Guid.NewGuid(), 1);
			var store = new ShardStore { shard, bystander };

			await manager.SaveAsync("slot", store);
			var before = TotalWrites(storage);

			var state = shard[10];
			state.Health = 1;
			shard.Set(state);
			await manager.SaveAsync("slot", store);

			// The trade-off the page states: the wrapper is one shard, so one changed struct rewrites its whole blob
			// (one shard file plus the envelope here), while a clean shard beside it is not written at all.
			Assert.AreEqual(2, TotalWrites(storage) - before);
		});
	}
}
