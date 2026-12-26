#if !PERSISTENCE_HAS_UNITASK
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Saesentsessis.Persistence.Threading;

namespace Saesentsessis.Persistence.Tests.Benchmarks
{
	/// <summary>
	/// Runs an operation to its end inside one frame and times what it does on the main thread: it stands in for the
	/// player loop, running every continuation posted to the main thread itself.
	/// </summary>
	/// <remarks>
	/// A game runs those continuations once per frame, so there an operation ends some frames later; the time it takes
	/// from the main thread is the same.
	/// </remarks>
	internal sealed class MainThreadPump : SynchronizationContext
	{
		// How often continuations are run. Waiting for a file is a poll per run: often enough not to add to the
		// total, rarely enough for the polls not to count.
		private static readonly long StepTicks = Stopwatch.Frequency / 20_000;

		private readonly object _lock = new();
		private readonly Queue<(SendOrPostCallback Callback, object State)> _posted = new(64);

		/// <summary>Called while the operation runs elsewhere; null while timing.</summary>
		public Action OnIdle;

		public override void Post(SendOrPostCallback callback, object state)
		{
			lock (_lock)
				_posted.Enqueue((callback, state));
		}

		/// <summary>
		/// Runs <paramref name="operation"/>; returns its time on the main thread and from start to end.
		/// </summary>
		public (TimeSpan MainThread, TimeSpan Total) Run(Func<Task> operation)
		{
			SynchronizationContext previous = Current;
			SetSynchronizationContext(this);

			try
			{
				long start = Stopwatch.GetTimestamp();
				Task task = operation();
				long now = Stopwatch.GetTimestamp();
				long busy = now - start;

				while (task.IsCompleted == false)
				{
					OnIdle?.Invoke();

					for (long next = now + StepTicks; now < next; now = Stopwatch.GetTimestamp())
						Thread.SpinWait(16);

					long step = now;
					PersistenceMainThreadDispatcher.Drain();
					RunPosted();
					now = Stopwatch.GetTimestamp();
					busy += now - step;
				}

				task.GetAwaiter().GetResult();
				return (ToTime(busy), ToTime(now - start));
			}
			finally
			{
				SetSynchronizationContext(previous);
			}
		}

		// Only what was posted before: a continuation that posts itself again waits for the next step.
		private void RunPosted()
		{
			int count;

			lock (_lock)
				count = _posted.Count;

			while (count-- > 0)
			{
				(SendOrPostCallback Callback, object State) item;

				lock (_lock)
					item = _posted.Dequeue();

				item.Callback(item.State);
			}
		}

		private static TimeSpan ToTime(long ticks)
			=> new((long)(ticks * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));
	}
}
#endif
