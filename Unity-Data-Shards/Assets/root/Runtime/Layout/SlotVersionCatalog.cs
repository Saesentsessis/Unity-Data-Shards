using System;
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
using System.Collections.Concurrent;
#endif
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Utils;
using Unity.Collections;
using UnityEngine.Pool;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using LongTask = Cysharp.Threading.Tasks.UniTask<long>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using LongTask = System.Threading.Tasks.Task<long>;
#endif

namespace Saesentsessis.Persistence.Layout
{
	/// <summary>
	/// Lists a slot's kept versions for both layouts: version keys are <c>slot/&lt;version&gt;</c> in
	/// both, and both put the envelope, with its timestamp, at offset 0 of every version key.
	/// </summary>
	/// <remarks>
	/// A backup's time comes from its name. <c>old</c> has none in its name, so it comes from the
	/// listing's modification time, or, where the storage reports none (Cloud Save), from the save's
	/// header: one read of the version, remembered per slot until a version of that slot changes.
	/// </remarks>
	internal sealed class SlotVersionCatalog
	{
		// The header timestamp of each slot's "old", read once. Listings of different slots can run at
		// once.
#if ENABLE_PERSISTENCE_SAFE_CONCURRENCY
		private readonly ConcurrentDictionary<string, long> _previousTimestamps = new();
#else
		private readonly Dictionary<string, long> _previousTimestamps = new();
#endif

		// Whether the storage can list: 0 not known yet, 1 yes, 2 no. Settled by the first listing.
		private int _canList;

		/// <summary>Records whether the storage could list, when a listing was tried anyway.</summary>
		public void SetCanList(bool canList) => _canList = canList ? 1 : 2;

		/// <summary>
		/// Throws <see cref="NotSupportedException"/> when <paramref name="version"/> is a backup name and the
		/// storage can't list its keys. Backups are found only by listing, so over such a storage they could
		/// never be listed, protected from clean-ups, or deleted with their slot; <c>old</c> has a fixed name
		/// and works anywhere. The answer is settled by one listing per layout.
		/// </summary>
		public async TaskType ThrowIfBackupUnsupportedAsync(IStorage storage, string version, CancellationToken cancellation)
		{
			if (version == null || version == SlotVersionNames.Previous)
				return;

			if (await CanListAsync(storage, cancellation))
				return;

			throw new NotSupportedException(
				$"[SlotVersionCatalog] Backup '{version}' needs a storage that can list its keys, and " +
				$"{storage.GetType().Name} can't here. Only '{SlotVersionNames.Previous}' can be kept over it.");
		}

		/// <summary><see cref="ThrowIfBackupUnsupportedAsync"/> through the storage's synchronous members.</summary>
		public void ThrowIfBackupUnsupported(ISynchronousStorage storage, string version)
		{
			if (version == null || version == SlotVersionNames.Previous || CanList(storage))
				return;

			throw new NotSupportedException(
				$"[SlotVersionCatalog] Backup '{version}' needs a storage that can list its keys, and " +
				$"{storage.GetType().Name} can't here. Only '{SlotVersionNames.Previous}' can be kept over it.");
		}

		private bool CanList(ISynchronousStorage storage)
		{
			if (_canList != 0)
				return _canList == 1;

			var keys = ListPool<StorageKeyInfo>.Get();

			try
			{
				storage.Populate(keys);
				_canList = 1;
			}
			catch (NotSupportedException)
			{
				_canList = 2;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
			}

			return _canList == 1;
		}

		private async BoolTask CanListAsync(IStorage storage, CancellationToken cancellation)
		{
			if (_canList != 0)
				return _canList == 1;

			var keys = ListPool<StorageKeyInfo>.Get();

			try
			{
				await PopulateAsync(storage, keys, cancellation);
				_canList = 1;
			}
			catch (NotSupportedException)
			{
				_canList = 2;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
			}

			return _canList == 1;
		}

		/// <summary>Forgets what was read about <paramref name="slot"/>'s versions; call after changing any of them.</summary>
		public void Forget(string slot) => _previousTimestamps.Remove(slot);

		public void Clear() => _previousTimestamps.Clear();

