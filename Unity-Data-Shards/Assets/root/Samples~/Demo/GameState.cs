using Saesentsessis.Persistence.Core;

namespace Saesentsessis.Persistence.Samples.Demo
{
	/// <summary>
	/// The running game's data as typed properties over the <see cref="ShardStore"/> that is saved and loaded.
	/// </summary>
	/// <remarks>
	/// A shard the store doesn't have is added with its default values. That covers a new game (an empty store) and
	/// a save made before the shard existed, so adding a shard to the game needs no migration.
	/// </remarks>
	public sealed class GameState
	{
		public GameState(ShardStore store = null)
		{
			Store = store ?? new ShardStore();
			Hero = GetOrAdd<HeroShard>(HeroShard.Id);
			Inventory = GetOrAdd<InventoryShard>(InventoryShard.Id);
		}

		public ShardStore Store { get; }

		public HeroShard Hero { get; }

		public InventoryShard Inventory { get; }

		private T GetOrAdd<T>(SerializableGuid id) where T : class, IDataShard, new()
		{
			if (Store.TryGet(id, out T shard))
				return shard;

			shard = new T();
			Store.Add(shard);
			return shard;
		}
	}
}
