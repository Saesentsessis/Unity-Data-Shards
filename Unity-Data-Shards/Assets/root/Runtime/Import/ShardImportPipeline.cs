using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using UnityEngine.Pool;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using ExceptionTask = Cysharp.Threading.Tasks.UniTask<System.Exception>;
using ImportResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Import.ImportResult>;
using ShardStoreTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.ShardStore>;
#else
using TaskType = System.Threading.Tasks.Task;
using ExceptionTask = System.Threading.Tasks.Task<System.Exception>;
using ImportResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Import.ImportResult>;
using ShardStoreTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.ShardStore>;
#endif

namespace Saesentsessis.Persistence.Import
{
	/// <summary>
	/// One-shot conversion of foreign save data into the shard model. Foreign data has no envelope,
	/// type table or checksum, so it cannot enter the load-time migration chain — this runs BEFORE
	/// the load pipeline and produces ordinary shards.
	/// <para>
	/// The pipeline itself knows nothing about saving: <see cref="ImportAsync(CancellationToken)"/>
	/// runs the importers and returns the shards as a <see cref="ShardStore"/>, and what happens to
	/// them next is the caller's choice. Committing them to a slot is an optional last step, offered
	/// by <see cref="ImportAsync(SaveManager, string, bool, CancellationToken)"/>. Build a pipeline
	/// with <see cref="ShardImportPipelineBuilder"/>.
	/// </para>
	/// <para>
	/// The legacy source is NEVER read, moved or deleted by this type — the caller loads it and
	/// remains its owner, so an import is always reversible.
	/// </para>
	/// </summary>
	public sealed class ShardImportPipeline
	{
		private readonly IImportStep[] _background;
		private readonly IImportStep[] _sync;
		private readonly ImportOptions _options;

		internal ShardImportPipeline(IImportStep[] background, IImportStep[] sync, ImportOptions options)
		{
			_background = background;
			_sync = sync;
			_options = options;
		}

		/// <summary>
		/// Runs every importer and returns the produced shards. Nothing is saved.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Background-capable importers are all scheduled onto the thread pool first; the
		/// main-thread importers then run concurrently with them, and both groups are joined before
		/// the store is built. Main-thread importers always run on the main thread, whichever
		/// thread this was called from, and the run completes there: a caller awaiting from the main
		/// thread continues on it. (A caller awaiting from another thread resumes wherever its own
		/// await puts it — with <c>Task</c> that is a pool thread.)
		/// </para>
		/// <para>
		/// The caller owns the returned store. Shard ids must be unique across all importers: a
		/// duplicate throws <see cref="ArgumentException"/> naming the importer and payload. When the
		/// run fails, every shard already produced that implements <see cref="IDisposable"/> is
		/// disposed before the exception surfaces.
		/// </para>
		/// <para>
		/// A pipeline may be run more than once; each run converts the same payloads again and
		/// returns a new store.
		/// </para>
		/// </remarks>
		public async ShardStoreTask ImportAsync(CancellationToken cancellation = default)
		{
			cancellation.ThrowIfCancellationRequested();

			// Main-thread importers exist because their mapping touches UnityEngine.Object state, and
			// the pooled lists below are not thread-safe. A caller on a pool thread must not drag
			// either off the main thread.
			if (PersistenceTask.IsMainThread == false)
				await PersistenceTask.SwitchToMainThread(cancellation);

			// Sync steps share one sink (they run sequentially on this thread); only the genuinely
			// concurrent background steps need private buffers. All are pooled and returned below.
			var syncSink = ListPool<IDataShard>.Get();
			var backgroundSinks = _background.Length > 0 ? new List<IDataShard>[_background.Length] : null;

			// Per-step payload boundaries, so a duplicate id can be traced to the exact payload.
			// ArrayPool rather than a TempJob NativeArray: these are written during the pool/sync
			// phase and read after the join, so they cross await boundaries — TempJob's 4-frame
			// lifetime would warn whenever a user's import work runs long.
			var syncBoundaries = RentBoundaries(_sync);
			var backgroundBoundaries = RentBoundaries(_background);
			var syncStarts = _sync.Length > 0 ? new int[_sync.Length] : null;

			EnsureCapacity(syncSink, TotalCount(_sync));

			try
			{
				var pending = ScheduleBackground(backgroundSinks, backgroundBoundaries, cancellation);
				var syncError = RunSync(syncSink, syncBoundaries, syncStarts);
				var joinError = await JoinAsync(pending);

				// The join can resume on a pool thread (always with UniTask's WhenAll over pool
				// work; with Task whenever no SynchronizationContext was captured). Hop back before
				// anything else — failure included — so the cleanup below touches the pools on the
				// main thread and the store is built there.
				// Not cancellable: a cancelled hop would leave that cleanup on the pool thread.
				if (PersistenceTask.IsMainThread == false)
					await PersistenceTask.SwitchToMainThread();

				Rethrow(syncError, joinError);
				cancellation.ThrowIfCancellationRequested();

				return Drain(syncSink, backgroundSinks, syncBoundaries, syncStarts, backgroundBoundaries);
			}
			catch
			{
				// The store never reaches the caller, so nobody else can release what the importers
				// already built. Both groups are joined by now, so the sinks are quiescent.
				DisposeProduced(syncSink, backgroundSinks);
				throw;
			}
			finally
			{
				ListPool<IDataShard>.Release(syncSink);
				ReturnBoundaries(syncBoundaries);
				ReturnBoundaries(backgroundBoundaries);

				if (backgroundSinks != null)
				{
					for (var i = backgroundSinks.Length - 1; i >= 0; i--)
						if (backgroundSinks[i] != null)
							ListPool<IDataShard>.Release(backgroundSinks[i]);
				}
			}
		}

