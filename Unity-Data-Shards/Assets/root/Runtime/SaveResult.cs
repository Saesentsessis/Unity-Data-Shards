namespace Saesentsessis.Persistence
{
	/// <summary>
	/// How a save with <see cref="SaveOptions"/> went, beyond the shards: a save that returns one is on storage.
	/// </summary>
	public readonly struct SaveResult
	{
		public SaveResult(bool keptPrevious, bool metadataSaved)
		{
			KeptPrevious = keptPrevious;
			MetadataSaved = metadataSaved;
		}

		/// <summary>Whether the slot held a save that was kept as <see cref="SaveOptions.KeepPreviousAs"/>.</summary>
		public bool KeptPrevious { get; }

		/// <summary>
		/// Whether the slot's metadata file now matches the save: written, removed for a save without metadata,
		/// or nothing to do. False when that step failed after the save was committed; the failure is logged,
		/// and the file reads as <see cref="Core.SlotMetadataState.Stale"/> until the next save repairs it.
		/// </summary>
		public bool MetadataSaved { get; }
	}
}
