using System;

namespace Saesentsessis.Persistence.Tests.Fixtures
{
	/// <summary>Declares a release whose fixtures live in <c>Fixtures~/&lt;version&gt;</c> (see SaveFixtureReleases.cs).</summary>
	[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
	public sealed class SaveFixtureReleaseAttribute : Attribute
	{
		public SaveFixtureReleaseAttribute(string version)
		{
			Version = version;
		}

		public string Version { get; }
	}
}
