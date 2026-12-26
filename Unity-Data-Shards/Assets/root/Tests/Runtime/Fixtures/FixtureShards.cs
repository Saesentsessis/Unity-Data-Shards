using System;
using System.Collections.Generic;
using Saesentsessis.Persistence.Core;
using UnityEngine;

// FROZEN. Every released save fixture was written with these exact types, field names, schema
// versions and values (SaveFixtureWriter, run once per release). Editing any of them breaks the
// fixture tests of every earlier release: put a new shape in a new type instead.
//
// This file is also copied into a checkout of an older release tag to write that release's
// fixtures, so it must only use API that existed in 0.6.0.
namespace Saesentsessis.Persistence.Tests.Fixtures
{
	public enum FixtureKind
	{
		None = 0,
		First = 1,
		Last = 7,
	}

	[Serializable]
	public struct FixtureVector
	{
		[SerializeField] private float x;
		[SerializeField] private float y;
		[SerializeField] private float z;

		public FixtureVector(float x, float y, float z)
		{
			this.x = x;
			this.y = y;
			this.z = z;
		}

		public float X => x;
		public float Y => y;
		public float Z => z;
	}

	/// <summary>Plain data: numbers of every width, text outside ASCII, a list, structs and an enum.</summary>
	[Serializable]
	[ShardSchema(1)]
	public sealed class FixturePlainShard : IDataShard
	{
		[SerializeField] private SerializableGuid id;
		[SerializeField] private int count;
		[SerializeField] private long total;
		[SerializeField] private float ratio;
		[SerializeField] private double precise;
		[SerializeField] private bool enabled;
		[SerializeField] private string title;
		[SerializeField] private List<int> values;
		[SerializeField] private FixtureVector position;
		[SerializeField] private FixtureVector[] path;
		[SerializeField] private FixtureKind kind;

		public FixturePlainShard() { }

		public FixturePlainShard(Guid guid, int count, long total, float ratio, double precise, bool enabled, string title,
			List<int> values, FixtureVector position, FixtureVector[] path, FixtureKind kind)
		{
			id = guid;
			this.count = count;
			this.total = total;
			this.ratio = ratio;
			this.precise = precise;
			this.enabled = enabled;
			this.title = title;
			this.values = values;
			this.position = position;
			this.path = path;
			this.kind = kind;
		}

		public SerializableGuid Identifier => id;
		public int Count => count;
		public long Total => total;
		public float Ratio => ratio;
		public double Precise => precise;
		public bool Enabled => enabled;
		public string Title => title;
		public List<int> Values => values;
		public FixtureVector Position => position;
		public FixtureVector[] Path => path;
		public FixtureKind Kind => kind;
	}

	/// <summary>Identity references to the other shards of the save.</summary>
	[Serializable]
	[ShardSchema(1)]
	public sealed class FixtureReferenceShard : IDataShard
	{
		[SerializeField] private SerializableGuid id;
		[SerializeField] private SerializableGuid target;
		[SerializeField] private List<SerializableGuid> targets;

		public FixtureReferenceShard() { }

		public FixtureReferenceShard(Guid guid, Guid target, List<SerializableGuid> targets)
		{
			id = guid;
			this.target = target;
			this.targets = targets;
		}

		public SerializableGuid Identifier => id;
		public SerializableGuid Target => target;
		public List<SerializableGuid> Targets => targets;
	}

	/// <summary>
	/// Written at schema 1 by every release; loading it runs <c>FixtureLegacyToMigrated</c>, which turns
	/// it into a <see cref="FixtureMigratedShard"/> and renames <c>score</c> to <c>points</c>. Kept so
	/// later releases can still write a schema-1 blob.
	/// </summary>
	[Serializable]
	[ShardSchema(1)]
	public sealed class FixtureLegacyShard : IDataShard
	{
		[SerializeField] private SerializableGuid id;
		[SerializeField] private int score;
		[SerializeField] private string name;

		public FixtureLegacyShard() { }

		public FixtureLegacyShard(Guid guid, int score, string name)
		{
			id = guid;
			this.score = score;
			this.name = name;
		}

		public SerializableGuid Identifier => id;
		public int Score => score;
		public string Name => name;
	}

	/// <summary>What <see cref="FixtureLegacyShard"/> becomes on load.</summary>
	[Serializable]
	[ShardSchema(2)]
	public sealed class FixtureMigratedShard : IDataShard
	{
		[SerializeField] private SerializableGuid id;
		[SerializeField] private int points;
		[SerializeField] private string name;

		public FixtureMigratedShard() { }

		public SerializableGuid Identifier => id;
		public int Points => points;
		public string Name => name;
	}

	/// <summary>The one save every fixture holds, and the values a load must give back.</summary>
	public static class FixtureContent
	{
		public const string Slot = "fixture";

		public static readonly Guid PlainId = new("6c1f5a4e-0d2b-4c37-9a51-3e8b2f7d9001");
		public static readonly Guid ReferenceId = new("6c1f5a4e-0d2b-4c37-9a51-3e8b2f7d9002");
		public static readonly Guid LegacyId = new("6c1f5a4e-0d2b-4c37-9a51-3e8b2f7d9003");

		public const int Count = -42;
		public const long Total = 1_234_567_890_123L;
		public const float Ratio = 1024.125f;
		public const double Precise = -3.25;
		public const string Title = "Сохранение ✓ 💾 \"quoted\" \\ end";
		public const int Score = 9001;
		public const string LegacyName = "legacy-λ";

		public static readonly int[] Values = { 0, -1, int.MaxValue, int.MinValue, 7 };
		public static readonly FixtureVector Position = new(1.5f, -2.25f, 0f);

		public static readonly FixtureVector[] Path =
		{
			new(0f, 0f, 0f),
			new(10.5f, 0.25f, -8f),
		};

		public static List<IDataShard> Create()
		{
			return new List<IDataShard>
			{
				new FixturePlainShard(PlainId, Count, Total, Ratio, Precise, true, Title, new List<int>(Values), Position,
					(FixtureVector[])Path.Clone(), FixtureKind.Last),
				new FixtureReferenceShard(ReferenceId, PlainId,
					new List<SerializableGuid> { PlainId, LegacyId, PlainId }),
				new FixtureLegacyShard(LegacyId, Score, LegacyName),
			};
		}
	}
}
