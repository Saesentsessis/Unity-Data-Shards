using System;
using System.Buffers;
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
using System.Collections.Concurrent;
#endif
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Threading;
using Saesentsessis.Persistence.Utils;
using Unity.Collections;
using UnityEngine.Pool;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using SlotMetadataTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.SlotMetadata>;
using SaveResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.SaveResult>;
using LoadResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.LoadResult>;
using ShardListTask = Cysharp.Threading.Tasks.UniTask<System.Collections.Generic.IReadOnlyList<Saesentsessis.Persistence.Core.IDataShard>>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using SlotMetadataTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.SlotMetadata>;
using SaveResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.SaveResult>;
using LoadResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.LoadResult>;
using ShardListTask = System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<Saesentsessis.Persistence.Core.IDataShard>>;
#endif

namespace Saesentsessis.Persistence
{
	public sealed class SaveManager : IDisposable
	{
		private const int MinArenaCapacity = 16 * 1024;

		// What a serializer that states no size asks for (the writer's default chunk).
		private const int ArenaSlack = 256;

		// Cached: a lambda passed to ConditionalWeakTable.GetValue would be a new delegate per call.
		private static readonly ConditionalWeakTable<object, LastSlot>.CreateValueCallback CreateLastSlot
			= static _ => new LastSlot();

		private readonly IPipeline _pipeline;
		private readonly MigrationRegistry _migrations;

		// A5: per-slot envelope cache. As long as the same ShardStore instance saves
		// to the slot and its Generation is unchanged, the type table and records are
		// reused verbatim — an incremental save of one dirty shard skips the whole
		// type-dedup/record-build pass. The store is held weakly so the cache never
		// extends shard lifetimes; entries are evicted on DeleteAsync or replacement.
		// Saves to different slots run at once under safe concurrency.
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private readonly ConcurrentDictionary<string, EnvelopeCacheEntry> _envelopeCache = new();
#else
		private readonly Dictionary<string, EnvelopeCacheEntry> _envelopeCache = new();
#endif

		// The cache above is read-modify-written across awaits (look up, build, evict, store), which
		// no thread-safe dictionary can make atomic on its own: two savers can both miss, both
		// build, and one can then release pooled arrays the other has already handed to the
		// pipeline. Serialising per slot is the fix; SlotGate documents what each build pays.
		private readonly SlotGate _slotGate = new();

		// The shard list each slot was last loaded into or saved from, held weakly. A clean shard is only
		// "already on storage" for the slot whose load or save cleared it: a list loaded from another slot,
		// or from a kept version, is clean too, and skipping its clean shards would leave the slot's older
		// files in place. So the layout's membership is trusted only for that same list; any other list
		// is written whole. Saves to different slots run at once under safe concurrency.
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private readonly ConcurrentDictionary<string, WeakReference<object>> _slotOrigins = new();
#else
		private readonly Dictionary<string, WeakReference<object>> _slotOrigins = new();
#endif

		// The other direction: the slot each list was last loaded into or saved from. A list saved to slot A,
		// then to slot B, is clean for B only: the save to B cleared the flags of shards A never received, so A
		// must not trust them. Keyed weakly by the list; thread-safe; the holder is reused, so a list's later
		// saves allocate nothing.
		private readonly ConditionalWeakTable<object, LastSlot> _listSlots = new();

		// Disposal is deferred while anything is in flight: an operation that has started keeps
		// reading the cached envelope, the slot's range buffer and the layout until it returns, so
		// releasing them from Dispose would pull them out from under it. Three ints, touched with
		// Interlocked: operations may finish on any thread.
		private int _operationsInFlight;
		private int _isDisposed;
		private int _isReleased;

		public SaveManager(ISerializer serializer, ISaveLayout layout, MigrationRegistry migrations = null)
		{
			// Never [Conditional]: caller input. Unchecked, a null layout fails inside the pipeline's
			// constructor and a null serializer only on the first save.
			ThrowIfNull(serializer, layout);
			migrations?.Validate();
			_pipeline = new UnmanagedPipeline(serializer, layout);
			_migrations = migrations;
			migrations?.BindSerializer(serializer);
		}

		public SaveManager(ISerializer serializer, IManagedSaveLayout layout, MigrationRegistry migrations = null)
		{
			ThrowIfNull(serializer, layout);
			migrations?.Validate();
			_pipeline = new ManagedPipeline(serializer, layout);
			_migrations = migrations;
			migrations?.BindSerializer(serializer);
		}

		/// <summary>Whether the layout keeps versions (<see cref="IVersionedSaveLayout"/>).</summary>
		public bool SupportsVersions => _pipeline.Versions != null;

		/// <summary>Whether the layout stores metadata files (<see cref="ISlotMetadataLayout"/>).</summary>
		public bool SupportsMetadata => _pipeline.Metadata != null;

		/// <summary>
		/// Whether <see cref="TrySaveImmediately"/> works: the layout implements <see cref="ISynchronousSaveLayout"/>
		/// and its storage's synchronous members work on this platform (not on WebGL, not over Cloud Save).
		/// </summary>
		public bool SupportsImmediateSave => _pipeline.Synchronous != null && _pipeline.Synchronous.SupportsSynchronous;

		/// <summary>
		/// Serializes and persists the given shards. Only dirty shards are written unless the layout
		/// requires a full snapshot or does not already hold the shard's blob.
		/// </summary>
		/// <remarks>
		/// CONTRACT: shards must not be mutated between the call and the task's completion.
		/// When the serializer supports background serialization the shard data is read on
		/// a thread-pool thread, so a mid-save mutation is a data race, and its dirty flag
		/// would be lost by the post-save <see cref="IDataShard.ClearDirty"/> pass.
		/// </remarks>
		public TaskType SaveAsync(string slot, IReadOnlyList<IDataShard> shards, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);

#if PERSISTENCE_HAS_UNITASK
			return SaveCoreAsync(slot, shards, null, default, cancellation).AsUniTask();
#else
			return SaveCoreAsync(slot, shards, null, default, cancellation);
#endif
		}

		/// <summary>
		/// <see cref="SaveAsync(string, IReadOnlyList{IDataShard}, CancellationToken)"/> with
		/// <see cref="SaveOptions"/>: a metadata file for the save, and keeping the previous save as a version.
		/// Returns whether a previous save was kept and whether the metadata step went through
		/// (<see cref="SaveResult"/>). Once the shards are committed nothing fails the save: a metadata step that
		/// fails after it is logged and reported in the result.
		/// </summary>
		/// <exception cref="NotSupportedException">
		/// The options ask for something the layout can't do: metadata without <see cref="ISlotMetadataLayout"/>,
		/// a kept version without <see cref="IVersionedSaveLayout"/> (both shipped layouts have both).
		/// </exception>
		public SaveResultTask SaveAsync(string slot, IReadOnlyList<IDataShard> shards, SaveOptions options,
			CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);
			ThrowIfOptionsUnsupported(options);

