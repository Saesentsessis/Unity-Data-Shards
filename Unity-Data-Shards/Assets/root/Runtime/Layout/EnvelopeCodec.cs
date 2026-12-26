using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Saesentsessis.Persistence.Core;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// Fixed binary codec for <see cref="SaveEnvelope"/>, format v5 (v4 is still read):
	/// <code>
	/// [Checksum:8] | hashed region: [FormatVersion:4][Magic:4][TimestampUtc:8][TypeCount:4][RecordCount:4]
	///   v5 only:    [MetadataHash:8][Sequence:8][MetadataLength:4][Flags:4][Reserved:8]   (64 bytes in all)
	///   per type:   [nameLen:4][utf8 name][asmLen:4][utf8 asm][schemaVersion:4]
	///   per record: [guid:16][typeIndex:4][generation:4]   (v5; one memcpy for the whole block)
	///               [guid:16][typeIndex:4]                 (v4; generation reads as 0)
	///   (single-file layouts append [ranges][payload] here)
	/// </code>
	/// Every write is v5. A release that only reads v4 refuses a v5 save as
	/// <see cref="SaveCorruptedExceptionReason.UnsupportedVersion"/>, which is the honest answer for a
	/// save made by a newer version.
	/// The checksum (xxHash3-64) covers everything from <see cref="HashedRegionOffset"/> to the end
	/// of the buffer the layout hands in — single-file layouts append ranges and payload after the
	/// envelope, so those are hashed too. Only the checksum field itself sits outside the hash: the
	/// version and magic are inside it, so a flipped version bit cannot silently steer the reader
	/// to a different decoder. Both counts live in the fixed header, which lets a decoder size and
	/// bounds-check the entire body before parsing any of it.
	/// <para>
	/// <b>The format is little-endian only.</b> The 64-byte header and the record block are
	/// transferred as raw struct memory, so their in-memory layout is the wire layout. Every Unity
	/// target is little-endian; <see cref="AssertLittleEndian"/> fails loudly if that ever stops
	/// being true rather than writing files nothing can read back. Variable-length fields (string
	/// lengths, schema versions) still go through <see cref="BinaryPrimitives"/>, which is safe on
	/// unaligned addresses.
	/// </para>
	/// <para>
	/// Format v3 is <b>not</b> supported and cannot be read. It left the version outside the hashed
	/// region and split the two counts across the variable-length type table; both were corrected
	/// by a clean break rather than a compatibility shim.
	/// </para>
	/// </summary>
	public static class EnvelopeCodec
	{
		/// <summary>Start of the checksummed region: everything past the 8-byte checksum field.</summary>
		internal const int HashedRegionOffset = 8;

		// Sanity caps: corrupted counts must fail fast instead of allocating gigabytes.
		private const int MaxCount = 1_000_000;
		private const int MaxStringBytes = 64 * 1024;

		// Smallest possible encoded type entry: two empty strings plus a schema version.
		private const int MinTypeEntryBytes = 4 + 4 + 4;

		// A format v4 record: [guid:16][typeIndex:4], no generation.
		private const int V4RecordSize = 16 + 4;

		private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

		/// <summary>
		/// The <b>exact</b> number of bytes <see cref="Write"/> will append for this envelope.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Needed wherever the envelope has to be followed immediately by other data — a layout that
		/// reserves room for it at the head of the payload arena cannot use a bound, because the
		/// slack would become a gap between the header and the payload, and the file format has no
		/// way to express one.
		/// </para>
		/// <para>
		/// Costs a UTF-8 length pass per <i>type</i>, not per record. That is what makes it
		/// affordable: a save with ten thousand shards still has a handful of distinct types, while
		/// the record block — the part that scales — is a multiplication.
		/// </para>
		/// </remarks>
		public static int ExactEncodedSize(in SaveEnvelope envelope)
		{
			long size = UnsafeUtility.SizeOf<SaveEnvelopeHeader>()
				+ (long)envelope.RecordCount * UnsafeUtility.SizeOf<ShardRecord>();

			for (var i = 0; i < envelope.TypeCount; i++)
			{
				ref readonly var type = ref envelope.Types[i];

				// [nameLen:4][utf8 name][asmLen:4][utf8 asm][schemaVersion:4]
				size += MinTypeEntryBytes + Utf8.GetByteCount(type.TypeName) + Utf8.GetByteCount(type.AssemblyName);
			}

			if (size > int.MaxValue)
				throw new InvalidOperationException(
					$"Envelope encodes to {size} bytes, past the {int.MaxValue}-byte buffer limit.");

			return (int)size;
		}

		/// <summary>
		/// Upper bound on the bytes <see cref="Write"/> appends for this envelope, and on the
		/// largest reservation it makes along the way. Size a growable assembly buffer with this and
		/// the encode cannot trigger a reallocation; use <see cref="ExactEncodedSize"/> when the
		/// region is fixed or something must follow the envelope contiguously.
		/// </summary>
		/// <remarks>
		/// A cheap ceiling: strings are counted at three bytes per UTF-16 char, so this needs no
		/// UTF-8 pass. Use it to pre-size a <i>growable</i> buffer that should not have to grow.
		/// Anything that must be laid out exactly — a fixed region, or data placed immediately after
		/// the envelope — needs <see cref="ExactEncodedSize"/> instead; the slack here would become a
		/// gap the format cannot express.
		/// </remarks>
		public static int MaxEncodedSize(in SaveEnvelope envelope)
		{
			long size = UnsafeUtility.SizeOf<SaveEnvelopeHeader>()
				+ (long)envelope.RecordCount * UnsafeUtility.SizeOf<ShardRecord>();

			for (var i = 0; i < envelope.TypeCount; i++)
			{
				ref readonly var type = ref envelope.Types[i];

				// [nameLen:4][utf8 name][asmLen:4][utf8 asm][schemaVersion:4]
				size += MinTypeEntryBytes + 3L * type.TypeName.Length + 3L * type.AssemblyName.Length;
			}

			if (size > int.MaxValue)
				throw new InvalidOperationException(
					$"Envelope needs up to {size} bytes to encode, past the {int.MaxValue}-byte buffer limit.");

			return (int)size;
		}

		/// <summary>
		/// Appends the encoded envelope to the writer, single pass (no pre-sizing scan).
		/// The checksum field is written with whatever the envelope holds, which is not yet the right
		/// value: the layout overwrites it via <see cref="PatchChecksum"/> once the full buffer
		/// (envelope + any appended payload) is assembled.
		/// </summary>
		public static void Write(in SaveEnvelope envelope, IBufferWriter<byte> writer)
		{
			AssertLittleEndian();

			// Flush the header directly into the stream memory.
			var headerSize = UnsafeUtility.SizeOf<SaveEnvelopeHeader>();
			var headerSpan = writer.GetSpan(headerSize)[..headerSize];

			// Always the current version: an envelope decoded from an older save keeps that save's
			// version in its header, and writing it back as is would label v5 records as v4.
			var header = envelope.Header;
			header.FormatVersion = SaveEnvelope.CurrentFormatVersion;

			// Reserved fields mean nothing yet, so they are written as zero even when an envelope decoded from
			// a save carried something there: a later release that gives them a meaning must find zero, not
			// whatever an older file held.
			header.Sequence = 0;
			header.Flags = 0;
			header.Reserved = 0;
			MemoryMarshal.Write(headerSpan, ref header);

			writer.Advance(headerSize);

			for (var i = 0; i < envelope.TypeCount; i++)
			{
				ref readonly var type = ref envelope.Types[i];
				WriteString(writer, type.TypeName);
				WriteString(writer, type.AssemblyName);
				WriteInt(writer, type.SchemaVersion);
			}

			if (envelope.RecordCount == 0)
				return;

			// Records are fixed-size unmanaged structs: one reservation and one memcpy for the whole
			// block. Records is already sliced to RecordCount, so a pooled tail can never leak out.
			var recordsAsBytes = MemoryMarshal.AsBytes(envelope.Records);
			var span = writer.GetSpan(recordsAsBytes.Length)[..recordsAsBytes.Length];

			recordsAsBytes.CopyTo(span);
			writer.Advance(recordsAsBytes.Length);
		}

		/// <summary>
		/// Decodes an envelope. The magic and version are checked first, then every count is
		/// sanity-capped and weighed against the bytes actually remaining, so truncated or corrupted
		/// data throws <see cref="SaveCorruptedException"/> instead of reading wild or allocating on
		/// a hostile count. <paramref name="bytesConsumed"/> is where appended data (ranges/payload)
		/// begins for single-file layouts.
		/// </summary>
		public static SaveEnvelope Read(ReadOnlySpan<byte> data, out int bytesConsumed)
		{
			var offset = ReadValidatedHeader(data, out var header, out var recordSize);
			var isV4 = recordSize == V4RecordSize;

			var types = new SerializedType[header.TypeCount];

			for (var i = 0; i < header.TypeCount; i++)
			{
				var typeName = ReadString(data, ref offset);
				var assemblyName = ReadString(data, ref offset);
				var schemaVersion = ReadInt(data, ref offset);
				types[i] = new SerializedType(typeName, assemblyName, schemaVersion);
			}

			var records = new ShardRecord[header.RecordCount];
			var block = RecordBlock(data, offset, header.RecordCount, recordSize);

			for (var i = 0; i < header.RecordCount; i++)
			{
				ref var record = ref records[i];
				record = RecordAt(block, i, isV4);

				// Every type index must point inside the type table.
				if (math.asuint(record.TypeIndex) >= header.TypeCount)
					throw new SaveCorruptedException(
						$"Record {i} references type index {record.TypeIndex}, but only {header.TypeCount} types are stored.",
						SaveCorruptedExceptionReason.TypeIndexOutOfRange);
			}

			bytesConsumed = offset + block.Length;
			return SaveEnvelope.Create(header, types, records);
		}

		/// <summary>
		/// The record block of an envelope, found without decoding its type table: what a caller that only
		/// needs the shard ids and generations reads, allocating nothing. Validated like <see cref="Read"/>,
		/// except the type names' bytes and the records' type indices. <paramref name="bytesConsumed"/> is the
		/// end of the block. Read each record with <see cref="RecordAt"/>.
		/// </summary>
		internal static ReadOnlySpan<byte> ReadRecordBlock(ReadOnlySpan<byte> data, out int recordCount,
			out bool isV4, out int bytesConsumed)
		{
			int offset = ReadValidatedHeader(data, out SaveEnvelopeHeader header, out int recordSize);

			for (int i = 0; i < header.TypeCount; i++)
			{
				SkipString(data, ref offset);
				SkipString(data, ref offset);
				ReadInt(data, ref offset);
			}

			ReadOnlySpan<byte> block = RecordBlock(data, offset, header.RecordCount, recordSize);
			recordCount = header.RecordCount;
			isV4 = recordSize == V4RecordSize;
			bytesConsumed = offset + block.Length;
			return block;
		}

		/// <summary>
		/// Record <paramref name="index"/> of a block from <see cref="ReadRecordBlock"/> (v4 records read generation 0).
		/// </summary>
		internal static ShardRecord RecordAt(ReadOnlySpan<byte> block, int index, bool isV4)
		{
			if (isV4 == false)
				return MemoryMarshal.Read<ShardRecord>(block.Slice(index * UnsafeUtility.SizeOf<ShardRecord>()));

			ReadOnlySpan<byte> record = block.Slice(index * V4RecordSize, V4RecordSize);

			return new ShardRecord
			{
				Id = MemoryMarshal.Read<SerializableGuid>(record),
				TypeIndex = BinaryPrimitives.ReadInt32LittleEndian(record.Slice(16, 4)),
				Generation = 0
			};
		}

		private static ReadOnlySpan<byte> RecordBlock(ReadOnlySpan<byte> data, int offset, int recordCount, int recordSize)
		{
			int recordsByteSize = recordCount * recordSize;

			// Re-checked against the true offset: the type table before it took a variable amount.
			if (data.Length - offset < recordsByteSize)
				throw new SaveCorruptedException(
					$"Envelope truncated: {recordCount} records need {recordsByteSize} bytes, {data.Length - offset} remain.",
					SaveCorruptedExceptionReason.EnvelopeTruncated);

			return data.Slice(offset, recordsByteSize);
		}

		/// <summary>
		/// Parses and validates the fixed header: magic, version, counts and the smallest body they describe.
		/// Returns the offset of the type table.
		/// </summary>
		private static int ReadValidatedHeader(ReadOnlySpan<byte> data, out SaveEnvelopeHeader header, out int recordSize)
		{
			AssertLittleEndian();

			var offset = data.ParseEnvelopeHeader(out header);

			// Cheapest rejection first: is this one of ours at all?
			if (header.Magic != SaveEnvelopeHeader.ExpectedMagic)
				throw new SaveCorruptedException(
					$"Envelope magic {header.Magic:x8} does not match {SaveEnvelopeHeader.ExpectedMagic:x8} — this data was not written by Unity Data Shards.",
					SaveCorruptedExceptionReason.InvalidMagic);

			if (header.FormatVersion < SaveEnvelope.OldestReadableFormatVersion
				|| header.FormatVersion > SaveEnvelope.CurrentFormatVersion)
				throw new SaveCorruptedException(
					$"Unsupported envelope version {header.FormatVersion}: this version reads " +
					$"{SaveEnvelope.OldestReadableFormatVersion} to {SaveEnvelope.CurrentFormatVersion}.",
					SaveCorruptedExceptionReason.UnsupportedVersion);

			if (data.Length < offset)
				throw new SaveCorruptedException(
					$"Envelope truncated: its {offset}-byte header needs more than the {data.Length} bytes present.",
					SaveCorruptedExceptionReason.EnvelopeTruncated);

			if (header.MetadataLength < 0)
				throw new SaveCorruptedException($"Envelope metadata length {header.MetadataLength} is negative.",
					SaveCorruptedExceptionReason.EnvelopeTruncated);

			if ((uint)header.TypeCount > MaxCount)
				throw new SaveCorruptedException($"Envelope type count {header.TypeCount} is out of range.",
					SaveCorruptedExceptionReason.TypeCountOverflow);

			if ((uint)header.RecordCount > MaxCount)
				throw new SaveCorruptedException($"Envelope record count {header.RecordCount} is out of range.",
					SaveCorruptedExceptionReason.RecordCountOverflow);

			recordSize = header.FormatVersion == 4 ? V4RecordSize : UnsafeUtility.SizeOf<ShardRecord>();

			// Both counts sit in the fixed header, so the smallest body they could possibly describe
			// is known before a single byte of it is parsed. Checking that here means a hostile count
			// cannot drive a multi-megabyte allocation out of a few dozen bytes of input.
			var minimumBody = (long)header.TypeCount * MinTypeEntryBytes + (long)header.RecordCount * recordSize;

			if (minimumBody > data.Length - offset)
				throw new SaveCorruptedException(
					$"Envelope truncated: {header.TypeCount} types and {header.RecordCount} records need at least {minimumBody} bytes, {data.Length - offset} remain.",
					SaveCorruptedExceptionReason.EnvelopeTruncated);

			return offset;
		}

		/// <summary>xxHash3-64 of <paramref name="data"/>, as the metadata reference and multi-file shard files use it.</summary>
		public static unsafe ulong Hash(ReadOnlySpan<byte> data)
		{
			// `fixed` yields a null pointer for empty spans; hash a valid dummy address with length 0
			// to get the canonical empty-input hash instead.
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

		/// <summary>xxHash3-64 over the hashed region: everything past the checksum field.</summary>
		public static unsafe ulong ComputeChecksum(ReadOnlySpan<byte> encoded)
		{
			if (encoded.Length < HashedRegionOffset)
				throw new SaveCorruptedException($"Buffer too small for an envelope header ({encoded.Length} bytes).",
					SaveCorruptedExceptionReason.EnvelopeTruncated);

			var region = encoded[HashedRegionOffset..];

			fixed (byte* ptr = region)
			{
				var hash = xxHash3.Hash64(ptr, region.Length);
				return ((ulong)hash.y << 32) | hash.x;
			}
		}

		/// <summary>Computes the checksum of the assembled buffer and writes it into the checksum slot.</summary>
		public static void PatchChecksum(Span<byte> encoded)
		{
			var checksum = ComputeChecksum(encoded);
			BinaryPrimitives.WriteUInt64LittleEndian(encoded, checksum);
		}

		/// <summary>
		/// Verifies the stored checksum against the buffer content. Layouts call this
		/// BEFORE <see cref="Read"/> parses anything — the checksum is the primary
		/// corruption gate; Read's bounds checks are defense in depth.
		/// </summary>
		public static void ValidateChecksum(ReadOnlySpan<byte> encoded)
		{
			var computed = ComputeChecksum(encoded);
			var stored = BinaryPrimitives.ReadUInt64LittleEndian(encoded);

			if (computed != stored)
				throw new SaveCorruptedException($"Checksum mismatch: stored {stored:x16}, computed {computed:x16}. The save data is corrupted.",
					SaveCorruptedExceptionReason.ChecksumMismatch);
		}

		/// <summary>
		/// The header and record block are raw struct memory, so a big-endian host would emit files
		/// no little-endian host could read back. No Unity target is big-endian; this exists so that
		/// if one ever appears the failure is immediate and obvious instead of silent data loss.
		/// </summary>
		private static void AssertLittleEndian()
		{
			if (BitConverter.IsLittleEndian == false)
				throw new PlatformNotSupportedException(
					"The Unity Data Shards envelope format is little-endian only; this platform is big-endian.");
		}

		private static void WriteInt(IBufferWriter<byte> writer, int value)
		{
			var span = writer.GetSpan(4);
			BinaryPrimitives.WriteInt32LittleEndian(span, value);
			writer.Advance(4);
		}

		/// <summary>
		/// Writes <c>[byteLength:4][utf8]</c>, reserving <b>exactly</b> what it writes.
		/// </summary>
		/// <remarks>
		/// The reservation used to be the 3-bytes-per-UTF-16-char worst case, which a growable
		/// writer absorbed silently. It is not free against a fixed region: a caller that sized the
		/// region with <see cref="ExactEncodedSize"/> would see the last string demand more than
		/// remains, even though the total fits. That is only visible when nothing follows to soak up
		/// the slack — an envelope with a single record — which is why it survived every multi-shard
		/// test. Counting first costs one pass over a short name and makes the reservation match the
		/// accounting.
		/// </remarks>
		private static void WriteString(IBufferWriter<byte> writer, string value)
		{
			var byteCount = Utf8.GetByteCount(value);

			// Gated: this validates OUR OWN data, so it is a development-time contract check, not a
			// corruption gate. A type or assembly name this long is a bug in the caller — and the
			// save it would produce is one ReadString refuses to decode.
#if ENABLE_PERSISTENCE_INTEGRITY_CHECKS
			if ((uint)byteCount > MaxStringBytes)
				throw new ArgumentException(
					$"Envelope string encodes to {byteCount} bytes, over the {MaxStringBytes} limit.", nameof(value));
#endif

			var span = writer.GetSpan(4 + byteCount);

			BinaryPrimitives.WriteInt32LittleEndian(span, byteCount);
			Utf8.GetBytes(value.AsSpan(), span[4..]);

			writer.Advance(4 + byteCount);
		}

		private static int ReadInt(ReadOnlySpan<byte> data, ref int offset)
		{
			if (BinaryPrimitives.TryReadInt32LittleEndian(data[offset..], out var value) == false)
				throw new SaveCorruptedException($"Envelope truncated at offset {offset} (need 4 bytes, {data.Length - offset} remain).",
						SaveCorruptedExceptionReason.EnvelopeTruncated);

			offset += 4;
			return value;
		}

		private static string ReadString(ReadOnlySpan<byte> data, ref int offset)
		{
			var byteCount = SkipString(data, ref offset);
			return Utf8.GetString(data.Slice(offset - byteCount, byteCount));
		}

		/// <summary>Validates a length-prefixed string and steps past it; returns its byte count.</summary>
		private static int SkipString(ReadOnlySpan<byte> data, ref int offset)
		{
			var byteCount = ReadInt(data, ref offset);

			// Never gated. The unsigned cast is the only rejection of a NEGATIVE length, which the
			// signed truncation check below passes straight through — leaving data.Slice to throw
			// ArgumentOutOfRangeException instead of SaveCorruptedException, so a caller's
			// restore-from-backup path would never see it. Untrusted bytes get identical
			// validation in every build; only the checks on our own data are optional.
			if ((uint)byteCount > MaxStringBytes)
				throw new SaveCorruptedException($"Envelope string length {byteCount} at offset {offset} is out of range.",
					SaveCorruptedExceptionReason.EnvelopeTruncated);

			if (data.Length - offset < byteCount)
				throw new SaveCorruptedException($"Envelope truncated at offset {offset} (need {byteCount} bytes, {data.Length - offset} remain).",
					SaveCorruptedExceptionReason.EnvelopeTruncated);

			offset += byteCount;
			return byteCount;
		}
	}
}
