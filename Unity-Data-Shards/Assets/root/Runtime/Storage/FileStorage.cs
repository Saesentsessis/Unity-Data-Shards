using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using Saesentsessis.Persistence.Utils;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.IO.LowLevel.Unsafe;
using Unity.Jobs;
using UnityEngine;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
using ReadStatusTask = Cysharp.Threading.Tasks.UniTask<Unity.IO.LowLevel.Unsafe.ReadStatus>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
using ReadStatusTask = System.Threading.Tasks.Task<Unity.IO.LowLevel.Unsafe.ReadStatus>;
using IntTask = System.Threading.Tasks.Task<int>;
#endif

namespace Saesentsessis.Persistence.Storage
{
	/// <summary>
	/// Local file storage. Writes are crash-safe (tmp + bak dance); reads go through
	/// <see cref="AsyncReadManager"/> straight into the target unmanaged buffer, so no
	/// thread-pool thread is blocked on I/O and no managed intermediate exists.
	/// </summary>
	/// <remarks>
	/// File calls go through <see cref="PlatformFileOperations"/>: the OS's own calls on Windows, macOS, Linux,
	/// Android, iOS and WebGL, which allocate nothing and write straight from the caller's memory; <c>System.IO</c>
	/// on consoles and UWP, which allocates about 0.9 KB per call and 3.6 KB per opened file on Unity's runtimes
	/// (10 KB per write here before) and copies span data through a pooled buffer in 80 KB slices.
	/// </remarks>
	public sealed class FileStorage : IStorage, IListableStorage, IMovableStorage, ICleanableStorage,
		ISynchronousStorage
	{
		private const string BackupSuffix = ".bak";
		private const string TempSuffix = ".tmp";
		private const string DefaultExtension = "save";

		// How long a synchronous operation waits for a file's lock before reporting it busy: a holder working on a
		// pool thread is done well within it, one waiting for the calling thread never would be.
		private const int BusyTimeoutMilliseconds = 100;

		private readonly string _rootDirectory;
		private readonly string _fileExtension;
		private readonly IFileOperations _files;
		private readonly bool _deleteLeftoversWhenListing;

		// Resolving key -> full path (and the write's .tmp and .bak paths) once per key keeps the
		// steady-state path allocation-free. Keys don't all live forever: MultiFileSaveLayout writes every
		// rewritten shard under a new key and deletes the old one, so a delete (and a move's source) drops
		// its entry, or the cache would grow by a few strings per rewritten shard for the process's life.
		// Concurrent under every define: the synchronous members run on the thread pool too (CanRunOffMainThread).
		private readonly ConcurrentDictionary<string, FilePaths> _pathCache = new();

		// Keys whose .bak a read put back, until the key changes: the first read after a crash is often a load
		// screen's, and the load after it must still learn that the last save was lost. Almost always empty.
		private readonly ConcurrentDictionary<string, byte> _recovered = new();

		// The listing's name suffixes, built once: "<.extension>", "<.extension>.bak" and "<.extension>.tmp", and the
		// search patterns of the last two, so a clean-up's walk only returns the files it may delete.
		private readonly string _suffix;
		private readonly string _backupSuffix;
		private readonly string _tempSuffix;
		private readonly string _backupPattern;
		private readonly string _tempPattern;

		// The tmp/bak/final dance is a multi-step rename over fixed names derived from the key, and
		// two writers — or a writer and a reader restoring a .bak — interleaving through it can lose
		// an update. The lock for that lives in StorageGate rather than here, keyed by the resolved
		// path: a second FileStorage over the same directory names the same files, and a field on
		// this instance could never coordinate with it. See StorageGate for when it compiles in.

		/// <summary>A storage of files under <paramref name="rootDirectory"/>, one per key.</summary>
		/// <param name="rootDirectory">
		/// The folder saves live in; empty means <c>Application.persistentDataPath</c>.
		/// </param>
		/// <param name="fileExtension">Appended to every key; null means <c>save</c>.</param>
		/// <param name="deleteLeftoversWhenListing">
		/// Every listing (<see cref="PopulateAsync"/>, also the ones layouts take for their own clean-up) deletes
		/// the leftovers it walks past, as <see cref="DeleteLeftoversAsync"/> does.
		/// </param>
		/// <param name="verifyWrites">
		/// Every write and copy reads its <c>.tmp</c> file back and compares it before it replaces the save there. A
		/// file that differs fails the operation with an <see cref="IOException"/>, and the old save stays. Costs one
		/// more read of the file and native memory of its size meanwhile (twice both for a copy). The system may answer
		/// that read from its cache, so it finds a write that went wrong on its way to the disk, not a failing disk.
		/// </param>
		/// <exception cref="NotSupportedException">
		/// <paramref name="deleteLeftoversWhenListing"/> without <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c>: only
		/// the per-file locks it defines tell a leftover from a file a save is writing at that moment.
		/// </exception>
		public FileStorage(string rootDirectory = null, string fileExtension = null,
			bool deleteLeftoversWhenListing = false, bool verifyWrites = false)
			: this(rootDirectory, fileExtension, PlatformFileOperations.Instance, deleteLeftoversWhenListing,
				verifyWrites)
		{
		}

		/// <summary>Tests pass their own <paramref name="files"/> to fail each step of a write or a delete.</summary>
		internal FileStorage(string rootDirectory, string fileExtension, IFileOperations files,
			bool deleteLeftoversWhenListing = false, bool verifyWrites = false)
		{
			// Checked on the define, not on whether the gates exist: the Editor always has them, and a flag
			// that worked there would only fail in the player.
#if !ENABLE_PERSISTENCE_SAFE_CONCURRENCY
			if (deleteLeftoversWhenListing)
				throw new NotSupportedException(
					"[FileStorage] Deleting leftovers while listing needs ENABLE_PERSISTENCE_SAFE_CONCURRENCY " +
					"(Tools/Saesentsessis/Persistence/Safe Concurrency): without its per-file locks, a listing could " +
					"delete the .tmp file of a save that is being written. Call DeleteLeftoversAsync while nothing " +
					"saves instead.");
#endif

			if (files == null)
				throw new ArgumentNullException(nameof(files));

			_files = verifyWrites ? new VerifyingFileOperations(files) : files;
			_deleteLeftoversWhenListing = deleteLeftoversWhenListing;
			_fileExtension = ValidateExtension(fileExtension);
			_suffix = "." + _fileExtension;
			_backupSuffix = _suffix + BackupSuffix;
			_tempSuffix = _suffix + TempSuffix;
			_backupPattern = "*" + _backupSuffix;
			_tempPattern = "*" + _tempSuffix;

			// GetFullPath, not GetPathRoot: the root is the directory saves live in, and it is
			// normally absolute (persistentDataPath is). GetFullPath also applies the platform's own
			// canonicalisation — separator flavour, "..", Windows' trailing-dot stripping — so the
			// confinement test in BuildPath compares two strings the OS already agrees on.
			string root = Path.GetFullPath(string.IsNullOrEmpty(rootDirectory)
				? Application.persistentDataPath
				: rootDirectory);

			// The trailing separator turns the prefix test into a directory-boundary test. Without
			// it a root of "<...>/saves" would also accept everything under "<...>/saves2".
			_rootDirectory = root[^1] == Path.DirectorySeparatorChar
				? root
				: root + Path.DirectorySeparatorChar;
		}

		/// <inheritdoc />
		/// <remarks>
		/// Everywhere but WebGL, where a file is stored only once an asynchronous IndexedDB sync completes.
		/// </remarks>
		public bool SupportsSynchronous
#if UNITY_WEBGL && !UNITY_EDITOR
			=> false;
#else
			=> true;
#endif

		/// <inheritdoc />
		/// <remarks>Wherever <see cref="SupportsSynchronous"/>: files belong to no thread.</remarks>
		public bool CanRunOffMainThread => SupportsSynchronous;

		/// <summary>
		/// Normalises the file extension, rejecting the values that would make a key's path depend
		/// on which runtime resolves it.
		/// </summary>
		/// <remarks>
		/// An <b>empty</b> extension is refused rather than accepted: it turns a key into
		/// <c>&lt;key&gt;.</c>, and a trailing dot is where runtimes stop agreeing — Mono keeps it
		/// verbatim, CoreCLR strips it, and the Windows filesystem strips it again underneath both.
		/// A key would then resolve to one path and be stored at another, and the <c>.tmp</c>/
		/// <c>.bak</c> names in the write dance would collide with ordinary keys. The extension is
		/// what keeps those three namespaces apart, so it has to be a real one.
		/// </remarks>
		private static string ValidateExtension(string fileExtension)
		{
			// null means "unspecified", which is not the same as "none".
			if (fileExtension == null)
				return DefaultExtension;

			string trimmed = fileExtension.TrimStart('.');

			if (string.IsNullOrWhiteSpace(trimmed))
				throw new InvalidPathException(
					$"[FileStorage] File extension '{fileExtension}' is empty. Pass null for the default " +
					$"('{DefaultExtension}'); an extensionless storage cannot separate saves from their " +
					"own .tmp and .bak files.");

			// The extension lands inside a file name, so a separator in it would silently move keys
			// into a subdirectory — and anything the platform rejects would fail only at write time.
			// The backslash is checked by name: the platform's own list only includes it on Windows,
			// and it is refused in keys everywhere for the reasons given in BuildPath.
			if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || trimmed.IndexOf('\\') >= 0)
				throw new InvalidPathException(
					$"[FileStorage] File extension '{fileExtension}' contains characters that are not " +
					"valid in a file name on this platform.");

			// The crash-safe write names its files "<key>.<extension>.tmp" and ".bak". With an extension
			// that itself ends in ".tmp" or ".bak", the key "a.tmp" is stored as "a.tmp.tmp", which is
			// also the temporary file of a write to "a": one slot's save would overwrite another's, and a
			// crash would restore one slot's data into the other. Letter case is ignored because the
			// file systems that would collide them ignore it too.
			string dotted = "." + trimmed;

			if (dotted.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
				|| dotted.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase))
				throw new InvalidPathException(
					$"[FileStorage] File extension '{fileExtension}' ends in '.tmp' or '.bak', the suffixes of this " +
					"storage's own temporary and backup files, so some keys would share a file. Choose another one.");

