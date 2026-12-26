using System;
using Saesentsessis.Persistence.Utils;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>Puts the timers' tick at the end of the PlayerLoop's <see cref="Update"/> phase, and takes it out.</summary>
	internal static class AutoSavePlayerLoop
	{
		public static void Install()
		{
			PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
			var system = new PlayerLoopSystem { type = typeof(AutoSavePlayerLoop), updateDelegate = Tick };

			if (PlayerLoopUtils.InsertSystem<Update>(ref loop, system))
				PlayerLoop.SetPlayerLoop(loop);
			else
				Debug.LogError("[AutoSaver] The PlayerLoop has no Update phase: timed autosaves won't run.");
		}

		public static void Uninstall()
		{
			PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();

			if (PlayerLoopUtils.RemoveSystem<Update>(ref loop, typeof(AutoSavePlayerLoop)))
				PlayerLoop.SetPlayerLoop(loop);
		}

		/// <summary>Through ticks: <see cref="TimeSpan.FromSeconds"/> rounds to a millisecond on Mono, every frame.</summary>
		public static TimeSpan ToTimeSpan(float seconds) => new((long)((double)seconds * TimeSpan.TicksPerSecond));

		private static void Tick() => AutoSaveRuntime.Tick(ToTimeSpan(Time.unscaledDeltaTime));
	}
}
