using System.Collections.Generic;
using System.Threading;
#if PERSISTENCE_HAS_UNITASK
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
#else
using IntTask = System.Threading.Tasks.Task<int>;
#endif

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Optional capability of an <see cref="ISaveLayout"/>: deleting files that interrupted saves and deletes
	/// left behind, its storage's (<see cref="ICleanableStorage"/>) and its own. <c>SaveManager.DeleteLeftoversAsync</c>
	/// drives it.
	/// </summary>
	/// <remarks>
	/// The calls are split so the caller can serialize each slot's clean-up with that slot's other
	/// operations: a layout's own leftovers are told apart from a save in progress only by what the slot's
	/// committed envelopes name, so <see cref="DeleteLeftoversAsync"/> must never run at the same time as
	/// another operation on its slot. Both shipped layouts implement it.
	/// </remarks>
	public interface ICleanableSaveLayout
	{
		/// <summary>
		/// Deletes the storage's leftovers when it is an <see cref="ICleanableStorage"/>; returns how many
		/// files it deleted (0 for a storage that leaves none).
		/// </summary>
		IntTask DeleteStorageLeftoversAsync(CancellationToken cancellation = default);

		/// <summary>
		/// Adds every slot that may hold leftover files of the layout's own to <paramref name="destination"/>;
		/// returns how many it added.
		/// </summary>
		IntTask PopulateLeftoverSlotsAsync(IList<string> destination, CancellationToken cancellation = default);

		/// <summary>
		/// Deletes the layout's own leftover files of <paramref name="slot"/>; returns how many it deleted. Never
		/// called while another operation on the slot runs.
		/// </summary>
		IntTask DeleteLeftoversAsync(string slot, CancellationToken cancellation = default);
	}
}