			return trimmed;
		}

		public async StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
		{
#if UNITY_WEBGL && !UNITY_EDITOR
			// A fresh page starts with an empty in-memory filesystem: without pulling IndexedDB in
			// first, every previously saved slot reads as "not found".
			await Storage.WebGL.WebGLFileSystem.EnsureMountedAsync(_rootDirectory);
#endif
			FilePaths paths = ResolvePaths(key);
			string path = paths.Live;

			// Held across the whole read, not just the .bak restore. The write dance renames the
			// live file, so a content read overlapping it can have the file move out from under the
			// handle. Acquired here rather than inside PrepareRead because SemaphoreSlim is NOT
			// reentrant — taking it at both levels would deadlock against itself.
			StorageGateHold gate = StorageGate.Get(path);
			await gate.EnterAsync(cancellation);

			try
			{
				// .bak restore + stat touch the filesystem — keep them off the caller thread.
				(long length, bool restored) = await PersistenceTask.RunOnThreadPool(
					static state => PrepareRead(state.files, state.paths), (files: _files, paths), cancellation);

				if (restored)
					_recovered[key] = 0;

				if (length <= 0)
					return StorageReadResult.NotFound;

				if (length > int.MaxValue)
					throw new IOException($"[FileStorage] Save file too large ({length} bytes): '{path}'.");

				var result = new NativeArray<byte>((int)length, allocator, NativeArrayOptions.UninitializedMemory);
				var command = new NativeArray<ReadCommand>(1, Allocator.Persistent);
				ReadStatus status;

				// An explicit handle, opened for this read and closed after it. The path overload of
				// AsyncReadManager.Read keeps the file open in a cache keyed by path, and once a write
				// replaced the file, the next read went to the old one: a longer save failed as
				// Truncated, a shorter one came back as the old save's first bytes.
				FileHandle file = AsyncReadManager.OpenFileAsync(path);

				try
				{
					ReadHandle handle = IssueRead(file, result, command, length);

					try
					{
						status = await AwaitCompletion(handle);
					}
					finally
					{
						handle.Dispose();
					}
				}
				finally
				{
					command.Dispose();
					await CloseAsync(file);
				}

				if (status == ReadStatus.Complete && !cancellation.IsCancellationRequested)
					return new StorageReadResult(result, _recovered.ContainsKey(key));

				result.Dispose();
				cancellation.ThrowIfCancellationRequested();
				throw new IOException($"[FileStorage] AsyncReadManager failed reading '{path}' ({status}).");
			}
			finally
			{
				gate.Exit();
			}
		}

		public unsafe TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
		{
#if UNITY_WEBGL && !UNITY_EDITOR
			// WebGL writes reach a filesystem that lives in RAM; only an explicit IDBFS sync makes
			// them survive the tab. Completing before that sync would report a save as durable when
			// it is one page reload away from being gone.
			return WriteWebGLAsync(key, data, cancellation);
#else
			FilePaths paths = ResolvePaths(key);
			_recovered.Remove(key);

			// Zero-copy by contract: the caller guarantees `data` stays valid until this
			// task completes (see IStorage.WriteAsync remarks), so only the pointer and
			// length cross the thread hop — no defensive TempJob duplicate.
			var state = (paths, (IntPtr)data.GetUnsafeReadOnlyPtr(), data.Length, _files);

			return PersistenceTask.RunOnThreadPool(static boxed =>
			{
				var (p, ptr, length, files) = boxed;

				// Blocking rather than async: the whole dance is synchronous and already off the
				// caller thread, so there is nothing to yield to.
				StorageGateHold gate = StorageGate.Get(p.Live);
				gate.Enter();

				try
				{
					WriteSync(files, p, ptr, length);
				}
				finally
				{
					gate.Exit();
				}
			}, state, cancellation);
#endif
		}

