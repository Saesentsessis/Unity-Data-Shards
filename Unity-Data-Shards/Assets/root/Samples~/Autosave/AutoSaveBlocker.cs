using System;
using Saesentsessis.Collections;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// Holds some of an <see cref="AutoSaver"/>'s triggers back until disposed (<see cref="AutoSaver.Block"/>).
	/// </summary>
	/// <remarks>
	/// A handle that carries its saver's, so whoever holds it needs nothing else to release it: keep it in a field,
	/// or in a <c>using</c> around the code that mustn't be autosaved. Disposing twice, or after the saver, does
	/// nothing: both handles have a generation, which tells them from newer ones in the same place. 16 B.
	/// </remarks>
	public readonly struct AutoSaveBlocker : IDisposable, IEquatable<AutoSaveBlocker>
	{
		internal readonly StableIndexHandle Handle; //  8 B

		private readonly AutoSaver _saver;          //  8 B

		internal AutoSaveBlocker(in AutoSaver saver, in StableIndexHandle handle)
		{
			_saver = saver;
			Handle = handle;
		}

		/// <summary>The saver whose triggers it holds.</summary>
		public AutoSaver Saver => _saver;

		/// <summary>Whether it still holds its triggers back: neither it nor its saver was disposed.</summary>
		public bool IsActive => AutoSaveRuntime.IsActive(this);

		/// <summary>The triggers it holds back; <see cref="AutoSaveTriggers.None"/> when it isn't <see cref="IsActive"/>.</summary>
		public AutoSaveTriggers BlockedTriggers => AutoSaveRuntime.TriggersOf(this);

		public bool Equals(AutoSaveBlocker other) => Handle.Equals(other.Handle) && _saver.Equals(other._saver);

		public override bool Equals(object obj) => obj is AutoSaveBlocker other && Equals(other);

		public override int GetHashCode() => HashCode.Combine(Handle, _saver);

		/// <summary>Releases its triggers. Does nothing when already released.</summary>
		public void Dispose() => AutoSaveRuntime.Release(this);

		public static bool operator ==(AutoSaveBlocker left, AutoSaveBlocker right) => left.Equals(right);

		public static bool operator !=(AutoSaveBlocker left, AutoSaveBlocker right) => left.Equals(right) == false;
	}
}
