using System.Collections.Generic;
using Saesentsessis.Persistence.Core;

namespace Saesentsessis.Persistence.Samples.Backups
{
	/// <summary>What <see cref="BackupSaver.LoadOrRestoreAsync"/> loaded, and from where.</summary>
	public readonly struct RecoveredLoad
	{
		/// <summary>The loaded shards, as <see cref="SaveManager.LoadAsync"/> returns them.</summary>
		public readonly IReadOnlyList<IDataShard> Shards;

		/// <summary>The version that was restored, or null when the live save loaded.</summary>
		public readonly string RestoredFrom;

		/// <summary>The version the damaged live save was kept as, or null.</summary>
		public readonly string DamagedKeptAs;

		public RecoveredLoad(IReadOnlyList<IDataShard> shards, string restoredFrom, string damagedKeptAs)
		{
			Shards = shards;
			RestoredFrom = restoredFrom;
			DamagedKeptAs = damagedKeptAs;
		}

		/// <summary>Whether the live save was damaged and a version had to be restored.</summary>
		public bool WasRestored => RestoredFrom != null;
	}
}