#if UNITY_WEBGL && !UNITY_EDITOR
		private async TaskType WriteWebGLAsync(string key, NativeArray<byte> data, CancellationToken cancellation)
		{
			await Storage.WebGL.WebGLFileSystem.EnsureMountedAsync(_rootDirectory);

			cancellation.ThrowIfCancellationRequested();

			FilePaths paths = ResolvePaths(key);
			_recovered.Remove(key);

			// Single-threaded platform: the write is a memcpy into MEMFS rather than a disk seek. Entered
			// without blocking: a read of another file on the same gate stripe may hold it across an await,
			// and a blocking wait on the only thread would never let it finish.
			StorageGateHold gate = StorageGate.Get(paths.Live);
			await gate.EnterAsync(cancellation);

			try
			{
				WriteInPlace(_files, paths, data);
			}
			finally
			{
				gate.Exit();
			}

			await Storage.WebGL.WebGLFileSystem.FlushAsync();
		}

		/// <summary>Pointer extraction split out: a raw pointer cannot live across an await.</summary>
		private static unsafe void WriteInPlace(IFileOperations files, in FilePaths paths, NativeArray<byte> data)
			=> WriteSync(files, paths, (IntPtr)data.GetUnsafeReadOnlyPtr(), data.Length);
#endif

		public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
		{
#if UNITY_WEBGL && !UNITY_EDITOR
			// A fresh page's filesystem is empty until IndexedDB is pulled in: without this, a slot
			// saved in an earlier visit reads as absent until something else mounts the root.
			return ExistsWebGLAsync(key, cancellation);
#else
			FilePaths paths = ResolvePaths(key);

			return PersistenceTask.RunOnThreadPool(
				static state => state.files.FileExists(state.paths.Live) || state.files.FileExists(state.paths.Bak),
				(files: _files, paths),
				cancellation
			);
#endif
		}

#if UNITY_WEBGL && !UNITY_EDITOR
		private async BoolTask ExistsWebGLAsync(string key, CancellationToken cancellation)
		{
			await Storage.WebGL.WebGLFileSystem.EnsureMountedAsync(_rootDirectory);

			cancellation.ThrowIfCancellationRequested();

			FilePaths paths = ResolvePaths(key);
			return _files.FileExists(paths.Live) || _files.FileExists(paths.Bak);
		}
#endif

		public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
		{
#if UNITY_WEBGL && !UNITY_EDITOR
			// A delete that is not synced comes back on the next reload, which is worse than a
			// delete that fails: the player sees a slot they removed reappear.
			return DeleteWebGLAsync(key, cancellation);
#else
			FilePaths paths = ResolvePaths(key);
			Forget(key);

			// Takes the same lock as the write: deleting a slot while its tmp/bak dance is mid-flight
			// is the nastier half of the race, since the delete can remove the .bak the writer is
			// about to move the live file into.
			return PersistenceTask.RunOnThreadPool(static state =>
				{
					var (files, p) = state;
					StorageGateHold gate = StorageGate.Get(p.Live);
					gate.Enter();

					try
					{
						DeleteFiles(files, p);
					}
					finally
					{
						gate.Exit();
					}
				},
				(files: _files, paths),
				cancellation
			);
#endif
		}

#if UNITY_WEBGL && !UNITY_EDITOR
		private async TaskType DeleteWebGLAsync(string key, CancellationToken cancellation)
		{
			await Storage.WebGL.WebGLFileSystem.EnsureMountedAsync(_rootDirectory);

			cancellation.ThrowIfCancellationRequested();

			FilePaths paths = ResolvePaths(key);
			Forget(key);

			// Without blocking, as in WriteWebGLAsync.
			StorageGateHold gate = StorageGate.Get(paths.Live);
			await gate.EnterAsync(cancellation);

			try
			{
				DeleteFiles(_files, paths);
			}
			finally
			{
				gate.Exit();
			}

			await Storage.WebGL.WebGLFileSystem.FlushAsync();
		}
