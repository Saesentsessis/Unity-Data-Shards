using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Saesentsessis.Persistence.Core
{
	[AttributeUsage(AttributeTargets.Class, Inherited = false)]
	public sealed class ShardSchemaAttribute : Attribute
	{
		public int Version { get; }

		public ShardSchemaAttribute(int version)
		{
			Version = version;
		}
	}

	public static class ShardSchemaHelper
	{
		// Concurrent: read from the thread pool during background loads while the
		// main thread may be populating it for a concurrent save.
		private static readonly ConcurrentDictionary<Type, int> Cache = new();

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int GetVersion(Type shardType)
		{
			if (Cache.TryGetValue(shardType, out var version))
				return version;

			return CacheMiss(shardType);
		}

		private static int CacheMiss(Type shardType)
		{
			return Cache.GetOrAdd(shardType, static type =>
			{
				var version = ((ShardSchemaAttribute)Attribute.GetCustomAttribute(type, typeof(ShardSchemaAttribute)))?.Version ?? 0;

				// Never [Conditional]: a version is stored in every save and compared on every load, and a
				// negative one can't be ordered against a missing attribute (0). Thrown here, the first
				// save or load of the type names it; GetOrAdd caches nothing when the factory throws.
				if (version < 0)
					throw new InvalidOperationException(
						$"[ShardSchema({version})] on {type.FullName} is negative. Schema versions start at 0 (no attribute) " +
						"and only go up.");

				return version;
			});
		}
	}
}
