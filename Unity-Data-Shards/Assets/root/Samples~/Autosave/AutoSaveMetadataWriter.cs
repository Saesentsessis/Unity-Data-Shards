using System.Buffers;

namespace Saesentsessis.Persistence.Samples.Autosave
{
	/// <summary>
	/// Writes an autosave's metadata file (what a load screen shows: chapter, playtime, a thumbnail) into
	/// <paramref name="destination"/>, in any format. Called on the main thread right before each autosave;
	/// the buffer is reused, so a writer that allocates nothing keeps autosaves allocation-free. Writing
	/// nothing saves without a metadata file.
	/// </summary>
	public delegate void AutoSaveMetadataWriter(AutoSaver saver, IBufferWriter<byte> destination);
}
