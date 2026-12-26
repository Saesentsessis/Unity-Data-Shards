using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
using UnityEngine.TestTools;
using Kind = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationKind;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The order in which each layout changes storage. These are the safety rules, not a snapshot of
	/// the current behaviour: the envelope is the commit point of a multi-file slot, so nothing it
	/// names may be missing while it exists.
	/// </summary>
	public class WriteOrderTests
	{
		private const string Slot = "order";

		private static readonly Guid First = new("1b6c0a4e-1111-4c37-9a51-3e8b2f7d0001");
		private static readonly Guid Second = new("1b6c0a4e-2222-4c37-9a51-3e8b2f7d0002");
		private static readonly Guid Third = new("1b6c0a4e-3333-4c37-9a51-3e8b2f7d0003");

		[UnityTest]
		public IEnumerator SingleFile_Save_IsOneWriteOfTheSlot() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));

			await manager.SaveAsync(Slot, Shards(First, Second));

			// The save itself is one write. A slot this layout doesn't know yet may have a metadata file an
			// earlier save left, so its first save without metadata also deletes that once, after the commit.
			CollectionAssert.AreEqual(new[] { "Write " + Slot, "Delete " + Slot + "/meta" }, Mutations(storage), storage.DescribeLog());

			storage.Log.Clear();
			await manager.SaveAsync(Slot, Shards(First, Second));
			CollectionAssert.AreEqual(new[] { "Write " + Slot }, Mutations(storage), "then it is known: one write\n" + storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator SingleFile_Delete_IsOneDeleteOfTheSlot() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, Shards(First, Second));
			storage.Log.Clear();

			await manager.DeleteAsync(Slot);

			CollectionAssert.AreEqual(new[] { "Delete " + Slot }, Mutations(storage), storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator MultiFile_FirstSave_WritesEveryShardFileBeforeTheEnvelope() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));

			await manager.SaveAsync(Slot, Shards(First, Second, Third));

			var mutations = Mutations(storage);
			Assert.AreEqual(4, mutations.Count, storage.DescribeLog());
			Assert.AreEqual("Write " + Slot, mutations[^1], "The envelope is the commit point: written last.\n" + storage.DescribeLog());
			Assert.IsTrue(mutations.Take(3).All(m => m.StartsWith("Write " + Slot + "/", StringComparison.Ordinal)), storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator MultiFile_SaveDroppingAShard_DeletesItsFileOnlyAfterTheEnvelope() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));
			await manager.SaveAsync(Slot, Shards(First, Second, Third));
			storage.Log.Clear();

			await manager.SaveAsync(Slot, Shards(First, Second));

			var mutations = Mutations(storage);
			var envelope = mutations.IndexOf("Write " + Slot);
			var orphan = mutations.FindIndex(m => m.StartsWith("Delete " + Slot + "/", StringComparison.Ordinal));
			Assert.GreaterOrEqual(envelope, 0, storage.DescribeLog());
			Assert.Greater(orphan, envelope, "A dropped shard's file is deleted only once the envelope no longer names it.\n" + storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator MultiFile_IncrementalSave_WritesTheDirtyShardThenTheEnvelopeThenDeletesItsPreviousFile() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));
			var shards = Shards(First, Second, Third);
			await manager.SaveAsync(Slot, shards);
			storage.Log.Clear();

			((TestShard)shards[1]).value = 99;
			((TestShard)shards[1]).MarkDirty();
			await manager.SaveAsync(Slot, shards);

			// Copy-on-write: the new generation, the commit, then the replaced generation.
			var mutations = Mutations(storage);
			Assert.AreEqual(3, mutations.Count, storage.DescribeLog());
			Assert.IsTrue(mutations[0].StartsWith("Write " + Slot + "/", StringComparison.Ordinal), storage.DescribeLog());
			Assert.AreEqual("Write " + Slot, mutations[1], storage.DescribeLog());
			Assert.IsTrue(mutations[2].StartsWith("Delete " + Slot + "/", StringComparison.Ordinal), storage.DescribeLog());
			Assert.AreNotEqual(mutations[0].Substring(6), mutations[2].Substring(7), "The new file is kept, the old one deleted.");
		});

		[UnityTest]
		public IEnumerator MultiFile_Delete_RemovesTheEnvelopeBeforeAnyShardFile() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));
			await manager.SaveAsync(Slot, Shards(First, Second, Third));
			storage.Log.Clear();

			await manager.DeleteAsync(Slot);

			var mutations = Mutations(storage);
			Assert.AreEqual(4, mutations.Count, storage.DescribeLog());
			Assert.AreEqual("Delete " + Slot, mutations[0],
				"While the envelope exists it must be loadable: it goes first, shard files after.\n" + storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator TransformStorage_PassesEveryOperationThroughInOrder() => AsyncTest.Run(async () =>
		{
			var plain = new FaultInjectingStorage(new MemoryStorage());
			using (var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(plain)))
				await manager.SaveAsync(Slot, Shards(First, Second, Third));

			var underTransforms = new FaultInjectingStorage(new MemoryStorage());
			using (var manager = new SaveManager(new UnityJsonSerializer(),
				new MultiFileSaveLayout(new TransformStorage(underTransforms, new XorTransform(0x5A5A5A5Au)))))
				await manager.SaveAsync(Slot, Shards(First, Second, Third));

			CollectionAssert.AreEqual(Operations(plain), Operations(underTransforms),
				$"plain:\n{plain.DescribeLog()}under transforms:\n{underTransforms.DescribeLog()}");
		});

		private static List<IDataShard> Shards(params Guid[] ids)
		{
			var shards = new List<IDataShard>();
			for (var i = 0; i < ids.Length; i++)
				shards.Add(new TestShard(ids[i], i + 1));

			return shards;
		}

		/// <summary>The completed writes and deletes, as "Write key" / "Delete key", in order.</summary>
		private static List<string> Mutations(FaultInjectingStorage storage)
		{
			return storage.Log
				.Where(o => o.Kind is Kind.Write or Kind.Delete)
				.Select(o => $"{o.Kind} {o.Key}")
				.ToList();
		}

		private static List<string> Operations(FaultInjectingStorage storage)
			=> storage.Log.Select(o => $"{o.Kind} {o.Key} {o.Outcome}").ToList();
	}
}
