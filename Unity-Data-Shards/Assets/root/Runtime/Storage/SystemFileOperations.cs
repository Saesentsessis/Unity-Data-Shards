using System;
using System.IO;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// The real file system through <see cref="File"/> and <see cref="Directory"/>: the fallback where no native
	/// implementation applies (<see cref="PlatformFileOperations"/>), and for paths too long for one.
	/// </summary>
	internal sealed class SystemFileOperations : IFileOperations
	{
		// Unity's FileStream overrides only the byte[] Read/Write, so the span overloads copy through
		// ArrayPool<byte>.Shared.Rent(length): reused up to the pool's 1 MB bucket, a fresh array of the whole
		// payload on every call above it (measured: 8 MB per 8 MB write, Mono and IL2CPP). Slices of this size stay
		// in the pool, so no call allocates for the payload.
		private const int SliceBytes = 81920;

		public static readonly SystemFileOperations Instance = new();

		/// <summary>
		/// The real read behind <see cref="IFileOperations.ReadExactly"/>: one handle, in slices that keep
		/// FileStream's pooled copy buffer from growing past the pool (see <see cref="SliceBytes"/>).
		/// </summary>
		internal static void ReadFile(string path, Span<byte> destination)
		{
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);

			while (destination.IsEmpty == false)
			{
				int read = stream.Read(destination[..Math.Min(SliceBytes, destination.Length)]);

				if (read == 0)
					throw new EndOfStreamException($"[FileStorage] '{path}' ended {destination.Length} bytes early.");

				destination = destination[read..];
			}
		}

		private SystemFileOperations()
		{
		}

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

			while (data.IsEmpty == false)
			{
				int slice = Math.Min(SliceBytes, data.Length);
				stream.Write(data[..slice]);
				data = data[slice..];
			}

			stream.Flush(flushToDisk: true);
		}

		public void CopyAndFlush(string source, string destination)
		{
			File.Copy(source, destination, overwrite: true);

			// File.Copy leaves the bytes in the OS cache; the flush gives the copy the durability
			// WriteAndFlush gives a write, before a rename makes it a key's live file. Flushing through
			// a second handle flushes the file, not just what that handle wrote.
			using var stream = new FileStream(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.None,
				bufferSize: 1);

			stream.Flush(flushToDisk: true);
		}

		public void Move(string source, string destination) => File.Move(source, destination);

		// File.Delete ignores a missing file; on Mono it throws DirectoryNotFoundException for a missing
		// folder, which FileStorage.DeleteAsync catches.
		public void Delete(string path) => File.Delete(path);

		public void ReadExactly(string path, Span<byte> destination) => ReadFile(path, destination);
	}
}
