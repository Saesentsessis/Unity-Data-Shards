using System;
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Buffers;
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

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// <see cref="IStorage"/> decorator applying an <see cref="IStorageTransform"/> chain
	/// (compression, encryption, ...) around any inner storage: Apply in declaration
	/// order on write, Reverse in reverse order on read. Transforms compose with every
	/// backend automatically — SaveManager and layouts are untouched.
	/// </summary>
	/// <remarks>
	/// The chain runs through pairs of native buffers that are pooled and reused, so a steady stream
	/// of saves allocates nothing. A write keeps its pair until the inner storage has finished with
	/// the transformed bytes; a write that overlaps another one, for example a save to another slot,
	/// takes a second pair, which then stays in the pool. Peak memory is therefore two buffers of the
	/// largest transformed value per write that was in flight at once.
	/// </remarks>
	public sealed class TransformStorage : IStorage, IListableStorage, IMovableStorage, ICleanableStorage,
		ISynchronousStorage
	{
		private readonly IStorage _inner;
		private readonly IStorageTransform[] _transforms;

		// Ping-pong buffer pairs: step N reads one buffer of a pair while writing the other. A write
		// holds its pair across the inner storage's await, so overlapping writes each need their
		// own; finished pairs come back here. Locked because a write can finish on a pool thread.
		private readonly Stack<BufferPair> _pairs = new();
		private bool _isDisposed;

		// One transform instance runs one call at a time (IStorageTransform promises it), but two slots' operations may
		// meet here, one of them on the thread pool.
		private readonly object _chainLock = new();

		/// <summary>
		/// Wraps <paramref name="inner"/> in a transform chain that this storage owns.
		/// </summary>
		/// <remarks>
		/// <b>Each transform belongs to exactly one storage.</b> Handing the same instance to two
		/// chains is not supported: a transform carries per-operation scratch state — the cipher's
		/// IV and arena, this decorator's own ping-pong buffers — and two storages driving one
		/// instance would interleave through it. Disposing this storage disposes the chain with it.
		/// </remarks>
		public TransformStorage(IStorage inner, params IStorageTransform[] transforms)
		{
			transforms ??= Array.Empty<IStorageTransform>();

			try
			{
				if (inner == null)
					throw new ArgumentNullException(nameof(inner));

				// Runs once per storage, and turns a null element into a message that names the slot
				// instead of a NullReferenceException on the first save.
				for (var i = transforms.Length - 1; i >= 0; i--)
					if (transforms[i] == null)
						throw new ArgumentNullException(nameof(transforms),
							$"Transform at index {i} of {transforms.Length} is null.");
			}
			catch
			{
				// This storage owns everything it is handed and releases it in Dispose. A
				// constructor that throws never produces the object that would do the releasing,
				// and the call site usually holds no reference of its own — in
				// `new TransformStorage(inner, new XorTransform(key), null)` there is nowhere to
				// dispose that XorTransform from, and its native pattern buffer would leak. So a
				// failed construction releases exactly what a successful one would have.
				ReleaseChain(inner, transforms);

				throw;
			}

			_inner = inner;
			_transforms = transforms;
		}

		/// <summary>Disposes an owned chain. Tolerates nulls: it runs on the failure path.</summary>
		private static void ReleaseChain(IStorage inner, IStorageTransform[] transforms)
		{
			foreach (var transform in transforms)
				if (transform is IDisposable disposable)
					disposable.Dispose();

			inner?.Dispose();
		}

		/// <inheritdoc />
		/// <remarks>When the wrapped storage's do: the chain itself always runs synchronously.</remarks>
		public bool SupportsSynchronous => StorageKeyOperations.AsSynchronous(_inner) != null;

		/// <inheritdoc />
		/// <remarks>When the wrapped storage's can: the chain then runs on the thread pool as well.</remarks>
		public bool CanRunOffMainThread
			=> StorageKeyOperations.AsSynchronous(_inner) is { CanRunOffMainThread: true };

		public async StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
		{
			if (_transforms.Length == 0)
				return await _inner.TryReadAsync(key, allocator, cancellation);

			// Compressing or encrypting a large save takes milliseconds, so the chain goes to the thread pool with the
			// file it belongs to wherever the inner storage can follow it there.
			PatientStorage background = PatientStorage.Over(_inner, cancellation);

			if (background != null)
				return await PersistenceTask.RunOnThreadPool(
					static state => state.storage.ReadThrough(state.background, state.key, state.allocator),
					(storage: this, background, key, allocator));

			var inner = await _inner.TryReadAsync(key, Allocator.Persistent, cancellation);

			if (!inner.Found)
				return StorageReadResult.NotFound;

			// Synchronous from here on, so the pair is back in the pool before anything else runs.
			BufferPair pair = RentPair();

			try
			{
				return new StorageReadResult(ReverseChain(inner.Data, allocator, pair), inner.RecoveredFromCrash);
			}
			finally
			{
				ReturnPair(pair);
				inner.Data.Dispose();
			}
		}

		public async TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
		{
			if (_transforms.Length == 0)
			{
				await _inner.WriteAsync(key, data, cancellation);
				return;
			}

			PatientStorage background = PatientStorage.Over(_inner, cancellation);

			if (background != null)
			{
				await PersistenceTask.RunOnThreadPool(
					static state => state.storage.WriteThrough(state.background, state.key, state.data),
					(storage: this, background, key, data));
				return;
			}

			// `transformed` lives in the rented pair, which this write keeps until the inner write has
			// completed: the IStorage lifetime contract. Another write meanwhile rents its own pair.
			BufferPair pair = RentPair();

			try
			{
				var transformed = ApplyChain(data, pair);
				await _inner.WriteAsync(key, transformed, cancellation);
			}
			finally
			{
				ReturnPair(pair);
			}
		}

		/// <inheritdoc />
		/// <remarks>
		/// A straight forward to the wrapped storage: the chain rewrites values, never keys, so a
		/// listing is identical either side of the decorator. Sizes therefore describe the bytes
		/// <i>at rest</i> — compressed and encrypted — which is what a browser wants to report
		/// anyway, since that is what the save occupies.
		/// </remarks>
		/// <exception cref="NotSupportedException">
		/// The wrapped storage cannot enumerate. Decorating something unlistable makes
		/// <c>is IListableStorage</c> true without making the call work, so this says so plainly
		/// rather than returning an empty listing that reads as "no saves".
		/// </exception>
		public IntTask PopulateAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation = default)
		{
			if (_inner is IListableStorage listable)
				return listable.PopulateAsync(destination, cancellation);

			throw new NotSupportedException(
				$"[TransformStorage] The wrapped {_inner.GetType().Name} does not implement IListableStorage, " +
				"so this chain cannot enumerate its keys.");
		}

		/// <inheritdoc />
		/// <remarks>
		/// Moves the stored bytes as they are, compressed and encrypted: the chain never runs. Through the
		/// wrapped storage's own move when it has one, by reading and writing its bytes otherwise.
		/// </remarks>
		public BoolTask MoveAsync(string source, string destination, CancellationToken cancellation = default)
		{
			StorageKeyOperations.ThrowIfInvalid(this, source, destination);

			return _inner is IMovableStorage movable
				? movable.MoveAsync(source, destination, cancellation)
				: StorageKeyOperations.MoveByCopyAsync(_inner, source, destination, cancellation);
		}

		/// <inheritdoc />
		/// <remarks>Copies the stored bytes as they are, like <see cref="MoveAsync"/>.</remarks>
		public BoolTask CopyAsync(string source, string destination, CancellationToken cancellation = default)
		{
			StorageKeyOperations.ThrowIfInvalid(this, source, destination);

			return _inner is IMovableStorage movable
				? movable.CopyAsync(source, destination, cancellation)
				: StorageKeyOperations.CopyByReadAsync(_inner, source, destination, cancellation);
		}

		/// <inheritdoc />
		/// <remarks>
		/// The chain runs on <paramref name="data"/> once, as for <see cref="WriteAsync"/>; the previous value
		/// moves as stored, like <see cref="MoveAsync"/>.
		/// </remarks>
		public BoolTask WriteKeepingPreviousAsync(string key, NativeArray<byte> data, string previousKey,
			CancellationToken cancellation = default)
		{
			StorageKeyOperations.ThrowIfInvalid(this, key, previousKey);

			return TransformKeepingPreviousAsync(key, data, previousKey, cancellation);
		}

		private async BoolTask TransformKeepingPreviousAsync(string key, NativeArray<byte> data, string previousKey,
			CancellationToken cancellation)
		{
			if (_transforms.Length == 0)
				return await KeepAndWriteInnerAsync(key, data, previousKey, cancellation);

			PatientStorage background = PatientStorage.Over(_inner, cancellation);

			if (background != null)
				return await PersistenceTask.RunOnThreadPool(
					static state => state.storage.WriteThrough(state.background, state.key, state.data,
						state.previousKey),
					(storage: this, background, key, data, previousKey));

			BufferPair pair = RentPair();

			try
			{
				var transformed = ApplyChain(data, pair);
				return await KeepAndWriteInnerAsync(key, transformed, previousKey, cancellation);
			}
			finally
			{
				ReturnPair(pair);
			}
		}

		private BoolTask KeepAndWriteInnerAsync(string key, NativeArray<byte> data, string previousKey, CancellationToken cancellation)
			=> _inner is IMovableStorage movable
				? movable.WriteKeepingPreviousAsync(key, data, previousKey, cancellation)
				: StorageKeyOperations.WriteAfterCopyAsync(_inner, key, data, previousKey, cancellation);

		/// <inheritdoc />
		/// <remarks>The wrapped storage's leftovers; 0 when it leaves none (it isn't an <see cref="ICleanableStorage"/>).</remarks>
		public IntTask DeleteLeftoversAsync(CancellationToken cancellation = default)
			=> StorageKeyOperations.DeleteLeftoversAsync(_inner, cancellation);

		public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
			=> _inner.ExistsAsync(key, cancellation);

		#region Synchronous

		/// <inheritdoc />
		public StorageReadResult TryRead(string key, Allocator allocator)
		{
			ISynchronousStorage inner = RequireSynchronousInner();

			return _transforms.Length == 0 ? inner.TryRead(key, allocator) : ReadThrough(inner, key, allocator);
		}

		private StorageReadResult ReadThrough(ISynchronousStorage inner, string key, Allocator allocator)
		{
			StorageReadResult read = inner.TryRead(key, Allocator.Persistent);

			if (read.Found == false)
				return StorageReadResult.NotFound;

			BufferPair pair = RentPair();

			try
			{
				return new StorageReadResult(ReverseChain(read.Data, allocator, pair), read.RecoveredFromCrash);
			}
			finally
			{
				ReturnPair(pair);
				read.Data.Dispose();
			}
		}

		/// <inheritdoc />
		public void Write(string key, NativeArray<byte> data)
		{
			ISynchronousStorage inner = RequireSynchronousInner();

			if (_transforms.Length == 0)
			{
				inner.Write(key, data);
				return;
			}

			WriteThrough(inner, key, data);
		}

		private void WriteThrough(ISynchronousStorage inner, string key, NativeArray<byte> data)
		{
			BufferPair pair = RentPair();

			try
			{
				inner.Write(key, ApplyChain(data, pair));
			}
			finally
			{
				ReturnPair(pair);
			}
		}

		/// <inheritdoc />
		/// <remarks>The chain runs on <paramref name="data"/> once; the previous value moves as stored.</remarks>
		public bool WriteKeepingPrevious(string key, NativeArray<byte> data, string previousKey)
		{
			StorageKeyOperations.ThrowIfInvalid(this, key, previousKey);
			ISynchronousStorage inner = RequireSynchronousInner();

			return _transforms.Length == 0
				? inner.WriteKeepingPrevious(key, data, previousKey)
				: WriteThrough(inner, key, data, previousKey);
		}

		private bool WriteThrough(ISynchronousStorage inner, string key, NativeArray<byte> data, string previousKey)
		{
			BufferPair pair = RentPair();

			try
			{
				return inner.WriteKeepingPrevious(key, ApplyChain(data, pair), previousKey);
			}
			finally
			{
				ReturnPair(pair);
			}
		}

		/// <inheritdoc />
		/// <remarks>Moves the stored bytes as they are: the chain never runs.</remarks>
		public bool Move(string source, string destination)
		{
			StorageKeyOperations.ThrowIfInvalid(this, source, destination);
			return RequireSynchronousInner().Move(source, destination);
		}

		/// <inheritdoc />
		public void Delete(string key) => RequireSynchronousInner().Delete(key);

		/// <inheritdoc />
		public int Populate(IList<StorageKeyInfo> destination) => RequireSynchronousInner().Populate(destination);

		// Never [Conditional]: calling the synchronous members over a storage without them is caller input.
		private ISynchronousStorage RequireSynchronousInner()
			=> StorageKeyOperations.AsSynchronous(_inner) ?? throw new NotSupportedException(
				$"[TransformStorage] The wrapped {_inner.GetType().Name} has no synchronous operations here, so this " +
				"chain has none either.");

		#endregion

		public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
			=> _inner.DeleteAsync(key, cancellation);

		public void Dispose()
		{
			lock (_pairs)
			{
				_isDisposed = true;

				while (_pairs.Count > 0)
					_pairs.Pop().Dispose();
			}

			// The chain belongs to this storage, so it goes with it. Prohibiting a shared transform
			// is what makes ownership unambiguous — there is only ever one owner to dispose it.
			foreach (var transform in _transforms)
				if (transform is IDisposable disposable)
					disposable.Dispose();

			// Same reasoning one level down: the inner storage is wrapped, not shared, and the
			// package's layout -> storage disposal chain assumes each link releases the next.
			_inner.Dispose();
		}

		// Span locals are forbidden in async methods; the chains run in these sync helpers.
		/// <summary>Buffer pairs in the pool. Test-only: proves reuse and growth under overlap.</summary>
		internal int PooledBufferPairs
		{
			get
			{
				lock (_pairs)
					return _pairs.Count;
			}
		}

		private BufferPair RentPair()
		{
			lock (_pairs)
			{
				if (_isDisposed)
					throw new ObjectDisposedException(nameof(TransformStorage));

				if (_pairs.Count > 0)
					return _pairs.Pop();
			}

			return new BufferPair();
		}

		private void ReturnPair(BufferPair pair)
		{
			lock (_pairs)
			{
				// A write that outlived Dispose returns into a released pool: free it instead.
				if (_isDisposed == false)
				{
					_pairs.Push(pair);
					return;
				}
			}

			pair.Dispose();
		}

		private NativeArray<byte> ApplyChain(NativeArray<byte> data, BufferPair pair)
		{
			var src = data.AsReadOnlySpan();
			NativeListBufferWriter dst = null;

			foreach (var transform in _transforms)
			{
				dst = pair.Alternate(dst, src.Length);
				dst.Clear();

				lock (_chainLock)
					transform.Apply(src, dst);

				if (src.Length > 0 && dst.WrittenLength == 0)
					throw new InvalidOperationException(
						$"Transformation with {transform.GetType().Name} resulted in a buffer with 0 length.");
				
				src = dst.AsArray().AsReadOnlySpan();
			}

			return dst!.AsArray();
		}

		private NativeArray<byte> ReverseChain(NativeArray<byte> data, Allocator allocator, BufferPair pair)
		{
			var src = data.AsReadOnlySpan();
			NativeListBufferWriter dst = null;

			for (var i = _transforms.Length - 1; i >= 0; i--)
			{
				dst = pair.Alternate(dst, src.Length);
				dst.Clear();

				lock (_chainLock)
					_transforms[i].Reverse(src, dst);

				src = dst.AsArray().AsReadOnlySpan();
			}

			// Hand the caller its own buffer in the requested allocator.
			var result = new NativeArray<byte>(src.Length, allocator, NativeArrayOptions.UninitializedMemory);
			src.CopyTo(result.AsSpan());
			return result;
		}

		/// <summary>Two buffers the chain alternates between. Created lazily, grown in place, reused.</summary>
		private sealed class BufferPair : IDisposable
		{
			private NativeListBufferWriter _front;
			private NativeListBufferWriter _back;

			public NativeListBufferWriter Alternate(NativeListBufferWriter previous, int capacityHint)
			{
				if (previous == null)
					return _front ??= new NativeListBufferWriter(Math.Max(capacityHint, 4096), Allocator.Persistent);

				if (ReferenceEquals(previous, _front))
					return _back ??= new NativeListBufferWriter(Math.Max(capacityHint, 4096), Allocator.Persistent);

				return _front;
			}

			public void Dispose()
			{
				_front?.Dispose();
				_back?.Dispose();
				_front = null;
				_back = null;
			}
		}
	}
}