			return SaveCoreAsync(slot, shards, options.KeepPreviousAs, options.Metadata, cancellation);
		}

		// Never [Conditional]: caller input.
		private void ThrowIfOptionsUnsupported(in SaveOptions options)
		{
			if (options.KeepPreviousAs != null)
			{
				SlotVersionNames.ThrowIfInvalid(options.KeepPreviousAs, nameof(options));
				RequireVersions();
			}

			if (options.Metadata.IsEmpty == false)
				RequireMetadata();
		}

		private async SaveResultTask SaveCoreAsync(string slot, IReadOnlyList<IDataShard> shards, string keepPreviousAs,
			ReadOnlyMemory<byte> metadata, CancellationToken cancellation)
		{
			int count = shards.Count;

			// Counted only once nothing above can throw: an operation that enters must reach the
			// finally below, or the count never returns to zero and a later Dispose releases nothing.
			EnterOperation();

			// The bit array that receives the blob set, allocated before the gate; the set itself is
			// captured inside it, synchronously, before the pipeline hops to the thread pool.
			// An empty shard set skips the scan and the bit array entirely.
			NativeBitArray snapshot = count > 0 ? new NativeBitArray(count, Allocator.Persistent) : default;
			var envelope = default(SaveEnvelope);
			bool releaseEnvelope = false;
			bool kept;
			bool metadataSaved = true;

			// The metadata bytes reach the layout as a native view over the caller's memory, pinned for the
			// save: no copy. Taken inside the try, so a pin that throws still leaves the operation.
			var pin = default(MemoryHandle);
			var metadataView = default(NativeArray<byte>);

			// Entering can fail — a cancelled wait, or the overlap detector refusing a second
			// operation — and a gate that was never entered must not be exited: that would release
			// the hold of whichever operation does own the slot.
			bool entered = false;

			try
			{
				ulong metadataHash = PinMetadata(metadata, ref pin, ref metadataView);

				await _slotGate.EnterAsync(slot, cancellation);
				entered = true;

				envelope = BeginSave(slot, shards, snapshot, metadata.Length, metadataHash, out int blobCount,
					out releaseEnvelope);
				kept = await _pipeline.SaveAsync(slot, keepPreviousAs, envelope, shards, snapshot, blobCount, cancellation);
				CompleteSave(slot, shards, snapshot, count);

				// The save is committed and its bookkeeping done. The metadata file follows; nothing here can
				// make the save fail any more.
				if (_pipeline.Metadata != null)
					metadataSaved = await CommitMetadataAsync(_pipeline.Metadata, slot, metadataView,
						kept ? keepPreviousAs : null);
			}
			finally
			{
				EndSave(slot, snapshot, metadataView, pin, envelope, releaseEnvelope, entered);
			}

			return new SaveResult(kept, metadataSaved);
		}

		/// <summary>
		/// Pins the caller's metadata for the save and views it as native memory; returns its hash (0 without).
		/// </summary>
		private static ulong PinMetadata(ReadOnlyMemory<byte> metadata, ref MemoryHandle pin, ref NativeArray<byte> view)
		{
			if (metadata.IsEmpty)
				return 0UL;

			pin = metadata.Pin();
			view = ViewOf(pin, metadata.Length);
			return EnvelopeCodec.Hash(metadata.Span);
		}

		/// <summary>
		/// Inside the slot's gate, before anything is written: captures the shards to write into
		/// <paramref name="snapshot"/> and returns this save's envelope. The layout's view of what it holds is only
		/// stable while nothing else is committing to this slot.
		/// </summary>
		private SaveEnvelope BeginSave(string slot, IReadOnlyList<IDataShard> shards, NativeBitArray snapshot,
			int metadataLength, ulong metadataHash, out int blobCount, out bool releaseEnvelope)
		{
			blobCount = CaptureBlobSet(slot, shards, snapshot,
				_pipeline.RequiresFullSnapshot, IsOrigin(slot, shards) ? _pipeline.Incremental : null);

			SaveEnvelope envelope = GetOrBuildEnvelope(slot, shards, out releaseEnvelope);
			envelope.TimestampUtc = DateTime.UtcNow.Ticks;

			// On this save's copy only: the cached envelope never carries a save's metadata reference.
			envelope.MetadataLength = metadataLength;
			envelope.MetadataHash = metadataHash;
			return envelope;
		}

		/// <summary>
		/// After the layout committed: clears the dirty state of the shards that were captured, and records the
		/// origin. <paramref name="count"/> is the shard count captured at the start: the caller's list may have
		/// grown since.
		/// </summary>
		private void CompleteSave(string slot, IReadOnlyList<IDataShard> shards, NativeBitArray snapshot, int count)
		{
			for (int i = 0; i < count; i++)
				if (snapshot.IsSet(i))
					shards[i].ClearDirty();

			SetOrigin(slot, shards);
		}

		/// <summary>
		/// Hands back everything a save borrowed, whatever happened, and leaves the gate and the operation.
		/// </summary>
		private void EndSave(string slot, NativeBitArray snapshot, NativeArray<byte> metadataView, MemoryHandle pin,
			in SaveEnvelope envelope, bool releaseEnvelope, bool entered)
		{
			if (snapshot.IsCreated)
				snapshot.Dispose();

			ReleaseView(metadataView);
			pin.Dispose();

			if (releaseEnvelope)
				ReleaseEnvelope(envelope);

			if (entered)
				_slotGate.Exit(slot);

			// Last: everything this save borrowed from the manager has been handed back.
			LeaveOperation();
		}

		#region Immediate saves

		/// <summary>
		/// Saves before returning: the shards are serialized on the calling thread and the layout writes through
		/// its storage's synchronous members (<see cref="ISynchronousSaveLayout"/>,
		/// <see cref="ISynchronousStorage"/>). For the moments no later frame is guaranteed: the application pausing
		/// (on mobile, the OS may end it in the background) or quitting. Otherwise the same as
		/// <see cref="SaveAsync(string, IReadOnlyList{IDataShard}, SaveOptions, CancellationToken)"/>.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Returns false, leaving the save as it was, when it would overlap another operation, which may need this
		/// thread to finish, so waiting for it could never end: under <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c> when
		/// another operation holds the slot or one of its files; without it, when any other operation of this
		/// manager is in flight (the slot locks don't exist there, so this is the only check). Save asynchronously
		/// then, or try again. <c>MultiFileSaveLayout</c> may leave new shard files of the refused save behind; nothing
		/// names them, and a later save or <c>DeleteLeftoversAsync</c> removes them.
		/// </para>
		/// <para>
		/// The calling thread does all the work: serialization, the layout and the storage. Keep the save small on a
		/// thread with a deadline (Android gives pausing little time). A slot's first save per manager also lists the
		/// storage and reads its versions' envelopes. <c>MultiFileSaveLayout</c> deletes what the previous commit
		/// replaced rather than what this one does. <c>PlayerPrefsStorage</c> needs the main thread.
		/// </para>
		/// </remarks>
		/// <exception cref="NotSupportedException">
		/// The layout or its storage has no synchronous write here (<see cref="SupportsImmediateSave"/>).
		/// </exception>
		public bool TrySaveImmediately(string slot, IReadOnlyList<IDataShard> shards, SaveOptions options,
			out SaveResult result)
		{
			EnsureSlotIsValid(slot);
			ThrowIfOptionsUnsupported(options);
			ISynchronousSaveLayout layout = RequireImmediateSave();

			if (shards == null)
				throw new ArgumentNullException(nameof(shards));

			result = default;
			int count = shards.Count;
			EnterOperation();

			NativeBitArray snapshot = count > 0 ? new NativeBitArray(count, Allocator.Persistent) : default;
			var envelope = default(SaveEnvelope);
			bool releaseEnvelope = false;
			var pin = default(MemoryHandle);
			var metadataView = default(NativeArray<byte>);
			bool entered = false;

			try
			{
				if (IsAnotherOperationInFlight())
					return false;

				ReadOnlyMemory<byte> metadata = options.Metadata;
				ulong metadataHash = PinMetadata(metadata, ref pin, ref metadataView);

				if (_slotGate.TryEnter(slot) == false)
					return false;

				entered = true;
				envelope = BeginSave(slot, shards, snapshot, metadata.Length, metadataHash, out int blobCount,
					out releaseEnvelope);
				bool kept;

				try
				{
					kept = _pipeline.SaveImmediately(slot, options.KeepPreviousAs, envelope, shards, snapshot, blobCount);
				}
				catch (StorageBusyException)
				{
					// Nothing committed: the layouts write their commit point last.
					return false;
				}

				CompleteSave(slot, shards, snapshot, count);

				bool metadataSaved = _pipeline.Metadata == null
					|| CommitMetadataImmediately(layout, slot, metadataView, kept ? options.KeepPreviousAs : null);

				result = new SaveResult(kept, metadataSaved);
				return true;
			}
			finally
			{
				EndSave(slot, snapshot, metadataView, pin, envelope, releaseEnvelope, entered);
			}
		}

		// Without safe concurrency nothing locks a slot or a file, so an immediate save can only tell that it might
		// overlap: any other operation of this manager counts. This operation is counted already.
		private bool IsAnotherOperationInFlight()
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
			return false;
#else
			return Volatile.Read(ref _operationsInFlight) > 1;
