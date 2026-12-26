using System;

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Thrown by a layout's read when the slot, or the version asked for, holds no save. Derives from
	/// <see cref="InvalidOperationException"/>, which the shipped layouts threw before.
	/// </summary>
	public sealed class SaveNotFoundException : InvalidOperationException
	{
		/// <param name="message">Names the slot, and the version when one was asked for.</param>
		public SaveNotFoundException(string message) : base(message)
		{
		}

		internal static SaveNotFoundException ForSlot(string slot) => new($"No save found for slot '{slot}'.");

		internal static SaveNotFoundException ForVersion(string slot, string version)
			=> new($"No version '{version}' found for slot '{slot}'.");
	}
}
