using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Layout;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using SaveLayoutTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using SaveLayoutTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Layout.SaveLayoutResult>;
#endif

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Optional capability of an <see cref="ISaveLayout"/>: kept versions of a slot, such as the
	/// previous save and backups, which can be listed, loaded and restored.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The mechanism only. Nothing is kept unless a call asks for it, and which saves to keep, how many
	/// and how often is the caller's policy (the Backups sample implements one). Version names
	/// follow <see cref="SlotVersionNames"/>; a version is stored under <c>slot/&lt;version&gt;</c> in the
	/// same format as the live save, so every reader of a save reads a version too.
	/// </para>
	/// <para>
	/// Methods whose parameter is a version name throw <see cref="System.ArgumentException"/> for a name
	/// <see cref="SlotVersionNames.IsValid"/> rejects. Listing needs a storage that implements
	/// <see cref="IListableStorage"/>.
	/// </para>
	/// <para>
	/// <see cref="ISaveLayout.DeleteAsync"/> of a layout with this capability deletes the slot's versions
	/// along with it.
	/// </para>
	/// </remarks>
	public interface IVersionedSaveLayout
	{
		/// <summary>
		/// <see cref="ISaveLayout.WriteAsync"/>, keeping the save the slot held before as
		/// <paramref name="keepPreviousAs"/> (replacing that version). Returns whether there was a
		/// previous save to keep.
		/// </summary>
		BoolTask WriteKeepingPreviousAsync(string slot, string keepPreviousAs, SaveEnvelope envelope,
			NativeArray<byte> payload, NativeArray<ShardBlobRange> ranges, CancellationToken cancellation = default);

		/// <summary>
		/// <see cref="ISaveLayout.ReadAsync"/> of a kept version. Throws
		/// <see cref="System.InvalidOperationException"/> when the slot has no such version.
		/// </summary>
		SaveLayoutTask ReadVersionAsync(string slot, string version, Allocator allocator, CancellationToken cancellation = default);

		/// <summary>Appends the slot's kept versions to <paramref name="destination"/>, in no set order, and returns how many.</summary>
		/// <exception cref="System.NotSupportedException">The storage can't list its keys.</exception>
		IntTask ListVersionsAsync(string slot, IList<SlotVersionInfo> destination, CancellationToken cancellation = default);

		/// <summary>
		/// Copies the live save (<paramref name="from"/> null) or a version to the version
		/// <paramref name="to"/>, replacing it. Returns false, changing nothing, when there is nothing to
		/// copy.
		/// </summary>
		BoolTask CopyVersionAsync(string slot, string from, string to, CancellationToken cancellation = default);

		/// <summary>
		/// Renames a version, replacing <paramref name="to"/>. Returns false, changing nothing, when the
		/// slot has no version <paramref name="from"/>.
		/// </summary>
		BoolTask RenameVersionAsync(string slot, string from, string to, CancellationToken cancellation = default);

		/// <summary>
		/// Makes a version the live save again. The version stays. The live save is kept as
		/// <paramref name="keepPreviousAs"/> when given, and replaced otherwise. Throws
		/// <see cref="System.InvalidOperationException"/> when the slot has no such version, and
		/// <see cref="SaveCorruptedException"/>, changing nothing, when the version fails its checks.
		/// </summary>
		TaskType RestoreVersionAsync(string slot, string version, string keepPreviousAs = null, CancellationToken cancellation = default);

		/// <summary>Deletes a version; a missing one is not an error.</summary>
		TaskType DeleteVersionAsync(string slot, string version, CancellationToken cancellation = default);
	}
}
