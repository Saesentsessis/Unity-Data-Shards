using System;
using System.IO.Compression;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
#if PERSISTENCE_HAS_NEWTONSOFT
using Saesentsessis.Persistence.Serialization.Newtonsoft;
#endif

// FROZEN, like FixtureShards.cs: a configuration's name and pipeline are part of every fixture
// written under that name. Add a configuration under a new name; never change an existing one.
namespace Saesentsessis.Persistence.Tests.Fixtures
{
	/// <summary>The pipelines every release's fixtures are written with, by folder name.</summary>
	public static class FixtureConfigs
	{
		public const string SingleNone = "sf-none";
		public const string SingleXor = "sf-xor";
		public const string SingleDeflate = "sf-deflate";
		public const string SingleAes = "sf-aes";
		public const string SingleDeflateAes = "sf-deflate-aes";
		public const string MultiNone = "mf-none";
		public const string MultiDeflateAes = "mf-deflate-aes";
		public const string SingleNewtonsoft = "sf-newtonsoft";

		public const uint XorPattern = 0xA5C3_5A3Cu;

		/// <summary>Every configuration a release writes. The Newtonsoft one needs Newtonsoft installed.</summary>
		public static readonly string[] All =
		{
			SingleNone, SingleXor, SingleDeflate, SingleAes, SingleDeflateAes, MultiNone, MultiDeflateAes, SingleNewtonsoft,
		};

		/// <summary>A fixed test key: the fixtures are test data, not secrets.</summary>
		public static byte[] AesKey()
		{
			var key = new byte[32];
			for (var i = 0; i < key.Length; i++)
				key[i] = (byte)(i * 7 + 3);

			return key;
		}

		public static bool IsAvailable(string config)
		{
#if PERSISTENCE_HAS_NEWTONSOFT
			return Array.IndexOf(All, config) >= 0;
#else
			return config != SingleNewtonsoft && Array.IndexOf(All, config) >= 0;
#endif
		}

		public static bool IsMultiFile(string config) => config.StartsWith("mf-", StringComparison.Ordinal);

		/// <summary>The storage the layout talks to: <paramref name="inner"/> wrapped in the config's transforms.</summary>
		public static IStorage CreateStorage(string config, IStorage inner)
		{
			return config switch
			{
				SingleNone or MultiNone or SingleNewtonsoft => inner,
				SingleXor => new TransformStorage(inner, new XorTransform(XorPattern)),
				SingleDeflate => new TransformStorage(inner, new DeflateTransform(CompressionLevel.Optimal)),
				SingleAes => new TransformStorage(inner, new AesCbcHmacTransform(AesKey())),
				SingleDeflateAes or MultiDeflateAes => new TransformStorage(inner,
					new DeflateTransform(CompressionLevel.Optimal), new AesCbcHmacTransform(AesKey())),
				_ => throw new ArgumentException($"Unknown fixture configuration '{config}'.", nameof(config)),
			};
		}

		public static ISaveLayout CreateLayout(string config, IStorage storage)
		{
			return IsMultiFile(config) ? new MultiFileSaveLayout(storage) : new SingleFileSaveLayout(storage);
		}

		public static ISerializer CreateSerializer(string config)
		{
#if PERSISTENCE_HAS_NEWTONSOFT
			if (config == SingleNewtonsoft)
				return new NewtonsoftJsonSerializer();
#endif
			if (config == SingleNewtonsoft)
				throw new NotSupportedException("The Newtonsoft fixture needs com.unity.nuget.newtonsoft-json installed.");

			return new UnityJsonSerializer();
		}
	}
}
