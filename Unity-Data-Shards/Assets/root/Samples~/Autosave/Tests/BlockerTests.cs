using System;
using System.Collections;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>Holding triggers back: stacking, per trigger, releasing, and who is recorded.</summary>
	public class BlockerTests : AutoSaveTestBase
	{
		[UnityTest]
		public IEnumerator Block_RunningTimer_PausesItWhereItWas() => Run(async () =>
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval);
			AutoSaveRuntime.Tick(Interval - Second);

			AutoSaveBlocker blocker = saver.Block(AutoSaveTriggers.Interval, "cutscene");
			AutoSaveRuntime.Tick(Interval);
			Assert.IsFalse(saver.TryGetTimeUntilNextSave(out _), "paused");
			Assert.IsFalse(saver.IsSaving);

			blocker.Dispose();
			Assert.IsTrue(saver.TryGetTimeUntilNextSave(out TimeSpan remaining));
			Assert.AreEqual(Second, remaining, "continued, not restarted");

			AutoSaveRuntime.Tick(Second);
			await IdleAsync(saver);
			Assert.IsTrue(await Manager.ExistsAsync(Slot));
		});

		[Test]
		public void Block_Twice_HoldsUntilBothAreReleased()
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval);
			AutoSaveBlocker cutscene = saver.Block(AutoSaveTriggers.Interval, "cutscene");
			AutoSaveBlocker menu = saver.Block(AutoSaveTriggers.All, "menu");

			cutscene.Dispose();
			Assert.IsTrue(saver.IsBlocked(AutoSaveTriggers.Interval));
			Assert.IsTrue(saver.IsBlocked(AutoSaveTriggers.Quit));

			menu.Dispose();
			Assert.IsFalse(saver.IsBlocked(AutoSaveTriggers.All));
			Assert.IsTrue(saver.TryGetTimeUntilNextSave(out _));
		}

		[Test]
		public void Block_OneTrigger_LeavesTheOthersFree()
		{
			Storage.SupportsSynchronous = true;
			AutoSaver saver = Create(AutoSaveTriggers.All);
			int completed = 0;
			saver.Completed += _ => completed++;

			using (saver.Block(AutoSaveTriggers.Quit, "boss fight"))
			{
				Assert.IsTrue(AutoSaveRuntime.OnWantsToQuit(), "a blocked quit save lets the quit through");
				Assert.AreEqual(0, completed);

				AutoSaver.NotifyPaused(true);
				Assert.AreEqual(1, completed, "pausing isn't blocked");
			}
		}

		[Test]
		public void Block_NoTrigger_Throws()
			=> Assert.Throws<ArgumentException>(() => Create(AutoSaveTriggers.All).Block(AutoSaveTriggers.None, "nothing"));

		[Test]
		public void Dispose_Twice_ReleasesOnce()
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval);
			AutoSaveBlocker first = saver.Block(AutoSaveTriggers.Interval, "first");
			saver.Block(AutoSaveTriggers.Interval, "second");

			first.Dispose();
			first.Dispose();

			Assert.IsFalse(first.IsActive);
			Assert.IsTrue(saver.IsBlocked(AutoSaveTriggers.Interval), "the second blocker still holds");
		}

		[Test]
		public void Dispose_AfterItsSaver_LeavesTheNextSaverAlone()
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval);
			AutoSaveBlocker blocker = saver.Block(AutoSaveTriggers.Interval, "first");
			saver.Dispose();
			Assert.IsFalse(blocker.IsActive);

			AutoSaver next = Create(AutoSaveTriggers.Interval);
			AutoSaveBlocker held = next.Block(AutoSaveTriggers.Interval, "next");
			blocker.Dispose();

			Assert.IsTrue(held.IsActive);
			Assert.IsTrue(next.IsBlocked(AutoSaveTriggers.Interval));
		}

		[Test]
		public void Handle_ActiveThenReleased_ReportsItsTriggers()
		{
			AutoSaver saver = Create(AutoSaveTriggers.All);
			AutoSaveBlocker blocker = saver.Block(AutoSaveTriggers.Pause | AutoSaveTriggers.Quit, "menu");

			Assert.AreEqual(saver, blocker.Saver);
			Assert.AreEqual(AutoSaveTriggers.Pause | AutoSaveTriggers.Quit, blocker.BlockedTriggers);

			blocker.Dispose();
			Assert.AreEqual(AutoSaveTriggers.None, blocker.BlockedTriggers);
		}

		[Test]
		public void Journal_ABlocker_NamesItsReasonAndCaller()
		{
			SkipWhereNothingIsRecorded();
			AutoSaver saver = Create(AutoSaveTriggers.Interval);
			saver.Block(AutoSaveTriggers.Interval | AutoSaveTriggers.Quit, "cutscene");

			Assert.AreEqual(1, AutoSaveDiagnostics.BlockerCount);
			Assert.IsTrue(AutoSaveDiagnostics.TryGetBlocker(0, out AutoSaveBlockerSource source, out AutoSaveTriggers triggers));
			Assert.AreEqual("cutscene", source.Reason);
			Assert.AreEqual(nameof(Journal_ABlocker_NamesItsReasonAndCaller), source.Member);
			StringAssert.EndsWith("BlockerTests.cs", source.File);
			Assert.Greater(source.Line, 0);
			Assert.AreEqual(AutoSaveTriggers.Interval | AutoSaveTriggers.Quit, triggers);
		}

		[Test]
		public void Shutdown_BlockersNeverReleased_ReportsThoseOfLiveSavers()
		{
			SkipWhereNothingIsRecorded();
			Create(AutoSaveTriggers.All).Block(AutoSaveTriggers.All, "leaked");
			AutoSaver disposed = Create(AutoSaveTriggers.All, slot: "disposed");
			disposed.Block(AutoSaveTriggers.All, "of a disposed saver");
			disposed.Dispose();
			Create(AutoSaveTriggers.All, slot: "in its place");

			LogAssert.Expect(LogType.Warning, new Regex("'autosave' was never released: \"leaked\""));
			AutoSaveRuntime.Shutdown();
			LogAssert.NoUnexpectedReceived();
		}

		private static void SkipWhereNothingIsRecorded()
		{
#if !UNITY_EDITOR && !ENABLE_PERSISTENCE_INTEGRITY_CHECKS
			Assert.Ignore("Blockers are recorded in the Editor and under integrity checks.");
#endif
		}
	}
}
