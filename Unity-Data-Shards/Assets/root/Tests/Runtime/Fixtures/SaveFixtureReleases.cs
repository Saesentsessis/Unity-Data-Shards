using System;
using Saesentsessis.Persistence.Tests.Fixtures;

// One line per release whose save fixtures are committed in Fixtures~/<version>. SaveFixtureGenerator
// (SaveFixtureGenerator.dll, source in SaveFixtureGenerator~) turns each into a byte block and index
// entries of SaveFixtureData at compile time, and a declared release without files fails the compile. A release is never
// removed: if a deliberate format break makes its saves unreadable, its tests assert the refusal.
// Saves before 0.6.0 are out of scope (decided 2026-12-09).
[assembly: SaveFixtureRelease("0.6.0")]
[assembly: SaveFixtureRelease("0.7.0")]
[assembly: SaveFixtureRelease("0.7.1")]

namespace Saesentsessis.Persistence.Tests.Fixtures
{
	/// <summary>Declares a release whose fixtures live in <c>Fixtures~/&lt;version&gt;</c>.</summary>
	[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
	public sealed class SaveFixtureReleaseAttribute : Attribute
	{
		public SaveFixtureReleaseAttribute(string version)
		{
			Version = version;
		}

		public string Version { get; }
	}

	/// <summary>
	/// One stored key of one configuration of one release: indices into <see cref="SaveFixtureData.Releases"/>
	/// and <see cref="SaveFixtureData.Configs"/>, and where its bytes sit in that release's block.
	/// </summary>
	public readonly struct SaveFixtureEntry
	{
		public readonly int Release;
		public readonly int Config;
		public readonly string Key;
		public readonly int Offset;
		public readonly int Length;

		public SaveFixtureEntry(int release, int config, string key, int offset, int length)
		{
			Release = release;
			Config = config;
			Key = key;
			Offset = offset;
			Length = length;
		}
	}

	// The generated half (SaveFixtureGenerator) holds Releases, Configs, Entries and Block(int).
	internal static partial class SaveFixtureData
	{
		public static string ReleaseOf(in SaveFixtureEntry entry) => Releases[entry.Release];

		public static string ConfigOf(in SaveFixtureEntry entry) => Configs[entry.Config];

		/// <summary>The entry's stored bytes, a slice of the assembly image: no copy, no allocation.</summary>
		public static ReadOnlySpan<byte> Bytes(in SaveFixtureEntry entry) => Block(entry.Release).Slice(entry.Offset, entry.Length);
	}
}
