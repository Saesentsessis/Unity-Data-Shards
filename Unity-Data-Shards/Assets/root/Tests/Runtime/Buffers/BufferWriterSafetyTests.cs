using System;
using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Storage.Transforms;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The contracts the buffer writers are relied on for elsewhere: <c>clearOnRelease</c> keeps
	/// decrypted data out of the shared pool, and a fixed region fails loudly instead of growing.
	/// </summary>
	public unsafe class BufferWriterSafetyTests
	{
		private const byte Secret = 0xAB;

		private static byte[] BackingArray(PooledArrayBufferWriter writer)
		{
			Assert.IsTrue(MemoryMarshal.TryGetArray(writer.WrittenMemory, out var segment));
			return segment.Array;
		}

		private static void WriteSecret(PooledArrayBufferWriter writer, int count)
		{
			writer.GetSpan(count)[..count].Fill(Secret);
			writer.Advance(count);
		}

		private static void AssertZeroed(byte[] array, int count, string message)
		{
			for (var i = 0; i < count; i++)
				if (array[i] != 0)
					Assert.Fail($"{message} Byte {i} of {count} is 0x{array[i]:X2}.");
		}

		#region PooledArrayBufferWriter

		[Test]
		public void Pooled_ClearOnRelease_ZeroesTheArrayItOutgrows()
		{
			using var writer = new PooledArrayBufferWriter(16, clearOnRelease: true);

			WriteSecret(writer, 16);
			var outgrown = BackingArray(writer);

			// Growth is where an array leaves mid-lifetime: it goes back to the shared pool while
			// the writer is still in use, so clearing only on Dispose would miss it.
			writer.GetSpan(outgrown.Length);

			Assert.AreNotSame(outgrown, BackingArray(writer), "The request must have forced a new array.");
			AssertZeroed(outgrown, 16, "An outgrown array must be wiped before the pool hands it to anyone else.");
		}

		[Test]
		public void Pooled_Growth_PreservesWhatWasWritten()
		{
			using var writer = new PooledArrayBufferWriter(16, clearOnRelease: true);

			WriteSecret(writer, 16);
			writer.GetSpan(BackingArray(writer).Length);

			Assert.AreEqual(16, writer.WrittenLength);

			foreach (var value in writer.WrittenSpan)
				Assert.AreEqual(Secret, value, "Wiping the old array must not cost the data that moved out of it.");
		}

		[Test]
		public void Pooled_ClearOnRelease_ZeroesTheArrayOnDispose()
		{
			var writer = new PooledArrayBufferWriter(64, clearOnRelease: true);

			WriteSecret(writer, 48);
			var array = BackingArray(writer);

			writer.Dispose();

			AssertZeroed(array, 48, "A disposed writer must not leave its contents in the pool.");
		}

		[Test]
		public void Pooled_Dispose_Twice_IsSafe()
		{
			var writer = new PooledArrayBufferWriter(64, clearOnRelease: true);

			writer.Dispose();

			// A second return would hand one array to two renters.
			Assert.DoesNotThrow(() => writer.Dispose());
		}

		[Test]
		public void Pooled_Advance_PastTheBufferOrNegative_Throws()
		{
			using var writer = new PooledArrayBufferWriter(16);
			var capacity = writer.GetSpan().Length;

			Assert.Throws<ArgumentOutOfRangeException>(() => writer.Advance(capacity + 1));
			Assert.Throws<ArgumentOutOfRangeException>(() => writer.Advance(-1));
			Assert.AreEqual(0, writer.WrittenLength, "A rejected Advance must not move the write position.");
		}

		[Test]
		public void Pooled_Clear_ResetsLengthAndReusesTheBuffer()
		{
			using var writer = new PooledArrayBufferWriter(64);

			WriteSecret(writer, 32);
			var array = BackingArray(writer);

			writer.Clear();

			Assert.AreEqual(0, writer.WrittenLength);
			Assert.AreEqual(0, writer.WrittenSpan.Length);

			WriteSecret(writer, 8);
			Assert.AreSame(array, BackingArray(writer), "Clear keeps the rented array; it is not a release.");
		}

		[Test]
		public void Pooled_GetSpan_AlwaysOffersAtLeastTheHint([Values(0, 1, 255, 4096, 100_000)] int hint)
		{
			using var writer = new PooledArrayBufferWriter(16);

			WriteSecret(writer, 10);

			Assert.GreaterOrEqual(writer.GetSpan(hint).Length, Math.Max(hint, 1));
			Assert.GreaterOrEqual(writer.GetMemory(hint).Length, Math.Max(hint, 1));
			Assert.AreEqual(10, writer.WrittenLength, "Reserving is not writing.");
		}

		#endregion

		#region FixedBufferWriter

		[Test]
		public void Fixed_WritesExactlyIntoTheRegion()
		{
			var region = stackalloc byte[8];
			var writer = new FixedBufferWriter();
			writer.Reset(region, 8);

			writer.GetSpan(4)[..4].Fill(1);
			writer.Advance(4);
			writer.GetSpan(4)[..4].Fill(2);
			writer.Advance(4);

			Assert.AreEqual(8, writer.WrittenLength);
			Assert.AreEqual(1, region[3]);
			Assert.AreEqual(2, region[4]);
			Assert.AreEqual(0, writer.GetSpan().Length, "A full region has nothing left to offer.");
		}

		[Test]
		public void Fixed_RequestLargerThanWhatIsLeft_ThrowsInsteadOfGrowing()
		{
			var region = stackalloc byte[8];
			var writer = new FixedBufferWriter();
			writer.Reset(region, 8);
			writer.Advance(6);

			// The failure this type exists to produce: a growable writer would absorb the
			// over-request silently and the payload behind the region would be overwritten.
			Assert.Throws<InvalidOperationException>(() => writer.GetSpan(3));
			Assert.DoesNotThrow(() => writer.GetSpan(2));
		}

		[Test]
		public void Fixed_Advance_PastTheRegionOrNegative_Throws()
		{
			var region = stackalloc byte[8];
			var writer = new FixedBufferWriter();
			writer.Reset(region, 8);

			Assert.Throws<ArgumentOutOfRangeException>(() => writer.Advance(9));
			Assert.Throws<ArgumentOutOfRangeException>(() => writer.Advance(-1));
			Assert.AreEqual(0, writer.WrittenLength);
		}

		[Test]
		public void Fixed_Reset_StartsOverOnTheNewRegion()
		{
			var first = stackalloc byte[4];
			var second = stackalloc byte[16];
			var writer = new FixedBufferWriter();

			writer.Reset(first, 4);
			writer.Advance(4);

			writer.Reset(second, 16);

			Assert.AreEqual(0, writer.WrittenLength);
			Assert.AreEqual(16, writer.GetSpan().Length);
		}

		[Test]
		public void Fixed_GetMemory_IsNotSupported()
		{
			var region = stackalloc byte[8];
			var writer = new FixedBufferWriter();
			writer.Reset(region, 8);

			Assert.Throws<NotSupportedException>(() => writer.GetMemory());
		}

		#endregion

		#region BufferWriterStream

		[Test]
		public void Stream_Writes_LandInTheWriterInOrder()
		{
			using var writer = new PooledArrayBufferWriter(16);
			using var stream = new BufferWriterStream(writer);

			stream.Write(new byte[] { 1, 2, 3 }, 0, 3);
			stream.WriteByte(4);
			stream.Write(new byte[] { 9, 5, 6, 9 }, 1, 2);
			stream.Write(ReadOnlySpan<byte>.Empty);
			stream.Flush();

			CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5, 6 }, writer.WrittenSpan.ToArray());
			Assert.AreEqual(6, stream.Length);
			Assert.AreEqual(6, stream.Position);
		}

		[Test]
		public void Stream_LargeWrite_GrowsTheWriter()
		{
			using var writer = new PooledArrayBufferWriter(16);
			using var stream = new BufferWriterStream(writer);
			var data = new byte[10_000];

			for (var i = 0; i < data.Length; i++)
				data[i] = (byte)i;

			stream.Write(data, 0, data.Length);

			CollectionAssert.AreEqual(data, writer.WrittenSpan.ToArray());
		}

		[Test]
		public void Stream_IsWriteOnly()
		{
			using var writer = new PooledArrayBufferWriter(16);
			using var stream = new BufferWriterStream(writer);

			Assert.IsTrue(stream.CanWrite);
			Assert.IsFalse(stream.CanRead);
			Assert.IsFalse(stream.CanSeek);
			Assert.Throws<NotSupportedException>(() => stream.Read(new byte[1], 0, 1));
			Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
			Assert.Throws<NotSupportedException>(() => stream.SetLength(0));
			Assert.Throws<NotSupportedException>(() => stream.Position = 0);
		}

		[Test]
		public void Stream_Reset_RetargetsAndRestartsTheCount()
		{
			using var first = new PooledArrayBufferWriter(16);
			using var second = new PooledArrayBufferWriter(16);
			using var stream = new BufferWriterStream(first);

			stream.WriteByte(1);
			stream.Reset(second);
			stream.WriteByte(2);

			Assert.AreEqual(1, stream.Length, "Length counts what went to the current writer.");
			CollectionAssert.AreEqual(new byte[] { 1 }, first.WrittenSpan.ToArray());
			CollectionAssert.AreEqual(new byte[] { 2 }, second.WrittenSpan.ToArray());
		}

		#endregion
	}
}
