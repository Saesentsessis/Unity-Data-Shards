namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// Holds a quit back until the quit autosaves are done: the first quit is refused while they run, and the one
	/// asked for after them goes through.
	/// </summary>
	internal struct AutoSaveQuitGate
	{
		private int _pending;  //  4 B
		private Phase _phase;  //  1 B

		public readonly bool IsSaving => _phase == Phase.Saving;

		/// <summary>
		/// Lets one quit through after its saves. Another <c>wantsToQuit</c> handler may still refuse that quit, so
		/// the next one saves again.
		/// </summary>
		public bool TryPass()
		{
			if (_phase != Phase.Approved)
				return false;

			_phase = Phase.Idle;
			return true;
		}

		/// <summary>Holds quits until <see cref="FinishOne"/> was called <paramref name="count"/> times.</summary>
		public void Hold(int count)
		{
			_pending = count;
			_phase = Phase.Saving;
		}

		/// <summary>One save is done, whether it went through or failed.</summary>
		/// <returns>Whether it was the last, and the quit may go through.</returns>
		public bool FinishOne()
		{
			// Not saving: play mode ended meanwhile and the gate was reset.
			if (_phase != Phase.Saving || --_pending > 0)
				return false;

			_phase = Phase.Approved;
			return true;
		}

		private enum Phase : byte
		{
			Idle,
			Saving,
			Approved,
		}
	}
}
