using System;
using Saesentsessis.Persistence.Core;
using UnityEngine;

namespace Saesentsessis.Persistence.Samples.Demo
{
	/// <summary>
	/// The hero's level and gold. There is one hero per save, so the id is a constant and isn't stored.
	/// </summary>
	/// <remarks>
	/// Every change goes through a method that marks the shard dirty: a layout that writes changed shards only
	/// (<c>MultiFileSaveLayout</c>) skips the ones that aren't.
	/// </remarks>
	[Serializable]
	[ShardSchema(1)]
	public sealed class HeroShard : IDataShard
	{
		public static readonly SerializableGuid Id = SerializableGuidExtensions.Compute("demo/hero");

		[SerializeField] private int level = 1;
		[SerializeField] private int gold;

		[NonSerialized] private bool _isDirty = true;

		public int Level => level;

		public int Gold => gold;

		public int NextLevelCost => level * 50;

		public SerializableGuid Identifier => Id;

		public bool IsDirty => _isDirty;

		public void Earn(int amount)
		{
			gold += amount;
			_isDirty = true;
		}

		public bool TrySpend(int amount)
		{
			if (gold < amount)
				return false;

			gold -= amount;
			_isDirty = true;
			return true;
		}

		public bool TryLevelUp()
		{
			if (TrySpend(NextLevelCost) == false)
				return false;

			level++;
			return true;
		}

		public void ClearDirty() => _isDirty = false;
	}
}
