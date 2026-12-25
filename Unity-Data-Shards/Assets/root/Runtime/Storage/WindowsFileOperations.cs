#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// <see cref="IFileOperations"/> on Windows through kernel32, allocating nothing: <c>System.IO</c> allocates on
	/// every call (about 0.9 KB per <c>File.Exists</c> or <c>File.Delete</c> for its path normalization, 3.6 KB per
	/// <c>FileStream</c>; measured on Unity's Mono, 2026-12-12), which made one <c>FileStorage</c> write cost
	/// about 10 KB.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Paths go to the wide-character APIs straight from the string: a .NET string is null-terminated in memory.
	/// Writes go from the caller's memory to the file with no copy. Errors become the exceptions <c>System.IO</c>
	/// throws for them, so <see cref="FileStorage"/> handles them as before; only a failure allocates.
	/// </para>
	/// <para>
	/// A path of <see cref="MaxPath"/> characters or more (which the classic APIs refuse without a <c>\\?\</c>
	/// prefix) goes to <see cref="SystemFileOperations"/>.
	/// </para>
	/// </remarks>
	internal sealed unsafe class WindowsFileOperations : IFileOperations
	{
		private const int MaxPath = 260;

		private const uint GenericRead = 0x80000000;
		private const uint GenericWrite = 0x40000000;
		private const uint FileShareRead = 0x1;
		private const uint CreateAlways = 2;
		private const uint OpenExisting = 3;
		private const uint FileAttributeNormal = 0x80;
		private const uint FileAttributeDirectory = 0x10;
		private const uint InvalidFileAttributes = 0xFFFFFFFF;

		private const int ErrorFileNotFound = 2;
		private const int ErrorPathNotFound = 3;
		private const int ErrorAccessDenied = 5;
		private const int ErrorAlreadyExists = 183;

		// One WriteFile/ReadFile call moves at most this much (the APIs take a 32-bit count).
		private const int MaxTransfer = 1 << 30;

		public static readonly WindowsFileOperations Instance = new();

		private static readonly IntPtr InvalidHandle = new(-1);

		private static uint Attributes(string path)
		{
			fixed (char* name = path)
				return GetFileAttributesW(name);
		}

		private static IntPtr Open(string path, uint access, uint share, uint disposition)
		{
			IntPtr handle;

			fixed (char* name = path)
				handle = CreateFileW(name, access, share, IntPtr.Zero, disposition, FileAttributeNormal, IntPtr.Zero);

			return handle == InvalidHandle ? throw ToException(Marshal.GetLastWin32Error(), path) : handle;
		}

		// Creates path[..length], its missing parents first. `path` is a writable, null-terminated copy.
		private static void CreateDirectories(char* path, int length, string original)
		{
			if (CreateDirectoryW(path, IntPtr.Zero) != 0)
				return;

			int error = Marshal.GetLastWin32Error();

			if (error == ErrorAlreadyExists)
				return;

			if (error != ErrorPathNotFound)
				throw ToException(error, original);

			int separator = LastSeparator(path, length);

			if (separator <= 0)
				throw ToException(error, original);

			path[separator] = '\0';
			CreateDirectories(path, separator, original);
			path[separator] = '\\';

			if (CreateDirectoryW(path, IntPtr.Zero) == 0 && Marshal.GetLastWin32Error() != ErrorAlreadyExists)
				throw ToException(Marshal.GetLastWin32Error(), original);
		}

		private static int LastSeparator(char* path, int length)
		{
			for (int i = length - 1; i >= 0; i--)
				if (path[i] == '\\' || path[i] == '/')
					return i;

			return -1;
		}

		// The exceptions System.IO throws for these errors, so callers that catch them behave as before.
		private static Exception ToException(int error, string path) => error switch
		{
			ErrorFileNotFound => new FileNotFoundException($"[FileStorage] File not found: '{path}'.", path),
			ErrorPathNotFound => new DirectoryNotFoundException($"[FileStorage] Folder not found for '{path}'."),
			ErrorAccessDenied => new UnauthorizedAccessException($"[FileStorage] Access denied: '{path}'."),
			_ => new IOException($"[FileStorage] Windows error {error} on '{path}'.",
				unchecked((int)0x80070000 | error)),
		};

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern uint GetFileAttributesW(char* fileName);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int GetFileAttributesExW(char* fileName, int infoLevel, FileAttributeData* data);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int CreateDirectoryW(char* path, IntPtr securityAttributes);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern IntPtr CreateFileW(char* fileName, uint access, uint share, IntPtr securityAttributes,
			uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int WriteFile(IntPtr file, byte* buffer, uint count, uint* written, IntPtr overlapped);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int ReadFile(IntPtr file, byte* buffer, uint count, uint* read, IntPtr overlapped);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int FlushFileBuffers(IntPtr file);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int CloseHandle(IntPtr handle);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int MoveFileExW(char* existingFileName, char* newFileName, uint flags);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int DeleteFileW(char* fileName);

		[DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
		private static extern int CopyFileW(char* existingFileName, char* newFileName, int failIfExists);

		private WindowsFileOperations()
		{
		}

		public bool FileExists(string path)
		{
			if (path.Length >= MaxPath)
				return SystemFileOperations.Instance.FileExists(path);

			uint attributes = Attributes(path);
			return attributes != InvalidFileAttributes && (attributes & FileAttributeDirectory) == 0;
		}

		public bool DirectoryExists(string path)
		{
			if (path.Length >= MaxPath)
				return SystemFileOperations.Instance.DirectoryExists(path);

			uint attributes = Attributes(path);
			return attributes != InvalidFileAttributes && (attributes & FileAttributeDirectory) != 0;
		}

		public long FileLength(string path)
		{
			if (path.Length >= MaxPath)
				return SystemFileOperations.Instance.FileLength(path);

			FileAttributeData data;
			int succeeded;

			fixed (char* name = path)
				succeeded = GetFileAttributesExW(name, 0, &data);

			if (succeeded == 0)
			{
				int error = Marshal.GetLastWin32Error();
				return error == ErrorFileNotFound || error == ErrorPathNotFound ? -1L : throw ToException(error, path);
			}

			return (data.Attributes & FileAttributeDirectory) != 0 ? -1L : ((long)data.SizeHigh << 32) | data.SizeLow;
		}

		/// <summary>Creates the folder and every missing parent, as <c>Directory.CreateDirectory</c> does.</summary>
		public void CreateDirectory(string path)
		{
			if (path.Length >= MaxPath)
			{
				SystemFileOperations.Instance.CreateDirectory(path);
				return;
			}

			// A null-terminated copy that can be cut at each separator to create the parents first.
			char* buffer = stackalloc char[MaxPath + 1];
			path.AsSpan().CopyTo(new Span<char>(buffer, MaxPath));
			buffer[path.Length] = '\0';
			CreateDirectories(buffer, path.Length, path);
		}

		public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
		{
			if (path.Length >= MaxPath)
			{
				SystemFileOperations.Instance.WriteAndFlush(path, data);
				return;
			}

			IntPtr handle = Open(path, GenericWrite, 0, CreateAlways);

			try
			{
				fixed (byte* bytes = data)
				{
					int offset = 0;

					while (offset < data.Length)
					{
						uint written;
						var count = (uint)Math.Min(MaxTransfer, data.Length - offset);

						if (WriteFile(handle, bytes + offset, count, &written, IntPtr.Zero) == 0)
							throw ToException(Marshal.GetLastWin32Error(), path);

						offset += (int)written;
					}
				}

				if (FlushFileBuffers(handle) == 0)
					throw ToException(Marshal.GetLastWin32Error(), path);
			}
			finally
			{
				CloseHandle(handle);
			}
		}

		public void CopyAndFlush(string source, string destination)
		{
			if (source.Length >= MaxPath || destination.Length >= MaxPath)
			{
				SystemFileOperations.Instance.CopyAndFlush(source, destination);
				return;
			}

			int copied;

			fixed (char* from = source)
			fixed (char* to = destination)
				copied = CopyFileW(from, to, 0);

			if (copied == 0)
				throw ToException(Marshal.GetLastWin32Error(), source);

			// CopyFile leaves the bytes in the OS cache; this gives the copy a write's durability.
			IntPtr handle = Open(destination, GenericWrite, 0, OpenExisting);

			try
			{
				if (FlushFileBuffers(handle) == 0)
					throw ToException(Marshal.GetLastWin32Error(), destination);
			}
			finally
			{
				CloseHandle(handle);
			}
		}

		/// <summary>Moves a file; throws if <paramref name="destination"/> exists, as <c>File.Move</c> does.</summary>
		public void Move(string source, string destination)
		{
			if (source.Length >= MaxPath || destination.Length >= MaxPath)
			{
				SystemFileOperations.Instance.Move(source, destination);
				return;
			}

			int moved;

			fixed (char* from = source)
			fixed (char* to = destination)
				moved = MoveFileExW(from, to, 0);

			if (moved == 0)
				throw ToException(Marshal.GetLastWin32Error(), source);
		}

		/// <summary>Deletes a file; a missing file is not an error, a missing folder throws (as on Mono).</summary>
		public void Delete(string path)
		{
			if (path.Length >= MaxPath)
			{
				SystemFileOperations.Instance.Delete(path);
				return;
			}

			int deleted;

			fixed (char* name = path)
				deleted = DeleteFileW(name);

			if (deleted != 0)
				return;

			int error = Marshal.GetLastWin32Error();

			if (error != ErrorFileNotFound)
				throw ToException(error, path);
		}

		public void ReadExactly(string path, Span<byte> destination)
		{
			if (path.Length >= MaxPath)
			{
				SystemFileOperations.Instance.ReadExactly(path, destination);
				return;
			}

			IntPtr handle = Open(path, GenericRead, FileShareRead, OpenExisting);

			try
			{
				fixed (byte* bytes = destination)
				{
					int offset = 0;

					while (offset < destination.Length)
					{
						uint read;
						var count = (uint)Math.Min(MaxTransfer, destination.Length - offset);

						if (ReadFile(handle, bytes + offset, count, &read, IntPtr.Zero) == 0)
							throw ToException(Marshal.GetLastWin32Error(), path);

						if (read == 0)
							throw new EndOfStreamException(
								$"[FileStorage] '{path}' ended {destination.Length - offset} bytes early.");

						offset += (int)read;
					}
				}
			}
			finally
			{
				CloseHandle(handle);
			}
		}

		/// <summary>
		/// WIN32_FILE_ATTRIBUTE_DATA, 36 B. Each FILETIME is two DWORDs on 4-byte alignment, so the times are pairs of
		/// <c>uint</c>, not <c>ulong</c> (which would move every field after the first by 4 bytes).
		/// </summary>
		[StructLayout(LayoutKind.Sequential)]
		private struct FileAttributeData
		{
			public uint Attributes;       // 4 B
			public uint CreationLow;      // 4 B
			public uint CreationHigh;     // 4 B
			public uint LastAccessLow;    // 4 B
			public uint LastAccessHigh;   // 4 B
			public uint LastWriteLow;     // 4 B
			public uint LastWriteHigh;    // 4 B
			public uint SizeHigh;         // 4 B
			public uint SizeLow;          // 4 B
		}
	}
}
#endif
