using Saesentsessis.Persistence.Core;

namespace Saesentsessis.Persistence
{
	/// <summary>How <see cref="SaveManager.TryLoadAsync"/> ended.</summary>
	public enum LoadStatus : byte
	{
		/// <summary>The slot, or the version asked for, holds no save: a first launch, say.</summary>
		NotFound = 0,

		/// <summary>The save was read, migrated where needed, and its shards are in the result.</summary>
		Loaded,

		/// <summary>
		/// The save is damaged: a <see cref="SaveCorruptedException"/> of any reason but
		/// <see cref="SaveCorruptedExceptionReason.UnsupportedVersion"/>. An encrypted save read with the wrong key
		/// looks the same.
		/// </summary>
		Corrupted,

		/// <summary>
		/// The save is in a format this build doesn't read, or a shard in it is newer than its class's
		/// <see cref="ShardSchemaAttribute"/>: it usually comes from a newer version of the game. It isn't damaged,
		/// so don't overwrite it.
		/// </summary>
		UnsupportedVersion,

		/// <summary>
		/// The storage couldn't be read (a file in use, no connection to a cloud service). This says nothing about
		/// the save; a later try may work.
		/// </summary>
		StorageFailed,

		/// <summary>
		/// The save passed its checks, but its shards couldn't be built: a stored type this build doesn't have, or
		/// an exception from the serializer or a migration.
		/// </summary>
		DeserializationFailed,
	}
}
