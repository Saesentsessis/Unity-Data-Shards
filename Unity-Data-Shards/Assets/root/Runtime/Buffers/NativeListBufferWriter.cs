using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace Saesentsessis.Persistence.Buffers
{
	/// <summary>
	/// <see cref="IBufferWriter{T}"/> over a growing native buffer — the save
	/// pipeline's arena. Serializers append through the standard writer contract while
	/// the bytes land directly in unmanaged memory; the pipeline reads blob offsets
	/// from <see cref="WrittenLength"/> deltas and hands <see cref="AsArray"/> to the
	/// layout without a copy.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Standard <see cref="IBufferWriter{T}"/> rules apply: spans/memory obtained from
	/// <see cref="GetSpan"/>/<see cref="GetMemory"/> are invalidated by <see cref="Advance"/>
	/// or a subsequent Get call (the arena may reallocate on growth). Not thread-safe.
	/// </para>
	/// <para>
	/// The buffer is a <see cref="NativeArray{T}"/> of exactly the capacity asked for, not a
	/// <see cref="NativeList{T}"/> (what the class is named after): a list rounds every capacity up to a power of
	/// two, so an arena sized from the previous save held up to twice the save.
	/// </para>
	/// </remarks>
	public sealed unsafe class NativeListBufferWriter : IArenaWriter, IDisposable
	{
		private const int DefaultChunkSize = 256;

		private readonly Allocator _allocator;

		private NativeArray<byte> _buffer;
		private int _length;
		private UnmanagedMemoryManager _memoryManager;

		public NativeListBufferWriter(int initialCapacity, Allocator allocator)
		{
			_allocator = allocator;
			_buffer = new NativeArray<byte>(initialCapacity, allocator, NativeArrayOptions.UninitializedMemory);
		}

		/// <summary>Total bytes committed so far. Blob ranges are computed from before/after deltas.</summary>
		public int WrittenLength
		{
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => _length;
		}

		/// <summary>Bytes the buffer holds before it grows. Test-only.</summary>
		internal int Capacity => _buffer.Length;

		/// <summary>No-copy view over the committed bytes, valid until the next write or Dispose.</summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public NativeArray<byte> AsArray() => _buffer.GetSubArray(0, _length);

		/// <summary>Resets the writer for reuse without releasing capacity.</summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public void Clear() => _length = 0;

		public void Advance(int count)
		{
			if (count < 0 || count > _buffer.Length - _length)
				throw new ArgumentOutOfRangeException(nameof(count));

			// Bytes were already written through the span; just commit the length.
			_length += count;
		}

		public Span<byte> GetSpan(int sizeHint = 0)
		{
			EnsureFreeCapacity(sizeHint);
			return new Span<byte>((byte*)_buffer.GetUnsafePtr() + _length, _buffer.Length - _length);
		}

		public Memory<byte> GetMemory(int sizeHint = 0)
		{
			EnsureFreeCapacity(sizeHint);

			// Memory<byte> cannot wrap a raw pointer directly; a reusable MemoryManager
			// re-pointed at the current tail chunk bridges the gap for serializers that
			// prefer GetMemory (e.g. MessagePack).
			_memoryManager ??= new UnmanagedMemoryManager();
			_memoryManager.Reset((byte*)_buffer.GetUnsafePtr() + _length, _buffer.Length - _length);
			return _memoryManager.Memory;
		}

		public void Dispose()
		{
			if (_buffer.IsCreated)
				_buffer.Dispose();

			_buffer = default;
			_length = 0;
			_memoryManager = null;
		}

		private void EnsureFreeCapacity(int sizeHint)
		{
			if (sizeHint < 1)
				sizeHint = DefaultChunkSize;

			if (sizeHint <= _buffer.Length - _length)
				return;

			// Doubling keeps appending cheap; the first request says what is needed. Never past what an array can
			// hold: near 1 GB doubling would overflow.
			long required = (long)_length + sizeHint;

			if (required > int.MaxValue)
				throw new InvalidOperationException(
					$"[NativeListBufferWriter] A buffer of {required} bytes is over the 2 GB limit.");

			long wanted = _length == 0 ? required : Math.Max(required, _buffer.Length * 2L);
			var capacity = (int)Math.Min(wanted, int.MaxValue);
			var grown = new NativeArray<byte>(capacity, _allocator, NativeArrayOptions.UninitializedMemory);

			UnsafeUtility.MemCpy(grown.GetUnsafePtr(), _buffer.GetUnsafeReadOnlyPtr(), _length);
			_buffer.Dispose();
			_buffer = grown;
		}

		private sealed class UnmanagedMemoryManager : MemoryManager<byte>
		{
			private byte* _ptr;
			private int _length;

			public void Reset(byte* ptr, int length)
			{
				_ptr = ptr;
				_length = length;
			}

			public override Span<byte> GetSpan() => new(_ptr, _length);

			public override MemoryHandle Pin(int elementIndex = 0) => new(_ptr + elementIndex);

			public override void Unpin() { }

			protected override void Dispose(bool disposing) { }
		}
	}
}
