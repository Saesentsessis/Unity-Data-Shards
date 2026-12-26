using System;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>What a saver is doing, in <see cref="AutoSaverState"/>.</summary>
	[Flags]
	internal enum AutoSaverFlags : byte
	{
		None = 0,

		/// <summary>An autosave is running; triggers wait in <see cref="AutoSaverState.Queued"/>.</summary>
		Saving = 1 << 0,
	}
}
