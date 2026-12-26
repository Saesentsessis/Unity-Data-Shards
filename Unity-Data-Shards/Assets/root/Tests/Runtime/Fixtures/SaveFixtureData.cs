using System;

namespace Saesentsessis.Persistence.Tests.Fixtures
{
	/// <summary>
	/// The save fixtures of every declared release. The generated half (SaveFixtureGenerator) holds
	/// <c>Releases</c>, <c>Configs</c>, <c>Entries</c> and <c>Block(int)</c>; this half reads them.
	/// </summary>
	internal static partial class SaveFixtureData
	{
		public static string ReleaseOf(in SaveFixtureEntry entry) => Releases[entry.Release];

		public static string ConfigOf(in SaveFixtureEntry entry) => Configs[entry.Config];

		/// <summary>The entry's stored bytes, a slice of the assembly image: no copy, no allocation.</summary>
		public static ReadOnlySpan<byte> Bytes(in SaveFixtureEntry entry)
			=> Block(entry.Release).Slice(entry.Offset, entry.Length);
	}
}
