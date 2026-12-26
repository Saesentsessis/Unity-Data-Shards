using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// The savers whose timer runs. A blocked timer leaves the list, so advancing it checks nothing per saver but
	/// the time; each state knows its place in it (<see cref="AutoSaverState.TickIndex"/>).
	/// </summary>
	internal struct AutoSaveTimers : IDisposable
	{
		/// <summary>How long after <see cref="ScheduleCleanUp"/> it is due: past the game's own loading then.</summary>
		public static readonly TimeSpan CleanUpDelay = new(0, 0, 5);

		private const int DueCapacity = 4;

		private UnsafeList<AutoSaver> _ticking;

		// Zero while none is scheduled.
		private TimeSpan _untilCleanUp;
		private bool _skipsNext;

		public AutoSaveTimers(int capacity)
		{
			_ticking = new UnsafeList<AutoSaver>(capacity, Allocator.Persistent);
			_untilCleanUp = TimeSpan.Zero;
			_skipsNext = false;
		}

		public readonly int Length => _ticking.Length;

		/// <summary>Starts a saver's timer from where it stands. Does nothing when it runs.</summary>
		public void Start(ref AutoSaverState state, in AutoSaver saver)
		{
			if (state.IsTicking)
				return;

			state.TickIndex = _ticking.Length;
			_ticking.Add(saver);
		}

		/// <summary>Stops a saver's timer where it stands. Does nothing when it doesn't run.</summary>
		public void Stop(ref AutoSaverState state, ref SaverTable savers)
		{
			if (state.IsTicking == false)
				return;

			int index = state.TickIndex;
			_ticking.RemoveAtSwapBack(index);
			state.TickIndex = AutoSaverState.NotTicking;

			if (index < _ticking.Length)
				savers.StateOf(_ticking[index]).TickIndex = index;
		}

		/// <summary>
		/// Leaves the next <see cref="Advance"/> out: the first frame after the application was suspended reports
		/// the whole time away as its delta, and that time doesn't count.
		/// </summary>
		public void SkipNext() => _skipsNext = true;

		/// <summary>Makes a clean-up of every saver due in <see cref="CleanUpDelay"/>, counted from now.</summary>
		public void ScheduleCleanUp() => _untilCleanUp = CleanUpDelay;

		/// <summary>Advances every running timer, and starts the due ones again from zero.</summary>
		/// <param name="due">The savers whose interval passed; temp memory, not created when there are none.</param>
		/// <param name="isCleanUpDue">Whether the scheduled clean-up is due, once.</param>
		public void Advance(TimeSpan delta, ref SaverTable savers, out UnsafeList<AutoSaver> due, out bool isCleanUpDue)
		{
			due = default;
			isCleanUpDue = false;

			if (_skipsNext)
			{
				_skipsNext = false;
				return;
			}

			if (_untilCleanUp > TimeSpan.Zero)
			{
				_untilCleanUp -= delta;
				isCleanUpDue = _untilCleanUp <= TimeSpan.Zero;
			}

			for (int i = 0; i < _ticking.Length; i++)
			{
				AutoSaver saver = _ticking[i];
				ref AutoSaverState state = ref savers.StateOf(saver);
				state.Elapsed += delta;

				if (state.Elapsed < state.Interval)
					continue;

				state.Elapsed = TimeSpan.Zero;

				if (due.IsCreated == false)
					due = new UnsafeList<AutoSaver>(DueCapacity, Allocator.Temp);

				due.Add(saver);
			}
		}

		public void Clear()
		{
			_ticking.Clear();
			_untilCleanUp = TimeSpan.Zero;
			_skipsNext = false;
		}

		public void Dispose()
		{
			if (_ticking.IsCreated)
				_ticking.Dispose();

			this = default;
		}
	}
}
