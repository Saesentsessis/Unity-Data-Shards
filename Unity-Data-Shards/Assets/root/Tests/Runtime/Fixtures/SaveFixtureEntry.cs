namespace Saesentsessis.Persistence.Tests.Fixtures
{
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
}
