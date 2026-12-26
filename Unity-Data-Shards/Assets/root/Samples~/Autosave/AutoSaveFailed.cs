using System;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>An autosave failed: <see cref="AutoSaver.Failed"/>. The next trigger tries again.</summary>
	public readonly struct AutoSaveFailed
	{
		public AutoSaveFailed(AutoSaver saver, AutoSaveTriggers trigger, Exception exception)
		{
			Exception = exception;
			Saver = saver;
			Trigger = trigger;
		}

		public Exception Exception { get; }

		public AutoSaver Saver { get; }

		/// <summary>
		/// What made it save: several triggers when they fired during another autosave,
		/// <see cref="AutoSaveTriggers.None"/> for <see cref="AutoSaver.SaveNowAsync"/>.
		/// </summary>
		public AutoSaveTriggers Trigger { get; }
	}
}
