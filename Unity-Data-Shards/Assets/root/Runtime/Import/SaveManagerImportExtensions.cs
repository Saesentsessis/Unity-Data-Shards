using System;
using System.Threading;
#if PERSISTENCE_HAS_UNITASK
using ImportResultTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Import.ImportResult>;
#else
using ImportResultTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Import.ImportResult>;
#endif

namespace Saesentsessis.Persistence.Import
{
	public static class SaveManagerImportExtensions
	{
		/// <summary>
		/// Runs <paramref name="pipeline"/> and commits the produced shards to
		/// <paramref name="slot"/>. The same call as
		/// <see cref="ShardImportPipeline.ImportAsync(SaveManager, string, bool, CancellationToken)"/>,
		/// written from the manager's side.
		/// </summary>
		/// <param name="manager">The manager that owns the slot.</param>
		/// <param name="pipeline">The conversion to run.</param>
		/// <param name="slot">Slot to commit to.</param>
		/// <param name="overwrite">
		/// When false (the default) an existing save in the slot makes the call a no-op returning
		/// <see cref="ImportStatus.SkippedExistingSave"/>. Pass true to re-import over it.
		/// </param>
		/// <param name="cancellation">Cancels the conversion or the save.</param>
		public static ImportResultTask ImportAsync(this SaveManager manager, ShardImportPipeline pipeline, string slot,
			bool overwrite = false, CancellationToken cancellation = default)
		{
			if (pipeline == null)
				throw new ArgumentNullException(nameof(pipeline));

			return pipeline.ImportAsync(manager, slot, overwrite, cancellation);
		}
	}
}
