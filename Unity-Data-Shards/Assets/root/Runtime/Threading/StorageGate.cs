#if UNITY_6000_5_OR_NEWER && !PERSISTENCE_LEGACY_LIFECYCLE
#define PERSISTENCE_LIFECYCLE_ATTRIBUTES
#endif
using System;
using System.Threading;
#if UNITY_6000_5_OR_NEWER
using Unity.Scripting.LifecycleManagement;
#endif
#if UNITY_EDITOR && PERSISTENCE_LIFECYCLE_ATTRIBUTES
using UnityEngine;
#endif
#if PERSISTENCE_HAS_UNITASK
using PairTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Threading.StorageGatePair>;
#else
using PairTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Threading.StorageGatePair>;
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
	/// instead: both sides resolve the same absolute path and meet on the gate it maps to, without
	/// ever holding a reference to each other.
	/// </para>
	/// <para>
	/// <b>Striped.</b> A resource maps to one of <see cref="StripeCount"/> semaphores by a
	/// case-insensitive hash of its name, so the number of gates is fixed: nothing is created per
	/// resource and nothing ever has to be removed. A table with one gate per resource grew for the
	/// process's life once <c>MultiFileSaveLayout</c> started writing every rewritten shard under a new
	/// key, and removing entries safely would have needed reference counts with an acquire/remove race.
	/// Two resources that share a stripe wait for each other: extra waiting, never two operations
	/// inside one resource. Case folds for the same reason: Windows and macOS treat <c>a.save</c> and
	/// <c>A.save</c> as one file.
	/// </para>
	/// <para>
	/// Because unrelated resources can share a stripe, a blocking <see cref="StorageGateHold.Enter"/> must
	/// never run on a thread another holder needs to finish: only on a pool thread, never on WebGL's
	/// single thread. A critical section takes one gate, or two through <see cref="EnterPair"/>, which
	/// takes them in stripe order so two pairs can't deadlock.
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
	/// play session: a gate held by an operation that never finished would block its stripe for the
	/// rest of the editor session. <see cref="Reset"/> replaces them all when play mode is left (the
	/// <c>[OnExitingPlayMode]</c> attribute on Unity 6000.5+, <c>playModeStateChanged</c> before;
	/// define <c>PERSISTENCE_LEGACY_LIFECYCLE</c> to force the older path). That is safe only because a
	/// caller releases the gate it was <i>handed</i> (<see cref="StorageGateHold"/>), never whatever
	/// the stripe holds by then.
	/// </para>
	/// </remarks>
#if UNITY_6000_5_OR_NEWER
	// Gates must survive a switch while operations hold them; they are replaced explicitly when play mode is left.
	[NoAutoStaticsCleanup]
#endif
	// Partial: lifecycle-attribute methods need it (UAC0031).
	internal static partial class StorageGate
	{
		/// <summary>How many gates there are. A power of two.</summary>
		internal const int StripeCount = 64;

		// FNV-1a, 32-bit.
		private const uint FnvOffsetBasis = 2166136261u;
		private const uint FnvPrime = 16777619u;

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
		// Replaced whole by Reset, read once per Get, so a caller sees one consistent set.
		private static SemaphoreSlim[] _stripes = CreateStripes();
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
		public static StorageGateHold Get(string resource) => Get(resource.AsSpan());

		/// <summary><see cref="Get(string)"/> for a resource name that is part of a longer string, without cutting it out.</summary>
		public static StorageGateHold Get(ReadOnlySpan<char> resource)
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
			return new StorageGateHold(Volatile.Read(ref _stripes)[StripeOf(resource)]);
#else
			return default;
#endif
		}

		/// <summary>
		/// Enters the gates of two resources, blocking: once when they share a stripe, otherwise in stripe
		/// order, so two operations over the same pair (in either order) can't each hold one and wait for
		/// the other. Pool threads only (see the class remarks). Exit the returned pair.
		/// </summary>
		public static StorageGatePair EnterPair(string first, string second)
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
			OrderPair(first, second, out StorageGateHold a, out StorageGateHold b);
			a.Enter();

			try
			{
				b.Enter();
			}
			catch
			{
				a.Exit();
				throw;
			}

			return new StorageGatePair(a, b);
