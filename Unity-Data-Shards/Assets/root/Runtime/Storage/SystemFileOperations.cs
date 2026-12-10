using System;
using System.IO;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>The real file system, through <see cref="File"/> and <see cref="Directory"/>.</summary>
	internal sealed class SystemFileOperations : IFileOperations
	{
		public static readonly SystemFileOperations Instance = new();

		private SystemFileOperations() { }

		public bool FileExists(string path) => File.Exists(path);

		public bool DirectoryExists(string path) => Directory.Exists(path);

		public long FileLength(string path)
		{
			var info = new FileInfo(path);
			return info.Exists ? info.Length : -1L;
		}

		public void CreateDirectory(string path) => Directory.CreateDirectory(path);

		public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
		{
			// bufferSize: 1 disables FileStream's internal buffer (useless for one big Write). No
			// FileOptions.WriteThrough: the single Flush(flushToDisk: true) gives the same durability
			// without disabling the OS write cache.
			using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1);
			stream.Write(data);
			stream.Flush(flushToDisk: true);
		}

		public void Move(string source, string destination) => File.Move(source, destination);

		// File.Delete ignores a missing file; on Mono it throws DirectoryNotFoundException for a missing
		// folder, which FileStorage.DeleteAsync catches.
		public void Delete(string path) => File.Delete(path);
	}
}
