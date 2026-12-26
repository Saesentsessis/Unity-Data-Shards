using System;

namespace Saesentsessis.Persistence.Samples.Demo
{
	/// <summary>Some of one item in the <see cref="InventoryShard"/>.</summary>
	[Serializable]
	public struct ItemStack
	{
		public string name;
		public int count;

		public ItemStack(string name, int count)
		{
			this.name = name;
			this.count = count;
		}
	}
}
