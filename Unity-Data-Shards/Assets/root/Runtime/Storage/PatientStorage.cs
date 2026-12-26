using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// A storage's synchronous members for a run of operations on the thread pool: a busy resource is waited for
	/// instead of reported, and the token is checked before every operation.
	/// </summary>
	/// <remarks>
	/// <see cref="ISynchronousStorage"/> gives up on a busy resource because the calling thread may be the one its
	/// holder needs. A pool thread never is, and an asynchronous save must wait as it would have for
	/// <see cref="IStorage"/>'s members. A member that reported busy changed nothing that repeating it would spoil.
	/// The trip itself is started without the token: a thread-pool helper that sees a late cancellation drops the
	/// result, and with it a load's native memory.
	/// </remarks>
	internal sealed class PatientStorage : ISynchronousStorage
	{
		private readonly ISynchronousStorage _inner;
		private readonly CancellationToken _cancellation;

		private PatientStorage(ISynchronousStorage inner, CancellationToken cancellation)
		{
			_inner = inner;
			_cancellation = cancellation;
		}

		public bool SupportsSynchronous => true;

		public bool CanRunOffMainThread => true;

		/// <summary>
		/// <paramref name="storage"/> for one trip to the thread pool, or null when it can't be used there: every
		/// operation then has to be awaited on its own.
		/// </summary>
		public static PatientStorage Over(IStorage storage, CancellationToken cancellation)
		{
			if (PersistenceTask.HasThreadPool == false)
				return null;

			ISynchronousStorage synchronous = StorageKeyOperations.AsSynchronous(storage);

			return synchronous != null && synchronous.CanRunOffMainThread
				? new PatientStorage(synchronous, cancellation)
				: null;
		}

		public StorageReadResult TryRead(string key, Allocator allocator)
		{
			while (true)
			{
				_cancellation.ThrowIfCancellationRequested();

				try
				{
					return _inner.TryRead(key, allocator);
				}
				catch (StorageBusyException)
				{
				}
			}
		}

		public void Write(string key, NativeArray<byte> data)
		{
			while (true)
			{
				_cancellation.ThrowIfCancellationRequested();

				try
				{
					_inner.Write(key, data);
					return;
				}
				catch (StorageBusyException)
				{
				}
			}
		}

		public bool WriteKeepingPrevious(string key, NativeArray<byte> data, string previousKey)
		{
			while (true)
			{
				_cancellation.ThrowIfCancellationRequested();

				try
				{
					return _inner.WriteKeepingPrevious(key, data, previousKey);
				}
				catch (StorageBusyException)
				{
				}
			}
		}

		public bool Move(string source, string destination)
		{
			while (true)
			{
				_cancellation.ThrowIfCancellationRequested();

				try
				{
					return _inner.Move(source, destination);
				}
				catch (StorageBusyException)
				{
				}
			}
		}

		public void Delete(string key)
		{
			while (true)
			{
				_cancellation.ThrowIfCancellationRequested();

				try
				{
					_inner.Delete(key);
					return;
				}
				catch (StorageBusyException)
				{
				}
			}
		}

		public int Populate(IList<StorageKeyInfo> destination)
		{
			_cancellation.ThrowIfCancellationRequested();
			return _inner.Populate(destination);
		}
	}
}
