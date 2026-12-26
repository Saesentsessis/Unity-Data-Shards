using Unity.Mathematics;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>How many blockers hold each trigger, indexed by the trigger's bit. 8 B.</summary>
	internal unsafe struct TriggerBlockCounts
	{
		public const int TriggerCount = 4;

		private fixed ushort _counts[TriggerCount]; //  8 B

		/// <summary>Blockers of <paramref name="trigger"/> (one).</summary>
		public readonly int CountOf(AutoSaveTriggers trigger) => _counts[math.tzcnt((uint)trigger)];

		/// <summary>Counts a blocker of <paramref name="triggers"/>.</summary>
		/// <returns>The triggers it is the first blocker of.</returns>
		public AutoSaveTriggers Add(AutoSaveTriggers triggers)
		{
			var blocked = AutoSaveTriggers.None;

			for (int i = 0; i < TriggerCount; i++)
			{
				var trigger = (AutoSaveTriggers)(1 << i);

				if ((triggers & trigger) != 0 && _counts[i]++ == 0)
					blocked |= trigger;
			}

			return blocked;
		}

		/// <summary>Takes back what <see cref="Add"/> counted.</summary>
		/// <returns>The triggers it was the last blocker of.</returns>
		public AutoSaveTriggers Remove(AutoSaveTriggers triggers)
		{
			var freed = AutoSaveTriggers.None;

			for (int i = 0; i < TriggerCount; i++)
			{
				var trigger = (AutoSaveTriggers)(1 << i);

				if ((triggers & trigger) != 0 && --_counts[i] == 0)
					freed |= trigger;
			}

			return freed;
		}
	}
}
