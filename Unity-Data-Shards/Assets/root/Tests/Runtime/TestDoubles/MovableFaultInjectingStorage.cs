using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
#else
using BoolTask = System.Threading.Tasks.Task<bool>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// A <see cref="FaultInjectingStorage"/> that also moves and copies keys, each as ONE logged operation
	/// (so a crash never lands inside it): a storage with atomic renames. The inner storage needn't move
	/// keys itself; it is driven through <see cref="StorageKeyOperations"/>.
	/// </summary>
	public sealed class MovableFaultInjectingStorage : FaultInjectingStorage, IMovableStorage
	{
		public MovableFaultInjectingStorage(IStorage inner, bool ownsInner = true) : base(inner, ownsInner) { }

		public BoolTask MoveAsync(string source, string destination, CancellationToken cancellation = default)
			=> RunAsync(OperationKind.Move, source + " -> " + destination,
				() => StorageKeyOperations.MoveAsync(Inner, source, destination, cancellation), cancellation);

		public BoolTask CopyAsync(string source, string destination, CancellationToken cancellation = default)
			=> RunAsync(OperationKind.Copy, source + " -> " + destination,
				() => StorageKeyOperations.CopyAsync(Inner, source, destination, cancellation), cancellation);

		public BoolTask WriteKeepingPreviousAsync(string key, NativeArray<byte> data, string previousKey,
			CancellationToken cancellation = default)
			=> RunAsync(OperationKind.WriteKeepingPrevious, key + " (previous -> " + previousKey + ")",
				() => StorageKeyOperations.WriteKeepingPreviousAsync(Inner, key, data, previousKey, cancellation), cancellation);

		private async BoolTask RunAsync(OperationKind kind, string description, System.Func<BoolTask> operation,
			CancellationToken cancellation)
		{
			var index = Start(kind, description, -1, out _);

			try
			{
				await DelayAsync(kind, cancellation);
				var result = await operation();
				Finish(index, OperationOutcome.Completed);
				return result;
			}
			catch
			{
				Finish(index, OperationOutcome.Failed);
				throw;
			}
		}
	}
}
