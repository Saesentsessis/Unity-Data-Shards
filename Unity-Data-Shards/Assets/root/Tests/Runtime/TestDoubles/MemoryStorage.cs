using System;
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
using IntTask = System.Threading.Tasks.Task<int>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>In-memory IStorage; copies in and out, so buffer lifetime bugs surface as garbage data.</summary>
	public sealed class MemoryStorage : IStorage, IListableStorage, ISynchronousStorage
	{
		public readonly Dictionary<string, byte[]> Data = new();
		public readonly Dictionary<string, int> WriteCounts = new();

		/// <summary>Reads per key, found or not, so "looked once" can be asserted.</summary>
		public readonly Dictionary<string, int> ReadCounts = new();

		/// <summary>False makes the synchronous members unavailable, as on a platform without them.</summary>
		public bool Synchronous = true;

		/// <summary>
		/// True lets a layout use the synchronous members on the thread pool. One operation at a time then: the
		/// tables here are plain ones.
		/// </summary>
		public bool OffMainThread;

		/// <summary>
		/// False makes listing throw <see cref="NotSupportedException"/>, as PlayerPrefs does on some platforms.
		/// </summary>
		public bool Listable = true;

		/// <summary>Reported for every key, so tests can assert the value survives grouping.</summary>
		public long ModifiedTicks;

		/// <summary>Counts every delete, so "the sweep did nothing" can be asserted directly.</summary>
		public int DeleteCount;

		/// <summary>Set by <see cref="Dispose"/>, so a decorator's cascade can be asserted.</summary>
		public bool Disposed;

		public bool SupportsSynchronous => Synchronous;

		public bool CanRunOffMainThread => OffMainThread;

		public StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
			=> PersistenceTask.FromResult(TryRead(key, allocator));

		public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
		{
			Write(key, data);
			return PersistenceTask.CompletedTask;
		}

		public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
			=> PersistenceTask.FromResult(Data.ContainsKey(key));

		public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
		{
			Delete(key);
			return PersistenceTask.CompletedTask;
		}

		/// <summary>
		/// Enumerates in dictionary order — deliberately not sorted, so any consumer that depends on
		/// ordering has to establish it for itself.
		/// </summary>
		public IntTask PopulateAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation = default)
			=> PersistenceTask.FromResult(Populate(destination));

		public StorageReadResult TryRead(string key, Allocator allocator)
		{
			ReadCounts[key] = ReadCounts.TryGetValue(key, out int reads) ? reads + 1 : 1;

			if (Data.TryGetValue(key, out byte[] bytes) == false)
				return StorageReadResult.NotFound;

			var result = new NativeArray<byte>(bytes.Length, allocator, NativeArrayOptions.UninitializedMemory);
			result.CopyFrom(bytes);
			return new StorageReadResult(result);
		}

		public void Write(string key, NativeArray<byte> data)
		{
			Data[key] = data.ToArray();
			WriteCounts[key] = WriteCounts.TryGetValue(key, out int count) ? count + 1 : 1;
		}

		public bool WriteKeepingPrevious(string key, NativeArray<byte> data, string previousKey)
		{
			bool kept = Data.TryGetValue(key, out byte[] previous);

			if (kept)
				Data[previousKey] = previous;

			Write(key, data);
			return kept;
		}

		public bool Move(string source, string destination)
		{
			if (Data.TryGetValue(source, out byte[] bytes) == false)
				return false;

			Data[destination] = bytes;
			Data.Remove(source);
			return true;
		}

		public void Delete(string key)
		{
			DeleteCount++;
			Data.Remove(key);
		}

		public int Populate(IList<StorageKeyInfo> destination)
		{
			if (Listable == false)
				throw new NotSupportedException("This storage can't list here.");

			foreach (KeyValuePair<string, byte[]> pair in Data)
				destination.Add(new StorageKeyInfo(pair.Key, pair.Value.Length, ModifiedTicks));

			return Data.Count;
		}

		public void Dispose() => Disposed = true;
	}
}
