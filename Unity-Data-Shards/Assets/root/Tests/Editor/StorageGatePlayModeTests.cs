using System;
using System.Collections;
using NUnit.Framework;
using Saesentsessis.Persistence.Threading;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.EditorTests
{
	/// <summary>
	/// The play-mode hook behind <see cref="StorageGate.Reset"/>: the reset itself is tested with the
	/// gates; this checks that leaving play mode really calls it, on whichever lifecycle path the
	/// running Unity version compiles (attributes on 6000.5+, <c>playModeStateChanged</c> before).
	/// </summary>
	public class StorageGatePlayModeTests
	{
		[UnityTest, Timeout(120000)]
		public IEnumerator LeavingPlayMode_DropsEveryGate()
		{
			yield return new EnterPlayMode();

			// Taken during the session and never released: what a save cut off by the stop button leaves.
			var resource = "play-session-gate-" + Guid.NewGuid().ToString("N");
			StorageGate.Get(resource).Enter();
			Assert.IsTrue(StorageGate.IsHeld(resource));

			yield return new ExitPlayMode();

			Assert.IsFalse(StorageGate.IsHeld(resource),
				"A gate held when play mode ends must not survive into the next session.");
		}
	}
}
