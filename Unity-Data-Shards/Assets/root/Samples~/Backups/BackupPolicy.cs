using System;
using Saesentsessis.Persistence.Core;
using UnityEngine;

namespace Saesentsessis.Persistence.Samples.Backups
{
	/// <summary>
	/// What <see cref="BackupSaver"/> keeps of a slot: the previous save, and timed automatic backups.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A backup is due when the newest automatic one is older than <see cref="FirstBackupAfter"/>. When a new
	/// one is made, the newest existing one is kept
	/// only if it is at least <see cref="BackupInterval"/> newer than the one before it; otherwise the new
	/// backup takes its place. At most <see cref="MaxAutoBackups"/> are kept, the oldest going first. With
	/// <see cref="Default"/> (2 hours, 12 hours, 4) a slot ends up with one backup at most 2 hours old and
	/// three spaced 12 hours apart.
	/// </para>
	/// <para>
	/// Backups other than the automatic tag (<c>manual</c>, <c>damaged</c>) are never pruned.
	/// </para>
	/// </remarks>
	[Serializable]
	public struct BackupPolicy
	{
		/// <summary>The tag of automatic backups: <c>backup_auto-&lt;time&gt;</c>.</summary>
		public const string AutoTag = "auto";

		/// <summary>The tag a live save that failed to load is kept under: <c>backup_damaged-&lt;time&gt;</c>.</summary>
		public const string DamagedTag = "damaged";

		/// <summary>The tag <see cref="BackupSaver.BackUpNowAsync"/> uses unless told otherwise.</summary>
		public const string ManualTag = "manual";

		/// <summary>The defaults: <c>old</c> kept, 4 automatic backups, the first after 2 hours, then 12 hours apart.</summary>
		public static BackupPolicy Default => new(true, 4, TimeSpan.FromHours(2), TimeSpan.FromHours(12));

		[Tooltip("Keep the save before the last one as 'old'. Free with FileStorage; a copy elsewhere.")]
		[SerializeField] private bool keepPrevious;

		[Tooltip("Automatic backups kept per slot; 0 turns them off.")]
		[SerializeField, Min(0)] private int maxAutoBackups;

		[Tooltip("A backup is made when the newest is at least this old, in seconds (default: 7200).")]
		[SerializeField, Min(0)] private float firstBackupAfterSeconds;

		[Tooltip("Older backups are kept at least this far apart, in seconds (default: 43200).")]
		[SerializeField, Min(0)] private float backupIntervalSeconds;

		[Tooltip("Keep a live save that failed to load as a 'damaged' backup when a backup replaces it.")]
		[SerializeField] private bool keepDamaged;

		public BackupPolicy(bool keepPrevious, int maxAutoBackups, TimeSpan firstBackupAfter, TimeSpan backupInterval,
			bool keepDamaged = true)
		{
			if (maxAutoBackups < 0)
				throw new ArgumentOutOfRangeException(nameof(maxAutoBackups));

			if (firstBackupAfter < TimeSpan.Zero || backupInterval < TimeSpan.Zero)
				throw new ArgumentOutOfRangeException(nameof(firstBackupAfter), "Intervals can't be negative.");

			this.keepPrevious = keepPrevious;
			this.maxAutoBackups = maxAutoBackups;
			firstBackupAfterSeconds = (float)firstBackupAfter.TotalSeconds;
			backupIntervalSeconds = (float)backupInterval.TotalSeconds;
			this.keepDamaged = keepDamaged;
		}

		public bool KeepPrevious => keepPrevious;

		public int MaxAutoBackups => Math.Max(0, maxAutoBackups);

		public TimeSpan FirstBackupAfter => TimeSpan.FromSeconds(Math.Max(0f, firstBackupAfterSeconds));

		public TimeSpan BackupInterval => TimeSpan.FromSeconds(Math.Max(0f, backupIntervalSeconds));

		public bool KeepDamaged => keepDamaged;

		/// <summary>Whether <paramref name="version"/> is an automatic backup.</summary>
		public static bool IsAutoBackup(string version)
			=> SlotVersionNames.TryParseBackup(version.AsSpan(), out var tag, out _) && tag.SequenceEqual(AutoTag.AsSpan());
	}
}
