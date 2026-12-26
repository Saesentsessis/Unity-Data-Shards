using System;
using System.Diagnostics;
using Debug = UnityEngine.Debug;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// Who holds each blocker, for the Autosave window and the report of blockers never released. Kept in the
	/// Editor and under <c>ENABLE_PERSISTENCE_INTEGRITY_CHECKS</c>; elsewhere every write compiles to nothing.
	/// </summary>
	internal struct BlockerJournal
	{
		private const int InitialCapacity = 8;

		// Indexed by a blocker's stable id; an entry without a reason is empty.
		private AutoSaveBlockerSource[] _sources;

		public readonly bool TryGet(int blockerId, out AutoSaveBlockerSource source)
		{
			source = _sources != null && blockerId < _sources.Length ? _sources[blockerId] : default;
			return source.Reason != null;
		}

		[Conditional("UNITY_EDITOR"), Conditional("ENABLE_PERSISTENCE_INTEGRITY_CHECKS")]
		public void Record(int blockerId, in AutoSaveBlockerSource source)
		{
			if (_sources == null || blockerId >= _sources.Length)
				Array.Resize(ref _sources, Math.Max(InitialCapacity, (blockerId + 1) * 2));

			_sources[blockerId] = source;
			_sources[blockerId].Reason ??= string.Empty;
		}

		[Conditional("UNITY_EDITOR"), Conditional("ENABLE_PERSISTENCE_INTEGRITY_CHECKS")]
		public void Forget(int blockerId) => _sources[blockerId] = default;

		/// <summary>Forgets a disposed saver's blockers: they block nothing, and its id goes to another saver.</summary>
		[Conditional("UNITY_EDITOR"), Conditional("ENABLE_PERSISTENCE_INTEGRITY_CHECKS")]
		public void ForgetSaver(int saverId)
		{
			if (_sources == null)
				return;

			for (int i = 0; i < _sources.Length; i++)
				if (_sources[i].SaverId == saverId)
					_sources[i] = default;
		}

		/// <summary>Logs a warning per blocker of a live saver that was never released.</summary>
		[Conditional("UNITY_EDITOR"), Conditional("ENABLE_PERSISTENCE_INTEGRITY_CHECKS")]
		public readonly void ReportUnreleased(ref SaverTable savers)
		{
			for (int i = 0; i < savers.Length; i++)
			{
				AutoSaver saver = savers.At(i);

				for (int blockerId = 0; _sources != null && blockerId < _sources.Length; blockerId++)
				{
					if (TryGet(blockerId, out AutoSaveBlockerSource source) == false || source.SaverId != saver.Handle.Index)
						continue;

					Debug.LogWarning(
						$"[AutoSaver] A blocker of '{savers.SessionOf(saver).Slot}' was never released: \"{source.Reason}\", " +
						$"{source.Member} at {source.File}:{source.Line}.");
				}
			}
		}

		[Conditional("UNITY_EDITOR"), Conditional("ENABLE_PERSISTENCE_INTEGRITY_CHECKS")]
		public void Clear() => _sources = null;
	}
}
