using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	public class ShardStoreTests
	{
		/// <summary>A second shard type, so typed lookups have something to reject.</summary>
		private sealed class OtherShard : IDataShard
		{
			public OtherShard(Guid id) => Identifier = id;

			public SerializableGuid Identifier { get; }
		}

		private sealed class DisposableShard : IDataShard, IDisposable
		{
			public DisposableShard(Guid id) => Identifier = id;

			public SerializableGuid Identifier { get; }
			public int DisposeCount { get; private set; }

			public void Dispose() => DisposeCount++;
		}

		private struct ValueShard : IDataShard
		{
			public SerializableGuid Identifier { get; set; }
		}

		private static ShardStore CreateStore(out Guid[] ids, int count = 4)
		{
			ids = new Guid[count];
			var store = new ShardStore(count);

			for (var i = 0; i < count; i++)
			{
				ids[i] = Guid.NewGuid();
				store.Add(new TestShard(ids[i], i));
			}

			return store;
		}

		#region Add

		[Test]
		public void Add_NewId_IsStoredAndRetrievable()
		{
			var store = new ShardStore();
			var id = Guid.NewGuid();
			var shard = new TestShard(id, 7);

			Assert.IsTrue(store.Add(shard));

			Assert.AreEqual(1, store.Count);
			Assert.AreSame(shard, store[0]);
			Assert.IsTrue(store.Contains(id));
			Assert.IsTrue(store.TryGet(id, out var found));
			Assert.AreSame(shard, found);
		}

		[Test]
		public void Add_DuplicateId_ReturnsFalseAndKeepsTheFirst()
		{
			var store = new ShardStore();
			var id = Guid.NewGuid();
			var first = new TestShard(id, 1);

			store.Add(first);

			Assert.IsFalse(store.Add(new TestShard(id, 2)));
			Assert.AreEqual(1, store.Count, "A rejected shard must not reach the list either.");
			Assert.IsTrue(store.TryGet<TestShard>(id, out var kept));
			Assert.AreSame(first, kept);
		}

		[Test]
		public void Add_DuplicateIdOfAnotherType_IsStillRejected()
		{
			var store = new ShardStore();
			var id = Guid.NewGuid();

			store.Add(new TestShard(id, 1));

			Assert.IsFalse(store.Add(new OtherShard(id)), "Identity is the id alone, whatever the type.");
		}

#if ENABLE_PERSISTENCE_INTEGRITY_CHECKS
		[Test]
		public void Add_ValueTypeShard_Throws()
		{
			var store = new ShardStore();

			Assert.Throws<ArgumentException>(() => store.Add(new ValueShard { Identifier = Guid.NewGuid() }),
				"A boxed struct is copied on every access, so its dirty state and identity cannot be tracked.");
			Assert.AreEqual(0, store.Count);
		}
#endif

		#endregion

		#region Remove

		[Test]
		public void Remove_ById_RemovesOnlyThatShard()
		{
			var store = CreateStore(out var ids);

			Assert.IsTrue(store.Remove(ids[1]));

			Assert.AreEqual(3, store.Count);
			Assert.IsFalse(store.Contains(ids[1]));
			Assert.IsFalse(store.TryGet(ids[1], out _));

			// Removal swaps the last element into the hole; every survivor must stay reachable both
			// by id and by position.
			var seen = new HashSet<SerializableGuid>();

			foreach (var shard in store)
				seen.Add(shard.Identifier);

			Assert.AreEqual(3, seen.Count);
			Assert.IsTrue(seen.Contains(ids[0]) && seen.Contains(ids[2]) && seen.Contains(ids[3]));
			Assert.IsTrue(store.Contains(ids[0]) && store.Contains(ids[2]) && store.Contains(ids[3]));
		}

		[Test]
		public void Remove_EveryShardOneByOne_EmptiesTheStore()
		{
			var store = CreateStore(out var ids, count: 16);

			for (var i = 0; i < ids.Length; i++)
			{
				Assert.IsTrue(store.Remove(ids[i]));

				for (var j = i + 1; j < ids.Length; j++)
					Assert.IsTrue(store.Contains(ids[j]), "Removing one shard must never lose another.");
			}

			Assert.AreEqual(0, store.Count);
		}

		[Test]
		public void Remove_UnknownId_ReturnsFalse()
		{
			var store = CreateStore(out _);

			Assert.IsFalse(store.Remove(Guid.NewGuid()));
			Assert.AreEqual(4, store.Count);
		}

		[Test]
		public void Remove_ByReference_RemovesTheShardWithThatId()
		{
			var store = CreateStore(out var ids);
			var shard = store[2];

			Assert.IsTrue(store.Remove(shard));
			Assert.IsFalse(store.Contains(ids[2]));
		}

		[Test]
		public void Remove_NullReference_ReturnsFalse()
		{
			var store = CreateStore(out _);

			Assert.IsFalse(store.Remove((IDataShard)null));
			Assert.AreEqual(4, store.Count);
		}

		[Test]
		public void Remove_ThenAddSameId_Succeeds()
		{
			var store = CreateStore(out var ids);

			store.Remove(ids[0]);

			Assert.IsTrue(store.Add(new TestShard(ids[0], 99)));
			Assert.IsTrue(store.TryGet<TestShard>(ids[0], out var shard));
			Assert.AreEqual(99, shard.value);
		}

		#endregion

		#region Lookup

		[Test]
		public void TryGet_Typed_WrongType_ReturnsFalseAndNull()
		{
			var store = CreateStore(out var ids);

			Assert.IsFalse(store.TryGet<OtherShard>(ids[0], out var shard));
			Assert.IsNull(shard);
		}

		[Test]
		public void TryGet_UnknownId_ReturnsFalse()
		{
			var store = CreateStore(out _);

			Assert.IsFalse(store.TryGet(Guid.NewGuid(), out var untyped));
			Assert.IsNull(untyped);
			Assert.IsFalse(store.TryGet<TestShard>(Guid.NewGuid(), out var typed));
			Assert.IsNull(typed);
		}

		[Test]
		public void Enumeration_FollowsInsertionOrder()
		{
			var store = CreateStore(out var ids);
			var index = 0;

			foreach (var shard in store)
				Assert.AreEqual((SerializableGuid)ids[index++], shard.Identifier);

			Assert.AreEqual(ids.Length, index);
		}

		[Test]
		public void CopyConstructor_KeepsOrderAndInstances()
		{
			var source = new List<IDataShard> { new TestShard(Guid.NewGuid(), 1), new OtherShard(Guid.NewGuid()) };

			var store = new ShardStore(source);

			Assert.AreEqual(2, store.Count);
			Assert.AreSame(source[0], store[0]);
			Assert.AreSame(source[1], store[1]);
			Assert.IsTrue(store.Contains(source[1].Identifier));
		}

		#endregion

		#region Clear, Generation, Dispose

		[Test]
		public void Clear_RemovesEverything()
		{
			var store = CreateStore(out var ids);

			store.Clear();

			Assert.AreEqual(0, store.Count);
			Assert.IsFalse(store.Contains(ids[0]));
			Assert.IsTrue(store.Add(new TestShard(ids[0], 1)), "A cleared store must accept the ids it held before.");
		}

		[Test]
		public void Generation_ChangesOnEveryMembershipChangeAndOnlyThen()
		{
			var store = new ShardStore();
			var id = Guid.NewGuid();
			var generation = store.Generation;

			store.Add(new TestShard(id, 1));
			Assert.AreNotEqual(generation, store.Generation, "Add changes membership.");
			generation = store.Generation;

			store.Add(new TestShard(id, 2));
			Assert.AreEqual(generation, store.Generation, "A rejected Add changes nothing.");

			store.Remove(Guid.NewGuid());
			Assert.AreEqual(generation, store.Generation, "A failed Remove changes nothing.");

			store.TryGet(id, out _);
			store.Contains(id);
			Assert.AreEqual(generation, store.Generation, "Lookups change nothing.");

			store.Remove(id);
			Assert.AreNotEqual(generation, store.Generation, "Remove changes membership.");
			generation = store.Generation;

			store.Clear();
			Assert.AreNotEqual(generation, store.Generation,
				"Clear changes membership; the envelope cache relies on Generation to notice.");
		}

		[Test]
		public void Dispose_DisposesDisposableShardsOnly()
		{
			var disposable = new DisposableShard(Guid.NewGuid());
			var store = new ShardStore();
			store.Add(disposable);
			store.Add(new TestShard(Guid.NewGuid(), 1));

			Assert.DoesNotThrow(() => store.Dispose());

			Assert.AreEqual(1, disposable.DisposeCount);
		}

		#endregion

		#region Unity deserialization

		private static void InjectSerializedShards(ShardStore store, List<IDataShard> shards)
		{
			// What Unity does on load: fill the serialized list directly, then call back.
			var field = typeof(ShardStore).GetField("shards", BindingFlags.Instance | BindingFlags.NonPublic);
			Assert.IsNotNull(field, "The store's serialized list was renamed; update this test with it.");

			field.SetValue(store, shards);
			((ISerializationCallbackReceiver)store).OnAfterDeserialize();
		}

		[Test]
		public void OnAfterDeserialize_RebuildsTheIndex()
		{
			var first = new TestShard(Guid.NewGuid(), 1);
			var second = new TestShard(Guid.NewGuid(), 2);
			var store = new ShardStore();
			var generation = store.Generation;

			InjectSerializedShards(store, new List<IDataShard> { first, second });

			Assert.AreEqual(2, store.Count);
			Assert.IsTrue(store.TryGet<TestShard>(second.Identifier, out var found));
			Assert.AreSame(second, found);
			Assert.AreNotEqual(generation, store.Generation, "Deserialized content is a membership change.");
		}

		[Test]
		public void OnAfterDeserialize_DuplicateIds_LogsAnErrorNamingTheId()
		{
			var id = Guid.NewGuid();
			var store = new ShardStore();

			// Logged, not thrown: an exception out of OnAfterDeserialize cannot be caught by the
			// user and takes the Inspector down with it.
			LogAssert.Expect(LogType.Error, new Regex("Duplicate shard id " + ((SerializableGuid)id)));

			Assert.DoesNotThrow(() => InjectSerializedShards(store, new List<IDataShard>
			{
				new TestShard(id, 1),
				new TestShard(Guid.NewGuid(), 2),
				new TestShard(id, 3)
			}));

			Assert.IsTrue(store.TryGet<TestShard>(id, out var reachable));
			Assert.AreEqual(3, reachable.value, "The message says only the last shard with the id is reachable.");
		}

		[Test]
		public void OnAfterDeserialize_NullEntries_AreSkippedWithoutError()
		{
			var shard = new TestShard(Guid.NewGuid(), 1);
			var store = new ShardStore();

			// A [SerializeReference] element whose type was deleted comes back as null.
			Assert.DoesNotThrow(() => InjectSerializedShards(store, new List<IDataShard> { null, shard, null }));

			Assert.IsTrue(store.Contains(shard.Identifier));
		}

		#endregion
	}
}
