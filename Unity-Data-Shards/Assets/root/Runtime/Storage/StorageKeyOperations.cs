using System;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
#else
using BoolTask = System.Threading.Tasks.Task<bool>;
#endif

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// Moves and copies between keys of any <see cref="IStorage"/>: through the storage itself when it
	/// implements <see cref="IMovableStorage"/>, and by reading the value and writing it under the new
	/// key otherwise.
	/// </summary>
	/// <remarks>
	/// The fallback costs one read and one write of the value (plus a delete for a move), and holds the
	/// value in native memory in between. Its order keeps every step recoverable: a move writes the
	/// destination before deleting the source, and a keeping write copies the previous value before
	/// overwriting it, so a crash leaves a duplicate at worst, never a lost value.
	/// </remarks>
	public static class StorageKeyOperations
	{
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