		/// <summary>
		/// Runs every importer and commits the produced shards to <paramref name="slot"/> through
		/// <paramref name="manager"/>: the run-once adoption step, safe to call on every startup.
		/// </summary>
		/// <param name="manager">The manager that owns the slot.</param>
		/// <param name="slot">Slot to commit to.</param>
		/// <param name="overwrite">
		/// When false (the default) an existing save in the slot makes the call a no-op that runs no
		/// importer and returns <see cref="ImportStatus.SkippedExistingSave"/>. Pass true to
		/// deliberately re-import over it. This never affects the legacy source.
		/// </param>
		/// <param name="cancellation">Cancels the conversion or the save.</param>
		/// <remarks>
		/// Equivalent to checking <see cref="SaveManager.ExistsAsync"/>, calling
		/// <see cref="ImportAsync(CancellationToken)"/> and passing the store to
		/// <see cref="SaveManager.SaveAsync"/>, all on the main thread whichever thread this was
		/// called from. If the save fails, the store is disposed before the exception surfaces.
		/// </remarks>
		public async ImportResultTask ImportAsync(SaveManager manager, string slot, bool overwrite = false,
			CancellationToken cancellation = default)
		{
			// Never [Conditional]: caller input on a public entry point. Checked before anything runs,
			// so a bad slot cannot cost a full conversion first when overwrite skips the exists check.
			if (manager == null)
				throw new ArgumentNullException(nameof(manager));

			if (string.IsNullOrEmpty(slot))
				throw new ArgumentNullException(nameof(slot));

			cancellation.ThrowIfCancellationRequested();

			// SaveManager calls must start on the main thread. Hopping once here is enough: from
			// the main thread every await below captures Unity's context and resumes on it, whereas
			// a caller that stayed on a pool thread would get the conversion's result back on one.
			if (PersistenceTask.IsMainThread == false)
				await PersistenceTask.SwitchToMainThread(cancellation);

			if (overwrite == false && await manager.ExistsAsync(slot, cancellation))
				return ImportResult.Skipped();

			var store = await ImportAsync(cancellation);

			try
			{
				await manager.SaveAsync(slot, store, cancellation);
			}
			catch
			{
				store.Dispose();
				throw;
			}

			return ImportResult.Committed(store);
		}

		private static void DisposeProduced(List<IDataShard> syncSink, List<IDataShard>[] backgroundSinks)
		{
			DisposeAll(syncSink);

			if (backgroundSinks == null)
				return;

			for (var i = 0; i < backgroundSinks.Length; i++)
				if (backgroundSinks[i] != null)
					DisposeAll(backgroundSinks[i]);
		}

		private static void DisposeAll(List<IDataShard> shards)
		{
			for (var i = 0; i < shards.Count; i++)
				if (shards[i] is IDisposable disposable)
					disposable.Dispose();
		}

		private static int[][] RentBoundaries(IImportStep[] steps)
		{
			if (steps.Length == 0)
				return null;

			var boundaries = new int[steps.Length][];

			for (var i = 0; i < steps.Length; i++)
				boundaries[i] = ArrayPool<int>.Shared.Rent(Math.Max(1, steps[i].Count));

			return boundaries;
		}

		private static void ReturnBoundaries(int[][] boundaries)
		{
			if (boundaries == null)
				return;

			for (var i = boundaries.Length - 1; i >= 0; i--)
				if (boundaries[i] != null)
					ArrayPool<int>.Shared.Return(boundaries[i]);
		}

		/// <summary>
		/// Payload total across steps. This counts payloads, not shards — an importer emitting
		/// several shards per payload will still grow the sink — so it is only a starting size.
		/// </summary>
		private static int TotalCount(IImportStep[] steps)
		{
			var total = 0;

			for (var i = steps.Length - 1; i >= 0; i--)
				total += steps[i].Count;

			return total;
		}

		private static void EnsureCapacity(List<IDataShard> list, int capacity)
		{
			if (capacity > list.Capacity)
				list.Capacity = capacity;
		}

