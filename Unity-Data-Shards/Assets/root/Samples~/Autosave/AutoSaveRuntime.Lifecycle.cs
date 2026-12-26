#if UNITY_6000_5_OR_NEWER && !PERSISTENCE_LEGACY_LIFECYCLE
#define AUTOSAVE_LIFECYCLE_ATTRIBUTES
#endif
using System;
using System.Diagnostics;
using UnityEngine;
#if AUTOSAVE_LIFECYCLE_ATTRIBUTES && UNITY_EDITOR
using Unity.Scripting.LifecycleManagement;
#endif

namespace Saesentsessis.Persistence.Samples.Autosave
{
	// What Unity calls: installing with the first saver, clearing when play mode is left, freeing with the code.
	internal static partial class AutoSaveRuntime
	{
		/// <summary>Quits the application, once the quit autosaves are done. Tests replace it.</summary>
		internal static Action Quit = Application.Quit;

		private static bool _isInstalled;

		internal static bool IsInstalled => _isInstalled;

		private static void EnsureInstalled()
		{
			if (_isInstalled)
				return;

			if (_savers.IsCreated == false)
			{
				_savers = new SaverTable(InitialCapacity);
				_timers = new AutoSaveTimers(InitialCapacity);
				_blockers = new BlockerTable(InitialCapacity);
			}

			AutoSavePlayerLoop.Install();
			Application.focusChanged += OnFocusChanged;
			Application.wantsToQuit += OnWantsToQuit;
			_isInstalled = true;
		}

		/// <summary>
		/// Lets go of every saver and blocker, reporting the blockers never released, and of the PlayerLoop and the
		/// application events. The tables stay allocated: their generations have to go on, so a handle that a static
		/// field kept from this play session never matches one of the next.
		/// </summary>
		internal static void Shutdown()
		{
			if (_isInstalled == false)
				return;

			_journal.ReportUnreleased(ref _savers);

			for (int i = 0; i < _savers.Length; i++)
				_savers.SessionOf(_savers.At(i)).Detach();

			_savers.Clear();
			_timers.Clear();
			_blockers.Clear();
			_journal.Clear();
			_quitGate = default;

			AutoSavePlayerLoop.Uninstall();
			Application.focusChanged -= OnFocusChanged;
			Application.wantsToQuit -= OnWantsToQuit;
			_isInstalled = false;

			UtcNow = SystemClock;
			Quit = Application.Quit;
		}

		/// <summary>Frees the native memory. No handle may be used after it: the generations are gone.</summary>
		private static void Release()
		{
			Shutdown();
			_savers.Dispose();
			_timers.Dispose();
			_blockers.Dispose();
		}

		[Conditional("UNITY_EDITOR")]
		private static void ThrowIfNotPlaying()
		{
			if (Application.isPlaying == false)
				throw new InvalidOperationException(
					"[AutoSaver] Autosavers run in play mode only: nothing ticks or ends them in edit mode.");
		}

		// Players free nothing: the process ends, and objects still dispose savers and blockers after the last event.
#if UNITY_EDITOR
#if AUTOSAVE_LIFECYCLE_ATTRIBUTES
		[OnExitingPlayMode]
		private static void OnExitingPlayMode() => Shutdown();

		[OnCodeUnloading]
		private static void OnCodeUnloading() => Release();
#else
		[UnityEditor.InitializeOnLoadMethod]
		private static void SubscribeToEditorEvents()
		{
			UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
			UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += Release;
		}

		// Not ExitingPlayMode: that comes before OnDisable and OnDestroy, where games dispose savers and blockers.
		private static void OnPlayModeStateChanged(UnityEditor.PlayModeStateChange change)
		{
			if (change == UnityEditor.PlayModeStateChange.EnteredEditMode)
				Shutdown();
		}
#endif // AUTOSAVE_LIFECYCLE_ATTRIBUTES
#endif // UNITY_EDITOR
	}
}
