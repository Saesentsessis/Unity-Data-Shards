using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Unity.Collections;
using UnityEngine;

namespace Saesentsessis.Persistence
{
	/// <summary>
	/// Finds forgotten <c>MarkDirty()</c> calls: shards an incremental save skipped as clean although their data
	/// changed since they were last saved or loaded. Editor only, with <c>ENABLE_PERSISTENCE_INTEGRITY_CHECKS</c>.
	/// </summary>
	/// <remarks>
	/// Remembers a hash of each shard's serialized bytes, so every load and every incremental save also serializes the
	/// shards it otherwise wouldn't. Runs on the thread the pipeline serializes on; saves of different slots may run
	/// it at once. Never fails the save or load it checks.
	/// </remarks>
	internal sealed class DirtyCheck
	{
		private const int ScratchCapacity = 4 * 1024;
		private const int MaxNamedShards = 5;

		// Cached: a lambda passed to ConditionalWeakTable.GetValue would be a new delegate per call.
		private static readonly ConditionalWeakTable<IDataShard, DataHash>.CreateValueCallback CreateHash
			= static _ => new DataHash();

		public static bool IsEnabled
		{
			get
			{
#if UNITY_EDITOR && ENABLE_PERSISTENCE_INTEGRITY_CHECKS
				return true;
#else
				return false;
#endif
			}
		}

		// Keyed weakly by the shard object, not its id: the hash belongs to the moment this object's flag was cleared.
		private readonly ConditionalWeakTable<IDataShard, DataHash> _hashes = new();

		private DirtyCheck()
		{
		}

		/// <summary>
		/// Null where nothing is checked: outside the Editor, without integrity checks, and for a layout that writes
		/// every shard anyway, where a wrong flag loses nothing.
		/// </summary>
		public static DirtyCheck CreateFor(IIncrementalSaveLayout layout, bool requiresFullSnapshot)
			=> IsEnabled && layout != null && requiresFullSnapshot == false ? new DirtyCheck() : null;

		/// <summary>Remembers what the shards of a load hold, before the game can change them.</summary>
		public void OnLoaded(ISerializer serializer, IDataShard[] shards)
		{
			using var scratch = new NativeListBufferWriter(ScratchCapacity, Allocator.Persistent);

			foreach (IDataShard shard in shards)
				if (TryHash(serializer, shard, scratch, out ulong hash))
					Remember(shard, hash);
		}

		/// <summary>
		/// Remembers the shards a save wrote (<paramref name="written"/>, <paramref name="ranges"/>) and warns about
		/// the skipped ones that changed.
		/// </summary>
		public void OnSerialized(string slot, ISerializer serializer, IReadOnlyList<IDataShard> shards,
			NativeBitArray snapshot, ReadOnlySpan<byte> written, ReadOnlySpan<ShardBlobRange> ranges)
		{
			if (snapshot.IsCreated == false)
				return;

			using var scratch = new NativeListBufferWriter(ScratchCapacity, Allocator.Persistent);
			StringBuilder names = null;
			var changed = 0;
			var blob = 0;

			for (var i = 0; i < snapshot.Length; i++)
			{
				IDataShard shard = shards[i];

				if (snapshot.IsSet(i))
				{
					ShardBlobRange range = ranges[blob++];
					Remember(shard, EnvelopeCodec.Hash(written.Slice(range.Offset, range.Length)));
					continue;
				}

				if (TryHash(serializer, shard, scratch, out ulong hash) == false)
					continue;

				bool isKnown = _hashes.TryGetValue(shard, out DataHash last);

				if (isKnown && last.Value == hash)
					continue;

				// Remembered either way: one warning per change, not one per save.
				Remember(shard, hash);

				if (isKnown == false)
					continue;

				if (changed++ < MaxNamedShards)
					(names ??= new StringBuilder()).Append(names.Length == 0 ? "" : ", ")
						.Append(shard.GetType().Name).Append(' ').Append(shard.Identifier.ToString());
			}

			if (changed > 0)
				Warn(slot, changed, names);
		}

		private static void Warn(string slot, int changed, StringBuilder names)
		{
			if (changed > MaxNamedShards)
				names.Append(" and ").Append(changed - MaxNamedShards).Append(" more");

			Debug.LogWarning($"[SaveManager] Slot '{slot}': {changed} shard(s) changed while IsDirty stayed false, " +
				$"so this save left the change out: {names}. Set the dirty flag with every change (MarkDirty() in the " +
				"examples). A shard whose serialized form changes by itself, like a time written in " +
				"OnBeforeSerialize, is reported too. Editor-only check, part of Integrity Checks.");
		}

		// A serializer may refuse what it never had to write (a load only reads): that is the next save's error to
		// report, not this check's.
		private static bool TryHash(ISerializer serializer, IDataShard shard, NativeListBufferWriter scratch,
			out ulong hash)
		{
			scratch.Clear();

			try
			{
				serializer.Serialize(shard, shard.GetType(), scratch);
			}
			catch (Exception)
			{
				hash = 0;
				return false;
			}

			hash = EnvelopeCodec.Hash(scratch.AsArray().AsReadOnlySpan());
			return true;
		}

		private void Remember(IDataShard shard, ulong hash) => _hashes.GetValue(shard, CreateHash).Value = hash;

		/// <summary>A class: the weak table's value.</summary>
		private sealed class DataHash
		{
			public ulong Value;
		}
	}
}