		/// <summary>Dispatches every background step without awaiting, so the caller can proceed.</summary>
		private TaskType[] ScheduleBackground(List<IDataShard>[] sinks, int[][] boundaries, CancellationToken cancellation)
		{
			if (_background.Length == 0)
				return null;

			var pending = new TaskType[_background.Length];

			for (var i = 0; i < _background.Length; i++)
			{
				var step = _background[i];
				var sink = ListPool<IDataShard>.Get();
				EnsureCapacity(sink, step.Count);
				sinks[i] = sink;

				pending[i] = PersistenceTask.RunOnThreadPool(
					static state => state.Step.Run(state.Sink, state.Boundaries),
					(Step: step, Sink: (ICollection<IDataShard>)sink, Boundaries: boundaries[i]),
					cancellation);
			}

			return pending;
		}

		/// <summary>
		/// Runs the main-thread importers inline. Returns the failure instead of throwing so the
		/// scheduled pool work is still joined (an unobserved task exception would otherwise leak).
		/// </summary>
		private Exception RunSync(List<IDataShard> sink, int[][] boundaries, int[] starts)
		{
			try
			{
				for (var i = 0; i < _sync.Length; i++)
				{
					starts[i] = sink.Count;
					_sync[i].Run(sink, boundaries[i]);
				}

				return null;
			}
			catch (Exception exception)
			{
				return exception;
			}
		}

		private static async ExceptionTask JoinCore(TaskType[] pending)
		{
			try
			{
				await PersistenceTask.WhenAll(pending);
				return null;
			}
			catch (Exception exception)
			{
				return exception;
			}
		}

		private static ExceptionTask JoinAsync(TaskType[] pending)
			=> pending == null ? PersistenceTask.FromResult<Exception>(null) : JoinCore(pending);

		private static void Rethrow(Exception syncError, Exception joinError)
		{
			if (syncError != null && joinError != null)
				throw new AggregateException(
					"Import failed on both the main thread and the thread pool.", syncError, joinError);

			if (syncError != null)
				ExceptionDispatchInfo.Capture(syncError).Throw();

			if (joinError != null)
				ExceptionDispatchInfo.Capture(joinError).Throw();
		}

		/// <summary>
		/// Collects every sink into a store. Order is deterministic: background steps in registration
		/// order, then the main-thread steps. Duplicate ids throw, naming the importer and the payload
		/// responsible — the same uniqueness rule the <see cref="ShardStore"/> list constructor enforces.
		/// </summary>
		private ShardStore Drain(List<IDataShard> syncSink, List<IDataShard>[] backgroundSinks,
			int[][] syncBoundaries, int[] syncStarts, int[][] backgroundBoundaries)
		{
			var capacity = _options.CapacityHint > 0
				? _options.CapacityHint
				: TotalCount(_background) + TotalCount(_sync);

			var store = capacity > 0 ? new ShardStore(capacity) : new ShardStore();

			if (backgroundSinks != null)
			{
				for (var i = 0; i < backgroundSinks.Length; i++)
				{
					var step = _background[i];
					var sink = backgroundSinks[i];

					for (var j = 0; j < sink.Count; j++)
					{
						var shard = sink[j];

						if (store.Add(shard))
							continue;
						
						throw DuplicateShard(shard, step, PayloadIndex(backgroundBoundaries[i], step.Count, j));
					}
				}
			}

			for (var i = 0; i < syncSink.Count; i++)
			{
				var shard = syncSink[i];

				if (store.Add(shard))
					continue;
				
				var stepIndex = SyncStepAt(syncStarts, i);
				var step = _sync[stepIndex];

				throw DuplicateShard(shard, step, PayloadIndex(syncBoundaries[stepIndex], step.Count, i));
			}

			return store;
		}

		/// <summary>Maps an index in the shared sync sink back to the step that appended it.</summary>
		private int SyncStepAt(int[] starts, int index)
		{
			for (var i = _sync.Length - 1; i >= 0; i--)
				if (index >= starts[i])
					return i;

			return 0;
		}

		/// <summary>
		/// Maps a sink index to the payload that produced it. Boundaries hold the sink count after
		/// each payload, so the first boundary past the index owns it.
		/// </summary>
		private static int PayloadIndex(int[] boundaries, int count, int sinkIndex)
		{
			for (var i = 0; i < count; i++)
				if (sinkIndex < boundaries[i])
					return i;

			return -1;
		}

		private static ArgumentException DuplicateShard(IDataShard shard, IImportStep step, int payloadIndex)
		{
			var origin = step.Count > 1 && payloadIndex >= 0
				? $"Importer '{step.Name}' produced shard id {shard.Identifier} at payload {payloadIndex} of {step.Count}"
				: $"Importer '{step.Name}' produced shard id {shard.Identifier}";

			return new ArgumentException(
				$"{origin}, which another importer already added. Shard ids must be unique across all importers.");
		}
	}
}
