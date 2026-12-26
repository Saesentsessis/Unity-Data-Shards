using System.Threading;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Threading
{
	/// <summary>
	/// One resource's gate, as <see cref="StorageGate.Get"/> hands it out. Entering and exiting go
	/// through the same value, so an exit always releases the semaphore that was entered — even if
	/// <see cref="StorageGate.Reset"/> has replaced the table's entry for that resource in between.
	/// </summary>
	/// <remarks>
	/// A struct over one reference: nothing is allocated per operation. Where the gates are compiled
	/// out (a player without <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c>) it is the default value and
	/// every member does nothing.
	/// </remarks>
	internal readonly struct StorageGateHold
	{
		private readonly SemaphoreSlim _semaphore;

		internal StorageGateHold(SemaphoreSlim semaphore)
		{
			_semaphore = semaphore;
		}

		/// <summary>Claims the resource, awaiting whoever holds it. A free gate is entered synchronously.</summary>
		public TaskType EnterAsync(CancellationToken cancellation = default)
			=> _semaphore == null ? PersistenceTask.CompletedTask : PersistenceTask.WaitAsync(_semaphore, cancellation);

		/// <summary>
		/// Blocking counterpart, for a critical section already off the caller thread that contains
		/// no awaits.
		/// </summary>
		public void Enter() => _semaphore?.Wait();

		/// <summary>
		/// Claims the resource only if it is free, without waiting. Where the gates are compiled out it always
		/// succeeds: nothing is coordinated there.
		/// </summary>
		public bool TryEnter() => _semaphore == null || _semaphore.Wait(0);

		/// <summary>
		/// Claims the resource, waiting at most <paramref name="milliseconds"/> for the holder. For a synchronous
		/// operation on a thread the holder may need: a holder that runs elsewhere finishes within the wait, one
		/// that needs this thread never would.
		/// </summary>
		public bool TryEnter(int milliseconds) => _semaphore == null || _semaphore.Wait(milliseconds);

		/// <summary>
		/// Releases the resource. Pair with every successful <see cref="Enter"/> or
		/// <see cref="EnterAsync"/>, and with nothing else.
		/// </summary>
		/// <remarks>
		/// <see cref="SemaphoreSlim"/> is not thread-affine, so releasing on a different thread from
		/// the one that took it is legal — which the read path relies on, since it acquires before a
		/// thread-pool hop and releases after coming back.
		/// </remarks>
		public void Exit() => _semaphore?.Release();

		/// <summary>The semaphore behind this hold, or null where gates are compiled out. Test-only: tells gates apart.</summary>
		internal object Gate => _semaphore;
	}
}
