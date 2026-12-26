using System;
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
using System.Collections.Concurrent;
#endif
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using RecoveredLoadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Samples.Backups.RecoveredLoad>;
using BackupListTask = Cysharp.Threading.Tasks.UniTask<System.Collections.Generic.List<System.DateTime>>;
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using RecoveredLoadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Samples.Backups.RecoveredLoad>;
using BackupListTask = System.Threading.Tasks.Task<System.Collections.Generic.List<System.DateTime>>;
using StringTask = System.Threading.Tasks.Task<string>;
#endif

namespace Saesentsessis.Persistence.Samples.Backups
{
	/// <summary>
	/// Saves through a <see cref="SaveManager"/> and keeps a slot's history:
	/// the previous save as <c>old</c>, timed automatic backups (<see cref="BackupPolicy"/>), manual
	/// backups on request, and a load that falls back to <c>old</c>, or else the newest backup, that still loads.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Built only on <see cref="SaveManager"/>'s public version calls (<c>Saesentsessis.Persistence.Core.IVersionedSaveLayout</c>),
	/// so it is a starting point to copy and change. It doesn't own the manager.
	/// </para>
	/// <para>
	/// Use it for the saves that should leave a history, typically manual and quick saves. Autosaves that
	/// rotate through their own slots already are their own history; save those through the manager.
	/// </para>
	/// <para>
	/// A backup's name holds the time it was made (<see cref="SlotVersionNames.Backup"/>, UTC). With
	/// <see cref="BackupPolicy.KeepPrevious"/> a backup is <c>old</c> renamed, so it holds the save before the
	/// previous one, and the first backup appears on a slot's third save; without it, a backup is the
	/// previous save itself. The times of each slot's automatic backups are listed once per
	/// slot and then kept up to date by this instance; versions changed behind its back are picked up after
	/// <see cref="Forget"/>.
	/// </para>
	/// </remarks>
	public sealed class BackupSaver
	{
		private readonly SaveManager _manager;
		private readonly BackupPolicy _policy;
		private readonly Func<DateTime> _clock;

		// Each slot's automatic backup times, newest first. Saves to different slots may run at once.
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private readonly ConcurrentDictionary<string, List<DateTime>> _autoBackups = new();
#else
		private readonly Dictionary<string, List<DateTime>> _autoBackups = new();
#endif

		/// <param name="manager">The manager to save through. Its layout must keep versions (both shipped layouts do).</param>
		/// <param name="policy">What to keep; <see cref="BackupPolicy.Default"/> for the defaults.</param>
		/// <param name="clock">The current UTC time; <see cref="DateTime.UtcNow"/> when null. Tests pass their own.</param>
		public BackupSaver(SaveManager manager, BackupPolicy policy, Func<DateTime> clock = null)
		{
			_manager = manager ?? throw new ArgumentNullException(nameof(manager));

			if (manager.SupportsVersions == false)
				throw new ArgumentException("[BackupSaver] The manager's layout doesn't keep versions (IVersionedSaveLayout).",
					nameof(manager));

			_policy = policy;
			_clock = clock ?? (() => DateTime.UtcNow);
		}

		public BackupPolicy Policy => _policy;

		/// <summary>
		/// Saves the slot, keeping <c>old</c> and making an automatic backup when one is due. Returns whether
		/// a backup was made.
		/// </summary>
		/// <param name="metadata">
		/// The save's metadata file (see <see cref="SaveOptions.Metadata"/>), for example what a load screen
		/// shows. Kept versions carry theirs, so a backup list can show it too.
		/// </param>
		public async BoolTask SaveAsync(string slot, IReadOnlyList<IDataShard> shards, ReadOnlyMemory<byte> metadata = default,
			CancellationToken cancellation = default)
		{
			var now = Now();

			// No automatic backups: nothing to list or rotate (a storage that can't list still keeps "old").
			var backups = _policy.MaxAutoBackups > 0 ? await AutoBackupsAsync(slot, cancellation) : null;
			var due = backups != null && (backups.Count == 0 || now - backups[0] >= _policy.FirstBackupAfter);
			var backup = due ? SlotVersionNames.Backup(BackupPolicy.AutoTag, now) : null;
			var made = false;

			if (_policy.KeepPrevious)
			{
				// The previous save rotates into the backup, and this save's previous one becomes "old":
				// renames only, over FileStorage. The backup counts from the moment the rename succeeded,
				// whether or not the save after it does.
				if (due && await _manager.RenameVersionAsync(slot, SlotVersionNames.Previous, backup, cancellation))
				{
					made = true;
					await PruneAsync(slot, backups, now, cancellation);
				}

				await _manager.SaveAsync(slot, shards, new SaveOptions(metadata, SlotVersionNames.Previous), cancellation);
			}
			else if (due)
			{
				made = (await _manager.SaveAsync(slot, shards, new SaveOptions(metadata, backup), cancellation)).KeptPrevious;

				if (made)
					await PruneAsync(slot, backups, now, cancellation);
			}
			else
			{
				await _manager.SaveAsync(slot, shards, new SaveOptions(metadata), cancellation);
			}

			return made;
		}

		/// <summary>
		/// Copies the live save to <c>backup_&lt;tag&gt;-&lt;now&gt;</c> without saving. Returns the backup's
		/// name, or null when the slot has no save. Backups with a tag other than <c>auto</c> are never pruned.
		/// </summary>
		public async StringTask BackUpNowAsync(string slot, string tag = BackupPolicy.ManualTag,
			CancellationToken cancellation = default)
		{
			var name = SlotVersionNames.Backup(tag, Now());

			if (await _manager.CopyToVersionAsync(slot, name, cancellation) == false)
				return null;

			if (tag == BackupPolicy.AutoTag)
				Forget(slot);

			return name;
		}

