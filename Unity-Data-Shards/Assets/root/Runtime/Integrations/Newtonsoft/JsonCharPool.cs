#if PERSISTENCE_HAS_NEWTONSOFT
using System.Buffers;
using Newtonsoft.Json;

namespace Saesentsessis.Persistence.Serialization.Newtonsoft
{
	/// <summary>
	/// The shared array pool as Newtonsoft takes it. Without one, every JSON writer and reader allocates its own
	/// character buffer, and there is one of each per shard.
	/// </summary>
	internal sealed class JsonCharPool : IArrayPool<char>
	{
		public static readonly JsonCharPool Instance = new();

		public char[] Rent(int minimumLength) => ArrayPool<char>.Shared.Rent(minimumLength);

		public void Return(char[] array)
		{
			if (array != null)
				ArrayPool<char>.Shared.Return(array);
		}
	}
}
#endif
