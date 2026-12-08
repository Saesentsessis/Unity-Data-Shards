using System;
using System.Collections;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Threading;
using UnityEngine;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using Cysharp.Threading.Tasks;
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The two locks behind the one-operation-per-slot contract. Which behavior exists depends on
	/// the scripting defines, so each group is compiled for the configuration it describes.
	/// </summary>
	public class GateTests
	{
		private static string UniqueKey() => "gate-" + Guid.NewGuid().ToString("N");

#if PERSISTENCE_HAS_UNITASK
		private static bool IsCompleted(TaskType task) => task.Status.IsCompleted();
#else
		private static bool IsCompleted(TaskType task) => task.IsCompleted;
#endif

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY

		#region SlotGate as a mutex

		[UnityTest]
		public IEnumerator SlotGate_SecondEntry_WaitsForTheFirstToExit() => AsyncTest.Run(async () =>
		{
			using var gate = new SlotGate();
			var key = UniqueKey();

			await gate.EnterAsync(key);
			var second = gate.EnterAsync(key);

			Assert.IsFalse(IsCompleted(second), "One operation per slot: the second caller has to wait.");

			gate.Exit(key);
			await second;
			gate.Exit(key);
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator SlotGate_DifferentKeys_DoNotBlockEachOther() => AsyncTest.Run(async () =>
		{
			using var gate = new SlotGate();
			var first = UniqueKey();
			var second = UniqueKey();

			await gate.EnterAsync(first);
			var other = gate.EnterAsync(second);

			Assert.IsTrue(IsCompleted(other), "Different slots may run concurrently.");

			await other;
			gate.Exit(first);
			gate.Exit(second);
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator SlotGate_UncontendedEntries_CompleteSynchronouslyWithoutWaitingAFrame() => AsyncTest.Run(async () =>
		{
			using var gate = new SlotGate();
			var key = UniqueKey();
			var frame = Time.frameCount;

			for (var i = 0; i < 100; i++)
			{
				var entry = gate.EnterAsync(key);

				Assert.IsTrue(IsCompleted(entry), "A free slot must be entered at once, on every backend.");

				await entry;
				gate.Exit(key);
			}

			// The regression this pins cost one frame per save: 100 entries, 100 frames.
			Assert.AreEqual(frame, Time.frameCount, "Entering a free slot must never wait for a frame.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator SlotGate_EnteredFromAPoolThread_EntersInsteadOfThrowing() => AsyncTest.Run(async () =>
		{
			using var gate = new SlotGate();
			var key = UniqueKey();

			await PersistenceTask.SwitchToThreadPool();

			Exception failure = null;

			try
			{
				await gate.EnterAsync(key);
				gate.Exit(key);

				// And the contended path, which is the one that goes through a real wait.
				await gate.EnterAsync(key);
				var waiting = gate.EnterAsync(key);
				gate.Exit(key);
				await waiting;
				gate.Exit(key);
			}
			catch (Exception exception)
			{
				failure = exception;
			}

			if (PersistenceTask.IsMainThread == false)
				await PersistenceTask.SwitchToMainThread();

			Assert.IsNull(failure, "A pool thread has no SynchronizationContext; entering a gate there must still work.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator SlotGate_ContendedEntryFromTheMainThread_ResumesOnTheMainThread() => AsyncTest.Run(async () =>
		{
			using var gate = new SlotGate();
			var key = UniqueKey();

			await gate.EnterAsync(key);
			var waiting = gate.EnterAsync(key);

			gate.Exit(key);
			await waiting;

			Assert.IsTrue(PersistenceTask.IsMainThread,
				"What follows the gate in SaveAsync runs where it resumes, and that has to be the main thread.");

			gate.Exit(key);
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator SlotGate_CancelledTokenOnAFreeSlot_DoesNotTakeIt() => AsyncTest.Run(async () =>
		{
			using var gate = new SlotGate();
			var key = UniqueKey();
			using var source = new CancellationTokenSource();
			source.Cancel();

			var cancelled = false;
			try { await gate.EnterAsync(key, source.Token); }
			catch (OperationCanceledException) { cancelled = true; }

			Assert.IsTrue(cancelled);
			Assert.IsTrue(IsCompleted(gate.EnterAsync(key)), "A refused entry must leave the slot free.");

			gate.Exit(key);
		});

		#endregion

#elif ENABLE_PERSISTENCE_INTEGRITY_CHECKS

		#region SlotGate as an overlap detector

		[Test]
		public void SlotGate_OverlappingEntry_Throws()
		{
			using var gate = new SlotGate();
			var key = UniqueKey();

			gate.Enter(key);

			var exception = Assert.Throws<InvalidOperationException>(() => gate.Enter(key),
				"Without the mutex an overlap corrupts the arenas, so development builds must surface it.");
			StringAssert.Contains(key, exception.Message);
		}

		[Test]
		public void SlotGate_OverlappingAsyncEntry_ThrowsBeforeReturningATask()
		{
			using var gate = new SlotGate();
			var key = UniqueKey();

			gate.Enter(key);

			Assert.Throws<InvalidOperationException>(() => gate.EnterAsync(key));
		}

		[Test]
		public void SlotGate_EntryAfterExit_IsAllowed()
		{
			using var gate = new SlotGate();
			var key = UniqueKey();

			gate.Enter(key);
			gate.Exit(key);

			Assert.DoesNotThrow(() => gate.Enter(key));
			gate.Exit(key);
		}

		[Test]
		public void SlotGate_DifferentKeys_DoNotOverlap()
		{
			using var gate = new SlotGate();
			var first = UniqueKey();

			gate.Enter(first);

			Assert.DoesNotThrow(() => gate.Enter(UniqueKey()));
		}

		[Test]
		public void SlotGate_KeysAreCaseSensitive()
		{
			using var gate = new SlotGate();

			gate.Enter("Slot");

			// Slots are the caller's names, not paths: "Slot" and "slot" are two saves.
			Assert.DoesNotThrow(() => gate.Enter("slot"));
		}

		[Test]
		public void SlotGate_SeparateInstances_DoNotShareState()
		{
			using var first = new SlotGate();
			using var second = new SlotGate();
			var key = UniqueKey();

			first.Enter(key);

			// Per manager on purpose: it guards that manager's envelope cache, nothing global.
			Assert.DoesNotThrow(() => second.Enter(key));
		}

		[Test]
		public void SlotGate_ExitWithoutEnter_DoesNotThrow()
		{
			using var gate = new SlotGate();

			Assert.DoesNotThrow(() => gate.Exit(UniqueKey()));
		}

		#endregion

#else

		[Test]
		public void SlotGate_WithoutEitherDefine_CostsNothingAndDetectsNothing()
		{
			using var gate = new SlotGate();
			var key = UniqueKey();

			gate.Enter(key);

			Assert.DoesNotThrow(() => gate.Enter(key));
		}

#endif

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR

		#region StorageGate

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_SecondEntry_WaitsForTheFirstToExit() => AsyncTest.Run(async () =>
		{
			var resource = UniqueKey();
			var first = StorageGate.Get(resource);
			var second = StorageGate.Get(resource);

			await first.EnterAsync();
			var waiting = second.EnterAsync();

			Assert.IsFalse(IsCompleted(waiting),
				"Two storages over one file must not write it at once; the second waits.");

			first.Exit();
			await waiting;
			second.Exit();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_ResourcesDifferingOnlyByCase_AreTheSameResource() => AsyncTest.Run(async () =>
		{
			var resource = "C:/Saves/" + UniqueKey() + ".save";
			var lower = StorageGate.Get(resource.ToLowerInvariant());
			var upper = StorageGate.Get(resource.ToUpperInvariant());

			await lower.EnterAsync();
			var waiting = upper.EnterAsync();

			// Windows and macOS fold case, so the two paths name one file. Over-locking elsewhere
			// costs contention, never correctness.
			Assert.IsFalse(IsCompleted(waiting));

			lower.Exit();
			await waiting;
			upper.Exit();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_DifferentResources_DoNotBlockEachOther() => AsyncTest.Run(async () =>
		{
			var first = StorageGate.Get(UniqueKey());
			var second = StorageGate.Get(UniqueKey());

			await first.EnterAsync();
			var other = second.EnterAsync();

			Assert.IsTrue(IsCompleted(other));

			await other;
			first.Exit();
			second.Exit();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_CancelledWaiter_DoesNotTakeTheGate() => AsyncTest.Run(async () =>
		{
			var gate = StorageGate.Get(UniqueKey());
			using var source = new CancellationTokenSource();

			await gate.EnterAsync();
			var waiter = gate.EnterAsync(source.Token);

			source.Cancel();

			var cancelled = false;
			try { await waiter; }
			catch (OperationCanceledException) { cancelled = true; }

			Assert.IsTrue(cancelled);

			gate.Exit();

			// Had the cancelled waiter been granted the gate, it would never release it and this
			// entry would wait forever.
			var next = gate.EnterAsync();
			Assert.IsTrue(IsCompleted(next), "A cancelled waiter must not be left holding the gate.");

			await next;
			gate.Exit();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_SynchronousEntry_BlocksAsyncEntryOnTheSameResource() => AsyncTest.Run(async () =>
		{
			var gate = StorageGate.Get(UniqueKey());

			gate.Enter();
			var second = gate.EnterAsync();

			Assert.IsFalse(IsCompleted(second), "Both entry points share one gate per resource.");

			gate.Exit();
			await second;
			gate.Exit();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_UncontendedEntries_CompleteSynchronouslyWithoutWaitingAFrame() => AsyncTest.Run(async () =>
		{
			var resource = UniqueKey();
			var frame = Time.frameCount;

			for (var i = 0; i < 100; i++)
			{
				var gate = StorageGate.Get(resource);
				var entry = gate.EnterAsync();

				Assert.IsTrue(IsCompleted(entry), "A free gate must be entered at once, on every backend.");

				await entry;
				gate.Exit();
			}

			// The regression this pins cost one frame per file read in the Editor: 100 entries, 100 frames.
			Assert.AreEqual(frame, Time.frameCount, "Entering a free gate must never wait for a frame.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_EnteredFromAPoolThread_EntersInsteadOfThrowing() => AsyncTest.Run(async () =>
		{
			var gate = StorageGate.Get(UniqueKey());

			await PersistenceTask.SwitchToThreadPool();

			Exception failure = null;

			try
			{
				await gate.EnterAsync();
				gate.Exit();

				// And the contended path, which is the one that goes through a real wait.
				await gate.EnterAsync();
				var waiting = gate.EnterAsync();
				gate.Exit();
				await waiting;
				gate.Exit();
			}
			catch (Exception exception)
			{
				failure = exception;
			}

			if (PersistenceTask.IsMainThread == false)
				await PersistenceTask.SwitchToMainThread();

			Assert.IsNull(failure, "A pool thread has no SynchronizationContext; entering a gate there must still work.");
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_ContendedEntryFromTheMainThread_ResumesOnTheMainThread() => AsyncTest.Run(async () =>
		{
			var gate = StorageGate.Get(UniqueKey());

			await gate.EnterAsync();
			var waiting = gate.EnterAsync();

			gate.Exit();
			await waiting;

			Assert.IsTrue(PersistenceTask.IsMainThread,
				"What follows the gate in a file read runs where it resumes, and that has to be the main thread.");

			gate.Exit();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_CancelledTokenOnAFreeGate_DoesNotTakeIt() => AsyncTest.Run(async () =>
		{
			var gate = StorageGate.Get(UniqueKey());
			using var source = new CancellationTokenSource();
			source.Cancel();

			var cancelled = false;
			try { await gate.EnterAsync(source.Token); }
			catch (OperationCanceledException) { cancelled = true; }

			Assert.IsTrue(cancelled);
			Assert.IsTrue(IsCompleted(gate.EnterAsync()), "A refused entry must leave the gate free.");

			gate.Exit();
		});

		#endregion

		#region StorageGate reset (what leaving play mode does)

		[Test]
		public void StorageGateReset_ForgetsEveryGate()
		{
			StorageGate.Get(UniqueKey());
			StorageGate.Get(UniqueKey());
			Assert.GreaterOrEqual(StorageGate.TrackedResources, 2);

			StorageGate.Reset();

			Assert.AreEqual(0, StorageGate.TrackedResources,
				"Without a domain reload the table would otherwise grow for the whole editor session.");
		}

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGateReset_GateLeftHeld_NoLongerBlocksTheResource() => AsyncTest.Run(async () =>
		{
			var resource = UniqueKey();

			// An operation from the play session that never finished: it entered and will not exit.
			await StorageGate.Get(resource).EnterAsync();

			StorageGate.Reset();

			var next = StorageGate.Get(resource);
			var entry = next.EnterAsync();

			Assert.IsTrue(IsCompleted(entry), "After a reset the resource must be usable again, not blocked forever.");

			await entry;
			next.Exit();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGateReset_OldHolderExitingLate_DoesNotReleaseTheNewHolder() => AsyncTest.Run(async () =>
		{
			var resource = UniqueKey();

			// Still running when play mode is left, for example a file write on the thread pool.
			var old = StorageGate.Get(resource);
			await old.EnterAsync();

			StorageGate.Reset();

			var current = StorageGate.Get(resource);
			await current.EnterAsync();

			// The old operation finishes now. It must release what it took, and only that: with a
			// release by name it would open the gate the new holder is still inside.
			Assert.DoesNotThrow(() => old.Exit());

			var waiting = StorageGate.Get(resource).EnterAsync();
			Assert.IsFalse(IsCompleted(waiting), "The new holder's gate must still be closed.");

			current.Exit();
			await waiting;
			StorageGate.Get(resource).Exit();
		});

		[UnityTest, Timeout(10000)]
		public IEnumerator StorageGate_GetTwiceWithoutAReset_SharesOneGate() => AsyncTest.Run(async () =>
		{
			var resource = UniqueKey();

			await StorageGate.Get(resource).EnterAsync();
			var waiting = StorageGate.Get(resource).EnterAsync();

			Assert.IsFalse(IsCompleted(waiting), "Two callers naming one resource must meet on one gate.");

			StorageGate.Get(resource).Exit();
			await waiting;
			StorageGate.Get(resource).Exit();
		});

		#endregion

#endif
	}
}
