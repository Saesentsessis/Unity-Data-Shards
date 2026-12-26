using System;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// The file-system calls <see cref="FileStorage"/> makes for its crash-safe write, the <c>.bak</c>
	/// restore on read, existence checks and deletes. Production code uses <see cref="PlatformFileOperations"/>
	/// (the OS's own calls where an implementation exists, <see cref="SystemFileOperations"/> elsewhere); tests
	/// pass their own to fail each step and check what a crash there leaves behind.
	/// </summary>
	internal interface IFileOperations
	{
		bool FileExists(string path);

		bool DirectoryExists(string path);

		/// <summary>Length in bytes, or -1 when the file doesn't exist.</summary>
		long FileLength(string path);

		void CreateDirectory(string path);

		/// <summary>
		/// Creates or truncates <paramref name="path"/>, writes <paramref name="data"/> and flushes it to the disk.
		/// </summary>
		void WriteAndFlush(string path, ReadOnlySpan<byte> data);

		/// <summary>
		/// Copies <paramref name="source"/> over <paramref name="destination"/> (replacing it) and flushes
		/// the copy to the disk.
		/// </summary>
		void CopyAndFlush(string source, string destination);

		/// <summary>Moves a file; throws if <paramref name="destination"/> exists.</summary>
		void Move(string source, string destination);

		/// <summary>Deletes a file; a missing file is not an error.</summary>
		void Delete(string path);

		/// <summary>
		/// Reads the first <c>destination.Length</c> bytes of <paramref name="path"/> into
		/// <paramref name="destination"/>; throws <see cref="System.IO.EndOfStreamException"/> when the file is
		/// shorter. The synchronous read (<see cref="FileStorage.TryRead"/>); asynchronous reads go through
		/// <c>AsyncReadManager</c>. Test doubles that don't fail reads keep the platform's.
		/// </summary>
		void ReadExactly(string path, Span<byte> destination)
			=> PlatformFileOperations.Instance.ReadExactly(path, destination);
	}
}
