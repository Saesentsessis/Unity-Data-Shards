#if UNITY_6000_5_OR_NEWER && !PERSISTENCE_LEGACY_LIFECYCLE
#define PERSISTENCE_LIFECYCLE_ATTRIBUTES
#endif
using System.Threading;
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
using System;
using System.Collections.Concurrent;
#endif
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif
#if UNITY_EDITOR && PERSISTENCE_LIFECYCLE_ATTRIBUTES
using UnityEngine;
#endif

namespace Saesentsessis.Persistence.Threading
{
	/// <summary>
	/// Process-wide lock over a storage resource, keyed by the resource's own identity rather than
	/// by the object that reached it.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Why this is static, unlike <see cref="SlotGate"/>.</b> A gate's scope has to match the
	/// scope of the thing it guards. <see cref="SlotGate"/> protects a <c>SaveManager</c>'s envelope
	/// cache, which belongs to that manager, so a per-manager gate is exactly right. A file path
	/// belongs to the <i>process</i>: two <c>FileStorage</c> instances built over one directory name
	/// the same files, and a per-instance gate leaves them completely uncoordinated.
	/// </para>
	/// <para>
	/// They cannot be handed a shared gate either, because in the case that matters there is nothing
	/// to share. The Save Viewer builds its own storage from a descriptor and has no way to reach a
	/// running game's <c>SaveManager</c>. So coordination goes through the <b>resource identity</b>
	/// instead: both sides resolve the same absolute path, look the semaphore up by that string, and
	/// meet on it without ever holding a reference to each other.
	/// </para>
	/// <para>
	/// <b>When it is compiled in.</b> Under <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c>, and always in
	/// the editor — the Save Viewer can refresh while Play Mode is saving, and that is not a race the
	/// user can be asked to avoid. In a player build without the define there is no viewer, so the
	/// only remaining caller is the game itself, which is what the define governs. Everything here
	/// then compiles down to empty calls.
	/// </para>
	/// <para>
	/// Scope is one process. Two editor instances, or an editor plus a standalone build, over one
	/// save directory stay uncoordinated — a named mutex is Windows-shaped and the mobile story is
	/// worse, so that remains explicitly out of scope.
	/// </para>
	/// <para>
	/// <b>Play mode.</b> The gates are static, so with domain reload disabled they would outlive a
	/// play session: a gate held by an operation that never finished would block that file for the
	/// rest of the editor session, and the table would only ever grow. <see cref="Reset"/> drops
	/// them all when play mode is left (the <c>[OnExitingPlayMode]</c> attribute on Unity 6000.5+,
	/// <c>playModeStateChanged</c> before; define <c>PERSISTENCE_LEGACY_LIFECYCLE</c> to force the
	/// older path). That is safe only because a caller releases the gate it was <i>handed</i>
	/// (<see cref="StorageGateHold"/>), never whatever the table holds under that name by then.
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Gates must survive a switch while operations hold them; they are dropped explicitly when play mode is left.
	[NoAutoStaticsCleanup]
#endif
	// Partial: lifecycle-attribute methods need it (UAC0031).
	internal static partial class StorageGate
	{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
		/// <summary>
		/// Case-insensitive on every platform, deliberately. Windows and macOS treat
		/// <c>a.save</c> and <c>A.save</c> as one file, so an ordinal key would silently fail to
		/// protect them. On a case-sensitive filesystem this over-locks two genuinely distinct
		/// files — costing a little contention and no correctness — which is the safe direction to
		/// be wrong in, and cheaper than a per-platform comparer matrix.
		/// </summary>
		private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates =
			new(StringComparer.OrdinalIgnoreCase);
#endif

		/// <summary>
		/// The gate for <paramref name="resource"/>. Enter it, do the work, exit <b>the same
		/// value</b>: <c>var gate = StorageGate.Get(path); await gate.EnterAsync(); try { ... }
		/// finally { gate.Exit(); }</c>.
		/// </summary>
		/// <param name="resource">
		/// Canonical identity of the thing being locked — for a file backend, the resolved absolute
		/// path. Two callers naming the same resource must produce the same string, which is what
		/// makes them meet.
		/// </param>
		public static StorageGateHold Get(string resource)
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
			return new StorageGateHold(Gates.GetOrAdd(resource, static _ => new SemaphoreSlim(1, 1)));
#else
			return default;
#endif
		}

		/// <summary>
		/// Forgets every gate. Whoever holds one keeps it and releases it as usual; the next caller
		/// for the same resource starts on a fresh one.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Not disposed, only dropped: an operation still inside its critical section exits the
		/// semaphore it was handed, and disposing it underneath would turn that into an
		/// <see cref="ObjectDisposedException"/>. The collector takes it once the last holder lets go.
		/// </para>
		/// <para>
		/// The cost is one narrow window: an operation that straddles the reset and a new one on the
		/// same resource are no longer serialized against each other. Between play sessions that
		/// means a file write still finishing on the pool against a Save Viewer refresh started in
		/// the same instant, which beats a gate that never opens again.
		/// </para>
		/// </remarks>
		internal static void Reset()
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
			Gates.Clear();
#endif
		}

#if UNITY_EDITOR
#if PERSISTENCE_LIFECYCLE_ATTRIBUTES
		[OnExitingPlayMode]
		private static void OnExitingPlayMode() => Reset();
#else
		[UnityEditor.InitializeOnLoadMethod]
		private static void SubscribeToPlayModeChanges()
		{
			UnityEditor.EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
			UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
		}

		private static void OnPlayModeStateChanged(UnityEditor.PlayModeStateChange state)
		{
			if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode)
				Reset();
		}
#endif // PERSISTENCE_LIFECYCLE_ATTRIBUTES
#endif // UNITY_EDITOR

		/// <summary>
		/// Number of resources currently tracked. Test-only: the growth bound is the point of it.
		/// </summary>
		/// <remarks>
		/// Entries are removed only by <see cref="Reset"/>. Within a session the key space is bounded
		/// by save structure rather than user input — one per slot plus one per shard file — so a
		/// large multi-file project reaches a few thousand semaphores and stops. Reference-counted
		/// removal is the usual answer if that ever stops being true, but it carries an
		/// acquire/remove race not worth taking on until a real project needs it.
		/// </remarks>
		internal static int TrackedResources
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
			get => Gates.Count;
#else
			get => 0;
#endif
		}
	}
}
