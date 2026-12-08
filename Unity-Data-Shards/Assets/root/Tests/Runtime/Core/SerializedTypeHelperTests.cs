using System;
using System.Collections;
using System.Collections.Generic;
using System.Security;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Not a shard. Its full name is exactly as long as <see cref="TestShard"/>'s, so a save can be
	/// doctored to name it without moving a single byte.
	/// </summary>
	[Serializable]
	public class Imitation
	{
		public static int Constructed;

		public int value;

		public Imitation() => Constructed++;
	}

	/// <summary>
	/// The stored type name comes from the save file, so it is attacker-controlled. These pin the
	/// gate that keeps it from instantiating anything that is not a shard.
	/// </summary>
	public class SerializedTypeHelperTests
	{
		private const string Slot = "type-slot";

		private static string AssemblyNameOf(Type type) => type.Assembly.GetName().Name;

		[Test]
		public void Describe_ReportsNameAssemblyAndSchemaVersion()
		{
			var described = SerializedTypeHelper.Describe(typeof(ModernShard));

			Assert.AreEqual(typeof(ModernShard).FullName, described.TypeName);
			Assert.AreEqual(AssemblyNameOf(typeof(ModernShard)), described.AssemblyName);
			Assert.AreEqual(2, described.SchemaVersion, "ModernShard is declared [ShardSchema(2)].");
		}

		[Test]
		public void Resolve_DescribedShardType_RoundTrips()
		{
			var described = SerializedTypeHelper.Describe(typeof(TestShard));

			Assert.AreEqual(typeof(TestShard), SerializedTypeHelper.Resolve(described));
			Assert.AreEqual(typeof(TestShard), SerializedTypeHelper.Resolve(described), "The cached path must agree.");
		}

		[Test]
		public void Resolve_IgnoresTheStoredSchemaVersion()
		{
			// An older save names the same type with an older version; it is still that type.
			var older = new SerializedType(typeof(ModernShard).FullName, AssemblyNameOf(typeof(ModernShard)), 1);

			Assert.AreEqual(typeof(ModernShard), SerializedTypeHelper.Resolve(older));
		}

		[Test]
		public void Resolve_TypeThatIsNotAShard_IsRefused()
		{
			var hostile = new SerializedType(typeof(Imitation).FullName, AssemblyNameOf(typeof(Imitation)), 0);

			var exception = Assert.Throws<SecurityException>(() => SerializedTypeHelper.Resolve(hostile));

			StringAssert.Contains(nameof(Imitation), exception.Message);
		}

		[Test]
		public void Resolve_FrameworkType_IsRefused()
		{
			var hostile = new SerializedType(typeof(StringBuilder).FullName, AssemblyNameOf(typeof(StringBuilder)), 0);

			Assert.Throws<SecurityException>(() => SerializedTypeHelper.Resolve(hostile));
		}

		[Test]
		public void Resolve_RefusedType_IsRefusedEveryTime()
		{
			var hostile = new SerializedType(typeof(Imitation).FullName, AssemblyNameOf(typeof(Imitation)), 0);

			Assert.Throws<SecurityException>(() => SerializedTypeHelper.Resolve(hostile));
			Assert.Throws<SecurityException>(() => SerializedTypeHelper.Resolve(hostile),
				"A refusal must never be cached as a resolution.");
		}

		[Test]
		public void Resolve_UnknownType_Throws()
		{
			var missing = new SerializedType("Saesentsessis.Persistence.Tests.DoesNotExist",
				AssemblyNameOf(typeof(TestShard)), 1);

			Assert.Throws<InvalidOperationException>(() => SerializedTypeHelper.Resolve(missing));
		}

		[UnityTest]
		public IEnumerator Load_SaveDoctoredToNameANonShardType_IsRefusedBeforeInstantiation() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));

			await manager.SaveAsync(Slot, new List<IDataShard> { new TestShard(Guid.NewGuid(), 5) });

			// Rewrite the type table in place, then re-seal the file: the checksum is unkeyed, so
			// anyone who can edit a save can do the same. The type gate is the only defence left.
			var file = storage.Data[Slot];
			var original = Encoding.UTF8.GetBytes(typeof(TestShard).FullName);
			var replacement = Encoding.UTF8.GetBytes(typeof(Imitation).FullName);
			Assert.AreEqual(original.Length, replacement.Length, "The doctored name must not move any byte.");

			var at = IndexOf(file, original);
			Assert.GreaterOrEqual(at, 0, "The stored type name was not found in the save.");

			Array.Copy(replacement, 0, file, at, replacement.Length);
			EnvelopeCodec.PatchChecksum(file);

			var constructedBefore = Imitation.Constructed;
			var refused = false;

			try { await manager.LoadAsync(Slot); }
			catch (SecurityException) { refused = true; }

			Assert.IsTrue(refused, "A save naming a type that is not a shard must be refused.");
			Assert.AreEqual(constructedBefore, Imitation.Constructed, "The named type must never be instantiated.");
		});

		private static int IndexOf(byte[] haystack, byte[] needle)
		{
			for (var i = 0; i <= haystack.Length - needle.Length; i++)
			{
				var match = true;

				for (var j = 0; j < needle.Length && match; j++)
					match = haystack[i + j] == needle[j];

				if (match)
					return i;
			}

			return -1;
		}
	}
}
