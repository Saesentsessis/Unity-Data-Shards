using System;

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// A synchronous storage operation (<see cref="ISynchronousStorage"/>) found its resource held by another
	/// operation and stopped waiting for it: that operation may need the calling thread to finish, so waiting
	/// longer could never end. The call that threw changed nothing; earlier calls of the same save may have (a
	/// layout's new files written before its commit point). Try again later, or use the asynchronous member.
	/// </summary>
	public sealed class StorageBusyException : InvalidOperationException
	{
		/// <summary>A busy resource, described by <paramref name="message"/>.</summary>
		public StorageBusyException(string message) : base(message)
		{
		}
	}
}
