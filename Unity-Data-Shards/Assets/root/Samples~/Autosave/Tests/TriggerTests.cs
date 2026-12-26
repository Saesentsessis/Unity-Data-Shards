using System.Collections;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>Pause, focus loss and quit: immediate where the storage allows it, async otherwise.</summary>
	public class TriggerTests : AutoSaveTestBase
	{
		[UnityTest]
		public IEnumerator Pause_ImmediateStorage_SavesBeforeReturning() => Run(async () =>
		{
			Storage.SupportsSynchronous = true;
			AutoSaver saver = Create(AutoSaveTriggers.Pause, 3);
			int completed = 0;
			saver.Completed += result => completed += result.Trigger == AutoSaveTriggers.Pause ? 1 : 100;

			AutoSaver.NotifyPaused(true);

			Assert.AreEqual(1, completed);
			Assert.IsFalse(saver.IsSaving);
			Assert.AreEqual(3, await LoadValueAsync());

			AutoSaver.NotifyPaused(false);
			Assert.AreEqual(1, completed, "resuming saves nothing");
		});

		[UnityTest]
		public IEnumerator Pause_AsyncOnlyStorage_SavesOverTheNextFrames() => Run(async () =>
		{
			AutoSaver saver = Create(AutoSaveTriggers.Pause, 3);

			AutoSaver.NotifyPaused(true);
			await IdleAsync(saver);

			Assert.AreEqual(3, await LoadValueAsync());
		});

		[UnityTest]
		public IEnumerator Pause_DuringAnAutosave_RunsOnceAfterIt() => Run(async () =>
		{
			Storage.SupportsSynchronous = true;
			Storage.Hold = true;
			AutoSaver saver = Create(AutoSaveTriggers.Interval | AutoSaveTriggers.Pause);
			int completed = 0;
			saver.Completed += _ => completed++;

			AutoSaveRuntime.Tick(Interval);
			Assert.IsTrue(saver.IsSaving);
			AutoSaver.NotifyPaused(true);
			AutoSaver.NotifyPaused(true);
			Storage.Hold = false;

			await WaitUntilAsync(() => completed == 2 && saver.IsSaving == false);
			await FramesAsync(3);
			Assert.AreEqual(2, completed, "the two pauses ran as one autosave after the first");
		});

		[UnityTest]
		public IEnumerator Pause_QueuedThenBlocked_DoesNotRun() => Run(async () =>
		{
			Storage.Hold = true;
			AutoSaver saver = Create(AutoSaveTriggers.Interval | AutoSaveTriggers.Pause);
			int completed = 0;
			saver.Completed += _ => completed++;

			AutoSaveRuntime.Tick(Interval);
			AutoSaver.NotifyPaused(true);
			saver.Block(AutoSaveTriggers.Pause, "cutscene");
			Storage.Hold = false;

			await IdleAsync(saver);
			await FramesAsync(3);
			Assert.AreEqual(1, completed);
		});

		[UnityTest]
		public IEnumerator FocusLoss_SwitchedOnOrOff_SavesOnlyWhenOn([Values] bool enabled) => Run(async () =>
		{
			AutoSaver saver = Create(enabled ? AutoSaveTriggers.FocusLoss : AutoSaveTriggers.Interval);

			AutoSaveRuntime.OnFocusChanged(true);
			Assert.IsFalse(saver.IsSaving);
			AutoSaveRuntime.OnFocusChanged(false);
			await IdleAsync(saver);

			Assert.AreEqual(enabled, await Manager.ExistsAsync(Slot));
		});

		[UnityTest]
		public IEnumerator Quit_ImmediateStorage_SavesAndGoesThroughAtOnce() => Run(async () =>
		{
			Storage.SupportsSynchronous = true;
			Create(AutoSaveTriggers.Quit, 3);

			Assert.IsTrue(AutoSaveRuntime.OnWantsToQuit());

			Assert.AreEqual(3, await LoadValueAsync());
			Assert.AreEqual(0, Quits, "nothing to quit again");
		});

		[UnityTest]
		public IEnumerator Quit_AsyncOnlyStorage_WaitsThenQuits() => Run(async () =>
		{
			Create(AutoSaveTriggers.Quit, 3);

			Assert.IsFalse(AutoSaveRuntime.OnWantsToQuit());
			Assert.IsFalse(AutoSaveRuntime.OnWantsToQuit(), "an impatient player waits as well");
			await WaitUntilAsync(() => Quits == 1);

			Assert.AreEqual(3, await LoadValueAsync());
			Assert.IsTrue(AutoSaveRuntime.OnWantsToQuit(), "the quit after the save goes through");
		});

		[UnityTest]
		public IEnumerator Quit_RefusedByAnotherHandlerAfterTheSave_SavesAgainNextTime() => Run(async () =>
		{
			Create(AutoSaveTriggers.Quit);

			AutoSaveRuntime.OnWantsToQuit();
			await WaitUntilAsync(() => Quits == 1);
			AutoSaveRuntime.OnWantsToQuit();

			Assert.IsFalse(AutoSaveRuntime.OnWantsToQuit(), "the game went on, so it saves again");
			await WaitUntilAsync(() => Quits == 2);
		});

		[UnityTest]
		public IEnumerator Quit_DuringAnAutosave_WaitsForItAndSaves() => Run(async () =>
		{
			Storage.SupportsSynchronous = true;
			Storage.Hold = true;
			AutoSaver busy = Create(AutoSaveTriggers.Interval | AutoSaveTriggers.Quit);
			int completed = 0;
			busy.Completed += _ => completed++;
			AutoSaveRuntime.Tick(Interval);

			Assert.IsFalse(AutoSaveRuntime.OnWantsToQuit());
			Storage.Hold = false;
			await WaitUntilAsync(() => Quits == 1);

			Assert.AreEqual(2, completed, "the one in progress, then the quit's");
		});

		[UnityTest]
		public IEnumerator Quit_SeveralSaversAndOneFails_QuitsOnceAfterAll() => Run(async () =>
		{
			int completed = 0;
			int failed = 0;
			AutoSaver first = Create(AutoSaveTriggers.Quit, slot: "first");
			AutoSaver second = AutoSaver.Create(Manager, Shards(1), Settings(AutoSaveTriggers.Quit, slot: "second"),
				static (_, _) => throw new System.InvalidOperationException("Injected failure."));
			first.Completed += _ => completed++;
			second.Failed += _ => failed++;

			Assert.IsFalse(AutoSaveRuntime.OnWantsToQuit());
			await WaitUntilAsync(() => Quits > 0);
			await FramesAsync(3);

			Assert.AreEqual((1, 1, 1), (Quits, completed, failed));
		});

		[UnityTest]
		public IEnumerator Quit_SaverDisposedDuringItsSave_StillQuits() => Run(async () =>
		{
			Storage.Hold = true;
			AutoSaver saver = Create(AutoSaveTriggers.Quit);

			Assert.IsFalse(AutoSaveRuntime.OnWantsToQuit());
			saver.Dispose();
			Storage.Hold = false;

			await WaitUntilAsync(() => Quits == 1);
		});
	}
}
