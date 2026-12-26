using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Saesentsessis.Collections;
using Saesentsessis.Persistence.Core;
#if PERSISTENCE_HAS_UNITASK
using SaveResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.SaveResult>;
#else
using SaveResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.SaveResult>;
#endif

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// Saves a shard list on its own: on a timer, when the application pauses, loses focus or quits (each
	/// switched on in <see cref="AutoSaveSettings.Triggers"/>), and when asked (<see cref="SaveNowAsync"/>).
	/// Keeps the last <see cref="AutoSaveSettings.MaxAutosaves"/> autosaves as versions of one slot.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A handle: a generational index into a table one PlayerLoop system ticks, so copying it copies nothing,
	/// and using it after <see cref="Dispose"/> throws <see cref="ObjectDisposedException"/> in every build.
	/// <c>default</c> is never valid. Main thread and play mode only. 8 B.
	/// </para>
	/// <para>
	/// <see cref="Block"/> holds triggers back while the game is in a state that mustn't be saved (a cutscene, a
	/// fight, a menu). Blockers stack, per trigger: a blocker of the quit save doesn't stop the timer. While
	/// the timer is blocked it pauses, and continues from where it was once the last blocker of it is released.
	/// Window/Saesentsessis/Persistence/Autosave shows who blocks what.
	/// </para>
	/// <para>
	/// Autosaves of one saver never overlap: the triggers that fire during one run together, once, after it, unless
	/// a blocker holds them by then. A failed autosave raises <see cref="Failed"/>; the next trigger tries again. An
	/// exception from a handler is logged and changes nothing.
	/// </para>
	/// </remarks>
	public readonly struct AutoSaver : IEquatable<AutoSaver>, IDisposable
	{
		/// <summary>
		/// Starts autosaving <paramref name="shards"/> through <paramref name="manager"/>. Keep the handle and
		/// dispose it when the game session ends; the saver doesn't own the manager or the shards.
		/// </summary>
		/// <param name="metadata">Writes each autosave's metadata file; null saves none.</param>
		/// <exception cref="NotSupportedException">
		/// <see cref="AutoSaveSettings.MaxAutosaves"/> is above 1 and the manager's layout keeps no versions.
		/// </exception>
		/// <exception cref="InvalidOperationException">The Editor is in edit mode.</exception>
		public static AutoSaver Create(SaveManager manager, IReadOnlyList<IDataShard> shards, in AutoSaveSettings settings,
			AutoSaveMetadataWriter metadata = null)
			=> AutoSaveRuntime.Create(manager, shards, settings, metadata);

		/// <summary>
		/// Tells every saver the application paused or resumed. Call it from a <c>MonoBehaviour</c>'s
		/// <c>OnApplicationPause</c>, with both values. Savers with <see cref="AutoSaveTriggers.Pause"/> save when it
		/// pauses, before this returns where the storage allows it.
		/// </summary>
		public static void NotifyPaused(bool paused) => AutoSaveRuntime.NotifyPaused(paused);

		internal readonly StableIndexHandle Handle;

		internal AutoSaver(StableIndexHandle handle) => Handle = handle;

		/// <summary>Raised on the main thread after each autosave that went through.</summary>
		public event Action<AutoSaveCompleted> Completed
		{
			add => AutoSaveRuntime.SessionOf(this).Completed += value;
			remove => AutoSaveRuntime.SessionOf(this).Completed -= value;
		}

		/// <summary>Raised on the main thread after each autosave that failed.</summary>
		public event Action<AutoSaveFailed> Failed
		{
			add => AutoSaveRuntime.SessionOf(this).Failed += value;
			remove => AutoSaveRuntime.SessionOf(this).Failed -= value;
		}

		/// <summary>Whether this handle names a saver that hasn't been disposed.</summary>
		public bool IsValid => AutoSaveRuntime.IsValid(this);

		/// <summary>The slot it saves to.</summary>
		public string Slot => AutoSaveRuntime.SessionOf(this).Slot;

		/// <summary>Whether an autosave of this saver is running.</summary>
		public bool IsSaving => AutoSaveRuntime.StateOf(this).IsSaving;

		/// <summary>
		/// Holds <paramref name="triggers"/> back until the returned blocker is disposed. The caller's member, file
		/// and line are recorded with <paramref name="reason"/> in the Editor and under
		/// <c>ENABLE_PERSISTENCE_INTEGRITY_CHECKS</c>, for the Autosave window and for blockers never released.
		/// </summary>
		/// <param name="reason">Why, for people: "cutscene", "boss fight". Kept by reference; use a literal.</param>
		public AutoSaveBlocker Block(AutoSaveTriggers triggers, string reason, [CallerMemberName] string member = "",
			[CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
			=> AutoSaveRuntime.Block(this, triggers, new AutoSaveBlockerSource
			{
				Reason = reason,
				Member = member,
				File = file,
				Line = line,
				SaverId = Handle.Index,
			});

		/// <summary>Whether any of <paramref name="triggers"/> is held back by a blocker.</summary>
		public bool IsBlocked(AutoSaveTriggers triggers) => (AutoSaveRuntime.StateOf(this).Blocked & triggers) != 0;

		/// <summary>The time until the timer saves. False while the timer is off or blocked.</summary>
		public bool TryGetTimeUntilNextSave(out TimeSpan remaining)
			=> AutoSaveRuntime.TryGetTimeUntilNextSave(this, out remaining);

		/// <summary>
		/// Autosaves now, whatever blocks the triggers, after the autosave in progress if there is one, and starts
		/// the timer again. Raises <see cref="Completed"/> or <see cref="Failed"/> like any autosave, and also
		/// throws a failure. A cancelled one only throws.
		/// </summary>
		public SaveResultTask SaveNowAsync(CancellationToken cancellation = default)
			=> AutoSaveRuntime.SaveNowAsync(this, cancellation);

		/// <summary>Starts the timer from zero, for example after the game saved by other means.</summary>
		public void RestartTimer() => AutoSaveRuntime.RestartTimer(this);

		public bool Equals(AutoSaver other) => Handle.Equals(other.Handle);

		public override bool Equals(object obj) => obj is AutoSaver other && Equals(other);

		public override int GetHashCode() => Handle.GetHashCode();

		/// <summary>
		/// Stops autosaving. An autosave in progress finishes; its events are not raised. Blockers of this saver
		/// still dispose as usual. Disposing twice does nothing.
		/// </summary>
		public void Dispose() => AutoSaveRuntime.Dispose(this);

		public static bool operator ==(AutoSaver left, AutoSaver right) => left.Equals(right);

		public static bool operator !=(AutoSaver left, AutoSaver right) => left.Equals(right) == false;
	}
}
