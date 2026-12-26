using System.Collections.Generic;
using Unity.Collections;

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Optional capability of an <see cref="IStorage"/>: the operations a save needs, done before the call returns.
	/// What <c>SaveManager.TrySaveImmediately</c> runs on, for the moments no later frame is guaranteed (the
	/// application pausing or quitting).
	/// </summary>
	/// <remarks>
	/// <para>
	/// The same keys, bytes and crash safety as the asynchronous members; only the waiting differs. Callable from
	/// any thread the storage allows (<c>PlayerPrefsStorage</c>: the main thread).
	/// </para>
	/// <para>
	/// A member that would have to wait for another operation on the same resource, which may itself need the
	/// calling thread to finish, gives up after a short wait and throws <see cref="StorageBusyException"/>.
	/// </para>
	/// </remarks>
	public interface ISynchronousStorage
	{
		/// <summary>
		/// Whether the members below work here. False, for example, for <c>FileStorage</c> on WebGL (storing a
		/// file there is asynchronous) or a <c>TransformStorage</c> over a storage without them.
		/// </summary>
		bool SupportsSynchronous { get; }

		/// <summary>
		/// Whether the members below may be called from a thread-pool thread, also while operations on other keys run
		/// elsewhere. A layout that reads or writes many keys then does all of them in one trip to the thread pool;
		/// otherwise it awaits them one by one, and in a game each one ends a frame or more later. False by default.
		/// </summary>
		bool CanRunOffMainThread => false;

		/// <summary>
		/// Reads the value at <paramref name="key"/> into a new buffer the caller disposes; not found when missing.
		/// </summary>
		StorageReadResult TryRead(string key, Allocator allocator);

		/// <summary>Stores <paramref name="data"/> at <paramref name="key"/>, replacing what was there.</summary>
		void Write(string key, NativeArray<byte> data);

		/// <summary>
		/// <see cref="Write"/>, moving the previous value to <paramref name="previousKey"/> first; returns whether
		/// there was one (see <see cref="IMovableStorage.WriteKeepingPreviousAsync"/>).
		/// </summary>
		bool WriteKeepingPrevious(string key, NativeArray<byte> data, string previousKey);

		/// <summary>
		/// Moves the value to <paramref name="destination"/>, replacing it; false when there was none.
		/// </summary>
		bool Move(string source, string destination);

		/// <summary>Deletes the value; a missing one is not an error.</summary>
		void Delete(string key);

		/// <summary>
		/// Appends every key (see <see cref="IListableStorage.PopulateAsync"/>); returns how many it added.
		/// Throws <see cref="System.NotSupportedException"/> when the storage can't list.
		/// </summary>
		int Populate(IList<StorageKeyInfo> destination);
	}
}