#endif

		/// <summary>A key's file and its <c>.bak</c> and <c>.tmp</c>. Call with the key's gate held.</summary>
		private static void DeleteFiles(IFileOperations files, in FilePaths paths)
		{
			try
			{
				files.Delete(paths.Live);
				files.Delete(paths.Bak);
				files.Delete(paths.Tmp);
			}
			catch (DirectoryNotFoundException)
			{
				// File.Delete ignores a missing file but, on Mono, throws for a missing folder. No folder means
				// nothing to delete, which IStorage defines as a no-op.
			}
		}

		#region Synchronous

		/// <inheritdoc />
		/// <remarks>
		/// Restores a <c>.bak</c> first, as <see cref="TryReadAsync"/> does, and reads with a plain file handle.
		/// </remarks>
		public StorageReadResult TryRead(string key, Allocator allocator)
		{
			ThrowIfSynchronousUnsupported();
			FilePaths paths = ResolvePaths(key);
			StorageGateHold gate = EnterOrThrowBusy(paths.Live);

			try
			{
				(long length, bool restored) = PrepareRead(_files, paths);

				if (restored)
					_recovered[key] = 0;

				if (length <= 0)
					return StorageReadResult.NotFound;

				if (length > int.MaxValue)
					throw new IOException($"[FileStorage] Save file too large ({length} bytes): '{paths.Live}'.");

				var result = new NativeArray<byte>((int)length, allocator, NativeArrayOptions.UninitializedMemory);

				try
				{
					ReadInto(_files, paths.Live, result);
				}
				catch
				{
					result.Dispose();
					throw;
				}

				return new StorageReadResult(result, _recovered.ContainsKey(key));
			}
			finally
			{
				gate.Exit();
			}
		}

		/// <inheritdoc />
		/// <remarks>The crash-safe write of <see cref="WriteAsync"/>, on the calling thread.</remarks>
		public unsafe void Write(string key, NativeArray<byte> data)
		{
			ThrowIfSynchronousUnsupported();
			FilePaths paths = ResolvePaths(key);
			_recovered.Remove(key);
			StorageGateHold gate = EnterOrThrowBusy(paths.Live);

			try
			{
				WriteSync(_files, paths, (IntPtr)data.GetUnsafeReadOnlyPtr(), data.Length);
			}
			finally
			{
				gate.Exit();
			}
		}

		/// <inheritdoc />
		/// <remarks>The steps of <see cref="WriteKeepingPreviousAsync"/>, on the calling thread.</remarks>
		public unsafe bool WriteKeepingPrevious(string key, NativeArray<byte> data, string previousKey)
		{
			bool kept = RunOnPair(key, previousKey,
				new PendingWrite((IntPtr)data.GetUnsafeReadOnlyPtr(), data.Length),
				static (files, paths, previous, write) => WriteKeepingSync(files, paths, write.Pointer, write.Length, previous));

			_recovered.Remove(key);
			return kept;
		}

		/// <inheritdoc />
		public bool Move(string source, string destination)
		{
			bool moved = RunOnPair(source, destination, default,
				static (files, from, to, _) => MoveSync(files, from, to));

			Forget(source);
			return moved;
		}

		/// <inheritdoc />
		public void Delete(string key)
		{
			ThrowIfSynchronousUnsupported();
			FilePaths paths = ResolvePaths(key);
			Forget(key);
			StorageGateHold gate = EnterOrThrowBusy(paths.Live);

			try
			{
				DeleteFiles(_files, paths);
			}
			finally
			{
				gate.Exit();
			}
		}

		/// <inheritdoc />
		/// <remarks>The walk of <see cref="PopulateAsync"/>, on the calling thread.</remarks>
		public int Populate(IList<StorageKeyInfo> destination)
		{
			if (destination == null)
				throw new ArgumentNullException(nameof(destination));

			ThrowIfSynchronousUnsupported();
			return Enumerate(new ListingOptions(this, _deleteLeftoversWhenListing), destination, out _);
		}

		private bool RunOnPair(string firstKey, string secondKey, PendingWrite write,
			Func<IFileOperations, FilePaths, FilePaths, PendingWrite, bool> operation)
		{
			ThrowIfSynchronousUnsupported();
			FilePaths first = ResolvePaths(firstKey);
			FilePaths second = ResolvePaths(secondKey);
			ThrowIfSameFile(first, second, firstKey, secondKey);
			_recovered.Remove(secondKey);

			if (StorageGate.TryEnterPair(first.Live, second.Live, BusyTimeoutMilliseconds,
					out StorageGatePair gates) == false)
				throw CreateBusyException(first.Live);

			try
			{
				return operation(_files, first, second, write);
			}
			finally
			{
				gates.Exit();
			}
		}

		// The span over the native buffer: the pointer stays inside this one unsafe method.
		private static unsafe void ReadInto(IFileOperations files, string path, NativeArray<byte> target)
			=> files.ReadExactly(path, new Span<byte>(target.GetUnsafePtr(), target.Length));

		private static StorageGateHold EnterOrThrowBusy(string path)
		{
			StorageGateHold gate = StorageGate.Get(path);

			if (gate.TryEnter(BusyTimeoutMilliseconds) == false)
				throw CreateBusyException(path);

			return gate;
		}

		private static StorageBusyException CreateBusyException(string path)
			=> new($"[FileStorage] '{path}' is in use by another operation; a synchronous operation doesn't " +
				"wait for it.");

		// Never [Conditional]: calling a member this platform can't run is caller input.
		private static void ThrowIfSynchronousUnsupported()
		{
#if UNITY_WEBGL && !UNITY_EDITOR
			throw new NotSupportedException(
				"[FileStorage] Synchronous operations aren't supported on WebGL: a file is stored only once an " +
				"asynchronous IndexedDB sync completes. Use the asynchronous members.");
#endif
		}

		#endregion

		#region Moves

		/// <inheritdoc />
		/// <remarks>
		/// A rename: nothing is read or written. The destination is replaced through the same
		/// <c>.bak</c> step as a write, so a crash part-way leaves the value under one of the two keys,
		/// and the destination's previous value or nothing under the other.
		/// </remarks>
		public BoolTask MoveAsync(string source, string destination, CancellationToken cancellation = default)
		{
			BoolTask moved = RunOnPairAsync(source, destination, default(PendingWrite),
				static (files, from, to, _) => MoveSync(files, from, to), cancellation);

			// The paths were resolved before RunOnPairAsync returned; the source key is about to stop existing.
			Forget(source);
			return moved;
		}

		/// <inheritdoc />
		/// <remarks>
		/// A file copy into the destination's <c>.tmp</c>, flushed to the disk, then the write's
		/// replacement steps; the bytes never pass through managed or native memory of this process.
		/// </remarks>
		public BoolTask CopyAsync(string source, string destination, CancellationToken cancellation = default)
			=> RunOnPairAsync(source, destination, default(PendingWrite),
				static (files, from, to, _) => CopySync(files, from, to), cancellation);

		/// <inheritdoc />
		/// <remarks>
		/// <para>
		/// The crash-safe write with the previous file renamed to <paramref name="previousKey"/> instead of
		/// being deleted: keeping the previous save costs no extra I/O. Steps: the new bytes go to
		/// <c>.tmp</c> and are flushed, the previous key's file moves to its <c>.bak</c>, the live file to
		/// its <c>.bak</c>, <c>.tmp</c> becomes the live file, the live <c>.bak</c> becomes the previous
		/// key's file, and the previous key's <c>.bak</c> is deleted.
		/// </para>
		/// <para>
		/// A crash at any step leaves the key holding the old save or the new one. The previous key holds
		/// the save it is being given, or the one it held before, except for a crash between the last
		/// two moves, which leaves the version it held before.
		/// </para>
		/// </remarks>
		public unsafe BoolTask WriteKeepingPreviousAsync(string key, NativeArray<byte> data, string previousKey,
			CancellationToken cancellation = default)
		{
			BoolTask kept = RunOnPairAsync(key, previousKey,
				new PendingWrite((IntPtr)data.GetUnsafeReadOnlyPtr(), data.Length),
				static (files, paths, previous, write) => WriteKeepingSync(files, paths, write.Pointer, write.Length, previous),
				cancellation);

			_recovered.Remove(key);
			return kept;
		}

		/// <summary>
		/// Runs <paramref name="operation"/> with both paths' gates held, off the caller thread (inline on
		/// WebGL, followed by the IndexedDB sync).
		/// </summary>
		private BoolTask RunOnPairAsync(string firstKey, string secondKey, PendingWrite write,
			Func<IFileOperations, FilePaths, FilePaths, PendingWrite, bool> operation, CancellationToken cancellation)
		{
			FilePaths first = ResolvePaths(firstKey);
			FilePaths second = ResolvePaths(secondKey);
			ThrowIfSameFile(first, second, firstKey, secondKey);
			_recovered.Remove(secondKey);

#if UNITY_WEBGL && !UNITY_EDITOR
			return RunOnPairWebGLAsync(first, second, write, operation, cancellation);
#else
			return PersistenceTask.RunOnThreadPool(static state =>
			{
				StorageGatePair gates = StorageGate.EnterPair(state.first.Live, state.second.Live);

				try
				{
					return state.operation(state.files, state.first, state.second, state.write);
				}
				finally
				{
					gates.Exit();
				}
			}, (files: _files, first, second, write, operation), cancellation);
#endif
		}

