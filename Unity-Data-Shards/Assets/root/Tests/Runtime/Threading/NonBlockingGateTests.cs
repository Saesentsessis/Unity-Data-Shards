using NUnit.Framework;
using Saesentsessis.Persistence.Threading;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The entries immediate saves use instead of waiting: <see cref="SlotGate.TryEnter"/>,
	/// <see cref="StorageGateHold.TryEnter(int)"/> and <see cref="StorageGate.TryEnterPair"/>.
	/// </summary>
	public class NonBlockingGateTests
	{
		[Test]
		public void SlotGate_TryEnterHeldSlot_ReturnsFalse()
		{
			using var gate = new SlotGate();

			Assert.IsTrue(gate.TryEnter("a"));

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || ENABLE_PERSISTENCE_INTEGRITY_CHECKS
			Assert.IsFalse(gate.TryEnter("a"), "held");
#endif
			Assert.IsTrue(gate.TryEnter("b"), "another slot");

			gate.Exit("a");
			gate.Exit("b");
			Assert.IsTrue(gate.TryEnter("a"), "released");
			gate.Exit("a");
		}

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
		[Test]
		public void StorageGateHold_TryEnterHeldGate_ReturnsFalse()
		{
			var holder = StorageGate.Get("gate-test/a");
			holder.Enter();

			try
			{
				Assert.IsFalse(StorageGate.Get("gate-test/a").TryEnter(10));
			}
			finally
			{
				holder.Exit();
			}

			var free = StorageGate.Get("gate-test/a");
			Assert.IsTrue(free.TryEnter(10));
			free.Exit();
		}

		[Test]
		public void StorageGate_TryEnterPairEitherHeld_HoldsNothing([Values(false, true)] bool holdFirst)
		{
			// Two resources on different stripes.
			const string First = "gate-test/first";
			var second = "gate-test/second";

			for (var i = 0; StorageGate.StripeOf(second) == StorageGate.StripeOf(First); i++)
				second = "gate-test/second" + i;

			var holder = StorageGate.Get(holdFirst ? First : second);
			holder.Enter();

			try
			{
				Assert.IsFalse(StorageGate.TryEnterPair(First, second, 10, out _));
				Assert.AreEqual(holdFirst, StorageGate.IsHeld(First), "the free one was released again");
				Assert.AreEqual(holdFirst == false, StorageGate.IsHeld(second));
			}
			finally
			{
				holder.Exit();
			}

			Assert.IsTrue(StorageGate.TryEnterPair(First, second, 10, out var pair));
			Assert.IsTrue(StorageGate.IsHeld(First) && StorageGate.IsHeld(second));
			pair.Exit();
			Assert.IsFalse(StorageGate.IsHeld(First) || StorageGate.IsHeld(second));
		}
#endif
	}
}
