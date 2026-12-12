using System.Threading;
#if PERSISTENCE_HAS_UNITASK
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
#else
using IntTask = System.Threading.Tasks.Task<int>;
#endif

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Optional capability of an <see cref="IStorage"/>: deleting the files its interrupted operations left
	/// behind, which belong to no key.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <c>FileStorage</c> writes a key through a <c>.tmp</c> file and replaces the previous file through a
	/// <c>.bak</c>. A crash while the <c>.tmp</c> is written leaves it beside the untouched save, and a crash
	/// just after the replacement leaves the old <c>.bak</c> beside the new file. Neither is ever read or
	/// listed, and the next write or delete of the same key removes them, but a key that is never written
	/// again (a dated backup, a shard that left the game) keeps them for good.
	/// </para>
	/// <para>
	/// An implementation must skip a file that an operation in flight is using, so it is safe to call while
	/// other operations run, as far as the storage's own locks allow (<c>FileStorage</c>: under
	/// <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c>, and always in the Editor).
	/// </para>
	/// </remarks>
	public interface ICleanableStorage
	{
		/// <summary>Deletes the files interrupted operations left behind; returns how many it deleted.</summary>
		IntTask DeleteLeftoversAsync(CancellationToken cancellation = default);
	}
}
