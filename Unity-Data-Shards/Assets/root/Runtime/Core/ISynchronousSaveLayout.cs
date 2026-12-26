using Saesentsessis.Persistence.Layout;
using Unity.Collections;

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Optional capability of an <see cref="ISaveLayout"/>: a save written before the call returns, over a
	/// storage that is an <see cref="ISynchronousStorage"/>. <c>SaveManager.TrySaveImmediately</c> drives it.
	/// </summary>
	/// <remarks>
	/// Writes exactly what the asynchronous write would, with the same commit point and crash safety. Clean-up
	/// that isn't needed for the save to be whole (deleting files a commit replaced) may be left to the slot's next
	/// save. Both shipped layouts implement it.
	/// </remarks>
	public interface ISynchronousSaveLayout
	{
		/// <summary>Whether <see cref="Write"/> works: the storage is synchronous here.</summary>
		bool SupportsSynchronous { get; }

		/// <summary>
		/// <see cref="ISaveLayout.WriteAsync"/>, or with <see cref="LayoutWrite.KeepPreviousAs"/>
		/// <see cref="IVersionedSaveLayout.WriteKeepingPreviousAsync"/>, done before returning. Returns whether a
		/// previous save was kept.
		/// </summary>
		bool Write(in LayoutWrite write);

		/// <summary><see cref="ISlotMetadataLayout.CommitMetadataAsync"/>, done before returning.</summary>
		void CommitMetadata(string slot, NativeArray<byte> metadata, string keptAs);
	}
}
