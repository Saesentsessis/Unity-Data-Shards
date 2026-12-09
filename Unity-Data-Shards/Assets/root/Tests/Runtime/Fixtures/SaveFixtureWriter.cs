#if UNITY_EDITOR
using System;
using System.Collections;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine.TestTools;

// Copied into a checkout of an older release tag to write that release's fixtures, so it must only
// use API that existed in 0.6.0 (and FixtureShards.cs / FixtureConfigs.cs next to it).
namespace Saesentsessis.Persistence.Tests.Fixtures
{
	/// <summary>
	/// Writes this release's save fixtures: every <see cref="FixtureConfigs"/> pipeline saves
	/// <see cref="FixtureContent"/>, and every key it stored lands in
	/// <c>Fixtures~/&lt;package version&gt;/&lt;config&gt;/&lt;key&gt;.bin</c> next to this file. Run once per
	/// release, by name (it is <c>[Explicit]</c>, so CI never runs it), then commit the folder and
	/// declare the release in <c>SaveFixtureReleases.cs</c>.
	/// </summary>
	/// <remarks>
	/// Runs only with the environment variable <c>UDS_WRITE_FIXTURES=1</c>: a test filter that merely
	/// names this namespace selects explicit tests too, and must not write an unreleased version's
	/// fixtures. Refuses to touch a release folder that exists: released fixtures are frozen.
	/// <c>UDS_FIXTURE_OUT</c> redirects the output (used when writing an old release's fixtures from a
	/// checkout of its tag).
	/// </remarks>
	[Explicit("Writes the release's save fixtures into the source tree; run by hand once per release.")]
	public class SaveFixtureWriter
	{
		public const string FolderName = "Fixtures~";
		public const string FileExtension = ".bin";

		[UnityTest]
		public IEnumerator WriteReleaseFixtures() => AsyncTest.Run(async () =>
		{
			if (Environment.GetEnvironmentVariable("UDS_WRITE_FIXTURES") != "1")
				Assert.Ignore("Set UDS_WRITE_FIXTURES=1 to write this release's save fixtures.");

			var version = ReadPackageVersion();
			var root = Environment.GetEnvironmentVariable("UDS_FIXTURE_OUT");
			if (string.IsNullOrEmpty(root))
				root = Path.Combine(ThisDirectory(), FolderName);

			var releaseFolder = Path.Combine(root, version);
			if (Directory.Exists(releaseFolder))
				Assert.Fail($"{releaseFolder} exists. Released fixtures are frozen: delete it by hand only if it was never committed.");

			foreach (var config in FixtureConfigs.All)
			{
				if (FixtureConfigs.IsAvailable(config) == false)
					Assert.Fail($"Configuration {config} can't be written here (Newtonsoft missing?). Every release writes all of them.");

				var memory = new MemoryStorage();

				using (var manager = new SaveManager(FixtureConfigs.CreateSerializer(config),
					FixtureConfigs.CreateLayout(config, FixtureConfigs.CreateStorage(config, memory))))
				{
					await manager.SaveAsync(FixtureContent.Slot, FixtureContent.Create());
				}

				Assert.IsTrue(memory.Data.Count > 0, $"{config} stored nothing.");

				foreach (var entry in memory.Data)
				{
					var path = Path.Combine(releaseFolder, config, entry.Key + FileExtension);
					Directory.CreateDirectory(Path.GetDirectoryName(path));
					File.WriteAllBytes(path, entry.Value);
				}
			}

			UnityEngine.Debug.Log($"[SaveFixtureWriter] Wrote the {version} fixtures to {releaseFolder}.");
		});

		private static string ThisDirectory([CallerFilePath] string path = "")
		{
			return Path.GetDirectoryName(Path.GetFullPath(path));
		}

		private static string ReadPackageVersion()
		{
			for (var directory = new DirectoryInfo(ThisDirectory()); directory != null; directory = directory.Parent)
			{
				var manifest = Path.Combine(directory.FullName, "package.json");
				if (File.Exists(manifest) == false)
					continue;

				var match = Regex.Match(File.ReadAllText(manifest), "\"version\"\\s*:\\s*\"([^\"]+)\"");
				if (match.Success)
					return match.Groups[1].Value;
			}

			throw new InvalidOperationException("No package.json with a version above " + ThisDirectory());
		}
	}
}
#endif
