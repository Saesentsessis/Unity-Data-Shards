using System;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// The unmanaged half of a saver: what the timer and the triggers read. Its managed half is
	/// <see cref="AutoSaveSession"/>. 32 B, no padding.
	/// </summary>
	internal struct AutoSaverState
	{
		public const int NotTicking = -1;

		/// <summary>Unscaled time since the timer last started from zero; stands still while the timer is blocked.</summary>
		public TimeSpan Elapsed;            //  8 B

		public TimeSpan Interval;           //  8 B

		public TriggerBlockCounts Blocks;   //  8 B

		/// <summary>Position in <see cref="AutoSaveTimers"/>; <see cref="NotTicking"/> while the timer is off or blocked.</summary>
		public int TickIndex;               //  4 B

		/// <summary>Triggers switched on in the settings.</summary>
		public AutoSaveTriggers Enabled;    //  1 B

		/// <summary>Triggers with at least one blocker: <see cref="Blocks"/> as a mask.</summary>
		public AutoSaveTriggers Blocked;    //  1 B

		/// <summary>Triggers that fired while the saver was busy; they run together after it.</summary>
		public AutoSaveTriggers Queued;     //  1 B

		public AutoSaverFlags Flags;        //  1 B

		/// <summary>Triggers that are switched on and not blocked.</summary>
		public readonly AutoSaveTriggers Free => Enabled & ~Blocked;

		public readonly bool IsSaving => (Flags & AutoSaverFlags.Saving) != 0;

		/// <summary>Whether it uses the manager: an autosave now would overlap.</summary>
		public readonly bool IsBusy => Flags != AutoSaverFlags.None;

		public readonly bool IsTicking => TickIndex != NotTicking;

		/// <summary>Whether <paramref name="trigger"/> (one) is switched on and has no blocker.</summary>
		public readonly bool Fires(AutoSaveTriggers trigger) => (Free & trigger) != 0;
	}
}
