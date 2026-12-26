using System;
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using SaveResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.SaveResult>;
using LoadResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.LoadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using SaveResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.SaveResult>;
using LoadResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.LoadResult>;
#endif

namespace Saesentsessis.Persistence.Samples.Demo
{
	/// <summary>
	/// Everything the demo does with saves: one <see cref="SaveManager"/>, set up in the constructor, and the few
	/// calls a save menu needs. Copy it into a game and change it.
	/// </summary>
	/// <remarks>
	/// One call at a time: a save reads the shards on a background thread, so nothing may change them until it
	/// returns, and <see cref="SaveAsync"/> and <see cref="ListAsync"/> reuse their buffers. The demo disables its
	/// buttons meanwhile.
	/// </remarks>
	public sealed class GameSaves : IDisposable
	{
		private readonly SaveManager _manager;
		private readonly SaveSlotBrowser _browser;
		private readonly List<SaveSlotInfo> _slots = new();
		private readonly byte[] _summary = new byte[SaveSummary.Size];

		// Not in ListAsync: C# 9 async methods can't hold a span.
		private static bool TryReadSummary(in SlotMetadata metadata, out SaveSummary summary)
		{
			summary = default;
			return metadata.Found && SaveSummary.TryRead(metadata.Data.AsReadOnlySpan(), out summary);
		}

		/// <param name="rootDirectory">Where the saves go. Saves made with other settings need another folder.</param>
		/// <param name="multiFile">
		/// A file per shard, of which a save writes the changed ones, instead of one file per save.
		/// </param>
		/// <param name="compress">Deflate every file.</param>
		public GameSaves(string rootDirectory, bool multiFile, bool compress)
		{
			IStorage storage = new FileStorage(rootDirectory);

			if (compress)
				storage = new TransformStorage(storage, new DeflateTransform());

			if (multiFile)
			{
				var layout = new MultiFileSaveLayout(storage);
				_manager = new SaveManager(new UnityJsonSerializer(), layout);
				_browser = new SaveSlotBrowser(storage, layout);
			}
			else
			{
				var layout = new SingleFileSaveLayout(storage);
				_manager = new SaveManager(new UnityJsonSerializer(), layout);
				_browser = new SaveSlotBrowser(storage, layout);
			}
		}

		/// <summary>Saves the game with its summary and keeps the slot's previous save.</summary>
		public SaveResultTask SaveAsync(string slot, GameState state, CancellationToken cancellation = default)
		{
			SaveSummary.Of(state).Write(_summary);
			var options = new SaveOptions(_summary, keepPreviousAs: SlotVersionNames.Previous);
			return _manager.SaveAsync(slot, state.Store, options, cancellation);
		}

		/// <summary>
		/// Loads a save; the result says why when it can't. Pass <c>result.Shards.AsShardStore()</c> to a new
		/// <see cref="GameState"/>.
		/// </summary>
		public LoadResultTask LoadAsync(string slot, CancellationToken cancellation = default)
			=> _manager.TryLoadAsStoreAsync(slot, cancellation);

		/// <summary>
		/// Swaps the slot's save with the one before it, so calling it twice changes nothing. Throws
		/// <see cref="SaveNotFoundException"/> when there is no previous save.
		/// </summary>
		public TaskType RestorePreviousAsync(string slot, CancellationToken cancellation = default)
			=> _manager.RestoreVersionAsync(slot, SlotVersionNames.Previous, SlotVersionNames.Previous, cancellation);

		/// <summary>Deletes a save with its previous one and its summary.</summary>
		public TaskType DeleteAsync(string slot, CancellationToken cancellation = default)
			=> _manager.DeleteAsync(slot, cancellation);

		/// <summary>Fills <paramref name="destination"/> with every save, newest first.</summary>
		public async TaskType ListAsync(List<SaveEntry> destination, CancellationToken cancellation = default)
		{
			destination.Clear();
			_slots.Clear();
			await _browser.PopulateAsync(_slots, cancellation);

			foreach (SaveSlotInfo info in _slots)
			{
				// Slots come from names players typed (SlotName); one that doesn't is shown as it is.
				if (SlotName.TryGetName(info.Slot, out string name) == false)
					name = info.Slot;

				SaveSummary? summary = null;

				if (info.HasMetadata)
				{
					using SlotMetadata metadata
						= await _browser.ReadMetadataAsync(info.Slot, cancellation: cancellation);

					if (TryReadSummary(metadata, out SaveSummary read))
						summary = read;
				}

				destination.Add(new SaveEntry(info.Slot, name, info.ModifiedUtc, summary));
			}

			destination.Sort(static (left, right) => right.ModifiedUtc.CompareTo(left.ModifiedUtc));
		}

		/// <summary>Disposes the manager, which disposes the layout and the storage.</summary>
		public void Dispose() => _manager.Dispose();
	}
}
