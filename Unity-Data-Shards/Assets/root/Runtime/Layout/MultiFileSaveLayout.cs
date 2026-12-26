using System;
using System.Buffers.Binary;
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
using System.Collections.Concurrent;
#endif
using System.Collections.Generic;
using System.Threading;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using SaveLayoutTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
using EnvelopeFilesTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.MultiFileSaveLayout.ShardFile[]>;
using SlotMetadataTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.SlotMetadata>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using SaveLayoutTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
using EnvelopeFilesTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.MultiFileSaveLayout.ShardFile[]>;
using SlotMetadataTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.SlotMetadata>;
#endif
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Threading;
using Saesentsessis.Persistence.Utils;
using Unity.Collections;
using UnityEngine.Pool;

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// Incremental layout: one envelope file per slot (key = <c>slot</c>) plus one file per shard. Only
	/// dirty shards' files are written on save, and the envelope is written LAST as the commit point.
	/// Each shard file is framed as <c>[xxHash3-64:8][blob bytes]</c>, so per-file corruption throws
	/// <see cref="SaveCorruptedException"/>, mirroring the envelope's own checksum gate.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>A save is all-or-nothing.</b> A shard file is never overwritten: a rewritten shard goes to a
	/// new key, <c>slot/&lt;32 hex id&gt;-&lt;8 hex generation&gt;</c>, and the envelope names the
	/// generation of every shard it commits (<see cref="ShardRecord.Generation"/>). Until the envelope
	/// is written, the previous envelope still names the previous, untouched files, so a crash at any
	/// point loads either the previous save or the new one, never a mix. Generation 0 is the plain
	/// <c>slot/&lt;32 hex id&gt;</c> key, which is how saves from before format v5 are read.
	/// </para>
	/// <para>
	/// The files a commit replaced (the previous generation of each rewritten shard, and the files of
	/// shards that left the slot) are deleted <i>after</i> the envelope is written: a crash in between
	/// leaves stray files, never an envelope pointing at missing ones. Stray files of either kind, and
	/// the new files of a save that crashed before its commit, are removed by a sweep on the first
	/// save of each slot after this layout was created, when the storage can list its keys
	/// (<see cref="IListableStorage"/>), and by <see cref="DeleteAsync"/>. Over a storage that can't
	/// list, such files stay until the slot is deleted. Until the clean-up, a save briefly holds two
	/// files for each shard it rewrote.
	/// </para>
	/// <para>
	/// <b>Kept versions</b> (<see cref="IVersionedSaveLayout"/>) are envelopes under
	/// <c>slot/&lt;version&gt;</c> that share the shard files: keeping, copying, renaming or restoring a
	/// version moves or copies one envelope, never a shard file, and a version costs only the shards that
	/// changed after it. A shard file is deleted once no envelope, live or kept, names it, and a new
	/// generation never reuses one a version still names. A slot's versions are found by listing the
	/// storage once per slot per instance; over a storage that can't list, only <c>old</c> is found
	/// that way, and versions made by this instance are known anyway.
	/// </para>
	/// <para>
	/// A slot this instance has neither read nor written is looked up once, on its first save: the
	/// previous envelope is read before the new one is written, so overwriting a slot without loading
	/// it (a new game into an old slot) still removes the old game's files.
	/// </para>
	/// <para>
	/// Over a storage whose synchronous members may run off the main thread
	/// (<see cref="ISynchronousStorage.CanRunOffMainThread"/>: <c>FileStorage</c>, also under a
	/// <c>TransformStorage</c>), a save writes all its files in one trip to the thread pool, and so do a load's reads
	/// and a clean-up's deletes. Over any other storage each file is awaited on its own, which in a game takes a
	/// frame or more per file.
	/// </para>
	/// <para>
	/// Slot names may contain <c>'/'</c>, but the last segment of a slot name may not look like a
	/// shard file's (32 hex characters, optionally followed by <c>-</c> and 8 more) or a version's
	/// (<see cref="SlotVersionNames"/>): such a slot could not be told apart from another slot's files.
	/// </para>
	/// <para>
	/// The membership this layout last saw on disk per slot also answers <see cref="GetPersistedIds"/>:
	/// a shard removed and later restored has no file left, and nothing about the shard itself says so.
	/// </para>
	/// </remarks>
	public sealed class MultiFileSaveLayout : ISaveLayout, IIncrementalSaveLayout, ISlotKeyMapper, IVersionedSaveLayout,
		ISlotMetadataLayout, ICleanableSaveLayout, ISynchronousSaveLayout
	{
		private const int HashPrefixSize = 8;

		// "<32 hex id>" for generation 0, "<32 hex id>-<8 hex generation>" otherwise.
		private const int IdHexLength = 32;
		private const int GenerationSuffixLength = 9;

		private readonly IStorage _storage;

		// What this layout last saw on disk per slot (from a read or a write): which shards, at which
		// generation, and which versions name which files. Lets a save know each shard's next generation
		// and the files a commit replaces without reading the previous envelope again. Operations on
		// different slots run concurrently, so under safe concurrency the table is a concurrent one; a
		// slot's own state is only touched by that slot's operation (one at a time per slot).
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private readonly ConcurrentDictionary<string, SlotState> _slots = new();
#else
		private readonly Dictionary<string, SlotState> _slots = new();
#endif

		private readonly SlotVersionCatalog _catalog = new();

		private readonly SlotMetadataFiles _metadata;

		public MultiFileSaveLayout(IStorage storage)
		{
			_storage = storage ?? throw new ArgumentNullException(nameof(storage));
			_metadata = new SlotMetadataFiles(_storage);
		}

		// Incremental by design: SaveManager passes only dirty blobs.
		public bool RequiresFullSnapshot => false;

		/// <inheritdoc />
		/// <remarks>
		/// Eight bytes before every blob, for the per-file checksum. Reserving them inside the arena
		/// is what lets a shard file be written without a copy: the hash goes into the gap and the
		/// gap plus its blob are already contiguous.
		/// </remarks>
		public int BlobReservation => HashPrefixSize;

		/// <inheritdoc />
		public bool SupportsSynchronous => StorageKeyOperations.AsSynchronous(_storage) != null;

		/// <inheritdoc />
		/// <remarks>Also refuses slot names whose last segment looks like a shard file's.</remarks>
		public void ValidateSlot(string slot)
		{
			ThrowIfSlotLooksLikeShardKey(slot);
			SlotVersionNames.ThrowIfReservedSlot(slot);
		}

		/// <inheritdoc />
		/// <remarks>
		/// Fills in <see cref="ShardRecord.Generation"/> of every record of <paramref name="envelope"/>
		/// (its record array is shared with the caller): rewritten shards get their previous generation
		/// plus one, the others keep theirs.
		/// </remarks>
		public async TaskType WriteAsync(string slot, SaveEnvelope envelope, NativeArray<byte> payload,
			NativeArray<ShardBlobRange> ranges, CancellationToken cancellation = default)
		{
			ValidateSlot(slot);

			var write = new LayoutWrite { Slot = slot, Envelope = envelope, Payload = payload, Ranges = ranges };
			await WriteCoreAsync(write, cancellation);
		}

		/// <inheritdoc />
		/// <remarks>
		/// The previous envelope becomes the version, and the shard files it names stay for as long as the
		/// version does.
		/// </remarks>
		public BoolTask WriteKeepingPreviousAsync(LayoutWrite write, CancellationToken cancellation = default)
		{
			ValidateSlot(write.Slot);
			SlotVersionNames.ThrowIfInvalid(write.KeepPreviousAs, nameof(write));

			return WriteCoreAsync(write, cancellation);
		}

		private async BoolTask WriteCoreAsync(LayoutWrite write, CancellationToken cancellation)
		{
			string slot = write.Slot;
			string keepPreviousAs = write.KeepPreviousAs;

			// A slot this instance has never seen may already hold files, from an earlier session or
			// another build. Reading its envelope and versions once tells this save which generations are
			// live, which are taken, and which files the commit replaces.
			await _catalog.ThrowIfBackupUnsupportedAsync(_storage, keepPreviousAs, cancellation);
			await PrepareAsync(slot, cancellation);
			var state = _slots[slot];

			var written = DictionaryPool<SerializableGuid, uint>.Get();
			var replaced = ListPool<ShardFile>.Get();
			var committed = false;

			try
			{
				PlanGenerations(slot, state, write.Envelope, write.Ranges, written, replaced);

				// What a kept version will name: the files of the envelope being replaced.
				var previousLive = keepPreviousAs != null && state.HasLive ? state.LiveFiles() : null;
				var kept = false;

				// The envelope is the only thing this layout materialises; every shard file is a view
				// into the arena the shards were serialized into.
				var envelopeBuffer = new NativeListBufferWriter(EnvelopeCodec.MaxEncodedSize(write.Envelope),
					Allocator.Persistent);

				try
				{
					PatientStorage background = PatientStorage.Over(_storage, cancellation);

					kept = background != null
						? await PersistenceTask.RunOnThreadPool(
							static state => WriteFiles(state.background, state.write, state.written,
								state.envelopeBuffer),
							(background, write, written, envelopeBuffer))
						: await WriteFilesAsync(write, written, envelopeBuffer, cancellation);
				}
				finally
				{
					envelopeBuffer.Dispose();
				}

				// Committed. Remembered before the clean-up: a failing delete must not leave this layout
				// believing the previous generations are still live.
				committed = true;
				RememberMembership(slot, write.Envelope);

				if (kept)
				{
					_catalog.Forget(slot);
					ReplaceVersion(state, keepPreviousAs, previousLive ?? Array.Empty<ShardFile>(), replaced);
				}

				// Strictly after the commit: a crash here leaves stray files, which the sweep removes;
				// deleting first would leave a committed envelope over missing files. Neither throws: the
				// save is done whatever the clean-up meets. Synchronous saves left theirs for this one.
				TakeDeferredDeletes(state, replaced);
				await DeleteUnreferencedAsync(slot, state, replaced);

				if (state.IsSwept == false)
					await SweepAsync(slot, state);

				// The metadata file follows in CommitMetadataAsync, which SaveManager calls next.
				return kept;
			}
			catch when (committed == false)
			{
				// A keeping write may have stopped after copying the previous envelope into the version
				// (StorageKeyOperations' fallback copies first): what the version names is unknown now.
				ForgetVersions(slot, state);
				throw;
			}
			finally
			{
				DictionaryPool<SerializableGuid, uint>.Release(written);
				ListPool<ShardFile>.Release(replaced);
			}
		}

		/// <summary>
		/// Writes the shard files and then the envelope, the commit; returns whether a previous envelope was kept.
		/// New keys only: nothing the previous envelope (or a version) names is touched before the commit.
		/// </summary>
		private static bool WriteFiles(ISynchronousStorage storage, in LayoutWrite write,
			Dictionary<SerializableGuid, uint> written, NativeListBufferWriter envelopeBuffer)
		{
			foreach (ShardBlobRange range in write.Ranges)
				storage.Write(BuildShardKey(write.Slot, range.Id, written[range.Id]),
					FrameShardFile(write.Payload, range));

			EncodeEnvelope(write.Envelope, envelopeBuffer);

			if (write.KeepPreviousAs != null)
				return storage.WriteKeepingPrevious(write.Slot, envelopeBuffer.AsArray(),
					SlotVersionNames.BuildKey(write.Slot, write.KeepPreviousAs));

			storage.Write(write.Slot, envelopeBuffer.AsArray());
			return false;
		}

		/// <summary><see cref="WriteFiles"/> over a storage whose operations have to be awaited one by one.</summary>
		private async BoolTask WriteFilesAsync(LayoutWrite write, Dictionary<SerializableGuid, uint> written,
			NativeListBufferWriter envelopeBuffer, CancellationToken cancellation)
		{
			foreach (ShardBlobRange range in write.Ranges)
				await _storage.WriteAsync(BuildShardKey(write.Slot, range.Id, written[range.Id]),
					FrameShardFile(write.Payload, range), cancellation);

			EncodeEnvelope(write.Envelope, envelopeBuffer);

			if (write.KeepPreviousAs != null)
				return await StorageKeyOperations.WriteKeepingPreviousAsync(_storage, write.Slot,
					envelopeBuffer.AsArray(), SlotVersionNames.BuildKey(write.Slot, write.KeepPreviousAs), cancellation);

			await _storage.WriteAsync(write.Slot, envelopeBuffer.AsArray(), cancellation);
			return false;
		}

		public SaveLayoutTask ReadAsync(string slot, Allocator allocator, CancellationToken cancellation = default)
			=> ReadEnvelopeKeyAsync(slot, slot, allocator, true, cancellation);

		/// <summary>Reads the envelope at <paramref name="envelopeKey"/> and the shard files it names.</summary>
		private async SaveLayoutTask ReadEnvelopeKeyAsync(string envelopeKey, string slot, Allocator allocator,
			bool isLive, CancellationToken cancellation)
		{
			string version = isLive ? null : envelopeKey[(slot.Length + 1)..];
			PatientStorage background = PatientStorage.Over(_storage, cancellation);

			SaveLayoutResult result = background != null
				? await PersistenceTask.RunOnThreadPool(
					static state => ReadFiles(state.background, state.envelopeKey, state.slot, state.version,
						state.allocator),
					(background, envelopeKey, slot, version, allocator))
				: await ReadFilesAsync(envelopeKey, slot, version, allocator, cancellation);

			// A read establishes what is on disk just as well as a write does, and it is what
			// makes the common load -> remove a shard -> save sequence self-cleaning.
			if (isLive)
				RememberMembership(slot, result.Envelope);

			_metadata.Observe(slot, version, result.Envelope);

			return result;
		}

		private static SaveLayoutResult ReadFiles(ISynchronousStorage storage, string envelopeKey, string slot,
			string version, Allocator allocator)
		{
			StorageReadResult envelopeRead = storage.TryRead(envelopeKey, Allocator.Persistent);
			SaveEnvelope envelope = TakeEnvelope(envelopeRead, slot, version);

			// Per-shard file sizes are unknown until read, so blobs are collected first
			// and gathered into the contiguous payload arena afterwards — one memcpy per
			// shard on load; saves stay zero-copy.
			var files = new NativeArray<byte>[envelope.RecordCount];

			try
			{
				for (int i = 0; i < files.Length; i++)
				{
					string key = BuildShardKey(slot, envelope.Records[i].Id, envelope.Records[i].Generation);
					files[i] = TakeShardFile(storage.TryRead(key, Allocator.Persistent), envelope, i, key, envelopeKey);
				}

				return Assemble(envelope, files, allocator, envelopeRead.RecoveredFromCrash);
			}
			finally
			{
				DisposeAll(files);
			}
		}

		/// <summary><see cref="ReadFiles"/> over a storage whose operations have to be awaited one by one.</summary>
		private async SaveLayoutTask ReadFilesAsync(string envelopeKey, string slot, string version,
			Allocator allocator, CancellationToken cancellation)
		{
			StorageReadResult envelopeRead =
				await _storage.TryReadAsync(envelopeKey, Allocator.Persistent, cancellation);
			SaveEnvelope envelope = TakeEnvelope(envelopeRead, slot, version);
			var files = new NativeArray<byte>[envelope.RecordCount];

			try
			{
				for (int i = 0; i < files.Length; i++)
				{
					string key = BuildShardKey(slot, envelope.Records[i].Id, envelope.Records[i].Generation);
					StorageReadResult read = await _storage.TryReadAsync(key, Allocator.Persistent, cancellation);
					files[i] = TakeShardFile(read, envelope, i, key, envelopeKey);
				}

				return Assemble(envelope, files, allocator, envelopeRead.RecoveredFromCrash);
			}
			finally
			{
				DisposeAll(files);
			}
		}

		/// <summary>Decodes an envelope just read and disposes its bytes; throws when there was none.</summary>
		private static SaveEnvelope TakeEnvelope(StorageReadResult read, string slot, string version)
		{
			if (read.Found == false)
				throw version == null
					? SaveNotFoundException.ForSlot(slot)
					: SaveNotFoundException.ForVersion(slot, version);

			try
			{
				return DecodeEnvelope(read.Data);
			}
			finally
			{
				read.Data.Dispose();
			}
		}

		/// <summary>
		/// The bytes of record <paramref name="index"/>'s file; throws when it can't be a shard file.
		/// </summary>
		private static NativeArray<byte> TakeShardFile(StorageReadResult read, in SaveEnvelope envelope, int index,
			string key, string envelopeKey)
		{
			SerializableGuid id = envelope.Records[index].Id;

			if (read.Found == false)
				throw new SaveCorruptedException(
					$"Shard file missing for record {index} ({id}, '{key}') in '{envelopeKey}'.",
					SaveCorruptedExceptionReason.MissingFile);

			int length = read.Data.Length;

			if (length >= HashPrefixSize)
				return read.Data;

			read.Data.Dispose();
			throw new SaveCorruptedException(
				$"Shard file for record {index} is {length} bytes — smaller than its {HashPrefixSize}-byte checksum " +
				"prefix.",
				SaveCorruptedExceptionReason.EnvelopeTruncated);
		}

		private static void DisposeAll(NativeArray<byte>[] files)
		{
			foreach (NativeArray<byte> file in files)
				if (file.IsCreated)
					file.Dispose();
		}

		public BoolTask ExistsAsync(string slot, CancellationToken cancellation = default)
			=> _storage.ExistsAsync(slot, cancellation);

		/// <remarks>
		/// <para>
		/// The order keeps a crash harmless. The slot's versions go first: a crash then leaves the save whole,
		/// short of some backups. The envelope, the commit point, goes next, so while it exists every file it
		/// names does too. The shard files go last; a crash before them leaves stray files, which the next
		/// delete or the listing sweep removes. Versions that outlived their slot would be taken for the next
		/// game's backups.
		/// </para>
		/// <para>
		/// Over a storage that can list, every version and shard file of the slot goes, of any generation, so
		/// files a corrupted or missing envelope can't name go too. Otherwise the files the envelope,
		/// <c>old</c> and the versions this instance knows name.
		/// </para>
		/// </remarks>
		public async TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
		{
			// Read before deleting: a storage that can't list only knows the shard files through it.
			var liveFiles = await TryReadEnvelopeFilesAsync(slot, cancellation);

			// Nothing of this slot is loadable any more; a stale membership would make the next save
			// try to delete files that are already gone.
			_slots.Remove(slot, out var state);
			_catalog.Forget(slot);
			_metadata.Forget(slot);

			var keys = ListPool<StorageKeyInfo>.Get();
			var doomed = ListPool<string>.Get();

			try
			{
				if (await TryListAsync(keys, cancellation))
				{
					foreach (var info in keys)
						if (SlotVersionCatalog.IsVersionKeyOf(info.Key, slot))
							doomed.Add(info.Key);

					doomed.Add(slot);

					foreach (var info in keys)
						if (IsShardKeyOf(info.Key, slot))
							doomed.Add(info.Key);

					await DeleteKeysAsync(doomed, cancellation);
					return;
				}
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
				ListPool<string>.Release(doomed);
			}

			var files = HashSetPool<ShardFile>.Get();
			var versions = HashSetPool<string>.Get();
			doomed = ListPool<string>.Get();

			try
			{
				AddAll(files, liveFiles);
				versions.Add(SlotVersionNames.Previous);

				// Files immediate saves replaced and no save deleted yet: only this list knows them here.
				if (state?.DeferredDeletes != null)
					foreach (var file in state.DeferredDeletes)
						files.Add(file);

				if (state?.Versions != null)
					foreach (var pair in state.Versions)
					{
						versions.Add(pair.Key);
						AddAll(files, pair.Value);
					}

				foreach (var version in versions)
				{
					var key = SlotVersionNames.BuildKey(slot, version);

					// Versions this instance doesn't know are read for their files, then deleted.
					if (state?.Versions == null || state.Versions.ContainsKey(version) == false)
						AddAll(files, await TryReadEnvelopeFilesAsync(key, cancellation));

					await _storage.DeleteAsync(key, cancellation);
					await _storage.DeleteAsync(SlotVersionNames.MetadataKey(slot, version), cancellation);
				}

				doomed.Add(slot);
				doomed.Add(SlotVersionNames.MetadataKey(slot));

				foreach (var file in files)
					doomed.Add(BuildShardKey(slot, file.Id, file.Generation));

				await DeleteKeysAsync(doomed, cancellation);
			}
			finally
			{
				ListPool<string>.Release(doomed);
				HashSetPool<ShardFile>.Release(files);
				HashSetPool<string>.Release(versions);
			}
		}

		#region Leftovers

		/// <inheritdoc />
		public IntTask DeleteStorageLeftoversAsync(CancellationToken cancellation = default)
			=> StorageKeyOperations.DeleteLeftoversAsync(_storage, cancellation);

		/// <inheritdoc />
		/// <remarks>
		/// Every slot with a shard file in the listing: a crash before a commit leaves the new files of the save
		/// it interrupted, and one after it the files the commit replaced. A slot's first save in a session
		/// sweeps them; a slot never saved again keeps them. None over a storage that can't list.
		/// </remarks>
		public async IntTask PopulateLeftoverSlotsAsync(IList<string> destination,
			CancellationToken cancellation = default)
		{
			if (destination == null)
				throw new ArgumentNullException(nameof(destination));

			var keys = ListPool<StorageKeyInfo>.Get();

			try
			{
				return await TryListAsync(keys, cancellation) ? CollectShardSlots(keys, destination) : 0;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
			}
		}

		/// <summary>
		/// Adds each slot that has a shard file in <paramref name="keys"/> once. Sorted first, so a slot's keys
		/// are next to each other and a slot's name is cut out of a key only when it is new.
		/// </summary>
		private int CollectShardSlots(List<StorageKeyInfo> keys, IList<string> destination)
		{
			keys.Sort(KeyOrder.Instance);

			int added = 0;
			string previous = null;
			int previousLength = 0;

			foreach (StorageKeyInfo info in keys)
			{
				string key = info.Key;
				int separator = key.LastIndexOf('/');

				if (separator <= 0 || IsShardSegment(key.AsSpan(separator + 1)) == false)
					continue;

				if (previous != null && key.AsSpan(0, separator).SequenceEqual(previous.AsSpan(0, previousLength)))
					continue;

				previous = key;
				previousLength = separator;

				if (IsValidSlot(key.AsSpan(0, separator)) == false)
					continue;

				destination.Add(key.Substring(0, separator));
				added++;
			}

			return added;
		}

		/// <inheritdoc />
		/// <remarks>
		/// <para>
		/// Lists the storage, reads the slot's envelope and every version's, and deletes each shard file of the
		/// slot none of them names. What this instance remembers is not trusted for it: the envelopes on
		/// storage decide. Only the records are read, not the type tables.
		/// </para>
		/// <para>
		/// A slot with an envelope that is there but can't be read (damaged, or refused by a decryption
		/// chain) is left alone: what it names can't be known, and its files may still matter to whoever
		/// recovers it. None over a storage that can't list.
		/// </para>
		/// </remarks>
		public async IntTask DeleteLeftoversAsync(string slot, CancellationToken cancellation = default)
		{
			ValidateSlot(slot);

			var keys = ListPool<StorageKeyInfo>.Get();
			var candidates = ListPool<string>.Get();
			var envelopes = ListPool<string>.Get();
			var referenced = HashSetPool<ShardFile>.Get();

			try
			{
				if (await TryListAsync(keys, cancellation) == false)
					return 0;

				envelopes.Add(slot);

				foreach (StorageKeyInfo info in keys)
				{
					if (IsShardKeyOf(info.Key, slot))
						candidates.Add(info.Key);
					else if (IsVersionEnvelopeKeyOf(info.Key, slot))
						envelopes.Add(info.Key);
				}

				if (candidates.Count == 0)
					return 0;

				foreach (string envelope in envelopes)
					if (await TryAddNamedFilesAsync(referenced, envelope, cancellation) == false)
						return 0;

				// A key that doesn't parse is kept: deleting by mistake is the mistake that can't be undone.
				for (int i = candidates.Count - 1; i >= 0; i--)
					if (TryParseShardFile(candidates[i], slot.Length + 1, out ShardFile file) == false
						|| referenced.Contains(file))
						candidates.RemoveAt(i);

				await DeleteKeysAsync(candidates, cancellation);
				return candidates.Count;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
				ListPool<string>.Release(candidates);
				ListPool<string>.Release(envelopes);
				HashSetPool<ShardFile>.Release(referenced);
			}
		}

		// A key's folder that this layout could never have written a slot under (a reserved last segment):
		// nothing of its own, so not cleaned. ValidateSlot's test without its exception.
		private static bool IsValidSlot(ReadOnlySpan<char> slot)
		{
			int separator = slot.LastIndexOf('/');
			return separator < 0 || (IsShardSegment(slot[(separator + 1)..]) == false
				&& SlotVersionNames.IsReservedSegment(slot[(separator + 1)..]) == false);
		}

		/// <summary>
		/// Adds the files the envelope at <paramref name="key"/> names; true when it is missing too. False when
		/// it exists but can't be read, so nothing of its slot may be deleted.
		/// </summary>
		private async BoolTask TryAddNamedFilesAsync(HashSet<ShardFile> destination, string key,
			CancellationToken cancellation)
		{
			StorageReadResult read;

			try
			{
				read = await _storage.TryReadAsync(key, Allocator.Persistent, cancellation);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception)
			{
				// A decryption chain refusing it, an I/O error: unreadable, as far as this is concerned.
				return false;
			}

			if (read.Found == false)
				return true;

			try
			{
				return TryAddRecordFiles(destination, read.Data);
			}
			finally
			{
				read.Dispose();
			}
		}

		// Synchronous: spans can't live in async methods. Reads only the records (EnvelopeCodec.ReadRecordBlock),
		// so nothing is allocated per envelope.
		private static bool TryAddRecordFiles(HashSet<ShardFile> destination, NativeArray<byte> data)
		{
			try
			{
				ReadOnlySpan<byte> span = data.AsReadOnlySpan();
				EnvelopeCodec.ValidateChecksum(span);

				ReadOnlySpan<byte> block = EnvelopeCodec.ReadRecordBlock(span, out int count, out bool isV4,
					out int consumed);

				if (consumed != span.Length)
					return false;

				for (int i = 0; i < count; i++)
				{
					ShardRecord record = EnvelopeCodec.RecordAt(block, i, isV4);
					destination.Add(new ShardFile(record.Id, record.Generation));
				}

				return true;
			}
			catch (SaveCorruptedException)
			{
				return false;
			}
		}

		/// <summary>
		/// Inverts <see cref="BuildShardKey"/> for the segment of <paramref name="key"/> at <paramref name="start"/>:
		/// the id's 32 hex digits in memory-byte order, and the optional <c>-</c> and 8-digit generation.
		/// </summary>
		private static unsafe bool TryParseShardFile(string key, int start, out ShardFile file)
		{
			file = default;
			ReadOnlySpan<char> segment = key.AsSpan(start);

			if (IsShardSegment(segment) == false)
				return false;

			SerializableGuid id = default;
			byte* bytes = (byte*)&id;

			for (int i = 0; i < 16; i++)
				bytes[i] = (byte)(HexValue(segment[2 * i]) << 4 | HexValue(segment[2 * i + 1]));

			uint generation = 0;

			if (segment.Length > IdHexLength)
				for (int i = IdHexLength + 1; i < segment.Length; i++)
					generation = generation << 4 | (uint)HexValue(segment[i]);

			file = new ShardFile(id, generation);
			return true;
		}

		// Only called on characters IsHex accepted.
		private static int HexValue(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

		/// <summary>
		/// Whether <paramref name="key"/> is a version envelope of exactly this slot (not a metadata file);
		/// allocates nothing.
		/// </summary>
		private static bool IsVersionEnvelopeKeyOf(string key, string slot)
			=> SlotVersionNames.TryGetVersionKey(key.AsSpan(), out ReadOnlySpan<char> owner,
					out ReadOnlySpan<char> name)
				&& owner.SequenceEqual(slot.AsSpan())
				&& SlotVersionNames.IsValid(name);

		#endregion

		#region Versions

		/// <inheritdoc />
		public SaveLayoutTask ReadVersionAsync(string slot, string version, Allocator allocator, CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfInvalid(version);

			return ReadEnvelopeKeyAsync(SlotVersionNames.BuildKey(slot, version), slot, allocator, false, cancellation);
		}

		/// <inheritdoc />
		/// <remarks>Sizes are the envelopes'; the shard files are shared.</remarks>
		public IntTask ListVersionsAsync(string slot, IList<SlotVersionInfo> destination, CancellationToken cancellation = default)
			=> _catalog.ListAsync(_storage, slot, destination, cancellation);

		/// <inheritdoc />
		/// <remarks>Copies one envelope; the copy shares the shard files.</remarks>
		public async BoolTask CopyVersionAsync(string slot, string from, string to, CancellationToken cancellation = default)
		{
			if (from != null)
				SlotVersionNames.ThrowIfInvalid(from, nameof(from));

			SlotVersionNames.ThrowIfInvalid(to, nameof(to));

			await _catalog.ThrowIfBackupUnsupportedAsync(_storage, to, cancellation);
			await PrepareAsync(slot, cancellation);
			var state = _slots[slot];
			var source = from == null ? slot : SlotVersionNames.BuildKey(slot, from);
			ShardFile[] files;

			try
			{
				files = from == null
					? state.LiveFiles()
					: await KnownOrReadVersionFilesAsync(slot, state, from, cancellation);

				if (await StorageKeyOperations.CopyAsync(_storage, source, SlotVersionNames.BuildKey(slot, to), cancellation) == false)
					return false;
			}
			catch
			{
				ForgetVersions(slot, state);
				throw;
			}

			_catalog.Forget(slot);
			await ReplaceVersionAndCollectAsync(slot, state, to, files);
			await _metadata.CopyAsync(slot, from, to, cancellation);
			return true;
		}

		/// <inheritdoc />
		/// <remarks>Moves one envelope; no shard file is touched.</remarks>
		public async BoolTask RenameVersionAsync(string slot, string from, string to, CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfInvalid(from, nameof(from));
			SlotVersionNames.ThrowIfInvalid(to, nameof(to));

			await _catalog.ThrowIfBackupUnsupportedAsync(_storage, to, cancellation);
			await PrepareAsync(slot, cancellation);
			var state = _slots[slot];
			ShardFile[] files;

			try
			{
				files = await KnownOrReadVersionFilesAsync(slot, state, from, cancellation);

				if (await StorageKeyOperations.MoveAsync(_storage, SlotVersionNames.BuildKey(slot, from),
						SlotVersionNames.BuildKey(slot, to), cancellation) == false)
					return false;
			}
			catch
			{
				// The fallback move writes the destination before deleting the source: either may hold it.
				ForgetVersions(slot, state);
				throw;
			}

			_catalog.Forget(slot);
			state.Versions.Remove(from);

			await ReplaceVersionAndCollectAsync(slot, state, to, files);
			await _metadata.RenameAsync(slot, from, to, cancellation);
			return true;
		}

		/// <inheritdoc />
		/// <remarks>
		/// <para>
		/// The version is read whole first, every shard file and its checksum included: a damaged or
		/// incomplete version is refused before anything changes. Then its envelope becomes the live one
		/// (a keeping write when <paramref name="keepPreviousAs"/> is given; naming the restored version
		/// there swaps the two). No shard file is copied.
		/// </para>
		/// <para>
		/// Until the slot is loaded again, <see cref="GetPersistedIds"/> reports nothing for it, so a save
		/// from shards loaded before the restore writes every shard instead of mixing them with the
		/// restored files.
		/// </para>
		/// </remarks>
		public async TaskType RestoreVersionAsync(string slot, string version, string keepPreviousAs = null,
			CancellationToken cancellation = default)
		{
			ValidateSlot(slot);
			SlotVersionNames.ThrowIfInvalid(version);

			if (keepPreviousAs != null)
				SlotVersionNames.ThrowIfInvalid(keepPreviousAs, nameof(keepPreviousAs));

			await _catalog.ThrowIfBackupUnsupportedAsync(_storage, keepPreviousAs, cancellation);
			await PrepareAsync(slot, cancellation);
			var state = _slots[slot];

			using var restored = await ReadEnvelopeKeyAsync(SlotVersionNames.BuildKey(slot, version), slot,
				Allocator.Persistent, false, cancellation);

			var envelopeBuffer = new NativeListBufferWriter(EnvelopeCodec.MaxEncodedSize(restored.Envelope), Allocator.Persistent);
			var previousLive = state.HasLive ? state.LiveFiles() : null;
			var replaced = ListPool<ShardFile>.Get();
			var metadata = default(StorageReadResult);
			var kept = false;

			try
			{
				metadata = await _metadata.ReadForRestoreAsync(slot, version, cancellation);

				EncodeEnvelope(restored.Envelope, envelopeBuffer);

				try
				{
					if (keepPreviousAs == null)
						await _storage.WriteAsync(slot, envelopeBuffer.AsArray(), cancellation);
					else
						kept = await StorageKeyOperations.WriteKeepingPreviousAsync(_storage, slot, envelopeBuffer.AsArray(),
							SlotVersionNames.BuildKey(slot, keepPreviousAs), cancellation);
				}
				catch
				{
					ForgetVersions(slot, state);
					throw;
				}

				RememberMembership(slot, restored.Envelope);
				state.ReportsNothing = true;
				_catalog.Forget(slot);

				if (kept)
					ReplaceVersion(state, keepPreviousAs, previousLive ?? Array.Empty<ShardFile>(), replaced);
				else
					AddAll(replaced, previousLive);

				await DeleteUnreferencedAsync(slot, state, replaced);
				await _metadata.FinishRestoreAsync(slot, metadata, kept ? keepPreviousAs : null, cancellation);
			}
			finally
			{
				metadata.Dispose();
				envelopeBuffer.Dispose();
				ListPool<ShardFile>.Release(replaced);
			}
		}

		/// <inheritdoc />
		/// <remarks>Deletes the version's envelope, then the shard files no other envelope names.</remarks>
		public async TaskType DeleteVersionAsync(string slot, string version, CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfInvalid(version);

			await PrepareAsync(slot, cancellation);
			var state = _slots[slot];
			var key = SlotVersionNames.BuildKey(slot, version);

			// A version this instance doesn't know (over a storage that can't list) is read for its files
			// first, or they would stay behind with nothing naming them.
			var files = state.Versions.TryGetValue(version, out var known)
				? known
				: await TryReadEnvelopeFilesAsync(key, cancellation);

			await _storage.DeleteAsync(key, cancellation);
			await _metadata.DeleteVersionAsync(slot, version, cancellation);
			_catalog.Forget(slot);
			state.Versions.Remove(version);

			if (files == null || files.Length == 0)
				return;

			var replaced = ListPool<ShardFile>.Get();

			try
			{
				AddAll(replaced, files);
				await DeleteUnreferencedAsync(slot, state, replaced);
			}
			finally
			{
				ListPool<ShardFile>.Release(replaced);
			}
		}

		/// <inheritdoc />
		public TaskType CommitMetadataAsync(string slot, NativeArray<byte> metadata, string keptAs,
			CancellationToken cancellation = default)
			=> _metadata.CommitAsync(slot, metadata, keptAs, cancellation);

		/// <inheritdoc />
		public SlotMetadataTask ReadMetadataAsync(string slot, string version, Allocator allocator, bool verify,
			CancellationToken cancellation = default)
			=> SlotMetadataFiles.ReadAsync(_storage, slot, version, allocator, verify, cancellation);

		/// <summary>Sets a version's files, adding the files it named before to <paramref name="replaced"/>.</summary>
		private static void ReplaceVersion(SlotState state, string version, ShardFile[] files, List<ShardFile> replaced)
		{
			if (state.Versions.TryGetValue(version, out var previous))
				AddAll(replaced, previous);

			state.Versions[version] = files;
		}

		private async TaskType ReplaceVersionAndCollectAsync(string slot, SlotState state, string version, ShardFile[] files)
		{
			var replaced = ListPool<ShardFile>.Get();

			try
			{
				ReplaceVersion(state, version, files, replaced);
				await DeleteUnreferencedAsync(slot, state, replaced);
			}
			finally
			{
				ListPool<ShardFile>.Release(replaced);
			}
		}

		/// <summary>
		/// Drops what this instance believes about the slot's versions after an operation on them failed part
		/// way: the next operation lists and reads them again before it deletes anything.
		/// </summary>
		private void ForgetVersions(string slot, SlotState state)
		{
			state.Versions = null;
			_catalog.Forget(slot);
		}

		/// <summary>The files a version names: as known, or read from its envelope (none when it is unreadable).</summary>
		private async EnvelopeFilesTask KnownOrReadVersionFilesAsync(string slot, SlotState state, string version,
			CancellationToken cancellation)
		{
			if (state.Versions.TryGetValue(version, out var files))
				return files;

			return await TryReadEnvelopeFilesAsync(SlotVersionNames.BuildKey(slot, version), cancellation)
				?? Array.Empty<ShardFile>();
		}

		#endregion

		#region Synchronous

		/// <inheritdoc />
		/// <remarks>
		/// <para>
		/// The steps of <see cref="WriteAsync"/> and <see cref="WriteKeepingPreviousAsync"/>: new shard files, then the
		/// envelope as the commit point. The files this commit replaced are deleted by the next save of the slot,
		/// immediate or asynchronous, when nothing names them then; the files the previous immediate save replaced
		/// are deleted here, after the commit. So each save deletes at most one earlier commit's files. The slot's
		/// first sweep (stray files of crashed saves) runs after the commit too.
		/// </para>
		/// <para>
		/// A delete that finds its file busy or fails stays pending for the next save. After a crash, files still
		/// pending are strays that the next first-save sweep or <c>DeleteLeftoversAsync</c> removes.
		/// </para>
		/// </remarks>
		public bool Write(in LayoutWrite write)
		{
			string slot = write.Slot;
			string keepPreviousAs = write.KeepPreviousAs;
			ValidateSlot(slot);

			if (keepPreviousAs != null)
				SlotVersionNames.ThrowIfInvalid(keepPreviousAs, nameof(write));

			ISynchronousStorage storage = RequireSynchronous();
			_catalog.ThrowIfBackupUnsupported(storage, keepPreviousAs);
			Prepare(storage, slot);
			SlotState state = _slots[slot];

			var written = DictionaryPool<SerializableGuid, uint>.Get();
			var replaced = ListPool<ShardFile>.Get();
			bool committed = false;

			try
			{
				PlanGenerations(slot, state, write.Envelope, write.Ranges, written, replaced);

				ShardFile[] previousLive = keepPreviousAs != null && state.HasLive ? state.LiveFiles() : null;
				bool kept = false;
				var envelopeBuffer = new NativeListBufferWriter(EnvelopeCodec.MaxEncodedSize(write.Envelope),
					Allocator.Persistent);

				try
				{
					kept = WriteFiles(storage, write, written, envelopeBuffer);
				}
				finally
				{
					envelopeBuffer.Dispose();
				}

				committed = true;
				RememberMembership(slot, write.Envelope);

				if (kept)
				{
					_catalog.Forget(slot);
					ReplaceVersion(state, keepPreviousAs, previousLive ?? Array.Empty<ShardFile>(), replaced);
				}

				// What earlier immediate saves left goes now, so a game that only saves immediately doesn't collect
				// files: at most one commit's worth of deletes per save. This commit's follow with the next save.
				DeleteDeferredImmediately(storage, slot, state);

				foreach (ShardFile file in replaced)
					(state.DeferredDeletes ??= new List<ShardFile>()).Add(file);

				if (state.IsSwept == false)
					SweepImmediately(storage, slot, state);

				return kept;
			}
			catch when (committed == false)
			{
				// As in WriteCoreAsync: a keeping write may have stopped part way.
				ForgetVersions(slot, state);
				throw;
			}
			finally
			{
				DictionaryPool<SerializableGuid, uint>.Release(written);
				ListPool<ShardFile>.Release(replaced);
			}
		}

		/// <inheritdoc />
		public void CommitMetadata(string slot, NativeArray<byte> metadata, string keptAs)
			=> _metadata.Commit(RequireSynchronous(), slot, metadata, keptAs);

		/// <summary><see cref="PrepareAsync"/> through the storage's synchronous members.</summary>
		private void Prepare(ISynchronousStorage storage, string slot)
		{
			if (_slots.TryGetValue(slot, out SlotState state) == false)
			{
				state = CreateState(slot, storage.TryRead(slot, Allocator.Persistent));
				_slots[slot] = state;
			}

			if (state.Versions != null)
				return;

			var versions = new VersionTable(StringComparer.Ordinal);
			var keys = ListPool<StorageKeyInfo>.Get();
			var versionNames = ListPool<string>.Get();

			try
			{
				bool listed = TryList(storage, keys);
				BeginDiscovery(slot, state, keys, listed, versionNames);

				foreach (string version in versionNames)
				{
					StorageReadResult read = storage.TryRead(SlotVersionNames.BuildKey(slot, version), Allocator.Persistent);
					AddDiscovered(versions, version, listed, FilesOfRead(read, slot, version));
				}

				state.Versions = versions;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
				ListPool<string>.Release(versionNames);
			}
		}

		private static bool TryList(ISynchronousStorage storage, List<StorageKeyInfo> keys)
		{
			try
			{
				storage.Populate(keys);
				return true;
			}
			catch (NotSupportedException)
			{
				return false;
			}
		}

		/// <summary>
		/// Deletes the files earlier immediate saves of the slot left, unless an envelope names them now. After a
		/// commit, so it never throws: a busy or failing delete leaves itself and the ones after it pending.
		/// </summary>
		private static void DeleteDeferredImmediately(ISynchronousStorage storage, string slot, SlotState state)
		{
			List<ShardFile> pending = state.DeferredDeletes;

			if (pending == null || pending.Count == 0 || state.Versions == null)
				return;

			var referenced = HashSetPool<ShardFile>.Get();

			try
			{
				AddReferenced(referenced, state);

				// From the end, so whatever an exception leaves undone is still in the list.
				for (int i = pending.Count - 1; i >= 0; i--)
				{
					ShardFile file = pending[i];

					if (referenced.Contains(file) == false)
						storage.Delete(BuildShardKey(slot, file.Id, file.Generation));

					pending.RemoveAt(i);
				}
			}
			catch (StorageBusyException)
			{
				// Tried again by the next save.
			}
			catch (Exception exception)
			{
				LogCleanUpFailure(slot, exception);
			}
			finally
			{
				HashSetPool<ShardFile>.Release(referenced);
			}
		}

		/// <summary><see cref="SweepAsync"/> through the storage's synchronous members; never throws.</summary>
		private static void SweepImmediately(ISynchronousStorage storage, string slot, SlotState state)
		{
			List<string> pending = state.PendingSweep;

			if (pending == null)
			{
				state.IsSwept = true;
				return;
			}

			if (state.Versions == null)
				return;

			var keep = HashSetPool<string>.Get();
			var referenced = HashSetPool<ShardFile>.Get();

			try
			{
				CollectReferencedKeys(slot, state, referenced, keep);

				foreach (string key in pending)
					if (keep.Contains(key) == false)
						storage.Delete(key);

				state.PendingSweep = null;
				state.IsSwept = true;
			}
			catch (StorageBusyException)
			{
				// Swept by the next save.
			}
			catch (Exception exception)
			{
				LogCleanUpFailure(slot, exception);
			}
			finally
			{
				HashSetPool<string>.Release(keep);
				HashSetPool<ShardFile>.Release(referenced);
			}
		}

		/// <summary>Hands the deletes synchronous saves left to the clean-up of the save running now.</summary>
		private static void TakeDeferredDeletes(SlotState state, List<ShardFile> candidates)
		{
			if (state.DeferredDeletes == null || state.DeferredDeletes.Count == 0)
				return;

			candidates.AddRange(state.DeferredDeletes);
			state.DeferredDeletes.Clear();
		}

		// Never [Conditional]: a synchronous write over a storage without one is caller input.
		private ISynchronousStorage RequireSynchronous()
			=> StorageKeyOperations.AsSynchronous(_storage) ?? throw new NotSupportedException(
				$"[MultiFileSaveLayout] {_storage.GetType().Name} has no synchronous operations here.");

		#endregion

		/// <inheritdoc />
		/// <remarks>
		/// The membership array itself, in envelope-record order — no copy, no allocation. A slot
		/// this instance has neither read nor written yields an empty span, so the first save of a
		/// session writes every shard. That is the honest answer: this layout genuinely does not
		/// know what is on disk until it has looked, and guessing "everything is there" is what
		/// produces an envelope pointing at files that were never written. A restored slot reports
		/// nothing either, until it is loaded or saved.
		/// </remarks>
		public ReadOnlySpan<SerializableGuid> GetPersistedIds(string slot)
			=> _slots.TryGetValue(slot, out var state) && state.ReportsNothing == false ? state.Ids : default;

		/// <summary>
		/// Makes sure this instance knows the slot: the membership of its live envelope (read once, if
		/// there is a readable one) and the files its versions name (found by listing once).
		/// </summary>
		private async TaskType PrepareAsync(string slot, CancellationToken cancellation)
		{
			if (_slots.TryGetValue(slot, out var state) == false)
			{
				state = CreateState(slot, await _storage.TryReadAsync(slot, Allocator.Persistent, cancellation));
				_slots[slot] = state;
			}

			if (state.Versions == null)
				await DiscoverVersionsAsync(slot, state, cancellation);
		}

		/// <summary>A slot's state from its live envelope, read by the caller (disposed here).</summary>
		private SlotState CreateState(string slot, StorageReadResult read)
		{
			var state = new SlotState();

			if (read.Found == false)
			{
				_metadata.ObserveNoSave(slot);
			}
			else
			{
				try
				{
					SaveEnvelope envelope = DecodeEnvelope(read.Data);
					state.SetLive(envelope);
					_metadata.Observe(slot, null, envelope);
				}
				catch (SaveCorruptedException)
				{
					// Nothing to diff against; the sweep and DeleteAsync can still clear the slot through
					// a listing.
				}
				finally
				{
					read.Dispose();
				}
			}

			// Looked up for a version call, not loaded: whatever the game saves next didn't come from
			// this envelope, so it is written whole (GetPersistedIds reports nothing until a load or save).
			state.ReportsNothing = true;
			return state;
		}

		/// <summary>
		/// Lists the storage once and reads the envelope of every version of the slot, so their files are
		/// never deleted and their generations never reused. The shard files the listing finds are kept for
		/// the slot's first sweep. Over a storage that can't list, only <c>old</c> is looked for.
		/// </summary>
		private async TaskType DiscoverVersionsAsync(string slot, SlotState state, CancellationToken cancellation)
		{
			var versions = new VersionTable(StringComparer.Ordinal);
			var keys = ListPool<StorageKeyInfo>.Get();
			var versionNames = ListPool<string>.Get();

			try
			{
				var listed = await TryListAsync(keys, cancellation);
				BeginDiscovery(slot, state, keys, listed, versionNames);

				foreach (var version in versionNames)
					AddDiscovered(versions, version, listed,
						await TryReadEnvelopeFilesAsync(SlotVersionNames.BuildKey(slot, version), cancellation, slot, version));

				state.Versions = versions;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
				ListPool<string>.Release(versionNames);
			}
		}

		/// <summary>
		/// What a listing (or none) says about a slot: its shard files for the first sweep, and the names of the
		/// versions whose envelopes the caller reads next.
		/// </summary>
		private void BeginDiscovery(string slot, SlotState state, List<StorageKeyInfo> keys, bool listed, List<string> versionNames)
		{
			if (state.IsSwept == false)
				state.PendingSweep = null;

			_catalog.SetCanList(listed);

			if (listed == false)
			{
				versionNames.Add(SlotVersionNames.Previous);
				return;
			}

			_metadata.ObserveListing(slot, keys);

			foreach (var info in keys)
			{
				if (IsShardKeyOf(info.Key, slot))
				{
					if (state.IsSwept == false)
						(state.PendingSweep ??= new List<string>()).Add(info.Key);
				}
				else if (TryGetVersionOf(info.Key, slot, out var version))
				{
					versionNames.Add(version);
				}
			}
		}

		// Unlisted and missing: no such version. Listed and unreadable: kept, naming no files.
		private static void AddDiscovered(VersionTable versions, string version, bool listed, ShardFile[] files)
		{
			if (files != null || listed)
				versions[version] = files ?? Array.Empty<ShardFile>();
		}

		/// <summary>
		/// The files the envelope at <paramref name="key"/> names; null when it is missing or unreadable. With
		/// <paramref name="slot"/> given, what the envelope says about its metadata file is recorded too
		/// (<paramref name="version"/> null: the live save).
		/// </summary>
		private async EnvelopeFilesTask TryReadEnvelopeFilesAsync(string key, CancellationToken cancellation,
			string slot = null, string version = null)
			=> FilesOfRead(await _storage.TryReadAsync(key, Allocator.Persistent, cancellation), slot, version);

		/// <summary>The files a read envelope names (disposing the read); null when missing or unreadable.</summary>
		private ShardFile[] FilesOfRead(StorageReadResult read, string slot, string version)
		{
			if (read.Found == false)
				return null;

			try
			{
				var envelope = DecodeEnvelope(read.Data);

				if (slot != null)
					_metadata.Observe(slot, version, envelope);

				return FilesOf(envelope);
			}
			catch (SaveCorruptedException)
			{
				return null;
			}
			finally
			{
				read.Dispose();
			}
		}

		/// <summary>
		/// Gives every record of <paramref name="envelope"/> its generation and collects what the commit
		/// will replace. Rewritten shards (in <paramref name="ranges"/>) go one generation past the one
		/// this layout last saw, or to 1 when it saw none, skipping generations a version still names;
		/// the others keep theirs. Fills <paramref name="written"/> with each rewritten shard's new
		/// generation and <paramref name="replaced"/> with the previous files of rewritten shards and the
		/// files of shards the envelope no longer holds.
		/// </summary>
		private static void PlanGenerations(string slot, SlotState state, in SaveEnvelope envelope, NativeArray<ShardBlobRange> ranges,
			Dictionary<SerializableGuid, uint> written, List<ShardFile> replaced)
		{
			var previous = DictionaryPool<SerializableGuid, uint>.Get();

			// Only versions can hold a generation the plain "previous + 1" would land on (after a restore,
			// or a shard that left the slot and came back), so the set exists only when there are any.
			var taken = state.Versions.Count > 0 ? HashSetPool<ShardFile>.Get() : null;

			try
			{
				for (var i = 0; i < state.Ids.Length; i++)
					previous[state.Ids[i]] = state.Generations[i];

				if (taken != null)
					AddReferenced(taken, state);

				foreach (var range in ranges)
					written[range.Id] = 0;

				var records = envelope.RecordsArray;

				for (var i = 0; i < envelope.RecordCount; i++)
				{
					ref var record = ref records[i];
					var hadFile = previous.Remove(record.Id, out var generation);

					if (written.ContainsKey(record.Id))
					{
						var next = NextGeneration(hadFile, generation);

						while (taken != null && taken.Contains(new ShardFile(record.Id, next)))
							next = NextGeneration(true, next);

						record.Generation = next;
						written[record.Id] = next;

						if (hadFile)
							replaced.Add(new ShardFile(record.Id, generation));
					}
					else if (hadFile)
					{
						record.Generation = generation;
					}
					else
					{
						// The capture rule writes every shard this layout doesn't report as held, so a
						// clean record without a file is a pipeline bug: committing it would name a file
						// that was never written.
						throw new InvalidOperationException(
							$"[MultiFileSaveLayout] Shard {record.Id} of slot '{slot}' was neither written nor held by this layout.");
					}
				}

				// What is left was in the previous save and isn't in this one.
				foreach (var dropped in previous)
					replaced.Add(new ShardFile(dropped.Key, dropped.Value));

				// A blob without a record would be written under a placeholder generation and committed
				// by nothing: a pipeline bug, never silent.
				foreach (var pair in written)
					if (pair.Value == 0)
						throw new InvalidOperationException(
							$"[MultiFileSaveLayout] Shard {pair.Key} was written for slot '{slot}' but has no record in its envelope.");
			}
			finally
			{
				DictionaryPool<SerializableGuid, uint>.Release(previous);

				if (taken != null)
					HashSetPool<ShardFile>.Release(taken);
			}
		}

		/// <summary>
		/// The generation a rewritten shard's file gets: one past the previous one, or 1 for a shard with
		/// no file yet. Never 0, the unsuffixed key of saves from before format v5: after
		/// <see cref="uint.MaxValue"/> comes 1.
		/// </summary>
		internal static uint NextGeneration(bool hadFile, uint previous)
			=> hadFile && previous != uint.MaxValue ? previous + 1 : 1u;

		/// <summary>
		/// Deletes each of <paramref name="candidates"/> that no envelope, live or kept, names any more.
		/// </summary>
		/// <remarks>
		/// Runs after a commit, so it never throws and takes no cancellation: the operation it cleans up
		/// after is done, and reporting it as failed (or cancelled) would be wrong. A file it couldn't
		/// delete is logged and left to the next sweep. Skipped while the versions aren't known (after a
		/// failed version operation), since what they name can't be spared then.
		/// </remarks>
		private async TaskType DeleteUnreferencedAsync(string slot, SlotState state, List<ShardFile> candidates)
		{
			if (candidates.Count == 0 || state.Versions == null)
				return;

			var referenced = HashSetPool<ShardFile>.Get();
			var doomed = ListPool<string>.Get();

			try
			{
				AddReferenced(referenced, state);

				// Added to the set as it goes, so a file listed twice is deleted once.
				foreach (var file in candidates)
					if (referenced.Add(file))
						doomed.Add(BuildShardKey(slot, file.Id, file.Generation));

				await DeleteKeysAsync(doomed, CancellationToken.None);
			}
			catch (Exception exception)
			{
				LogCleanUpFailure(slot, exception);
			}
			finally
			{
				HashSetPool<ShardFile>.Release(referenced);
				ListPool<string>.Release(doomed);
			}
		}

		/// <summary>
		/// Deletes every shard file of <paramref name="slot"/> the listing found when the slot was first
		/// looked at and no envelope names: leftovers of a crash before or after an earlier commit. Does
		/// nothing over a storage that can't list.
		/// </summary>
		/// <remarks>
		/// Like <see cref="DeleteUnreferencedAsync"/>, it runs after a commit and never throws. The slot
		/// counts as swept only once every delete went through; otherwise the next save tries again.
		/// </remarks>
		private async TaskType SweepAsync(string slot, SlotState state)
		{
			var pending = state.PendingSweep;

			if (pending == null)
			{
				state.IsSwept = true;
				return;
			}

			if (state.Versions == null)
				return;

			var keep = HashSetPool<string>.Get();
			var referenced = HashSetPool<ShardFile>.Get();
			var doomed = ListPool<string>.Get();

			try
			{
				CollectReferencedKeys(slot, state, referenced, keep);

				foreach (var key in pending)
					if (keep.Contains(key) == false)
						doomed.Add(key);

				await DeleteKeysAsync(doomed, CancellationToken.None);

				state.PendingSweep = null;
				state.IsSwept = true;
			}
			catch (Exception exception)
			{
				LogCleanUpFailure(slot, exception);
			}
			finally
			{
				HashSetPool<string>.Release(keep);
				HashSetPool<ShardFile>.Release(referenced);
				ListPool<string>.Release(doomed);
			}
		}

		/// <summary>Deletes <paramref name="keys"/> in order; the first failure ends it and is thrown.</summary>
		private async TaskType DeleteKeysAsync(List<string> keys, CancellationToken cancellation)
		{
			if (keys.Count == 0)
				return;

			PatientStorage background = PatientStorage.Over(_storage, cancellation);

			if (background != null)
			{
				await PersistenceTask.RunOnThreadPool(static state =>
				{
					foreach (string key in state.keys)
						state.background.Delete(key);
				}, (background, keys));

				return;
			}

			foreach (string key in keys)
				await _storage.DeleteAsync(key, cancellation);
		}

		/// <summary>The keys of every shard file an envelope of the slot, live or kept, names.</summary>
		private static void CollectReferencedKeys(string slot, SlotState state, HashSet<ShardFile> referenced, HashSet<string> keys)
		{
			AddReferenced(referenced, state);

			foreach (var file in referenced)
				keys.Add(BuildShardKey(slot, file.Id, file.Generation));
		}

		private static void LogCleanUpFailure(string slot, Exception exception)
			=> UnityEngine.Debug.LogWarning(
				$"[MultiFileSaveLayout] Slot '{slot}' was saved, but deleting the files it no longer needs failed; " +
				$"they stay until the slot's next sweep or delete. {exception.GetType().Name}: {exception.Message}");

		/// <summary>Lists the storage into <paramref name="keys"/>; false when it can't list.</summary>
		private async BoolTask TryListAsync(List<StorageKeyInfo> keys, CancellationToken cancellation)
		{
			if ((_storage is IListableStorage listable) == false)
				return false;

			try
			{
				await listable.PopulateAsync(keys, cancellation);
				return true;
			}
			catch (NotSupportedException)
			{
				// Listable in type only: a TransformStorage over an unlistable storage, or
				// PlayerPrefs on a platform without a reader.
				return false;
			}
		}

		private void RememberMembership(string slot, in SaveEnvelope envelope)
		{
			if (_slots.TryGetValue(slot, out var state) == false)
			{
				state = new SlotState();
				_slots[slot] = state;
			}

			state.SetLive(envelope);
		}

		private static void AddReferenced(HashSet<ShardFile> destination, SlotState state)
		{
			for (var i = 0; i < state.Ids.Length; i++)
				destination.Add(new ShardFile(state.Ids[i], state.Generations[i]));

			if (state.Versions == null)
				return;

			foreach (var files in state.Versions.Values)
				AddAll(destination, files);
		}

		private static void AddAll(ICollection<ShardFile> destination, ShardFile[] files)
		{
			if (files == null)
				return;

			foreach (var file in files)
				destination.Add(file);
		}

		private static ShardFile[] FilesOf(in SaveEnvelope envelope)
		{
			var records = envelope.Records;

			if (records.Length == 0)
				return Array.Empty<ShardFile>();

			var files = new ShardFile[records.Length];

			for (var i = 0; i < records.Length; i++)
				files[i] = new ShardFile(records[i].Id, records[i].Generation);

			return files;
		}

		/// <summary>
		/// Writes the blob's checksum into the eight bytes reserved before it and returns the
		/// <c>[hash][blob]</c> file as a view over the arena.
		/// </summary>
		/// <remarks>
		/// No copy: the reservation put the gap and the blob next to each other while the shard was
		/// being serialized, so the file already exists in the arena and only the hash is missing.
		/// <see cref="NativeArray{T}.GetSubArray"/> aliases that memory rather than duplicating it,
		/// and the arena outlives the awaited write, which is the same lifetime rule
		/// <see cref="IStorage.WriteAsync"/> already states.
		/// </remarks>
		private static NativeArray<byte> FrameShardFile(NativeArray<byte> payload, in ShardBlobRange range)
		{
			var start = range.Offset - HashPrefixSize;

			if (start < 0 || range.Offset + range.Length > payload.Length)
				throw new InvalidOperationException(
					$"[MultiFileSaveLayout] Blob at offset {range.Offset} has no room for its {HashPrefixSize}-byte " +
					"checksum prefix. The pipeline did not honour BlobReservation.");

			var file = payload.GetSubArray(start, HashPrefixSize + range.Length);
			var span = file.AsSpan();

			BinaryPrimitives.WriteUInt64LittleEndian(span, Hash(span[HashPrefixSize..]));

			return file;
		}

		private static void EncodeEnvelope(in SaveEnvelope envelope, NativeListBufferWriter scratch)
		{
			scratch.Clear();
			EnvelopeCodec.Write(envelope, scratch);
			EnvelopeCodec.PatchChecksum(scratch.AsArray().AsSpan());
		}

		private static SaveEnvelope DecodeEnvelope(NativeArray<byte> data)
		{
			var span = data.AsReadOnlySpan();

			EnvelopeCodec.ValidateChecksum(span);
			var envelope = EnvelopeCodec.Read(span, out var consumed);

			if (consumed == span.Length)
				return envelope;

			throw new SaveCorruptedException($"Envelope file has {span.Length - consumed} unexpected trailing bytes.",
					SaveCorruptedExceptionReason.EnvelopeIsTooLarge);
		}

		/// <summary>Checks every shard file against its hash and gathers their blobs into one payload.</summary>
		private static SaveLayoutResult Assemble(in SaveEnvelope envelope, NativeArray<byte>[] files,
			Allocator allocator, bool recoveredFromCrash)
		{
			var count = envelope.RecordCount;
			long totalLength = 0;

			foreach (NativeArray<byte> file in files)
				totalLength += file.Length - HashPrefixSize;

			if (totalLength > int.MaxValue)
				throw new SaveCorruptedException(
					$"Combined shard payload of {totalLength} bytes exceeds the 2 GB arena limit.",
					SaveCorruptedExceptionReason.FileIsTooLarge);

			var payload = new NativeArray<byte>((int)totalLength, allocator, NativeArrayOptions.UninitializedMemory);
			var ranges = new NativeArray<ShardBlobRange>(count, allocator, NativeArrayOptions.UninitializedMemory);

			try
			{
				var offset = 0;

				for (var i = 0; i < count; i++)
				{
					var file = files[i].AsReadOnlySpan();
					var storedHash = BinaryPrimitives.ReadUInt64LittleEndian(file);
					var blob = file[HashPrefixSize..];

					if (storedHash != Hash(blob))
						throw new SaveCorruptedException($"Shard file checksum mismatch for record {i} ({envelope.Records[i].Id}).",
							SaveCorruptedExceptionReason.ChecksumMismatch);

					blob.CopyTo(payload.AsSpan().Slice(offset, blob.Length));
					ranges[i] = new ShardBlobRange(envelope.Records[i].Id, offset, blob.Length);
					offset += blob.Length;
				}

				return new SaveLayoutResult(envelope, payload, ranges) { RecoveredFromCrash = recoveredFromCrash };
			}
			catch
			{
				payload.Dispose();
				ranges.Dispose();
				throw;
			}
		}

		/// <inheritdoc />
		/// <remarks>
		/// Inverts <see cref="BuildShardKey"/>. A key whose last segment looks like a shard file's
		/// (32 hex characters, optionally <c>-</c> and 8 more) or a version's is a satellite, and its slot
		/// is everything before that last <c>'/'</c>; any other key is a slot's envelope, so the slot is
		/// the whole key, <c>'/'</c> included. Both answers are slices of the caller's string, so
		/// grouping a listing costs no allocation at all.
		/// </remarks>
		public bool TryGetSlot(ReadOnlySpan<char> storageKey, out ReadOnlySpan<char> slot)
		{
			// A leading separator leaves no slot name, and this layout never writes one.
			if (storageKey.IsEmpty || storageKey[0] == '/')
			{
				slot = default;
				return false;
			}

			var separator = storageKey.LastIndexOf('/');

			if (separator > 0)
			{
				var segment = storageKey[(separator + 1)..];

				if (IsShardSegment(segment) || SlotVersionNames.IsReservedSegment(segment))
				{
					slot = storageKey[..separator];
					return true;
				}
			}

			slot = storageKey;
			return true;
		}

		/// <summary>Whether <paramref name="key"/> is a shard file key, of any generation, of exactly this slot.</summary>
		private static bool IsShardKeyOf(string key, string slot)
			=> key != null
				&& key.Length > slot.Length + 1
				&& key[slot.Length] == '/'
				&& key.AsSpan(0, slot.Length).SequenceEqual(slot.AsSpan())
				&& IsShardSegment(key.AsSpan(slot.Length + 1));

		/// <summary>Whether <paramref name="key"/> is a well-formed version key of exactly this slot.</summary>
		private static bool TryGetVersionOf(string key, string slot, out string version)
		{
			version = null;

			if (key == null
				|| SlotVersionNames.TryGetVersionKey(key.AsSpan(), out var owner, out var name) == false
				|| owner.SequenceEqual(slot.AsSpan()) == false
				|| SlotVersionNames.IsValid(name) == false)
				return false;

			version = name.ToString();
			return true;
		}

		/// <summary>
		/// The last segment of every shard key: 32 hex digits, optionally followed by <c>-</c> and 8
		/// more (the generation), either case.
		/// </summary>
		internal static bool IsShardSegment(ReadOnlySpan<char> segment)
		{
			if (segment.Length == IdHexLength)
				return IsHex(segment);

			return segment.Length == IdHexLength + GenerationSuffixLength
				&& segment[IdHexLength] == '-'
				&& IsHex(segment[..IdHexLength])
				&& IsHex(segment[(IdHexLength + 1)..]);
		}

		private static bool IsHex(ReadOnlySpan<char> text)
		{
			foreach (var c in text)
				if ((c >= '0' && c <= '9' || c >= 'a' && c <= 'f' || c >= 'A' && c <= 'F') == false)
					return false;

			return true;
		}

		// Never [Conditional]: caller input. Such a slot's envelope key is indistinguishable from
		// another slot's shard file, so listing and deleting would mistake one for the other.
		private static void ThrowIfSlotLooksLikeShardKey(string slot)
		{
			var separator = slot.LastIndexOf('/');

			if (separator >= 0 && IsShardSegment(slot.AsSpan(separator + 1)))
				throw new ArgumentException(
					$"[MultiFileSaveLayout] Slot '{slot}' ends in a segment that looks like a shard file's key " +
					"(32 hex characters, optionally '-' and 8 more). Rename the slot's last segment.", nameof(slot));
		}

		/// <summary>
		/// Builds <c>slot/&lt;32 hex id&gt;</c> for generation 0 and
		/// <c>slot/&lt;32 hex id&gt;-&lt;8 hex generation&gt;</c> otherwise. Always a fresh string.
		/// </summary>
		private static string BuildShardKey(string slot, in SerializableGuid id, uint generation)
		{
			var length = slot.Length + 1 + IdHexLength + (generation == 0 ? 0 : GenerationSuffixLength);

			return string.Create(length, (slot, id, generation), static (span, state) =>
			{
				state.slot.AsSpan().CopyTo(span);
				var offset = state.slot.Length;
				span[offset] = '/';
				UnsafeStringUtils.Write(span, state.id, offset + 1);

				if (state.generation == 0)
					return;

				offset += 1 + IdHexLength;
				span[offset] = '-';

				for (var i = 0; i < 8; i++)
				{
					var nibble = (int)(state.generation >> (28 - 4 * i)) & 0xF;
					span[offset + 1 + i] = (char)(nibble < 10 ? '0' + nibble : 'a' + nibble - 10);
				}
			});
		}

		private static ulong Hash(ReadOnlySpan<byte> data) => EnvelopeCodec.Hash(data);

		public void Dispose()
		{
			_slots.Clear();
			_catalog.Clear();
			_metadata.Clear();
			_storage?.Dispose();
		}

		/// <summary>One shard file: which shard, at which generation.</summary>
		internal readonly struct ShardFile : IEquatable<ShardFile>
		{
			public readonly SerializableGuid Id;
			public readonly uint Generation;

			public ShardFile(SerializableGuid id, uint generation)
			{
				Id = id;
				Generation = generation;
			}

			public bool Equals(ShardFile other) => Generation == other.Generation && Id.Equals(other.Id);

			public override bool Equals(object obj) => obj is ShardFile other && Equals(other);

			public override int GetHashCode() => Id.GetHashCode() * 31 + (int)Generation;
		}

		/// <summary>The files each kept version of a slot names, by version name.</summary>
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private sealed class VersionTable : ConcurrentDictionary<string, ShardFile[]>
#else
		private sealed class VersionTable : Dictionary<string, ShardFile[]>
#endif
		{
			public VersionTable(IEqualityComparer<string> comparer) : base(comparer) { }
		}

		/// <summary>What this layout last saw of one slot.</summary>
		private sealed class SlotState
		{
			public SerializableGuid[] Ids = Array.Empty<SerializableGuid>();
			public uint[] Generations = Array.Empty<uint>();

			/// <summary>Whether a readable live envelope is known to exist.</summary>
			public bool HasLive;

			/// <summary>Set by a restore: <see cref="GetPersistedIds"/> reports nothing until the next load or save.</summary>
			public bool ReportsNothing;

			/// <summary>Whether this instance has swept the slot's stray files since it learned about it.</summary>
			public bool IsSwept;

			/// <summary>The files each kept version names; null until the versions were looked up.</summary>
			public VersionTable Versions;

			/// <summary>The slot's shard file keys the version lookup listed, for the first sweep.</summary>
			public List<string> PendingSweep;

			/// <summary>
			/// Files synchronous saves replaced, left for the next save of the slot, immediate or asynchronous, to
			/// delete (when no envelope names them then). Created on the first such save, then reused.
			/// </summary>
			public List<ShardFile> DeferredDeletes;

			public void SetLive(in SaveEnvelope envelope)
			{
				var records = envelope.Records;

				// Reuse the arrays whenever the count matches, so the steady state — saving the same set
				// over and over — allocates nothing here.
				if (Ids.Length != records.Length)
				{
					Ids = new SerializableGuid[records.Length];
					Generations = new uint[records.Length];
				}

				for (var i = 0; i < records.Length; i++)
				{
					Ids[i] = records[i].Id;
					Generations[i] = records[i].Generation;
				}

				HasLive = true;
				ReportsNothing = false;
			}

			public ShardFile[] LiveFiles()
			{
				if (Ids.Length == 0)
					return Array.Empty<ShardFile>();

				var files = new ShardFile[Ids.Length];

				for (var i = 0; i < Ids.Length; i++)
					files[i] = new ShardFile(Ids[i], Generations[i]);

				return files;
			}
		}

		/// <summary>Orders a listing by key, ordinally, so every key under one prefix is contiguous.</summary>
		private sealed class KeyOrder : IComparer<StorageKeyInfo>
		{
			public static readonly KeyOrder Instance = new();

			public int Compare(StorageKeyInfo x, StorageKeyInfo y) => string.CompareOrdinal(x.Key, y.Key);
		}
	}
}
