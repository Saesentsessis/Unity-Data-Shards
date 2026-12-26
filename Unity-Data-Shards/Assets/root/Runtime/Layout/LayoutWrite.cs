using Saesentsessis.Persistence.Core;
using Unity.Collections;

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// One save for a layout to write: what <see cref="IVersionedSaveLayout.WriteKeepingPreviousAsync"/> and
	/// <see cref="ISynchronousSaveLayout.Write"/> take.
	/// </summary>
	/// <remarks>
	/// Owns nothing: the arrays, and the ones inside <see cref="Envelope"/>, belong to the caller and stay valid until
	/// the write returns or its task completes.
	/// </remarks>
	public struct LayoutWrite
	{
		public string Slot;

		/// <summary>
		/// The version the slot's previous save is kept as (<see cref="SlotVersionNames"/>), replacing that version.
		/// Null: the previous save is replaced; only <see cref="ISynchronousSaveLayout.Write"/> accepts it.
		/// </summary>
		public string KeepPreviousAs;

		public SaveEnvelope Envelope;

		/// <summary>
		/// The shards' bytes, with the space asked for through <see cref="ISaveLayout.HeaderReservation"/> and
		/// <see cref="ISaveLayout.BlobReservation"/>, which the layout fills.
		/// </summary>
		public NativeArray<byte> Payload;

		/// <summary>Where each written shard lies in <see cref="Payload"/>.</summary>
		public NativeArray<ShardBlobRange> Ranges;
	}
}
