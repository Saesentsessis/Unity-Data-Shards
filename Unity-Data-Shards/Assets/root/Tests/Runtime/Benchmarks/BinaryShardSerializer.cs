using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Saesentsessis.Persistence.Core;

namespace Saesentsessis.Persistence.Tests.Benchmarks
{
	/// <summary>
	/// <see cref="BenchmarkShard"/> written straight into the arena, allocating nothing: what is left in a measurement
	/// is the pipeline's own cost, the least any serializer can reach.
	/// </summary>
	public sealed class BinaryShardSerializer : ISerializer
	{
		private const int IdSize = 16;

		public bool SupportsBackgroundSerialization => true;

		public void Serialize(object value, Type type, IBufferWriter<byte> writer)
		{
			var shard = (BenchmarkShard)value;
			int numbersSize = shard.numbers.Length * sizeof(int);
			int textSize = Encoding.UTF8.GetByteCount(shard.text);
			int size = IdSize + sizeof(int) + numbersSize + textSize;
			Span<byte> span = writer.GetSpan(size)[..size];

			MemoryMarshal.Write(span, ref shard.id);
			BinaryPrimitives.WriteInt32LittleEndian(span[IdSize..], shard.numbers.Length);
			MemoryMarshal.AsBytes(shard.numbers.AsSpan()).CopyTo(span[(IdSize + sizeof(int))..]);
			Encoding.UTF8.GetBytes(shard.text, span[(IdSize + sizeof(int) + numbersSize)..]);
			writer.Advance(size);
		}

		public object Deserialize(ReadOnlySpan<byte> data, Type type)
		{
			int count = BinaryPrimitives.ReadInt32LittleEndian(data[IdSize..]);
			ReadOnlySpan<byte> body = data[(IdSize + sizeof(int))..];
			var numbers = new int[count];
			body[..(count * sizeof(int))].CopyTo(MemoryMarshal.AsBytes(numbers.AsSpan()));

			return new BenchmarkShard
			{
				id = MemoryMarshal.Read<SerializableGuid>(data),
				numbers = numbers,
				text = Encoding.UTF8.GetString(body[(count * sizeof(int))..]),
			};
		}
	}
}
