using System.Threading;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using SlotMetadataTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.SlotMetadata>;
#else
using TaskType = System.Threading.Tasks.Task;
using SlotMetadataTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.SlotMetadata>;
#endif

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Optional capability of an <see cref="ISaveLayout"/>: an optional metadata file per save, in any
	/// format the game chooses, readable without loading the save.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>SaveManager</c> calls <see cref="CommitMetadataAsync"/> after every save the layout committed,
	/// then reports how it went in its <c>SaveResult</c> rather than failing a save that is already on
	/// storage. The layout's versions (<see cref="IVersionedSaveLayout"/>) carry their own files through
	/// keep, copy, rename, restore and delete. Both shipped layouts implement it.
	/// </para>
	/// <para>
	/// The file goes through the same storage as the save, so a transform chain compresses and encrypts it
	/// too. The envelope records the file's hash and length, so a reader can tell whether a file still
	/// belongs to its save (<see cref="SlotMetadataState"/>).
	/// </para>
	/// </remarks>
	public interface ISlotMetadataLayout
	{
		/// <summary>
		/// After a save of <paramref name="slot"/> was committed: when the previous save was kept as the version
		/// <paramref name="keptAs"/>, its metadata file goes with it; then <paramref name="metadata"/> becomes the
		/// live save's file (<see cref="SlotVersionNames.MetadataKey"/>), or, when it is empty, the live file is
		/// removed. <paramref name="metadata"/> is valid until the task completes.
		/// </summary>
		TaskType CommitMetadataAsync(string slot, NativeArray<byte> metadata, string keptAs, CancellationToken cancellation = default);

		/// <summary>
		/// Reads the metadata file of the slot's live save (<paramref name="version"/> null) or of one of its
		/// versions. With <paramref name="verify"/>, also reads the save's envelope to check the file belongs to
		/// it: a small read for <c>MultiFileSaveLayout</c>, the whole save for <c>SingleFileSaveLayout</c>.
		/// The caller disposes the result.
		/// </summary>
		SlotMetadataTask ReadMetadataAsync(string slot, string version, Allocator allocator, bool verify,
			CancellationToken cancellation = default);
	}
}
