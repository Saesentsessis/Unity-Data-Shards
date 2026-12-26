using System;
using System.IO;
using System.Text;

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// What the POSIX <see cref="IFileOperations"/> share: a path as null-terminated UTF-8 in a caller's stack buffer,
	/// and <c>errno</c> as the exception <c>System.IO</c> throws for it.
	/// </summary>
	/// <remarks>
	/// The <c>errno</c> values are Linux's, which Android, macOS and iOS share for these four. Emscripten numbers them
	/// differently, so its implementation maps them in C (<c>PersistenceFileIO.c</c>) and doesn't use these.
	/// </remarks>
	internal static unsafe class PosixPath
	{
		/// <summary>Size of a path buffer, terminator included.</summary>
		public const int MaxBytes = 1024;

		public const int NoSuchEntry = 2;
		public const int Interrupted = 4;
		public const int PermissionDenied = 13;
		public const int Exists = 17;

		/// <summary>
		/// <paramref name="path"/> as UTF-8 into <paramref name="destination"/> (<see cref="MaxBytes"/> long) with a
		/// terminator; false when it might not fit, so the caller falls back to <c>System.IO</c>.
		/// </summary>
		public static bool TryEncode(string path, byte* destination, out int length)
		{
			length = 0;

			// At most 3 bytes per UTF-16 unit, plus the terminator.
			if (path.Length * 3 + 1 > MaxBytes)
				return false;

			length = Encoding.UTF8.GetBytes(path.AsSpan(), new Span<byte>(destination, MaxBytes - 1));
			destination[length] = 0;
			return true;
		}

		/// <summary>The index of the last '/' in name[..length], or -1.</summary>
		public static int LastSeparator(byte* name, int length)
		{
			for (int i = length - 1; i >= 0; i--)
				if (name[i] == (byte)'/')
					return i;

			return -1;
		}

		/// <summary>
		/// The exception <c>System.IO</c> throws for <paramref name="error"/>, so callers that catch it behave as
		/// before.
		/// </summary>
		public static Exception ToException(int error, string path) => error switch
		{
			NoSuchEntry => new FileNotFoundException($"[FileStorage] Not found: '{path}'.", path),
			PermissionDenied => new UnauthorizedAccessException($"[FileStorage] Access denied: '{path}'."),
			_ => new IOException($"[FileStorage] errno {error} on '{path}'."),
		};
	}
}
