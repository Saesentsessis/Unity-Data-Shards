using System;
using System.Collections.Generic;
using System.Threading;
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using UnityEngine;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using SaveResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.SaveResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using SaveResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.SaveResult>;
#endif

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// The managed half of a saver, beside its <see cref="AutoSaverState"/>: runs its autosaves one at a time and
	/// raises its events. A class: it holds references and delegates, and async methods change it.
	/// </summary>
	/// <remarks>
	/// Two ways to save. The async one frees the main thread. The immediate one is done before it returns, for the
	/// moments after which Unity runs no further frame (a pause, a quit), where an async save would stall.
	/// </remarks>
	internal sealed class AutoSaveSession
	{
		private const int InitialMetadataCapacity = 1024;

		private static void Raise<T>(Action<T> handlers, in T args)
		{
			if (handlers == null)
				return;

			try
			{
				handlers(args);
			}
			catch (Exception exception)
			{
				// The save is done or has failed already: a broken handler changes neither.
				Debug.LogException(exception);
			}
		}

		public readonly string Slot;

		private readonly SaveManager _manager;
		private readonly IReadOnlyList<IDataShard> _shards;
		private readonly AutoSaveMetadataWriter _metadataWriter;
		private readonly AutoSaveVersionRing _versions;

		public Action<AutoSaveCompleted> Completed;
		public Action<AutoSaveFailed> Failed;

		private AutoSaver _saver;

		// Reused by every autosave; created by the first one that has a writer.
		private PooledArrayBufferWriter _metadata;

		// The saver is gone, and its state with it: an autosave still running finishes without either.
		private bool _isDetached;

		public AutoSaveSession(SaveManager manager, IReadOnlyList<IDataShard> shards, in AutoSaveSettings settings,
			AutoSaveMetadataWriter metadataWriter)
		{
			Slot = settings.Slot;
			_manager = manager;
			_shards = shards;
			_metadataWriter = metadataWriter;
			_versions = new AutoSaveVersionRing(manager, Slot, settings.Tag, settings.MaxAutosaves - 1);
		}

		private bool IsBusy => _isDetached == false && State.IsBusy;

		private ref AutoSaverState State => ref AutoSaveRuntime.StateOf(_saver);

		public void Attach(in AutoSaver saver) => _saver = saver;

		/// <summary>
		/// Lets go of the saver, before its state is removed. An autosave in progress finishes, raises nothing, and
		/// releases the metadata buffer it still reads.
		/// </summary>
		public void Detach()
		{
			bool isSaving = _isDetached == false && State.IsSaving;
			_isDetached = true;
			Completed = null;
			Failed = null;

			if (isSaving == false)
				ReleaseMetadata();
		}

		/// <summary>Autosaves now, or after the autosave in progress together with whatever else fires meanwhile.</summary>
		public void Request(AutoSaveTriggers triggers)
		{
			ref AutoSaverState state = ref State;

			if (state.IsBusy)
				state.Queued |= triggers;
			else
				RunTriggered(triggers);
		}

		/// <summary>Autosaves before returning.</summary>
		/// <returns>
		/// False when it can't: the manager has no immediate save here, or something else is saving. Nothing changed
		/// then, and <see cref="Request"/> does it instead.
		/// </returns>
		public bool TryRunImmediately(AutoSaveTriggers trigger)
		{
			if (_manager.SupportsImmediateSave == false || IsBusy)
				return false;

			SaveResult result;
			string keptAs;
			BeginSave();

			try
			{
				SaveOptions options = NextOptions(out DateTime versionTimeUtc);

				if (_manager.TrySaveImmediately(Slot, _shards, options, out result) == false)
				{
					EndSave();
					return false;
				}

				keptAs = RecordKept(result, options.KeepPreviousAs, versionTimeUtc);
			}
			catch (Exception exception)
			{
				Fail(trigger, exception);
				return true;
			}

			// Versions past the limit go with the next clean-up or async autosave: deleting has no immediate form.
			Complete(trigger, result, keptAs);
			return true;
		}

		/// <summary>
		/// Deletes the autosaves past the limit that immediate autosaves left behind, also those of earlier sessions:
		/// a mobile game that is only ever paused and then ended by the OS has no async autosave that would do it.
		/// </summary>
		public async void CleanUp()
		{
			// An async autosave deletes them itself, and a manager without immediate ones makes no others.
			if (IsBusy || _manager.SupportsImmediateSave == false || _versions.IsWithinLimit)
				return;

			State.Flags |= AutoSaverFlags.CleaningUp;
			await _versions.CleanUpAsync();

			if (_isDetached)
				return;

			State.Flags &= ~AutoSaverFlags.CleaningUp;
			StartQueued();
		}

		/// <summary>Autosaves after the one in progress, if any, and throws a failure besides raising it.</summary>
		public async SaveResultTask SaveAsync(AutoSaveTriggers trigger, CancellationToken cancellation)
		{
			await WaitUntilIdleAsync(cancellation);
			return await RunAsync(trigger, cancellation);
		}

		private async TaskType WaitUntilIdleAsync(CancellationToken cancellation)
		{
			// A frame at a time: explicit saves are rare, and rarely meet an autosave.
			while (IsBusy)
			{
				cancellation.ThrowIfCancellationRequested();
				await PersistenceTask.Yield();
			}

			if (_isDetached)
				throw new ObjectDisposedException(nameof(AutoSaver), "[AutoSaver] This saver was disposed before it could save.");
		}

		// async void: nobody waits for a triggered autosave, and nothing escapes it.
		private async void RunTriggered(AutoSaveTriggers triggers)
		{
			try
			{
				await RunAsync(triggers, CancellationToken.None);
			}
			catch (Exception)
			{
				// Raised through Failed; the next trigger tries again.
			}
		}

		private async SaveResultTask RunAsync(AutoSaveTriggers triggers, CancellationToken cancellation)
		{
			SaveResult result;
			string keptAs;
			BeginSave();

			try
			{
				await _versions.EnsureListedAsync(cancellation);

				SaveOptions options = NextOptions(out DateTime versionTimeUtc);
				result = await _manager.SaveAsync(Slot, _shards, options, cancellation);
				keptAs = RecordKept(result, options.KeepPreviousAs, versionTimeUtc);
				await _versions.PruneAsync();
			}
			catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
			{
				// Asked for, so not a failure.
				EndSave();
				StartQueued();
				throw;
			}
			catch (Exception exception)
			{
				Fail(triggers, exception);
				throw;
			}

			Complete(triggers, result, keptAs);
			return result;
		}

		private void BeginSave() => State.Flags |= AutoSaverFlags.Saving;

		private void EndSave()
		{
			if (_isDetached)
				ReleaseMetadata();
			else
				State.Flags &= ~AutoSaverFlags.Saving;
		}

		private void Complete(AutoSaveTriggers triggers, in SaveResult result, string keptAs)
		{
			EndSave();

			// The interval counts from the last autosave, whatever made it. A timed one restarted its timer when due.
			if (_isDetached == false && triggers != AutoSaveTriggers.Interval)
				State.Elapsed = TimeSpan.Zero;

			Raise(Completed, new AutoSaveCompleted(_saver, triggers, result, keptAs));
			StartQueued();
		}

		private void Fail(AutoSaveTriggers triggers, Exception exception)
		{
			EndSave();
			Raise(Failed, new AutoSaveFailed(_saver, triggers, exception));
			StartQueued();
		}

		// After the event, whose handler may have disposed the saver or started a save (which ends here again).
		private void StartQueued()
		{
			if (_isDetached || State.IsBusy)
				return;

			ref AutoSaverState state = ref State;
			AutoSaveTriggers queued = state.Queued & state.Free;
			state.Queued = AutoSaveTriggers.None;

			if (queued != AutoSaveTriggers.None)
				RunTriggered(queued);
		}

		private SaveOptions NextOptions(out DateTime versionTimeUtc)
			=> new(WriteMetadata(), _versions.NextName(AutoSaveRuntime.UtcNow(), out versionTimeUtc));

		private string RecordKept(in SaveResult result, string name, DateTime timeUtc)
		{
			if (result.KeptPrevious == false)
				return null;

			_versions.Add(name, timeUtc);
			return name;
		}

		private ReadOnlyMemory<byte> WriteMetadata()
		{
			if (_metadataWriter == null)
				return default;

			_metadata ??= new PooledArrayBufferWriter(InitialMetadataCapacity);
			_metadata.Clear();
			_metadataWriter(_saver, _metadata);
			return _metadata.WrittenMemory;
		}

		private void ReleaseMetadata()
		{
			_metadata?.Dispose();
			_metadata = null;
		}
	}
}