#else
			return default;
#endif
		}

		/// <summary>
		/// <see cref="EnterPair"/>, waiting at most <paramref name="milliseconds"/> for each gate (see
		/// <see cref="StorageGateHold.TryEnter(int)"/>). False, with nothing held, when either stayed busy.
		/// </summary>
		public static bool TryEnterPair(string first, string second, int milliseconds, out StorageGatePair pair)
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
			OrderPair(first, second, out StorageGateHold a, out StorageGateHold b);
			pair = default;

			if (a.TryEnter(milliseconds) == false)
				return false;

			if (b.TryEnter(milliseconds) == false)
			{
				a.Exit();
				return false;
			}

			pair = new StorageGatePair(a, b);
			return true;
#else
			pair = default;
			return true;
#endif
		}

		/// <summary><see cref="EnterPair"/> without blocking a thread, for single-threaded WebGL.</summary>
		public static async PairTask EnterPairAsync(string first, string second, CancellationToken cancellation = default)
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
			OrderPair(first, second, out StorageGateHold a, out StorageGateHold b);
			await a.EnterAsync(cancellation);

			try
			{
				await b.EnterAsync(cancellation);
			}
			catch
			{
				a.Exit();
				throw;
			}

			return new StorageGatePair(a, b);
#else
			await PersistenceTask.CompletedTask;
			return default;
#endif
		}

		/// <summary>The stripe <paramref name="resource"/> maps to: a case-insensitive hash, stable for the process.</summary>
		internal static int StripeOf(string resource) => StripeOf(resource.AsSpan());

		/// <summary>
		/// FNV-1a over the upper-cased characters: one function for strings and spans alike (the BCL's span and
		/// string hashes aren't guaranteed to agree on every runtime), and no allocation.
		/// </summary>
		internal static int StripeOf(ReadOnlySpan<char> resource)
		{
			uint hash = FnvOffsetBasis;

			foreach (char c in resource)
			{
				hash ^= char.ToUpperInvariant(c);
				hash *= FnvPrime;
			}

			// The low bits of FNV-1a mix poorly on their own; fold the high half in.
			return (int)((hash ^ (hash >> 16)) & (StripeCount - 1));
		}

		/// <summary>
		/// Replaces every gate. Whoever holds one keeps it and releases it as usual; the next caller for
		/// any resource starts on a fresh set.
		/// </summary>
		/// <remarks>
		/// <para>
		/// Not disposed, only dropped: an operation still inside its critical section exits the
		/// semaphore it was handed, and disposing it underneath would turn that into an
		/// <see cref="System.ObjectDisposedException"/>. The collector takes it once the last holder lets go.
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
			Volatile.Write(ref _stripes, CreateStripes());
#endif
		}

		/// <summary>Whether the gate <paramref name="resource"/> maps to is held now. Test-only.</summary>
		internal static bool IsHeld(string resource)
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
			return Volatile.Read(ref _stripes)[StripeOf(resource)].CurrentCount == 0;
#else
			return false;
#endif
		}

#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY || UNITY_EDITOR
		private static SemaphoreSlim[] CreateStripes()
		{
			var stripes = new SemaphoreSlim[StripeCount];

			for (var i = 0; i < stripes.Length; i++)
				stripes[i] = new SemaphoreSlim(1, 1);

			return stripes;
		}

		// Both from one snapshot of the stripes, so a Reset in between can't hand out one old and one new
		// gate for the same stripe. A shared stripe is entered once: the second hold is empty.
		private static void OrderPair(string first, string second, out StorageGateHold a, out StorageGateHold b)
		{
			var stripes = Volatile.Read(ref _stripes);
			var i = StripeOf(first);
			var j = StripeOf(second);

			if (i == j)
			{
				a = new StorageGateHold(stripes[i]);
				b = default;
				return;
			}

			if (i > j)
				(i, j) = (j, i);

			a = new StorageGateHold(stripes[i]);
			b = new StorageGateHold(stripes[j]);
		}
#endif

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
	}
}
