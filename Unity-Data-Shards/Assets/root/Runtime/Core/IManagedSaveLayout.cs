using System;
using System.Threading;
using Saesentsessis.Persistence.Layout;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using ManagedSaveLayoutTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.ManagedSaveLayoutResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using ManagedSaveLayoutTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.ManagedSaveLayoutResult>;
#endif

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Managed-memory counterpart of <see cref="ISaveLayout"/>. Identical arena +
	/// ranges model, backed by GC-tracked (pooled) buffers.
	/// </summary>
	public interface IManagedSaveLayout : IDisposable
	{
		/// <summary>
		/// If true, SaveManager must provide blobs for ALL shards on every save.
		/// If false, it passes the blobs of dirty shards, plus those of clean shards the layout does
		/// not report through <see cref="IIncrementalSaveLayout"/> (every shard when the layout does
		/// not implement that interface).
		/// </summary>
		/// <remarks>
		/// Returning false takes on the same obligation as
		/// <see cref="ISaveLayout.RequiresFullSnapshot"/>, and <see cref="IIncrementalSaveLayout"/>
		/// discharges it the same way.
		/// </remarks>
		bool RequiresFullSnapshot { get; }

		/// <summary>
		/// Writes the envelope and shard payload to storage. Does not take ownership
		/// of the buffers; they stay valid until the returned task completes.
		/// </summary>
		TaskType WriteAsync(string slot, SaveEnvelope envelope, ReadOnlyMemory<byte> payload,
			ReadOnlyMemory<ShardBlobRange> ranges, CancellationToken cancellation = default);

		/// <summary>Reads and returns the envelope, payload and blob ranges. Caller owns (and must Dispose) the result.</summary>
		ManagedSaveLayoutTask ReadAsync(string slot, CancellationToken cancellation = default);

		/// <summary>Returns true if a save exists for the given slot.</summary>
		BoolTask ExistsAsync(string slot, CancellationToken cancellation = default);

		/// <summary>Removes all persisted data for the slot.</summary>
		TaskType DeleteAsync(string slot, CancellationToken cancellation = default);
	}
}
