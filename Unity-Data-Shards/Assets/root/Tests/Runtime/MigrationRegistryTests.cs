using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The registry on its own: what it accepts at registration and how it walks a chain. The
	/// end-to-end load path is covered in <c>SaveSystemTests</c>.
	/// </summary>
	public class MigrationRegistryTests
	{
		private static readonly string Legacy = typeof(LegacyShard).FullName;
		private static readonly string Modern = typeof(ModernShard).FullName;

		/// <summary>One edit of the stored JSON, between any two schema states.</summary>
		private sealed class StepMigration : IShardMigration
		{
			private readonly string _find;
			private readonly string _replace;

			public StepMigration(string fromTypeName, int fromVersion, Type toType, int toVersion,
				string find = "", string replace = "")
			{
				FromTypeName = fromTypeName;
				FromVersion = fromVersion;
				ToType = toType;
				ToVersion = toVersion;
				_find = find;
				_replace = replace;
			}

			public string FromTypeName { get; }
			public int FromVersion { get; }
			public Type ToType { get; }
			public int ToVersion { get; }
			public int Calls { get; private set; }

			public void Migrate(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
			{
				Calls++;

				var json = Encoding.UTF8.GetString(src);

				if (_find.Length > 0)
					json = json.Replace(_find, _replace);

				dst.Write(Encoding.UTF8.GetBytes(json));
			}
		}

		private sealed class ThrowingMigration : IShardMigration
		{
			public string FromTypeName => Modern;
			public int FromVersion => 1;
			public Type ToType => typeof(ModernShard);
			public int ToVersion => 2;

			public void Migrate(ReadOnlySpan<byte> src, IBufferWriter<byte> dst)
				=> throw new InvalidOperationException("migration boom");
		}

		private static byte[] LegacyJson(int value)
			=> Encoding.UTF8.GetBytes(JsonUtility.ToJson(new LegacyShard(Guid.NewGuid(), value)));

		// value -> value * 10 + 2, the rename, then points -> points * 10 + 1 in decimal digits: each
		// step leaves a mark the next one cannot produce, so order and count are both visible.
		private static StepMigration LegacyZeroToOne() => new(Legacy, 0, typeof(LegacyShard), 1, "\"value\":", "\"value\":2");
		private static StepMigration LegacyToModernOne() => new(Legacy, 1, typeof(ModernShard), 1, "\"value\"", "\"points\"");
		private static StepMigration ModernOneToTwo() => new(Modern, 1, typeof(ModernShard), 2, "\"points\":", "\"points\":1");

		private static int Points(ReadOnlySpan<byte> json)
			=> JsonUtility.FromJson<ModernShard>(Encoding.UTF8.GetString(json)).points;

		#region Registration

		[Test]
		public void Register_SecondMigrationFromTheSameState_Throws()
		{
			var registry = new MigrationRegistry();
			registry.Register(new LegacyToModernMigration());

			var exception = Assert.Throws<ArgumentException>(() => registry.Register(LegacyToModernOne()),
				"Two migrations out of one state would make the result depend on registration order.");
			StringAssert.Contains(Legacy, exception.Message);
		}

		[Test]
		public void Constructor_DuplicateSourceState_Throws()
		{
			var migrations = new IShardMigration[] { new LegacyToModernMigration(), LegacyToModernOne() };

			Assert.Throws<ArgumentException>(() => new MigrationRegistry(migrations));
		}

		[Test]
		public void Builder_DuplicateSourceState_ThrowsAtBuild()
		{
			var builder = new MigrationRegistryBuilder()
				.Add(new LegacyToModernMigration())
				.Add(LegacyToModernOne());

			Assert.Throws<ArgumentException>(() => builder.Build());
		}

		[Test]
		public void Register_SameTypeMigrationThatDoesNotAdvance_Throws([Values(1, 2)] int toVersion)
		{
			var registry = new MigrationRegistry();
			var stuck = new StepMigration(Modern, 2, typeof(ModernShard), toVersion);

			// A same-type step that stays or goes backwards can only loop.
			Assert.Throws<ArgumentException>(() => registry.Register(stuck));
			Assert.Throws<ArgumentException>(() => new MigrationRegistry(new IShardMigration[] { stuck }));
		}

		[Test]
		public void Register_CrossTypeMigrationToALowerVersion_IsAllowed()
		{
			var registry = new MigrationRegistry();

			// Versions belong to a type; a new type starts its own numbering.
			Assert.DoesNotThrow(() => registry.Register(new StepMigration(Legacy, 5, typeof(ModernShard), 2)));
		}

		[Test]
		public void Register_SameTypeAtDifferentVersions_IsAllowed()
		{
			var registry = new MigrationRegistry();

			registry.Register(LegacyZeroToOne());

			Assert.DoesNotThrow(() => registry.Register(LegacyToModernOne()));
		}

		[Test]
		public void HasMigration_MatchesTypeNameAndVersionTogether()
		{
			var registry = new MigrationRegistry();
			registry.Register(LegacyToModernOne());

			Assert.IsTrue(registry.HasMigration(Legacy, 1));
			Assert.IsFalse(registry.HasMigration(Legacy, 2), "A migration is keyed by the version it starts from.");
			Assert.IsFalse(registry.HasMigration(Modern, 1));
			Assert.IsFalse(registry.HasMigration(Legacy.ToUpperInvariant(), 1), "Type names compare ordinally.");
		}

		#endregion

		#region Chains

		[Test]
		public void MigrateToLatest_SingleStep_ReturnsTheMigratedBlobAndType()
		{
			var registry = new MigrationRegistry();
			registry.Register(ModernOneToTwo());

			var blob = Encoding.UTF8.GetBytes("{\"points\":7}");
			using var result = registry.MigrateToLatest(blob, Modern, 1, out var finalType);

			Assert.AreEqual(typeof(ModernShard), finalType);
			Assert.AreEqual(17, Points(result.WrittenSpan));
		}

		[Test]
		public void MigrateToLatest_TwoSteps_AppliesThemInOrder()
		{
			var registry = new MigrationRegistry();
			var rename = LegacyToModernOne();
			var bump = ModernOneToTwo();

			// Registered in reverse on purpose: the chain is defined by the states, not by the order.
			registry.Register(bump);
			registry.Register(rename);

			using var result = registry.MigrateToLatest(LegacyJson(7), Legacy, 1, out var finalType);

			Assert.AreEqual(typeof(ModernShard), finalType);
			Assert.AreEqual(17, Points(result.WrittenSpan));
			Assert.AreEqual(1, rename.Calls);
			Assert.AreEqual(1, bump.Calls);
		}

		[Test]
		public void MigrateToLatest_ThreeSteps_SurvivesTheBufferPingPong()
		{
			var registry = new MigrationRegistry(new IShardMigration[]
			{
				LegacyZeroToOne(), LegacyToModernOne(), ModernOneToTwo()
			});

			// Steps alternate between two pooled buffers; with three, the last one reads the
			// buffer the first one wrote, which is where a swap mistake would show.
			using var result = registry.MigrateToLatest(LegacyJson(7), Legacy, 0, out var finalType);

			Assert.AreEqual(typeof(ModernShard), finalType);
			Assert.AreEqual(127, Points(result.WrittenSpan));
		}

		[Test]
		public void MigrateToLatest_StartingMidChain_SkipsEarlierSteps()
		{
			var first = LegacyZeroToOne();
			var registry = new MigrationRegistry(new IShardMigration[] { first, LegacyToModernOne(), ModernOneToTwo() });

			using var result = registry.MigrateToLatest(LegacyJson(7), Legacy, 1, out _);

			Assert.AreEqual(17, Points(result.WrittenSpan));
			Assert.AreEqual(0, first.Calls, "Data stored at v1 must not be run through the v0 step.");
		}

		[Test]
		public void MigrateToLatest_CalledTwice_GivesIndependentResults()
		{
			var registry = new MigrationRegistry();
			registry.Register(ModernOneToTwo());

			using var first = registry.MigrateToLatest(Encoding.UTF8.GetBytes("{\"points\":3}"), Modern, 1, out _);
			using var second = registry.MigrateToLatest(Encoding.UTF8.GetBytes("{\"points\":4}"), Modern, 1, out _);

			Assert.AreEqual(13, Points(first.WrittenSpan), "A later migration must not overwrite an earlier result.");
			Assert.AreEqual(14, Points(second.WrittenSpan));
		}

		[Test]
		public void MigrateToLatest_NoMigrationForTheState_Throws()
		{
			var registry = new MigrationRegistry();
			registry.Register(ModernOneToTwo());

			Assert.Throws<InvalidOperationException>(() => registry.MigrateToLatest(LegacyJson(1), Legacy, 1, out _));
		}

		[Test]
		public void MigrateToLatest_ChainPastTheCurrentSchema_Throws()
		{
			var registry = new MigrationRegistry();
			registry.Register(new StepMigration(Legacy, 1, typeof(ModernShard), 3, "\"value\"", "\"points\""));

			// ModernShard is declared [ShardSchema(2)]: a v3 blob is from a newer build.
			var exception = Assert.Throws<InvalidOperationException>(
				() => registry.MigrateToLatest(LegacyJson(1), Legacy, 1, out _));
			StringAssert.Contains("exceeds schema version", exception.Message);
		}

		[Test]
		public void MigrateToLatest_StepThrows_SurfacesTheFailure()
		{
			var registry = new MigrationRegistry();
			registry.Register(LegacyToModernOne());
			registry.Register(new ThrowingMigration());

			var exception = Assert.Throws<InvalidOperationException>(
				() => registry.MigrateToLatest(LegacyJson(1), Legacy, 1, out _));
			StringAssert.Contains("migration boom", exception.Message);
		}

		#endregion

		#region Typed migrations and the serializer

		[Test]
		public void TypedMigration_RegisteredBeforeTheSerializerIsBound_ConvertsOnceItIs()
		{
			var registry = new MigrationRegistry();
			registry.Register(new TypedLegacyToModern());
			registry.BindSerializer(new UnityJsonSerializer());

			using var result = registry.MigrateToLatest(LegacyJson(8), Legacy, 1, out var finalType);

			Assert.AreEqual(typeof(ModernShard), finalType);
			Assert.AreEqual(8, Points(result.WrittenSpan));
		}

		[Test]
		public void TypedMigration_RegisteredAfterTheSerializerIsBound_IsBoundImmediately()
		{
			var registry = new MigrationRegistry();
			registry.BindSerializer(new UnityJsonSerializer());

			registry.Register(new TypedLegacyToModern());

			using var result = registry.MigrateToLatest(LegacyJson(8), Legacy, 1, out _);

			Assert.AreEqual(8, Points(result.WrittenSpan), "A late registration must not be left without a serializer.");
		}

		[UnityTest]
		public IEnumerator TypedMigration_RegisteredAfterTheManagerWasBuilt_StillMigratesOnLoad() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			var id = Guid.NewGuid();

			using (var writer = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage)))
				await writer.SaveAsync("slot", new List<IDataShard> { new LegacyShard(id, 21) });

			var registry = new MigrationRegistry();
			using var reader = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage), registry);

			// The manager already handed its serializer to the registry; this arrives afterwards.
			registry.Register(new TypedLegacyToModern());

			var loaded = (await reader.LoadAsync("slot")).AsShardStore();

			Assert.IsTrue(loaded.TryGet<ModernShard>(id, out var shard), "The stored LegacyShard must load as a ModernShard.");
			Assert.AreEqual(21, shard.points);
		});

		#endregion
	}
}
