using System;
using UnityEngine;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>What an <see cref="AutoSaver"/> saves to, how often, and how many autosaves it keeps.</summary>
	/// <remarks>
	/// <para>
	/// Every autosave saves to one slot and keeps the save it replaces as a dated version of that slot,
	/// <c>backup_&lt;tag&gt;-&lt;yyyyMMdd-HHmmss&gt;</c> (UTC, the time it was replaced). The oldest versions past
	/// <see cref="MaxAutosaves"/> are deleted. The newest autosave is always the slot's live save.
	/// </para>
	/// <para>
	/// Serializable, so it can sit in a <c>MonoBehaviour</c> or <c>ScriptableObject</c>. Values the Inspector
	/// left out of range read as their defaults.
	/// </para>
	/// </remarks>
	[Serializable]
	public struct AutoSaveSettings
	{
		public const string DefaultSlot = "autosave";
		public const string DefaultTag = "auto";
		public const int DefaultIntervalSeconds = 300;
		public const int DefaultMaxAutosaves = 3;

		/// <summary>
		/// Triggers <see cref="Default"/> turns on: the timer, pausing and quitting (losing focus saves too often on
		/// desktop).
		/// </summary>
		public const AutoSaveTriggers DefaultTriggers
			= AutoSaveTriggers.Interval | AutoSaveTriggers.Pause | AutoSaveTriggers.Quit;

		/// <summary>The slot <c>autosave</c>, every 5 minutes, 3 autosaves kept, timer, pause and quit.</summary>
		public static AutoSaveSettings Default
			=> new(DefaultSlot, new TimeSpan(0, 0, DefaultIntervalSeconds), DefaultMaxAutosaves, DefaultTriggers);

		[Tooltip("The slot every autosave saves to. Older autosaves are kept as its versions.")]
		[SerializeField] private string slot;

		[Tooltip("The tag of the kept versions' names: backup_<tag>-<time>. 1 to 32 ASCII letters or digits.")]
		[SerializeField] private string tag;

		[Tooltip("Seconds of unscaled time between interval autosaves (default: 300).")]
		[SerializeField, Min(1)] private int intervalSeconds;

		[Tooltip("Autosaves kept, the live save included; the oldest go first. 1 keeps no versions.")]
		[SerializeField, Min(1)] private int maxAutosaves;

		[Tooltip("What makes it save.")]
		[SerializeField] private AutoSaveTriggers triggers;

		/// <param name="interval">At least a second. Stored in whole seconds; a fraction counts as one more.</param>
		/// <param name="maxAutosaves">The live save included; 1 keeps no versions.</param>
		public AutoSaveSettings(string slot, TimeSpan interval, int maxAutosaves, AutoSaveTriggers triggers,
			string tag = DefaultTag)
		{
			if (string.IsNullOrEmpty(slot))
				throw new ArgumentNullException(nameof(slot));

			if (interval.Ticks < TimeSpan.TicksPerSecond || interval.Ticks > int.MaxValue * TimeSpan.TicksPerSecond)
				throw new ArgumentOutOfRangeException(nameof(interval), $"The interval must be 1 to {int.MaxValue} seconds.");

			if (maxAutosaves < 1)
				throw new ArgumentOutOfRangeException(nameof(maxAutosaves), "At least the live autosave is kept.");

			this.slot = slot;
			this.tag = tag;
			intervalSeconds = (int)((interval.Ticks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond);
			this.maxAutosaves = maxAutosaves;
			this.triggers = triggers & AutoSaveTriggers.All;
		}

		public string Slot => string.IsNullOrEmpty(slot) ? DefaultSlot : slot;

		public string Tag => string.IsNullOrEmpty(tag) ? DefaultTag : tag;

		public TimeSpan Interval => new(0, 0, intervalSeconds >= 1 ? intervalSeconds : DefaultIntervalSeconds);

		public int MaxAutosaves => maxAutosaves >= 1 ? maxAutosaves : DefaultMaxAutosaves;

		public AutoSaveTriggers Triggers => triggers & AutoSaveTriggers.All;
	}
}
