using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Samples.Demo.Tests
{
	/// <summary>
	/// The Save Demo sample: its save calls over real files in every configuration, and that its screen starts.
	/// Compiled only where the sample is imported and the Test Framework is installed.
	/// </summary>
	public class GameSavesTests
	{
		private string _root;
		private GameSaves _saves;

		private static IEnumerator Run(Func<TaskType> body)
		{
			var isDone = false;
			Exception failure = null;
			Await();

			while (isDone == false)
				yield return null;

			if (failure != null)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();

			async void Await()
			{
				try
				{
					await body();
				}
				catch (Exception exception)
				{
					failure = exception;
				}

				isDone = true;
			}
		}

		private static GameState Rich()
		{
			var state = new GameState();
			state.Hero.Earn(200);
			state.Hero.TryLevelUp();
			state.Inventory.Add("Potion");
			state.Inventory.Add("Sword");
			state.Inventory.Add("Potion", 2);
			return state;
		}

		private static void AssertRich(GameState state)
		{
			Assert.AreEqual(2, state.Hero.Level);
			Assert.AreEqual(150, state.Hero.Gold);
			Assert.AreEqual(4, state.Inventory.TotalCount);
			Assert.AreEqual("Potion", state.Inventory.Items[0].name);
			Assert.AreEqual(3, state.Inventory.Items[0].count);
		}

		private void Open(bool multiFile = false, bool compress = false)
		{
			_saves?.Dispose();
			_root ??= Path.Combine(Application.temporaryCachePath, "save-demo-" + Guid.NewGuid().ToString("N"));
			_saves = new GameSaves(_root, multiFile, compress);
		}

		[TearDown]
		public void TearDown()
		{
			_saves?.Dispose();
			_saves = null;

			if (_root != null && Directory.Exists(_root))
				Directory.Delete(_root, true);

			_root = null;
		}

		[UnityTest]
		public IEnumerator SavedGame_LoadsInANewSession([Values] bool multiFile, [Values] bool compress)
			=> Run(async () =>
		{
			Open(multiFile, compress);
			await _saves.SaveAsync("game", Rich());

			Open(multiFile, compress);
			LoadResult result = await _saves.LoadAsync("game");

			Assert.AreEqual(LoadStatus.Loaded, result.Status);
			AssertRich(new GameState(result.Shards.AsShardStore()));
		});

		[UnityTest]
		public IEnumerator Load_OfAnUnknownSlot_SaysNotFound() => Run(async () =>
		{
			Open();
			Assert.AreEqual(LoadStatus.NotFound, (await _saves.LoadAsync("nothing")).Status);
		});

		[UnityTest]
		public IEnumerator List_ShowsTypedNamesAndSummaries_NewestFirst([Values] bool multiFile) => Run(async () =>
		{
			Open(multiFile);
			Assert.IsTrue(SlotName.TryCreate("what? Їжак", out string first));
			Assert.IsTrue(SlotName.TryCreate("CON", out string second));
			await _saves.SaveAsync(first, new GameState());
			await _saves.SaveAsync(second, Rich());

			foreach (string file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories))
				if (Path.GetRelativePath(_root, file).StartsWith(first, StringComparison.Ordinal))
					File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-5));

			var entries = new List<SaveEntry>();
			await _saves.ListAsync(entries);

			Assert.AreEqual(2, entries.Count);
			Assert.AreEqual("CON", entries[0].Name);
			Assert.AreEqual(2, entries[0].Summary.Value.Level);
			Assert.AreEqual(150, entries[0].Summary.Value.Gold);
			Assert.AreEqual(4, entries[0].Summary.Value.ItemCount);
			Assert.AreEqual("what? Їжак", entries[1].Name);
			Assert.AreEqual(1, entries[1].Summary.Value.Level);
		});

		[UnityTest]
		public IEnumerator RestorePrevious_SwapsTheLastTwoSaves([Values] bool multiFile) => Run(async () =>
		{
			Open(multiFile);
			GameState state = Rich();
			await _saves.SaveAsync("game", state);
			state.Hero.Earn(1000);
			await _saves.SaveAsync("game", state);

			await _saves.RestorePreviousAsync("game");
			AssertRich(new GameState((await _saves.LoadAsync("game")).Shards.AsShardStore()));

			await _saves.RestorePreviousAsync("game");
			var again = new GameState((await _saves.LoadAsync("game")).Shards.AsShardStore());
			Assert.AreEqual(1150, again.Hero.Gold);
		});

		[UnityTest]
		public IEnumerator RestorePrevious_AfterDamage_BringsTheGameBack() => Run(async () =>
		{
			Open();
			GameState state = Rich();
			await _saves.SaveAsync("game", state);
			state.Hero.Earn(1000);
			await _saves.SaveAsync("game", state);

			string file = Path.Combine(_root, "game.save");
			byte[] bytes = File.ReadAllBytes(file);
			bytes[^3] ^= 1;
			File.WriteAllBytes(file, bytes);

			Assert.AreEqual(LoadStatus.Corrupted, (await _saves.LoadAsync("game")).Status);
			await _saves.RestorePreviousAsync("game");
			AssertRich(new GameState((await _saves.LoadAsync("game")).Shards.AsShardStore()));
		});

		[UnityTest]
		public IEnumerator RestorePrevious_WithOneSave_ThrowsNotFound() => Run(async () =>
		{
			Open();
			await _saves.SaveAsync("game", Rich());
			SaveNotFoundException caught = null;

			try
			{
				await _saves.RestorePreviousAsync("game");
			}
			catch (SaveNotFoundException exception)
			{
				caught = exception;
			}

			Assert.IsNotNull(caught);
			AssertRich(new GameState((await _saves.LoadAsync("game")).Shards.AsShardStore()));
		});

		[UnityTest]
		public IEnumerator Delete_RemovesEveryFile([Values] bool multiFile) => Run(async () =>
		{
			Open(multiFile);
			GameState state = Rich();
			await _saves.SaveAsync("game", state);
			state.Hero.Earn(1);
			await _saves.SaveAsync("game", state);
			await _saves.DeleteAsync("game");

			CollectionAssert.IsEmpty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
		});

		[Test]
		public void GameState_OfAStoreWithoutAShard_AddsItWithDefaults()
		{
			var hero = new HeroShard();
			hero.Earn(5);
			var store = new ShardStore();
			store.Add(hero);

			var state = new GameState(store);

			Assert.AreSame(hero, state.Hero);
			Assert.AreEqual(0, state.Inventory.Items.Count);
			Assert.AreEqual(2, store.Count);
		}

		[Test]
		public void SaveSummary_OfAnotherSizeOrVersion_IsRefused()
		{
			var bytes = new byte[SaveSummary.Size];
			new SaveSummary(3, 4, 5).Write(bytes);
			Assert.IsTrue(SaveSummary.TryRead(bytes, out SaveSummary summary));
			Assert.AreEqual((3, 4, 5), (summary.Level, summary.Gold, summary.ItemCount));

			Assert.IsFalse(SaveSummary.TryRead(bytes.AsSpan(1), out _));
			bytes[0]++;
			Assert.IsFalse(SaveSummary.TryRead(bytes, out _));
		}

		[UnityTest]
		public IEnumerator SaveDemo_StartsAndStops_WithoutErrors()
		{
			var demo = new GameObject("Save Demo").AddComponent<SaveDemo>();

			for (var i = 0; i < 10; i++)
				yield return null;

			Object.Destroy(demo.gameObject);
			yield return null;
			LogAssert.NoUnexpectedReceived();
		}
	}
}
