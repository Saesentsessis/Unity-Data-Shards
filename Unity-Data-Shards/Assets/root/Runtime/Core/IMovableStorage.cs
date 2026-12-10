using System.Threading;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
#else
using BoolTask = System.Threading.Tasks.Task<bool>;
#endif

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Optional capability: an <see cref="IStorage"/> that can move and copy values between keys
	/// itself, without the bytes passing through the caller.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Kept versions of a slot (<see cref="IVersionedSaveLayout"/>) are made by moving and copying
	/// keys. Over a storage with this capability a kept previous save costs nothing extra
	/// (<c>FileStorage</c> renames the file its crash-safe write already moves aside); over any other
	/// storage the layouts fall back to reading the value and writing it under the new key
	/// (<see cref="Saesentsessis.Persistence.Storage.StorageKeyOperations"/>), which works everywhere and
	/// costs one read and one write.
	/// </para>
	/// <para>
	/// Values move as stored: a decorator such as <c>TransformStorage</c> moves its inner storage's
	/// bytes without decrypting or decompressing them.
	/// </para>
	/// </remarks>
	public interface IMovableStorage
	{
		/// <summary>
		/// Moves the value of <paramref name="source"/> to <paramref name="destination"/>, replacing
		/// whatever <paramref name="destination"/> held. Returns false, having changed nothing, when
		/// <paramref name="source"/> holds no value.
		/// </summary>
		/// <remarks>A crash part-way leaves the value under one of the two keys, never under neither.</remarks>
		BoolTask MoveAsync(string source, string destination, CancellationToken cancellation = default);

		/// <summary>
		/// Copies the value of <paramref name="source"/> to <paramref name="destination"/>, replacing
		/// whatever <paramref name="destination"/> held. Returns false, having changed nothing, when
		/// <paramref name="source"/> holds no value.
		/// </summary>
		BoolTask CopyAsync(string source, string destination, CancellationToken cancellation = default);

		/// <summary>
		/// Writes <paramref name="data"/> under <paramref name="key"/> like <see cref="IStorage.WriteAsync"/>,
		/// and moves the value <paramref name="key"/> held before to <paramref name="previousKey"/>,
		/// replacing whatever that held. Returns whether there was a previous value to keep; when there
		/// wasn't, <paramref name="previousKey"/> is left as it was.
		/// </summary>
		/// <remarks>
		/// Same lifetime rule for <paramref name="data"/> as <see cref="IStorage.WriteAsync"/>. A crash
		/// part-way leaves <paramref name="key"/> holding the old value or the new one, as a plain write
		/// does.
		/// </remarks>
		BoolTask WriteKeepingPreviousAsync(string key, NativeArray<byte> data, string previousKey, CancellationToken cancellation = default);
	}
}
