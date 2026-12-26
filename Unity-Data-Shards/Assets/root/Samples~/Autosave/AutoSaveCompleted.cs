namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>An autosave went through: <see cref="AutoSaver.Completed"/>.</summary>
	public readonly struct AutoSaveCompleted
	{
		public AutoSaveCompleted(AutoSaver saver, AutoSaveTriggers trigger, SaveResult result, string keptAs)
		{
			KeptAs = keptAs;
			Saver = saver;
			Result = result;
			Trigger = trigger;
		}

		/// <summary>The version the previous autosave was kept as; null when none was kept.</summary>
		public string KeptAs { get; }

		public AutoSaver Saver { get; }

		/// <summary>
		/// What the save did; <see cref="SaveResult.MetadataSaved"/> is false when only its metadata file failed.
		/// </summary>
		public SaveResult Result { get; }

		/// <summary>
		/// What made it save: several triggers when they fired during another autosave,
		/// <see cref="AutoSaveTriggers.None"/> for <see cref="AutoSaver.SaveNowAsync"/>.
		/// </summary>
		public AutoSaveTriggers Trigger { get; }
	}
}
