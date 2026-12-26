using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using SaveLayoutTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
using SlotMetadataTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.SlotMetadata>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using SaveLayoutTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
using SlotMetadataTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.SlotMetadata>;
#endif
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.Pool;

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// Packs the envelope, blob ranges and the payload arena into ONE storage key:
	/// <code>[envelope][rangeCount:4][ranges: 24B each][payloadLen:4][payload]</code>
	/// The write is a straight gather of already-contiguous buffers — no per-shard
	/// work. The xxHash3 checksum is patched over the full assembled buffer before
	/// the storage write and verified before anything is parsed on read.
	/// </summary>
	/// <remarks>
	/// <b>No payload copy.</b> Everything this layout writes precedes the shard data and all of it
	/// is known before serialization starts, so it reserves the header through
	/// <see cref="ISaveLayout.HeaderReservation"/> and the shards are serialized directly behind it.
	/// The arena it receives is already the file, byte for byte, and goes to storage unchanged —
	/// one buffer, no second arena, peak memory equal to the save. That the envelope must precede
	/// the payload turned out not to force a copy at all; it only forces the size to be known
	/// exactly, which <see cref="EnvelopeCodec.ExactEncodedSize"/> supplies.
	/// <para>
	/// <b>Kept versions</b> (<see cref="IVersionedSaveLayout"/>) are whole save files under
	/// <c>slot/&lt;version&gt;</c>. Over a storage that implements <see cref="IMovableStorage"/>
	/// (<c>FileStorage</c>, and <c>TransformStorage</c> over it) keeping the previous save is a rename and
	/// costs nothing extra; over any other storage (Cloud Save, PlayerPrefs) each kept version costs a
	/// read and a write of the whole save. Deleting a slot deletes its versions.
	/// </para>
	/// </remarks>
	public sealed class SingleFileSaveLayout : ISaveLayout, ISlotKeyMapper, IVersionedSaveLayout, ISlotMetadataLayout,
		ICleanableSaveLayout, ISynchronousSaveLayout
	{
		// guid(16) + offset(4) + length(4)
		private const int RangeSize = 24;

		private readonly IStorage _storage;

		// One per layout, re-pointed at each save's reserved header. Never per-save garbage.
		private readonly FixedBufferWriter _headerWriter = new();

		private readonly SlotVersionCatalog _versions = new();

		private readonly SlotMetadataFiles _metadata;

		public SingleFileSaveLayout(IStorage storage)
		{
			_storage = storage ?? throw new ArgumentNullException(nameof(storage));
			_metadata = new SlotMetadataFiles(_storage);
		}

		// Single-file packing rewrites the whole payload, so every shard is needed.
		public bool RequiresFullSnapshot => true;

		/// <inheritdoc />
		public bool SupportsSynchronous => StorageKeyOperations.AsSynchronous(_storage) != null;

		/// <inheritdoc />
		/// <remarks>
		/// Everything this layout puts in the file precedes the payload, and all of it is known
		/// before a shard is serialized — the envelope is built by <c>SaveManager</c> first, and the
		/// range block is a multiplication. So the whole header is reserved up front and the shards
		/// land behind it.
		/// </remarks>
		public int HeaderReservation(in SaveEnvelope envelope, int blobCount)
			=> EnvelopeCodec.ExactEncodedSize(envelope) + 4 + blobCount * RangeSize + 4;

		/// <inheritdoc />
		/// <remarks>
		/// The arena arrives with the header space already reserved, so this fills it in place and
		/// hands the same memory to storage. There is no second buffer and no payload copy: the
		/// arena <i>is</i> the file.
		/// </remarks>
		public TaskType WriteAsync(string slot, SaveEnvelope envelope, NativeArray<byte> payload,
			NativeArray<ShardBlobRange> ranges, CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfReservedSlot(slot);
			PackHeader(envelope, payload, ranges);

			return _storage.WriteAsync(slot, payload, cancellation);
		}

		public SaveLayoutTask ReadAsync(string slot, Allocator allocator, CancellationToken cancellation = default)
			=> ReadKeyAsync(slot, slot, allocator, cancellation);

		private async SaveLayoutTask ReadKeyAsync(string key, string slot, Allocator allocator, CancellationToken cancellation)
		{
			// Read in the caller's allocator: the file becomes the result's buffer and the payload a view
			// into it, so loading copies nothing.
			var read = await _storage.TryReadAsync(key, allocator, cancellation);

			if (!read.Found)
				throw key == slot
					? SaveNotFoundException.ForSlot(slot)
					: SaveNotFoundException.ForVersion(slot, key[(slot.Length + 1)..]);

			try
			{
				SaveLayoutResult result = Unpack(read.Data, allocator);
				result.RecoveredFromCrash = read.RecoveredFromCrash;
				_metadata.Observe(slot, key == slot ? null : key[(slot.Length + 1)..], result.Envelope);

				return result;
			}
			catch
			{
				// On success the result owns the buffer; only a failed unpack releases it here.
				read.Data.Dispose();
				throw;
			}
		}

		public BoolTask ExistsAsync(string slot, CancellationToken cancellation = default)
			=> _storage.ExistsAsync(slot, cancellation);

		#region Leftovers

		/// <inheritdoc />
		public IntTask DeleteStorageLeftoversAsync(CancellationToken cancellation = default)
			=> StorageKeyOperations.DeleteLeftoversAsync(_storage, cancellation);

		/// <inheritdoc />
		/// <remarks>None: every file of this layout is a whole save, replaced in one write.</remarks>
		public IntTask PopulateLeftoverSlotsAsync(IList<string> destination, CancellationToken cancellation = default)
			=> PersistenceTask.FromResult(0);

		/// <inheritdoc />
		/// <remarks>None (see <see cref="PopulateLeftoverSlotsAsync"/>).</remarks>
		public IntTask DeleteLeftoversAsync(string slot, CancellationToken cancellation = default)
			=> PersistenceTask.FromResult(0);

		#endregion

		/// <remarks>
		/// Deletes the slot's versions too, first: every <c>slot/&lt;version&gt;</c> key a listing finds, or,
		/// over a storage that can't list, <c>slot/old</c>, the one version name that isn't dated. A crash part
		/// way then leaves the save whole, short of some versions, rather than versions without their save,
		/// which the next game saved into the slot would take for its own.
		/// </remarks>
		public async TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
		{
			_versions.Forget(slot);
			_metadata.Forget(slot);

			var keys = ListPool<string>.Get();

			try
			{
				try
				{
					await SlotVersionCatalog.CollectKeysAsync(_storage, slot, keys, cancellation);
				}
				catch (NotSupportedException)
				{
					keys.Add(SlotVersionNames.BuildKey(slot, SlotVersionNames.Previous));
					keys.Add(SlotVersionNames.MetadataKey(slot, SlotVersionNames.Previous));
					keys.Add(SlotVersionNames.MetadataKey(slot));
				}

				foreach (var key in keys)
					await _storage.DeleteAsync(key, cancellation);
			}
			finally
			{
				ListPool<string>.Release(keys);
			}

			await _storage.DeleteAsync(slot, cancellation);
		}

		#region Versions

		/// <inheritdoc />
		public async BoolTask WriteKeepingPreviousAsync(LayoutWrite write, CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfReservedSlot(write.Slot);
			SlotVersionNames.ThrowIfInvalid(write.KeepPreviousAs, nameof(write));
			await _versions.ThrowIfBackupUnsupportedAsync(_storage, write.KeepPreviousAs, cancellation);
			PackHeader(write.Envelope, write.Payload, write.Ranges);

			try
			{
				// Its metadata file follows in CommitMetadataAsync, which SaveManager calls next.
				return await StorageKeyOperations.WriteKeepingPreviousAsync(_storage, write.Slot, write.Payload,
					SlotVersionNames.BuildKey(write.Slot, write.KeepPreviousAs), cancellation);
			}
			finally
			{
				_versions.Forget(write.Slot);
			}
		}

		/// <inheritdoc />
		public SaveLayoutTask ReadVersionAsync(string slot, string version, Allocator allocator, CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfInvalid(version);

			return ReadKeyAsync(SlotVersionNames.BuildKey(slot, version), slot, allocator, cancellation);
		}

		/// <inheritdoc />
		public IntTask ListVersionsAsync(string slot, IList<SlotVersionInfo> destination, CancellationToken cancellation = default)
			=> _versions.ListAsync(_storage, slot, destination, cancellation);

		/// <inheritdoc />
		public async BoolTask CopyVersionAsync(string slot, string from, string to, CancellationToken cancellation = default)
		{
			if (from != null)
				SlotVersionNames.ThrowIfInvalid(from, nameof(from));

			SlotVersionNames.ThrowIfInvalid(to, nameof(to));

			await _versions.ThrowIfBackupUnsupportedAsync(_storage, to, cancellation);
			var source = from == null ? slot : SlotVersionNames.BuildKey(slot, from);

			try
			{
				if (await StorageKeyOperations.CopyAsync(_storage, source, SlotVersionNames.BuildKey(slot, to), cancellation) == false)
					return false;

				await _metadata.CopyAsync(slot, from, to, cancellation);
				return true;
			}
			finally
			{
				_versions.Forget(slot);
			}
		}

		/// <inheritdoc />
		public async BoolTask RenameVersionAsync(string slot, string from, string to, CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfInvalid(from, nameof(from));
			SlotVersionNames.ThrowIfInvalid(to, nameof(to));

			await _versions.ThrowIfBackupUnsupportedAsync(_storage, to, cancellation);

			try
			{
				if (await StorageKeyOperations.MoveAsync(_storage, SlotVersionNames.BuildKey(slot, from),
						SlotVersionNames.BuildKey(slot, to), cancellation) == false)
					return false;

				await _metadata.RenameAsync(slot, from, to, cancellation);
				return true;
			}
			finally
			{
				_versions.Forget(slot);
			}
		}

		/// <inheritdoc />
		/// <remarks>
		/// Reads the version and checks its checksum, which covers the whole file here, before anything
		/// is written: a damaged backup is refused instead of replacing the live save. The version is then
		/// written as the slot (a keeping write when <paramref name="keepPreviousAs"/> is given; naming the
		/// restored version there swaps the two).
		/// </remarks>
		public async TaskType RestoreVersionAsync(string slot, string version, string keepPreviousAs = null,
			CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfReservedSlot(slot);
			SlotVersionNames.ThrowIfInvalid(version);

			if (keepPreviousAs != null)
				SlotVersionNames.ThrowIfInvalid(keepPreviousAs, nameof(keepPreviousAs));

			await _versions.ThrowIfBackupUnsupportedAsync(_storage, keepPreviousAs, cancellation);
			var key = SlotVersionNames.BuildKey(slot, version);
			var read = await _storage.TryReadAsync(key, Allocator.Persistent, cancellation);

			if (read.Found == false)
				throw SaveNotFoundException.ForVersion(slot, version);

			var metadata = default(StorageReadResult);

			try
			{
				EnvelopeCodec.ValidateChecksum(read.Data.AsReadOnlySpan());
				metadata = await _metadata.ReadForRestoreAsync(slot, version, cancellation);

				// keepPreviousAs may name the restored version itself: its bytes are already read, so that
				// swaps the live save and the version.
				var kept = false;

				if (keepPreviousAs == null)
					await _storage.WriteAsync(slot, read.Data, cancellation);
				else
					kept = await StorageKeyOperations.WriteKeepingPreviousAsync(_storage, slot, read.Data,
						SlotVersionNames.BuildKey(slot, keepPreviousAs), cancellation);

				await _metadata.FinishRestoreAsync(slot, metadata, kept ? keepPreviousAs : null, cancellation);
			}
			finally
			{
				metadata.Dispose();
				read.Dispose();
				_versions.Forget(slot);
			}
		}

		/// <inheritdoc />
		public async TaskType DeleteVersionAsync(string slot, string version, CancellationToken cancellation = default)
		{
			SlotVersionNames.ThrowIfInvalid(version);

			try
			{
				await _storage.DeleteAsync(SlotVersionNames.BuildKey(slot, version), cancellation);
				await _metadata.DeleteVersionAsync(slot, version, cancellation);
			}
			finally
			{
				_versions.Forget(slot);
			}
		}

		#endregion

		/// <inheritdoc />
		public TaskType CommitMetadataAsync(string slot, NativeArray<byte> metadata, string keptAs,
			CancellationToken cancellation = default)
			=> _metadata.CommitAsync(slot, metadata, keptAs, cancellation);

		/// <inheritdoc />
		public SlotMetadataTask ReadMetadataAsync(string slot, string version, Allocator allocator, bool verify,
			CancellationToken cancellation = default)
			=> SlotMetadataFiles.ReadAsync(_storage, slot, version, allocator, verify, cancellation);

		#region Synchronous

		/// <inheritdoc />
		/// <remarks>
		/// One storage write, as <see cref="WriteAsync"/> and <see cref="WriteKeepingPreviousAsync"/>.
		/// </remarks>
		public bool Write(in LayoutWrite write)
		{
			SlotVersionNames.ThrowIfReservedSlot(write.Slot);
			ISynchronousStorage storage = RequireSynchronous();

			if (write.KeepPreviousAs == null)
			{
				PackHeader(write.Envelope, write.Payload, write.Ranges);
				storage.Write(write.Slot, write.Payload);
				return false;
			}

			SlotVersionNames.ThrowIfInvalid(write.KeepPreviousAs, nameof(write));
			_versions.ThrowIfBackupUnsupported(storage, write.KeepPreviousAs);
			PackHeader(write.Envelope, write.Payload, write.Ranges);

			try
			{
				return storage.WriteKeepingPrevious(write.Slot, write.Payload,
					SlotVersionNames.BuildKey(write.Slot, write.KeepPreviousAs));
			}
			finally
			{
				_versions.Forget(write.Slot);
			}
		}

		/// <inheritdoc />
		public void CommitMetadata(string slot, NativeArray<byte> metadata, string keptAs)
			=> _metadata.Commit(RequireSynchronous(), slot, metadata, keptAs);

		// Never [Conditional]: a synchronous write over a storage without one is caller input.
		private ISynchronousStorage RequireSynchronous()
			=> StorageKeyOperations.AsSynchronous(_storage) ?? throw new NotSupportedException(
				$"[SingleFileSaveLayout] {_storage.GetType().Name} has no synchronous operations here.");

		#endregion

		/// <inheritdoc />
		/// <remarks>
		/// A slot is one key here, so a key is its own slot, except a kept version's
		/// (<c>slot/&lt;version&gt;</c>), which belongs to the slot before its last <c>'/'</c>. Both answers
		/// are slices of the caller's string.
		/// </remarks>
		public bool TryGetSlot(ReadOnlySpan<char> storageKey, out ReadOnlySpan<char> slot)
		{
			if (SlotVersionNames.TryGetVersionKey(storageKey, out slot, out _))
				return true;

			slot = storageKey;

			return storageKey.IsEmpty == false;
		}

		/// <summary>
		/// Fills the reserved head of <paramref name="arena"/> with envelope, ranges and payload
		/// length, then checksums the whole buffer.
		/// </summary>
		/// <remarks>
		/// Synchronous because spans are forbidden in async methods, and separated from the write so
		/// the reservation arithmetic sits next to the code that consumes it.
		/// </remarks>
		private unsafe void PackHeader(in SaveEnvelope envelope, NativeArray<byte> arena,
			NativeArray<ShardBlobRange> ranges)
		{
			var header = HeaderReservation(envelope, ranges.Length);

			if (arena.Length < header)
				throw new InvalidOperationException(
					$"[SingleFileSaveLayout] Arena is {arena.Length} bytes, shorter than the {header}-byte header " +
					"it reserved. The pipeline did not honour HeaderReservation.");

			// One reusable writer, re-pointed per save; it throws rather than growing, so a
			// disagreement with ExactEncodedSize surfaces here instead of eating payload bytes.
			_headerWriter.Reset((byte*)arena.GetUnsafePtr(), header);

			EnvelopeCodec.Write(envelope, _headerWriter);

			var rangeBytes = 4 + ranges.Length * RangeSize;
			var span = _headerWriter.GetSpan(rangeBytes);
			BinaryPrimitives.WriteInt32LittleEndian(span, ranges.Length);
			var offset = 4;

			foreach (var range in ranges)
			{
				BinaryPrimitives.WriteUInt64LittleEndian(span[offset..], range.Id.Head);
				BinaryPrimitives.WriteUInt64LittleEndian(span[(offset + 8)..], range.Id.Tail);

				// Arena offsets are absolute and include the header; the file's are payload-relative.
				BinaryPrimitives.WriteInt32LittleEndian(span[(offset + 16)..], range.Offset - header);
				BinaryPrimitives.WriteInt32LittleEndian(span[(offset + 20)..], range.Length);
				offset += RangeSize;
			}

			_headerWriter.Advance(rangeBytes);

			var lengthSpan = _headerWriter.GetSpan(4);
			BinaryPrimitives.WriteInt32LittleEndian(lengthSpan, arena.Length - header);
			_headerWriter.Advance(4);

			// Hash covers everything past the checksum field — envelope body, ranges and payload.
			EnvelopeCodec.PatchChecksum(arena.AsSpan());
		}

		private static SaveLayoutResult Unpack(NativeArray<byte> data, Allocator allocator)
		{
			var span = data.AsReadOnlySpan();

			// Checksum first: the primary corruption gate, before any parsing.
			EnvelopeCodec.ValidateChecksum(span);

			var envelope = EnvelopeCodec.Read(span, out var offset);

			var rangeCount = ReadInt(span, ref offset);

			if (rangeCount != envelope.RecordCount)
				throw new SaveCorruptedException($"Range count {rangeCount} does not match record count {envelope.RecordCount}.",
					SaveCorruptedExceptionReason.RecordCountOverflow);

			if (span.Length - offset < rangeCount * RangeSize)
				throw new SaveCorruptedException($"Save truncated: {rangeCount} ranges need {rangeCount * RangeSize} bytes, {span.Length - offset} remain.",
					SaveCorruptedExceptionReason.TruncatedFile);

			var ranges = new NativeArray<ShardBlobRange>(rangeCount, allocator, NativeArrayOptions.UninitializedMemory);

			// Single cleanup point: any validation failure below must release `ranges`.
			try
			{
				for (var i = 0; i < rangeCount; i++)
				{
					var head = BinaryPrimitives.ReadUInt64LittleEndian(span[offset..]);
					var tail = BinaryPrimitives.ReadUInt64LittleEndian(span[(offset + 8)..]);
					ranges[i] = new ShardBlobRange(
						new SerializableGuid(head, tail),
						BinaryPrimitives.ReadInt32LittleEndian(span[(offset + 16)..]),
						BinaryPrimitives.ReadInt32LittleEndian(span[(offset + 20)..]));
					offset += RangeSize;
				}

				var payloadLength = ReadInt(span, ref offset);

				if (payloadLength < 0 || span.Length - offset < payloadLength)
					throw new SaveCorruptedException($"Save truncated: payload of {payloadLength} bytes declared, {span.Length - offset} remain.",
						SaveCorruptedExceptionReason.TruncatedFile);

				// Every range must land inside the payload.
				for (var i = 0; i < rangeCount; i++)
				{
					var range = ranges[i];

					if (range.Offset < 0 || range.Length < 0 || (long)range.Offset + range.Length > payloadLength)
						throw new SaveCorruptedException($"Blob range {i} [{range.Offset}, {range.Offset + range.Length}) exceeds payload of {payloadLength} bytes.",
							SaveCorruptedExceptionReason.TruncatedFile);
				}

				// No copy: the payload is the tail of the file, and the result takes the file with it.
				return new SaveLayoutResult(envelope, data, offset, payloadLength, ranges);
			}
			catch
			{
				ranges.Dispose();
				throw;
			}
		}

		private static int ReadInt(ReadOnlySpan<byte> data, ref int offset)
		{
			if (data.Length - offset < 4)
				throw new SaveCorruptedException($"Save truncated at offset {offset}.",
					SaveCorruptedExceptionReason.TruncatedFile);

			var value = BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
			offset += 4;
			return value;
		}

		public void Dispose()
		{
			_versions.Clear();
			_metadata.Clear();
			_storage?.Dispose();
		}
	}
}