		public async IntTask ListAsync(IStorage storage, string slot, IList<SlotVersionInfo> destination, CancellationToken cancellation)
		{
			if (destination == null)
				throw new ArgumentNullException(nameof(destination));

			var keys = ListPool<StorageKeyInfo>.Get();

			try
			{
				await PopulateAsync(storage, keys, cancellation);

				var added = 0;

				foreach (var info in keys)
				{
					if (TryMatch(info.Key, slot, out var version, out var ticks) == false)
						continue;

					if (ticks == 0)
						ticks = info.ModifiedUtcTicks > 0
							? info.ModifiedUtcTicks
							: await ReadPreviousTimestampAsync(storage, slot, info.Key, cancellation);

					destination.Add(new SlotVersionInfo(version, ticks, info.Size));
					added++;
				}

				return added;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
			}
		}

		/// <summary>The keys of every kept version of <paramref name="slot"/>, by listing.</summary>
		/// <exception cref="NotSupportedException">The storage can't list.</exception>
		public static async IntTask CollectKeysAsync(IStorage storage, string slot, List<string> destination, CancellationToken cancellation)
		{
			var keys = ListPool<StorageKeyInfo>.Get();

			try
			{
				await PopulateAsync(storage, keys, cancellation);

				var added = 0;

				foreach (var info in keys)
					if (IsVersionKeyOf(info.Key, slot))
					{
						destination.Add(info.Key);
						added++;
					}

				return added;
			}
			finally
			{
				ListPool<StorageKeyInfo>.Release(keys);
			}
		}

		/// <summary>
		/// Whether <paramref name="key"/> is <c>slot/&lt;segment&gt;</c> for exactly this slot, with a
		/// segment of a version's shape in any letter case: what a slot's delete removes.
		/// </summary>
		public static bool IsVersionKeyOf(string key, string slot)
			=> key != null
				&& SlotVersionNames.TryGetVersionKey(key.AsSpan(), out var owner, out _)
				&& owner.SequenceEqual(slot.AsSpan());

		/// <summary>
		/// The timestamp in a version key's header, or 0 when the key is missing or doesn't start with an
		/// envelope header.
		/// </summary>
		public static async LongTask ReadHeaderTimestampAsync(IStorage storage, string key, CancellationToken cancellation)
		{
			var read = await storage.TryReadAsync(key, Allocator.Persistent, cancellation);

			if (read.Found == false)
				return 0;

			try
			{
				return ReadTimestamp(read.Data);
			}
			finally
			{
				read.Dispose();
			}
		}

		private async LongTask ReadPreviousTimestampAsync(IStorage storage, string slot, string key, CancellationToken cancellation)
		{
			if (_previousTimestamps.TryGetValue(slot, out var cached))
				return cached;

			var ticks = await ReadHeaderTimestampAsync(storage, key, cancellation);
			_previousTimestamps[slot] = ticks;
			return ticks;
		}

		private static async IntTask PopulateAsync(IStorage storage, List<StorageKeyInfo> keys, CancellationToken cancellation)
		{
			if ((storage is IListableStorage listable) == false)
				throw new NotSupportedException(
					$"[SlotVersionCatalog] {storage.GetType().Name} can't list its keys, so a slot's versions can't be " +
					"listed or deleted with it. Use a storage that implements IListableStorage.");

			return await listable.PopulateAsync(keys, cancellation);
		}

		/// <summary>
		/// Whether <paramref name="key"/> is a valid version of exactly <paramref name="slot"/>. A backup's
		/// time comes back in <paramref name="backupTicks"/>; 0 for <c>old</c>.
		/// </summary>
		private static bool TryMatch(string key, string slot, out string version, out long backupTicks)
		{
			version = null;
			backupTicks = 0;

			if (key == null
				|| SlotVersionNames.TryGetVersionKey(key.AsSpan(), out var owner, out var name) == false
				|| owner.SequenceEqual(slot.AsSpan()) == false
				|| SlotVersionNames.IsValid(name) == false)
				return false;

			if (SlotVersionNames.TryParseBackup(name, out _, out var timestamp))
				backupTicks = timestamp.Ticks;

			version = name.ToString();
			return true;
		}

		private static long ReadTimestamp(NativeArray<byte> data)
		{
			var span = data.AsReadOnlySpan();

			if (span.Length < SaveEnvelopeHeader.V4HeaderSize)
				return 0;

			span.ParseEnvelopeHeader(out var header);

			return header.Magic == SaveEnvelopeHeader.ExpectedMagic && UtcTicks.IsValid(header.TimestampUtc)
				? header.TimestampUtc
				: 0;
		}
	}
}
