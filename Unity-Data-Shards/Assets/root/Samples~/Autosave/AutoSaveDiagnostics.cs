using Saesentsessis.Collections;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>A read-only view by index of what runs, for the Autosave window and the tests.</summary>
	internal static class AutoSaveDiagnostics
	{
		public static int SaverCount => AutoSaveRuntime.Savers.Length;

		public static int BlockerCount => AutoSaveRuntime.Blockers.Length;

		public static AutoSaver SaverAt(int index) => AutoSaveRuntime.Savers.At(index);

		public static ref readonly AutoSaverState StateOf(in AutoSaver saver) => ref AutoSaveRuntime.StateOf(saver);

		/// <summary>Who holds a blocker. False where that isn't recorded, or its saver was disposed.</summary>
		public static bool TryGetBlocker(int index, out AutoSaveBlockerSource source, out AutoSaveTriggers triggers)
		{
			StableIndexHandle blocker = AutoSaveRuntime.Blockers.At(index);
			triggers = AutoSaveRuntime.Blockers.TriggersOf(blocker);
			return AutoSaveRuntime.Journal.TryGet(blocker.Index, out source);
		}
	}
}