		/// <summary>
		/// Loads the slot; when the live save is damaged (<see cref="LoadStatus.Corrupted"/>), loads the first
		/// version that isn't instead (<c>old</c>, then backups newest first), makes it the live save, and keeps the
		/// damaged one as <c>backup_damaged-&lt;now&gt;</c> when the policy says so. Throws the live save's error when no
		/// version loads either.
		/// </summary>
		/// <remarks>
		/// Only damage the package detects (checksums, missing files, unreadable structure) triggers a restore. Any
		/// other failure is thrown as it is and changes nothing: an exception from your serializer or a migration, a
		/// storage that can't be read, and a save from a newer version of the game, which an older backup must not
		/// replace. <c>old</c> is tried first (it
		/// is the save just before the live one), then the backups, newest first.
		/// </remarks>
		public async RecoveredLoadTask LoadOrRestoreAsync(string slot, CancellationToken cancellation = default)
		{
			LoadResult live = await _manager.TryLoadAsync(slot, cancellation);

			if (live.Status != LoadStatus.Corrupted)
			{
				live.ThrowIfFailed();
				return new RecoveredLoad(live.Shards, null, null);
			}

			var versions = new List<SlotVersionInfo>();
			await _manager.ListVersionsAsync(slot, versions, cancellation);

			// "old" first: it is always the save before the live one. Then the backups, newest first. A
			// backup's name holds when it was made, not when its save was, and the one made by the last save
			// holds an older save than "old", so time alone would rank it first.
			versions.Sort(static (left, right) => left.IsPrevious != right.IsPrevious
				? (left.IsPrevious ? -1 : 1)
				: right.TimestampUtcTicks.CompareTo(left.TimestampUtcTicks));

			foreach (var version in versions)
			{
				LoadResult check = await _manager.TryLoadVersionAsync(slot, version.Name, cancellation);

				if (check.Status == LoadStatus.Corrupted || check.Status == LoadStatus.UnsupportedVersion)
					continue;

				// Loaded only to check it: the restore below makes it the live save, loaded again.
				check.ThrowIfFailed();
				DisposeAll(check.Shards);

				var damaged = _policy.KeepDamaged ? SlotVersionNames.Backup(BackupPolicy.DamagedTag, Now()) : null;
				await _manager.RestoreVersionAsync(slot, version.Name, damaged, cancellation);
				Forget(slot);

				// Loaded again as the live save, so the next incremental save starts from it.
				return new RecoveredLoad(await _manager.LoadAsync(slot, cancellation), version.Name, damaged);
			}

			live.ThrowIfFailed();
			return default;
		}

		/// <summary>Deletes the slot with all its versions.</summary>
		public async TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
		{
			await _manager.DeleteAsync(slot, cancellation);
			Forget(slot);
		}

		/// <summary>Forgets what this instance knows of the slot's backups; the next save lists them again.</summary>
		public void Forget(string slot)
		{
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
			_autoBackups.TryRemove(slot, out _);
#else
			_autoBackups.Remove(slot);
#endif
		}

		/// <summary>
		/// After a new automatic backup at <paramref name="now"/>: the newest existing one stays only when it
		/// is at least <see cref="BackupPolicy.BackupInterval"/> newer than the one before it, then the oldest
		/// go until <see cref="BackupPolicy.MaxAutoBackups"/> are left.
		/// </summary>
		private async TaskType PruneAsync(string slot, List<DateTime> backups, DateTime now, CancellationToken cancellation)
		{
			// A backup made in the same second has the same name: the new one replaced it, so it is no
			// longer a separate backup to keep or delete (deleting it by name would delete the new one).
			backups.Remove(now);

			if (backups.Count >= 2 && backups[0] - backups[1] < _policy.BackupInterval)
				await DeleteBackupAsync(slot, backups, 0, cancellation);

			backups.Insert(0, now);

			while (backups.Count > _policy.MaxAutoBackups)
				await DeleteBackupAsync(slot, backups, backups.Count - 1, cancellation);
		}

		private async TaskType DeleteBackupAsync(string slot, List<DateTime> backups, int index, CancellationToken cancellation)
		{
			var time = backups[index];
			backups.RemoveAt(index);
			await _manager.DeleteVersionAsync(slot, SlotVersionNames.Backup(BackupPolicy.AutoTag, time), cancellation);
		}

		/// <summary>The slot's automatic backup times, newest first: listed once, then kept up to date here.</summary>
		private async BackupListTask AutoBackupsAsync(string slot, CancellationToken cancellation)
		{
			if (_autoBackups.TryGetValue(slot, out var known))
				return known;

			var versions = new List<SlotVersionInfo>();
			await _manager.ListVersionsAsync(slot, versions, cancellation);

			var backups = new List<DateTime>();

			foreach (var version in versions)
				if (BackupPolicy.IsAutoBackup(version.Name))
					backups.Add(version.TimestampUtc);

			backups.Sort(static (left, right) => right.CompareTo(left));
			_autoBackups[slot] = backups;
			return backups;
		}

		private static void DisposeAll(IReadOnlyList<IDataShard> shards)
		{
			foreach (var shard in shards)
				if (shard is IDisposable disposable)
					disposable.Dispose();
		}

		// Whole seconds, as a backup name holds them, so the times kept here name the same versions.
		private DateTime Now()
		{
			var now = _clock();

			if (now.Kind == DateTimeKind.Local)
				now = now.ToUniversalTime();

			return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
		}
	}
}
