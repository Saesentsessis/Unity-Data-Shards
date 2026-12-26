using System;
using System.Collections.Generic;
using Saesentsessis.Persistence.Core;
using UnityEngine;

namespace Saesentsessis.Persistence.Samples.Demo
{
	/// <summary>What the hero carries: a list of structs inside one shard.</summary>
	[Serializable]
	[ShardSchema(1)]
	public sealed class InventoryShard : IDataShard
	{
		public static readonly SerializableGuid Id = SerializableGuidExtensions.Compute("demo/inventory");

		[SerializeField] private List<ItemStack> items = new();

		[NonSerialized] private bool _isDirty = true;

		public IReadOnlyList<ItemStack> Items => items;

		/// <summary>How many items there are, counting every one of a stack.</summary>
		public int TotalCount
		{
			get
			{
				var total = 0;

				foreach (ItemStack stack in items)
					total += stack.count;

				return total;
			}
		}

		public SerializableGuid Identifier => Id;

		public bool IsDirty => _isDirty;

		public void Add(string name, int count = 1)
		{
			_isDirty = true;

			for (var i = 0; i < items.Count; i++)
			{
				if (items[i].name != name)
					continue;

				items[i] = new ItemStack(name, items[i].count + count);
				return;
			}

			items.Add(new ItemStack(name, count));
		}

		public void ClearDirty() => _isDirty = false;
	}
}