#if UNITY_WEBGL && !UNITY_EDITOR
		private async BoolTask RunOnPairWebGLAsync(FilePaths first, FilePaths second, PendingWrite write,
			Func<IFileOperations, FilePaths, FilePaths, PendingWrite, bool> operation, CancellationToken cancellation)
		{
			await Storage.WebGL.WebGLFileSystem.EnsureMountedAsync(_rootDirectory);

			cancellation.ThrowIfCancellationRequested();

			bool result;

			// Never a blocking entry here: WebGL has one thread, and the holder may need it to finish.
			StorageGatePair gates = await StorageGate.EnterPairAsync(first.Live, second.Live, cancellation);

			try
			{
				result = operation(_files, first, second, write);
			}
			finally
			{
				gates.Exit();
			}

			await Storage.WebGL.WebGLFileSystem.FlushAsync();
			return result;
		}
#endif

		// Never gated: caller input. Compared as the file system would compare them.
		private static void ThrowIfSameFile(in FilePaths first, in FilePaths second, string firstKey, string secondKey)
		{
			if (string.Equals(first.Live, second.Live, StringComparison.OrdinalIgnoreCase))
				throw new ArgumentException(
					$"[FileStorage] '{firstKey}' and '{secondKey}' are the same file ('{first.Live}').");
		}

		#endregion

		private static async ReadStatusTask AwaitCompletion(ReadHandle handle)
		{
			ReadStatus status;

			while ((status = handle.Status) == ReadStatus.InProgress)
				await PersistenceTask.Yield();

			return status;
		}

		/// <summary>
		/// Restores a .bak if the main file is missing, and returns whether it did with the byte length, or -1 if
		/// no data.
		/// </summary>
		/// <remarks>
		/// This is a <b>mutation</b> despite living on the read path — it renames the backup over the
		/// live name — so it must not race the write dance, which moves the live file to .bak and
		/// back. The lock is held by <see cref="TryReadAsync"/> for the whole read rather than taken
		/// here: <see cref="SemaphoreSlim"/> is not reentrant, so acquiring at both levels would
		/// deadlock. Never call this without the gate held for <paramref name="path"/>.
		/// </remarks>
		private static (long Length, bool Restored) PrepareRead(IFileOperations files, in FilePaths paths)
		{
			bool restore = files.FileExists(paths.Live) == false && files.FileExists(paths.Bak);

			if (restore)
				files.Move(paths.Bak, paths.Live);

			return (files.FileLength(paths.Live), restore);
		}

		// Unsafe code is not allowed inside async methods; the read is issued here and
		// polled from TryReadAsync. The command buffer must stay alive until completion.
		private static unsafe ReadHandle IssueRead(in FileHandle file, NativeArray<byte> target,
			NativeArray<ReadCommand> command, long length)
		{
			command[0] = new ReadCommand
			{
				Buffer = target.GetUnsafePtr(),
				Offset = 0,
				Size = length
			};

			var commands = new ReadCommandArray
			{
				ReadCommands = (ReadCommand*)command.GetUnsafePtr(),
				CommandCount = 1
			};

			// Queued behind the open: no need to wait for the handle first.
			return AsyncReadManager.Read(file, commands);
		}

		/// <summary>
		/// Closes a handle opened for one read and waits for the close by polling, like the read itself:
		/// <c>JobHandle.Complete</c> is main-thread only, and a caller may be on the thread pool.
		/// </summary>
		private static async TaskType CloseAsync(FileHandle file)
		{
			if (file.IsValid() == false)
				return;

			JobHandle close = file.Close();

			while (close.IsCompleted == false)
				await PersistenceTask.Yield();
		}

		/// <summary>
		/// The crash-safe write: the new bytes go to <c>.tmp</c> and are flushed, the live file becomes
		/// <c>.bak</c>, <c>.tmp</c> becomes the live file, and <c>.bak</c> is deleted. A crash at any step
		/// leaves either the old or the new file readable (<see cref="PrepareRead"/> restores a
		/// <c>.bak</c> when the live file is missing).
		/// </summary>
		private static unsafe void WriteSync(IFileOperations files, in FilePaths paths, IntPtr dataPtr, int length)
		{
			EnsureDirectoryOf(files, paths);

			files.WriteAndFlush(paths.Tmp, new ReadOnlySpan<byte>((byte*)dataPtr, length));
			Replace(files, paths.Live, paths.Tmp, paths.Bak);
		}

		/// <summary>
		/// Makes <paramref name="incoming"/>, a complete file, the file at <paramref name="path"/>: the live
		/// file moves to <c>.bak</c>, <paramref name="incoming"/> takes its place, and <c>.bak</c> is
		/// deleted. A crash in between leaves <c>.bak</c>, which every reader restores.
		/// </summary>
		private static void Replace(IFileOperations files, string path, string incoming, string bakPath)
		{
			// Delete first: a stale .bak left behind by a crash between the two moves
			// must not brick the slot forever (File.Move throws if dest exists, and
			// the overwrite overload is not part of .NET Standard 2.1).
			if (files.FileExists(path))
			{
				files.Delete(bakPath);
				files.Move(path, bakPath);
			}

			files.Move(incoming, path);
			files.Delete(bakPath);
		}

		/// <summary>
		/// Whether <paramref name="path"/> holds a file, restoring its <c>.bak</c> first when a crash left
		/// only that (what <see cref="PrepareRead"/> does for a read). An operation that moves a file
		/// must see the file a reader would.
		/// </summary>
		private static bool Settle(IFileOperations files, in FilePaths paths)
		{
			if (files.FileExists(paths.Live))
				return true;

			if (files.FileExists(paths.Bak) == false)
				return false;

			files.Move(paths.Bak, paths.Live);
			return true;
		}

		private static void EnsureDirectoryOf(IFileOperations files, in FilePaths paths)
		{
			if (files.DirectoryExists(paths.Directory) == false)
				files.CreateDirectory(paths.Directory);
		}

		private static bool MoveSync(IFileOperations files, FilePaths source, FilePaths destination)
		{
			if (Settle(files, source) == false)
				return false;

			EnsureDirectoryOf(files, destination);
			Replace(files, destination.Live, source.Live, destination.Bak);

			// A .bak without its live file lists and reads as a save, so a stale one must not outlive
			// the file it belonged to.
			files.Delete(source.Bak);
			return true;
		}

		private static bool CopySync(IFileOperations files, FilePaths source, FilePaths destination)
		{
			if (Settle(files, source) == false)
				return false;

			EnsureDirectoryOf(files, destination);

			files.CopyAndFlush(source.Live, destination.Tmp);
			Replace(files, destination.Live, destination.Tmp, destination.Bak);
			return true;
		}

		/// <summary>The write behind <see cref="WriteKeepingPreviousAsync"/>; its remarks list the steps.</summary>
		private static unsafe bool WriteKeepingSync(IFileOperations files, FilePaths paths, IntPtr dataPtr, int length,
			FilePaths previous)
		{
			EnsureDirectoryOf(files, paths);
			files.WriteAndFlush(paths.Tmp, new ReadOnlySpan<byte>((byte*)dataPtr, length));

			if (Settle(files, paths) == false)
			{
				// Nothing to keep: a first write, and the previous key stays as it was.
				files.Move(paths.Tmp, paths.Live);
				return false;
			}

			EnsureDirectoryOf(files, previous);

			// The version being replaced steps aside first, so every crash below leaves each of the two
			// keys with a file or a .bak to restore.
			if (files.FileExists(previous.Live))
			{
				files.Delete(previous.Bak);
				files.Move(previous.Live, previous.Bak);
			}

			files.Delete(paths.Bak);
			files.Move(paths.Live, paths.Bak);
			files.Move(paths.Tmp, paths.Live);
			files.Move(paths.Bak, previous.Live);
			files.Delete(previous.Bak);
			return true;
		}

		#region Enumeration

		/// <inheritdoc />
		public IntTask PopulateAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation = default)
		{
			if (destination == null)
				throw new ArgumentNullException(nameof(destination));

#if UNITY_WEBGL && !UNITY_EDITOR
			// Same as ExistsAsync: list only once the saved files are back in the filesystem.
			return PopulateWebGLAsync(destination, cancellation);
#else
			// A directory walk is blocking I/O, so it goes to the pool like every other operation on
			// this backend. `destination` is appended to from that thread; the caller is awaiting and
			// must not touch the list until it completes, which is the same contract as WriteAsync's.
			return PersistenceTask.RunOnThreadPool(
				static state => Enumerate(state.options, state.destination, out _),
				(options: new ListingOptions(this, _deleteLeftoversWhenListing), destination),
				cancellation);
#endif
		}

