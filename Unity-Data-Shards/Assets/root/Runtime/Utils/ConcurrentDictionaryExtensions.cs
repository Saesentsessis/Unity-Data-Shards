using System.Collections.Concurrent;

namespace Saesentsessis.Persistence.Utils
{
	/// <summary>
	/// <see cref="System.Collections.Generic.Dictionary{TKey,TValue}"/>'s <c>Remove</c> calls on a
	/// <see cref="ConcurrentDictionary{TKey,TValue}"/>, so a field declared as either, depending on
	/// <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c>, is used through the same code.
	/// </summary>
	internal static class ConcurrentDictionaryExtensions
	{
		public static bool Remove<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> dictionary, TKey key)
			=> dictionary.TryRemove(key, out _);

		public static bool Remove<TKey, TValue>(this ConcurrentDictionary<TKey, TValue> dictionary, TKey key, out TValue value)
			=> dictionary.TryRemove(key, out value);
	}
}
