using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The Editor's check for a forgotten <c>MarkDirty()</c>: exactly the changes an incremental save leaves out are
	/// reported, once, and the check never gets in the way of a save or a load.
	/// </summary>
	public class DirtyCheckTests
	{
		private const string Slot = "dirty-check";

		private readonly List<string> _warnings = new();

		[SetUp]
		public void SetUp()
		{
			if (DirtyCheck.IsEnabled == false)
				Assert.Ignore("Editor with integrity checks only.");

			_warnings.Clear();

			// Threaded: a background serializer's check logs from the thread pool.
			Application.logMessageReceivedThreaded += Collect;
		}

		[TearDown]
		public void TearDown() => Application.logMessageReceivedThreaded -= Collect;

		[UnityTest]
		public IEnumerator Save_ChangedWithoutMarkDirtyAfterASave_WarnsNamingTheShard() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager();
			ShardStore store = CreateStore(3);
			await manager.SaveAsync(Slot, store);

			((TestShard)store[1]).value = 77;
			await manager.SaveAsync(Slot, store);

			AssertOneWarning("1 shard(s)", Slot, nameof(TestShard), store[1].Identifier.ToString());
			StringAssert.DoesNotContain(store[0].Identifier.ToString(), _warnings[0]);

			// What the warning is about: the change is not in the save.
			ShardStore loaded = await manager.LoadAsStoreAsync(Slot);
			Assert.AreEqual(1, ((TestShard)loaded[1]).value);
		});

		[UnityTest]
		public IEnumerator Save_ChangedWithoutMarkDirtyAfterALoad_Warns() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();

			using (var writer = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage)))
				await writer.SaveAsync(Slot, CreateStore(3));

			var reopened = new MemoryStorage();

			foreach (KeyValuePair<string, byte[]> pair in storage.Data)
				reopened.Data[pair.Key] = pair.Value;

			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(reopened));
			ShardStore loaded = await manager.LoadAsStoreAsync(Slot);

			((TestShard)loaded[2]).text = "changed";
			await manager.SaveAsync(Slot, loaded);

			AssertOneWarning(loaded[2].Identifier.ToString());
		});

		[UnityTest]
		public IEnumerator Save_NothingForgotten_DoesNotWarn() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager();
			ShardStore store = CreateStore(3);

			await manager.SaveAsync(Slot, store);
			await manager.SaveAsync(Slot, store);

			var changed = (TestShard)store[1];
			changed.value = 77;
			changed.MarkDirty();
			await manager.SaveAsync(Slot, store);
			await manager.SaveAsync(Slot, store);

			ShardStore loaded = await manager.LoadAsStoreAsync(Slot);
			await manager.SaveAsync(Slot, loaded);

			CollectionAssert.IsEmpty(_warnings);
		});

		[UnityTest]
		public IEnumerator Save_SameForgottenChangeTwice_WarnsOncePerChange() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager();
			ShardStore store = CreateStore(2);
			await manager.SaveAsync(Slot, store);

			((TestShard)store[0]).value = 77;
			await manager.SaveAsync(Slot, store);
			await manager.SaveAsync(Slot, store);
			Assert.AreEqual(1, _warnings.Count);

			((TestShard)store[0]).value = 78;
			await manager.SaveAsync(Slot, store);
			Assert.AreEqual(2, _warnings.Count);
		});

		[UnityTest]
		public IEnumerator Save_ManyForgotten_NamesAFewInOneWarning() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager();
			ShardStore store = CreateStore(7);
			await manager.SaveAsync(Slot, store);

			for (var i = 0; i < store.Count; i++)
				((TestShard)store[i]).value = 100 + i;

			await manager.SaveAsync(Slot, store);

			AssertOneWarning("7 shard(s)", "and 2 more", store[4].Identifier.ToString());
			StringAssert.DoesNotContain(store[5].Identifier.ToString(), _warnings[0]);
		});

		[UnityTest]
		public IEnumerator TrySaveImmediately_ChangedWithoutMarkDirty_Warns() => AsyncTest.Run(async () =>
		{
			using SaveManager manager = CreateManager();
			ShardStore store = CreateStore(2);
			await manager.SaveAsync(Slot, store);

			((TestShard)store[0]).value = 77;
			Assert.IsTrue(manager.TrySaveImmediately(Slot, store, default, out _));

			AssertOneWarning(store[0].Identifier.ToString());
		});

		[UnityTest]
		public IEnumerator Save_LayoutThatWritesEverything_IsNotChecked() => AsyncTest.Run(async () =>
		{
			var serializer = new CountingSerializer();
			using var manager = new SaveManager(serializer, new SingleFileSaveLayout(new MemoryStorage()));
			ShardStore store = CreateStore(3);
			await manager.SaveAsync(Slot, store);

			((TestShard)store[0]).value = 77;
			await manager.SaveAsync(Slot, store);
			ShardStore loaded = await manager.LoadAsStoreAsync(Slot);

			CollectionAssert.IsEmpty(_warnings);
			Assert.AreEqual(77, ((TestShard)loaded[0]).value);
			Assert.AreEqual(6, serializer.SerializeCalls, "The check serialized something.");
		});

		[UnityTest]
		public IEnumerator SaveAndLoad_SerializerRefusesACleanShard_StillWork() => AsyncTest.Run(async () =>
		{
			var serializer = new RefusingSerializer();
			using var manager = new SaveManager(serializer, new MultiFileSaveLayout(new MemoryStorage()));
			ShardStore store = CreateStore(3);
			await manager.SaveAsync(Slot, store);

			serializer.Refuses = true;
			await manager.SaveAsync(Slot, store);
			ShardStore loaded = await manager.LoadAsStoreAsync(Slot);

			Assert.AreEqual(3, loaded.Count);
			CollectionAssert.IsEmpty(_warnings);
		});

		[Test]
		public void CreateFor_LayoutThatAsksForEveryShard_ChecksNothing()
		{
			using var layout = new MultiFileSaveLayout(new MemoryStorage());

			Assert.IsNotNull(DirtyCheck.CreateFor(layout, requiresFullSnapshot: false));
			Assert.IsNull(DirtyCheck.CreateFor(layout, requiresFullSnapshot: true));
			Assert.IsNull(DirtyCheck.CreateFor(null, requiresFullSnapshot: false));
		}

		private static SaveManager CreateManager()
			=> new(new UnityJsonSerializer(), new MultiFileSaveLayout(new MemoryStorage()));

		private static ShardStore CreateStore(int count)
		{
			var store = new ShardStore();

			for (var i = 0; i < count; i++)
				store.Add(new TestShard(Guid.NewGuid(), i));

			return store;
		}

		private void AssertOneWarning(params string[] parts)
		{
			Assert.AreEqual(1, _warnings.Count, string.Join("\n", _warnings));

			foreach (string part in parts)
				StringAssert.Contains(part, _warnings[0]);
		}

		private void Collect(string message, string stackTrace, LogType type)
		{
			if (type != LogType.Warning)
				return;

			lock (_warnings)
				_warnings.Add(message);
		}

		/// <summary>Reads always, writes until told not to.</summary>
		private sealed class RefusingSerializer : ISerializer
		{
			private readonly UnityJsonSerializer _inner = new();

			public bool Refuses;

			public bool SupportsBackgroundSerialization => false;

			public void Serialize(object value, Type type, IBufferWriter<byte> writer)
			{
				if (Refuses)
					throw new NotSupportedException("This serializer only reads now.");

				_inner.Serialize(value, type, writer);
			}

			public object Deserialize(ReadOnlySpan<byte> data, Type type) => _inner.Deserialize(data, type);
		}
	}
}
