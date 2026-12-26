using System;
using UnityEngine.LowLevel;

namespace Saesentsessis.Persistence.Utils
{
	/// <summary>
	/// Inserts, removes and finds systems in a <see cref="PlayerLoopSystem"/> tree.
	/// </summary>
	/// <remarks>
	/// Nothing here applies a change: read the loop with <see cref="PlayerLoop.GetCurrentPlayerLoop"/>, change it,
	/// then hand it to <see cref="PlayerLoop.SetPlayerLoop"/>. Systems are told apart by their
	/// <see cref="PlayerLoopSystem.type"/>. An insertion or a removal allocates one array, the parent's new list of
	/// children; a call that changes nothing allocates nothing.
	/// </remarks>
	public static class PlayerLoopUtils
	{
		/// <summary>An index that inserts after every other child.</summary>
		public const int Last = int.MaxValue;

		/// <summary>
		/// Inserts <paramref name="system"/> among the children of the first system of type
		/// <typeparamref name="TParent"/> (a phase such as <c>UnityEngine.PlayerLoop.Update</c>), searching
		/// <paramref name="loop"/> depth-first. A child of the same type is replaced, so inserting twice runs once.
		/// </summary>
		/// <param name="index">The position among the other children; past the end means last.</param>
		/// <returns>False when the loop has no <typeparamref name="TParent"/>; nothing changed then.</returns>
		public static bool InsertSystem<TParent>(ref PlayerLoopSystem loop, in PlayerLoopSystem system, int index = Last)
		{
			if (loop.type == typeof(TParent))
			{
				InsertChild(ref loop, system, index);
				return true;
			}

			PlayerLoopSystem[] children = loop.subSystemList;

			if (children == null)
				return false;

			for (int i = 0; i < children.Length; i++)
				if (InsertSystem<TParent>(ref children[i], system, index))
					return true;

			return false;
		}

		/// <summary>
		/// Inserts <paramref name="system"/> among the direct children of <paramref name="parent"/>, which may be the
		/// loop's root. A child of the same type is replaced, so inserting twice runs once.
		/// </summary>
		/// <param name="index">The position among the other children; past the end means last.</param>
		public static void InsertChild(ref PlayerLoopSystem parent, in PlayerLoopSystem system, int index = Last)
		{
			if (system.type == null)
				throw new ArgumentException("[PlayerLoopUtils] A system needs a type to be found by.", nameof(system));

			if (index < 0)
				throw new ArgumentOutOfRangeException(nameof(index));

			PlayerLoopSystem[] children = parent.subSystemList ?? Array.Empty<PlayerLoopSystem>();
			int kept = children.Length - CountOfType(children, system.type);
			var changed = new PlayerLoopSystem[kept + 1];

			index = Math.Min(index, kept);
			CopyOthers(children, system.type, changed, index);
			changed[index] = system;
			parent.subSystemList = changed;
		}

		/// <summary>
		/// Removes every child of type <paramref name="systemType"/> from the first system of type
		/// <typeparamref name="TParent"/>, searching <paramref name="loop"/> depth-first.
		/// </summary>
		/// <returns>Whether anything was removed.</returns>
		public static bool RemoveSystem<TParent>(ref PlayerLoopSystem loop, Type systemType)
		{
			if (loop.type == typeof(TParent))
				return RemoveChild(ref loop, systemType);

			PlayerLoopSystem[] children = loop.subSystemList;

			if (children == null)
				return false;

			for (int i = 0; i < children.Length; i++)
				if (RemoveSystem<TParent>(ref children[i], systemType))
					return true;

			return false;
		}

		/// <summary>
		/// Removes every direct child of type <paramref name="systemType"/> from <paramref name="parent"/>, which may
		/// be the loop's root.
		/// </summary>
		/// <returns>Whether anything was removed.</returns>
		public static bool RemoveChild(ref PlayerLoopSystem parent, Type systemType)
		{
			if (systemType == null)
				throw new ArgumentNullException(nameof(systemType));

			PlayerLoopSystem[] children = parent.subSystemList;

			if (children == null)
				return false;

			int removed = CountOfType(children, systemType);

			if (removed == 0)
				return false;

			var changed = new PlayerLoopSystem[children.Length - removed];
			CopyOthers(children, systemType, changed, Last);
			parent.subSystemList = changed;
			return true;
		}

		/// <summary>Finds the first system of type <paramref name="systemType"/>, depth-first.</summary>
		/// <param name="system">A copy: changing its fields doesn't change the loop.</param>
		public static bool TryFindSystem(in PlayerLoopSystem loop, Type systemType, out PlayerLoopSystem system)
		{
			if (systemType == null)
				throw new ArgumentNullException(nameof(systemType));

			if (loop.type == systemType)
			{
				system = loop;
				return true;
			}

			PlayerLoopSystem[] children = loop.subSystemList;

			if (children != null)
				for (int i = 0; i < children.Length; i++)
					if (TryFindSystem(children[i], systemType, out system))
						return true;

			system = default;
			return false;
		}

		private static int CountOfType(PlayerLoopSystem[] systems, Type type)
		{
			int count = 0;

			for (int i = 0; i < systems.Length; i++)
				if (systems[i].type == type)
					count++;

			return count;
		}

		// Everything but the systems of the type, in order, leaving the place at `gap` free.
		private static void CopyOthers(PlayerLoopSystem[] source, Type type, PlayerLoopSystem[] destination, int gap)
		{
			int next = 0;

			for (int i = 0; i < source.Length; i++)
			{
				if (source[i].type == type)
					continue;

				if (next == gap)
					next++;

				destination[next++] = source[i];
			}
		}
	}
}
