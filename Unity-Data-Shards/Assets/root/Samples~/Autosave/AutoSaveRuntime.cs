using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif
#if PERSISTENCE_HAS_UNITASK
using SaveResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.SaveResult>;
#else
using SaveResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.SaveResult>;
#endif

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// What every <see cref="AutoSaver"/> and <see cref="AutoSaveBlocker"/> handle points into, and the only holder
	/// of static state: the tables, the timers, and the quit gate. Main thread only.
	/// </summary>
	/// <remarks>
	/// Two files: this one is what the handles and the triggers call; <c>.Lifecycle</c> is what Unity calls to
	/// install, clear and free it.
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Cleared by hand when play mode is left: the tables' generations have to survive it.
	[NoAutoStaticsCleanup]
#endif
	// Partial: also what lifecycle attributes need (UAC0031).
	internal static partial class AutoSaveRuntime
	{
		private const int InitialCapacity = 4;

		/// <summary>The clock the kept autosaves are named by. Tests replace it.</summary>
		internal static Func<DateTime> UtcNow = SystemClock;

		private static SaverTable _savers;
		private static AutoSaveTimers _timers;
		private static BlockerTable _blockers;
		private static BlockerJournal _journal;
		private static AutoSaveQuitGate _quitGate;

		internal static ref SaverTable Savers => ref _savers;

		internal static ref BlockerTable Blockers => ref _blockers;

		internal static ref BlockerJournal Journal => ref _journal;

		internal static AutoSaver Create(SaveManager manager, IReadOnlyList<IDataShard> shards, in AutoSaveSettings settings,
			AutoSaveMetadataWriter metadataWriter)
		{
			CheckMainThread();
			ThrowIfNotPlaying();

			if (manager == null)
				throw new ArgumentNullException(nameof(manager));

			if (shards == null)
				throw new ArgumentNullException(nameof(shards));

			if (settings.MaxAutosaves > 1)
				ThrowIfVersionsUnsupported(manager, settings.Tag);

			EnsureInstalled();

			var session = new AutoSaveSession(manager, shards, settings, metadataWriter);
			var state = new AutoSaverState
			{
				Interval = settings.Interval,
				TickIndex = AutoSaverState.NotTicking,
				Enabled = settings.Triggers,
			};

			AutoSaver saver = _savers.Add(state, session);
			session.Attach(saver);

			if (state.Fires(AutoSaveTriggers.Interval))
				_timers.Start(ref _savers.StateOf(saver), saver);

			_timers.ScheduleCleanUp();
			return saver;
		}

		internal static bool IsValid(in AutoSaver saver) => _savers.IsValid(saver);

		internal static ref AutoSaverState StateOf(in AutoSaver saver)
		{
			ThrowIfInvalid(saver);
			return ref _savers.StateOf(saver);
		}

		internal static AutoSaveSession SessionOf(in AutoSaver saver)
		{
			ThrowIfInvalid(saver);
			return _savers.SessionOf(saver);
		}

		internal static bool TryGetTimeUntilNextSave(in AutoSaver saver, out TimeSpan remaining)
		{
			ref AutoSaverState state = ref StateOf(saver);
			remaining = state.IsTicking ? state.Interval - state.Elapsed : TimeSpan.Zero;
			return state.IsTicking;
		}

		internal static SaveResultTask SaveNowAsync(in AutoSaver saver, CancellationToken cancellation)
		{
			CheckMainThread();
			RestartTimer(saver);
			return _savers.SessionOf(saver).SaveAsync(AutoSaveTriggers.None, cancellation);
		}

		internal static void RestartTimer(in AutoSaver saver) => StateOf(saver).Elapsed = TimeSpan.Zero;

		internal static void Dispose(in AutoSaver saver)
		{
			CheckMainThread();

			if (_savers.IsValid(saver) == false)
				return;

			_savers.SessionOf(saver).Detach();
			_timers.Stop(ref _savers.StateOf(saver), ref _savers);
			_journal.ForgetSaver(saver.Handle.Index);
			_savers.Remove(saver);
		}

		internal static AutoSaveBlocker Block(in AutoSaver saver, AutoSaveTriggers triggers, in AutoSaveBlockerSource source)
		{
			CheckMainThread();
			ref AutoSaverState state = ref StateOf(saver);
			triggers &= AutoSaveTriggers.All;

			if (triggers == AutoSaveTriggers.None)
				throw new ArgumentException("[AutoSaver] A blocker has to block at least one trigger.", nameof(triggers));

			var blocker = new AutoSaveBlocker(saver, _blockers.Add(triggers));
			_journal.Record(blocker.Handle.Index, source);
			state.Blocked |= state.Blocks.Add(triggers);

			if ((state.Blocked & AutoSaveTriggers.Interval) != 0)
				_timers.Stop(ref state, ref _savers);

			return blocker;
		}

		internal static bool IsActive(in AutoSaveBlocker blocker)
			=> _blockers.IsValid(blocker.Handle) && _savers.IsValid(blocker.Saver);

		internal static AutoSaveTriggers TriggersOf(in AutoSaveBlocker blocker)
			=> IsActive(blocker) ? _blockers.TriggersOf(blocker.Handle) : AutoSaveTriggers.None;

		internal static void Release(in AutoSaveBlocker blocker)
		{
			CheckMainThread();

			if (_blockers.TryRemove(blocker.Handle, out AutoSaveTriggers triggers) == false)
				return;

			_journal.Forget(blocker.Handle.Index);

			// A disposed saver's blockers block nothing.
			if (_savers.IsValid(blocker.Saver) == false)
				return;

			ref AutoSaverState state = ref _savers.StateOf(blocker.Saver);
			state.Blocked &= ~state.Blocks.Remove(triggers);

			if (state.Fires(AutoSaveTriggers.Interval))
				_timers.Start(ref state, blocker.Saver);
		}

		// Every trigger first collects its savers, then runs them: an autosave may finish at once and raise an event
		// whose handler creates or disposes savers.

		/// <summary>Advances the timers. The PlayerLoop calls it once a frame; tests call it directly.</summary>
		internal static void Tick(TimeSpan delta)
		{
			_timers.Advance(delta, ref _savers, out UnsafeList<AutoSaver> due, out bool isCleanUpDue);

			for (int i = 0; i < due.Length; i++)
				if (Fires(due[i], AutoSaveTriggers.Interval))
					_savers.SessionOf(due[i]).Request(AutoSaveTriggers.Interval);

			due.Dispose();

			if (isCleanUpDue == false)
				return;

			for (int i = 0; i < _savers.Length; i++)
				_savers.SessionOf(_savers.At(i)).CleanUp();
		}

		internal static void NotifyPaused(bool paused)
		{
			CheckMainThread();
			_timers.SkipNext();

			if (paused == false)
			{
				_timers.ScheduleCleanUp();
				return;
			}

			UnsafeList<AutoSaver> firing = CollectFiring(AutoSaveTriggers.Pause);

			for (int i = 0; i < firing.Length; i++)
			{
				if (Fires(firing[i], AutoSaveTriggers.Pause) == false)
					continue;

				AutoSaveSession session = _savers.SessionOf(firing[i]);

				if (session.TryRunImmediately(AutoSaveTriggers.Pause) == false)
					session.Request(AutoSaveTriggers.Pause);
			}

			firing.Dispose();
		}

		internal static void OnFocusChanged(bool focused)
		{
			if (focused)
			{
				// Without "Run In Background" the frames stopped while the focus was elsewhere.
				_timers.SkipNext();
				return;
			}

			UnsafeList<AutoSaver> firing = CollectFiring(AutoSaveTriggers.FocusLoss);

			for (int i = 0; i < firing.Length; i++)
				if (Fires(firing[i], AutoSaveTriggers.FocusLoss))
					_savers.SessionOf(firing[i]).Request(AutoSaveTriggers.FocusLoss);

			firing.Dispose();
		}

		/// <summary>
		/// <c>Application.wantsToQuit</c>: saves at once where that works, and lets the quit through. An autosave
		/// that needs frames refuses this quit, and quits again when it is done.
		/// </summary>
		internal static bool OnWantsToQuit()
		{
			if (_quitGate.TryPass())
				return true;

			if (_quitGate.IsSaving)
				return false;

			UnsafeList<AutoSaver> firing = CollectFiring(AutoSaveTriggers.Quit);
			SaveBeforeQuit(ref firing);

			// One more than the saves, for this method: those that finish at once never quit from in here.
			_quitGate.Hold(firing.Length + 1);

			for (int i = 0; i < firing.Length; i++)
				SaveThenQuit(firing[i]);

			firing.Dispose();
			return _quitGate.FinishOne() && _quitGate.TryPass();
		}

		/// <summary>Runs the immediate autosaves, and leaves the savers in the list that need frames.</summary>
		private static void SaveBeforeQuit(ref UnsafeList<AutoSaver> firing)
		{
			for (int i = firing.Length - 1; i >= 0; i--)
				if (Fires(firing[i], AutoSaveTriggers.Quit) == false
					|| _savers.SessionOf(firing[i]).TryRunImmediately(AutoSaveTriggers.Quit))
					firing.RemoveAt(i);
		}

		// async void: the gate waits for it, and nothing escapes it.
		private static async void SaveThenQuit(AutoSaver saver)
		{
			try
			{
				await SessionOf(saver).SaveAsync(AutoSaveTriggers.Quit, CancellationToken.None);
			}
			catch (Exception)
			{
				// Raised through Failed; the quit goes ahead.
			}

			if (_quitGate.FinishOne())
				Quit();
		}

		private static bool Fires(in AutoSaver saver, AutoSaveTriggers trigger)
			=> _savers.IsValid(saver) && _savers.StateOf(saver).Fires(trigger);

		private static UnsafeList<AutoSaver> CollectFiring(AutoSaveTriggers trigger)
		{
			var firing = new UnsafeList<AutoSaver>(_savers.Length, Allocator.Temp);

			for (int i = 0; i < _savers.Length; i++)
			{
				AutoSaver saver = _savers.At(i);

				if (_savers.StateOf(saver).Fires(trigger))
					firing.AddNoResize(saver);
			}

			return firing;
		}

		private static DateTime SystemClock() => DateTime.UtcNow;

		// Never [Conditional]: a stale handle is caller input, and using it would act on another saver.
		private static void ThrowIfInvalid(in AutoSaver saver)
		{
			if (_savers.IsValid(saver) == false)
				throw new ObjectDisposedException(nameof(AutoSaver), "[AutoSaver] This saver was disposed, or never created.");
		}

		private static void ThrowIfVersionsUnsupported(SaveManager manager, string tag)
		{
			if (manager.SupportsVersions == false)
				throw new NotSupportedException(
					"[AutoSaver] Keeping more than one autosave needs a layout that keeps versions (both shipped layouts " +
					"do). Set MaxAutosaves to 1 to keep only the latest.");

			// Throws for a tag that can't name a version, now rather than on the first autosave.
			SlotVersionNames.Backup(tag, DateTime.UnixEpoch);
		}

		[Conditional("ENABLE_PERSISTENCE_INTEGRITY_CHECKS")]
		private static void CheckMainThread()
		{
			if (PersistenceTask.IsMainThread == false)
				throw new InvalidOperationException("[AutoSaver] Autosaves are driven from the main thread only.");
		}
	}
}
