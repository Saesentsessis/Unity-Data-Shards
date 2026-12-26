using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests.Fixtures
{
	/// <summary>
	/// Loads the saves every released version wrote (<see cref="SaveFixtureData"/>, generated from
	/// <c>Fixtures~</c>) with the current code. A failure here means a change broke existing players' saves.
	/// </summary>
	public class SaveFixtureTests
	{
		/// <summary>"release config" for every pipeline this installation can run.</summary>
		public static IEnumerable<string> Cases()
		{
			return SaveFixtureData.Entries
				.Select(e => SaveFixtureData.ReleaseOf(e) + " " + SaveFixtureData.ConfigOf(e))
				.Distinct()
				.Where(c => FixtureConfigs.IsAvailable(c.Substring(c.IndexOf(' ') + 1)))
				.OrderBy(c => c, StringComparer.Ordinal);
		}

		[Test]
		public void EveryRelease_HoldsEveryConfiguration()
		{
			var releases = SaveFixtureData.Releases;

			CollectionAssert.IsNotEmpty(releases, "No fixtures were generated: is SaveFixtureGenerator.dll loaded?");
			CollectionAssert.Contains(releases, "0.6.0");

			for (var release = 0; release < releases.Length; release++)
			{
				var index = release;
				var configs = SaveFixtureData.Entries.Where(e => e.Release == index).Select(e => SaveFixtureData.ConfigOf(e)).Distinct();
				CollectionAssert.AreEquivalent(FixtureConfigs.All, configs, $"Release {releases[release]}");
			}
		}

		[UnityTest]
		public IEnumerator Load_GivesBackEveryValue([ValueSource(nameof(Cases))] string fixture) => AsyncTest.Run(async () =>
		{
			var (release, config) = Split(fixture);
			var memory = Restore(release, config);

			using var manager = CreateManager(config, memory);
			var loaded = (await manager.LoadAsync(FixtureContent.Slot)).AsShardStore();

			AssertContent(loaded, $"{release} {config}");
		});

		[UnityTest]
		public IEnumerator Header_ReadsWithoutTheLayout([ValueSource(nameof(Cases))] string fixture) => AsyncTest.Run(async () =>
		{
			var (release, config) = Split(fixture);
			var memory = Restore(release, config);

			var storage = FixtureConfigs.CreateStorage(config, memory);
			try
			{
				var browser = new SaveSlotBrowser(storage, (ISlotKeyMapper)FixtureConfigs.CreateLayout(config, storage));
				var header = await browser.ReadHeaderAsync(FixtureContent.Slot);

				Assert.AreEqual(SaveSlotStatus.Ok, header.Status, fixture);
				Assert.AreEqual(3, header.TypeCount, fixture);
				Assert.AreEqual(3, header.RecordCount, fixture);
				Assert.Greater(header.TimestampUtc, 0L, fixture);
			}
			finally
			{
				(storage as IDisposable)?.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator SavedAgainByThisVersion_StillLoads([ValueSource(nameof(Cases))] string fixture) => AsyncTest.Run(async () =>
		{
			var (release, config) = Split(fixture);
			var memory = Restore(release, config);

			using (var manager = CreateManager(config, memory))
			{
				var loaded = (await manager.LoadAsync(FixtureContent.Slot)).AsShardStore();
				await manager.SaveAsync(FixtureContent.Slot, loaded);
			}

			using (var fresh = CreateManager(config, memory))
			{
				var reloaded = (await fresh.LoadAsync(FixtureContent.Slot)).AsShardStore();
				AssertContent(reloaded, $"{fixture}, saved again");
			}

			if (FixtureConfigs.IsMultiFile(config))
			{
				// The envelope plus one file per shard: the old release's files were replaced, none left behind.
				var slotKeys = memory.Data.Keys.Where(k => k == FixtureContent.Slot || k.StartsWith(FixtureContent.Slot + "/", StringComparison.Ordinal));
				Assert.AreEqual(4, slotKeys.Count(), $"{fixture}: {string.Join(", ", memory.Data.Keys)}");
			}
		});

		private static (string release, string config) Split(string fixture)
		{
			var space = fixture.IndexOf(' ');
			return (fixture.Substring(0, space), fixture.Substring(space + 1));
		}

		private static MemoryStorage Restore(string release, string config)
		{
			var memory = new MemoryStorage();
			foreach (var entry in SaveFixtureData.Entries)
			{
				if (SaveFixtureData.ReleaseOf(entry) == release && SaveFixtureData.ConfigOf(entry) == config)
					memory.Data[entry.Key] = SaveFixtureData.Bytes(entry).ToArray();
			}

			Assert.IsTrue(memory.Data.ContainsKey(FixtureContent.Slot), $"{release} {config} has no '{FixtureContent.Slot}' key.");
			return memory;
		}

		private static SaveManager CreateManager(string config, MemoryStorage memory)
		{
			var migrations = new MigrationRegistry();
			migrations.Register(new FixtureLegacyToMigrated());

			return new SaveManager(FixtureConfigs.CreateSerializer(config),
				FixtureConfigs.CreateLayout(config, FixtureConfigs.CreateStorage(config, memory)), migrations);
		}

		private static void AssertContent(ShardStore loaded, string context)
		{
			Assert.AreEqual(3, loaded.Count, context);

			Assert.IsTrue(loaded.TryGet<FixturePlainShard>(FixtureContent.PlainId, out var plain), $"{context}: plain shard");
			Assert.AreEqual(FixtureContent.Count, plain.Count, context);
			Assert.AreEqual(FixtureContent.Total, plain.Total, context);
			Assert.AreEqual(FixtureContent.Ratio, plain.Ratio, context);
			Assert.AreEqual(FixtureContent.Precise, plain.Precise, context);
			Assert.IsTrue(plain.Enabled, context);
			Assert.AreEqual(FixtureContent.Title, plain.Title, context);
			CollectionAssert.AreEqual(FixtureContent.Values, plain.Values, context);
			AssertVector(FixtureContent.Position, plain.Position, context);
			Assert.AreEqual(FixtureContent.Path.Length, plain.Path.Length, context);
			for (var i = 0; i < FixtureContent.Path.Length; i++)
				AssertVector(FixtureContent.Path[i], plain.Path[i], context);
			Assert.AreEqual(FixtureKind.Last, plain.Kind, context);

			Assert.IsTrue(loaded.TryGet<FixtureReferenceShard>(FixtureContent.ReferenceId, out var reference), $"{context}: reference shard");
			Assert.AreEqual((SerializableGuid)FixtureContent.PlainId, reference.Target, context);
			CollectionAssert.AreEqual(new SerializableGuid[] { FixtureContent.PlainId, FixtureContent.LegacyId, FixtureContent.PlainId },
				reference.Targets, context);

			Assert.IsTrue(loaded.TryGet<FixtureMigratedShard>(FixtureContent.LegacyId, out var migrated), $"{context}: migrated shard");
			Assert.AreEqual(FixtureContent.Score, migrated.Points, context);
			Assert.AreEqual(FixtureContent.LegacyName, migrated.Name, context);
		}

		private static void AssertVector(FixtureVector expected, FixtureVector actual, string context)
		{
			Assert.AreEqual(expected.X, actual.X, context);
			Assert.AreEqual(expected.Y, actual.Y, context);
			Assert.AreEqual(expected.Z, actual.Z, context);
		}

		/// <summary>The fixtures' schema 1 → 2 step: a raw rename of the JSON field <c>score</c> to <c>points</c>.</summary>
		private sealed class FixtureLegacyToMigrated : IShardMigration
		{
			public string FromTypeName => typeof(FixtureLegacyShard).FullName;
			public int FromVersion => 1;
			public Type ToType => typeof(FixtureMigratedShard);
			public int ToVersion => 2;

			public void Migrate(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				var json = Encoding.UTF8.GetString(src).Replace("\"score\"", "\"points\"");
				dst.Write(Encoding.UTF8.GetBytes(json));
			}
		}
	}
}
