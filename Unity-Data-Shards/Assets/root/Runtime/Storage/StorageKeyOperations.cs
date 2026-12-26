using System;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
#else
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
#endif

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// Moves and copies between keys of any <see cref="IStorage"/>: through the storage itself when it
	/// implements <see cref="IMovableStorage"/>, and by reading the value and writing it under the new
	/// key otherwise.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The fallback costs one read and one write of the value (plus a delete for a move), and holds the
	/// value in native memory in between. Its order keeps every step recoverable: a move writes the
	/// destination before deleting the source, and a keeping write copies the previous value before
	/// overwriting it, so a crash leaves a duplicate at worst, never a lost value.
	/// </para>
	/// <para>
	/// Also forwards a leftover clean-up to storages that have one (<see cref="ICleanableStorage"/>).
	/// </para>
	/// </remarks>
	public static class StorageKeyOperations
	{
		/// <summary>
		/// See <see cref="ICleanableStorage.DeleteLeftoversAsync"/>; 0 for a storage that leaves none.
		/// </summary>
		public static IntTask DeleteLeftoversAsync(IStorage storage, CancellationToken cancellation = default)
		{
			if (storage == null)
				throw new ArgumentNullException(nameof(storage));

			return storage is ICleanableStorage cleanable
				? cleanable.DeleteLeftoversAsync(cancellation)
				: PersistenceTask.FromResult(0);
		}

		/// <summary>See <see cref="IMovableStorage.MoveAsync"/>.</summary>
		public static BoolTask MoveAsync(IStorage storage, string source, string destination, CancellationToken cancellation = default)
		{
			ThrowIfInvalid(storage, source, destination);

			return storage is IMovableStorage movable
				? movable.MoveAsync(source, destination, cancellation)
				: MoveByCopyAsync(storage, source, destination, cancellation);
		}

		/// <summary>See <see cref="IMovableStorage.CopyAsync"/>.</summary>
		public static BoolTask CopyAsync(IStorage storage, string source, string destination, CancellationToken cancellation = default)
		{
			ThrowIfInvalid(storage, source, destination);

			return storage is IMovableStorage movable
				? movable.CopyAsync(source, destination, cancellation)
				: CopyByReadAsync(storage, source, destination, cancellation);
		}

		/// <summary>See <see cref="IMovableStorage.WriteKeepingPreviousAsync"/>.</summary>
		public static BoolTask WriteKeepingPreviousAsync(IStorage storage, string key, NativeArray<byte> data, string previousKey,
			CancellationToken cancellation = default)
		{
			ThrowIfInvalid(storage, key, previousKey);

			return storage is IMovableStorage movable
				? movable.WriteKeepingPreviousAsync(key, data, previousKey, cancellation)
				: WriteAfterCopyAsync(storage, key, data, previousKey, cancellation);
		}

		/// <summary>
		/// <paramref name="storage"/>'s synchronous members, when it has them and they work here; null otherwise.
		/// </summary>
		public static ISynchronousStorage AsSynchronous(IStorage storage)
			=> storage is ISynchronousStorage synchronous && synchronous.SupportsSynchronous ? synchronous : null;

		/// <summary>The fallback move, also for decorators that pass moves to a storage that can't make them.</summary>
		internal static async BoolTask MoveByCopyAsync(IStorage storage, string source, string destination, CancellationToken cancellation)
		{
			if (await CopyByReadAsync(storage, source, destination, cancellation) == false)
				return false;

			await storage.DeleteAsync(source, cancellation);
			return true;
		}

		internal static async BoolTask CopyByReadAsync(IStorage storage, string source, string destination, CancellationToken cancellation)
		{
			var read = await storage.TryReadAsync(source, Allocator.Persistent, cancellation);

			if (read.Found == false)
				return false;

			try
			{
				await storage.WriteAsync(destination, read.Data, cancellation);
			}
			finally
			{
				read.Dispose();
			}

			return true;
		}

		internal static async BoolTask WriteAfterCopyAsync(IStorage storage, string key, NativeArray<byte> data, string previousKey,
			CancellationToken cancellation)
		{
			// Copy first: a crash between the two steps leaves the previous value twice, not zero times.
			var kept = await CopyByReadAsync(storage, key, previousKey, cancellation);
			await storage.WriteAsync(key, data, cancellation);
			return kept;
		}

		/// <summary>The synchronous fallback move: <see cref="MoveByCopyAsync"/> on the calling thread.</summary>
		internal static bool MoveByCopy(ISynchronousStorage storage, string source, string destination)
		{
			if (CopyByRead(storage, source, destination) == false)
				return false;

			storage.Delete(source);
			return true;
		}

		/// <summary>
		/// The synchronous fallback keeping write: <see cref="WriteAfterCopyAsync"/> on the calling thread.
		/// </summary>
		internal static bool WriteAfterCopy(ISynchronousStorage storage, string key, NativeArray<byte> data,
			string previousKey)
		{
			// Copy first, as the asynchronous fallback does.
			bool kept = CopyByRead(storage, key, previousKey);
			storage.Write(key, data);
			return kept;
		}

		private static bool CopyByRead(ISynchronousStorage storage, string source, string destination)
		{
			StorageReadResult read = storage.TryRead(source, Allocator.Persistent);

			if (read.Found == false)
				return false;

			try
			{
				storage.Write(destination, read.Data);
				return true;
			}
			finally
			{
				read.Dispose();
			}
		}

		// Never [Conditional]: caller input.
		internal static void ThrowIfInvalid(IStorage storage, string first, string second)
		{
			if (storage == null)
				throw new ArgumentNullException(nameof(storage));

			if (string.IsNullOrEmpty(first) || string.IsNullOrEmpty(second))
				throw new ArgumentException("[StorageKeyOperations] Keys must not be null or empty.");

			if (string.Equals(first, second, StringComparison.OrdinalIgnoreCase))
				throw new ArgumentException(
					$"[StorageKeyOperations] '{first}' and '{second}' name the same key (letter case is ignored: a " +
					"case-insensitive file system stores them as one file).");
		}
	}
}
