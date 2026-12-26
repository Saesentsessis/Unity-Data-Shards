using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using Saesentsessis.Persistence.Core;

namespace Saesentsessis.Persistence
{
	/// <summary>What <see cref="SaveManager.TryLoadAsync"/> loaded, or why it couldn't.</summary>
	public readonly struct LoadResult
	{
		private readonly IReadOnlyList<IDataShard> _shards;

		internal LoadResult(IReadOnlyList<IDataShard> shards, bool wasMigrated, bool recoveredFromCrash)
		{
			_shards = shards;
			Exception = null;
			Status = LoadStatus.Loaded;
			WasMigrated = wasMigrated;
			RecoveredFromCrash = recoveredFromCrash;
		}

		private LoadResult(LoadStatus status, Exception exception)
		{
			_shards = null;
			Exception = exception;
			Status = status;
			WasMigrated = false;
			RecoveredFromCrash = false;
		}

		/// <summary>How the load ended.</summary>
		public LoadStatus Status { get; }

		/// <summary>Whether <see cref="Shards"/> holds the save.</summary>
		public bool IsLoaded => Status == LoadStatus.Loaded;

		/// <summary>The loaded shards, in the order they were saved; empty unless <see cref="IsLoaded"/>.</summary>
		public IReadOnlyList<IDataShard> Shards => _shards ?? Array.Empty<IDataShard>();

		/// <summary>What <see cref="SaveManager.LoadAsync"/> would have thrown; null when loaded.</summary>
		public Exception Exception { get; }

		/// <summary>
		/// Whether any shard went through a migration. The save on storage is still the old one until the next save.
		/// </summary>
		public bool WasMigrated { get; }

		/// <summary>
		/// Whether this is the save before the last one, because a crash interrupted the last one
		/// (<see cref="StorageReadResult.RecoveredFromCrash"/>).
		/// </summary>
		public bool RecoveredFromCrash { get; }

		/// <summary>Throws <see cref="Exception"/> with its original stack trace, unless the save was loaded.</summary>
		public void ThrowIfFailed()
		{
			if (Exception != null)
				ExceptionDispatchInfo.Capture(Exception).Throw();
		}

		/// <summary>This result with <paramref name="shards"/>, the same shards in another list.</summary>
		internal LoadResult WithShards(IReadOnlyList<IDataShard> shards)
			=> new(shards, WasMigrated, RecoveredFromCrash);

		/// <summary>
		/// A load that ended with <paramref name="exception"/>. <paramref name="otherwise"/> is the status of an
		/// exception that doesn't say what happened by itself: it depends on the step that threw it.
		/// </summary>
		internal static LoadResult FromException(Exception exception, LoadStatus otherwise)
			=> new(exception switch
			{
				SaveNotFoundException => LoadStatus.NotFound,
				SaveCorruptedException { Reason: SaveCorruptedExceptionReason.UnsupportedVersion }
					=> LoadStatus.UnsupportedVersion,
				SaveCorruptedException => LoadStatus.Corrupted,
				_ => otherwise,
			}, exception);
	}
}