#endif
		}

		// Never [Conditional]: caller input.
		private ISynchronousSaveLayout RequireImmediateSave()
			=> SupportsImmediateSave
				? _pipeline.Synchronous
				: throw new NotSupportedException("[SaveManager] This layout or its storage can't save " +
					"synchronously here (SupportsImmediateSave is false).");

		/// <summary><see cref="CommitMetadataAsync"/> on the calling thread: never throws, logs a failure.</summary>
		private static bool CommitMetadataImmediately(ISynchronousSaveLayout layout, string slot,
			NativeArray<byte> metadata, string keptAs)
		{
			try
			{
				layout.CommitMetadata(slot, metadata, keptAs);
				return true;
			}
			catch (Exception exception)
			{
				UnityEngine.Debug.LogWarning(
					$"[SaveManager] Slot '{slot}' was saved, but its metadata file couldn't be updated; it reads as " +
					$"stale until the next save. {exception.GetType().Name}: {exception.Message}");
				return false;
			}
		}

		#endregion

		/// <summary>
		/// The metadata step after a committed save: without the caller's token (cancelling now would only
		/// leave the file behind the save), and never throwing, since the save it follows is already on storage.
		/// </summary>
		private static async BoolTask CommitMetadataAsync(ISlotMetadataLayout layout, string slot, NativeArray<byte> metadata,
			string keptAs)
		{
			try
			{
				await layout.CommitMetadataAsync(slot, metadata, keptAs, CancellationToken.None);
				return true;
			}
			catch (Exception exception)
			{
				UnityEngine.Debug.LogWarning(
					$"[SaveManager] Slot '{slot}' was saved, but its metadata file couldn't be updated; it reads as " +
					$"stale until the next save. {exception.GetType().Name}: {exception.Message}");
				return false;
			}
		}

		/// <summary>
		/// Loads the slot's save: every shard, migrated to its class's current schema, in the order they were saved.
		/// Throws when it can't; <see cref="TryLoadAsync"/> returns the reason instead.
		/// </summary>
		public ShardListTask LoadAsync(string slot, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);

			return LoadOrThrowAsync(slot, null, cancellation);
		}

		/// <summary>Loads a kept version of the slot, exactly as <see cref="LoadAsync"/> loads the live save.</summary>
		/// <exception cref="NotSupportedException">The layout doesn't implement <see cref="IVersionedSaveLayout"/>.</exception>
		public ShardListTask LoadVersionAsync(string slot, string version, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);
			SlotVersionNames.ThrowIfInvalid(version);
			RequireVersions();

			return LoadOrThrowAsync(slot, version, cancellation);
		}

		/// <summary>
		/// <see cref="LoadAsync"/> for a load that may fail: returns how it ended (<see cref="LoadResult.Status"/>)
		/// instead of throwing, and whether shards were migrated or a crash cost the last save.
		/// </summary>
		/// <remarks>
		/// Still thrown: a slot name the layout refuses, a disposed manager, an operation on a slot that is already
		/// in use (integrity checks), and <see cref="OperationCanceledException"/> once
		/// <paramref name="cancellation"/> is cancelled. Nothing on storage changes when a load fails.
		/// </remarks>
		public LoadResultTask TryLoadAsync(string slot, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);

			return LoadCoreAsync(slot, null, cancellation);
		}

		/// <summary><see cref="TryLoadAsync"/> for a kept version of the slot.</summary>
		/// <exception cref="NotSupportedException">The layout doesn't implement <see cref="IVersionedSaveLayout"/>.</exception>
		public LoadResultTask TryLoadVersionAsync(string slot, string version, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);
			SlotVersionNames.ThrowIfInvalid(version);
			RequireVersions();

			return LoadCoreAsync(slot, version, cancellation);
		}

		private async ShardListTask LoadOrThrowAsync(string slot, string version, CancellationToken cancellation)
		{
			LoadResult result = await LoadCoreAsync(slot, version, cancellation);
			result.ThrowIfFailed();

			return result.Shards;
		}

		private async LoadResultTask LoadCoreAsync(string slot, string version, CancellationToken cancellation)
		{
			EnterOperation();

			try
			{
				await _slotGate.EnterAsync(slot, cancellation);

				try
				{
					LoadResult result = await _pipeline.LoadAsync(slot, version, _migrations, cancellation);

					if (result.IsLoaded == false)
						return result;

					IReadOnlyList<IDataShard> shards = result.Shards;

					for (int i = shards.Count - 1; i >= 0; i--)
						shards[i].ClearDirty();

					// A version's shards are clean, but they are not what the slot holds.
					if (version == null)
						SetOrigin(slot, shards);
					else
						_slotOrigins.Remove(slot);

					return result;
				}
				finally
				{
					_slotGate.Exit(slot);
				}
			}
			finally
			{
				LeaveOperation();
			}
		}

		public BoolTask ExistsAsync(string slot, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);

			// Checked, not counted: an existence query borrows nothing from the manager, so there is
			// nothing a concurrent Dispose could take away from it. Counting it would cost an async
			// state machine on a call that is otherwise a plain forward.
			ThrowIfDisposed();

			return _pipeline.ExistsAsync(slot, cancellation);
		}

		public async TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);

			// async, unlike the other delegating members: the cache eviction below and the pipeline
			// delete have to sit inside one gated section, or a save running concurrently can
			// repopulate the cache for a slot that is being deleted.
			EnterOperation();

			try
			{
				await _slotGate.EnterAsync(slot, cancellation);

				try
				{
					// The slot's persisted state is gone; drop its cached envelope with it.
					if (_envelopeCache.Remove(slot, out var stale))
						ReleaseEnvelope(stale.Envelope);

					_slotOrigins.Remove(slot);

					await _pipeline.DeleteAsync(slot, cancellation);
				}
				finally
				{
					_slotGate.Exit(slot);
				}
			}
			finally
			{
				LeaveOperation();
			}
		}

		#region Versions

		/// <summary>Appends the slot's kept versions to <paramref name="destination"/> and returns how many.</summary>
		/// <exception cref="NotSupportedException">
		/// The layout doesn't implement <see cref="IVersionedSaveLayout"/>, or the storage can't list.
		/// </exception>
		public async IntTask ListVersionsAsync(string slot, IList<SlotVersionInfo> destination, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);
			var versions = RequireVersions();
			EnterOperation();

			try
			{
				await _slotGate.EnterAsync(slot, cancellation);

				try
				{
					return await versions.ListVersionsAsync(slot, destination, cancellation);
				}
				finally
				{
					_slotGate.Exit(slot);
				}
			}
			finally
			{
				LeaveOperation();
			}
		}

		/// <summary>
		/// Copies the live save to the version <paramref name="version"/> (replacing it) without saving: a
		/// "back up now". Returns false when the slot has no save.
		/// </summary>
		public BoolTask CopyToVersionAsync(string slot, string version, CancellationToken cancellation = default)
			=> CopyVersionAsync(slot, null, version, cancellation);

		/// <summary>
		/// Copies the live save (<paramref name="from"/> null) or a version to the version
		/// <paramref name="to"/>, replacing it. Returns false when there is nothing to copy.
		/// </summary>
		public async BoolTask CopyVersionAsync(string slot, string from, string to, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);

			if (from != null)
				SlotVersionNames.ThrowIfInvalid(from, nameof(from));

			SlotVersionNames.ThrowIfInvalid(to, nameof(to));
			var versions = RequireVersions();
			EnterOperation();

			try
			{
				await _slotGate.EnterAsync(slot, cancellation);

				try
				{
					return await versions.CopyVersionAsync(slot, from, to, cancellation);
				}
				finally
				{
					_slotGate.Exit(slot);
				}
			}
			finally
			{
				LeaveOperation();
			}
		}

		/// <summary>Renames a version, replacing <paramref name="to"/>. Returns false when there is no version <paramref name="from"/>.</summary>
		public async BoolTask RenameVersionAsync(string slot, string from, string to, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);
			SlotVersionNames.ThrowIfInvalid(from, nameof(from));
			SlotVersionNames.ThrowIfInvalid(to, nameof(to));
			var versions = RequireVersions();
			EnterOperation();

			try
			{
				await _slotGate.EnterAsync(slot, cancellation);

				try
				{
					return await versions.RenameVersionAsync(slot, from, to, cancellation);
				}
				finally
				{
					_slotGate.Exit(slot);
				}
			}
			finally
			{
				LeaveOperation();
			}
		}

		/// <summary>
		/// Makes a kept version the live save again. The version stays; the live save is kept as
		/// <paramref name="keepPreviousAs"/> when given (naming the restored version there swaps the two).
		/// </summary>
		/// <remarks>
		/// The version is checked before anything changes: a damaged one throws
		/// <see cref="SaveCorruptedException"/> and the live save stays. Shards loaded before the restore
		/// are stale: load the slot again before saving it.
		/// </remarks>
		public async TaskType RestoreVersionAsync(string slot, string version, string keepPreviousAs = null,
			CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);
			SlotVersionNames.ThrowIfInvalid(version);

			if (keepPreviousAs != null)
				SlotVersionNames.ThrowIfInvalid(keepPreviousAs, nameof(keepPreviousAs));

			var versions = RequireVersions();
			EnterOperation();

			try
			{
				await _slotGate.EnterAsync(slot, cancellation);

				try
				{
					// The live save is replaced, so the envelope cached from it goes, as on a delete, and no
					// shard list in memory matches the slot any more.
					if (_envelopeCache.Remove(slot, out var stale))
						ReleaseEnvelope(stale.Envelope);

					_slotOrigins.Remove(slot);

					await versions.RestoreVersionAsync(slot, version, keepPreviousAs, cancellation);
				}
				finally
				{
					_slotGate.Exit(slot);
				}
			}
			finally
			{
				LeaveOperation();
			}
		}

		/// <summary>Deletes a kept version; a missing one is not an error.</summary>
		public async TaskType DeleteVersionAsync(string slot, string version, CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);
			SlotVersionNames.ThrowIfInvalid(version);
			var versions = RequireVersions();
			EnterOperation();

			try
			{
				await _slotGate.EnterAsync(slot, cancellation);

				try
				{
					await versions.DeleteVersionAsync(slot, version, cancellation);
				}
				finally
				{
					_slotGate.Exit(slot);
				}
			}
			finally
			{
				LeaveOperation();
			}
		}

		/// <summary>
		/// Reads the metadata file of the slot's live save (<paramref name="version"/> null) or of one of its
		/// versions, written with <see cref="SaveOptions.Metadata"/>. With <paramref name="verify"/> (the
		/// default), also checks that the file belongs to that save; that reads the save's envelope, which for
		/// <c>SingleFileSaveLayout</c> is the whole save. A load screen listing many slots reads them with
		/// <see cref="SaveSlotBrowser.ReadMetadataAsync"/> instead. Dispose the result.
		/// </summary>
		/// <exception cref="NotSupportedException">The layout doesn't implement <see cref="ISlotMetadataLayout"/>.</exception>
		public SlotMetadataTask ReadMetadataAsync(string slot, string version = null, bool verify = true,
			CancellationToken cancellation = default)
		{
			EnsureSlotIsValid(slot);

			if (version != null)
				SlotVersionNames.ThrowIfInvalid(version);

			return ReadMetadataCoreAsync(RequireMetadata(), slot, version, verify, cancellation);
		}

		private async SlotMetadataTask ReadMetadataCoreAsync(ISlotMetadataLayout layout, string slot, string version, bool verify,
			CancellationToken cancellation)
		{
			EnterOperation();

			try
			{
				await _slotGate.EnterAsync(slot, cancellation);

				try
				{
					return await layout.ReadMetadataAsync(slot, version, Allocator.Persistent, verify, cancellation);
				}
				finally
				{
					_slotGate.Exit(slot);
				}
			}
			finally
			{
				LeaveOperation();
			}
		}

		private ISlotMetadataLayout RequireMetadata()
			=> _pipeline.Metadata ?? throw new NotSupportedException(
				"[SaveManager] The layout doesn't implement ISlotMetadataLayout, so it can't store metadata files.");

		// A native view over pinned managed memory: no copy. Released (its safety handle) after the save.
		private static unsafe NativeArray<byte> ViewOf(System.Buffers.MemoryHandle pin, int length)
		{
			var view = Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<byte>(
				pin.Pointer, length, Allocator.None);
#if ENABLE_UNITY_COLLECTIONS_CHECKS
			Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref view,
				Unity.Collections.LowLevel.Unsafe.AtomicSafetyHandle.Create());
