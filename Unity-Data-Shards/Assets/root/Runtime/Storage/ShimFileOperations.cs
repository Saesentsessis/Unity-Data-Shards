#if (UNITY_IOS || UNITY_WEBGL) && !UNITY_EDITOR
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// <see cref="IFileOperations"/> on iOS and WebGL through the package's C source plug-in
	/// (<c>Plugins/Native/PersistenceFileIO.c</c>, compiled into the player by Xcode or Emscripten), allocating
	/// nothing (see <see cref="WindowsFileOperations"/> for what <c>System.IO</c> costs per call).
	/// </summary>
	/// <remarks>
	/// <para>
	/// A shim rather than the C library itself: <c>open</c> is variadic, and both Apple's arm64 ABI (variadic
	/// arguments on the stack) and WebAssembly (variadic arguments through a memory pointer, signatures checked
	/// exactly) break a P/Invoke that declares it as a plain function; IL2CPP's own declarations of
	/// <c>"__Internal"</c> imports could also collide with the system headers. The shim's functions return portable
	/// codes, mapped from <c>errno</c> in C since Emscripten numbers it differently.
	/// </para>
	/// <para>
	/// Paths are encoded to UTF-8 into a stack buffer per call; one longer than <see cref="PosixPath.MaxBytes"/> goes
	/// to <see cref="SystemFileOperations"/>. On WebGL the files live in Emscripten's file system, as with
	/// <c>System.IO</c>; <see cref="FileStorage"/> still syncs IndexedDB after every write.
	/// </para>
	/// </remarks>
	internal sealed unsafe class ShimFileOperations : IFileOperations
	{
		// The plug-in's result codes (UDS_* in PersistenceFileIO.c).
		private const int Succeeded = 0;
		private const int NotFound = 1;
		private const int AccessDenied = 2;
		private const int Exists = 3;
		private const int EndOfFile = 4;

		public static readonly ShimFileOperations Instance = new();

		// The exception System.IO throws for the plug-in's code, so callers that catch it behave as before.
		private static void ThrowOnFailure(int code, int error, string path)
		{
			switch (code)
			{
				case Succeeded:
					return;
				case NotFound:
					throw new FileNotFoundException($"[FileStorage] Not found: '{path}'.", path);
				case AccessDenied:
					throw new UnauthorizedAccessException($"[FileStorage] Access denied: '{path}'.");
				case Exists:
					throw new IOException($"[FileStorage] '{path}': the destination exists.");
				case EndOfFile:
					throw new EndOfStreamException($"[FileStorage] '{path}' ended early.");
				default:
					throw new IOException($"[FileStorage] errno {error} on '{path}'.");
			}
		}

		[DllImport("__Internal")]
		private static extern int uds_file_exists(byte* path, int* exists, int* nativeError);

		[DllImport("__Internal")]
		private static extern int uds_directory_exists(byte* path, int* exists, int* nativeError);

		[DllImport("__Internal")]
		private static extern int uds_file_length(byte* path, long* length, int* nativeError);

		[DllImport("__Internal")]
		private static extern int uds_create_directory(byte* path, int* nativeError);

		[DllImport("__Internal")]
		private static extern int uds_write_and_flush(byte* path, byte* data, long length, int* nativeError);

		[DllImport("__Internal")]
		private static extern int uds_copy_and_flush(byte* source, byte* destination, int* nativeError);

		[DllImport("__Internal")]
		private static extern int uds_move(byte* source, byte* destination, int* nativeError);

		[DllImport("__Internal")]
		private static extern int uds_delete(byte* path, int* nativeError);

		[DllImport("__Internal")]
		private static extern int uds_read_exactly(byte* path, byte* destination, long length, int* nativeError);

		private ShimFileOperations()
		{
		}

		public bool FileExists(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
				return SystemFileOperations.Instance.FileExists(path);

			int exists, error;
			ThrowOnFailure(uds_file_exists(name, &exists, &error), error, path);
			return exists != 0;
		}

		public bool DirectoryExists(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
				return SystemFileOperations.Instance.DirectoryExists(path);

			int exists, error;
			ThrowOnFailure(uds_directory_exists(name, &exists, &error), error, path);
			return exists != 0;
		}

		public long FileLength(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
				return SystemFileOperations.Instance.FileLength(path);

			long length;
			int error;
			ThrowOnFailure(uds_file_length(name, &length, &error), error, path);
			return length;
		}

		public void CreateDirectory(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
			{
				SystemFileOperations.Instance.CreateDirectory(path);
				return;
			}

			int error;
			ThrowOnFailure(uds_create_directory(name, &error), error, path);
		}

		public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
			{
				SystemFileOperations.Instance.WriteAndFlush(path, data);
				return;
			}

			int error;

			fixed (byte* bytes = data)
				ThrowOnFailure(uds_write_and_flush(name, bytes, data.Length, &error), error, path);
		}

		public void CopyAndFlush(string source, string destination)
		{
			byte* from = stackalloc byte[PosixPath.MaxBytes];
			byte* to = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(source, from, out _) == false
				|| PosixPath.TryEncode(destination, to, out _) == false)
			{
				SystemFileOperations.Instance.CopyAndFlush(source, destination);
				return;
			}

			int error;
			ThrowOnFailure(uds_copy_and_flush(from, to, &error), error, source);
		}

		/// <summary>Moves a file; throws if <paramref name="destination"/> exists, as <c>File.Move</c> does.</summary>
		public void Move(string source, string destination)
		{
			byte* from = stackalloc byte[PosixPath.MaxBytes];
			byte* to = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(source, from, out _) == false
				|| PosixPath.TryEncode(destination, to, out _) == false)
			{
				SystemFileOperations.Instance.Move(source, destination);
				return;
			}

			int error;
			ThrowOnFailure(uds_move(from, to, &error), error, source);
		}

		/// <summary>Deletes a file; a missing file (or folder) is not an error.</summary>
		public void Delete(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
			{
				SystemFileOperations.Instance.Delete(path);
				return;
			}

			int error;
			ThrowOnFailure(uds_delete(name, &error), error, path);
		}

		public void ReadExactly(string path, Span<byte> destination)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
			{
				SystemFileOperations.Instance.ReadExactly(path, destination);
				return;
			}

			int error;

			fixed (byte* bytes = destination)
				ThrowOnFailure(uds_read_exactly(name, bytes, destination.Length, &error), error, path);
		}
	}
}
#endif
