using System;
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
using System.Collections.Concurrent;
#endif
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Threading;
using Saesentsessis.Persistence.Utils;
using Unity.Collections;
using UnityEngine.Pool;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
using SlotMetadataTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.SlotMetadata>;
#else
using TaskType = System.Threading.Tasks.Task;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
using SlotMetadataTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.SlotMetadata>;
#endif

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// The metadata files of one layout's slots (<see cref="ISlotMetadataLayout"/>): writing the live save's
	/// after a commit, moving and copying them with versions, and reading them back. Shared by both layouts:
	/// the files are keyed by slot and version alone, and every layout puts the envelope at offset 0 of the
	/// save's key, which is all a check needs.
	/// </summary>
	/// <remarks>
	/// It remembers, per file, whether the file exists, is absent, or isn't known. Its own writes, moves and
	/// deletes, and every envelope its layout reads (which references a file or not), settle it. An operation
	/// that would only remove a file known to be absent is skipped, so a game that never uses metadata pays
	/// nothing once a slot is known; an unknown file is deleted once, then known to be absent.
	/// </remarks>
	internal sealed class SlotMetadataFiles
	{
		private readonly IStorage _storage;

		// Per metadata file key: true exists, false absent, missing not known. Operations on different slots
		// run at once.
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private readonly ConcurrentDictionary<string, bool> _known = new();
#else
		private readonly Dictionary<string, bool> _known = new();
#endif

		// Slots whose keys were listed: a metadata file of theirs that the listing didn't show is absent.
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private readonly ConcurrentDictionary<string, byte> _listed = new();
#else
		private readonly HashSet<string> _listed = new();
#endif

		public SlotMetadataFiles(IStorage storage) => _storage = storage;

		/// <summary>
		/// A listing of the storage was taken: the slot's metadata files are the ones it showed, and any other is
		/// absent. Called by a layout that lists a slot anyway.
		/// </summary>
		public void ObserveListing(string slot, List<StorageKeyInfo> keys)
		{
			foreach (var info in keys)
				if (SlotVersionNames.IsMetadataKeyOf(info.Key, slot))
					_known[info.Key] = true;

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
			_listed[slot] = 0;
#else
			_listed.Add(slot);
#endif
		}

		/// <summary>
		/// See <see cref="ISlotMetadataLayout.CommitMetadataAsync"/>: after a save's commit, the previous save's
		/// file goes with it into <paramref name="keptAs"/> when it was kept, and the live file becomes
		/// <paramref name="metadata"/>, or is removed when the save has none.
		/// </summary>
		public TaskType CommitAsync(string slot, NativeArray<byte> metadata, string keptAs, CancellationToken cancellation)
		{
			string live = SlotVersionNames.MetadataKey(slot);

			// The steady state of a game without metadata: nothing to move, nothing to remove.
			if ((metadata.IsCreated == false || metadata.Length == 0) && IsAbsent(slot, live)
				&& (keptAs == null || IsAbsent(slot, SlotVersionNames.MetadataKey(slot, keptAs))))
				return PersistenceTask.CompletedTask;

			return CommitSlowAsync(live, slot, metadata, keptAs, cancellation);
		}

		private async TaskType CommitSlowAsync(string live, string slot, NativeArray<byte> metadata, string keptAs,
			CancellationToken cancellation)
		{
			if (keptAs != null)
				await MoveOrClearAsync(slot, live, SlotVersionNames.MetadataKey(slot, keptAs), cancellation);

			if (metadata.IsCreated && metadata.Length > 0)
			{
				// Known before the write: a write that lands and then throws must still be deleted later.
				_known[live] = true;
				await _storage.WriteAsync(live, metadata, cancellation);
				return;
			}

			await DeleteAsync(slot, live, cancellation);
		}

		/// <summary>
		/// <see cref="CommitAsync"/> through <paramref name="storage"/>'s synchronous members (the same storage as
		/// this instance's): the same steps and the same knowledge of which files exist.
		/// </summary>
		public void Commit(ISynchronousStorage storage, string slot, NativeArray<byte> metadata, string keptAs)
		{
			string live = SlotVersionNames.MetadataKey(slot);
			bool hasMetadata = metadata.IsCreated && metadata.Length > 0;

			if (hasMetadata == false && IsAbsent(slot, live)
				&& (keptAs == null || IsAbsent(slot, SlotVersionNames.MetadataKey(slot, keptAs))))
				return;

			if (keptAs != null)
				MoveOrClear(storage, slot, live, SlotVersionNames.MetadataKey(slot, keptAs));

			if (hasMetadata)
			{
				// Known before the write, as in CommitSlowAsync.
				_known[live] = true;
				storage.Write(live, metadata);
				return;
			}

			Delete(storage, slot, live);
		}

		private void Delete(ISynchronousStorage storage, string slot, string key)
		{
			if (IsAbsent(slot, key))
				return;

			storage.Delete(key);
			_known[key] = false;
		}

		private void MoveOrClear(ISynchronousStorage storage, string slot, string source, string destination)
		{
			if (IsAbsent(slot, source))
			{
				Delete(storage, slot, destination);
				return;
			}

			bool moved = storage.Move(source, destination);
			_known[source] = false;

			if (moved)
				_known[destination] = true;
			else
				Delete(storage, slot, destination);
		}

		/// <summary>Records what an envelope the layout read says about its metadata file (<paramref name="version"/> null: the live save).</summary>
		public void Observe(string slot, string version, in SaveEnvelope envelope)
			=> _known[SlotVersionNames.MetadataKey(slot, version)] = envelope.MetadataLength > 0;

		/// <summary>The slot has no live save, so no live metadata file belongs to it.</summary>
		public void ObserveNoSave(string slot) => _known[SlotVersionNames.MetadataKey(slot)] = false;

		/// <summary>A version was copied (<paramref name="from"/> null: the live save): its metadata file follows.</summary>
		public TaskType CopyAsync(string slot, string from, string to, CancellationToken cancellation)
			=> CopyOrClearAsync(slot, SlotVersionNames.MetadataKey(slot, from), SlotVersionNames.MetadataKey(slot, to), cancellation);

		/// <summary>A version was renamed: its metadata file follows.</summary>
		public TaskType RenameAsync(string slot, string from, string to, CancellationToken cancellation)
			=> MoveOrClearAsync(slot, SlotVersionNames.MetadataKey(slot, from), SlotVersionNames.MetadataKey(slot, to), cancellation);

		public async TaskType DeleteVersionAsync(string slot, string version, CancellationToken cancellation)
		{
			var key = SlotVersionNames.MetadataKey(slot, version);
			await DeleteAsync(slot, key, cancellation);

			// Backup names are dated and rarely come back: don't keep an entry per deleted backup (a listed
			// slot still knows it is absent).
			_known.Remove(key);
		}

		/// <summary>
		/// Reads a version's metadata file before a restore replaces the live save. Read first, so that
		/// restoring a version while keeping the live save under the same name (a swap) still has it.
		/// </summary>
		public StorageReadTask ReadForRestoreAsync(string slot, string version, CancellationToken cancellation)
			=> _storage.TryReadAsync(SlotVersionNames.MetadataKey(slot, version), Allocator.Persistent, cancellation);

		/// <summary>
		/// After a restore's commit: the live save's file goes with the kept previous save, when one was kept,
		/// and the restored version's file (read by <see cref="ReadForRestoreAsync"/>) becomes the live one.
		/// </summary>
		public TaskType FinishRestoreAsync(string slot, StorageReadResult restored, string keptAs, CancellationToken cancellation)
			=> CommitAsync(slot, restored.Found ? restored.Data : default, keptAs, cancellation);

		/// <summary>The slot is gone, its files with it (the layout's delete removes them).</summary>
		public void Forget(string slot)
		{
			var keys = ListPool<string>.Get();

			try
			{
				foreach (var pair in _known)
					if (SlotVersionCatalog.IsVersionKeyOf(pair.Key, slot))
						keys.Add(pair.Key);

				foreach (var key in keys)
					_known.Remove(key);
			}
			finally
			{
				ListPool<string>.Release(keys);
			}

			_listed.Remove(slot);
		}

		public void Clear()
		{
			_known.Clear();
			_listed.Clear();
		}

		private bool IsAbsent(string slot, string key)
			=> _known.TryGetValue(key, out var exists) ? exists == false : IsListed(slot);

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private bool IsListed(string slot) => _listed.ContainsKey(slot);
#else
		private bool IsListed(string slot) => _listed.Contains(slot);
#endif

		// Removes a file unless it is known to be absent.
		private async TaskType DeleteAsync(string slot, string key, CancellationToken cancellation)
		{
			if (IsAbsent(slot, key))
				return;

			await _storage.DeleteAsync(key, cancellation);
			_known[key] = false;
		}

		// The file at source moves to destination, replacing it; with nothing at source, destination is
		// cleared, so it never keeps a file that belonged to an earlier save.
		private async TaskType MoveOrClearAsync(string slot, string source, string destination, CancellationToken cancellation)
		{
			if (IsAbsent(slot, source))
			{
				await DeleteAsync(slot, destination, cancellation);
				return;
			}

			var moved = await StorageKeyOperations.MoveAsync(_storage, source, destination, cancellation);
			_known[source] = false;

			if (moved)
				_known[destination] = true;
			else
				await DeleteAsync(slot, destination, cancellation);
		}

		private async TaskType CopyOrClearAsync(string slot, string source, string destination, CancellationToken cancellation)
		{
			if (IsAbsent(slot, source))
			{
				await DeleteAsync(slot, destination, cancellation);
				return;
			}

			var copied = await StorageKeyOperations.CopyAsync(_storage, source, destination, cancellation);
			_known[source] = copied;

			if (copied)
				_known[destination] = true;
			else
				await DeleteAsync(slot, destination, cancellation);
		}

		/// <summary>See <see cref="ISlotMetadataLayout.ReadMetadataAsync"/>.</summary>
		public static async SlotMetadataTask ReadAsync(IStorage storage, string slot, string version, Allocator allocator,
			bool verify, CancellationToken cancellation)
		{
			if (version != null)
				SlotVersionNames.ThrowIfInvalid(version);

			var file = await storage.TryReadAsync(SlotVersionNames.MetadataKey(slot, version), allocator, cancellation);

			if (verify == false)
				return new SlotMetadata(file.Data, file.Found ? SlotMetadataState.Unverified : SlotMetadataState.None);

			StorageReadResult save;

			try
			{
				save = await storage.TryReadAsync(version == null ? slot : SlotVersionNames.BuildKey(slot, version),
					Allocator.Persistent, cancellation);
			}
			catch (OperationCanceledException)
			{
				file.Dispose();
				throw;
			}
			catch (Exception)
			{
				// The save couldn't be read (an I/O error, a decryption chain rejecting it): the file is returned
				// as it is, unchecked, rather than lost with the save's error.
				return new SlotMetadata(file.Data, SlotMetadataState.Unverified);
			}

			try
			{
				var state = save.Found
					? Compare(save.Data, file.Found ? file.Data : default)
					: file.Found ? SlotMetadataState.Stale : SlotMetadataState.None;

				return new SlotMetadata(file.Data, state);
			}
			finally
			{
				save.Dispose();
			}
		}

		// Synchronous: spans can't live in async methods.
		private static SlotMetadataState Compare(NativeArray<byte> save, NativeArray<byte> file)
		{
			int length;
			ulong hash;

			try
			{
				var span = save.AsReadOnlySpan();
				EnvelopeCodec.ValidateChecksum(span);
				span.ParseEnvelopeHeader(out var header);
				length = header.MetadataLength;
				hash = header.MetadataHash;
			}
			catch (SaveCorruptedException)
			{
				// A damaged save can't say what belongs to it, file or no file.
				return SlotMetadataState.Unverified;
			}

			if (length == 0)
				return file.IsCreated ? SlotMetadataState.Stale : SlotMetadataState.None;

			if (file.IsCreated == false)
				return SlotMetadataState.Stale;

			return file.Length == length && EnvelopeCodec.Hash(file.AsReadOnlySpan()) == hash
				? SlotMetadataState.Matches
				: SlotMetadataState.Stale;
		}
	}
}
