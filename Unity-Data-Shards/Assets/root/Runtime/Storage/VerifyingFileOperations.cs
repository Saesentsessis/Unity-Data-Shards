using System;
using System.IO;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// Reads every file back after writing or copying it, and fails the operation when it doesn't hold the same
	/// bytes. <see cref="FileStorage"/> writes to a <c>.tmp</c> first, so the failure comes before the save it would
	/// have replaced is touched. A class: it stands in for the <see cref="IFileOperations"/> it wraps.
	/// </summary>
	/// <remarks>
	/// The bytes are compared, not hashed: the originals are still in memory. The file is read into native memory of
	/// its own size, freed before the operation returns; checking a copy reads the source too, into as much again.
	/// </remarks>
	internal sealed class VerifyingFileOperations : IFileOperations
	{
		private const int BufferAlignment = 16;

		private readonly IFileOperations _files;

		public VerifyingFileOperations(IFileOperations files) => _files = files;

		public bool FileExists(string path) => _files.FileExists(path);

		public bool DirectoryExists(string path) => _files.DirectoryExists(path);

		public long FileLength(string path) => _files.FileLength(path);

		public void CreateDirectory(string path) => _files.CreateDirectory(path);

		public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
		{
			_files.WriteAndFlush(path, data);
			ThrowIfDifferent(path, data);
		}

		public unsafe void CopyAndFlush(string source, string destination)
		{
			_files.CopyAndFlush(source, destination);

			int length = checked((int)_files.FileLength(source));
			void* buffer = UnsafeUtility.Malloc(length, BufferAlignment, Allocator.Persistent);

			try
			{
				var original = new Span<byte>(buffer, length);
				_files.ReadExactly(source, original);
				ThrowIfDifferent(destination, original);
			}
			finally
			{
				UnsafeUtility.Free(buffer, Allocator.Persistent);
			}
		}

		public void Move(string source, string destination) => _files.Move(source, destination);

		public void Delete(string path) => _files.Delete(path);

		public void ReadExactly(string path, Span<byte> destination) => _files.ReadExactly(path, destination);

		private unsafe void ThrowIfDifferent(string path, ReadOnlySpan<byte> expected)
		{
			long length = _files.FileLength(path);

			if (length != expected.Length)
				throw new IOException(
					$"[FileStorage] '{path}' holds {length} bytes after writing {expected.Length}. " +
					"The save it was to replace is kept.");

			void* buffer = UnsafeUtility.Malloc(expected.Length, BufferAlignment, Allocator.Persistent);

			try
			{
				var actual = new Span<byte>(buffer, expected.Length);
				_files.ReadExactly(path, actual);

				if (expected.SequenceEqual(actual) == false)
					throw new IOException(
						$"[FileStorage] '{path}' reads back differently than it was written. " +
						"The save it was to replace is kept.");
			}
			finally
			{
				UnsafeUtility.Free(buffer, Allocator.Persistent);
			}
		}
	}
}