#if UNITY_WEBGL && !UNITY_EDITOR
		private async IntTask PopulateWebGLAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation)
		{
			await Storage.WebGL.WebGLFileSystem.EnsureMountedAsync(_rootDirectory);

			cancellation.ThrowIfCancellationRequested();

			int added = Enumerate(new ListingOptions(this, _deleteLeftoversWhenListing), destination, out int deleted);

			if (deleted > 0)
				await Storage.WebGL.WebGLFileSystem.FlushAsync();

			return added;
		}
#endif

		/// <inheritdoc />
		/// <remarks>
		/// <para>
		/// Walks the root and deletes every <c>.tmp</c> file, and every <c>.bak</c> file whose key also has its
		/// live file (a <c>.bak</c> alone is a save a crash interrupted, which reads restore, so it stays). A file
		/// whose key's lock is held at that moment belongs to an operation in flight and is skipped.
		/// </para>
		/// <para>
		/// The locks exist under <c>ENABLE_PERSISTENCE_SAFE_CONCURRENCY</c> and always in the Editor. In a player
		/// without the define, call this only while nothing is written through any storage over this folder
		/// (at startup, before the first save): a save in flight could lose its <c>.tmp</c> and fail.
		/// </para>
		/// </remarks>
		public IntTask DeleteLeftoversAsync(CancellationToken cancellation = default)
		{
#if UNITY_WEBGL && !UNITY_EDITOR
			return DeleteLeftoversWebGLAsync(cancellation);
#else
			return PersistenceTask.RunOnThreadPool(static options => DeleteLeftovers(options),
				new ListingOptions(this, true), cancellation);
#endif
		}

