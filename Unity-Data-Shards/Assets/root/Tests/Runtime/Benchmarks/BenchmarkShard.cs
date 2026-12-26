using System;
using Saesentsessis.Persistence.Core;
using UnityEngine;

namespace Saesentsessis.Persistence.Tests.Benchmarks
{
	/// <summary>Plain game state: a quarter of its size in numbers, the rest in text.</summary>
	[Serializable, ShardSchema(1)]
	public sealed class BenchmarkShard : IDataShard
	{
		[SerializeField] public SerializableGuid id;
		[SerializeField] public int[] numbers;
		[SerializeField] public string text;

		[NonSerialized] private bool _isDirty = true;

		public BenchmarkShard()
		{
		}

		/// <summary>About <paramref name="size"/> bytes as JSON.</summary>
		public BenchmarkShard(int index, int size)
		{
			id = new SerializableGuid(0x5AD0, (ulong)index + 1);
			numbers = new int[size / 28];

			for (var i = 0; i < numbers.Length; i++)
				numbers[i] = 100_000 + (index * 7919 + i * 104_729) % 900_000;

			text = new string((char)('a' + index % 26), size * 3 / 4 - 70);
		}

		public SerializableGuid Identifier => id;

		public bool IsDirty => _isDirty;

		public void ClearDirty() => _isDirty = false;

		public void MarkDirty() => _isDirty = true;
	}
}
