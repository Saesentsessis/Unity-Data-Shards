using System;
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
using UnityEngine;
using UnityEngine.Pool;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// The older autosaves of one slot, kept as its versions <c>backup_&lt;tag&gt;-&lt;time&gt;</c>: names the next
	/// one and deletes the oldest past the limit. A class: one lives as long as its <see cref="AutoSaveSession"/>,
	/// and async methods change it.
	/// </summary>
	internal sealed class AutoSaveVersionRing
	{
		private static bool TryParse(string name, string tag, out DateTime timeUtc)
			=> SlotVersionNames.TryParseBackup(name.AsSpan(), out ReadOnlySpan<char> parsed, out timeUtc)
				&& parsed.SequenceEqual(tag.AsSpan());

		private readonly SaveManager _manager;
		private readonly string _slot;
		private readonly string _tag;
		private readonly int _limit;

		// Oldest first: names of one tag sort by their time. Filled by the listing.
		private readonly List<string> _names = new();

		// The time in the newest name.
		private DateTime _newestUtc;
		private bool _isListed;

		/// <param name="limit">Versions kept beside the live save; 0 keeps none.</param>
		public AutoSaveVersionRing(SaveManager manager, string slot, string tag, int limit)
		{
			_manager = manager;
			_slot = slot;
			_tag = tag;
			_limit = limit;
		}

		/// <summary>Whether there is nothing to delete, as far as it is known without listing the slot.</summary>
		public bool IsWithinLimit => _limit == 0 || (_isListed && _names.Count <= _limit);

		/// <summary>
		/// The name to keep the save under that the next autosave replaces; null when none are kept. Always later
		/// than the newest one: names hold whole seconds, and two autosaves within one would share a name.
		/// </summary>
		/// <remarks>
		/// Before the listing, which an immediate save can't wait for, only this ring's own names are known. A saver
		/// made again for the slot whose first autosave is an immediate one, in the very second the last version is
		/// named by, replaces that version. The live save is never affected.
		/// </remarks>
		public string NextName(DateTime nowUtc, out DateTime timeUtc)
		{
			timeUtc = new DateTime(nowUtc.Ticks - nowUtc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

			if (_limit == 0)
				return null;

			if (timeUtc <= _newestUtc)
				timeUtc = _newestUtc.AddSeconds(1);

			return SlotVersionNames.Backup(_tag, timeUtc);
		}

		/// <summary>Records that a save was kept as <paramref name="name"/> (<see cref="NextName"/>).</summary>
		public void Add(string name, DateTime timeUtc)
		{
			_newestUtc = timeUtc;

			// Before the listing an immediate save may have kept one already: the listing finds it.
			if (_isListed)
				_names.Add(name);
		}

		/// <summary>Lists the slot's autosave versions once, so those of an earlier session count too.</summary>
		public async TaskType EnsureListedAsync(CancellationToken cancellation)
		{
			if (_isListed || _limit == 0)
				return;

			List<SlotVersionInfo> versions = ListPool<SlotVersionInfo>.Get();

			try
			{
				await _manager.ListVersionsAsync(_slot, versions, cancellation);
				AddListed(versions);
			}
			finally
			{
				ListPool<SlotVersionInfo>.Release(versions);
			}
		}

		/// <summary>Lists the slot's versions if they aren't yet, and deletes those past the limit. Never throws.</summary>
		public async TaskType CleanUpAsync()
		{
			try
			{
				await EnsureListedAsync(CancellationToken.None);
			}
			catch (Exception exception)
			{
				Debug.LogWarning(
					$"[AutoSaver] Listing the old autosaves of '{_slot}' failed; it is tried again with the next " +
					$"autosave. {exception.GetType().Name}: {exception.Message}");
				return;
			}

			await PruneAsync();
		}

		/// <summary>
		/// Deletes the oldest versions past the limit. After the save, so it never fails one: a delete that fails is
		/// logged and tried again after the next autosave.
		/// </summary>
		public async TaskType PruneAsync()
		{
			try
			{
				while (_names.Count > _limit)
				{
					await _manager.DeleteVersionAsync(_slot, _names[0]);
					_names.RemoveAt(0);
				}
			}
			catch (Exception exception)
			{
				Debug.LogWarning(
					$"[AutoSaver] Deleting an old autosave of '{_slot}' failed; it is tried again after the next " +
					$"autosave. {exception.GetType().Name}: {exception.Message}");
			}
		}

		private void AddListed(List<SlotVersionInfo> versions)
		{
			foreach (SlotVersionInfo version in versions)
			{
				if (TryParse(version.Name, _tag, out DateTime timeUtc) == false)
					continue;

				_names.Add(version.Name);

				if (timeUtc > _newestUtc)
					_newestUtc = timeUtc;
			}

			_names.Sort(StringComparer.Ordinal);
			_isListed = true;
		}
	}
}
