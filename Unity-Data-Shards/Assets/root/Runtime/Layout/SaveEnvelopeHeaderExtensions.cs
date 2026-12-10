using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Saesentsessis.Persistence.Core;
using Unity.Collections.LowLevel.Unsafe;

namespace Saesentsessis.Persistence.Layout
{
	internal static class SaveEnvelopeHeaderExtensions
	{
		/// <summary>
		/// Reads the header off the front of <paramref name="data"/> and returns its size for the
		/// version it declares, i.e. the offset at which the type table begins: 32 bytes for format v4,
		/// whose header ends at the record count (the later fields read as zero), 64 otherwise. Reading
		/// is unaligned-safe.
		/// </summary>
		/// <remarks>
		/// A buffer shorter than the declared size is read as far as it goes, with the rest zero, so the
		/// magic and version can still be judged first. Throws only when even the v4 fields aren't
		/// there; <see cref="EnvelopeCodec.Read"/> checks the returned size against the buffer.
		/// </remarks>
		public static int ParseEnvelopeHeader(this ReadOnlySpan<byte> data, out SaveEnvelopeHeader result)
		{
			if (data.Length < SaveEnvelopeHeader.V4HeaderSize)
				throw new SaveCorruptedException(
					$"Buffer of {data.Length} bytes is too short for an envelope header.",
					SaveCorruptedExceptionReason.EnvelopeTruncated);

			var size = BinaryPrimitives.ReadInt32LittleEndian(data[8..]) == 4
				? SaveEnvelopeHeader.V4HeaderSize
				: SaveEnvelopeHeader.HeaderSize;

			Span<byte> buffer = stackalloc byte[SaveEnvelopeHeader.HeaderSize];
			buffer.Clear();
			data[..Math.Min(size, data.Length)].CopyTo(buffer);

			result = MemoryMarshal.Read<SaveEnvelopeHeader>(buffer);
			return size;
		}
	}
}
