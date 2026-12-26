using System;
using System.Collections;
using NUnit.Framework;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>The interval: when it saves, what restarts it, and what time counts.</summary>
	public class TimerTests : AutoSaveTestBase
	{
		[UnityTest]
		public IEnumerator Tick_IntervalPassed_Saves() => Run(async () =>
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval, 7);

			AutoSaveRuntime.Tick(Interval - Second);
			Assert.IsFalse(saver.IsSaving, "not yet");

			AutoSaveRuntime.Tick(Second);
			await IdleAsync(saver);
			Assert.AreEqual(7, await LoadValueAsync());
		});

		[Test]
		public void TryGetTimeUntilNextSave_RunningTimer_CountsDown()
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval);

			AutoSaveRuntime.Tick(Second);

			Assert.IsTrue(saver.TryGetTimeUntilNextSave(out TimeSpan remaining));
			Assert.AreEqual(Interval - Second, remaining);
			saver.RestartTimer();
			saver.TryGetTimeUntilNextSave(out remaining);
			Assert.AreEqual(Interval, remaining);
		}

		[Test]
		public void TryGetTimeUntilNextSave_IntervalOff_ReturnsFalse()
			=> Assert.IsFalse(Create(AutoSaveTriggers.Pause).TryGetTimeUntilNextSave(out _));

		[UnityTest]
		public IEnumerator SaveNow_RunningTimer_RestartsIt() => Run(async () =>
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval);

			AutoSaveRuntime.Tick(Interval - Second);
			await saver.SaveNowAsync();

			saver.TryGetTimeUntilNextSave(out TimeSpan remaining);
			Assert.Greater(remaining, Interval - Second);
		});

		[Test]
		public void PauseSave_RunningTimer_RestartsItOnlyWhenItWentThrough([Values] bool fails)
		{
			Storage.SupportsSynchronous = true;
			Storage.FailWrites = fails;
			AutoSaver saver = Create(AutoSaveTriggers.Interval | AutoSaveTriggers.Pause);
			AutoSaveRuntime.Tick(Interval - Second);

			AutoSaver.NotifyPaused(true);

			saver.TryGetTimeUntilNextSave(out TimeSpan remaining);
			Assert.AreEqual(fails ? Second : Interval, remaining);
		}

		[Test]
		public void Tick_FirstAfterAResume_DoesNotCount()
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval);

			AutoSaver.NotifyPaused(true);
			AutoSaver.NotifyPaused(false);
			AutoSaveRuntime.Tick(Interval + Interval);
			Assert.IsFalse(saver.IsSaving, "the time away doesn't count");

			AutoSaveRuntime.Tick(Second);
			saver.TryGetTimeUntilNextSave(out TimeSpan remaining);
			Assert.AreEqual(Interval - Second, remaining, "the frame after it does");
		}

		[Test]
		public void Tick_AStoppedTimerAmongOthers_LeavesTheirTimesAlone()
		{
			AutoSaver first = Create(AutoSaveTriggers.Interval, slot: "first");
			AutoSaver second = Create(AutoSaveTriggers.Interval, slot: "second");
			AutoSaver third = Create(AutoSaveTriggers.Interval, slot: "third");

			AutoSaveRuntime.Tick(Second);
			AutoSaveBlocker blocker = first.Block(AutoSaveTriggers.Interval, "menu");
			AutoSaveRuntime.Tick(Second);
			third.Dispose();
			AutoSaveRuntime.Tick(Second);
			blocker.Dispose();
			AutoSaveRuntime.Tick(Second);

			first.TryGetTimeUntilNextSave(out TimeSpan firstRemaining);
			second.TryGetTimeUntilNextSave(out TimeSpan secondRemaining);
			Assert.AreEqual(Interval - 2 * Second, firstRemaining);
			Assert.AreEqual(Interval - 4 * Second, secondRemaining);
		}

		[UnityTest]
		public IEnumerator Tick_SeveralDueAndAHandlerDisposesOne_SavesTheRest() => Run(async () =>
		{
			AutoSaver first = Create(AutoSaveTriggers.Interval, slot: "first");
			AutoSaver second = Create(AutoSaveTriggers.Interval, slot: "second");
			AutoSaver third = Create(AutoSaveTriggers.Interval, slot: "third");
			first.Completed += _ => second.Dispose();
			int completed = 0;
			third.Completed += _ => completed++;

			AutoSaveRuntime.Tick(Interval);
			await WaitUntilAsync(() => completed == 1 && second.IsValid == false);

			Assert.IsTrue(third.IsValid);
		});

		[Test]
		public void ToTimeSpan_AFrame_KeepsWhatAMillisecondWouldRound()
		{
			TimeSpan frame = AutoSavePlayerLoop.ToTimeSpan(1f / 144f);

			Assert.AreEqual(TimeSpan.TicksPerSecond / 144d, frame.Ticks, 1d);
			Assert.AreNotEqual(0, frame.Ticks % TimeSpan.TicksPerMillisecond);
		}
	}
}
