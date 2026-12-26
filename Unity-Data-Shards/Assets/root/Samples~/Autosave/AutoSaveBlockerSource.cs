namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// Who holds a blocker and why (<see cref="BlockerJournal"/>). The strings are the caller's own: the compiler
	/// makes the caller's member and file literals, so nothing is copied. 32 B on 64-bit, no padding.
	/// </summary>
	internal struct AutoSaveBlockerSource
	{
		public string Reason;   //  8 B
		public string Member;   //  8 B

		/// <summary>The caller's source file, with its path.</summary>
		public string File;     //  8 B

		public int Line;        //  4 B

		/// <summary>The stable id of the saver it blocks.</summary>
		public int SaverId;     //  4 B
	}
}
