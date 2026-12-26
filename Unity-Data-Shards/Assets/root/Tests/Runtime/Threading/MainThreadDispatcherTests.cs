#if !PERSISTENCE_HAS_UNITASK
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Persistence.Threading;
using Saesentsessis.Persistence.Utils;
using UnityEngine.LowLevel;

namespace Saesentsessis.Persistence.Tests.Threading
{
	/// <summary>The dispatcher's place in the running PlayerLoop, on the backend without UniTask.</summary>
	public class MainThreadDispatcherTests
	{
		private PlayerLoopSystem _original;

		[SetUp]
		public void SetUp() => _original = PlayerLoop.GetCurrentPlayerLoop();

		[TearDown]
		public void TearDown() => PlayerLoop.SetPlayerLoop(_original);

		[Test]
		public void InstallPlayerLoop_Again_StaysOnceAndLastUnderTheRoot()
		{
			int phases = _original.subSystemList.Length;

			PersistenceMainThreadDispatcher.InstallPlayerLoop();
			PersistenceMainThreadDispatcher.InstallPlayerLoop();

			PlayerLoopSystem[] systems = PlayerLoop.GetCurrentPlayerLoop().subSystemList;
			Assert.AreEqual(phases, systems.Length, "installed on load already");
			Assert.AreEqual(1, systems.Count(static system => system.type == typeof(PersistenceMainThreadDispatcher)));
			Assert.AreEqual(typeof(PersistenceMainThreadDispatcher), systems[^1].type);
		}

		[Test]
		public void InstalledSystem_PostedContinuation_RunsItOnce()
		{
			int calls = 0;
			Assert.IsTrue(PlayerLoopUtils.TryFindSystem(PlayerLoop.GetCurrentPlayerLoop(),
				typeof(PersistenceMainThreadDispatcher), out PlayerLoopSystem system));

			PersistenceMainThreadDispatcher.Post(() => calls++);
			system.updateDelegate();
			system.updateDelegate();

			Assert.AreEqual(1, calls);
		}
	}
}
#endif
