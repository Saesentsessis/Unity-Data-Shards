using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Saesentsessis.Persistence.Core;
using Unity.Collections;

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// Everything a layout read produces: the decoded envelope, one contiguous
	/// payload arena holding every shard's bytes, and the ranges indexing into it.
	/// Two native buffers total, regardless of shard count.
	/// </summary>
	/// <remarks>
	/// <see cref="Payload"/> is either a buffer of its own or a view into a larger buffer the result
	/// owns (the file as it was read, so the payload needs no copy). <see cref="Dispose"/> releases
	/// whichever it is; never dispose <see cref="Payload"/> yourself.
	/// </remarks>
	[StructLayout(LayoutKind.Sequential)]
	public struct SaveLayoutResult : IDisposable
	{
		public SaveEnvelope Envelope;
		public NativeArray<byte> Payload;
		public NativeArray<ShardBlobRange> Ranges;

		// The buffer Payload is a view into, when it is one. Disposing a view throws, so this is what
		// gets released instead.
		private NativeArray<byte> _owner;

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public SaveLayoutResult(in SaveEnvelope envelope, NativeArray<byte> payload, NativeArray<ShardBlobRange> ranges)
		{
			Envelope = envelope;
			Payload = payload;
			Ranges = ranges;
			RecoveredFromCrash = false;
			_owner = default;
		}

		/// <summary>
		/// A result whose payload is the <paramref name="payloadLength"/> bytes at
		/// <paramref name="payloadOffset"/> of <paramref name="buffer"/>, without copying them. Takes
		/// ownership of <paramref name="buffer"/>: <see cref="Dispose"/> releases it.
		/// </summary>
		/// <exception cref="ArgumentOutOfRangeException">The range doesn't lie inside
		/// <paramref name="buffer"/>; the buffer then stays the caller's.</exception>
		public SaveLayoutResult(in SaveEnvelope envelope, NativeArray<byte> buffer, int payloadOffset, int payloadLength,
			NativeArray<ShardBlobRange> ranges)
		{
			// Checked here, never left to GetSubArray: its own check exists only under
			// ENABLE_UNITY_COLLECTIONS_CHECKS, so a player would build a view past the buffer's end.
			if (payloadOffset < 0 || payloadLength < 0 || payloadOffset > buffer.Length - payloadLength)
				throw new ArgumentOutOfRangeException(nameof(payloadOffset),
					$"The payload [{payloadOffset}, +{payloadLength}) doesn't lie inside the {buffer.Length}-byte buffer.");

			Envelope = envelope;
			Payload = buffer.GetSubArray(payloadOffset, payloadLength);
			Ranges = ranges;
			RecoveredFromCrash = false;
			_owner = buffer;
		}

		/// <summary>
		/// <see cref="StorageReadResult.RecoveredFromCrash"/> of the read that decides which save this is (the
		/// envelope's). A layout sets it so <see cref="LoadResult.RecoveredFromCrash"/> can report it.
		/// </summary>
		public bool RecoveredFromCrash { get; set; }

		/// <summary>The buffer <see cref="Payload"/> views, or default when it owns its memory. Test-only.</summary>
		internal NativeArray<byte> Owner => _owner;

		public void Dispose()
		{
			if (_owner.IsCreated)
				_owner.Dispose();
			else if (Payload.IsCreated)
				Payload.Dispose();

			_owner = default;
			Payload = default;

			if (Ranges.IsCreated)
				Ranges.Dispose();
		}
	}
}