#if UNITY_WEBGL && !UNITY_EDITOR
		private async IntTask DeleteLeftoversWebGLAsync(CancellationToken cancellation)
		{
			await Storage.WebGL.WebGLFileSystem.EnsureMountedAsync(_rootDirectory);

			cancellation.ThrowIfCancellationRequested();

			int deleted = DeleteLeftovers(new ListingOptions(this, true));

			if (deleted > 0)
				await Storage.WebGL.WebGLFileSystem.FlushAsync();

			return deleted;
		}
#endif

		private static int DeleteLeftovers(in ListingOptions options)
		{
			if (Directory.Exists(options.RootDirectory) == false)
				return 0;

			return DeleteMatching(options, options.TempPattern, options.TempSuffix)
				+ DeleteMatching(options, options.BackupPattern, options.BackupSuffix);
		}

		// The file system filters by the pattern, so a walk returns (and allocates a path for) only the files that
		// may be leftovers. Matched again by suffix: Windows' patterns also match longer extensions. A file is
		// deleted as the walk passes it: removing an entry already returned is defined on every platform.
		private static int DeleteMatching(in ListingOptions options, string pattern, string suffix)
		{
			int deleted = 0;

			foreach (string path in Directory.EnumerateFiles(options.RootDirectory, pattern,
				SearchOption.AllDirectories))
			{
				if (path.EndsWith(suffix, StringComparison.Ordinal)
					&& TryDeleteLeftover(options.Files, path, options.TempSuffix))
					deleted++;
			}

			return deleted;
		}

		/// <summary>
		/// Deletes <paramref name="path"/>, a <c>.tmp</c> or <c>.bak</c> file, when it is a leftover: its key's
		/// lock is free, and for a <c>.bak</c>, the key's live file exists too. Returns whether it deleted it.
		/// </summary>
		/// <remarks>
		/// Every write, move and delete holds the key's lock from the moment it creates a <c>.tmp</c> or
		/// <c>.bak</c> until it has removed or renamed it, so one found with the lock free is left from an
		/// operation that never finished. Taken without waiting: a busy lock means the file is in use now.
		/// </remarks>
		private static bool TryDeleteLeftover(IFileOperations files, string path, string tempSuffix)
		{
			bool isTemp = path.EndsWith(tempSuffix, StringComparison.Ordinal);

			// The key's live file: the path without its suffix (both are four characters long). A span: only a
			// .bak needs it as a string, to ask whether the live file exists.
			ReadOnlySpan<char> live = path.AsSpan(0, path.Length - TempSuffix.Length);
			StorageGateHold gate = StorageGate.Get(live);

			if (gate.TryEnter() == false)
				return false;

			try
			{
				// Checked again under the lock: the walk saw the folder before it was taken.
				if (files.FileExists(path) == false)
					return false;

				if (isTemp == false && files.FileExists(live.ToString()) == false)
					return false;

				files.Delete(path);
				return true;
			}
			catch (IOException)
			{
				// Open elsewhere (another process): not this storage's to judge. The next clean-up tries again.
				return false;
			}
			catch (UnauthorizedAccessException)
			{
				return false;
			}
			finally
			{
				gate.Exit();
			}
		}

		private static int Enumerate(in ListingOptions options, IList<StorageKeyInfo> destination, out int deleted)
		{
			string rootDirectory = options.RootDirectory;
			string suffix = options.Suffix;
			string backupSuffix = options.BackupSuffix;
			var directory = new DirectoryInfo(rootDirectory);
			deleted = 0;

			// A fresh install has no save folder. That is an empty listing, not a failure.
			if (directory.Exists == false)
				return 0;

			int added = 0;

			// EnumerateFiles yields FileInfo, so Length and LastWriteTimeUtc come from the walk
			// itself rather than costing a second stat per file. AllDirectories because
			// MultiFileSaveLayout puts a slot's shard files in a "slot/" subdirectory.
			foreach (FileInfo file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
			{
				string name = file.Name;
				int suffixLength;

				// Matched against the name rather than through the search pattern on purpose:
				// Windows pattern matching also matches extensions LONGER than the pattern (the
				// "*.htm" matches ".html" quirk), which would let the crash-safe dance's
				// "<key>.save.tmp" and "<key>.save.bak" through as if they were saves.
				if (name.EndsWith(suffix, StringComparison.Ordinal))
				{
					suffixLength = suffix.Length;
				}
				else if (name.EndsWith(backupSuffix, StringComparison.Ordinal))
				{
					// A backup with no live file is a slot that crashed mid-write. TryReadAsync
					// restores it transparently, so it is genuinely loadable — hiding it would make
					// a save vanish at exactly the moment someone goes looking for it. One beside its
					// live file is a leftover.
					if (File.Exists(file.FullName[..^BackupSuffix.Length]))
					{
						// Deleted as the walk passes it, like DeleteMatching.
						if (options.DeleteLeftovers
							&& TryDeleteLeftover(options.Files, file.FullName, options.TempSuffix))
							deleted++;

						continue;
					}

					suffixLength = backupSuffix.Length;
				}
				else
				{
					if (options.DeleteLeftovers && name.EndsWith(options.TempSuffix, StringComparison.Ordinal)
						&& TryDeleteLeftover(options.Files, file.FullName, options.TempSuffix))
						deleted++;

					continue;
				}

				string key = ToKey(file.FullName, rootDirectory, suffixLength);

				if (key == null)
					continue;

				destination.Add(new StorageKeyInfo(key, file.Length, file.LastWriteTimeUtc.Ticks));
				added++;
			}

			return added;
		}


		/// <summary>
		/// Inverts <see cref="BuildPath"/>: strips the root and the extension, and normalises the
		/// platform separator back to '/', so the result can be handed straight back to
		/// <see cref="TryReadAsync"/>.
		/// </summary>
		private static string ToKey(string fullPath, string rootDirectory, int suffixLength)
		{
			// The walk is rooted at rootDirectory so this holds, but a junction or symlink inside it
			// can surface a path that is not underneath — skip rather than produce a bogus key.
			if (fullPath.StartsWith(rootDirectory, StringComparison.Ordinal) == false)
				return null;

			int start = rootDirectory.Length;
			int length = fullPath.Length - start - suffixLength;

			if (length <= 0)
				return null;

			return string.Create(length, (fullPath, start), static (span, state) =>
			{
				state.fullPath.AsSpan(state.start, span.Length).CopyTo(span);

				// No-op on platforms where the separator already is '/'.
				for (int i = 0; i < span.Length; i++)
					if (span[i] == Path.DirectorySeparatorChar)
						span[i] = '/';
			});
		}

		#endregion

		/// <summary>Drops what is remembered of a key whose file is about to go.</summary>
		private void Forget(string key)
		{
			_pathCache.Remove(key);
			_recovered.Remove(key);
		}

		private FilePaths ResolvePaths(string key)
		{
			// Dictionary throws System.ArgumentNullException on null/empty string.
			if (string.IsNullOrEmpty(key))
				throw new InvalidPathException("Key is null or empty. Unable to build path.");
			
			if (_pathCache.TryGetValue(key, out FilePaths cached))
				return cached;
			
			string live = BuildPath(key);
			var paths = new FilePaths(live, live + TempSuffix, live + BackupSuffix, Path.GetDirectoryName(live));
			_pathCache[key] = paths;
			return paths;
		}

		// Runs once per key ever (see _pathCache) — plain concat is the right tool.
		private string BuildPath(string key)
		{
			// Refused on every platform, for two reasons that are both about the key not meaning
			// what its author thinks:
			//   * a backslash separates directories on Windows and is an ordinary file name
			//     character everywhere else, so one key would name a nested file on a PC and a flat
			//     file with a backslash in its name on a phone;
			//   * off Windows such a file can be written but not read back. Measured on Android:
			//     File.* creates "a\b.save", and AsyncReadManager then fails with "Could not open
			//     file". A save that stores and cannot load is worse than a key that is refused.
			// '/' nests on every platform. Never gated: caller input.
			if (key.IndexOf('\\') >= 0)
				throw new InvalidPathException(
					$"Key '{key}' contains a backslash. Use '/' to nest keys: a backslash is a directory " +
					"separator on Windows only, and elsewhere a file named with one cannot be read back.");

			string localPath = string.Create(key.Length + _fileExtension.Length + 1, (key, _fileExtension),
				static (span, state) =>
				{
					state.key.AsSpan().CopyTo(span);
					int offset = state.key.Length - 1;
					span[++offset] = '.';
					state._fileExtension.AsSpan().CopyTo(span[++offset..]);
				});

			// Confinement is decided on the NORMALIZED result, which is the whole point:
			//   * Path.Combine performs no normalization at all, so "a/../../evil" survives it
			//     verbatim and would sail through a prefix test on the combined string while
			//     resolving somewhere else entirely;
			//   * Combine also discards the root outright when the key is itself rooted, so
			//     "C:\evil" simply *becomes* the path.
			// GetFullPath collapses both cases into an absolute path that either starts with the
			// root or does not. Ordinal, because the default StartsWith overload is culture-aware
			// and a linguistic comparison has no business deciding a security boundary.
			string fullPath = Path.GetFullPath(Path.Combine(_rootDirectory, localPath));

			if (fullPath.StartsWith(_rootDirectory, StringComparison.Ordinal) == false)
				throw new InvalidPathException(
					$"Key '{key}' resolves to '{fullPath}', which is outside the save root '{_rootDirectory}'.");

			// Confined but not usable: a key can still normalise to a directory rather than a file.
			// Whether it does is runtime-dependent — CoreCLR strips trailing dots, so "..." collapses
			// to its parent directory, while Mono keeps the component verbatim — so this fires on
			// some runtimes and not others for the same key. It stays because where it does fire the
			// alternative is an access-denied IOException from the write, which says nothing about
			// the key that caused it. The extension check in the constructor is what makes the
			// common route into this deterministic.
			if (Path.GetFileName(fullPath.AsSpan()).IsEmpty)
				throw new InvalidPathException(
					$"Key '{key}' resolves to the directory '{fullPath}' rather than to a file.");

			return fullPath;
		}

		/// <summary>Keys whose paths are cached. Test-only: proves deleted keys don't stay.</summary>
		internal int CachedPathCount => _pathCache.Count;

		/// <summary>
		/// A write's bytes across the thread hop: only the pointer and length travel (see <see cref="WriteAsync"/>).
		/// </summary>
		private readonly struct PendingWrite
		{
			public readonly IntPtr Pointer;
			public readonly int Length;

			public PendingWrite(IntPtr pointer, int length)
			{
				Pointer = pointer;
				Length = length;
			}
		}

		/// <summary>What a walk of the root needs, carried across the thread hop in one value.</summary>
		private readonly struct ListingOptions
		{
			public readonly IFileOperations Files;
			public readonly string RootDirectory;
			public readonly string Suffix;
			public readonly string BackupSuffix;
			public readonly string TempSuffix;
			public readonly string BackupPattern;
			public readonly string TempPattern;
			public readonly bool DeleteLeftovers;

			public ListingOptions(FileStorage storage, bool deleteLeftovers)
			{
				Files = storage._files;
				RootDirectory = storage._rootDirectory;
				Suffix = storage._suffix;
				BackupSuffix = storage._backupSuffix;
				TempSuffix = storage._tempSuffix;
				BackupPattern = storage._backupPattern;
				TempPattern = storage._tempPattern;
				DeleteLeftovers = deleteLeftovers;
			}
		}

		/// <summary>
		/// A key's file and the two the crash-safe write uses next to it, resolved and cached together so
		/// no read, write, existence check or delete builds a path string.
		/// </summary>
		private readonly struct FilePaths
		{
			public readonly string Live;
			public readonly string Tmp;
			public readonly string Bak;

			/// <summary>The folder the files are in, resolved once with the rest, so a write never builds it.</summary>
			public readonly string Directory;

			public FilePaths(string live, string tmp, string bak, string directory)
			{
				Live = live;
				Tmp = tmp;
				Bak = bak;
				Directory = directory;
			}
		}

		/// <remarks>
		/// The path lock is deliberately not released here: it is process-wide and shared with any
		/// other storage over the same files, so one instance closing must not disturb it.
		/// </remarks>
		public void Dispose()
		{
			_pathCache.Clear();
			_recovered.Clear();
		}
	}
}