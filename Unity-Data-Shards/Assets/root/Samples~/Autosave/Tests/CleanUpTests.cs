using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>
	/// Deleting the autosaves past the limit when only immediate autosaves happen: a mobile game that is paused, and
	/// often ended by the OS then, before its timer ever saves.
	/// </summary>
	public class CleanUpTests : AutoSaveTestBase
	{
		private static void PassDelay() => AutoSaveRuntime.Tick(AutoSaveTimers.CleanUpDelay);

		// The first frame after a resume doesn't count.
		private static void ResumeAndPassDelay()
		{
			AutoSaver.NotifyPaused(false);
			AutoSaveRuntime.Tick(Second);
			PassDelay();
		}

		[SetUp]
		public void SaveImmediately() => Storage.SupportsSynchronous = true;

		[UnityTest]
		public IEnumerator SessionsEndedWhilePaused_StayWithinTheLimit(
			[Values("single-file", "multi-file")] string layout) => Run(async () =>
		{
			for (int session = 1; session <= 6; session++)
			{
				Manager.Dispose();
				Manager = CreateManager(Storage, layout);
				Create(AutoSaveTriggers.Interval | AutoSaveTriggers.Pause, session);
				PassDelay();
				await FramesAsync(3);
				Assert.LessOrEqual((await VersionsAsync()).Count, 2, "after the start of session " + session);

				Pause();
				AutoSaveRuntime.Shutdown();
				AutoSaveRuntime.UtcNow = () => Now;
			}

			List<string> versions = await VersionsAsync();
			Assert.AreEqual(3, versions.Count, "the last pause added one: " + string.Join(", ", versions));
			Assert.AreEqual(6, await LoadValueAsync());
			Assert.AreEqual(5, await LoadValueAsync(versions[2]));
			Assert.AreEqual(3, await LoadValueAsync(versions[0]), "the oldest went first");
		});

		[UnityTest]
		public IEnumerator Resume_DeletesWhatThePausesLeft_AfterTheDelay() => Run(async () =>
		{
			Create(AutoSaveTriggers.Pause);
			// The clean-up after the start: only the one after the resume is left.
			PassDelay();
			await FramesAsync(3);

			for (int i = 0; i < 5; i++)
				Pause();

			AutoSaver.NotifyPaused(false);
			AutoSaveRuntime.Tick(TimeSpan.FromHours(1));
			AutoSaveRuntime.Tick(AutoSaveTimers.CleanUpDelay - Second);
			await FramesAsync(3);
			Assert.AreEqual(4, (await VersionsAsync()).Count, "neither the time away counts nor is the delay over");

			AutoSaveRuntime.Tick(Second);
			await FramesAsync(3);
			Assert.AreEqual(2, (await VersionsAsync()).Count);
		});

		[UnityTest]
		public IEnumerator Pause_DuringTheCleanUp_SavesAfterIt() => Run(async () =>
		{
			List<IDataShard> shards = Shards(1);
			AutoSaver saver = AutoSaver.Create(Manager, shards, Settings(AutoSaveTriggers.Pause));
			int completed = 0;
			saver.Completed += _ => completed++;
			saver.Failed += failure => Debug.LogException(failure.Exception);

			for (int i = 0; i < 4; i++)
				Pause();

			Storage.HoldDeletes = true;
			ResumeAndPassDelay();
			Set(shards, 2);
			Pause();
			Assert.AreEqual(4, completed, "it waits");
			Assert.IsFalse(saver.IsSaving, "a clean-up isn't an autosave");

			Storage.HoldDeletes = false;
			await WaitUntilAsync(() => completed == 5 && saver.IsSaving == false);
			Assert.AreEqual(2, await LoadValueAsync());
			Assert.AreEqual(2, (await VersionsAsync()).Count);
		});

		[UnityTest]
		public IEnumerator SaverDisposed_DuringTheCleanUp_EndsQuietly() => Run(async () =>
		{
			AutoSaver saver = Create(AutoSaveTriggers.Pause);

			for (int i = 0; i < 4; i++)
				Pause();

			Storage.HoldDeletes = true;
			ResumeAndPassDelay();
			Assert.AreEqual(1, Storage.WaitingDeletes);
			saver.Dispose();
			AutoSaver next = Create(AutoSaveTriggers.Pause, slot: "next");
			Storage.HoldDeletes = false;
			await FramesAsync(5);

			Pause();
			Assert.IsTrue(await Manager.ExistsAsync("next"), "the next saver, in the same place, isn't kept busy");
			Assert.IsFalse(next.IsSaving);
		});

		[UnityTest]
		public IEnumerator CleanUp_NothingToDelete_ListsTheSlotOnce([Values] bool isImmediate) => Run(async () =>
		{
			Storage.SupportsSynchronous = isImmediate;
			Create(AutoSaveTriggers.Pause);

			for (int i = 0; i < 3; i++)
			{
				ResumeAndPassDelay();
				await FramesAsync(3);
			}

			Assert.AreEqual(isImmediate ? 1 : 0, Storage.Listings, "without immediate saves nothing is left behind");
		});

		[UnityTest]
		public IEnumerator CleanUp_ADeleteFails_TriesAgainAfterTheNextResume() => Run(async () =>
		{
			Create(AutoSaveTriggers.Pause);

			for (int i = 0; i < 4; i++)
				Pause();

			Storage.FailDeletes = true;
			LogAssert.Expect(LogType.Warning, new Regex("Deleting an old autosave of 'autosave' failed"));
			ResumeAndPassDelay();
			await FramesAsync(3);
			Storage.FailDeletes = false;
			ResumeAndPassDelay();
			await FramesAsync(3);

			Assert.AreEqual(2, (await VersionsAsync()).Count);
		});

		private void Pause()
		{
			Now = Now.AddMinutes(1);
			AutoSaver.NotifyPaused(true);
		}
	}
}
