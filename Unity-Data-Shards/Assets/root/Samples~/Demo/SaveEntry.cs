using System;

namespace Saesentsessis.Persistence.Samples.Demo
{
	/// <summary>One row of the save list.</summary>
	public readonly struct SaveEntry
	{
		/// <summary>The slot, as <c>SaveManager</c> knows it.</summary>
		public readonly string Slot;

		/// <summary>The name the player typed.</summary>
		public readonly string Name;

		public readonly DateTime ModifiedUtc;

		/// <summary>Null when the save has no summary this build can read.</summary>
		public readonly SaveSummary? Summary;

		public SaveEntry(string slot, string name, DateTime modifiedUtc, SaveSummary? summary)
		{
			Slot = slot;
			Name = name;
			ModifiedUtc = modifiedUtc;
			Summary = summary;
		}
	}
}
