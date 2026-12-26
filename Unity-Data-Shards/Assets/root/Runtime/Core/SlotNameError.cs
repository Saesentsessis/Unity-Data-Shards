namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Why <see cref="SlotName.TryCreate(System.ReadOnlySpan{char}, out string, out SlotNameError)"/> refused a name.
	/// </summary>
	public enum SlotNameError : byte
	{
		/// <summary>The name was accepted.</summary>
		None = 0,

		/// <summary>Nothing but white space.</summary>
		Empty,

		/// <summary>The slot would be longer than <see cref="SlotName.MaxLength"/>.</summary>
		TooLong,

		/// <summary>A control character (a tab or a line break, say) or half of a surrogate pair.</summary>
		InvalidCharacter,
	}
}
