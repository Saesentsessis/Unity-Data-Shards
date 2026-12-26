using System;
using Saesentsessis.Collections;
using Unity.Collections;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// Every live saver: its <see cref="AutoSaverState"/> in native memory, its <see cref="AutoSaveSession"/> in an
	/// array by stable id. <c>default</c> is an empty table that <see cref="IsValid"/> can be asked.
	/// </summary>
	internal struct SaverTable : IDisposable
	{
		private UnsafeStableIndexList<AutoSaverState> _states;

		// Indexed by a saver's stable id; null where no saver lives.
		private AutoSaveSession[] _sessions;

		public SaverTable(int capacity)
		{
			_states = new UnsafeStableIndexList<AutoSaverState>(capacity, Allocator.Persistent);
			_sessions = new AutoSaveSession[capacity];
		}

		public readonly bool IsCreated => _states.IsCreated;

		public int Length => _states.IsCreated ? _states.Length : 0;

		public bool IsValid(in AutoSaver saver) => _states.IsValid(saver.Handle);

		/// <summary>
		/// A valid saver's state, in place. The next <see cref="Add"/> or <see cref="Remove"/> ends the reference.
		/// </summary>
		public ref AutoSaverState StateOf(in AutoSaver saver) => ref _states.ElementAt(saver.Handle);

		public readonly AutoSaveSession SessionOf(in AutoSaver saver) => _sessions[saver.Handle.Index];

		/// <summary>The saver at a dense index below <see cref="Length"/>; removing one moves the last into its place.</summary>
		public unsafe AutoSaver At(int dense)
		{
			StableIndexMetadata slot = _states.MetaPtr[dense];
			return new AutoSaver(new StableIndexHandle(slot.ReverseId, slot.Version));
		}

		public AutoSaver Add(in AutoSaverState state, AutoSaveSession session)
		{
			var saver = new AutoSaver(_states.Add(state));

			if (saver.Handle.Index >= _sessions.Length)
				Array.Resize(ref _sessions, _states.Capacity);

			_sessions[saver.Handle.Index] = session;
			return saver;
		}

		public void Remove(in AutoSaver saver)
		{
			if (_states.TryRemove(saver.Handle))
				_sessions[saver.Handle.Index] = null;
		}

		/// <summary>Removes every saver and keeps the generations, so a handle from before stays invalid.</summary>
		public void Clear()
		{
			_states.Clear();
			Array.Clear(_sessions, 0, _sessions.Length);
		}

		public void Dispose()
		{
			if (_states.IsCreated)
				_states.Dispose();

			this = default;
		}
	}
}
