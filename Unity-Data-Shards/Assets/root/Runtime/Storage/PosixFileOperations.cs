#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// <see cref="IFileOperations"/> on Android through libc, allocating nothing (see
	/// <see cref="WindowsFileOperations"/> for what <c>System.IO</c> costs per call).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Paths are encoded to UTF-8 into a stack buffer per call; one longer than <see cref="PosixPath.MaxBytes"/> goes
	/// to <see cref="SystemFileOperations"/>. Writes go from the caller's memory to the file with no copy. Only the
	/// calls whose flags and signatures are the same on every Android ABI are used (no <c>stat</c> structs, no
	/// <c>O_DIRECTORY</c>): a length comes from <c>lseek64</c>, a folder test from <c>opendir</c>.
	/// </para>
	/// <para>
	/// <c>open</c> is variadic; passing its mode as a regular argument is what AAPCS64 and the 32-bit ABIs Android
	/// uses expect (unlike Apple's arm64, which is why this isn't used on iOS).
	/// </para>
	/// </remarks>
	internal sealed unsafe class PosixFileOperations : IFileOperations
	{
		private const int ReadOnly = 0x0;
		private const int WriteOnly = 0x1;
		private const int Create = 0x40;
		private const int Truncate = 0x200;
		private const int CloseOnExec = 0x80000;
		private const int SeekEnd = 2;
		private const int AccessExists = 0;

		// rw-rw---- for files, rwxrwx--- for folders: the app's own storage, the umask narrows it further.
		private const int FilePermissions = 0x1B0;
		private const int DirectoryPermissions = 0x1F8;

		// Copies go through a stack buffer of this size.
		private const int CopyBytes = 16 * 1024;

		public static readonly PosixFileOperations Instance = new();

		private static bool IsDirectory(byte* name)
		{
			IntPtr directory = opendir(name);

			if (directory == IntPtr.Zero)
				return false;

			closedir(directory);
			return true;
		}

		private static int OpenOrThrow(byte* name, int flags, string path)
		{
			int file;

			do
				file = open(name, flags, FilePermissions);
			while (file < 0 && Marshal.GetLastWin32Error() == PosixPath.Interrupted);

			return file >= 0 ? file : throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);
		}

		private static void WriteAll(int file, byte* bytes, int count, string path)
		{
			int offset = 0;

			while (offset < count)
			{
				nint written = write(file, bytes + offset, count - offset);

				if (written < 0)
				{
					if (Marshal.GetLastWin32Error() == PosixPath.Interrupted)
						continue;

					throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);
				}

				offset += (int)written;
			}
		}

		private static int ReadSome(int file, byte* bytes, int count, string path)
		{
			while (true)
			{
				nint received = read(file, bytes, count);

				if (received >= 0)
					return (int)received;

				if (Marshal.GetLastWin32Error() != PosixPath.Interrupted)
					throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);
			}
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

		[DllImport("libc", SetLastError = true)]
		private static extern int open(byte* path, int flags, int mode);

		[DllImport("libc", SetLastError = true)]
		private static extern int close(int file);

		[DllImport("libc", SetLastError = true)]
		private static extern nint read(int file, byte* buffer, nint count);

		[DllImport("libc", SetLastError = true)]
		private static extern nint write(int file, byte* buffer, nint count);

		[DllImport("libc", SetLastError = true)]
		private static extern int fsync(int file);

		[DllImport("libc", SetLastError = true)]
		private static extern long lseek64(int file, long offset, int whence);

		[DllImport("libc", SetLastError = true)]
		private static extern int access(byte* path, int mode);

		[DllImport("libc", SetLastError = true)]
		private static extern int rename(byte* source, byte* destination);

		[DllImport("libc", SetLastError = true)]
		private static extern int unlink(byte* path);

		[DllImport("libc", SetLastError = true)]
		private static extern int mkdir(byte* path, int mode);

		[DllImport("libc", SetLastError = true)]
		private static extern IntPtr opendir(byte* path);

		[DllImport("libc", SetLastError = true)]
		private static extern int closedir(IntPtr directory);

		private PosixFileOperations()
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

			int file = open(name, ReadOnly | CloseOnExec, 0);

			if (file < 0)
			{
				int error = Marshal.GetLastWin32Error();
				return error == PosixPath.NoSuchEntry ? -1L : throw PosixPath.ToException(error, path);
			}

			try
			{
				long length = lseek64(file, 0, SeekEnd);
				return length >= 0 ? length : throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);
			}
			finally
			{
				close(file);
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

			int file = OpenOrThrow(name, WriteOnly | Create | Truncate | CloseOnExec, path);

			try
			{
				fixed (byte* bytes = data)
					WriteAll(file, bytes, data.Length, path);

				if (fsync(file) != 0)
					throw PosixPath.ToException(Marshal.GetLastWin32Error(), path);
			}
			finally
			{
				close(file);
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

			int input = OpenOrThrow(from, ReadOnly | CloseOnExec, source);

			try
			{
				int output = OpenOrThrow(to, WriteOnly | Create | Truncate | CloseOnExec, destination);

				try
				{
					byte* buffer = stackalloc byte[CopyBytes];

					while (true)
					{
						int read = ReadSome(input, buffer, CopyBytes, source);

						if (read == 0)
							break;

						WriteAll(output, buffer, read, destination);
					}

					if (fsync(output) != 0)
						throw PosixPath.ToException(Marshal.GetLastWin32Error(), destination);
				}
				finally
				{
					close(output);
				}
			}
			finally
			{
				close(input);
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

			int file = OpenOrThrow(name, ReadOnly | CloseOnExec, path);

			try
			{
				fixed (byte* bytes = destination)
				{
					int offset = 0;

					while (offset < destination.Length)
					{
						int read = ReadSome(file, bytes + offset, destination.Length - offset, path);

						if (read == 0)
							throw new EndOfStreamException(
								$"[FileStorage] '{path}' ended {destination.Length - offset} bytes early.");

						offset += read;
					}
				}
			}
			finally
			{
				close(file);
			}
		}
	}
}
#endif
