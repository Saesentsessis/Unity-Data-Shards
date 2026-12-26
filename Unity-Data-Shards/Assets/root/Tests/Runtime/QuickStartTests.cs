using System;
using System.Collections;
using System.IO;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The README's Quick Start, line for line apart from the folder, so that what a reader pastes works. Change both
	/// together.
	/// </summary>
	public class QuickStartTests
	{
		private string _root;

		[SetUp]
		public void SetUp()
			=> _root = Path.Combine(Application.temporaryCachePath, "quick-start-" + Guid.NewGuid().ToString("N"));

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_root))
				Directory.Delete(_root, true);
		}

		[UnityTest]
		public IEnumerator Example_SavesAndLoadsInTheNextSession() => AsyncTest.Run(async () =>
		{
			for (var session = 1; session <= 3; session++)
			{
				var saves = new SaveManager(new UnityJsonSerializer(),
					new SingleFileSaveLayout(new FileStorage(_root)));

				LoadResult result = await saves.TryLoadAsStoreAsync("slot-1");
				Assert.AreEqual(session == 1 ? LoadStatus.NotFound : LoadStatus.Loaded, result.Status);

				if (result.Status != LoadStatus.NotFound)
					result.ThrowIfFailed();

				ShardStore store = result.Shards.AsShardStore();

				if (store.TryGet(PlayerData.Id, out PlayerData player) == false)
					store.Add(player = new PlayerData());

				Assert.AreEqual(session, player.level);
				Assert.AreEqual(1, store.Count);

				player.level++;
				await saves.SaveAsync("slot-1", store);
				saves.Dispose();
			}
		});

		[Serializable]
		public class PlayerData : IDataShard
		{
			public static readonly SerializableGuid Id = SerializableGuidExtensions.Compute("player");

			public int level = 1;
			public float health = 100f;

			public SerializableGuid Identifier => Id;
		}
	}
}
