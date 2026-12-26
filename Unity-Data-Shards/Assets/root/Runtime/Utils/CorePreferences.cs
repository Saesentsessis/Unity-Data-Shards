#if UNITY_STANDALONE_OSX || UNITY_EDITOR_OSX
using System;
using System.Runtime.InteropServices;

namespace Saesentsessis.Persistence.Utils
{
	/// <summary>The part of Core Foundation that lists the keys of a macOS preferences domain.</summary>
	/// <remarks>
	/// Objects from a <c>Create</c> or <c>Copy</c> function have to be released, those from a <c>Get</c> function not.
	/// </remarks>
	internal static unsafe class CorePreferences
	{
		[StructLayout(LayoutKind.Sequential)]
		private readonly struct Range
		{
			public readonly IntPtr Location;
			public readonly IntPtr Length;

			public Range(int length)
			{
				Location = IntPtr.Zero;
				Length = (IntPtr)length;
			}
		}

		private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
		private const string LibSystem = "/usr/lib/libSystem.dylib";
		private const int LoadLazily = 1;

		// Constants of the framework: variables, which DllImport can't reach
		private static readonly IntPtr CurrentUser = Constant("kCFPreferencesCurrentUser");
		private static readonly IntPtr AnyHost = Constant("kCFPreferencesAnyHost");

		/// <summary>The keys of a domain, as macOS has them now. Zero if it has none; otherwise release it.</summary>
		public static IntPtr CopyKeys(string domain)
		{
			IntPtr name;

			fixed (char* characters = domain)
				name = CFStringCreateWithCharacters(IntPtr.Zero, characters, (IntPtr)domain.Length);

			IntPtr keys = CFPreferencesCopyKeyList(name, CurrentUser, AnyHost);
			CFRelease(name);

			return keys;
		}

		public static int CountOf(IntPtr keys) => (int)CFArrayGetCount(keys);

		/// <summary>A key of the array. It belongs to the array: don't release it.</summary>
		public static IntPtr KeyAt(IntPtr keys, int index) => CFArrayGetValueAtIndex(keys, (IntPtr)index);

		public static int LengthOf(IntPtr key) => (int)CFStringGetLength(key);

		/// <summary>Copies the first characters of a key, as many as fit. It must have at least that many.</summary>
		public static void CopyCharacters(IntPtr key, Span<char> destination)
		{
			fixed (char* characters = destination)
				CFStringGetCharacters(key, new Range(destination.Length), characters);
		}

		public static void Release(IntPtr value) => CFRelease(value);

		private static IntPtr Constant(string name)
		{
			IntPtr address = dlsym(dlopen(CoreFoundation, LoadLazily), name);

			return address == IntPtr.Zero ? throw new EntryPointNotFoundException(name) : *(IntPtr*)address;
		}

		[DllImport(CoreFoundation)]
		private static extern IntPtr CFPreferencesCopyKeyList(IntPtr domain, IntPtr user, IntPtr host);

		[DllImport(CoreFoundation)]
		private static extern IntPtr CFStringCreateWithCharacters(IntPtr allocator, char* characters, IntPtr length);

		[DllImport(CoreFoundation)]
		private static extern IntPtr CFStringGetLength(IntPtr text);

		[DllImport(CoreFoundation)]
		private static extern void CFStringGetCharacters(IntPtr text, Range range, char* buffer);

		[DllImport(CoreFoundation)]
		private static extern IntPtr CFArrayGetCount(IntPtr array);

		[DllImport(CoreFoundation)]
		private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, IntPtr index);

		[DllImport(CoreFoundation)]
		private static extern void CFRelease(IntPtr value);

		[DllImport(LibSystem)]
		private static extern IntPtr dlopen(string path, int mode);

		[DllImport(LibSystem)]
		private static extern IntPtr dlsym(IntPtr library, string name);
	}
}
#endif
