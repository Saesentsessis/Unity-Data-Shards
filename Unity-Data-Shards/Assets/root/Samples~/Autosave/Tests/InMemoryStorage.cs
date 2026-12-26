using System.Collections.Generic;
using System.IO;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>
	/// An in-memory storage that lists its keys, saves immediately when told to, can fail writes and deletes, and
	/// can hold async writes and deletes until released.
	/// </summary>
	internal sealed class InMemoryStorage : IStorage, IListableStorage, ISynchronousStorage
	{
		private readonly Dictionary<string, byte[]> _data = new();

		public bool FailWrites;
		public bool FailDeletes;

		/// <summary>While true, async writes wait.</summary>
		public bool Hold;

		/// <summary>While true, async deletes wait.</summary>
		public bool HoldDeletes;

		/// <summary>The async deletes that wait now.</summary>
		public int WaitingDeletes;

		/// <summary>How often its keys were listed.</summary>
		public int Listings;

		public bool SupportsSynchronous { get; set; }

		public StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
			=> PersistenceTask.FromResult(TryRead(key, allocator));

		public async TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
		{
			byte[] bytes = data.ToArray();

			while (Hold)
			{
				cancellation.ThrowIfCancellationRequested();
				await PersistenceTask.Yield();
			}

			Store(key, bytes);
		}

		public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
			=> PersistenceTask.FromResult(_data.ContainsKey(key));

		public async TaskType DeleteAsync(string key, CancellationToken cancellation = default)
		{
			WaitingDeletes++;

			try
			{
				while (HoldDeletes)
				{
					cancellation.ThrowIfCancellationRequested();
					await PersistenceTask.Yield();
				}
			}
			finally
			{
				WaitingDeletes--;
			}

			Delete(key);
		}

		public IntTask PopulateAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation = default)
			=> PersistenceTask.FromResult(Populate(destination));

		public StorageReadResult TryRead(string key, Allocator allocator)
			=> _data.TryGetValue(key, out byte[] bytes)
				? new StorageReadResult(new NativeArray<byte>(bytes, allocator))
				: StorageReadResult.NotFound;

		public void Write(string key, NativeArray<byte> data) => Store(key, data.ToArray());

		public bool WriteKeepingPrevious(string key, NativeArray<byte> data, string previousKey)
		{
			bool kept = _data.TryGetValue(key, out byte[] previous);
			Store(key, data.ToArray());

			if (kept)
				_data[previousKey] = previous;

			return kept;
		}

		public bool Move(string source, string destination)
		{
			if (_data.Remove(source, out byte[] bytes) == false)
				return false;

			_data[destination] = bytes;
			return true;
		}

		public void Delete(string key)
		{
			if (FailDeletes)
				throw new IOException($"Injected failure deleting '{key}'.");

			_data.Remove(key);
		}

		public int Populate(IList<StorageKeyInfo> destination)
		{
			Listings++;

			foreach (KeyValuePair<string, byte[]> pair in _data)
				destination.Add(new StorageKeyInfo(pair.Key, pair.Value.Length));

			return _data.Count;
		}

		public void Dispose() { }

		private void Store(string key, byte[] bytes)
		{
			if (FailWrites)
				throw new IOException($"Injected failure writing '{key}'.");

			_data[key] = bytes;
		}
	}
}
