using System;
using System.Buffers.Binary;

namespace Saesentsessis.Persistence.Samples.Demo
{
	/// <summary>
	/// What the save list shows about a save. It is stored as the save's metadata file, which is read without loading
	/// the save. The format is the game's own: here four little-endian integers.
	/// </summary>
	public readonly struct SaveSummary
	{
		/// <summary>Bytes of a written summary.</summary>
		public const int Size = 16;

		// Raise it when the fields change; summaries of older saves then read as missing until the next save.
		private const int Version = 1;

		public readonly int Level;
		public readonly int Gold;
		public readonly int ItemCount;

		public SaveSummary(int level, int gold, int itemCount)
		{
			Level = level;
			Gold = gold;
			ItemCount = itemCount;
		}

		public static SaveSummary Of(GameState state)
			=> new(state.Hero.Level, state.Hero.Gold, state.Inventory.TotalCount);

		public static bool TryRead(ReadOnlySpan<byte> source, out SaveSummary summary)
		{
			summary = default;

			if (source.Length != Size || BinaryPrimitives.ReadInt32LittleEndian(source) != Version)
				return false;

			summary = new SaveSummary(
				BinaryPrimitives.ReadInt32LittleEndian(source[4..]),
				BinaryPrimitives.ReadInt32LittleEndian(source[8..]),
				BinaryPrimitives.ReadInt32LittleEndian(source[12..]));
			return true;
		}

		public void Write(Span<byte> destination)
		{
			BinaryPrimitives.WriteInt32LittleEndian(destination, Version);
			BinaryPrimitives.WriteInt32LittleEndian(destination[4..], Level);
			BinaryPrimitives.WriteInt32LittleEndian(destination[8..], Gold);
			BinaryPrimitives.WriteInt32LittleEndian(destination[12..], ItemCount);
		}
	}
}
