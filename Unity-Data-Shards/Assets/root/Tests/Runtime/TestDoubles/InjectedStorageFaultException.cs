using System.IO;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// What <see cref="FaultInjectingStorage"/> throws. An <see cref="IOException"/>, like the failures of a
	/// real storage, so code under test handles it the way it handles a full disk or a lost connection.
	/// </summary>
	public sealed class InjectedStorageFaultException : IOException
	{
		public InjectedStorageFaultException(string message, bool isCrash) : base(message)
		{
			IsCrash = isCrash;
		}

		/// <summary>True when the storage refused the operation because it "crashed" (CrashAfter).</summary>
		public bool IsCrash { get; }
	}
}
