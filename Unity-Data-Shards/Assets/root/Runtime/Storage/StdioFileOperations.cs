#if UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX || ((UNITY_STANDALONE_OSX || UNITY_STANDALONE_LINUX) && !UNITY_EDITOR)
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// <see cref="IFileOperations"/> on macOS and Linux (Editors and players) through the C library, allocating
	/// nothing (see <see cref="WindowsFileOperations"/> for what <c>System.IO</c> costs per call).
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Only non-variadic functions.</b> <c>open</c> and <c>fcntl</c> are variadic, and Apple's arm64 ABI passes
	/// variadic arguments on the stack, so a P/Invoke declaring <c>open(path, flags, mode)</c> would hand macOS on
	/// Apple silicon a garbage mode. Files are opened with <c>fopen</c> instead, and the rest uses <c>fread</c>,
	/// <c>fwrite</c>, <c>fflush</c>, <c>fsync(fileno())</c>, <c>fseeko</c>/<c>ftello</c> (64-bit <c>off_t</c> on
	/// both), <c>rename</c>, <c>unlink</c>, <c>mkdir</c>, <c>access</c> and <c>opendir</c>: no struct layouts, no
	/// ABI-dependent flag values.
	/// </para>
	/// <para>
	/// The library is looked up by name at runtime (<c>libSystem</c> on macOS, <c>libc.so.6</c> on Linux, where
	/// <c>libc.so</c> is a linker script <c>dlopen</c> can't load), so no declaration ever meets a C header. Paths
	/// are encoded to UTF-8 into a stack buffer per call; one longer than <see cref="PosixPath.MaxBytes"/> goes to
	/// <see cref="SystemFileOperations"/>. <c>fsync</c> gives the durability <c>FileStream.Flush(true)</c> gives on
	/// Mono; macOS's stronger <c>F_FULLFSYNC</c> isn't used.
	/// </para>
	/// </remarks>
	internal sealed unsafe class StdioFileOperations : IFileOperations
	{
#if UNITY_EDITOR_OSX || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
		private const string Libc = "/usr/lib/libSystem.dylib";
#else
		private const string Libc = "libc.so.6";
#endif

		private const int SeekEnd = 2;
		private const int AccessExists = 0;

		// rwxrwxr-x, narrowed by the umask, as Directory.CreateDirectory does.
		private const int DirectoryPermissions = 0x1FD;

		// Copies go through a stack buffer of this size.
		private const int CopyBytes = 16 * 1024;

		public static readonly StdioFileOperations Instance = new();

		private static bool IsDirectory(byte* name)
		{
			IntPtr directory = opendir(name);

			if (directory == IntPtr.Zero)
				return false;

			closedir(directory);
			return true;
		}

		// "wb" creates or truncates (0666 narrowed by the umask), "rb" reads.
		private static IntPtr Open(byte* name, bool write)
		{
			byte* mode = stackalloc byte[3];
			mode[0] = write ? (byte)'w' : (byte)'r';
			mode[1] = (byte)'b';
			mode[2] = 0;

			return fopen(name, mode);
		}

		private static IntPtr OpenOrThrow(byte* name, bool write, string path)
		{
			IntPtr file = Open(name, write);
			return file != IntPtr.Zero ? file : throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);
		}

		private static void WriteAll(IntPtr file, byte* bytes, int count, string path)
		{
			int offset = 0;

			while (offset < count)
			{
				var written = (int)fwrite(bytes + offset, 1, (nuint)(count - offset), file);

				if (written == 0)
					throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);

				offset += written;
			}
		}

		// The C library's buffer to the OS, then the OS's to the disk.
		private static void Flush(IntPtr file, string path)
		{
			if (fflush(file) != 0 || fsync(fileno(file)) != 0)
				throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);
		}

		// Creates name[..length], its missing parents first. `name` is a writable, null-terminated buffer.
		private static void CreateDirectories(byte* name, int length, string original)
		{
			if (mkdir(name, DirectoryPermissions) == 0)
				return;

			int error = Marshal.GetLastWin32Error();

			if (error == PosixPath.Exists)
				return;

			if (error != PosixPath.NoSuchEntry)
				throw PosixPath.ToException(error, original);

			int separator = PosixPath.LastSeparator(name, length);

			if (separator <= 0)
				throw PosixPath.ToException(error, original);

			name[separator] = 0;
			CreateDirectories(name, separator, original);
			name[separator] = (byte)'/';

			if (mkdir(name, DirectoryPermissions) != 0 && Marshal.GetLastWin32Error() != PosixPath.Exists)
				throw PosixPath.ToException(Marshal.GetLastWin32Error(), original);
		}

		[DllImport(Libc, SetLastError = true)]
		private static extern IntPtr fopen(byte* path, byte* mode);

		[DllImport(Libc, SetLastError = true)]
		private static extern int fclose(IntPtr file);

		[DllImport(Libc, SetLastError = true)]
		private static extern nuint fread(byte* buffer, nuint size, nuint count, IntPtr file);

		[DllImport(Libc, SetLastError = true)]
		private static extern nuint fwrite(byte* buffer, nuint size, nuint count, IntPtr file);

		[DllImport(Libc, SetLastError = true)]
		private static extern int fflush(IntPtr file);

		[DllImport(Libc, SetLastError = true)]
		private static extern int ferror(IntPtr file);

		[DllImport(Libc, SetLastError = true)]
		private static extern int fileno(IntPtr file);

		[DllImport(Libc, SetLastError = true)]
		private static extern int fsync(int file);

		[DllImport(Libc, SetLastError = true)]
		private static extern int fseeko(IntPtr file, long offset, int whence);

		[DllImport(Libc, SetLastError = true)]
		private static extern long ftello(IntPtr file);

		[DllImport(Libc, SetLastError = true)]
		private static extern int access(byte* path, int mode);

		[DllImport(Libc, SetLastError = true)]
		private static extern int rename(byte* source, byte* destination);

		[DllImport(Libc, SetLastError = true)]
		private static extern int unlink(byte* path);

		[DllImport(Libc, SetLastError = true)]
		private static extern int mkdir(byte* path, int mode);

		[DllImport(Libc, SetLastError = true)]
		private static extern IntPtr opendir(byte* path);

		[DllImport(Libc, SetLastError = true)]
		private static extern int closedir(IntPtr directory);

		private StdioFileOperations()
		{
		}

		public bool FileExists(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
				return SystemFileOperations.Instance.FileExists(path);

			return access(name, AccessExists) == 0 && IsDirectory(name) == false;
		}

		public bool DirectoryExists(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
				return SystemFileOperations.Instance.DirectoryExists(path);

			return IsDirectory(name);
		}

		public long FileLength(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
				return SystemFileOperations.Instance.FileLength(path);

			if (IsDirectory(name))
				return -1L;

			IntPtr file = Open(name, false);

			if (file == IntPtr.Zero)
			{
				int error = Marshal.GetLastWin32Error();
				return error == PosixPath.NoSuchEntry ? -1L : throw PosixPath.ToException(error, path);
			}

			try
			{
				if (fseeko(file, 0, SeekEnd) != 0)
					throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);

				long length = ftello(file);
				return length >= 0 ? length : throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);
			}
			finally
			{
				fclose(file);
			}
		}

		/// <summary>Creates the folder and every missing parent, as <c>Directory.CreateDirectory</c> does.</summary>
		public void CreateDirectory(string path)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out int length) == false)
			{
				SystemFileOperations.Instance.CreateDirectory(path);
				return;
			}

			CreateDirectories(name, length, path);
		}

		public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
			{
				SystemFileOperations.Instance.WriteAndFlush(path, data);
				return;
			}

			IntPtr file = OpenOrThrow(name, true, path);

			try
			{
				fixed (byte* bytes = data)
					WriteAll(file, bytes, data.Length, path);

				Flush(file, path);
			}
			finally
			{
				fclose(file);
			}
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

			IntPtr input = OpenOrThrow(from, false, source);

			try
			{
				IntPtr output = OpenOrThrow(to, true, destination);

				try
				{
					byte* buffer = stackalloc byte[CopyBytes];

					while (true)
					{
						var read = (int)fread(buffer, 1, CopyBytes, input);

						if (read > 0)
							WriteAll(output, buffer, read, destination);

						if (read < CopyBytes)
						{
							if (ferror(input) != 0)
								throw PosixPath.ToException(Marshal.GetLastWin32Error(), source);

							break;
						}
					}

					Flush(output, destination);
				}
				finally
				{
					fclose(output);
				}
			}
			finally
			{
				fclose(input);
			}
		}

		/// <summary>
		/// Moves a file; throws if <paramref name="destination"/> exists, as <c>File.Move</c> does (POSIX would
		/// replace it).
		/// </summary>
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

			// FileStorage takes the file's lock first, so nothing creates the destination in between.
			if (access(to, AccessExists) == 0)
				throw new IOException($"[FileStorage] Can't move '{source}': '{destination}' exists.");

			if (rename(from, to) != 0)
				throw PosixPath.ToException(Marshal.GetLastWin32Error(), source);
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

			if (unlink(name) == 0)
				return;

			int error = Marshal.GetLastWin32Error();

			if (error != PosixPath.NoSuchEntry)
				throw PosixPath.ToException(error, path);
		}

		public void ReadExactly(string path, Span<byte> destination)
		{
			byte* name = stackalloc byte[PosixPath.MaxBytes];

			if (PosixPath.TryEncode(path, name, out _) == false)
			{
				SystemFileOperations.Instance.ReadExactly(path, destination);
				return;
			}

			IntPtr file = OpenOrThrow(name, false, path);

			try
			{
				fixed (byte* bytes = destination)
				{
					int offset = 0;

					while (offset < destination.Length)
					{
						var read = (int)fread(bytes + offset, 1, (nuint)(destination.Length - offset), file);

						if (read == 0)
						{
							if (ferror(file) != 0)
								throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);

							throw new EndOfStreamException(
								$"[FileStorage] '{path}' ended {destination.Length - offset} bytes early.");
						}

						offset += read;
					}
				}
			}
			finally
			{
				fclose(file);
			}
		}
	}
}
#endif
