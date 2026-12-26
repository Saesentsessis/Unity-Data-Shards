using System;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

namespace Saesentsessis.Persistence.Tests.Benchmarks
{
	/// <summary>Calls <c>onWrite</c> before each write: the moment a save holds all its memory.</summary>
	internal sealed class ProbingStorage : IStorage
	{
		private readonly IStorage _inner;
		private readonly Action _onWrite;

		public ProbingStorage(IStorage inner, Action onWrite)
		{
			_inner = inner;
			_onWrite = onWrite;
		}

		public StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
			=> _inner.TryReadAsync(key, allocator, cancellation);

		public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
		{
			_onWrite();
			return _inner.WriteAsync(key, data, cancellation);
		}

		public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
			=> _inner.ExistsAsync(key, cancellation);

		public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
			=> _inner.DeleteAsync(key, cancellation);

		public void Dispose() => _inner.Dispose();
	}
}
