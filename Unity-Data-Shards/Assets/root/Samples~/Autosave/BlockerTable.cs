using System;
using Saesentsessis.Collections;
using Unity.Collections;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// The triggers each live blocker holds, 1 B per blocker. <c>default</c> is an empty table that
	/// <see cref="IsValid"/> and <see cref="TryRemove"/> can be asked.
	/// </summary>
	internal struct BlockerTable : IDisposable
	{
		private UnsafeStableIndexList<AutoSaveTriggers> _triggers;

		public BlockerTable(int capacity)
			=> _triggers = new UnsafeStableIndexList<AutoSaveTriggers>(capacity, Allocator.Persistent);

		public int Length => _triggers.IsCreated ? _triggers.Length : 0;

		public bool IsValid(in StableIndexHandle blocker) => _triggers.IsValid(blocker);

		public AutoSaveTriggers TriggersOf(in StableIndexHandle blocker) => _triggers.ElementAt(blocker);

		/// <summary>The blocker at a dense index below <see cref="Length"/>.</summary>
		public unsafe StableIndexHandle At(int dense)
		{
			StableIndexMetadata slot = _triggers.MetaPtr[dense];
			return new StableIndexHandle(slot.ReverseId, slot.Version);
		}

		public StableIndexHandle Add(AutoSaveTriggers triggers) => _triggers.Add(triggers);

		/// <summary>Removes a blocker. False when it was removed before.</summary>
		public bool TryRemove(in StableIndexHandle blocker, out AutoSaveTriggers triggers)
		{
			if (_triggers.IsValid(blocker) == false)
			{
				triggers = AutoSaveTriggers.None;
				return false;
			}

			triggers = _triggers.ElementAt(blocker);
			return _triggers.TryRemove(blocker);
		}

		/// <summary>Removes every blocker and keeps the generations, so a handle from before stays invalid.</summary>
		public void Clear() => _triggers.Clear();

		public void Dispose()
		{
			if (_triggers.IsCreated)
				_triggers.Dispose();

			this = default;
		}
	}
}
