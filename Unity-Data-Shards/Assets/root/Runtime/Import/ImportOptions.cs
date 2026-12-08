using System.Runtime.InteropServices;

namespace Saesentsessis.Persistence.Import
{
	/// <summary>
	/// Tuning for a <see cref="ShardImportPipeline"/> run.
	/// </summary>
	/// <remarks>
	/// Whether an existing save is overwritten is not an option of the conversion: it is the
	/// <c>overwrite</c> argument of the call that saves
	/// (<see cref="ShardImportPipeline.ImportAsync(SaveManager, string, bool, System.Threading.CancellationToken)"/>).
	/// </remarks>
	[StructLayout(LayoutKind.Sequential)]
	public struct ImportOptions
	{
		/// <summary>
		/// Pre-sizes the resulting store. Zero sizes it from the payload count.
		/// </summary>
		public int CapacityHint { get; set; }
	}
}
