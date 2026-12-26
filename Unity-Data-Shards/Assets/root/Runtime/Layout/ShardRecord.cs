using System;
using System.Runtime.InteropServices;
using Saesentsessis.Persistence.Core;

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// One record per persisted shard: its identity, an index into the envelope's deduplicated type
	/// table, and the generation of the file that holds it.
	/// <para>
	/// This struct is written to disk verbatim (the record block is a single memcpy), so its
	/// layout IS the wire format: a 24-byte stride in format v5. Format v4 had no
	/// <see cref="Generation"/> and a 20-byte stride; <see cref="EnvelopeCodec"/> still reads it and
	/// reports generation 0. <c>Pack = 4</c> stays so the stride never depends on a runtime's
	/// alignment rules (an undersized explicit <c>Size</c> is never used: Mono, IL2CPP and CoreCLR are
	/// not guaranteed to agree on one, and a disagreement would make Editor-written saves unreadable
	/// in a player).
	/// </para>
	/// </summary>
	[Serializable]
	[StructLayout(LayoutKind.Sequential, Pack = 4)]
	public struct ShardRecord
	{
		public SerializableGuid Id;
		public int TypeIndex;

		/// <summary>
		/// Which file holds the shard, for layouts that keep each shard in its own file and never
		/// overwrite one in place (<see cref="MultiFileSaveLayout"/>: a rewritten shard goes to a new
		/// key, and the envelope names the generation it committed). 0 for layouts that don't use it,
		/// and for every record of a format v4 save.
		/// </summary>
		public uint Generation;
	}
}
