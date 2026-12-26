using System;
using Unity.Collections;

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// A save's metadata file, as read back: its bytes (the caller disposes them) and whether they
	/// belong to the save beside them.
	/// </summary>
	/// <remarks>
	/// The bytes are the game's own; the package never reads them. A save's envelope records the hash
	/// and length of the metadata file it was written with, which is what <see cref="State"/> is
	/// checked against.
	/// </remarks>
	public struct SlotMetadata : IDisposable
	{
		/// <summary>The file's bytes, or default when there is no file.</summary>
		public NativeArray<byte> Data;

		/// <summary>Whether a file was found and whether it was checked against its save.</summary>
		public readonly SlotMetadataState State;

		public SlotMetadata(NativeArray<byte> data, SlotMetadataState state)
		{
			Data = data;
			State = state;
		}

		/// <summary>Whether a metadata file was found.</summary>
		public readonly bool Found => Data.IsCreated;

		public void Dispose()
		{
			if (Data.IsCreated)
				Data.Dispose();

			Data = default;
		}
	}

	/// <summary>How a metadata file relates to the save beside it.</summary>
	public enum SlotMetadataState
	{
		/// <summary>No file, and (when checked) the save references none.</summary>
		None = 0,

		/// <summary>
		/// Not checked against its save: no check was asked for, or the save couldn't be read or decoded to check
		/// it. <see cref="SlotMetadata.Found"/> says whether there is a file.
		/// </summary>
		Unverified,

		/// <summary>The file is the one the save was written with.</summary>
		Matches,

		/// <summary>
		/// The file doesn't belong to the save: it differs from the one the save references, the save
		/// references a file that is missing, or there is a file the save doesn't reference. A crash between
		/// the save and its metadata write leaves this; the next save of the slot repairs it.
		/// </summary>
		Stale,
	}
}
