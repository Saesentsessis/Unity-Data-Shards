using System;
using System.Text;
using Saesentsessis.Persistence.Core;
using UnityEngine;

namespace Saesentsessis.Persistence.Tests.Benchmarks
{
	/// <summary>
	/// Plain game state: a quarter of its size in numbers, the rest in text, varied enough to compress like a save does.
	/// </summary>
	[Serializable, ShardSchema(1)]
	public sealed class BenchmarkShard : IDataShard
	{
		private static readonly string[] _words =
		{
			"sword", "of", "the", "north", "gate", "quest", "accepted", "iron", "ore", "x12", "healing", "potion", "village",
			"elder", "met", "wolf", "pelt", "cave", "entrance", "unlocked", "lantern", "oil", "bridge", "repaired", "merchant",
			"reputation", "friendly", "level", "chest", "opened", "secret", "door",
		};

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

			text = CreateText(index, size * 3 / 4 - 70);
		}

		public SerializableGuid Identifier => id;

		public bool IsDirty => _isDirty;

		public void ClearDirty() => _isDirty = false;

		public void MarkDirty() => _isDirty = true;

		private static string CreateText(int index, int length)
		{
			var builder = new StringBuilder(length + 16);
			var state = (uint)index + 1;

			while (builder.Length < length)
			{
				state = state * 1664525 + 1013904223;
				builder.Append(_words[state >> 27]).Append(' ');
			}

			return builder.ToString(0, length);
		}
	}
}
