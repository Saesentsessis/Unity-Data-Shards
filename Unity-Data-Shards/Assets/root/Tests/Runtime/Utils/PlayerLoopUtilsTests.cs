using System;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Persistence.Utils;
using UnityEngine.LowLevel;

namespace Saesentsessis.Persistence.Tests.Utils
{
	/// <summary>Changing a PlayerLoop tree: a hand-made one, never applied to the running loop.</summary>
	public class PlayerLoopUtilsTests
	{
		[Test]
		public void InsertSystem_NoIndex_GoesLastUnderItsParentOnly()
		{
			PlayerLoopSystem loop = CreateLoop();

			Assert.IsTrue(PlayerLoopUtils.InsertSystem<PhaseB>(ref loop, System<Added>()));

			CollectionAssert.AreEqual(new[] { typeof(One), typeof(Two) }, ChildrenOf(loop, 0));
			CollectionAssert.AreEqual(new[] { typeof(One), typeof(Three), typeof(Added) }, ChildrenOf(loop, 1));
		}

		[TestCase(0, 0)]
		[TestCase(1, 1)]
		[TestCase(2, 2)]
		[TestCase(50, 2)]
		public void InsertSystem_WithIndex_TakesThatPlace(int index, int expected)
		{
			PlayerLoopSystem loop = CreateLoop();

			PlayerLoopUtils.InsertSystem<PhaseB>(ref loop, System<Added>(), index);

			Assert.AreEqual(expected, Array.IndexOf(ChildrenOf(loop, 1), typeof(Added)));
			Assert.AreEqual(3, ChildrenOf(loop, 1).Length);
		}

		[Test]
		public void InsertSystem_Twice_ReplacesTheFirst()
		{
			PlayerLoopSystem loop = CreateLoop();
			int calls = 0;

			PlayerLoopUtils.InsertSystem<PhaseB>(ref loop, System<Added>(), 0);
			PlayerLoopUtils.InsertSystem<PhaseB>(ref loop,
				new PlayerLoopSystem { type = typeof(Added), updateDelegate = () => calls++ });

			CollectionAssert.AreEqual(new[] { typeof(One), typeof(Three), typeof(Added) }, ChildrenOf(loop, 1));
			Assert.IsTrue(PlayerLoopUtils.TryFindSystem(loop, typeof(Added), out PlayerLoopSystem found));
			found.updateDelegate();
			Assert.AreEqual(1, calls);
		}

		[Test]
		public void InsertSystem_MissingParent_ReturnsFalseAndChangesNothing()
		{
			PlayerLoopSystem loop = CreateLoop();

			Assert.IsFalse(PlayerLoopUtils.InsertSystem<Added>(ref loop, System<Two>()));
			Assert.AreEqual(2, ChildrenOf(loop, 0).Length);
			Assert.AreEqual(2, ChildrenOf(loop, 1).Length);
		}

		[Test]
		public void InsertSystem_ParentWithoutChildren_CreatesTheList()
		{
			var loop = new PlayerLoopSystem { subSystemList = new[] { System<PhaseA>() } };

			Assert.IsTrue(PlayerLoopUtils.InsertSystem<PhaseA>(ref loop, System<Added>(), 3));
			CollectionAssert.AreEqual(new[] { typeof(Added) }, ChildrenOf(loop, 0));
		}

		[Test]
		public void InsertChild_AtTheRoot_AddsAPhase()
		{
			PlayerLoopSystem loop = CreateLoop();

			PlayerLoopUtils.InsertChild(ref loop, System<Added>());

			Assert.AreEqual(typeof(Added), loop.subSystemList[2].type);
			Assert.IsTrue(PlayerLoopUtils.RemoveChild(ref loop, typeof(Added)));
			Assert.AreEqual(2, loop.subSystemList.Length);
		}

		[Test]
		public void InsertChild_NoTypeOrNegativeIndex_Throws()
		{
			PlayerLoopSystem loop = CreateLoop();

			Assert.Throws<ArgumentException>(() => PlayerLoopUtils.InsertChild(ref loop, default));
			Assert.Throws<ArgumentOutOfRangeException>(() => PlayerLoopUtils.InsertChild(ref loop, System<Added>(), -1));
		}

		[Test]
		public void RemoveSystem_AdjacentDuplicates_RemovesAllUnderItsParentOnly()
		{
			PlayerLoopSystem loop = CreateLoop();
			loop.subSystemList[1].subSystemList = new[] { System<One>(), System<One>(), System<Three>(), System<One>() };

			Assert.IsTrue(PlayerLoopUtils.RemoveSystem<PhaseB>(ref loop, typeof(One)));

			CollectionAssert.AreEqual(new[] { typeof(Three) }, ChildrenOf(loop, 1));
			CollectionAssert.AreEqual(new[] { typeof(One), typeof(Two) }, ChildrenOf(loop, 0), "another phase keeps its own");
		}

		[Test]
		public void RemoveSystem_NotThere_ReturnsFalseAndKeepsTheArray()
		{
			PlayerLoopSystem loop = CreateLoop();
			PlayerLoopSystem[] children = loop.subSystemList[1].subSystemList;

			Assert.IsFalse(PlayerLoopUtils.RemoveSystem<PhaseB>(ref loop, typeof(Added)));
			Assert.AreSame(children, loop.subSystemList[1].subSystemList);
		}

		[Test]
		public void TryFindSystem_NotThere_ReturnsFalse()
			=> Assert.IsFalse(PlayerLoopUtils.TryFindSystem(CreateLoop(), typeof(Added), out _));

		private static PlayerLoopSystem CreateLoop() => new()
		{
			subSystemList = new[] { System<PhaseA>(System<One>(), System<Two>()), System<PhaseB>(System<One>(), System<Three>()) },
		};

		private static PlayerLoopSystem System<T>(params PlayerLoopSystem[] children)
			=> new() { type = typeof(T), subSystemList = children.Length > 0 ? children : null };

		private static Type[] ChildrenOf(in PlayerLoopSystem loop, int phase)
			=> loop.subSystemList[phase].subSystemList.Select(static system => system.type).ToArray();

		private struct PhaseA { }
		private struct PhaseB { }
		private struct One { }
		private struct Two { }
		private struct Three { }
		private struct Added { }
	}
}
