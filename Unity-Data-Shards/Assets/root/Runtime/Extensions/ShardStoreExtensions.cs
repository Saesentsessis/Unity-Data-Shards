using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
#if PERSISTENCE_HAS_UNITASK
using LoadResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.LoadResult>;
using ShardStoreTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.ShardStore>;
#else
using LoadResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.LoadResult>;
using ShardStoreTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.ShardStore>;
#endif

namespace Saesentsessis.Persistence
{
	public static class ShardStoreExtensions
	{
		/// <summary>
		/// Wraps a flat shard list in a queryable <see cref="ShardStore"/>. If the list
		/// already is a ShardStore it is returned as-is, so this is safe to call on a
		/// SaveManager load result without a redundant copy.
		/// </summary>
		public static ShardStore AsShardStore(this IReadOnlyList<IDataShard> self)
			=> self as ShardStore ?? new ShardStore(self);

		/// <summary>
		/// Loads a slot and returns the shards as a queryable <see cref="ShardStore"/>
		/// instead of a bare list. Convenience over <c>LoadAsync(...).AsShardStore()</c>.
		/// </summary>
		/// <remarks>
		/// Unlike wrapping the list yourself, the manager then knows the store holds the slot's save, so
		/// the first save of it writes only dirty shards instead of all of them.
		/// </remarks>
		public static async ShardStoreTask LoadAsStoreAsync(this SaveManager manager, string slot, CancellationToken cancellation = default)
		{
			var shards = await manager.LoadAsync(slot, cancellation);
			var store = shards.AsShardStore();

			manager.TransferOrigin(slot, shards, store);
			return store;
		}

		/// <summary>
		/// <see cref="SaveManager.TryLoadAsync"/> with <see cref="LoadResult.Shards"/> already a
		/// <see cref="ShardStore"/> when the save was loaded: <see cref="AsShardStore"/> returns it as it is.
		/// </summary>
		/// <remarks>As with <see cref="LoadAsStoreAsync"/>, the first save of the store writes only dirty shards.</remarks>
		public static async LoadResultTask TryLoadAsStoreAsync(this SaveManager manager, string slot,
			CancellationToken cancellation = default)
		{
			LoadResult result = await manager.TryLoadAsync(slot, cancellation);

			if (result.IsLoaded == false)
				return result;

			ShardStore store = result.Shards.AsShardStore();

			manager.TransferOrigin(slot, result.Shards, store);
			return result.WithShards(store);
		}
	}
}