#endif
			return view;
		}

		private static void ReleaseView(NativeArray<byte> view)
		{
#if ENABLE_UNITY_COLLECTIONS_CHECKS
			if (view.IsCreated)
				Unity.Collections.LowLevel.Unsafe.AtomicSafetyHandle.Release(
					Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetAtomicSafetyHandle(view));
#endif
		}

		// Never [Conditional]: a version call on a layout without versions is caller input.
		private IVersionedSaveLayout RequireVersions()
			=> _pipeline.Versions ?? throw new NotSupportedException(
				"[SaveManager] The layout doesn't implement IVersionedSaveLayout, so it can't keep versions of a slot.");

		#endregion

		#region Leftovers

		/// <summary>
		/// Deletes the files that crashed or failed saves and deletes left behind, and that nothing reads or
		/// removes on its own any more; returns how many it deleted. Call it when it suits the game (at
		/// startup, from a settings menu); nothing calls it for you.
		/// </summary>
		/// <remarks>
		/// <para>
		/// The storage's leftovers first (<see cref="ICleanableStorage"/>: <c>FileStorage</c>'s <c>.tmp</c>
		/// files and stale <c>.bak</c> files), then the layout's own, slot by slot
		/// (<see cref="ICleanableSaveLayout"/>: <c>MultiFileSaveLayout</c>'s shard files that no envelope,
		/// live or kept, names). Each slot is cleaned like any other operation on it, never at the same time as
		/// one. 0 when the layout has no clean-up.
		/// </para>
		/// <para>
		/// Cost: one walk of the save folder, then, with <c>MultiFileSaveLayout</c>, one listing per slot that
		/// has shard files plus a read of its envelope and every kept version's. Over Cloud Save each listing
		/// and read is a request.
		/// </para>
		/// <para>
		/// <b>Without <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c></b>, nothing keeps it apart from operations in
		/// flight: it throws while this manager has one, and must not overlap a save started meanwhile, here or
		/// through any other storage over the same folder.
		/// </para>
		/// </remarks>
		/// <exception cref="InvalidOperationException">
		/// Without <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c>: another operation of this manager is in flight.
		/// </exception>
		public async IntTask DeleteLeftoversAsync(CancellationToken cancellation = default)
		{
			EnterOperation();

			try
			{
#if !ENABLE_PERSISTENCE_SAFE_CONCURRENCY
				// Never [Conditional]: caller input. This operation is counted already.
				if (Volatile.Read(ref _operationsInFlight) > 1)
					throw new InvalidOperationException(
						"[SaveManager] DeleteLeftoversAsync can't run while another operation of this manager is in " +
						"flight: without ENABLE_PERSISTENCE_SAFE_CONCURRENCY nothing would keep it from deleting the " +
						"files a save is writing.");
#endif

				var layout = _pipeline.Cleanup;

				if (layout == null)
					return 0;

				var deleted = await layout.DeleteStorageLeftoversAsync(cancellation);
				var slots = ListPool<string>.Get();

				try
				{
					await layout.PopulateLeftoverSlotsAsync(slots, cancellation);

					foreach (var slot in slots)
					{
						await _slotGate.EnterAsync(slot, cancellation);

						try
						{
							deleted += await layout.DeleteLeftoversAsync(slot, cancellation);
						}
						finally
						{
							_slotGate.Exit(slot);
						}
					}
				}
				finally
				{
					ListPool<string>.Release(slots);
				}

				return deleted;
			}
			finally
			{
				LeaveOperation();
			}
		}

		#endregion

		#region Slot origins

		/// <summary>
		/// Whether <paramref name="shards"/> is the list the slot was last loaded into or saved from, and the slot
		/// is the last one the list was loaded from or saved to.
		/// </summary>
		private bool IsOrigin(string slot, IReadOnlyList<IDataShard> shards)
			=> _slotOrigins.TryGetValue(slot, out WeakReference<object> origin)
				&& origin.TryGetTarget(out object target) && ReferenceEquals(target, shards)
				&& _listSlots.TryGetValue(shards, out LastSlot last) && string.Equals(last.Slot, slot);

		// Reuses the slot's WeakReference and the list's holder: the steady state (one list saved to one slot)
		// allocates nothing.
		private void SetOrigin(string slot, object shards)
		{
			if (_slotOrigins.TryGetValue(slot, out WeakReference<object> origin))
				origin.SetTarget(shards);
			else
				_slotOrigins[slot] = new WeakReference<object>(shards);

			_listSlots.GetValue(shards, CreateLastSlot).Slot = slot;
		}

		/// <summary>
		/// Hands a slot's origin from the list a load returned to the store built from it
		/// (<see cref="ShardStoreExtensions.LoadAsStoreAsync"/>), so saving that store stays incremental.
		/// </summary>
		internal void TransferOrigin(string slot, object from, object to)
		{
			if (_slotOrigins.TryGetValue(slot, out WeakReference<object> origin) && origin.TryGetTarget(out object target)
				&& ReferenceEquals(target, from))
			{
				origin.SetTarget(to);
				_listSlots.GetValue(to, CreateLastSlot).Slot = slot;
			}
		}

		#endregion

		#region Blob capture

		/// <summary>
		/// Sets a bit for every shard whose blob this save has to write, and returns how many.
		/// </summary>
		/// <remarks>
		/// Dirtiness is not the whole rule. An incremental layout is handed dirty blobs only and is
		/// expected to still hold the rest, so a clean shard whose blob is <i>not</i> on storage has
		/// to be written too — otherwise the envelope commits a record pointing at nothing. Two
		/// ordinary sequences reach that state: removing a shard and later restoring it unmodified
		/// (the removal deleted the blob), and loading one slot to save it into another (loading
		/// clears every dirty flag, so the new slot would get an envelope and no blobs at all).
		/// <para>
		/// Span locals are forbidden in async methods, so this stays synchronous and
		/// <see cref="SaveAsync"/> calls it between the gate and the first await.
		/// </para>
		/// </remarks>
		private static int CaptureBlobSet(string slot, IReadOnlyList<IDataShard> shards, NativeBitArray snapshot,
			bool fullSnapshot, IIncrementalSaveLayout incremental)
		{
			var count = shards.Count;

			if (count == 0)
				return 0;

			if (fullSnapshot)
			{
				for (var i = 0; i < count; i++)
					snapshot.Set(i, true);

				return count;
			}

			// A layout that reports nothing — including one that does not implement the capability at
			// all — is taken at its word only for the shards it does list. Everything else is written.
			var persisted = incremental == null ? default : incremental.GetPersistedIds(slot);

			// Nothing on storage to match against, so every shard is written and the set logic below
			// could only reach that answer the slow way. This is not a rare path: it is the first save
			// of every session, plus every save through a layout without the capability.
			if (persisted.IsEmpty)
			{
				for (var i = 0; i < count; i++)
					snapshot.Set(i, true);

				return count;
			}

			// Cheap gate first, mirroring MultiFileSaveLayout's orphan diff: the same ids in the same
			// order means every blob is already on storage, so dirtiness alone decides. This is the
			// steady state — save the same store over and over — and it rents nothing.
			if (persisted.Length == count && MatchesInOrder(persisted, shards))
				return CaptureDirty(shards, snapshot);

			var known = HashSetPool<SerializableGuid>.Get();

			try
			{
				for (var i = 0; i < persisted.Length; i++)
					known.Add(persisted[i]);

				var blobCount = 0;

				for (var i = 0; i < count; i++)
				{
					var shard = shards[i];

					if (!shard.IsDirty && known.Contains(shard.Identifier))
						continue;

					snapshot.Set(i, true);
					blobCount++;
				}

				return blobCount;
			}
			finally
			{
				HashSetPool<SerializableGuid>.Release(known);
			}
		}

		private static int CaptureDirty(IReadOnlyList<IDataShard> shards, NativeBitArray snapshot)
		{
			var blobCount = 0;
			var count = shards.Count;

			for (var i = 0; i < count; i++)
			{
				if (!shards[i].IsDirty)
					continue;

				snapshot.Set(i, true);
				blobCount++;
			}

			return blobCount;
		}

		/// <summary>Ordered comparison — record order is stable for an unchanged store.</summary>
		private static bool MatchesInOrder(ReadOnlySpan<SerializableGuid> persisted, IReadOnlyList<IDataShard> shards)
		{
			for (var i = 0; i < persisted.Length; i++)
				if (persisted[i].Equals(shards[i].Identifier) == false)
					return false;

			return true;
		}

		// A layout that cannot report its membership is assumed to hold nothing, which is safe but
		// costs a full write on every save — silently, and only for layouts outside this package.
		// Trusting it instead would trade that cost for saves that fail to load, so the choice is
		// made for correctness and announced each time a manager is built over such a layout (in the
		// editor and development builds), while the author can still act on it.
		[Conditional("UNITY_EDITOR"), Conditional("DEVELOPMENT_BUILD")]
		private static void WarnIfIncrementalWithoutMembership(object layout, bool requiresFullSnapshot)
		{
			if (requiresFullSnapshot || layout is IIncrementalSaveLayout)
				return;

			UnityEngine.Debug.LogWarning(
				$"{layout.GetType().Name} saves incrementally but does not implement IIncrementalSaveLayout, so " +
				"SaveManager cannot tell whether a clean shard's blob is still on storage and has to write every " +
				"shard on every save. Implementing it restores incremental writes; leaving it unimplemented is " +
				"safe, only slower.");
		}

		#endregion

		#region Envelope

		private readonly struct EnvelopeCacheEntry
		{
			public readonly WeakReference<ShardStore> Store;
			public readonly int Generation;
			public readonly SaveEnvelope Envelope;

			public EnvelopeCacheEntry(ShardStore store, int generation, in SaveEnvelope envelope)
			{
				Store = new WeakReference<ShardStore>(store);
				Generation = generation;
				Envelope = envelope;
			}
		}

		/// <summary>
		/// Returns a valid envelope for the shard set. ShardStore inputs are cached per
		/// slot (the cache owns the pooled arrays); other inputs are rebuilt every save
		/// and <paramref name="releaseAfterSave"/> tells the caller to return the arrays.
		/// </summary>
		private SaveEnvelope GetOrBuildEnvelope(string slot, IReadOnlyList<IDataShard> shards, out bool releaseAfterSave)
		{
			if (shards is ShardStore store)
			{
				releaseAfterSave = false;

				if (_envelopeCache.TryGetValue(slot, out var entry)
					&& entry.Store.TryGetTarget(out var cachedStore)
					&& ReferenceEquals(cachedStore, store)
					&& entry.Generation == store.Generation)
					return entry.Envelope;

				var envelope = BuildEnvelope(shards);

				if (_envelopeCache.Remove(slot, out var stale))
					ReleaseEnvelope(stale.Envelope);

				_envelopeCache[slot] = new EnvelopeCacheEntry(store, store.Generation, envelope);
				return envelope;
			}

			releaseAfterSave = true;
			return BuildEnvelope(shards);
		}

		private static SaveEnvelope BuildEnvelope(IReadOnlyList<IDataShard> shards)
		{
			var count = shards.Count;
			var typeLookup = DictionaryPool<Type, int>.Get();
			var types = ListPool<SerializedType>.Get();
			var records = ArrayPool<ShardRecord>.Shared.Rent(count);

			try
			{
				for (var i = 0; i < count; i++)
				{
					var shard = shards[i];
					var type = shard.GetType();

					if (!typeLookup.TryGetValue(type, out var typeIndex))
					{
						typeIndex = types.Count;
						typeLookup[type] = typeIndex;
						types.Add(SerializedTypeHelper.Describe(type));
					}

					records[i] = new ShardRecord
					{
						Id = shard.Identifier,
						TypeIndex = typeIndex
					};
				}

				var typeArray = ArrayPool<SerializedType>.Shared.Rent(types.Count);

				for (var i = 0; i < types.Count; i++)
					typeArray[i] = types[i];

				return SaveEnvelope.Create(types.Count, typeArray, count, records);
			}
			catch
			{
				ArrayPool<ShardRecord>.Shared.Return(records);
				throw;
			}
			finally
			{
				DictionaryPool<Type, int>.Release(typeLookup);
				ListPool<SerializedType>.Release(types);
			}
		}

		private static void ReleaseEnvelope(in SaveEnvelope envelope)
		{
			if (envelope.RecordsArray != null)
				ArrayPool<ShardRecord>.Shared.Return(envelope.RecordsArray);

			// SerializedType holds string references — clear so the pool doesn't pin them.
			if (envelope.TypesArray != null)
				ArrayPool<SerializedType>.Shared.Return(envelope.TypesArray, clearArray: true);
		}

		#endregion

		#region Serialize/Deserialize cores (shared by both pipelines)

		// Span locals are forbidden in async methods, so the hot loops live in these
		// sync helpers and the async pipelines call them between thread switches.
		/// <summary>
		/// Serializes the captured shards into the arena, leaving the layout's reservations empty.
		/// </summary>
		/// <remarks>
		/// The gaps are advanced over rather than written, so the shard lands at its final address
		/// and the layout fills the space in front of it afterwards. Recorded offsets stay
		/// <b>absolute</b> within the arena, which is what lets a layout reach a blob's prefix by
		/// subtracting from its offset; a layout that writes offsets into a file where they are
		/// payload-relative subtracts the header itself.
		/// </remarks>
		private static void SerializeBlobs(ISerializer serializer, IReadOnlyList<IDataShard> shards,
			NativeBitArray snapshot, IArenaWriter arena, Span<ShardBlobRange> ranges,
			int header, int blobPrefix, CancellationToken cancellation)
		{
			var index = 0;
			var count = shards.Count;

			Reserve(arena, header);

			for (var i = 0; i < count; i++)
			{
				if (!snapshot.IsSet(i))
					continue;

				cancellation.ThrowIfCancellationRequested();

				Reserve(arena, blobPrefix);

				var shard = shards[i];
				var before = arena.WrittenLength;
				serializer.Serialize(shard, shard.GetType(), arena);
				ranges[index++] = new ShardBlobRange(shard.Identifier, before, arena.WrittenLength - before);
			}
		}

		/// <summary>Advances the arena over <paramref name="bytes"/> without writing them.</summary>
		private static void Reserve(IArenaWriter arena, int bytes)
		{
			if (bytes <= 0)
				return;

			arena.GetSpan(bytes);
			arena.Advance(bytes);
		}

		/// <summary>
		/// Per envelope type: either resolve the CLR type + current schema version, or —
		/// when a blob migration chain starts at the stored state — defer resolution
		/// entirely to the chain (the stored CLR type may no longer exist). E4: one
		/// GetVersion per type, not per record. All arrays are pooled; release via
		/// <see cref="ReleaseResolved"/>.
		/// </summary>
		private static void ResolveTypes(in SaveEnvelope envelope, MigrationRegistry migrations,
			out Type[] types, out int[] currentVersions, out bool[] needsMigration)
		{
			var count = envelope.TypeCount;
			types = ArrayPool<Type>.Shared.Rent(count);
			currentVersions = ArrayPool<int>.Shared.Rent(count);
			needsMigration = ArrayPool<bool>.Shared.Rent(count);

			for (var i = 0; i < count; i++)
			{
				ref readonly var stored = ref envelope.Types[i];

				if (migrations != null && migrations.HasMigration(stored.TypeName, stored.SchemaVersion))
				{
					needsMigration[i] = true;
					types[i] = null;
					currentVersions[i] = 0;
					continue;
				}

				needsMigration[i] = false;
				types[i] = SerializedTypeHelper.Resolve(stored);
				currentVersions[i] = ShardSchemaHelper.GetVersion(types[i]);
			}
		}

		// The array is rented: only the first entries, one per stored type, are this load's.
		private static bool AnyMigrated(bool[] needsMigration, int typeCount)
			=> Array.IndexOf(needsMigration, true, 0, typeCount) >= 0;

		// A timeout inside a storage is an OperationCanceledException too, but the caller didn't ask for it.
		private static bool IsCancellation(Exception exception, CancellationToken cancellation)
			=> exception is OperationCanceledException && cancellation.IsCancellationRequested;

		private static void ReleaseResolved(Type[] types, int[] currentVersions, bool[] needsMigration)
		{
			ArrayPool<Type>.Shared.Return(types, clearArray: true);
			ArrayPool<int>.Shared.Return(currentVersions);
			ArrayPool<bool>.Shared.Return(needsMigration);
		}

		private static IDataShard[] DeserializeCore(ISerializer serializer, MigrationRegistry migrations,
			in SaveEnvelope envelope, ReadOnlySpan<byte> payload, ReadOnlySpan<ShardBlobRange> ranges,
			Type[] types, int[] currentVersions, bool[] needsMigration, CancellationToken cancellation)
		{
			var count = envelope.RecordCount;

			if (ranges.Length < count)
				throw new InvalidOperationException($"Layout returned {ranges.Length} blob ranges for {count} envelope records.");

			var shards = new IDataShard[count];

			for (var i = 0; i < count; i++)
			{
				cancellation.ThrowIfCancellationRequested();

				ref readonly var record = ref envelope.Records[i];
				ref readonly var range = ref ranges[i];
				var blob = payload.Slice(range.Offset, range.Length);
				var typeIndex = record.TypeIndex;
				
				if (record.Id != range.Id)
					throw new SaveCorruptedException($"Layout is corrupted. Expected {range.Id}({envelope.Types[typeIndex]}), got {record.Id}({envelope.Types[record.TypeIndex]}).",
						SaveCorruptedExceptionReason.CorruptedLayout);

				if (needsMigration[typeIndex])
				{
					var stored = envelope.Types[typeIndex];
					using var migrated = migrations.MigrateToLatest(blob, stored.TypeName, stored.SchemaVersion, out var finalType);
					shards[i] = (IDataShard)serializer.Deserialize(migrated.WrittenSpan, finalType);
				}
				else
				{
					var storedVersion = envelope.Types[typeIndex].SchemaVersion;
					var currentVersion = currentVersions[typeIndex];

					if (storedVersion > currentVersion)
						throw new SaveCorruptedException(
							$"Data version ({storedVersion}) exceeds schema version ({currentVersion}) for " +
							$"{types[typeIndex].Name}: a newer build wrote this save.",
							SaveCorruptedExceptionReason.UnsupportedVersion);

					shards[i] = (IDataShard)serializer.Deserialize(blob, types[typeIndex]);
				}
			}

			return shards;
		}

		#endregion

		// Deliberately NOT [Conditional]: this validates caller input on a public entry point. A null
		// slot that survives to the storage layer fails there in a backend-specific way that says
		// nothing about the actual mistake. One null check per save is not a cost worth stripping.
		// The layout then refuses names it can't store unambiguously (ISaveLayout.ValidateSlot).
		private void EnsureSlotIsValid(string slot)
		{
			if (string.IsNullOrEmpty(slot))
				throw new ArgumentNullException(nameof(slot));

			_pipeline.ValidateSlot(slot);
		}
		
		/// <summary>The slot a list was last loaded into or saved from. A class: the weak table's value.</summary>
		private sealed class LastSlot
		{
			public string Slot;
		}

		private interface IPipeline : IDisposable
		{
			bool RequiresFullSnapshot { get; }

			/// <summary>The layout's membership capability, or null when it has none.</summary>
			IIncrementalSaveLayout Incremental { get; }

			/// <summary>The layout's version capability, or null when it has none.</summary>
			IVersionedSaveLayout Versions { get; }

			/// <summary>The layout's metadata capability, or null when it has none.</summary>
			ISlotMetadataLayout Metadata { get; }

			/// <summary>The layout's leftover clean-up, or null when it has none.</summary>
			ICleanableSaveLayout Cleanup { get; }

			/// <summary>The layout's synchronous write, or null when it has none.</summary>
			ISynchronousSaveLayout Synchronous { get; }

			/// <summary><see cref="SaveAsync"/> on the calling thread, through <see cref="Synchronous"/>.</summary>
			bool SaveImmediately(string slot, string keepPreviousAs, in SaveEnvelope envelope,
				IReadOnlyList<IDataShard> shards, NativeBitArray snapshot, int blobCount);

			void ValidateSlot(string slot);

			/// <summary>Writes the save, keeping the previous one as <paramref name="keepPreviousAs"/> when given; returns whether one was kept.</summary>
			BoolTask SaveAsync(string slot, string keepPreviousAs, SaveEnvelope envelope, IReadOnlyList<IDataShard> shards, NativeBitArray snapshot, int blobCount, CancellationToken cancellation);

			/// <summary>
			/// Loads the live save, or the version <paramref name="version"/> when given. A failure is in the
			/// result; only a cancelled <paramref name="cancellation"/> throws.
			/// </summary>
			LoadResultTask LoadAsync(string slot, string version, MigrationRegistry migrations, CancellationToken cancellation);
			BoolTask ExistsAsync(string slot, CancellationToken cancellation);
			TaskType DeleteAsync(string slot, CancellationToken cancellation);
		}

		private sealed class UnmanagedPipeline : IPipeline
		{
			private readonly ISerializer _serializer;
			private readonly ISaveLayout _layout;

			// Per-slot arena sizing: start each save at the previous payload size so the
			// steady state never grows mid-serialization. Saves to different slots run at once
			// under safe concurrency, and an operation started off the main thread stays there.
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
			private readonly ConcurrentDictionary<string, int> _arenaSizeHints = new();
#else
			private readonly Dictionary<string, int> _arenaSizeHints = new();
#endif

			// Per-slot range arrays, reused across saves. Unmanaged, so every exit path — Dispose,
			// DeleteAsync, growth — has to release the old one. Only the slot's own operation
			// (serialized by SlotGate) touches its entry; other slots' entries change beside it.
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
			private readonly ConcurrentDictionary<string, NativeArray<ShardBlobRange>> _rangeBuffers = new();
#else
			private readonly Dictionary<string, NativeArray<ShardBlobRange>> _rangeBuffers = new();
#endif

			// Resolved once: the cast is a type test per save otherwise, and the answer cannot change.
			private readonly IIncrementalSaveLayout _incremental;
			private readonly IVersionedSaveLayout _versions;
			private readonly ISlotMetadataLayout _metadata;
			private readonly ICleanableSaveLayout _cleanup;
			private readonly ISynchronousSaveLayout _synchronous;

			// Null outside the Editor and for layouts that write every shard anyway.
			private readonly DirtyCheck _dirtyCheck;

			public UnmanagedPipeline(ISerializer serializer, ISaveLayout layout)
			{
				_serializer = serializer;
				_layout = layout;
				_incremental = layout as IIncrementalSaveLayout;
				_versions = layout as IVersionedSaveLayout;
				_metadata = layout as ISlotMetadataLayout;
				_cleanup = layout as ICleanableSaveLayout;
				_synchronous = layout as ISynchronousSaveLayout;

				_dirtyCheck = DirtyCheck.CreateFor(_incremental, layout.RequiresFullSnapshot);

				WarnIfIncrementalWithoutMembership(layout, layout.RequiresFullSnapshot);
			}

			public bool RequiresFullSnapshot => _layout.RequiresFullSnapshot;

			public IIncrementalSaveLayout Incremental => _incremental;

			public IVersionedSaveLayout Versions => _versions;

			public ISlotMetadataLayout Metadata => _metadata;

			public ICleanableSaveLayout Cleanup => _cleanup;

			public ISynchronousSaveLayout Synchronous => _synchronous;

			public void ValidateSlot(string slot) => _layout.ValidateSlot(slot);

			public async BoolTask SaveAsync(string slot, string keepPreviousAs, SaveEnvelope envelope, IReadOnlyList<IDataShard> shards,
				NativeBitArray snapshot, int blobCount, CancellationToken cancellation)
			{
				var background = _serializer.SupportsBackgroundSerialization && PersistenceTask.HasThreadPool;
				NativeListBufferWriter arena = RentArena(slot, envelope, blobCount, out NativeArray<ShardBlobRange> ranges,
					out int header, out int blobPrefix);

				try
				{
					if (background)
						await PersistenceTask.SwitchToThreadPool();

					Serialize(_serializer, shards, snapshot, arena, ranges, header, blobPrefix, cancellation);
					_dirtyCheck?.OnSerialized(slot, _serializer, shards, snapshot, arena.AsArray().AsReadOnlySpan(),
						ranges.AsReadOnlySpan());

					// Layouts/storages may touch Unity APIs — hand off from the main thread.
					if (background)
						await PersistenceTask.SwitchToMainThread(cancellation);

					_arenaSizeHints[slot] = arena.WrittenLength;

					if (keepPreviousAs == null)
					{
						await _layout.WriteAsync(slot, envelope, arena.AsArray(), ranges, cancellation);
						return false;
					}

					return await _versions.WriteKeepingPreviousAsync(new LayoutWrite
					{
						Slot = slot,
						KeepPreviousAs = keepPreviousAs,
						Envelope = envelope,
						Payload = arena.AsArray(),
						Ranges = ranges
					}, cancellation);
				}
				finally
				{
					// Exception-safe affinity restore: the caller must never resume on a
					// pool thread, whatever the failure path was. No cancellation token —
					// the restore has to run even when the save was cancelled.
					if (background && !PersistenceTask.IsMainThread)
						await PersistenceTask.SwitchToMainThread();

					// `ranges` is owned by _rangeBuffers, not by this save.
					arena.Dispose();
				}
			}

			public bool SaveImmediately(string slot, string keepPreviousAs, in SaveEnvelope envelope,
				IReadOnlyList<IDataShard> shards, NativeBitArray snapshot, int blobCount)
			{
				NativeListBufferWriter arena = RentArena(slot, envelope, blobCount, out NativeArray<ShardBlobRange> ranges,
					out int header, out int blobPrefix);

				try
				{
					// On this thread, never the pool: coming back from it would need a thread this save may not get.
					Serialize(_serializer, shards, snapshot, arena, ranges, header, blobPrefix, CancellationToken.None);
					_dirtyCheck?.OnSerialized(slot, _serializer, shards, snapshot, arena.AsArray().AsReadOnlySpan(),
						ranges.AsReadOnlySpan());
					_arenaSizeHints[slot] = arena.WrittenLength;

					return _synchronous.Write(new LayoutWrite
					{
						Slot = slot,
						KeepPreviousAs = keepPreviousAs,
						Envelope = envelope,
						Payload = arena.AsArray(),
						Ranges = ranges
					});
				}
				finally
				{
					// `ranges` is owned by _rangeBuffers, not by this save.
					arena.Dispose();
				}
			}

			/// <summary>
			/// The save's arena, with the space the layout wants in front of the data (asked for before anything is
			/// serialized, so the shards are written into their final position: what removes the payload copy), and the
			/// slot's range array.
			/// </summary>
			private NativeListBufferWriter RentArena(string slot, in SaveEnvelope envelope, int blobCount,
				out NativeArray<ShardBlobRange> ranges, out int header, out int blobPrefix)
			{
				header = _layout.HeaderReservation(envelope, blobCount);
				blobPrefix = _layout.BlobReservation;
				int reserved = header + blobCount * blobPrefix;
				int capacity = Math.Max(ArenaCapacity(slot, blobCount), reserved + 1);

				// One arena per save. The range array is kept per slot and reused.
				ranges = RentRanges(slot, blobCount);
				return new NativeListBufferWriter(capacity, Allocator.Persistent);
			}

			/// <summary>
			/// A range array for this slot, sized to <paramref name="blobCount"/>.
			/// </summary>
			/// <remarks>
			/// Kept per slot and grown on demand rather than allocated per save. The returned value
			/// is a <c>GetSubArray</c> view trimmed to the exact count, because layouts read
			/// <c>ranges.Length</c> as the blob count — handing back the whole capacity would make a
			/// shrinking save write stale ranges. Released in <see cref="Dispose"/> and whenever the
			/// slot is deleted.
			/// </remarks>
			private NativeArray<ShardBlobRange> RentRanges(string slot, int blobCount)
			{
				if (_rangeBuffers.TryGetValue(slot, out var buffer) && buffer.Length >= blobCount)
					return buffer.GetSubArray(0, blobCount);

				if (buffer.IsCreated)
					buffer.Dispose();

				buffer = new NativeArray<ShardBlobRange>(Math.Max(blobCount, 4), Allocator.Persistent);
				_rangeBuffers[slot] = buffer;

				return buffer.GetSubArray(0, blobCount);
			}

			private void ReleaseRanges(string slot)
			{
				if (_rangeBuffers.Remove(slot, out var buffer) && buffer.IsCreated)
					buffer.Dispose();
			}

			public async LoadResultTask LoadAsync(string slot, string version, MigrationRegistry migrations, CancellationToken cancellation)
			{
				SaveLayoutResult result;

				try
				{
					result = version == null
						? await _layout.ReadAsync(slot, Allocator.Persistent, cancellation)
						: await _versions.ReadVersionAsync(slot, version, Allocator.Persistent, cancellation);
				}
				catch (Exception exception) when (IsCancellation(exception, cancellation) == false)
				{
					return LoadResult.FromException(exception, LoadStatus.StorageFailed);
				}

				try
				{
					ResolveTypes(result.Envelope, migrations, out var types, out var currentVersions, out var needsMigration);
					var background = _serializer.SupportsBackgroundSerialization && PersistenceTask.HasThreadPool;

					try
					{
						if (background)
							await PersistenceTask.SwitchToThreadPool();

						IDataShard[] shards = Deserialize(_serializer, migrations, result, types, currentVersions,
							needsMigration, cancellation);
						_dirtyCheck?.OnLoaded(_serializer, shards);

						return new LoadResult(shards, AnyMigrated(needsMigration, result.Envelope.TypeCount), result.RecoveredFromCrash);
					}
					finally
					{
						if (background && !PersistenceTask.IsMainThread)
							await PersistenceTask.SwitchToMainThread();

						ReleaseResolved(types, currentVersions, needsMigration);
					}
				}
				catch (Exception exception) when (IsCancellation(exception, cancellation) == false)
				{
					return LoadResult.FromException(exception, LoadStatus.DeserializationFailed);
				}
				finally
				{
					result.Dispose();
				}
			}

			public BoolTask ExistsAsync(string slot, CancellationToken cancellation)
			{
				return _layout.ExistsAsync(slot, cancellation);
			}

			public TaskType DeleteAsync(string slot, CancellationToken cancellation)
			{
				_arenaSizeHints.Remove(slot);
				ReleaseRanges(slot);

				return _layout.DeleteAsync(slot, cancellation);
			}

			private int ArenaCapacity(string slot, int blobCount)
			{
				if (blobCount == 0)
					return 1;

				if (_arenaSizeHints.TryGetValue(slot, out int previous) == false)
					return MinArenaCapacity;

				// A little more than last time: a save grows by a few bytes far more often than by a lot, and an
				// arena one byte short doubles.
				long capacity = previous + previous / 16L + ArenaSlack;
				return (int)Math.Min(Math.Max(capacity, MinArenaCapacity), int.MaxValue);
			}

			private static void Serialize(ISerializer serializer, IReadOnlyList<IDataShard> shards,
				NativeBitArray snapshot, NativeListBufferWriter arena, NativeArray<ShardBlobRange> ranges,
				int header, int blobPrefix, CancellationToken cancellation)
			{
				SerializeBlobs(serializer, shards, snapshot, arena, ranges.AsSpan(), header, blobPrefix, cancellation);
			}

			private static IDataShard[] Deserialize(ISerializer serializer, MigrationRegistry migrations,
				in SaveLayoutResult result, Type[] types, int[] currentVersions, bool[] needsMigration, CancellationToken cancellation)
			{
				return DeserializeCore(serializer, migrations, result.Envelope,
					result.Payload.AsReadOnlySpan(), result.Ranges.AsReadOnlySpan(),
					types, currentVersions, needsMigration, cancellation);
			}

			public void Dispose()
			{
				_arenaSizeHints.Clear();

				// Unmanaged and reused across saves, so nothing else will collect them. Pairs, not
				// Values: a concurrent dictionary's Values copies into a new list.
				foreach (var pair in _rangeBuffers)
					if (pair.Value.IsCreated)
						pair.Value.Dispose();

				_rangeBuffers.Clear();
				_layout.Dispose();
			}
		}

		private sealed class ManagedPipeline : IPipeline
		{
			private readonly ISerializer _serializer;
			private readonly IManagedSaveLayout _layout;

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
			private readonly ConcurrentDictionary<string, int> _arenaSizeHints = new();
#else
			private readonly Dictionary<string, int> _arenaSizeHints = new();
#endif

			private readonly IIncrementalSaveLayout _incremental;
			private readonly DirtyCheck _dirtyCheck;

			public ManagedPipeline(ISerializer serializer, IManagedSaveLayout layout)
			{
				_serializer = serializer;
				_layout = layout;
				_incremental = layout as IIncrementalSaveLayout;

				_dirtyCheck = DirtyCheck.CreateFor(_incremental, layout.RequiresFullSnapshot);

				WarnIfIncrementalWithoutMembership(layout, layout.RequiresFullSnapshot);
			}

			public bool RequiresFullSnapshot => _layout.RequiresFullSnapshot;

			public IIncrementalSaveLayout Incremental => _incremental;

			// No managed layout keeps versions or metadata yet (no shipped implementation at all).
			public IVersionedSaveLayout Versions => null;

			public ISlotMetadataLayout Metadata => null;

			public ICleanableSaveLayout Cleanup => null;

			// No managed layout writes synchronously yet.
			public ISynchronousSaveLayout Synchronous => null;

			public bool SaveImmediately(string slot, string keepPreviousAs, in SaveEnvelope envelope,
				IReadOnlyList<IDataShard> shards, NativeBitArray snapshot, int blobCount)
				=> throw new NotSupportedException("[SaveManager] Managed layouts can't save synchronously.");

			public void ValidateSlot(string slot) => SlotVersionNames.ThrowIfReservedSlot(slot);

			public async BoolTask SaveAsync(string slot, string keepPreviousAs, SaveEnvelope envelope, IReadOnlyList<IDataShard> shards,
				NativeBitArray snapshot, int blobCount, CancellationToken cancellation)
			{
				var background = _serializer.SupportsBackgroundSerialization && PersistenceTask.HasThreadPool;
				var capacity = ArenaCapacity(slot, blobCount);

				var arena = new PooledArrayBufferWriter(capacity);
				var ranges = ArrayPool<ShardBlobRange>.Shared.Rent(blobCount);

				try
				{
					if (background)
						await PersistenceTask.SwitchToThreadPool();

					Serialize(_serializer, shards, snapshot, arena, ranges, blobCount, cancellation);
					_dirtyCheck?.OnSerialized(slot, _serializer, shards, snapshot, arena.WrittenSpan,
						ranges.AsSpan(0, blobCount));

					if (background)
						await PersistenceTask.SwitchToMainThread(cancellation);

					_arenaSizeHints[slot] = arena.WrittenLength;

					await _layout.WriteAsync(slot, envelope, arena.WrittenMemory,
						ranges.AsMemory(0, blobCount), cancellation);

					return false;
				}
				finally
				{
					if (background && !PersistenceTask.IsMainThread)
						await PersistenceTask.SwitchToMainThread();

					arena.Dispose();
					ArrayPool<ShardBlobRange>.Shared.Return(ranges);
				}
			}

			public async LoadResultTask LoadAsync(string slot, string version, MigrationRegistry migrations, CancellationToken cancellation)
			{
				ManagedSaveLayoutResult result;

				try
				{
					result = await _layout.ReadAsync(slot, cancellation);
				}
				catch (Exception exception) when (IsCancellation(exception, cancellation) == false)
				{
					return LoadResult.FromException(exception, LoadStatus.StorageFailed);
				}

				try
				{
					ResolveTypes(result.Envelope, migrations, out var types, out var currentVersions, out var needsMigration);
					var background = _serializer.SupportsBackgroundSerialization && PersistenceTask.HasThreadPool;

					try
					{
						if (background)
							await PersistenceTask.SwitchToThreadPool();

						IDataShard[] shards = Deserialize(_serializer, migrations, result, types, currentVersions,
							needsMigration, cancellation);
						_dirtyCheck?.OnLoaded(_serializer, shards);

						return new LoadResult(shards, AnyMigrated(needsMigration, result.Envelope.TypeCount), false);
					}
					finally
					{
						if (background && !PersistenceTask.IsMainThread)
							await PersistenceTask.SwitchToMainThread();

						ReleaseResolved(types, currentVersions, needsMigration);
					}
				}
				catch (Exception exception) when (IsCancellation(exception, cancellation) == false)
				{
					return LoadResult.FromException(exception, LoadStatus.DeserializationFailed);
				}
				finally
				{
					result.Dispose();
				}
			}

			public BoolTask ExistsAsync(string slot, CancellationToken cancellation)
			{
				return _layout.ExistsAsync(slot, cancellation);
			}

			public TaskType DeleteAsync(string slot, CancellationToken cancellation)
			{
				_arenaSizeHints.Remove(slot);
				return _layout.DeleteAsync(slot, cancellation);
			}

			private int ArenaCapacity(string slot, int blobCount)
			{
				if (blobCount == 0)
					return 1;

				return _arenaSizeHints.TryGetValue(slot, out var hint) ? Math.Max(hint, MinArenaCapacity) : MinArenaCapacity;
			}

			private static void Serialize(ISerializer serializer, IReadOnlyList<IDataShard> shards,
				NativeBitArray snapshot, PooledArrayBufferWriter arena, ShardBlobRange[] ranges, int blobCount, CancellationToken cancellation)
			{
				// IManagedSaveLayout has no reservation contract yet — no shipped implementation to
				// need one — so the managed path serializes with no gaps.
				SerializeBlobs(serializer, shards, snapshot, arena, ranges.AsSpan(0, blobCount),
					header: 0, blobPrefix: 0, cancellation);
			}

			private static IDataShard[] Deserialize(ISerializer serializer, MigrationRegistry migrations,
				in ManagedSaveLayoutResult result, Type[] types, int[] currentVersions, bool[] needsMigration, CancellationToken cancellation)
			{
				return DeserializeCore(serializer, migrations, result.Envelope,
					result.Payload.AsSpan(0, result.PayloadLength),
					result.Ranges.AsSpan(0, result.RangeCount),
					types, currentVersions, needsMigration, cancellation);
			}

			public void Dispose()
			{
				_arenaSizeHints.Clear();
				_layout.Dispose();
			}
		}

		/// <summary>
		/// Releases the manager and the whole chain under it (layout, storage, transforms).
		/// </summary>
		/// <remarks>
		/// <para>
		/// Safe to call while saves, loads or deletes are still running, which is what happens when
		/// play mode stops or a scene unloads mid-save. Those operations run to completion on the
		/// resources they started with, and the release happens when the last of them returns. That
		/// release runs on the main thread (storages may call main-thread-only Unity APIs, such as
		/// <c>PlayerPrefs.Save</c>), and an exception from it is logged rather than thrown, since it
		/// would otherwise surface from an operation that succeeded.
		/// </para>
		/// <para>
		/// With nothing in flight the release happens here, on the calling thread, and an exception
		/// from it reaches the caller.
		/// </para>
		/// <para>
		/// After this call every new operation throws <see cref="ObjectDisposedException"/>. Calling
		/// it again does nothing.
		/// </para>
		/// </remarks>
		public void Dispose()
		{
			if (Interlocked.Exchange(ref _isDisposed, 1) != 0)
				return;

			if (Volatile.Read(ref _operationsInFlight) == 0)
				ReleaseResources();
		}

		// Counts first and checks second, so it cannot slip between Dispose's two steps: either
		// Dispose sees this operation and leaves the release to it, or this sees the flag and
		// backs out without having touched anything.
		private void EnterOperation()
		{
			Interlocked.Increment(ref _operationsInFlight);

			if (Volatile.Read(ref _isDisposed) == 0)
				return;

			LeaveOperation();
			throw new ObjectDisposedException(nameof(SaveManager));
		}

		private void LeaveOperation()
		{
			if (Interlocked.Decrement(ref _operationsInFlight) == 0 && Volatile.Read(ref _isDisposed) != 0)
				ReleaseDeferred();
		}

		// The release a Dispose left to the last operation. That operation may finish on a pool
		// thread (a caller that started it off the main thread keeps it there), while the chain's
		// Dispose may touch main-thread-only Unity APIs, so the release hops first. It runs from
		// the operation's finally, so a failure is logged: thrown, it would turn a completed
		// operation into a failed one.
		private void ReleaseDeferred()
		{
			if (PersistenceTask.IsMainThread)
			{
				ReleaseAndLog();
				return;
			}

#if PERSISTENCE_HAS_UNITASK
			Cysharp.Threading.Tasks.UniTaskExtensions.Forget(ReleaseOnMainThreadAsync());
#else
			// Never faults: the hop takes no token and ReleaseAndLog catches.
			_ = ReleaseOnMainThreadAsync();
#endif
		}

		private async TaskType ReleaseOnMainThreadAsync()
		{
			await PersistenceTask.SwitchToMainThread();
			ReleaseAndLog();
		}

		private void ReleaseAndLog()
		{
			try
			{
				ReleaseResources();
			}
			catch (Exception exception)
			{
				UnityEngine.Debug.LogException(exception);
			}
		}

		private static void ThrowIfNull(ISerializer serializer, object layout)
		{
			if (serializer == null)
				throw new ArgumentNullException(nameof(serializer));

			if (layout == null)
				throw new ArgumentNullException(nameof(layout));
		}

		// Never [Conditional]: a call on a disposed manager is caller input on a public entry point.
		private void ThrowIfDisposed()
		{
			if (Volatile.Read(ref _isDisposed) != 0)
				throw new ObjectDisposedException(nameof(SaveManager));
		}

		// Reached from Dispose or from the last operation to leave, possibly both at once on
		// different threads: the exchange lets exactly one of them through.
		private void ReleaseResources()
		{
			if (Interlocked.Exchange(ref _isReleased, 1) != 0)
				return;

			foreach (var pair in _envelopeCache)
				ReleaseEnvelope(pair.Value.Envelope);

			_envelopeCache.Clear();
			_slotOrigins.Clear();
			_slotGate.Dispose();
			_pipeline.Dispose();
		}
	}
}
