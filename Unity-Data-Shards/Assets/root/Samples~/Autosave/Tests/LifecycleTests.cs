using System;
using System.Collections;
using NUnit.Framework;
using Saesentsessis.Persistence.Utils;
using UnityEngine.LowLevel;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>Handles, and what a play session leaves behind for the next one.</summary>
	public class LifecycleTests : AutoSaveTestBase
	{
		private static bool IsInPlayerLoop
			=> PlayerLoopUtils.TryFindSystem(PlayerLoop.GetCurrentPlayerLoop(), typeof(AutoSavePlayerLoop), out _);

		[Test]
		public void Create_InvalidArguments_Throws()
		{
			AutoSaveSettings settings = Settings(AutoSaveTriggers.All);
			var badTag = new AutoSaveSettings(Slot, Interval, 3, AutoSaveTriggers.All, "not a tag");

			Assert.Throws<ArgumentNullException>(() => AutoSaver.Create(null, Shards(1), settings));
			Assert.Throws<ArgumentNullException>(() => AutoSaver.Create(Manager, null, settings));
			Assert.Throws<ArgumentException>(() => AutoSaver.Create(Manager, Shards(1), badTag));
		}

		[Test]
		public void Handle_AfterDispose_RefusesEveryCall()
		{
			AutoSaver saver = Create(AutoSaveTriggers.Interval);
			AutoSaver copy = saver;

			saver.Dispose();
			saver.Dispose();

			Assert.IsFalse(copy.IsValid);
			Assert.Throws<ObjectDisposedException>(() => copy.Block(AutoSaveTriggers.Interval, "late"));
			Assert.Throws<ObjectDisposedException>(() => copy.RestartTimer());
			Assert.Throws<ObjectDisposedException>(() => _ = copy.Slot);

			Create(AutoSaveTriggers.Interval);
			Assert.IsFalse(copy.IsValid, "a newer saver in the same place doesn't revive the old handle");
		}

		[Test]
		public void Handle_Default_IsNeverValid()
		{
			Assert.IsFalse(default(AutoSaver).IsValid);
			Create(AutoSaveTriggers.Interval).Block(AutoSaveTriggers.All, "menu");
			Assert.IsFalse(default(AutoSaver).IsValid);
			Assert.IsFalse(default(AutoSaveBlocker).IsActive);
		}

		[Test]
		public void Create_ManySavers_KeepsEveryHandleApart()
		{
			var savers = new AutoSaver[40];

			for (int i = 0; i < savers.Length; i++)
				savers[i] = Create(AutoSaveTriggers.Interval, slot: "slot" + i);

			for (int i = 0; i < savers.Length; i += 2)
				savers[i].Dispose();

			for (int i = 1; i < savers.Length; i += 2)
				Assert.AreEqual("slot" + i, savers[i].Slot);

			Assert.AreEqual(savers.Length / 2, AutoSaveDiagnostics.SaverCount);
		}

		[Test]
		public void Shutdown_HandlesOfTheOldSession_NeverMatchTheNext()
		{
			AutoSaver oldSaver = Create(AutoSaveTriggers.Interval);
			AutoSaveBlocker oldBlocker = oldSaver.Block(AutoSaveTriggers.Interval, "kept in a static field");

			AutoSaveRuntime.Shutdown();
			AutoSaver saver = Create(AutoSaveTriggers.Interval);
			AutoSaveBlocker blocker = saver.Block(AutoSaveTriggers.Interval, "of the new session");
			oldBlocker.Dispose();
			oldSaver.Dispose();

			Assert.IsTrue(saver.IsValid);
			Assert.IsTrue(blocker.IsActive);
			Assert.IsTrue(saver.IsBlocked(AutoSaveTriggers.Interval));
		}

		[UnityTest]
		public IEnumerator Shutdown_DuringAnAutosave_LeavesTheNextSessionAlone() => Run(async () =>
		{
			Storage.Hold = true;
			Create(AutoSaveTriggers.Interval);
			AutoSaveRuntime.Tick(Interval);
			await FramesAsync(2);

			AutoSaveRuntime.Shutdown();
			var otherStorage = new InMemoryStorage { Hold = true };
			using SaveManager otherManager = CreateManager(otherStorage);
			AutoSaver next = AutoSaver.Create(otherManager, Shards(1), Settings(AutoSaveTriggers.Interval));
			AutoSaveRuntime.Tick(Interval);
			Storage.Hold = false;
			await FramesAsync(10);

			Assert.IsTrue(next.IsSaving, "the old session's save ended; the new one still runs");
			otherStorage.Hold = false;
			await IdleAsync(next);
		});

		[Test]
		public void PlayerLoop_FirstSaverThenShutdown_IsThereOnlyBetween()
		{
			Assert.IsFalse(IsInPlayerLoop);

			Create(AutoSaveTriggers.Interval);
			Assert.IsTrue(IsInPlayerLoop);

			AutoSaveRuntime.Shutdown();
			Assert.IsFalse(IsInPlayerLoop);
			Assert.IsFalse(AutoSaveRuntime.IsInstalled);
		}

		[UnityTest]
		public IEnumerator PlayerLoop_RealFrames_SaveAfterTheInterval() => Run(async () =>
		{
			var settings = new AutoSaveSettings(Slot, Second, 1, AutoSaveTriggers.Interval);
			AutoSaver saver = AutoSaver.Create(Manager, Shards(1), settings);
			int completed = 0;
			saver.Completed += _ => completed++;
			float deadline = UnityEngine.Time.realtimeSinceStartup + 5f;

			while (completed == 0 && UnityEngine.Time.realtimeSinceStartup < deadline)
				await FramesAsync(1);

			Assert.AreEqual(1, completed);
		});
	}
}
