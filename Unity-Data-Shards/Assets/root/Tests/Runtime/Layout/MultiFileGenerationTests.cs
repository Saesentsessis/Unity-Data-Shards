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
using Kind = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationKind;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="MultiFileSaveLayout"/>'s copy-on-write keys: a rewritten shard goes to a new
	/// generation's key, the replaced file is deleted only after the commit, and stray files are swept.
	/// </summary>
	public class MultiFileGenerationTests
	{
		private const string Slot = "gen";

		private static readonly Guid First = new("3d8e2c6a-1111-4c37-9a51-3e8b2f7d0001");
		private static readonly Guid Second = new("3d8e2c6a-2222-4c37-9a51-3e8b2f7d0002");
		private static readonly Guid Third = new("3d8e2c6a-3333-4c37-9a51-3e8b2f7d0003");

		[UnityTest]
		public IEnumerator FirstSave_WritesGenerationOneKeys() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var manager = Manager(memory);

			await manager.SaveAsync(Slot, Shards(First, Second));

			var shardKeys = ShardKeys(memory);
			Assert.AreEqual(2, shardKeys.Count);
			Assert.IsTrue(shardKeys.All(k => k.EndsWith("-00000001", StringComparison.Ordinal)), string.Join(", ", shardKeys));
		});

		[UnityTest]
		public IEnumerator RewrittenShard_GoesToTheNextGeneration_AndTheReplacedFileIsDeletedAfterTheCommit() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			var storage = new FaultInjectingStorage(memory);
			using var manager = Manager(storage);
			var shards = Shards(First, Second, Third);
			await manager.SaveAsync(Slot, shards);
			var before = ShardKeys(memory);
			storage.Log.Clear();

			((TestShard)shards[1]).value = 42;
			((TestShard)shards[1]).MarkDirty();
			await manager.SaveAsync(Slot, shards);

			var mutations = storage.Log.Where(o => o.Kind is Kind.Write or Kind.Delete).Select(o => (o.Kind, o.Key)).ToList();
			Assert.AreEqual(3, mutations.Count, storage.DescribeLog());

			var (writeKind, newKey) = mutations[0];
			Assert.AreEqual(Kind.Write, writeKind);
			StringAssert.EndsWith("-00000002", newKey, "The rewritten shard's file is the next generation.");
			Assert.AreEqual((Kind.Write, Slot), mutations[1], "Then the envelope, the commit point.");
			Assert.AreEqual(Kind.Delete, mutations[2].Kind, "The replaced file goes only after the commit.");
			Assert.AreEqual(newKey.Replace("-00000002", "-00000001"), mutations[2].Key);

			var after = ShardKeys(memory);
			Assert.AreEqual(3, after.Count);
			Assert.AreEqual(2, before.Intersect(after).Count(), "The two clean shards keep their files.");
		});

		[UnityTest]
		public IEnumerator SaveAfterALoadInAnotherSession_ContinuesTheGenerations() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using (var manager = Manager(memory))
				await manager.SaveAsync(Slot, Shards(First));

			using (var manager = Manager(memory))
			{
				var loaded = (await manager.LoadAsync(Slot)).AsShardStore();
				var shard = (TestShard)loaded[0];
				shard.value = 9;
				shard.MarkDirty();
				await manager.SaveAsync(Slot, loaded);
			}

			var key = ShardKeys(memory).Single();
			StringAssert.EndsWith("-00000002", key);

			using (var manager = Manager(memory))
			{
				var loaded = (await manager.LoadAsync(Slot)).AsShardStore();
				Assert.AreEqual(9, ((TestShard)loaded[0]).value);
			}
		});

		[UnityTest]
		public IEnumerator StrayShardFiles_AreSweptOnTheFirstSaveOfASession() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using (var manager = Manager(memory))
				await manager.SaveAsync(Slot, Shards(First, Second));

			// What crashes leave: an uncommitted newer generation, an old unsuffixed file, and an
			// unknown shard. Plus keys that must survive: another slot's file and a non-shard key.
			var committed = ShardKeys(memory).OrderBy(k => k, StringComparer.Ordinal).ToArray();
			var id = committed[0].Substring(Slot.Length + 1, 32);
			memory.Data[$"{Slot}/{id}-0000000a"] = new byte[] { 1 };
			memory.Data[$"{Slot}/{id}"] = new byte[] { 2 };
			memory.Data[$"{Slot}/{new string('a', 32)}-00000003"] = new byte[] { 3 };
			memory.Data[$"other/{id}-00000001"] = new byte[] { 4 };
			memory.Data[$"{Slot}/notes"] = new byte[] { 5 };

			using (var manager = Manager(memory))
			{
				// LoadAsStoreAsync, so the save stays incremental and the committed generations are kept.
				var loaded = await manager.LoadAsStoreAsync(Slot);
				await manager.SaveAsync(Slot, loaded);
			}

			CollectionAssert.AreEquivalent(committed, ShardKeys(memory), "Only the committed files of the slot remain.");
			Assert.IsTrue(memory.Data.ContainsKey($"other/{id}-00000001"), "Another slot's files are not this slot's to sweep.");
			Assert.IsTrue(memory.Data.ContainsKey($"{Slot}/notes"), "A key that isn't a shard file is never swept.");
		});

		[UnityTest]
		public IEnumerator Sweep_RunsOncePerSlotPerLayout() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = Manager(storage);

			await manager.SaveAsync(Slot, Shards(First));
			await manager.SaveAsync(Slot, Shards(First, Second));
			await manager.SaveAsync("gen2", Shards(Third));

			Assert.AreEqual(2, storage.Log.Count(o => o.Kind == Kind.List), storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator StrayShardFiles_StayOverAStorageThatCannotList() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			memory.Data[$"{Slot}/{new string('b', 32)}-00000004"] = new byte[] { 1 };

			using (var manager = Manager(new UnlistableStorage(memory)))
				await manager.SaveAsync(Slot, Shards(First));

			Assert.IsTrue(memory.Data.ContainsKey($"{Slot}/{new string('b', 32)}-00000004"),
				"Documented limit: without a listing a stray file is invisible until the slot is deleted.");
		});

		[Test]
		public void TryGetSlot_RecognisesGenerationKeys()
		{
			var layout = new MultiFileSaveLayout(new MemoryStorage());
			var hex = new string('c', 32);

			Assert.IsTrue(layout.TryGetSlot($"saves/a/{hex}-0000002a", out var slot));
			Assert.AreEqual("saves/a", slot.ToString());

			Assert.IsTrue(layout.TryGetSlot($"saves/a/{hex}", out slot));
			Assert.AreEqual("saves/a", slot.ToString());

			Assert.IsTrue(layout.TryGetSlot($"saves/a/{hex}-2a", out slot), "A short suffix isn't a generation.");
			Assert.AreEqual($"saves/a/{hex}-2a", slot.ToString());
		}

		[UnityTest]
		public IEnumerator SlotEndingLikeAGenerationKey_IsRefused() => AsyncTest.Run(async () =>
		{
			using var manager = Manager(new MemoryStorage());

			ArgumentException thrown = null;
			try { await manager.SaveAsync($"saves/{new string('d', 32)}-00000001", Shards(First)); }
			catch (ArgumentException exception) { thrown = exception; }

			Assert.IsNotNull(thrown);
		});

		[Test]
		public void NextGeneration_CountsUp_StartsAtOne_AndNeverWrapsToZero()
		{
			Assert.AreEqual(1u, MultiFileSaveLayout.NextGeneration(false, 0));
			Assert.AreEqual(1u, MultiFileSaveLayout.NextGeneration(false, 17), "A shard without a file starts over.");
			Assert.AreEqual(1u, MultiFileSaveLayout.NextGeneration(true, 0), "Past an old unsuffixed file comes 1.");
			Assert.AreEqual(8u, MultiFileSaveLayout.NextGeneration(true, 7));
			Assert.AreEqual(1u, MultiFileSaveLayout.NextGeneration(true, uint.MaxValue),
				"0 is the unsuffixed key of older saves: never handed out again.");
		}

		private static SaveManager Manager(IStorage storage)
			=> new(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));

		private static List<IDataShard> Shards(params Guid[] ids)
			=> ids.Select((id, i) => (IDataShard)new TestShard(id, i + 1)).ToList();

		private static List<string> ShardKeys(MemoryStorage memory)
			=> memory.Data.Keys.Where(k => k.StartsWith(Slot + "/", StringComparison.Ordinal)
				&& k.EndsWith("/notes", StringComparison.Ordinal) == false).ToList();

		/// <summary>A <see cref="MemoryStorage"/> that isn't <see cref="IListableStorage"/>.</summary>
		private sealed class UnlistableStorage : IStorage
		{
			private readonly MemoryStorage _inner;

			public UnlistableStorage(MemoryStorage inner)
			{
				_inner = inner;
			}

			public StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
				=> _inner.TryReadAsync(key, allocator, cancellation);

			public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
				=> _inner.WriteAsync(key, data, cancellation);

			public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
				=> _inner.ExistsAsync(key, cancellation);

			public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
				=> _inner.DeleteAsync(key, cancellation);

			public void Dispose() { }
		}
	}
}
