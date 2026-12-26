using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>The kept autosaves: how many, their names, and those of an earlier session.</summary>
	public class VersionRingTests : AutoSaveTestBase
	{
		[UnityTest]
		public IEnumerator Autosaves_PastTheLimit_DropTheOldest([Values("single-file", "multi-file")] string layout) => Run(async () =>
		{
			Manager.Dispose();
			Manager = CreateManager(Storage, layout);
			await SaveValuesAsync(3, 1, 2, 3, 4, 5);

			List<string> versions = await VersionsAsync();

			Assert.AreEqual(2, versions.Count, string.Join(", ", versions));
			Assert.AreEqual(5, await LoadValueAsync(), "the newest autosave is the live save");
			Assert.AreEqual(4, await LoadValueAsync(versions[1]));
			Assert.AreEqual(3, await LoadValueAsync(versions[0]));
		});

		[UnityTest]
		public IEnumerator Autosaves_WithinOneSecond_KeepDistinctVersions() => Run(async () =>
		{
			List<IDataShard> shards = Shards(0);
			AutoSaver saver = AutoSaver.Create(Manager, shards, Settings(AutoSaveTriggers.None, 5));

			for (int value = 1; value <= 5; value++)
			{
				Set(shards, value);
				await saver.SaveNowAsync();
				Now = Now.AddMilliseconds(150);
			}

			List<string> versions = await VersionsAsync();

			Assert.AreEqual(4, versions.Distinct().Count(), string.Join(", ", versions));

			for (int i = 0; i < 4; i++)
				Assert.AreEqual(i + 1, await LoadValueAsync(versions[i]));
		});

		[UnityTest]
		public IEnumerator Autosaves_OfAnEarlierSession_CountTowardsTheLimit() => Run(async () =>
		{
			await SaveValuesAsync(3, 1, 2, 3);
			Manager.Dispose();
			Manager = CreateManager(Storage);
			await SaveValuesAsync(3, 4);

			List<string> versions = await VersionsAsync();

			Assert.AreEqual(2, versions.Count, string.Join(", ", versions));
			Assert.AreEqual(2, await LoadValueAsync(versions[0]), "the oldest went");
		});

		[UnityTest]
		public IEnumerator Autosaves_AnImmediateOneFirst_CountsAfterTheListing() => Run(async () =>
		{
			await SaveValuesAsync(3, 1, 2, 3);
			Storage.SupportsSynchronous = true;
			Now = Now.AddMinutes(5);
			List<IDataShard> shards = Shards(4);
			AutoSaver saver = AutoSaver.Create(Manager, shards, Settings(AutoSaveTriggers.Pause));

			AutoSaver.NotifyPaused(true);
			Assert.AreEqual(3, (await VersionsAsync()).Count, "an immediate autosave deletes nothing");

			Now = Now.AddMinutes(5);
			Set(shards, 5);
			await saver.SaveNowAsync();
			List<string> versions = await VersionsAsync();

			Assert.AreEqual(2, versions.Count, string.Join(", ", versions));
			Assert.AreEqual(3, await LoadValueAsync(versions[0]));
			Assert.AreEqual(4, await LoadValueAsync(versions[1]));
		});

		[UnityTest]
		public IEnumerator Autosaves_LimitOfOne_KeepNoVersions() => Run(async () =>
		{
			await SaveValuesAsync(1, 1, 2);

			Assert.AreEqual(0, (await VersionsAsync()).Count);
			Assert.AreEqual(2, await LoadValueAsync());
		});

		[UnityTest]
		public IEnumerator Prune_ADeleteFails_KeepsTheAutosaveAndTriesAgain() => Run(async () =>
		{
			List<IDataShard> shards = Shards(1);
			AutoSaver saver = AutoSaver.Create(Manager, shards, Settings(AutoSaveTriggers.None, 2));
			int failed = 0;
			saver.Failed += _ => failed++;
			await saver.SaveNowAsync();
			await SaveNextAsync(saver, shards, 2);

			Storage.FailDeletes = true;
			LogAssert.Expect(LogType.Warning, new Regex("Deleting an old autosave of 'autosave' failed"));
			await SaveNextAsync(saver, shards, 3);
			Assert.AreEqual(3, await LoadValueAsync());
			Assert.AreEqual(0, failed);

			Storage.FailDeletes = false;
			await SaveNextAsync(saver, shards, 4);
			List<string> versions = await VersionsAsync();
			Assert.AreEqual(1, versions.Count, string.Join(", ", versions));
			Assert.AreEqual(3, await LoadValueAsync(versions[0]));
		});

		private async System.Threading.Tasks.Task SaveValuesAsync(int maxAutosaves, params int[] values)
		{
			List<IDataShard> shards = Shards(0);
			using AutoSaver saver = AutoSaver.Create(Manager, shards, Settings(AutoSaveTriggers.None, maxAutosaves));

			foreach (int value in values)
				await SaveNextAsync(saver, shards, value);
		}

		private async System.Threading.Tasks.Task SaveNextAsync(AutoSaver saver, List<IDataShard> shards, int value)
		{
			Set(shards, value);
			Now = Now.AddMinutes(5);
			await saver.SaveNowAsync();
		}
	}
}
