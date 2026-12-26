namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// The <see cref="IFileOperations"/> <see cref="FileStorage"/> uses unless a test passes its own: the OS's own
	/// calls, allocating nothing, where an implementation exists: <see cref="WindowsFileOperations"/> (kernel32),
	/// <see cref="PosixFileOperations"/> (libc, Android), <see cref="StdioFileOperations"/> (C library, macOS and
	/// Linux), <see cref="ShimFileOperations"/> (the package's C plug-in, WebGL); <see cref="SystemFileOperations"/>
	/// on the rest (iOS, consoles, UWP).
	/// </summary>
	/// <remarks>
	/// iOS has an implementation too (<see cref="ShimFileOperations"/>), off until it has run on a device: define
	/// <c>PERSISTENCE_NATIVE_IOS_FILES</c> to use it.
	/// </remarks>
	internal static class PlatformFileOperations
	{
		public static IFileOperations Instance =>
#if UNITY_EDITOR_WIN || (UNITY_STANDALONE_WIN && !UNITY_EDITOR)
			WindowsFileOperations.Instance;
#elif UNITY_ANDROID && !UNITY_EDITOR
			PosixFileOperations.Instance;
#elif (UNITY_WEBGL || (UNITY_IOS && PERSISTENCE_NATIVE_IOS_FILES)) && !UNITY_EDITOR
			ShimFileOperations.Instance;
#elif UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX || ((UNITY_STANDALONE_OSX || UNITY_STANDALONE_LINUX) && !UNITY_EDITOR)
			StdioFileOperations.Instance;
#else
			SystemFileOperations.Instance;
#endif
	}
}
