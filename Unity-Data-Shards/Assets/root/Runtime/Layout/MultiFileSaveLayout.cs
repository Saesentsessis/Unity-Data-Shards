using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using SaveLayoutTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using SaveLayoutTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
#endif
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Utils;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine.Pool;

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// Incremental layout: one envelope file per slot (key = <c>slot</c>) plus one raw
	/// file per shard (key = <c>slot/&lt;32-char-guid-hex&gt;</c>). Only dirty shards'
	/// files are rewritten on save; the envelope is written LAST and acts as the commit
	/// point. Each shard file is framed as <c>[xxHash3-64:8][blob bytes]</c> so per-file
	/// corruption throws <see cref="SaveCorruptedException"/>, mirroring the envelope's
	/// own checksum gate.
	/// </summary>
	/// <remarks>
	/// Cross-file atomicity is inherently weaker than <see cref="SingleFileSaveLayout"/>:
	/// each file write is atomic (storage-level), but a crash mid-save can leave old
	/// envelope + partially updated shard files — a torn state across shards. Shards are
	/// independent by design, so this is the accepted trade for incremental writes.
	/// <para>
	/// Removing a shard from the store orphans its file. The layout remembers the membership it
	/// last saw on disk — from a read or a write — and deletes the difference after the next
	/// commit, so a load/remove/save round trip cleans up after itself. The deletion runs
	/// <i>after</i> the envelope is committed on purpose: a crash in between leaks files, whereas
	/// the other order would leave a live envelope pointing at files that no longer exist.
	/// </para>
	/// <para>
	/// A slot this instance has neither read nor written is looked up once, on its first save: the
	/// previous envelope is read before the new one is written, so overwriting a slot without
	/// loading it (a new game into an old slot) still removes the old game's files. Only an
	/// unreadable previous envelope leaves them, and <see cref="DeleteAsync"/> removes those too
	/// when the storage can list its keys. Orphans cost disk space (and, in the cloud, files
	/// against a per-player cap) and nothing else: loads walk the envelope's record list, so a
	/// file nothing points at is invisible to every read path.
	/// </para>
	/// <para>
	/// Slot names may contain <c>'/'</c>, but the last segment of a slot name may not be 32 hex
	/// characters: that is exactly what a shard file's key looks like, so such a slot could not be
	/// told apart from another slot's shard file.
	/// </para>
	/// <para>
	/// The same membership answers <see cref="GetPersistedIds"/>, which is what keeps the deletion
	/// above from cutting the other way: a shard removed and later restored has no file left, and
	/// nothing about the shard itself says so.
	/// </para>
	/// </remarks>
	public sealed class MultiFileSaveLayout : ISaveLayout, IIncrementalSaveLayout, ISlotKeyMapper
	{
		private const int HashPrefixSize = 8;

		private readonly IStorage _storage;

		// Last membership this layout observed on disk per slot, so a shrink can delete the files
		// it orphaned without an extra read of the previous envelope on every save.
		private readonly Dictionary<string, SerializableGuid[]> _membership = new();

		public MultiFileSaveLayout(IStorage storage)
		{
			_storage = storage ?? throw new ArgumentNullException(nameof(storage));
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

		public async TaskType WriteAsync(string slot, SaveEnvelope envelope, NativeArray<byte> payload,
			NativeArray<ShardBlobRange> ranges, CancellationToken cancellation = default)
		{
			ThrowIfSlotLooksLikeShardKey(slot);

			// A slot this instance has never seen may already hold files, from an earlier session or
			// another build. Reading its envelope once gives the sweep below something to diff
			// against; otherwise those files would never be deleted by anything.
			if (_membership.ContainsKey(slot) == false)
				await LearnMembershipAsync(slot, cancellation);

			// The envelope is the only thing this layout materialises; every shard file is a view
			// into the arena the shards were serialized into.
			var envelopeBuffer = new NativeListBufferWriter(
				EnvelopeCodec.MaxEncodedSize(envelope), Allocator.Persistent);

			try
			{
				// Shard files first — the envelope below is the commit point.
				foreach (var range in ranges)
				{
					var file = FrameShardFile(payload, range);
					await _storage.WriteAsync(BuildShardKey(slot, range.Id), file, cancellation);
				}

				EncodeEnvelope(envelope, envelopeBuffer);
				await _storage.WriteAsync(slot, envelopeBuffer.AsArray(), cancellation);
			}
			finally
			{
				envelopeBuffer.Dispose();
			}

			// Strictly after the commit: leaking a file is recoverable, dangling a committed
			// envelope over a deleted shard is not.
			await DeleteOrphansAsync(slot, envelope, cancellation);
			RememberMembership(slot, envelope);
		}

		public async SaveLayoutTask ReadAsync(string slot, Allocator allocator, CancellationToken cancellation = default)
		{
			var envelopeRead = await _storage.TryReadAsync(slot, Allocator.Persistent, cancellation);

			if (!envelopeRead.Found)
				throw new InvalidOperationException($"No save found for slot '{slot}'.");

			SaveEnvelope envelope;

			try
			{
				envelope = DecodeEnvelope(envelopeRead.Data);
			}
			finally
			{
				envelopeRead.Data.Dispose();
			}

			// Per-shard file sizes are unknown until read, so blobs are collected first
			// and gathered into the contiguous payload arena afterwards — one memcpy per
			// shard on load; saves stay zero-copy.
			var count = envelope.RecordCount;
			var files = new NativeArray<byte>[count];

			try
			{
				long totalLength = 0;
				
				for (var i = 0; i < count; i++)
				{
					var record = envelope.Records[i];
					var read = await _storage.TryReadAsync(BuildShardKey(slot, record.Id), Allocator.Persistent, cancellation);

					if (!read.Found)
						throw new SaveCorruptedException($"Shard file missing for record {i} ({record.Id}) in slot '{slot}'.",
							SaveCorruptedExceptionReason.MissingFile);

					files[i] = read.Data;

					if (read.Data.Length < HashPrefixSize)
						throw new SaveCorruptedException($"Shard file for record {i} is {read.Data.Length} bytes — smaller than its {HashPrefixSize}-byte checksum prefix.",
							SaveCorruptedExceptionReason.EnvelopeTruncated);

					totalLength += read.Data.Length - HashPrefixSize;
				}

				if (totalLength > int.MaxValue)
					throw new SaveCorruptedException($"Combined shard payload of {totalLength} bytes exceeds the 2 GB arena limit.",
						SaveCorruptedExceptionReason.FileIsTooLarge);

				var result = Assemble(envelope, files, (int)totalLength, allocator);

				// A read establishes what is on disk just as well as a write does, and it is what
				// makes the common load -> remove a shard -> save sequence self-cleaning.
				RememberMembership(slot, envelope);

				return result;
			}
			finally
			{
				for (var i = 0; i < count; i++)
					if (files[i].IsCreated)
						files[i].Dispose();
			}
		}

		public BoolTask ExistsAsync(string slot, CancellationToken cancellation = default)
			=> _storage.ExistsAsync(slot, cancellation);

		public async TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
		{
			// A storage that can list removes every shard file of the slot, whatever the envelope says:
			// files a previous envelope listed, and all of them when the envelope is unreadable.
			var swept = await DeleteListedShardFilesAsync(slot, cancellation);

			var envelopeRead = await _storage.TryReadAsync(slot, Allocator.Persistent, cancellation);

			if (!envelopeRead.Found)
			{
				_membership.Remove(slot);
				return;
			}

			var envelope = default(SaveEnvelope);
			var envelopeReadable = true;

			try
			{
				envelope = DecodeEnvelope(envelopeRead.Data);
			}
			catch (SaveCorruptedException)
			{
				// Best effort: a corrupted envelope can't enumerate its shard files,
				// but the slot itself must still be deletable.
				envelopeReadable = false;
			}
			finally
			{
				envelopeRead.Dispose();
			}

			if (envelopeReadable && swept == false)
				for (var i = 0; i < envelope.RecordCount; i++)
					await _storage.DeleteAsync(BuildShardKey(slot, envelope.Records[i].Id), cancellation);

			await _storage.DeleteAsync(slot, cancellation);

			// Nothing on disk for this slot any more; a stale membership would make the next save
			// try to delete files that are already gone.
			_membership.Remove(slot);
		}

		/// <inheritdoc />
		/// <remarks>
		/// The membership array itself, in envelope-record order — no copy, no allocation. A slot
		/// this instance has neither read nor written yields an empty span, so the first save of a
		/// session writes every shard. That is the honest answer: this layout genuinely does not
		/// know what is on disk until it has looked, and guessing "everything is there" is what
		/// produces an envelope pointing at files that were never written.
		/// </remarks>
		public ReadOnlySpan<SerializableGuid> GetPersistedIds(string slot)
			=> _membership.GetValueOrDefault(slot);

		/// <summary>
		/// Records the membership of the envelope already stored for <paramref name="slot"/>, if
		/// there is a readable one. A missing or unreadable envelope leaves the slot unknown.
		/// </summary>
		private async TaskType LearnMembershipAsync(string slot, CancellationToken cancellation)
		{
			var read = await _storage.TryReadAsync(slot, Allocator.Persistent, cancellation);

			if (read.Found == false)
				return;

			try
			{
				RememberMembership(slot, DecodeEnvelope(read.Data));
			}
			catch (SaveCorruptedException)
			{
				// Nothing to diff against; DeleteAsync can still clear the slot through a listing.
			}
			finally
			{
				read.Dispose();
			}
		}

		/// <summary>
		/// Deletes every key of the form <c>slot/&lt;32 hex&gt;</c>. Returns false, having deleted
		/// nothing, when the storage cannot list its keys.
		/// </summary>
		private async BoolTask DeleteListedShardFilesAsync(string slot, CancellationToken cancellation)
		{
			if ((_storage is IListableStorage listable) == false)
				return false;

			var keys = ListPool<StorageKeyInfo>.Get();

			try
			{
				try
				{
					await listable.PopulateAsync(keys, cancellation);
				}
				catch (NotSupportedException)
				{
					// Listable in type only: a TransformStorage over an unlistable storage, or
					// PlayerPrefs on a platform without a reader.
					return false;
				}

				foreach (var info in keys)
					if (IsShardKeyOf(info.Key, slot))
						await _storage.DeleteAsync(info.Key, cancellation);

				return true;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
			}
		}

		/// <summary>
		/// Deletes shard files that the previous membership had and the committed one does not.
		/// </summary>
		private async TaskType DeleteOrphansAsync(string slot, SaveEnvelope envelope, CancellationToken cancellation)
		{
			// Span locals are forbidden in async methods, so the comparison lives in the sync helper
			// below and only the resulting id list crosses back here. Null means nothing to do,
			// which is the overwhelmingly common case and rents nothing.
			var orphans = CollectOrphans(slot, envelope);

			if (orphans == null)
				return;

			try
			{
				foreach (var orphan in orphans)
					await _storage.DeleteAsync(BuildShardKey(slot, orphan), cancellation);
			}
			finally
			{
				ListPool<SerializableGuid>.Release(orphans);
			}
		}

		/// <summary>
		/// Ids present in the previously observed membership and absent from the committed one.
		/// Returns null when there is nothing to delete.
		/// </summary>
		private List<SerializableGuid> CollectOrphans(string slot, in SaveEnvelope envelope)
		{
			if (_membership.TryGetValue(slot, out var previous) == false || previous.Length == 0)
				return null;

			var records = envelope.Records;

			// Cheap gate first. Membership can change without the count changing — swap one shard
			// for another — so an equal count still needs the element check, but an unchanged save
			// is settled by a length test plus one ordered pass, renting nothing at all.
			if (previous.Length == records.Length && MembershipUnchanged(previous, records))
				return null;

			var survivors = HashSetPool<SerializableGuid>.Get();
			List<SerializableGuid> orphans = null;

			try
			{
				for (var i = 0; i < records.Length; i++)
					survivors.Add(records[i].Id);

				for (var i = 0; i < previous.Length; i++)
				{
					if (survivors.Contains(previous[i]))
						continue;

					orphans ??= ListPool<SerializableGuid>.Get();
					orphans.Add(previous[i]);
				}
			}
			finally
			{
				HashSetPool<SerializableGuid>.Release(survivors);
			}

			return orphans;
		}

		/// <summary>Ordered comparison — record order is stable for an unchanged store.</summary>
		private static bool MembershipUnchanged(SerializableGuid[] previous, ReadOnlySpan<ShardRecord> records)
		{
			for (var i = 0; i < records.Length; i++)
				if (previous[i].Equals(records[i].Id) == false)
					return false;

			return true;
		}

		private void RememberMembership(string slot, in SaveEnvelope envelope)
		{
			var records = envelope.Records;

			// Reuse the existing array whenever the count matches, so the steady state — saving the
			// same set over and over — allocates nothing here.
			if (_membership.TryGetValue(slot, out var stored) == false || stored.Length != records.Length)
			{
				stored = new SerializableGuid[records.Length];
				_membership[slot] = stored;
			}

			for (var i = 0; i < records.Length; i++)
				stored[i] = records[i].Id;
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

		private static SaveLayoutResult Assemble(in SaveEnvelope envelope, NativeArray<byte>[] files, int totalLength, Allocator allocator)
		{
			var count = envelope.RecordCount;
			var payload = new NativeArray<byte>(totalLength, allocator, NativeArrayOptions.UninitializedMemory);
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

				return new SaveLayoutResult(envelope, payload, ranges);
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
		/// Inverts <see cref="BuildShardKey"/>. A key whose last segment is 32 hex characters is a
		/// shard file, and its slot is everything before that last <c>'/'</c>; any other key is a
		/// slot's envelope, so the slot is the whole key, <c>'/'</c> included. Both answers are
		/// slices of the caller's string, so grouping a listing costs no allocation at all.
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

			slot = separator > 0 && IsGuidHex(storageKey[(separator + 1)..])
				? storageKey[..separator]
				: storageKey;

			return true;
		}

		/// <summary>Whether <paramref name="key"/> is <c>slot/&lt;32 hex&gt;</c> for exactly this slot.</summary>
		private static bool IsShardKeyOf(string key, string slot)
			=> key.Length == slot.Length + 33
				&& key[slot.Length] == '/'
				&& key.AsSpan(0, slot.Length).SequenceEqual(slot.AsSpan())
				&& IsGuidHex(key.AsSpan(slot.Length + 1));

		/// <summary>32 hex digits, either case: the last segment of every shard key.</summary>
		private static bool IsGuidHex(ReadOnlySpan<char> segment)
		{
			if (segment.Length != 32)
				return false;

			foreach (var c in segment)
				if ((c >= '0' && c <= '9' || c >= 'a' && c <= 'f' || c >= 'A' && c <= 'F') == false)
					return false;

			return true;
		}

		// Never [Conditional]: caller input. Such a slot's envelope key is indistinguishable from
		// another slot's shard file, so listing and deleting would mistake one for the other.
		private static void ThrowIfSlotLooksLikeShardKey(string slot)
		{
			var separator = slot.LastIndexOf('/');

			if (separator >= 0 && IsGuidHex(slot.AsSpan(separator + 1)))
				throw new ArgumentException(
					$"[MultiFileSaveLayout] Slot '{slot}' ends in a segment of 32 hex characters, which is what a " +
					"shard file's key looks like. Rename the slot's last segment.", nameof(slot));
		}

		/// <summary>
		/// Builds <c>slot/&lt;32-char-guid-hex&gt;</c>. Always a fresh string instance.
		/// </summary>
		private static string BuildShardKey(string slot, in SerializableGuid id)
		{
			return string.Create(slot.Length + 33, (slot, id), static (span, state) =>
			{
				state.slot.AsSpan().CopyTo(span);
				var offset = state.slot.Length - 1;
				span[++offset] = '/';
				UnsafeStringUtils.Write(span, state.id, ++offset);
			});
		}

		private static unsafe ulong Hash(ReadOnlySpan<byte> data)
		{
			// `fixed` yields a null pointer for empty spans; hash a valid dummy address
			// with length 0 to get the canonical empty-input hash instead.
			if (data.IsEmpty)
			{
				byte zero = 0;
				var empty = xxHash3.Hash64(&zero, 0);
				return ((ulong)empty.y << 32) | empty.x;
			}

			fixed (byte* ptr = data)
			{
				var hash = xxHash3.Hash64(ptr, data.Length);
				return ((ulong)hash.y << 32) | hash.x;
			}
		}

		public void Dispose()
		{
			_membership.Clear();
			_storage?.Dispose();
		}
	}
}
