using System;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// What makes an <see cref="AutoSaver"/> save (<see cref="AutoSaveSettings.Triggers"/>), and what an
	/// <see cref="AutoSaveBlocker"/> holds back.
	/// </summary>
	[Flags]
	public enum AutoSaveTriggers : byte
	{
		None = 0,

		/// <summary>
		/// Every <see cref="AutoSaveSettings.Interval"/> of unscaled time since the last autosave. A blocked timer
		/// pauses and continues later; time the application spent suspended doesn't count.
		/// </summary>
		Interval = 1 << 0,

		/// <summary>
		/// The application is paused: the game calls <see cref="AutoSaver.NotifyPaused"/> from its own
		/// <c>OnApplicationPause</c>. On mobile this is the last reliable moment before the OS may end the app, so
		/// the save is made before the call returns where the storage allows it
		/// (<see cref="SaveManager.SupportsImmediateSave"/>).
		/// </summary>
		Pause = 1 << 1,

		/// <summary>
		/// The application lost focus (<c>Application.focusChanged</c>). Leave it off where <see cref="Pause"/> is
		/// on for mobile: focus goes right before the pause, whose save then has to wait for this one.
		/// </summary>
		FocusLoss = 1 << 2,

		/// <summary>
		/// The player quits: saved before the quit goes ahead (<c>Application.wantsToQuit</c>; players only, mobile
		/// platforms usually end the app without it).
		/// </summary>
		Quit = 1 << 3,

		All = Interval | Pause | FocusLoss | Quit,
	}
}
