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
	/// A slot this instance has neither read nor written is looked up once, on its first save: the
	/// previous envelope is read before the new one is written, so overwriting a slot without loading
	/// it (a new game into an old slot) still removes the old game's files.
	/// </para>
	/// <para>
	/// Slot names may contain <c>'/'</c>, but the last segment of a slot name may not look like a
	/// shard file's (32 hex characters, optionally followed by <c>-</c> and 8 more): such a slot could
	/// not be told apart from another slot's shard file.
	/// </para>
	/// <para>
	/// The membership this layout last saw on disk per slot also answers <see cref="GetPersistedIds"/>:
	/// a shard removed and later restored has no file left, and nothing about the shard itself says so.
	/// </para>
	/// </remarks>
	public sealed class MultiFileSaveLayout : ISaveLayout, IIncrementalSaveLayout, ISlotKeyMapper
	{
		private const int HashPrefixSize = 8;

		// "<32 hex id>" for generation 0, "<32 hex id>-<8 hex generation>" otherwise.
		private const int IdHexLength = 32;
		private const int GenerationSuffixLength = 9;

		private readonly IStorage _storage;

		// What this layout last saw on disk per slot (from a read or a write): which shards, at which
		// generation. Lets a save know each shard's next generation and the files a commit replaces
		// without reading the previous envelope again.
		private readonly Dictionary<string, SlotState> _slots = new();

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

		/// <inheritdoc />
		/// <remarks>
		/// Fills in <see cref="ShardRecord.Generation"/> of every record of <paramref name="envelope"/>
		/// (its record array is shared with the caller): rewritten shards get their previous generation
		/// plus one, the others keep theirs.
		/// </remarks>
		public async TaskType WriteAsync(string slot, SaveEnvelope envelope, NativeArray<byte> payload,
			NativeArray<ShardBlobRange> ranges, CancellationToken cancellation = default)
		{
			ThrowIfSlotLooksLikeShardKey(slot);

			// A slot this instance has never seen may already hold files, from an earlier session or
			// another build. Reading its envelope once tells this save which generations are live and
			// which files the commit replaces.
			if (_slots.ContainsKey(slot) == false)
				await LearnMembershipAsync(slot, cancellation);

			var written = DictionaryPool<SerializableGuid, uint>.Get();
			var replaced = ListPool<ShardFile>.Get();

			try
			{
				PlanGenerations(slot, envelope, ranges, written, replaced);

				// The envelope is the only thing this layout materialises; every shard file is a view
				// into the arena the shards were serialized into.
				var envelopeBuffer = new NativeListBufferWriter(EnvelopeCodec.MaxEncodedSize(envelope), Allocator.Persistent);

				try
				{
					// New keys only: nothing the previous envelope names is touched before the commit.
					foreach (var range in ranges)
					{
						var file = FrameShardFile(payload, range);
						await _storage.WriteAsync(BuildShardKey(slot, range.Id, written[range.Id]), file, cancellation);
					}

					EncodeEnvelope(envelope, envelopeBuffer);
					await _storage.WriteAsync(slot, envelopeBuffer.AsArray(), cancellation);
				}
				finally
				{
					envelopeBuffer.Dispose();
				}

				// Committed. Remembered before the clean-up: a failing delete must not leave this layout
				// believing the previous generations are still live.
				var state = RememberMembership(slot, envelope);

				// Strictly after the commit: a crash here leaves stray files, which the sweep removes;
				// deleting first would leave a committed envelope over missing files.
				foreach (var file in replaced)
					await _storage.DeleteAsync(BuildShardKey(slot, file.Id, file.Generation), cancellation);

				if (state.IsSwept == false)
				{
					await SweepAsync(slot, envelope, cancellation);
					state.IsSwept = true;
				}
			}
			finally
			{
				DictionaryPool<SerializableGuid, uint>.Release(written);
				ListPool<ShardFile>.Release(replaced);
			}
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
					var key = BuildShardKey(slot, record.Id, record.Generation);
					var read = await _storage.TryReadAsync(key, Allocator.Persistent, cancellation);

					if (!read.Found)
						throw new SaveCorruptedException($"Shard file missing for record {i} ({record.Id}, '{key}') in slot '{slot}'.",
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

		/// <remarks>
		/// The envelope goes first: it is the commit point, and while it exists every file it names must
		/// too. A crash after it leaves the slot deleted plus stray shard files, which the next delete or
		/// the listing sweep removes; deleting shard files first left a crash with an envelope over missing
		/// files, a slot that failed to load as corrupted.
		/// </remarks>
		public async TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
		{
			// Read before deleting: a storage that can't list only knows the shard files through it.
			var envelopeRead = await _storage.TryReadAsync(slot, Allocator.Persistent, cancellation);
			var envelope = default(SaveEnvelope);
			var envelopeReadable = false;

			if (envelopeRead.Found)
			{
				try
				{
					envelope = DecodeEnvelope(envelopeRead.Data);
					envelopeReadable = true;
				}
				catch (SaveCorruptedException)
				{
					// Best effort: a corrupted envelope can't enumerate its shard files,
					// but the slot itself must still be deletable.
				}
				finally
				{
					envelopeRead.Dispose();
				}

				await _storage.DeleteAsync(slot, cancellation);
			}

			// Nothing of this slot is loadable any more; a stale membership would make the next save
			// try to delete files that are already gone.
			_slots.Remove(slot);

			// A storage that can list removes every shard file of the slot, whatever the envelope said:
			// files an earlier envelope named, files a crashed save or delete left, and all of them when
			// the envelope was unreadable or already gone.
			var swept = await DeleteListedShardFilesAsync(slot, null, cancellation);

			if (envelopeReadable && swept == false)
				for (var i = 0; i < envelope.RecordCount; i++)
				{
					var record = envelope.Records[i];
					await _storage.DeleteAsync(BuildShardKey(slot, record.Id, record.Generation), cancellation);
				}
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
			=> _slots.TryGetValue(slot, out var state) ? state.Ids : default;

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
				// Nothing to diff against; the sweep and DeleteAsync can still clear the slot through a
				// listing.
			}
			finally
			{
				read.Dispose();
			}
		}

		/// <summary>
		/// Gives every record of <paramref name="envelope"/> its generation and collects what the commit
		/// will replace. Rewritten shards (in <paramref name="ranges"/>) go one generation past the one
		/// this layout last saw, or to 1 when it saw none; the others keep theirs. Fills
		/// <paramref name="written"/> with each rewritten shard's new generation and
		/// <paramref name="replaced"/> with the previous files of rewritten shards and the files of shards
		/// the envelope no longer holds.
		/// </summary>
		private void PlanGenerations(string slot, in SaveEnvelope envelope, NativeArray<ShardBlobRange> ranges,
			Dictionary<SerializableGuid, uint> written, List<ShardFile> replaced)
		{
			var previous = DictionaryPool<SerializableGuid, uint>.Get();

			try
			{
				if (_slots.TryGetValue(slot, out var state))
					for (var i = 0; i < state.Ids.Length; i++)
						previous[state.Ids[i]] = state.Generations[i];

				foreach (var range in ranges)
					written[range.Id] = 0;

				var records = envelope.RecordsArray;

				for (var i = 0; i < envelope.RecordCount; i++)
				{
					ref var record = ref records[i];
					var hadFile = previous.Remove(record.Id, out var generation);

					if (written.ContainsKey(record.Id))
					{
						record.Generation = NextGeneration(hadFile, generation);
						written[record.Id] = record.Generation;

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
		/// Deletes every shard file of <paramref name="slot"/> the committed <paramref name="envelope"/>
		/// doesn't name: leftovers of a crash before or after an earlier commit. Does nothing over a
		/// storage that can't list.
		/// </summary>
		private async TaskType SweepAsync(string slot, SaveEnvelope envelope, CancellationToken cancellation)
		{
			var committed = HashSetPool<string>.Get();

			try
			{
				for (var i = 0; i < envelope.RecordCount; i++)
				{
					var record = envelope.Records[i];
					committed.Add(BuildShardKey(slot, record.Id, record.Generation));
				}

				await DeleteListedShardFilesAsync(slot, committed, cancellation);
			}
			finally
			{
				HashSetPool<string>.Release(committed);
			}
		}

		/// <summary>
		/// Deletes every shard file key of <paramref name="slot"/> except those in
		/// <paramref name="keep"/> (none when null). Returns false, having deleted nothing, when the
		/// storage cannot list its keys.
		/// </summary>
		private async BoolTask DeleteListedShardFilesAsync(string slot, HashSet<string> keep, CancellationToken cancellation)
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
					if (IsShardKeyOf(info.Key, slot) && (keep == null || keep.Contains(info.Key) == false))
						await _storage.DeleteAsync(info.Key, cancellation);

				return true;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
			}
		}

		private SlotState RememberMembership(string slot, in SaveEnvelope envelope)
		{
			var records = envelope.Records;

			if (_slots.TryGetValue(slot, out var state) == false)
			{
				state = new SlotState();
				_slots[slot] = state;
			}

			// Reuse the arrays whenever the count matches, so the steady state — saving the same set
			// over and over — allocates nothing here.
			if (state.Ids.Length != records.Length)
			{
				state.Ids = new SerializableGuid[records.Length];
				state.Generations = new uint[records.Length];
			}

			for (var i = 0; i < records.Length; i++)
			{
				state.Ids[i] = records[i].Id;
				state.Generations[i] = records[i].Generation;
			}

			return state;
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
		/// Inverts <see cref="BuildShardKey"/>. A key whose last segment looks like a shard file's
		/// (32 hex characters, optionally <c>-</c> and 8 more) is a shard file, and its slot is
		/// everything before that last <c>'/'</c>; any other key is a slot's envelope, so the slot is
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

			slot = separator > 0 && IsShardSegment(storageKey[(separator + 1)..])
				? storageKey[..separator]
				: storageKey;

			return true;
		}

		/// <summary>Whether <paramref name="key"/> is a shard file key, of any generation, of exactly this slot.</summary>
		private static bool IsShardKeyOf(string key, string slot)
			=> key.Length > slot.Length + 1
				&& key[slot.Length] == '/'
				&& key.AsSpan(0, slot.Length).SequenceEqual(slot.AsSpan())
				&& IsShardSegment(key.AsSpan(slot.Length + 1));

		/// <summary>
		/// The last segment of every shard key: 32 hex digits, optionally followed by <c>-</c> and 8
		/// more (the generation), either case.
		/// </summary>
		private static bool IsShardSegment(ReadOnlySpan<char> segment)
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
			_slots.Clear();
			_storage?.Dispose();
		}

		/// <summary>One shard file: which shard, at which generation.</summary>
		private readonly struct ShardFile
		{
			public readonly SerializableGuid Id;
			public readonly uint Generation;

			public ShardFile(SerializableGuid id, uint generation)
			{
				Id = id;
				Generation = generation;
			}
		}

		/// <summary>What this layout last saw of one slot.</summary>
		private sealed class SlotState
		{
			public SerializableGuid[] Ids = Array.Empty<SerializableGuid>();
			public uint[] Generations = Array.Empty<uint>();

			/// <summary>Whether this instance has swept the slot's stray files since it learned about it.</summary>
			public bool IsSwept;
		}
	}
}
